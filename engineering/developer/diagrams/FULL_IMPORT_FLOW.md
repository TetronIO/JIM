# Full Import Flow

> Last updated: 2026-11-20, JIM v1.0.0

This diagram shows how objects are imported from a Connected System into JIM's connector space. Both Full Import and Delta Import use the same processor (`SyncImportTaskProcessor`); the connector handles delta filtering internally via watermark/persisted data.

Since v0.7.1, the import processor uses `ISyncServer` for orchestration (settings, caching, reconciliation) and `ISyncRepository` for dedicated bulk data access (CSO writes, RPEIs).

Since #1082, Full Imports keep a stored content hash on each Connected System Object: an unchanged object (incoming hash matches the stored hash and fingerprint) is skipped before hydration and diffing, and hashes are stamped only after each batch's attribute value writes have committed. A Run Profile Verification Mode disables the skip and reports any disagreement between the stored hash and the honest comparison.

Since v0.8.0, LDAP connectors for OpenLDAP/Generic directories import using **parallel connections**: each container+objectType combination runs on its own dedicated `LdapConnection`, bypassing RFC 2696 paging cookie limitations (#72). CSO persistence uses **two-phase parallel writes** when writing large batches (#427). Run Profiles can optionally **target a specific partition**, filtering which containers are imported (#353).

Since v0.18.0, a Full Import saves what it reads **in units** as it goes, rather than all at once after the last page (#2521): see [Saving a Full Import in units](#saving-a-full-import-in-units-2521). A Delta Import still saves once, at the end. Before a run's first write, the Connected System is marked import incomplete (`ConnectedSystem.ImportIncompleteSince`); a run that stops part-way leaves the mark, and the Worker refuses Full and Delta Synchronisation of that Connected System until an import that read every object of it completes. The LDAP Connector now hands a Full Import of OpenLDAP, 389 Directory Server and other non-Active Directory directories over a page at a time, and the import's progress is written at most once a second (`ActivityProgressThrottle`).

Since v0.15.0:

- **Run steps on the Activity**: the import enters named steps as it goes (`RunPhaseKeys`: connecting, importing objects with the Connector's own narrated sub-steps and object counts nested inside it, processing deletions, resolving references, saving changes, reconciling Pending Exports, recording results), so an operator sees where a run is rather than a single message.
- **Container Scope exclusions (#1255)**: a Connector that discards entries under an excluded Container reports how many per Container; the processor accumulates those counts across every page and records them on the Activity (never as a warning, and never failing the run).
- **Deletion-detection limits (#1618, Run Profile Safeguards)**: a Full Import's deletion detection resolves every candidate first, and refuses outright when the number that would be newly marked as deleted exceeds the Run Profile's `MaxDetectedDeletions` or `MaxDetectedDeletionsPercent`. See Deletion Detection below. The same limits guard a Delta Import's explicit deletes (#2089): see Delta Import deletion limits below.
- **Unconfirmed Create retry (#1695)**: after deletion detection, a Full Import finds every exported Create Pending Export whose Pending Provisioning CSO it did not see at all, and marks it for retry, because deletion detection deliberately excludes Pending Provisioning CSOs and reconciliation only visits CSOs an import returned.
- **LDAP Delta Import change sources (#1736)**: the LDAP Connector reads changes through one change source per directory family (`uSNChanged` plus the Deleted Objects container for Active Directory and Samba AD, `cn=accesslog` for OpenLDAP, `cn=changelog` for other directories), and a Delta Import checks its change source's readiness first: a finding either stops the run (for example a change source it cannot read, #1737) or becomes the Activity's warning (for example deletions it cannot see, #1727), rather than silently importing nothing.

Since v0.16.0:

- **Watermark recorded only once staged (#1868)**: the watermark a call-based Connector returns with its first page is held back until the run has staged everything it read and recorded its results. A run that fails or is cancelled before then (including a cancelled run that staged nothing) keeps the watermark it started with, so the next Delta Import re-reads what was not staged rather than skipping it. Connector data returned by `CloseImportConnection` is still persisted even when the run fails, and wins over the page watermark.
- **Deselected Object Types leave management (#1474)**: a Full Import's deletion detection also walks each deselected Object Type that has an External ID, so its Connected System Objects are marked Obsolete (and disconnected on the next synchronisation). A deselected Object Type an enabled Synchronisation Rule is still bound to is held back, and the Activity's warning names the rules.
- **Confirmation on import only (#1826)**: import reconciliation is now the only place Pending Exports are confirmed; synchronisation runs no longer re-check them. Reconciliation never touches an `Executing` Pending Export (one stranded by a crash is recovered at Worker startup), and clears a `Failed` one only once every change it asserts is on the Connected System Object, otherwise leaving it untouched. (v0.17.0 removes the `Failed` status: see below.)
- **Active Directory ranged retrieval (#1853)**: a multi-valued attribute with more values than the domain controller's MaxValRange (1,500 by default) is answered in ranges (`member;range=0-1499`, then `member;range=1500-*` and so on); the LDAP Connector reads every range before converting the attribute, so a large group imports with every member rather than failing as a configuration error. A Delta Import stopped by a changed domain controller `invocationId` now says the directory was probably restored from a backup or snapshot and that a Full Import re-establishes the baseline.

Since v0.17.0:

- **Unconfirmed changes are never given up on (#2119)**: reconciliation marks an unconfirmed change `ExportedNotConfirmed` and reports it on every import that misses it, however many have; there is no `Failed` status or retry limit any more, and the next export run sends it again. An exported Create a Full Import did not see is likewise retried as `ExportNotConfirmed`.
- **An eventually consistent Connected System is given time first (#3210)**: where the Connector declares a settling window (`IConnectorExportSettling`; the Entra ID Connector declares ten minutes), a change the import does not show is held while its last export is inside the window, measured back from the moment the import began reading. It is not marked `ExportedNotConfirmed` and not sent again; the object's RPEI carries an `ExportAwaitingConfirmation` outcome and an information statement, with no error, so the Activity does not warn. After the window the change is reported and retried as above. An exported Create a complete read did not list is held the same way while it was last sent inside the window: it is not marked for retry, nothing is written for its Pending Export, and an RPEI for the object carries the outcome and a statement of its own. The import still stages what the system answered, so the object holds the earlier value until a later import shows the change; the synchronisation that follows leaves the held change alone inside the window, staging neither a Drift Correction nor an export that restates it (see [Pending Export Lifecycle](PENDING_EXPORT_LIFECYCLE.md#key-design-decisions)).
- **Such an import judges every change it holds, whether or not it returns the object (#3224)**: before the Connector reads anything, the import reads which objects have a change awaiting confirmation (one query; every import makes it, and only where the Connector declares a window does it include changes no import has judged yet, #3247). Those objects are never skipped by content hash, so a Full Import answered with the same earlier value compares and reconciles the object again instead of passing it over as unchanged. A Delta Import hands them to a Connector that can read one object again (`IConnectorObjectsToReadAgain`; the Entra ID Connector reads each by id), so the change is judged from a real read. Whatever the import still did not return is judged after reconciliation from what JIM holds (`JudgeUnreconciledSettlingHoldsAsync`): held and stated inside the window, reported as `ExportNotConfirmed` and marked to be sent again after it, never confirmed.
- **Which import judges an export, for every Connector (#3247)**: a Full Import compares every object an export wrote to, because the export clears the object's content hash whether or not optimistic apply recorded anything for it (see [Export Execution Flow](EXPORT_EXECUTION_FLOW.md#key-design-decisions)). A Delta Import judges an object only when it returns it, and, where the Connector declares no window, is not asked to read anything again: a write the target accepted and lost, which the target therefore never reports, waits as `ExportedPendingConfirmation`, neither reported nor sent again, until the next Full Import judges it (a Create by the complete-read retry above). A change an import found not confirmed is reported again by every import that still does not show it, Full or Delta, until the next export sends it once (see the next entry). A change to an attribute the import could not read (`AttributeValueErrors`) is not confirmed by the value JIM kept for it, which after an export is the exported value: it is reported (or held, inside a window) like any change the import does not show.
- **Every import reports a change still not confirmed, and counts the imports (#3247)**: at its start every import, for every Connector, reads which objects have a change in `ExportedNotConfirmed` (`GetExportAwaitingConfirmationSummariesAsync`, led by a partial index on such changes, so it costs one index probe when there are none; changes awaiting an Initial Password or Exchange have judges of their own). Those objects are exempt from the content-hash skip, so a Full Import given the same answer compares and reconciles them again; one the import does not return is judged from what JIM holds (`JudgeUnreconciledSettlingHoldsAsync`), never confirmed. Either way the change is reported `ExportNotConfirmed` again and stays marked; it is sent once, at the next export. A Connector with a settling window also has the objects with a change in `ExportedPendingConfirmation` returned, as before; only those are handed to `IConnectorObjectsToReadAgain`. Each such import counts one more on the Pending Export (`NotConfirmedCount`, with `NotConfirmedSince` the start of the first import of the run and `LastNotConfirmedAt` the latest), and from the second the RPEI adds the sentence `ExportNotConfirmedRun`. An exported Create the complete-read retry finds unlisted again (it now reads Creates at `ExportNotConfirmed` as well as `Exported`) counts the same way. The count ends when nothing exported remains unconfirmed on the Pending Export, or it is deleted on confirmation; a held change neither counts nor ends it, an export leaves it alone, and a new value that supersedes every change it described ends it. It is kept apart from `ErrorCount` and `FailingSince`, which count failed export attempts.
- **A value a Connector cannot read is left as JIM held it (#2066)**: an attribute-level Connector error records every unreadable value on the item (**Attribute Values Not Imported**, with the file and row for a file), drops that attribute from the import object so the update does not read its absence as no value, and leaves the object unstamped for the next Full Import to diff honestly. An unreadable External ID skips the object, and deletion detection holds its Object Type back.
- **Delta Import pages supersede (#2074)**: a Delta Import reads changes in order, so an object an earlier page returned and a later page returns again (a re-insert after a delete, or a change either side of a page boundary) takes the later copy, put back from what the earlier page did to it. A Full Import still rejects a cross-page repeat as a paging fault.
- **Unresolved references, every one (#959)**: reference resolution gathers every reference value each object is left with, unresolved or ambiguous across Object Types, before reporting: the count always goes on the object's item, and under Error handling the item carries a **Reference Unresolved** error naming them, unless another error already holds it.
- **Deletions without an Object Type (#1066)**: a deletion the Connector reports without its Object Type (an OpenLDAP accesslog entry recorded without `logold`) takes the type of the object its External ID names, before anything files objects by type; where the Connector's External IDs can name different objects in different types, it is refused as `CouldNotMatchObjectType` and nothing is deleted.
- **Dates and Booleans in one form (#2153)**: every imported date is normalised to UTC and to the microsecond before the content hash, duplicate detection and the diff read it; dates JIM cannot keep apart, and a true or false attribute holding both values, are reported rather than one being chosen.
- **An object with no External ID is rejected (#3013)**: it gets a **Missing External ID** error and no Connected System Object, since nothing could match it again; its Object Type is held back from deletion detection that run, as for an unreadable External ID, and the item keeps what the Connector returned (**Imported Object**, #874).
- **A deletion typed as another Object Type (#2911)**: in a Delta Import, a deletion reported under a different Object Type from the object JIM holds for that External ID applies to the held object, as a later change to it, rather than failing the run.

## Overall Import Flow

```mermaid
flowchart TD
    Start([PerformImportAsync<br/>Note whether an earlier import<br/>stopped part-way, #2521<br/>Count the deletion limits' base<br/>before anything is saved]) --> ConnType{Connector<br/>type?}

    %% --- Call-based connector (e.g., LDAP) ---
    ConnType -->|IConnectorImportUsingCalls| InjectServices[Inject CertificateProvider<br/>and CredentialProtection<br/>if connector supports them<br/>Refuse a Connector whose feature<br/>flag is now off; hand the SCIM 2.0<br/>Service Provider Connector its store #124<br/>Hand Partition watermarks #2715 and,<br/>for a Full Import, the Object Type<br/>read order #2521]
    InjectServices --> OpenConn[OpenImportConnection<br/>with system settings]
    OpenConn --> InitPage[initialPage = true<br/>paginationTokens = empty<br/>Capture original PersistedConnectorData<br/>Progress written at most once a second]

    InitPage --> PageLoop{More pages?<br/>initialPage OR<br/>tokens present}
    PageLoop -->|Yes| Import[connector.ImportAsync<br/>Pass original persisted data<br/>to ensure consistent watermark<br/>Non-AD LDAP Full Import: next page<br/>of the full-read cursor, see<br/>Paged LDAP Full Import below]
    Import --> UpdateProgress[Update activity progress<br/>Imported N objects page M]
    UpdateProgress --> CollectExtIds[Add external IDs from this page<br/>to externalIdsImported collection]
    CollectExtIds --> CaptureWatermark{First page with<br/>new persisted data?}
    CaptureWatermark -->|Yes| SaveWatermark[Capture new watermark<br/>Don't save yet - save once staged]
    CaptureWatermark -->|No| ProcessPage
    SaveWatermark --> ProcessPage[ProcessImportedPageAsync<br/>See Per-Object Processing below<br/>Full Import: a page that would take the<br/>unit past 2,000 objects or 250,000 values<br/>saves the unit first #2521<br/>See Saving a Full Import in units below]
    ProcessPage --> PassTokens[Pass pagination tokens<br/>for next page]
    PassTokens --> PageLoop

    PageLoop -->|No| CloseConn[CloseImportConnection<br/>Returned connector data? Persist it<br/>and drop the captured watermark]

    %% Cancellation: the current page is finished and no further pages are read; a Delta Import has saved nothing,
    %% a Full Import keeps the units it saved and its import-incomplete mark
    %% Change tracker: hydration is untracked; ClearChangeTracker runs after each CSO update batch

    %% --- File-based connector ---
    ConnType -->|IConnectorImportUsingFiles| FileImport[connector.ImportAsync<br/>Returns all objects at once]
    FileImport --> FileProgress[Update activity:<br/>Processing N objects]
    FileProgress --> FileCollect[Add external IDs<br/>to collection]
    FileCollect --> FileProcess[ProcessImportedPageAsync<br/>Full Import: in units, as above]
    FileProcess --> RecordExclusions

    CloseConn --> RecordExclusions[Record entries discarded by<br/>excluded Containers on the Activity #1255<br/>Cancelled? Stop here: a Delta Import<br/>has saved nothing; a Full Import keeps<br/>the units it saved, still marked<br/>import incomplete #2521]
    RecordExclusions --> LastUnit[Full Import: save the last unit #2521]
    LastUnit --> DeltaLimits{Delta Import and its<br/>explicit deletes above<br/>MaxDetectedDeletions or<br/>MaxDetectedDeletionsPercent? #2089}
    DeltaLimits -->|Yes| WithholdDeletes[Withhold every explicit delete<br/>Restore each CSO's status, drop its RPEI<br/>DetectedDeletionsWithheld = count, warning<br/>Drop the captured watermark]
    DeltaLimits -->|No| PostImport
    WithholdDeletes --> PostImport{Read every object in scope<br/>Full Import, or a Delta Import<br/>that read everything #2720<br/>and objects > 0?}

    %% --- Deletion detection ---
    PostImport -->|Yes| DeletionDetection[Mark import incomplete if not already<br/>Deletion Detection<br/>Resolve candidates a thousand at a time,<br/>as summaries, check the Run Profile's<br/>deletion limits #1618, then mark missing<br/>CSOs Obsolete or refuse<br/>Scoped to target partition if set<br/>See Deletion Detection below]
    PostImport -->|No| SaveBranch

    DeletionDetection --> RetryCreates[Retry unconfirmed exported Creates #1695<br/>Exported Create Pending Export whose<br/>Pending Provisioning CSO this run did not see:<br/>mark for retry, RPEI: ExportNotConfirmed<br/>Last sent inside the Connector's settling window, #3210:<br/>held, not marked, RPEI: ExportAwaitingConfirmation<br/>outcome and an information statement, no error]
    RetryCreates --> SaveBranch{Full Import?}

    %% --- Full Import: what is left after the units ---
    SaveBranch -->|Yes| StageMarked[Save what deletion detection marked<br/>and the Object Type change<br/>replacements that stood, #2049]
    StageMarked --> Sweep[Reference sweep #2521<br/>Resolve references a unit saved before<br/>the object they name was read<br/>Report what is still unresolved on<br/>the execution items already saved<br/>Then the cross-batch fix-ups]
    Sweep --> Reconcile

    %% --- Delta Import: one save phase ---
    SaveBranch -->|No, Delta Import| RefResolution[Reference Resolution<br/>Resolve unresolved reference strings<br/>into CSO links by external ID<br/>Every value an object is left with,<br/>unresolved or ambiguous, counted on<br/>its item, #959; under Error handling:<br/>RPEI UnresolvedReference]
    RefResolution --> PersistCreate[Mark import incomplete<br/>Batch create new CSOs<br/>with their RPEIs and change records #2909<br/>via ISyncRepository, in one write per batch<br/>History written beside the objects<br/>for large batches<br/>See Two-Phase CSO Persistence below]
    PersistCreate --> PersistUpdate[Batch update existing CSOs<br/>with change objects via ISyncRepository<br/>change records partitioned by row<br/>for large batches #2909<br/>ClearChangeTracker after each batch]
    PersistUpdate --> StampHashes[Stamp import content hashes #1082<br/>per batch, only AFTER that batch's<br/>attribute value writes committed<br/>never touches LastUpdated]
    StampHashes --> ReconcileBatch[Reconcile the batch's Pending Exports #2908<br/>loaded for the batch as it is reached<br/>from the values the import holds, as saved<br/>then release them<br/>See Confirming Import below]
    ReconcileBatch -->|Next update batch| PersistUpdate
    ReconcileBatch -->|Last batch saved| Reconcile

    %% --- Reconciliation ---
    Reconcile[Complete reconciliation<br/>Judge holds on CSOs it did not reach]
    Reconcile --> ValidateRpeis[Validate RPEIs<br/>Detect orphaned create RPEIs<br/>with no CSO assigned]
    ValidateRpeis --> PersistRpeis[Flush remaining RPEIs<br/>via raw SQL bulk insert<br/>create/update batches flushed<br/>their own RPEIs as they committed]
    PersistRpeis --> RecordWatermark{Watermark captured<br/>and not overridden at close<br/>or dropped by withheld deletes?}
    RecordWatermark -->|Yes| PersistWatermark[Update ConnectedSystem<br/>PersistedConnectorData #1868<br/>only now that everything read is staged]
    RecordWatermark -->|No| Settle
    PersistWatermark --> Settle[Settle the import-incomplete mark #2521<br/>Clear this run's own mark; clear an earlier<br/>stopped run's only if this run read every<br/>object of the whole Connected System<br/>otherwise leave it, with a warning]
    Settle --> End([Import Complete<br/>Activity counters and message<br/>describe the whole run])
```

## Saving a Full Import in units (#2521)

A Full Import no longer holds everything it reads until the last page. `ProcessImportedPageAsync` adds each page to the **unit** being built, and saves the unit first when the page would take it past `ImportBatchSize` objects (2,000) or `DefaultImportUnitValueBudget` values (250,000, so a page of large groups still fits in memory); a page larger than a unit on its own is classified as a whole (duplicates, #2063) and then split. `StageUnitAsync` saves a unit exactly as the single save phase saves its batches (create, update, stamp hashes, reconcile Pending Exports), then releases it, so the Worker's memory no longer grows with the size of the Connected System. Deletion detection saves the objects it marks the same way, a unit at a time.

```mermaid
flowchart TD
    Start([StageUnitAsync]) --> Mark[Before the run's first write:<br/>mark the Connected System<br/>import incomplete, committed at once]
    Mark --> Resolve[Resolve the unit's references<br/>against this run's earlier units<br/>and what the database holds<br/>A reference to an object not saved yet<br/>is saved by its identifier and noted<br/>for the end-of-run sweep]
    Resolve --> Save[Create, update, stamp hashes<br/>and reconcile the unit's Pending Exports<br/>as the Delta Import save phase does<br/>A noted object's hash stamp is held back<br/>until the sweep settles its references]
    Save --> Release[Release the unit<br/>Count it; record the live heap<br/>at the unit boundary]
    Release --> Done([Carry on reading])
```

- **A run that stops keeps what it saved.** Cancellation, a failure, the Worker's memory guard or the process ending leaves the saved units and the import-incomplete mark. Full and Delta Synchronisation of the Connected System are refused (`Worker.RefuseIfImportIncompleteAsync`) until a run that read every object of the whole Connected System (a Full Import with no Partition, or a Delta Import whose Connector read everything) completes and clears the mark. The next Full Import completes what the stopped one saved: a noted object's content hash was never stamped, so it is compared again rather than skipped.
- **References are resolved once everything is read.** A unit can name an object a later unit reads. Only the references still unresolved after the sweep are reported on the object's execution item, so a forward reference within one Full Import is not reported as unresolved.
- **The deletion limits' percentage base** is counted as the run starts, before any unit is saved, so it is the same whatever order the run saves and detects deletions in.

## Per-Object Processing

For each object in an import page, within `ProcessImportObjectsAsync`:

```mermaid
flowchart TD
    Entry([For each import object<br/>dates and Booleans normalised, #2153<br/>untyped deletions typed, #1066<br/>repeats found for the whole page first, #2063<br/>each non-delete placed in a Partition<br/>by its Connector first, #2723]) --> ConnErr{Connector flagged<br/>an error on it?}
    ConnErr -->|Object-level| ConnErrSkip[RPEI: mapped Connector error<br/>Skip object]
    ConnErr -->|Attribute-level,<br/>External ID unreadable| ConnErrSkip
    ConnErr -->|Attribute-level| ConnErrKeep[RPEI lists every unreadable value, #2066<br/>Those attributes dropped from the<br/>import object: left as JIM held them<br/>Object still processed, left unstamped]
    ConnErrKeep --> DupAttrs
    ConnErr -->|No| DupAttrs{Duplicate<br/>attribute names?}
    DupAttrs -->|Yes| DupAttrErr[RPEI: DuplicateImportedAttributes<br/>Skip object]

    DupAttrs -->|No| MatchType[Match string object type<br/>to schema ObjectType]
    MatchType --> TypeFound{Object type<br/>found in schema?}
    TypeFound -->|No| TypeErr[RPEI: CouldNotMatchObjectType<br/>Skip object]

    TypeFound -->|Yes| ExtractExtId[Extract external ID value<br/>from import attributes]
    ExtractExtId --> CrossPageDup{Returned on an<br/>earlier page?}
    CrossPageDup -->|Yes: a Full Import, or a<br/>Delta Import repeating it<br/>on this page too| CrossPageErr[RPEI: DuplicateObject<br/>Cross-page duplicate detected<br/>Skip object]
    CrossPageDup -->|Yes: a Delta Import, once<br/>on this page| Supersede[This later change takes the<br/>earlier copy's place, #2074<br/>The earlier copy's item is withdrawn,<br/>the held CSO put back as it was,<br/>an object it was to create not created]
    Supersede --> HashSkip

    CrossPageDup -->|No| SameBatchDup{Returned more than<br/>once on this page? #2063}
    SameBatchDup -->|Yes| BothDupErr[RPEI: DuplicateObject<br/>Every copy rejected, no random winner<br/>Object held under another<br/>Object Type is kept]

    SameBatchDup -->|No| HashSkip{Content-hash skip? #1082<br/>Full Import, not Verification Mode,<br/>stored hash + fingerprint match,<br/>status Normal, not a delete,<br/>stored Partition is the one<br/>this run would record #2723}
    HashSkip -->|Yes| SkipObject[Skip hydration and diff<br/>Remove RPEI, count as skipped<br/>Not added to update list<br/>External ID already collected<br/>for deletion detection]
    HashSkip -->|No| CheckDelete{Connector says<br/>Delete?}

    %% --- Delete path ---
    CheckDelete -->|Yes| FindExisting[Find existing CSO<br/>by external ID]
    FindExisting --> ExistsDel{CSO<br/>exists?}
    ExistsDel -->|Yes| AlreadyObsoleteDel{CSO already<br/>Obsolete?}
    ExistsDel -->|No| HeldElsewhereDel{External ID held under<br/>another Object Type? #2049<br/>Connector declares External IDs<br/>unique across Object Types}
    HeldElsewhereDel -->|Yes| AlreadyObsoleteDel
    HeldElsewhereDel -->|No| IgnoreDel[No CSO to delete<br/>Remove RPEI, skip]
    AlreadyObsoleteDel -->|Yes| ReplayedDel[Delete already reported<br/>by an earlier import<br/>Remove RPEI, skip]
    AlreadyObsoleteDel -->|No| MarkObsolete[Set Status = Obsolete<br/>RPEI: Deleted<br/>Add to update list]

    %% --- Create/Update path ---
    CheckDelete -->|No| FindCso[Find existing CSO<br/>by external ID]
    FindCso --> CsoExists{CSO<br/>exists?}

    CsoExists -->|No| HeldElsewhere{External ID held under<br/>another Object Type? #2049<br/>Connector declares External IDs<br/>unique across Object Types}
    HeldElsewhere -->|No| CreateCso
    HeldElsewhere -->|Yes| TypeChangeAllowed{Full Import whose Run Profile<br/>allows Object Type changes?}
    TypeChangeAllowed -->|No| RefuseTypeChange[RPEI: ObjectTypeChanged<br/>naming both Object Types<br/>Nothing created; held CSO kept<br/>and excluded from deletion detection]
    TypeChangeAllowed -->|Yes| CreateCso[Create new CSO<br/>Map all import attributes<br/>to CSO attribute values<br/>Partition: its placement, else<br/>the Run Profile's #2723<br/>RPEI: Added<br/>A held CSO is left to<br/>deletion detection]
    CreateCso --> AddToCreate[Add to create list<br/>Update seenExternalIds<br/>with CSO reference]

    CsoExists -->|Yes| CheckProvisioning{CSO status =<br/>PendingProvisioning?}
    CheckProvisioning -->|Yes| TransitionNormal[Transition to Normal status<br/>Object confirmed in target system]
    CheckProvisioning -->|No| UpdateCso
    TransitionNormal --> UpdateCso[Update CSO attributes<br/>Compare each import attribute<br/>against existing CSO values<br/>Only stage actual changes<br/>usually a no-op for a CSO whose<br/>export was optimistically applied #1079<br/>Restamp the Partition where its<br/>placement differs, no RPEI #2723]
    UpdateCso --> HasChanges{Attribute<br/>changes?}
    HasChanges -->|Yes| RpeiUpdated[RPEI: Updated]
    HasChanges -->|No| RpeiNoChange[No RPEI created<br/>CSO still added to update list<br/>for reference resolution]
    RpeiUpdated --> AddToUpdate[Add to update list<br/>Full Import: request hash stamp<br/>Delta Import with changes: request hash clear]
    RpeiNoChange --> AddToUpdate
```

## Deletion Detection (Full Import Only)

Deletion detection runs in two phases (Run Profile Safeguards, #1618): Phase A resolves every candidate with no side effects, so Phase B can decide whether the whole run's worth of detected deletions is within the Run Profile's limits before anything is touched.

```mermaid
flowchart TD
    Start([For each Object Type to check<br/>every selected one, plus each deselected<br/>one with an External ID #1474<br/>held back if an enabled Synchronisation<br/>Rule is bound to it]) --> GetExisting[Get all existing CSO external IDs<br/>for this object type from database<br/>Pending Provisioning CSOs excluded<br/>Scoped to target partition if set]
    GetExisting --> GetImported[Get all imported external IDs<br/>for this object type from collection]
    GetImported --> Compare[Except: find CSO external IDs<br/>not in imported set]
    Compare --> Loop{More missing<br/>external IDs?}
    Loop -->|No| NextType([Next object type])
    Loop -->|Yes| FindCso[Resolve the next 1,000 missing<br/>external IDs in one query, as summaries:<br/>id, status, Object Type #2521<br/>Only among the CSOs compared:<br/>same Object Type and partition #2948]
    FindCso --> Found{CSO found and not<br/>already processed<br/>in this import run, nor<br/>refused an Object Type change?}
    Found -->|No| Drop[Not a candidate<br/>Not found, or ext ID may have<br/>been updated during import]
    Drop --> Loop
    Found -->|Yes| Classify{CSO already<br/>Obsolete?}
    Classify -->|Yes| AlreadyObsolete[Candidate: already Obsolete]
    Classify -->|No| NewlyMarked[Candidate: newly marked]
    AlreadyObsolete --> Loop
    NewlyMarked --> Loop

    NextType -.->|All object types resolved| Limits{Newly marked count, not counting<br/>CSOs retired by an allowed<br/>Object Type change #2049, above<br/>MaxDetectedDeletions, or share of<br/>in-scope CSOs above<br/>MaxDetectedDeletionsPercent?}
    Limits -->|Yes| Refuse[Refuse: touch nothing else<br/>not even stale Pending Export cleanup<br/>Activity.DetectedDeletionsWithheld = count<br/>Warning appended to the Activity<br/>Object Type change retirements still applied]
    Refuse --> Reconcile
    Obsolete --> Reconcile
    StillGone --> Reconcile
    Reconcile[Reconcile allowed Object Type changes #2049:<br/>a replacement whose held CSO was not retired<br/>is withdrawn before it is created<br/>RPEI: ObjectTypeChanged]
    Limits -->|No, or no limits set| Apply[Apply the candidates<br/>1,000 at a time #2521]
    Apply --> ClearPes[Clear stale Pending Exports<br/>one statement per batch<br/>export evaluation does not<br/>exclude Obsolete CSOs]
    ClearPes --> WasObsolete{Already<br/>Obsolete?}
    WasObsolete -->|Yes| StillGone[Reported by an earlier import<br/>Awaiting a synchronisation run<br/>No RPEI, no status write]
    WasObsolete -->|No| Obsolete[Load only these CSOs whole #2521<br/>Set CSO Status = Obsolete<br/>Set LastUpdated = UtcNow<br/>RPEI: Deleted, DeletionDetected outcome<br/>Add to update list, saved a unit<br/>at a time on a Full Import]
```

**Refused, not partially applied**: when either limit is exceeded, no candidate is marked, because the import that fed detection may itself be wrong (a broken filter or base DN). The warning makes the Activity complete with a warning, and a run that withheld deletions never counts as a successful Full Import for the stranded-value sweep gate (`FullImportSuccessEvaluator`, #1605). The percentage is measured against the number of CSOs in the run's scope at the start of deletion detection.

**Reported once, not once per run**: a CSO stays Obsolete until a synchronisation run on its own Connected System deletes it, so every import in between finds it missing again. Only the first records a deletion; the rest change nothing and report nothing, because the object was Obsolete before the run started and Obsolete after. The Pending Export cleanup still runs each time (unless the run is refused): export evaluation does not exclude Obsolete CSOs, so a synchronisation on another Connected System can stage an export against one at any point between imports.

**Summaries, not whole objects (#2521)**: the run holds the External IDs it read by Object Type, as values only, and releases them once deletion detection and the unconfirmed Create retry have read them. A candidate is held as its id, status and Object Type until it is applied, and only the objects newly marked as deleted are ever loaded whole, so a run that finds many objects missing, or that the deletion limits refuse, holds little memory. A missing External ID resolves only among the objects compared (the run's Object Type and Partition, never one waiting to be provisioned), so two objects sharing an External ID across Partitions can no longer mark the wrong one deleted (#2948).

**Safety rule**: If zero objects were imported, deletion detection is skipped entirely. This prevents accidental mass-deletion when the Connected System returns no data due to connectivity issues.

**Delta Import exception**: Deletion detection runs for a Full Import, and for a Delta Import whose Connector read every object instead of its changes (one with no watermark to continue from, #2720). Other Delta Imports handle explicit deletes via `ObjectChangeType.Deleted` from the connector (e.g., LDAP tombstone/changelog entries).

### Delta Import deletion limits

A Delta Import's explicit deletes are guarded by the same `MaxDetectedDeletions` and `MaxDetectedDeletionsPercent` limits (#2089). Each delete marks its CSO Obsolete in memory as its page is processed, and is recorded with the CSO's status and `LastUpdated` beforehand; a delete a later page supersedes (#2074) is taken out of that record. Nothing is saved until every page has been read, so once the last page is in, and before staging, the run takes one decision for all of them:

- **Within the limits, or no limit set**: every delete stands, exactly as before. `Activity.DetectedDeletionsWithheld = 0`.
- **Over either limit**: every recorded CSO is put back to its previous status and `LastUpdated`, taken off the update list, and its RPEI (with its `DeletionDetected` outcome) removed. Creates and updates in the run are staged as normal. `Activity.DetectedDeletionsWithheld` is the withheld count and a Delta-Import-specific warning is appended, so the Activity completes with a warning.

The count excludes replays for CSOs already Obsolete and deletes for objects JIM does not hold, which are dropped as they are read. The percentage base is the CSO count in the Run Profile's scope before staging, the same base a Full Import uses.

**The watermark is kept on a refusal.** A Full Import that refuses loses nothing, because the next one looks for every object again; a Delta Import whose watermark moved past the withheld deletes would never read them again. A refused run therefore drops the captured watermark, as a failed run does (#1868), and each following Delta Import re-reads the same window and refuses again until an administrator fixes the source, raises the limit, runs an unlimited Delta Import Run Profile by hand (the watermark belongs to the Connected System, not the Run Profile), or runs a Full Import.

## Paged LDAP Full Import (#72, #2521)

For OpenLDAP, 389 Directory Server and Generic LDAP directories, RFC 2696 paging cookies are connection-scoped; starting a new search on the same connection invalidates all outstanding paging cursors. The LDAP Connector therefore reads each Container and Object Type pair with a search on a dedicated `LdapConnection`, at most Import Concurrency at once (default 4, max 8). Until v0.18.0 those searches were read to the end inside the first call, which handed JIM the whole directory as one page; now each search pages into one bounded buffer held by `LdapFullReadCursor`, and each call to the Connector takes one Run Profile Page Size of objects from it, returning a continuation token while anything is left (#2521). JIM processes each page while the searches read the next, and holds about one page handed over, one page buffered and one directory page per search, whatever the size of the directory.

Active Directory is unaffected: it supports multiple concurrent paged searches on a single connection, and its cookies survive between calls, so it pages every Container and Object Type pair on each call as before.

```mermaid
flowchart TD
    Start([First call of a Full Import<br/>OpenLDAP, 389 or Generic<br/>directory detected]) --> BuildSearches[One search per Container and<br/>selected Object Type, in groups:<br/>the Object Type read order JIM<br/>handed over, referenced types first]
    BuildSearches --> StartCursor[LdapFullReadCursor.Start<br/>Up to Import Concurrency searches,<br/>each on its own LdapConnection<br/>1 without a connection factory<br/>A group starts once the group<br/>before it is read to the end]
    StartCursor --> Buffer[Each search pages into one<br/>bounded buffer, waiting<br/>while the buffer is full]
    Buffer --> Take[TakePageAsync: up to one<br/>Run Profile Page Size of objects]
    Take --> More{Anything left<br/>to read?}
    More -->|Yes| Token([Return the page with a<br/>continuation token<br/>The next call takes the next page])
    More -->|No| Last([Return the last page<br/>no token])
    Buffer -->|A search fails| Fail([The failure is thrown by the next call<br/>never reported as the end of the read])
```

**Key properties**: a search that fails stops the others, and its error is thrown to JIM rather than ending the read early, which would have deletion detection take every unread object as deleted. The cursor lives from the first call to `CloseImportConnection`, which stops the searches and waits for each to close its connection.

## Two-Phase CSO Persistence (#427)

When the CSO create batch writes enough rows (CSOs plus their attribute values, at least `ParallelBatchWriter.MinimumRowsForParallelWrite`, 5,000; #2872, #2669), `CreateConnectedSystemObjectsAsync` partitions the work across N parallel database connections. The threshold counts rows, not objects, and does not scale with the core count: it used to be `objects >= parallelism x 50`, so the larger the host the less it wrote in parallel. A phased write ensures that cross-partition FK references (e.g., a CSO in partition A referencing a CSO in partition B) succeed without post-hoc fixup.

**How many connections.** N scales with the rows: one connection for every `ParallelBatchWriter.RowsPerParallelConnection` (1,250) rows, at least two and at most the write parallelism (`JIM_WRITE_PARALLELISM`, default the core count), decided by `ParallelBatchWriter.ConnectionsForWrite`. So a write at the threshold uses four connections, and a write of 20,000 rows or more uses all sixteen of a 16-core host. Both constants come from `ParallelBulkWriteBenchmarkDatabaseTests` on a 16-core host (#2669): a 6,000-row page gained at least 1.8x in every measurement on four connections but varied from 1.4x to 3.9x on sixteen, while from about 20,000 rows sixteen connections gained most (3.6x to 5.2x). Below the threshold the gain is a few milliseconds a call, not worth giving up the single transaction. Every bulk writer that goes parallel (this one, the Metaverse Object create, the execution item flush, the change record writer and the create-with-history batch below) takes its connection count from the same rule.

For small batches, and whenever the caller holds a transaction on its context, all CSOs and attribute values are written on a single connection in one transaction.

```mermaid
flowchart TD
    Start([CreateConnectedSystemObjectsAsync]) --> PreGen[Pre-generate GUIDs<br/>for all CSOs and attribute values]
    PreGen --> FixupFK[Fixup ReferenceValueId FKs<br/>within this batch +<br/>previously committed batches]
    FixupFK --> SizeCheck{CSOs + values >=<br/>row threshold, and<br/>no caller transaction?}

    SizeCheck -->|No| SingleConn[Write all CSOs + attributes<br/>on single EF connection<br/>in one transaction]
    SingleConn --> Done([Done])

    SizeCheck -->|Yes| Partition[Partition CSOs across<br/>N parallel connections]
    Partition --> Phase1[Phase 1: INSERT CSO rows<br/>across all partitions<br/>Each partition commits independently]
    Phase1 --> Phase1Done[All CSO rows now visible<br/>to all transactions]
    Phase1Done --> Phase2[Phase 2: INSERT attribute values<br/>partitioned by value row, not by CSO<br/>ReferenceValueId FKs can target<br/>any CSO in this or prior batches]
    Phase2 --> Phase3[Phase 3: mark every CSO<br/>synchronisation-pending]
    Phase3 --> Done
    Phase1 -->|Any phase fails| Remove[Delete the CSO rows this call committed<br/>values go with them by cascade<br/>then rethrow]
    Phase2 -->|Any phase fails| Remove
    Phase3 -->|Any phase fails| Remove
```

**Why phases?** Without the split, a CSO in partition A could have an attribute referencing a CSO in partition B. If both partitions write concurrently in one transaction, partition A's FK INSERT would fail because partition B's CSO row isn't committed yet. Phase 1 commits all CSO rows first, making them globally visible; Phase 2 then writes attribute values with full FK visibility. The values are partitioned by row rather than by CSO, so a large group's members spread across every connection instead of landing on one (#2872); because one CSO's values may then commit on several connections, the synchronisation-pending mark (#2092) is written in Phase 3, once every value has committed.

**Failure.** The phases commit separately, so the parallel write is not one transaction. A failure in any phase deletes the CSO rows the call committed (only those: a CSO id that already existed failed its own partition and is left alone) before the failure propagates, so the import finds nothing of the batch, as after the single-connection rollback. Only a process crash between a commit and that removal can leave CSOs without their values. The Metaverse Object and Run Profile Execution Item bulk writers follow the same gate and the same removal on failure.

### A create batch's history is written beside its objects (#2909)

A Full Import's create batch writes its objects, their values, its Run Profile Execution Items (with their outcomes, causal edges, match candidates and stat counters) and its change records in one call, `ISyncRepository.CreateConnectedSystemObjectsWithHistoryAsync`. The change records are built before anything is written: `SyncServer` readies the objects first (`PrepareConnectedSystemObjectsForCreate`: ids, and each reference value's id as the create will write it), so each change record records its references as written. Before #2909 the batch was three writes one after another (objects, then items, then change records on one connection); at 500,000 objects the change records were about 0.38 s of each 0.65 s batch, and a large group's value changes took one connection while its values took sixteen.

Nothing in the history depends on the objects being committed: a change record names its object by plain id, with no foreign key (see "Audit Rows Name Objects by Plain Id" in `src/CLAUDE.md`), and so does an execution item. A change record's only foreign keys are to its execution item (`ActivityRunProfileExecutionItemId`, set null on delete), and its attribute and value rows' are to the change record and attribute row above them and to the Connected System attribute. So a batch large enough for the parallel gate (all its rows counted) is written as two parts at once:

```mermaid
flowchart TD
    Start([CreateConnectedSystemObjectsWithHistoryAsync]) --> Gate{Every row of the batch >=<br/>row threshold, and<br/>no caller transaction?}
    Gate -->|No| One[Objects, values, items, outcomes,<br/>edges, counters, change records<br/>on the EF connection in one transaction]
    Gate -->|Yes| Split[Split the write parallelism<br/>between the two parts<br/>in proportion to their rows]
    Split --> Objects[Objects part:<br/>Phase 1 CSO rows, Phase 2 values<br/>across its share of connections]
    Split --> History[History part:<br/>items, outcomes and change record rows<br/>on the EF connection, one transaction<br/>then change attribute rows, then<br/>change value rows, each partitioned<br/>by row across its share of connections]
    Objects --> Finish[Once both have committed, one transaction:<br/>mark CSOs synchronisation-pending,<br/>causal edges, match candidates,<br/>stat counters]
    History --> Finish
    Finish --> Done([Done])
    Objects -->|Any step fails| Remove[Wait for both parts, then delete<br/>what the call committed: values, CSOs,<br/>outcomes, change records with their<br/>rows by cascade, items; rethrow]
    History -->|Any step fails| Remove
    Finish -->|Fails| Remove
```

- **Identical rows.** A change value's reference to an object of this batch is written with its id, as the serial path wrote it once the objects had committed: the history part reads which referenced objects exist, and adds the batch's own. `CsoCreateWithHistoryDatabaseTests` compares every column of every row against the old serial writes.
- **Nothing of a failed batch remains.** The pending mark and the stat counters are written last, in one transaction, because a counter increment cannot be taken back by deleting rows. A failure in either part, or in that last step, removes everything the call committed, so the import is left with no object without its history and no history without its object.
- **Connections.** The two parts share the connections the batch's rows earn (`ParallelBatchWriter.ConnectionsForWrite`, then `ParallelBatchWriter.SplitConnections`), so together they hold no more connections than one parallel write of the same rows would, plus the EF connection as before: at most 17 of the pool's 30 on a 16-core host.
- **Pipelining batches was not taken.** Building batch N+1 while N is written gains little (the build is in memory and quick next to the write), and would put two batches' writes and two batches' failures in flight at once, and batch N+1's references to N's objects rely on N being committed.

The change record writer used by update batches (`PersistCsoChangesAsync`) partitions the same way when a call is large enough: change rows on one connection, then attribute rows and value rows by row across the parallel connections, removing the change rows (and their rows by cascade) if any phase fails.

## Confirming Import - Pending Export Reconciliation

As each batch of updated CSOs is saved, the import processor reconciles previously exported changes against the values it has just saved (#2908). This is how JIM confirms that exports actually took effect.

Each update batch loads only its own objects' Pending Exports as it is reached, the next batch's alongside the current one's save (#2521), rather than every Pending Export of the Connected System at once. Each batch then reconciles while the import still holds its objects' values, before they are released. A CSO the run's hydration loaded whole, and which holds after the save exactly what the save wrote, is judged from those values: the probe questions a reload would put to the database (#2669) are answered from them instead (`SyncEngine.AnswerReconciliationProbes`), so every verdict and every recorded last imported value is the same. Any other CSO is reloaded from the database in pages of the sync page size and probed, as all of them were before: one found deleted or by another route, one loaded in part, one compared on two pages, one whose save was not applied to it as written, and one holding an outstanding reference when the cross-batch fix-up resolved references. Each batch writes its results before the next batch is saved, execution items first: the items reconciliation raises for objects the import did not change, then the outcomes it merges onto the import's own items, then the Pending Export deletions and updates. The raised items are still counted in the Activity's totals with the run's last items, as before. An object the save phase holds twice (a Delta Import that updates it and is then told it was deleted under another Object Type, #2049) is reconciled once, reloaded, after every batch is saved.

```mermaid
flowchart TD
    Start([ReconcileSavedBatchAsync<br/>once per update batch]) --> Gate{CSO held exactly<br/>as saved? #2908}
    Gate -->|Yes| Held[Answer the probe plan<br/>from the values held]
    Gate -->|No| Reload[Reload in pages:<br/>probe, then Core load<br/>leaving probed attributes out]
    Held --> LoadPE
    Reload --> LoadPE[Per batch, only when it holds a change<br/>awaiting an Initial Password: read which<br/>accounts are still owed a password, #2039]
    LoadPE --> Loop{More CSOs<br/>with Pending Exports?}
    Loop -->|No| Flush[Write the batch's execution items and<br/>merged outcomes, then its Pending<br/>Export changes]
    Flush --> Summary[After the last batch, log the summary:<br/>Confirmed / Retry / Held / Released / Deleted<br/>and how many CSOs were reloaded, and why]
    Summary --> Sweep[JudgeUnreconciledInitialPasswordHoldsAsync #2039:<br/>every held change whose CSO this import<br/>did not reconcile, Full and Delta Import alike<br/>One query from the partial index on the flag,<br/>one owed-password lookup for them all]
    Sweep --> SweepOwed{Password still owed<br/>to its Metaverse Object?}
    SweepOwed -->|Yes| SweepHeld[Still held: untouched]
    SweepOwed -->|No, or no Metaverse Object| SweepReleased[Released exactly as above, no RPEI<br/>Nothing else on the object is<br/>confirmed or retried<br/>An unconfirmed Create keeps its status]
    SweepHeld --> SweepSummary[Log held / released summary]
    SweepReleased --> SweepSummary
    SweepSummary --> Done([Done])

    Loop -->|Yes| StatusGate{Pending Export<br/>status? #1826}
    StatusGate -->|Executing, Parked, or Pending<br/>with nothing written yet| Untouched[Left untouched<br/>Executing ones stranded by a crash<br/>are recovered at Worker startup<br/>Parked ones await a Unique Value<br/>Generation decision, #242]
    Untouched --> Loop
    StatusGate -->|Exported or ExportNotConfirmed,<br/>or Pending with changes already<br/>written awaiting confirmation #1398| Compare[For each attribute change<br/>awaiting confirmation:<br/>Compare expected value<br/>against CSO current value]
    Compare --> PerChange{Change<br/>confirmed?}
    PerChange -->|Yes| RemoveConfirmed[Remove the confirmed change<br/>from the Pending Export<br/>RPEI: ExportConfirmed outcome]
    PerChange -->|No| Retry[Status = ExportedNotConfirmed<br/>RPEI: ExportNotConfirmed<br/>One more import on NotConfirmedCount, #3247<br/>Sent again at the next export run<br/>however many imports have missed it, #2119]
    PerChange -->|No, last exported inside the Connector's<br/>settling window, #3210| Settling[Held: left exactly as it is, not retried<br/>RPEI: ExportAwaitingConfirmation outcome<br/>and an information statement, no error<br/>Judged again by the next import]
    PerChange -->|No, written with an interim value<br/>and a password still owed, #2039| Held[Held: left exactly as it is<br/>No RPEI, not retried<br/>Counted in the summary]
    PerChange -->|No, written with an interim value<br/>and no password owed any more| Released[Released: Status = Pending<br/>AwaitsInitialPassword cleared, no RPEI<br/>Written as an Update on the next export]

    RemoveConfirmed --> Remaining{Any changes<br/>remaining?}
    Retry --> Remaining
    Settling --> Remaining
    Held --> Remaining
    Released --> Remaining
    Remaining -->|No| Delete[Queue Pending Export<br/>for batch deletion<br/>Export fully confirmed]
    Remaining -->|Yes| Update[A Create becomes an Update:<br/>the import proved the object exists<br/>Recompute status, queue for batch update]

    Delete --> Loop
    Update --> Loop
```

**Order of work.** Reconciling batch by batch is safe because a batch's verdicts depend only on what its own objects hold, and on the Pending Exports and holds, which the save phase does not write. A failure part way stops the run with the later batches unsaved rather than saved and unreconciled; either way the Activity fails and the next import starts again. Because each batch writes its execution items before its Pending Export changes, a failure can leave a recorded confirmation whose Pending Export the next import judges again, but never a Pending Export removed with nothing recording why. The "Reconciling Pending Exports" step on the Activity now covers only the holds sweep: the time reconciliation takes is part of "Saving changes".

## Key Design Decisions

- **Duplicates are found before any object is processed**<br /> Each page is scanned for repeated external IDs before its first object is processed (#2063), so every copy of a repeated object is rejected before anything is created or updated from it. Rejecting the first copy only once the second turned up was too late for an object JIM already held, whose update had been applied by then. A rejected copy still counts as returned for deletion detection, so a duplicate never deletes the object it repeats.

- **Cross-page duplicate detection**<br /> A `HashSet<string>` holds the external IDs of every earlier page of a paginated import; a later copy is rejected, because the earlier page has already decided the object. This is defence-in-depth against directory servers with faulty paging (e.g., Samba AD).

- **Same-batch duplicate handling**<br /> When an external ID is repeated within a single page, EVERY copy is rejected (no "random winner" based on order). This forces data owners to fix the source data. It applies to every Connector, whether it imports from a file or by calls.

- **Watermark consistency**<br /> For paginated delta imports, the original persisted connector data (watermark/USN) is passed to every page, ensuring consistent queries. The new watermark from the first page is only saved at the very end of the run, once everything the pages returned has been staged (#1868): a run that fails or is cancelled before then keeps the watermark it started with, so the next Delta Import re-reads what it did not stage rather than skipping it.

- **RPEI list separation**<br /> RPEIs are maintained separately from the Activity during import to avoid EF Core accidentally persisting CSOs before they're ready (EF would follow the Activity -> RPEI -> CSO navigation chain during `SaveChanges`).

- **Zero-import safety**<br /> If no objects are imported, deletion detection is skipped entirely to prevent accidental mass-deletion when connectivity to the source system fails.

- **PendingProvisioning transition**<br /> CSOs created during export (provisioning) start with `PendingProvisioning` status. The confirming import transitions them to `Normal` when the object is confirmed to exist in the target system.

- **Holds are judged at every import, returned or not (#2039)**<br /> Reconciliation runs only over the CSOs an import updated, but a change held until an Initial Password is delivered usually sits on an account that stops changing: the confirming import stamped its disabled state, so a later Full Import skips it by its content hash, and a Delta Import never returns it. A password that then expires or is cancelled, or is delivered without enabling the account, changes nothing an import reads. So after reconciliation every import, Full or Delta, judges each held change on a CSO it did not reconcile (`JudgeUnreconciledInitialPasswordHoldsAsync`): still held while a password is owed to the Metaverse Object, released otherwise. It releases and nothing more, because that CSO's values may predate the export. The held set comes from one query per run (`ISyncRepository.GetInitialPasswordHoldSummariesAsync`) led by the partial index on `AwaitsInitialPassword`, so a Connected System with nothing held pays an empty index probe. See "The hold" in [Export Execution Flow](EXPORT_EXECUTION_FLOW.md#key-design-decisions).

- **Parallel LDAP connections (#72), paged (#2521)**<br /> OpenLDAP, 389 Directory Server and Generic directories use connection-scoped RFC 2696 paging cookies, so each Container and Object Type pair gets its own `LdapConnection`. Concurrency is capped by the Import Concurrency setting (default 4, max 8). The searches page into one bounded buffer that JIM takes a page from per call, so a Full Import holds one page at a time rather than the whole directory. AD directories are unaffected; they multiplex paged searches on a single connection. Without a connection factory the searches share the import's connection, one at a time.

- **Two-phase parallel write (#427)**<br /> CSO persistence splits INSERT into two committed phases (CSO rows first, then attribute values) so that cross-partition FK references (ReferenceValueId pointing to a CSO on a different parallel connection) succeed without post-hoc fixup. Batches writing fewer rows (CSOs plus values) than `ParallelBatchWriter.MinimumRowsForParallelWrite` (5,000) bypass this and write on a single connection (#2872), and larger ones use one connection per 1,250 rows up to the write parallelism (#2669). Write parallelism, the most connections one write uses, defaults to `Environment.ProcessorCount` (minimum 2) and is tuneable via `JIM_WRITE_PARALLELISM`.

- **Partition-scoped imports (#353)**<br /> Run Profiles can target a specific partition via `GetTargetPartitions()`. When set, only containers within that partition are imported; otherwise all selected partitions are included. This applies to both the import data collection and deletion detection scope. Deletion detection is scoped to the target partition, so CSOs in other partitions are not incorrectly marked as obsolete. A CSO's Partition is where its Connector places it (`IConnectorPartitionPlacement`, #2723; the LDAP Connector by distinguished name), not the Run Profile that first read it, so that scope holds every object in the Partition, including those an unscoped run created or JIM provisioned; see `engineering/developer/connectors.md` > Saying which Partition an object is in.

- **Cancellation safety**<br /> When a cancellation is requested, the page being read is finished and no further pages are requested. A Delta Import stages only after every page has been read, so one cancelled while reading persists no Connected System Objects at all; one cancelled after deletion detection skips persistence. A Full Import keeps the units it has already saved and discards the one it was building (#2521); the import-incomplete mark it set before its first unit holds Full and Delta Synchronisation of the Connected System back until an import that reads every object completes. A run cancelled while saving stops reconciling at the next batch, recording the execution items reconciliation has raised so far, so no Pending Export it deleted goes unreported. In every case the run's new watermark is not recorded (#1868), so the next Delta Import re-reads anything the cancelled run did not stage.

- **Bounded change tracker**<br /> Existing Connected System Objects are hydrated without tracking (`AsNoTrackingWithIdentityResolution`, #917), so reading pages adds nothing to the EF Core change tracker. `ClearChangeTracker` is called after each update batch, and each batch's hydrated attribute values are released once persisted and reconciled, keeping memory consumption bounded regardless of total import size; a Full Import also releases each unit once saved, so it never holds more than one unit's objects (#2521). Reconciliation holds nothing across batches either: its outcomes are written with each batch, and no lookup of every execution item is kept for the end (#2908).

- **Optimistic export apply** (#1079)<br /> No import-side behaviour changed for this feature; it is purely an export-side optimisation (see [Pending Export Lifecycle](PENDING_EXPORT_LIFECYCLE.md)). It changes the practical *outcome* of the "Update CSO attributes" step above: a CSO whose export was optimistically applied already carries the exported values, so the confirming import's set-diff typically finds nothing to stage, and no `Updated` RPEI is created for it.
