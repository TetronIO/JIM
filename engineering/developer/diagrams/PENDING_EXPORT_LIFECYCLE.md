# Pending Export Lifecycle

> Last updated: 2026-10-29, JIM v0.17.0

This diagram shows the full lifecycle of a Pending Export from creation during synchronisation, through export execution, to confirmation during a confirming import. Pending Exports are the mechanism by which JIM propagates changes from the metaverse to target Connected Systems.

## State Diagram

```mermaid
stateDiagram-v2
    [*] --> Pending: Created during Sync<br/>(export evaluation)

    Pending --> [*]: Never-exported provisioning<br/>cancelled with its CSO,<br/>or every queued change withdrawn<br/>(target already holds the value,<br/>or nothing authorises it any more)

    Pending --> Executing: Export run starts<br/>batch marked executing<br/>(call-based connectors)

    Pending --> ExportNotConfirmed: File-based export throws,<br/>or an auto-confirmed file export<br/>whose values could not be recorded<br/>(file exports are never marked Executing)

    Pending --> Exported: File-based export succeeds<br/>on a connector that does<br/>not auto-confirm

    Pending --> [*]: File-based export succeeds<br/>on an auto-confirming connector,<br/>or a file Delete for a CSO whose<br/>provisioning was never confirmed<br/>(PE deleted, and the CSO for a Delete)

    Executing --> Exported: Connector reports<br/>success, or worker start<br/>recovery when a change<br/>was already sent

    Executing --> Pending: Connector reports failure<br/>or the batch fails (a failed attempt,<br/>sent again at the next export run),<br/>or written in part while<br/>references are still owed,<br/>or a generated value already in use<br/>was corrected (no attempt counted),<br/>or the run is cancelled before<br/>it is written (no attempt counted),<br/>or worker start recovery<br/>when nothing was sent

    Executing --> Parked: Value already in use and<br/>another Connected System holds it<br/>(Needs Decision, Unique Value Generation)

    Executing --> [*]: Delete succeeds for a CSO whose<br/>provisioning was never confirmed<br/>(PE and CSO deleted)

    Parked --> Pending: The decision is made<br/>(allow the rename, try again,<br/>or the generation configuration changes)

    Exported --> [*]: Confirming import confirms<br/>all attribute values match<br/>(PE deleted)

    Exported --> ExportNotConfirmed: Confirming import finds<br/>attribute values don't match,<br/>or a Full Import never returned<br/>an exported Create

    Exported --> Exported: Values don't match, or the import<br/>did not return the object,<br/>and it was last exported inside the<br/>Connector's settling window, #3210, #3224<br/>(held, stated on the RPEI, not sent again)

    Exported --> Pending: Confirmed, but changes appended<br/>while a Create awaited confirmation<br/>remain (now an Update)

    ExportNotConfirmed --> Executing: Next export run,<br/>however many times it<br/>has been sent before

    ExportNotConfirmed --> Pending: Sync re-evaluates<br/>and reasserts changes

    ExportNotConfirmed --> [*]: Every queued change withdrawn<br/>(as from Pending),<br/>or a confirming import<br/>confirms what remains

    note right of Pending
        Initial state.
        Created by EvaluateExportRules
        during Full/Delta Sync.
        Also the retry state after a
        failed attempt: ErrorCount and
        FailingSince record the run of
        failures, cleared on success.
    end note
    note right of Exported
        Awaiting confirmation.
        Confirming import checks if
        CSO attributes match expected values.
        An exported Create is never
        re-sent while it waits.
    end note
    note left of ExportNotConfirmed
        Sent, not confirmed.
        Sent again at the next
        export run, with no wait.
    end note
    note left of Parked
        Held for an administrator's
        decision. Never exported,
        no attempt counted, and
        never touched by reconciliation.
    end note
```

A change type withheld by a Run Profile export limit (#1629) never leaves `Pending`: the export run does not mark it, attempt it, or record anything against it.

**There is no Failed status (#2119).** JIM never gives up on a Pending Export: one the Connected System refuses, or whose value an import never confirms, is attempted again at every export run, with no wait in between, and reported on every run until the cause is fixed. The status that used to end the lifecycle after five attempts, with its `MaxRetries` limit and `NextRetryAt` backoff, is gone (its ordinal, 3, is retired), and Pending Exports left `Failed` were queued again on upgrade. A failing export is told apart by `FailingSince`, set on the first failed attempt of a run and cleared, with `ErrorCount` and the error message, when an attempt succeeds; it drives the portal's **Failing Since** column and **Failing only** filter, the Connected System page's **Failing Exports** count, and `Get-JIMPendingExport -Failing`.

## Full Lifecycle Across Operations

A Pending Export's journey typically spans three separate Run Profile executions:

```mermaid
flowchart LR
    subgraph "1. Sync (Full or Delta)"
        SyncStart[MVO attribute changes<br/>during inbound flow<br/>incl. attribute recall +<br/>#91 next-contributor re-election] --> CheckDelete{MVO queued for<br/>immediate deletion?}
        CheckDelete -->|Yes| SkipDelete[Skip export evaluation<br/>MVO about to be deleted;<br/>work would be discarded #390<br/>No PE created]
        CheckDelete -->|No| EvalExport[EvaluateExportRules:<br/>Find export Synchronisation Rules<br/>for MVO type]
        EvalExport --> InScope{MVO in scope<br/>for export rule?}
        InScope -->|No| EvalDeprov[Evaluate deprovisioning:<br/>Create Delete PE if CSO exists<br/>Cancel never-exported provisioning<br/>instead, #1681]
        InScope -->|Yes| MapAttrs[Map MVO attributes<br/>to CSO attributes<br/>via export Synchronisation Rule mappings]
        MapAttrs --> NetChange{No-net-change<br/>detection}
        NetChange -->|CSO already current| Skip[Skip - no PE created<br/>Target already has correct values<br/>Withdraw any change still queued<br/>for it; empty Update PE deleted<br/>Withdrawal recorded on the item]
        NetChange -->|Changes needed| CheckExisting{Existing CSO<br/>in target system?}
        CheckExisting -->|Yes, of another<br/>Object Type| TypeConflict[No PE: the MVO's one CSO<br/>in this system is of another<br/>Object Type, #1344<br/>RPEI: CouldNotExportDueTo<br/>ExistingConnectedSystemObject]
        CheckExisting -->|Yes| CreateUpdatePE[Create PE:<br/>ChangeType = Update<br/>Status = Pending]
        CheckExisting -->|Yes, PendingProvisioning,<br/>Create not yet sent| RestageCreate[Restage the Create<br/>from the latest MVO state]
        CheckExisting -->|Yes, PendingProvisioning,<br/>Create already sent| AppendChanges[Append the changes to the<br/>exported Create as Pending, #1687<br/>they travel as one Update<br/>once the Create is confirmed]
        CheckExisting -->|No| CreateCreatePE[Create PE:<br/>ChangeType = Create<br/>Status = Pending<br/>Provision new CSO]
        CreateUpdatePE --> FlushReconcile
        CreateCreatePE --> FlushReconcile
        RestageCreate --> FlushReconcile
        AppendChanges --> FlushReconcile
        EvalDeprov --> FlushReconcile
        FlushReconcile[Flush-time reconciliation:<br/>CREATE+DELETE for same CSO<br/>cancels both no net change<br/>UPDATE+DELETE cancels UPDATE<br/>keeps DELETE]
        FlushReconcile --> PersistPE[Persist remaining PEs]
    end

    subgraph "2. Export"
        Withdraw[Withdraw queued changes nothing<br/>authorises any more: rule deleted<br/>or disabled, no enabled mapping,<br/>or CSO no longer joined<br/>Empty Update PE deleted<br/>not in preview] --> GetExecutable
        GetExecutable[Get executable PEs:<br/>Status = Pending or<br/>ExportNotConfirmed, or an<br/>Exported Update with changes<br/>still to send<br/>no count or age of failed<br/>attempts keeps one out, #2119<br/>exported Creates skipped<br/>types over a Run Profile limit withheld] --> MarkExec[Mark batch:<br/>Status = Executing]
        MarkExec --> ConnExport[Connector executes<br/>export operations]
        ConnExport --> Success{Success?}
        Success -->|Yes, Create| ProvResult[Status = Exported<br/>Capture new external ID<br/>RPEI: Exported]
        Success -->|Yes, Update| ExpResult[Status = Exported<br/>RPEI: Exported]
        Success -->|Yes, in part| PartResult[References still owed, #1398<br/>Status = Pending<br/>Create becomes Update<br/>RPEI: Exported]
        Success -->|Yes, Delete| DeprovResult[Status = Exported<br/>RPEI: Deprovisioned<br/>Never-confirmed provisioning,<br/>or auto-confirmed #1936:<br/>delete PE + CSO now, #1685]
        Success -->|Value already in use, #242| CollisionResult[Collision Remediation:<br/>corrected, Status = Pending<br/>for the next sync to re-stage<br/>needs a decision, Status = Parked<br/>no attempt counted either way]
        Success -->|No| FailResult[Failed attempt, #2119:<br/>ErrorCount + 1, FailingSince<br/>set on the first, error kept<br/>Status = Pending<br/>RPEI names the error]
        ProvResult --> OptimisticApply
        ExpResult --> OptimisticApply[Optimistic apply #1079:<br/>Project exported attribute<br/>changes onto the CSO's<br/>in-memory + persisted values<br/>every export path, #1936,<br/>never stamps LastUpdated/Status]
        PartResult --> OptimisticApply
    end

    subgraph "3. Confirming Import"
        ImportData[Import fresh data<br/>from target system] --> Reconcile[Reconcile each PE for a CSO<br/>the import returned: compare<br/>its attribute changes against<br/>imported CSO values<br/>Executing and Parked PEs skipped]
        Reconcile --> AllMatch{Any changes<br/>remain?}
        AllMatch -->|No| DeletePE[Delete PE<br/>Export confirmed<br/>PE lifecycle complete]
        AllMatch -->|Yes| Remaining[Remove confirmed changes<br/>A Create becomes an Update:<br/>the object is proven to exist, #1695<br/>Status from what remains:<br/>unconfirmed = ExportNotConfirmed<br/>appended only = Pending<br/>RPEI: ExportNotConfirmed on<br/>every import that misses it<br/>Inside the Connector's settling<br/>window the change is held instead:<br/>status kept, RPEI outcome<br/>ExportAwaitingConfirmation, #3210]
        ImportData --> Unseen{Full Import did not return<br/>an exported Create at all?}
        Unseen -->|Yes| RetryCreate[Mark the Create for retry, #1695<br/>Status = ExportNotConfirmed<br/>RPEI: ExportNotConfirmed<br/>Delta Imports cannot prove absence<br/>Last sent inside the Connector's<br/>settling window, #3210: held instead,<br/>status kept, RPEI outcome<br/>ExportAwaitingConfirmation<br/>Where the Connector declares a window,<br/>an import that did not return the object<br/>holds it, then retries it after the window, #3224]
    end

    PersistPE --> Withdraw
    OptimisticApply --> ImportData
    FailResult -.->|Next export run| Withdraw
    CollisionResult -.->|Next sync re-stages,<br/>or the decision releases it| Withdraw
    Remaining -.->|Next export run| Withdraw
    RetryCreate -.->|Next export run| Withdraw
```

## Confirmation Happens on Import Only

Pending Exports are confirmed only by the confirming import path shown in "3. Confirming Import" above (`ISyncEngine.ReconcileCsoAgainstPendingExport`, driven by `SyncImportTaskProcessor.ReconcileSavedBatchAsync` as each update batch is saved). Synchronisation does not re-check them: every change to a CSO's values arrives through an import, so the import has always seen it first.

- An unconfirmed change is never given up on (#2119): reconciliation marks it `ExportedNotConfirmed` and reports it on every import that misses it, however many imports have, and the next export run sends it again. The Pending Export counts those imports (`NotConfirmedCount`, `NotConfirmedSince`, #3247).
- **Parked** and **Executing** Pending Exports are never touched by reconciliation. (`Parked` belongs to Unique Value Generation: a generated value the target rejected as already in use, which another Connected System holds, waits there for an administrator's decision.)
- **Executing** never outlives the run that set it (#2083): a cancelled run puts the changes it did not write back as they were, with no attempt counted, and a batch that fails as a whole records one failed attempt on each change. Only the release write itself failing, or a worker crash or restart part-way through a batch, leaves a Pending Export Executing, and those are recovered when the worker starts: to Exported if any change was already sent, so the next confirming import reconciles it, otherwise to Pending, so the next export retries it.

## Attribute-Level Status Tracking

Each attribute change within a Pending Export has its own status, enabling partial confirmation:

```mermaid
stateDiagram-v2
    [*] --> Pending: Attribute change created

    Pending --> [*]: Withdrawn before export<br/>(target already holds it,<br/>or nothing authorises it)

    Pending --> ExportedPendingConfirmation: Export run executes<br/>successfully

    ExportedPendingConfirmation --> [*]: Confirming import<br/>confirms value matches<br/>(attribute change removed from PE)

    ExportedPendingConfirmation --> ExportedNotConfirmed: Confirming import<br/>finds value mismatch

    ExportedPendingConfirmation --> ExportedPendingConfirmation: Held while an Initial Password<br/>is still owed (written with<br/>an interim value), judged<br/>at every import

    ExportedPendingConfirmation --> Pending: Released once no password<br/>is owed (interim value still<br/>there; flag cleared, no RPEI),<br/>by any import, returned or not

    ExportedPendingConfirmation --> [*]: A held change withdrawn once<br/>the Metaverse wants what the<br/>target already holds (leaver)

    ExportedNotConfirmed --> ExportedPendingConfirmation: Sent again at the<br/>next export run, however<br/>many times before (#2119)
    ExportedNotConfirmed --> ExportedNotConfirmed: Reported again by every<br/>import that does not show it,<br/>counted on the Pending Export (#3247)

    ExportedNotConfirmed --> [*]: Confirmed by a later import,<br/>or withdrawn before re-export<br/>(as from Pending)
```

There is no attribute-level `Failed` either (#2119): a change still unconfirmed after five attempts used to stop being sent. Its ordinal, 3, is retired.

## Change Types

| Type | When Created | What Happens |
|------|-------------|--------------|
| Create | No CSO exists in target system for this MVO | Provisions new object in target system. Connector creates object + sets attributes. PE captures DN template + all attributes. Once exported it is never re-sent while awaiting confirmation; changes arriving meanwhile are appended to it, and it becomes an Update once an import confirms the object exists. |
| Update | CSO exists but attributes differ from MVO values | Updates existing object attributes. Only changed attributes are included. No-net-change detection avoids unnecessary exports. |
| Delete | MVO deletion rule triggered, or MVO falls out of export scope | Removes object from target system. Created by EvaluateMvoDeletionAsync or EvaluateOutOfScopeExportsAsync, and reported as a `DeprovisionQueued` outcome on the execution item of the object that was deleted or left scope, which is also recorded as the Delete's queueing item (#1223, #1925). On success the PE goes to Exported and the confirming import removes the PE and CSO; for a CSO whose provisioning was never confirmed, the PE and CSO are removed at once. Never staged for provisioning that was never exported: that is cancelled instead. |

## Drift Detection Creates Corrective Exports

During sync, drift detection can also create Pending Exports:

```mermaid
flowchart TD
    DriftCheck[EvaluateDriftAndEnforceState<br/>at the page flush, for each<br/>CSO queued during processing] --> CompareCSO[Compare CSO attribute values<br/>against expected MVO values<br/>using EnforceState export rules]
    CompareCSO --> Drifted{CSO value<br/>differs from<br/>expected?}
    Drifted -->|No| NoDrift([No action])
    Drifted -->|Yes| CheckContributor{Is this system<br/>a legitimate contributor:<br/>its winning import flow<br/>reads the diverged<br/>attribute? #1864}
    CheckContributor -->|Yes| LegitChange([Skip - legitimate import<br/>from authoritative source])
    CheckContributor -->|No| HeldCheck{CSO's PE holds a change<br/>awaiting an Initial<br/>Password, #2039, or one last<br/>exported inside the Connector's<br/>settling window? #3210}
    HeldCheck -->|No| CreateCorrective[Create corrective PE:<br/>ChangeType = Update<br/>Status = Pending<br/>RPEI: DriftCorrection]
    HeldCheck -->|Yes| KeepHeld[Drop a correction restating<br/>the held change, #2501<br/>Carry the held change, with its<br/>status and attempt count, into<br/>the correction that replaces the PE<br/>A still-queued PE keeps its id]
    KeepHeld --> AnyLeft{Any correction<br/>left?}
    AnyLeft -->|No| NoDrift
    AnyLeft -->|Yes| CreateCorrective
```

## Drift Correction and Export Evaluation Merge

When both drift corrections and export evaluation produce changes for the same Pending Export, they are merged at the **value level** using composite keys:

```mermaid
flowchart TD
    DriftChanges[Drift corrections<br/>e.g., 117 member removals] --> MergeKey[Merge key =<br/>AttributeId + value identity<br/>e.g., member:user1, member:user2]
    ExportChanges[Export evaluation changes<br/>e.g., 1 member addition] --> MergeKey
    MergeKey --> Deduplicate[Union with value-level dedup<br/>All contributions preserved]
    Deduplicate --> MergedPE[Merged PE contains<br/>all 117 removals + 1 addition]
```

This prevents silent loss of drift corrections when merging with export evaluation changes. Previously, merging by `AttributeId` alone would keep only one side's changes for multi-valued attributes.

## Key Design Decisions

- **Three-operation lifecycle**<br /> A Pending Export typically spans Sync (creation), Export (execution), and Confirming Import (confirmation). This design ensures changes are verified end-to-end.

- **Partial confirmation**<br /> Individual attribute changes can be confirmed independently. If 3 out of 5 attributes match the target system, only the 2 unconfirmed attributes remain on the Pending Export for retry.

- **A change written with an interim value is held, not retried (#2039)**<br /> On real Active Directory the LDAP Connector creates an account disabled when an Initial Password follows the Create, because Active Directory refuses an enabled account with no password, and the export run marks the `userAccountControl` change `AwaitsInitialPassword`. Every import holds such a change (the self-transition above) while a password is owed to the account, so the interim disabled value is neither retried nor reported, and releases it to `Pending` once none is, so the next export writes the flow's value as an ordinary Update. Every import judges every held change, including one whose account it did not return: an expired or cancelled password changes nothing an import reads, so a Full Import skips the account by its content hash and a Delta Import does not return it, and the sweep after reconciliation releases the change anyway, touching nothing else on the object. Drift Detection (and the synchronisation preview) still corrects the object's other attributes (#2501), dropping a correction that restates the held change and carrying the held change, with its status and attempt count, into the correction that replaces the Pending Export; export evaluation drops an incoming change restating it in every merge branch, and when nothing else changes keeps the Pending Export rather than rebuilding it, withdrawing from it in place only what the target no longer needs (the synchronisation preview reads the Pending Export and drops the restatement too, so it proposes no export the run will not stage); a held change is withdrawn (the transition to the end state above) when the Metaverse Object now wants what the target already holds, so a leaver's held enabled value can never be released; and optimistic apply records nothing for it. The full rule is under "The hold" in [Export Execution Flow](EXPORT_EXECUTION_FLOW.md#key-design-decisions).

- **A change an eventually consistent Connected System does not show yet is held, not retried (#3210)**<br /> A Connector whose system can answer a read from before a write it has accepted declares how long that can last (`IConnectorExportSettling.ExportSettlingWindow`; the Entra ID Connector declares ten minutes, no other built-in Connector declares one). While a change's `LastExportedAt` is inside that window, measured back from the moment the import began reading, an import that does not show the change leaves it `ExportedPendingConfirmation` and the Pending Export at its status (the self-transition above), so the next export run does not send it again. It is never silent: the object's RPEI carries the `ExportAwaitingConfirmation` outcome and an information statement naming the attributes, with no error type, so the Activity does not complete with a warning, and `TotalPendingExportsAwaitingConfirmation` counts such objects. Every import judges the change again: shown, it is confirmed; not shown after the window, it is reported and sent again as #2119 requires. A change already `ExportedNotConfirmed` is not held. An exported Create a complete read never returned is held the same way (`RetryUnconfirmedExportedCreatesAsync`): while the latest `LastExportedAt` of its changes awaiting confirmation is inside the window it is not marked for retry and nothing is written for it, an RPEI raised for its object carries the outcome and the statement `ExportedCreateAwaitingConfirmation`, and after the window it is marked for retry and reported as #1695 and #2119 require. A Create with no record of when it was sent is not held. The check reads only the unseen candidates the step already loads, and nothing where the Connector declares no window.<br /> **Every import judges every held change, whether or not it returns the object (#3224).** Reconciliation judges only the objects an import returns, and an eventually consistent system need not return one: a Full Import answered with the same earlier value would skip the object by the content hash the holding import stamped, and a Delta Import is told of a change once. Left there, a held change waited for ever, neither confirmed nor reported nor sent again. So an import of a Connected System whose Connector declares a window reads, before the Connector reads anything, which objects have a change in `ExportedPendingConfirmation` (`GetExportAwaitingConfirmationSummariesAsync`; changes held for an Initial Password or for Exchange have judges of their own and do not count). Those objects are exempt from the content-hash skip. A Delta Import hands them to a Connector that implements `IConnectorObjectsToReadAgain`, which reads each as it stands (the Entra ID Connector by id, a group with its members and owners), so the ordinary reconciliation judges them from a real read. Any the import still did not return are judged from what JIM holds (`SyncEngine.JudgeChangesAwaitingConfirmationNotReconciled`): inside the window the change is held and an RPEI raised for the object states it; after the window it is marked `ExportedNotConfirmed`, the RPEI carries `ExportNotConfirmed`, and the next export sends it again. It is never confirmed this way, since the values JIM holds include what the export wrote. A Create no import has confirmed is judged whole (held while any of its changes is inside the window, otherwise every change is marked for retry and it stays a Create), with the statements `ExportedCreateNotReturnedAwaitingConfirmation` and `ExportedCreateNotReturnedNotConfirmed`; a Create the complete-read step above already judged in the same run is not judged twice. A change to an attribute the import could not read (`AttributeValueErrors`, as a new Entra ID group's members answered 404) is likewise not confirmed by the value JIM kept for it: the object is confirmed, and the change is held or reported until an import reads the attribute. Cost, only where the Connector declares a window: the one query per import, led by the Connected System's Pending Exports; one honest comparison of each such object per Full Import; one read of each per Delta Import by a Connector that can read it; and, for the objects not returned, their Pending Exports and the objects without their reference values.<br /> **The hold survives the synchronisation that follows the import.** The import wrote the value it read onto the Connected System Object, so Drift Detection finds the object differing from the Metaverse Object, and an export evaluation of the Metaverse Object finds the change outstanding. Both treat a change still inside the window exactly as they treat one awaiting an Initial Password: a correction or an evaluated change restating it is dropped (`SyncEngine.WithoutChangesRestatingAHeldChange`), the held change is carried, with its status, export time and attempt count, into a correction that replaces the Pending Export for another attribute, and the synchronisation preview proposes neither. Without this the correction replaced the held change with a `Pending` one and the next export sent the value a second time, inside the window. In a synchronisation the window is measured back from the moment the run built its export evaluation cache, which holds the cutoff of every target Connected System whose Connector declares a window (`ExportEvaluationCache.ExportSettlingCutoffs`); what a Connector declares is asked of a Connector built from its definition and never connected (`ConnectedSystemServer.GetExportSettlingWindows`). A held reference names the object it was resolved to when it was exported, where a restatement names the Metaverse Object, so the two are matched through that object's join. Once the window has passed the difference is drift like any other and is corrected, and an evaluation may stage the change again. Cost: one configuration-sized read of the target systems' Connector Definition names for each cache; then, only for a Connected System whose Connector declares a window, one query for each batch of drift evaluations, led by the objects' ids and answered from the unique index on a Pending Export's object, and one primary-key read of the referenced objects where a held change is a reference.

- **Which import judges an export where the Connector declares no window (#3247)**<br /> There is no hold, so the only questions are which import judges a change and when it is reported and sent again. **A Full Import judges every exported change**: the export clears the content hash of every object it wrote to, including one whose every change optimistic apply skipped because the object already held the value, so the next Full Import compares the object rather than skipping it as unchanged, and reconciles it. Before this an export the target already held (someone made the same change there and an import read it before the export ran) stayed `Exported` for ever. **A Delta Import judges only the objects it returns.** A Delta Import cannot tell an object that did not change from one it was not told of, so a write the target accepted and lost (never reported) waits in `ExportedPendingConfirmation`, neither reported nor sent again, until the next Full Import reports it `ExportNotConfirmed` (an exported Create by the complete-read retry), and the next export sends it again; a write someone overwrote back is a change the target reports, so the Delta Import that returns it reports it. No Connector without a window is asked to read objects again (`IConnectorObjectsToReadAgain` is consulted only with a window), and the query it makes asks only for changes already found not confirmed. **Every import reports a change still not confirmed**: once an import has marked it `ExportedNotConfirmed`, every later import, Full or Delta, reports it again until one shows it; the next export sends it once, however many imports reported it, and an import that shows it confirms it unsent. See the next entry for the count. **A change to an attribute the import could not read** (`AttributeValueErrors`) is not confirmed by the value JIM kept for it, for every Connector: it is marked `ExportedNotConfirmed` and sent again. Cost: the hash clearing rides the optimistic apply's existing statement and rewrites only stamped objects, which an export of changed values has cleared already; recording unreadable attributes costs one check per compared object and allocates only for one with an unreadable value.

- **The run of imports that have not confirmed an export is counted (#3247)**<br /> The `ExportNotConfirmed` warning is raised by every import that still does not show an exported change, not only the first after each export, so the Pending Export records the run: `NotConfirmedCount` (how many imports in a row), `NotConfirmedSince` (when the first of them began reading) and `LastNotConfirmedAt` (the latest). They live on the Pending Export, beside `ErrorCount` and `FailingSince` (which count failed export attempts, a different thing), because the warning is one RPEI per Pending Export per import and its attribute changes are replaced as they are confirmed or restaged. Every import, for every Connector, reads at its start which objects have a change in `ExportedNotConfirmed` (`GetExportAwaitingConfirmationSummariesAsync`, led by the partial index `IX_PendingExportAttributeValueChanges_PendingExportId_ExportedNotConfirmed`, so it is one index probe when there are none); those objects are exempt from the content-hash skip, and one the import does not return is judged from what JIM holds (`SyncEngine.JudgeChangesAwaitingConfirmationNotReconciled`). `SyncEngine.TrackNotConfirmedRun` counts the import when it reports a change (reconciliation, the not-returned judge, or the complete-read Create retry, which now reads Creates at `ExportNotConfirmed` as well as `Exported`), and ends the run when nothing exported remains unconfirmed or the Pending Export is deleted. A held change (Initial Password, Exchange, or inside a settling window) neither counts nor ends it. The export leaves it alone (its result update does not write the columns), so after a resend the run continues: a Connector with a window holds the resent change inside the window without counting, and the import after the window counts on from where the run was. A new value that supersedes every change the run described ends it (`ClearNotConfirmedRunIfSuperseded` on merge; `ContinueNotConfirmedRunOf` when a Drift Correction or an evaluation replaces the Pending Export carries it only if an exported unconfirmed change survives). From the second import of a run the RPEI adds the sentence `ExportNotConfirmedRun`, and the portal's Pending Export page, the REST API and `Get-JIMPendingExport` show the three values.

- **Create-to-Update demotion (#1695)**<br /> Reconciliation only runs for a CSO an import actually returned, so a Create PE reaching it proves the object exists. Whatever remains on it once confirmed changes are removed (unconfirmed attributes, or changes appended while it awaited confirmation) therefore travels as an Update, whichever attributes confirmed. This replaced two narrower triggers (a confirmed secondary external ID, or every original change confirmed with more queued), under which a single unconfirmed attribute left the PE shaped as a Create and the retry sent a second Create for an existing object. A Create written in part for want of a reference (#1398) is demoted at export time instead, since the row now exists.

- **An exported Create waits; later changes are appended (#1687)**<br /> A CSO stays `PendingProvisioning` until an import confirms its Create. A Metaverse Object change arriving in that window used to delete the exported Create and stage a fresh one carrying every change, so a second Create reached the connector. Staging now distinguishes a Create never sent (`IsProvisioningNeverExported`: restage it in place) from one already sent: the change is appended to the exported Create as a `Pending` attribute change, the export run never re-sends a Create at `Exported`, and the confirming import turns it into one Update carrying the change. An auto-confirming file export, which deletes the Create on success, stages the Update directly.

- **An exported Create a Full Import never saw is retried (#1695)**<br /> Import deletion detection deliberately excludes `PendingProvisioning` CSOs, so a Create that was exported but never reported back by any import used to sit at `Exported` for ever. A Full Import now finds each such Create for the Object Types it read, marks its exported changes for retry (`ExportNotConfirmed`, sent again at the next export run however many times it has been before, #2119) and reports each on the import Activity. A Delta Import leaves them alone, since it cannot prove an object is absent.

- **One CSO per Metaverse Object per Connected System (#1344)**<br /> Export evaluation resolves the target CSO by Metaverse Object and Connected System, so an export Synchronisation Rule targeting a second Object Type in the same system would resolve to the object already holding that slot. `DetectObjectTypeConflict` catches this where the decision is made: nothing is staged, and a `CouldNotExportDueToExistingConnectedSystemObject` RPEI names the rule, both Object Types and the object holding the slot, rather than the page failing on the one-PE-per-CSO unique index.

- **The cross-page reference pass leaves Pending Exports in place (#1741)**<br /> A Full Synchronisation re-evaluates objects whose references span pages once every page is done. That pass used to batch-delete the targets' Pending Exports first, which (since #1687) made a group whose Create was never sent read as already sent, so only its members were staged as an Update for a group that did not exist. It now lets per-object staging find each existing PE and decide: an unsent Create is rebuilt with the resolved references, an exported one has the changes appended, a pending Update is merged.

- **No-net-change detection**<br /> Before creating a PE during sync, the system checks if the target CSO already has the expected values (using pre-cached data in `ExportEvaluationCache`). This avoids unnecessary export operations and reduces connector load. An attribute found already current also **withdraws** any change still queued for it (or, for a multi-valued attribute, for that value) on the CSO's existing PE, in the run's in-memory batch or persisted by an earlier run: the Metaverse and the target already agree, so the queued change is stale (a value changed and changed back before an export, or a clear queued before another source supplied the value the target holds). It is the #1199 supersede rule applied when the answer is "no change" (`SyncEngine.WithdrawChangesAlreadyCurrent`); a PE left empty is deleted, a change already sent and awaiting confirmation is kept, and a PE a connector is executing is never touched. The page's `ExportEvaluationCache.CsoIdsWithPersistedPendingExports` limits the persisted lookup to objects that have one. Each withdrawal is reported (#2001): export evaluation returns it in `ExportEvaluationResult.Withdrawals` (a change replaced by a newly staged one is not counted), and the worker records a `PendingExportChangesWithdrawn` outcome per target CSO on the object's execution item, nested where its staged exports go and carrying a snapshot of the withdrawn values. It queues nothing, so it is not counted as a Pending Export. Sync Preview and the Full Synchronisation preview read the queued PE read-only and propose the same outcome. The recall executors (Synchronisation Rule deletion, Synchronised Deprovisioning and the stranded-value sweep) withdraw the same way and record the same outcome at root level on the recalled object's item (#2011), and the Connected System deletion preview proposes it.

- **Drift correction**<br /> When `EnforceState` is enabled on an export Synchronisation Rule and the CSO has values that don't match the MVO, a corrective PE is created to reassert the correct values. This detects and corrects unauthorised changes made directly in target systems.

- **Never-exported provisioning is cancelled, not deprovisioned**<br /> When a Metaverse Object is deleted or leaves an export Synchronisation Rule's scope while its target CSO is still `PendingProvisioning` with an unsent Create (`Status = Pending`, never attempted), the object does not exist in the target system. `SyncEngine.IsProvisioningNeverExported` is the verdict; `ExportEvaluationServer` removes the Create PE and the CSO together and stages nothing, whatever the rule's `OutboundDeprovisionAction`. A Delete PE here would carry no identifier (the File connector rejects it with "Delete export has no External ID value"), and the CSO, holding no external ID value, is excluded from import deletion detection, so nothing could ever confirm it away. Once a Create has been handed to a Connector (any other status, or a Pending one with an attempt recorded) the ordinary deprovisioning decision applies. The cancellation is reported as a `ProvisioningCancelled` sync outcome (nested under the `MvoDeleted` outcome for a deletion, or as a root outcome on the execution item of an object leaving scope), so it is visible on the Activity, in the causality tree and Table view, and does not count towards Pending Export totals. Sync Preview mirrors the verdict and reports it as its own `ProvisioningCancelled` node in the outcome tree.

- **Attribute recall and re-election**<br /> When a Connected System Object disconnects (obsoleted, or fallen out of scope), JIM recalls the values that system contributed. If a lower-priority Synchronisation Rule still contributes, the next contributor is re-elected in the same sync run ([Attribute Priority](../../../docs/concepts/attribute-priority.md), #91) and export evaluation stages a change-of-value on the target; if no contributor survives, the attribute is cleared and export evaluation stages a null-clear. Export evaluation is no longer skipped for recall. Expression-based mappings (e.g. DN templates) are protected from evaluating against post-recall nulls by re-election supplying a replacement value, by grace-period freezing of identity-critical single-source attributes, and by the #390 skip of recall when the MVO is about to be deleted.

- **Value-level drift merge**<br /> When merging drift corrections with export evaluation changes, the merge key is a composite of `AttributeId` + value identity (not just `AttributeId`). This prevents silent loss of multi-valued attribute drift corrections; e.g., 117 member removals would be dropped if merged by `AttributeId` alone.

- **Flush-time CREATE→DELETE reconciliation** (#218)<br /> At flush time (during sync), deferred CREATE/UPDATE PEs still held in memory are checked against DELETE PEs already persisted for the same CSO earlier in the page: CREATE+DELETE pairs cancel both (no net change), UPDATE+DELETE cancels the UPDATE (deletion still needed). The pairing decision is `ISyncEngine.ReconcileDeferredExportsAgainstPersistedDeletes`; the worker applies it. There is deliberately no export-time counterpart. One existed, scanning every executable PE for such pairs before each export, but `IX_PendingExports_ConnectedSystemObjectId_Unique` allows one PE per CSO, so two persisted PEs for the same CSO can never exist and it could never fire. Contradictions across sync runs are resolved where the second PE is staged instead: the one-PE-per-CSO collision policy replaces or reuses, and never-exported provisioning is cancelled outright (next note).

- **Queued changes are withdrawn once nothing authorises them**<br /> Before each export (not a preview), a queued change on an Update PE is withdrawn when the export rule that queued it is deleted or disabled, when that rule no longer has an enabled mapping for the attribute, or when the CSO is no longer joined (scope exit with Disconnect). The same check runs as each export-relevant configuration change is saved (rule or mapping disabled, removed or deleted, and a schema refresh disabling either), so the queue is accurate at once; the export-time run is the backstop, and the only one that sees a join broken by scope exit. `ISyncEngine.SelectQueuedChangesWithoutAuthority` makes the decision; an Update PE left empty is deleted. Changes already sent (`ExportedPendingConfirmation`), unattributed changes, Creates, Deletes and `Executing` PEs are left alone.

- **A Disconnect withdraws a Delete queued under an earlier Delete action** (#1970)<br /> The export-time withdrawal above leaves Deletes alone, so a Delete queued while an export rule said Delete would otherwise still be exported after the rule is switched to Disconnect, removing an account the run reported keeping. Instead, when an object leaves scope under Disconnect, `ISyncEngine.DecideOutOfScopeDeprovisioning` reads the CSO's existing PE: an unsent Delete (`Pending`, `ExportNotConfirmed` or `Parked`) is deleted as the join is broken; a Delete already sent (`Executing` or `Exported`) is left to finish and the object is not disconnected (`DeleteAlreadySent`), since the confirming import completes the deletion. A Delete staged earlier in the same run by another out-of-scope rule stands (Delete beats Disconnect, as for #655). Changing an export rule's Deprovisioning Action flags the rule's Metaverse Object type for export scope review (`SyncRuleScopeState.DeprovisioningActionChangedBy`), which is what brings objects already out of scope back through this decision. The Deprovisioning Action change preview asks the engine the same question per object.

- **Never given up on (#2119)**<br /> A failed attempt leaves the export `Pending`, with `ErrorCount` counting the run of failures, `FailingSince` recording when it began and the error kept, and the next export run sends it again with no wait in between; an unconfirmed change stays `ExportedNotConfirmed` and is sent again the same way. Nothing caps the attempts and nothing delays them. The exponential backoff (`NextRetryAt`) and the five-attempt `Failed` status it led to were removed: an export that gave up dropped out of the queue, swallowed later changes to the same object, and left later runs looking clean, so a target that is down simply fails each run, reported each time, until it is back.

- **Optimistic export apply** (#1079)<br /> On export success, `ExportExecutionServer.ProcessBatchSuccessAsync` projects the exported attribute changes onto the CSO's attribute values (add-if-absent, replace-on-Update, delete-if-present, delete-all) at export time rather than waiting for the confirming import to re-materialise them. This means the confirming import's "Compare each import attribute against existing CSO values" step (see [Full Import Flow](FULL_IMPORT_FLOW.md)) usually finds nothing to do, avoiding millions of redundant attribute value inserts at scale. Two rules keep this safe:
  - The parent CSO row (`Status`, `LastUpdated`, and every other field) is never touched. `LastUpdated` staying untouched is what keeps a no-op confirming import out of the next Delta Synchronisation; a status transition (e.g. `PendingProvisioning` → `Normal`) is still a genuine change and is stamped by the confirming import as before.
  - An Update with no value (clearing a single-valued attribute) removes the recorded values, as a RemoveAll does. Reconciliation confirms an empty Update when the attribute holds nothing, so this agrees with what the confirming import will find.
  - Only a value the target was actually given is recorded. A reference change still awaiting resolution (#1398) was not written at all, and a change the connector wrote with an interim value until an Initial Password is delivered (`AwaitsInitialPassword`, #2039) left the target holding something else; both are left out, so the attribute records nothing new until the confirming import reports what the target holds. Recording a held change's asserted value would let a later export evaluation find it already current.
  - A value held in another data type's column than its attribute's (export staging converts every expression result to its attribute's type, #2179, so only a fault elsewhere produces one; #2183) is not recorded either, since a row built from the attribute's own column would hold nothing. An Update carrying one still removes the recorded values, because the target no longer holds them; the change is reported as unrecorded (`OptimisticExportApplyDelta.UnrecordedChanges`) and logged at Warning, and its Pending Export is treated as one whose values could not be recorded (below).

  Every export path applies, the file path included (#1936). On the file path it is not only an optimisation: an auto-confirming export (the File Connector auto-confirms in every mode) deletes its Pending Export on success, and a target in Export Only mode is never imported from, so recording what was written is the only way JIM learns what the target holds. Before #1936 the file path was excluded, the CSO held only its External ID for good, and a value later cleared in the Metaverse was never cleared in the file. The file path's loader already includes each CSO's attribute values, because the File Connector writes full rows from them.

  A failure during optimistic apply is caught, logged as a Warning, and never fails the batch or the Activity. Where a confirming import follows, it self-heals by re-materialising the values. Where the export auto-confirms, nothing would, so those Pending Exports, and any carrying a change that could not be recorded (#2183), are not deleted: they are set to `ExportNotConfirmed` (their changes to `ExportedNotConfirmed`), the next export run sends them again and retries, and the Activity carries a warning (`ExportExecutionResult.UnrecordedExportCount`).

- **An auto-confirmed Delete removes its CSO** (#1936)<br /> A Delete that auto-confirms removes the CSO and its Pending Export at once, whatever the CSO's status, through the same step as a never-confirmed provisioning's Delete (#1685): the export is the only confirmation the object will get. Before #1936 only a `PendingProvisioning` CSO was removed, so one an import had once confirmed (a system run Bidirectional before Export Only) outlived its row in the file.

  Reference-typed attribute changes (for example a group's member list) resolve their Connected System Object Id purely from `PendingExportAttributeValueChange.ResolvedReferenceCsoId`, a persisted column stamped once at the point of resolution (`ExportExecutionServer.TryResolveReferencesFromLookup`, SPEC-1079B). An earlier version of optimistic apply kept this as an in-memory-only hint and fell back to a database lookup whenever a change crossed a persistence boundary without it (cross-run retry, or the parallel batch path's per-batch fresh-context reload); that fallback queried the whole Connected System once per export run, and an even earlier per-batch version of the same fallback cost 10-15 seconds per call over an unindexed scan at Scale500k25kGroups (2026-07-21). Persisting the column removes the loss the fallback was compensating for, so no database lookup is needed here at all: a Pending Export whose Reference change has never been resolved simply applies unresolved (matched on `UnresolvedReferenceValue`, self-healing on the next import) rather than triggering a lookup. No foreign key or index backs the column - see its XML doc for the trade-off.

  Optimistic apply means the confirming import's update path still hydrates every matched CSO's full attribute-value graph to run the diff, even though the diff usually confirms there's nothing to change. At Scale500k25kGroups this held ~9.8M attribute value objects in memory simultaneously across a 524,997-CSO run, tripling the confirming import's live heap versus the pre-#1079 baseline and causing an OOM kill. `SyncImportTaskProcessor.PerformImportAsync` now releases each update-path CSO's hydrated attribute values once its batch has been persisted (`ReleaseHydratedAttributeValues`), well after the diff and the change-history write have read what they needed (the Worker no longer keeps a Connected System Object lookup cache to refresh, #2246) - reconciliation reads them before they are released: it runs as each batch is saved, judging each CSO from the values the import holds for it, exactly as saved, and reloads from the database only a CSO whose held values it cannot show to be what was saved (#2908, see the Confirming Import section of [Full Import Flow](FULL_IMPORT_FLOW.md)).

  `OptimisticExportApplyCalculator.ApplyAdd`/`ApplyRemove` originally called `SyncEngine.ValueExistsOnCso`/a linear scan once per attribute change, while every accepted Add appended to that same growing per-attribute list - O(M^2) for a Pending Export with M Add changes. The live database has groups with up to 495,008 members, and a full-scale run measured 255 slow `OptimisticApply` instances totalling 77.5 minutes, all in the group-batch wave. The calculator now builds a per-attribute index once per Pending Export (a `Dictionary` of value to matching row instances, keyed exactly like `ValueExistsOnCso`'s per-type comparisons - DateTime on `Ticks`, Reference on the CSO row's `UnresolvedReferenceValue`, Binary left as a linear `SequenceEqual` scan since byte arrays do not hash usefully and are never large multi-valued sets) and maintains it incrementally as changes are applied, turning the existence/match check into an O(1) average-case lookup.

  The index fixed the calculation's shape but not its input: the batch load (`GetPendingExportsByIdsAsync`) still handed the calculator, and the Connectors, every member of every group in the batch, 400,000 to 500,000 per AllStaff group in a 500,000-user leaver step that changed about a hundred of each (#2816). The load now loads a group's member attribute in part. `ExportValueLoadPlanner` picks the candidates: multi-valued reference attributes that are not an External ID, Secondary External ID, naming or connector-defined attribute. Each candidate's held values are counted up to a cap of two more than the batch's changes to it. One holding at least the cap, whose every change can be put as a reconciliation probe question (#2669), is loaded with only the rows those changes could match (`ConnectedSystemObject.PartiallyLoadedAttributes` records it as an `ExportPartiallyLoadedAttribute`, with the held count). Everything else loads whole, so an attribute the changes could empty, or one holding only the placeholder member, is always complete. A whole-set change (Update, RemoveAll), a reference still awaiting resolution, a case-insensitive string naming no object, a non-ASCII value, or a database folding case differently also forces a whole load; the `ReloadExportBatch` span counts these by reason. Readers ask the object what it holds (`HeldValueCount`, `HoldsAnyValue`, `HeldValuesOf`): the LDAP Connector's placeholder decision and the class membership check. The calculator refuses a whole-set change on an attribute loaded in part, and every repository method that writes an object's value set from its loaded values, or hands it to the change tracker (the creates and the single-object EF updates), refuses an object loaded in part; the methods that write its row and the values and removals they are handed by id accept it, which is how the Delta Import saves the groups it loads in part (#2817, `ImportPartiallyLoadedAttribute`, the same marker). A sweep (`CallConnectorAttributeValueReadConventionTests`) fails the build on a call-based Connector reading `AttributeValues` directly without a `lean-load-safe:` reason. At 200,000 members and 1,000 removals the load went from about 2.8 s to 50 ms and the calculation from about 400 ms to 3 ms.
