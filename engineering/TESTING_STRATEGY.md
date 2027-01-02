# Testing Strategy

## Overview

JIM employs a seven-tier testing approach to ensure quality at different levels of the application:

```
Integration Tests (Full System, Docker stack + external directories)
         ^
Active Directory Lab Probes (a real Windows Server domain controller, .NET test host)
         ^
SQL Server TLS Certificate Validation Tests (a real SQL Server over TLS, .NET test host)
         ^
LDAPS Certificate Validation Tests (real directory servers over TLS, .NET test host)
         ^
Database-Backed Component Tests (real PostgreSQL, .NET test host)
         ^
   Workflow Tests (Multi-Component, in-memory)
         ^
    Unit Tests (Single Component, mocked)
```

The middle two tiers both run under `dotnet test`; they differ in the database provider. Workflow tests use the EF Core in-memory provider (fast, no infrastructure), while Database-Backed Component tests run against a real PostgreSQL instance so they catch provider-specific and raw-SQL behaviour the in-memory provider cannot reproduce (see tier 3 and the in-memory limitation section below).

## 1. Unit Tests

**Location**: `test/JIM.Worker.Tests/`, `test/JIM.Models.Tests/`, `test/JIM.Web.Api.Tests/`, `test/JIM.Utilities.Tests/`, `test/JIM.InMemoryData.Tests/`, `test/JIM.Web.Tests/`

**Purpose**: Test individual methods and classes in isolation using mocks

**UI tests** live in `test/JIM.Web.Tests/`: plain NUnit tests for display logic (notably the causality Lineage and Timeline views) and Blazor component tests rendered with [bUnit](https://bunit.dev) (a test-only dependency; nothing ships in the containers). Component tests are kept deliberately narrow, covering components under `src/JIM.Web/Shared/` that carry logic or lifecycle behaviour rather than pure markup or pages; the scope rules are in `test/CLAUDE.md`.

**Supporting projects** (no tests of their own): `test/JIM.TestSupport/` holds shared test helpers, and `test/JIM.TestScimServiceProvider/` is a SCIM 2.0 service provider built on `src/JIM.Scim`. The SCIM 2.0 Client Connector's unit tests in `JIM.Worker.Tests` drive its `MockScimProvider` in process, and the same provider runs as a container over HTTPS for Integration Scenario 015.

**Real TLS handshakes in the unit tier**: some TLS coverage needs no external server, so it lives here rather than in a tier of its own and runs in every build under the required `build-and-test` check. The test is whether the client under test is .NET's own TLS stack: where it is, a faithful server can be hosted in the test process with certificates generated for the run, and the handshake is as real as one against a container. Where the client is a native library or a vendor driver talking to a server that only exists as a container, it needs a tier of its own (tiers 4 and 5).
- `ScimTlsCertificateValidationTests` (#1473) drives the SCIM 2.0 Client Connector's connection test and schema read end to end against `HttpsScimServiceProvider`, an in-process Kestrel host serving the same `MockScimProvider` through the same adapter as Scenario 015's container. With Full Validation it asserts that a certificate whose issuer, or the certificate itself, is in the JIM certificate store connects; that one trusted by nobody is refused as `UntrustedIssuer` with the presented certificate on the rejection; that a name the certificate does not carry (`127.0.0.1` for a `localhost` certificate) is refused as `NameMismatch`; and that an expired certificate from a trusted issuer is refused as `Expired`. It also pins Skip Validation connecting to an untrusted certificate, as a deliberate case. Refusals assert the reported reason, never merely that the connection failed. It is the regression net for the validation callback's wiring onto the HTTP client, which `ScimCertificateValidatorTests` and `ScimCertificateDiagnosisTests` cannot reach because they never open a socket.
- `ServerCertificateProbeChainTests` and `TdsPreLoginTests` pin the shared certificate probe's verdicts and its SQL Server framing against in-process TLS servers.

**Characteristics**:
- Fast execution (milliseconds per test)
- Use mocking frameworks (Moq) to isolate dependencies
- Test single units of code (methods, classes)
- Focus on logic correctness, edge cases, error handling

**Example**: Testing repository query logic for delta sync

```csharp
[Test]
public async Task GetConnectedSystemObjectsModifiedSinceAsync_WithModifiedCsos_ReturnsCsosAfterWatermarkAsync()
{
    // Arrange: Mock repository returns filtered CSOs
    var watermark = DateTime.UtcNow.AddHours(-1);
    _mockCsRepo.Setup(r => r.GetConnectedSystemObjectsModifiedSinceAsync(...))
        .ReturnsAsync(pagedResult);

    // Act: Call the method
    var result = await _jim.ConnectedSystems.GetConnectedSystemObjectsModifiedSinceAsync(...);

    // Assert: Verify correct CSOs returned
    Assert.That(result.Results, Has.Count.EqualTo(1));
}
```

**What Unit Tests Are Good At**:
- ✅ Testing data layer queries
- ✅ Testing business rules
- ✅ Testing validation logic
- ✅ Testing error handling

**What Unit Tests Miss**:
- ❌ Integration between components (e.g., Full Sync -> Delta Sync watermark handoff)
- ❌ Multi-step workflows
- ❌ End-to-end business processes

## 2. Workflow Tests

**Location**: Two complementary test suites:
- `test/JIM.Worker.Tests/Workflows/`: Lower-level workflow tests using `WorkflowTestBase` (over 240 tests across more than 35 fixtures)
- `test/JIM.Workflow.Tests/Scenarios/`: Higher-level scenario tests using `WorkflowTestHarness` (43 tests)

**Purpose**: Test multi-step business processes using real implementations with in-memory database

**Characteristics**:
- Moderate execution speed (seconds per test)
- Use in-memory EF Core database (no Docker required)
- Test multiple components working together
- Focus on workflow correctness and component integration

**Current Coverage** (`JIM.Workflow.Tests`):

| Test File | Tests | Area |
|-----------|------:|------|
| `Scenarios/Entitlement Management/CrossRunReferenceResolutionTests.cs` | 2 | Cross-run reference resolution |
| `Scenarios/Entitlement Management/GroupMembershipSyncTests.cs` | 2 | Group membership sync |
| `Scenarios/Joiners/ProvisioningWorkflowTests.cs` | 4 | Joiner provisioning |
| `Scenarios/Sync/FullSyncAfterImportWorkflowTests.cs` | 2 | Import → Full Sync |
| `Scenarios/Sync/DeltaSyncAfterImportWorkflowTests.cs` | 2 | Import → Delta Sync |
| `Scenarios/Sync/DriftDetectionWorkflowTests.cs` | 14 | Export drift detection |
| `Scenarios/Sync/NoNetChangeWorkflowTests.cs` | 12 | No-change optimisation |
| `Scenarios/Sync/NonStringDataTypeExportTests.cs` | 5 | Non-string data type exports |

Total: 43 tests.

**What Workflow Tests Are Good At**:
- ✅ Testing multi-step workflows (Import -> Sync -> Export)
- ✅ Testing component integration (Full Sync sets watermark, Delta Sync uses it)
- ✅ Testing business process correctness
- ✅ Catching orchestration bugs (like the watermark bug)

**When to Write Workflow Tests**:
- When implementing new multi-step features (e.g., Delta Sync)
- When fixing bugs involving component interaction
- When refactoring workflows to ensure behaviour preserved
- For critical business processes (provisioning, deletion, sync)

**Two Patterns**:

1. **`WorkflowTestBase`** (`test/JIM.Worker.Tests/Workflows/`): Abstract base class with in-memory database and helper methods for creating test data (Connected Systems, CSOs, Synchronisation Rules, Run Profiles). Best for focused tests on specific processor logic.

2. **`WorkflowTestHarness`** (`test/JIM.Workflow.Tests/Harness/`): Higher-level harness that orchestrates complete sync cycles (import → sync → export → confirming import) with state snapshots between steps. Uses `MockCallConnector` to simulate external systems. Best for end-to-end scenario tests.

**Guidelines**:
- Use in-memory EF Core database: `UseInMemoryDatabase(Guid.NewGuid().ToString())`
- Test name format: `<Scenario>_<Action>_<ExpectedOutcome>`
- Keep workflows focused (test one business process per test)
- Choose `WorkflowTestBase` for processor-level tests, `WorkflowTestHarness` for full-cycle scenarios

## 3. Database-Backed Component Tests

**Location**: `test/JIM.Worker.Tests/`, mostly `Repositories/*DatabaseTests.cs` and `Servers/*DatabaseTests.cs`, with further fixtures under `Migrations/` (including the upgrade path from the last released schema to head, #1581), `Notifications/` (the PostgreSQL LISTEN/NOTIFY triggers), `SyncPreview/` (preview isolation and scale) and `Workflows/`. Find them all with `Category=RequiresPostgres`.

**Purpose**: Verify repository and server behaviour against a **real PostgreSQL** database, in the .NET test host, with no other external systems. This tier exists to catch the class of bug the EF Core in-memory provider structurally hides: provider-specific behaviour (query-tracking semantics, shadow foreign keys) and hand-written raw SQL the in-memory provider cannot execute.

**Characteristics**:
- Fast (the Predefined Search suite runs in ~30s); much faster than the Docker Integration tier
- Real PostgreSQL, not in-memory: matches the production provider and the production `NoTracking` default
- No Docker stack, no Samba AD / OpenLDAP / SCIM, not driven by the PowerShell integration runner
- Each fixture migrates the schema once (`[OneTimeSetUp]`) and empties every table between tests by calling `PostgresTestDatabase.ResetAsync(_connectionString)` from `[SetUp]`, so it needs a **dedicated throwaway database** it may freely wipe. Use the helper (in `JIM.TestSupport`) rather than writing a reset: it issues one `TRUNCATE` naming every table, where the per-table loop fixtures used to carry cost about a second per test and made up most of the tier's run time. `DatabaseResetConventionTests` fails the build if a test file enumerates `pg_tables` and truncates on its own

**Gating**: Every fixture carries `[Category("RequiresPostgres")]` and, in `[OneTimeSetUp]`, calls `Assert.Ignore` unless `JIM_TEST_RESET_DB` is set. So a normal `dotnet test` / `jim-test` run (in-memory tiers only) skips them, and they run only when explicitly pointed at a throwaway database.

**Configuration (environment variables)**:

| Variable | Purpose | Default |
|----------|---------|---------|
| `JIM_TEST_RESET_DB` | Name of the throwaway database; **also the opt-in switch** (unset = skip) | (none; required to run) |
| `JIM_TEST_RESET_HOST` | PostgreSQL host | `localhost` |
| `JIM_TEST_RESET_PORT` | PostgreSQL port | `5432` |
| `JIM_TEST_RESET_USER` | Username | `postgres` |
| `JIM_TEST_RESET_PASSWORD` | Password | `postgres` |

**When to write a Database-Backed Component test**:
- The behaviour depends on the real provider: a write path whose persistence turns on tracking vs. no-tracking, a query using raw SQL, a shadow-FK relationship walk
- A workflow/unit test would pass against in-memory but cannot prove the production database behaves the same (the trigger for #849/#850: creating a Predefined Search Criteria Group was a silent no-op that every in-memory test passed)
- You are adding repository/server coverage that asserts against real SQL rather than orchestrating a full sync cycle (that is the Workflow tier) or the whole stack (Integration tier)

**Running locally**:

Use the `jim-test-db` alias, which spins up a disposable PostgreSQL container on port 5433 (so it never collides with your dev `jim-db` on 5432), runs the tier, and tears the container down. The container comes from `test/scripts/Start-PostgresTestServer.ps1`, which CI's `database-tests` job runs too: both use the image pinned in `docker-compose.yml`, with durability off and a `C.UTF-8` cluster as the bundled database has:

```bash
jim-test-db
```

Or point the tier at any throwaway database yourself:

```bash
JIM_TEST_RESET_DB=jim_test JIM_TEST_RESET_HOST=localhost JIM_TEST_RESET_PORT=5432 \
  JIM_TEST_RESET_USER=postgres JIM_TEST_RESET_PASSWORD=postgres \
  dotnet test JIM.sln --filter "Category=RequiresPostgres"
```

**Running in CI**: The `database-tests` job in `.github/workflows/ci.yml` stands up PostgreSQL with `test/scripts/Start-PostgresTestServer.ps1` (the script behind `jim-test-db`), from the image pinned in `docker-compose.yml` rather than a service container's hand-maintained pin (#2075), with `fsync`, `synchronous_commit` and `full_page_writes` off (the database is discarded, and with them on the job's run time followed the runner's disk speed), points `JIM_TEST_RESET_*` at a throwaway `jim_test` database, and runs `dotnet test JIM.sln --filter "Category=RequiresPostgres"` on every PR. It runs alongside the in-memory `build-and-test` job, so the two tiers give independent feedback and a failure here blocks the PR.

**What Database-Backed Component Tests Are Good At**:
- ✅ Catching persistence bugs the in-memory provider's auto-tracking masks (silent no-op writes)
- ✅ Exercising hand-written raw PostgreSQL (query translators, criteria group All/Any semantics)
- ✅ Verifying shadow foreign keys and parent-chain walks against real columns

**What Database-Backed Component Tests Miss**:
- ❌ End-to-end system behaviour with real directories/connectors (that is the Integration tier)
- ❌ UI and API-surface behaviour
- ❌ Performance at scale

## 4. LDAPS Certificate Validation Tests

**Location**: `test/JIM.Worker.Tests/Connectors/LdapsCertificateValidationTests.cs`, `ServerCertificateProbeTests.cs`, `LdapsDownloadedIntermediateTests.cs`, `SambaAdAndUnencryptedLdapTests.cs`, `DirectoryServer389LdapTests.cs`

**Purpose**: Verify LDAPS certificate validation against real directory servers presenting real certificates over TLS, in the .NET test host. This tier exists because JIM deliberately does not make the trust decision itself (#1132): the platform LDAP client validates the chain, the validity period and the certificate's name, and JIM only supplies additional trust anchors. What that client does with those anchors can only be observed by actually connecting to a directory server over TLS, so none of it is unit-testable, and it is exactly the validation the integration stacks used to bypass by setting `LDAPTLS_REQCERT=never` (#1141).

**Characteristics**:
- Real directory servers over real TLS, but no Docker Compose stack and not driven by the PowerShell integration runner: the fixtures connect directly from the .NET test host
- Covers three OpenLDAP variants (a system-trusted CA, a CA that is only trusted via the JIM certificate store, and an expired certificate), a Samba AD Domain Controller, and a 389 Directory Server pair presenting the same JIM-store-only and expired certificates, plus unencrypted LDAP connections to OpenLDAP and Samba AD
- Exercises both directions: connections must be refused for untrusted issuers, name mismatches and expired certificates (with the reason reported), and must succeed once the CA is added to the JIM certificate store

**Gating**: Every fixture carries `[Category("RequiresLdaps")]` and, in `[OneTimeSetUp]`, calls `Assert.Ignore` unless `JIM_TEST_LDAPS_HOST` is set. So a normal `dotnet test` / `jim-test` run skips them, and they run only once pointed at real servers.

**Configuration (environment variables)**:

| Variable | Purpose |
|----------|---------|
| `JIM_TEST_LDAPS_HOST` | Host of the primary OpenLDAP test server; **also the opt-in switch** (unset = skip) |
| `JIM_TEST_LDAPS_PORT` | LDAPS port (default `636`) |
| `JIM_TEST_LDAPS_USERNAME` / `JIM_TEST_LDAPS_PASSWORD` | Bind credentials |
| `JIM_TEST_LDAPS_CA_PATH` | Path to the CA certificate to trust via the JIM certificate store |
| `JIM_TEST_LDAPS_MISMATCH_HOST` | Host presenting a certificate whose name does not match |
| `JIM_TEST_LDAPS_EXPIRED_HOST` / `_EXPIRED_PORT` | Server presenting an expired certificate |
| `JIM_TEST_LDAPS_SYSTEM_TRUSTED_HOST` / `_SYSTEM_TRUSTED_PORT` | Server whose CA is already trusted by the OS, proving JIM's additions are additive rather than a replacement |
| `JIM_TEST_LDAPS_INTERMEDIATE_HOST` / `_INTERMEDIATE_PORT` | Server whose certificate comes from an intermediate CA it does not send, proving that trusting the root through JIM's trust action stores the intermediate JIM had to download, which the LDAP client cannot fetch itself (#1938) |
| `JIM_TEST_LDAPS_AIA_DIRECTORY` / `JIM_TEST_LDAPS_AIA_PORT` | The intermediate and root that server's certificates name for download, and the loopback port written into those addresses; the fixture serves the directory on that port itself, so CI needs no extra image |

The Samba AD and 389 Directory Server rows read the `JIM_TEST_LDAPS_SAMBA_*` and `JIM_TEST_LDAPS_389_*` variables the script prints, and the unencrypted OpenLDAP row reads `JIM_TEST_LDAP_PLAIN_HOST` / `_PORT`, each test ignoring itself when its own are unset.

**Related opt-in category, `RequiresDirectory`**: a few fixtures read a live directory's own data rather than its TLS behaviour: `LdapDnParsingDirectoryTests` (Distinguished Names exactly as OpenLDAP returns them), and `LdapObjectTypeVisibilityDirectoryTests` / `LdapObjectTypeVisibility389DirectoryTests` (which object classes OpenLDAP and 389 Directory Server publish as their own, so the schema screen hides the right ones). They are gated on `JIM_TEST_LDAP_HOST` (OpenLDAP) or `JIM_TEST_DIRSRV_HOST` (389 Directory Server), are not run by any CI job, and are run by hand with `--filter "Category=RequiresDirectory"` when the directory-specific code they cover changes.

**Running locally**: stand up the fixture servers with the standalone script (see `test/scripts/Start-LdapsCertificateTestServers.ps1`; the `-IncludeSambaAd` switch also provisions the Samba AD Domain Controller, and `-Include389` the 389 Directory Server pair), which prints the environment variables above, then:

```bash
dotnet test test/JIM.Worker.Tests/ --filter "Category=RequiresLdaps"
```

**Running in CI**: the `ldaps-tests` job in `.github/workflows/ci.yml` runs `Start-LdapsCertificateTestServers.ps1 -IncludeSambaAd -Include389` to stand the servers up, exports their connection details, then runs `dotnet test test/JIM.Worker.Tests/ --filter "Category=RequiresLdaps"`. It runs on every PR, alongside `build-and-test` and `database-tests`, and asserts `LDAPTLS_REQCERT` is not set in its own environment first: that variable would silently disable the very validation this job exists to prove, turning every refusal case into a false pass.

**What LDAPS Certificate Validation Tests Are Good At**:
- ✅ Proving certificate validation genuinely refuses untrusted issuers, name mismatches and expired certificates
- ✅ Proving a certificate trusted via the JIM certificate store is honoured, additively alongside OS trust anchors
- ✅ Catching a regression that would otherwise only surface once a customer's directory certificate rotated

**What LDAPS Certificate Validation Tests Miss**:
- ❌ The rest of the LDAP Connector's behaviour (schema import, sync, password writes); that is covered by the Integration tier's Samba AD / OpenLDAP scenarios
- ❌ Anything not reachable purely through the TLS handshake and certificate chain

## 5. SQL Server TLS Certificate Validation Tests

**Location**: `test/JIM.Worker.Tests/Connectors/SqlServerTlsCertificateValidationTests.cs`

**Purpose**: Verify the JIM SQL Connector's certificate trust against a real Microsoft SQL Server presenting a real certificate (#1472). The SQL Connector's trust model mirrors the LDAP Connector's (the operating system's anchors get the first say, `TrustServerCertificate` is never used, and a certificate the JIM certificate store vouches for is retried as a pinned anchor), but its unit tests in `SqlConnectorCertificateTrustTests` script both the driver and the look at the server's certificate, so no TLS handshake ever happens there. That gap hid a real defect until this tier existed: the certificate probe opened a bare TLS handshake, which SQL Server answers by dropping the connection, because a TDS 7.x client agrees encryption in a PRELOGIN exchange and carries the handshake inside PRELOGIN packets. Every encrypted failure was reported as "unable to connect", and a certificate in the JIM certificate store was never offered to the driver. `TdsPreLoginTests` now pins that framing in every build, against an in-process fake server; this tier proves it against the real thing.

**Characteristics**:
- One SQL Server container, presenting a certificate for `localhost` issued by a run-time CA that nothing trusts; certificates are generated on every run, never committed
- Covers, on that one server: an unencrypted connection (connects), an encrypted connection with the issuer in the JIM certificate store (connects), an encrypted connection with the server's own certificate in the store (connects; #1914), an encrypted connection with an empty store (refused, reported as `UntrustedIssuer`), an encrypted connection by a name the certificate does not carry (`127.0.0.1`; refused, reported as `NameMismatch`), and the certificate read behind the "trust this certificate" prompt
- Refusals assert the reported reason (a `ServerCertificateRejectedException` and its `FailureReason`), never merely that the connection failed
- Needs no root: no hosts entries and no change to the machine trust store, unlike the LDAPS tier

**Gating**: The fixture carries `[Category("RequiresSqlTls")]` and, in `[OneTimeSetUp]`, calls `Assert.Ignore` unless `JIM_TEST_SQLTLS_HOST` is set, so a normal `dotnet test` / `jim-test` run skips it.

**Configuration (environment variables)**:

| Variable | Purpose |
|----------|---------|
| `JIM_TEST_SQLTLS_HOST` | The name the server's certificate was issued for; **also the opt-in switch** (unset = skip) |
| `JIM_TEST_SQLTLS_PORT` | The published SQL Server port (default `1433`) |
| `JIM_TEST_SQLTLS_USERNAME` / `JIM_TEST_SQLTLS_PASSWORD` | SQL login; the script generates a fresh `sa` password per run |
| `JIM_TEST_SQLTLS_CA_PATH` | Path to the issuing CA certificate to trust via the JIM certificate store |
| `JIM_TEST_SQLTLS_SERVER_CERTIFICATE_PATH` | Path to the certificate the server presents, which the trust-prompt read is checked against |
| `JIM_TEST_SQLTLS_MISMATCH_HOST` | A name reaching the same server that the certificate does not carry |

**Running locally**: stand the server up with `test/scripts/Start-SqlServerTlsTestServer.ps1` (Docker and OpenSSL; no root), which prints the environment variables above, then:

```bash
dotnet test test/JIM.Worker.Tests/ --filter "Category=RequiresSqlTls"
```

Tear down with `Start-SqlServerTlsTestServer.ps1 -Stop`.

**Running in CI**: the `sql-tls-tests` job in `.github/workflows/ci.yml` runs the script, which appends the variables to `$GITHUB_ENV`, then runs `dotnet test test/JIM.Worker.Tests/ --filter "Category=RequiresSqlTls"` and tears the server down. It runs on every PR, alongside `ldaps-tests`, and is a required status check, so a failure blocks the merge.

**Oracle Database TCPS has a sibling tier, `RequiresOracleTls`** (`OracleTlsCertificateValidationTests`, #2581). Oracle's two encrypted modes split the question differently from SQL Server's one:
- *Native Network Encryption* (the SQL Connector's Oracle default) has no certificate at either end; it is negotiated inside the Oracle Net session, so there is no certificate validation to test, and `ResolveSecureEndpoint` correctly answers null for it (pinned by unit tests in `SqlConnectorTests`). Scenario 16 proves the negotiation itself against a real listener (`Connection.OracleEncryption`).
- *TCPS* is genuine TLS from the first byte, and ODP.NET makes the trust decision from an Oracle wallet: JIM writes the root it trusts and the intermediates beneath it as a PEM wallet for the connection (`SqlTrustedServerCertificates`), because the driver builds the chain from the wallet alone and accepts it only when it ends at a root there. None of that is visible to `SqlConnectorCertificateTrustTests`, which scripts the driver.

`test/scripts/Start-OracleTlsTestServer.ps1` stands up Oracle Database Free with a TCPS listener presenting a `localhost` certificate under a run-time root and intermediate, built into a server wallet with the image's own `orapki`, and prints the `JIM_TEST_ORACLETLS_*` variables (host, port, service name, user, the three certificate paths, and the mismatch host). The tier covers: the root in the JIM store (connects, through the wallet), an empty store (refused, `UntrustedIssuer`), only the intermediate or only the server's own certificate in the store (refused, `UntrustedIssuer`: they cannot anchor an Oracle chain), a name the certificate does not carry (refused, `NameMismatch`; #2589), and the read behind the trust prompt (the chain reaches its root). The `oracle-tls-tests` CI job runs it on pull requests that change the SQL Connector; the Oracle image is 13.6GB unpacked, so the job frees disk first and does not run otherwise.

**PostgreSQL has one too, `RequiresPostgresTls`** (`PostgresTlsCertificateValidationTests`, #1452). Npgsql takes a validation callback, so JIM applies its own rule directly (`TrustedCertificateValidator`) rather than handing the driver a file. The mode that allows a callback validates nothing without one, so `PostgresProvider` creates every connection with a callback that refuses everything until JIM's own replaces it. `test/scripts/Start-PostgresTlsTestServer.ps1` stands the server up and prints the `JIM_TEST_PGTLS_*` variables. The `postgres-tls-tests` CI job runs it on pull requests that change the SQL Connector or certificate trust; it is not a required check.

The dialect itself is tested against a real server in the `RequiresPostgres` tier (`PostgresProviderDatabaseTests`), in a schema and with a role it creates and drops: every type both ways, an `enum` column, a `char(n)` key, a read-only account's catalogue, `infinity` and `NaN`, Delta Import watermarks, duplicate values and the uniqueness probe.

**What SQL Server TLS Certificate Validation Tests Are Good At**:
- ✅ Proving JIM can read the certificate a SQL Server presents, which takes a TDS PRELOGIN exchange no unit test makes
- ✅ Proving a certificate the JIM certificate store vouches for is handed to the driver and accepted
- ✅ Proving untrusted issuers and name mismatches are refused and reported as what they are

**What SQL Server TLS Certificate Validation Tests Miss**:
- ❌ Additivity with the operating system's own trust anchors (a system-trusted CA row); the LDAPS tier covers it for the shared trust logic, and adding it here would need root to change the machine trust store
- ❌ SQL Server configured for TDS 8.0 strict encryption only, where TLS comes before PRELOGIN; the SQL Connector connects with `Encrypt=Mandatory`, which such a server refuses anyway
- ❌ The rest of the SQL Connector's behaviour (import, export, Delta Import); that is covered by the Integration tier's Scenario 16

## 6. Active Directory Lab Probes

**Location**: `test/JIM.Worker.Tests/Connectors/ActiveDirectory/`

**Purpose**: Drive the LDAP Connector's Active Directory primitives against a real Windows Server domain controller, in the .NET test host. This tier exists because the connector treats Samba AD as a different directory type from Active Directory (`LdapConnectorRootDse.SupportsPaging` is the visible branch: the paged-results control is never sent to Samba and always sent to Active Directory), so the Samba-based Integration tier never executes the `ActiveDirectory` code paths, and because a Windows Server 2025 domain controller enforces defaults the Samba lab relaxes (LDAP signing, password complexity). See `engineering/prd/done/PRD_ACTIVE_DIRECTORY_LAB.md` (#1853).

**Characteristics**:
- One probe per primitive only a real Active Directory can prove: schema discovery over more than 1,000 `attributeSchema` entries (the directory's MaxPageSize), container enumeration over more than 1,000 organisational units, a Full Import of a group over MaxValRange (1,500 members, returned as `member;range=0-1499`), a duplicate member add on export, the order the directory lists `objectClass` values in, and `unicodePwd` over LDAPS and its refusal over plain LDAP
- Fixtures are created idempotently under `OU=JIM Probes,OU=Corp,<base DN>` by the raw platform LDAP client, never through the connector under test, so a connector defect cannot hide behind a fixture it failed to create
- `OU=Corp` is one of the containers the lab delegates JIM's access over, and every entry in `jim-ad-delegation.acl` is inheritable, so the probe OU inherits exactly that delegation: the probes act as `svc-jim` with the rights a least-privilege deployment grants it, never wider ones (#2040)
- Each probe is written to fail against the domain controller for the right reason before its fix lands, and stays as the regression net afterwards

**Gating**: Every fixture carries `[Category("RequiresActiveDirectory")]` and calls `Assert.Ignore` unless `JIM_TEST_AD_HOST` is set, so a normal `dotnet test` / `jim-test` run skips them.

**Configuration (environment variables)**:

| Variable | Purpose |
|----------|---------|
| `JIM_TEST_AD_HOST` | The domain controller's FQDN, as its certificate names it; **also the opt-in switch** (unset = skip) |
| `JIM_TEST_AD_PORT` | LDAPS port (default `636`) |
| `JIM_TEST_AD_PLAIN_PORT` | Plain LDAP port; optional, used only by the signing refusal probe |
| `JIM_TEST_AD_BASE_DN` | The domain's naming context |
| `JIM_TEST_AD_USERNAME` / `JIM_TEST_AD_PASSWORD` | The delegated account JIM binds as (`CN=svc-jim,...`) |
| `JIM_TEST_AD_ADMIN_USERNAME` / `JIM_TEST_AD_ADMIN_PASSWORD` | An account allowed to create the probe fixtures; defaults to the JIM account |
| `JIM_TEST_AD_CA_PATH` | PEM certificate to trust for LDAPS via the JIM certificate store; omit when the OS already trusts it |

**Running locally** (from a machine with a route to the lab):

```bash
dotnet test test/JIM.Worker.Tests/ --filter "Category=RequiresActiveDirectory"
```

**Running in CI**: on the lab's own workflow (`ad-lab.yml`, self-hosted, never on pull requests), alongside the Active Directory leg of the Integration tier; see the PRD.

**What Active Directory Lab Probes Are Good At**:
- ✅ Exercising the connector branches Samba AD never reaches, in minutes rather than a scenario run
- ✅ Turning "Samba differs from Active Directory here" from a belief into a failing test with the directory's own answer in it

**What Active Directory Lab Probes Miss**:
- ❌ End-to-end synchronisation behaviour (the Integration tier's Active Directory leg)
- ❌ Anything outside the LDAP Connector

## 7. Integration Tests

**Location**: `test/integration/`

**Purpose**: Test the entire system end-to-end with external dependencies

**Characteristics**:
- Slow execution (minutes per test)
- Uses Docker containers (PostgreSQL, Samba AD, etc.)
- Tests full stack including API, database, connectors
- Focus on system-level correctness and realistic scenarios

**Example**: HR to Directory synchronisation scenario

```powershell
./Run-IntegrationTests.ps1 -Scenario Scenario-001-HRToIdentityDirectory -Template Large
```

**Directory types**: `-DirectoryType` selects the directory the scenarios run against: `SambaAD` (default), `OpenLDAP`, `DirectoryServer389`, and `ActiveDirectory`. `All` and `-PreRelease` cover the three container directories and never include `ActiveDirectory`.

**Active Directory leg**: `-DirectoryType ActiveDirectory` runs the same scenarios against real Windows Server domain controllers in the Hyper-V lab (`test/integration/ad-lab/`, see its README for building and operating the lab). No Samba container runs; the runner reverts each domain controller a scenario uses to a Hyper-V production checkpoint over an SSH control plane (`baseline`, or `populated-<template>-<hash>` for Scenario 008's Source and Target, rebuilt when the populate scripts change), runs the LDAP client tools in the `jim-ldap-toolbox` container over LDAPS, trusts each domain controller's certificate in JIM, and records the guest OS build with the results. It needs the lab host and the `JIM_AD_LAB_*` environment variables, so it runs on the lab's own workflow rather than in the ordinary regression. The lab also holds an AD FS server joined to one forest (`adfs-primary`): for Scenarios 030 and 031 the runner adds `test/integration/docker/docker-compose.ad-lab-adfs.yml`, which makes it JIM's identity provider, registers JIM on it with `Register-JIMIdentityProvider` as a customer would, and Scenario 031 signs people in through it (portal, bearer token, `Connect-JIM` and the API reference's Try It). Scenario 031 runs apart from the LDAP scenarios and posts its own commit status, `jim-ad-lab-adfs`, which a release also requires once that gate is switched on (`engineering/RELEASE_PROCESS.md`, "Its AD FS gate"). The per-step behaviour is in `test/integration/README.md` ("Active Directory lab").

**What Integration Tests Are Good At**:
- ✅ Testing the full system as users experience it
- ✅ Testing with real external systems (LDAP, AD, etc.)
- ✅ Testing performance at scale
- ✅ Testing deployment configuration

**What Integration Tests Miss**:
- ❌ Quick feedback (too slow for TDD)
- ❌ Isolation (failures could be infrastructure, not code)
- ❌ Fine-grained debugging (too many moving parts)

## Deployment Boot Tests

Beside the seven tiers, which test JIM's code, one check tests how JIM is deployed.

**Location**: `test/ci/deployment/`, run by the `deployment-boot` job in `.github/workflows/ci.yml` on every pull request and push to `main`.

**Purpose**: Prove that what a customer installs works, on every runtime JIM supports. The integration tests run the development stack, which is not what ships.

**What it does**: builds the images and a release bundle from the commit (`Build-ReleaseBundle.ps1 -SkipImageBuild -SkipArchive`), then installs JIM from that bundle with its own `setup.sh`, offline, three times: on Docker, on rootful Podman and on rootless Podman (`Invoke-DeploymentBoot.ps1`). The bundle is built on Docker's containerd image store, the only one that saves the registry manifest PostgreSQL's digest pin needs; the Docker leg then installs on the classic image store, the harder case for an air-gapped install and the default wherever Docker predates the containerd store. Each leg:
- waits for JIM to answer ready over HTTPS, trusting only the certificate authority the installer created;
- waits for every container's own health check to pass;
- writes a marker to the database and the File Connector volume, stops and starts JIM (Compose down and up; the Quadlet units stopped and started), and checks that JIM came back in new containers with both markers;
- saves the containers' inspect output.

`Compare-RuntimeParity.ps1` then compares what the two runtimes actually run, per service: environment variable names, mounts, read-only root, capabilities kept, no-new-privileges and user. A difference fails the check unless its `$IntendedDifferences` list explains it, with a reason. Its comparison logic has Pester tests in `test/ci/deployment/Tests/`, which `build-and-test` runs.

**Running it locally**: each leg needs a host where it may create an account, change a sysctl and take a port below 1024, so it is meant for CI's throwaway runners. CI passes `-Port 444` because a GitHub-hosted runner can hold port 443 itself, which the installer refuses; left out, the leg uses 443, as the deployment lab does. For a leg on a test host, build a bundle, start `Start-TestIdentityProvider.ps1`, and run `Invoke-DeploymentBoot.ps1` with `-KeepRunning` to look around afterwards.

**Status**: a required check on `main` since 2026-09-29, after 40 green runs and none failed (plan D6 in `engineering/plans/done/PODMAN_SUPPORT.md`). It pulls Keycloak from quay.io and PostgreSQL from Docker Hub on every run, so an outage at either blocks merges while it lasts; an administrator can take it out of the ruleset for the duration.

### Deployment lab

**Location**: `test/ci/deployment/lab/`, run by `.github/workflows/deploy-lab.yml` on the dedicated LXD lab host, a self-hosted runner in its own runner group (see the lab's README; the host's setup and the runner's registration are in `TetronIO/ci-runners`, `docs/deploy-lab.md`).

**Purpose**: What `deployment-boot` cannot reach from GitHub's Ubuntu runners: Red Hat Enterprise Linux (AlmaLinux 9 and CentOS Stream 10, SELinux enforcing, firewalld, NetworkManager), a host with no route to the internet, a host reboot, and a sign-in from another machine. It found most of #1876's defects, among them #1953 (AppArmor crashing .NET on Ubuntu's rootful Podman) and #2009 (NetworkManager unplugging rootful Podman's pods on AlmaLinux).

**What it does**: installs a bundle on a fresh VM per cell of a matrix (`Cells.psd1`) of operating system, runtime and network, as many cells at once as the host's memory holds. Each cell checks the bundle's checksums, runs `Invoke-DeploymentBoot.ps1` inside the VM (so the lab and CI check the same things), then from the lab host checks readiness over HTTPS, an OIDC sign-in by the initial administrator, a reboot, and that nothing crashed. Upgrade cells install the latest release with real data (an LDAP Connected System whose stored credential must still decrypt), upgrade by the Upgrading guide, reboot, and roll back by it, running every command the guide gives as written there (`Get-DocumentedCommand.ps1`); three more (`-up-oldest`, on Docker and both kinds of Podman) start instead from the oldest release the guides say can be upgraded from (`OldestRelease` in `Cells.psd1`, v0.16.0), skipping every release in between, as a customer who upgrades now and then does (#2653). InstallerCases cells check that every setting the installer refuses, a run stopped with Ctrl+C, and a declined or refused run over an installation leave every file and container exactly as they were, that a re-run serves its new certificate, and that `--renew-certificate` and `--certificate` do what they say; ExternalDatabase cells install against a PostgreSQL server of the customer's own, prepared by the deployment guide's SQL, on a VM beside JIM's; ReverseProxy cells put JIM behind nginx, configured from TLS and Reverse Proxy's own example, re-encrypting from a proxy on its own VM (Docker and rootful Podman) and forwarding plain HTTP on the JIM host's loopback interface (Docker), and Apache httpd re-encrypting from a proxy of its own on AlmaLinux with SELinux enforcing (failing with 503 until `httpd_can_network_connect` is set, as the guide says), and check through the proxy a sign-in, the client's address in the audit log, the portal's WebSocket and, for plain HTTP, that sign-in and password requests fail until `JIM_TRUSTED_PROXIES` is set (#2654, #2738); rootful Podman cells on AlmaLinux and CentOS Stream check the installer's firewalld reload service through a `firewall-cmd --reload` and that NetworkManager leaves JIM's veth interfaces unmanaged; FileConnector cells mount and label a host folder as the File Connector guide says, rootful and rootless with SELinux enforcing, and import a CSV from it through a File Connector Connected System (#2738); Ansible cells, rootful and rootless on AlmaLinux 9 and CentOS Stream 10 (standing in for RHEL 9 and 10), run Deploying on RHEL with Ansible's own playbook with the RHEL System Roles from the distribution's packages, air-gapped, and check JIM is ready, signs in, survives a second play, a firewalld reload, a restart and a reboot, with no SELinux denial (#2698); the Soak cell restarts JIM 20 times and reboots its host 5 times, checking it comes back each time. The matrix, scheduling, sign-in parsing and report have Pester tests in `test/ci/deployment/lab/Tests/`, which `build-and-test` runs.

**Running in CI**: nightly on `main`, on every push to `main` that changes `VERSION` (so merging a release pull request tests the release commit), and on demand (`gh workflow run deploy-lab.yml --ref main`, optionally with a choice of cells). Never on pull requests. A full run is 35 cells in about 65 minutes. It posts a `jim-deploy-lab` commit status, and a release is refused unless the commit being tagged has a green one (`engineering/RELEASE_PROCESS.md`, "The Deployment Lab Gate").

**Running locally**: on the lab host, `Invoke-DeploymentLab.ps1` (see the README's "Running it").

**Online cells**: eight more cells (tag `online`) install the latest published release with the installation guide's one-line installer, and upgrade to it from the release before it by the guide's connected steps, downloading from GitHub and ghcr.io. They test what is published rather than the commit, so the nightly run and the release gate leave them out; `release.yml` dispatches them once a stable release is out, and they post `jim-deploy-lab-online`, which no gate reads. Their first run found JIM's images private on ghcr.io, failing every online install; `release.yml` now checks every image can be pulled anonymously before it publishes a release (#1876).

## The Watermark Bug: A Case Study

**The Bug**: Delta Sync processed ALL 10,000 CSOs instead of just the 1 modified CSO

**Why Unit Tests Didn't Catch It**:
- ✅ Unit tests verified repository queries worked correctly
- ✅ Unit tests verified watermark property existed
- ❌ Unit tests didn't verify Full Sync **sets** the watermark
- ❌ Unit tests didn't verify Delta Sync **uses** the watermark
- ❌ Unit tests didn't test the workflow: Full Sync -> Delta Sync

**Why Integration Tests Caught It**:
- ✅ Integration test ran Full Sync then Delta Sync in sequence
- ✅ Integration test measured actual performance (took forever)
- ❌ But integration tests are slow and expensive to run

**How Workflow Tests Caught It**:
- ✅ `SyncWorkflowTests` runs Full Sync -> Delta Sync
- ✅ Asserts `ObjectsProcessed == 1`, not `100`
- ✅ Runs in seconds, not minutes
- ✅ Provides clear failure message
- ✅ Now prevents regression on every commit

## Test Coverage Goals

| Category | Target Coverage | When to Run |
|----------|----------------|-------------|
| Unit Tests | 80%+ of business logic | On every commit (pre-commit hook) |
| Workflow Tests | Critical workflows (sync, provisioning, deletion) | On every commit |
| Database-Backed Component Tests | Provider-specific / raw-SQL repository behaviour | On every PR (CI `database-tests` job); locally via `jim-test-db` |
| LDAPS Certificate Validation Tests | Certificate chain, name and expiry validation against real directories | On every PR (CI `ldaps-tests` job) |
| Integration Tests | Key scenarios (Scenarios 001-005) | On PR, nightly, before release |

## Best Practices

### Unit Tests
- **DO**: Test individual methods with mocks
- **DO**: Test edge cases and error conditions
- **DO**: Keep tests fast (< 100ms each)
- **DON'T**: Test framework code or external libraries
- **DON'T**: Test multiple components together (use Workflow Tests)

### Workflow Tests
- **DO**: Test multi-step business processes
- **DO**: Use real implementations (not mocks)
- **DO**: Test critical workflows (sync, export evaluation, deletion)
- **DO**: Assert on outcomes, not implementation details
- **DON'T**: Test UI or API layer (use Integration Tests)
- **DON'T**: Test with real external systems (use in-memory)

### Integration Tests
- **DO**: Test complete user scenarios
- **DO**: Use realistic data scales
- **DO**: Test with production-like configuration
- **DON'T**: Use for TDD (too slow)
- **DON'T**: Duplicate workflow test coverage

## Writing Workflow Tests

### Pattern 1: WorkflowTestBase (Processor-Level Tests)

Extend `WorkflowTestBase` in `test/JIM.Worker.Tests/Workflows/` for tests that exercise individual processors with real database state.

```csharp
[TestFixture]
public class SyncWorkflowTests : WorkflowTestBase
{
    [Test]
    public async Task DeltaSync_WithNoModifications_ProcessesZeroCsosAsync()
    {
        // Arrange: Create test data using base class helpers
        var system = await CreateConnectedSystemAsync();
        var csoType = await CreateCsoTypeAsync(system.Id);
        await CreateCsosAsync(system.Id, csoType.Id, count: 100);

        // Act: Run Full Sync then Delta Sync
        // ... processor setup and execution ...

        // Assert: Processed 0 CSOs (not 100!)
        Assert.That(activity.ObjectsProcessed, Is.EqualTo(0));
    }
}
```

### Pattern 2: WorkflowTestHarness (Scenario Tests)

Use `WorkflowTestHarness` in `test/JIM.Workflow.Tests/Scenarios/` for end-to-end scenario tests that orchestrate full sync cycles with mock connectors.

```csharp
[TestFixture]
public class FullSyncAfterImportWorkflowTests
{
    [Test]
    public async Task FullImportThenSync_WithNewObjects_ProjectsToMetaverseAsync()
    {
        using var harness = new WorkflowTestHarness();

        // Setup: Create Connected System with mock connector
        await harness.CreateConnectedSystemAsync("HR", ...);

        // Execute: Import -> Sync cycle
        await harness.ExecuteFullImportAsync("HR");
        await harness.ExecuteFullSyncAsync("HR");

        // Assert: Objects projected to metaverse
        var snapshot = harness.LatestSnapshot;
        Assert.That(snapshot.MetaverseObjects, Has.Count.GreaterThan(0));
    }
}
```

## Workflow Coverage Status

| Business Process | Status | Test Location |
|-----------------|--------|---------------|
| Delta Sync (watermark) | ✅ Done | `JIM.Worker.Tests/Workflows/SyncWorkflowTests.cs` |
| Deletion Rules | ✅ Done | `JIM.Worker.Tests/Workflows/DeletionRuleWorkflowTests.cs` |
| Export Confirmation | ✅ Done | `JIM.Worker.Tests/Workflows/ExportConfirmationWorkflowTests.cs` |
| Attribute Recall / Expressions | ✅ Done | `JIM.Worker.Tests/Workflows/AttributeRecallExpressionWorkflowTests.cs` |
| Provisioning (Joiners) | ✅ Done | `JIM.Workflow.Tests/Scenarios/Joiners/ProvisioningWorkflowTests.cs` |
| Drift Detection | ✅ Done | `JIM.Workflow.Tests/Scenarios/Sync/DriftDetectionWorkflowTests.cs` |
| No Net Change Optimisation | ✅ Done | `JIM.Workflow.Tests/Scenarios/Sync/NoNetChangeWorkflowTests.cs` |
| Full Import → Sync | ✅ Done | `JIM.Workflow.Tests/Scenarios/Sync/FullSyncAfterImportWorkflowTests.cs` |
| Delta Import → Sync | ✅ Done | `JIM.Workflow.Tests/Scenarios/Sync/DeltaSyncAfterImportWorkflowTests.cs` |
| Group Membership Sync | ✅ Done | `JIM.Workflow.Tests/Scenarios/Entitlement Management/GroupMembershipSyncTests.cs` |
| Non-String Data Types | ✅ Done | `JIM.Workflow.Tests/Scenarios/Sync/NonStringDataTypeExportTests.cs` |
| Projection (CSO -> MVO join) | ⚠️ Partial | Covered implicitly by sync tests; no dedicated test |
| Synchronised Deprovisioning (Connected System deletion) | ✅ Done | `JIM.Worker.Tests/Workflows/SynchronisedDeprovisioningWorkflowTests.cs` |
| Stranded-value recall after a Connector Space clear | ✅ Done | `JIM.Worker.Tests/Workflows/StrandedValueSweepWorkflowTests.cs` |
| Attribute value recall on mapping or Synchronisation Rule deletion | ✅ Done | `JIM.Worker.Tests/Workflows/MappingDeletionChoiceWorkflowTests.cs`, `RemovedMappingRecallWorkflowTests.cs`, `SyncRuleDeletionRecallWorkflowTests.cs` |
| Pending Export stage-to-execute contract | ✅ Done | `JIM.Worker.Tests/Workflows/StageToExecuteContractTests.cs`, `UnconfirmedProvisioningDeleteWorkflowTests.cs` |
| Sync Preview fidelity (preview matches a real run) | ✅ Done | `JIM.Worker.Tests/Workflows/SyncPreviewFidelityTests.cs` |
| Export Evaluation (PendingExport) | ✅ Done | 67 dedicated unit tests in `JIM.Worker.Tests/OutboundSync/` (`ExportEvaluationTests.cs`, `ExportEvaluationMergeTests.cs`, `ExportEvaluationNoChangeTests.cs`) |

## ⚠️ CRITICAL: EF Core In-Memory Database Limitations ⚠️

> **This is a fundamental limitation that affects ALL unit and workflow tests using EF Core's in-memory provider.**

### The Problem: Navigation Property Auto-Tracking

EF Core's in-memory database provider **automatically tracks and loads navigation properties**, which masks bugs that would occur in production with PostgreSQL.

**In PostgreSQL (production):**
```csharp
// Without explicit .Include(), navigation properties are NULL
var cso = await context.ConnectedSystemObjects.FirstAsync(c => c.Id == id);
// cso.MetaverseObject is NULL ❌
// cso.MetaverseObject.Type is NULL ❌
```

**In EF Core In-Memory (tests):**
```csharp
// Navigation properties are auto-tracked and available WITHOUT .Include()
var cso = await context.ConnectedSystemObjects.FirstAsync(c => c.Id == id);
// cso.MetaverseObject is POPULATED ✅ (but shouldn't be!)
// cso.MetaverseObject.Type is POPULATED ✅ (but shouldn't be!)
```

### Real-World Example: Drift Detection Bug (January 2026)

**Bug**: `GetConnectedSystemObjectsModifiedSinceAsync()` was missing `.Include(cso => cso.MetaverseObject).ThenInclude(mvo => mvo.Type)`

**Result in Production**:
- `targetMvo.Type` was always `null`
- Export rule filter `r.MetaverseObjectTypeId == targetMvo.Type?.Id` always evaluated to `false`
- Drift detection found NO applicable export rules
- NO corrective Pending Exports were created
- **Scenario 008 integration test failed**

**Result in Unit/Workflow Tests**:
- All tests **PASSED** ✅
- The in-memory database auto-tracked `MVO.Type`
- The bug was completely invisible to our test suite

### Implications for Testing

| Test Type | Can Detect Missing `.Include()`? | Reliable for Navigation Properties? |
|-----------|----------------------------------|-------------------------------------|
| Unit Tests (mocked) | ❌ No - mocks return whatever you configure | ❌ No |
| Workflow Tests (in-memory) | ❌ No - auto-tracking masks the bug | ❌ No |
| Database-Backed Component Tests (PostgreSQL) | ✅ Yes - real database behaviour | ✅ Yes |
| Integration Tests (PostgreSQL) | ✅ Yes - real database behaviour | ✅ Yes |

### What This Means

1. **Unit and workflow tests CANNOT validate that repository queries load required navigation properties**
2. **Only real-PostgreSQL tests can verify `.Include()` chains are correct**; this means the Database-Backed Component tier (tier 3) or the Integration tier (tier 7). The Database-Backed tier is the cheaper of the two and runs on every PR, so reach for it first
3. **Any bug involving missing navigation property loading will pass all unit/workflow tests**

### Defensive Measures

Because we cannot rely on unit/workflow tests to catch these bugs, we employ:

1. **Defensive Null Checks with Logging**: Add explicit null checks before using navigation properties, with warning logs that identify the missing Include:
   ```csharp
   if (targetMvo.Type == null)
   {
       Log.Warning("MVO {MvoId} has null Type - navigation property not loaded. " +
           "Ensure query includes MVO.Type", targetMvo.Id);
       return result;
   }
   ```

2. **Integration Test Coverage**: Critical code paths MUST have integration test coverage that exercises the actual PostgreSQL database

3. **Code Review Focus**: Pay special attention to:
   - New repository queries - verify all required `.Include()` chains
   - Code that accesses navigation properties - verify the query loads them
   - Changes to existing queries - verify no `.Include()` was accidentally removed

4. **Documentation in Code**: Add comments explaining why navigation properties are needed:
   ```csharp
   .Include(cso => cso.MetaverseObject)
       .ThenInclude(mvo => mvo!.Type) // Required for drift detection export rule filtering
   ```

### Summary

**Only real-PostgreSQL tests prove correct navigation property loading** (the Database-Backed Component tier or the Integration tier). Unit and workflow tests provide value for logic correctness, but they fundamentally cannot detect missing `.Include()` statements due to EF Core in-memory provider behaviour. Always run a real-PostgreSQL tier before releasing changes that modify repository queries.

---

## Summary

- **Unit Tests**: Fast, isolated, test individual components (mocked)
- **Workflow Tests**: Moderate speed, test multi-component workflows in-memory, catch integration bugs
- **Database-Backed Component Tests**: Real PostgreSQL in the .NET test host, catch provider-specific and raw-SQL bugs the in-memory provider hides; fast enough to run on every PR
- **LDAPS Certificate Validation Tests**: Real directory servers over TLS in the .NET test host, prove certificate validation genuinely refuses what it should and trusts what it should; fast enough to run on every PR
- **Integration Tests**: Slow, test full system with Docker + external directories, validate production-like behaviour

The seven tiers complement each other. The watermark bug demonstrates why unit and workflow tests are not enough on their own; the Predefined Search silent-no-op bug (#849/#850) demonstrates why a real-PostgreSQL tier below the heavy Integration stack is worth having - it caught a persistence bug in ~30s that every in-memory test passed; the LDAPS certificate tier exists for the same reason one layer up the stack: JIM's own trust decision is untestable without a real TLS handshake, and the integration stacks used to paper over that entirely by disabling validation; the SQL Server TLS tier proved the point on arrival, finding that JIM had never been able to read a SQL Server's certificate at all; the Active Directory lab probes exist because the connector runs a different branch for Active Directory than for Samba AD, and no amount of Samba testing executes it.

**⚠️ Critical Caveat**: Due to EF Core in-memory database limitations (see above), a real-PostgreSQL tier (Database-Backed Component or Integration) is the only reliable way to verify navigation property loading. Unit and workflow tests will PASS even when `.Include()` statements are missing.
