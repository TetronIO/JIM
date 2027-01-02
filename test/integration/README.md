# JIM Integration Testing

End-to-end integration tests for JIM against real external systems running in Docker containers.

## Quick Start

**Recommended: Single command to run everything**

```powershell
# From anywhere in the repo - runs full lifecycle
# Use Micro for Codespaces/CI, Small for local development
pwsh test/integration/Invoke-IntegrationTests.ps1 -Template Micro

# With debugging (keeps containers running after tests)
pwsh test/integration/Invoke-IntegrationTests.ps1 -Template Micro -SkipTearDown

# For minimal testing (3 users)
pwsh test/integration/Invoke-IntegrationTests.ps1 -Template Nano

# Large-scale test with reduced logging and no change tracking
pwsh test/integration/Run-IntegrationTests.ps1 -Template Large -LogLevel Warning -DisableChangeTracking

# One scenario: its number, Scenario-NNN, its descriptive name or its full name all work
# (5, Scenario-005, MatchingRules, Scenario-005-MatchingRules); an unknown one fails at once with the list
pwsh test/integration/Run-IntegrationTests.ps1 -Scenario 005 -DirectoryType OpenLDAP

# Customer-representative directory write performance (OpenLDAP; see warning below)
pwsh test/integration/Run-IntegrationTests.ps1 -Scenario Scenario-008-CrossDomainEntitlementSync -Template Large -DirectoryType OpenLDAP -DurableDirectoryWrites

# Real Windows Server domain controllers (needs the Hyper-V lab host and the JIM_AD_LAB_* variables; see "Active Directory lab" below)
pwsh test/integration/Run-IntegrationTests.ps1 -Scenario 008 -Template Small -DirectoryType ActiveDirectory

# The pre-release gate with its three directory passes side by side, one isolated stack ("lane") each.
# Samba AD's JIM is on localhost:5200, OpenLDAP's on 5300, 389 Directory Server's on 5400. Each lane's full
# output goes to results/logs/lane-<DirectoryType>-<timestamp>.log; see engineering/INTEGRATION_TESTING.md.
pwsh test/integration/Run-IntegrationTests.ps1 -PreRelease -Parallel
```

> **⚠ Directory writes are ARTIFICIALLY FAST by default.** OpenLDAP test containers relax MDB durability (`nosync`, no per-transaction fsync), roughly a 9x write-rate difference (~308 vs ~34 adds/sec measured). This keeps large-template test cycles short, but it is **not what customers experience**: real directories fsync their writes and bound export throughput. Never derive customer-facing performance figures or hardware sizing from a default (fast) run; use `-DurableDirectoryWrites` for representative measurements. The mode is printed in the run configuration and fast/durable performance baselines are kept separate. Samba AD runs are always durable.

This will automatically:
1. Reset any existing environment (clean slate)
2. Start Samba AD and JIM containers
3. Wait for systems to be healthy
4. Create infrastructure API key
5. Populate test data (users, groups, CSV files)
6. Run Scenario 001 (HR to Enterprise Directory)
7. Report results
8. Tear down containers and volumes

## Reset Environment

To reset JIM to a clean state (e.g., between test runs):

```powershell
# From repo root - tears down everything
./Reset-JIM.ps1

# Reset and restart immediately
./Reset-JIM.ps1 -Restart

# Skip confirmation (for CI/CD)
./Reset-JIM.ps1 -SkipConfirmation
```

## Manual Step-by-Step Testing

If you prefer more control:

```powershell
# 1. Reset environment
./Reset-JIM.ps1 -Restart

# 2. Set up infrastructure API key
pwsh test/integration/Setup-InfrastructureApiKey.ps1

# 3. Generate test data (S001 target directory starts empty; no Populate-SambaAD.ps1 needed)
pwsh test/integration/Generate-TestCSV.ps1 -Template Small

# 4. Run scenarios only (skips setup)
pwsh test/integration/Invoke-IntegrationTests.ps1 -ScenariosOnly

# 5. Clean up when done
./Reset-JIM.ps1
```

## Implementation Status

### Phase 1 Infrastructure
- **Docker Compose Configuration** - External systems containerised
- **Data Population Scripts** - Generate realistic test data
- **Health Checks** - Wait for systems to be ready
- **Test Utilities** - Helper functions for assertions and LDAP queries
- **Lifecycle Management** - Stand up, populate, reset, tear down
- **Infrastructure API Key** - Automatic setup for automation

### Phase 1 Scenarios
- **Scenario 001: HR to Enterprise Directory** - Joiner, Mover, Leaver, Reconnection, with Account Name generated and Email and User Principal Name derived from it
- **Scenario 002: Directory to Directory Sync** - Placeholder (not implemented)
- **Scenario 003: GALSYNC** - GAL synchronisation between PANOPLY and RESURGAM through both Exchange servers: mailboxes and a mail-enabled group become mail contacts in the other forest with X500 proxies, none projected back; Active Directory lab only
- **Scenario 004: Deletion Rules** - MVO deletion triggers and attribute recall
- **Scenario 005: Matching Rules** - Join logic, projection, deduplication
- **Scenario 006: Scheduler Service** - End-to-end scheduled Run Profile execution
- **Scenario 007: Clear Connected System Objects** - Bulk CSO removal workflow
- **Scenario 008: Cross-Domain Entitlement Sync** - Large-scale group/entitlement sync
- **Scenario 009: Partition-Scoped Imports** - Partition filtering on import Run Profiles
- **Scenario 010: Synchronisation Rule Scoping Behaviour** - Inbound/outbound scope transitions, deprovisioning actions, cross-system cascade
- **Scenario 011: Scoping Criteria Evaluation Matrix** - Operator x value-type x group-structure coverage via per-cell CSO/MV types; three coverage tiers (Quick / Default / Exhaustive), round-trip persistence and API negative-cell probes (directory-agnostic; a `-DirectoryType All` run executes it once, in the first directory pass, rather than once per directory type)
- **Scenario 012: Relative-Date Inbound Scoping** - Date-driven joiner provisioning and leaver deprovisioning, re-evaluated each run against the live clock
- **Scenario 013: Relative-Date Outbound Scoping** - Staged downstream provisioning released via the Temporal Scope Reconciler's outbound lane
- **Scenario 014: Attribute Priority** - Multi-source winner resolution across two contributing import Synchronisation Rules (OpenLDAP only)
- **Scenario 015: SCIM 2.0 Client Connector** - End-to-end drive against the containerised SCIM test service provider over HTTPS (directory-agnostic; a `-DirectoryType All` run executes it once, in the first directory pass, rather than once per directory type)
- **Scenario 017: Initial Password Provisioning** - the Initial Password JIM sets on a provisioned account, proven from the account holder's side: sign in with it (Active Directory answers `773`, "correct password, must change"), contrast against a wrong password (`52e`), change it as the account holder, then sign in with the newly chosen one. Also proves the park-then-release loop: a static Initial Password the target genuinely refuses parks every provisioned account with the target's own words recorded against the Synchronisation Rule, and correcting the rule releases them to the Password Delivery Service, delivered within seconds, no re-export required. Samba AD and the Active Directory lab only, because "must change at next sign-in" has no portable equivalent elsewhere; `-Template` is ignored, since the scenario asserts against a single account. This is the only coverage that drives the password channel against a real directory: the connector unit tests assert against a mocked LDAP executor, so they prove what JIM sends and nothing about what a directory does with it
- **Scenario 020: Password Synchronisation** - proves the outbound half of Password Synchronisation: a password change is held while a Connected System is switched off, coalesced to the newest value, and delivered the moment the system is switched on or a live change is queued, all signed in to over LDAP. Runs against Samba AD or OpenLDAP, including the parked-change retry test, which both directories now genuinely refuse a too-short password for (Samba AD's domain minimum, OpenLDAP's ppolicy overlay). Inbound capture (a directory-side password change flowing back into JIM) is a separate capability; see [#1625](https://github.com/TetronIO/JIM/issues/1625)
- **Scenario 022: OpenLDAP Password Policy** - JIM reads the policy an OpenLDAP `ppolicy` overlay publishes (minimum length 12, history 5, maximum age 90 days) and the Initial Passwords it generates from it are accepted by an overlay that provably refuses shorter ones ([#1702](https://github.com/TetronIO/JIM/issues/1702)). JIM binds as a non-root provisioner, because the rootdn is exempt from the policy; a negative control (a 5-character change refused with a constraint violation) is what gives "nothing parked" its meaning. OpenLDAP only; `-Template` is ignored (one Micro export)
- **Scenario 023: Unique Value Generation** - release 1 of Unique Value Generation ([#242](https://github.com/TetronIO/JIM/issues/242)): the HR feed carries no `samAccountName`/`email`/`userPrincipalName` (`Generate-TestCSV.ps1 -OmitItOwnedAttributes`), and JIM generates Account Name (`OnlyIfTaken`), Staff Number (`Sequence`, prefixed and zero-padded) and Badge Code (`Random`, hex) instead. Covers joiners, the intra-batch and Metaverse gates, stability across re-runs and a mover, raising/lowering Sequence Start, export-mode generation, a brownfield directory account kept by a higher-priority import Attribute Flow in the documented initialisation order (then disabled, with the generated flow taking the attribute back like any Attribute Flow and the export renaming the account), Start again (cmdlet and raw REST), an attempt-limit exhaustion failure, surface parity (REST vs PowerShell), and (release 2) Never reuse and the retired values register. The target directory starts empty; supports OpenLDAP (default) and Samba AD only (skipped on the 389 Directory Server pass of a `-DirectoryType All` run). Micro is the default template
- **Scenario 024: Active Directory Password Policy** - Scenario 022 for a real Windows domain controller: JIM reads the domain policy (complexity on, minimum length 12, history 24) and provisions accounts with generated Initial Passwords the domain accepts, and a negative control (a 5-character change by an ordinary account holder refused with `0000052D`) gives "nothing parked" its meaning. A Fine-Grained Password Policy (minimum length 16) is proven to be in force on one account; JIM reports it as CouldNotDetermine to `svc-jim`, which cannot read the Password Settings Container, and as Present to a Connected System bound as the domain administrator. A static Initial Password only a domain controller can refuse (it contains part of the account's display name) parks the account with the directory's own `0000052D` words and is released when the rule is corrected. Active Directory lab only (`-DirectoryType ActiveDirectory`); steps are cumulative (`Policy`, `Discovery`, `Provision`, `Override`); `-Template` is ignored (one Micro export)
- **Scenario 025: Active Directory Delta Import Integrity** - `RecycleBin`: a user created out of band is one add, its deletion is reported exactly once and marks its Connected System Object Obsolete, and the next Delta Import reports nothing, with the Active Directory Recycle Bin on (`dc-primary`) and off (`dc-source`). `RestoreFromBackup`: `dc-primary` is reverted to `baseline` mid-scenario, which renews its invocationId as a restore from backup does, and the next Delta Import fails fast naming the previous and current invocationId and the Full Import remedy; a Full Import then succeeds and a Delta Import after it is clean. Active Directory lab only; the steps are independent; `-Template` is ignored
- **Scenario 026: Metaverse-Derived Attribute Flows** - import Attribute Flows reading `mv["..."]` ([#1750](https://github.com/TetronIO/JIM/issues/1750)), on Scenario 023's substrate (`Setup-Scenario-001.ps1 -GenerateAccountName -DeriveFromAccountName`): Account Name is generated, Email is derived from it and User Principal Name from Email, in one synchronisation, so a suffixed Account Name's suffix carries into both. A derived flow on the HR rule (Training Summary) reads Training Status, which only the Training system contributes: re-derived by HR's next Delta Synchronisation whether Training synchronised first or second (the derived-input mark; one cycle later in the wrong order). Also stability, ContributeNoValue over a missing input, a cross-rule cycle refused with 400 over REST and PowerShell, and surface parity including the dependants reported when the Account Name flow is disabled. Samba AD or OpenLDAP (skipped on the 389 Directory Server pass); Small is the sign-off template
- **Scenario 028: SCIM 2.0 Client Connector against Keycloak** - the same connector driven against a real Keycloak's built-in SCIM API ([#2349](https://github.com/TetronIO/JIM/issues/2349)), in a `keycloak-scim` container serving HTTPS from a certificate it mints at start, configured with `kcadm.sh` (realm, confidential client, audience mapper, an admin-protected account). Proves what JIM works around in Keycloak ([#2094](https://github.com/TetronIO/JIM/issues/2094)) still holds against the real thing: groups created then given their members, a 110-member group and a membership change of over 100 operations past Keycloak's PATCH cap, members and emails read back despite Keycloak's schema leaving out what is inside them, lowercased `userName` and email confirming, Delta Import read in full with a warning, a leaver disabled and one deleted, and a protected account's export refused as Access Denied. Directory-agnostic (once per pass); `-Template` is ignored
- **Scenario 030: AD FS identity provider trust** - the first scenario that signs in through the lab's AD FS server, `adfs-primary` ([#2355](https://github.com/TetronIO/JIM/issues/2355)). The runner starts JIM with `https://adfs.panoply.local/adfs` as its identity provider, whose certificate is self-signed, as on a first install against AD FS with an internal certificate authority ([#2363](https://github.com/TetronIO/JIM/issues/2363)). JIM reports it Untrusted and suggests the certificate AD FS presents (the one the runner read off the wire, by thumbprint); `Add-JIMCertificate -FromIdentityProvider` trusts it for sign-in; JIM then reports it Trusted by its certificate store, and trusting it again changes nothing. Nobody signs in yet: JIM's registration on AD FS comes with [#2364](https://github.com/TetronIO/JIM/issues/2364). Active Directory lab only; `-Template` is ignored
- **Scenario 032: Intra-type References** - users with managers and groups that contain groups, references within one Object Type that no ordering of types can resolve in the Full Synchronisation's page loop, so about half of each type reaches the **Resolving cross-page references** step ([#2492](https://github.com/TetronIO/JIM/issues/2492)). Everything is exported to an empty target suffix and every manager and nested membership asserted; a repeat Full Synchronisation must stage nothing. Reports the step's duration and reference-value count, so it doubles as the step's benchmark. Reuses `Setup-Scenario-008.ps1 -IntraTypeReferences`. OpenLDAP only; Nano to Large
- **Scenario 041: Several Export Rules per Account** - a base export rule that provisions every person and an add-on rule beside it (no provisioning, Enforce State off, Operations only) writing employeeType, both covering one directory account ([#2826](https://github.com/TetronIO/JIM/issues/2826)). Asserts that a new starter's one Create carries both rules' attributes, that a person moving into the add-on's scope is sent employeeType though it did not change, that a change to the base rule's attribute stages only that, that an attribute both rules write is exported by neither and recorded as Export Rules Overlap (and that saving the second mapping warns), that drift is corrected only where the writing rule enforces state, and, with a second provisioning rule for Sales added, that moving a person into its scope hands their account over without deleting it and that a Create the first rule never sent is cancelled and provisioned afresh by the second ([#3250](https://github.com/TetronIO/JIM/issues/3250)). Reuses `Setup-Scenario-001.ps1` over three people of its own. OpenLDAP only; always Nano-sized
- **Scenario 042: Built-in User Searches** - Joining Soon, Leaving Soon, Have Left and Left but Still Enabled return exactly the right Users from imported HR data, only a changed User takes a last updated date, and searches with criteria on the created and last updated dates find the right Users (directory-agnostic; a `-DirectoryType All` run executes it once)
- **Scenario 033: Initial Administrator Provisioning** - an internal Metaverse Object is provisioned the same way whether the unscoped export rule or the object came first ([#2615](https://github.com/TetronIO/JIM/issues/2615)). The scenario signs the initial administrator in to the portal itself, through the bundled Keycloak over plain HTTP with no browser (`utils/KeycloakSignIn-Helpers.ps1`; Scenario 031 does the same through AD FS), in two orders: `ObjectFirst` (signed in, then an unscoped provisioning User export rule is created) and `RuleFirst` (the rule exists, then they sign in). Each order starts with a factory reset that includes administrators (`Reset-JIMSystem -IncludeAdministrators`), because the initial administrator is created once per database and signing in again after the reset creates them afresh, then builds its own configuration. In each, a Delta Synchronisation of a Connected System that holds no people and is not the rule's target must stage one Pending Export Create for the administrator (queued by that run's Export Review item) and the export must write one row to the target file; the two orders must agree on the staged values and the row. Both systems are File Connector systems (HR import only, directory export only), so there is no directory container. Directory-agnostic (once per pass); `-Template` is ignored. Needs the standard stack's Keycloak on `localhost:8180` and JIM on `localhost:5200`, which only the unsuffixed stack publishes: in a `-Parallel` run it runs in the first lane (Samba AD's), like every directory-agnostic scenario
- **Scenario 035: Entra ID sign-in** - people sign in to JIM through the JIM test tenant in Microsoft Entra ID ([#2367](https://github.com/TetronIO/JIM/issues/2367)), with JIM registered by `Register-JIMIdentityProvider -Provider EntraId` and matched on `oid`: the portal, the initial administrator, `Connect-JIM` and its version 2 access token on `/api`, a person with no JIM identity, the API reference's Try It, and the registration found right on a second run. Active Directory lab only (the tenant's credentials are the lab runner's), posted as its own commit status, `jim-sso-entra`; see `engineering/INTEGRATION_TESTING.md`
- **Scenario 036: Entra ID as a target** - the Microsoft Entra ID Connector provisions, updates, disables and deletes users and groups in the JIM test tenant ([#361](https://github.com/TetronIO/JIM/issues/361)), with each result read back through Graph by the harness, and the tenant's own accounts snapshotted and compared. Runs on any directory type given the tenant's credentials (the lab runner's, or `JIM_SSO_ENTRA_GRAPH_TOKEN`), posted as its own commit status, `jim-entra-connector`; see `engineering/INTEGRATION_TESTING.md`
- **Scenario 037: Entra ID as a source** - the harness seeds users and groups in the JIM test tenant through Graph, and the Microsoft Entra ID Connector's Full and Delta Imports project them into the Metaverse ([#361](https://github.com/TetronIO/JIM/issues/361)): attributes, `sourceOfAuthority`, nested, mixed-scope and hidden-membership groups, a change, a membership change and two deletions. Same credentials and safety as Scenario 036, and posted with it as `jim-entra-connector`
- **Scenario 039: Entra ID at scale** - the Microsoft Entra ID Connector against the JIM test tenant at the run's template, each step timed ([#3053](https://github.com/TetronIO/JIM/issues/3053)): provision, changes confirmed by Delta Import, leavers deleted, a Full Import of everything. It checks the template fits in the tenant first, purges its users afterwards, and runs on request only, from `entra-connector.yml`.
- **Scenario 027: Your First Synchronisation** - the tested tutorial ([#1454](https://github.com/TetronIO/JIM/issues/1454)): executes `docs/getting-started/first-synchronisation.md` from the page itself. `utils/Tutorial-Helpers.ps1` reads each PowerShell tab's code in page order, and each `<!-- checkpoint: ... -->` and `<!-- checkpoint-file: ... -->` marker, which the scenario asserts; it keeps no copy of the steps, so a change to the page is a change to the test. The sample files are the ones the docs publish (`docs/assets/tutorial/`). File Connector only, so directory-agnostic (once per pass); `-Template` is ignored. It needs an environment that has not run it before, and stops with a clear message otherwise

### Phase 2 Scenarios
- **Scenario 016: JIM SQL Connector Matrix** - the connector's provider x capability matrix driven against Microsoft SQL Server, Oracle Database and PostgreSQL ([#170](https://github.com/TetronIO/JIM/issues/170)). Accepts `-Provider SqlServer|Oracle|Postgres|Both|All` (default `Both`, which is SQL Server and Oracle; `All` adds PostgreSQL), `-Quick` for the representative subset, and `-FullMatrix` for the full matrix including the 500,000-row scale import. `-Template` is ignored; the scenario seeds its own rows. Directory-agnostic; a `-DirectoryType All` run executes it once, in the first directory pass, rather than once per directory type.
  - PostgreSQL: 17 of 17 default-tier cells; its 500,000-row import has not been run. SQL Server and Oracle are green at every tier: 17 of 17 default-tier cells on SQL Server and 19 of 19 on Oracle, plus the 500,000-row scale import on each (`-FullMatrix`: 18 of 18 and 20 of 20), none not exercised. See the Scenario 016 section of `engineering/INTEGRATION_TESTING.md` for the detail, the seeder and scale-import timings, and the `jim-network` and Windows-host gotchas.
  - Rows that cannot be exercised report **`skip` with a reason, never `pass`**. Preserve that: a matrix whose green cells include things nobody ran is worse than no matrix. Every row is exercised today; the delta rows change the identity system's Delta Import Mode mid-run to reach both modes and the fallback, and put it back.
- Still road-mapped: multi-source aggregation across two database sources, and performance baselines. MySQL and MariaDB are not covered yet.

## Available Scripts

| Script | Location | Purpose |
|--------|----------|---------|
| `Reset-JIM.ps1` | Repo root | Reset environment (tear down containers and volumes) |
| `Invoke-IntegrationTests.ps1` | test/integration/ | Master script - full test lifecycle |
| `Setup-InfrastructureApiKey.ps1` | test/integration/ | Create API key for automation |
| `Wait-SystemsReady.ps1` | test/integration/ | Wait for containers to be healthy |
| `Populate-SambaAD.ps1` | test/integration/ | Create users/groups in Samba AD |
| `Populate-OpenLDAP.ps1` | test/integration/ | Create users/groups in OpenLDAP or, with `-DirectoryType DirectoryServer389`, 389 Directory Server (both labs share one tree) |
| `Build-DirsrvImage.ps1` | test/integration/docker/dirsrv/ | Build the 389 Directory Server lab image (`ghcr.io/tetronio/jim-dirsrv:primary`), with suffixes, schema, ACIs, Retro Changelog and LDAPS certificate baked in |
| `Build-DirsrvSnapshots.ps1` | test/integration/ | Build pre-populated 389 Directory Server snapshot images (`jim-dirsrv:general-<size>` for the shared dataset, `jim-dirsrv:s8-<size>` for Scenario 008), the counterpart of `Build-OpenLDAPSnapshots.ps1` |
| `Generate-TestCSV.ps1` | test/integration/ | Generate HR CSV files. `-OmitItOwnedAttributes` drops `samAccountName`/`email`/`userPrincipalName` from hr-users.csv, for a scenario that generates those values (Unique Value Generation, #242) instead of sourcing them |
| `Setup-Scenario-001.ps1` | test/integration/ | Configure JIM for Scenario 001. `-GenerateAccountName` (opt-in) replaces the ordinary `samAccountName -> Account Name` mapping with a generated one and generates Email from the names when the CSV carries no `email` column. `-DeriveFromAccountName` (requires `-GenerateAccountName`) derives Email from the generated Account Name and User Principal Name from Email instead, exporting User Principal Name to `userPrincipalName` on Active Directory. `-InitialPassword` (opt-in, #2039) gives the provisioning Synchronisation Rule a Static Initial Password that enables the account, keeping the `userAccountControl` Attribute Flow; Scenario 001 passes it on the Active Directory and Samba AD labs: real Active Directory refuses to create an enabled account with no password (#2039), and Samba AD keeps #2064 covered (an Archived joiner must stay disabled once its password is delivered) |
| `Invoke-Scenario-001-HRToIdentityDirectory.ps1` | test/integration/scenarios/ | Run Scenario 001 tests (Joiner, Mover, Leaver, Reconnection) |
| `Setup-Scenario-017.ps1` | test/integration/ | Configure JIM for Scenario 017 (composes Setup-Scenario-001, then enables the Initial Password). Also the substrate Setup-Scenario-020 composes; Samba AD, the Active Directory lab or OpenLDAP, except when `-ExpiryBehaviour RequireChangeAtNextSignIn` is requested, which is Samba AD or the Active Directory lab only. Removes Scenario 001's `userAccountControl` Attribute Flow, so the Initial Password alone enables the account |
| `Invoke-Scenario-017-InitialPasswordProvisioning.ps1` | test/integration/scenarios/ | Run Scenario 017 tests (sign in with the Initial Password, change it, sign in again; park a refused Initial Password and release it by correcting the rule) |
| `Setup-Scenario-020.ps1` | test/integration/ | Configure JIM for Scenario 020 (composes Setup-Scenario-017 for provisioned accounts, then configures Password Synchronisation switched off) |
| `Invoke-Scenario-020-PasswordSynchronisation.ps1` | test/integration/scenarios/ | Run Scenario 020 tests (accumulate while off, coalesce, deliver on enable, deliver live, deliver alongside a running import, retry a parked change) |
| `Populate-OpenLDAP-Scenario-022.ps1` | test/integration/ | Seed the Yellowstone suffix with a default `ppolicy` policy, the non-root provisioner JIM binds as, and a probe user (Scenario 022) |
| `Setup-Scenario-022.ps1` | test/integration/ | Configure JIM for Scenario 022 (composes Setup-Scenario-001 bound as the provisioner, then enables a Discovered-policy Initial Password) |
| `Invoke-Scenario-022-OpenLdapPasswordPolicy.ps1` | test/integration/scenarios/ | Run Scenario 022 tests (enforcement control, discovered policy values, provisioning with nothing parked, override signal) |
| `Setup-Scenario-023.ps1` | test/integration/ | Configure JIM for Scenario 023 (composes Setup-Scenario-001 with `-GenerateAccountName -DeriveFromAccountName`, adds the Staff Number/Badge Code/Call Sign generated mappings and the preferredLanguage generated export mapping) |
| `Invoke-Scenario-023-UniqueValueGeneration.ps1` | test/integration/scenarios/ | Run Scenario 023 tests (joiners, gates, stability, Sequence, Random, export mode, brownfield, Start again, failure, surface parity, never reuse) |
| `Setup-Scenario-024.ps1` | test/integration/ | Configure JIM for Scenario 024 (Active Directory lab only; composes Setup-Scenario-017, then switches the Initial Password source to Discovered) |
| `Invoke-Scenario-024-ActiveDirectoryPasswordPolicy.ps1` | test/integration/scenarios/ | Run Scenario 024 tests (domain policy, enforcement control, Fine-Grained Password Policy, discovered policy, provisioning with nothing parked, a refused static password parked and released) |
| `Setup-Scenario-025.ps1` | test/integration/ | Configure JIM for Scenario 025 (Active Directory lab only; one import-only LDAP Connected System for one domain controller, rebuilt from nothing on each call) |
| `Invoke-Scenario-025-ActiveDirectoryDeltaImportIntegrity.ps1` | test/integration/scenarios/ | Run Scenario 025 tests (Delta Import with the Recycle Bin on and off; a checkpoint revert fails a Delta Import fast, and a Full Import re-establishes the baseline) |
| `Setup-Scenario-026.ps1` | test/integration/ | Configure JIM for Scenario 026 (composes Setup-Scenario-001 with `-GenerateAccountName -DeriveFromAccountName`, adds the Training Summary derived flow on the HR rule and its export to `physicalDeliveryOfficeName`) |
| `Invoke-Scenario-026-DerivedAttributeFlows.ps1` | test/integration/scenarios/ | Run Scenario 026 tests (ordering, stability, cross-system in the right and wrong order, missing input, cycle refusal, surface parity) |
| `Invoke-Scenario-027-FirstSynchronisation.ps1` | test/integration/scenarios/ | Run the tested tutorial (Scenario 027) from its docs page; no setup script, since the page is the setup |
| `Invoke-Scenario-030-ActiveDirectoryFederationTrust.ps1` | test/integration/scenarios/ | Run Scenario 030 tests (Active Directory lab only; JIM reports the lab's AD FS server Untrusted, trusts its certificate with `Add-JIMCertificate -FromIdentityProvider`, then reports it Trusted); no setup script |
| `Populate-OpenLDAP-Scenario-032.ps1` | test/integration/ | Seed the Yellowstone suffix with users in a five-wide manager tree and groups nested two to a parent (Scenario 032) |
| `Invoke-Scenario-032-IntraTypeReferences.ps1` | test/integration/scenarios/ | Run Scenario 032 tests (managers and nested groups through the cross-page reference step to an empty target); configured by `Setup-Scenario-008.ps1 -IntraTypeReferences` |
| `Invoke-Scenario-041-SeveralExportRules.ps1` | test/integration/scenarios/ | Run Scenario 041 tests (a base and an add-on export rule covering one account); configured by `Setup-Scenario-001.ps1`, with `scenarios/data/scenario-041-hr-users.csv` |
| `Setup-Scenario-042.ps1` | test/integration/ | Configure JIM for Scenario 042 (one HR file with start date, end date and account state) |
| `Invoke-Scenario-042-BuiltInUserSearches.ps1` | test/integration/scenarios/ | Run Scenario 042 tests (who each built-in joiner and leaver search returns) |
| `Setup-Scenario-033.ps1` | test/integration/ | Configure JIM for Scenario 033 (two File Connector systems: HR import only with no people, directory export only; the HR import rule; the unscoped provisioning User export rule unless `-OmitExportRule`) |
| `Setup-Scenario-034.ps1` | test/integration/ | Configure JIM for Scenario 034 (Scenario 001's substrate; Manage Exchange recipients through the lab's `exchange-primary`; the Exchange Attribute Flows on the export Synchronisation Rule) |
| `Invoke-Scenario-033-InitialAdministratorProvisioning.ps1` | test/integration/scenarios/ | Run Scenario 033 tests (the initial administrator signs in before and after the unscoped export rule exists, and a Delta Synchronisation of the other Connected System provisions them the same way) |
| `docker/docker-compose.ad-lab-adfs.yml` | test/integration/docker/ | Make the lab's AD FS server JIM's identity provider, for the scenarios that sign in through it (added by `Get-JimComposeArgument`) |
| `utils/Get-ScenarioTemplateSummary.ps1` | test/integration/utils/ | The user and group counts the interactive template menu shows for the chosen scenario, read from the functions the scenarios size their data by. A new scenario that synchronises groups sized by the template needs adding here |
| `utils/Tutorial-Helpers.ps1` | test/integration/utils/ | Read a docs tutorial's PowerShell steps and checkpoint markers (`Get-TutorialStep`), for Scenario 027 |
| `utils/KeycloakSignIn-Helpers.ps1` | test/integration/utils/ | A browserless portal sign-in through the bundled Keycloak (login form, form_post reply, cookies a browser would send), for Scenario 033; tested in `KeycloakSignIn-Helpers.Tests.ps1` against an in-process server |
| `utils/Scenario-033-Data.ps1` | test/integration/utils/ | The names, files, export rule and initial administrator lookup Scenario 033's setup and scenario scripts share |
| `Get-HostFingerprint.ps1` | test/integration/ | Capture hardware profile for cross-host performance comparison |
| `Stream-WorkerLogs.ps1` | test/integration/ | Stream diagnostic logs to Metrics API during test runs (background job) |
| `Submit-TestResults.ps1` | test/integration/ | Submit end-of-run summary to Metrics API |
| `Show-PerformanceTree.ps1` | test/integration/ | Display hierarchical performance tree from most recent results |
| `Analyse-QueryPerformance.ps1` | test/integration/ | Capture and analyse PostgreSQL query statistics |

## Data Scale Templates

| Template | Users | Groups | Avg Memberships | Use Case |
|----------|-------|--------|-----------------|----------|
| **Nano** | 3 | 1 | 1 | Minimal testing, debugging |
| **Micro** | 10 | 3 | 3 | Quick smoke tests, Codespaces |
| **Small** | 100 | 20 | 5 | Small business, local development |
| **Medium** | 1,000 | 100 | 8 | Medium enterprise, CI/CD |
| **MediumLarge** | 5,000 | 250 | 9 | Growing enterprise |
| **Large** | 10,000 | 500 | 10 | Large enterprise, baselines |
| **Scale100k50Groups** | 100,000 | 50 | 12 | 100K scale testing |
| **Scale200k55Groups** | 200,000 | 55 | 12 | 200K scale testing |
| **Scale500k65Groups** | 500,000 | 65 | 13 | 500K scale testing |
| **Scale750k70Groups** | 750,000 | 70 | 14 | 750K scale testing |
| **Scale1m80Groups** | 1,000,000 | 80 | 15 | 1M scale, stress testing |
| **Scale100k5kGroups** | 100,000 | ~5,027 | ~9 | Realistic long-tail group shape for Scenario 008 (OpenLDAP only) |

> **Groups**: the group count applies only to scenarios that synchronise groups sized by the template. Scenarios 039 and 040 use the counts above; Scenarios 008 and 032 have tables of their own (`Get-Scenario8GroupScale` and `Get-Scenario32Scale`, the latter with its own user counts). Other scenarios, including Scenario 001, synchronise no groups from the template, whatever its name says. The interactive template menu shows the counts for the scenario you chose.

> **Note**: For GitHub Codespaces or resource-constrained environments, use **Nano** or **Micro** templates.

> **Scale100k5kGroups**: provides a representative enterprise group distribution (a handful of very large all-staff/division groups plus a long tail of small project/application/role groups). Only valid for Scenario 008 against OpenLDAP; Samba AD cannot populate ~5,000 groups within the time budget. The runner hard-fails if combined with `-DirectoryType SambaAD` or with any scenario other than Scenario 008.

## Metrics Streaming

Integration test results can be automatically streamed to the JIM-Bench ingestion API for Grafana dashboards, enabling historical trending, cross-host comparison, and throughput profiling.

### Enabling Metrics Streaming

Set two environment variables. Either add them to `.env` (the runner hydrates them into its own process environment when not already exported), or export them in your shell. If both are present, the exported shell value wins.

```bash
# Option A: add to .env (canonical for the project)
JIM_BENCH_API_URL=https://bench-api.junctional.io
JIM_BENCH_API_KEY=your-api-key

# Option B: export in the current shell (overrides .env for this session)
export JIM_BENCH_API_URL=https://bench-api.junctional.io
export JIM_BENCH_API_KEY=your-api-key
```

When set, the test runner will:
1. Capture a host fingerprint (CPU, RAM, disk, swap, CPU utilisation)
2. Start a background job that streams diagnostic log lines to the API during the test
3. Submit a final summary (pass/fail, duration, host profile) when the test completes
4. Print a Grafana dashboard URL for the run

When not set, tests run normally with local-only results. Metrics streaming is purely additive and never affects test execution or results.

### Provisioning CI Secrets

The GitHub repo needs three values configured for CI runs and for the cross-repo sync workflow:

| Name | Type | Purpose |
|------|------|---------|
| `JIM_BENCH_API_URL` | Actions variable | Ingestion base URL (non-sensitive) |
| `JIM_BENCH_API_KEY` | Secret | `X-API-Key` for ingestion |
| `JIM_BENCH_DISPATCH_TOKEN` | Secret (optional) | PAT used by `.github/workflows/bench-sync.yml` to notify `TetronIO/JIM-Bench` of contract changes |

Run `./scripts/Set-JIMBenchSecrets.ps1` to provision them interactively via the GitHub CLI. The script is idempotent and hides secret input.

### What Gets Streamed

| Data | Log Level Required | Description |
|------|-------------------|-------------|
| MetricsCheckpoints | Information (always present) | Throughput progress markers: cumulative objects processed and elapsed time |
| DiagnosticListener spans | Debug | Full operation tree with per-page/batch timing and tags |
| Host fingerprint | N/A | Hardware profile and resource availability at test start |
| Run summary | N/A | Scenario, template, pass/fail, exit code, wall-clock duration |

### Host Fingerprinting

`Get-HostFingerprint.ps1` captures hardware and resource availability at the start of each test run:

- CPU model, core count, utilisation at start
- RAM total and free
- Disk type (SSD/HDD), size, and free space
- Swap size and free
- GitHub username (for identifying who ran the test)
- Derived `host_class` label (e.g. `4c-8g-ssd`) for fair cross-host grouping

### Test Data Quality

Test user data is generated using reference CSV files with British naming conventions:
- **~1,000 female first names** (`Firstnames-f.csv`)
- **~1,000 male first names** (`Firstnames-m.csv`)
- **~500 British surnames** (`Lastnames.csv`)

Names are distributed using a prime-based algorithm to ensure realistic diversity across all template sizes:
- Templates up to ~994,000 users have unique display names
- Larger templates automatically append numeric suffixes: `(2)`, `(3)`, etc.
- All generated data is deterministic (same template always produces same names) for test repeatability

## External Systems

### Phase 1 (Available Now)

- **Panoply AD** - Port 389 (LDAP), 636 (LDAPS)
- **Panoply APAC** - Port 10389 (LDAP) - Profile: scenario-002
- **Panoply EMEA** - Port 11389 (LDAP) - Profile: scenario-002

### OpenLDAP (Phase 1, Available Now)

- **Yellowstone / Glitterband** - two suffixes on the single `openldap-primary` container, port 1389 (LDAP)
- Two identities, not one: `cn=admin,<suffix>` (the rootDN) populates test data and runs assertions directly against the directory (`ldapsearch`/`ldapmodify`), while JIM's Connected Systems bind as a delegated service account, `cn=svc-jim,ou=Services,<suffix>`, granted access via membership of that suffix's `cn=jim,ou=Services,<suffix>` group under an explicit, versioned access-control set. This proves JIM works within the permissions a customer would actually grant it, not as an unrestricted rootDN. A third account, `cn=svc-jim-partitions,ou=Services,dc=yellowstone,dc=local`, is a member of *both* suffixes' `cn=jim` groups, for the one Connected System (Scenario 009) that imports both Yellowstone and Glitterband; each suffix's own `svc-jim` stays a member of its own group only. A `pwdMinLength 7` password policy (ppolicy) applies too, matching the Samba AD domain's minimum, so Scenario 020's parked-change retry test genuinely exercises a refusal on OpenLDAP as well as Samba AD.
- The access-control and password-policy LDIFs are the single source for both the lab and the customer-facing recipe: they live in `test/integration/docker/openldap/acl/` and are published verbatim in `docs/connectors/jim-ldap-connector.md`.

### 389 Directory Server (Phase 1, Available Now)

- **Yellowstone / Glitterband** - the same two suffixes on the single `dirsrv-primary` container (profile `dirsrv`, image `ghcr.io/tetronio/jim-dirsrv:primary`), port 3389 (LDAP) for the harness's own checks and 3636 (LDAPS) for JIM's Connected Systems: 389 accepts the Password Modify operation only over a secure connection, so the runner adds the image's lab CA to JIM's certificate store before a scenario connects. Select it with `-DirectoryType DirectoryServer389`; every OpenLDAP scenario runs against it except 14, 19, 22 and 23 (Scenario 023 supports OpenLDAP and Samba AD only, so it is skipped on this pass of a `-DirectoryType All` run).
- The same two identities: `cn=Directory Manager` (server-wide) populates test data and runs assertions directly against the directory, while JIM's Connected Systems bind as `cn=svc-jim,ou=Services,<suffix>` through membership of that suffix's `cn=jim,ou=Services,<suffix>` group, and `cn=svc-jim-partitions,ou=Services,dc=yellowstone,dc=local` serves Scenario 009. The Retro Changelog plug-in is on with deleted entries recorded (`nsslapd-log-deleted: on`), which is what JIM's Delta Import reads; a global password policy (`passwordCheckSyntax on`, `passwordMinLength 7`) mirrors the OpenLDAP lab's.
- The ACI LDIFs under `test/integration/docker/dirsrv/aci/` are the single source for both the lab and the customer-facing recipe, published verbatim in `docs/connectors/jim-ldap-connector.md`. The lab image is built by `test/integration/docker/dirsrv/Build-DirsrvImage.ps1` with everything baked in; snapshot images (`jim-dirsrv:general-<size>`, `jim-dirsrv:s8-<size>`) are built on first use by `Build-DirsrvSnapshots.ps1` (or on demand), exactly as for OpenLDAP, and the runner selects them automatically (`-IgnoreSnapshots` forces live population).

### Active Directory lab (needs the lab host)

Real Windows Server 2025 domain controllers, one forest each (`dc-primary` PANOPLY.LOCAL, `dc-source` RESURGAM.LOCAL, `dc-target` GENTIAN.LOCAL), running as Hyper-V virtual machines. Select it with `-DirectoryType ActiveDirectory`. It is **not** part of `-DirectoryType All` or `-PreRelease`, because it needs the lab host; the nightly `jim-ad-lab` workflow has its own entry point. Building and operating the lab itself is in [`ad-lab/README.md`](ad-lab/README.md).

What is different from the Samba AD run, step by step:

| Runner step | Active Directory behaviour |
|-------------|----------------------------|
| Step 0 | The Samba image check is skipped. The lab is checked instead: the `JIM_AD_LAB_*` variables are validated (a missing one is named), `Get-LabDomainController.ps1` is called over SSH for every domain controller the scenario uses (Primary always; Source and Target too for Scenarios 002 and 008, Source for Scenario 025, and the AD FS server `adfs-primary` for Scenario 030), each must have its `baseline` checkpoint, and the guest OS build strings are recorded for the run summary, the performance JSON and the regression report |
| Step 1 | Nothing is recreated. Every domain controller the scenario uses is reverted with `Restore-LabDomainController.ps1`: to `baseline`, or for Scenario 008's Source and Target to `populated-<template>-<hash>` when that checkpoint exists with a hash matching the current populate scripts. Scenario 030 also reverts `adfs-primary` to `baseline`, after `dc-primary`, whose baseline it pairs with, and starts JIM with `docker/docker-compose.ad-lab-adfs.yml` as well, which makes the AD FS server JIM's identity provider |
| Step 3 | Only the LDAP toolbox (`jim-ldap-toolbox`, compose profile `ad-lab`) is started. The JIM containers get `extra_hosts` entries for the domain controllers from `docker/docker-compose.ad-lab.yml`, added to every JIM stack compose call |
| Step 4 | `Wait-ActiveDirectoryReady.ps1` per domain controller: an LDAPS bind as `svc-jim` succeeds and the root DSE clock is within 5 seconds of the runner's. It reads each certificate off the wire on its first poll. For the AD FS server, `Wait-ActiveDirectoryLabFederationReady`: its HTTPS certificate is read off the wire, then its discovery document must answer with the expected issuer, verified against that certificate and the service name (AD FS answers 503 for a minute or two after starting). Its certificate is not uploaded to JIM in Step 4a: Scenario 030 trusts it as an administrator would |
| Step 4a | Each domain controller's LDAPS certificate is checked (its SAN carries the FQDN) and uploaded to JIM's certificate store |
| Step 4b | Nothing: the `baseline` checkpoint already holds a clean, delegated `OU=Corp` |
| Step 4c | Scenario 008 only, and only when Step 1 reverted Source and Target to `baseline`: `Populate-SambaAD-Scenario-008.ps1 -DirectoryConfig` delivers the same LDIF it builds for Samba with `ldapadd` and `ldapmodify` over LDAPS as the domain administrator, then `populated-<template>-<hash>` is checkpointed with `-Replace`, so the next run reverts straight to it. A change to the populate scripts changes the hash, so a stale populated checkpoint is never chosen and a new one is made (the stale one stays on the virtual machine until the monthly rebuild) |
| Between scenarios (`-Scenario All`) | Nothing extra: each scenario is a child run whose own Steps 1, 3 and 4 revert the domain controllers it uses, start the toolbox and wait for readiness |
| Teardown | The toolbox is stopped. The domain controllers are left as they are; the next run reverts them |

Configure it with the `JIM_AD_LAB_*` environment variables (a missing one stops the run before anything starts and names it): `JIM_AD_LAB_CONTROL_HOST` (required), `JIM_AD_LAB_CONTROL_USER` (default `jim-lab`), `JIM_AD_LAB_CONTROL_KEY`, `JIM_AD_LAB_CONTROL_PORT` (default `22`), `JIM_AD_LAB_SCRIPT_ROOT` (default `C:\jim-ad-lab`), `JIM_AD_LAB_PRIMARY_ADDRESS`, `JIM_AD_LAB_SOURCE_ADDRESS` and `JIM_AD_LAB_TARGET_ADDRESS` (required for the instances the scenario uses), `JIM_AD_LAB_<PRIMARY|SOURCE|TARGET>_HOST` and `_VM` (defaults follow the topology), `JIM_AD_LAB_ADMIN_PASSWORD` and `JIM_AD_LAB_JIM_PASSWORD` (the same in all three forests). Scenario 030 also needs `JIM_AD_LAB_ADFS_PRIMARY_ADDRESS`, and takes `JIM_AD_LAB_ADFS_PRIMARY_HOST` (default `adfs.panoply.local`) and `JIM_AD_LAB_ADFS_PRIMARY_VM` (default `adfs-primary`).

Scenarios 14, 19 and 22 are OpenLDAP only and are refused on `ActiveDirectory`, as on Samba AD. Scenario 017 and Scenario 023's Collision step run on it. Scenarios 24, 25 and 30 run on it only: an explicit `-DirectoryType` other than `ActiveDirectory` (`All` included) is refused with a message, a directory type nobody asked for is moved to it, and a `-Scenario All` sweep of any other directory skips them. This is not a special case: the runner reads which directory types each scenario supports, the lab included, from one table (`utils/Get-ScenarioDirectoryTypes.ps1`). The long-tail templates are refused.

### Phase 2 (profile: phase2)

**No ports are published to the host.** These containers are reachable only on the `jim-network` Docker network, by container name; the ports below are container-internal. Use `docker exec` for ad-hoc queries.

Live for Scenario 016, started by the runner on demand (only the containers the requested `-Provider` needs):

- **`sqlserver-hris-a`** - Microsoft SQL Server 2022, port 1433. SA password from `SQL_SA_PASSWORD` (passed to the container as `MSSQL_SA_PASSWORD`).
- **`oracle-hris-b`** - Oracle Database Free 23ai, port 1521. CDB service `FREE`; the pluggable database JIM connects to is **`FREEPDB1`**. Pulls anonymously from Oracle's own registry (no `docker login`, no licence click-through); the image is 13.6GB, which dominates a cold first run.
- **`postgres-target`** - PostgreSQL 16, port 5432. Not kept between runs: it starts in seconds.

Staged for a later JIM SQL Connector provider, not used by Scenario 016:

- **`mysql-test`** - MySQL 8, port 3306

These images deliberately use mutable tags: `engineering/DEPENDENCY_PINNING.md` row 9 records integration test images as an accepted exception to digest pinning, updated manually as needed.

Debugging connections (verified):

```powershell
docker exec sqlserver-hris-a /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P 'Test@123!' -Q "SELECT @@VERSION"

# The password must be double-quoted inside the connect string: it contains '@', which EZConnect
# would otherwise read as the host separator.
docker exec oracle-hris-b sqlplus -s 'system/"Test@123!"@//localhost:1521/FREEPDB1'

docker exec -it postgres-target psql -U jimtest -d jimtest
```

See `engineering/INTEGRATION_TESTING.md` for the Oracle start-up troubleshooting (healthcheck exit codes, ORA-00845, what "DATABASE IS READY TO USE!" means).

## Test Lifecycle

```
┌─────────────────────────────────────────────────────────────────┐
│                    Full Test Lifecycle                          │
├─────────────────────────────────────────────────────────────────┤
│                                                                 │
│  Step 0: Reset Environment                                      │
│  ├─ Tear down JIM containers and volumes                        │
│  └─ Tear down external system containers and volumes            │
│                                                                 │
│  Step 1: Stand Up Systems                                       │
│  ├─ Start external systems (Samba AD)                           │
│  └─ Start JIM (web, worker, scheduler, database)                │
│                                                                 │
│  Step 2: Wait for Ready                                         │
│  ├─ Check Samba AD health                                       │
│  ├─ Check JIM health (http://localhost:5200)                    │
│  └─ Set up infrastructure API key                               │
│                                                                 │
│  Step 3: Populate Test Data                                     │
│  ├─ Create users/groups in Samba AD                             │
│  └─ Generate CSV files                                          │
│                                                                 │
│  Step 4: Run Scenarios                                          │
│  ├─ Scenario 001: HR to Enterprise Directory                      │
│  │   ├─ Configure JIM (Connected Systems, Synchronisation Rules)           │
│  │   ├─ Test: Joiner (new hire provisioning)                    │
│  │   ├─ Test: Mover (attribute updates)                         │
│  │   ├─ Test: Leaver (deprovisioning)                           │
│  │   └─ Test: Reconnection (deletion cancellation)              │
│  ├─ Scenario 002: Directory Sync (placeholder)                    │
│  └─ Scenario 003: GALSYNC (Active Directory lab)                  │
│                                                                 │
│  Step 5: Collect Results                                        │
│  └─ Save to test/integration/results/                           │
│                                                                 │
│  Step 6: Tear Down (unless -SkipTearDown)                       │
│  ├─ Stop and remove external system containers                  │
│  └─ Stop and remove JIM containers                              │
│                                                                 │
└─────────────────────────────────────────────────────────────────┘
```

## Scenario 001: HR to Enterprise Directory

This scenario tests the complete Identity Lifecycle Management (ILM) pattern:

### What Gets Tested

1. **Setup** - Automatically configures JIM with:
   - CSV Connected System (HR source at `/connector-files/test-data/hr-users.csv`)
   - LDAP Connected System (Samba AD at `samba-ad-primary:389`)
   - Synchronisation Rules (employeeId, firstName, lastName, department, etc.), with Account Name generated from the names and Email and User Principal Name derived from it (`Setup-Scenario-001.ps1 -GenerateAccountName -DeriveFromAccountName`; `-SetupOnly` configures the same)
   - Object Matching Rules (for CSO auto-join on provisioning)
   - Run Profiles (CSV Import, LDAP Export)

2. **Joiner Test** - New hire provisioning:
   - Imports the HR CSV's people
   - Triggers CSV import → Full Sync → LDAP export
   - Validates the user created in Samba AD with correct attributes: a generated Account Name (`first.last`), and Email and User Principal Name derived from it (`first.last@panoply.local`)
   - Adds two people with the same name, and validates they get `marisol.fenwick` and `marisol.fenwick1`, each with its own derived Email and User Principal Name
   - On the Active Directory and Samba AD labs, where the provisioning Synchronisation Rule carries an Initial Password (`-InitialPassword`, #2039): waits for the passwords to be delivered before the confirming import, validates the test user's `userAccountControl` is `512`, and validates the Archived second HR user's account still has ACCOUNTDISABLE set (#2064). On Active Directory JIM created the test user's account disabled, because it refuses an enabled account with no password, and the delivery enabled it

3. **Mover Tests** - User lifecycle changes:
   - **3a. Attribute Change**: Updates job title (non-DN attribute)
   - **3b. Rename**: Changes display name (triggers DN rename in AD)
   - **3c. OU Move**: Changes department (triggers OU move in AD via DN change)
   - Each triggers delta sync sequence and validates changes in AD

4. **Leaver Test** - Deprovisioning:
   - Removes user from CSV (simulating termination)
   - Triggers delta sync sequence
   - Validates CSO disconnected and MVO enters grace period
   - User remains in AD during grace period (configurable: 7 days default)

5. **Reconnection Test** - Rehire within grace period:
   - Creates `test.reconnect`, provisions to AD
   - Removes from CSV (simulating termination/quit)
   - Restores to CSV within grace period (simulating rehire)
   - Validates user preserved in AD (reconnection successful, not re-provisioned)

6. **Withdrawn Before Export Test** - Joiner leaves before any export has run (`-Step WithdrawnBeforeExport`):
   - Creates `test.withdrawn` and runs the HR import and sync only, so both targets hold a Pending Provisioning object with an unsent Create
   - Removes from CSV under a temporary zero grace period (restored afterwards), so the Metaverse Object is deleted immediately
   - Validates the provisioning was cancelled in every target (no Pending Exports, no Connected System Objects), that the full export/import/sync cycle is clean, and that the user never reached the directory

7. **Withdrawn After Export Test** - Joiner leaves after the Create was exported but before any confirming import (`-Step WithdrawnAfterExport`):
   - Creates `test.withdrawnlate`, runs the HR import and sync, then exports to both targets without importing from them, so the objects exist in the targets while JIM still holds them as Pending Provisioning
   - Removes from CSV under a temporary zero grace period (restored afterwards), so the Metaverse Object is deleted immediately
   - Validates a Delete is staged (a real object must be deprovisioned, not cancelled), that the full export/import/sync cycle removes the user from the directory, and that no Connected System Object is left behind in any target once its Delete has exported

### Running Individual Test Steps

You can run specific tests from Scenario 001:

```powershell
# Run all tests (default)
pwsh test/integration/scenarios/Invoke-Scenario-001-HRToIdentityDirectory.ps1 -Step All -Template Small -ApiKey $env:JIM_API_KEY

# Run only Joiner test
pwsh test/integration/scenarios/Invoke-Scenario-001-HRToIdentityDirectory.ps1 -Step Joiner -Template Micro -ApiKey $env:JIM_API_KEY

# Run only Mover tests (all three variants: attribute, rename, OU move)
pwsh test/integration/scenarios/Invoke-Scenario-001-HRToIdentityDirectory.ps1 -Step Mover -Template Small -ApiKey $env:JIM_API_KEY

# Run only Leaver test
pwsh test/integration/scenarios/Invoke-Scenario-001-HRToIdentityDirectory.ps1 -Step Leaver -Template Small -ApiKey $env:JIM_API_KEY

# Run only Reconnection test
pwsh test/integration/scenarios/Invoke-Scenario-001-HRToIdentityDirectory.ps1 -Step Reconnection -Template Small -ApiKey $env:JIM_API_KEY

# Continue on error (run all tests even if some fail)
pwsh test/integration/scenarios/Invoke-Scenario-001-HRToIdentityDirectory.ps1 -Step All -Template Small -ApiKey $env:JIM_API_KEY -ContinueOnError
```

## Troubleshooting

### "API key required for authentication"

The infrastructure API key wasn't set up. Either:
- Run the full test suite (it creates the key automatically)
- Run `pwsh test/integration/Setup-InfrastructureApiKey.ps1` manually

### "Failed to start containers"

Docker Compose couldn't start containers. Check:
- Docker is running: `docker ps`
- No port conflicts: `docker compose ps`
- Container logs: `docker logs samba-ad-primary` or `docker logs jim.web`

### "Systems not ready within timeout"

Containers started but didn't become healthy. Check:
- Container health: `docker inspect --format='{{.State.Health.Status}}' samba-ad-primary`
- JIM logs: `docker logs jim.web`
- Database connectivity: `docker logs jim.database`

### Tests fail but containers are running

If using `-SkipTearDown`, containers remain running. To reset:
```powershell
./Reset-JIM.ps1
```

## Documentation

- **Complete Guide**: [docs/INTEGRATION_TESTING.md](../../docs/INTEGRATION_TESTING.md)
- **Issue Tracking**: [#173](https://github.com/TetronIO/JIM/issues/173)
- **Dependencies**:
  - [#175 - API Key Authentication](https://github.com/TetronIO/JIM/issues/175) - Complete
  - [#176 - PowerShell Module](https://github.com/TetronIO/JIM/issues/176) - Complete
  - [#170 - Database Connector](https://github.com/TetronIO/JIM/issues/170) - Phase 2
