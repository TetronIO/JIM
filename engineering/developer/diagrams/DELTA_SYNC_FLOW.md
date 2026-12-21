# Delta Sync Flow

> Last updated: 2026-12-21, JIM v1.1.0

This diagram shows how Delta Synchronisation differs from Full Synchronisation. Both use identical per-CSO processing logic; the only difference is CSO selection and a few lifecycle steps.

## Full Sync vs Delta Sync Comparison

| Aspect | Full Sync | Delta Sync |
|--------|-----------|------------|
| CSO Selection | ALL CSOs, every run (#891) | Only CSOs marked `SynchronisationPending` (#2092), `DerivedInputChangePending` (#1750) or `ScopeReviewPending` (#892), or created or updated since the watermark (`Created` or `LastUpdated` > watermark), plus every CSO of an Object Type a claimed configuration change awaiting synchronisation names (#2615) |
| Early Exit | Never | Yes, if 0 modified CSOs, no configuration change was claimed (#2615), no Metaverse Object awaits an export scope review (#892, #1925) and no generated value an export corrected awaits carrying (#242) |
| Paging | One Object Type at a time, in dependency order (#2492), then a closing sweep | The same, over the selected CSOs |
| Per-page pipeline | Identical | Identical |
| Watermark Update | Yes (establishes the baseline for the next Delta Sync) | Yes (even when 0 changes) |
| Stranded-value sweep after a Connector Space clear (#1549, #1605) | Runs if armed and gated open | Never |
| Configuration changes awaiting synchronisation (#2615) | Claimed at the start, marked applied on completion | The same: an import Synchronisation Rule, Attribute Flow, Object Matching Rule or Attribute Priority change takes effect at the next synchronisation, Delta or Full |
| Use Case | Initial sync, periodic reconciliation, changes a Delta Sync does not apply | Incremental updates |

Neither run type filters by partition: a Run Profile's partition (#353) scopes imports only.

## Delta Sync Flow

```mermaid
flowchart TD
    Start([PerformDeltaSyncAsync]) --> Claim[Claim the configuration changes<br/>awaiting synchronisation #2615<br/>before any Synchronisation Rule is loaded<br/>Each names an Object Type to<br/>process in full this run]
    Claim --> Watermark[Determine watermark:<br/>LastSyncCompletedAt<br/>or DateTime.MinValue if first run]

    Watermark --> SharedMatch[Mark shared-match partners #3334:<br/>an object an ambiguous import match<br/>left unjoined beside one this run<br/>selects gets SynchronisationPending]
    SharedMatch --> CountModified[Count CSOs modified<br/>since watermark, plus every<br/>CSO of the claimed types]
    CountModified --> HasChanges{Modified CSOs > 0,<br/>any change claimed #2615,<br/>any MVO flagged<br/>ScopeReviewPending, or any<br/>generated value revision<br/>pending, #242?}

    HasChanges -->|No| EarlyWatermark[Update watermark<br/>to UtcNow<br/>marks untouched]
    EarlyWatermark --> EarlyDone([Return - no work needed])

    HasChanges -->|Yes| CountPE[ObjectsToProcess = modified CSOs<br/>Pending Exports are handled as a<br/>side effect of CSO evaluation]
    CountPE --> LoadCaches[Load Synchronisation Rules, object types<br/>Derived flow graph #1750<br/>Drift detection cache<br/>Export evaluation cache: export rules to<br/>every Connected System, this one included #1284<br/>Unique Value Generation setup #242<br/>Order the Object Types in use by dependency #2492]

    LoadCaches --> PageLoop{Next page<br/>non-empty?}

    PageLoop -->|Yes| LoadPage[Load next page of CSOs: marked,<br/>or Created or LastUpdated > watermark,<br/>or of a claimed type, loaded as Full Sync #2615<br/>One Object Type at a time, referenced<br/>types first #2492, each ordered by Id<br/>with its own keyset cursor:<br/>Id > last row of previous page #1858<br/>each page ending at the page size or at<br/>100,000 attribute values, whichever<br/>comes first #2934<br/>then a closing sweep of objects<br/>created mid-run behind a walked type<br/>Capture each marked row's xmin<br/>Seed page identity map #1612]
    LoadPage --> CsoLoop{More CSOs<br/>in page?}

    CsoLoop -->|Yes| CheckCancel{Cancellation<br/>requested?}
    CheckCancel -->|Yes| Return([Flush the current page, then return<br/>Watermark not advanced])
    CheckCancel -->|No| Pass1[Pass 1: every CSO in page<br/>ProcessObsoleteConnectedSystemObjectTeardownAsync<br/>- Tear down obsolete CSOs<br/>- Populate _pendingDisconnectedMvoIds]
    Pass1 --> PrefetchJoins[PrefetchJoinMatchesForPageAsync #2020:<br/>the page's join lookups, loads and<br/>join counts in one batch, as Full Sync]
    PrefetchJoins --> Pass2[Pass 2: non-obsolete CSOs<br/>ProcessActiveConnectedSystemObjectAsync<br/>Identical to Full Sync:<br/>join, project, Attribute Flow, drift]
    Pass2 --> CsoLoop

    CsoLoop -->|No| PageFlush[Page flush pipeline:<br/>1. Deferred reference attributes<br/>New MVOs created first, recorded as<br/>unpublished; steps 2 to 10 then in one<br/>transaction #2848, which publishes them<br/>and commits before step 11<br/>2. PersistPendingMetaverseObjectsAsync:<br/>join states clear SynchronisationPending<br/>in the same statement, then one guarded<br/>clear of both marks, then held-back<br/>objects kept marked #2343, then scope flags<br/>3. Generated value assignments: stale<br/>ones deleted, the page's committed #242<br/>4. CreatePendingMvoChangeObjectsAsync<br/>5. EvaluateQueuedDriftAsync<br/>6. EvaluatePendingExportsAsync<br/>7. FlushPendingExportOperationsAsync<br/>8. ResolvePendingExportReferenceSnapshotsAsync<br/>9. FlushObsoleteCsoOperationsAsync<br/>10. FlushPendingMvoDeletionsAsync<br/>11. FlushPageHistoryAsync: prepare the page's<br/>RPEIs and change records, wait for the<br/>previous page's history write #2924, and<br/>hand them to the history writer, which<br/>writes them while the next page loads,<br/>is processed and saves its changes,<br/>see Full Sync flow<br/>12. Clear change tracker and page<br/>identity map, update progress]
    PageFlush --> PageLoop

    PageLoop -->|No| CrossPage[Cross-page reference resolution<br/>Reload CSOs with unresolved references<br/>in batches bounded by objects and<br/>reference values #2492<br/>Merge reference-attribute changes under<br/>the existing MvoChange parent RPEI<br/>Re-run persist/flush pipeline]
    CrossPage --> PostPasses[FlushDeferredRecallRpeisAsync<br/>ProcessScopeReviewPendingMetaverseObjectsAsync #892 #1925<br/>ProcessGeneratedValueRevisionsPendingAsync #242<br/>Return undrawn sequence numbers #2044<br/>See Full Sync for the export scope review]
    PostPasses --> UpdateWatermark[Update watermark<br/>LastSyncCompletedAt = UtcNow]
    UpdateWatermark --> ApplyClaimed[Mark the claimed configuration<br/>changes applied #2615<br/>Only on completion: a cancelled or<br/>failed run leaves them for the next]
    ApplyClaimed --> Done([Sync Complete])
```

## Watermark Mechanism

```mermaid
flowchart LR
    subgraph "First-Ever Delta Sync"
        NullWatermark[LastSyncCompletedAt<br/>= null] --> DefaultMin[Defaults to<br/>DateTime.MinValue]
        DefaultMin --> AllCSOs[All CSOs selected<br/>Behaves like Full Sync]
    end

    subgraph "Subsequent Delta Syncs"
        PrevWatermark[LastSyncCompletedAt<br/>= previous sync time] --> FilterCSOs[Only CSOs marked, or where<br/>Created or LastUpdated > watermark]
        FilterCSOs --> SubsetCSOs[Subset of CSOs<br/>processed]
    end

    subgraph "Watermark Update"
        SyncCompletes[Sync completes<br/>successfully] --> SetWatermark[LastSyncCompletedAt<br/>= DateTime.UtcNow]
        SetWatermark --> Persisted[Persisted to database<br/>via repository]
    end
```

## Key Design Decisions

- **Identical per-CSO logic**<br /> Both full and delta sync share the exact same two-pass per-CSO methods (`ProcessObsoleteConnectedSystemObjectTeardownAsync()` and `ProcessActiveConnectedSystemObjectAsync()`) and page flush pipeline from `SyncTaskProcessorBase`, using `ISyncEngine` for pure domain decisions and `ISyncServer`/`ISyncRepository` for orchestration and data access. The only difference is which CSOs are selected for processing.

- **Early exit optimisation**<br /> Delta sync checks if any CSOs have been modified before loading caches and entering the page loop. If nothing has changed, it updates the watermark and returns immediately.

- **Watermark always advances**<br /> Even when zero CSOs are modified, the watermark is updated. This prevents the watermark from becoming stale if no changes occur for an extended period.

- **First delta sync processes everything**<br /> If `LastSyncCompletedAt` is null (no previous sync), the watermark defaults to `DateTime.MinValue`, effectively selecting all CSOs, the same set as a full sync.

- **Cross-page reference resolution (v0.10.0)**<br /> Both full and delta sync perform cross-page reference resolution after all pages are processed. CSOs with reference attributes that couldn't be resolved during page processing (because the referenced CSO was on a different page) are reloaded and resolved once all MVOs exist. New reference-attribute changes are merged under the existing MvoChange parent RPEI (rather than creating a second standalone RPEI for the same MVO), honouring the `IX_MetaverseObjectChanges_ActivityRunProfileExecutionItemId` unique index. The standard persist/flush pipeline runs again for the resolved references, each batch's state in one transaction, as the export scope review's and the generated value revision drain's are (#3085; see Full Sync). Only a reference that could still resolve later in the run defers its object. One to an object whose Object Type has already been walked and that existed before the run began (less the sweep's clock-skew margin) is final: nothing later in the run can join it, so it flows nothing, defers nothing and does not hold back the attribute's removals. The run counts final references in one Information line instead of warning per reference, and the Activity's object counts are restored when the step ends.

- **No partition filtering**<br /> Neither full nor delta sync filters CSOs by partition. A Run Profile's partition (#353) scopes the import that reads the Connected System and its deletion detection; synchronisation then processes whatever changed across the whole Connector Space.

- **No stranded-value sweep**<br /> The sweep that recalls values stranded by a Connector Space clear runs only after a Full Synchronisation (see [Full Synchronisation - CSO Processing Flow](FULL_SYNC_CSO_PROCESSING.md)). A Delta Synchronisation leaves the arming in place for the next Full Synchronisation.

- **Keyset paging (#1858)**<br /> Delta sync pages through the modified set by keyset cursor (the next page starts after the last CSO Id of the previous one), as full sync already did. Each page boundary deletes that page's obsolete CSOs (`FlushObsoleteCsoOperationsAsync`), so the modified set shrinks while it is paged; an `OFFSET` into it skipped the rows that moved up into the gap (with a whole page of obsolete CSOs, every other page), and the watermark then moved past them.

- **Two-pass per-CSO processing (v0.10.0)**<br /> Each page iterates over its CSOs twice. Pass 1 handles obsolete CSO teardown across all CSOs, populating `_pendingDisconnectedMvoIds` (Pending Export confirmation is done only by imports, #1826). Pass 2 runs join/projection/Attribute Flow only on non-obsolete CSOs. This ordering guarantees Pass 2 join attempts see the complete set of disconnected MVOs from Pass 1. Between the passes the page's import joins are looked up in one batch (#2020), as in Full Sync; see [Full Synchronisation - CSO Processing Flow](FULL_SYNC_CSO_PROCESSING.md).

- **The synchronisation-pending mark (#2092)**<br /> The watermark alone is not commit-order safe: writers stamp `Created`/`LastUpdated` while processing an object, long before the batch commits, and a run that is in flight writes its watermark (`UtcNow`) after reading past rows that commit later. Such a change carries a timestamp below the new watermark, so the next Delta Synchronisation would never see it (a Full Synchronisation, which evaluates every object since #891, would). `ConnectedSystemObjects.SynchronisationPending` closes this. Every writer that changes what synchronisation must see sets it with the change, never before it: import create (in the rows' own transaction; the parallel two-phase COPY marks in the transaction that commits the values), import update, Full Import deletion detection and explicit Delta Import deletes (the bulk update writes a constant `true`, and commits with its attribute value changes), Schema Refresh Removal, provisioning by export evaluation, the deletion of an object that others refer to, and the import's reference pass linking an identifier an object kept (both below). `ConnectedSystemObjectWriterCompletenessTests` fails for a new write path until it is classified. No whole-entity save writes it (ignored on update in EF, absent from the bulk update column list). The synchronisation clears it only on objects it processed, and only where the row's `xmin` still equals the version its page load read, so a change committed after the load keeps its mark. Because the run's own join-state write moves `xmin`, the clear for a newly joined object is folded into that statement; every other processed object is cleared by one guarded statement per page, shared with the derived-input mark so neither clear moves the other's guard; the unguarded scope-flag clear runs after both. Objects whose processing errored are cleared, as the watermark always passed them. The timestamp arms remain as belt and braces. Two locking rules keep this deadlock-free under concurrency (a deadlock between a synchronisation's clear and an import's update transaction was found at runtime): the guarded clear never waits for a row lock (`FOR NO KEY UPDATE SKIP LOCKED`; a row another writer holds is about to move its `xmin`, so skipping it is the guard's own outcome), and the two writers that must write, the import's bulk update and the synchronisation's join-state write, lock their rows in PostgreSQL's uuid order (`BulkSqlHelpers.OrderByDatabaseUuid` across chunks, a `locked` CTE within each).

- **Paging until empty (#2092)**<br /> Delta and Full Synchronisation page each Object Type by keyset until a page comes back empty, not to a page count fixed at the start, so objects entering the selection mid-run above the cursor are processed by the same run. The starting count is only the progress estimate; `ObjectsProcessed` may exceed `ObjectsToProcess`. A closing sweep then hands out, across all types, the objects created since the run began (less a clock-skew margin) that the type walks did not hand out; it reads the selection as ids and loads only those (#2861). A mark set mid-run below the cursor is picked up by the next run.

- **Object Types in dependency order (#2492)**<br /> As for Full Synchronisation (see [Full Synchronisation - CSO Processing Flow](FULL_SYNC_CSO_PROCESSING.md)), the selected objects are paged one Object Type at a time, referenced types first, so a referenced object new in the same delta is projected before the objects referencing it and the reference resolves in the page loop. Delta Synchronisation orders by the declared reference mappings only; it does not look up the types references are observed to point at.

- **Pages bounded by values as well as objects (#2934)**<br /> As for Full Synchronisation (see [Full Synchronisation - CSO Processing Flow](FULL_SYNC_CSO_PROCESSING.md)), a page ends at `Sync.PageSize` objects or at 100,000 attribute values, whichever comes first, its candidates counted first from the same selection its load uses (`GetConnectedSystemObjectValueCountsModifiedSinceAsync`, or the Full Synchronisation count for a type processed in full, #2615). With a value load plan (#2818), the count is of what the load brings: a planned attribute counts nothing where the load could leave it out whichever candidates share the page, so a modified 500,000-member group whose members are never loaded does not take a page of its own. It is counted, as the load would bring it, where the object is not Normal, not joined, or shares its Metaverse Object with another candidate, holds fewer than the plan's threshold of its values, or references a candidate (one counted with it, or counted earlier and not yet handed out). Only up to the threshold of a left-out attribute's values is read. A count is made before the page is known, and an object counted with its members left out can later share a page with an object it references, counted afterwards, where the load brings its members whole; so each planned page is checked before it loads (`GetConnectedSystemObjectValueCountsLoadedWholeOnPageAsync`, one round trip when nothing on the page depends on it), any count that grew is raised, and the page is planned again until a check raises nothing. Counts only rise, so the page only shrinks. An object that enters the modified selection mid-run (a mark set by an import) inside the range already counted is not handed out by the walk, and the closing sweep reaches only objects created since the run began: it keeps its synchronisation-pending mark and the next Delta Synchronisation processes it, as one marked behind the cursor always was.

- **Held-back objects are retried (#2343)**<br /> An object a surviving contributor's undecidable scope held back (#2336) keeps its `SynchronisationPending` mark, set at the page flush where it did not already carry it, so the next Delta Synchronisation retries it; the Full Import of the other system that makes the scope decidable writes nothing of this one, so nothing else would select it.
- **An object left holding a reference to a deleted object is marked (#3205)**<br /> Deleting a Connected System Object clears every other object's link to it (`ReferenceValueId`); the value stays, with the identifier it was imported as. What the object holding that value flows has changed (a group has one member fewer) though no import wrote it: a source that deletes a member can report the member's deletion and not the group, as Microsoft Graph's changes do. The deletion (`ConnectedSystemObjectDeletionSql`) therefore marks each such object `SynchronisationPending` before it clears the links, written whether or not the mark was already set so that `xmin` moves, with the rows locked in Id order first, as the other writers that must write lock theirs. Object Types are paged in dependency order (#2492), so the run that deletes a user goes on to process the groups that referred to it; an object marked behind its type's cursor is processed by the next run. Without the mark nothing selected the group, and the Metaverse kept the member until a Full Synchronisation whenever the member's own Metaverse Object survived its deletion (still joined in another Connected System, or held by a deletion grace period): attribute flow reads a value with no link as flowing nothing, but only for an object it processes.
- **An object whose kept identifier is linked to an object is marked (#3205)**<br /> The other half of the same change. A member deleted in the source and restored under the same identifier (Microsoft Entra ID restores a deleted user with its object id and memberships) is imported as a new Connected System Object, and the group is not reported, or is read as unchanged because it already holds that identifier, so the import saves nothing of the group and resolves only the references of objects it saves. The import's system-wide reference pass (`FixupCrossBatchReferenceIdsAsync`, run once an import's creates are saved) links every outstanding value of the Connected System (an identifier with no link) to the object it names: by Secondary External ID, and, for a value no Secondary External ID matches, by External ID under the rules the import's own lookup follows (the declared target Object Type's External ID, or every Object Type's where none is declared and the reference's own Object Type has no text Secondary External ID; read as the External ID's data type; an identifier objects of more than one Object Type carry is ambiguous and stays unlinked, #1285). It marks each object holding a value it links `SynchronisationPending` in the transaction that writes the link, written whether or not the mark was already set so that `xmin` moves, with the rows locked in Id order first. The next synchronisation, Delta or Full, then processes the group and the member flows again. Without the link the value flowed nothing, and without the mark nothing selected the group.
- **The partners of an ambiguous import match are marked (#3334)**<br /> When two unjoined objects in one Connected System match the same Metaverse Object on the same Object Matching Rule, neither joins (#3327), and each records the Metaverse Object it shared in `SharedMatchMetaverseObjectId`. Before it counts or loads anything, the run marks `SynchronisationPending` on every object that shares a recorded match with one it has selected (`MarkSharedMatchPartnersSynchronisationPendingAsync`, one statement over a partial index). So when the administrator removes the shared value from one object, deletes it or moves it out of scope, the other is processed in the same run and joins, though its own data has not changed. Only the partners of a selected object are drawn in, not every ambiguous object on every run. A later clean processing clears the record.
