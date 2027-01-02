# Integration Testing Framework

| | |
|---|---|
| **Status** | **Phase 1 Complete** |
| **Phase 1** | Supported (currently shipped capabilities) |
| **Phase 2** | Started: Scenario 016 (JIM SQL Connector matrix) is implemented against Microsoft SQL Server, Oracle Database and PostgreSQL; Multi-Source Aggregation and Performance Baselines remain road-mapped |
| **Related Issue** | [#173](https://github.com/TetronIO/JIM/issues/173) |

---

## Table of Contents

1. [Quick Start](#-quick-start)
2. [Test Lifecycle Quick Reference](#test-lifecycle-quick-reference)
3. [Overview](#overview)
4. [Architecture](#architecture)
5. [Data Scale Templates](#data-scale-templates)
6. [Test Scenarios](#test-scenarios)
7. [Setup & Configuration](#setup--configuration)
8. [Running Tests Locally](#running-tests-locally)
9. [CI/CD Integration](#cicd-integration)
10. [Writing New Scenarios](#writing-new-scenarios)
11. [Performance Diagnostics](#performance-diagnostics)
12. [Prebuilt Samba AD Base Images](#prebuilt-samba-ad-base-images)
13. [Samba AD Snapshot Images](#samba-ad-snapshot-images)
14. [Troubleshooting](#troubleshooting)
15. [Appendix](#appendix)
16. [Current Progress & Known Issues](#current-progress--known-issues)
17. [Workflow Tests vs Integration Tests](#workflow-tests-vs-integration-tests)
18. [Metrics Streaming](#metrics-streaming)
19. [Related Documentation](#related-documentation)

---

## ⚡ Quick Start

**First time running integration tests?** Use the single-command runner:

```powershell
# IMPORTANT: Run these commands inside PowerShell, not bash/zsh!
pwsh

# From the repository root (/workspaces/JIM)
cd /workspaces/JIM

# Run the complete test suite with a single command
./test/integration/Run-IntegrationTests.ps1
```

This single script handles everything:
1. ✅ Builds custom Samba AD image if not present (first run only, ~30 seconds)
2. ✅ Resets the environment (stops containers, removes volumes)
3. ✅ Rebuilds and starts JIM stack + Samba AD
4. ✅ Waits for all services to be ready
5. ✅ Creates an infrastructure API key
6. ✅ Runs the test scenario

**Common Options:**

```powershell
# Run with default settings (Scenario-001, Nano template, all steps)
./test/integration/Run-IntegrationTests.ps1

# Run ALL scenarios sequentially (full regression)
./test/integration/Run-IntegrationTests.ps1 -Scenario All -Template Small

# Run a specific scenario
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-001-HRToIdentityDirectory"   # HR CSV -> AD provisioning
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-002-CrossDomainSync"         # APAC AD -> EMEA AD sync
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-004-DeletionRules"           # Deletion rules testing
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-005-MatchingRules"           # Matching rules testing
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-006-SchedulerService"        # Scheduler service testing
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-007-ClearConnectedSystemObjects" # Clear connector space testing
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-008-CrossDomainEntitlementSync"  # Group sync between domains
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-009-PartitionScopedImports"  # Partition-scoped import Run Profiles
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-010-SyncRuleScoping"          # Synchronisation Rule scoping behaviour (inbound + outbound)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-011-ScopingCriteriaMatrix"    # Scoping criteria evaluation matrix (Default tier)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-011-ScopingCriteriaMatrix" -Quick      # Quick tier (~12 cells)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-011-ScopingCriteriaMatrix" -Exhaustive # Exhaustive tier (~152 cells)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-012-RelativeDateScoping"       # Relative-date inbound scoping (joiner/leaver)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-013-RelativeDateOutboundScoping" # Relative-date outbound scoping (staged provisioning)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-014-AttributePriority"        # Attribute Priority multi-source winner resolution (#91, OpenLDAP only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-016-SqlConnectorMatrix"        # JIM SQL Connector provider x capability matrix (SQL Server + Oracle)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-016-SqlConnectorMatrix" -Provider SqlServer  # one provider only (quicker loop; skips the 13.6GB Oracle image)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-016-SqlConnectorMatrix" -Quick             # representative subset for the regular gate
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-016-SqlConnectorMatrix" -FullMatrix        # full matrix including the 500,000-row scale import
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-015-ScimConnector"             # SCIM 2.0 Client Connector against the containerised test service provider
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-028-ScimKeycloak"               # SCIM 2.0 Client Connector against a real Keycloak's SCIM API
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-033-InitialAdministratorProvisioning" # an unscoped provisioning User export rule provisions the initial administrator the same way whether the rule or the administrator came first (#2615)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-034-ExchangeRecipientProvisioning" -DirectoryType ActiveDirectory -Template Medium # accounts become the Exchange recipients their rule declares, through the lab's Exchange server (#2021)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-017-InitialPasswordProvisioning" # Initial Password provisioning and the park-then-release loop (Samba AD only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-018-WritebackToSource"         # a derived value written back into its source Connected System (#1284)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-019-AuxiliaryClasses"          # LDAP auxiliary object classes (#492, OpenLDAP only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-020-PasswordSynchronisation"   # Password Synchronisation, outbound (#1119)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-021-RunProfileSafeguards"      # Run Profile export and deletion-detection limits (#1618)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-022-OpenLdapPasswordPolicy"    # OpenLDAP password policy discovery (#1702, OpenLDAP only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-024-ActiveDirectoryPasswordPolicy" -DirectoryType ActiveDirectory  # Active Directory password policy and Fine-Grained Password Policy (lab only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-025-ActiveDirectoryDeltaImportIntegrity" -DirectoryType ActiveDirectory  # Delta Import with the Recycle Bin on and off; restore from backup (lab only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-026-DerivedAttributeFlows" -Template Small  # Metaverse-Derived Attribute Flows (#1750, Samba AD or OpenLDAP)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-027-FirstSynchronisation"  # The tested tutorial, run from docs/getting-started/first-synchronisation.md (#1454; File Connector only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-029-ScimRoundTrip"  # JIM provisioning its own SCIM endpoint: SCIM 2.0 Client Connector against the SCIM 2.0 Service Provider (#124; no directory)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-030-ActiveDirectoryFederationTrust" -DirectoryType ActiveDirectory  # Trusting the lab's AD FS server as JIM's identity provider (lab only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-031-ActiveDirectoryFederationSignIn" -DirectoryType ActiveDirectory  # Signing people in to JIM through AD FS, posted as jim-ad-lab-adfs (lab only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-035-EntraIdSignIn" -DirectoryType ActiveDirectory  # Signing people in to JIM through Microsoft Entra ID, posted as jim-sso-entra (lab only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-036-EntraIdTarget" -DirectoryType ActiveDirectory  # Provisioning to Microsoft Entra ID through the Entra ID Connector, posted as jim-entra-connector (needs the test tenant's credentials)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-037-EntraIdSource" -DirectoryType ActiveDirectory  # Importing from Microsoft Entra ID through the Entra ID Connector, posted with 036 as jim-entra-connector (needs the test tenant's credentials)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-038-EntraIdHybrid" -DirectoryType ActiveDirectory  # The Entra ID Connector against objects Entra Cloud Sync copies from the lab's hybrid forest, Source of Authority switched and back, posted as jim-entra-hybrid (lab only, needs the hybrid tenant)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-039-EntraIdScale" -Template Large -DirectoryType OpenLDAP  # The Entra ID Connector at scale against the test tenant (#3053); on request only, and hours at the largest sizes
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-040-EntraIdScaleStandIn" -Template Scale1m80Groups -DirectoryType OpenLDAP  # The Entra ID Connector reading up to a million objects from the stand-in Graph service (#3053); Pre-Release runs it at its first pass's template
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-032-IntraTypeReferences" -DirectoryType OpenLDAP -Template Medium  # Managers and nested groups through the cross-page reference step (#2492, OpenLDAP only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-041-SeveralExportRules" -DirectoryType OpenLDAP  # A base and an add-on export rule covering one account (#2826, OpenLDAP only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-042-BuiltInUserSearches"  # Joining Soon, Leaving Soon, Have Left and Left but Still Enabled, from imported HR data

# Short forms resolve to the full name: the number, Scenario-NNN, or the descriptive part
./test/integration/Run-IntegrationTests.ps1 -Scenario 005                # Scenario-005-MatchingRules
./test/integration/Run-IntegrationTests.ps1 -Scenario Scenario-005        # Scenario-005-MatchingRules
./test/integration/Run-IntegrationTests.ps1 -Scenario MatchingRules    # Scenario-005-MatchingRules

# Run with a specific template size (see Data Scale Templates for the full list)
./test/integration/Run-IntegrationTests.ps1 -Template Nano                    # smallest; fast dev iteration
./test/integration/Run-IntegrationTests.ps1 -Template Medium                  # typical CI/CD size
./test/integration/Run-IntegrationTests.ps1 -Template Scale100k50Groups       # scale/stress
./test/integration/Run-IntegrationTests.ps1 -Template Scale100k5kGroups       # long-tail, OpenLDAP + Scenario 008 only

# Run only a specific test step (steps vary by scenario)
./test/integration/Run-IntegrationTests.ps1 -Step Joiner                          # Scenario 001: Joiner, Mover, Mover-Rename, Mover-Move, Disable, Enable, Leaver, Reconnection, InitialExportOnly
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-002-CrossDomainSync" -Step Provision  # Scenario 002: Provision, ForwardSync, ReverseSync, Conflict
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-007-ClearConnectedSystemObjects" -Step DeleteHistory  # Scenario 007: DeleteHistory, KeepHistory, EdgeCases, StrandedSweep, PauseAndClear
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-008-CrossDomainEntitlementSync" -Step InitialSync  # Scenario 008: InitialSync, ForwardSync, DetectDrift, ReassertState, NewGroup, DeleteGroup, LeaverCohort (OpenLDAP only), ImportRuleChange
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-010-SyncRuleScoping" -Step InboundEnterScope  # Scenario 010: InboundEnterScope/InboundInScopeUpdate/InboundExitDisconnect/InboundExitRemainJoined/OutboundEnterScope/OutboundExitDisconnect/OutboundExitDelete/CrossSystemCascade/CriteriaOperators/ExpressionCriterion/ConfigurationTests/ExportCoverage (ExportCoverage: OpenLDAP only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-011-ScopingCriteriaMatrix" -OperatorFilter NotEquals  # Scenario 011: filter to cells using a single operator
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-014-AttributePriority" -Step BaselineResolution  # Scenario 014: BaselineResolution, RecallReElection, IdenticalValueHandOver, WithdrawalReElection, NoContributorCleared, AssertedNullOverridesSurvivor, NotJoinedNoOpinion, MidLifeJoinBlanksClear, MvaNullIsValueAssertsEmptySet, DisabledRuleNoOpinion, PriorityReorderPropagation, OutOfScopeNoOpinion (OpenLDAP only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-022-OpenLdapPasswordPolicy" -Step Discovery  # Scenario 022 (cumulative): Discovery, Provision, Override (OpenLDAP only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-024-ActiveDirectoryPasswordPolicy" -DirectoryType ActiveDirectory -Step Discovery  # Scenario 024 (cumulative): Policy, Discovery, Provision, Override, EnableWhileOwed (lab only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-025-ActiveDirectoryDeltaImportIntegrity" -DirectoryType ActiveDirectory -Step RestoreFromBackup  # Scenario 025 (independent steps): RecycleBin, RestoreFromBackup (lab only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-023-UniqueValueGeneration" -Step Brownfield  # Scenario 023 (cumulative): Joiners, Gates, Stability, Sequence, Random, ExportMode, Brownfield, StartAgain, Failure, SurfaceParity, NeverReuse, ProbeBrownfield, ProbeRestrictedBind, ProbeUnreachable, CollisionRemediated, CollisionDerivedUpn, CollisionNeedsDecision, CollisionRemediationOff
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-026-DerivedAttributeFlows" -Step WrongOrder  # Scenario 026 (cumulative): Ordering, Stability, CrossSystem, WrongOrder, MissingInput, Cycle, SurfaceParity
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-029-ScimRoundTrip" -Step Conflict  # Scenario 029 (in order with All): Provision, Inbound, Update, Clear, IdentityProvider, Conflict, Deprovision, Restore, Summary

# Combine scenario, template, and step
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-002-CrossDomainSync" -Template Small -Step All

# Skip reset for faster re-runs (keeps existing environment)
./test/integration/Run-IntegrationTests.ps1 -SkipReset

# Skip rebuild (use existing Docker images)
./test/integration/Run-IntegrationTests.ps1 -SkipReset -SkipBuild

# Run with export performance tuning (Scenarios 001, 002, 006, 008 only)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-008-CrossDomainEntitlementSync" -ExportConcurrency 4 -MaxExportParallelism 2

# Set log level (overrides .env value for this run, restores afterwards)
./test/integration/Run-IntegrationTests.ps1 -LogLevel Warning

# Disable change tracking (reduces database writes for large tests)
./test/integration/Run-IntegrationTests.ps1 -DisableChangeTracking

# Large-scale test with reduced logging and no change tracking
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-001-HRToIdentityDirectory" -Template Large -LogLevel Warning -DisableChangeTracking

# Full pre-release regression suite (all scenarios, every directory type: Samba AD at Medium, OpenLDAP and 389 Directory Server at Large)
./test/integration/Run-IntegrationTests.ps1 -PreRelease

# The same regression with the three directory passes side by side, one isolated stack each
./test/integration/Run-IntegrationTests.ps1 -PreRelease -Parallel
```

**Scenario names:** `-Scenario` takes the full name (`Scenario-005-MatchingRules`) or a short form that resolves to it: the number (`5` or `005`), `Scenario-NNN` (`Scenario-005`) or the descriptive part (`MatchingRules`), case-insensitively. Numbers match exactly, never as a prefix, so `1` is Scenario 001 and not Scenario 010. An unknown name fails immediately, before any container starts, and lists the valid names (`utils/Resolve-IntegrationScenarioName.ps1`). The runner's scenario-specific branches (snapshot selection, directory-type restrictions, template relevance) compare the resolved scenario number rather than matching the name with wildcards, which used to make the unpadded names' `*Scenario1*` match Scenarios 010-019 as well (#1762).

**Strict-mode hardening:** the runner uses `Set-StrictMode -Version Latest`, so local debugging must treat uninitialised variables and missing properties as errors. This matches CI behaviour and prevents drift between the two environments.

**-PreRelease preset**: shorthand for the full pre-release regression (`-Scenario All -DirectoryType All -TemplateSambaAD Medium -TemplateOpenLDAP Large -TemplateDirectoryServer389 Large`): every implemented scenario against every directory type, with Samba AD at the Medium template and OpenLDAP and 389 Directory Server at the Large template. Use this as the recommended pre-release gate, the final sign-off before cutting a release.

**-Parallel (directory lanes, #636)**: runs the directory passes of a `-DirectoryType All` run (including `-PreRelease`) side by side instead of one after another, so the run takes about as long as its slowest pass. Each pass runs in its own **lane**: its own runner process and its own complete copy of the stack (JIM, PostgreSQL, Keycloak and that directory's containers). The design is in [`PRD_PARALLEL_INTEGRATION_TESTS.md`](prd/done/PRD_PARALLEL_INTEGRATION_TESTS.md).

- **What a lane owns.** `utils/IntegrationLane.ps1` resolves every name, port and Compose argument from one environment variable, `JIM_INTEGRATION_LANE`, which the parent sets on each lane process. Outside a lane (any serial run) everything resolves to the names the harness has always used, so serial runs are unchanged.

  | Lane | JIM (web and API) | PostgreSQL | Container and volume names | Compose projects |
  |------|-------------------|------------|----------------------------|------------------|
  | Samba AD | `localhost:5200` | 5432 | unchanged (`jim.web`, `jim-db-volume`, ...) | `jim`, `jim-integration` |
  | OpenLDAP | `localhost:5300` | 5433 | suffixed `-openldap` (`jim.web-openldap`, ...) | `jim-openldap`, `jim-integration-openldap` |
  | 389 Directory Server | `localhost:5400` | 5434 | suffixed `-dirsrv` | `jim-dirsrv`, `jim-integration-dirsrv` |

  The suffixed lanes apply two Compose override files, `docker/jim-lane.override.yml` and `docker/integration-lane.override.yml`, which rename every container, volume and the network. **Every** volume in the integration Compose file is renamed, not only the lane's own: `docker compose down -v` removes the explicitly named volumes a file declares whichever project created them, so a lane resetting against the base names would delete another lane's directory data. The directory containers themselves (`samba-ad-*`, `openldap-primary`, `dirsrv-primary`) keep their names, because each belongs to one directory type and so to one lane; a lane starts its directory by service name so that the profile-less `samba-ad-primary` is never created twice.
- **Only the Samba AD lane can be signed in to from a browser.** The suffixed lanes publish no Keycloak port: two stacks behind one browser-facing sign-in address is what produces `invalid_grant: Code not valid`. Scenarios authenticate with the infrastructure API key, so they are unaffected. Each lane still runs its own Keycloak, because JIM.Web fetches the OIDC discovery document at startup and will not start without one.
- **Nothing shared is written by two lanes.** A lane never edits `.env` (its API key is set in its process environment, which Compose prefers when interpolating `JIM_INFRASTRUCTURE_API_KEY`), writes its generated CSVs to `test/test-data/lanes/<DirectoryType>/` (the CSV cache lives there too), uses lane-suffixed scratch files under the temp directory, and resets, sweeps monitors and records `docker stats` for its own stack only. Result and log files carry the directory type (`full-regression-OpenLDAP-<timestamp>.json`, `Scenario-001-...-Large-OpenLDAP-<timestamp>.log`).
- **Prepare once, clean up once.** The parent reaps stale monitors, applies `-LogLevel` to `.env` and builds the JIM images before any lane starts (lanes run with `-SkipBuild`), and prunes images only after every lane has finished. The directory-agnostic scenarios run in the first lane only, as in a serial run; that is the Samba AD lane, whose unsuffixed network Scenario 016's shared database containers join.
- **Reading a run.** The console shows one line per lane event (`[OpenLDAP] Scenario-008-CrossDomainEntitlementSync passed (7m 32s)`); each lane's full output is in `results/logs/lane-<DirectoryType>-<timestamp>.log`. A failing lane does not stop the others; the parent prints its last 50 log lines when it finishes. The combined summary is written to `results/parallel-lanes-<timestamp>.json`.
- **Afterwards.** When every lane passes, the parent removes all three stacks. A failed lane is left running for diagnosis (its JIM, database and logs are the evidence) and the parent prints the command to remove it; the next run, serial or parallel, removes it anyway, and so does `jim-reset`. Ctrl+C stops every lane process and removes every lane's stack. Scenario 016's database containers are never touched.
- **Not for performance data.** Lanes compete for one host, so their timings are not nominal. Lanes never stream to or submit results to JIM-Bench (the parent says so when `JIM_BENCH_*` is configured), and a serial run's local performance baseline lookup skips lane result files (which carry the directory type in their names). Use serial runs for performance measurement.
- **Refused with** `-SetupOnly` and `-SkipReset`, and without `-DirectoryType All`. The parent warns when the host has less than about 20 GB of available memory or fewer than 12 cores (one lane at Large peaks at about 5 GB and 4 cores).

**Available Scenarios (`-Scenario` parameter):**

In **Containers Used**, `samba-* / openldap-primary` means the scenario runs against Samba AD or OpenLDAP depending on `-DirectoryType`; `file (...)` means no directory container (CSV / metaverse only). The directory-selectable scenarios also run against 389 Directory Server (`dirsrv-primary`) with `-DirectoryType DirectoryServer389` (see the directory type table below). Scenarios 014, 019, 022 and 032 are OpenLDAP only; Scenario 017 runs on Samba AD and the Active Directory lab only; Scenarios 023 and 026 support OpenLDAP and Samba AD only (they are skipped on the 389 Directory Server pass of a `-DirectoryType All` run); Scenarios 003, 024, 025, 030, 031 and 034 run on the Active Directory lab only (`-DirectoryType ActiveDirectory`, real Windows Server domain controllers, an AD FS server and Exchange servers on Hyper-V: see `test/integration/ad-lab/README.md`), which no container and no `-DirectoryType All` or `-PreRelease` run includes. Scenario 016 uses no directory container at all: it runs against the `phase2` database containers, which the runner starts on demand. Scenarios 011, 015, 016, 027, 028, 029, 033 and 040 are directory-agnostic (they accept `-DirectoryConfig` but never use it), so a `-DirectoryType All` run executes them once, in the first directory pass, rather than once per directory type with identical results each time; Scenario 040 is also kept off the Active Directory lab, because its stand-in takes over Microsoft Graph's names on the test network; the per-scenario rules live in `utils/Get-ScenarioDirectoryTypes.ps1`.

| Scenario | Description | Containers Used |
|----------|-------------|-----------------|
| `Scenario-001-HRToIdentityDirectory` | HR + Training CSV -> AD provisioning (Joiner/Mover/Leaver); Initial Export Only attribute flows (#223) | samba-ad-primary / openldap-primary |
| `Scenario-002-CrossDomainSync` | APAC -> EMEA directory sync | samba-ad-source, samba-ad-target / openldap-primary |
| `Scenario-003-GALSYNC` | GAL synchronisation between PANOPLY and RESURGAM ([#2021](https://github.com/TetronIO/JIM/issues/2021)): each forest's mailboxes, and PANOPLY's mail-enabled group, become mail contacts in the other forest's OU=GALSync with the source address and an X500: proxy of its Legacy Exchange DN; none is projected back while each forest's own contact is; a further cycle exports nothing; a rename reaches the contact; a leaver's contact is deleted. Active Directory lab only; `-Template` is ignored (Nano) | Active Directory lab only (dc-primary, dc-source, exchange-primary, exchange-source) |
| `Scenario-004-DeletionRules` | Deletion rules and grace period testing | samba-ad-primary / openldap-primary |
| `Scenario-005-MatchingRules` | Object Matching Rules testing | samba-ad-primary / openldap-primary |
| `Scenario-006-SchedulerService` | Scheduler service end-to-end testing | samba-ad-primary / openldap-primary |
| `Scenario-007-ClearConnectedSystemObjects` | Clear connector space testing | samba-ad-primary / openldap-primary |
| `Scenario-008-CrossDomainEntitlementSync` | Group sync between APAC and EMEA domains | samba-ad-source, samba-ad-target / openldap-primary |
| `Scenario-009-PartitionScopedImports` | Partition-scoped import Run Profiles | samba-ad-primary / openldap-primary |
| `Scenario-010-SyncRuleScoping` | Synchronisation Rule scoping behaviour: inbound enter/in-scope-update/exit (Disconnect, RemainJoined); outbound enter/exit (Disconnect, Delete); cross-system inline cascade; criteria persistence | file (HR CSV), samba-ad-primary / openldap-primary |
| `Scenario-011-ScopingCriteriaMatrix` | Scoping criteria evaluation matrix: full operator x value-type x group-structure coverage via batched per-cell CSO and MV types. Three tiers: Quick (~12 cells), Default (~41 cells), Exhaustive (~152 cells). Round-trip persistence and API negative-cell probes run first. | file (bespoke deterministic seed) |
| `Scenario-012-RelativeDateScoping` | Relative-date inbound scoping: date-driven joiner provisioning and leaver deprovisioning, plus per-run re-evaluation against the live clock | file (HR CSV, metaverse-only) |
| `Scenario-013-RelativeDateOutboundScoping` | Relative-date outbound scoping: downstream provisioning held until a joiner's start date arrives, released via the Temporal Scope Reconciler's outbound lane | file (HR CSV source, CSV export target) |
| `Scenario-014-AttributePriority` | Attribute Priority multi-source winner resolution (#91): two import Synchronisation Rules contribute the same Metaverse attributes (Description, Job Title, Manager reference, multi-valued Other Telephones) at different priorities; validates winner-takes-all for scalars, multi-valued handling, recall/re-election, and null/withdrawal/priority-reorder behaviour. OpenLDAP only (two-suffix topology: dc=yellowstone Primary + dc=glitterband Secondary in one container) | openldap-primary (two suffixes) |
| `Scenario-015-ScimConnector` | SCIM 2.0 Client Connector end to end against the containerised test service provider over HTTPS, with the provider's certificate trusted rather than validation skipped (#545); its last step makes the running provider refuse `/Bulk` and throttle, through a behaviour file copied into the container, and asserts the export's Activity reports both (#1468) | file (HR CSV source), scim-provider |
| `Scenario-028-ScimKeycloak` | SCIM 2.0 Client Connector against Keycloak's built-in SCIM API: group create then members, a membership change past Keycloak's 100-operation PATCH cap, Delta Import read in full, disable and delete, and an admin-protected account refused (#2349, #2094) | file (HR CSV source), keycloak-scim |
| `Scenario-033-InitialAdministratorProvisioning` | The initial administrator (an internal Metaverse Object created at the first portal sign-in, driven here through the bundled Keycloak with no browser) is provisioned the same way whether the unscoped provisioning User export rule or the administrator came first (#2615). Two orders, each after a factory reset that includes administrators: a Delta Synchronisation of a File Connector system that holds no people must stage one Pending Export Create for the administrator (queued by its Export Review item), and the export must write the same row in both. `-Template` is ignored; needs the stack's Keycloak on `localhost:8180` | file (HR CSV source with no rows, CSV export target), the stack's own Keycloak |
| `Scenario-034-ExchangeRecipientProvisioning` | Exchange recipient provisioning end to end ([#2021](https://github.com/TetronIO/JIM/issues/2021)), against the lab's Exchange SE server: an export Synchronisation Rule declares each account's recipient state through the connector-defined Exchange attributes, and the export, the Exchange queue and delivery lane, and the confirming import make it so. A mailbox placed by Exchange and one in a named database, shared, room and equipment mailboxes on disabled accounts, and a mail user; a further cycle stages nothing; a change naming a missing database parks, is retried from PowerShell and is replaced when corrected; alias and external address changes; with IIS stopped on the Exchange server a joiner's change retries and is delivered once it is back, with no export; a leaver's account is deleted with no Exchange step; a change of type is reported as not made. Active Directory lab only; Medium is the sign-off template | Active Directory lab only (dc-primary, exchange-primary) |
| `Scenario-016-SqlConnectorMatrix` | JIM SQL Connector provider x capability matrix: the connector's capability rows driven against Microsoft SQL Server, Oracle Database and PostgreSQL. Accepts `-Provider SqlServer\|Oracle\|Postgres\|Both\|All` (default `Both`), `-Quick` for the representative subset, and `-FullMatrix` for the full matrix including the 500,000-row scale import (#170) | sqlserver-hris-a, oracle-hris-b |
| `Scenario-017-InitialPasswordProvisioning` | Initial Password provisioning end to end: an account is provisioned, then the scenario signs in as the account holder with the password JIM set, proves the directory is forcing a change, changes it as the account holder, and signs in again. Also proves the park-then-release loop: a static Initial Password the target genuinely refuses parks every provisioned account, and correcting the Synchronisation Rule releases them to the Password Delivery Service within seconds, and a password an administrator sets on a parked account is delivered as its first password, enabling it as the rule asks. Samba AD only; `-Template` is ignored | samba-ad-primary |
| `Scenario-018-WritebackToSource` | Whether a value JIM derives is written back into the Connected System it came from ([#1284](https://github.com/TetronIO/JIM/issues/1284)). Two JIM File Connector systems carry identically shaped outbound rules over the same Metaverse Objects, evaluated in one run, differing only in whether the target is the run's source. `-Template` is ignored | file (no directory container) |
| `Scenario-019-AuxiliaryClasses` | LDAP auxiliary object class support end to end ([#492](https://github.com/TetronIO/JIM/issues/492)) against the JIM-owned `jimBadgeHolder` auxiliary class: merging the class onto `jimPerson`, importing an entry carrying both classes as exactly one Connected System Object, adding the class on export in the same modify that writes its attributes, refusing an export that cannot satisfy the class's MUST attribute before it is sent, provisioning with a Structural Carrier Class, and auxiliary class discovery. Steps are cumulative (`Merge`, `Import`, `DeltaConvergence`, `MustEnforcement`, `CarrierProvisioning`, `Discovery`). OpenLDAP only; `-Template` is ignored | openldap-primary (two suffixes) |
| `Scenario-020-PasswordSynchronisation` | Password Synchronisation end to end ([#1119](https://github.com/TetronIO/JIM/issues/1119)): proves the OUTBOUND half only (inbound capture is [#1625](https://github.com/TetronIO/JIM/issues/1625)). Password changes are recorded against identities while the directory is switched off, held rather than discarded, then delivered the moment it is switched on, and the scenario signs in to the directory with each one. Also proves coalescing keeps the newest of three, and that no password value reaches a log. Samba AD or OpenLDAP, including the parked-change retry test, which both directories now genuinely refuse a too-short password for (Samba AD's domain minimum, OpenLDAP's ppolicy overlay). `-Template` is ignored | samba-ad-primary / openldap-primary |
| `Scenario-021-RunProfileSafeguards` | The five per-Run-Profile safeguards ([#1618](https://github.com/TetronIO/JIM/issues/1618)): the export limits (Max creates, Max updates, Max deletes), one change type at a time, the Full Import deletion-detection limits (as a count and as a share of the Connector Space), and the same limits on a Delta Import of the directory ([#2089](https://github.com/TetronIO/JIM/issues/2089)): deletes the directory reports are withheld, and the watermark kept, until the limit allows them. A run that would exceed a limit makes none of that kind of change, and its warning names the limit. Reuses the Scenario 001 fixture (HR CSV source, directory target). Steps: `ExportLimit`, `ImportLimit`, `DeltaImportLimit` | samba-ad-primary / openldap-primary / dirsrv-primary |
| `Scenario-022-OpenLdapPasswordPolicy` | OpenLDAP password policy discovery end to end ([#1702](https://github.com/TetronIO/JIM/issues/1702)): a `ppolicy` overlay with a default policy (minimum length 12, history 5, maximum age 90 days, `pwdCheckQuality` 2) is proven to enforce by a refused 5-character change, JIM reads it as published, provisions accounts as a non-root account with generated Initial Passwords and parks none, and notices a `pwdPolicySubentry`. OpenLDAP only; `-Template` is ignored | openldap-primary (Yellowstone suffix) |
| `Scenario-023-UniqueValueGeneration` | Unique Value Generation ([#242](https://github.com/TetronIO/JIM/issues/242)): the HR feed carries no IT-owned columns and JIM generates the Account Name, with a sequence, a random token and an export-mode value; gates, stability, brownfield joins through Attribute Priority, probing and Collision Remediation | samba-ad-primary / openldap-primary |
| `Scenario-024-ActiveDirectoryPasswordPolicy` | Active Directory password policy discovery end to end (PRD functional requirement 17), Scenario 022's counterpart for a real domain controller: the domain policy is set to complexity on, minimum length 12 and history 24, proven to enforce by a refused 5-character change by an ordinary account holder, and a Fine-Grained Password Policy (minimum length 16) is proven to be in force on one account. JIM reads the domain policy as it stands, reports the Fine-Grained Password Policy as CouldNotDetermine to svc-jim (which cannot see the Password Settings Container) and as Present to a Connected System bound as the domain administrator, provisions accounts with generated Initial Passwords and parks none, and parks an account whose static Initial Password only a domain controller can refuse (it contains part of the account's display name), with the directory's own 0000052D words, then releases it when the rule is corrected. Active Directory lab only; `-Template` is ignored (one Micro export) | dc-primary (PANOPLY.LOCAL) |
| `Scenario-025-ActiveDirectoryDeltaImportIntegrity` | Delta Import against a real domain controller (PRD functional requirements 18 and 19). `RecycleBin`: a user created out of band is one add, its deletion is reported exactly once and marks its Connected System Object Obsolete, and the Delta Import after that reports nothing, with the Active Directory Recycle Bin on (dc-primary) and off (dc-source). `RestoreFromBackup`: dc-primary is reverted to its `baseline` checkpoint mid-scenario, which renews its invocationId as a restore from backup does, and the next Delta Import fails fast naming the previous and current invocationId and the Full Import remedy and importing nothing; a Full Import then succeeds and a Delta Import after it is clean. Active Directory lab only; `-Template` is ignored | dc-primary, dc-source |
| `Scenario-026-DerivedAttributeFlows` | Metaverse-Derived Attribute Flows ([#1750](https://github.com/TetronIO/JIM/issues/1750)): import Attribute Flows reading `mv["..."]`, evaluated in dependency order. Account Name is generated, Email is derived from it and User Principal Name from Email, so all three carry the same suffix; a derived flow on the HR rule reads an attribute the Training system contributes and is re-evaluated by HR's next Delta Synchronisation whichever order the two run in (the derived-input mark); stability, Missing Input Behaviour, cycle refusal and surface parity. Samba AD or OpenLDAP; Small is the sign-off template | samba-ad-primary / openldap-primary |
| `Scenario-027-FirstSynchronisation` | Your First Synchronisation ([#1454](https://github.com/TetronIO/JIM/issues/1454)): the public tutorial, executed from its docs page. Reads each PowerShell tab's code and each checkpoint marker from `docs/getting-started/first-synchronisation.md`, runs the code in page order and asserts the checkpoints: 25 people imported, projected and exported to a staff directory file. Directory-agnostic; `-Template` ignored | file (CSV / Metaverse only) |
| `Scenario-029-ScimRoundTrip` | JIM provisioning its own SCIM 2.0 endpoint ([#124](https://github.com/TetronIO/JIM/issues/124)), the SCIM 2.0 Service Provider's acceptance test: the SCIM 2.0 Client Connector provisions to `jim.web` over HTTPS on a real socket with a scoped key, a Schedule imports what arrives through the SCIM 2.0 Service Provider Connector, and requests are also sent as identity providers send them (lenient forms, a refused pushed password, a 409 uniqueness clash, a 412 concurrency conflict), through deprovision, a Connector Space rebuilt from the store, and the per-key summary Activity | file (HR CSV source), jim.web over HTTPS (no directory) |
| `Scenario-030-ActiveDirectoryFederationTrust` | AD FS identity provider trust ([#2355](https://github.com/TetronIO/JIM/issues/2355), [#2363](https://github.com/TetronIO/JIM/issues/2363)): JIM starts unable to trust the lab AD FS server's self-signed certificate, reports it Untrusted naming the certificate it presents, then `Add-JIMCertificate -FromIdentityProvider` trusts it for sign-in, and trusting it again changes nothing | Active Directory lab only (dc-primary, adfs-primary) |
| `Scenario-031-ActiveDirectoryFederationSignIn` | AD FS sign-in end to end ([#2441](https://github.com/TetronIO/JIM/issues/2441)), with JIM registered by `Register-JIMIdentityProvider` and matched on Object GUID: portal sign-in, the initial administrator, a bearer token on `/api`, `Connect-JIM` by PKCE, one Metaverse Object across both, a renamed employee, an employee with no JIM role refused every Administrator API, and the API reference's Try It. Posted as its own commit status, `jim-ad-lab-adfs` | Active Directory lab only (dc-primary, adfs-primary) |
| `Scenario-035-EntraIdSignIn` | Microsoft Entra ID sign-in end to end ([#2367](https://github.com/TetronIO/JIM/issues/2367)), against the JIM test tenant, with JIM registered by `Register-JIMIdentityProvider -Provider EntraId` and matched on `oid`: portal sign-in, the initial administrator, `Connect-JIM` by PKCE with its version 2 access token on `/api`, one Metaverse Object across both, a person with no JIM identity refused every Administrator API, the API reference's Try It, and the registration found right on a second run. Posted as its own commit status, `jim-sso-entra` | Active Directory lab only (the tenant's credentials are the lab runner's) |
| `Scenario-036-EntraIdTarget` | The Microsoft Entra ID Connector with Entra ID as a target ([#361](https://github.com/TetronIO/JIM/issues/361)), against the JIM test tenant: provision 24 users and four groups (one over Graph's 20 members on a create, one nested), deliver each Initial Password, update attributes, a user principal name and a manager, change a membership, disable then delete a leaver, synchronise again with nothing to export, and leave the tenant's own accounts untouched, each result read back through Graph by the harness. Posted as its own commit status, `jim-entra-connector` | Any directory type (it uses none), given the tenant's credentials: the lab runner's, or `JIM_SSO_ENTRA_GRAPH_TOKEN` |
| `Scenario-037-EntraIdSource` | The Microsoft Entra ID Connector with Entra ID as a source ([#361](https://github.com/TetronIO/JIM/issues/361)): the harness seeds members, a guest, nested, mixed-scope and hidden-membership groups in the JIM test tenant, and JIM's Full and Delta Imports project them, follow a change, a membership change, two deletions and a deleted user restored, a deleted member kept in the Metaverse by a grace period and restored, and read nothing when nothing changed. Posted with Scenario 036 as `jim-entra-connector` | Any directory type (it uses none), given the tenant's credentials, as Scenario 036 |
| `Scenario-038-EntraIdHybrid` | The Microsoft Entra ID Connector against objects synchronised from Active Directory ([#3029](https://github.com/TetronIO/JIM/issues/3029)): the harness creates users and groups in the lab's hybrid forest, Entra Cloud Sync copies them into the hybrid test tenant, and JIM reads each as `onPremisesDirectory`, reports an export to one as refused, and follows a user and a group whose Source of Authority is switched to Entra ID (`cloud`) and back. Posted as its own commit status, `jim-entra-hybrid` | Active Directory lab only: `dc-hybrid` and the hybrid tenant |
| `Scenario-039-EntraIdScale` | The Microsoft Entra ID Connector at scale ([#3053](https://github.com/TetronIO/JIM/issues/3053)), against the JIM test tenant at the run's template: provision, changes confirmed by Delta Import, leavers deleted, a Full Import of everything, each timed; on request only, never in `All` |
| `Scenario-040-EntraIdScaleStandIn` | The Microsoft Entra ID Connector reading a tenant of up to a million objects ([#3053](https://github.com/TetronIO/JIM/issues/3053)), from the stand-in Graph service: Full Import, Delta Import of changes and deletions, an idle Delta Import and a Full Import of everything, each timed, then a Delta Import the stand-in throttles, whose Activity must report it (#1468). In `All` on the container directory types, so Pre-Release runs it once at its first pass's template; never on the Active Directory lab, because its stand-in takes over Microsoft Graph's names |
| `Scenario-032-IntraTypeReferences` | The Full Synchronisation's cross-page reference step end to end ([#2492](https://github.com/TetronIO/JIM/issues/2492)): users with managers and groups nesting groups, references within one Object Type that no type order can resolve in the page loop, exported to an empty target and asserted manager by manager and member by member; also the step's measurement scenario (duration and reference-value count) | openldap-primary |
| `Scenario-041-SeveralExportRules` | Several export Synchronisation Rules covering one account ([#2826](https://github.com/TetronIO/JIM/issues/2826)): a base rule that provisions and an add-on rule that does not, each writing its own attributes; one Create carrying both, a full send when the add-on starts covering an account, an attribute both write exported by neither and reported, drift corrected only by the rule that writes the attribute and enforces state, and a hand-over and a provision afresh between two provisioning rules ([#3250](https://github.com/TetronIO/JIM/issues/3250)) | openldap-primary |
| `Scenario-042-BuiltInUserSearches` | The built-in joiner and leaver Predefined Searches (Joining Soon, Leaving Soon, Have Left, Left but Still Enabled) return exactly the right Users from imported HR data, and sort by date; a changed User alone takes a last updated date, which an unchanged run leaves as it was | file (HR CSV source) |

**Available Templates (`-Template` parameter):**

See [Data Scale Templates](#data-scale-templates) for the full list: sizes, group counts, use case and minimum host RAM.

> **Memory requirements for large templates:** The Scale100k50Groups and above templates require significantly more memory than smaller templates. The worker loads all imported objects into memory during processing; a 100K object import produces a worker peak working set of approximately 2.3 GB, plus 1–2 GB for the database during bulk inserts. **A 16 GB machine is not sufficient for Scale100k50Groups**; the worker will be OOM-killed during the save phase even without IDE overhead. In a GitHub Codespace (16 GB total), the problem is worse because the IDE and dev tools consume additional memory. Run Scale100k50Groups tests on a machine with at least 20–24 GB total RAM. See the [Deployment Guide - Memory Scaling](../docs/administration/deployment.md#memory-scaling-by-identity-object-count) for detailed requirements.

**Available Directory Types (`-DirectoryType` parameter):**

| Directory Type | Description | Backend |
|----------------|-------------|---------|
| `SambaAD` (default) | Samba Active Directory | LDAPS on port 636, `objectGUID`, AD schema discovery |
| `OpenLDAP` | OpenLDAP with multi-suffix partitions | LDAP on port 1389, `entryUUID`, RFC 4512 schema, accesslog delta import |
| `DirectoryServer389` | 389 Directory Server with the same two suffixes | LDAPS on port 3636 (JIM's Connected Systems; the harness's own `ldapsearch` checks use LDAP on 3389 inside the container), `entryUUID`, RFC 4512 schema, Retro Changelog delta import; every OpenLDAP scenario except 14, 19, 22 and 32 (OpenLDAP only), 17 (Samba AD only), 23 and 26 (OpenLDAP and Samba AD only) and 3, 24, 25, 30, 31 and 34 (Active Directory lab only) |
| `ActiveDirectory` | Real Windows Server domain controllers (the lab) | Hyper-V virtual machines reverted to a checkpoint over SSH, LDAPS on port 636, the LDAP client tools run in the `jim-ldap-toolbox` container; configured by the `JIM_AD_LAB_*` environment variables. Needs the lab host, so it is asked for by name and never included in `All` or `-PreRelease`. Scenarios 24 and 25 run on it only. See `test/integration/ad-lab/README.md` |
| `All` | Every container directory type (full regression) | Runs all scenarios against SambaAD first, then OpenLDAP, then DirectoryServer389; never ActiveDirectory |

```powershell
# Run against OpenLDAP
./test/integration/Run-IntegrationTests.ps1 -Scenario All -Template Small -DirectoryType OpenLDAP

# Run against 389 Directory Server
./test/integration/Run-IntegrationTests.ps1 -Scenario All -Template Small -DirectoryType DirectoryServer389

# Run against every directory type (full cross-directory regression)
./test/integration/Run-IntegrationTests.ps1 -Scenario All -Template Small -DirectoryType All

# Run against every directory type with different template sizes
# (useful when Samba AD population is too slow for large templates)
./test/integration/Run-IntegrationTests.ps1 -Scenario All -DirectoryType All -TemplateSambaAD Medium -TemplateOpenLDAP Scale100k50Groups -TemplateDirectoryServer389 Large

# Run a specific scenario against every directory type
./test/integration/Run-IntegrationTests.ps1 -Scenario Scenario-001-HRToIdentityDirectory -DirectoryType All
```

> **Note:** OpenLDAP and 389 Directory Server each use a single container (`openldap-primary`, `dirsrv-primary`) with two naming contexts (suffixes) for multi-partition scenarios, while Samba AD uses separate containers (`samba-ad-source`, `samba-ad-target`). The test framework abstracts these differences via `Get-DirectoryConfig`; scenarios ask `Test-IsRfcDirectory` rather than inferring the directory from an object class, since 389 Directory Server uses `inetOrgPerson` too.

**Alternative: Manual step-by-step (for debugging or more control)**

```powershell
# 1. Start complete test environment (JIM stack + Samba AD + readiness check)
./test/integration/Start-IntegrationTestEnvironment.ps1

# 2. Create Infrastructure API Key
./test/integration/Setup-InfrastructureApiKey.ps1

# 3. Run Scenario 001
./test/integration/scenarios/Invoke-Scenario-001-HRToIdentityDirectory.ps1 -Template Nano -ApiKey (Get-Content test/integration/.api-key)
```

**Helper Scripts:**
- `Run-IntegrationTests.ps1` - **Single-command test runner (recommended!)**
- `Start-IntegrationTestEnvironment.ps1` - Starts JIM + Samba AD (used by runner)
- `Wait-SambaReady.ps1` - Checks if Samba AD is ready
- `Setup-InfrastructureApiKey.ps1` - Creates API key for testing

---

## Test Lifecycle Quick Reference

Integration tests require a complete environment reset between runs to ensure repeatable, idempotent results. This includes resetting **both** external systems (Samba AD, OpenLDAP, 389 Directory Server, databases) **and** JIM itself (metaverse, configuration).

> **Directory reset between scenarios (full-regression runs):** an `-Scenario All` sweep re-invokes `Run-IntegrationTests.ps1` once per scenario with `-SkipBuild` and never `-SkipReset`, so every scenario runs Step 1 in full: the integration compose project comes down with `-v`, the directory containers are force-removed by name, and every `jim-integration*` volume is removed. Both directory servers, OpenLDAP included, are therefore recreated from their base (or per-scenario snapshot) image at the start of every scenario; no directory data survives between scenarios. The sweep does nothing of its own between scenarios. It once restarted the JIM stack there, which the next scenario's Step 1 took straight down again (#3396), and once also purged OpenLDAP's `ou=People` and `ou=Groups` subtrees with `ldapdelete -r`, which was removed as redundant and O(entries) (~15 minutes at `Scale100k50Groups`); see #961. Fixed-size scenarios should still assert their expected object count (see `Assert-ImportedObjectCount`) so any future isolation gap fails loudly rather than silently synchronising stale data. If a scenario ever does inherit an earlier scenario's directory objects, suspect a leaked snapshot image environment variable (`SAMBA_IMAGE_*` / `OPENLDAP_IMAGE_PRIMARY`), not a missing purge.

Both locally and in CI, every run follows the same six-stage lifecycle. `Run-IntegrationTests.ps1` (see [Quick Start](#-quick-start)) automates all six stages; you do not drive them by hand.

```mermaid
flowchart TD
    A["<b>1. STAND UP</b><br/>JIM stack + directory/database containers"]
    B["<b>2. POPULATE</b><br/>Generate CSV + populate Samba AD / OpenLDAP for the chosen template"]
    C["<b>3. CONFIGURE JIM</b><br/>Create Connected Systems, Synchronisation Rules, Run Profiles via the PowerShell module"]
    D["<b>4. EXECUTE</b><br/>Run the scenario's steps with waits between each import/sync/export cycle"]
    E["<b>5. VALIDATE</b><br/>Assert expected objects, attributes and outcomes"]
    F["<b>6. RESET / TEAR DOWN</b><br/>Remove JIM database + external system data so the next run starts clean"]
    A --> B --> C --> D --> E --> F --> A
```

**Local vs CI:** the runner performs the reset at the start of every run, each scenario of a full-regression sweep included, in both. The CI runner is self-hosted and not ephemeral, so the workflow also removes every stack in an `always()` step. See [CI/CD Integration](#cicd-integration) for the workflow itself.

**CI/CD Characteristics:**

| Aspect | Behaviour |
|--------|-----------|
| **Trigger** | Manual only (`workflow_dispatch` on `main`) - not on every commit |
| **Isolation** | A dedicated self-hosted runner that pauses its host's other runners for the run |
| **Reset** | Every lane's stack is removed in an `always()` step, even on failure |
| **Idempotency** | Each run is independent; only the directory snapshot images and Scenario 016's databases persist, as locally |
| **Timeout** | 4 hours (a run takes ~1h 45m) |

### Why Reset JIM's Database?

Integration tests create real data in JIM:

- **Metaverse Objects** - Identity records from imports
- **Connected System Objects** - Links to external systems
- **Synchronisation Rules** - Attribute Flow configurations
- **Run Profiles** - Execution schedules
- **Activity History** - Sync operation logs

Without resetting JIM, subsequent test runs would:
- Fail join rules (objects already exist)
- Have incorrect object counts
- Accumulate stale configuration
- Produce non-deterministic results

**The `-v` flag removes Docker volumes**, which contain:
- JIM's PostgreSQL database (all metaverse data, configuration)
- External system data (Samba AD, SQL Server, etc.)

This guarantees a clean slate for each test run.

---

## Overview

The Integration Testing Framework provides end-to-end validation of JIM's synchronisation capabilities against real Connected Systems running in Docker containers. This enables:

- **Capability Validation**: Prove JIM works in real-world scenarios
- **Regression Prevention**: Catch breaking changes before production
- **Performance Baselines**: Establish and monitor performance characteristics
- **Connector Validation**: Verify all connectors function correctly
- **Release Confidence**: Automated testing before each release

### Key Principles

- **Realistic Systems**: Test against actual Samba AD, SQL Server, Oracle, etc., not mocks
- **Idempotent**: Complete stand-up/tear-down for repeatable testing
- **Scalable**: Template-based data sets from 3 to 1M objects
- **Phased**: Phase 1 (supported) covers LDAP/CSV; Phase 2 adds databases, starting with the JIM SQL Connector matrix (Scenario 016)
- **Opt-In**: Manual trigger only, not automatic on every commit

### Step-Based Execution Model

Each scenario script supports a `-Step` parameter that controls which test case to execute. This is essential because JIM needs time to complete its import/sync/export cycle between test steps.

**Why step-based?**
1. **JIM Processing Time**: After modifying source data, JIM must import, synchronise, and export before verification
2. **Developer Control**: Run individual steps for debugging or testing specific functionality
3. **CI/CD Automation**: The `-Step All` option runs all steps sequentially with appropriate waits
4. **Realistic Testing**: Simulates real-world ILM operations where changes happen over time

**Common parameters across all scenario scripts**:
- `-Step <StepName>` - Execute a specific test step (or `All` for full sequence)
- `-Template <Size>` - Data scale template; see [Data Scale Templates](#data-scale-templates) for the full list
- `-TemplateSambaAD <Size>` - Override `-Template` for Samba AD when using `-DirectoryType All`
- `-TemplateOpenLDAP <Size>` - Override `-Template` for OpenLDAP when using `-DirectoryType All`
- `-Parallel` - Run the directory passes of a `-DirectoryType All` run side by side, one isolated stack each (see **-Parallel** under Quick Start above)
- `-WaitSeconds <N>` - Override default wait time between steps (default: 60)
- `-TriggerRunProfile` - Automatically trigger JIM Run Profile after data changes

**Export performance parameters** (accepted by Scenarios 001, 002, 006, 008, i.e. scenarios with LDAP exports):
- `-ExportConcurrency <N>` - LDAP connector pipelining concurrency (omit for the schema-import auto-tune: 16 for Active Directory and 389 Directory Server, 8 for OpenLDAP, 4 for Samba AD)
- `-MaxExportParallelism <N>` - Parallel export batch processing (1-16, omit for the LDAP Connector's recommendation: 32 / Export Concurrency clamped to 2-4 at 8 or more, otherwise 1)
- These are only passed through to scenarios when explicitly provided to the test runner

---

## Architecture

### Docker Compose Project Separation

The integration test stack uses a **separate Docker Compose project name** (`jim-integration`) from the main JIM stack (project `jim`). This is configured via the top-level `name: jim-integration` property in `test/integration/docker/docker-compose.integration-tests.yml`.

**Why?** Without separate project names, Docker Compose treats all containers from the same directory as belonging to one project. When you run `jim-build` (main stack), Compose sees the Samba AD containers from integration tests as "orphans" and emits warnings. Separate project names cleanly isolate the two stacks while still sharing the `jim-network` Docker network.

Both stacks communicate via the shared `jim-network` (defined as `external: true` in the integration tests file).

### Container Stack

All external systems run as Docker containers defined in `test/integration/docker/docker-compose.integration-tests.yml`:

```mermaid
flowchart TB
    subgraph Stack["Integration Test Stack"]
        direction TB
        subgraph P1["Phase 1 (Supported)"]
            direction TB
            P1A["samba-ad-primary<br/>(primary directory)<br/>389/636"]
            P1B["samba-ad-source<br/>(cross-domain source)<br/>389/636"]
            P1C["samba-ad-target<br/>(cross-domain target)<br/>389/636"]
            P1D["openldap-primary<br/>(two suffixes)<br/>1389/1636"]
            P1E["dirsrv-primary<br/>(two suffixes)<br/>3389/3636"]
            CSV["CSV Files (mounted volume at /connector-files)"]
        end
        subgraph P2["Phase 2 (profile: phase2)"]
            direction TB
            P2A["sqlserver-hris-a<br/>SQL Server 2022<br/>1433 (Scenario 016)"]
            P2B["oracle-hris-b<br/>Oracle Database Free 23ai<br/>1521, service FREEPDB1 (Scenario 016)"]
            P2C["postgres-target<br/>PostgreSQL 16<br/>5432 (Scenario 016)"]
            P2E["mysql-test<br/>MySQL 8<br/>3306 (staged)"]
        end
        P1 ~~~ P2
    end
```

Ports shown are container-internal: nothing in the integration-test stack publishes a port to the host (see [Container Port Reference](#container-port-reference)). The `phase2` containers only start when the runner needs them, and only the ones the requested provider needs; `mysql-test` is staged for a provider the JIM SQL Connector does not support yet and stays dormant.

The end-to-end run lifecycle (stand up, populate, configure, execute, validate, tear down) is shown under [Test Lifecycle Quick Reference](#test-lifecycle-quick-reference).

### Two Bind Identities

Every directory lab is bound as two different identities depending on who is asking, and the distinction matters: it is what makes the lab prove JIM works under the permissions a customer would actually grant it, rather than as an unrestricted administrator.

#### OpenLDAP

- **The directory administrator** (`cn=admin,<suffix>`, the rootDN) populates test data, runs out-of-band assertions (`ldapsearch`/`ldapmodify`/`ldapdelete` from scenario scripts and `utils/LDAP-Helpers.ps1`), verifies snapshot content, and serves the compose healthcheck. It bypasses every access-control rule and policy overlay, which is exactly why it is the wrong identity for JIM itself to bind as.
- **JIM's Connected Systems bind as a delegated service account**, `cn=svc-jim,ou=Services,<suffix>` (one per suffix: Yellowstone and Glitterband), granted access via membership of that suffix's `cn=jim,ou=Services,<suffix>` group (a `groupOfNames`), under an explicit, versioned access-control set written for JIM's actual LDAP operations (bind, read, delta-import read of `cn=accesslog`, add/modify/modrdn/delete, RFC 3062 Password Modify). Access rules grant `by group.exact="cn=jim,ou=Services,<suffix>" ...` rather than naming an account's DN directly, so delegating a further Connected System is a membership change, not an ACL edit. `Get-DirectoryConfig` (`test/integration/utils/Test-Helpers.ps1`) returns both identities on every config: `BindDN`/`BindPassword` for the administrator, `JimBindDN`/`JimBindPassword` for JIM. Every setup script that configures an LDAP Connector's Username/Password settings uses the latter.
- **A third account, `cn=svc-jim-partitions,ou=Services,dc=yellowstone,dc=local`, is for a Connected System that imports more than one partition** from the same server: Scenario 009 (partition-scoped imports) runs one Connected System scoped across both Yellowstone and Glitterband, which a single-suffix `svc-jim` account cannot serve. It is a member of *both* suffixes' `cn=jim` groups, while each suffix's own `svc-jim` stays a member of its own group only, so isolation between suffixes is unaffected for every single-partition Connected System. `Get-DirectoryConfig` exposes it as `MultiPartitionJimBindDN`/`MultiPartitionJimBindPassword`; `Setup-Scenario-009.ps1` uses it when present, falling back to `JimBindDN`/`JimBindPassword` otherwise.
- **A `pwdMinLength 7` password policy (ppolicy)** applies on both suffix databases, matching the Samba AD domain's minimum. This is what lets Scenario 020's parked-change retry test exercise a genuine refusal on OpenLDAP, not just Samba AD.
- **The access-control and password-policy LDIFs are the single source for both the lab and the customer-facing documentation**: they live in `test/integration/docker/openldap/acl/` as six files (`jim-service-account-access.ldif` for the suffix databases, `jim-service-account-limits.ldif` exempting the JIM group from each suffix's search size and time limits (a non-rootDN client is otherwise capped at `olcSizeLimit`, 500 by default, across a whole paged import), `jim-accesslog-access.ldif` for `cn=accesslog`, `jim-frontend-access.ldif` for the frontend database, and `jim-password-policy.ldif` plus `jim-ppolicy-overlay.ldif` for the ppolicy default policy and its attachment) and are published verbatim, via MkDocs snippet includes, in `docs/connectors/jim-ldap-connector.md`'s OpenLDAP Service Account Permissions section. Changing the lab's permissions changes what customers are told to grant, and vice versa.

#### 389 Directory Server

389 Directory Server ([#1479](https://github.com/TetronIO/JIM/issues/1479); plan: `engineering/plans/done/DIRECTORY_SERVER_389_LAB.md`) is the RFC 4512 sibling of the OpenLDAP lab: one container, `dirsrv-primary` (compose profile `dirsrv`, image `ghcr.io/tetronio/jim-dirsrv:primary`, built from `389ds/dirsrv:3.1` by `test/integration/docker/dirsrv/Build-DirsrvImage.ps1`), hosting the same two suffixes (`dc=yellowstone,dc=local`, `dc=glitterband,dc=local`) with the same tree, the same `jim-extensions` schema and the same service accounts, so the OpenLDAP populate scripts and every directory-agnostic scenario run against it unchanged (`-DirectoryType DirectoryServer389`). Scenarios 014, 019 and 022 stay OpenLDAP only: their fixtures and assertions are written against `cn=config`, the ppolicy overlay and DIT content rules, which 389 refuses over LDAP. Snapshot images (`jim-dirsrv:general-<size>`, `jim-dirsrv:s8-<size>`) are built on first use by `test/integration/Build-DirsrvSnapshots.ps1` (or on demand), exactly as for OpenLDAP, and the runner selects them automatically; `-IgnoreSnapshots` forces live population.

- **Everything is baked into the image at build time** by `test/integration/docker/dirsrv/build/configure.sh`, which starts the server inside `docker build`, configures it over LDAP as `cn=Directory Manager`, checks every step as the service account (a failed check fails the build), and stops it: the two backends, the tree, the schema, the ACIs, equality indexes on `uid`, `cn` and `entryUUID`, the Retro Changelog plug-in (`--max-age 7d --exclude-attrs userPassword`, and `nsslapd-log-deleted: on` set by `ldapmodify` on `cn=Retro Changelog Plugin,cn=plugins,cn=config`, since `dsconf` does not expose it, followed by a restart), and a global password policy (`passwordCheckSyntax on`, `passwordMinLength 7`, `passwordMinCategories 3`) mirroring the OpenLDAP lab's `pwdMinLength 7`, so the password scenarios have something to refuse and JIM's 389 policy discovery reads a real policy.
- **The directory administrator** is `cn=Directory Manager` (server-wide, so it is the administrator of both suffixes; password `Test@123!`). It populates test data and runs out-of-band assertions inside the container over plain LDAP on 3389, and it bypasses every ACI and the password policy, which is why JIM never binds as it.
- **JIM's Connected Systems bind as `cn=svc-jim,ou=Services,<suffix>`** (password `Svc-Jim@123!`), a member of that suffix's `cn=jim,ou=Services,<suffix>` group, and `cn=svc-jim-partitions,ou=Services,dc=yellowstone,dc=local` is a member of both suffixes' groups for Scenario 009, exactly as on OpenLDAP. Every ACI names a group, never an account. The service accounts carry `nsSizeLimit`, `nsLookThroughLimit` and `nsPagedSizeLimit` of `-1`, because 389's default search limits (`nsslapd-sizelimit` 2000, `nsslapd-lookthroughlimit` 5000) apply across a paged search.
- **JIM connects over LDAPS on 3636, not plain LDAP.** 389 refuses the RFC 3062 Password Modify operation over an unencrypted connection ("Confidentiality required") and offers no switch to allow it. The image bakes a lab CA and a server certificate naming `dirsrv-primary` under `/data/tls`, and the runner's Step 4a adds that CA to JIM's certificate store (`Add-DirsrvCertificateToJimStore` in `test/integration/utils/Test-Helpers.ps1`) before any scenario connects, as the Samba AD lab does. `Get-DirectoryConfig -DirectoryType DirectoryServer389` therefore returns `Port 3636` and `UseSSL`, while `LdapSearchPort` stays 3389 for the harness's own in-container `ldapsearch` checks.
- **The ACI files are the single source for both the lab and the customer-facing documentation**: `test/integration/docker/dirsrv/aci/` holds three (`jim-suffix-access.ldif` per suffix, `jim-changelog-access.ldif` for `cn=changelog`, and `jim-config-access.ldif` for the global password policy on `cn=config` and the Retro Changelog plug-in's settings), published verbatim via MkDocs snippet includes in `docs/connectors/jim-ldap-connector.md`'s 389 Directory Server Service Account Permissions section. Two 389-specific forms in them are deliberate: `targetattr != "aci"` rather than `"*"` (which excludes operational attributes such as `entryUUID`), and the plug-in rule granting every attribute but `aci` because `nsslapd-log-deleted` has no schema definition and cannot be named in an ACI attribute list.
- **Changing any file under `docker/dirsrv/` changes the image hash** (`Get-DirsrvBuildHash.ps1`, stamped into the `jim.dirsrv.build-hash` label), which is how the runner knows to rebuild.

#### Samba AD

Samba AD follows the same model ([#1716](https://github.com/TetronIO/JIM/issues/1716)), with Active Directory's machinery in place of `olcAccess`.

- **The domain Administrator** populates test data (`samba-tool`), runs out-of-band assertions, verifies snapshot content, and serves the Compose healthcheck. All of that deliberately stays on the Administrator credential: it bypasses access control, which is exactly why it is the wrong identity for JIM itself.
- **JIM's Connected Systems bind as `CN=svc-jim,OU=Services,<domain DN>`** (password `Svc-Jim@123!`), one in each of the three domains (`panoply.local`, `resurgam.local`, `gentian.local`). The account holds nothing itself: it is a member of `CN=JIM Connectors,OU=Services,<domain DN>`, and that group is the trustee of every access control entry. Replacing the account is then a membership change. `Get-DirectoryConfig` returns it as `JimBindDN`/`JimBindPassword`, exactly as it does for OpenLDAP, so setup scripts need no directory-specific branch.
- **The delegation is applied at image build time** by `test/integration/docker/samba-ad-prebuilt/delegation/jim-delegate.sh`, which writes the access control entries held in `jim-ad-delegation.acl` (the same directory) over `OU=Corp`, `OU=TestUsers`, `OU=TestGroups` and the Deleted Objects container. The entries are inheritable, so everything created below those containers is covered.
- **Containers created at run time are delegated by the same script**, through the `Grant-JimAdDelegation` helper in `test/integration/utils/Test-Helpers.ps1`. A container created directly under a domain root inherits nothing, and the failure it causes appears at export as an access error that reads like a JIM bug, so every run-time-created container JIM manages is delegated as it is created.
- **The Deleted Objects container needs its own grant**, and its absence is silent. A Delta Import finds deletions there; the container's permissions are protected from inheritance and owned by SYSTEM, so `jim-delegate.sh --tombstones` takes ownership first and then grants List Contents, Read Property and Read Permissions (the last so the account can read the container's own permissions and confirm the grant). Without it the search succeeds, returns nothing, and every deletion is missed with no error anywhere.
- **The image build verifies the delegation before committing the image.** `post-provision.sh` performs each of JIM's operations as `svc-jim` over LDAP: create a user, write an attribute, set a password, read `nTSecurityDescriptor`, delete, and read tombstones from the Deleted Objects container; then the other half of least privilege, that the account can **not** create an object outside the containers it was delegated and is not a member of Domain Admins. Any of those failing fails the build, so a broken delegation surfaces in a 30-second image build rather than hours into a scenario.
- **`jim-ad-delegation.acl` is the single source for both the lab and the customer-facing documentation**, published verbatim via a MkDocs snippet include in the Active Directory part of `docs/connectors/jim-ldap-connector.md`'s Service Account Permissions section. Changing the lab's delegation changes what customers are told to grant, and vice versa.

---

## Data Scale Templates

Choose the appropriate template based on test goals. For run times see [Run-Time Estimates](#run-time-estimates).

| Template | Users | Groups | Avg Memberships | Total Objects | Use Case | Min RAM |
|----------|-------|--------|-----------------|---------------|----------|---------|
| **Nano** | 3 | 1 | 1 | 4 | Fast dev iteration, debugging | - |
| **Micro** | 10 | 3 | 3 | 13 | Quick smoke tests, development | - |
| **Small** | 100 | 20 | 5 | 120 | Small business, unit tests | - |
| **Medium** | 1,000 | 100 | 8 | 1,100 | Medium enterprise, CI/CD | - |
| **MediumLarge** | 5,000 | 250 | 9 | 5,250 | Large medium enterprise, validation | - |
| **Large** | 10,000 | 500 | 10 | 10,500 | Large enterprise, baselines | - |
| **Scale100k50Groups** | 100,000 | 50 | 12 | 100,050 | Very large enterprise, stress | 20+ GB |
| **Scale100k5kGroups** | 100,000 | 5,027 | ~9 (measured) | 105,027 | Scenario 008 long-tail group shape (OpenLDAP only) | 20+ GB |
| **Scale200k55Groups** | 200,000 | 55 | 12 | 200,055 | Very large enterprise, extended | 24+ GB |
| **Scale200k10kGroups** | 200,000 | 9,984 | ~8 | 209,984 | Scenario 008 long-tail group shape (OpenLDAP only) | 28+ GB |
| **Scale500k65Groups** | 500,000 | 65 | 13 | 500,065 | Massive enterprise, validation | 32+ GB |
| **Scale500k25kGroups** | 500,000 | 24,997 | ~10 | 524,997 | Scenario 008 long-tail group shape (OpenLDAP only) | 40+ GB |
| **Scale750k70Groups** | 750,000 | 70 | 14 | 750,070 | Near-million scale validation | 32+ GB |
| **Scale750k40kGroups** | 750,000 | 40,011 | ~11 | 790,011 | Scenario 008 long-tail group shape (OpenLDAP only) | 48+ GB |
| **Scale1m80Groups** | 1,000,000 | 80 | 15 | 1,000,080 | Global enterprise, scale limits | 64+ GB |
| **Scale1m60kGroups** | 1,000,000 | 60,073 | ~13 | 1,060,073 | Scenario 008 long-tail group shape (OpenLDAP only) | 64+ GB |

- **Groups depend on the scenario**: the group (and so total object) counts apply only to scenarios that synchronise groups sized by the template. Scenarios 039 and 040 use the shared counts (`Get-TemplateScale`); Scenarios 008 and 032 have tables of their own (`Get-Scenario8GroupScale`, which makes Medium 118 groups, and `Get-Scenario32Scale`, which also sets its own user counts). Other scenarios, including Scenario 001, synchronise no groups from the template. The interactive template menu shows the counts for the scenario you chose.
- **Capped and long-tail groups**: the capped-groups templates (`Scale*Groups`) are kept for Samba AD scale testing; the long-tail counterparts (`Scale*kGroups`) model realistic group topology and are OpenLDAP only.
- **Scale1m60kGroups**: also requires raising the OpenLDAP accesslog `olcDbMaxSize` proportionally (see Troubleshooting -> "OpenLDAP accesslog full").

### Data Characteristics

All templates generate realistic enterprise data following normal distribution patterns:

- **Job Titles**: Hierarchy (many Individual Contributors, few C-level)
- **Departments**: Realistic structure (IT, HR, Sales, Finance, Operations, Marketing)
- **Group Memberships**: Normal distribution (most users 5-15 groups, power users 30+)
- **Attributes**: Valid names, email patterns, phone numbers, addresses
- **Organisational Structure**: Tree hierarchy with realistic spans of control

---

## Run-Time Estimates

> Wall-clock times **measured on this devcontainer** (best endeavours; cold-cache figures marked *(est.)* are extrapolated, not directly measured). **Time (cached)** assumes the directory snapshot images and JIM stack images already exist, the normal case after the first run on a machine. **First run adds** is the one-time build of those images on top. Two things dominate: run time is driven almost entirely by **Scenarios 001, 007 and 008**, and it is strongly **directory-dependent**, because `samba-tool` takes a per-write LDB lock, Samba AD's Scenario 008 is far slower than OpenLDAP's (Scenario 008 alone measured 96 min on Samba MediumLarge versus 19 min on OpenLDAP at the larger Large template). Scenarios 002, 004, 006, 011, 012, 013 use fixed small data and barely move with `-Template`. Directory-selectable scenarios have a separate Samba AD and OpenLDAP row.

| Runner option | Directory | Template(s) | Time (cached) | Notes |
|---------------|-----------|-------------|---------------|-------|
| `-PreRelease` | Samba AD + OpenLDAP + 389 Directory Server | Medium + Large + Large | **~5h 10m** (Samba AD ~1h 32m, OpenLDAP ~1h 43m, 389 Directory Server ~1h 52m) | measured 2026-09-23 with snapshots already built; first run +~15 min |
| `-PreRelease -Parallel` | Samba AD + OpenLDAP + 389 Directory Server, side by side | Medium + Large + Large | **~1h 41m** (Samba AD 1h 29m, OpenLDAP 1h 40m, 389 Directory Server 1h 31m) | measured 2026-09-29, all 51 scenario runs passing; the run ends with its slowest lane, plus ~1-5 min to build the images once |
| `-Scenario All` | Samba AD | Medium | ~1h 00m | first run +~10 min |
| `-Scenario All` | Samba AD | MediumLarge | ~2h 40m | first run +~10 min |
| `-Scenario All` | OpenLDAP | Large | ~1h 45m | first run +~15 min |
| `-Scenario All` | OpenLDAP | Scale100k50Groups | ~7h 15m | first run +~1h |
| `-Scenario All` | Samba AD or OpenLDAP | Nano / Micro / Small | ~30-40m *(est.)* | not directly measured |
| Scenario-001 HRToIdentityDirectory | Samba AD | Medium / MediumLarge | 11m / 24m | scales strongly |
| Scenario-001 HRToIdentityDirectory | OpenLDAP | Large / 100k | 21m / 3h | scales strongly |
| Scenario-002 CrossDomainSync | Samba AD | any | ~1.5m | fixed |
| Scenario-002 CrossDomainSync | OpenLDAP | any | ~1.5m | fixed |
| Scenario-003 GALSYNC | Active Directory lab | n/a | not yet measured | fixed (Nano) |
| Scenario-004 DeletionRules | Samba AD | any | ~7m | fixed (grace-period waits) |
| Scenario-004 DeletionRules | OpenLDAP | any | ~7m | fixed (grace-period waits) |
| Scenario-005 MatchingRules | Samba AD | Medium / MediumLarge | ~2m | fixed (Nano data) |
| Scenario-005 MatchingRules | OpenLDAP | Large / 100k | 5m / 22m | see reset-overhead note |
| Scenario-006 SchedulerService | Samba AD | any | ~1m | fixed |
| Scenario-006 SchedulerService | OpenLDAP | any | ~1m | fixed |
| Scenario-007 ClearConnectedSystemObjects | Samba AD | Medium / MediumLarge | 1.5m / 3m | scales |
| Scenario-007 ClearConnectedSystemObjects | OpenLDAP | Large / 100k | 4.5m / 52m | scales |
| Scenario-008 CrossDomainEntitlementSync | Samba AD | Medium / MediumLarge | 8m / 96m | scales; samba-tool per-write lock |
| Scenario-008 CrossDomainEntitlementSync | OpenLDAP | Large / 100k | 19m / 2h 17m | scales |
| Scenario-009 PartitionScopedImports | Samba AD | Medium / MediumLarge | ~1m | ~fixed |
| Scenario-009 PartitionScopedImports | OpenLDAP | Large / 100k | 2m / 9m | scales |
| Scenario-010 SyncRuleScoping | Samba AD | Medium / MediumLarge | ~2.5m | ~fixed |
| Scenario-010 SyncRuleScoping | OpenLDAP | Large / 100k | 3m / 5m | mild scale |
| Scenario-011 ScopingCriteriaMatrix | file-based (no directory) | any | ~1m Default | Quick / Default / Exhaustive tiers |
| Scenario-012 RelativeDateScoping | file-based (no directory) | any | ~2.5m | date-window wait |
| Scenario-013 RelativeDateOutboundScoping | file-based (no directory) | any | ~3m | date-window wait |
| Scenario-014 AttributePriority | OpenLDAP only | (ignored) | ~2m | fixed six-user; -Template ignored |
| Scenario-016 SqlConnectorMatrix | database (SQL Server, Oracle, PostgreSQL) | (ignored) | ~25m per provider (default tier); `-FullMatrix` adds ~19m on SQL Server and ~17m on Oracle for the 500,000-row import | its own SQL seeder sizes the data; -Template ignored; see the scale-import table in the Scenario 016 section |
| Scenario-018 WritebackToSource | file (none) | (ignored) | ~8s | three seeded people; the question is per-object, not per-population |
| Scenario-020 PasswordSynchronisation | Samba AD or OpenLDAP | (ignored) | not yet measured | three provisioned accounts; the wait is delivery, not population. The parked-change retry test runs on both directories, since OpenLDAP's ppolicy overlay now refuses a too-short password too |
| Scenario-042 BuiltInUserSearches | file-based (no directory) | (ignored) | ~12s | thirteen seeded people; the question is who each search returns |

**Notes:**

- Per-scenario times are the scenario's contribution inside a full run. Run one **standalone** and add the fixed harness overhead (reset, start services, cleanup): roughly +1 min warm, or +5 min on a first run that also rebuilds the JIM images (~4 min).
- Nano/Micro/Small full-regression times are estimates, not directly measured. A run floors at roughly 25-30 min from fixed-duration scenarios (Scenario 004's grace periods, Scenarios 012/13's date-window waits) plus ~12 between-scenario resets, so shrinking the template below Medium buys little.
- The first-run directory-snapshot build scales with user count: negligible for light templates, ~45-60 min at Scale100k50Groups (100k users). At scale, also mind the reset-hygiene caveat in [issue #961](https://github.com/TetronIO/JIM/issues/961).
- OpenLDAP per-scenario times at scale can include between-scenario reset/directory overhead (see [#961](https://github.com/TetronIO/JIM/issues/961)); for the non-scaling scenarios (e.g. Scenario 005) treat the 100k figure as an upper bound, not the scenario's intrinsic cost.
- Scenario 014 ignores `-Template` (it always uses its bespoke six-user, two-suffix dataset) and runs on OpenLDAP only.
- Scenario 016 ignores `-Template` too: the LDAP data-scale templates do not apply to a database source, and its own deterministic SQL seeder sizes the data. Its cost is dominated by the database containers rather than by JIM: a cold first run also pays the 13.6GB Oracle image pull.

---

## Test Scenarios

### Phase 1 (Supported) - Person Entity Scenarios (LDAP & CSV)

#### Scenario 001: Person Entity - HR to Identity Directory

**Purpose**: Validate the most common ILM use case - provisioning users from HR system to Active Directory.

**Systems**:
- Source: CSV (HR system)
- Target: Panoply AD

**Test Data**:
- HR CSV includes Company attribute: "Panoply" for employees, partner companies for contractors
- Partner companies: Nexus Dynamics, Akinya, Rockhopper, Stellar Logistics, Vertex Solutions

**Generated and derived identifiers** (since [#1803](https://github.com/TetronIO/JIM/issues/1803)): the scenario runs `Setup-Scenario-001.ps1 -GenerateAccountName -DeriveFromAccountName`, so Account Name is generated (`Lower(firstName) + "." + Lower(lastName)`, a number appended only when taken), Email is derived from it (`mv["Account Name"] + "@panoply.local"`) and User Principal Name from Email; the HR CSV's `samAccountName` column is a row key for the scenario's own CSV edits and flows nowhere. Each test finds its person's directory account by the Account Name read back from the Metaverse by Employee ID. The switches come from `Get-IntegrationScenarioSetupParameters` (`utils/Resolve-IntegrationScenarioName.ps1`), which `-SetupOnly` uses too, so the demonstration environment matches the scenario; they stay opt-in on the setup script because Scenarios 004 to 007, 017, 020, 021, 022 and 024 compose it with sourced identifiers.

**Initial Password on the Active Directory and Samba AD labs** (since [#2039](https://github.com/TetronIO/JIM/issues/2039) and [#2064](https://github.com/TetronIO/JIM/issues/2064)): on `-DirectoryType ActiveDirectory` and `SambaAD`, `Get-IntegrationScenarioSetupParameters` (which is directory-aware) adds `-InitialPassword`, giving the provisioning Synchronisation Rule a Static Initial Password with EnableAccount on and the `ExpiresAccordingToTargetPolicy` expiry, and keeping the `userAccountControl` Attribute Flow. Real Active Directory refuses to create an enabled account with no password (`0000052D`), and the flow asks for `512`; with the Initial Password the LDAP Connector creates each joiner disabled (`514`), the Password Delivery Service enables it, and the confirming import holds the interim value until the password is delivered. Tests 2d and 2e therefore still drive the enabled state from HR data. The expiry is `-InitialPasswordExpiry` (default `ExpiresAccordingToTargetPolicy`); any choice works with the flow kept, because the delivery leaves "Password never expires" to the flow that writes `userAccountControl` ([#2159](https://github.com/TetronIO/JIM/issues/2159)), so the accounts hold exactly `512` and `514` and Tests 2d and 2e match them exactly. Running with `-InitialPasswordExpiry NeverExpires` proves the delivery no longer writes `66048` over the flow's `512`. Samba AD accepts an enabled account with no password, so it needs no Initial Password; it runs with one because it is where an Initial Password once enabled an account the flow creates disabled (#2064). `Generate-TestCSV.ps1` always makes the second HR user `Archived`, the flow creates that account `514`, and the Joiner asserts it is still disabled once the password is delivered, while the first user's account holds `512`. OpenLDAP and 389 Directory Server have no `userAccountControl` and run without an Initial Password, unchanged.

**Test Steps** (executed sequentially):

| Step | Test Case | Description |
|------|-----------|-------------|
| 1 | **Joiner** | User added to HR CSV -> provisioned to AD with correct attributes and group memberships; Account Name generated, Email and User Principal Name derived from it (in the Metaverse and the directory); two same-named joiners get `marisol.fenwick` and `marisol.fenwick1`, each with its own derived Email and User Principal Name. On the Active Directory and Samba AD labs the step waits for the Initial Passwords to be delivered before the confirming import (failing at once on a Parked, Expired or Held one, or when delivery stops making progress), asserts the test user's `userAccountControl` is then `512`, and asserts the Archived second HR user's account still has ACCOUNTDISABLE set (#2064) |
| 2a | **Mover** | User title changed in CSV -> attribute updated in AD (no DN impact) |
| 2b | **Mover-Rename** | User name changed in CSV -> DN renamed in AD (same container); the generated Account Name is kept |
| 2c | **Mover-Move** | User department changed in CSV (Admin->Finance) -> DN recalculated with new OU, LDAP move operation executed |
| 2d | **Disable** | User status set to `Archived` in CSV -> AD account disabled via `userAccountControl` (Samba AD and the Active Directory lab; skipped for OpenLDAP and 389 Directory Server, which have no `userAccountControl` equivalent) |
| 2e | **Enable** | User status set back to `Active` in CSV -> AD account re-enabled (Samba AD and the Active Directory lab) |
| 3 | **Leaver** | User removed from CSV -> deprovisioned from AD (respecting deletion rules) |
| 4 | **Reconnection** | User re-added to CSV within grace period -> scheduled deletion cancelled |
| 5 | **InitialExportOnly** | Employee Type -> employeeType export mapping marked Initial Export Only (#223): a fresh joiner proves the one-time value flows on the provisioning export, a subsequent Metaverse change is not re-exported, and an external directory edit survives Drift Detection while the sibling managed (title) attribute is corrected in the same run |

**Diagnostic steps** (run a partial pipeline; do not participate in `-Step All`):

| Step | Action |
|------|--------|
| **ImportOnly** | Runs the HR CSV Full Import and stops before sync, for debugging CSO creation issues |
| **SyncOnly** | Runs HR CSV Full Import + Full Sync and stops before exports, so Pending Exports can be inspected before they fire |

**Script**: `test/integration/scenarios/Invoke-Scenario-001-HRToIdentityDirectory.ps1`

**Execution Model**:

Each test step is triggered via a `-Step` parameter. This allows JIM to complete its import/sync/export cycle between steps:

```powershell
# Step 1: Joiner - Add user to HR CSV, trigger JIM sync, verify in AD
./Invoke-Scenario-001-HRToIdentityDirectory.ps1 -Step Joiner -Template Small

# Step 2a: Mover - Modify user attributes in CSV, verify changes in AD
./Invoke-Scenario-001-HRToIdentityDirectory.ps1 -Step Mover -Template Small

# Step 2b: Mover-Rename - Change user name, verify DN rename in AD
./Invoke-Scenario-001-HRToIdentityDirectory.ps1 -Step Mover-Rename -Template Small

# Step 2c: Mover-Move - Change display name, verify LDAP move operation
./Invoke-Scenario-001-HRToIdentityDirectory.ps1 -Step Mover-Move -Template Small

# Step 3: Leaver - Remove user from CSV, verify deprovisioned in AD
./Invoke-Scenario-001-HRToIdentityDirectory.ps1 -Step Leaver -Template Small

# Step 4: Reconnection - Re-add user before grace period, verify preserved
./Invoke-Scenario-001-HRToIdentityDirectory.ps1 -Step Reconnection -Template Small

# Step 5: InitialExportOnly - Add Employee Type -> employeeType Initial Export Only mapping, verify provisioning/source-change/external-change behaviour (#223)
./Invoke-Scenario-001-HRToIdentityDirectory.ps1 -Step InitialExportOnly -Template Small

# Run all steps sequentially (waits for JIM between each)
./Invoke-Scenario-001-HRToIdentityDirectory.ps1 -Step All -Template Small
```

**Step Details**:

| Parameter | Action | Verification |
|-----------|--------|--------------|
| `-Step Joiner` | Creates test user(s) in HR CSV | User exists in AD with correct attributes |
| `-Step Mover` | Modifies title in CSV | Title attribute updated in AD (no DN change) |
| `-Step Mover-Rename` | Changes user name in CSV | DN renamed in AD (CN component changed) |
| `-Step Mover-Move` | Changes department (Admin->Finance) | User moved from OU=Admin to OU=Finance via LDAP move operation |
| `-Step Leaver` | Removes user from HR CSV | User disabled/deleted in AD per deletion rules |
| `-Step Reconnection` | Re-adds user to CSV | Scheduled deletion cancelled, user remains active |
| `-Step InitialExportOnly` | Adds an Initial Export Only mapping, then a fresh joiner, a source change, and an external change | One-time value flows on Create, is not re-exported on a Metaverse change, and survives Drift Correction while the managed sibling attribute is corrected |
| `-Step All` | Runs all steps sequentially | Full lifecycle validated |

The `-Step All` option includes built-in waits and JIM Run Profile triggers between steps to automate the full test cycle.

##### Outcome Graph Assertions (#363 Phase 4b)

Each step validates that the RPEI Outcome Graph records the correct causal chain. These assertions use `Assert-ActivityOutcomeStats` and `Assert-ActivityItemsHaveOutcomeSummary` from `test/integration/utils/Test-Helpers.ps1`.

| Step | Activity | Validated Outcome | What's Checked |
|------|----------|-------------------|----------------|
| Joiner | CSV Import | `CsoAdded` | Items have `outcomeSummary` containing `CsoAdded` |
| Joiner | Full Sync | `Projected` | Items have `outcomeSummary` containing `Projected`; stats show `totalProvisioned` matching user count |
| Joiner | LDAP Export | `Exported` | Items have `outcomeSummary` containing `Exported` |
| Mover | CSV Delta Sync | `AttributeFlow` | Items have `outcomeSummary` containing `AttributeFlow` |
| Leaver | CSV Full Import | `DeletionDetected` | Items have `outcomeSummary` containing `DeletionDetected` |
| Leaver | CSV Delta Sync | `Disconnected` | Items have `outcomeSummary` containing `Disconnected` |

These assertions piggyback on Scenario 001's existing lifecycle rather than creating a separate scenario, since outcome tracking is a cross-cutting concern exercised by every sync operation.

Repository-level tests for the dual-path stats derivation logic (outcome-based vs legacy fallback) are in `test/JIM.Web.Api.Tests/ActivityOutcomeStatsIntegrationTests.cs`.

---

#### Scenario 002: Person Entity - Cross-domain Synchronisation

**Purpose**: Validate unidirectional synchronisation of person entities between two directory services.

**Systems**:
- Source: Panoply APAC (authoritative)
- Target: Panoply EMEA

**Test Steps** (executed sequentially):

| Step | Test Case | Description |
|------|-----------|-------------|
| 1 | **Provision** | User created in Source AD -> provisioned to Target AD |
| 2 | **ForwardSync** | Attributes changed in Source AD -> flow to Target AD |
| 3 | **ReverseSync** | User created directly in Target AD -> verifies it does NOT project to the metaverse (the Target import rule has `ProjectToMetaverse=false`, so Target imports may only join existing MVOs, never create new ones). Validates the unidirectional design. |
| 4 | **Conflict** | Same user changed simultaneously in Source and Target -> Source wins; Target is overwritten on next sync |

**Script**: `test/integration/scenarios/Invoke-Scenario-002-CrossDomainSync.ps1`

**Execution Model**:

```powershell
# Individual steps
./Invoke-Scenario-002-CrossDomainSync.ps1 -Step Provision -Template Small
./Invoke-Scenario-002-CrossDomainSync.ps1 -Step ForwardSync -Template Small
./Invoke-Scenario-002-CrossDomainSync.ps1 -Step ReverseSync -Template Small
./Invoke-Scenario-002-CrossDomainSync.ps1 -Step Conflict -Template Small

# Run all steps sequentially
./Invoke-Scenario-002-CrossDomainSync.ps1 -Step All -Template Small
```

---

#### Scenario 003: GALSYNC (Global Address List synchronisation)

**Purpose**: Validate GAL synchronisation between two Exchange organisations ([#2021](https://github.com/TetronIO/JIM/issues/2021), PRD Scenario 4): each forest's recipients appear in the other forest's address book as mail contacts, with the X500 proxy that keeps replies to old messages working, and none comes back as a person.

**Systems** (Active Directory lab only):
- Source: HR CSV
- PANOPLY (dc-primary, exchange-primary): its people's mailboxes and a mail-enabled group; contacts for RESURGAM's people in `OU=GALSync,OU=Corp`
- RESURGAM (dc-source, exchange-source): its people's mailboxes; contacts for PANOPLY's people and group in `OU=GALSync,OU=Corp`

**Configuration**: `Setup-Scenario-003.ps1` composes `Setup-Scenario-034.ps1` (Scenario 001's substrate, managing Exchange recipients in PANOPLY) and adds the RESURGAM Connected System. Contact export rules are scoped by a connection criterion ("has an object of the other forest's user or group type") and Legacy Exchange DN HasValue, and flow Exchange Recipient Type MailContact, the source's address as the external address and the X500 proxy expression. Each forest's contact import rule projects its own contacts and is scoped away from `OU=GALSync` by `distinguishedName`.

**Test Steps** (executed sequentially):

| Step | Test Case | Description |
|------|-----------|-------------|
| 1 | **Provision** | Mailboxes in both forests and a mail-enabled group in PANOPLY become mail contacts in the other forest, with the source address and X500 proxy |
| 2 | **NoProjection** | No GAL contact is projected back as a person or group; each forest's own contact outside GALSync is projected exactly once |
| 3 | **NoOp** | A further cycle exports nothing in either forest and stages no Exchange change |
| 4 | **Update** | A change of name reaches the contact |
| 5 | **Leaver** | A leaver's account and their contact in the other forest are deleted |

**Script**: `test/integration/scenarios/Invoke-Scenario-003-GALSYNC.ps1`

**Execution Model**:

```powershell
./test/integration/Run-IntegrationTests.ps1 -Scenario 3 -DirectoryType ActiveDirectory
```

---

#### Scenario 004: MVO Deletion Rules - Comprehensive Coverage

**Purpose**: Validate every MVO deletion rule and obsoletion behaviour end-to-end against a two-source topology, exercising both attribute recall and full MVO deletion.

**Topology**:
- **HR CSV** (primary source) -> MVO (User) -> LDAP (Panoply AD). Contributes identity-critical attributes (`sAMAccountName`, Display Name, Department used in the DN expression). HR disconnection triggers deprovisioning, not recall.
- **Training CSV** (secondary source) joins to the same MVO and contributes non-identity-critical attributes (Training Status -> `description` in AD). Safe to recall without breaking the AD account.
- Each MVO has up to three connectors: HR CSO + Training CSO + LDAP CSO. Removing a user from one source only disconnects that source's CSO; the others remain joined.

This shape lets the same scenario cover both *attribute recall* (Training source: remove the CSO, watch the contributed attributes drain from the MVO and from AD) and *MVO deletion* (HR source as authoritative: remove the CSO, watch the MVO disappear and the AD account be deprovisioned).

**Test Steps**:

| Step | Test Case | Description |
|------|-----------|-------------|
| 1 | **WhenLastConnectorRecall** | `WhenLastConnectorDisconnected` rule + recall enabled. Training CSO removed; Training-contributed attributes are recalled from the MVO, Pending Exports clear them from AD, HR-contributed attributes and the AD account stay intact. |
| 2 | **WhenLastConnectorNoRecall** | Same rule but `RemoveContributedAttributesOnObsoletion=false` and `GracePeriod=0`. HR CSO removed; MVO survives (LDAP CSO still joined), attributes remain on the MVO, no Pending Exports are queued. |
| 3 | **AuthoritativeImmediate** | `WhenAuthoritativeSourceDisconnected` rule + `GracePeriod=0`. HR (authoritative) CSO removed; MVO is deleted immediately during sync, and a delete Pending Export is queued for LDAP. |
| 4 | **AuthoritativeGracePeriod** | Same as Test 3 but with `GracePeriod=1 minute`. After HR CSO removal, the MVO is marked for deletion but not deleted; once the grace period elapses, the housekeeping worker completes the deletion. |
| 5 | **ManualRecall** | `Manual` rule + recall enabled. Same recall behaviour as Test 1 but the MVO is never auto-deleted regardless of connector state (`isPendingDeletion=false`). |
| 6 | **ManualNoRecall** | `Manual` rule + `RemoveContributedAttributesOnObsoletion=false`. MVO survives, attributes are retained, no Pending Exports queued. |
| 7 | **InternalProtection** | MVOs with `Origin=Internal` must never be auto-deleted regardless of rule. **Deferred** pending the Internal MVO management feature. |

**Script**: `test/integration/scenarios/Invoke-Scenario-004-DeletionRules.ps1`

**Execution Model**:

```powershell
# Individual steps
./Invoke-Scenario-004-DeletionRules.ps1 -Step WhenLastConnectorRecall -Template Small
./Invoke-Scenario-004-DeletionRules.ps1 -Step WhenLastConnectorNoRecall -Template Small
./Invoke-Scenario-004-DeletionRules.ps1 -Step AuthoritativeImmediate -Template Small
./Invoke-Scenario-004-DeletionRules.ps1 -Step AuthoritativeGracePeriod -Template Small
./Invoke-Scenario-004-DeletionRules.ps1 -Step ManualRecall -Template Small
./Invoke-Scenario-004-DeletionRules.ps1 -Step ManualNoRecall -Template Small

# Run all implemented steps sequentially (skips Test 7 InternalProtection)
./Invoke-Scenario-004-DeletionRules.ps1 -Step All -Template Small
```

---

#### Scenario 005: Matching Rules and Join Logic

**Purpose**: Validate matching rules for joining CSOs to existing MVOs based on configurable criteria.

**Systems**:
- Source: CSV (HR system) with `hrId` (GUID) as external ID
- Target: Panoply AD

**Test Steps** (executed sequentially):

| Step | Test Case | Description | Status |
|------|-----------|-------------|--------|
| 1 | **Projection** | New CSO with unique employeeId -> projects to new MVO | ✅ Passing |
| 2 | **Join** | CSO with matching employeeId -> joins existing MVO (no duplicate created) | ✅ Passing |
| 3 | **DuplicatePrevention** | Two CSV rows with same hrId -> BOTH rejected with `DuplicateObject` error | ✅ Passing |
| 4 | **MultipleRules** | First rule doesn't match -> falls back to secondary matching rule | ⏳ Run separately |
| 5 | **JoinConflict** | Two CSOs with different hrIds but same employeeId -> `CouldNotJoinDueToExistingJoin` error | ✅ Passing |
| 6 | **CaseSensitivity** | Case-insensitive matching (the default) joins a CSO with `employeeId=emp123` to an existing MVO with `employeeId=EMP123` | ✅ Passing |
| 12 | **MetaverseObjectTypeConflict** | A Workload import rule covers an object joined to a User -> `MetaverseObjectTypeConflict` error; the User and its directory account are unchanged (#3391) | ✅ Passing |

**Script**: `test/integration/scenarios/Invoke-Scenario-005-MatchingRules.ps1`

**Key Design**:
- Uses `hrId` (GUID format) as the CSV external ID instead of `employeeId`
- This separates the external ID (for CSO identity) from the matching attribute (employeeId)
- Enables testing both import deduplication (same hrId) and sync join conflict (same employeeId, different hrId)

**Same-Batch Import Deduplication** (Fixed in Issue #280):
When two CSV rows with identical external IDs are processed in the same import batch, JIM detects the duplicate and rejects BOTH objects with a `DuplicateObject` error. This "error both" approach ensures no "random winner" based on file order - the data owner must fix the source data.

**Execution Model**:

```powershell
# Run passing tests (Projection, Join, JoinConflict)
./Invoke-Scenario-005-MatchingRules.ps1 -Step All -Template Small

# Individual steps
./Invoke-Scenario-005-MatchingRules.ps1 -Step Projection -Template Small
./Invoke-Scenario-005-MatchingRules.ps1 -Step Join -Template Small
./Invoke-Scenario-005-MatchingRules.ps1 -Step JoinConflict -Template Small

# Test duplicate detection (now runs in All mode)
./Invoke-Scenario-005-MatchingRules.ps1 -Step DuplicatePrevention -Template Small

# Test multiple matching rules (complex test - run separately)
./Invoke-Scenario-005-MatchingRules.ps1 -Step MultipleRules -Template Small
```

---

#### Scenario 006: Scheduler Service End-to-End Testing

**Purpose**: Validate the scheduler service functionality end-to-end, including schedule creation, automatic triggering, manual execution, step progression, parallel step execution, and overlap handling.

**Concept**: This scenario tests the scheduler component of JIM that allows administrators to automate synchronisation tasks. It verifies that schedules are properly created, picked up by the scheduler service at the right times, executed through the worker, and that multi-step schedules (including parallel step execution) progress correctly.

**Infrastructure**: The enhanced Scenario-001 setup creates 4 Connected Systems required for comprehensive parallel testing:
- **HR CSV Source** - Primary identity source
- **Training Records Source** - Secondary source (contributes training attributes)
- **Samba AD** - Primary identity target
- **Cross-Domain Export** - Secondary target (CSV export)

**Systems**:
- Uses any existing Connected Systems (typically from Scenario-001, Scenario-002, or Scenario-008 setup)
- Requires at least one Connected System with Run Profiles configured

**Test Steps** (can be run individually or all together):

| Step | Test Case | Description |
|------|-----------|-------------|
| 1 | **Create** | Create schedules with different patterns (Manual, Cron with specific times, Interval) |
| 2 | **ManualTrigger** | Manually trigger a schedule and verify execution completes successfully |
| 3 | **AutoTrigger** | Enable a schedule with immediate trigger (every minute) and verify scheduler picks it up |
| 4 | **Overlap** | Verify that multiple manual executions can run concurrently for the same schedule |
| 5 | **MultiStep** | Create a schedule with multiple sequential steps and verify they execute in order |
| 6 | **Parallel** | Create a complex 10-step schedule with parallel imports, sequential syncs, parallel exports (requires 4 Connected Systems from Scenario-001) |
| 7 | **Pause** | Pause synchronisation (#1619): a Schedule that falls due is recorded as **Skipped** with no steps and no Activities and its next run time advances; two Run Profile requests are refused with `409` and counted on one `RefuseRun` Activity; the same request with `-RunWhilePaused` completes and its Activity records the pause; after the resume there is one Pause and one Resume Activity and the Schedule runs normally |

**Script**: `test/integration/scenarios/Invoke-Scenario-006-SchedulerService.ps1`

**Execution Model**:

```powershell
# Run all tests
./Invoke-Scenario-006-SchedulerService.ps1 -Step All

# Individual steps
./Invoke-Scenario-006-SchedulerService.ps1 -Step Create
./Invoke-Scenario-006-SchedulerService.ps1 -Step ManualTrigger
./Invoke-Scenario-006-SchedulerService.ps1 -Step AutoTrigger
./Invoke-Scenario-006-SchedulerService.ps1 -Step Overlap
./Invoke-Scenario-006-SchedulerService.ps1 -Step MultiStep
./Invoke-Scenario-006-SchedulerService.ps1 -Step Parallel
./Invoke-Scenario-006-SchedulerService.ps1 -Step Pause
```

**Prerequisites**:
- **Requires 4 Connected Systems** - Run Scenario-001 setup first to create the full test infrastructure
- The extended Scenario-001 setup creates: HR CSV, Training CSV, Samba AD, Cross-Domain CSV
- Example: `./Run-IntegrationTests.ps1 -Scenario Scenario-001-HRToIdentityDirectory -Step Joiner` then run Scenario-006

**Parallel Step Schedule Structure** (14 steps across 9 unique step indices):
```
Step 0 [PARALLEL x4]: Full Import HR + Full Import Training + Full Import Cross-Domain + Full Import AD
Step 1 [SEQUENTIAL]:  Full Sync HR
Step 2 [SEQUENTIAL]:  Full Sync Training
Step 3 [SEQUENTIAL]:  Full Sync Cross-Domain
Step 4 [SEQUENTIAL]:  Full Sync AD
Step 5 [PARALLEL x2]: Export AD + Export Cross-Domain
Step 6 [PARALLEL x2]: Delta Import AD + Full Import Cross-Domain
Step 7 [SEQUENTIAL]:  Delta Sync Cross-Domain
Step 8 [SEQUENTIAL]:  Delta Sync AD
```

**Parallel Timing Validation**: Test 6 (Parallel) validates that parallel step groups actually execute concurrently by checking for overlapping time ranges in the execution detail API response. This uses the `Assert-ParallelExecutionTiming` helper function.

**Notes**:
- This scenario does not use the Template parameter (template-irrelevant)
- Accepts `-ExportConcurrency` and `-MaxExportParallelism` parameters for export performance tuning
- The Parallel step test requires all 4 Connected Systems; skipped if missing
- The AutoTrigger test is excluded from "All" runs due to timing dependencies; run explicitly with `-Step AutoTrigger`
- The Pause test is part of "All" and runs last. It waits on the Scheduler twice (a due Schedule being skipped, then one running after the resume), each for up to `-WaitSeconds` plus 60 seconds, which covers a minute boundary and the 30-second poll with margin, so it adds two to four minutes. A pause is JIM-wide and never lifts itself, so the step resumes synchronisation in a `finally` block (`Resume-SynchronisationIfPaused` in `utils/Test-Helpers.ps1`); any scenario that pauses must do the same

---

#### Scenario 007: Clear Connected System Objects

**Purpose**: Validate the Clear Connected System Objects feature, which removes all CSOs from a Connected System's connector space, with optional preservation of change history.

**Concept**: Administrators occasionally need to wipe a connector space to start over (recovering from bad data, migrating ownership, resetting a test environment). The clear operation supports two modes: discard change history entirely, or preserve it for audit purposes while still removing the live CSOs.

**Systems**:
- Source: CSV (HR system)
- Target: Panoply AD (or OpenLDAP)

**Test Steps** (executed sequentially):

| Step | Test Case | Description |
|------|-----------|-------------|
| 1 | **DeleteHistory** | Import CSV data to create CSOs with change history, then clear the connector space with `deleteChangeHistory=true` (default). Asserts CSOs are gone (re-import shows all new adds) and `changeRecordCount=0`. |
| 2 | **KeepHistory** | Re-import to recreate CSOs and change history, then clear with `-KeepChangeHistory`. Asserts CSOs are gone but `changeRecordCount > 0` so audit data is preserved. |
| 3 | **EdgeCases** | Clearing an already-empty connector space succeeds without error; clearing one Connected System does not affect CSOs in another. |
| 4 | **StrandedSweep** | A clear followed by a re-import with one employee missing: the stranded-value sweep stays armed through a Full Synchronisation run before any re-import, is refused while the shortfall exceeds `Sync.PostClearReconciliation.MaxMissingPercent`, then executes and leaves the departed employee's Metaverse Object pending deletion under its Deletion Rule. |
| 5 | **PauseAndClear** | Clear with `-PauseSynchronisation -PauseReason` (#1619): the response reports the pause and the state is paused; a Full Import without `-RunWhilePaused` is refused; with it, the import completes, its Activity records the pause and the cleared objects are re-created; then resume. The resume also sits in a `finally` block. |

**Script**: `test/integration/scenarios/Invoke-Scenario-007-ClearConnectedSystemObjects.ps1`

**Execution Model**:

```powershell
# Individual steps
./Invoke-Scenario-007-ClearConnectedSystemObjects.ps1 -Step DeleteHistory -Template Nano
./Invoke-Scenario-007-ClearConnectedSystemObjects.ps1 -Step KeepHistory -Template Nano
./Invoke-Scenario-007-ClearConnectedSystemObjects.ps1 -Step EdgeCases -Template Nano
./Invoke-Scenario-007-ClearConnectedSystemObjects.ps1 -Step StrandedSweep -Template Nano
./Invoke-Scenario-007-ClearConnectedSystemObjects.ps1 -Step PauseAndClear -Template Nano

# Run all steps sequentially
./Invoke-Scenario-007-ClearConnectedSystemObjects.ps1 -Step All -Template Nano
```

---

### Phase 1 (Supported) - Entitlement Management Scenarios

These scenarios test group management capabilities - a core ILM function where the system manages group memberships based on identity attributes.

Two further entitlement scenarios are designed but **deferred**, both blocked on the same prerequisite: **Internally-managed MVOs** (Metaverse Objects created within JIM rather than imported from a Connected System). No scenario numbers are assigned; each will be allocated when work begins.

- **Entitlement Management - JIM to AD** ⏸️: JIM as the authoritative source for role-based groups (department/company/job-title), provisioning them to AD with membership derived from person attributes and correcting drift. Needs Internal MVO support to create the groups inside JIM.
- **Entitlement Management - Convert AD Group Authority to JIM** ⏸️: import existing AD groups, then mark them JIM-authoritative (Internal origin) so JIM overwrites subsequent direct-AD changes. Needs the same Internal MVO support to flip imported groups to Internal origin.

---

#### Scenario 008: Entitlement Management - Cross-domain Entitlement Synchronisation

**Purpose**: Validate synchronising entitlement groups between two AD domains, with one domain authoritative for groups.

**Concept**: In multi-domain environments, groups may need to be replicated across domains. This scenario tests importing groups from AD1 (authoritative) and exporting them to AD2, ensuring AD2 groups mirror AD1.

**Systems**:
- Source: Panoply APAC (OU=Entitlements,OU=SourceCorp - authoritative for groups)
- Target: Panoply EMEA (OU=Entitlements,OU=TargetCorp - replica of source groups)

**Important**: Each domain uses dedicated OUs to avoid conflicts with other scenarios.

**Test Steps** (executed sequentially):

| Step | Test Case | Description |
|------|-----------|-------------|
| 1 | **InitialSync** | Groups and membership imported from AD1 -> provisioned to AD2 |
| 2 | **ForwardSync** | Group membership changed in AD1 -> changes flow to AD2 |
| 3 | **DetectDrift** | Admin manually modifies group in AD2 -> JIM detects drift |
| 4 | **ReassertState** | JIM reasserts AD1 membership to AD2, overwriting AD2 changes |
| 5 | **NewGroup** | New group created in AD1 -> provisioned to AD2 |
| 6 | **DeleteGroup** | Group deleted from AD1 -> deleted from AD2 |
| 7 | **LeaverCohort** | *(OpenLDAP only; skipped with a message on Samba AD)* Date-driven leaver deprovisioning at scale via the Temporal Scope Reconciler; see [LeaverCohort details](#leavercohort-temporal-scope-reconciliation-at-scale-908) below |
| 8 | **ImportRuleChange** | An Attribute Flow added to the Source user import Synchronisation Rule is recorded as awaiting synchronisation for the user Object Type only, and one Delta Synchronisation with no import applies it to every user; removing it is applied the same way; see [ImportRuleChange details](#importrulechange-an-import-rule-change-applied-by-a-delta-synchronisation-2615) below |

**Diagnostic step** (runs a partial pipeline; does not participate in `-Step All`):

| Step | Action |
|------|--------|
| **ImportToMV** | Imports from Source AD and projects to the metaverse, stopping before the export. Lets you inspect MVO state before downstream propagation. |

**Script**: `test/integration/scenarios/Invoke-Scenario-008-CrossDomainEntitlementSync.ps1`

**Execution Model**:

```powershell
# Individual steps
./Invoke-Scenario-008-CrossDomainEntitlementSync.ps1 -Step InitialSync -Template Small
./Invoke-Scenario-008-CrossDomainEntitlementSync.ps1 -Step ForwardSync -Template Small
./Invoke-Scenario-008-CrossDomainEntitlementSync.ps1 -Step DetectDrift -Template Small
./Invoke-Scenario-008-CrossDomainEntitlementSync.ps1 -Step ReassertState -Template Small
./Invoke-Scenario-008-CrossDomainEntitlementSync.ps1 -Step NewGroup -Template Small
./Invoke-Scenario-008-CrossDomainEntitlementSync.ps1 -Step DeleteGroup -Template Small
./Invoke-Scenario-008-CrossDomainEntitlementSync.ps1 -Step LeaverCohort -Template Small   # OpenLDAP runs only; skipped on Samba AD
./Invoke-Scenario-008-CrossDomainEntitlementSync.ps1 -Step ImportRuleChange -Template Medium   # Medium or above, so the users span more than one synchronisation page

# Run all steps sequentially
./Invoke-Scenario-008-CrossDomainEntitlementSync.ps1 -Step All -Template Small

# LeaverCohort via the runner (OpenLDAP; any template, including the long-tail Scale templates)
./test/integration/Run-IntegrationTests.ps1 -Scenario "Scenario-008-CrossDomainEntitlementSync" -Step LeaverCohort -DirectoryType OpenLDAP
```

##### LeaverCohort: Temporal Scope Reconciliation at Scale (#908)

The **LeaverCohort** step (issue [#908](https://github.com/TetronIO/JIM/issues/908)) exercises the Temporal Scope Reconciler ([#892](https://github.com/TetronIO/JIM/issues/892)) against reference-heavy, burst-shaped leaver deprovisioning at whatever scale the template provides. It is the scale companion to the Nano-scale relative-date scoping scenarios: Scenario 012 covers the inbound lane and Scenario 013 the outbound lane, each with a handful of fixed users, while this step drives the same machinery through a cohort of users and their group memberships. It is appended after `DeleteGroup` in the `-Step All` sequence.

**OpenLDAP only.** The step needs a DateTime-typed source attribute to carry the relative-date scoping criterion. The OpenLDAP image's JIM schema extension defines `jimPerson` (SUP inetOrgPerson STRUCTURAL) with `jimEmployeeEndDate` (Generalized Time) and `jimLeaverCohort` (a Boolean cohort marker). Samba AD has no equivalent writable Generalized-Time attribute, so on Samba AD runs the step is skipped with a message. Run it with `-DirectoryType OpenLDAP` using any template, including the long-tail Scale templates (which are Scenario 008 + OpenLDAP only).

**Population changes**: Scenario 008 OpenLDAP users are created as `jimPerson` with a fixed far-future `jimEmployeeEndDate` (`20991231235959Z`). Roughly 1% of users (minimum 1, capped at 10,000) are marked `jimLeaverCohort=TRUE`; the cohort is spread across the user index space and never includes a group's initial member, so no group can be emptied by the cohort's removal (`groupOfNames` requires at least one member value). The cohort choice lives in the directory itself, so snapshot images stay self-describing.

**Setup changes**:

- The Source user import rule gains a scoping criteria group `jimEmployeeEndDate >= now` (relative: Hours/0/FromNow) with `InboundOutOfScopeAction=Disconnect`.
- The User Metaverse Object Type gains a `WhenAuthoritativeSourceDisconnected` deletion rule (Source system trigger, zero grace period), mirroring the existing Group rule.
- The built-in "Temporal Scope Reconciliation" schedule is disabled at setup so it can only be triggered manually by the step (the same pattern Scenarios 012 and 013 use).

**Step flow**:

1. Discover the cohort via LDAP (`jimLeaverCohort=TRUE`).
2. Restamp the cohort's `jimEmployeeEndDate` to now + `-LeaverWindowSeconds` (default 180) via one batched `ldapmodify`.
3. Delta import + delta sync on Source: proves the hot path sees the new dates while they are still in scope (asserts zero disconnections).
4. Wait for the wall clock to pass the boundary.
5. Negative control: a delta sync with no data changes must deprovision nothing (it selects only changed objects; a full sync would not miss the transition, since it evaluates every object).
6. Manually trigger the built-in reconciler schedule, which flags the whole cohort in one sweep.
7. A delta sync then selects the flagged cohort and disconnects exactly it (asserts `DisconnectedOutOfScope` equals the cohort size); the User deletion rule deletes the Metaverse Objects, and Target deprovisioning plus group membership removals are exported.
8. Assertions: cohort accounts are removed from the Target directory; per-group Target member sets equal the Source member sets minus the cohort (compared by uid; full verification when the template has 150 or fewer groups, sampled otherwise); Source groups are untouched; no unresolved references; no `[ERR]` lines.

**Design constraint**: the membership removals must be JIM-driven. OpenLDAP has no referential-integrity overlay in this stack, so deleting a Target account never strips member values; any removal observed in Target groups can only have come from JIM's export path.

**Step-specific parameter**: `-LeaverWindowSeconds <int>` (default 180) sets how far in the future the cohort's end dates are placed, i.e. the margin the pre-boundary delta cycle must complete within. Raise it on slow hosts if that cycle overruns before the boundary is crossed.

##### ImportRuleChange: An Import Rule Change Applied by a Delta Synchronisation (#2615)

The **ImportRuleChange** step (issue [#2615](https://github.com/TetronIO/JIM/issues/2615)) proves that saving a change to an import Synchronisation Rule reaches objects that already exist at the Connected System's next Delta Synchronisation, without a Full Synchronisation and without any change in Source. It is the last step in the `-Step All` sequence, after `LeaverCohort`, so it cannot leave a change awaiting synchronisation ahead of that step's negative control (a Delta Synchronisation with no data changes must process only changed objects). Run it at Medium or above: the worker synchronises in pages (500 users by default), and a template that fits one page does not exercise the code between them. The step prints a warning when it is run at a smaller template. Under `-Step All` it is left out at the Scale templates, where its two Delta Synchronisations each process every user and add nothing those runs measure; ask for it by name to run it there.

**Probe**: a constant Attribute Flow (`Office = "ImportRuleChange"`) on the Source user import rule. No other mapping in the scenario reads or writes the Metaverse `Office` attribute, so the change moves every user's Metaverse value without touching Source and gives Target nothing to export.

**Step flow**:

1. Baseline: remove a probe Attribute Flow an earlier run left behind, apply anything already awaiting synchronisation, and assert nothing is awaiting and no user has the value.
2. Save the Attribute Flow. The save response, the Connected System (`Get-JIMConnectedSystem`, `ConfigurationDrift.AwaitingSynchronisation`) and the Synchronisation Rule (`Get-JIMSyncRule`, `AwaitingSynchronisationChangeCount`) must all show the user Object Type awaiting synchronisation, and the group Object Type not.
3. Run the Source Delta Synchronisation on its own, with no import. The Activity must succeed and list the user Object Type, with the change applied, in `ConfigurationChangeSynchronisations`; it must have processed at least every Source user (`ObjectsProcessed`) but not every group.
4. Every joined user has the value (counted across the whole Metaverse, so users on every synchronisation page are covered), and the two ends of the Metaverse's creation order are read in full to check the value and the contributing Synchronisation Rule. Nothing is awaiting synchronisation afterwards.
5. Remove the Attribute Flow (in a `finally`, so a failed assertion still restores the rule). The removal is awaiting synchronisation for the user Object Type again, a second Delta Synchronisation applies it the same way, no user has the value, and nothing is awaiting synchronisation.

**Idempotent**: a repeat of the step, or one that follows an interrupted run, starts by removing the leftover Attribute Flow and applying whatever is awaiting synchronisation.

**Expected counts**: the users expected to carry the value are Source's user Connected System Objects less those not joined, which is how the users `LeaverCohort` leaves out of scope in Source are left out. The step reports the Pending Exports the first run staged; none are expected, and a non-zero count is shown in yellow rather than failing the step.

---

#### Scenario 009: Partition-Scoped Import Run Profiles

**Purpose**: Validate that partition-scoped import Run Profiles correctly filter to a specified partition, and that unscoped import Run Profiles import from all selected partitions.

**Concept**: A Connected System may expose multiple partitions (e.g. an OpenLDAP server with two suffixes, or an AD forest with multiple domains). Administrators should be able to define a Full Import Run Profile that targets just one partition rather than the whole Connected System. This scenario verifies both the scoped and unscoped code paths, and that the two are consistent.

**Systems**:
- Samba AD (single domain partition) -> scoped and unscoped imports return the same data, proving the scoped code path does not regress single-partition behaviour
- OpenLDAP (two suffixes: Yellowstone + Glitterband) -> true partition filtering is tested; scoped imports to each partition return only that partition's users, while the unscoped import returns users from both

**Test Steps** (executed sequentially):

| Step | Test Case | Description |
|------|-----------|-------------|
| 1 | **ScopedImport** | Full Import scoped to the primary partition -> only that partition's objects are imported |
| 2 | **ScopedImport2** | (OpenLDAP only) Full Import scoped to the second partition -> only that partition's objects are imported |
| 3 | **UnscopedImport** | Full Import without `PartitionId` -> imports from all selected partitions |
| 4 | **Comparison** | Verify counts are consistent (scoped subsets sum to unscoped total) |
| 5 | **DeltaBaseline** | Both Delta Import Run Profiles read changes with no warning: each partition has a watermark from its Full Import |
| 6 | **CrossPartitionDelta** | Change users in each partition; Delta Import (Scoped) imports only the first partition's changes, then Delta Import (Scoped - Second) imports the second's (the #2715 regression) |
| 7 | **ScopedFullThenDelta** | (two partitions) Change users in the second partition; Full Import (Scoped); the second partition's Delta Import still imports them |
| 8 | **UnscopedDelta** | Change users in each partition; Delta Import (Unscoped) imports both, with an `importReadRange` point per partition; the scoped Delta Imports then import nothing |
| 9 | **PartitionDeletion** | (two partitions) Delete a user in the second partition; only the second partition's Delta Import marks it deleted |
| 10 | **ReselectedPartition** | (two partitions) Deselect and reselect the second partition; Delta Import (Unscoped) reads every object instead, warns naming that partition and deletes nothing; the second partition's Delta Import then reads changes again |
| 11 | **UnscopedCreatedDeletion** | (every directory type, #2723) Add a user to each partition; Full Import (Unscoped) imports them, and each partition's `Get-JIMConnectedSystemObject -Count -PartitionId` grows by exactly its own user; delete them in the directory; Full Import (Scoped) marks only its own partition's user deleted, then Full Import (Scoped - Second) the other |

Every run a Delta Import step makes is checked against the partition watermarks JIM holds before and after it (`Get-JIMConnectedSystemPartition`'s `deltaImportWatermark`, and the Activity's `importPartitionWatermarksFrom` / `To`): it starts each partition it reads from that partition's watermark, records one for each, and leaves every other partition's exactly as it was. Each step also names exactly which objects it expects updated or deleted, and requires nothing read unchanged, so a Delta Import that read too much or too little fails. The Delta Import Run Profiles read three objects per page and each step changes four users per partition, so on OpenLDAP and 389 Directory Server every change read crosses a Connector page boundary, at any template: there the scenario adds five users of its own to each partition for these steps. (Samba AD is read unpaged, so its reads come back in one page whatever the page size; a full read of OpenLDAP or 389 Directory Server drains its LDAP pages within one Connector call, as it always has.) Samba AD and the Active Directory lab have one domain partition, so they run DeltaBaseline, CrossPartitionDelta and UnscopedDelta, with Delta Import (Unscoped) as the second Run Profile: both read the one partition and share its watermark, which exercises the Update Sequence Number path.

UnscopedCreatedDeletion runs last, on every directory type, and proves that a Connected System Object is recorded in the partition it is in rather than the one its first import's Run Profile targeted (#2723): an object an unscoped run created used to be recorded in no partition, so no partition-scoped run counted it or detected its deletion. The count assertion compares each partition's count before and after Full Import (Unscoped), because the count includes obsolete objects (PartitionDeletion leaves one). On Samba AD and the Active Directory lab it adds one user to `OU=TestUsers` and runs the one scoped Full Import. Run on its own, like a Delta Import step, it first runs the scoped Full Imports, so every object it did not add is already in its partition.

**Script**: `test/integration/scenarios/Invoke-Scenario-009-PartitionScopedImports.ps1`

**Execution Model**:

```powershell
# Individual steps
./Invoke-Scenario-009-PartitionScopedImports.ps1 -Step ScopedImport
./Invoke-Scenario-009-PartitionScopedImports.ps1 -Step UnscopedImport
./Invoke-Scenario-009-PartitionScopedImports.ps1 -Step Comparison
./Invoke-Scenario-009-PartitionScopedImports.ps1 -Step CrossPartitionDelta   # runs the scoped Full Imports first
./Invoke-Scenario-009-PartitionScopedImports.ps1 -Step UnscopedCreatedDeletion   # likewise

# Run all steps sequentially
./Invoke-Scenario-009-PartitionScopedImports.ps1 -Step All
```

> **Note**: Micro is enough to iterate; sign off a change to imports or the LDAP Connector at Medium or above, where the Full Synchronisation crosses a page boundary too.

---

#### Scenario 010: Synchronisation Rule Scoping Behaviour

**Purpose**: Validate the full Synchronisation Rule scoping transition matrix end-to-end: what JIM does when an object enters scope, stays in scope while attributes change, and leaves scope, on both the inbound (Import rule) and outbound (Export rule) sides; plus the cross-system inline cascade and round-trip persistence of common criteria operators.

**Systems**:
- Source: CSV (HR system, File connector)
- Target: Panoply AD (or OpenLDAP)

Both Connected Systems are built from scratch by `Setup-Scenario-010.ps1`; the scenario is independent of Scenario 001's larger HR + Training fixture.

**Test Steps** (executed sequentially by `-Step All`):

| Step | Test Case | Description |
|------|-----------|-------------|
| 1 | **InboundEnterScope** | New CSO matching `department=Finance` projects an MVO |
| 2 | **InboundInScopeUpdate** | In-scope CSO update flows the title change to the MVO |
| 3 | **InboundExitDisconnect** | CSO moves to `Sales` with `InboundOutOfScopeAction=Disconnect` -> `DisconnectedOutOfScope` RPEI, join broken |
| 4 | **InboundExitRemainJoined** | Same exit with `RemainJoined` -> `OutOfScopeRetainJoin` RPEI, join preserved, no Attribute Flow |
| 5 | **OutboundEnterScope** | In-scope MVO provisions a CSO in the target directory |
| 6 | **OutboundExitDisconnect** | MVO leaves scope with `OutboundDeprovisionAction=Disconnect` -> target row preserved, no PendingExport queued |
| 7 | **OutboundExitDelete** | MVO leaves scope with `Delete` -> Deprovisioned RPEI on next Export run, target row removed |
| 8 | **CrossSystemCascade** | `EvaluateOutOfScopeExportsAsync` runs inline during sync -> Delete PendingExport queued immediately, before any Export run |
| 9 | **CriteriaOperators** | Round-trip persistence of text `Equals`/`StartsWith`/`Contains` criteria in a single `All` group via the public API |
| 10 | **ExpressionCriterion** | The import rule scopes on `Lower(Trim(cs["department"]))` starts with `fin`: `Finance` and ` FINANCE ` are joined, `Facilities` is not, and each object's scope explanation shows the computed value and the input it read |
| 11 | **ConfigurationTests** | Two Scope configuration test cases pass under `-FailOnUnsuccessful`; a criterion change that breaks them is refused (409), saved with `-SaveAnyway`, and Configuration History names the cases saved past |
| 12 | **ExportCoverage** | OpenLDAP only, runs last (#3170). An export rule's Deprovisioning Action applies only to accounts the rule manages or has covered. An account an import rule joined for a person never in the rule's scope is left alone (no Pending Export, no deprovisioning outcome, join kept, and never deleted from the directory when the person's Metaverse Object is deleted); a covered account is deleted under `Delete`; under `Disconnect` an enabled import rule that still has the account in scope keeps the join (`ExportJoinKept`, nothing exported) and a disabled one does not. `exportRuleRelationships` reads `Manages`, `Covers` and `NeverCovered` |

**Script**: `test/integration/scenarios/Invoke-Scenario-010-SyncRuleScoping.ps1`

**Execution Model**:

```powershell
# Run all 9 sub-tests in order (default)
./Invoke-Scenario-010-SyncRuleScoping.ps1 -Step All

# Run a single sub-test (useful for debugging a specific transition)
./Invoke-Scenario-010-SyncRuleScoping.ps1 -Step OutboundExitDelete
./Invoke-Scenario-010-SyncRuleScoping.ps1 -Step CrossSystemCascade
```

The three cascade sub-tests (6, 7, 8) each run against a freshly-reset JIM instance (via `Reset-JIMSystem` + re-running `Setup-Scenario-010`) so the assertions are not polluted by intermediate state from the inbound block. The reset is the production-realistic Export -> confirming Import -> next Sync loop.

**Scope deliberately omitted from this scenario** (tracked separately):
- Evaluation of `NotEquals` and comparison operators (`GreaterThan`, `LessThan`, `GreaterThanOrEquals`, `LessThanOrEquals`)
- Non-text attribute types in criteria (Number, LongNumber, DateTime, Boolean, Guid)
- `Any` (OR) group type and nested groups with mixed All/Any logic
- `CaseSensitive=false` text comparison
- Missing/null attribute value handling in criteria evaluation

These belong in a dedicated scoping evaluation matrix scenario rather than expanding this one, which is intentionally kept fast and shaped to cover the *transition matrix* most ILM deployments will configure.

The dedicated scoping evaluation matrix scenario is Scenario 011 (below).

---

#### Scenario 011: Scoping Criteria Evaluation Matrix

**Purpose**: Exercise the full operator x value-type x group-structure evaluation matrix that `SyncRuleScopingCriteria` exposes, complementing Scenario 010 which covers the lifecycle action matrix on a single operator. Designed as the natural place to catch regressions in `ScopingEvaluationServer` and the scoping API surface as new operators or value carriers are added.

**Systems**:
- File connector with column-based object-type discovery (one CSO type per matrix cell).
- No LDAP step; the matrix is template-independent and DirectoryConfig-agnostic.

**Three coverage tiers** (PRD: [engineering/prd/done/PRD_SCOPING_CRITERIA_EVALUATION_MATRIX.md](prd/done/PRD_SCOPING_CRITERIA_EVALUATION_MATRIX.md)):

| Tier | Selector | Cells (approx) | Target | Purpose |
|------|----------|----------------|--------|---------|
| Quick | `-Quick` | ~12 | < 90s | Fast PR feedback. One cell per `SearchComparisonType` operator. |
| Default | *(no flag)* | ~41 | < 5 min | Every applicable `(operator x value-type)` pair with text `CaseSensitive` variants, plus at least one `All`/`Any`/nested group representative. |
| Exhaustive | `-Exhaustive` | ~152 | < 10 min | Full Cartesian on `(operator x value-type x group-structure)`. Reserved for pre-release runs and post-evaluator-refactor verification. |

**Script**: `test/integration/scenarios/Invoke-Scenario-011-ScopingCriteriaMatrix.ps1`

**Manifest**: `test/integration/scenarios/data/scoping-criteria-matrix.json` (generated by `Build-ScopingCriteriaMatrix.ps1`; canonical artifact, do not edit by hand).

**Architecture (Option 1: per-cell CSO types under batched sync)**:

1. The seed CSV is fanned out so each cell has its own copy of the 15-row seed, tagged with a unique `ObjectType` column value.
2. The file connector's column-based object-type discovery creates one CSO type per cell.
3. The scenario creates one MV object type per cell so per-cell projection sets can be read back by type.
4. The scenario creates one inbound Synchronisation Rule per cell with its scoping criteria attached.
5. **One** Full Import run evaluates every rule against the seed (the worker's `EvaluateProjection` runs once per CSO; because each rule's source CSO type is unique to that cell, the `FirstOrDefault` contest is uncontested).
6. Per-cell assertions query MVOs by their dedicated MV type Id and compare the `EmployeeId` set to the manifest's expected list.

The batched approach is what makes Exhaustive fit inside its wall-clock budget; per-cell sync would be ~30 min for the same coverage.

**Execution Model**:

```powershell
# Default tier (~5 min)
./test/integration/Run-IntegrationTests.ps1 -Scenario Scenario-011-ScopingCriteriaMatrix

# Quick tier for PR feedback (~90s)
./test/integration/Run-IntegrationTests.ps1 -Scenario Scenario-011-ScopingCriteriaMatrix -Quick

# Exhaustive tier for pre-release (~10 min)
./test/integration/Run-IntegrationTests.ps1 -Scenario Scenario-011-ScopingCriteriaMatrix -Exhaustive

# Filter to a single operator across the chosen tier
./test/integration/Run-IntegrationTests.ps1 -Scenario Scenario-011-ScopingCriteriaMatrix -OperatorFilter NotEquals

# Filter to a single fully-qualified cell name (debug-friendly)
./test/integration/Run-IntegrationTests.ps1 -Scenario Scenario-011-ScopingCriteriaMatrix -Step Text.Equals.Single.CS

# Skip the API negative-cell probes (saves a few seconds; useful in CI noise reduction)
./test/integration/Run-IntegrationTests.ps1 -Scenario Scenario-011-ScopingCriteriaMatrix -IncludeNegativeCells:$false
```

**Sub-tests** (in order):

| Phase | Test Case | Description |
|-------|-----------|-------------|
| 1 | **Round-trip persistence** | One criterion per value-carrier type (Text, Number, LongNumber, DateTime, Boolean, Guid) configured via the API; read back via the group endpoint to verify every typed field round-trips intact. Runs in every tier. |
| 2 | **Negative-cell probes** | Three or more semantically-invalid `(operator, value-type)` combinations (e.g. `Contains` on Boolean, `GreaterThan` on Guid). Observed API status recorded; informational only - the current evaluator silently returns false rather than 400-ing, which is a known SHOULD. Skip with `-IncludeNegativeCells:$false`. |
| 3 | **Matrix cells** | Every cell in the selected tier runs as its own pass/fail assertion. Per-cell expected `EmployeeId` set is pre-computed in the manifest using the same null-handling and case-folding logic as `ScopingEvaluationServer`. |

**Teardown**: A single `Reset-JIMSystem -Force` at scenario end wipes every sandbox object type, attribute, Synchronisation Rule, and projected MVO so the host is left re-runnable.

---

#### Scenario 012: Relative-Date Inbound Scoping

**Purpose**: Exercise relative-date scoping criteria on an inbound (Import) Synchronisation Rule end-to-end. The rule scopes the "currently-employed" window (`employeeStartDate <= now` and `employeeEndDate >= now`), so a user is in scope only while currently employed: date-driven joiner provisioning and leaver deprovisioning. Crucially, it also proves the criterion is re-resolved against the wall clock on every run, not frozen at rule-creation time; unit tests (which inject "now") cannot prove this against the live `DateTime.UtcNow` path.

**Systems**:
- Source: CSV (HR system, File connector)
- No directory target; metaverse-only by design. Projection is "provisioned" and last-connector deletion is "deprovisioned"; the cross-system Delete cascade to a target directory is covered by Scenario 010, and the scale variant is covered by Scenario 008's `LeaverCohort` step.

The scenario seeds its own fixed test users positioned relative to "now" and ignores the template.

**Test Steps** (executed sequentially):

| Step | Test Case | Description |
|------|-----------|-------------|
| 1 | **InitialScopeWindow** | Seeds a joiner (start date in the future), a leaver (end date in the future) and an always-employed control -> the joiner is out of scope (no Metaverse Object) while the leaver and control are in scope (projected) |
| 2 | **JoinerProvisionedOnStartDate** | The joiner's start date moves into the past -> the same rule now places them in scope, projecting a Metaverse Object: date-driven provisioning |
| 3 | **LeaverDeprovisionedOnEndDate** | The leaver's end date moves into the past -> out of scope; with `InboundOutOfScopeAction=Disconnect` the CSO is disconnected and the User type's default `WhenLastConnectorDisconnected` deletion rule removes the orphaned Metaverse Object: date-driven deprovisioning |
| 4 | **ReEvaluatedEachRun** | A user's end date is a fixed instant a few seconds in the future; sync (in scope), wait past that instant, sync again with no data changes -> the same data falls out of scope purely because "now" advanced |

**Script**: `test/integration/scenarios/Invoke-Scenario-012-RelativeDateScoping.ps1`

**Execution Model**:

```powershell
# Run all steps sequentially (default)
./Invoke-Scenario-012-RelativeDateScoping.ps1 -Step All -ApiKey "jim_..."

# Individual steps
./Invoke-Scenario-012-RelativeDateScoping.ps1 -Step ReEvaluatedEachRun -ApiKey "jim_..."
```

**Step-specific parameter**: `-WindowSeconds <int>` (default 90) sets how far in the future the `ReEvaluatedEachRun` user's end date is placed; raise it on a slow host if the first import + sync does not complete within the window.

---

#### Scenario 013: Relative-Date Outbound Scoping

**Purpose**: Exercise a relative-date scoping criterion on an outbound (Export) Synchronisation Rule and prove the Temporal Scope Reconciler's outbound lane ([#892](https://github.com/TetronIO/JIM/issues/892)). The export rule holds downstream provisioning until the joiner's start date arrives (`Employee Start Date <= now`). The inbound rule is deliberately unscoped, so the Metaverse Object persists throughout; only the export scope flips as "now" advances, pinning any downstream change on the outbound reconciler lane and nothing else.

**Systems**:
- Source: CSV (HR system, File connector)
- Target: File connector (a header-only CSV the connector appends to); no directory container, so the test stays fast and free of directory flakiness, mirroring Scenario 012

The scenario seeds its own fixed test users positioned relative to "now" and ignores the template.

**Test Steps** (executed sequentially):

| Step | Test Case | Description |
|------|-----------|-------------|
| 1 | **OutboundInitialScope** | Seeds a control (start date in the past) and a joiner (start date a fixed instant a few seconds in the future). Both project Metaverse Objects (inbound is unscoped); the export rule provisions the control downstream but holds the joiner, so the target connector space has exactly one object |
| 2 | **ProvisionedOnSchedule** | After the wall clock passes the joiner's start instant, with no data changes: a plain sync provisions nothing new (the hot path never reconsiders an unchanged Metaverse Object); triggering the Temporal Scope Reconciler flags the joiner, the next sync provisions it downstream, and the exported row carries the joiner's Manager reference intact (proving reference attributes survive a reconciler-driven provision) |

**Script**: `test/integration/scenarios/Invoke-Scenario-013-RelativeDateOutboundScoping.ps1`

**Execution Model**:

```powershell
# Run all steps sequentially (default)
./Invoke-Scenario-013-RelativeDateOutboundScoping.ps1 -Step All -ApiKey "jim_..."

# Individual steps
./Invoke-Scenario-013-RelativeDateOutboundScoping.ps1 -Step ProvisionedOnSchedule -ApiKey "jim_..."
```

**Step-specific parameter**: `-WindowSeconds <int>` (default 120) sets how far in the future the joiner's start date is placed; raise it on a slow host if setup plus the first import + sync + export does not complete before the boundary is crossed.

---

#### Scenario 017: Initial Password Provisioning

**Status**: the credential chain (Tests 1-6 below) and the park-then-release loop added for #1697 are
implemented and passing on Samba AD. The scenario runs on Samba AD and the Active Directory lab only.

> **Setup recovers the directory hierarchy before asserting anything.** `Setup-Scenario-001.ps1` imports the hierarchy once and selects the Partition afterwards, and Containers are enumerated only for a Partition that is already selected, so a single import leaves none; it warns and carries on, and the failure resurfaces several steps later as an export refused with "selected partition(s) contain no enumerated containers". Step 2b of `Setup-Scenario-017.ps1` drives the sequence to completion instead (import, select the Partition, import again, select the Container) and throws on the spot if any stage fails. The ordering belongs to Setup-Scenario-001 and affects every scenario that composes it.
>
> **Setup also removes Scenario 001's `userAccountControl` Attribute Flow.** This scenario proves the configuration where the Initial Password alone owns the account's enabled state. Removing the flow is its choice, not something an Initial Password requires: since #2039 the two work together, JIM creating the account disabled on real Active Directory when an Initial Password follows and the confirming import holding the flow's value until the password is delivered, and Scenario 001 proves that on the Active Directory lab (`Setup-Scenario-001.ps1 -InitialPassword`). The flow still has to go here: with no flow, step 2 below (ACCOUNTDISABLE clear) is evidence that the password write landed, because nothing else enables the account. It is also what lets the Initial Password's expiry decide "Password never expires" for Scenario 020, which composes this setup with NeverExpires: with the flow kept, the delivery leaves that flag to the flow (#2159). Keeping the flow and EnableAccount together would not prove that: where a flow sets the enabled state, the flow decides it and EnableAccount does not apply (#2064).

**The chain, and why each link is needed:**

| Step | Assertion | Why it is not redundant |
|------|-----------|-------------------------|
| 1 | HR CSV, Metaverse, Create export to Samba AD | The Initial Password is set only on a Create export, so provisioning is what triggers the delivery |
| 2 | `pwdLastSet` is 0 and `ACCOUNTDISABLE` is clear | Active Directory refuses to enable an account holding no policy-compliant password, so the enabled state is independent evidence that the password write landed |
| 3 | Bind as the account holder with the Initial Password gives result 49, sub-code `773` | `773` is ERROR_PASSWORD_MUST_CHANGE: the credential is correct *and* the directory is insisting on a change. This is the scenario's central assertion |
| 4 | Bind with a deliberately wrong password gives result 49, sub-code `52e` | Without this contrast step 3 proves nothing. Both outcomes are result code 49, so a scenario that only checked "the bind failed" would pass just as happily against a password JIM never set |
| 5 | The account holder changes their own password, authenticating with the Initial Password | The flow a new starter is actually put through, and the only step proving the credential is *usable* rather than merely recognised. An administrative reset would prove nothing about it |
| 6 | Bind with the newly chosen password succeeds outright | The account is left usable, not stuck |
| 7 | JIM reports nothing parked and nothing expired | JIM's own record has to agree with the directory; a parked account is one the target refused |

**Why the password source is Static.** A generated password is produced at the moment it is set and stored nowhere, by design, so no test can ever bind with one. Static is the only source whose value the scenario can know. The delivery path it exercises (stage a Pending Initial Password on the Create export, then have the Password Delivery Service set it through the Connector's password channel) is the same one the generated sources use, so what is given up is the generator, not the mechanism.

**Delivery is queued, not synchronous with the export.** The Create export's Activity completing only means the account was written; the Password Delivery Service delivers the Initial Password within seconds afterwards, retried on the Connected System's own schedule if the first attempt does not land. The scenario waits for the queue to drain (30-second budget) before reading the account back, and asserts nothing was parked or expired in the process, the same shape Scenario 020 uses for its own delivery waits.

**The park-then-release loop, added ahead of the credential chain above (#1697).** Before the Directory Export, the Synchronisation Rule's Initial Password is deliberately set to a value the domain will refuse. A too-short static password alone will not reach the target for this: `Set-JIMSyncRuleInitialPassword` assesses a Static password against the policy JIM already discovered on the Connected System during Setup-Scenario-001's schema import, and refuses to save one that policy would reject outright (confirmed empirically: a six-character value is refused at save time, "This Connected System requires at least 7 characters", never reaching the directory). The scenario instead raises the domain's *real* minimum password length via `samba-tool domain passwordsettings set --min-pwd-length` before staging a password that clears JIM's now-stale cached policy but not the domain's raised one, modelling the day after an administrator tightens a real directory's policy and before JIM's next schema refresh notices. The export then genuinely parks every provisioned account, and the scenario asserts the parked count, the queue rows' `Origin`/`SyncRuleId`, and the target's own refusal message recorded against the rule. It then corrects the rule to the valid password and restores the domain's original minimum length.

**A password set on a parked account stands in for its Initial Password (#2160).** While the Initial Passwords are parked, the scenario sets a password on one parked account through `Set-JIMMetaverseObjectPassword -ConnectedSystemId`, with no enable choice and an expiry by the target's policy. That password replaces the parked Initial Password, so it is the account's first password and carries the rule's promises: the scenario asserts that the target's message names the stand-in and the enable, that nothing is left queued for the person, that the account is enabled (`ACCOUNTDISABLE` clear) and that it signs in with the administrator's password. The account is found as the only one in the container whose `pwdLastSet` is not 0, which also keeps it out of the credential chain's must-change search.

**The release loop, and the defect it found.** Correcting the rule releases the parked accounts to the Password Delivery Service (`InitialPasswordServer.ReleaseParkedForSyncRuleAsync`). When this loop was first written, only the portal's save path did that: the API-key-initiated overload of `ConnectedSystemServer.CreateOrUpdateSyncRuleAsync` used by the REST API, the PowerShell module and this scenario wrote the rule with no "read the previous configuration, then release if delivery changed" step, so every row stayed `Parked` after the corrected save. Both overloads now share one update-and-release step (`UpdateSyncRuleAndReleaseParkedInitialPasswordsAsync`), and the previous Initial Password settings are read before anything in the save can flush the tracked rule (#1712). The scenario asserts the release, and restores the domain's password policy in its `finally` block.

**Why Samba AD only.** "Must change at next sign-in" is an Active Directory behaviour with no portable equivalent; JIM reports it as an expiry downgrade on every other directory (`LdapConnectorPassword.BuildNonActiveDirectoryResult`). Step 3 would have nothing to bite on. Both `Setup-Scenario-017.ps1` and the scenario refuse to run against OpenLDAP rather than silently asserting less.

**`-Template` is ignored.** The scenario asserts against a single account; a larger template only lengthens the export. It always provisions at Micro.

**Bind classification** lives in `Get-LDAPBindOutcome` (`utils/LDAP-Helpers.ps1`), which maps Active Directory's bind sub-codes to names and is covered by `utils/LDAP-Helpers.Tests.ps1` using strings captured verbatim from a live domain controller. Anything unrecognised is reported as `Failed` rather than guessed at, so a new failure mode surfaces as a test failure instead of being folded into an existing category.

---

#### Scenario 020: Password Synchronisation

**Status**: authored against [#1119](https://github.com/TetronIO/JIM/issues/1119) Phase 6. Green against
Samba AD and OpenLDAP.

**Purpose**: prove the OUTBOUND half of Password Synchronisation end to end: a password handed to JIM (REST API, PowerShell, or the portal) is queued and delivered to the accounts an identity holds across its Connected Systems, by signing in to the directory with it. Inbound capture (a directory-side password change flowing back into JIM) is a separate capability, tracked under [#1625](https://github.com/TetronIO/JIM/issues/1625), and is not exercised here. Everything else in the outbound feature's coverage stops short of a directory: the unit tests assert against a mocked LDAP executor and an in-memory queue, so they prove JIM emits the right write and moves the right rows, and prove nothing about whether a directory accepts the result.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-020-PasswordSynchronisation.ps1` and `test/integration/Setup-Scenario-020.ps1`.

**The chain, and why each link is needed:**

| Test | Assertion | Why it is not redundant |
|------|-----------|-------------------------|
| 1 | All three accounts sign in with the Initial Password they were provisioned with | The baseline every later assertion is read against: each one is "the password changed *from this one*" |
| 2 | With Password Synchronisation configured but switched **off**, a change is still queued, reported as held, and counted as waiting rather than due | Requirement 2. A switched-off system accumulating rather than discarding is what makes it safe to switch one off for a maintenance window |
| 2 | Three changes for one person leave exactly one queued change | Only the newest password is ever sent; a second change replaces an undelivered first rather than queueing behind it |
| 3 | The directory still answers the old password, and refuses the queued one | Without this, "it was queued" says nothing about whether it was also delivered, which would make test 2 meaningless |
| 4 | Switching Password Synchronisation on delivers everything held, with no retry, run profile or restart | Requirement 3, and the half of the drain that a unit test cannot reach: it depends on a delivery pass being raised by the act of enabling |
| 4 | The account signs in with the queued password, and no longer with the one it had | Both halves needed: the first proves some password works, the second that it is JIM's |
| 5 | Of three coalesced passwords, the directory holds the **third**, not the first | A queue that coalesced to one row but kept the oldest would pass test 2's row count and fail the person |
| 6 | A change made while the system is enabled is delivered unaided | The ordinary path, which the accumulate-and-drain path could mask if it were the only one covered |
| 7 | Nothing parked, nothing expired, and nothing left waiting | A delivered change leaves nothing behind; a parked one is a directory refusal worth surfacing |
| 8 | No password value appears in any JIM log, and no queue response carries one | The invariant that lets JIM hold passwords at all. Swept from the containers' own logs, so it covers anything a library wrote on JIM's behalf |

**Directory selection is generic.** The account-name attribute, object class, and enabled-flag handling all come from `Get-DirectoryConfig` (`UserNameAttr`, `UserObjectClass`) rather than being hard-coded to Active Directory's `sAMAccountName`/`userAccountControl`. `Get-LDIFAccounts` parses whichever attribute is passed in and always exposes it under the fixed key `AccountName`, so the rest of the scenario is directory-agnostic. `Get-LDAPBindOutcome` (`utils/LDAP-Helpers.ps1`) gained a fallback for OpenLDAP's plain `ldap_bind: Invalid credentials` message, which carries none of Active Directory's hexadecimal sub-codes; covered by `utils/LDAP-Helpers.Tests.ps1`.

**OpenLDAP's shared snapshot seeds accounts this scenario never provisioned.** The "General" OpenLDAP snapshot (`jim-openldap:general-<template>`) carries baseline users alongside whatever a scenario provisions on top, unlike Samba AD's target directory, which starts empty. Account selection therefore walks the sorted candidate list and skips any entry with no backing Metaverse Object, rather than taking the first three matches and throwing on the first miss; the skipped accounts are logged by name.

**Test 8 (a parked change retried on demand) is Samba AD only.** It needs a password the directory genuinely refuses so there is something real to park and retry. The OpenLDAP lab container runs no password policy of any kind (no `ppolicy` overlay; confirmed by grepping `test/integration/docker/openldap/` and empirically: a six-character value that Samba AD refuses outright is accepted without complaint by the RFC 3062 Password Modify path there), so nothing sent to it is ever refused on length or content grounds. The test is skipped on OpenLDAP with an explicit note rather than weakened to something that would not prove the same thing; adding a password policy to the OpenLDAP test image was considered and rejected as materially bigger and riskier than this scenario's scope, given how sensitive that image's existing accesslog/MDB tuning already is (see the OpenLDAP notes in `test/CLAUDE.md`).

**Why the substrate is Scenario 017's.** The scenario needs accounts that are provisioned, enabled, and holding a password it knows, which is exactly what `Setup-Scenario-017.ps1` builds; `Setup-Scenario-020.ps1` composes it rather than rebuilding it, as Scenario 017 itself composes `Setup-Scenario-001.ps1`. It asks for one thing differently: `-ExpiryBehaviour NeverExpires` rather than must-change-at-next-sign-in. Active Directory answers a correct password on a must-change account with the same result code as a wrong one (49), distinguished only by a sub-code, and the synchronised password is meant to be the only variable under test.

**Test 6b (propagated passwords keep "Password never expires") is Active Directory and Samba AD only.** The substrate provisions with `NeverExpires` and no `userAccountControl` Attribute Flow, so the Initial Password sets `0x10000` on every account; every later password in the scenario is propagated (no accounts named), and a propagated password changes neither of the account's flags ([#2159](https://github.com/TetronIO/JIM/issues/2159)). The test reads `userAccountControl` as selected in Step 2 and again after Test 6, and fails unless the flag was there at provisioning and is still there. OpenLDAP has no per-account flag, so it is skipped there.

**Why the system starts switched off.** Configured-but-off is the harder half of the behaviour and the one with the worse failure mode, so the scenario starts there and enables the system partway through, making the drain a real one rather than a no-op. It is also how an administrator stages a configuration ahead of a change window (requirement 4).

**Runs on Samba AD or OpenLDAP.** On Samba AD, provisioning enables each account as its Initial Password lands, which is an Active Directory operation; OpenLDAP accounts have no disabled state to begin with, so there is nothing to enable and nothing that blocks signing in. The RFC 3062 Password Modify path JIM uses on OpenLDAP works over plain LDAP against the test container (no TLS required there); this was previously believed unexercisable and is not. `Setup-Scenario-017.ps1`'s guard is narrower than the whole scenario now: it only requires Samba AD when `-ExpiryBehaviour RequireChangeAtNextSignIn` is requested, which Setup-Scenario-020 never does (it asks for `NeverExpires`, for the reason above). `Run-IntegrationTests.ps1` skips only Scenario 017 on an OpenLDAP sweep now; Scenario 020 runs on both.

**`-Template` is ignored.** The scenario asserts against three accounts; a larger template only lengthens the export. It always provisions at Micro.

**It needs a reset between runs.** The scenario changes the passwords of the accounts it selects, and Test 1's baseline is "these accounts still sign in with the Initial Password they were provisioned with". A second run against the same directory therefore fails at Test 1, correctly: the accounts hold the passwords the previous run delivered. Run it through `Run-IntegrationTests.ps1` without `-SkipReset`, or wipe the directory's volumes, rather than re-running it in place. (Provisioning is what sets an Initial Password, and provisioning only happens on a Create export, so accounts that already exist do not get a fresh one.)

**Delivery is waited for, not polled into.** A delivery pass is raised the moment work is queued and the moment a system is enabled, so the scenario's 180-second bound is on a directory write and a queue read rather than on a poll interval. Exceeding it means delivery is not happening at all, and the failure prints the rows still queued with their status, held flag, attempt count and the target's own message.

---

#### Scenario 022: OpenLDAP Password Policy

**Status**: implemented and verified green against [#1702](https://github.com/TetronIO/JIM/issues/1702) Phase 6 (19 assertions, one Micro export; slapd 2.6.10 with `ppolicy.so` loaded from `/opt/bitnami/openldap/lib/openldap`). OpenLDAP only.

**Purpose**: prove that JIM reads the password policy an OpenLDAP directory publishes through the `ppolicy` overlay, and that the Initial Passwords it generates from that policy are ones the directory accepts (PRD Scenarios 1 and 2). The unit tests in `LdapConnectorPasswordPolicyTests` assert against a mocked LDAP executor, so they prove how JIM maps what a directory says and nothing about what a real overlay says or enforces. The fixture's minimum length (12) is above JIM's default, so a generator that ignored the discovered policy would park accounts here.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-022-OpenLdapPasswordPolicy.ps1`, `test/integration/Setup-Scenario-022.ps1` and `test/integration/Populate-OpenLDAP-Scenario-022.ps1`. The base image's `docker/openldap/scripts/01-add-second-suffix.sh` loads the `ppolicy` module and attaches an overlay with no default policy to both databases; the populate script is what gives the Yellowstone overlay something to enforce.

**The chain, and why each link is needed:**

| Test | Assertion | Why it is not redundant |
|------|-----------|-------------------------|
| 1 | The probe user's RFC 3062 change to a 5-character password is refused with a constraint violation (19) | The negative control. Without it, "nothing parked" in test 5 is compatible with an overlay that enforces nothing. Any other refusal (insufficient access, bad bind) is a fixture fault and stops the scenario regardless of `-ContinueOnError`, because nothing after it could then distinguish a satisfied policy from an absent one |
| 2 | A compliant change over the same channel succeeds, and the entry gains `pwdChangedTime` | The plan's "step 0 spike", recorded: the container takes an RFC 3062 operation from a non-root account over plain `ldap://`, which is the operation JIM's password channel uses on OpenLDAP. `pwdChangedTime` is the overlay's own stamp, so its appearance shows the write went through the overlay rather than round it |
| 3 | `Get-JIMConnectedSystemPasswordPolicy` reports minimum length 12, history 5, maximum age 90 days, null minimum age and character-class figures, `discoveryOutcome` Read, `policyOverrideSignal` CouldNotDetermine, `furtherChecksApply` false | PRD Scenario 1, value by value. CouldNotDetermine rather than Absent is the plan's decision 2: an empty `pwdPolicySubentry` probe is never "none", because the attribute is operational and may be hidden by access control. `furtherChecksApply` false is decision 3: `pwdCheckQuality` 2 alone flags nothing, only a named check module does |
| 4 | Scenario 001's import, synchronisation and export at Micro provision the accounts as the provisioner | The Initial Password is set only on a Create export, so provisioning is what drives the generated password into the overlay's quality check |
| 5 | Every provisioned entry carries `pwdChangedTime`, and JIM reports nothing parked and nothing expired | PRD Scenario 2. With test 1 and the non-root bind, a generated password under 12 characters would have been refused and parked; zero parked therefore means every one was long enough. `pwdChangedTime` on every entry is the directory's own record that each password reached the overlay |
| 6 | A `pwdPolicySubentry` placed on one entry turns `policyOverrideSignal` to Present after a schema refresh | The override probe is a subtree search for `(pwdPolicySubentry=*)`; this is the only way to see it answer "yes" against a real directory, and it also confirms a refresh re-reads the policy |

**Why JIM binds as a non-root provisioner.** `slapo-ppolicy(5)` exempts the rootdn from every check: a Connected System bound as `cn=admin` would have every password accepted whatever its length, and test 5 would prove nothing. `Populate-OpenLDAP-Scenario-022.ps1` creates `cn=jim-provisioner,dc=yellowstone,dc=local` (`organizationalRole` plus `simpleSecurityObject`) and prepends an `olcAccess` granting it write on the Yellowstone database, and `Setup-Scenario-022.ps1` hands `Setup-Scenario-001.ps1` a directory configuration with that account's credentials. The scenario's own reads of the directory still use the rootdn, which is the right account for observing operational attributes. Two things the first run taught about that ACL: the Bitnami image gives the database no `olcAccess` at all, so slapd's implicit `to * by * read` was what every non-rootdn bind relied on, and the first explicit rule replaces that implicit default with a deny; the populate script therefore writes the default out as the last rule before prepending anything, or every bind but the rootdn's answers `Invalid credentials (49)`. And the probe user is deleted and recreated on every run rather than having its password reset, because a reset is a change the overlay records in `pwdHistory` with a one-second timestamp, and the scenario's own change moments later was refused with `Type or value exists (20)` when it tried to record an identical value. The provisioner is also given a narrow read on `cn=config` (the database and overlay entries; `olcSuffix`, `olcPPolicyDefault` and `olcPPolicyCheckModule` only), which is what lets JIM's reader correlate the overlay's default with its database and know that no check module is named; without it the reader falls back to "the only `pwdPolicy` entry in the suffix" and the coarser further-checks rule, and test 3's `furtherChecksApply` false would not hold.

**Why `pwdCheckQuality` is 2.** With 2 the overlay refuses a value it cannot check (a pre-hashed one); with 1 it would let such a value through unchecked. JIM sends the cleartext through the Password Modify operation, so both settings would check it, but 2 makes the negative control airtight: a "refused" in test 1 can only mean the policy saw the value and judged it. (The plan's decision 3 is what stops this setting being reported as "further checks apply".)

**Why no TLS is acceptable here.** `LdapConnector.OpenPasswordConnection` only *warns* on an unencrypted channel; it does not refuse, and Initial Password delivery proceeds. The Bitnami image runs with `LDAP_ENABLE_TLS=no`, and test 2 establishes that it takes an RFC 3062 operation in the clear (the plan's step 0 spike, confirmed on the first verification run: `ldappasswd` as the probe user over `ldap://` exits 0 and the entry gains `pwdChangedTime`). What the scenario proves is policy discovery and enforcement, neither of which depends on the transport. Scenario 020's write-up used to say the OpenLDAP container's RFC 3062 path "cannot be exercised at all"; it can, and that sentence now says why Scenario 020 still declines it. If the container ever refuses a cleartext extended operation ("Confidentiality required (13)" or "unwilling to perform (53)"), the fallback described at the top of the Invoke script applies: `LDAP_ENABLE_TLS=yes` with a generated certificate trusted through `Add-JIMCertificate` (Scenario 015's pattern), and a directory configuration switched to `ldaps://`.

**Why the base image change invalidates snapshots.** `01-add-second-suffix.sh` is hashed into the base image label, which every OpenLDAP snapshot records as the base it was baked from, so loading the `ppolicy` overlay there rebuilds the base image on its next use and every OpenLDAP snapshot after it (`Build-OpenLDAPSnapshots.ps1`), a one-off cost. With no default policy in the image, Scenarios 001, 008, 014 and 019 see no behavioural change; the overlay only stamps `pwdChangedTime` on password writes, which none of them reads.

**`-Template` is ignored.** The scenario asserts against one Micro export; a larger template only lengthens it.

**Runner handling.** Scenario 022 is coerced to OpenLDAP (and rejected with an explicit `-DirectoryType SambaAD`), skipped on a Samba AD sweep, excluded from snapshot use and from the general OpenLDAP population (its Scenario 001 substrate needs an empty `ou=People`), and always self-populates. The runner's branches compare the scenario number, so it never collides with Scenario 002.

#### Scenario 023: Unique Value Generation

**Status**: implemented for releases 1, 2, 3 (probing) and 4 (Collision Remediation, Tests 15 to 18) of [#242](https://github.com/TetronIO/JIM/issues/242). Verified green on OpenLDAP and Samba AD. The In development `Features.UniqueValueGeneration` flag the feature was built behind was removed when it shipped ([#1803](https://github.com/TetronIO/JIM/issues/1803)), and the scenario's flag step with it.

**Purpose**: prove generated values end to end against a real directory: the HR feed carries no IT-owned columns (`Generate-TestCSV.ps1 -OmitItOwnedAttributes`) and JIM generates the Account Name instead, plus a sequence (Staff Number), a random token (Badge Code) and an export-mode value on the directory (`preferredLanguage`). The unit and database tiers cover the service in isolation; this is the only coverage of generation interacting with joins, Attribute Priority, drift detection and a directory's own uniqueness.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-023-UniqueValueGeneration.ps1` and `test/integration/Setup-Scenario-023.ps1`, which composes `Setup-Scenario-001.ps1 -GenerateAccountName -DeriveFromAccountName`. Scenario 001 itself runs on the same generated and derived identifiers since #1803; the switches stay opt-in on `Setup-Scenario-001.ps1`, because its setup is also the substrate of Scenarios 004 to 007, 017, 020, 021, 022 and 024, which rely on sourced identifiers.

| Test | Assertion |
|------|-----------|
| 1 Joiners | Every person has a unique (case-insensitive) Account Name; each base value shared by n people yields exactly `{base, base1, ..., base(n-1)}`, whatever the processing order; the values reach the directory |
| 2 Gates | Two joiners with the same name in one run, and one sharing an existing person's name, all get distinct, correctly suffixed values |
| 3 Stability | Full and delta re-runs change nothing and stage nothing; a surname change keeps the Account Name (sticky) |
| 4 Sequence | `EMP-NNNNNN` format and uniqueness; raising Sequence Start skips ahead; lowering it leaves the counter alone |
| 5 Random | Hex format and uniqueness |
| 6 Export mode | The generated `preferredLanguage` reaches the directory and never appears on the Metaverse Object |
| 7 Brownfield | An existing account (`pashworth99`) is kept by a higher-priority import Attribute Flow from the directory, run in the documented initialisation order; nothing is renamed |
| 7b Hand-over | Disabling that flow hands the attribute back to the generated flow, which contributes its existing assignment like any Attribute Flow: everyone whose account already holds their generated value is unchanged, Percival goes back to `percival.ashworth` with the same assignment, and the ordinary export renames `pashworth99` (PRD FR 30's behavioural implication) |
| 8 Start again | Counter back to the configured Start; survivors keep their numbers; no collisions; the REST route answers too |
| 9 Failure | An attempt limit of 1 on a constant base: one object wins, the rest fail with `GeneratedValueExhausted`, nothing partial written |
| 10 Surface parity | A mapping configured through raw REST and one through PowerShell behave identically |
| 11a Never reuse | Release 2 (Phase 6): with a zero deletion grace period, a leaver's Account Name, random Badge Code and Staff Number are retired (`ObjectDeleted`, `HeldBy` reads "(deleted)"), the raw REST read and the mapping's `retiredValueCount` agree, and a new joiner with the leaver's name gets `base1`, not the retired bare value. After every step that checks the invariant, because a retired value leaves a gap that Tests 1 and 2's `{base, base1, ...}` invariant does not allow for |
| 11b Reuse | With the Account Name mapping's Never reuse off, the leaver's value is not retired and the same-named joiner is given it again |
| 12 Probe brownfield | Release 3 (Phase 7): an account created outside JIM in `OU=Legacy` (OpenLDAP `ou=Legacy`), beside the selected container so the import never sees it, holds `thaddeus.quorne`, the value a new HR joiner would get. The probe finds it: the joiner gets `thaddeus.quorne1`, JIM's own records (Metaverse, Connector Space, assignments, retired register) never held `thaddeus.quorne`, the HR synchronisation has no warning, the joiner is provisioned as `thaddeus.quorne1`, and every attribute of the brownfield account is unchanged |
| 13 Probe restricted bind | Samba AD only: the Connected System binds as `svc-jim-restricted` (created with `samba-tool`, with an explicit List Contents deny on every OU; an inherited deny on `sAMAccountName` does not work, because each user's explicit General Information read for Authenticated Users wins) for one HR synchronisation, then the lab account is restored. The search does not return its control value, so the run completes with exactly one "JIM couldn't probe ..." warning line, a third Marisol Fenwick gets `marisol.fenwick2` from the local gates, and is provisioned once the bind is restored |
| 14 Probe unreachable | Container labs: the directory container is paused (`docker pause`, unpaused in a `finally`) for one HR synchronisation. Changing the port instead does not work: saving the Connected System tests connectivity, and the failure is logged at Error in jim.web, which trips the error watcher. Exactly one warning line says JIM could not connect, `cordelia.thistlewood` comes from the local gates, nothing fails, and she is provisioned after the unpause |
| 15 Collision remediated | Release 4 (Phase 8): a joiner's Account Name is generated and staged by the HR synchronisation; only then is a clashing account created outside JIM in `OU=Legacy` (Samba AD: the same `sAMAccountName`; OpenLDAP, whose `uid` is not unique: the same derived `mail`, refused by the lab's `unique` overlay), so neither the local gates nor the probe could have seen it. The directory Export is refused; the run records `GeneratedValueRemediated` ("Value corrected") and `TotalGeneratedValuesRemediated` = 1, with no errored item; the Metaverse Account Name is revised to the next candidate with one revision-pending record; the next synchronisation drains it and re-derives Email and User Principal Name; the next Export provisions the account with the corrected value, derived `mail` (and `userPrincipalName` on Samba AD) following |
| 16 Derived UPN collision | Samba AD only (OpenLDAP's derived case is Test 15): the clashing account holds only the `userPrincipalName` derived from the generated Account Name. The rejection is attributed to the single generated input, so the Account Name is corrected and the User Principal Name follows, in the Metaverse and the directory |
| 17 Needs Decision | The second participating target, Scenario 001's Cross-Domain Export CSV (which also exports Account Name), is exported first, so it holds the value for the joiner; then the clashing account is created and the directory refuses the value. Anchored, so nothing is renamed: the item error is `GeneratedValueCollisionUnresolved` naming both systems, `TotalGeneratedValuesNeedingDecision` = 1, the directory's Pending Export is `Parked`, and no revision-pending record is written. The step declares the expected error (`Add-JimExpectedError`) |
| 18 Remediation off | The Account Name flow's Collision Remediation switch is turned off **in the database** (`SyncRuleMappingGenerations.CollisionRemediation`; it has no portal, REST or PowerShell surface until PR 9), restored in a `finally`. The refusal is an ordinary `UniqueValueAlreadyInUse` export error, nothing is remediated or parked, and the assignment is untouched. Declares its expected error too |

**Expected Error lines.** A step that provokes an Error line on purpose declares it with `Add-JimExpectedError -Step <name> -Pattern <regex>` and closes it with `Complete-JimExpectedError` (`utils/Test-Helpers.ps1`). The runner names the declarations file in `JIM_EXPECTED_ERRORS_PATH`; the live watcher and the end-of-run `Assert-NoWorkerErrors` both read it and, using docker's timestamps, ignore a matching line only when it was logged inside its step's window. Every other Error line still aborts the Run Profile wait and fails the run. A classified "already in use" rejection is logged at Warning by the LDAP and SQL Connectors, remediated or not, so Tests 17 and 18 declare defensively; the end-of-run scan reports how many declared lines it ignored.

**What this scenario found.** Its first runs surfaced four defects the unit tiers could not: connector-space adoption renaming a live brownfield account (removed in favour of Attribute Priority, PRD FR 30 revised); a generated export change merged into a drift-staged Pending Export being left unresolved and failing the page; a stale assignment reasserted after a higher-priority flow was withdrawn, renaming the account back (then treated as stale; since 2026-10-01 that reassertion is the intended behaviour, by product-owner decision, exactly as for any Attribute Flow); and a deliberate feature-disabled refusal logged as an unhandled Error.

**Runner handling.** Excluded from snapshot use and from the general directory population (its Scenario 001 substrate needs an empty target), defaults to OpenLDAP and rejects 389 Directory Server. `-Step` is cumulative: Joiners, Gates, Stability, Sequence, Random, ExportMode, Brownfield, StartAgain, Failure, SurfaceParity, NeverReuse, ProbeBrownfield, ProbeRestrictedBind, ProbeUnreachable, CollisionRemediated, CollisionDerivedUpn, CollisionNeedsDecision, CollisionRemediationOff. The next run's reset recreates the Samba AD container, which removes `OU=Legacy` (which holds the collision rows' clashing accounts too) and `svc-jim-restricted`. The probe warning is never allowed on an initial load: a greenfield load must complete cleanly.

**Derived Email and User Principal Name.** Since Metaverse-Derived Attribute Flows ([#1750](https://github.com/TetronIO/JIM/issues/1750)) Phase 7, `Setup-Scenario-023.ps1` also passes `-DeriveFromAccountName`, so Email is `mv["Account Name"] + "@panoply.local"` and User Principal Name is `mv["Email"]` rather than a separately generated Email. Test 2 asserts that each same-named joiner's Email and User Principal Name carry that joiner's own Account Name suffix, in the Metaverse and the directory.

#### Scenario 026: Metaverse-Derived Attribute Flows

**Status**: implemented for [#1750](https://github.com/TetronIO/JIM/issues/1750) Phase 7; signed off on 2026-10-04 at Medium on Samba AD and OpenLDAP (both passed). The In development `Features.MetaverseDerivedAttributeFlows` flag the feature was built behind was removed when it shipped ([#1878](https://github.com/TetronIO/JIM/issues/1878)), so the setup enables nothing. Medium is the sign-off template on both Samba AD and OpenLDAP, because Small fits in one synchronisation page.

**Purpose**: prove derived Attribute Flows end to end: ordering inside one synchronisation, the hosting-system rule, the derived-input mark that makes the hosting system's next synchronisation (delta included) pick up an object whose input changed in another system, and the save-time and authoring surfaces. The unit and workflow tiers cover the engine with the in-memory repository; this is the only coverage against PostgreSQL, a real directory and the real Run Profile sequence.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-026-DerivedAttributeFlows.ps1` and `test/integration/Setup-Scenario-026.ps1`, which composes `Setup-Scenario-001.ps1 -GenerateAccountName -DeriveFromAccountName` (the HR CSV is generated with `-OmitItOwnedAttributes`) and adds Training Summary: `"Training " + mv["Training Status"]` on the HR rule, Missing Input Behaviour ContributeNoValue, exported to `physicalDeliveryOfficeName`. Training Status is contributed only by the Training Records Source system, and 85% of people have a training record, so the same flow serves the cross-system and missing-input rows.

| Test | PRD | Assertion |
|------|-----|-----------|
| 1 Ordering | Scenario 1 | After the initial load (HR, then Training, then the HR Delta Synchronisation the Training marks bring in, export, confirming import) every person's Email is Account Name + `@panoply.local` and User Principal Name equals Email; in the directory `mail` is the account name + `@panoply.local` and (Active Directory) `userPrincipalName` equals `mail`; two same-named joiners are `marisol.fenwick` and `marisol.fenwick1` and carry those suffixes in all three. Training Summary exists for exactly the people with a Training Status and reaches the directory |
| 2 Stability | Scenario 6 | A following Full Synchronisation of HR and Training stages no new Pending Export and changes no derived value |
| 3 CrossSystem | Scenario 2 | A Training CSV edit: the Training Delta Synchronisation updates Training Status but not Training Summary (a derived flow runs only in its hosting system's synchronisation); the HR Delta Synchronisation, with the HR CSV unchanged, re-derives it; the export carries it to the directory |
| 4 WrongOrder | Scenario 2 | The same edit with HR synchronised first: Training Summary is stale after the cycle, and the next HR Delta Synchronisation corrects it (the mark) |
| 5 MissingInput | Scenario 4 | A person with no training record has no Training Summary (ContributeNoValue); once a record arrives, the next HR Delta Synchronisation contributes `Training InProgress` |
| 6 Cycle | Scenario 3 | Cycle Probe A (HR rule) reads Cycle Probe B; creating Cycle Probe B reading Cycle Probe A on the Training rule is refused with 400 over raw REST, the message naming both attributes and both Synchronisation Rules, and `New-JIMSyncRuleMapping` relays the same text; nothing is saved |
| 7 SurfaceParity | FR 12, FR 3 | `Get-JIMSyncRuleMapping` and raw REST return the derived expressions verbatim with `derived` step facts (Email step 2 of 3, User Principal Name step 3 of 3, Training Summary step 2 of 3) and ContributeNoValue; disabling the generated Account Name flow reports Email (missing Account Name) and User Principal Name (missing Account Name through Email) in `dependentDerivedFlows`, as warnings too, and nothing else |

PRD Scenario 5 (re-derivation after Collision Remediation) joins #242 release 4's rows; the workflow tests cover the out-of-synchronisation marking path now.

**Runner handling.** Excluded from snapshot use on OpenLDAP and from the general directory population (an empty target, like Scenario 023); on Samba AD it uses the same "OUs only" snapshot as Scenario 001. Rejects 389 Directory Server. Unlike Scenario 023 it does not default to OpenLDAP. `-Step` is cumulative: Ordering, Stability, CrossSystem, WrongOrder, MissingInput, Cycle, SurfaceParity.

#### Scenario 027: Your First Synchronisation

**Status**: implemented for [#1454](https://github.com/TetronIO/JIM/issues/1454) Phase 3. The tested tutorial (TUT-1 in `engineering/DOCUMENTATION_STANDARD.md`): it executes `docs/getting-started/first-synchronisation.md`, the public tutorial, so a release cannot ship while the tutorial is broken.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-027-FirstSynchronisation.ps1`, with `test/integration/utils/Tutorial-Helpers.ps1` (`Get-TutorialStep`). There is no setup script: the page is the setup.

**How it reads the page.** `Get-TutorialStep` returns, in page order, each fenced `powershell` block inside a `=== "PowerShell"` content tab, and each checkpoint marker: `<!-- checkpoint: <PowerShell that returns $true> -->`, and `<!-- checkpoint-file: /connector-files/<path> rows=<n> -->` for a file in the connector files volume. Code in other tabs (Portal, Docker, Podman) and outside any tab is not run. The scenario runs each block in one scope, so a block sees the variables earlier ones set, with strict mode off (as in a reader's console) and `$ErrorActionPreference = 'Stop'`; a failing block stops the code, and every checkpoint still reports. A malformed marker fails rather than being skipped. `Tutorial-Helpers.Tests.ps1` also reads the real page on every pull request, checking that it has steps and checkpoints, that every block and checkpoint parses, and that it ends with a checkpoint.

**What it does itself.** Connects with the runner's API key (the page's "Before you begin"), copies `docs/assets/tutorial/hr-people.csv` and `staff-directory.csv` into `/connector-files/tutorial` (the page's Step 1, shell commands), and removes the tutorial's two Connected Systems if an earlier run left them. Their Metaverse Objects outlive them, and the tutorial is a first synchronisation (its checkpoints count projections), so if the tutorial's people are already there it stops with a message saying so rather than failing a checkpoint; the runner's default reset never leaves them.

**Directory-agnostic and template-free**: the tutorial uses the File Connector only and fixed data (25 people), so the runner runs it once per `-DirectoryType All` or `-PreRelease` pass, at Nano.

**Writing a checkpoint.** State on the page what the reader sees, and put the marker for the same fact immediately above the sentence. Scope every expression to the tutorial's own objects: earlier scenarios in the same sweep leave Metaverse Objects behind, so a bare count of Users is wrong (the tutorial's Employee IDs start with `HR-`, which no generated data does).

#### Scenario 024: Active Directory Password Policy

**Status**: written for [PRD functional requirement 17](prd/done/PRD_ACTIVE_DIRECTORY_LAB.md); runs in every Active Directory lab run (`ad-lab.yml`) and passes. Active Directory lab only.

**Purpose**: Scenario 022 for a real domain controller. Prove that JIM reads the domain password policy a Windows domain controller enforces, reports what it can about a Fine-Grained Password Policy, and provisions accounts with generated Initial Passwords the domain accepts; and that a password only a domain controller can refuse parks the account with the directory's own words and is released when the rule is corrected. The unit tests in `LdapConnectorPasswordPolicyTests` and `LdapConnectorPasswordTests` assert against a mocked LDAP executor, so they prove how JIM maps what a directory says and nothing about what Active Directory says or enforces.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-024-ActiveDirectoryPasswordPolicy.ps1` and `test/integration/Setup-Scenario-024.ps1`. The setup composes `Setup-Scenario-017.ps1` (as Scenario 020's does), which composes `Setup-Scenario-001.ps1` and does what an Active Directory target needs on top of it (enumerating the Partition and Container, and removing the `userAccountControl` Attribute Flow so the Initial Password's `EnableAccount` option is its only writer), then switches the Initial Password source from Static to Discovered, which is the behaviour under test. The Connected System binds as `svc-jim`, the delegated service account, so there is no equivalent of Scenario 022's non-root provisioner to arrange: Active Directory applies its length and complexity rules to a delegated account's resets as it does to anyone's. Both scripts refuse any directory type but ActiveDirectory.

**Steps** are cumulative (a named step runs everything before it): `Policy`, `Discovery`, `Provision`, `Override`, `EnableWhileOwed`, `All`.

| Test | Assertion | Why it is not redundant |
|------|-----------|-------------------------|
| Policy | The domain policy is set to complexity on, minimum length 12, history 24 and no minimum age, and read back | The values it replaces are printed, and the checkpoint revert that starts the next run undoes the change, so there is no restore step. The minimum age is set to none because Windows' default is one day: an account created a moment earlier would then be refused a compliant change too, and the negative control below would prove nothing about length |
| 1 | An ordinary account holder's change of their own password to 5 characters is refused with a constraint violation (Active Directory's `0000052D`) | The negative control. Without it "nothing parked" in test 6 is compatible with a domain controller that enforces nothing. Any other refusal (access, bind) is a fixture fault and stops the scenario regardless of `-ContinueOnError` |
| 2 | A compliant change over the same channel (one `ldapmodify` over LDAPS that deletes `unicodePwd` carrying the old value and adds it carrying the new) succeeds | The channel itself works, so a later acceptance is real |
| 3 | A Fine-Grained Password Policy (a `msDS-PasswordSettings` object in `CN=Password Settings Container,CN=System`, minimum length 16) applies to a new global group holding one account. It is that account's `msDS-ResultantPSO`; a 12-character password the domain policy would accept is refused, an 18-character one accepted | The object is known to be in force, not merely present. The account is deliberately not the probe from test 1, or the domain-policy controls would be held to 16 characters |
| 4 | `Get-JIMConnectedSystemPasswordPolicy` reports minimum length 12, history 24, complexity required, three of five character classes (all five recognised), the domain's own maximum age, no minimum age, outcome Read | PRD Scenario 1, value by value; the ages are read from the directory rather than assumed, so a change to Windows' defaults does not break the scenario |
| 4 | `policyOverrideSignal` is CouldNotDetermine for the Connected System bound as `svc-jim` | See "What JIM says about a Fine-Grained Password Policy" below |
| 4b | `policyOverrideSignal` is Present for a second Connected System bound as the domain administrator | The connector's Fine-Grained Password Policy detection, proven on a real domain controller |
| 5 | Scenario 001's import, synchronisation and export at Micro provision ten accounts as `svc-jim`, each given a generated Initial Password through the password channel | The Initial Password is set only on a Create export, so provisioning is what drives the generated password into the domain policy |
| 6 | Ten accounts exist, every one enabled and with a non-zero `pwdLastSet`, and JIM reports nothing parked and nothing expired | PRD Scenario 2. Active Directory will not enable an account that does not hold a password it accepted, and stamps `pwdLastSet` when it takes one (the expiry behaviour is ExpiresAccordingToTargetPolicy, because with "must change at next sign-in" `pwdLastSet` is zero whether or not the password was accepted). With test 1, zero parked means every generated password met a 12-character, three-category policy |
| 7 | A static Initial Password JIM's save-time check accepts and only a domain controller refuses parks the one account it is set on: JIM reports one parked account, classed a policy rejection, whose reason carries `0000052D`, and the directory holds the account disabled with no password | The parked reason is asserted to carry the directory's own words, not just a classification |
| 8 | Correcting the rule to a compliant static password releases the account within seconds: nothing parked or pending, nothing expired, the account enabled with a non-zero `pwdLastSet` | The release loop against a real domain controller (Scenario 017 proves it on Samba AD) |
| 9 (EnableWhileOwed) | With Scenario 001's `userAccountControl` Attribute Flow put back (Archived disables, anything else enables), a pre-hire provisioned Archived under a static Initial Password the domain refuses is created at 514 with the password parked; made Active, the enabling Update exports with no `PasswordRequiredToEnableAccount` item, the directory holds 514, the change is held (`AwaitsInitialPassword`, read with `psql` because no surface exposes it), and the confirming Delta Import raises no `ExportNotConfirmed` | #2158 on the directory it exists for. Unit tests prove the resend against a fake executor using the documented `0000052D` wording; only a domain controller proves Active Directory answers an enabling modify on a password-less account with that code. If it does not, the resend never fires and this step fails with today's actionable error |
| 10 (EnableWhileOwed) | Correcting the rule releases the parked password; its delivery leaves the account at 512 with a non-zero `pwdLastSet`, its Activity says the enable was held back until the account had a password (the `CompletesWithheldEnable` basis), and the next Delta Import confirms the change and leaves no Pending Export for the account | The held enable is completed by the delivery, not by a later export, and the hold confirms rather than lingering |

**What JIM says about a Fine-Grained Password Policy.** PRD functional requirement 17 says JIM "reports the FGPP as present". The connector sets one field for it, `policyOverrideSignal` (`LdapConnectorPasswordPolicyActiveDirectory.DetectOverridingPoliciesAsync`), and what that field says depends on who is asking. The Password Settings Container is readable by Domain Admins only, unless someone has delegated it, and `svc-jim` is delegated over `OU=Corp`, `OU=TestUsers`, `OU=TestGroups` and Deleted Objects and nothing else, so its search succeeds and returns nothing. Active Directory applies access control to searches as a silent filter, which cannot be told apart from a domain with no such policies, so the connector reports CouldNotDetermine and never Absent (`docs/connectors/jim-ldap-connector.md` says the same: read over the container is an optional grant that buys a definite answer). The scenario therefore asserts CouldNotDetermine for `svc-jim`, and Present for a second Connected System bound as the domain administrator (created, read and removed inside the scenario), which is the only way to see the detection branch answer "yes" against a real directory. If the first assertion ever fails with Present, `svc-jim` can read the container after all and the documentation is out of date; if it fails with Absent, the connector has called an unreadable result "none".

**Why the refused static password contains part of a name.** JIM assesses a static Initial Password when it is saved, against the policy it discovered: length and character categories. A password that fails either never reaches the domain controller, which is why Scenario 017 raises the domain's minimum length after discovery to get a genuine refusal. Active Directory's complexity rule has a third requirement no length or category check can see: a password may not contain the account's `sAMAccountName` or a part of its display name of three characters or more. The static password is built from the new account's surname plus a random tail of 16 characters (four character classes, well above the domain minimum), so JIM saves it and the domain refuses it, for exactly one account (the one HR user the step adds), with `0000052D`. The random tail comes from `Get-ActiveDirectoryFixturePassword`, which uses `System.Security.Cryptography.RandomNumberGenerator`; no fixture password is written into a script.

**Fixture placement.** The accounts the scenario creates (`s24probe`, `s24fgpp`) are in `OU=TestUsers` and the group in `OU=Groups,OU=Corp`, both present in the lab's baseline; the Fine-Grained Password Policy is `CN=PSO-Scenario024-Strict`. Its ten mandatory attributes are those of the `msDS-PasswordSettings` class ([Microsoft Learn](https://learn.microsoft.com/windows/win32/adschema/c-msds-passwordsettings)): precedence, reversible encryption, history length, complexity, minimum length, minimum age, maximum age, lockout threshold, lockout observation window and lockout duration. Everything is destroyed by the next checkpoint revert.

**`-Template` is ignored.** The scenario asserts against one Micro export.

**Runner handling.** `Run-IntegrationTests.ps1` treats 24 and 25 as Active Directory lab only by reading the same table as every other scenario (`Get-ScenarioSupportedDirectoryTypes` in `utils/Get-ScenarioDirectoryTypes.ps1`, with Pester tests), where their only supported type is ActiveDirectory: an explicit `-DirectoryType` other than ActiveDirectory is refused with a message naming the scenario, the supported type and the rejected type, `-DirectoryType All` is refused (it expands to the container directory types, `Get-ContainerDirectoryType`, and never includes the lab), a directory type nobody asked for (the SambaAD default, or the interactive menu) is moved to ActiveDirectory, and a `-Scenario All` sweep of Samba AD, OpenLDAP or 389 Directory Server skips them (by the same rule that skips 14, 19 and 22 on Samba AD) and one of ActiveDirectory keeps them. Both are template independent. Scenario 024 uses Primary only.

#### Scenario 025: Active Directory Delta Import Integrity

**Status**: written for PRD functional requirements 18 and 19 and Examples 3, checked everywhere but on a domain controller in the same ways as Scenario 024. **Not yet run against the lab.** Active Directory lab only.

**Purpose**: prove two things about the LDAP Connector's Delta Import that only real domain controllers show. A deletion is reported once whether or not the Active Directory Recycle Bin is on (a deleted object that keeps its attributes and can be restored, against a tombstone stripped of them), and a Delta Import after a checkpoint revert, which Active Directory treats as a restore from backup, fails fast instead of reading a USN watermark from a domain controller that no longer has that history.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-025-ActiveDirectoryDeltaImportIntegrity.ps1` and `test/integration/Setup-Scenario-025.ps1`. The setup builds one LDAP Connected System for one domain controller and nothing else: the `user` Object Type and the attributes the scenario reads, the domain Partition, the container `OU=Users,OU=Corp` (selected by its Distinguished Name, because `Users` is also the name of the built-in `CN=Users` container), and a Full Import and a Delta Import Run Profile. There are no Synchronisation Rules, so a count in the scenario is a count of what the import reported. It removes a Connected System of the same name first, so each call starts from an empty Connector Space and no persisted watermark; the scenario calls it once per domain controller and again for Primary when `RestoreFromBackup` starts over. The runner reverts Primary and Source to `baseline` before the scenario starts (`Get-ActiveDirectoryLabInstance` returns both for Scenario 25).

**Steps** are independent (each builds its own Connected System): `RecycleBin`, `RestoreFromBackup`, `All`.

| Step | Assertion | Why it is not redundant |
|------|-----------|-------------------------|
| RecycleBin | The Recycle Bin is on for Primary and off for Source, read from the directory (`msDS-EnabledFeatureBL` on the Recycle Bin Feature object) | A lab built the other way round fails here, not later as a confusing count |
| RecycleBin | Full Import, then a Delta Import with nothing changed reports nothing | The baseline the later counts are measured from |
| RecycleBin | A user created out of band (`New-DirectoryUser`) is imported by the next Delta Import as exactly one add, with a Normal Connected System Object | The Delta Import path: `uSNChanged` above the watermark |
| RecycleBin | The user deleted (`Remove-DirectoryUser`) is reported by the next Delta Import as exactly one deletion, and its Connected System Object is Obsolete | JIM's deletion model: an import that finds an object gone marks its Connected System Object Obsolete, and it stays so until a synchronisation run on that Connected System deletes it. The tombstone search of Deleted Objects (which `svc-jim` is delegated over) is what finds it |
| RecycleBin | The Delta Import after that reports nothing, and the Obsolete object is still there once | "Reported once", which is the Recycle Bin double report the PRD names |
| RestoreFromBackup | A user is created, a Full Import imports it (one add), a Delta Import is clean, and JIM's "Invocation Id" capability equals the directory's own `invocationId` (read from the NTDS Settings object) | The oracle: the connector records the domain controller's invocationId at the Full Import |
| RestoreFromBackup | Primary is reverted to `baseline` with `Invoke-ActiveDirectoryLabRestore` and awaited with `Wait-ActiveDirectoryReady.ps1`, and its invocationId is now different | If the revert kept the invocationId (a standard checkpoint, or a revert that did not take effect) nothing below can show anything, so this stops the scenario regardless of `-ContinueOnError` |
| RestoreFromBackup | The next Delta Import FAILS FAST: the Activity is FailedWithError (or CompleteWithError), its error says the invocationId "has changed", names both the previous and the current invocationId as read from the directory, and names the Full Import remedy; it changed nothing in JIM; and the only Error line it logged is that refusal | PRD Scenario 3. The error is read from the Activity's `errorMessage`, where the worker records an `OperationalException` (`CannotPerformDeltaImportException`, thrown by `LdapConnectorUtilities.VerifyDomainControllerIdentity`) |
| RestoreFromBackup | A Full Import succeeds and reconciles what the restore lost (the user created after the checkpoint is detected as deleted), records the new invocationId, and the Delta Import after it is clean | A Full Import re-establishes the baseline |

**Why the failing Delta Import is read differently.** The worker logs an Error line for any failed run (`SafeFailActivityAsync`), including one the scenario expects. The runner's error watcher turns that into an abort of the very `Start-JIMRunProfile -Wait` that would read the result, and `Assert-NoWorkerErrors` would fail the scenario at its end. So the failing run is started without `-Wait` and polled, the watcher is drained afterwards with `Clear-JimErrorWatcher` (and the lines it held checked to be that refusal and nothing else), and the final log scan is given an allow pattern naming that run's Activity id. Any other Error line still fails the scenario.

**What the scenario asserts about the error.** The stable parts of the message only: that the invocationId "has changed", both GUIDs, and "Full Import". The rest of the wording is the connector's to change.

**Runner handling.** As Scenario 024: Active Directory lab only, template independent, refused on any other explicit directory type, skipped by a sweep of any other directory. `Get-ActiveDirectoryLabInstance` returns Primary and Source, `Select-ActiveDirectoryLabCheckpoint` reverts both to `baseline` and never asks for population, and the runner trusts both domain controllers' certificates before the scenario starts.

#### Scenario 029: JIM Provisioning Its Own SCIM Endpoint

**Status**: implemented for [#124](https://github.com/TetronIO/JIM/issues/124) Phase 6, the SCIM 2.0 Service Provider's acceptance test (the round trip with the shipped client that #545 left outstanding). Its setup switches the Preview `Features.ScimServiceProvider` flag on.

**Purpose**: prove the SCIM 2.0 Service Provider end to end with JIM's own SCIM 2.0 Client Connector as the identity provider, over HTTPS on a real socket exactly as between two JIM instances, and prove the forms real identity providers send that the client never does.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-029-ScimRoundTrip.ps1` and `test/integration/Setup-Scenario-029.ps1`. The setup creates three Connected Systems: an HR CSV source holding people and one group; the Service Provider, imported by a Schedule of Delta Import and Delta Synchronisation, whose Users join by `userName` and contribute Job Title (which only the identity provider requests set) and whose Groups join by display name; and the Client, pointed at the Service Provider's base URL on `jim.web` with a key scoped to it. It mints two scoped keys, one for the Client and one for the scenario's direct requests, so each has a summary Activity of its own; their secrets are held in a temporary file because a key's secret is shown once.

**Steps** run in order with `All`: `Provision` (discovery, POST, members added by PATCH, a confirming Full Import paging through the endpoint four at a time), `Inbound` (the Schedule brings every person and the group, with its members, into the Metaverse), `Update` (a PATCH carrying `If-Match`, confirmed by the client's Delta Import), `Clear` (a value-less replace), `IdentityProvider` (a lower-case scheme, a bare key, a trailing slash, unknown query parameters, the empty credential probe, a capitalised `op`, Booleans as strings, a pushed password refused and stored nowhere, a duplicate `userName` refused with 409), `Conflict` (the client exports over a change made since it last read: 412, reported as a concurrency conflict), `Deprovision`, `Restore` (the Service Provider's Connector Space cleared and rebuilt from the store by a Full Import, with nothing re-sent) and `Summary` (each key's SCIM request summary Activity counts what it did).

**Runner handling.** No directory: the runner skips directory population and ignores `-DirectoryConfig` and `-Template`. The SCIM 2.0 Client Connector refuses plain HTTP to anything but a loopback address, so every run applies `test/integration/docker/jim-web-https.override.yml`, which serves HTTPS on 8443 on the Docker network only (not published) from a certificate the runner mints for `jim.web`; the host, the health check and every other scenario keep using HTTP on 8080.

#### Scenario 030: AD FS Identity Provider Trust

**Status**: implemented for [#2355](https://github.com/TetronIO/JIM/issues/2355) and [#2363](https://github.com/TetronIO/JIM/issues/2363). Active Directory lab only.

**Purpose**: the first scenario that signs in through the lab's AD FS server, `adfs-primary`, proving the first-install path against an AD FS farm whose HTTPS certificate comes from an internal certificate authority. The runner starts JIM with AD FS as its identity provider (`test/integration/docker/docker-compose.ad-lab-adfs.yml`, added after `docker-compose.ad-lab.yml`), reverts `adfs-primary` after `dc-primary`, and waits for it to publish its discovery document. AD FS's certificate is self-signed and deliberately trusted by nothing in the container.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-030-ActiveDirectoryFederationTrust.ps1`; there is no setup script. Its checks depend on each other, so only `-Step All` is meaningful: `Untrusted` (JIM reports the identity provider Untrusted, names the service host, and suggests trusting the certificate AD FS presents, compared by thumbprint with the one the runner read off the wire into `test/integration/ad-lab-certs/`), `Trust` (`Add-JIMCertificate -FromIdentityProvider` trusts it for sign-in), `Trusted` (JIM reports it Trusted by the JIM certificate store) and `AlreadyTrusted` (trusting it again changes nothing, and says so). Nobody signs in here; `Reset-JIMSystem` is never called, because the trust is the scenario's result.

#### Scenario 031: AD FS Sign-In

**Status**: implemented for [#2355](https://github.com/TetronIO/JIM/issues/2355) and [#2441](https://github.com/TetronIO/JIM/issues/2441). Active Directory lab only. Reported as its own commit status, `jim-ad-lab-adfs`, which gates releases (`engineering/RELEASE_PROCESS.md`, "Its AD FS gate").

**Purpose**: sign people in to JIM through `adfs-primary` end to end, with JIM set up exactly as a customer sets it up.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-031-ActiveDirectoryFederationSignIn.ps1`, `test/integration/Setup-Scenario-031.ps1`, and `test/integration/utils/AdfsSignIn-Helpers.ps1` with `AdfsSignInClient.psm1` (a sign-in client run from the LDAP toolbox container, the lab's stand-in for an administrator's workstation, over plain HTTP with no browser). Before the scenario the runner (Step 4e) registers JIM on AD FS with `Register-JIMIdentityProvider`, creates the sign-in administrator `jim-sso-admin` in `dc-primary`, and recreates `jim.web` matching AD FS's `oid` claim to the built-in Object GUID attribute, with that account as its initial administrator; the registration's values travel in the runner's process environment (`JIM_AD_LAB_ADFS_*`), never a file. The setup synchronises `OU=Users,OU=Corp` into JIM so an ordinary employee has a Metaverse Object, matched by `objectGUID`.

**Checks** (only `-Step All` is meaningful): the administrator signs in to the portal through the OpenID Connect code flow; JIM provisioned them from the `oid` claim as an Administrator; a bearer token AD FS issued is accepted on `/api`, Administrator APIs included; `Connect-JIM` signs them in by PKCE with the public client; the portal and `Connect-JIM` resolve them to the same Metaverse Object; the employee, renamed in Active Directory, still signs in as the same Metaverse Object; the employee, holding no JIM role, is told who they are and refused every Administrator API; and the API reference's Try It signs the administrator in as a browser on JIM's page does, its Content Security Policy letting it reach the token endpoint's origin and nothing else outside JIM (#2594).

**Runner handling.** `Test-ScenarioRunsOnItsOwn` keeps it out of an Active Directory sweep; `ad-lab.yml` runs it as a step of its own after the LDAP scenarios, so a sign-in failure never colours the `jim-ad-lab` result or the reverse. It still runs by itself on request (`-Scenario 31`).

#### Scenario 035: Entra ID Sign-In

**Status**: implemented for [#2367](https://github.com/TetronIO/JIM/issues/2367). Active Directory lab only. Reported as its own commit status, `jim-sso-entra`.

**Purpose**: sign people in to JIM through Microsoft Entra ID end to end, against the JIM test tenant (`tetronjim.onmicrosoft.com`), with JIM set up exactly as a customer sets it up.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-035-EntraIdSignIn.ps1`, `test/integration/utils/EntraIdLab-Helpers.ps1`, and the same sign-in client as Scenario 031 (`AdfsSignIn-Helpers.ps1`, `AdfsSignInClient.psm1`), which signs in on Entra ID's page as well as AD FS's. Before the scenario the runner (Step 4f) gets a Microsoft Graph token for the CI app (in GitHub Actions from its federated credential, so nothing is stored; elsewhere from `JIM_SSO_ENTRA_GRAPH_TOKEN`), repairs JIM's registration with `Register-JIMIdentityProvider -Provider EntraId` and a new client secret, and recreates `jim.web` matching `oid` to the built-in Object Identifier attribute, with `jim-test-admin` as its initial administrator (`docker-compose.ad-lab-entra.yml`, `JIM_AD_LAB_ENTRA_*` in the runner's environment).

**Checks** (only `-Step All` is meaningful): the administrator signs in to the portal; JIM provisioned them from `oid`, matched to Object Identifier, as an Administrator; `Connect-JIM` signs them in through PKCE and its version 2 access token is accepted on `/api`; both resolve to the same Metaverse Object; `jim-test-user`, who has no JIM identity, signs in through the portal and `Connect-JIM`, holds no role and is refused the Administrator API; Try It signs the administrator in with Entra ID's endpoints and `access_as_user`, its Content Security Policy allows only Entra ID's token endpoint, and its token is accepted; a second registration run changes nothing.

**The tenant**: isolated, free tier, security defaults off so its two test users sign in with a password alone (neither holds an admin role). The CI app holds only `Application.ReadWrite.OwnedBy` and owns JIM's registration, which an administrator created once and consented to. Settings come from the `jim-ad-lab` environment: `JIM_SSO_ENTRA_TENANT_ID`, `JIM_SSO_ENTRA_CI_CLIENT_ID` and `JIM_SSO_ENTRA_ADMIN_OBJECT_ID` (variables), `JIM_SSO_ENTRA_ADMIN_PASSWORD` and `JIM_SSO_ENTRA_USER_PASSWORD` (secrets). The lab host must reach `login.microsoftonline.com` and `graph.microsoft.com`.

**Runner handling.** `Test-ScenarioRunsOnItsOwn` keeps it out of an Active Directory sweep; `ad-lab.yml` runs it as a step of its own, so an Entra ID or tenant outage shows as `jim-sso-entra` alone.

#### Scenario 036: Entra ID as a Target

**Status**: implemented for [#361](https://github.com/TetronIO/JIM/issues/361). Reported as its own commit status, `jim-entra-connector`; not yet a release gate. The plan, with the decisions behind the identities and the harness, is `engineering/plans/doing/ENTRA_ID_CONNECTOR_INTEGRATION_SCENARIOS.md`.

**Purpose**: run the Microsoft Entra ID Connector against a real tenant, which the Connector's unit tests (a stateful fake of Graph) cannot stand in for: Graph's validation, its eventual consistency, its password rules and its batch semantics are only observable live.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-036-EntraIdTarget.ps1`, `test/integration/Setup-Scenario-036.ps1`, `test/integration/utils/Scenario-036-Data.ps1` and the harness, `test/integration/utils/EntraIdConnectorLab-Helpers.ps1` (Pester-tested beside it).

**Identities.** The Connector signs in as a permanent app registration, "JIM Entra ID Connector (CI)", created once by an administrator with `Register-JIMEntraIdConnector -PasswordManagement` and owned by the CI app Scenario 035 uses. No credential for it is stored: each run, as the CI app (`Application.ReadWrite.OwnedBy` only), the scenario runs `Register-JIMEntraIdConnector -AccessToken <CI token> -ResetCertificate`, which gives the app a new certificate, hands its private key to JIM in a new Connected System and removes the previous one. The harness then adds a two-day certificate of its own to the same app, signs in with it, and checks every result through its own Graph requests rather than through JIM, so a mistake mirrored in JIM's import and export cannot cancel itself out.

**Checks** (only `-Step All` is meaningful): Provision (every exported attribute, manager and member read back from Graph, all of it sent by the first Export); Initial Password (generated from the discovered policy, delivered for every user, none parked or expired); Update (job title, user principal name, manager); Membership (one added, one removed); Leaver under the Deprovisioning Action Disable (disabled, kept and disconnected); Returner (the disabled person comes back with no `accountEnabled` flow, is rejoined and re-enabled, then leaves again, #3356); Leaver under Delete (deleted, and in deleted items); Idempotence (no Pending Exports when nothing changed); Restored outside JIM (a department heads account deleted in Entra ID and restored from deleted items before JIMs next run is taken back under the same id with no Create, and whatever the restore did not bring back of their reports manager and their groups is put back); Deleted outside JIM (the other department heads account deleted in Entra ID is created again with a new id and an Initial Password, and both their groups and every reports manager point at the new account, #3205); Back to back (a job title and a membership change exported and confirmed by Delta Imports straight after, with no wait, settling within six rounds with no warning in any of them; the step records how many execution items carried `ExportAwaitingConfirmation`, the statement of an export held while Entra ID settles); Untouchable (the tenant's own users imported and left disconnected).

**No confirming import may warn.** The steps that wait for Graph and confirm with a Full Import (Provision, Update, Membership and both Leaver steps) run up to four rounds of Export, wait, Full Import and Full Synchronisation, and no round's import may complete with a warning. The Connector declares a settling window of ten minutes (#3210), and a round's import begins at most 120 seconds of waiting after its export, so a change the import does not show, or an object JIM created that it does not list, is held and stated on an execution item, not reported as `ExportNotConfirmed` and not sent again. Each of those steps records in its detail how many execution items carried `ExportAwaitingConfirmation`. What is held is not sent again, so its window runs from the round that first exported it: only the fourth round's import can begin more than ten minutes later, and a change still not shown then is reported and fails the step.

**A held export stays held through the synchronisation and the next export.** The import reports a hold whether or not the synchronisation after it queues the change again, so the scenario judges the Pending Exports. Where a round's import said it held something, every Create and Update still `Exported` after that import must still be `Exported` after the round's synchronisation: an object whose export became `Pending` there fails the step, since that is the synchronisation restating a held change, which the next export would send a second time. Where a round leaves nothing but `Exported` Pending Exports, the next round's export must write to nothing (the Activity's `totalExported` is zero). Each step's detail records the Pending Exports each round left, by change type and status, and how many following exports sent nothing. The back-to-back step applies the same checks to its Delta Import and Delta Synchronisation. The Provision step records but does not judge: while Initial Passwords are still being delivered, a delivery can release an account's held enable between an import and its synchronisation.

**Graph's lists can lag behind a deletion.** Two steps depend on Entra ID having caught up with one, and neither lets a lag pass for a JIM fault or hides one. A restore from deleted items that Graph answers with 404 is tried again for up to three minutes. In the Deleted outside JIM step, JIM's Full Import can still be given the deleted account after the harness has read it as gone, so the import and synchronisation run again for up to five minutes, but only while the import reads no deletion: once it reads one, the synchronisation after it must stage exactly one Create, and anything else fails the step at once. The step records how many imports it took.

**One Export provisions everything.** The population holds a group whose members are groups the same Export creates, and Entra ID gives a group its id only when it is created, so that group can be written whole only after its member groups. The first round's Export of the Provision step must leave nothing still to send, and neither may the synchronisation after its confirming import ([#3221](https://github.com/TetronIO/JIM/issues/3221)): a Pending Export that is not `Exported` there fails the step, naming the object. Two things are not that. An `Exported` Pending Export has been sent and awaits Graph, which is the paragraphs above. A user's Pending Export with no reference still owed is the enable an Initial Password's delivery released, which the next round sends; a user's that still owes its manager fails the step like a group's. In every step, a round whose Export leaves something unsent does not wait for Graph to show it: the wait can only time out on what JIM has not sent, so the round goes straight to its import and says so.

**Safety.** Everything a run makes is named `jimit-<run id>-...`. At the start the harness deletes anything an earlier run left more than a day ago and snapshots every user and group it did not make, with each group's members; at the end it deletes everything with its run's prefix, whatever happened, compares the snapshot, and fails the run on any difference. Deleted objects stay in deleted items for 30 days and count towards the tenant's quota, which a nightly run's ~40 objects leave far from full.

**Running it.** It uses no directory, so it runs on any directory type, but needs `JIM_SSO_ENTRA_TENANT_ID`, `JIM_SSO_ENTRA_CI_CLIENT_ID` and a Graph token that may manage the Connector app's credentials: in GitHub Actions the CI app's federated credential, elsewhere `JIM_SSO_ENTRA_GRAPH_TOKEN` (a delegated token of the app's owner or an Application Administrator works). Two runs at once break each other, since each replaces the certificate JIM holds. The lab host must reach `login.microsoftonline.com` and `graph.microsoft.com`.

**Running it before a merge.** The AD lab runs only from `main`. To run Scenarios 036 and 037 live from a branch, dispatch `entra-connector.yml` (`gh workflow run entra-connector.yml --ref <branch> -f scenario=All`): a GitHub-hosted job in the `jim-entra-tenant` environment, which signs in through the CI app's federated credential for that environment. It starts at once, with no approval: only someone with write access to the repository can dispatch it. It brings up JIM with OpenLDAP as the unused directory. Do not dispatch it while the AD lab's Entra ID Connector step is running.

**Runner handling.** `Test-ScenarioRunsOnItsOwn` keeps it out of every sweep, Pre-Release included, since only the lab runner holds the tenant's credentials; `ad-lab.yml` runs it as a step of its own, so a tenant outage shows as `jim-entra-connector` alone.

#### Scenario 037: Entra ID as a Source

**Status**: implemented for [#361](https://github.com/TetronIO/JIM/issues/361). Reported with Scenario 036 as `jim-entra-connector`; not yet a release gate.

**Purpose**: the reverse of Scenario 036. The harness seeds users and groups in the test tenant through its own Graph requests, and JIM imports them through the Connector and projects them into the Metaverse, Delta Import included.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-037-EntraIdSource.ps1`, `test/integration/Setup-Scenario-037.ps1` and `test/integration/utils/Scenario-037-Data.ps1`, with the same harness as Scenario 036.

**Seed**: six members and a guest (created with `userType` Guest, since an invitation needs `User.Invite.All`, which the Connector app does not hold); security groups Staff, Engineering, All Teams (whose member is Engineering), Mixed (one member in scope and one of the tenant's own users), Temporary; and a Microsoft 365 group with hidden membership. A tenant that refuses the Microsoft 365 group skips that one check, saying so.

**Checks** (only `-Step All` is meaningful): Full Import (every seeded user and group projected with its attributes and members, the nested group, the hidden-membership group's members, the out-of-scope member left out, and `sourceOfAuthority` `cloud`, or `externalEntraDirectory` for the guest); Scoping (the tenant's own users imported, none projected); Delta Import (a job title, a member added and one removed, a user and a group deleted, each reaching the Metaverse, the two deletions under deletion rules with no grace period, and the deleted user gone from a group nothing else changed); Restore (the deleted user restored from Entra ID's deleted items, which gives them their membership back, then projected again and a member of the group again after a Delta Import and Delta Synchronisation, #3205); Surviving member (with a grace period on Users, a member of several groups deleted in Entra ID stays in the Metaverse pending deletion and leaves every group, and, restored, joins the same Metaverse Object again and is back in every group, #3205); Delta integrity (a Delta Import with nothing changed reads nothing, and does not fall back to reading everything). Imports repeat a few times while the Metaverse still differs, since Graph's lists and delta rounds lag its writes.

**Safety and running it**: as Scenario 036, whose certificate it also replaces, so the two never run at once; the lab runs them one after the other in one step.

#### Scenario 038: Hybrid and Source of Authority

**Status**: implemented for [#3029](https://github.com/TetronIO/JIM/issues/3029), and first passed in the AD lab on 2026-12-14. Part of the nightly, reported as its own commit status, `jim-entra-hybrid`; not a release gate.

**Purpose**: what the unit suite cannot show about a hybrid tenant: how Graph reports an object Entra Cloud Sync synchronises from Active Directory, what Graph answers when JIM writes to one, what a Source of Authority switch looks like to the Connector in both directions, and that the outbound rules the Connector's documentation recommends (scoped to Source of Authority `cloud`) write an object only while Entra ID manages it. `onPremisesSyncEnabled` is set only by a synchronisation client, so none of this can be seeded through Graph.

**Where it runs**: a second, dedicated tenant (turning on directory synchronisation is hard to undo, and the JIM test tenant serves Scenarios 035 to 037), synchronised by Cloud Sync's agent on `dc-hybrid`, a fourth forest in the Active Directory lab. Unlike the other three, `dc-hybrid` is never reverted: a revert would roll back what Cloud Sync has already copied and the agent's own credentials. The one-time setup is in `test/integration/ad-lab/README.md`, The hybrid forest.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-038-EntraIdHybrid.ps1`, `test/integration/Setup-Scenario-038.ps1` and `test/integration/utils/Scenario-038-Data.ps1`, with Scenario 036's harness for Graph and the lab's LDAP helpers for Active Directory (`Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Hybrid`).

**Seed**: four people and two groups, in an organisational unit of the run's own under `OU=CloudSync`, the unit Cloud Sync synchronises. Person 01 stays synchronised throughout; Person 02 and the group Switched have their Source of Authority switched and switched back; Person 04 is switched with them, and stays with Entra ID; Staff holds the first three people. Account names are built from a ten-character tag of the run id, since `sAMAccountName` holds 20 characters.

**Configuration**: the inbound rules flow `sourceOfAuthority` into a Metaverse Attribute, Source of Authority, which the setup makes. Three outbound rules: one naming Person 01 alone, writing a job title Entra ID must refuse; and one for users and one for groups, each scoped to Source of Authority equalling `cloud` with the Deprovisioning Action at its default, writing a department and a description.

**Checks** (only `-Step All` is meaningful):
- **Synchronised:** a Full Import projects every object, each reading `onPremisesDirectory`.
- **ExportRefused:** the outbound rule writing Person 01's job title is refused by Graph, reported on Person 01 as `RejectedByConnectedSystem` in Graph's words, "on-premises mastered", and the Connector's, and the job title in Entra ID is unchanged. The other people are outside every outbound rule's scope and stay joined to their one Metaverse Object each, with no Pending Export staged and no disconnect or deprovisioning outcome, since no rule ever covered their accounts.
- **SwitchToCloud:** Person 02, Person 04 and Switched are switched with `onPremisesSyncBehavior`, by the harness as the CI app: the Connector's app does not hold the permissions for it, and the Connector never needs them. All three must come to read as `cloud`, from `onPremisesSyncEnabled` alone, and the others stay as they were. How JIM came to read them (after how many of up to three Delta Imports, or only after a Full Import) is recorded with the run's observations.
- **CloudExport:** all three are now in the scope of the outbound rules for cloud-managed objects and are exported to: Graph holds the department on both users and the description on the group, the export reports no error but Person 01's refusal, and a Delta Import confirms the exports, leaving nothing staged.
- **SwitchBack:** Person 02 and Switched are switched back. Until Cloud Sync takes a switched-back object over, Graph reports it as a cloud object, so the step records what JIM reads for the two in between, waits for the takeover, and changes both objects in Active Directory if Cloud Sync has not come within six minutes. Both must then come to read `onPremisesDirectory`; how (over up to eight Delta Imports, or only after a Full Import) is recorded, beside what Microsoft Graph's changes and reads by id give for the two at the takeover. Out of the cloud-managed rules' scope again, each stays joined to its one Metaverse Object with nothing staged and no disconnect or deprovisioning outcome in any of the step's synchronisations, and a further export reports no error but Person 01's refusal. Person 04, still cloud-managed, still holds the department JIM wrote.

What Graph reports for `onPremisesSyncEnabled` at each stage is printed, with what the synchronisation reported for the objects leaving scope and what Entra ID holds on them after the takeover.

**Cleanup and safety**: the run's organisational unit is deleted, and Cloud Sync deletes its objects from Entra ID on its next cycle; anything still managed in Entra ID is deleted by the harness. A run first deletes any unit a failed run left. The snapshot of the tenant's own accounts is compared as in Scenario 036. The tenant's `blockCloudObjectTakeoverThroughHardMatchEnabled` is left as it is found. Microsoft's procedure for a switch back turns it off first. The lab's tenant was found with it off and switched back without it being touched, until it was turned on by hand on 2026-12-18 to prove the path that turns it off; it has stayed on since. SwitchBack prints what Graph returns for it, turns it off as the CI app only if it finds it on, and the cleanup then turns it on again first, a block left off failing the run. Each change is read back until Graph shows it, for up to five minutes: on the first run that found the block on, the CI app turned it off and on again, but a read straight after turning it on still returned it off (run 50322749212); with the wait, run 50350936926 passed, Graph reading each change after 10 seconds. Waiting for Cloud Sync is bounded by `-SyncTimeoutMinutes` (default 20).

#### Scenario 039: Entra ID at Scale

**Status**: implemented for [#3053](https://github.com/TetronIO/JIM/issues/3053). On request only: never part of `-Scenario All`, never nightly.

**Purpose**: how the Connector performs against a real tenant at a template's size: how long provisioning, changes, deletions and a Full Import take, and how many objects a second each moves, with Graph's own limits and eventual consistency in the way.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-039-EntraIdScale.ps1` and `test/integration/utils/Scenario-039-Data.ps1`, with Scenario 036's configuration (`Setup-Scenario-036.ps1 -InitialPassword $false`: a password is another write per user, and Scenario 036 proves it) and harness.

**Population**: the template's users and groups (`Get-TemplateScale`). Person *i* reports to person *i*/10; the first group, All Staff, holds everyone, so one group's membership goes far beyond Graph's 20 members a request; each person joins the other groups in turn up to the template's average memberships.

**Checks** (only `-Step All` is meaningful):
- **Provision:** every user and group exported, confirmed by Full Import, counted in Graph, and a sample of 20 people read back attribute by attribute.
- **Changes:** a tenth of the people get a new job title and a tenth move between groups, confirmed by Delta Import.
- **Leavers:** a hundredth leave scope and are deleted (Deprovisioning Action Delete), and their reports move to the leavers' own managers, as an HR system moves them; all confirmed by Delta Import. A report left naming a deleted leaver would name someone Entra ID no longer holds, which JIM holds as an unwritable reference by design (#1398).
- **Full Import:** a Full Import and Full Synchronisation of everything find nothing to export.

The Connected System writes at 20 a second, Graph's limit for an application in a tenant.

**Timings**: every Run Profile's duration, and its objects a second, are printed and written to `results/scenario-039-<template>-<time>.json`, with the tenant's object count before and after. The worker's own timings are captured as for any scenario.

**The tenant's limit**: before writing anything, the run reads the tenant's `directorySizeQuota` (the CI app holds `Organization.Read.All`) and stops, naming the room left, unless its users and groups fit with a tenth of the limit free. The test tenant's limit is 300,000, after `tetronjim.tetron.io` was verified. A deleted user counts in full while it is in deleted items. Purged, it counts for a quarter for 30 days, measured on the test tenant: 455 objects, 555 after creating 100 users, 480 after purging them. So back-to-back runs of the largest sizes can run out of room within a month.

**Cleanup**: everything the run made is deleted in `$batch` requests of 20 (`Remove-EntraIdConnectorLabObject`, batched since this scenario, so a failed scale run's leftovers never hold up 036 and 037). The CI app then purges the run's users from deleted items (`Remove-EntraIdConnectorLabDeletedUser`; it holds `User.DeleteRestore.All`). Graph lets no application purge a group, so the template's groups stay in deleted items for their 30 days.

**Running it**: from `entra-connector.yml`, with scenario 39 and a template; the job allows almost the six hours a GitHub-hosted job may take. Locally, `JIM_SSO_ENTRA_GRAPH_TOKEN` expires within the hour, so a long local run's purge fails; purge with a fresh token. Like 036 and 037 it replaces the Connector app's certificate, so it never runs while they do.

#### Scenario 040: Entra ID at Scale, Stand-in

**Status**: implemented for [#3053](https://github.com/TetronIO/JIM/issues/3053). Part of `-Scenario All` on the container directory types, so Pre-Release runs it once at its first pass's template; never on the Active Directory lab. The Scale templates are run by hand.

**Purpose**: how JIM performs reading a large tenant, at every template up to `Scale1m80Groups`: how long a Full Import, a Delta Import and their synchronisations take, and how many objects a second each moves. It measures reading only. The Connector writes no faster than Graph's 20 writes a second per application whatever answers it, so a million users would take days to provision whatever the tenant; writing at scale is Scenario 039's, against the real tenant.

**The stand-in**: `test/JIM.TestGraphService`, which serves `MockGraphTenant`, the simulated tenant the unit suite drives in process (as the SCIM test service provider serves `MockScimProvider`), indexed so a million objects cost no scans. The runner builds it and starts it (compose profile `graph`) for Scenario 040 only. On `jim-network` it answers for `login.microsoftonline.com` and `graph.microsoft.com`, from a certificate it makes at start for those names, which the scenario adds to JIM's Trusted Certificates, so JIM runs unchanged. While it runs nothing on the network reaches the real Microsoft Graph, which is why it never starts alongside Scenarios 036 to 039. It records its own writes for delta rounds, a membership or ownership write with who was added and who removed (`members@delta`, `owners@delta`), and a deleted object leaves its groups and its reports' manager, as in Graph. Its harness controls (`/_stand-in/seed`, `/_stand-in/changes`, `/_stand-in/throttle`, `/_stand-in/lag` and `/_stand-in/summary`) are published on the host's loopback only.

**Answering late** ([#3220](https://github.com/TetronIO/JIM/issues/3220)): the stand-in can be told to answer reads from before the writes that precede them, as Microsoft Graph does while its replicas catch up. A live tenant answers late only when it happens to, so until the stand-in could do it on purpose, what JIM does about it had been seen working in live runs and never proven by a test. It is off unless set, and Scenario 040 does not set it.

| Control | What it does |
|---------|--------------|
| `POST /_stand-in/lag` with `{"properties": true, "creations": true, "members": true, "reads": 0}` | Sets which reads lag the writes that follow. `properties`: a changed object still reads as it was, in a list and by its id, while a delta round reports its new values. `creations`: a created object is in no list and no delta round, though a read by its id finds it. `members`: a group's members read as they were while a delta round reports who was added and removed, and a read of the members of a group made meanwhile is answered 404. `reads` is how many reads of each object answer so; zero holds them until caught up. A kind switched off shows what it held back. |
| `GET /_stand-in/lag` | The lag in force and how many objects, creations and memberships it holds back. |
| `POST /_stand-in/lag/catch-up` | Shows every read everything held back, as replicas that have all received the writes answer. |
| `POST /_stand-in/lag/fall-behind` with `{"reads": 1}` | Answers reads of what had caught up from before its write again, as a replica that never received the write answers a later read. |

Not lagged: a deletion, a user's manager, a group's owners, and counts. The controls are unit tested on the tenant (`MockGraphTenantLagTests`) and over a socket (`GraphServiceHostTests`), and what JIM does when Graph answers late is proven in process by `EntraIdAnswersLateWorkflowTests` (see [Workflow Tests vs Integration Tests](#workflow-tests-vs-integration-tests)): the Entra ID Connector as it ships, against the same simulated tenant, through JIM's own import, synchronisation and export. No scenario uses the controls yet; they are there for one that needs a real Worker and PostgreSQL behind the same proof.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-040-EntraIdScaleStandIn.ps1`, with Scenario 037's configuration (`Setup-Scenario-037.ps1`). The Connected System signs in with a client secret, which the stand-in accepts from anyone; the sign-ins are 036 and 037's.

**Population**: Scenario 039's, made in process by the stand-in (`MockGraphTenant.Seed`), since a million users cannot be created through Graph requests in any time worth waiting.

**Checks** (only `-Step All` is meaningful):
- **Full Import:** a Full Import and Full Synchronisation project every user and group, counted in the Metaverse, and a sample of 20 people read back.
- **Delta Import:** the stand-in retitles a tenth of the people, moves a tenth between teams and deletes a hundredth (`MockGraphTenant.ApplyChanges`); a Delta Import and Delta Synchronisation bring the Metaverse in line, checked by count and by sample.
- **Delta integrity:** a Delta Import with nothing changed reads nothing.
- **Full Import again:** a Full Import and Full Synchronisation of the whole tenant change nothing.

**Timings**: printed and written to `results/scenario-040-<template>-<time>.json`.

Measured on 2026-12-31 ([#3074](https://github.com/TetronIO/JIM/issues/3074)), one run per template on the same host (16 logical processors, 61 GB of RAM): 100k and 500k on commit `c2d769b3f`, a million users on the same code with the fix for [#3440](https://github.com/TetronIO/JIM/issues/3440). Every run passed with no Error or Fatal lines and no container restarts.

| Step | Scale100k50Groups | Scale500k65Groups | Scale1m80Groups | 1m against 500k |
|------|------------------:|------------------:|----------------:|----------------:|
| Full Import | 28.2s | 150.7s | 361.6s | 2.4x |
| Full Synchronisation | 46.2s | 210.7s | 443.5s | 2.1x |
| Delta Import | 10.1s | 48.2s | 126.5s | 2.6x |
| Delta Synchronisation | 14.1s | 74.3s | 170.6s | 2.3x |
| Delta Import (nothing changed) | 2.0s | 2.0s | 2.0s | 1.0x |
| Full Import (everything again) | 8.0s | 38.2s | 76.3s | 2.0x |
| Full Synchronisation (everything again) | 18.1s | 96.3s | 210.7s | 2.2x |
| Peak memory, all containers | 4.9 GiB | 14.4 GiB | 27.4 GiB | 1.9x |
| Peak memory, `jim.database` | 1.8 GiB | 8.4 GiB | 17.6 GiB | 2.1x |
| Peak memory, `jim.worker` | 1.2 GiB | 3.1 GiB | 6.0 GiB | 1.9x |

Before #3440's fix the Delta Import took 154.5s at a million users, partly because loading each page could read the whole `ConnectedSystemObjects` table. It still grows a little faster than the user count: asking which held group members changed took 31.6s against 10.6s at 500,000 users, and the larger template's groups also hold about 2.3 times as many members, by the templates' averages. Expect runs to vary: one run with the fix took a quarter to a half longer than another in several steps, with no cause found. Memory is sampled from `docker stats`, so a short peak can be missed.

**Running it**: `./Run-IntegrationTests.ps1 -Scenario 40 -Template Scale1m80Groups -DirectoryType OpenLDAP`. It needs no credentials and no directory.

#### Scenario 042: Built-in User Searches

**Purpose**: Prove that the built-in joiner and leaver Predefined Searches find the right Users end to end: HR data imported by a Connector, typed, synchronised to the Metaverse, then searched through the REST API with `Search-JIMMetaverseObject`. It is the only scenario that runs a Predefined Search's criteria.

**Systems**: one source, an HR CSV read by the File Connector. No target and no directory, so a `-DirectoryType All` run executes it once.

The scenario seeds thirteen people of its own and ignores the template. Each is named after its position ("Leaves In 29 Days", "Left Yesterday Disabled"), and they sit either side of every boundary a search draws. Dates are whole days from today (UTC) and at least a day clear of the 30-day edge, so the result does not depend on the time of day; the scenario refuses to start in the last ten minutes before midnight UTC.

| Step | Test Case | Description |
|------|-----------|-------------|
| 1 | **JoiningSoon** | Returns those starting today and in 29 days, and nobody who started yesterday or starts in 32 days |
| 2 | **LeavingSoon** | Returns those leaving today, in 10 days and in 29 days, and nobody who left yesterday or leaves in 32 days |
| 3 | **HaveLeft** | Returns all four past leavers, whatever their Account Enabled value, and not the one leaving today |
| 4 | **LeftButStillEnabled** | Returns the two past leavers whose account is enabled, not the disabled one nor the one with no Account Enabled value |
| 5 | **SortByDate** | Leaving Soon sorted by Employee End Date comes back in date order, ascending and descending |

**Scripts**: `test/integration/scenarios/Invoke-Scenario-042-BuiltInUserSearches.ps1`, configured by `test/integration/Setup-Scenario-042.ps1`

---

#### Scenario 032: Intra-type References

**Status**: implemented for [#2492](https://github.com/TetronIO/JIM/issues/2492). OpenLDAP only.

**Purpose**: since synchronisation pages Object Types in dependency order, references between types resolve in the page loop, and Scenario 008's group-to-user references no longer reach the cross-page reference step. This scenario is that step's end-to-end exercise against a real directory: users have managers and groups contain groups, references within one Object Type that no type order can resolve in the page loop, so about half of each type is deferred to **Resolving cross-page references**, which re-flows their references and replaces the Pending Exports the page loop staged. It is also the step's measurement scenario: it reports the step's duration and reference-value count, so a change to the step can be timed against the same data. Changes to Pending Export staging or the cross-page pass run it alongside Scenario 008 (`src/JIM.Application/CLAUDE.md`).

**Scripts**: `test/integration/scenarios/Invoke-Scenario-032-IntraTypeReferences.ps1`, configured by `Setup-Scenario-008.ps1 -IntraTypeReferences` (Scenario 008's rules plus the manager mappings) and self-populating through `test/integration/Populate-OpenLDAP-Scenario-032.ps1`: in the Source suffix every user but the first reports to user `(i - 1) / 5` and group `g` contains groups `2g + 1` and `2g + 2`, deterministically, while the Target suffix starts empty.

**Steps**: `InitialSync` (and `All`): Full Imports, a Source Full Synchronisation that must run the cross-page step (the scenario fails if the step did not run, since it would no longer exercise it), a Target Full Synchronisation, export and confirming import with no unresolved references; then every user in Target has the right manager and every group the right members, and a repeat Full Synchronisation stages no Pending Export. `-Template` takes Nano to Large.

**Runner handling.** Skipped by the general OpenLDAP population (it asserts on everything it provisions into an empty Target suffix) and refused on any other directory type.

### Phase 2 - Database Scenarios

> The road-mapped numbers here have been renumbered repeatedly as implemented scenarios claimed each range: Partition-Scoped Imports, Synchronisation Rule Scoping and the Scoping Criteria Matrix took 9-11, the Relative-Date Scoping scenarios took 12-13, Attribute Priority (#91) took 14, the SCIM 2.0 Client Connector (#545) took 15, and the JIM SQL Connector matrix ([#170](https://github.com/TetronIO/JIM/issues/170)) takes 16. What was previously listed as "Scenario 016: Database Source/Target" is delivered by the matrix scenario below. Initial Password Provisioning then claimed 17, and Scenarios 018-022 were claimed in turn (see below), so the two remaining planned scenarios are unnumbered until one is started.

#### Scenario 016: JIM SQL Connector Provider x Capability Matrix

**Status**: PostgreSQL passes the default tier (17 of 17 cells, January 2027, [#1452](https://github.com/TetronIO/JIM/issues/1452)); its 500,000-row import has not been run. SQL Server and Oracle are green at every tier. The default tier passes every functional row (17 of 17 cells on Microsoft SQL Server, 20 of 20 on Oracle Database) and `-FullMatrix` adds the 500,000-row scale import on each (18 of 18 and 21 of 21), with none reported as not exercised (August 2026, [#170](https://github.com/TetronIO/JIM/issues/170); Oracle's twentieth row, `Connection.OracleEncryption`, added October 2026, [#2582](https://github.com/TetronIO/JIM/issues/2582)). This is the correctness gate for the JIM SQL Connector.

**Purpose**: drive one capability row per line of the PRD's Testing Requirements table against both priority 1 providers, **Microsoft SQL Server** and **Oracle Database**: full import from a table and from a view, multi-valued and reference import, delta import in both modes plus the fallback path, export (create, update, delete, natural-key and reference), the type-mapping round trip, configuration validation, the encryption Oracle negotiates, the provider driver-shape rows the unit suite cannot reach, and the 500,000-row scale import. Databases are deliberately not retrofitted into Scenarios 001-014; this matrix plus the road-mapped Multi-Source Aggregation scenario are the two vehicles for database regression coverage.

**Scripts**: `test/integration/scenarios/Invoke-Scenario-016-SqlConnectorMatrix.ps1` and `test/integration/Setup-Scenario-016.ps1`.

**Containers**: `sqlserver-hris-a` and `oracle-hris-b` from the `phase2` compose profile. No directory container is involved.

**Parameters** (all Scenario 016 only; the runner refuses to pass them to any other scenario):

| Parameter | Default | Effect |
|-----------|---------|--------|
| `-Provider SqlServer\|Oracle\|Postgres\|Both\|All` | `Both` | Which provider to exercise. `All` is every provider. `Both` is SQL Server and Oracle: it runs the whole matrix against each in turn and is what the pre-release gate uses; naming one provider is the quicker loop, and is the way to avoid the Oracle image entirely while working on SQL Server. |
| `-Quick` | off | The representative subset, for the regular gate (the Scenario 011 tiering precedent). Mutually exclusive with `-FullMatrix`. |
| `-FullMatrix` | off | Everything, including the 500,000-row scale import, which is the bulk of the runtime. Mutually exclusive with `-Quick`. |

With neither switch, the default tier runs every functional row against the chosen provider(s) and leaves out only the scale import.

`-Template` is ignored: the LDAP data-scale templates do not describe a database source, and Scenario 016 seeds its own rows with a deterministic SQL seeder sized by row count.

**Stack-up**: the runner starts the `phase2` containers itself, and starts **only** the ones the requested `-Provider` needs, then waits for each to report healthy before running the scenario. Health, not a TCP connect, is the readiness signal for both: SQL Server accepts connections well before it will answer a query, and Oracle's pluggable database spends its first stretch MOUNTED rather than open READ WRITE. `mysql-test` is in the same profile but stays dormant; it is staged for a provider Scenario 016 does not cover yet.

**Container facts worth knowing** (all from `test/integration/docker/docker-compose.integration-tests.yml`):

- `sqlserver-hris-a` runs `mcr.microsoft.com/mssql/server:2022-latest`. The 2022 image ships **mssql-tools18 only**, so the healthcheck uses the fully qualified `/opt/mssql-tools18/bin/sqlcmd` path (nothing named `sqlcmd` is on `PATH`), with `-C` to trust the self-signed certificate SQL Server generates for itself; tools18 encrypts by default, where the older tools did not, so without `-C` the check fails on every interval no matter how healthy the server is. The SA password comes from `MSSQL_SA_PASSWORD` (the unprefixed `SA_PASSWORD` is deprecated and logs a warning on every start), overridable via `SQL_SA_PASSWORD`. Sized at 4 CPUs / 6GB for the 500,000-row scale run.
- `oracle-hris-b` runs `container-registry.oracle.com/database/free:23.9.0.0` (**Oracle Database Free 23ai**, not the retired Express 21c image). It pulls **anonymously** from Oracle's own registry: no `docker login`, no licence click-through, and no third-party Docker Hub redistribution. The image is 13.6GB. The CDB service is `FREE`; the pluggable database JIM connects to is `FREEPDB1`, set explicitly via `ORACLE_PDB`. Connect to the PDB, never the CDB: application schemas live in the PDB and a CDB connection cannot see them. Sized at 4 CPUs / 8GB, with `shm_size: 2gb` because Oracle puts the SGA in System V shared memory and Docker's 64MB default `/dev/shm` is far too small (see [ORA-00845](#oracle-fails-to-start-with-ora-00845) below).
- Oracle's healthcheck runs the image's own `/opt/oracle/checkDBStatus.sh`. It authenticates as SYSDBA through operating-system authentication (`sqlplus -s /`), so it carries **no credentials at all**, and it fails while the pluggable database is still MOUNTED rather than open READ WRITE, which is exactly the window in which a connection attempt would fail confusingly. Its `start_period` is 600s to cover a first start against an empty named volume, which creates the database from scratch. In practice the warm path is far quicker: on the development host used to validate this work, the container reported healthy about **40 seconds** after `docker compose up`, because the 23.9 image ships a pre-created database in its layers.

**What the setup configures.** Three Connected Systems per provider over the one database, because a Metaverse Object holds one Connected System Object per Connected System (#1331): the source of identity (`Person` and `PersonView`), an app users system (`AppUser`), and an accounts system (`NaturalKeyAccount`, plus `GuidKeyedPerson` on Oracle only); five Run Profiles at page size 10 on each (1,000 for the scale row: the size an administrator would actually configure, and still five hundred pages of keyset paging), an Object Matching Rule on `EMPLOYEE_NUMBER`, one inbound Synchronisation Rule projecting `EMPLOYEES` into the Metaverse, and two outbound rules (three on Oracle) covering the three export shapes: a database-generated `IDENTITY` key, a natural key JIM authors, and Oracle's `RAW(16) DEFAULT SYS_GUID()`. All three share one Object Types document, in which the identity Object Types carry both a change log and a watermark column (the delta rows switch the identity system between the two modes mid-run and put it back) and the export-only Object Types carry neither: only the identity system sets a Delta Import Mode, and a mode's requirements apply to the Object Types selected for synchronisation on the Connected System that has it set (#1424). It also contributes two Metaverse Attributes, `SQL Matrix FTE` (Decimal) and `SQL Matrix Headcount` (LongNumber), because no built-in attribute has those data types and mapping a `NUMBER(9,4)` onto an Integer attribute would round the value that the exact-numeric row exists to protect.

**Oracle connects with Native Network Encryption, its default, and one system with None.** The identity and accounts systems leave Oracle Encryption unset, so they take the connector's default; the app users system is set to None, which stays a supported (lab) setting. `oracle-hris-b`'s listener is at Oracle's defaults, which accept encryption without requiring it, so the connector's REQUIRED negotiation gets AES256 with SHA256 checksumming. Nothing JIM reads back differs between an encrypted session and a plain one, so the seed installs a logon trigger (schema `JIM_S16_AUDIT`, which nobody can log in as) that records what each `JIMTEST` session negotiated, from `V$SESSION_CONNECT_INFO`. JIM opens no connection pool, so its sessions are closed before anything could inspect them afterwards; logon is the only point they can be seen. The `Connection.OracleEncryption` row then requires at least one session with AES and SHA-2, at least one with nothing (the None system), and none with anything else. A previous version ran every Oracle system with None, on the mistaken belief that the listener would refuse REQUIRED; it never did ([#2582](https://github.com/TetronIO/JIM/issues/2582)).

**Database Time Zone is `Australia/Sydney`, and that is load-bearing.** At the UTC default every zone conversion is the identity, so a zone-inversion defect passes unnoticed; that much is a PRD requirement. What is less obvious is that **Europe/London does not work either for this seed**: the seeder derives `START_DATE` as 2020-01-06 plus n days, so a 50-row database never leaves January and February, where London is UTC+00:00 and the conversion is the identity again. Sydney is UTC+11:00 across the seeded range. The zoneless driver-shape row additionally writes a southern-winter date in (where Sydney is UTC+10:00), asserts against it, and restores the original, because a fixed-offset implementation passes a single-season test.

**Seeder timings** (measured on the validation host, Docker Desktop, 16 CPUs / 64GB, warm containers). The seeder is set-based (`INSERT ... SELECT` over a generated series) rather than one statement per row, and it is not the expensive part of the scenario:

| Provider | 50 rows | 500,000 rows |
|----------|---------|--------------|
| Microsoft SQL Server | ~1.2s | **10.0s** |
| Oracle Database Free 23ai | ~2.0s | **34.9s** |

The 500,000-row figures include the change-log and last-modified triggers firing for every seeded row (a statement trigger on SQL Server, a row trigger on Oracle, which is where the difference lies); before the triggers existed the same seeds took 6.8s and 7.9s.

Re-seeding is skipped when a content hash of the generated script matches what the `JIM_SEED_MANIFEST` table records, so an unchanged seed costs one round trip; pass `-Force` to rebuild regardless. On a hash match the seeder still empties the export targets and restores the source rows from the same SQL the seed uses, so a matrix row that mutated the source (the export and delta rows all do) leaves no residue for the next run. The change-log tables and last-modified columns are built, with their triggers, exactly as the two Delta Import guides under `docs/connectors/` prescribe, so the delta rows also prove that DDL; `EMPLOYEES` and `EMPLOYEE_PHONES` additionally carry a `rowversion` column on SQL Server for the `Delta.RowversionWatermark` row.

**Scale import (500,000 rows), measured 2026-08-18** on the same host, `-FullMatrix`, with JIM's PostgreSQL on the runner's `Scale500k` profile (the runner applies it to Scenario 016 `-FullMatrix` automatically). The scale row seeds its own 500,000-row database after the functional rows have run against the 50-row one, and imports the identity Connected System, which reads the table (`Person`) and the view over it (`PersonView`): 1,000,000 objects per run. Peak memory is `docker stats` sampled every two seconds over the import alone.

| Provider | Objects read | Wall-clock | Overall rate | Read + process | Save (1,000,000 creates) | Peak: `jim.worker` | Peak: `jim.database` | Peak: source container |
|----------|-------------:|-----------:|-------------:|---------------:|-------------------------:|-------------------:|---------------------:|-----------------------:|
| Microsoft SQL Server | 1,000,000 | 17m 31s | 951 obj/s | 161s (~6,200 obj/s) | ~14m 50s (~1,120 CSOs/s) | 9.20 GiB | 5.95 GiB | 1.58 GiB of 6 GiB |
| Oracle Database Free 23ai | 1,000,000 | 14m 45s | 1,130 obj/s | 164s (~6,100 obj/s) | 11m 54s (~1,400 CSOs/s) | 9.23 GiB | 6.12 GiB | 2.80 GiB of 8 GiB |

Re-measured 2026-08-19 after type-scoped reference resolution landed (#1285), with the matrix's two #1285 workarounds removed, so `Person` and `PersonView` now genuinely share the integer anchor value space at scale: SQL Server 13m 39s at 1,220 obj/s (worker peak 9.26 GiB), Oracle 16m 16s at 1,024 obj/s (worker peak 10.94 GiB). Against the 2026-08-18 baseline that is one provider a quarter faster and the other 9% slower in the same run of the same code, so the partitioned lookups cost nothing measurable; the spread is run-to-run variance in the save phase.

What the numbers say: the connector's own work (keyset paging at 1,000 rows a page, the per-page related-table query, the `COUNT(*)` on the first page, decimal reading) is the same ~6,000 objects a second on both engines and is not where the time goes; the run is dominated by JIM's own save phase, which is the import processor's and identical for every connector. Neither database server was under any pressure (SQL Server sat at a quarter of its 6 GiB limit, Oracle Free at 2.8 GiB of 8 GiB with its own SGA and PGA ceilings at 1.5 GiB and 2 GiB), so the phase2 compose sizing needs no change. The worker's ~9.2 GiB peak is the import processor holding every read object until the save phase (5 to 6 GB of GC heap per 1,000,000 objects at the end of the read phase) and is linear in the size of the import rather than unbounded; it is a property of the processor, not the connector, and is the same figure a directory import of that size shows. Two product defects the run surfaced are fixed in the same stack: 120 rows whose zoneless `LAST_MODIFIED` fell in the Sydney daylight-saving gap failed the row, and a finished import's Activity read "0 / 0" and "Recording results". A third, that SQL Server date and time parameters were bound as the legacy `datetime` and rounded to a 1/300-second grid, only became visible once the Activity's processed count was real: the Watermark Column delta cell had been re-reading the newest row on every run.

**Image pinning**: both database images use mutable tags on purpose. `engineering/DEPENDENCY_PINNING.md` row 9 records integration test images as an accepted exception to digest pinning (test-only, never shipped, chosen for connector compatibility testing rather than supply chain assurance) and updates them manually as needed. Do not digest-pin them without changing that policy row first.

#### Still road-mapped

> Renumbered repeatedly, for the reason given at the top of this phase: 18 was claimed by Writeback To Source ([#1284](https://github.com/TetronIO/JIM/issues/1284)), 19 by Auxiliary Classes ([#492](https://github.com/TetronIO/JIM/issues/492)), 20 by Password Synchronisation ([#1119](https://github.com/TetronIO/JIM/issues/1119)), 21 by Run Profile Safeguards ([#1618](https://github.com/TetronIO/JIM/issues/1618)) and 22 by OpenLDAP Password Policy ([#1702](https://github.com/TetronIO/JIM/issues/1702)), all of which needed a scenario before either of the two below was started. The two below therefore carry no number: each takes the next free one when work on it starts. Scenario numbers are file names, not a priority order.

- **Multi-Source Aggregation** - two database sources (SQL Server + Oracle) feeding the metaverse, exercising join rules across sources, attribute precedence (each source authoritative for different attributes), and database data-type mapping. Targets Samba AD plus a CSV reporting export. Sequenced after Scenario 016 is green: the matrix is the correctness gate, and this is the cross-technology regression breadth that follows it.
- **Performance Baselines** - run each scenario across template scales, measuring import/sync/export time and memory to establish thresholds and identify bottlenecks.

---

## Setup & Configuration

### Prerequisites

- Docker and Docker Compose v2
- PowerShell 7+ (cross-platform)
- JIM built and ready (`dotnet build JIM.sln`)
- 8GB+ RAM available for containers
- 32GB+ disk space for larger templates

### Initial Setup

1. **Clone Repository** (if not already):
   ```bash
   git clone https://github.com/TetronIO/JIM.git
   cd JIM
   ```

2. **Verify Docker**:
   ```bash
   docker --version
   docker compose version
   ```

3. **Review Compose Configuration**:
   ```bash
   cat test/integration/docker/docker-compose.integration-tests.yml
   ```

### JIM Configuration via PowerShell Module

Integration tests require JIM to be configured with Connected Systems, Synchronisation Rules, and Run Profiles. This is automated using the **JIM PowerShell Module** ([#176](https://github.com/TetronIO/JIM/issues/176)) with **API Key Authentication** ([#175](https://github.com/TetronIO/JIM/issues/175)).

#### Why PowerShell Module?

- **Maintainable**: Uses supported JIM APIs, not direct database manipulation
- **Testable**: The module itself is tested, increasing confidence
- **Reusable**: Same cmdlets used for production automation
- **Documented**: Clear, readable configuration scripts

#### Authentication for Non-Interactive Testing

Tests authenticate using API keys (sent as bearer tokens in the `Authorization` header), avoiding the need for SSO/browser interaction:

```powershell
# API key stored as environment variable or GitHub secret
Connect-JIM -ApiKey $env:JIM_API_KEY -BaseUrl "http://localhost:5203"
```

#### Example: Configure JIM for Scenario 001

```powershell
# test/integration/Setup-Scenario-001.ps1

param(
    [string]$ApiKey = $env:JIM_API_KEY,
    [string]$BaseUrl = "http://localhost:5203"
)

Import-Module JIM.PowerShell

# Connect to JIM
Connect-JIM -ApiKey $ApiKey -BaseUrl $BaseUrl

# Create HR CSV Connected System (Source)
$hrSystem = New-JIMConnectedSystem -Name "HR CSV" `
    -ConnectorType "CSV" `
    -Configuration @{
        FilePath = "/connector-files/hr-users.csv"
        Delimiter = ","
        HasHeader = $true
        AnchorAttribute = "employeeId"
    }

# Create Samba AD Connected System (Target)
$adSystem = New-JIMConnectedSystem -Name "Panoply AD" `
    -ConnectorType "LDAP" `
    -Configuration @{
        Server = "samba-ad-primary"
        Port = 389
        BaseDN = "DC=panoply,DC=local"
        BindDN = "CN=Administrator,CN=Users,DC=panoply,DC=local"
        BindPassword = "Test@123!"
        UserContainer = "OU=Users,OU=Corp,DC=panoply,DC=local"
    }

# Create Inbound Synchronisation Rule (HR -> Metaverse)
New-JIMSyncRule -Name "HR Users Inbound" `
    -ConnectedSystemId $hrSystem.Id `
    -Direction Inbound `
    -ObjectType "user" `
    -MetaverseObjectType "person" `
    -JoinRules @(
        @{ CSAttribute = "employeeId"; MVAttribute = "employeeId" }
    ) `
    -AttributeFlows @(
        @{ Source = "employeeId"; Target = "employeeId"; Type = "Direct" }
        @{ Source = "firstName"; Target = "givenName"; Type = "Direct" }
        @{ Source = "lastName"; Target = "sn"; Type = "Direct" }
        @{ Source = "email"; Target = "mail"; Type = "Direct" }
        @{ Source = "department"; Target = "department"; Type = "Direct" }
        @{ Source = "title"; Target = "title"; Type = "Direct" }
    )

# Create Outbound Synchronisation Rule (Metaverse -> AD)
New-JIMSyncRule -Name "AD Users Outbound" `
    -ConnectedSystemId $adSystem.Id `
    -Direction Outbound `
    -ObjectType "user" `
    -MetaverseObjectType "person" `
    -AttributeFlows @(
        @{ Source = "givenName"; Target = "givenName"; Type = "Direct" }
        @{ Source = "sn"; Target = "sn"; Type = "Direct" }
        @{ Source = "mail"; Target = "mail"; Type = "Direct" }
        @{ Source = "department"; Target = "department"; Type = "Direct" }
        @{ Source = "title"; Target = "title"; Type = "Direct" }
        @{ Source = "employeeId"; Target = "employeeNumber"; Type = "Direct" }
    )

# Create Run Profile
New-JIMRunProfile -Name "HR to AD Full Sync" `
    -Steps @(
        @{ ConnectedSystemId = $hrSystem.Id; Type = "FullImport" }
        @{ Type = "FullSynchronisation" }
        @{ ConnectedSystemId = $adSystem.Id; Type = "Export" }
    )

Write-Host "Scenario 001 configuration complete" -ForegroundColor Green
```

#### Dependencies

| Dependency | Issue | Status | Notes |
|------------|-------|--------|-------|
| API Key Authentication | [#175](https://github.com/TetronIO/JIM/issues/175) | **✅ Complete** | API key authentication fully functional for all endpoints |
| PowerShell Module | [#176](https://github.com/TetronIO/JIM/issues/176) | **✅ Complete** | Core cmdlets implemented and tested |

Both dependencies above are complete (see the Dependencies table). API key authentication works for all verbs (GET/POST/PUT/DELETE), and the core cmdlets (`Connect-JIM`, `Get-JIMConnectorDefinition`, and the `*-JIMConnectedSystem` / `*-JIMRunProfile` / `*-JIMSyncRule` families) are implemented and tested. The one known gap is a schema-import cmdlet: Synchronisation Rules need object-type IDs from the imported connector schema.

---

## Running Tests Locally

**Use the runner.** `Run-IntegrationTests.ps1` (see [Quick Start](#-quick-start)) is the supported way to run tests locally; it stands up the stack, populates data, configures JIM, runs the scenario, and tears down, for any scenario, template, and directory type. Everything below is for low-level debugging only.

**Driving the pieces by hand** (when you need to inspect state between stages): stand up the environment with `Start-IntegrationTestEnvironment.ps1`, create an API key with `Setup-InfrastructureApiKey.ps1`, then invoke a scenario script directly (see the [Manual step-by-step](#-quick-start) block in Quick Start). Scenario 002 and Scenario 008 need two Samba AD instances, brought up with the `scenario-002` compose profile:

```powershell
docker compose -f test/integration/docker/docker-compose.integration-tests.yml --profile scenario-002 up -d
```

**Alternative all-Phase-1 invoker:** `./test/integration/Invoke-IntegrationTests.ps1 -Template Medium -Phase 1` stands up every Phase 1 system, runs all scenarios, collects results to `test/integration/results/`, and tears down. Prefer `Run-IntegrationTests.ps1 -Scenario All` unless you specifically need this script.

**Phase 2 (database):** Scenario 016 (JIM SQL Connector matrix) is runnable through the runner in the ordinary way; it starts the `phase2` containers it needs itself, so no separate `--profile phase2` step is required. To drive the containers by hand for debugging, bring up only what you need rather than the whole profile:

```powershell
docker compose -f test/integration/docker/docker-compose.integration-tests.yml --profile phase2 up -d sqlserver-hris-a oracle-hris-b
```

The remaining database scenarios (Multi-Source Aggregation and Performance Baselines) are still road-mapped.

---

## CI/CD Integration

The pre-release regression runs in GitHub Actions through `.github/workflows/pre-release.yml` (`jim-pre-release`), on a dedicated self-hosted runner; the workflow's header comment is the full reference. The other CI jobs that run against real infrastructure are the `database-tests` and `ldaps-tests` tiers in `engineering/TESTING_STRATEGY.md` (every PR) and the Active Directory lab (`ad-lab.yml`, nightly).

### Triggering a Run

It starts by itself on every push to `main` that changes `VERSION` (that is, when a release pull request merges), and can be started by hand: **Actions** > **jim-pre-release** > **Run workflow**, on `main` (the runner group refuses any other branch). It runs `-PreRelease -Parallel -ContinueOnFailure`: every scenario against Samba AD (Medium), OpenLDAP (Large) and 389 Directory Server (Large), the three passes side by side, in ~1h 45m (~15 minutes more on a cold host, for snapshot builds and the Oracle image). It is a correctness gate only: parallel passes share the host, so they never stream to JIM-Bench; performance data comes from serial runs.

### What a Run Does

- **Pauses the host's other runners first.** The suite assumes it owns the host's Docker (it prunes every image it did not build, wipes the build cache and publishes fixed ports), so the job pauses every other runner on its host, each only once idle, and resumes them at the end. A watchdog on the host resumes them if the job dies first. The runner, its group and the pause tool are set up from TetronIO/ci-runners.
- **Reports** a per-directory table in the job summary, uploads `test/integration/results/` (regression reports, lane and scenario logs, worker logs) as an artefact kept for 30 days, and posts a `jim-pre-release` commit status on the SHA it tested: `success` only when every scenario passed.
- **Cleans up** every lane's stack, even after a failure. Nothing is lost by it: the runner resets the stack before every scenario anyway, so a lane left running for diagnosis only holds its *last* scenario's state. What a failed scenario's database holds is captured as it fails instead, in `results/failure-diagnostics-<scenario>-<template>[-<lane>]-<timestamp>.json`: every Activity that did not complete cleanly, and every errored execution item with its error message. Scenario 016's database containers are kept between runs, as locally.

**When to Run**:
- Before creating a release, on the release commit
- After major connector or sync engine changes, before they ship

**The release gate:** `release.yml` and the `/release` skill refuse to release a commit whose `jim-pre-release` status is not `success` (`scripts/Test-ReleaseGate.ps1 -Context jim-pre-release`), once the repository variable `JIM_PRE_RELEASE_GATE_ENFORCED` is `true`. See `engineering/RELEASE_PROCESS.md`.

---

## Writing New Scenarios

### Scenario Script Template

```powershell
<#
.SYNOPSIS
    Test Scenario X: [Brief Description]

.DESCRIPTION
    [Detailed description of what this scenario validates]

.PARAMETER Template
    Data scale template (Micro, Small, Medium, Large, Scale100k50Groups, Scale200k55Groups, Scale500k65Groups, Scale750k70Groups, Scale1m80Groups, Scale100k5kGroups, Scale200k10kGroups, Scale500k25kGroups, Scale750k40kGroups, Scale1m60kGroups)

.EXAMPLE
    ./Invoke-ScenarioX-Name.ps1 -Template Medium
#>

param(
    [Parameter(Mandatory=$false)]
    [ValidateSet("Nano", "Micro", "Small", "Medium", "MediumLarge", "Large", "Scale100k50Groups", "Scale200k55Groups", "Scale500k65Groups", "Scale750k70Groups", "Scale1m80Groups", "Scale100k5kGroups", "Scale200k10kGroups", "Scale500k25kGroups", "Scale750k40kGroups", "Scale1m60kGroups")]
    [string]$Template = "Small"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# Import test utilities
. "$PSScriptRoot/../utils/Test-Helpers.ps1"

Write-Host "Starting Scenario X: [Name]" -ForegroundColor Cyan
Write-Host "Template: $Template" -ForegroundColor Gray

# Test Step 1
Write-Host "`n[Step 1] Description of step..." -ForegroundColor Yellow
# ... perform action ...
Assert-Condition -Condition $result -Message "Expected outcome"

# Test Step 2
Write-Host "`n[Step 2] Description of step..." -ForegroundColor Yellow
# ... perform action ...
Assert-Condition -Condition $result -Message "Expected outcome"

# Summary
Write-Host "`n✓ Scenario X completed successfully" -ForegroundColor Green
```

### Testing Utilities

Create reusable helpers in `test/integration/utils/`:

**`Test-Helpers.ps1`**:
```powershell
function Assert-Condition {
    param(
        [bool]$Condition,
        [string]$Message
    )

    if (-not $Condition) {
        Write-Host "✗ FAILED: $Message" -ForegroundColor Red
        throw "Assertion failed: $Message"
    }

    Write-Host "✓ PASSED: $Message" -ForegroundColor Green
}

function Wait-ForSync {
    param(
        [int]$TimeoutSeconds = 300
    )

    # Poll JIM API for activity completion
    # ... implementation ...
}

function Get-ADUser {
    param(
        [string]$SamAccountName,
        [string]$Server = "localhost",
        [int]$Port = 389
    )

    # LDAP query to get user
    # ... implementation ...
}
```

### Best Practices

1. **Idempotent**: Script should be runnable multiple times safely
2. **Clear Output**: Use colour-coded Write-Host for test steps
3. **Error Handling**: Fail fast with descriptive error messages
4. **Cleanup**: Leave systems in known state after test
5. **Documentation**: Clear parameter descriptions and examples
6. **Assertions**: Use helper functions for consistent assertion messages
7. **Selective Attribute Selection**: Only select attributes that are actually needed for sync flows (see below)

### Development Guidelines

#### Configure JIM Through the PowerShell Module

Integration tests configure JIM exclusively through the **`JIM.PowerShell` module**. The module is JIM's canonical scripting surface and is designed to give one-to-one coverage of the REST API: every endpoint should have a corresponding cmdlet, and tests, automation, and administrators all share the same interface.

The REST API sits beneath the module and tests should not call it directly. Direct SQL against JIM's database is never acceptable for setup or teardown.

**Why**:
- Direct SQL bypasses business logic, validation, and audit trails
- Calling REST endpoints directly hides which capabilities are missing from the supported scripting interface, and lets workarounds masquerade as product
- Tests should validate the same surface that real users and administrators use
- A test that fails because a cmdlet is missing is one of the most valuable signals integration testing produces

**Handling missing PowerShell coverage**:

If a test needs functionality the module does not yet expose, the right move is to build the missing cmdlet, not to drop down to a direct REST call or to SQL. If the underlying REST endpoint is also missing, build that first and add the cmdlet on top of it. Once the gap is closed, return to the test and use the new cmdlet.

That work is part of the test, not a detour from it.

**Example**: Scenario 002 (Directory-to-Directory) was initially blocked because no API existed for partition selection. We documented the gap, created GitHub issue #191 for the missing REST endpoints, implemented the API and the matching cmdlets (`Get-JIMConnectedSystemPartition`, `Set-JIMConnectedSystemPartition`, `Import-JIMConnectedSystemHierarchy`), and only then updated the test scripts.

**Acceptable SQL usage**:
- **External systems only**: Querying Samba AD, test databases, or other external systems being tested
- **Verification queries**: Read-only queries to verify JIM's internal state (never for setup or teardown)
- **Emergency debugging**: Temporary diagnostic queries during development (never committed)

#### Selective Attribute Selection

**BEST PRACTICE**: Integration test setup scripts should only select the attributes that are actually needed for sync flows, rather than selecting all available attributes from the imported schema.

**Rationale** (see [GitHub Issue #227](https://github.com/TetronIO/JIM/issues/227)):
- More representative of real-world ILM configurations
- Reduces unnecessary attribute metadata being loaded and stored
- Improves test performance by processing fewer attributes
- Better simulates how production administrators configure systems

**Implementation**:

Instead of selecting all attributes:
```powershell
# ❌ Don't do this - selects all attributes
$ldapAttrUpdates = @{}
foreach ($attr in $ldapUserType.attributes) {
    $ldapAttrUpdates[$attr.id] = @{ selected = $true }
}
```

Select only the attributes needed for your Synchronisation Rules:
```powershell
# ✅ Do this - select only required attributes
$requiredLdapAttributes = @(
    'sAMAccountName',     # Account Name - required anchor
    'givenName',          # First Name
    'sn',                 # Last Name (surname)
    'displayName',        # Display Name
    'cn',                 # Common Name
    'mail',               # Email
    'userPrincipalName',  # UPN
    'title',              # Job Title
    'department',         # Department
    'distinguishedName'   # DN - required for LDAP provisioning
)

$ldapAttrUpdates = @{}
foreach ($attr in $ldapUserType.attributes) {
    if ($requiredLdapAttributes -contains $attr.name) {
        $ldapAttrUpdates[$attr.id] = @{ selected = $true }
    }
}
```

**Current Implementation**:
- **Scenario 001 (HR to AD)**: Selects 10 LDAP attributes for export (sAMAccountName, givenName, sn, displayName, cn, mail, userPrincipalName, title, department, distinguishedName)
- **Scenario 002 (Directory Sync)**: Selects 11 LDAP attributes for bidirectional sync (adds telephoneNumber for Phone attribute)

---

## Performance Diagnostics

JIM includes built-in performance diagnostics that automatically measure and log operation timings during sync operations. This is invaluable for identifying performance bottlenecks during integration testing.

### Performance Optimisation

JIM's synchronisation hot paths were heavily optimised under [#190](https://github.com/TetronIO/JIM/issues/190). The durable wins:

1. Eliminated O(N×M) query complexity through pre-loaded caching
2. Batch database operations for Metaverse Objects
3. `.AsSplitQuery()` to prevent cartesian explosion on eager-loaded graphs
4. Pre-loaded lookup dictionaries for export rules and Connected System Objects

For current measured run times see [Run-Time Estimates](#run-time-estimates); the diagnostics below are how you profile a specific run.

### Automatic Enablement

Performance diagnostics are automatically enabled in:
- **Worker Service**: 100ms slow operation threshold (logs warnings for operations exceeding this)
- **Unit Tests**: 50ms slow operation threshold (via `GlobalTestSetup.cs` in test projects)

### Viewing Performance Metrics

**During Docker Stack Testing:**

```bash
# View worker logs with timing information
docker logs jim.worker 2>&1 | grep -i "DiagnosticListener"

# Follow logs in real-time during sync operations
docker logs -f jim.worker 2>&1 | grep -i "DiagnosticListener"

# View all worker logs (includes timing in context)
docker logs jim.worker --tail 200
```

**During Unit/Integration Tests:**

```powershell
# Run tests with verbose output to see timing info
dotnet test JIM.Worker.Tests --verbosity normal

# Run specific test with detailed output
dotnet test JIM.Worker.Tests --filter "FullyQualifiedName~SyncImport" --verbosity detailed
```

### Understanding Diagnostic Output

Diagnostic output appears in logs like:

```
DiagnosticListener: FullImport completed in 1234.56ms
DiagnosticListener: ImportPage completed in 45.23ms [pageNumber=1]
DiagnosticListener: ProcessImportObjects completed in 892.10ms [objectCount=100]
```

Operations exceeding the slow threshold are logged at **Warning** level for easy identification.

### Instrumented Operations

The following sync operations are instrumented:

| Operation | Description |
|-----------|-------------|
| `FullImport` | Complete import from a Connected System |
| `CallBasedImport` | Import using connector API calls |
| `FileBasedImport` | Import from file-based connectors |
| `ImportPage` | Single page of paginated import |
| `ReadFile` | File connector file read |
| `ProcessImportObjects` | Processing imported objects |
| `ProcessDeletions` | Processing object deletions |
| `ResolveReferences` | Resolving object references |
| `PersistConnectedSystemObjects` | Database persistence |
| `FullSync` | Full synchronisation cycle |
| `LoadSyncRules` | Loading Synchronisation Rules |
| `LoadObjectTypes` | Loading object types |
| `ProcessConnectedSystemObjects` | Processing CSOs during sync |
| `Export` | Export to Connected System |
| `ExecuteExports` | Executing Pending Exports |

### Adding Custom Instrumentation

When adding new operations that should be timed:

```csharp
using JIM.Application.Diagnostics;

using var span = Diagnostics.Sync.StartSpan("MyNewOperation");
span.SetTag("relevantContext", contextValue);

try
{
    await PerformOperationAsync();
    span.SetSuccess();
}
catch (Exception ex)
{
    span.SetError(ex);
    throw;
}
```

### Path to OpenTelemetry

The diagnostics infrastructure uses `System.Diagnostics.ActivitySource` (the .NET OpenTelemetry API). To export telemetry to external systems like Jaeger, Zipkin, or Azure Monitor, add OpenTelemetry exporters without any instrumentation code changes. See [GitHub Issue #212](https://github.com/TetronIO/JIM/issues/212) for .NET Aspire evaluation.

---

## Prebuilt Samba AD Base Images

The integration test framework uses a custom Samba AD Docker image with the domain already provisioned at build time, rather than the vanilla `samba-ad-dc` image which provisions on first start. This cuts Samba AD startup from ~5 minutes to ~30 seconds.

`Run-IntegrationTests.ps1` builds this image automatically on first use if it is not present locally; subsequent runs reuse the cached image.

These are **empty** domain-provisioned base images. Post-populated snapshots with test data are layered on top of them and covered separately under [Samba AD Snapshot Images](#samba-ad-snapshot-images).

### Image Details

- Base image: `diegogslomp/samba-ad-dc:latest` (supports `linux/amd64` and `linux/arm64`; Docker pulls the correct variant automatically, so Apple Silicon runs natively without Rosetta)
- Published images: `ghcr.io/tetronio/jim-samba-ad:{primary,source,target}`
- Build script: `test/integration/docker/samba-ad-prebuilt/Build-SambaImages.ps1`
- Samba binaries inside the container: `/usr/local/samba/bin/`

### Rebuilding the Base Images

Required after base image updates or password changes.

```powershell
pwsh test/integration/docker/samba-ad-prebuilt/Build-SambaImages.ps1 -Images All
```

### Publishing to GitHub Container Registry (Maintainers Only)

Authenticate with GHCR first. You **must** use a Personal Access Token with the `write:packages` scope; the `gh` CLI token does not include this scope and will fail with `permission_denied: The token provided does not match expected scopes.`

Create a PAT at https://github.com/settings/tokens/new with `write:packages`, then:

```bash
echo YOUR_TOKEN | docker login ghcr.io -u YOUR_GITHUB_USERNAME --password-stdin
```

In Codespaces you can use `gh auth token | docker login ghcr.io -u YOUR_USERNAME --password-stdin` for the login itself, but the underlying token still needs `write:packages` for the push to succeed.

Push the images:

```powershell
pwsh test/integration/docker/samba-ad-prebuilt/Build-SambaImages.ps1 -Images All -Push
```

---

## Samba AD Snapshot Images

For larger templates (Scale100k50Groups, Scale200k55Groups, Scale500k65Groups, Scale750k70Groups, Scale1m80Groups), populating Samba AD with test data (users, groups, memberships) can take **many hours**. To avoid repeating this on every test run, the framework supports **snapshot images**: pre-populated Docker images that start in seconds.

> Note: the long-tail templates (`Scale100k5kGroups`, `Scale200k10kGroups`, `Scale500k25kGroups`, `Scale750k40kGroups`, `Scale1m60kGroups`) are OpenLDAP-only (they hard-fail on Samba AD), so Samba snapshots don't apply. OpenLDAP snapshots are built via [`Build-OpenLDAPSnapshots.ps1`](../test/integration/Build-OpenLDAPSnapshots.ps1) (labels `jim.openldap.snapshot-hash` and `jim.openldap.base-hash`), and 389 Directory Server snapshots via [`Build-DirsrvSnapshots.ps1`](../test/integration/Build-DirsrvSnapshots.ps1) (labels `jim.dirsrv.snapshot-hash` and `jim.dirsrv.base-hash`). For both, a snapshot baked from a stale base image counts as stale, and one file per fixture ([`Get-OpenLDAPBuildHash.ps1`](../test/integration/docker/openldap/Get-OpenLDAPBuildHash.ps1), [`Get-DirsrvBuildHash.ps1`](../test/integration/docker/dirsrv/Get-DirsrvBuildHash.ps1)) defines the image hash, the snapshot hash and the currency check that the image builder, the snapshot builder and the runner all dot-source, so they cannot drift apart. The image hash covers every file in the fixture directory, so there is no file list to maintain. When the runner rejects a snapshot it prints why.

> 389 Directory Server snapshots differ from the other two in how they restore. Docker seeds a fresh named volume from the image layer's `/data`, which for a snapshot image is the base's unpopulated instance, so an "empty volume" rule would start the wrong data. `start-dirsrv.sh` therefore restores by provenance id: it keeps the existing instance only when `/data/.jim-provisioned-id` equals `/data.provisioned/.jim-provisioned-id`, and otherwise replaces `/data` with the populated copy. The snapshot is also committed with the Retro Changelog empty (the plug-in is disabled during population and re-enabled before the commit), which keeps the image small and changes nothing for the scenarios, because JIM takes its watermark at Full Import.

### How Snapshots Work

1. **First run**: The runner detects no snapshot exists, builds one automatically by starting a base Samba container, running the populate scripts, and committing the result as a Docker image
2. **Subsequent runs**: The runner detects the snapshot, uses it as the Samba image, and skips population entirely
3. **Staleness detection**: A SHA256 hash of the populate scripts and `Build-SambaSnapshots.ps1` is stored as a Docker image label (`jim.samba.snapshot-hash`). If you modify any of these files, the hash won't match and the snapshot is rebuilt automatically

### Snapshot Image Tags

| Scenario | Role | Image Tag |
|----------|------|-----------|
| Scenario 001 | Primary AD | `jim-samba-ad:primary-{size}` |
| Scenario 008 | Source AD (APAC) | `jim-samba-ad:source-s8-{size}` |
| Scenario 008 | Target AD (EMEA) | `jim-samba-ad:target-s8-{size}` |

Where `{size}` is the lowercase template name (e.g., `xlarge`, `nano`).

### Manual Snapshot Management

```powershell
# Build snapshots manually (without running tests)
./test/integration/Build-SambaSnapshots.ps1 -Scenario Scenario-008 -Template Scale100k50Groups

# Force rebuild even if hash matches
./test/integration/Build-SambaSnapshots.ps1 -Scenario Scenario-008 -Template Scale100k50Groups -Force

# Ignore snapshots and force live population during a test run
./test/integration/Run-IntegrationTests.ps1 -Scenario Scenario-008-CrossDomainEntitlementSync -Template Scale100k50Groups -IgnoreSnapshots
```

### Backup and Restore

Snapshot images live inside the devcontainer's Docker daemon (Docker-in-Docker). They are **not visible** from the host machine's Docker. Large snapshots (e.g., Scale100k50Groups at ~3.7GB) take hours to build, so backing them up is strongly recommended.

**Export (run inside devcontainer terminal):**

```bash
docker save jim-samba-ad:source-s8-xlarge | gzip > /workspaces/JIM/samba-snapshot-source-s8-xlarge.tar.gz
docker save jim-samba-ad:target-s8-xlarge | gzip > /workspaces/JIM/samba-snapshot-target-s8-xlarge.tar.gz
```

The files appear in your repo workspace directory (bind-mounted from the host). Move them to external storage (NAS, cloud, etc.) from there. The `*.tar.gz` pattern is already in `.gitignore`.

**Restore (run inside devcontainer terminal):**

```bash
docker load < /workspaces/JIM/samba-snapshot-source-s8-xlarge.tar.gz
docker load < /workspaces/JIM/samba-snapshot-target-s8-xlarge.tar.gz
```

The images are restored with their original tags and labels. The integration test runner will detect them automatically on the next run.

### Important Notes

- Snapshots are **preserved during post-test Docker cleanup**; the runner's prune step filters by the `jim.samba.snapshot-hash` label
- Snapshots are **per-scenario and per-size**; a Scale100k50Groups snapshot is not used for a Small run
- If you delete the devcontainer or run `docker system prune -a` inside it, the snapshots are lost
- `docker save`/`docker load` are single-threaded; exporting a 2.7GB image takes a few minutes

---

## Troubleshooting

### Container Issues

**Samba AD won't start**:
```powershell
# Check logs
docker logs samba-ad-primary

# Common issue: Port already in use
netstat -an | Select-String "389"

# Solution: Stop conflicting service or change port mapping
```

### Phase 2 Database Containers (Scenario 016)

**"network jim-network was found but has incorrect label" when starting the JIM stack**: the phase2 database containers were brought up before the JIM stack, against a hand-created `jim-network`. The main compose file owns that network (it is not declared external there), so it refuses to reuse one it did not create, and the JIM stack will not start at all. The runner avoids this by starting the stack first; you only hit it when driving the containers by hand.

Do not fix it by tearing the databases down: Oracle's first boot against an empty volume is the expensive part of the whole scenario. Either recreate the network with the containers still running:

```powershell
docker network disconnect jim-network oracle-hris-b
docker network disconnect jim-network sqlserver-hris-a
docker network rm jim-network
# let the JIM stack create it, then put the databases back
docker network connect jim-network oracle-hris-b
docker network connect jim-network sqlserver-hris-a
```

or add a throwaway overlay that marks the network external for that one run (`networks: { jim-network: { name: jim-network, external: true } }`) and pass it as an extra `-f` after `docker-compose.override.yml`. Neither belongs in the repository.

**Driving the scenario from a Windows host rather than the devcontainer**: the `jim-*` shell aliases do not exist there. The equivalents are `docker compose -f docker-compose.yml -f docker-compose.override.yml --profile with-db up -d --build` and `pwsh -NoProfile -File ./test/integration/Run-IntegrationTests.ps1 ...`. You will also need a `.env`: the worktree does not inherit the main clone's copy, and `JIM_INFRASTRUCTURE_API_KEY` must be present before `jim.web` first starts or the scenario's API calls all fail authentication. The Keycloak image comes from quay.io, which times out often enough to be worth a bare `docker pull quay.io/keycloak/keycloak:<tag>` retry before concluding anything is wrong.

**Oracle takes a long time to start**:
```powershell
# Follow the start-up and wait for: "DATABASE IS READY TO USE!"
docker logs -f oracle-hris-b

# What the runner waits on: the container's own health status
docker inspect --format='{{.State.Health.Status}}' oracle-hris-b
```

What to expect: a **cold first run is dominated by the 13.6GB image pull**, not by Oracle itself. After that, a start against an existing `oracle-data` volume is quick, and even a start against an empty volume is far quicker than the Express-era 10-15 minutes because the Free 23ai image ships a pre-created database in its layers; on the development host used to validate this work, the container reported healthy about 40 seconds after `docker compose up`. The healthcheck's `start_period` is 600s to cover the slow path, so a long wait is tolerated rather than expected.

**Reading the Oracle healthcheck's exit code**: the check runs the image's own `/opt/oracle/checkDBStatus.sh`, which exits with:

| Exit code | Meaning |
|-----------|---------|
| `0` | Database open and usable |
| `1` | The database role is neither PRIMARY nor STANDBY |
| `2` | The pluggable database is not open in the required mode (typically still MOUNTED, i.e. still starting) |
| `3` | SQL\*Plus execution failed (the instance is not up, or SQL\*Plus could not run at all) |

```powershell
# Run the status script by hand and read the exit code
docker exec oracle-hris-b /opt/oracle/checkDBStatus.sh; $LASTEXITCODE
```

Exit code 2 during start-up is normal and self-clearing; it is the entire reason the healthcheck is preferred to a TCP probe. Exit code 2 that never clears, or exit code 3, means the instance itself is in trouble: read `docker logs oracle-hris-b`.

<a id="oracle-fails-to-start-with-ora-00845"></a>

**Oracle fails to start with ORA-00845**: Oracle puts the SGA in System V shared memory, and Docker's default 64MB `/dev/shm` is far too small for it. The compose definition sets `shm_size: 2gb` on `oracle-hris-b` for exactly this reason; ORA-00845 in the container logs means that setting has been lost, overridden, or the container was started outside the compose file.

**Connecting to Oracle manually for debugging**:
```powershell
docker exec oracle-hris-b sqlplus -s 'system/"Test@123!"@//localhost:1521/FREEPDB1'
```

The password **must be double-quoted inside the connect string**. It contains `@`, which EZConnect otherwise reads as the host separator, so an unquoted password silently produces a nonsense connect descriptor rather than an authentication error. This was the defect in the previous healthcheck, and it is why the current one authenticates through operating-system authentication (`sqlplus -s /`) and carries no credentials at all. Note also that `FREEPDB1` is the pluggable database; connecting to the `FREE` CDB service instead will not see the application schemas.

**Connecting to SQL Server manually for debugging**:
```powershell
docker exec sqlserver-hris-a /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P 'Test@123!' -Q "SELECT @@VERSION"
```

The 2022 image ships mssql-tools18 only, and nothing named `sqlcmd` is on `PATH`, so the fully qualified path is the only one that resolves. `-C` trusts the self-signed certificate SQL Server generates for itself; tools18 encrypts by default, so the command fails without it however healthy the server is.

**PostgreSQL connection refused**:
```powershell
# Check if the container is running
docker ps | Select-String "postgres"

# No ports are published to the host, so test from inside the container
docker exec postgres-target pg_isready -U jimtest
```

`postgres-target` is started only by `-Provider Postgres` or `All`, and `mysql-test` by no scenario yet, so "not running" is otherwise the expected state.

### Data Population Issues

**Populate script fails with "Access Denied"**:
```powershell
# Ensure Samba AD is fully initialised
Start-Sleep -Seconds 120

# Verify admin credentials
docker exec samba-ad-primary samba-tool user list
```

**CSV files not found**:
```powershell
# Verify volume mount
docker volume inspect test-csv-data

# Check file exists
Get-ChildItem /connector-files/test-data/
```

### OpenLDAP Accesslog Issues

**Delta import finds zero changes after modifications were made:**

The OpenLDAP accesslog database uses MDB (Lightning Memory-Mapped Database) with a fixed maximum map size (`olcDbMaxSize`). When the map file reaches this limit, OpenLDAP **silently stops recording changes** (no error, no warning). Delta imports then find zero modifications because the changes were never logged.

**Symptoms:**
- Delta import reports `Total objects: 0` despite changes being present in the directory
- `ldapsearch` on `cn=accesslog` shows no entries after a certain timestamp
- The accesslog `data.mdb` file size matches `olcDbMaxSize` exactly

**Diagnosis:**
```bash
# Check accesslog data file size vs configured limit
docker exec openldap-primary ls -lh /bitnami/openldap/data/accesslog/data.mdb

# Check configured limit
docker exec openldap-primary ldapsearch -x -H ldapi:/// \
  -D "cn=admin,cn=config" -w "Test@123!" \
  -b "cn=config" "(olcSuffix=cn=accesslog)" olcDbMaxSize -LLL
```

If the file size matches `olcDbMaxSize`, the map is full.

**Fix:**

Increase the map size in `test/integration/docker/openldap/scripts/01-add-second-suffix.sh` and rebuild the OpenLDAP container. Current setting: 8 GB (sufficient for Scale100k50Groups / 100K objects with large group membership operations, and tested against Scale100k5kGroups at ~5,000 groups / ~1M memberships). For higher-tier long-tail templates (Scale200k10kGroups through Scale1m60kGroups), raise the limit proportionally; estimate ~10 MB per 1,000 objects for initial population plus additional capacity for sync cycles and group membership writes. Scale1m60kGroups (~1.06M total objects, ~10M memberships) needs at least 32 GB; size headroom generously rather than tuning to the limit.

The map size cannot be reliably increased on a running instance; it requires a container rebuild.

### Scenario Failures

**User not provisioned**:
1. Check JIM logs: `docker logs jim.web`
2. Verify Connected System configured correctly
3. Verify Synchronisation Rule Attribute Flows
4. Check Run Profile executed successfully
5. Review Activity history in JIM UI

**Attribute Flow incorrect**:
1. Review Synchronisation Rule configuration
2. Check attribute precedence rules
3. Verify source attribute populated
4. Check for transformation functions

**Performance degradation**:
1. Check database query performance
2. Review Activity execution times
3. Check container resource limits
4. Monitor memory consumption
5. Check for n+1 query patterns

### Getting Help

- **GitHub Issues**: [Create an issue](https://github.com/TetronIO/JIM/issues/new) with `integration-testing` label
- **Logs**: Always include relevant logs from containers and JIM services
- **Template**: Specify which template size was being used
- **Environment**: Note if running locally or in CI/CD

---

## Appendix

### File Structure

```
JIM/
├── engineering/
│   └── INTEGRATION_TESTING.md                              # This document
└── test/
    ├── JIM.Web.Api.Tests/                                  # API unit tests
    ├── JIM.Models.Tests/                                   # Model unit tests
    ├── JIM.Worker.Tests/                                   # Worker/business logic tests
    └── integration/
        ├── README.md                                       # Quick orientation for the integration test directory
        ├── Run-IntegrationTests.ps1                        # Single-command test runner (recommended)
        ├── Invoke-IntegrationTests.ps1                     # Alternative invoker script
        ├── Start-IntegrationTestEnvironment.ps1            # Starts JIM + directory containers
        ├── Setup-InfrastructureApiKey.ps1                  # Creates API key for testing
        ├── Setup-Scenario-001.ps1                             # Configures JIM for Scenario 001
        ├── Setup-Scenario-002.ps1                             # Configures JIM for Scenario 002
        ├── Setup-Scenario-008.ps1                             # Configures JIM for Scenario 008
        ├── Setup-Scenario-009.ps1                             # Configures JIM for Scenario 009
        ├── Setup-Scenario-010.ps1                            # Configures JIM for Scenario 010
        ├── Setup-Scenario-012.ps1                            # Configures JIM for Scenario 012
        ├── Setup-Scenario-013.ps1                            # Configures JIM for Scenario 013
        ├── Setup-Scenario-014.ps1                            # Configures JIM for Scenario 014
        ├── Setup-Scenario-015.ps1                            # Configures JIM for Scenario 015 (SCIM 2.0 Client Connector)
        ├── Setup-Scenario-016.ps1                            # Configures JIM for Scenario 016 (JIM SQL Connector matrix)
        ├── Setup-Scenario-017.ps1                            # Configures JIM for Scenario 017 (composes Setup-Scenario-001)
        ├── Setup-Scenario-018.ps1                            # Configures JIM for Scenario 018
        ├── Setup-Scenario-019.ps1                            # Configures JIM for Scenario 019
        ├── Setup-Scenario-020.ps1                            # Configures JIM for Scenario 020 (composes Setup-Scenario-017)
        ├── Setup-Scenario-022.ps1                            # Configures JIM for Scenario 022
        ├── Setup-Scenario-023.ps1                            # Configures JIM for Scenario 023 (composes Setup-Scenario-001 -GenerateAccountName -DeriveFromAccountName)
        ├── Setup-Scenario-026.ps1                            # Configures JIM for Scenario 026 (composes Setup-Scenario-001 -GenerateAccountName -DeriveFromAccountName)
        ├── Setup-Scenario-028.ps1                            # Configures Keycloak (kcadm.sh) and JIM for Scenario 028 (SCIM Connector against Keycloak)
        ├── Setup-Scenario-029.ps1                            # Configures JIM for Scenario 029 (HR CSV, the SCIM 2.0 Service Provider and the SCIM 2.0 Client pointed at it)
        ├── Setup-Scenario-031.ps1                            # Synchronises the lab's Active Directory into JIM for Scenario 031 (AD FS sign-in)
        ├── Setup-Scenario-033.ps1                            # Configures JIM for Scenario 033 (two File Connector systems, the unscoped provisioning export rule unless -OmitExportRule)
        ├── Setup-Scenario-034.ps1                            # Configures JIM for Scenario 034 (Scenario 001's substrate, Exchange management through exchange-primary, the Exchange Attribute Flows)
        ├── Setup-Scenario-042.ps1                            # Configures JIM for Scenario 042 (one HR file; start date, end date and account state)
        ├── New-Scenario-016-TestDatabase.ps1                  # Deterministic SQL seeder for Scenario 016
        ├── Add-Scenario-008-Schedules.ps1                      # Optional schedule wiring for Scenario 008
        ├── Populate-SambaAD.ps1                            # Samba AD population (Scenarios 001, 004, 005, etc.)
        ├── Populate-SambaAD-Scenario-008.ps1                  # Samba AD population (Scenario 008)
        ├── Populate-OpenLDAP.ps1                           # OpenLDAP population (general)
        ├── Populate-OpenLDAP-Scenario-008.ps1                 # OpenLDAP population (Scenario 008)
        ├── Populate-OpenLDAP-Scenario-014.ps1                # OpenLDAP population (Scenario 014)
        ├── Populate-OpenLDAP-Scenario-019.ps1                # OpenLDAP population (Scenario 019)
        ├── Populate-OpenLDAP-Scenario-022.ps1                # OpenLDAP population (Scenario 022)
        ├── Populate-OpenLDAP-Scenario-032.ps1                # OpenLDAP population (Scenario 032: managers and nested groups)
        ├── Generate-TestCSV.ps1                            # CSV generation (HR, training, departments)
        ├── Get-OrGenerate-TestCSV.ps1                      # Cached wrapper around Generate-TestCSV
        ├── Test-CsvCache.ps1                               # CSV cache determinism acceptance test
        ├── Build-SambaSnapshots.ps1                        # Build pre-populated Samba snapshot images
        ├── Build-OpenLDAPSnapshots.ps1                     # Build pre-populated OpenLDAP snapshot images
        ├── Build-DirsrvSnapshots.ps1                       # Build pre-populated 389 Directory Server snapshot images
        ├── Wait-SambaReady.ps1                             # Samba AD readiness check
        ├── Wait-SystemsReady.ps1                           # General health check script
        ├── Show-PerformanceTree.ps1                        # Performance reporting
        ├── Analyse-QueryPerformance.ps1                    # Query performance analysis
        ├── Capture-DockerStats.ps1                         # Docker stats sampler (auto-invoked by runner)
        ├── Stream-WorkerLogs.ps1                           # Tails jim.worker logs during a run
        ├── Get-HostFingerprint.ps1                         # Captures host profile for JIM-Bench
        ├── Submit-TestResults.ps1                          # Submits run results to JIM-Bench
        ├── Test-ParallelOptimization.ps1                   # Parallelisation testing
        ├── scenarios/
        │   ├── Invoke-Scenario-001-HRToIdentityDirectory.ps1        # HR CSV -> AD provisioning
        │   ├── Invoke-Scenario-002-CrossDomainSync.ps1              # APAC -> EMEA directory sync
        │   ├── Invoke-Scenario-003-GALSYNC.ps1                      # GAL synchronisation between PANOPLY and RESURGAM (Active Directory lab only)
        │   ├── Invoke-Scenario-004-DeletionRules.ps1                # Deletion rules testing
        │   ├── Invoke-Scenario-005-MatchingRules.ps1                # Matching rules testing
        │   ├── Invoke-Scenario-006-SchedulerService.ps1             # Scheduler service testing
        │   ├── Invoke-Scenario-007-ClearConnectedSystemObjects.ps1  # Clear connector space testing
        │   ├── Invoke-Scenario-008-CrossDomainEntitlementSync.ps1   # Group sync between domains
        │   ├── Invoke-Scenario-009-PartitionScopedImports.ps1       # Partition-scoped import Run Profiles
        │   ├── Invoke-Scenario-010-SyncRuleScoping.ps1             # Synchronisation Rule scoping behaviour
        │   ├── Invoke-Scenario-011-ScopingCriteriaMatrix.ps1       # Scoping criteria evaluation matrix
        │   ├── Invoke-Scenario-012-RelativeDateScoping.ps1         # Relative-date inbound scoping
        │   ├── Invoke-Scenario-013-RelativeDateOutboundScoping.ps1 # Relative-date outbound scoping
        │   ├── Invoke-Scenario-014-AttributePriority.ps1          # Attribute Priority winner resolution (OpenLDAP only)
        │   ├── Invoke-Scenario-015-ScimConnector.ps1              # SCIM 2.0 Client Connector end to end
        │   ├── Invoke-Scenario-016-SqlConnectorMatrix.ps1         # JIM SQL Connector provider x capability matrix
        │   ├── Invoke-Scenario-017-InitialPasswordProvisioning.ps1 # Initial Password provisioning (Samba AD only)
        │   ├── Invoke-Scenario-018-WritebackToSource.ps1          # Writeback into the source Connected System
        │   ├── Invoke-Scenario-019-AuxiliaryClasses.ps1           # LDAP auxiliary object classes (OpenLDAP only)
        │   ├── Invoke-Scenario-020-PasswordSynchronisation.ps1    # Password Synchronisation, outbound
        │   ├── Invoke-Scenario-021-RunProfileSafeguards.ps1       # Run Profile export and deletion-detection limits
        │   ├── Invoke-Scenario-022-OpenLdapPasswordPolicy.ps1     # OpenLDAP password policy discovery (OpenLDAP only)
        │   ├── Invoke-Scenario-023-UniqueValueGeneration.ps1      # Unique Value Generation, release 1 (OpenLDAP or Samba AD)
        │   ├── Invoke-Scenario-024-ActiveDirectoryPasswordPolicy.ps1 # Active Directory password policy (lab only)
        │   ├── Invoke-Scenario-025-ActiveDirectoryDeltaImportIntegrity.ps1 # Active Directory Delta Import integrity (lab only)
        │   ├── Invoke-Scenario-026-DerivedAttributeFlows.ps1      # Metaverse-Derived Attribute Flows (OpenLDAP or Samba AD)
        │   ├── Invoke-Scenario-027-FirstSynchronisation.ps1       # The tested tutorial, run from its docs page (File Connector only)
        │   ├── Invoke-Scenario-028-ScimKeycloak.ps1               # SCIM 2.0 Client Connector against Keycloak's SCIM API
        │   ├── Invoke-Scenario-029-ScimRoundTrip.ps1              # JIM provisioning its own SCIM endpoint (no directory)
        │   ├── Invoke-Scenario-030-ActiveDirectoryFederationTrust.ps1 # AD FS identity provider trust (lab only)
        │   ├── Invoke-Scenario-031-ActiveDirectoryFederationSignIn.ps1 # AD FS sign-in, posted as jim-ad-lab-adfs (lab only)
        │   ├── Invoke-Scenario-032-IntraTypeReferences.ps1        # Cross-page reference step: managers and nested groups (OpenLDAP only)
        │   ├── Invoke-Scenario-033-InitialAdministratorProvisioning.ps1 # The initial administrator provisioned the same way whether the unscoped export rule or the administrator came first (File Connector only)
        │   ├── Invoke-Scenario-034-ExchangeRecipientProvisioning.ps1 # Exchange recipients made through the lab's Exchange server (Active Directory lab only)
        │   ├── Invoke-Scenario-042-BuiltInUserSearches.ps1        # Joining Soon, Leaving Soon, Have Left and Left but Still Enabled find the right Users
        │   ├── data/                                             # Per-scenario data + manifests (incl. Scenario 011 matrix)
        │   └── data/                                              # Scenario-specific CSV overlays (Scenarios 004, 005)
        ├── docker/
        │   ├── docker-compose.integration-tests.yml             # External system containers
        │   ├── docker-compose.ad-lab-adfs.yml                   # AD FS as jim.web's identity provider (Scenarios 030 and 031)
        │   ├── jim-web-https.override.yml                       # HTTPS for jim.web on the Docker network (Scenario 029)
        │   ├── samba-ad-prebuilt/                                # Custom prebuilt Samba AD base image
        │   │   ├── Dockerfile
        │   │   ├── Build-SambaImages.ps1                         # Image build script
        │   │   ├── provision.sh                                  # Domain provisioning
        │   │   ├── post-provision.sh                             # Post-provisioning setup
        │   │   ├── start-samba.sh                                # Container startup
        │   │   └── README.md
        │   ├── openldap/                                          # Custom OpenLDAP image with multi-suffix bootstrap
        │   │   ├── Dockerfile
        │   │   ├── Build-OpenLdapImage.ps1                       # Image build script
        │   │   ├── Get-OpenLDAPBuildHash.ps1                     # Image and snapshot hashes, snapshot tag and currency check
        │   │   ├── acl/                                          # Service account ACLs, limits and password policy
        │   │   ├── bootstrap/                                    # LDIF bootstrap data
        │   │   ├── scripts/                                      # Suffix/accesslog setup scripts
        │   │   └── start-openldap.sh                             # Container startup
        │   ├── scim/                                              # SCIM 2.0 test service provider image (JIM.TestScimServiceProvider)
        │   ├── keycloak-scim/start-keycloak-scim.sh               # Keycloak for Scenario 028: HTTPS from a certificate minted at start
        │   └── dirsrv/                                            # Custom 389 Directory Server image, same two suffixes
        │       ├── Dockerfile
        │       ├── Build-DirsrvImage.ps1                         # Image build script
        │       ├── Get-DirsrvBuildHash.ps1                       # Image and snapshot hashes, snapshot tag and currency check
        │       ├── aci/                                          # ACI recipe (published verbatim in the connector docs)
        │       ├── bootstrap/                                    # LDIF bootstrap data
        │       ├── build/configure.sh                            # Build-time configuration and checks
        │       ├── schema/                                       # jim-extensions schema
        │       └── start-dirsrv.sh                               # Container startup
        ├── utils/
        │   ├── Test-Helpers.ps1                                  # Common test utilities
        │   ├── LDAP-Helpers.ps1                                  # LDAP query functions
        │   ├── Test-GroupHelpers.ps1                             # Group management helpers
        │   ├── CsvCache-Helpers.ps1                              # CSV cache implementation
        │   ├── Resolve-IntegrationScenarioName.ps1               # -Scenario short forms and scenario number
        │   ├── Invoke-IntegrationScenario.ps1                    # Runs one scenario and returns its outcome
        │   ├── Initialize-WorkerLogDirectories.ps1               # Worker log directory preparation
        │   ├── Scenario-016-Helpers.ps1                            # Scenario 016 shared helpers
        │   ├── AdfsSignIn-Helpers.ps1                            # AD FS sign-in checks for Scenario 031 (with AdfsSignInClient.psm1)
        │   └── *.Tests.ps1                                       # Pester tests for the helpers above
        ├── test-data/                                            # Generated CSV test data (gitignored)
        └── results/                                              # Test results output (gitignored)
```

### Container Port Reference

All integration-test containers are internal to the `jim-network` Docker network; **no ports are published to the host**. The JIM containers reach them by container name, and you can `docker exec` in for ad-hoc queries. The ports below are container-internal.

| Container | Role | Port | Protocol |
|-----------|------|------|----------|
| `samba-ad-primary` | Primary directory (single-directory scenarios) | 389 / 636 | LDAP / LDAPS |
| `samba-ad-source` | Cross-domain source (Scenarios 002 & 8) | 389 / 636 | LDAP / LDAPS |
| `samba-ad-target` | Cross-domain target (Scenarios 002 & 8) | 389 / 636 | LDAP / LDAPS |
| `openldap-primary` | OpenLDAP, two suffixes (all directory scenarios; Scenarios 014, 019, 022 and 032 only run here) | 1389 / 1636 | LDAP / LDAPS |
| `dirsrv-primary` | 389 Directory Server, two suffixes (every OpenLDAP scenario except 14, 19, 22 and 32; profile `dirsrv`); JIM connects over LDAPS, the harness's own checks over LDAP inside the container | 3389 / 3636 | LDAP / LDAPS |
| `sqlserver-hris-a` | Phase 2 source: Microsoft SQL Server 2022 (Scenario 016) | 1433 | TCP |
| `oracle-hris-b` | Phase 2 source: Oracle Database Free 23ai, CDB service `FREE`, pluggable database `FREEPDB1` (Scenario 016) | 1521 | TCP |
| `postgres-target` | Phase 2 source: PostgreSQL 16 (Scenario 016) | 5432 | TCP |
| `mysql-test` | Phase 2, MySQL 8: staged for a later JIM SQL Connector provider, not used by Scenario 016 | 3306 | TCP |

The four `phase2` containers publish nothing to the host either: connect to Oracle and SQL Server with `docker exec` (see [Phase 2 Database Containers](#phase-2-database-containers-scenario-16) for the verified commands), and JIM's own containers reach them by container name on `jim-network`.

### Environment Variables

| Variable                    | Default            | Description                          |
|-----------------------------|--------------------|--------------------------------------|
| `INTEGRATION_TEST_TEMPLATE` | `Medium`           | Default template for test runs       |
| `INTEGRATION_TEST_TIMEOUT`  | `7200` (2 hours)   | Maximum test execution time          |
| `SAMBA_ADMIN_PASSWORD`      | `Test@123!`        | Samba AD admin password              |
| `SQL_SA_PASSWORD`           | `Test@123!`        | SQL Server SA password. Compose passes it to the container as `MSSQL_SA_PASSWORD`; the unprefixed `SA_PASSWORD` is deprecated and warns on every start |
| `ORACLE_SYS_PASSWORD`       | `Test@123!`        | Oracle SYS/SYSTEM password (`ORACLE_PWD` inside the container) |
| `POSTGRES_PASSWORD`         | `Test@123!`        | PostgreSQL admin password            |

---

## Current Progress & Known Issues

### Phase 1 Status (as of 2026-10-29) - ✅ COMPLETE

| Component | Status | Notes |
|-----------|--------|-------|
| Infrastructure | ✅ Complete | Samba AD, CSV file mounting, volume orchestration |
| API Endpoints | ✅ Complete | Schema management, Synchronisation Rules, mappings, Run Profiles |
| PowerShell Module | ✅ Complete | Cmdlets cover every implemented scenario (1, 2, 4-32) |
| Scenario 001 | ✅ Complete | 8 lifecycle tests (Joiner, Mover, Mover-Rename, Mover-Move, Disable, Enable, Leaver, Reconnection) plus ImportOnly/SyncOnly diagnostic steps |
| Scenario 002 | ✅ Complete | All 4 tests (Provision, ForwardSync, ReverseSync, Conflict) |
| Scenario 003 | ✅ Complete | GAL synchronisation through both lab Exchange servers: Provision, NoProjection, NoOp, Update, Leaver (Active Directory lab only) |
| Scenario 004 | ✅ Complete | Deletion rules: 6 implemented tests (WhenLastConnector ± recall, AuthoritativeImmediate, AuthoritativeGracePeriod, Manual ± recall). InternalProtection deferred pending Internal MVO support. |
| Scenario 005 | ✅ Complete | Matching rules: 5 tests passing (Projection, Join, DuplicatePrevention, JoinConflict, CaseSensitivity); MultipleRules run separately |
| Scenario 006 | ✅ Complete | Scheduler service (Create, ManualTrigger, AutoTrigger, Overlap, MultiStep, Parallel, Pause) |
| Scenario 007 | ✅ Complete | Clear Connected System Objects (DeleteHistory, KeepHistory, EdgeCases, StrandedSweep, PauseAndClear) |
| Scenario 008 | ✅ Complete | All 8 tests (InitialSync, ForwardSync, DetectDrift, ReassertState, NewGroup, DeleteGroup, LeaverCohort (OpenLDAP only), ImportRuleChange) plus ImportToMV diagnostic step |
| Scenario 009 | ✅ Complete | Partition-scoped import Run Profiles |
| Scenario 010 | ✅ Complete | Synchronisation Rule scoping behaviour: 9 sub-tests covering the full inbound + outbound scope transition matrix, cross-system inline cascade, and criteria persistence (#656) |
| Scenario 011 | ✅ Complete | Scoping criteria evaluation matrix: three tiers (Quick / Default / Exhaustive) covering operator x value-type x group-structure end-to-end via batched per-cell CSO types, plus round-trip persistence and API negative-cell probes |
| Scenario 012 | ✅ Complete | Relative-date inbound scoping: date-driven joiner provisioning and leaver deprovisioning, plus per-run re-evaluation against the live clock (#85) |
| Scenario 013 | ✅ Complete | Relative-date outbound scoping: staged downstream provisioning via the Temporal Scope Reconciler's outbound lane (#892) |
| Scenario 014 | ✅ Complete | Attribute Priority multi-source winner resolution: 12 steps covering winner-takes-all scalar resolution, multi-valued handling, recall/re-election and null/withdrawal/priority-reorder behaviour (OpenLDAP only) (#91) |
| Scenario 015 | ✅ Implemented | SCIM 2.0 Client Connector driven end to end against the containerised test service provider over HTTPS, with the provider's certificate trusted (#545) |
| Entitlement (JIM-to-AD) | ⏸️ Deferred | Requires Internal MVO design |
| Entitlement (Convert Authority) | ⏸️ Deferred | Requires Internal MVO design |
| Scenario 016 | ✅ Implemented | JIM SQL Connector provider x capability matrix against Microsoft SQL Server, Oracle Database and PostgreSQL, with `-Provider` / `-Quick` / `-FullMatrix` coverage control; the runner starts the `phase2` containers the chosen provider needs (#170) |
| Scenario 017 | ✅ Complete | Initial Password provisioning: the credential chain (sign in as the account holder, forced change, self-service change) and the park-then-release loop (Samba AD only) (#1121, #1697) |
| Scenario 018 | ✅ Complete | Writeback into the source Connected System, with a control system proving the rule shape (#1284) |
| Scenario 019 | ✅ Complete | LDAP auxiliary object classes: merge, import, export class convergence, MUST enforcement, Structural Carrier Class provisioning, discovery (OpenLDAP only) (#492) |
| Scenario 020 | ✅ Complete | Password Synchronisation, outbound half: held while switched off, delivered when switched on, coalescing, parked-change retry (Samba AD or OpenLDAP) (#1119) |
| Scenario 021 | ✅ Complete | Run Profile safeguards: export limits (Max creates, updates, deletes), Full Import deletion-detection limits (#1618) and Delta Import deletion limits (#2089) |
| Scenario 022 | ✅ Complete | OpenLDAP password policy discovery: enforcement negative control, discovered values, non-root provisioning with nothing parked, override signal (OpenLDAP only) (#1702) |
| Scenario 023 | ✅ Complete | Unique Value Generation, release 1: generated Account Name, sequence, random and export-mode values; gates, stability, brownfield via Attribute Priority, Start again, exhaustion, surface parity; release 2: never reuse; release 3: probing; release 4: Collision Remediation, derived collisions, Needs Decision, remediation off (#242) |
| Scenario 026 | ✅ Passing (Medium, Samba AD and OpenLDAP) | Metaverse-Derived Attribute Flows: dependency ordering (Account Name, Email, User Principal Name), cross-system inputs in either order (the derived-input mark), stability, Missing Input Behaviour, cycle refusal, surface parity (#1750) |
| Scenario 027 | ✅ Complete | The tested tutorial: runs `docs/getting-started/first-synchronisation.md` from the page and asserts its checkpoints (#1454) |
| Scenario 028 | ✅ Implemented | SCIM 2.0 Client Connector against Keycloak's built-in SCIM API, guarding the Keycloak behaviours #2094 works around (#2349) |
| Scenario 029 | ✅ Implemented | JIM provisioning its own SCIM endpoint: the SCIM 2.0 Service Provider's acceptance test, with the identity provider request forms, conflict, deprovision, restore from the store and the summary Activity (#124) |
| Scenario 030 | ✅ Implemented (lab only) | AD FS identity provider trust: Untrusted, trusted for sign-in from the identity provider's own certificate, Trusted, already trusted (#2355, #2363) |
| Scenario 031 | ✅ Implemented (lab only) | AD FS sign-in: portal, initial administrator, bearer token, `Connect-JIM`, renamed employee, no-role employee, Try It; posted as `jim-ad-lab-adfs` (#2441) |
| Scenario 032 | ✅ Implemented | Intra-type references through the cross-page reference step, exported and asserted manager by manager and member by member; the step's measurement scenario (OpenLDAP only) (#2492) |
| Scenario 033 | ✅ Implemented | Initial administrator provisioning: the unscoped provisioning User export rule provisions an internal Metaverse Object the same way in both orders, through a Delta Synchronisation of another Connected System (#2615) |
| Scenario 042 | ✅ Implemented | The built-in joiner and leaver Predefined Searches return exactly the right Users from imported HR data |
| Multi-Source Aggregation, Performance Baselines | ⏳ Road-mapped | Remaining database scenarios, unnumbered until started: multi-source aggregation (follows Scenario 016 going green) and performance baselines |
| GitHub Actions | ✅ Release gate | `pre-release.yml` runs the pre-release regression when a release PR merges and on demand; `release.yml` requires it once `JIM_PRE_RELEASE_GATE_ENFORCED` is on |

### Remaining Work

- **Entitlement Management** (both deferred scenarios) - blocked on Internal MVO design
- **Multi-Source Aggregation and Performance Baselines** (unnumbered) - sequenced after the Scenario 016 matrix is green ([#170](https://github.com/TetronIO/JIM/issues/170))

### Known Gaps

- **Test data reset (low priority):** between-scenario reset is handled by Step 1 of each scenario's run, and scenarios self-reset via `Reset-JIMSystem -Force`. Residual rough edges: standalone/manual AD cleanup can still emit "user not found" noise, and there is no dedicated metaverse-purge API for testing (reset is via a full DB-volume teardown).

---

## Workflow Tests vs Integration Tests

For many debugging and development scenarios, **Workflow Tests** provide a faster alternative to full integration tests:

| Aspect | Workflow Tests | Integration Tests |
|--------|---------------|-------------------|
| **Execution time** | Seconds | Minutes to hours |
| **External dependencies** | None (in-memory DB, mock connectors, or a product Connector on an in-process transport) | Real systems (Samba AD, databases) |
| **State inspection** | Snapshots after each step | Limited to logs and queries |
| **Debugging** | Easy - run in IDE with breakpoints | Complex - Docker containers |
| **Scale testing** | 1000+ objects in seconds | Depends on external system performance |
| **Use case** | Logic debugging, regression testing | End-to-end validation, production readiness |

**When to use Workflow Tests:**
- Debugging sync logic issues (e.g., issue #234)
- Testing multi-step scenarios (import -> sync -> export -> confirming import)
- Validating state transitions (CSO status changes, PendingExport reconciliation)
- Fast iteration during development

**A product Connector in a workflow test:** `EntraIdAnswersLateWorkflowTests` runs the Microsoft Entra ID Connector itself (`InProcessGraphConnector`, the Connector with its requests answered in process by `MockGraphTenant`, the tenant the stand-in Graph service serves) through the harness's import, synchronisation and export. It is how JIM's handling of a Graph that answers late is proven ([#3220](https://github.com/TetronIO/JIM/issues/3220)): the tenant is told to lag (`MockGraphTenant.LagReads`), the test asserts what JIM reports, holds and sends from the tenant's own request log, and the tenant catches up when the test says so. The same tests prove that every import judges a held export whether or not Graph returns the object ([#3224](https://github.com/TetronIO/JIM/issues/3224)); `ExportSettlingWorkflowTests` proves the same for a Connector that cannot read one object again. Nothing waits: the Connector's waits return at once. The settling window is passed by moving a change's export time back, since the import takes a clock but the synchronisation and the export read the system's.

**When to use Integration Tests:**
- Validating real connector behaviour (LDAP, CSV, database)
- Testing with real external systems
- Pre-release validation
- Performance baseline measurement

See [Developer Guide - Workflow Tests](DEVELOPER_GUIDE.md#workflow-tests) for details on writing and running workflow tests.

---

## Metrics Streaming

Integration test runs stream performance metrics to a central tracking system (JIM-Bench) so that runs from any environment can be compared on equal footing. This produces the Grafana dashboards used to spot regressions and to track long-term throughput trends.

**What is captured:**

- `DiagnosticListener` span durations for sync, import, export, and flush phases
- `MetricsCheckpoint` Information-level log lines for guaranteed throughput tracking at any log level
- Cumulative object count and wall-clock offset tags per span, enabling phase-by-phase throughput profiling
- Host fingerprint (CPU model, core count, memory, kernel, Docker version) so dashboards can normalise results across machines

**Configuration:**

Metrics streaming is opt-in. Set these variables in `.env` (or supply via the runner's environment) to enable streaming:

| Variable | Description |
|----------|-------------|
| `JIM_BENCH_API_URL` | Bench ingestion endpoint (e.g. `https://bench-api.junctional.io`) |
| `JIM_BENCH_API_KEY` | Bench ingestion API key |

For **local devcontainer use**, set both directly in `.env` (the `.env.example` template has commented-out lines ready to uncomment). The devcontainer setup script (`.devcontainer/setup.sh`) prints a pending-action reminder at the end of container creation if `JIM_BENCH_API_KEY` is empty, so you'll notice if streaming is silently disabled. Codespaces users can set the two variables as Codespaces secrets and setup.sh will propagate them into `.env` automatically.

For **CI/CD use**, `scripts/Set-JIMBenchSecrets.ps1` is an interactive helper that provisions the same two values (plus `JIM_BENCH_DISPATCH_TOKEN`) as **GitHub Actions secrets** on the repo; it does not write to your local `.env`.

When either variable is missing the runner skips the streaming step and continues without error, so untracked local runs keep working. See `engineering/plans/done/476-integration-test-metrics-jim-side.md` and the `bench-sync.yml` workflow for end-to-end details.

---

## Related Documentation

- [MVP Definition](plans/done/MVP_DEFINITION.md) - Overall project status
- [Developer Guide](DEVELOPER_GUIDE.md) - Development setup and architecture
- [GitHub Issue #173](https://github.com/TetronIO/JIM/issues/173) - Integration Testing Framework tracking issue
- [GitHub Issue #170](https://github.com/TetronIO/JIM/issues/170) - SQL Database Connector (Phase 2; Scenario 016 is its integration gate)
- [GitHub Issue #175](https://github.com/TetronIO/JIM/issues/175) - API Key Authentication (required for non-interactive testing)
- [GitHub Issue #176](https://github.com/TetronIO/JIM/issues/176) - PowerShell Module (required for JIM configuration)
- [GitHub Issue #238](https://github.com/TetronIO/JIM/issues/238) - Workflow Test Framework
