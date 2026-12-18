# Synchronisation Rule Deletion Preview

- **Status:** Doing
- **Issue:** [#3282](https://github.com/TetronIO/JIM/issues/3282)

## Goal

Before an administrator deletes a Synchronisation Rule, show what the deletion would do to Metaverse Objects and Connected System Objects, read-only, on all three surfaces (portal, REST API, PowerShell). The deletion can then cite the preview, and its Activity records the citation and whether the preview was out of date, exactly as a Connected System deletion does.

## Design

### Surface and proposal

- New surface `ConfigurationChangePreviewSurface.SynchronisationRuleDeletion = 12`, mapped to `ActivityTargetType.SynchronisationRule` and to the `SyncRuleId` column in `BuildActivity`.
- Proposal `SyncRuleDeletionProposal { bool KeepContributedValues }`. The two options delete the same rule but do different things, so the option is part of what was previewed.
- The proposal is stored in `ConfigurationChangePreview.ProposedConfigurationSnapshot`, so a deletion citing the preview can be checked against the option it actually previewed.

### What the preview reports

Withdrawn queued changes apply to both options, because both delete paths call `WithdrawQueuedExportChangesAsync`.

| Rule direction | Recall (default) | Keep |
|---|---|---|
| Import | Values re-elected to a surviving contributor or cleared; resulting outbound updates, scope exits (hand-over, recall, withdrawal, deprovisioning); Metaverse Objects becoming eligible for deletion; objects the recall would hold back (undecidable survivor scope) | `WouldRetainContributedValues` per Metaverse Object (the values can no longer be recalled once the rule is gone) |
| Export | `ExportRuleValuesRecalled` per Connected System Object, naming the attributes; values kept because another rule still writes them are not recalled; queued changes withdrawn | Queued changes withdrawn |

Validation findings (stage 1):

- **Blocking:** the rule no longer exists. Also Blocking: the rule is already being deleted (a recall is queued or running).
- **Warning:** derived flows depend on the rule's values (`GetDependentDerivedFlowsOfRuleDeletionAsync`).
- **Warning:** an import rule's Recall would hold objects back. The real deletion would then fail with `SyncRuleDeletionIncompleteException` and leave the rule disabled. This is reported as a count once deltas are evaluated.
- **Information:** an export rule's deletion would leave N Connected System Objects managed by no export rule. Deleting an export rule does not hand its objects to another rule; they stay, and later scope exits are decided by other rules' coverage records.

### How the engine stays faithful

A full shared run-and-preview core is impractical, because the real run interleaves persistence with decisions. The preview instead reuses the read-only pattern of the Connected System deletion preview (`OpenIsolatedScope`, `ReadOnlySyncRepositoryGuard`, a rollback-only transaction per page, and clones via `ObsoletionPreviewClone`). It calls the same decision code the run calls:

- **Import, Recall:** generalise `PreviewResidueBatchAsync` (and the pass record it takes) so that it takes a `ContributorRecallScope`. A rule's deletion uses `ContributorRecallScope.ForDeletedSyncRule(id)` and skips `ForgetDeletedSystemAccounts`, which belongs only to a Connected System's deletion. It calls `ContributorReElectionService` (the pre-flight and the re-election), `ClassifyRecall`, `EvaluateOutboundPreviewForMaterialisedMvosAsync(..., recallEvaluatesScopeChange: true)`, `ClassifyOutbound` and `PreviewLastConnectorDisconnectAsync`.
- **Export, Recall:** page the same Connected System Objects `RecallExportRuleValuesAsync` pages (`GetExportRuleCoveredAccountPageAsync`). Compute `stillCovering` the same way: the managing rule plus coverage-record rules among enabled export rules for the same system and type, excluding the departing rule. Call the pure `SyncEngine.PlanExportRuleRecall`, and turn each recall into a delta instead of staging it. Factor the selection of `stillCovering` into one helper used by both the run and the preview, so they cannot drift.
- **Withdrawals:** `PreviewQueuedChangeWithdrawals.Describe` over the queued changes `WithdrawQueuedChangesWithoutAuthorityAsync` would withdraw (`SyncEngine.SelectQueuedChangesOfDepartingRule`).

Workflow agreement tests run the preview and then the real deletion against the same fixture, and assert fact by fact that what the preview said is what the run did. The model for these is `ConnectedSystemDeletionPreviewWorkflowTests`.

### Citing a preview

- `ConfigurationChangePreviewServer.GetLatestSyncRulePreviewAsync(surface, syncRuleId)` and `IsSyncRulePreviewAsync(activityId, surface, syncRuleId, Func<object?, bool>? proposalMatches)` are keyed on `Activity.SyncRuleId`. The deletion check also requires the previewed `KeepContributedValues` to equal the deletion's option.
- `Activity.SyncRuleId` is ON DELETE SET NULL, so the boundary checks the citation before anything deletes the rule.
- `DeleteSyncRuleAsync` / `DeleteSyncRuleInternalAsync` take `Guid? previewActivityId`:
  - **Synchronous path (Keep, or nothing contributed):** `RecordCitedPreviewAsync` runs on the Delete Activity before it is created.
  - **Recall path:** sets `DeleteSyncRuleWorkerTask.PreviewActivityId` (`[NotMapped]`), and `TaskingServer` records it on the recall Activity, as it does for `DeleteConnectedSystemWorkerTask`.
- `SyncRuleDeletionResult` gains `Warnings` / `WithWarning`, and both REST responses gain `Warnings` (additive). Staleness needs nothing new.

### Surfaces

- **REST:**
  - `POST sync-rules/{syncRuleId:int}/deletion/preview`, with body `StartSyncRuleDeletionPreviewRequest { KeepContributedValues, DeltaPersistence }`. Returns 202 `AcceptedAtRoute("GetConfigurationChangePreview")`, or 404.
  - `DELETE sync-rules/{id:int}` gains `[FromQuery] Guid? previewActivityId`. It returns 400 if the cited Activity is not a deletion preview of this rule with this option.
- **PowerShell:**
  - `New-JIMConfigurationChangePreview -SyncRuleId <id> -Deletion [-KeepContributedValues]` (parameter set `SyncRuleDeletion`).
  - `Remove-JIMSyncRule -PreviewActivityId <guid>`, which writes each returned warning with `Write-Warning`.
- **Portal:**
  - The Synchronisation Rule danger zone gains "Preview impact", which starts a preview with the default option (Recall) and shows `ConfigurationChangePreviewPanel` with the stale alert.
  - The delete choice dialog shows the preview state, and the deletion cites it when its option matches.
  - New text names "Connected System Objects", never "accounts".

## Out of scope

- Renaming shipped "account" wording (#3283).
- A predicted-against-actual comparison for this surface (`ConfigurationChangePredictionPolicy`).
