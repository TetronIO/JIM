# JIM Developer Guide

> **Project**: Junctional Identity Manager (JIM)
> **Purpose**: Enterprise-grade identity management system for synchronisation, governance, and domain migrations
> **License**: Source-available, commercial license required for production use

## Overview

JIM is a .NET-based Identity Management (IDM) system implementing the metaverse pattern for centralised identity governance. It synchronises identities across heterogeneous systems (Active Directory, OpenLDAP, 389 DS, and other RFC 4512-compliant directories, files, databases, etc.) with bi-directional Attribute Flows, provisioning rules, and compliance tracking.

## Localisation

Portal text lives in resource files and ships with every language in the change that writes it; the REST API, PowerShell module, logs and documentation stay British English. Rules, guards and how to add a language: [`LOCALISATION.md`](LOCALISATION.md). The vocabulary below has a fixed word in each portal language, held in [`localisation/glossary.json`](localisation/glossary.json).

## Vocabulary

JIM's product nouns are fixed, and the portal, REST API and PowerShell surfaces all use them consistently (#1667, #1668). Each row below is one thing (or one thing and the place it lives), named once:

| Thing | Place |
|-------|-------|
| Connected System Object | Connector Space |
| Metaverse Object | Metaverse |
| Pending Export | (the export queue itself) |
| Projection | |
| Join | |
| Connector-defined Attribute | A Connected System Object Type's schema |

Rules that follow from this:

- **Write the type name where the schema knows it, the full product noun otherwise.** A grid whose rows are already scoped to one Metaverse Object Type shows that type's name (e.g. "Person"); a page, tooltip or message that is not scoped to a type says "Metaverse Object" or "Connected System Object" in full.
- **Abbreviate only in a tight header or stat chip, and only with a tooltip.** "CSO"/"MVO" (and their plurals) may appear in a table column header or a stat chip that would otherwise wrap; everywhere else (prose, headings, tab labels, search placeholders, detail-row labels, tooltips, empty states, dialog text, aria-labels, snackbar messages) write "Connected System Object"/"Metaverse Object" in full. Wherever the abbreviation remains, the full name must be available as a tooltip.
- **"Identity" is a documented concept, not a product noun.** JIM's glossary and conceptual docs use "identity" to describe what the system manages; the product surfaces never use it as a stand-in for "Metaverse Object", and "record" is not product vocabulary either. The one historical exception, the housekeeping Activity's stored name, was itself renamed from "Scheduled Identity Deletion" to **Scheduled Metaverse Object Deletion** (#1668) for exactly this reason.
- **A Connector-defined Attribute is one the Connector made up, not one the Connected System has** (#2756). The LDAP Connector's Exchange Alias is the first: it is never written to the directory as it stands, and the Connector gives it meaning on import and export. Call it that in full; "virtual attribute" already means a computed attribute in directories, and "JIM-managed" fits every flowed attribute, so neither marks anything. In code it is `IsConnectorDefined`.
- **"Account" is not a product noun for a Connected System Object** (#3283). JIM synchronises any object type (groups, devices, HR rows, roles, contacts), so text about a Connected System Object, or about what an export Synchronisation Rule provisions, deprovisions, covers, manages or joins, says "Connected System Object" (or "object" where the sentence already makes the noun clear), never "account". Keep "account" where the text genuinely means a user or service account: passwords and Initial Passwords, enabling or disabling an account, `userAccountControl`, the account a Connector connects as, sign-in accounts. A person's user account in a joiner-mover-leaver narrative stays an account where the target really is a user account.
- **One name per thing, one per place.** Do not let a second label for the same concept creep in (a page calling the Connector Space list "the connector's objects", a tooltip calling a Pending Export "not yet confirmed" instead of naming what it is). When auditing a page, check its `<PageTitle>`, breadcrumbs, tab labels, column headers, tooltips, empty states and dialog titles against this table.

## Architecture Principles

### 1. Layered Architecture
- **Presentation Layer**: JIM.Web (Blazor Server with integrated REST API at `/api/`)
- **Application Layer**: JIM.Application (business logic, domain servers)
- **Domain Layer**: JIM.Models (entities, DTOs, interfaces)
- **Data Layer**: JIM.Data (abstractions), JIM.PostgresData (implementation)
- **Integration Layer**: JIM.Connectors (external systems), with JIM.Scim (the dependency-light SCIM 2.0 wire-protocol library: the SCIM 2.0 Client Connector is built on it, and JIM.Application and JIM.Web use its server half for the SCIM 2.0 Service Provider, 3f below)

**Rule**: Respect layer boundaries. Upper layers depend on lower layers, never vice versa.

### 2. Metaverse Pattern
The metaverse is the authoritative identity repository:
- **MetaverseObject**: Central identity entity (users, groups, custom types)
- **ConnectedSystem**: External systems synchronised with the metaverse
- **SyncRule**: Bidirectional mappings between Connected Systems and metaverse
- **Staging Areas**: Import/export staging for transactional integrity

**Rule**: All identity operations flow through the metaverse. Never sync directly between Connected Systems.

### 3. Modularity & Extensibility
- **Connectors**: Implement `IConnector` and related interfaces for new systems
- **Expressions**: C#-like expression language for attribute mappings, conditional logic, and scoping filters (see [Expression Language Guide](../docs/concepts/expressions.md))
- **Object Types**: Define custom identity types beyond built-in User/Group/Workload
- **Attributes**: Extensible attribute schema via MetaverseAttribute

**Rule**: Extend through interfaces, not modification. Keep connectors independent.

### 3a. Real-Time Notifications (#307)

Services coordinate through the database, and the database also signals change: triggers on `WorkerTasks` (insert, status change, delete), `Activities` (progress/status columns) and `PendingPasswordChanges` (insert, update, delete; #1635) publish PostgreSQL `NOTIFY` events on commit. Key components:

- **Channels**: names in `Constants.NotificationChannels` (`JIM.Models`); Worker Task payloads parse via `WorkerTaskChangeNotification.TryParse`, Activity progress payloads are the Activity id, and Password Synchronisation queue payloads (`jim_password_change`) are the row's Connected System id.
- **Listener**: `IDatabaseNotificationListener` (`JIM.Data`) implemented by `PostgresNotificationListener` (`JIM.PostgresData`); one dedicated non-pooled connection per service (`JimDbContext.BuildListenerConnectionString()`), exponential backoff reconnection, `IsConnected`/`ConnectionStateChanged` for fallback gating.
- **Scheduler**: listens for terminal Worker Tasks belonging to a Schedule Execution and wakes its polling loop (via `AsyncWakeSignal` in `JIM.Utilities`) within ~500ms; the 30-second cycle remains the fallback.
- **Worker**: the Password Delivery Service (3c below) listens on the Password Synchronisation queue channel, so a queued change, a retry or a released hold is delivered within about a second; its own 30-second safety poll remains the fallback.
- **JIM.Web**: `NotificationListenerService` (hosted service) fans events out to the in-process `IUiNotificationService` relay (consumed by Blazor components; Activity progress and password queue bursts debounced 200ms) and the `JimNotificationHub` SignalR hub at `/hubs/notifications` for non-Blazor consumers.
- **Run Profile progress (#202)**: the lightweight progress read path is `IActivityRepository.GetActivityProgressAsync` (scalar projection plus the `ActivityStatCounter` operation breakdown from #1078; never materialises RPEIs), surfaced as `GET /api/v1/activities/{id}/progress` and consumed by the Activity detail page (push-driven via the relay, with adaptive fallback polling) and PowerShell (`Get-JIMActivity -Follow`, `Start-JIMRunProfile -Wait`). Throughput and ETA come from `IActivityEtaTracker` (JIM.Web singleton): a windowed rate over successive progress samples with counter-reset detection, shared by the endpoint and the page so all surfaces agree.

**Rules**: notifications are fire-and-forget hints carrying identifiers only; consumers re-query the database for state and MUST retain a polling fallback (degraded latency, never degraded correctness). Publish new channels via database triggers (delivered on commit, cover every writer), never ad-hoc application-side `pg_notify` calls.

### 3b. Password Channel (#1121)

Passwords do **not** travel through the Metaverse, Attribute Flow, or Pending Exports. That machinery remembers values, compares them, renders them and retries them, which are all the wrong behaviours for a credential, so the password channel runs parallel to it and shares none of it. Public documentation: [Passwords](../docs/concepts/passwords.md).

Key components:

- **Connector contracts** (`JIM.Models/Interfaces`): `IConnectorPasswordManagement` (set a password, run the read-only preflight) and `IConnectorPasswordPolicyDiscovery` (read the target's policy during schema discovery). Both are opt-in capabilities mirrored to `ConnectorDefinition` columns; `LdapConnectorPassword` and `LdapConnectorPasswordPolicy` are the only implementations today. `LdapConnectorPasswordPolicy` is the entry point and dispatcher: it builds an `LdapPasswordPolicyScope` from the root DSE (default and user naming contexts, `configContext`, whether the ppolicy control is advertised) and hands off to a reader per `LdapDirectoryType`: `LdapConnectorPasswordPolicyActiveDirectory` (domain root and the Password Settings Container), `LdapConnectorPasswordPolicyOpenLdap` (the `ppolicy` overlay's configuration under `cn=config` and the `pwdPolicy` entries) and `LdapConnectorPasswordPolicy389` (`cn=config`'s `password*` attributes, honouring the `passwordCheckSyntax`, `passwordHistory` and `passwordExp` switches). Generic returns a row whose `DiscoveryOutcome` is `NotPublished`. Every reader degrades to an outcome rather than throwing, and each stays within the budget of one policy read plus at most two probes. `SupportsPasswordPolicyDiscovery` stays a static per-Connector flag (it is mirrored with no connection open, so it cannot depend on the directory); the per-directory answer travels on the policy row as `DiscoveryOutcome`, and `MetaverseObjectAccount.ConnectorCanDiscoverPasswordPolicy` is derived from both.
- **Generation** (`JIM.Application/Services`): `IPasswordGeneratorService` / `PasswordGeneratorService`, exposed as `JimApplication.PasswordGenerator`, with `PasswordCharacterPools` and the vetted `PasswordWordList` (`Resources/PasswordWords.en.txt`). It returns a `PasswordGenerationAssessment` (entropy, guaranteed character classes, compliance against a `ConnectedSystemPasswordPolicy`) alongside the value. All randomness comes from `RandomNumberGenerator`; `System.Random` is never acceptable here. `AssessSupplied` is the counterpart for a password an administrator typed and returns a `SuppliedPasswordAssessment`, which deliberately carries **no** entropy figure: entropy is a property of how a value was chosen, and JIM knows nothing about that here.
- **Policy reconciliation** (`JIM.Models/Staging`): `PasswordPolicyReconciliation` combines several systems' `PasswordPolicyForSystem` into one requirement set (longest minimum length demanded by any, character classes counted by **all**), and reports `IsUsable = false` where no single password can satisfy them. Callers must refuse rather than proceed: a password accepted on the first account and refused on the second leaves the person mid-change across systems.
- **Delivery decision** (`JIM.Application/Services/InitialPasswordResolver`, #1697): deliberately persistence-free. It decides what password an initial-password configuration resolves to (generated, or the rule's decrypted static one), or why none can be sent; it never touches a Connector or the database. No password value crosses its boundary except a genuinely usable resolution's own value; a refusal carries only a message and a failure reason, so nothing behind an unsatisfiable static configuration leaks out through it.
- **Staging and orchestration** (`JIM.Application/Servers/InitialPasswordServer`, exposed as `JimApplication.InitialPasswords`): configuration assessment and protection, release-on-configuration-change, and the grouped rule-side attention/rejection reads. There is no separate store or delivery pass any more: a provisioned account's first password is a `PendingPasswordChange` row like any other, with `Origin = PendingPasswordChangeOrigin.Provisioned`, a nullable `SyncRuleId` naming the rule to resolve it from, and no password value of its own, staged by `ExportExecutionServer.StageInitialPasswordsForBatchAsync` immediately after the export gives the account its external id. `InitialPasswordResolver` is asked for a password only when the Password Delivery Service (3c below) is about to attempt delivery, not at staging time, so a rule correction between staging and delivery is picked up for free. An account or rule that has since gone is withdrawn (the row removed, with a completed child Activity recording why) rather than retried forever; `PasswordDeliveryDisposition` (`Delivered`, `Kept`, `Withdrawn`) is the classification this produces, replacing the old service's own outcome enum.

**Rules**:

- **A password value is never persisted, logged, returned in an Activity, put in a change-history snapshot, or placed on a DTO.** Two deliberate exceptions, and only two. The generate endpoints hand a value back once to the caller who explicitly asked for it, and store nothing even then. The **static initial password** (#1273, `SyncRuleInitialPassword.StaticPasswordEncryptedValue`) is the one value JIM stores: it must outlive the delivery, so it is encrypted through `ICredentialProtectionService`, is write-only on every surface (portal fields blank on load, absent from every response DTO, `-StaticPassword` in and nothing out), and reaches change history only as a keyed hash via `ConfigurationSnapshotNode.Secret`. It is never logged, including its length, and the parked reasons that mention it never quote it. Any new surface touching this channel must be reviewed against that rule specifically.
- **Setting the password must never fail the export that created the account.** `StageInitialPasswordsForBatchAsync` (`ExportExecutionServer`) queues the row after a successful Create; delivery belongs to the Password Delivery Service (3c below), which the queue's own `NOTIFY` trigger wakes, typically within a second or two of staging. Reporting the export as failed would have JIM retry the create against an account that exists.
- **The Connector is told a password will follow (#2039, #2158).** Once per export batch, *before* the batch is sent (`ExportExecutionServer.FlagExportsFollowedByAPasswordAsync`, on the immediate, sequential-deferred and parallel paths, the last through the batch's own repository), each export is given the transient `PendingExport.InitialPasswordFollows`. A Create is flagged when its provisioning rule asks for an Initial Password; staging reuses that rule lookup rather than querying again. An Update is flagged when its account's Metaverse Object is still owed a password on the Connected System (`ISyncRepository.GetMetaverseObjectIdsOwedPasswordAsync`, the confirming import's own hold test, so the flag and the hold never disagree), asked only when the batch holds an Update to a joined account and the Connector implements `IConnectorPasswordManagement`. Either failed lookup is contained (a Warning naming the Connected System; the exports go unflagged). The LDAP Connector reads the flag two ways, both reported in `ConnectedSystemExportResult.AttributesAwaitingInitialPassword` and neither touching the Pending Export. A flagged Create is created disabled on real Active Directory (which refuses an enabled account with no password, `0000052D`): ACCOUNTDISABLE is added to the single integer `userAccountControl` the add carries, proactively, since a new account never has a password. A flagged Update is sent as the flow asks, and only when the directory refuses it as `LdapAccountEnableRefusalClassifier.IsAccountEnableRefusal` recognises (the Active Directory family) and the request carries one Replace of a single enabling integer `userAccountControl` is it sent again, through the same `SendModify` path, with ACCOUNTDISABLE added; reactive, so an account that already has a password is never held. A refusal JIM does not hold is classified as `ConnectedSystemExportErrorType.PasswordRequiredToEnableAccount`, with the remedies named.
- **A change written with an interim value is held, not retried (#2039).** `ProcessBatchSuccessAsync` marks each written change the Connector reported with the persisted `PendingExportAttributeValueChange.AwaitsInitialPassword` (cleared on every other written change; a report on an export not flagged `InitialPasswordFollows` is a Connector defect, logged as an error and ignored). The change stays `ExportedPendingConfirmation`, so every existing in-flight protection applies. The confirming import (`SyncEngine.ReconcileCsoAgainstPendingExport`) confirms it as usual when the imported value matches; otherwise it **holds** it (unchanged, not retried, no item, counted in the reconciliation summary) while a password is owed to the account, meaning a `PendingPasswordChange` for the object's (Connected System, Metaverse Object) that is Pending, Delivering or Parked, of any origin (`ISyncRepository.GetMetaverseObjectIdsOwedPasswordAsync`, asked per page only when the page holds a flagged change), and silently **releases** it (back to Pending, flag cleared) once none is, so the next export writes the asserted value as an ordinary Update. **Every import judges every held change, whether or not it returned the account**: an expired or cancelled password, or one delivered with an administrator's explicit choice not to enable the account, changes nothing an import reads, so a Full Import skips the account by its content hash and a Delta Import does not return it. After reconciliation, `SyncImportTaskProcessor.JudgeUnreconciledInitialPasswordHoldsAsync` reads the held set once per run (`ISyncRepository.GetInitialPasswordHoldSummariesAsync`, raw SQL led by the partial index on the flag), drops the objects reconciliation already judged, asks the owed lookup once for the rest, and loads and judges only the Pending Exports to release (`ISyncEngine.JudgeChangesAwaitingInitialPasswordNotReconciled`): the release is exactly the reconciliation one, nothing else on the object is confirmed or retried (its values may predate the export), and an unconfirmed Create keeps its status so it is not sent again. Four guards keep the hold honest: Drift Detection skips an object with a held change entirely (`GetConnectedSystemObjectIdsAwaitingInitialPasswordAsync`, served by the same partial index), in the run and in the synchronisation preview (`SyncPreviewServer.ProposeDriftCorrectionsAsync`), because a correction on any attribute makes the page flush replace its whole Pending Export; export evaluation drops an incoming change restating exactly what a held change asserts (same merge key, value and change type) in every merge branch, while a different value still supersedes it, and in the merge-replace branch returns as the no-change path does when nothing but restatements arrived and nothing was withdrawn, rather than rebuilding the Pending Export; a held change is **not** exempt from the already-current withdrawal (`SyncEngine.IsKeptAgainstAlreadyCurrent`): when the Metaverse Object now wants what the target already holds (the leaver during the hold), it is withdrawn like a queued change, unless the already-current answer restates exactly what it asserts; and optimistic apply leaves a change marked `AwaitsInitialPassword` out of its delta (`ExportExecutionServer.IsWrittenAsAsserted`), so the Connected System Object never records an asserted value the target does not hold, which would otherwise make the change look already current. Every path but the per-import held-set probe is inert unless a change carries the flag.
- **A delivery leaves flow-set account flags to the flow (#2064, #2159).** What delivering a password may write to the account's flags, whether it is enabled and whether its password never expires (both in `userAccountControl` on Active Directory), is one pure truth table over one ownership ladder, `AccountFlagsPolicy.Decide` (`JIM.Application/Services`), returning an `AccountFlagsDecision` with a basis per flag (`AccountFlagBasis`) that the delivery Activity states and the lane summary counts. An administrator's explicit choice wins (an enable where chosen, and "Password never expires" from the expiry, which every explicit set carries); an enable JIM withheld until a password existed, on a Create (#2039) or an Update (#2158), is completed for every origin, touching the enabled state only; a Provisioned row whose account's flags an export wrote (`PendingPasswordChange.EnabledStateSetByAttributeFlow`, a persisted name that predates the second flag) leaves both alone; otherwise the rule's Enable Account applies, on meaning enable and off meaning leave as created, and its expiry sets or clears "Password never expires"; a propagated row changes neither. A flag left alone reaches the Connector as `PasswordSetOptions.LeavePasswordNeverExpiresAsIs`; "must change at next sign-in" belongs to the password and is always written, and where the flag left set defeats it the Connector returns a success with an expiry warning, so the Activity completes with a warning. An explicit change to the flag that an export will undo (a held #2039 export, or an export Synchronisation Rule with Enforce State writing `userAccountControl`, `AccountControlAttributeFlows.EnforcesAccountControl`) also completes with a warning; the Connector reports `PasswordSetResult.PasswordNeverExpiresChanged` for this. Both facts, the hold and the mark, are read afresh at each attempt in one round trip (`ISyncRepository.GetAccountEnablementFactsAsync`; the hold is the predicate behind `GetConnectedSystemObjectIdsAwaitingInitialPasswordAsync`), never trusted from the claimed row, because an export can mark a row while the lane works through the batch ahead of it; a read is made only where the decision depends on it, and a failed read keeps the change as a transient failure rather than guess. The flag comes from the Connector's `ConnectedSystemExportResult.SetsAccountEnabledState`: stamped when the Create's row is staged, and set by `MarkOwedInitialPasswordsAsSetByAttributeFlowAsync` on the account's Provisioned row, whatever its status (a Cancelled row returns to Pending on a Retry), when any later export writes the enabled state. The Connector observes; the engine decides.
- **JIM's own decisions wait for an export in flight (#2173, #2158, #2159).** An export records what it did to the account's flags only once its batch has come back from the Connector: a delivery during the batch would read the row unmarked and enable a leaver the batch has just disabled, undo flags the batch has just written as the Attribute Flow that owns them (#2159), or miss a hold the batch is placing (an enabling Update refused for want of a password and sent again disabled) and set the password without completing the enable. The facts read therefore also says whether the account's Pending Export is `Executing` (`AccountEnablementFacts.ExportInFlight`), and every decision but an administrator's choice (`AccountFlagsPolicy.WaitsForAnExportInFlight`) is postponed: `PendingPasswordChange.Postpone` gives the claim back with `NextRetryAt` set `ExportInFlightWait` (15 seconds) ahead, counting no attempt and recording no Activity, and the lane counts it (`PostponedCount`). For the wait to close the gap, `ProcessBatchSuccessAsync` writes the non-Create mark first, straight from the Connector's results and before anything in result processing that can throw, so it is in place before `UpdatePendingExportResultsAsync` takes the batch out of `Executing`; for the same reason the bulk Pending Export update writes the attribute value changes (and so the `AwaitsInitialPassword` hold) before the Pending Exports themselves, which matters for a caller without a transaction and leaves a crash between the two for `RecoverStrandedExecutingPendingExportsAsync` to resolve. A cancelled run or a failed batch puts its Pending Exports back or records their failed attempt (#2083), but a Worker that stops part-way through a batch leaves it `Executing` until it starts again (`RecoverStrandedExecutingPendingExportsAsync`), so the in-flight fact is bounded in time: an export `Executing` since before `ExportInFlightCeiling` (an hour; `LastAttemptedAt` is stamped when the batch is marked) is reported as stranded (`AccountEnablementFacts.StrandedExportId`), logged as a Warning naming it, and no longer waited for. A Create's in-flight state also guards the person's own password (#2160): a change owing no first password waits while the account's Create is `Executing` (`AccountEnablementFacts.CreateInFlight`), so staging can make it the account's first password rather than queue the Initial Password over it. That only works if the Create is still `Executing` when staging runs, so `ProcessBatchSuccessAsync` holds back the Creates whose rule asks for an Initial Password from the batch's first `UpdatePendingExportResultsAsync` and writes them only after `StageInitialPasswordsForBatchAsync` (#2270); if anything in between throws, they are written before the exception propagates, because a Create left `Executing` would be released by `RecordBatchFailureAsync` and sent again. Their Initial Passwords are therefore queued while the Create is in flight, and wait `CreateInFlightWait` (one second) rather than the full `ExportInFlightWait`.
- **Retry only where retrying can help.** A target refusing the password *itself* parks the account, because the same generator configuration produces another password refused for the same reason. Parking clears when the Synchronisation Rule's initial password settings actually change (`SyncRuleInitialPassword.SnapshotDeliverySettings()`, compared explicitly rather than via change capture, which is gated on a Service Setting and swallows exceptions); the comparison used to promise a release before saving must be the same one the save path uses.
- **Discovered policy values are a floor, not a contract.** Null means "could not read", never "no such rule". Active Directory, OpenLDAP (with the `ppolicy` overlay) and 389 Directory Server each publish a policy, from a different place and none of it complete; a generic directory publishes nothing. `PasswordPolicyDiscoveryOutcome` (`Read`, `NotPublished`, `ConfigurationNotReadable`, `NoPolicyConfigured`) records on `ConnectedSystemPasswordPolicy` why a row carries no constraints, so the panel and the Set Password dialog can say which it was instead of naming a directory; `PasswordPolicyDiscovered` is true only when a constraint was actually read. Per-object overrides (Fine-Grained Password Policies, `pwdPolicySubentry`, `nsPwPolicyContainer` and `pwdpolicysubentry`) are detected rather than enumerated, into `PolicyOverrideSignal`, where an empty probe is `CouldNotDetermine` and never a definite absence, because a directory filters a search silently for a caller without rights. `FurtherChecksApply` records that the directory names checks JIM cannot model (an OpenLDAP check module, 389's dictionary and character checks), and `PasswordPolicyReconciliation.SystemsApplyingFurtherChecks` carries them to the dialog; a custom Active Directory password filter is discoverable by nothing at all. So the rejection path is a required feature rather than a fallback.
- **Credential attributes stay denylisted** from import and Attribute Flow selection, including on upgrade (deselect and lock, never delete, so referencing Synchronisation Rules survive).

### 3c. Password Synchronisation (#1119)

The channel above delivers **one** password to **one** account, synchronously, at the moment something asks it to. Password Synchronisation is the fan-out built on top: a password change for a person, delivered to every Connected System they have an account in, durably and asynchronously. It shares the connector contracts, the generator, the policy reconciliation and every invariant in 3b, and adds a queue. Public documentation: [Passwords](../docs/concepts/passwords.md).

**Where the pieces live**

- **The queue** (`JIM.Models/Transactional`): `PendingPasswordChange` is one row per (Metaverse Object, Connected System), and the unique index on that pair is what makes coalescing a database guarantee rather than a convention. `PendingPasswordChangeStatus` has five states: `Pending` (JIM will try again), `Delivering` (claimed by the Password Delivery Service; see the lease below), `Parked` (only a person can resolve it), `Expired` (it outlived its time to live) and `Cancelled` (an administrator stopped it). `PendingPasswordChangeBulkColumns` is guarded by `BulkInsertColumnCompletenessTests`.
- **Fan-out and the queue actions** (`JIM.Application/Servers/PasswordSynchronisationServer`, exposed as `JimApplication.PasswordSynchronisation`): queueing with coalescing, the retry and cancel actions, the per-identity history read, and the retention trim.
- **Delivery** (`JIM.Worker/PasswordDeliveryService`, #1635): a second `BackgroundService` in the Worker process, deliberately **not** a Worker Task, so a password change never waits behind a running Run Profile. Its hosting (the readiness wait, the restart loop, the `NOTIFY` listener) is the shared `JIM.Worker/Delivery/DeliveryService`, and its loop the shared `DeliveryScheduler` over `IDeliveryWork`, which the Exchange queue's delivery service (#2021) uses too. The scheduler reads what is due and starts one lane per Connected System with work (never more than one per system, at most `MaximumParallelLanes` across systems); each lane runs expiry first, then the due work for its system, with a doubling backoff. The loop is woken by the queue's `NOTIFY` trigger (3a), by a lane finishing, or at the earliest scheduled retry, with a 30-second safety poll as the floor. A lane claims rows in small batches, moving them to `Delivering` under a 60-second lease stamped with the service instance's name (`PendingPasswordChange.Claim`, `ClaimLease`); a lease rather than a lock, so a deliverer that dies mid-flight cannot strand a row. It reports its own heartbeat under `JimService.WorkerDelivery`, and its faults are contained so they can never stop the synchronisation loop. Every password JIM writes, queued, initial or an administrator's immediate set, goes through the one `PasswordDeliveryCore` sequence (open the channel, enforce Require Secure Transport, set, classify, close).
- **Retention** (`JIM.Application/Servers/ChangeHistoryServer`, on the built-in History Retention Cleanup Schedule): terminal rows and the Activities recording them, under `History.PasswordEventRetentionPeriod`.

**Rules that are easy to get wrong**

- **This is the only place JIM holds a synchronised password, and it holds it encrypted.** `PendingPasswordChange.EncryptedPassword` is protected under its own purpose. The header DTO the portal, REST API and PowerShell all bind to has **nowhere to put it**, which is the mechanism rather than a convention: a surface cannot leak what its type cannot carry. `PasswordSynchronisationControllerQueueTests` serialises a response and asserts the value is absent.
- **Success deletes the row; every other outcome keeps it.** The queue is work outstanding and the Activity is the history, so a delivered row would hold an encrypted password long after anything needed it. An expiry or a cancellation is recorded instead of deleted, because the identity's password stays divergent on that system either way and a row that vanishes reports the opposite.
- **A newer password supersedes an older one rather than queueing behind it.** Replaying the older one would leave the person with a password they have already replaced. `Supersede()` is that transition; the unique index plus `ON CONFLICT DO UPDATE` makes it atomic, with no application-side read-modify-write.
- **A policy rejection parks and never regenerates.** This is where the channel diverges from 3b: there, a refused password can be regenerated under corrected settings. Here the password is the person's own and JIM has no other to send, so the remedy is outside JIM entirely. Requirement 13; do not "fix" a parked synchronised change by generating one.
- **Retention is what bounds how long JIM holds a password it can no longer deliver.** A parked or cancelled row still carries its encrypted value, because both can be retried. Shortening `History.PasswordEventRetentionPeriod` is the supported way to shorten that window.
- **The never-log invariant binds the PowerShell module too** (#1516). `Invoke-JIMApi` renders bodies through `Get-JIMRedactedBody`, and every HTTP call in a credential-carrying file passes `-Debug:$false` so PowerShell's own request dump cannot undo it.

### 3d. Unique Value Generation (#242)

JIM generates identifiers it owns (an account name, an employee number, a correlation id) instead of requiring them from a source feed: a **Generated Value** mapping evaluates a base expression, then appends a **uniqueness token** (only-if-taken, a forward-only sequence, or a cryptographically random string) and checks the result is free before assigning it. Once assigned a value is **sticky**: it is never recomputed from its inputs and never renumbered on a re-run. Public documentation: [Generated values](../docs/configuration/generated-values.md). Every causal edge, outcome and error member this feature adds, and which of them are actually wired yet, is catalogued in [`CAUSALITY_REFERENCE.md`](CAUSALITY_REFERENCE.md). Release 1 (generation and tokens), the retired values register (release 2, Phase 6 part 1) and Collision Remediation's engine (release 4, PR 8b: remediation, anchoring, Needs Decision and the revision-pending record) are implemented; target probing (release 3) and the Needs Decision surfaces (release 4, PR 9) are tracked in [`plans/done/UNIQUE_VALUE_GENERATION.md`](plans/done/UNIQUE_VALUE_GENERATION.md). A candidate is issued only when every value built from it on its own Synchronisation Rule (its **forms**: Email and User Principal Name derived from Account Name, or an export expression reading it) is free too: `GeneratedValueBuiltValues` resolves the forms once for every caller, `GeneratedValueFormReplay` works out each candidate's forms by replaying the engine's own derived pass on a scratch copy of the Metaverse Object, and the generation server checks them through every gate with the candidate; see [`plans/done/GENERATED_VALUE_FORMS.md`](plans/done/GENERATED_VALUE_FORMS.md).

**The model**

- **`SyncRuleMapping` + `SyncRuleMappingGeneration`** (`JIM.Models/Logic`): a generated mapping is an ordinary mapping with a one-to-one, cascade-deleted `SyncRuleMappingGeneration` settings row attached; the row's mere presence is the discriminator (`SyncRuleMapping.GetSourceType()` returns `SyncRuleMappingSourcesType.GeneratedMapping`). The base value stays in the mapping's own `Sources[0].Expression` (optional for a Sequence or Random token), so the expression editor, `ExpressionInputResolver` and Missing Input Behaviour are reused unchanged; `SyncRuleMappingGeneration` only adds `TokenKind`, the per-kind settings, `Separator`, `AttemptLimit`, `NeverReuse` and `CollisionRemediation`. Validated by `SyncRuleMappingGenerationValidator`.
- **`GeneratedValueAssignment`** (`JIM.Models/Transactional`): JIM's sticky ownership of one object's generated attribute value. This is **state, not history**: it is deleted (by cascade, or by page-flush reconciliation) the moment a generated mapping stops being responsible for the attribute. `GeneratedValueAssignmentState` (`JIM.Models/Transactional/GeneratedValueEnums.cs`): `Proposed`, `Committed`, `Remediated`, `NeedsDecision` (the last two are release 4). **Committed means saved onto the object** (#1904): `ResolveAsync` builds a Proposed assignment in memory, and `CommitAssignmentsAsync`, called at the page flush once the Metaverse Object (import) or Connected System Object (export) is persisted, saves it Committed with `CommittedAt`; a dry run, a page that fails before its flush, or a commit-race loser never gets there, so a Proposed assignment is never persisted. Whether a target has accepted the value is anchoring (release 4), derived from the connector space; nothing should read Committed as "accepted". Exactly one of two id pairs is populated: `MetaverseObjectId`/`MetaverseAttributeId` for an import mapping, `ConnectedSystemObjectId`/`ConnectedSystemObjectTypeAttributeId` for an export mapping. `Value` and lower-cased `NormalisedValue` are unique together with the owning attribute across every live assignment (a raw-SQL, id-only unique index; see `GeneratedValueConflictException`, thrown by the repository on a losing-run collision).
- **`GeneratedValueSequence`** (`JIM.Models/Transactional`): the forward-only counter behind a Sequence token, scoped to one target attribute (not to a mapping), so removing and recreating the flow continues the sequence. `NextValue` only ever increases, except through "Start again" (`UniqueValueGenerationServer.RestartAsync`), the one way to move it back. Reserved in blocks (`SequenceAllocator`, `UniqueValueResolveOptions.SequenceBlockSize`, default 100) via an atomic `UPDATE ... RETURNING`, so parallel runs never draw the same number. At the end of a run, `UniqueValueGenerationServer.ReturnUnusedSequenceNumbersAsync` hands each attribute's undrawn block tail back (#2044; called by the Full and Delta Synchronisation processors after the revision drain, and by the export run for Collision Remediation's corrections) with a compare-and-swap on the counter as the reservation left it (`GeneratedValueSequenceBlock.CounterAfter`) and on its last administrator move (`CounterMovedStamp`, `LastMovedAt` as whole microseconds), so it never returns numbers another run reserved after it, and a Start again or raised start in between is never undone, even one that left the counter at the same value. A tail that cannot be handed back, and any number drawn and not issued, stays a gap and is never reused.

**`UniqueValueGenerationServer`** (`src/JIM.Application/UniqueValues/UniqueValueGenerationServer.cs`, exposed as `JimApplication.UniqueValues`): the caller-agnostic service (FR 21). It knows nothing about synchronisation runs, Synchronisation Rules or which caller asked; it is handed an `ISyncRepository` the same way `IExpressionEvaluator` is handed to the sync engine, so the worker, Sync Preview (over `ReadOnlySyncRepositoryGuard`) and any future caller each construct their own instance.

- **`ResolveAsync(requests, options)`**: takes a batch of `GenerationRequest`s (one per object/attribute) and returns one `GenerationOutcome` per request, in order. Order of resolution: sticky (an existing live assignment short-circuits everything else) → candidate generation through five gates, cheapest first: the in-run **reservation set** (`UniqueValueReservationSet`, process-wide, generalised from `ExampleDataValueTrackerStore`), the **retired values** gate (`FilterRetiredGateAsync`, release 2: one batched `LOWER("NormalisedValue")` lookup per candidate batch against `RetiredGeneratedValues` for the attribute, applied only when the flow never reuses, i.e. `UniqueValueGenerationServer.NeverReuses`: `NeverReuse` on, or any Sequence; it sits second because a retired value is taken for every object, its own former holder included, so no later gate's own-object exclusions may let it through), the **Metaverse or connector-space value** gate (a new raw-SQL, id-only lookup over the `LOWER("StringValue")` expression index; the pre-existing `(AttributeId, StringValue)` btree index is case-sensitive and unsuitable), the **connector space** gate (import mode only: every participating export mapping's target attribute, so a value staged or optimistically applied by #1079 but not yet re-imported still counts as taken; accounts joined to the requesting Metaverse Object are excluded, since the object's own account holding the value is not a collision: saved joins via the holder's own Metaverse Object id, and joins made in memory this pass via `GenerationRequest.OwnConnectedSystemObjectIds`, which the worker and Sync Preview set to the Connected System Object being synchronised, except on the re-election paths, where that object is leaving and is passed as `DisconnectingConnectedSystemObjectId` instead), and the **other live assignments** gate (every other object's `GeneratedValueAssignment` for the same attribute). A local hit short-circuits later gates (and, once release 3 lands, suppresses a probe). `UniqueValueResolveOptions.DryRun` (Sync Preview) makes every gate a read-only simulation: no sequence block is reserved, and any reservation-set claim is released before the call returns.
- **Held sequence runs (#2031).** A Sequence number rejected by one of JIM's own record gates (retired, value, connector space, other assignments; not the reservation set, a target's refusal or the probe) is usually the start of a run, typically after Start again over a population that still holds its numbers. `SkipHeldSequenceRunsAsync` asks `ISyncRepository.GetSequenceHeldRunAsync` once per group of requests reading the same run (attribute, placement, step and position in it) for where the run ends and who holds each number in it, then applies the gates' own-value rules per request in memory (`IsOwnHolding`: the requesting object's own value and assignment, and its own accounts by `IsOwnAccount`), the same holders-then-decide shape as the connector-space gate. The result is a floor the request's next draw starts from (`SequenceAllocator.NextNumberAsync` discards queued numbers below it and keeps the rest of the block), never a value to issue: the gates still check the number drawn, so the lookup being less exact than they are (it cannot see in-run claims or probed-only holdings) costs at most an attempt. The run's length therefore costs no attempts, and `AttemptLimit` bounds genuine collisions only. The PostgreSQL lookup parses held text with the same rule as `SequenceSkipQuery.TryParseHeldNumber` (prefix and suffix from `UniqueValueCandidates.SplitPlacement`, digits written exactly as `RenderSequenceNumber` writes them).
- **`CommitAssignmentsAsync(outcomes, objectIdResolver, options)`**: persists the assignments `ResolveAsync` proposed, once the caller has persisted the objects themselves (an object's id is not known until then). Tries the whole batch first; on `GeneratedValueConflictException` (the cross-assignment unique index caught a losing-run collision, plan decision 13) falls back to inserting one at a time to identify exactly which outcome(s) lost the race, returning those for the caller to regenerate next page or run.
- **`PrefetchAssignmentsAsync(metaverseObjectIds, connectedSystemObjectIds, options)`**: loads a page's live assignments into `options`'s run-scoped cache in one query per mode, ahead of time, so per-object `ResolveAsync` calls answer the sticky check from the cache. An optimisation only: `ResolveAsync` queries and caches for itself on a miss.
- **Case-insensitivity**: every gate, the retired-values register and the cross-assignment unique index compare on `NormalisedValue` (lower-cased), because the directories JIM writes to treat case-insensitively. **Cross-run uniqueness**: enforced both in-process (the reservation set) and at the database (the unique index per attribute and normalised value), with the losing run drawing the next candidate rather than failing outright.

**How the worker resolves generation, inline per object**

Decision 6 of the plan (revised 2026-09-23) is what the code actually does, and it differs from the plan's original "one deferred pass per page" wording: `SyncEngine.AttributeFlow.cs`'s `ProcessGeneratedMapping` performs no I/O (as `IExpressionEvaluator` requires) and instead records a `PendingGeneratedValue` on the Metaverse Object when the generated mapping is the attribute's winning contributor (or `PendingGeneratedExportValue` on the staged Pending Export for an export mapping, in `SyncEngine.ExportStaging.cs`); `FindEffectiveIncumbentSyncRuleId` reads a pending generation as ownership of the attribute for the rest of the pass, so a lower-priority mapping evaluated later is correctly blocked by the priority gate. `SyncTaskProcessorBase.ResolvePendingGeneratedValuesAsync` then resolves that one object's pending generations **immediately after its inbound Attribute Flow, before the page's changed attributes are captured** (and `ResolveExportGeneratedValuesAsync` does the export-mode equivalent during export evaluation), so change tracking, sync outcomes, export evaluation and drift detection all see the generated value exactly as they see any other contribution. The cost of resolving per object rather than once per page is kept down by run-scoped state on `UniqueValueResolveOptions` (one instance per run): assignments are prefetched once per page, sequence numbers are reserved in blocks that outlive a single call, and a gate query only runs for an object that does not already have a known value. Assignments are committed after the page's Metaverse Objects are persisted (`_pendingGeneratedValueAssignmentsToCommit` / `_pendingExportGeneratedValueAssignmentsToCommit`), once their ids exist.

`ResolvePendingGeneratedValuesAsync` is also the target of a **re-election resolver hook**: `ContributorReElectionService.ReElectSurvivingContributorsAsync` and `ConnectedSystemObjectObsoletionService` both accept an optional `resolvePendingGeneratedValues` delegate, because a surviving generated mapping can be re-elected as a winning contributor from a **different** Connected System's rule than the one driving the current pass, in which case the run whose own rules built no generation service for it still needs one to resolve the request. The worker passes its own `ResolvePendingGeneratedValuesAsync` at every call site that can re-elect a contributor (the ordinary import path, out-of-scope and obsoletion handling, Sync Preview); the server-side recall and deprovisioning paths pass none, so a re-elected generated mapping there simply waits for the generating system's next synchronisation.

**Import mode versus export mode**: an import mapping's assignment is keyed on the Metaverse Object and is exported to every participating Connected System; an export mapping's assignment is keyed on the **Connected System Object** and belongs to that one system alone, never touching the Metaverse. Export-mode resolution happens in `ExportEvaluationServer`/`ResolveExportGeneratedValuesAsync` against the Pending Export's staged change. Neither mode adopts anything (decision 5, next paragraph): with no assignment, generation runs and the value is exported like any export Attribute Flow.

**A generated value is an ordinary Attribute Flow that generates once** (decision 5, revised 2026-10-01; PRD FR 30): the product owner's rule is that a generated mapping is "just another way to produce a value for a target attribute mapping in a sync rule, no different to a direct Attribute Flow or an Expression flow", differing only in generating its value once. Precedence is entirely the Attribute Flow priority gate's (`SyncEngine.AttributeFlow`'s `ShouldApply` against `FindEffectiveIncumbentSyncRuleId`); the resolver applies none of its own. Whenever the generated mapping is the winning contributor, `ResolveAsync` returns its existing assignment as `GenerationOutcomeKind.Sticky` and the worker re-applies that value unconditionally, overwriting whatever another rule left on the object; with no assignment it generates. Nothing is ever adopted, in either mode: there is no `AdoptableValue`, no `Adopted` flag, and no stale-assignment check comparing the assignment with the object's current value. Consequence, called out in the PRD: when a higher-priority contributor is disabled or removed, the generated flow takes the attribute back and the ordinary export renames the account, exactly as it would for an expression flow; Initial Export Only on the target's export, or keeping the target's higher-priority import flow, is the protection. Keeping an existing target account's value is an ordinary priority decision (an import Attribute Flow from that target at a higher priority than the generated flow). `UniqueValueGenerationWorkflowTests.FullSync_PriorityHandOver_*` proves a generated flow and an expression flow behave identically through disable, re-enable and delete with recall. Once generated, a value is never recomputed from its inputs.

**Start again** (`UniqueValueGenerationServer.RestartAsync`, `ConnectedSystemServer.RestartGeneratedValuesAsync`): moves the target attribute's counter back to the flow's configured start value, purges the attribute's retired values (`DeleteRetiredGeneratedValuesForAttributeAsync`, reported as `RetiredValuesForgotten`), and records an audited Activity naming both. It is the register's only purge, by product-owner decision (2026-10-05): there is deliberately no per-value release. It touches **no existing value**: there is no recall, because #1537's recall stages removal exports against live accounts, which is not what resetting a sequence is for.

**The retired values register** (release 2, Phase 6 part 1). `RetiredGeneratedValue` (`JIM.Models/Transactional`) holds a value JIM stopped holding, per attribute (exactly one of `MetaverseAttributeId` / `ConnectedSystemObjectTypeAttributeId`, enforced by `CK_RetiredGeneratedValues_OneAttribute`), with the issued `Value`, its `NormalisedValue`, `RetiredAt`, a `RetiredGeneratedValueReason`, the holder's id and last display name (no foreign key, so the entry outlives the object), and the retiring `ActivityId` (no foreign key, so Activity housekeeping never touches it). The partial unique indexes on `(attribute, LOWER("NormalisedValue"))` make every retiring write idempotent (`ON CONFLICT DO NOTHING`): a value retired twice keeps its first entry. **Nothing is written when the flow reuses** (`NeverReuse` off on an only-if-taken or random token), so the register only ever lists values that really are blocked. The entry cascades from its attribute, which is also how a factory reset and a Connected System deletion clear it. Every path that deletes a `GeneratedValueAssignment` retires it first, in the same transaction:

- **Object deleted** (`ObjectDeleted`): `RetiredGeneratedValueSql.RetireForMetaverseObjectsAsync` runs at the start of `SyncRepository.DeleteMetaverseObjectsAsync` (which now returns the retirements, so the worker records outcomes) and `MetaverseRepository.DeleteMetaverseObjectAsync`; `RetireForConnectedSystemObjectsAsync` at the start of every Connected System Object delete (`ConnectedSystemRepository.DeleteConnectedSystemObject(s)Async`, `SyncRepository.DeleteConnectedSystemObjectsByIdsAsync`); `RetireForConnectedSystemAsync` as step 0a of `DeleteAllConnectedSystemObjectsAndDependenciesAsync` (Connected System clear and delete). Each begins its own transaction when the caller has none.
- **Superseded** (`Superseded`): page-flush reconciliation's deletions go through `RetireAndDeleteGeneratedValueAssignmentsAsync`, one CTE statement (`DELETE ... RETURNING` into `INSERT ... ON CONFLICT DO NOTHING RETURNING`), which also detaches the tracked assignments.
- **Flow removed** (`Recalled`): the `BEFORE DELETE` trigger `trg_sync_rule_mapping_generations_retire_values` on `SyncRuleMappingGenerations` (function `jim_retire_generated_values_on_generation_delete`, migration `AddRetiredGeneratedValues`). A trigger rather than application code because a generation row goes through several ORM and cascade paths (mapping delete, rule delete, Connected System delete, conversion to an ordinary flow); the trigger is the one place that sees all of them. Its column list is pinned against `RetiredGeneratedValueBulkColumns` by a `RequiresPostgres` test reading `pg_get_functiondef`.

`Regenerated` is written by Collision Remediation (release 4): the value a target rejected is retired in the revision's own transaction (`RetiredGeneratedValueSql.RetireAssignmentsAsync`, which reads the value from the assignment's row before the update replaces it), when the flow never reuses. Surfaces: the Attribute Flow tab's per-row count (`GetRetiredValueCountsAsync`, one grouped read per page), the read-only `RetiredGeneratedValuesDialog`, the Start again confirmation's "will be forgotten" line, the Metaverse Object timeline (`GetRetiredValuesForObjectAsync`), `GET /metaverse/attributes/{id}/retired-generated-values`, `GET /synchronisation/connected-systems/{cs}/object-types/{ot}/attributes/{a}/retired-generated-values`, the mapping DTO's `retiredValueCount`, and `Get-JIMRetiredGeneratedValue`.

**No feature-flag gate** (since #1803): generated configuration was gated behind the In development `Features.UniqueValueGeneration` flag while release 1 was built; the flag, and every check on it in the portal, REST, PowerShell and application paths, was removed when the feature shipped.

**Drift detection checks generated export mappings against their assignment** (2026-10-01): `DriftDetectionService` treats a generated export mapping like any export Attribute Flow (EnforceState, Enabled and `FlowsOnUpdateExport()` apply unchanged), but its expected value is the Connected System Object's export-mode assignment, never the base expression. The worker prefetches the page's assignments in one query before the drift loop (`SyncTaskProcessorBase.PrefetchGeneratedExportAssignmentsForDriftAsync`), and the service reads them through `UniqueValueResolveOptions.TryGetKnownConnectedSystemAssignment`, which selects exactly as the sticky check does; it never queries per object, and an object with no assignment (or one that was not prefetched) is not compared, so nothing is staged blank. Export staging's no-net-change detection still cannot decide a pending generation and unconditionally re-stages it; where that change meets a drift-staged correction on the same page, the merge replaces the drift change and the worker resolves it as Sticky to the same assigned value. Collision Remediation (release 4) rewrites the assignment in place, so drift follows a remediated value with no further change.

**Collision Remediation** (release 4, PR 8b; plan decisions 8 to 12 as revised at the 2026-10-06 review). A calls-based export the Connected System rejects with `ConnectedSystemExportErrorType.UniqueValueAlreadyInUse` (classified by the Connector, PR 8a) is handed to the run's `CollisionRemediationRun` (`src/JIM.Application/UniqueValues/CollisionRemediationRun.cs`), which `ExportExecutionServer.ExecuteExportsAsync` creates per run and `ProcessBatchSuccessAsync` calls for each such rejection once the batch's other results are recorded (#2197), recording each decision as it is made. A file-based export records the classified error only.

- **Attribution** (`GeneratedValueRejectionAttribution`, pure): the attribute the server named, when the export carries it and its value is a generated value (an export mapping flowing a generated Metaverse attribute directly, or an export-mode generated mapping) or is built from exactly one (a Metaverse-derived attribute, through `DerivedFlowGraph`, or an export expression reading one); with nothing named, the export must carry exactly one generated value. An attribute name the object's type does not have, one the export does not carry, or two generated inputs is unattributable: an ordinary export error.
- **Decision**: switch off (`SyncRuleMappingGeneration.CollisionRemediation`), the Connector not declaring `SupportsUniquenessRejectionClassification`, or unattributable: ordinary error, assignment untouched. A rejection of a value already corrected (state `Remediated` with a revision still pending) is likewise ordinary, so a value is never skipped twice for one rejection. `RemediationCount` at `UniqueValueGenerationServer.MaximumRemediations` (5, per assignment lifetime, decision 15), or an anchored or cannot-tell verdict (`IsAnchoredAsync`), enters Needs Decision unless an administrator authorised the rename. Otherwise it remediates.
- **Anchoring** (`UniqueValueGenerationServer.IsAnchoredAsync`, decision 10): another participating system's Connected System Object joined to the same Metaverse Object holds the value case-insensitively for the attribute an export mapping flows it to (`ConnectorSpaceValueHolder` reads; a successful export is optimistically applied, #1079, so it counts at once). A participating system cleared since its last successful Full Import (`StrandedValueSweepArmedAt` later than `LastSuccessfulFullImportCompletedAt`) cannot tell. Export-mode assignments are never anchored.
- **Remediate**: `UniqueValueGenerationServer.RegenerateAsync` draws the next candidate through the ordinary local gates (no probe in an export run), with the rejected value and any previously replaced one in `GenerationRequest.RejectedValues`, claimed in the worker's process-wide reservation set under the run's own owner id (released when the run ends), from the assignment's recorded `BaseValue` (the assignment's own value for an older only-if-taken assignment that predates it). The assignment becomes `Remediated` with `RemediationCount` incremented and `RemediatedByActivityRunProfileExecutionItemId` set to an execution item id assigned up front (`ProcessedExportItem.ExecutionItemId`). Import mode writes through `MetaverseServer.ReviseGeneratedValueAsync`, which hands `ISyncRepository.ApplyGeneratedValueRevisionAsync` one transaction: a compare-and-swap on the Metaverse value (the optimistic concurrency check) with the generated mapping's provenance, the Metaverse Object change record, the previous value's retirement, the assignment, and a new `GeneratedValueRevisionPending`. Derived-input marks (`DerivedInputMarkBatch`) are flushed once per export batch so dependants re-derive in their hosting systems' next synchronisation. Export mode rewrites the queued Pending Export attribute change in the same transaction. The export is left `Pending` with its `ErrorCount` untouched and is not retried in the run; it is counted in `DeferredCount` and logged at Warning.
- **Needs Decision**: `EnterNeedsDecisionAsync` records the rejecting and anchoring systems and the execution item; the export goes to `PendingExportStatus.Parked` (never executed, and never counted as a failed attempt, so no `ErrorCount` is consumed) and the item records `GeneratedValueCollisionUnresolved` with a message naming the rejecting system, the value and the anchoring system. Exits on `UniqueValueGenerationServer`: `AuthoriseRenameAsync` (records who and when, releases the parked export; the next rejection remediates, spending the authorisation), `RetryAsync` (back to Committed, parked export back to Pending), and `ReleaseNeedsDecisionForMappingAsync`, which `ConnectedSystemServer` calls from every save path when `SyncRuleMappingGeneration.WouldGenerateTheSameAs` says the generation configuration changed (mirroring the parked initial password release). Surfaces for the exits are PR 9.
- **The revision-pending drain** (`SyncTaskProcessorBase.ProcessGeneratedValueRevisionsPendingAsync`): every full and delta synchronisation, after its page loop and the scope review, drains the records in batches through the per-page export evaluation with the revised attribute as changed, so the queued Pending Export of every target (the rejecting system's included) takes the new value, merged rather than duplicated (a provisioning Create already attempted is appended to in place; anything else is replaced). Each object's item carries the `ExportRejectionCausedGeneratedValueRevision` edge from the remediating export item, and the record is deleted once the batch's writes persist. A delta synchronisation with no changed objects still drains (`AnyGeneratedValueRevisionsPendingAsync`). It replaces the #892 review flag as the carrier, because that drain evaluates with no changed attributes and stages nothing for an object already in scope.
- **Records**: a remediated export's item takes `ObjectChangeType.PendingExport` with a `GeneratedValueRemediated` root outcome ("Value corrected") and the carrying attribute recorded as set from the rejected value to the new one; `ActivityRunProfileExecutionStats.TotalGeneratedValuesRemediated` and `TotalGeneratedValuesNeedingDecision` count them.

**How to extend it**

- **A new token kind**: add the `GeneratedValueTokenKind` member (append-only; extend the settings on `SyncRuleMappingGeneration` as needed), teach `UniqueValueCandidates` how to render and width-check it (pure, no I/O, unit-testable directly), and add the case to `UniqueValueGenerationServer.ComputeCandidateAsync` and `DescribeGeneratedCandidates` (the live-preview twin, which must stay in lock-step with the real engine). `SyncRuleMappingGenerationValidator` gets the new kind's target-type and base-expression compatibility rules.
- **A new caller**: build a `GenerationRequest` (mode, object/attribute ids or none yet, `Generation`, target type, base value, `CallerState` for correlation) and call `ResolveAsync`/`CommitAssignmentsAsync` over your own `ISyncRepository`-backed instance; the service does not need to know what kind of caller it is. This is the seam the plan reserves for internally managed Metaverse Objects and workflow-driven generation.

### 3e. Metaverse-Derived Attribute Flows (#1750)

An import Attribute Flow whose expression reads `mv["..."]` of the object being flowed is a **Derived Attribute Flow**: Email from Account Name, User Principal Name from Email, a Training Summary on the HR rule from a Training Status another system contributes. Nothing declares a flow derived; it is detected from the expression's inputs, so it can never disagree with them. A derived value is an **ordinary contribution**: stamped with its hosting Synchronisation Rule, resolved by Attribute Priority, subject to "Null is a value" and Missing Input Behaviour, recalled with its rule, captured in the same change records and causality as any other Attribute Flow (there is no derived outcome or causal member; see [`CAUSALITY_REFERENCE.md`](CAUSALITY_REFERENCE.md)). Public documentation: [Deriving Metaverse attributes](../docs/configuration/derived-attributes.md). The design and its decisions are in [`plans/done/METAVERSE_DERIVED_ATTRIBUTE_FLOWS.md`](plans/done/METAVERSE_DERIVED_ATTRIBUTE_FLOWS.md); the In development `Features.MetaverseDerivedAttributeFlows` flag it was built behind was removed when it shipped ([#1878](https://github.com/TetronIO/JIM/issues/1878)), so an `mv["..."]` in an import expression has read the Metaverse Object on every deployment since.

**The dependency graph** (`JIM.Application/Services/DerivedFlowGraph.cs`, pure). Built from every import Synchronisation Rule, keyed per Metaverse Object Type. Nodes are Metaverse attributes; each `mv` input of a derived mapping is an edge to the mapping's target (names resolve case-insensitively). An attribute's **level** is 0 when no derived flow contributes it, otherwise one more than the highest level of any input of any of its derived contributors; every derived contributor of an attribute runs at the attribute's level, ordered by (Priority, mapping id), so a dependant never reads an attribute before all its contenders are resolved. Levels come from Kahn's algorithm; whatever is left over is a cycle, reported as every (attribute, mapping, rule) on it, and a self-reference is a cycle of length one. API: `IsDerived`, `GetLevel`, `MaxLevel(typeId)`, `GetDerivedMappings(typeId, level)`, `GetMetaverseInputIds`, and `GetHostingSystemsReading(typeId, attributeId)` (the Connected Systems whose rules host a derived flow reading the attribute, transitively through derived levels), which drives marking. Administrators see a level as "step N of M" (step = level + 1).

- **One place builds the run-time graph**: `DerivedFlowGraphFactory.Create`, which every `AttributePriorityContext` construction site calls (the worker's `BuildDriftDetectionCache` through `ISyncServer.CreateDerivedFlowGraph`, Sync Preview's `BuildCsoPreviewContextAsync`, the server recall paths through `ConnectedSystemServer.BuildRecallPriorityContext`). A context built without a graph (only narrow callers and tests do so) leaves derived mappings in the ordinary pass, where `mv["..."]` reads nothing. A cycle found at run start throws `DerivedFlowCycleException` (an `OperationalException`) before any object is processed, so the Activity fails naming the cycle.
- **Save-time validation** (`DerivedFlowValidator`, thrown as `DerivedFlowValidationException : ArgumentException`, so REST answers 400 and PowerShell relays the text): run on every path that can change an import mapping's expression or target, over all import rules of the type with the proposal substituted and **disabled mappings included**, so enabling a mapping can never introduce a cycle. It refuses a cycle through an enabled proposed mapping, an `mv` name the type does not have, and a Reference-typed input or target (#1861); it warns, never blocks, on a non-repeatable function (`Now()`, `RandomPassword()` and so on). Only problems involving the proposal are reported, so a save is never refused for someone else's configuration.

**The derived pass** (`SyncEngine.DerivedFlows.cs`). `FlowInboundAttributes` skips every derived mapping when a graph is present (which also keeps them out of the reference-only pass and out of contributor re-election's re-flows); `EvaluateDerivedLevel(cso, level, ...)` then evaluates one level's derived mappings on the in-scope rules of the Connected System Object being processed, through the ordinary `ProcessMapping` path, so the priority gate, #1199 clean-up, `ApplyNoValueOutcome`, provenance takeover and `ProcessGeneratedMapping` are all reused. The Metaverse view each level reads is `BuildEffectiveAttributeDictionary`: persisted values minus pending removals plus pending additions, `NullValue` markers excluded, typed exactly as an export expression's dictionary, built once when the level starts (a mapping reads lower levels only). Missing Input Behaviour applies to both sides once a Metaverse view is supplied. A derived-flow error is an ordinary Attribute Flow error that names its hosting rule, and a thrown one fails the object.

**The level loop, interleaved with generation (3d).** The single generation resolve in the worker's per-object tail became `SyncTaskProcessorBase.ResolveGenerationsAndDerivedLevelsAsync`: resolve the pending generations the ordinary pass recorded (level 0, exactly as 3d describes), then for each level 1 to the deepest `MaxLevel` of the in-scope rules' types evaluate the level and resolve any generations it recorded (one `ResolveAsync` batch) before the next level reads them. A generated mapping whose base expression reads `mv["..."]` is therefore just a derived mapping that records a generation at its level. Change capture, marking, `ApplyPendingMetaverseObjectAttributeChanges`, export evaluation and drift all follow the loop, so a derived value reaches the same Metaverse change record and export evaluation as everything else in the pass.

**A derived flow runs only in its hosting system's synchronisation; inputs changed elsewhere mark the hosting object.** After change capture, every Metaverse attribute the pass changed (additions, removals, generated values, re-elected survivors; provenance-only takeovers excluded) is looked up with `GetHostingSystemsReading` (`DerivedInputMarking.GetConnectedSystemsToMark`), and a (Metaverse Object, Connected System) mark is collected for every hosting system other than the one being synchronised. Marks are collected against the object instance (a projected object has no id until the flush) and written at page flush by one bulk `MarkConnectedSystemObjectsDerivedInputChangePendingAsync`, setting `ConnectedSystemObjects.DerivedInputChangePending` on the joined Connected System Objects. **Selection**: delta selection also takes marked objects; full synchronisation evaluates every object regardless (partial index `IX_ConnectedSystemObjects_ConnectedSystemId_DerivedInputChangePending`). **Clearing** is fail-safe and guarded by the row version: the loaded `xmin` is snapshotted straight after the page load (`CaptureDerivedInputRowVersions`), and `ClearConnectedSystemObjectDerivedInputChangePendingAsync` clears only rows whose `xmin` is unchanged and whose Pass 2 and derived pass completed without error, so a mark set by a parallel run of another system is never lost. The column is in `CsoBulkColumns` for creates and excluded from whole-row updates, for the `ScopeReviewPending` reason. Getting the sequence wrong (the hosting system first) therefore costs one cycle of staleness, never permanent staleness; `LogDerivedInputMarkSummary` reports marks set, cleared and kept per run. Out-of-synchronisation writers (Synchronisation Rule deletion recall, Synchronised Deprovisioning, the stranded value sweep, `MetaverseServer.UpdateMetaverseObjectAsync`, and #242 release 4's remediation) mark through `DerivedInputMarkBatch`, with nothing excluded, one bulk call per flush.

**Previews.** Sync Preview attaches the graph built from the substituted rule set and runs the same level loop with dry-run generation (`ResolveGenerationsAndDerivedLevelsForPreviewAsync`); it never marks or clears (`ReadOnlySyncRepositoryGuard` throws on both writes). A cycle is reported as `SyncPreviewMessageCode.DerivedFlowCycle`, never thrown. Configuration Change Preview (`SyncRuleAttributeFlowPreviewAdapter`) adds a Blocking finding for a proposal validation would refuse, Warnings for non-repeatable functions and for flows the change would starve (`DerivedFlowDependentDetector`), and an Information finding naming derived flows on other systems' rules that read what the proposal changes. The same detector serves FR 3's `dependentDerivedFlows` on the mapping and rule delete, settings-update, whole-rule save and schema refresh responses (PowerShell writes them as warnings); `ConnectedSystemServer.AnalyseDerivedFlowAsync` serves the portal's live step and loop check.

**How to extend it**

- **A new writer of Metaverse values outside synchronisation**: collect its changed attributes into a `DerivedInputMarkBatch` (graph from `DerivedFlowGraphFactory.Create`) and flush once per batch, after the values are persisted. Without it, a derived flow reading what it changed stays stale until its hosting object changes for some other reason.
- **A new `AttributePriorityContext` construction site**: build the graph through the factory and attach it, or contributor re-election there will re-flow derived mappings as ordinary ones with no Metaverse view.
- **Reference inputs** ([#1861](https://github.com/TetronIO/JIM/issues/1861)): references resolve after the per-object tail, so a derived flow would read the previous reference; lifting the save-time refusal needs the level loop moved after reference resolution, not just a validator change.

### 3f. SCIM 2.0 Service Provider (#124)

Identity providers push Users and Groups to JIM over SCIM 2.0, each into a Connected System using the **JIM SCIM 2.0 Service Provider Connector**. The design and its decisions (D1 to D19) are in [`plans/done/SCIM_SERVER_DESIGN.md`](plans/done/SCIM_SERVER_DESIGN.md); public documentation: [JIM SCIM 2.0 Service Provider Connector](../docs/connectors/jim-scim-service-provider-connector.md).

**One boundary.** At request time, JIM.Web authenticates and validates each request and applies it to a JIM-owned **SCIM store** in PostgreSQL, answering from the store at once; nothing at request time touches a Connector Space, the Metaverse or the Worker. Scheduled Full Import and Delta Import Run Profiles then import the store through the Service Provider Connector, and Delta Synchronisation and Export carry the changes on, as for any other source. The Worker therefore stays the only writer of every Connector Space, and inbound latency is the Schedule's interval.

- **Request pipeline** (`src/JIM.Web/Scim/`): `/scim/v2/{connectedSystemId}` sits outside the `/api` pipeline, so each `/api` stage has a `/scim` counterpart. In `Program.cs`, `ScimExceptionMiddleware` (SCIM-shaped errors), `ScimFeatureGateMiddleware` (404 while the flag is off, as though the route did not exist) and `ScimSecureTransportMiddleware` (403 over a connection JIM cannot confirm is encrypted, outside Development) all run before authentication reads a key. Rate limiting partitions SCIM requests per Connected System rather than per key (`RateLimitPartitionResolver`), so the two keys of a rotation share one budget. An unknown `/scim` path is a SCIM 404, never the portal's page.
- **Scoped API keys** (`SecurityServer`): the only credential `/scim` accepts is an API key scoped to that one Connected System, sent as `Authorization: Bearer jim_ak_...`. A scoped key carries no role claims, `ApiKeyAuthenticationHandler` refuses it on any other path, and `ScimConnectedSystemScopeHandler` refuses an unscoped key on `/scim` however privileged. At most two are active per Connected System (`MaximumActiveScopedApiKeys`), for overlap rotation, and expiry is mandatory: 365 days by default, 730 at most.
- **The store and its writes** (`ScimServer` in JIM.Application, `ScimStoreRepository` in JIM.PostgresData): every write goes through `ScimServer`, which applies the Connected System's stored resource type and schema definitions (D18), so User, Group and any custom resource type are served by the same code. PATCH, filtering, ETags and the discovery documents come from `JIM.Scim`'s server primitives, the inverse of what the Client Connector builds. A pushed `password` is refused with `400` before anything touches the store, and the store has no password column (D5).
- **The journal** (D17): every accepted write records, in the same transaction, one row per resource: change sequence, operation, the changed and ignored attributes by name (never values), the key and the client address. It is change history, so `History.RetentionPeriod` governs it. `ScimRequestTallyBuffer` and `ScimRequestTallyFlusher` add a summary Activity per Connected System, key and 15-minute window, counting creates, updates, deletes and refusals, and a Connected System Object's change history lists the requests behind each imported change, found from the import's recorded read range.
- **The Connector** (`JIM.Connectors/SCIM/ServiceProvider/ScimServiceProviderConnector`): implements `IConnectorScimResourceStoreAware`, so JIM hands it the Connected System's store before it opens an import or reads the schema; it calls nothing out and has no connection settings. A Delta Import reads the store's change feed from its watermark (`IConnectorImportWatermark` describes it on the Activity, and removes it when the Connector Space is cleared), and a Full Import can rebuild a cleared Connector Space from the store with nothing re-sent.

**How to extend it**: a change to what a request may do belongs in `ScimServer` (the one write path) and its tests; a change to the wire format belongs in `JIM.Scim`, where the client and the server share it. Integration Scenario 029 (`Scenario-029-ScimRoundTrip`) is the acceptance test: one JIM provisions its own endpoint through the SCIM 2.0 Client Connector over HTTPS and imports what arrives. Run it for any change on this path.

### 3g. Exchange Recipients (#2021)

The LDAP Connector makes the Active Directory objects it provisions Exchange recipients (mailboxes, mail users, mail contacts and mail-enabled groups) when its **Manage Exchange recipients** setting is ticked. The design and its decisions are in [`plans/done/EXCHANGE_MAILBOX_PROVISIONING.md`](plans/done/EXCHANGE_MAILBOX_PROVISIONING.md); public documentation: [LDAP Connector Exchange Recipients](../docs/connectors/jim-ldap-connector-exchange.md).

**Declared, not commanded.** A Synchronisation Rule declares what an account should be in Exchange by flowing the connector-defined Exchange attributes (`ExchangeRecipientAttributes`), which never reach the directory: the export strips them and stages a `PendingExchangeChange` carrying the declared state, and the import derives them back from the directory (`msExchRecipientTypeDetails` and friends). Exchange's own stamps are discovered read-only, so no Attribute Flow can write them directly.

- **Staging** (`ExportExecutionServer`): every calls-based export stages the Exchange change for an object it wrote, with the domain controller it wrote to (`ConnectedSystemExportResult.DirectoryServer`), so Exchange reads the account where it was just created. One queued change per account: a newer declaration replaces an undelivered one rather than queueing behind it.
- **Delivery** (`JIM.Worker/ExchangeDeliveryService`): a third `BackgroundService` in the Worker, on the shared `DeliveryService` hosting and `DeliveryScheduler` loop that password delivery uses (3b), reporting under `JimService.WorkerExchange` so Service Health can tell it apart. A lane opens one Exchange session per Connected System and converges each claimed change through `IConnectorExchangeRecipients.ConvergeAsync`, which reads first and does only what is missing. Failures are classified, never thrown: an unreachable server backs off (2, 4, 8 ... 60 minutes) and parks after 24 hours, while a refusal Exchange gives for this change parks it at once. Unticking **Manage Exchange recipients** holds the system's queue (the Held state) without discarding it.
- **Surfaces**: the Operations page's Exchange tab, `/api/v1/exchange`, and `Get-JIMPendingExchangeChange` / `Resume-JIMPendingExchangeChange` read and retry the queue; a change cannot be cancelled, only replaced by a new declaration.

**The remoting library's boundary.** Exchange is reached through `Tetron.PowerShellRemoting`, JIM's own PowerShell Remoting Protocol client over WinRM with Kerberos message encryption (`HTTP-Kerberos-session-encrypted`), built because the stock WSMan client is Windows-only. It knows nothing of JIM: it references no `JIM.*` assembly (`LibraryBoundaryTests` fails the build if one appears), takes its configuration as plain options (`RemoteSessionOptions`), and reports failures as `RemoteFailure` values rather than domain outcomes. Everything JIM-specific sits on the LDAP Connector's side of that line: which cmdlets to run (`LdapExchangeConvergePlanner`), how a failure maps to an outcome (`LdapExchangeFailureClassifier`), and the per-process `krb5.conf` (`ExchangeKerberosConfiguration`, D8), which the web process needs as well as the Worker because saving the settings signs in to Exchange to check them. Keep it that way: a change that needs a JIM type in the library belongs in the Connector instead.

### 3h. Several Export Rules per Account (#2826)

Several export Synchronisation Rules may cover one Connected System Object, each writing its own attributes. The plan and PRD are `engineering/plans/done/SEVERAL_EXPORT_RULES_PER_OBJECT.md` and `engineering/prd/done/PRD_SEVERAL_EXPORT_RULES_PER_OBJECT.md`.

- **Staging groups.** `SyncEngine.PlanExportGroups` groups a Metaverse Object's in-scope export rules by (Connected System, Object Type). The lead is the managing rule (`SyncEngine.ManagingExportRuleId`: the join's rule when the join was made by an export rule), else the lowest-id provisioning rule, else the lowest id; the rest follow by id. `ExportEvaluationServer.EvaluateExportRulesWithNoNetChangeDetectionAsync` stages a group's rules in that order into one Pending Export (`IX_PendingExports_ConnectedSystemObjectId_Unique` allows one per object), so an add-on rule's changes join the lead's Create. Each change carries its `SyncRuleId`.
- **Clashes.** An enabled mapping target written by more than one rule of a group is in `ExportGroupPlan.ClashedAttributeIds`: neither rule stages it, drift corrects neither, and one `ExportRuleOverlap` item names the attributes (`SyncMessages.ExportRuleAttributeClash`). Precedence between rules writing one attribute is #2827.
- **The coverage record.** `ExportRuleCoverages` (`ExportRuleCoverage`, composite key, cascading from the Connected System Object and the rule) lists the rules covering an account besides its managing rule; for an import-joined account, every covering export rule. It is live data. `RecordExportRuleCoverage` diffs it against the group each evaluation; a start whose rule has `CoverageRecordedAt` set stages with `stageEveryMapping` (an Update that selects mappings as a Create would, still trimmed by no-net-change detection). The page flush writes starts and ends after provisioning objects exist (`SyncTaskProcessorBase.FlushPendingExportOperationsAsync`); a recall evaluation and a cache with `Coverage` unloaded record nothing. A disabled rule is not in the cache, so its rows are left alone.
- **The baseline.** Rules from before the record have `CoverageRecordedAt` null and record coverage silently. `Worker.PerformExportRuleCoverageBaselineAsync` calls `ExportEvaluationServer.AdvanceExportRuleCoverageBaselineAsync` once per idle tick, a page of 500 accounts at a time (keyset over the Connected System Object id, cursor held in memory), then stamps the rule with `MarkSyncRuleCoverageRecordedAsync` (no Activity, no change history, `LastUpdated` untouched). New export rules are stamped at creation in `CreateOrUpdateSyncRuleAsync`.
- **Recall.** A rule's `OutboundOutOfScopeAction` (`RecallValues` by default) decides what happens to what it wrote when it stops covering an account that stays. `ExportEvaluationServer.PlanExportRuleRecalls`, shared by the run and the synchronisation preview, finds the departures: an add-on rule the coverage record lists that no longer covers the account (only once its `CoverageRecordedAt` is set), and the managing rule an account is handed over from. `SyncEngine.PlanExportRuleRecall` builds one clearing change per attribute (an all-null Update, or a RemoveAll for a multi-valued one), skipping `RecallCanClear` failures (anchor, naming, create-only, Initial Export Only, connector-defined), attributes another covering rule writes, and attributes the account holds no value for. The clears merge into the account's Pending Export and are reported as `ExportRuleValuesRecalled`. Deleting a rule (`DeleteSyncRuleWorkerTask`, export branch) or removing a mapping (`RecallExportMappingValuesWorkerTask`) runs `ConnectedSystemServer.RecallExportRuleValuesAsync` over the rule's coverage record; those clears carry no `SyncRuleId`, since the rule or mapping no longer has authority and `SelectQueuedChangesWithoutAuthority` would withdraw them before export.
- **Drift.** `DriftDetectionService.EvaluateDrift` takes every enabled export rule into the system (`coveringExportRules`) to find clashes, including those with rules that do not enforce; each enforcing rule then corrects its own unclashed attributes, and `CreateCorrectiveExports` builds one Pending Export per object.

### 4. Architecture Diagrams

JIM's architecture is documented with C4 model diagrams (System Context, Container, Component levels) on the [architecture docs page](developer/architecture.md).

**How they are authored**:
- **All C4 views** (System Context, Containers, and the Application Layer, Web Application, Worker, Connectors and Scheduler component views) are hand-authored inline SVGs under `docs/assets/diagrams/`, themed by the site stylesheet. Authoring conventions live in `docs/CLAUDE.md` (Concept Diagrams); the visual language (tokens, geometry, motion) is defined in `engineering/DESIGN.md` > Diagrams.
- **The runtime process diagrams** under `engineering/developer/diagrams/` remain Mermaid: they are dense, change with the code, and are viewable directly in GitHub and IDEs.
- **The GitHub README embeds** are self-contained light/dark exports under `.github/diagrams/`, generated by `pwsh ./scripts/Export-ReadmeDiagrams.ps1`; regenerate them whenever the source SVGs or the diagram tokens in `custom.css` change.

**Keeping Diagrams Up to Date**: When making architectural changes (new containers, components, connectors, or significant restructuring), update the affected SVG or Mermaid diagrams in the same PR as the code change.

### 5. Process Diagrams

Detailed Mermaid diagrams document the runtime behaviour of JIM's synchronisation engine, worker, and scheduler. These are viewable directly in GitHub, VS Code, or any Mermaid-compatible markdown renderer.

**Synchronisation**:
- [Full Sync CSO Processing](developer/diagrams/FULL_SYNC_CSO_PROCESSING.md): Core per-CSO decision tree (scoping, join, projection, Attribute Flow, drift detection)
- [Delta Sync Flow](developer/diagrams/DELTA_SYNC_FLOW.md): How delta sync differs from full sync (watermark, early exit, CSO selection)
- [Full Import Flow](developer/diagrams/FULL_IMPORT_FLOW.md): Object import, duplicate detection, deletion detection, Pending Export reconciliation

**Export**:
- [Export Execution Flow](developer/diagrams/EXPORT_EXECUTION_FLOW.md): Batching, parallelism, deferred reference resolution, failed exports attempted again at every run
- [Pending Export Lifecycle](developer/diagrams/PENDING_EXPORT_LIFECYCLE.md): Full lifecycle from creation through execution to confirmation

**Worker and Scheduling**:
- [Worker Task Lifecycle](developer/diagrams/WORKER_TASK_LIFECYCLE.md): Polling, dispatch, heartbeat, cancellation, SafeFailActivityAsync fallback
- [Schedule Execution Lifecycle](developer/diagrams/SCHEDULE_EXECUTION_LIFECYCLE.md): Step groups, worker-driven advancement, recovery mechanisms

**Supporting Concepts**:
- [Connector Lifecycle](developer/diagrams/CONNECTOR_LIFECYCLE.md): Interface hierarchy, resolution, import/export open/close lifecycles
- [Activity and RPEI Flow](developer/diagrams/ACTIVITY_AND_RPEI_FLOW.md): Activity creation, RPEI accumulation, status determination
- [Causality Reference](CAUSALITY_REFERENCE.md): every `CausalEdgeType`, `CausalReasonCode`, sync outcome and RPEI error member, with its ordinal, meaning, producing type and portal rendering
- [MVO Deletion and Grace Period](developer/diagrams/MVO_DELETION_AND_GRACE_PERIOD.md): Deletion rules, grace periods, housekeeping cleanup

## Technology Stack

### Core Technologies (Required)
- **.NET 10.0**: All projects target `net10.0`
- **C# 14**: Language features, nullable reference types enabled
- **ASP.NET Core**: Web framework for Blazor and API
- **Entity Framework Core 10.0**: ORM for data persistence
- **PostgreSQL 18**: Primary database (via Npgsql)

### UI & Frontend
- **Blazor Server**: Interactive web UI with SignalR
- **MudBlazor 9.x**: Material Design component library
- **Razor Pages**: Server-side rendering

### Authentication & Security
- **OpenID Connect (OIDC)**: SSO authentication (required)
- **PKCE**: Enhanced auth flow security
- **Cookie Authentication**: Session management
- **Bearer tokens on the API**: SSO access tokens (JWT, validated against the identity provider's published keys) and JIM API keys (`jim_ak_...`) are both sent as `Authorization: Bearer`; `X-API-Key` is not accepted (#2088)
- **Claims-based Authorisation**: Role-based access control from metaverse

**Rule**: No local authentication. SSO/OIDC required for all deployments.

### Infrastructure
- **Docker**: Container platform
- **Docker Compose**: Multi-service orchestration
- **Podman**: The second supported runtime, for hosts where Red Hat's container engine is the one permitted
- **Serilog**: Structured logging
- **GitHub Actions**: CI/CD

#### Deployment: two runtimes, one set of images

JIM's images are runtime-neutral, and each production deployment is defined twice, by hand, for its runtime:

| | Docker | Podman |
|---|---|---|
| Definition | `docker-compose.yml` + `deploy/docker-compose.production.yml` | `deploy/podman/`: pod files run by `podman kube play`, and Quadlet units that run them under systemd |
| Settings | `.env` | `jim-config.yaml`, a ConfigMap with the same names |
| Secrets | `.env` (root-only) | Podman secrets `jim-secrets` and `jim-tls`, referenced by `secretKeyRef` and a `secret` volume |
| Supervision | The Docker daemon (`restart:` policies) | systemd, through Quadlet `.kube` units; rootful by default, rootless under a `jim` account with `--rootless` |
| Bundled database host name | `jim.database` | `jim-database` |

Rules that keep the two in step:

- **Services must not depend on start-up order.** A pod starts all its containers at once, so every service waits for the database itself (`JimApplication.WaitForDatabaseAsync`), and `jim.web` and `jim.scheduler` wait for readiness.
- **Health checks mean liveness on Podman.** Podman 5 restarts a container whose liveness probe fails (Docker only reports it), so the pod file's liveness probes ask only whether a service is hung, behind startup probes that allow any start-up time. A long start-up step must keep its health heartbeat fresh (`HealthcheckFile.KeepFreshWhileAsync`), or Podman kills it part-way.
- **A setting added to the compose files needs adding to the pod file.** Hardening, environment, mounts and volumes should match; `docker-compose.yml` stays the single source of the PostgreSQL image, which `scripts/Build-PodmanFiles.ps1` renders into the pod files at release.
- **Nothing is mounted under `/run/secrets`.** On RHEL, Podman mounts a read-only `/run/secrets` of its own into every container, so JIM's certificate is at `/run/jim-tls` on both runtimes.

See [Running on Podman](../docs/administration/podman.md) for the operator's view, and the [Podman support plan](plans/done/PODMAN_SUPPORT.md) for the decisions behind the design.

### Testing
- **NUnit**: Unit testing framework
- **Moq**: Mocking framework
- **bUnit**: Blazor component testing (`test/JIM.Web.Tests/`)
- **coverlet**: Code coverage

## Development Guidelines

### 1. Project Organisation
When adding functionality:
- **Domain models**: Add to `src/JIM.Models/Models/`
- **DTOs**: Add to appropriate `DTOs/` subdirectories
- **Business logic**: Add to `src/JIM.Application/Servers/` or extend existing servers
- **Data access**: Add to `src/JIM.PostgresData/` repository classes
- **API endpoints**: Add to `src/JIM.Web/Controllers/Api/`
- **API models/DTOs**: Add to `src/JIM.Web/Models/Api/`
- **UI pages**: Add to `src/JIM.Web/Pages/`
- **Connectors**: Create new project or extend `src/JIM.Connectors/`

### 2. Coding Conventions
Use the en-GB region for spellings and formats.

**C# Standards**:
```csharp
// Nullable reference types enabled - use null-forgiving or null-conditional operators
public string? OptionalProperty { get; set; }
public string RequiredProperty { get; set; } = string.Empty;

// Implicit usings enabled - avoid redundant using statements
// Use dependency injection for all services
public class MyServer
{
    private readonly IRepository _repository;

    public MyServer(IRepository repository)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    }
}

// Use descriptive names, avoid abbreviations
// Good: ConnectedSystemServer, MetaverseObject
// Bad: CSSrv, MVObj
```

**Async/Await**:
```csharp
// All I/O operations must be async
public async Task<MetaverseObject> GetObjectAsync(Guid id)
{
    return await _repository.Metaverse.GetObjectAsync(id);
}
```

**Error Handling**:
```csharp
// Log errors with Serilog, provide context
try
{
    await ProcessSync();
}
catch (Exception ex)
{
    Log.Error(ex, "Synchronisation failed for {SystemId}", systemId);
    throw; // Re-throw unless handled
}
```

**GUID/UUID Handling**:

JIM exchanges identifiers with external systems that may use different binary representations (Microsoft GUID vs RFC 4122 UUID). Follow these rules to prevent identifier corruption:

```csharp
// SAFE: String-based exchange (preferred for all external interfaces)
var guid = Guid.TryParse(externalValue, out var parsed) ? parsed : (Guid?)null;
var canonical = guid.ToString("D"); // Standard hyphenated format

// SAFE: AD/Samba objectGUID - uses Microsoft byte order, matches .NET Guid
var objectGuid = new Guid(adBinaryBytes); // Only for AD/Samba LDAP attributes

// UNSAFE: Unknown-source binary bytes - may be RFC 4122 (different byte order)
var guid = new Guid(unknownBytes); // DO NOT do this without knowing the source
```

Rules:
- **Always use `Guid.TryParse()` in production code** - never `Guid.Parse()` for external input
- **Always use string format for API contracts** - JSON, CSV, and REST APIs exchange GUIDs as strings
- **Never construct `new Guid(byte[])` without documenting the source byte order** - AD uses Microsoft order, most non-Microsoft systems use RFC 4122
- **Never compare raw byte arrays from different sources** - parse to `Guid` first, then compare
- **Use `Guid.ToByteArray()` only for Microsoft-format targets** (AD, SQL Server) - RFC 4122 systems need byte-swapped first 3 components

For full details and connector-specific guidance, see [`engineering/plans/done/GUID_UUID_HANDLING.md`](plans/done/GUID_UUID_HANDLING.md).

### 3. Database & Migrations

**Entity Framework Core**:
- Use Fluent API for complex configurations in `JimDbContext`
- Create migrations for schema changes: `dotnet ef migrations add MigrationName`
- Test migrations on PostgreSQL 18
- Use repository pattern, never access DbContext directly from application layer

> **CRITICAL: NEVER flatten, squash, delete, or reset EF Core migrations.**
>
> JIM is deployed in production environments. EF Core tracks applied migrations by name in the `__EFMigrationsHistory` table. If existing migrations are removed and replaced with a new combined migration, EF will not recognise it as already applied, will attempt to re-create all tables, and **will fail on every deployed instance**. Migrations are append-only; once committed to `main`, they are permanent. The only permitted operations are adding new migrations and, in rare cases, reverting the most recent migration on a feature branch before merge.

**Performance**:
- All EF Core queries default to `AsNoTracking`; `QueryTrackingBehavior.NoTracking` is configured on the shared `JimDbContext`. Read-only paths are fast and allocation-light without any per-query `.AsNoTracking()` call (#484).
- Write paths must explicitly opt in to change tracking via the `withChangeTracking: true` parameter on repository read methods, or by using `AsTracking()` on the underlying query. The worker and sync engine rely on this; forgetting to opt in on a write path results in entities not being persisted.
- Batch operations where possible
- Index frequently queried columns
- For high-throughput worker hot paths (per-page flushes, cross-page resolution, bulk inserts), prefer raw Npgsql over EF Core projection. See [`src/CLAUDE.md`](../src/CLAUDE.md) under "Worker Hot Path - Raw SQL Over EF Projection".

### 4. Dependency Injection

**Service Registration** (in `Program.cs` or startup):
```csharp
// Scoped for per-request instances
builder.Services.AddScoped<IRepository, PostgresDataRepository>();
builder.Services.AddScoped<JimApplication>();

// Transient for stateless services
builder.Services.AddTransient<IConnector, LdapConnector>();

// Singleton for shared state (use sparingly)
builder.Services.AddSingleton<IConfiguration>(configuration);
```

**Rule**: Prefer constructor injection. Avoid service locator pattern.

### 5. API Development

**Controllers**:
- Inherit from `ControllerBase`
- Use versioned attribute routing: `[Route("api/v{version:apiVersion}/[controller]")]`
- Add `[ApiVersion("1.0")]` to mark controller version
- Return `ActionResult<T>` for typed responses
- Use DTOs for request/response bodies
- Add XML comments for OpenAPI documentation

**Example**:
```csharp
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/[controller]")]
public class MetaverseController : ControllerBase
{
    /// <summary>
    /// Gets a Metaverse Object by ID
    /// </summary>
    [HttpGet("{id}")]
    [ProducesResponseType(typeof(MetaverseObjectDto), 200)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<MetaverseObjectDto>> GetObject(Guid id)
    {
        var obj = await _app.Metaverse.GetObjectAsync(id);
        return obj == null ? NotFound() : Ok(obj);
    }
}
```

**API Versioning**:
- All endpoints are versioned using URL path (e.g., `/api/v1/certificates`)
- Current version: **1.0**
- Default version assumed if not specified in request
- Responses include `api-supported-versions` header
- To add v2: Create new methods/controllers with `[ApiVersion("2.0")]` and `[MapToApiVersion("2.0")]`
- Deprecate old versions: Add `[ApiVersion("1.0", Deprecated = true)]`

### 6. Blazor Development

**Component Structure**:
- Use code-behind pattern for complex components
- Inject services via `@inject` or constructor
- Use MudBlazor components for consistency
- Follow Blazor lifecycle methods

**Tabs**:
- Use `<NavigableMudTabs>` instead of `<MudTabs>` for all top-level page tabs. This wrapper component syncs the active tab with a `?t=slug` query string parameter, enabling browser back/forward navigation between tabs. It is a drop-in replacement; it accepts the same parameters as `MudTabs` (including `Header`, `@bind-ActivePanelIndex`, etc.)
- Plain `<MudTabs>` is still appropriate for tabs inside dialogs or nested sub-tabs within a parent tab, where URL navigation is not needed

**State Management**:
- Use cascading parameters for shared state
- Avoid static state
- Leverage SignalR for real-time updates

### 7. Background Processing

**Worker Architecture** (redesigned in #394):

The Worker separates pure domain logic from I/O via two core interfaces:

- **`ISyncEngine`**: stateless domain engine (31 methods: projection, Attribute Flow and contribution recall, out-of-scope and Metaverse Object deletion decisions, outbound staging and Pending Export merging, export matching rule selection, Pending Export confirmation, etc.). Zero I/O dependencies; receives all data as parameters and returns results. Unit-testable without mocks. Sync Preview (#288) evaluates through the same engine, which is what keeps a preview faithful to a real run.
- **`ISyncRepository`**: ~290-method data access boundary. Production implementation: `JIM.PostgresData.Repositories.SyncRepository`. Test implementation: `JIM.InMemoryData.SyncRepository`.

**Dependency Injection**: The Worker and Scheduler use `IJimApplicationFactory` and `IConnectorFactory` for per-task context isolation. Each dispatched task gets its own DI scope with independent `DbContext` and connector instances. `JimApplicationFactory.Create()` resolves every instance from a DI scope of its own and disposing the instance disposes that scope (#2115): the factory is a singleton, and resolving from the root provider kept every `JimApplication`, repository and `DbContext` it ever created alive until the process exited, in JIM.Web as much as the Worker. Always dispose what `Create()` returns (`using var jim = ...`).

**Synchronisation paging order** (#2492): a Full or Delta Synchronisation hands out Connected System Object pages one Object Type at a time, in dependency order (`SyncObjectTypeOrdering.Compute` from the active Synchronisation Rules' mapped reference attributes, paged by `TypeOrderedCsoPager` with a keyset cursor per type over the `(ConnectedSystemId, TypeId, Id)` index), then sweeps every type once more for objects created while the run was in flight. The sweep reads its selection as ids and loads in full only the ids the type walks did not hand out (#2861), so an initial load, where every object was created inside the sweep's clock-skew margin, loads nothing twice. Referenced types come first, so a group's members are already projected or joined when its page arrives and resolve in the page loop; the cross-page reference step is left with references within one type (managers, nested groups), which Scenario 032 exercises end to end. The order is logged at run start.

**Task batching** (#2556): the Worker takes the first queued task on its own, or, where it belongs to a parallel Schedule step, every queued task of that same step (`TaskingRepository.GetNextWorkerTasksToProcessAsync`). Nothing queued behind the step joins its batch, so a hand-queued run never runs alongside a Schedule's run of the same Connected System. The Operations page's Activity tab describes the queue by the same rule (`QueueRunSlot`); change both together.

**Memory guard** (#2487): every service's heartbeat records its process memory and the memory it can draw on (`HostMemoryProbe`: the cgroup limit where one is set, otherwise `/proc/meminfo`), and Service Health reports `MemoryLow` (Degraded) at 85% in use. While tasks run, the Worker reads memory every second (`Worker.GuardMemoryAsync`, deciding through `WorkerMemoryGuard` on the thresholds in `MemoryPressure`): it notes a warning for each running task's Activity at 85%; at 92%, when the Worker holds most of what is in use, it cancels the running tasks and fails their Activities with the figures and the remedy; if they have not stopped 30 seconds later, or memory reaches 97%, it records why on each Activity and ends the process for the container to restart. Startup recovery logs at Error, and says the Worker most likely ran out of memory when its last heartbeat showed memory low. How the stop interacts with in-flight work is in [`CANCELLATION_SAFETY.md`](CANCELLATION_SAFETY.md).

**Bulk Write Performance**:
- **`ParallelBatchWriter`**: splits bulk writes across N concurrent PostgreSQL connections
- **COPY binary protocol**: used for high-volume inserts (CSO creates, MVO creates, RPEIs, sync outcomes) via Npgsql's binary COPY API
- **Time-ordered ids for rows JIM writes itself** (#2669, #2807, #2929): the raw SQL writers, and the code that builds their rows with an id already set, take every id from `TimeOrderedIds` (`JIM.Models.Utility`), so each insert lands on the growing end of the primary key and of each child table's index on its parent's id rather than on a random, usually cold, page of each. That covers Connected System Objects and Metaverse Objects with their values, Pending Exports with their changes, change records, Run Profile Execution Items with their outcomes and match candidates, causal edges, Activity phases, and queued password and Exchange changes. Rows EF Core writes get version 7 ids from the provider. Values that must stay unguessable (API key ids) or that are not row ids keep `Guid.NewGuid()` behind a `// random-id:` comment, which `TimeOrderedIdConventionTests` enforces; see `src/CLAUDE.md`, "Row Ids Set in Code Are Time-Ordered". `TimeOrderedIdCopyBenchmarkDatabaseTests` measures the difference on a large value table: about a third fewer buffers read and written, and less write-ahead log, with only two of the five indexes a text value touches keyed on an id.
- **Metaverse Object writes are raw SQL, not EF `SaveChangesAsync`**: both creates and updates persist through the direct-SQL path (`SyncRepository.MvoOperations`), keyed by the immutable `Id`. Updates deliberately carry **no `xmin` optimistic-concurrency predicate**: during a sync the worker is the sole writer of the metaverse, so keying on `Id` is correct and the xmin check only introduced spurious `DbUpdateConcurrencyException`s when an object created earlier in the run (attached to the tracker without its store-generated xmin) was updated later in the same run. Optimistic concurrency via `xmin` remains in force for the EF-tracked write paths where a concurrent writer genuinely exists (admin portal / REST API edits). The update path detaches the persisted graph afterwards so no later `SaveChangesAsync` in the same page flush re-issues the write.

**Task Processing**:
- Poll task queue from database
- Process tasks via specific processors (SyncImportTaskProcessor, SyncExportTaskProcessor, etc.)
- Update task status and activity log
- Handle errors gracefully, log failures
- Support parallel task execution: schedule steps with `ExecutionMode = Parallel` are dispatched concurrently via `Task.WhenAll`, each with its own DI scope

**Export Parallelism** (two independent axes):
- **LDAP Connector Pipelining** (`Export Concurrency` connector setting, 1-16): Multiple LDAP operations execute concurrently within a single export batch using `SemaphoreSlim`-based throttling and async APM wrappers (`LdapConnectionExtensions.SendRequestAsync`)
- **Parallel Batch Processing** (`MaxExportParallelism` per-Connected System, 1-16): Multiple export batches process concurrently with separate `IRepository` and `IConnector` instances per batch. Gated by `SupportsParallelExport` connector capability

**Rule**: All long-running operations should be queued as WorkerTasks, not executed synchronously in web requests.

### 8. Performance Diagnostics

JIM includes a built-in performance diagnostics infrastructure for measuring operation timings during sync operations. This uses `System.Diagnostics.ActivitySource` under the hood (the .NET OpenTelemetry-compatible API) but wraps it with JIM-specific terminology to avoid confusion with JIM's `Activity` class (used for audit/task tracking).

**Key Components** (in `src/JIM.Application/Diagnostics/`):

| Class | Purpose |
|-------|---------|
| `OperationSpan` | Wrapper around `System.Diagnostics.Activity` representing a timed operation |
| `DiagnosticSource` | Wrapper around `ActivitySource` for creating spans |
| `DiagnosticListener` | Logs span completions to Serilog with timing information |
| `Diagnostics` | Static entry point with pre-configured sources (Sync, Database, Connector, Expression) |

**Using Diagnostics in Code**:

```csharp
using JIM.Application.Diagnostics;

// Start a span for an operation
using var span = Diagnostics.Sync.StartSpan("FullImport");
span.SetTag("connectedSystemId", connectedSystem.Id);

try
{
    // Nested operations create child spans automatically
    using var pageSpan = Diagnostics.Sync.StartSpan("ImportPage");
    pageSpan.SetTag("pageNumber", pageNumber);

    await ProcessPageAsync();

    pageSpan.SetSuccess();
}
catch (Exception ex)
{
    span.SetError(ex);
    throw;
}

span.SetSuccess();
```

**Available Diagnostic Sources**:
- `Diagnostics.Sync` - Sync operations (import, sync, export)
- `Diagnostics.Database` - Database operations
- `Diagnostics.Connector` - Connector operations
- `Diagnostics.Expression` - Expression evaluation

**Enabling Diagnostics**:

Diagnostics are enabled automatically in:
- **Worker Service** (`src/JIM.Worker/Worker.cs`) - 100ms slow operation threshold
- **Unit Tests** (`GlobalTestSetup.cs` in test projects) - 50ms slow operation threshold

To enable manually:
```csharp
using var listener = Diagnostics.EnableLogging(slowOperationThresholdMs: 100);
// Operations logged to Serilog
```

**Viewing Diagnostic Output**:
- In Docker: `docker logs jim.worker` - Look for "DiagnosticListener:" entries
- In Tests: Run with verbose output to see timing in test results
- Slow operations (exceeding threshold) are logged at Warning level

**Path to OpenTelemetry**:

The diagnostics infrastructure uses `System.Diagnostics.ActivitySource`, which is the standard .NET API for OpenTelemetry. To export telemetry to external systems (Jaeger, Zipkin, Azure Monitor, etc.), simply add OpenTelemetry exporters - no instrumentation code changes required:

```csharp
// Future: Add OpenTelemetry SDK and configure exporters
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddSource("JIM.Sync", "JIM.Database", "JIM.Connector", "JIM.Expression")
        .AddJaegerExporter());
```

See [GitHub Issue #212](https://github.com/TetronIO/JIM/issues/212) for .NET Aspire evaluation which includes comprehensive observability features.

## Security Considerations

### 1. Authentication
- **OIDC/SSO**: Required for all deployments
- **No local accounts**: Users authenticated via external identity provider
- **Claims mapping**: Map OIDC claims to Metaverse Objects for role assignment
- **API credentials**: SSO access tokens and API keys are both bearer tokens (`Authorization: Bearer`); a key is recognised by its `jim_ak_` prefix. A key scoped to one Connected System (for the SCIM 2.0 Service Provider, 3f above) opens nothing outside `/scim`, and no unscoped key opens `/scim`
- **Signing keys**: IdentityModel's "last known good" configuration is off (`IdentityProviderSigningKeys`), so a token signed by a key the identity provider has retired is refused at once rather than for up to an hour; a token naming a key JIM has not seen triggers one key set refresh and a second validation, at most once per refresh interval, so an unannounced rollover does not fail the first request (#2442)
- **Identity provider trust**: sign-in reaches the identity provider through one back-channel that accepts a chain the operating system trusts, or one a Trusted Certificate marked for sign-in vouches for (`CertificateStoreTrust`, shared with the Connectors); a name mismatch is never waived (#2363)
- **Attribution**: a REST write whose principal carries neither an API key id nor a Metaverse Object id is refused with 401 before it changes anything (`ApiControllerBase.TryGetInitiatorInfo`, #2096)

### 2. Authorisation
- **Role-based**: Use claims-based authorisation in controllers/pages
- **Metaverse-driven**: Roles defined in metaverse, not hardcoded
- **Attribute-based**: Scoping and conditional logic driven by expressions and attribute values

### 3. Input Validation
- Validate all user input (web, API)
- Use DTOs with data annotations
- Sanitise for SQL injection (EF Core parameterises queries)
- Protect against XSS in Blazor components (framework handles by default)

### 4. Log Injection Prevention (Mandatory)
- **ALWAYS** wrap user-controlled `string?` values with `LogSanitiser.Sanitise()` from `JIM.Utilities` before passing them as arguments to any `ILogger` or Serilog log call
- This prevents log injection attacks (CWE-117 / OWASP Log Injection) where malicious input containing newline characters could forge fake log entries
- Integers, GUIDs, enums, and `DateTime` values are inherently safe and do not need wrapping
- `LogSanitiser.Sanitise()` handles null safely; it returns null for null input

```csharp
// BAD - user-controlled string passed directly
_logger.LogInformation("Search query: {Search}", request.Search);

// GOOD - sanitised before logging
_logger.LogInformation("Search query: {Search}", LogSanitiser.Sanitise(request.Search));

// Safe - non-string types don't need wrapping
_logger.LogInformation("Page: {Page}, Id: {Id}", page, objectId);
```

### 5. Secrets Management
- **Environment variables**: All secrets configured via `.env` file (gitignored)
- **No hardcoded secrets**: Never commit credentials, connection strings, API keys
- **Container runtime secrets**: Docker Compose file secrets hold the TLS pair in production; on Podman, the Podman secret store holds every secret

### 6. Commit Signing (Mandatory)

All commits to JIM must be cryptographically signed. Signed commits are the foundation of verifiable code provenance: they cryptographically attribute each commit to a specific identity, which is the first line of defence against compromised credentials, malicious merges, and accidental contributions from an unintended identity.

**Policy:**
- Every commit on every branch must be signed.
- The signing key must be one of: an SSH key registered as a *signing key* on GitHub, a GPG key registered on GitHub, or (inside a Codespace) the built-in `gh-gpgsign` helper.
- The pre-commit hook at `.githooks/pre-commit` enforces this at commit time. The branch protection ruleset on `main` (see section 7 below) additionally enforces `required_signatures` server-side, so unsigned commits are rejected at push/merge time even if the local hook is bypassed.

**Setup in a devcontainer (automated):**

The devcontainer setup script (`.devcontainer/setup.sh`) configures signing automatically during container creation. It detects the environment and does the right thing:

- **In a GitHub Codespace**: uses the built-in `gh-gpgsign` helper, which signs via the GitHub API. No local key management required: GitHub signs and verifies your commits automatically. The one prerequisite is a single, account-wide, one-time toggle: enable **GPG verification** at github.com/settings/codespaces and allow this repository (or all repositories). **Do this before you create the codespace** and it just works. Without it, the API refuses to sign with `Current user GPG signing disabled`; and because the capability is minted into the codespace token at startup, enabling it on an already-running codespace requires a Stop/Start (or rebuild) to take effect. The setup script (and every attach) probes signing and prints these recovery steps if the capability is missing.
  - **Author email is forced to your `@users.noreply.github.com` address** inside a Codespace. This keeps personal email addresses out of commit history (a privacy-first policy) and is also required for signing: gh-gpgsign signs via the GitHub API, which rejects a personal author email with `403 | Author is invalid` whenever your account has *Keep my email address private* enabled. The setup script derives the address from your authenticated `gh` session and sets it at `--global` scope, overriding whatever Codespaces seeded into the system `/etc/gitconfig`. Local devcontainers are unaffected: they sign via a forwarded SSH agent and keep your real host email.
- **In a local devcontainer**: uses the host machine's SSH agent via forwarding. Your private SSH key never enters the container; only the public identity is referenced.

If signing is not successfully configured at container creation, the setup script prints a prominent warning with recovery steps. At any time, you can re-run the signing configuration via `jim-setup-signing` or inspect the current state via `jim-signing-status`.

**Host-side prerequisites (for local devcontainers):**

SSH agent forwarding only works if the host machine has an SSH agent running with your key loaded. This is per-OS:

- **macOS**: the agent runs at login but is launchd-managed and **starts empty after every reboot**. `ssh-add --apple-use-keychain ~/.ssh/id_ed25519` on its own only loads the key for the current session; what makes it survive a restart is storing the passphrase in the login Keychain *and* telling ssh to reload from it. Do both, once:
  ```bash
  ssh-add --apple-use-keychain ~/.ssh/id_ed25519    # stores the passphrase in the Keychain
  ```
  ```
  # ~/.ssh/config
  Host *
    AddKeysToAgent yes
    UseKeychain yes
    IdentityFile ~/.ssh/id_ed25519
  ```
  **Caveat:** `UseKeychain` stores the key's *passphrase*, so a key with no passphrase leaves the Keychain nothing to hold and the agent is empty again after the next reboot. Either give the key a passphrase (`ssh-keygen -p -f ~/.ssh/id_ed25519`) or add a LaunchAgent that runs `ssh-add` at login. Verify with `ssh-add -l`.
- **Linux**: start an agent in your login shell and add your key. A common pattern in `~/.bashrc` or `~/.zshrc`:
  ```bash
  if ! pgrep -u "$USER" ssh-agent >/dev/null; then
      eval "$(ssh-agent -s)"
  fi
  ssh-add -l >/dev/null 2>&1 || ssh-add ~/.ssh/id_ed25519
  ```
  This re-adds the key per login shell, so a passphrase-protected key prompts every time. For unattended persistence use the desktop's own agent (GNOME Keyring and KDE Wallet both unlock at login and hold the passphrase) or the `keychain` package, which reuses one agent across sessions.
- **Windows 11**: the built-in "OpenSSH Authentication Agent" service is present but **disabled by default**. Open `services.msc`, set the service to "Automatic", and start it. Then in PowerShell: `ssh-add $env:USERPROFILE\.ssh\id_ed25519`. Verify with `ssh-add -l`. This genuinely persists across reboots without further configuration: the service stores added keys per-user, encrypted, and reloads them itself, so it needs no Keychain equivalent.

**Whether you need to rebuild the devcontainer depends on which of the two failures you have, and they look identical from inside.** The container is forwarded a *socket*, not the keys, so it reads whatever the host agent holds at the moment it is asked:

```bash
# inside the devcontainer
echo "$SSH_AUTH_SOCK"      # empty, or the path to the forwarded socket
ssh-add -l                 # lists keys, or "The agent has no identities"
```

- **Socket path is empty or the file does not exist**: forwarding itself is not set up, which is decided when the container starts. Load the key on the host, then **rebuild the devcontainer** (Command Palette: *Dev Containers: Rebuild Container*).
- **Socket exists but reports "The agent has no identities"**: forwarding is working and the host agent is simply empty, which is the normal state after a host reboot on macOS and Linux. Run `ssh-add` on the **host** and commit again straight away. **No rebuild is needed**, and rebuilding to fix this wastes several minutes: the running container reads the same socket and sees the key the instant it is added.

Verify after rebuild with `jim-signing-status`. A healthy state shows:
```
  gpg.format:         ssh
  user.signingkey:    key::ssh-ed25519 AAAA...
  commit.gpgsign:     true
  environment:        local devcontainer (or other)
  ssh agent:          forwarded, 1 key(s) loaded
```

**Native Windows checkout (working outside the devcontainer):**

Git Bash's bundled (MSYS) OpenSSH cannot reach the Windows OpenSSH agent's named pipe, so signing must go through the Windows OpenSSH tools instead. With the "OpenSSH Authentication Agent" service running and your key loaded (see the Windows 11 bullet above), configure the clone once:

```bash
git config gpg.format ssh
git config user.signingkey "$USERPROFILE/.ssh/id_ed25519.pub"
git config gpg.ssh.program "C:/Windows/System32/OpenSSH/ssh-keygen.exe"
git config commit.gpgsign true
git config core.hooksPath .githooks
```

Pointing `user.signingkey` at the *public* key makes ssh-keygen sign via the agent, so a passphrase-protected private key never needs decrypting in the shell. The pre-commit hook probes the Windows agent directly when the MSYS `ssh-add` cannot reach it.

**Registering your SSH key as a signing key on GitHub:**

The same physical SSH key can be used for both authentication and signing, but GitHub tracks them as *separate key registrations*. If you have only added your key as an authentication key, commits will be signed but GitHub will display them as "Unverified". To fix:

1. Visit https://github.com/settings/keys
2. Click "New SSH key"
3. Set "Key type" to **Signing Key** (not Authentication Key)
4. Paste the same public key text as your authentication key
5. Save

Commits made with that key will then show as "Verified" on GitHub.

**What the pre-commit hook checks:**

The hook at `.githooks/pre-commit` runs automatically before every `git commit` (once `core.hooksPath=.githooks` is set, which the devcontainer setup script does). It verifies:

1. `commit.gpgsign` is `true`
2. A signing mechanism is currently available (SSH agent with keys, or `gh-gpgsign` in Codespaces)
3. `user.signingkey` is set (for SSH signing)

If any check fails, the hook prints a prominent error with recovery steps and refuses the commit. To bypass the local hook in a genuine emergency: `git commit --no-verify`. This is rarely useful: the `main` ruleset enforces `required_signatures` server-side (see section 7 below), so an unsigned commit is rejected at push/merge time regardless of the local hook.

**Working outside the devcontainer:**

If you work directly against a local clone without the devcontainer (rare), you need to set up signing manually and install the hook:

```bash
git config --local core.hooksPath .githooks
git config --global gpg.format ssh
git config --global user.signingkey "key::$(ssh-add -L | head -1)"
git config --global commit.gpgsign true
git config --global tag.gpgsign true
```

### 7. Branch Protection Ruleset

The `main` branch is protected by the **"Protect Main"** repository ruleset, which enforces the quality and supply chain gates that CI provides. The ruleset ensures that CI is load-bearing: checks cannot be bypassed by merging a red PR or pushing directly to `main`.

**Enforced rules:**

| Rule | Purpose |
|------|---------|
| **Require pull request** | All changes to `main` must land via a PR; direct pushes are blocked. Even emergency fixes go through a PR. |
| **Require status checks to pass** | Every required CI check must pass before merge. See the check list below. |
| **Branches must be up to date** | What merges must have passed every required check against the latest `main`, so CI results reflect the actual merge state (`strict_required_status_checks_policy`). The merge queue is how this is met: see the next row. |
| **Merge queue** | A PR whose checks pass joins the queue, which builds it on a temporary branch on top of the latest `main` and the entries ahead of it, runs every required check again there, and merges it (squash) only if they pass. A queue entry that fails is removed. GitHub treats this run as satisfying the up-to-date rule, so authors need not bring a branch up to date by hand; they merge `main` in only to resolve a conflict. |
| **Require conversation resolution** | All review comment threads must be resolved before merge. |
| **Require signed commits** | Every commit must carry a verified signature (`required_signatures`); unsigned commits are rejected at push/merge time. See section 6 for how each environment signs. |
| **No deletion** | `main` cannot be deleted. |
| **No force-push** | History on `main` cannot be rewritten. |

**Required status checks:**

| Check name | Source | What it validates |
|------------|--------|-------------------|
| `build-and-test` | CI workflow | .NET build, .NET tests, PowerShell Pester tests |
| `discover-base-images` | CI workflow | Production Dockerfile digest-pinning policy |
| `scan-base-images-summary` | CI workflow | Every production JIM image built and scanned clean of fixable HIGH/CRITICAL CVEs (aggregates the `scan-images` matrix legs) |
| `Analyze (actions)` | CodeQL workflow (`.github/workflows/codeql.yml`) | Static analysis of GitHub Actions workflows |
| `Analyze (csharp)` | CodeQL workflow (`.github/workflows/codeql.yml`) | Static analysis of C# code |
| `Analyze (javascript-typescript)` | CodeQL workflow (`.github/workflows/codeql.yml`) | Static analysis of JavaScript/TypeScript code |
| `database-tests` | CI workflow | The `RequiresPostgres` NUnit tier against a real PostgreSQL server |
| `ldaps-tests` | CI workflow | The `RequiresLdaps` NUnit tier against real directory servers over TLS |
| `sql-tls-tests` | CI workflow | The `RequiresSqlTls` NUnit tier against a real Microsoft SQL Server over TLS |
| `deployment-boot` | CI workflow | JIM installed from a release bundle built from the commit, with its own installer, on Docker, rootful Podman and rootless Podman, and what the runtimes run compared (see `engineering/TESTING_STRATEGY.md` > Deployment Boot Tests) |
| `changelog-lint` | Changelog lint workflow (`.github/workflows/changelog-lint.yml`) | Changelog entries, docs coupling for user-facing entries, and PowerShell documentation examples |

`oracle-tls-tests` (the `RequiresOracleTls` NUnit tier against a real Oracle Database TCPS listener) also runs in the CI workflow, on pull requests that change the SQL Connector's certificate trust, but it is not a required check: on any other pull request it finds nothing to test and blocks nothing.

The ruleset itself is the authority; `gh api repos/TetronIO/JIM/rulesets/12062449 --jq '.rules[] | select(.type=="required_status_checks") | .parameters.required_status_checks[].context'` lists what it requires.

**Why `scan-base-images-summary` exists:** the `scan-images` job uses a dynamic matrix generated from the production Dockerfiles, and matrix leg names are unsuitable as required status checks (a leg appears or disappears with the Dockerfiles, and the original base-image matrix embedded digests that changed with every bump). The summary job aggregates all matrix legs into a single stable check name. The name predates the move from scanning base images to scanning the built JIM images and is kept because the ruleset names it.

**Human review:** the required approving review count is currently set to zero. The machine-enforced quality gates (CodeQL static analysis with review comments via the github-code-quality bot, build and test, base image scanning, changelog lint) provide the consistent baseline across all PRs; an AI-assisted review can be requested on demand by commenting `@claude review this PR` (the `.github/workflows/claude.yml` workflow). As the team grows, human reviewer requirements will be layered onto the ruleset without restructuring.

**Bypass actors:** none. No user or automation can bypass the ruleset.

**The up-to-date rule stays on deliberately.** It is one of the controls `engineering/COMPLIANCE_MAPPING.md` claims against the NCSC principle "Protect your code repository". The merge queue makes it cost nothing to keep, so a slow merge is never a reason to propose turning it off; doing so would weaken a stated control and needs the same deliberate decision as any other change to that mapping.

## Testing Expectations

### Test-Driven Development (TDD)

JIM follows TDD as the standard development practice. Tests are written **before** the implementation they cover, not after.

**The Red → Green → Refactor cycle:**

1. **Red**: Write a failing test that describes the expected behaviour. Run it and confirm it fails (not just fails to compile; it must execute and fail the assertion).
2. **Green**: Write the minimum production code needed to make the test pass. Run the test and confirm it is green.
3. **Refactor**: Clean up the implementation and tests without breaking anything.

**Bug fix workflow:**
1. Write a test that **reproduces the bug**; it must fail before any fix is applied
2. Implement the fix
3. Run the test; it must now pass
4. Commit both the test and the fix together

This workflow is enforced because a test written after a fix cannot prove the fix was necessary; it could pass even on the broken code. The failing test is the evidence that the fix works.

**What this means in practice:**
- When investigating a bug, write the test as soon as you understand the failure condition, before touching production code
- When adding a feature, write tests for each acceptance criterion before implementing it
- Never open a PR where tests were written after the implementation without explicit justification

### Unit Tests
- Test business logic in `JIM.Application` servers
- Mock dependencies using Moq
- Use MockQueryable for EF Core query testing
- Aim for >70% code coverage on core logic

### Worker Tests
- Test synchronisation processors with mocked DbContext
- Use `MockFileConnector` for file-based import scenarios
- Located in `test/JIM.Worker.Tests/`

### Workflow Tests
Workflow tests sit between unit tests and integration tests - they test multi-step sync scenarios using real business logic but with mock connectors (or a product Connector on an in-process transport) and in-memory database.

**Key Components** (in `test/JIM.Workflow.Tests/`):
- `WorkflowTestHarness`: Orchestrates multi-step test execution
- `WorkflowStateSnapshot`: Captures MVO, CSO, and PendingExport state after each step
- `MockCallConnector`: Call-based mock connector in `src/JIM.Connectors/Mock/`
- `InProcessGraphConnector`: the Microsoft Entra ID Connector itself, its requests answered in process by `MockGraphTenant` (the simulated tenant in `test/JIM.TestGraphService`), for tests of what JIM does with the Connector that ships; `WorkflowTestHarness.CreateConnectedSystemAsync(name, connector, settingValues)` gives a Connected System any product Connector

**Benefits**:
- Fast execution (seconds vs minutes for integration tests)
- State snapshots after each step for diagnostics
- Reproducible scenarios with configurable fake data
- No external dependencies (LDAP, AD, etc.)

**Example**:
```csharp
[Test]
public async Task ProvisioningWorkflow_CompleteCycle_SucceedsAsync()
{
    // Setup systems and Synchronisation Rules
    await SetUpProvisioningScenarioAsync(objectCount: 100);

    // Execute import
    _harness.GetConnector("HR").QueueImportObjects(GenerateUsers(100));
    await _harness.ExecuteFullImportAsync("HR");
    var afterImport = await _harness.TakeSnapshotAsync("After Import");

    Assert.That(afterImport.GetCsos("HR").Count, Is.EqualTo(100));

    // Execute sync and export evaluation
    await _harness.ExecuteFullSyncAsync("HR");
    await _harness.ExecuteExportEvaluationAsync("HR");
    var afterExportEval = await _harness.TakeSnapshotAsync("After Export Eval");

    // Verify PendingExports have CSO FKs
    Assert.That(afterExportEval.GetPendingExportsWithNullCsoFk(), Is.Empty);
}
```

**Running Workflow Tests**:
```bash
# Run all workflow tests
dotnet test test/JIM.Workflow.Tests/

# Run explicit tests (tests for known bugs)
dotnet test --filter "TestCategory=Explicit"
```

### Integration Tests
- Test repository implementations against PostgreSQL
- Use test containers or dedicated test database
- Verify migrations work correctly
- See [INTEGRATION_TESTING.md](INTEGRATION_TESTING.md) for setup instructions

### Naming Conventions
```csharp
[Test]
public void GetObjectAsync_WithValidId_ReturnsObject() { }

[Test]
public void GetObjectAsync_WithInvalidId_ReturnsNull() { }
```

## Common Patterns

### 1. Server Pattern
Business logic organised into domain-specific servers:
```csharp
public class MetaverseServer
{
    private readonly IRepository _repository;

    public MetaverseServer(IRepository repository)
    {
        _repository = repository;
    }

    public async Task<MetaverseObject> GetObjectAsync(Guid id)
    {
        return await _repository.Metaverse.GetObjectAsync(id);
    }

    // More metaverse operations...
}
```

Accessed via `JimApplication` facade:
```csharp
public class JimApplication
{
    public MetaverseServer Metaverse { get; }
    public ConnectedSystemServer ConnectedSystems { get; }
    public SecurityServer Security { get; }
    // ... other servers

    public JimApplication(IRepository repository)
    {
        Metaverse = new MetaverseServer(repository);
        ConnectedSystems = new ConnectedSystemServer(repository);
        // ... initialise others
    }
}
```

### 2. Repository Pattern
Abstract data access behind interfaces:
```csharp
public interface IRepository
{
    IMetaverseRepository Metaverse { get; }
    IConnectedSystemsRepository ConnectedSystems { get; }
    ISecurityRepository Security { get; }
    // ... other repositories
}
```

**Rule**: Application layer depends on `IRepository`, not concrete implementations.

### 3. Connector Pattern

Connectors implement `IConnector` (identity only) plus whichever capability interfaces they support. The four *interaction* interfaces are the ones that move data; a connector implements the import and/or export interface matching how it talks to its system (calls or files), never both mechanisms for the same direction. Authoritative signatures live in `src/JIM.Models/Interfaces/`:

```csharp
public interface IConnector
{
    string Name { get; }
    string? Description { get; }
    string? Url { get; }
}

// Import via API calls: JIM calls this repeatedly, once per page, until no pagination tokens come back.
public interface IConnectorImportUsingCalls
{
    void OpenImportConnection(List<ConnectedSystemSettingValue> settingValues, string? persistedConnectorData, ILogger logger);

    Task<ConnectedSystemImportResult> ImportAsync(
        ConnectedSystem connectedSystem,
        ConnectedSystemRunProfile runProfile,
        List<ConnectedSystemPaginationToken> paginationTokens,
        string? persistedConnectorData,
        ILogger logger,
        CancellationToken cancellationToken,
        IConnectorProgress progress);

    // Null leaves the persisted connector data unchanged (the normal case).
    string? CloseImportConnection();
}

// Export via API calls: one result per Pending Export, in the same order.
public interface IConnectorExportUsingCalls
{
    void OpenExportConnection(IList<ConnectedSystemSettingValue> settings, string? persistedConnectorData);

    Task<List<ConnectedSystemExportResult>> ExportAsync(
        IList<PendingExport> pendingExports,
        CancellationToken cancellationToken,
        IConnectorProgress progress);

    string? CloseExportConnection();
}
```

`IConnectorImportUsingFiles` and `IConnectorExportUsingFiles` mirror these without the open/close lifecycle: a file-based connector reads or writes the whole file in a single call.

**Connector Capabilities**: Connectors declare capabilities via `IConnectorCapabilities` properties:
- `SupportsExport`, `SupportsImport`, `SupportsDeltaImport`, etc.
- `SupportsParallelExport`: when `true`, the Connected System UI shows the `MaxExportParallelism` setting, enabling parallel batch processing with separate DbContext and connector instances per batch

**Reporting to administrators**: the never-null `IConnectorProgress` moves between the sub-phases a connector declares through `IConnectorPhases` (`EnterPhaseAsync`), narrates within a phase, and reports object counts while a long call is running; it is one of several feedback channels (settings validation, per-object export results, run-level warnings, exceptions, logging), each appropriate to a different moment and severity. The guidance for connector authors is in the [Writing Connectors](developer/connectors.md) page; the design rationale is in [`notes/CONNECTOR_SUB_PHASE_PROGRESS.md`](notes/CONNECTOR_SUB_PHASE_PROGRESS.md).

**Rule**: Keep connectors stateless between calls. Anything that must survive to the next run goes in `ConnectedSystemImportResult.PersistedConnectorData`, which JIM stores and replays (to the open methods as well as to `ImportAsync`, so a connector can reuse state such as a pinned domain controller when it connects); anything needed only for the next page goes in `PaginationTokens`.

### 4. Activity Logging
Log all significant operations for audit:
```csharp
var activity = new Activity
{
    Name = "Synchronisation",
    Description = $"Full sync for {connectedSystem.Name}",
    StartTime = DateTime.UtcNow,
    Status = ActivityStatus.InProgress
};

await _repository.Activity.CreateAsync(activity);

try
{
    // Perform operation
    activity.Status = ActivityStatus.Success;
}
catch (Exception ex)
{
    activity.Status = ActivityStatus.Failed;
    activity.ErrorMessage = ex.Message;
    throw;
}
finally
{
    activity.EndTime = DateTime.UtcNow;
    await _repository.Activity.UpdateAsync(activity);
}
```

#### Object change history (named by plain id)

Connected System Object and Metaverse Object change history is relational: a change record per object and change, its attribute changes, and a value per added or removed value (`ConnectedSystemObjectChange*`, `MetaverseObjectChange*`). Every history row names the object it is about, and every reference value names the object it refers to, by a **plain id**: no foreign key and no EF navigation (#2669). Run Profile Execution Items and Activities name their objects the same way.

- **Deleting an object never touches its history.** The id stays on every row that names it, the object's own deletion record included (`ChangeType = Deleted`, with its name, type and final values). There is no `ON DELETE SET NULL` and no re-keying statement, so a leaver cohort's deletion writes nothing to the history tables, and a Connector Space clear or a Connected System deletion that keeps history leaves it as it was.
- **Readers resolve the id when they read it**, always in one order: the live object; else its deletion record; else the row's own snapshot (an item's name and external ID, a change value's DN); else "no longer held by JIM". `ResolvedObjectReference` carries the answer, read in one batch per kind of object (`Get*ObjectReferenceSummariesAsync`), and the windowed change value reads resolve the same order in SQL. "Is it live?" is an existence test on the object table, so a surface links only to an object it found live.
- **Rows written before this** may hold a null id: earlier releases cleared it on deletion. The `AuditReferencesWithoutForeignKeys` migration restored it on every record that kept it in `DeletedMetaverseObjectId` or `DeletedConnectedSystemObjectId`; for the rest, the external-ID fallbacks (a deleted object's history, the Causality Explorer timeline) read only rows holding no id.
- **Attributes are named the same way (#2931).** A change record's attribute row holds its attribute's `AttributeId` as a plain id, beside the `AttributeName`, `AttributeType` and `AttributePlurality` it copied when written; `Attribute` on the entity is an unmapped working reference for the code building the change, and the writers write `AttributeIdForWrite()` (`JimDbContext` also fills it in on any EF Core insert that left it unset, so a row added through a graph EF walks keeps its attribute; the attribute must already be saved). Deleting a Metaverse Attribute, or a Connected System with its attributes, leaves those rows untouched. Readers describe the attribute by the row's own name, type and plurality (#2936), so a deleted multi-valued attribute's history still reads as additions and removals rather than as single-valued replacements; on the Metaverse side they take the id they link by from the live attribute, only while it is there. Rows written before #2936 took their plurality from the attribute when the migration ran; those whose attribute had already gone read as single-valued. Rows an earlier release wrote before the attribute was deleted hold a null id. A schema refresh does not delete attribute rows at all (#782); it removes their values. The `AttributeId` indexes stay: the Metaverse Object change search finds the changes to one attribute by it.
- **Live data keeps its constraints**: an object's own values, joins, references between objects, Pending Exports and other queued work. `AuditReferenceCatalogueTests` holds the exact set of foreign keys into the two object tables to that list, each with its reason, and holds attribute references to the same rule: no history table may refer to an attribute table, and no foreign key into one may keep its row with `SET NULL`. `AuditReferenceDeletionWritesDatabaseTests` asserts that no deletion entry point, attribute deletion included, updates or deletes a history row, and `DeletePathForeignKeyCoverageTests` that no attribute deletion's cascades reach a history table.

#### Configuration change history (snapshot on the Activity)

Configuration changes carry their change payload **on the Activity**, not in a relational change table. Three nullable columns on `Activity` hold it: `ConfigurationChangeSnapshot` (jsonb), `ChangeReason` (text), and `ConfigurationChangeVersion` (int). All are null for the high-volume sync and identity activities, so the common path is unaffected.

Coverage is **complete** across every admin-mutable configuration type (#14): Synchronisation Rule, Connected System, Schedule (whole and steps), Service Setting, Metaverse Object Type, Metaverse Attribute, Trusted Certificate, API Key, Role (definition and assignments), Predefined Search (including criteria groups and criteria), Connector Definition, Example Data Set, and Example Data Template. Each records a versioned, redacted snapshot on the mutation's Activity.

This is a deliberate divergence from the Connected System Object and Metaverse Object change history (#269), which uses relational per-attribute tables. The two are split by volume profile: CSO/MVO data is flat, homogeneous, and high-volume (relational wins); configuration objects are nested, heterogeneous aggregates at low volume (a document snapshot renders as a natural tree diff and makes version-compare and later restore straightforward).

Key services in `JIM.Application`:

- `ConfigurationChangeCaptureService` is the single, type-agnostic capture path. It owns the `ChangeTracking.ConfigurationChanges.Enabled` toggle check (skipped early), semantic no-change dedupe (deserialise the latest stored snapshot and diff), version allocation, assignment of the snapshot/version/reason onto the in-flight Activity, and best-effort semantics (a capture failure logs and never rolls back the mutation). `CaptureChangeAsync` has int/Guid/string-keyed overloads (the string key serves the Service Setting, whose PK is its `Key`); `CaptureDeletionAsync` records a tombstone snapshot with no version and no target FK. A per-type server reduces to: build the snapshot, then call the helper. `Activity.SetConfigurationTargetId` owns the target-type-to-FK-column mapping, mirrored by `ActivitiesRepository.ConfigurationChangeQuery` on retrieval.
- `ConfigurationSnapshotService` builds a purpose-built, redacted projection per type (not a naive EF graph serialisation), one `CreateSnapshot` builder per configuration type. Secrets are never stored: encrypted Connected System settings and encrypted Service Setting values record an HMAC-SHA-256 keyed hash of the transiently-decrypted plaintext (a rotation is detectable without the value being recoverable); Trusted Certificate key material, Connector Definition file binaries, and the API Key secret are excluded entirely (the API key secret not even as a hash). Large value collections (for example an Example Data Set's strings) are summarised by count, never embedded.
- `ConfigurationDiffService` produces a structured diff between two snapshots, matching child collections by stable DB id so diffs are stable rather than order-sensitive. A delete has no successor snapshot, so `DiffDeletion` renders the object's final captured state as a whole-object removal from its tombstone alone; the Activity detail page surfaces that via `ChangeHistoryServer.BuildConfigurationChangeDetailFromDeletionSnapshot`, so a deleted object's last configuration remains viewable on its delete Activity.

Capture is best-effort and runs after the entity is committed, so it never fails the save. Retrieval is via `ChangeHistoryServer` (int/Guid/string overloads), and the same diff data feeds the REST API and the PowerShell `Get-JIMConfigurationChangeHistory` cmdlet. Retention is target-type-aware: configuration-change Activities are kept for the `History.ConfigurationChangeRetentionPeriod` Service Setting (default ~10 years), independently of and typically much longer than the general history retention period; the routine history cleanup never touches them.

Seeded built-in configuration is audited too: each seeding pass that creates something records a single System-attributed `SystemInitialisation` parent Activity (`SeedingServer.GetOrCreateSeedingActivityAsync`), with every seeded object appearing as a child Activity carrying its version-1 baseline snapshot. Types seeded individually pass the parent id through their audited create path; types seeded in a cross-referencing batch record the baseline after the batch persists over the "created this pass" list (`RecordSeeded*BaselineAsync`). A restart that changes nothing records nothing. Template *generation runs* are a separate `DataGeneration` target type (System category), so the Configuration filter stays free of run noise while template *definition* edits surface correctly.

### 5. Feature Flags

JIM's feature-flag mechanism (#1781) is homegrown on the existing Service Settings store: no new dependency, no new concept for an administrator to learn beyond what Service Settings already are. Every flag is catalogued in code, one `ServiceSetting` row per flag, default off.

**The two tiers.**

- **Preview**: visible to administrators as an ordinary row in the Service Settings page's table, under the "Preview Features" category, documented on the public [Preview features](../docs/administration/preview-features.md) page, and labelled with a `<PreviewChip />` beside its name (and wherever the feature it gates surfaces elsewhere: a button, a tab, a form field). A Preview feature is supported; its behaviour may still change before it is considered final.
- **InDevelopment**: never surfaced to administrators, in any environment, including Production. On only in development (the local devcontainer, a sandbox session) and in the integration harness, where scenario setup enables it via `Enable-JIMFeature -AllowInDevelopment` (and removes that step again when the flag is deleted). The Service Settings page's table shows In Development flags too, but only when `IWebHostEnvironment.IsDevelopment()` is true (see `Helpers.IsFeatureFlagVisible` in `JIM.Web`), labelled "In development" rather than with the Preview chip.

**Adding a flag.** Add one entry to `FeatureFlagCatalogue` (`JIM.Models.Core`): a `Key` following the `Features.<Name>` convention, a `DisplayName` and `Description` for the Service Settings row/REST/PowerShell surfaces, a `Tier`, and a `TrackingIssueNumber`. File a GitHub issue for the flag's own removal when you introduce it (link it as the `TrackingIssueNumber`); the flag is meant to be temporary, and the issue is what stops it becoming permanent by default. The seeding pass (`SeedingServer.SyncServiceSettingsAsync`) converges the database to the catalogue on every startup: it creates a row for a flag that is new, and deletes any `ServiceSettingCategory.FeatureFlags` row whose key is no longer in the catalogue, so removing an entry from the catalogue is enough to remove the flag entirely, including its history.

**Gate at entry points, never deep in the engine.** Check the flag where a request enters JIM: a portal button's click handler, a REST controller action, the top of a server-side configuration write. Never scatter checks through the sync engine or a shared helper several calls deep; a feature that changes engine behaviour should have exactly one place that decides whether it runs. Use `FeatureFlagServer.EnsureEnabledAsync(key)` for a hard gate (throws `FeatureDisabledException`, which REST maps to 400) and `IsEnabledAsync(key)` where the caller wants to branch rather than refuse. Both live on `JimApplication.FeatureFlags`, reached the same way as any other server (`jim.FeatureFlags...`).

**Flagging a single Connector setting.** A feature that arrives as new settings on an existing Connector (as the LDAP Connector's Exchange settings did while #2021 was built) is gated by naming the flag on the setting itself: `ConnectorSetting.FeatureFlagKey`. While that flag is off, `ConnectedSystemServer.IsSettingAvailableAsync` reports the setting unavailable, so the settings tab leaves it out, the REST API's Connector Definition omits it, and an update request that sets it is refused with 400. A value saved while the flag was on stays stored. Put the key on the setting's heading as well, so the heading disappears with it. Such a setting needs no row on its Connector's public page while the flag is In Development (`ConnectorSettingDocsCoverageTests`).

**What happens to existing configuration when a flag is off.** A flag gates *behaviour*, never *data*. Configuration an administrator already set while a feature was on must keep working, or fail loudly and specifically, when the flag is later turned off; it must never be silently ignored. If turning a flag off can no longer honour configuration that depends on it, the gate's job is to say so clearly (a validation error naming the setting, not a quiet no-op) rather than to pretend nothing changed.

**Tests run with flags on.** Unit tests exercise the feature as if it had shipped, not as a flag-off default; construct the flag server (or a `JimApplication`) against a settings store where the flags under test read enabled. `JIM.TestSupport.InMemoryServiceSettingsRepository.WithAllFeatureFlagsEnabled()` is the shorthand: `repo.Setup(r => r.ServiceSettings).Returns(InMemoryServiceSettingsRepository.WithAllFeatureFlagsEnabled())` before constructing the `JimApplication`. See `test/CLAUDE.md` > "Tests run with flags on".

**The catalogue can be empty, and usually is.** Once every flagged feature has shipped, `FeatureFlagCatalogue` declares no flag (as it does today, since the SCIM 2.0 Service Provider's flag was removed in #2372); the mechanism stays, ready for the next one. Gating a whole Connector (leaving it out of the Connector choice, refusing a Connected System with it, and failing its imports while the flag is off) was built for that flag and removed with it; the PR that closed #2372 is where to find it if a Connector needs it again. The mechanism's own tests (seeding, `FeatureFlagServer`, the REST controller, the Service Settings page, the classifier) therefore run against synthetic definitions: `JIM.TestSupport.FeatureFlagCatalogueScope.Use(FeatureFlagCatalogueScope.InDevelopmentFlag)` substitutes the catalogue for the calling test's asynchronous flow until disposed (through `FeatureFlagCatalogue`'s internal `SubstituteForTesting`, visible to `JIM.TestSupport` only). Product code never substitutes the catalogue.

**Deleting the flag.** Once the feature ships (the flag has been on in every environment for a while and nobody needs the off switch), delete its `FeatureFlagCatalogue` entry and every gate that reads it, in the PR that closes the flag's tracking issue. The next seeding pass removes the row on its own (`SeedingServerFeatureFlagsTests` proves it for the retired keys); the rest is the flag's footprint outside the gates: tests that only proved the flag-off behaviour go, tests that asserted "refused when off" become "allowed with no flag set", the integration setup's `Enable-JIMFeature` steps go, and the public docs' "in development" notes go. #1803 and #1878 are the worked example.

**Surfaces:** the Service Settings page's table, under the "Preview Features" category (portal), `GET`/`PUT api/v1/features` (REST), and `Get-JIMFeature`/`Enable-JIMFeature`/`Disable-JIMFeature` (PowerShell). The portal edits and reverts a flag row through `FeatureFlagServer.SetFeatureFlagAsync` rather than the generic setting update/revert path (`Settings.razor`'s `ShowEditDialog`/`HandleRevertAsync`, branching on `ServiceSettingCategory.FeatureFlags`), passing `allowInDevelopment: true` since an In Development row is only ever visible there on a Development host, and reverting a flag writes an explicit `false` rather than the `null` a generic setting's revert stores (every flag's default is off, so there is no separate "unset" state to revert to). The generic Service Settings list, `api/v1/service-settings`, and `Get-JIMServiceSetting`/`Set-JIMServiceSetting`/`Reset-JIMServiceSetting` all exclude and refuse the `FeatureFlags` category: a flag changes only through the surfaces above, which enforce the tier rules the generic settings endpoints know nothing about.

## Development Environment

JIM uses GitHub Codespaces to provide a fully configured development environment with all dependencies pre-installed.

**Features**:
- Pre-installed .NET 10.0 SDK
- Docker and Docker Compose
- PostgreSQL 18 with optimised memory settings
- VS Code with recommended extensions
- Pre-configured shell aliases for common tasks

**Quick Start**:
1. Open repository in GitHub
2. Click **Code** > **Codespaces** > **Create codespace on main**
3. Wait for provisioning (automatic setup via `.devcontainer/setup.sh`)
4. Use shell aliases: `jim-db`, `jim-web`, `jim-stack`, etc.

> **Note**: The setup script automatically creates a `.env` file with development defaults. SSO is pre-configured for the bundled Keycloak; sign in with `admin` / `admin`. You can also set a `DOTENV_BASE64` GitHub Codespaces secret to restore your own `.env` file automatically.

**Available Shell Aliases**:
- `jim` - List all available jim aliases
- `jim-compile` - Build entire solution (dotnet build)
- `jim-test` - Run all tests
- `jim-db` - Start PostgreSQL (local debugging workflow)
- `jim-db-stop` - Stop PostgreSQL
- `jim-migrate` - Apply EF Core migrations
- `jim-stack` - Start Docker stack (includes bundled Keycloak)
- `jim-stack-logs` - View Docker stack logs
- `jim-stack-down` - Stop Docker stack
- `jim-keycloak` - Start Keycloak only (for local debugging workflow)
- `jim-keycloak-stop` - Stop Keycloak
- `jim-keycloak-logs` - View Keycloak logs

**Docker Builds** (rebuild and start services):
- `jim-build` - Build all services + start
- `jim-build-light` - Start db + Keycloak, run JIM.Web natively
- `jim-build-web` - Build jim.web + start
- `jim-build-worker` - Build jim.worker + start
- `jim-build-scheduler` - Build jim.scheduler + start

**Reset**:
- `jim-reset` - Reset JIM (delete database and logs volumes)

**Planning**:
- `jim-prd` - Create a new PRD from template (prompts for feature name)

**Development Workflows**:
1. **Local Debugging** (Recommended): Use `jim-build-light` to start db + Keycloak and run JIM.Web natively, then F5 to debug
2. **Full Stack**: Use `jim-stack` to run all services in containers

**Development URLs** (Docker stack):

| URL | Description |
|-----|-------------|
| `http://localhost:5200` | JIM Web UI |
| `http://localhost:5200/api/reference` | Scalar API reference (available in every environment) |
| `http://localhost:5200/dev/error-pages` | Error page preview (Development only) |
| `http://localhost:8181` | Keycloak admin console (`admin` / `admin`) |

**Git Configuration**:

VS Code automatically copies your host machine's `~/.gitconfig` into devcontainers (controlled by the `dev.containers.copyGitConfig` setting, enabled by default). This means you should configure Git on your **host machine** and it will be available in all devcontainers automatically.

Required setup on your **host machine** (one-time):
```bash
git config --global user.name "Your Name"
git config --global user.email "your@email.com"
```

Optional - SSH commit signing (recommended):
```bash
git config --global gpg.format ssh
git config --global commit.gpgsign true
git config --global user.signingkey "key::ssh-ed25519 AAAA... your-comment"
```

Notes:
- Use the `key::` prefix for `user.signingkey` so the key is stored as a literal string rather than a file path (file paths from the host won't exist inside the container)
- VS Code automatically forwards the SSH agent into the container, so SSH authentication for `git push`/`pull` works without copying keys
- VS Code also injects a credential helper that forwards HTTPS credential requests back to the host
- If `user.name` or `user.email` are missing in the container, it means they are not set on your host - configure them there, then rebuild the container

**Technical Details**:
- PostgreSQL is auto-tuned for the devcontainer's CPU/RAM during setup (see `jim-postgres-tune`)
- Port forwarding configured for Web + API (5200)
- Compose file layering: `docker-compose.yml` → `docker-compose.override.yml` → `docker-compose.local.yml` (gitignored, auto-tuned)
- Use VS Code database extensions (e.g., PostgreSQL) to connect to the database on port 5432

## Environment Configuration

Configuration via environment variables (defined in `.env`). See `.env.example` for detailed documentation.

### Database
- `JIM_DB_HOSTNAME`: PostgreSQL host
- `JIM_DB_NAME`: Database name
- `JIM_DB_USERNAME`: Database user
- `JIM_DB_PASSWORD`: Database password
- `JIM_DB_LOG_SENSITIVE_INFO`: Log sensitive SQL data (development only)
- `JIM_DB_SSL_MODE`: TLS on the database connection (`Disable` to `VerifyFull`); unset is `Prefer`, deprecated in favour of `VerifyFull` from 2.0. Parsed strictly by `DatabaseTransportSecurity` (JIM.PostgresData) and applied to both the pooled and the `LISTEN` connection strings; each host logs the result once at start via `DatabaseTransportSecurity.LogConfiguration()`, after its logging is configured. The development stack sets `VerifyFull` in `docker-compose.override.yml`, as the installer does for the bundled database, so local and integration runs verify the database's certificate (native processes, such as `jim-build-light`'s JIM.Web, leave it unset and log the `Prefer` warning)
- `JIM_DB_SSL_ROOT_CERT`: The CA file JIM verifies the server against (only with `VerifyCA`/`VerifyFull`). The production installer creates a name-constrained CA for the bundled database (`database-tls/` in the installation) and points this at `/run/jim-database-ca/ca.crt`. The bundled database's TLS-only wrapper lives in `docker-compose.yml`, so the development stack runs the same definition: `scripts/Initialize-DevDatabaseTls.ps1` makes the development certificate in a gitignored `database-tls/` at the repository root by calling `setup.sh`'s own functions, and `jim-stack`, the `jim-build*` helpers, the integration runner, the sandbox stack and the FIPS check run it before starting the stack

### SSO/Authentication (IDP-Agnostic)
JIM works with any OIDC-compliant Identity Provider (Entra ID, Okta, Auth0, Keycloak, AD FS, etc.).

**Development**: The devcontainer ships a bundled Keycloak instance, pre-configured with a `jim` realm and client. SSO works out of the box; sign in with `admin` / `admin`. The Keycloak admin console is available at `http://localhost:8181`. Use `jim-keycloak`, `jim-keycloak-stop`, and `jim-keycloak-logs` to manage it independently of the full stack.

**Production**: Override the `JIM_SSO_*` variables with your provider's settings. See the [SSO Setup Guide](../docs/administration/sso-setup.md).

- `JIM_SSO_AUTHORITY`: OIDC authority URL (e.g., `https://login.microsoftonline.com/{tenant-id}/v2.0`)
- `JIM_SSO_PUBLIC_AUTHORITY`: Optional client-facing authority URL. Only set when the backend and clients reach the identity provider on different URLs (dev devcontainer, split-horizon reverse proxies). Returned to interactive clients via `/api/v1/auth/config`. Backend token validation always uses `JIM_SSO_AUTHORITY`.
- `JIM_SSO_CLIENT_ID`: OIDC client/application ID (confidential client for the Blazor UI)
- `JIM_SSO_PUBLIC_CLIENT_ID`: Optional client ID for interactive public clients (PowerShell module). Required when the IdP mandates separate confidential and public client registrations (Keycloak); optional for IdPs that allow one registration to host both platforms (Entra ID, AD FS). Falls back to `JIM_SSO_CLIENT_ID` when unset.
- `JIM_SSO_SECRET`: OIDC client secret
- `JIM_SSO_API_SCOPE`: API scope for JWT bearer authentication (e.g., `api://{client-id}/access_as_user`)

### User Identity Mapping
JIM uses standard OIDC claims (`sub`, `name`, `given_name`, `family_name`, `preferred_username`) for user mapping.

- `JIM_SSO_CLAIM_TYPE`: JWT claim for unique user identification (recommended: `sub`)
- `JIM_SSO_MV_ATTRIBUTE`: Metaverse attribute to store the identifier (default: `Subject Identifier`)
- `JIM_SSO_INITIAL_ADMIN`: Claim value for initial admin user

> **Tip**: Log into JIM and visit `/claims` to see your OIDC claims and find your `sub` value.

### Logging
- `JIM_LOG_LEVEL`: Minimum log level (Verbose, Debug, Information, Warning, Error, Fatal)
- `JIM_LOG_PATH`: Directory for log files
- `JIM_LOG_REQUESTS`: Enable verbose HTTP request logging (true/false)

**Rule**: Never hardcode these values. Always use environment variables.

## Docker & Deployment

### Service Architecture
- **jim.web**: Blazor Server UI with integrated REST API at `/api/`. Serves HTTPS on port 8443 in-container in production (`deploy/docker-compose.production.yml` publishes it on host port 443, changed with `JIM_WEB_PORT`; on Podman, `PublishPort` in the `jim.kube` Quadlet unit), keeping plain HTTP on 8080 for the container health check; reached at `http://localhost:5200` in the development Docker stack. Interactive [Scalar](https://scalar.com/) API reference available at `/api/reference` in every environment. Also serves the SCIM 2.0 Service Provider endpoints at `/scim/v2/{connectedSystemId}` (see [SCIM 2.0 Service Provider](#3f-scim-20-service-provider-124)).
- **jim.worker**: Background task processor built on `ISyncEngine` / `ISyncRepository` separation (see [Background Processing](#7-background-processing)). Per-task DI isolation, `ParallelBatchWriter` for concurrent writes, and COPY binary protocol for bulk inserts. Supports parallel schedule step execution and configurable LDAP pipelining, and stops its running work before memory is exhausted (the memory guard). Also hosts the Password Delivery Service (see [Password Synchronisation](#3c-password-synchronisation-1119)) as a second hosted service alongside the task loop.
- **jim.scheduler**: Schedule management service with a 30-second polling cycle, woken early by Worker Task change notifications. Detects parallel step groups (steps sharing the same `StepIndex`) and queues them with `ExecutionMode = Parallel` for concurrent worker dispatch.
- **jim.database**: PostgreSQL 18
- **jim.keycloak**: Bundled Keycloak IdP for development SSO (port 8181). Pre-configured with a `jim` realm and client. Not included in production deployments.

**Database Access**:
- Use VS Code database extensions (e.g., PostgreSQL) to connect to the database on port 5432

### Docker Compose
- Base: `docker-compose.yml`: production/deployment defaults
- Dev overrides: `docker-compose.override.yml`: tracked dev settings (ports, env, LANG, conservative DB)
- Local tuning: `docker-compose.local.yml`: gitignored, auto-generated machine-specific DB tuning
- The `jim-*` aliases automatically include the local overlay when present

### PostgreSQL Tuning

#### Development (Automatic)

In devcontainers (Codespaces and local), PostgreSQL is **automatically tuned** during setup. The script `.devcontainer/postgres-tune.sh` detects available CPU/RAM and generates gitignored overlay files (`docker-compose.local.yml` and `db.local.yml`) with optimal [PGTune](https://pgtune.leopard.in.ua/) OLTP settings.

To re-tune after changing devcontainer resources:
```bash
jim-postgres-tune
jim-db-stop && jim-db
```

See `.devcontainer/POSTGRES_TUNING.md` for full details on tuning formulas and parameters.

#### Production

The bundled PostgreSQL's memory settings in `docker-compose.yml` and `deploy/podman/jim-database.yaml` come from `JIM_DB_SHARED_BUFFERS`, `JIM_DB_EFFECTIVE_CACHE_SIZE`, `JIM_DB_MAINTENANCE_WORK_MEM`, `JIM_DB_WORK_MEM` and (Docker only) `JIM_DB_SHM_SIZE`, which `deploy/setup.sh` (`size_database`) sizes to the host's memory at install and, where absent, at upgrade. Unset, the defaults suit the documented 4 GB minimum host. Until #1943 they were fixed for a 64 GB host, so the database could not start on one with less than about 10 GB. The rules are documented for administrators in `docs/administration/configuration.md` (Bundled PostgreSQL Memory); keep them, the installer, and the defaults in both files in step. The deployment-boot CI job checks PostgreSQL runs with the sizes the installer chose, on Docker and Podman.

The development override (`docker-compose.override.yml`) reads the same variable names with its own low-footprint defaults, and replaces the base file's `command`, so the base defaults do not apply in development.

### Building Images
```bash
docker compose build
docker compose up -d
```

### Dependency Pinning and Updates

All dependency updates require human review before merging. Dependabot proposes weekly PRs for all ecosystems (NuGet, Docker, GitHub Actions), but there is no auto-merge - a maintainer must review and merge each PR manually.

**[`engineering/DEPENDENCY_PINNING.md`](DEPENDENCY_PINNING.md) is the canonical, holistic policy page covering every pinned layer** (NuGet direct and transitive, container base images, apt packages, GitHub Actions, devcontainer features, compose infrastructure, docs tooling, integration test images) with the enforcement mechanism and update path for each. The sections below cover NuGet and Docker in more operational detail; consult the policy page for the full picture and for anything not covered here.

#### NuGet Packages

- All NuGet package versions are pinned in `.csproj` files (no floating versions)
- Dependabot proposes weekly PRs for patch and minor version updates (major versions are ignored)
- Transitive dependencies are pinned too: every project carries a `packages.lock.json`, and CI, the release workflow, and production container image builds all restore with `RestoreLockedMode` enforced, so a build can never silently resolve a different transitive graph. See [`engineering/DEPENDENCY_PINNING.md`](DEPENDENCY_PINNING.md) for the full mechanism, including how Dependabot NuGet PRs get their lock files regenerated automatically.
- Before merging a NuGet update PR:
  1. Review the package changelog for breaking changes or behavioural differences
  2. Verify CI build and tests pass
  3. Check for any new known vulnerabilities in transitive dependencies

#### Docker Base Images

All production Dockerfiles pin their dependencies for reproducible, auditable builds:

- **Base image digests**: Each `FROM` line includes a `@sha256:` digest, locking the exact .NET runtime layer and the Ubuntu layer Microsoft built it on.
- **Ubuntu 26.04 (`10.0-resolute`), for OpenSSL 3.5**: .NET uses the system OpenSSL for every TLS connection (Kestrel, `HttpClient`, Npgsql, SqlClient), and so does Ubuntu's libldap, so the distribution decides the key exchange JIM negotiates. OpenSSL 3.5 offers the hybrid post-quantum group `X25519MLKEM768` by default; 24.04's OpenSSL 3.0 has no ML-KEM at all (#3239). Never move a production image to an older Ubuntu, and never set a TLS group or cipher list in JIM: either would quietly drop to classical key exchange, which the deployment-boot check exists to catch.
- **Ubuntu fixes applied at build time**: every production stage runs `apt-get upgrade` before its pinned installs. Microsoft rebuilds the base images on its own cadence, so a pinned digest can trail the Ubuntu archive by weeks; the upgrade is what makes the shipped image carry Ubuntu's published fixes rather than wait for that rebuild. It is a deliberate, bounded trade against reproducibility: the .NET layer and every JIM-installed package stay pinned, only the Ubuntu packages already in the base image move, and the release SBOM records exactly what shipped. The upgrade runs *before* the pinned installs so a pin can never be silently moved: a pin older than what the upgrade installed fails the build outright, and `apt-pin-check` will already have proposed the bump. The CI scan and release builds pass the UTC date as the `APT_REFRESH` build argument, which is part of the upgrade layer's cache key, so the layer is rebuilt from the live archive at least once a day and every layer above it is rebuilt on the result; the SDK build stage is still cached. Re-running the step without changing its key (`no-cache-filters: base`) is not enough: BuildKit keys a layer's descendants on the instruction chain, not on the parent's output, so the final stage matched the cache and the rebuilt base layer was discarded (#1705).
- **Functional apt packages**: Libraries that JIM calls at runtime (libldap, cifs-utils, krb5) are pinned to exact versions (e.g., `libldap2=2.6.13+dfsg-0ubuntu0.26.04.1`).
- **Diagnostic utilities**: Tools like `curl` and `iputils-ping` are not pinned, as they are only used for health checks and debugging, not functional code paths.

**The digest-pinning policy is machine-enforced.** Every production Dockerfile carries the directive `# jim-compliance: production-image` near the top of the file. The CI workflow (`.github/workflows/ci.yml`, `discover-base-images` job) scans the repository for Dockerfiles with this directive, parses every external `FROM` line, and fails the build if any of them is missing a `@sha256:` digest. The underlying script is [`.github/scripts/discover-base-images.ps1`](../.github/scripts/discover-base-images.ps1).

Dockerfiles without the compliance directive (`.devcontainer/Dockerfile`, the integration test fixture images under `test/integration/docker/`) are deliberately out of scope. They are dev or test infrastructure, not customer-shipped artefacts, and are expected to track upstream tags rather than pinned digests. **Do not add the directive to a non-production Dockerfile, and do not remove it from a production one.**

When adding a new production Dockerfile:

1. Add `# jim-compliance: production-image` to the file (see `src/JIM.Web/Dockerfile` for the canonical format)
2. Ensure every external `FROM` line uses `@sha256:` digest pinning
3. That's it. The discovery script finds the new file automatically; no workflow or config update is required.

Vulnerability scanning (`scan-images`) builds every production JIM image on every push and PR and scans the result: the built image is what customers run, and it alone carries the apt pins and the build-time upgrade. Findings are surfaced in the GitHub Security tab via SARIF upload (one category per JIM image) in addition to the Actions log, so they are visible to reviewers and auditable after the fact.

Each leg then starts the image with dummy database settings and waits for its first log line (`Starting JIM.Web` and so on, carried in the `startup_log` field of the matrix `discover-base-images.ps1` emits), the same smoke test `release.yml` runs before it pushes, so an image that builds but cannot start fails the PR rather than the release. JIM.Web is built with its OpenAPI generation stage, as at release. The image jobs (`discover-base-images`, `scan-images` and `scan-base-images-summary`) also run nightly on `main`, since what the images pull at build time (the Ubuntu archive, the unpinned `curl` and `iputils-ping`) can break or gain a fixable CVE with no commit at all (#1374, #1400); the rest of CI depends only on the commit and is skipped on that run.

**Retiring a code scanning category.** Code scanning remembers every SARIF category a workflow has uploaded for `main` as a "configuration", and the per-tool merge check compares each PR against all of them: a PR whose workflow stops uploading a category is reported as "configurations present on main were not found" and the ruleset's code-scanning requirement blocks the merge with every job green (seen on #1637 when the base-image scan became the built-image scan). Two steps retire one cleanly: keep uploading an empty analysis under the old category until the change has landed (a small matrix job writing a SARIF file with no results and passing it to `upload-sarif` with the old `category`; on `main` that also closes the category's remaining alerts as fixed), then delete every analysis in the category and remove the job. Deletion is API-only (the Tool status page lists configurations but cannot delete them), and the API deletes one *set* at a time (one set per category per git ref), so it has to be driven to exhaustion:

```bash
repo=repos/TetronIO/JIM
while :; do
  urls=$(gh api "$repo/code-scanning/analyses?tool_name=Trivy&per_page=100" --paginate \
    --jq '.[] | select((.category|startswith("<old-category-prefix>")) and .deletable==true) | .url')
  [ -z "$urls" ] && break
  for url in $urls; do
    while [ -n "$url" ]; do
      url=$(gh api -X DELETE "$url?confirm_delete" --jq '.next_analysis_url // empty' 2>/dev/null) || break
    done
  done
done
```

Budget for it: retiring the three base-image categories on #1637 meant about 8,000 deletions against the 5,000-per-hour API limit, so run it detached (`nohup`) with a retry on rate-limit refusals, and expect it to take a couple of hours.

**Why this matters**: `System.DirectoryServices.Protocols` (the .NET LDAP client) P/Invokes into the native `libldap` shared library at runtime. An incompatible libldap version could cause silent behavioural differences or crashes during LDAP/AD operations.

Before merging a Docker digest update PR:

1. Check if apt package versions need updating against the new base image
2. Run integration tests (especially LDAP connector tests) against the updated image. Whatever happens here, the pre-release integration gate runs the full suite on every release commit (`engineering/RELEASE_PROCESS.md`), so a regression the update causes stops the release at the latest
3. Update pinned versions in the Dockerfile if they have changed

To check available package versions in a new base image:
```bash
docker run --rm <image>@<new-digest> bash -c \
  "apt-get update -qq && apt-cache policy libldap-common libldap2 cifs-utils libgssapi-krb5-2"
```

##### Automated apt pin update detection (`apt-pin-check`)

Checking those pinned apt versions by hand (step 1 above) is easy to forget, and the two systems you might expect to catch a stale pin do not:

- **Dependabot** only parses `FROM` lines for the Docker ecosystem; it never sees a `pkg=version` pinned inside a `RUN apt-get install`.
- **The `scan-images` Trivy job** scans the built image, so it does see the pinned packages, but it only reports a pin as a problem when a CVE is published against it. A pin that is merely stale, or that the archive has since withdrawn, is invisible to it.

The `apt-pin-check` workflow ([`.github/workflows/apt-pin-check.yml`](../.github/workflows/apt-pin-check.yml)) closes the gap. Daily, and on demand via *Run workflow*, it:

1. Discovers the same production Dockerfiles, parses every pinned `pkg=version`, and attributes each pin to the base image of the build stage it is installed into.
2. Queries that base image's archive for the current candidate version and flags any pin that is behind, noting whether the update comes from the `-security` pocket.
3. **Validates that the candidate is actually installable** in that base image (`apt-get install --dry-run`) before proposing it, so the bump PR it raises builds first time.
4. Raises, or updates in place, a single pull request bumping the validated pins, for the same human review every other dependency update gets.

Backing scripts: [`.github/scripts/check-apt-pins.ps1`](../.github/scripts/check-apt-pins.ps1) (detection, installability validation, and the `-Apply` rewrite) and [`.github/scripts/open-pin-pr.ps1`](../.github/scripts/open-pin-pr.ps1) (the shared signed-commit PR opener, also used by `tooling-pin-check` and `openssl-pin-check` below). Both run locally from the repository root for ad hoc checks; `check-apt-pins.ps1` needs Docker.

**Identity.** The PR is opened by the `jim-automation` GitHub App, an org-owned service principal, not a personal token. This is deliberate:

- `main` requires signed commits. The bot creates its commit through the GitHub API (the GraphQL `createCommitOnBranch` mutation), which GitHub signs as *Verified*; an App installation token authorises it.
- A PR opened with the default `GITHUB_TOKEN` does not trigger CI, so it could never satisfy branch protection. App-authored events do trigger CI, so the bump PR runs the required checks and is mergeable.

The App's credentials are the `JIM_AUTOMATION_APP_ID` and `JIM_AUTOMATION_PRIVATE_KEY` repository secrets; the workflow mints a short-lived (1 hour) installation token from them per run, so nothing personal is stored or used. The App is scoped to Contents and Pull requests (read/write) on this repository only.

**Runner.** These checks run on the self-hosted runners in the `tetron-trusted` org runner group, which runs only the workflow files on its allowlist. A new bot's workflow has to be added to that allowlist (`TetronIO/JIM/.github/workflows/<file>.yml@refs/heads/main`, an org admin change) when it is created, or its runs sit queued indefinitely with no error. `openssl-pin-check` did exactly that on its first run.

**Adding a new pinned apt package** needs no change here: pin it as `pkg=version` in a production Dockerfile and the next run picks it up automatically, the same zero-config story as digest discovery.

Evaluate an `apt-pin-check` PR the same way as a Docker digest update: review the package changelog, run the LDAP/AD integration tests for any libldap or krb5 change, then squash-merge.

##### Automated tooling pin update detection (`tooling-pin-check`)

A handful of development tools are pinned to exact versions in places Dependabot does not read, for the same reason apt pins are invisible to it: they are not in a manifest its ecosystems parse.

- **`@playwright/mcp`** (the Playwright MCP server used for UI validation) is pinned in **both** `.devcontainer/setup.sh` (install-at-create) and `.mcp.json` (launch-at-runtime). The two must move in lockstep or the installed browser and the running server drift apart.
- **`dotnet-ef`** (the EF Core CLI) is installed via `dotnet tool install` in `.devcontainer/setup.sh`; it is not a `.csproj` reference, so the nuget ecosystem never sees it. `tooling-pin-check` keeps it on the EF Core version `src/JIM.PostgresData/JIM.PostgresData.csproj` references (which Dependabot's `entity-framework` group moves), not the newest `dotnet-ef` on NuGet, because the CLI drives the projects' own design-time assemblies.
- **PowerShell** is downloaded from its GitHub releases by `.devcontainer/setup.sh`, which picks the build for the container's CPU architecture. It is pinned by version and one SHA-256 per architecture; `tooling-pin-check` moves all three together and holds it to the 7.6 line. The `PowerShell` .NET global tool is not used because the program inside it is x64 only, which makes `Start-Job` hang on ARM.

The `tooling-pin-check` workflow ([`.github/workflows/tooling-pin-check.yml`](../.github/workflows/tooling-pin-check.yml)) closes the gap. Weekly, and on demand via *Run workflow*, it reads each pinned version, queries the upstream registry (npm, NuGet, Docker Hub or GitHub releases) for the latest stable release, and raises (or updates in place) a single PR bumping any that are behind. When a tool is pinned in more than one file, every location is rewritten to the same version, so a Playwright bump can never leave the two files inconsistent. A registry query that fails is treated as a hard error, never as "current", so a stale pin is never silently masked.

Backing scripts: [`.github/scripts/check-tooling-pins.ps1`](../.github/scripts/check-tooling-pins.ps1) (detection via registry HTTP lookups; no Docker needed) and the shared [`.github/scripts/open-pin-pr.ps1`](../.github/scripts/open-pin-pr.ps1). Both run locally from the repository root for ad hoc checks.

**Identity** is the same as `apt-pin-check`, and it reuses the **same** `jim-automation` App and its `JIM_AUTOMATION_APP_ID` / `JIM_AUTOMATION_PRIVATE_KEY` secrets: a signed commit via `createCommitOnBranch`, App-authored so CI's required checks fire and the PR is mergeable. The App is already scoped to Contents and Pull requests (read/write) on this repository, which is all this workflow needs, so adding it required no new credential.

**Adding a new manually-pinned tool:** add an entry to the `$tools` manifest at the top of `check-tooling-pins.ps1` (name, registry, package id, and one regex-located pin site per file). The next run picks it up. This is the single place to look when you pin a new dev tool outside a Dependabot-readable manifest.

The docs toolchain is out of scope too: it is pinned in `docs/requirements.txt`, which Dependabot (`pip`) bumps.

##### Automated OpenSSL update detection (`openssl-pin-check`)

Every production image builds OpenSSL from source into `/opt/jim-openssl` for FIPS mode: the core library and the OpenSSL FIPS Provider, pinned separately as `OPENSSL_CORE_VERSION`/`OPENSSL_CORE_SHA256` and `OPENSSL_FIPS_PROVIDER_VERSION`/`OPENSSL_FIPS_PROVIDER_SHA256` in the three production Dockerfiles ([`DEPENDENCY_PINNING.md`](DEPENDENCY_PINNING.md), row 11). Neither safety net sees it: Trivy reads package databases, so a library built from source is invisible to it, and Dependabot has no ecosystem for a source tarball named by a build argument.

The `openssl-pin-check` workflow ([`.github/workflows/openssl-pin-check.yml`](../.github/workflows/openssl-pin-check.yml)) closes the gap. Daily, and on demand via *Run workflow*, it:

1. Lists OpenSSL's release tags with `git ls-remote` (no API token, no rate limit) and takes the newest full release in the pinned core library's series (`3.5.x` for a 3.5 pin; never `3.6.0` or a pre-release).
2. Takes that release's SHA-256 from its published `.sha256` asset. A tag pushed before its release is published has no asset yet, so the pin is kept until a later run.
3. Raises, or updates in place, a single pull request moving the core library's version and checksum in all three Dockerfiles and its version in `third-party-notices/README.md`. The PR touches the Dockerfiles, so `JIM CI: FIPS mode` runs on it and proves the images still start in FIPS mode under the new core.
4. Fails, proposing nothing, if the release the images already pin now publishes a different checksum. A released source tarball does not change; that is for a person to investigate.

**It never moves the FIPS provider.** The provider moves only to a version with its own FIPS 140-3 certificate, by hand, together with `FipsModeEvaluator.ValidatedProviderVersion` and `test/ci/fips/Invoke-FipsModeCheck.ps1`. A provider runs under the same or a later core library, so a core-only bump is always allowed. Nothing watches for a newly validated provider: validations are years apart and published by NIST's CMVP rather than in any feed a bot could read reliably, so review the module's certificate when you work on FIPS mode.

Backing scripts: [`.github/scripts/check-openssl-pin.ps1`](../.github/scripts/check-openssl-pin.ps1) (detection and the `-Apply` rewrite; needs only `git` and HTTPS to github.com) and the shared [`.github/scripts/open-pin-pr.ps1`](../.github/scripts/open-pin-pr.ps1). **Identity** is the same `jim-automation` App as the other two checks.

Evaluate an `openssl-pin-check` PR by reading the release's notes (linked from the PR) for anything affecting what JIM uses (TLS, X.509, the algorithms in [`docs/administration/cryptography.md`](../docs/administration/cryptography.md)), confirming `JIM CI: FIPS mode` passed, then squash-merging.

##### Upstream issue watch (`upstream-watch`)

Some JIM issues can only move once another project closes an issue of its own: #3363 waits on Keycloak signing tokens with ML-DSA (keycloak/keycloak#44143), and #3323 waits on IdentityModel defining a hash for `at_hash` on ML-DSA tokens. Nothing else tells us when that happens. The images and packages involved are not on Dependabot, and a personal GitHub subscription depends on one person's inbox.

The `upstream-watch` workflow ([`.github/workflows/upstream-watch.yml`](../.github/workflows/upstream-watch.yml), "JIM Bot: Upstream issue watch") closes the gap. Weekly, and on demand via *Run workflow*, [`.github/scripts/check-upstream-issues.ps1`](../.github/scripts/check-upstream-issues.ps1) reads each pair in [`.github/upstream-watch.json`](../.github/upstream-watch.json) and, once the upstream issue is closed, posts one comment on the JIM issue saying so: when it closed, and whether as completed or as not planned. A hidden marker in the comment stops a second one on a later run. Anyone watching the JIM issue is notified. It runs on GitHub-hosted runners with `GITHUB_TOKEN`, so the self-hosted runner allowlist does not apply.

- **To watch another upstream issue,** add an entry: `{"upstream": "owner/repo#n", "issue": <JIM issue>, "reason": "<what JIM is waiting for>"}`. A pull request that changes the list runs the check as a dry run, so a malformed entry or an already-closed JIM issue fails before merge.
- **When the alert arrives,** pick the JIM issue up and remove its entry in the same change.
- **It is built to be deleted.** An entry whose JIM issue is closed fails the weekly run until it is removed, so a forgotten entry cannot linger. When the last entry goes, the run fails saying so: delete the workflow, the script, `.github/upstream-watch.json`, `.github/scripts/Tests/CheckUpstreamIssues.Tests.ps1` and this section, rather than leave a job that checks nothing.

##### When the scan-images gate blocks on an upstream-only CVE

The `scan-images` CI job fails the build whenever Trivy reports a fixable HIGH or CRITICAL CVE (CVSS >= 7.0) in any built production image. "Fixable" means an upstream-patched version of the affected package exists. The release workflow runs the same scan before it pushes each image: both call `.github/scripts/Invoke-TrivyImageScan.ps1`, with the scanner pinned in `.github/trivy-image.txt`, so a release blocks on exactly what CI blocks on (#2075).

Because every production stage runs `apt-get upgrade` at build time, and the CI and release builds date that layer's cache key so it is rebuilt daily, an Ubuntu fix reaches the image on the next build, whether or not Microsoft has rebuilt the base image yet. The gap that remains is between the advisory being published and the fix reaching the Ubuntu archive (Trivy does not count a CVE as fixable until then), and, for the .NET runtime itself, between the advisory and Microsoft's servicing release. In that gap Trivy can correctly flag a CVE as "fixable upstream" even though no build of ours can apply the fix.

When this happens, every PR and every push to `main` will fail the `scan-images` job until the fix is published (for a .NET runtime CVE, Dependabot proposes the refreshed digest) or a documented workaround is applied.

**Response options, in order of preference:**

1. **Wait for the upstream publish.** This is the default and best response when the CVE risk is acceptable to wait out. For a .NET runtime CVE, check https://mcr.microsoft.com/en-us/product/dotnet/runtime/tags for the current published digest of `10.0-resolute`; if it differs from what is pinned in the Dockerfiles, bump the digest manually (or wait for Dependabot to propose it).

2. **Suppress the CVE via [`.trivyignore`](../.trivyignore)** when the reported CVE is a verified false positive (the image is already patched but Trivy over-reports) or when the vulnerability is already mitigated at the application layer (e.g., a NuGet pin overrides the in-box assembly). See "Trivy CVE suppressions" below for the required justification format. This is preferable to option 3 because it scopes the suppression to specific CVEs rather than lowering the entire threshold.

3. **Temporarily lower the gate threshold from HIGH to CRITICAL** in `.github/scripts/Invoke-TrivyImageScan.ps1` (the `7.0` in the gate section) if the blocking CVE is HIGH but not CRITICAL and the work jam is unacceptable. It lowers the release gate too, since the release runs the same script. **Revert as soon as the underlying CVE is resolved.**

4. **Dismiss the specific alert** in the GitHub Security tab with a "won't fix - upstream dependency" reason and a comment explaining why. This requires the alert to first reach the Security tab via SARIF upload, which it will on every CI run. Dismissal only suppresses the specific alert; if the same CVE is detected against a different package or a new image, it reappears.

**Do not** add `continue-on-error: true` to the scan step. That permanently weakens the gate and is not the same as a documented temporary downgrade.

The choice between options 1-4 depends on the specific CVE, its CVSS score, the nature of the affected component, and how long upstream is likely to take. There is no pre-baked policy because the right answer is genuinely case-dependent. When in doubt, escalate to a maintainer.

##### Trivy CVE suppressions (`.trivyignore`)

A repo-root [`.trivyignore`](../.trivyignore) file suppresses individual CVEs from the `scan-images` job. It is wired into `.github/workflows/ci.yml` via the `--ignorefile .trivyignore` argument on the Trivy invocation; Trivy drops suppressed findings from the SARIF output entirely, so they do not reach the custom PowerShell filter or the GitHub Security tab.

**When to add a suppression:**

- **Verified false positive**: the image is already patched but Trivy still reports the CVE (common with .NET in-box assemblies where the patched DLL's file version can still read as pre-patch, causing Trivy to match it against the GHSA's NuGet version range).
- **Mitigated at the application layer**: JIM pins a newer NuGet version that overrides the in-box assembly at publish, eliminating the real exploit surface even though the base image still contains the older copy. Cross-reference the mitigating PR.
- **Not exploitable in JIM's usage**: the vulnerable code path is not reached by JIM at runtime. Document which class/API is affected and why it is unreachable.

**When NOT to add a suppression:**

- The CVE is genuinely exploitable and no mitigation exists. Fix it (options 1, 3, or 4 above).
- To skip the scan to unblock work without investigation. Always investigate first.
- Without a concrete mitigation story. "Won't fix" dismissals belong in the GitHub Security tab (option 5), not in the codebase.

**Required format:**

Every CVE entry in `.trivyignore` MUST be preceded by a comment block containing:

1. **CVE ID(s)** being suppressed
2. **Affected component** (package name and version range)
3. **Why Trivy flags it** (false positive mechanism or mitigation chain)
4. **Where the real mitigation lives** (PR number, NuGet pin, or code reference)
5. **Review date**: typically 3 months out. This is the hook to re-check whether the suppression is still needed (e.g., Trivy's matching may have been corrected, or the upstream image may have been rebuilt).

See the existing entries in `.trivyignore` for the canonical format. PR [#581](https://github.com/TetronIO/JIM/pull/581) established this pattern for `CVE-2026-26171` and `CVE-2026-33116`.

**Review discipline:**

Suppressions that pass their review date without action are a quiet failure mode: stale suppressions silently mask real vulnerabilities. When touching `.trivyignore` for any reason, re-evaluate entries whose review date has passed. Remove entries that are no longer justified; extend the review date with a fresh justification if they still are.

#### GitHub Actions

Every third-party and first-party action in `.github/workflows/*.yml` is pinned by its full 40-character commit SHA, with the human-readable version tag preserved as a trailing comment:

```yaml
- uses: actions/checkout@34e114876b0b11c390a56381ad16ebd13914f8d5  # v4.3.1
```

This protects against tag-rewrite attacks: the `v4` tag is mutable and can be silently moved to a malicious commit, but a 40-char commit SHA is immutable. SHA pinning is required for alignment with UK Software Security Code of Practice Principle 5 (Protect the build environment) and GitHub's own [security hardening for GitHub Actions](https://docs.github.com/en/actions/security-for-github-actions/security-guides/security-hardening-for-github-actions) guidance.

**Adding a new action:**

1. Find the version tag you want to use (e.g., `v4.3.1`) on the action's repository.
2. Resolve the tag to its commit SHA. For lightweight tags:
   ```bash
   git ls-remote --tags https://github.com/owner/repo.git v4.3.1
   ```
   For annotated tags, dereference with `^{}`:
   ```bash
   git ls-remote --tags https://github.com/owner/repo.git 'v4.3.1^{}'
   ```
   (If the first form returns a SHA and a `v4.3.1^{}` entry exists, the lightweight SHA is the tag object; use the dereferenced SHA as the commit.)
3. Write the reference as `owner/repo@<40-char-sha>  # v4.3.1` (two spaces before the `#`, matching existing style).
4. Pin to a tagged release, not to a moving major-version tag's tip. If a repo's major tag (e.g., `v3`) is ahead of the latest semver release, pin to the latest semver release instead; this is more auditable and matches what Dependabot will track.

**Ongoing updates** are handled by Dependabot, which natively understands SHA-pinned actions. When a new version tag moves the underlying commit, Dependabot opens a PR that updates both the SHA and the version comment. Before merging, review the action's changelog for any changes to inputs, outputs, or behaviour.

### Migrations
There is no manual step: `jim.worker` applies any pending migrations when it starts, and `jim.web` and `jim.scheduler` wait for it before serving. To pick up a new migration, rebuild and restart the worker (`jim-build-worker`).

To add a migration, run EF on the host against the project, not inside a container; the service images are built on the ASP.NET runtime base and carry no .NET SDK or `dotnet-ef` tool:
```bash
dotnet ef migrations add MigrationName --project src/JIM.PostgresData
```

## File Connector Setup

The JIM File Connector imports and exports identity data via CSV files. JIM ships with a Docker-managed named volume (`jim-connector-files-volume`) mounted at `/connector-files` inside both the JIM Web and JIM Worker containers. The connector reads and writes paths under that directory. The customer-facing reference is in [docs/connectors/jim-file-connector.md](../docs/connectors/jim-file-connector.md); this section is the developer-flavour view.

### Why a named volume

The worker container runs as the non-root `app` user (UID 1654). Bind-mounting a host directory into the container preserves the host UID, which usually doesn't match, so JIM can't write to it without explicit `chown` or mount-option intervention. Docker-managed named volumes inherit ownership from the container's mount point at first mount, so `app` always has read/write access. For dev and for the default customer deployment we use the named volume; for integration with external systems that write to fixed host paths, customers bind-mount over a subdirectory of `/connector-files`.

This is the same model dev and production use; there is no special dev override.

### Getting files into the volume during dev

Use `docker cp` against the worker container:

```bash
docker cp ./Users.csv jim.worker:/connector-files/Users.csv
```

The integration test harness uses the helper `Copy-CsvToConnectorFiles` in `test/integration/utils/Test-Helpers.ps1` to push test CSVs to `/connector-files/test-data/`; see `Generate-TestCSV.ps1` for the seeding pattern.

### Getting files out of the volume

```bash
docker cp jim.worker:/connector-files/Exports.csv ./Exports.csv
```

For ongoing/automated extraction, customers run a sidecar service or scheduled job that mounts the same volume and ships files elsewhere (SFTP, blob storage, etc.).

### Configuring the File Connector in JIM

When creating a Connected System with the File Connector, set the **File Path** to a path under `/connector-files`, e.g. `/connector-files/Users.csv`. The UI's file browser starts at `/connector-files` and shows what's currently in the volume.

### Network Share Access (Bind-mount over a subdirectory)

When integrating with an external system that writes files to a fixed location (commonly an SMB or NFS share already mounted on the host), bind-mount that path over a subdirectory of `/connector-files`:

```yaml
# In your production overlay or docker-compose.override.yml
services:
  jim.worker:
    volumes:
      - /mnt/hr-extracts:/connector-files/hr-input
  jim.web:
    volumes:
      - /mnt/hr-extracts:/connector-files/hr-input
```

JIM still sees `/connector-files` as a single filesystem; only the `hr-input` subdirectory comes from the host. The File Connector setting becomes `/connector-files/hr-input/employees.csv`.

For bind-mounted host paths, ensure the host files are readable/writable by UID 1654: either `chown 1654:1654 /mnt/hr-extracts` or set mount options like `uid=1654,gid=1654` for CIFS/NFS.

### Troubleshooting

**File not found**: confirm the file is in the volume: `docker exec jim.worker ls /connector-files`. For bind-mounted subdirs, verify the host path is mounted: `docker compose config | grep connector-files`.

**Access denied during export**: the JIM worker (UID 1654) doesn't have write access to a bind-mounted host path. Either `chown -R 1654:1654 /your/host/path` or set the mount UID. The default named volume doesn't have this problem.

**Permission errors surface as RPEIs**: `Access to the path … is denied` will appear on the Activity for the failing import or export, not be silently swallowed.

## PowerShell Module Development

The JIM PowerShell module (`src/JIM.PowerShell/`) provides cmdlets for scripting and automation. It's designed to work with the JIM API.

> **For production installation** (PowerShell Gallery or air-gapped), see the [Deployment Guide - PowerShell Module](../docs/administration/deployment.md#powershell-module). This section covers development and contribution workflows only.

### Module Structure

```
src/JIM.PowerShell/
+-- JIM.psd1              # Module manifest
+-- JIM.psm1              # Module loader
+-- Public/               # Exported cmdlets
|   +-- Activities/       # Get-JIMActivity, Get-JIMActivityItem
|   +-- ApiKeys/          # *-JIMApiKey cmdlets
|   +-- Certificates/     # *-JIMCertificate cmdlets
|   +-- Connection/       # Connect-JIM, Disconnect-JIM, Test-JIMConnection
|   +-- ConnectedSystems/ # *-JIMConnectedSystem cmdlets
|   +-- ExampleData/   # *-JIMExampleData* cmdlets
|   +-- Metaverse/        # *-JIMMetaverse* cmdlets
|   +-- RunProfiles/      # *-JIMRunProfile cmdlets
|   +-- SyncRules/        # *-JIMSyncRule cmdlets
+-- Private/              # Internal helper functions
+-- Tests/                # Pester tests
```

### Loading the Module in Devcontainer

The module is automatically available. Import it with:

```powershell
# Import from the repository
Import-Module ./src/JIM.PowerShell -Force

# Verify it loaded
Get-Module JIM
```

### Connecting to JIM

JIM supports two authentication methods for the PowerShell module:

#### Interactive Browser Authentication (Default)

Opens your default browser for SSO sign-in. This is the recommended method for interactive sessions:

```powershell
# Connect interactively - opens browser for SSO authentication
Connect-JIM -Url "http://localhost:5200"

# Force re-authentication even if already connected
Connect-JIM -Url "http://localhost:5200" -Force

# Specify custom timeout for browser authentication (default: 300 seconds)
Connect-JIM -Url "http://localhost:5200" -TimeoutSeconds 120
```

#### API Key Authentication (Automation)

Use API keys for scripts and automation where interactive sign-in isn't possible:

```powershell
# Connect using an API key (recommended for automation)
Connect-JIM -Url "http://localhost:5200" -ApiKey "jim_ak_xxxxxxxxxxxx"
```

#### Testing and Managing Connections

```powershell
# Test the connection and view status
Test-JIMConnection

# Example output for OAuth connection:
# Connected      : True
# Url            : http://localhost:5200
# AuthMethod     : OAuth
# Status         : Healthy
# Message        : Connection successful
# TokenExpiresAt : 28/01/2026 22:30:00

# Quick check if connected (returns $true/$false)
Test-JIMConnection -Quiet

# Disconnect when done
Disconnect-JIM
```

### Running Pester Tests

```bash
# Run all PowerShell module tests
jim-test-ps
```

### Adding a New Cmdlet

1. **Create the cmdlet file** in the appropriate `Public/` subdirectory:
   ```powershell
   # Public/MyCategory/Verb-JIMNoun.ps1
   function Verb-JIMNoun {
       [CmdletBinding()]
       param(
           [Parameter(Mandatory = $true)]
           [string]$RequiredParam,

           [Parameter()]
           [string]$OptionalParam
       )

       # Ensure connected
       if (-not $script:JIMConnection) {
           throw "Not connected to JIM. Use Connect-JIM first."
       }

       # Make API call
       $response = Invoke-JIMApiRequest -Method Get -Endpoint "api/v1/endpoint"
       return $response
   }
   ```

2. **Add to module manifest** (`JIM.psd1`):
   - Add to `FunctionsToExport` array

3. **Write Pester tests** in `Tests/`:
   ```powershell
   # Tests/MyCategory.Tests.ps1
   Describe "Verb-JIMNoun" {
       BeforeAll {
           Import-Module $PSScriptRoot/../JIM.psd1 -Force
       }

       It "Should throw when not connected" {
           { Verb-JIMNoun -RequiredParam "test" } | Should -Throw "*Not connected*"
       }

       # More tests...
   }
   ```

4. **Test the cmdlet**:
   ```powershell
   Import-Module ./src/JIM.PowerShell -Force
   # Start JIM stack first: jim-stack
   Connect-JIM -BaseUrl "http://localhost:5200" -ApiKey "your-api-key"
   Verb-JIMNoun -RequiredParam "value"
   ```

### Naming Conventions

- **Cmdlet names**: Use approved PowerShell verbs (`Get`, `Set`, `New`, `Remove`, `Invoke`, `Start`, `Stop`)
- **Noun prefix**: Always use `JIM` prefix (e.g., `Get-JIMActivity`, `New-JIMSyncRule`)
- **Parameters**: Use PascalCase, support both ID and Name where applicable
- **Output**: Cmdlets return objects with **PascalCase** property names. This is applied centrally: `Invoke-JIMApi` normalises the REST API's camelCase JSON via the `ConvertTo-JIMOutputObject` private helper, so do NOT hand-roll per-cmdlet casing or add `Add-Member` renames for it. Dynamic-key dictionaries (attribute-value maps, log properties) keep their keys verbatim; if a new endpoint returns a dictionary keyed by user data, register its camelCase wire property name in `ConvertTo-JIMOutputObject`'s opaque-key list (`$script:JIMOpaqueValueProperties`), or its keys will be wrongly PascalCased.
- **British English**: Use British spelling in descriptions and comments

### Common Patterns

**Name-based parameter alternatives**:
```powershell
# Support both -ConnectedSystemId and -ConnectedSystemName
param(
    [Parameter(Mandatory = $true, ParameterSetName = "ById")]
    [Guid]$ConnectedSystemId,

    [Parameter(Mandatory = $true, ParameterSetName = "ByName")]
    [string]$ConnectedSystemName
)

# Resolve name to ID if needed
if ($PSCmdlet.ParameterSetName -eq "ByName") {
    $system = Get-JIMConnectedSystem -Name $ConnectedSystemName
    if (-not $system) {
        throw "Connected System '$ConnectedSystemName' not found"
    }
    $ConnectedSystemId = $system.Id
}
```

**Using the internal API helper**:

Call `Invoke-JIMApi` (not the inner `Invoke-JIMApiRequest`): it is the single choke point that handles auth, token refresh, and normalises the response to PascalCase property names. Calling `Invoke-JIMApiRequest` directly bypasses that normalisation and leaks the wire's camelCase casing.

```powershell
# GET request
$result = Invoke-JIMApi -Method GET -Endpoint "/api/v1/connected-systems"

# POST with body
$body = @{ Name = "Test"; Description = "Test system" }
$result = Invoke-JIMApi -Method POST -Endpoint "/api/v1/connected-systems" -Body $body

# DELETE
Invoke-JIMApi -Method DELETE -Endpoint "/api/v1/connected-systems/$id"
```

## Common Development Tasks

> **Note**: All `dotnet` commands below work out of the box in Codespaces. Use shell aliases like `jim-compile`, `jim-test`, and `jim-migrate` for convenience. Run `jim` to see all available aliases.

### Adding a New Connector
1. Create class implementing `IConnector` (and capability interfaces)
2. Add to `src/JIM.Connectors` project or create new project
3. Register in DI container
4. Add `ConnectorDefinition` entry in database seeding
5. Create configuration UI in JIM.Web
6. Add tests in `test/JIM.Connectors.Tests`

### Adding a New Metaverse Object Type
1. Add enum value to `MetaverseObjectType`
2. Create seeding data in `SeedingServer`
3. Define required attributes
4. Add UI pages for management
5. Update Synchronisation Rules to support new type

### Adding a New API Endpoint
1. Add method to appropriate controller in `src/JIM.Web/Controllers/Api/`
2. Use DTOs for request/response (in `src/JIM.Web/Models/Api/`)
3. Add XML comments for OpenAPI documentation
4. Add authorisation attributes if needed
5. Test via the Scalar API reference at `/api/reference` (available in every environment)

### Modifying Database Schema
1. Update entity classes in `src/JIM.Models/Models/`
2. Update `JimDbContext` if needed (Fluent API)
3. Create migration: `dotnet ef migrations add MigrationName --project src/JIM.PostgresData`
4. Review generated migration
5. Test migration: `dotnet ef database update --project src/JIM.PostgresData`
6. Commit migration files

## Troubleshooting

**Build Errors**:
- Ensure .NET 10.0 SDK installed: `dotnet --version` (should show 10.0.x)
- Restore NuGet packages: `dotnet restore JIM.sln` or use `jim-compile` alias
- Clean build: `dotnet clean && dotnet build JIM.sln`

**Database Connection**:
- Start PostgreSQL: `jim-db`
- Verify PostgreSQL running: `docker compose ps`
- Check connection string in `.env`
- Apply migrations: `jim-migrate`

**Authentication Failures**:
- Verify SSO configuration in `.env`
- Check OIDC authority is accessible
- Review callback URL registration in IdP
- Ensure callback URLs include your Codespaces URL

**Worker Not Processing Tasks**:
- Check worker service is running: `docker compose logs jim.worker`
- Verify tasks in database: Check `WorkerTasks` table
- Review worker logs for errors
- An Activity that failed with "The Worker stopped this run because its memory was nearly exhausted", or one abandoned by a restart with memory low on the last heartbeat, means the Worker ran short of memory: check the Memory row under Service Health and see [Troubleshooting Worker Restarts and Memory](../docs/administration/troubleshooting-worker.md)

**Codespaces Issues**:
- **Port Forwarding**: Ensure ports are set to public if accessing from external browser
- **PostgreSQL Memory**: If database crashes (OOM), check that `shm_size` and `shared_buffers` are tuned for your host - see [PostgreSQL Tuning](#postgresql-tuning) above
- **Docker Issues**: Restart Codespace or rebuild container if Docker daemon issues occur
- **Missing Aliases**: Run `source ~/.zshrc` or restart terminal if shell aliases not available

**Commit Signing Issues**:
- **"Commit signing is not enabled" when committing**: the pre-commit hook detected that `commit.gpgsign` is false. Run `jim-setup-signing` to reconfigure, or see [Commit Signing](#6-commit-signing-mandatory) for manual setup.
- **"SSH agent not available or has no keys" when committing**: the hook covers two different failures and cannot tell them apart, so check which you have before reaching for a rebuild. `echo "$SSH_AUTH_SOCK"` inside the container: no socket means forwarding is not set up and a rebuild is needed; a socket that exists while `ssh-add -l` says "The agent has no identities" means the host agent is merely empty, so `ssh-add` on the host fixes it immediately with no rebuild. See the host-side prerequisites in [Commit Signing](#6-commit-signing-mandatory) for your OS, including how to stop the host agent emptying itself at every reboot.
- **Commits show as "Unverified" on GitHub**: your SSH key is signing commits correctly but has not been registered as a *Signing Key* on GitHub. Visit https://github.com/settings/keys and add your public key a second time with type "Signing Key" (this is separate from the authentication key registration). See [Commit Signing](#6-commit-signing-mandatory) for details.
- **Signing worked yesterday, fails today**: almost always a host reboot emptying the agent, which macOS and Linux do by default. Run `ssh-add -l` on the host; if it is empty, `ssh-add` the key and commit again, with no rebuild and nothing to re-run inside the container. To stop it recurring, set the agent up to reload the key at login per your OS in [Commit Signing](#6-commit-signing-mandatory).
- **"Current user GPG signing disabled" in a Codespace**: `gh-gpgsign` signs via the GitHub API, which is refusing because GPG verification is not enabled for your account. Enable it at github.com/settings/codespaces (*GPG verification*, then allow this repository or all repositories), then restart the Codespace (Stop then Start, or rebuild) so a fresh token carries the capability; the running token will not pick it up until then. See [Commit Signing](#6-commit-signing-mandatory).
- **"403 | Author is invalid" in a Codespace**: `gh-gpgsign` refused because the commit *author* email is not one GitHub will attribute to your account (typically a personal address blocked by your *Keep my email address private* setting). The setup script normally forces your `@users.noreply.github.com` address to avoid this; if you still hit it, run `jim-setup-signing` to reconfigure, and check `git config user.email` resolves to an `@users.noreply.github.com` address. See [Commit Signing](#6-commit-signing-mandatory).

**Works In Dev But Fails In CI**: the devcontainer image (`mcr.microsoft.com/devcontainers/dotnet:1-10.0-bookworm`) is not digest-pinned; it tracks the upstream `:1-10.0-bookworm` tag which can change over time. If you see a build or test succeed in your devcontainer but fail in CI (or vice versa), check whether the devcontainer image has drifted from what CI is running. Rebuild the devcontainer to pick up the latest image. If this category of problem becomes frequent, consider revisiting whether to digest-pin the devcontainer image (currently left unpinned to reduce maintenance burden since dev-only images are not part of customer-shipped artefacts).

## Best Practices Summary

1. **Follow the layers**: Respect architectural boundaries
2. **Use dependency injection**: Constructor injection for all services
3. **Async all the way**: All I/O operations async
4. **Repository pattern**: Never access DbContext directly from application layer
5. **Log comprehensively**: Use Serilog with structured logging
6. **Sanitise log arguments**: Wrap all user-controlled `string?` values with `LogSanitiser.Sanitise()` from `JIM.Utilities` before passing them as arguments to any log call; prevents log injection (CWE-117). Integers, GUIDs, enums, and DateTimes are safe without wrapping.
7. **Validate input**: All user input validated at API/UI boundary
8. **Handle errors gracefully**: Try-catch, log, return meaningful responses
9. **Test thoroughly**: Unit tests for business logic, integration tests for data layer
10. **Secure by default**: OIDC/SSO required, no hardcoded secrets
11. **Document via code**: XML comments, clear naming, self-documenting code

## Resources

- **Repository**: https://github.com/TetronIO/JIM
- **Licensing**: https://junctional.io/license
- **Documentation**: `/home/user/JIM/README.md`
- **.NET Docs**: https://learn.microsoft.com/dotnet/
- **EF Core**: https://learn.microsoft.com/ef/core/
- **Blazor**: https://learn.microsoft.com/aspnet/core/blazor/
- **MudBlazor**: https://mudblazor.com/

---

**Last Updated**: 2026-10-29
**Version**: 1.7
**Applies to**: JIM v0.17.x (NET 10.0)
