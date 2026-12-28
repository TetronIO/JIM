# Testing Reference

> Detailed testing patterns for JIM. See root `CLAUDE.md` for build/test requirements.

## Test-Driven Development (TDD)

JIM requires TDD. The workflow is **Red → Green → Refactor**:

1. **Write the test first**: before any implementation
2. **Run it, confirm it fails (Red)**: a test that cannot fail is not a useful test
3. **Implement the minimum code to pass (Green)**
4. **Run again, confirm it passes**
5. **Refactor**: clean up without breaking the test

**For bug fixes:**
- Write a test that reproduces the bug → it must fail before your fix
- Implement the fix → run the test → it must now pass
- This proves correctness and prevents regression

**NEVER** write the implementation first and then write a test to match it. The test must fail before the fix to be meaningful.

**Not for cosmetic or text-only UI changes.** Separators, spacing, alignment, colour, CSS, icons and wording need no test, and tests must not pin them (see root `CLAUDE.md` > "Cosmetic and text-only UI changes need no tests").

## Test Projects

- `test/JIM.Models.Tests/` - domain model unit tests
- `test/JIM.Worker.Tests/` - sync engine and worker unit tests
- `test/JIM.Web.Api.Tests/` - REST API, application server and Helpers tests
- `test/JIM.Web.Tests/` - JIM.Web UI tests: causality display logic (plain NUnit classes) and Blazor component tests (bUnit; test-only dependency, nothing ships in containers); scope rules below
- `test/JIM.Utilities.Tests/`, `test/JIM.InMemoryData.Tests/`, `test/JIM.Workflow.Tests/` - supporting suites

## Test Structure

- Use NUnit with `[Test]` attribute
- Async tests: `public async Task TestNameAsync()`
- Use `Assert.That()` syntax
- Group related assertions with `using (Assert.EnterMultipleScope()) { ... }`, never `Assert.Multiple(...)` (rationale in `src/CLAUDE.md`; note that a `return` inside the scope exits the whole test method, unlike the old lambda)
- Mock with Moq: `Mock<DbSet<T>>`
- Test naming: `MethodName_Scenario_ExpectedResult`

**Common Test Pattern:**
```csharp
[Test]
public async Task GetObjectAsync_WithValidId_ReturnsObject()
{
    // Arrange
    var expectedObject = new MetaverseObject { Id = Guid.NewGuid() };

    // Act
    var result = await _server.GetObjectAsync(expectedObject.Id);

    // Assert
    Assert.That(result, Is.Not.Null);
    Assert.That(result.Id, Is.EqualTo(expectedObject.Id));
}
```

## Tests run with flags on

Feature-flagged behaviour (#1781) is tested as though the feature had shipped, not against the flag-off default. Construct the flag server's backing settings store with the flags under test enabled via `JIM.TestSupport.InMemoryServiceSettingsRepository.WithAllFeatureFlagsEnabled()`: `repo.Setup(r => r.ServiceSettings).Returns(InMemoryServiceSettingsRepository.WithAllFeatureFlagsEnabled())` before constructing the `JimApplication`. See `engineering/DEVELOPER_GUIDE.md` > "Feature Flags" for the full lifecycle.

## Blazor component tests (bUnit)

`test/JIM.Web.Tests/` renders JIM.Web's Razor components with [bUnit](https://bunit.dev) and asserts on them from NUnit (alongside its plain NUnit tests for causality display logic). Component rendering tests exist because some UI defects are only expressible at component level: the `PrefilledFormValidator` bug (the parent's `OnAfterRenderAsync` running before `MudForm`'s, so the initial validation result was overwritten) is a lifecycle-ordering fault that no plain unit test can reach.

**Scope; keep it narrow.** In scope: components under `src/JIM.Web/Shared/` that carry logic or lifecycle behaviour. Out of scope: components that are pure markup, and pages, with two standing exceptions: the Run Profile Execution Item detail page, whose causality panel wiring is page-owned and only observable at page level, and the Causality Explorer, whose re-centring (the router re-parameterising one page instance with a new focus) is only observable at page level too. Tests arrive when a component is written or changed; the existing component set is **not** retrofitted wholesale, because broad UI coverage buys little and costs upgrade friction on every MudBlazor release.

**Convention sweeps live here too.** A UI convention whose failure mode is "the next page hand-rolls its own version" cannot be caught by a per-component test: every individual instance renders correctly, and the defect is the *absence* of the shared component somewhere else. Those are source-shape tests that walk `src/JIM.Web`'s `.razor` files and fail with a list of offending call sites (`SearchFieldConventionTests`; see `src/JIM.Web/CLAUDE.md` > "Search and filter boxes"). Reach for one only when a convention has actually regressed more than once; prose in `src/JIM.Web/CLAUDE.md` is the default, and a sweep that encodes taste rather than a real defect is just friction. Give any such test an escape hatch that is a visible marker comment in the markup rather than an allowlist inside the test, so the justification sits where the next author will read it.

**Assert on JIM's own markup and component state, never on MudBlazor's generated CSS class names.** Those are a third party's implementation detail and churn between MudBlazor releases; a suite that breaks on every upgrade gets ignored, which is worse than no suite. Prefer `FindComponent<T>()`/`HasComponent<T>()` and a component's own parameters over DOM structure.

Derive fixtures from `JimComponentTestContext`, which registers MudBlazor's services and sets bUnit's JS interop to loose mode (MudBlazor calls into JavaScript widely; without loose mode components throw on unconfigured invocations). It also disposes every rendered component after each test, so a fixture needs no `[TearDown]` for that. Where a test must dispose mid-test, call `DisposeRenderedComponentsAsync()`, never bUnit's `DisposeComponentsAsync()` directly: bUnit 2.11.3 clears its root list outside the dispatcher, so a component still finishing a delay when the test ends is either never disposed or fails the teardown with "Collection was modified" (the base class comment has the detail).

```csharp
[TestFixture]
public class TextValueDisplayTests : JimComponentTestContext
{
    [Test]
    public void TextValueDisplay_WhitespaceOnlyValue_RendersWhitespaceValueNotEmptyValue()
    {
        var cut = Render<TextValueDisplay>(p => p.Add(c => c.Value, "   "));

        Assert.That(cut.HasComponent<WhitespaceValue>(), Is.True);
    }
}
```

Notes:
- The project uses `Microsoft.NET.Sdk.Razor`, not the plain SDK; bUnit needs the Razor SDK's compilation support. This is why it is a separate project rather than tests added to `JIM.Web.Api.Tests`.
- It used to pin `AngleSharp` forward as a direct reference, because bUnit 2.7.2 resolved 1.4.0 and that carries CVE-2026-54570. bUnit 2.8.6 resolves 1.5.2, past the 1.5.0 fix, so the pin was dropped. Add one back only if a future advisory outruns bUnit's own floor; the csproj comment records the pattern.
- `CausalityBunitContext.Create()` is a thin factory over the same base for test methods that prefer a disposable local context; the configuration lives in `JimComponentTestContext` either way.

## Debugging Failing Tests

- Claude Code cannot interactively debug with breakpoints like an IDE
- To diagnose issues, add temporary `Console.WriteLine()` statements to trace execution and inspect variable values
- Test output appears in the test results under "Standard Output Messages"
- **IMPORTANT**: Remove all debug statements before committing

## Inspecting Docker Container Binaries

When checking whether compiled code is present in a running Docker container (e.g., verifying a fix was included in the image), **do NOT use `strings`**; it is not installed in the runtime container images and silently returns no output, leading to false conclusions.

Use this approach instead:
```bash
docker compose exec jim.worker bash -c 'cat /app/JIM.PostgresData.dll | tr -d "\0" | grep -o "MethodName"'
```

## EF Core In-Memory Database Limitation

- Unit and workflow tests use EF Core's in-memory database which **auto-tracks navigation properties**
- This MASKS bugs where `.Include()` statements are missing from repository queries
- **Integration tests are the ONLY reliable way to verify navigation property loading**
- When modifying repository queries, ALWAYS run integration tests to verify `.Include()` chains are correct
- Add defensive null checks with logging for navigation properties to catch missing `.Include()` at runtime
- See `docs/TESTING_STRATEGY.md` for full details and real-world example (Drift Detection bug January 2026)
- **Asserting on a navigation property? First confirm the *specific* retrieval overload eager-loads it.** Retrieval methods of the same entity differ in their `.Include()` chains (per the entity-retrieval taxonomy in `src/CLAUDE.md`); for example `GetTemplateAsync(string name)` and `GetTemplateAsync(int id)` load different navigations. A real-PostgreSQL test that asserts on a navigation the chosen overload does not include will read an empty/null collection and fail (or trip a CS8602 warning), even though the data is correct in the database. Either load via the overload that includes it, or assert against the source-of-truth table directly (e.g. count the M2M join table) so the assertion does not depend on a query's include chain.

## Resource Usage Diagnostics

### Per-test memory snapshots (unit + workflow tests)

Every test project references `JIM.TestSupport`, which registers an assembly-level NUnit `TestActionAttribute` that snapshots process memory before and after each test. It's **opt-in** via an environment variable and a no-op otherwise, so normal runs incur no overhead.

To capture:
```bash
export JIM_TEST_MEMORY_LOG=/tmp/jim-test-memory.csv
dotnet test JIM.sln                          # or a specific test project
```

The CSV is **line-flushed** (`FileOptions.WriteThrough` + explicit flush after each row), so if a run OOMs you still have the last completed row on disk. Columns: `timestamp_utc, assembly, test, phase, managed_mb, working_set_mb, gen0_count, gen1_count, gen2_count`.

Useful for:
- Finding individual tests that leak memory (`managed_mb` delta between `before` and `after` rows)
- Correlating Gen2 collections with memory spikes
- Identifying which assembly dominates `dotnet test JIM.sln` peak RAM (compare `working_set_mb` across assemblies)

### Container stats during integration runs

`Run-IntegrationTests.ps1` automatically starts a `docker stats` sampler in a background job for every scenario invocation. Output goes to `test/integration/results/docker-stats-<scenario>-<template>-<timestamp>.csv`, one row per container per 2s. Covers `jim.worker`, `jim.web`, `jim.scheduler`, `jim.database`, directory containers, etc. Combine with the in-process `LogPageMemoryDiagnostics` lines in the worker log (set `-LogLevel Debug`) for the managed-heap view.

## Test Data Generation

**Change History UI Test Data:**

For testing the Change History UI (CSO and MVO change timelines), use the SQL seed script rather than workflow tests for faster iteration:

```bash
# Run against your development/test database
docker compose exec jim.database psql -U jim -d jim_test -f /workspaces/JIM/test/data/seed-change-history-simple.sql
```

**Maintaining the SQL Script:**

The SQL script at `test/data/seed-change-history-simple.sql` generates realistic change history data for UI testing. **If the database schema changes** (e.g., new columns, renamed tables, changed relationships for MetaverseObjectChanges, ConnectedSystemObjectChanges, or related tables), you MUST regenerate this script:

1. **When to regenerate:**
   - Migrations added/changed for MetaverseObjectChanges, MetaverseObjectChangeAttributes, MetaverseObjectChangeAttributeValues tables
   - Migrations added/changed for ConnectedSystemObjectChanges and related tables
   - New enum values for ObjectChangeType, ValueChangeType, or ChangeInitiatorType
   - Changes to MetaverseObject, MetaverseAttribute, or navigation property structures

2. **How to regenerate:**
   - Read the current `test/data/seed-change-history-simple.sql` to understand the data scenario
   - Review recent migrations in `src/JIM.PostgresData/Migrations/` to understand schema changes
   - Rewrite the SQL script to match the new schema while preserving the same realistic test scenario:
     - Alice (Person): 5-7 changes including promotions, department moves, email updates, salary changes
     - Bob (Person): 7-9 changes including manager reference changes (add/remove/re-add Alice as manager)
     - Engineers Group: 4-5 changes including name changes and member additions/removals (Alice, Bob)
     - Platform Team Group: 1-3 changes including description updates
   - Test the script works by running it against a fresh test database
   - Document any schema-specific requirements in comments within the SQL file

3. **Script design principles:**
   - Self-contained: Creates MVOs and attributes if they don't exist
   - Idempotent where possible: Check for existing data before inserting
   - Realistic enterprise scenarios: Job titles, departments, salaries, dates that make sense
   - Covers all attribute types: Text, Number, LongNumber, DateTime, Boolean, Reference
   - Tests edge cases: Reference attributes being added/removed multiple times
   - Output URLs at end: Print MVO IDs so user can immediately navigate to test pages

4. **Alternative - Workflow Tests:**
   If you prefer writing C# workflow tests instead of SQL, see `/workspaces/JIM/test/JIM.Workflow.Tests/ChangeHistoryScenarioTests.cs` for a starting point (incomplete as of Jan 2026). Workflow tests are slower to run but type-safe and easier to maintain if you understand the WorkflowTestHarness API.

## Integration Testing

**IMPORTANT: The correct way to run integration tests is NOT by directly invoking scenario scripts.**

Instead, use the main integration test runner which handles setup, environment management, and teardown:

```powershell
# From repository root, run in PowerShell (not bash/zsh)
cd /workspaces/JIM

# Interactive menu - select scenario with arrow keys
./test/integration/Run-IntegrationTests.ps1

# Run ALL scenarios sequentially (full regression)
./test/integration/Run-IntegrationTests.ps1 -Scenario All -Template Small

# Run a specific scenario directly (the number, Scenario-NNN or descriptive name also resolve: -Scenario 1)
./test/integration/Run-IntegrationTests.ps1 -Scenario Scenario-001-HRToIdentityDirectory

# Run with a specific template size (Nano, Micro, Small, Medium, Large, Scale100k50Groups, Scale200k55Groups, Scale500k65Groups, Scale750k70Groups, Scale1m80Groups; or long-tail / OpenLDAP-only Scale100k5kGroups, Scale200k10kGroups, Scale500k25kGroups, Scale750k40kGroups, Scale1m60kGroups)
./test/integration/Run-IntegrationTests.ps1 -Template Small

# Run against OpenLDAP instead of Samba AD
./test/integration/Run-IntegrationTests.ps1 -Scenario All -Template Small -DirectoryType OpenLDAP

# Run against 389 Directory Server (same lab shape as OpenLDAP; Scenarios 014, 019 and 022 stay OpenLDAP only)
./test/integration/Run-IntegrationTests.ps1 -Scenario All -Template Small -DirectoryType DirectoryServer389

# Run against ALL directory types (full cross-directory regression: Samba AD, then OpenLDAP, then 389 Directory Server)
./test/integration/Run-IntegrationTests.ps1 -Scenario All -Template Small -DirectoryType All

# Run against ALL directory types with different template sizes per directory
./test/integration/Run-IntegrationTests.ps1 -Scenario All -DirectoryType All -TemplateSambaAD Medium -TemplateOpenLDAP Scale100k50Groups -TemplateDirectoryServer389 Large

# Run the directory passes side by side, one isolated stack ("lane") each: about as long as the slowest pass
./test/integration/Run-IntegrationTests.ps1 -PreRelease -Parallel

# Run only a specific test step (Joiner, Mover, Leaver, Reconnection, etc.)
./test/integration/Run-IntegrationTests.ps1 -Step Joiner

# Skip reset for faster re-runs (keeps existing environment)
./test/integration/Run-IntegrationTests.ps1 -SkipReset

# Skip rebuild (use existing Docker images)
./test/integration/Run-IntegrationTests.ps1 -SkipReset -SkipBuild

# Setup only - configure environment without running tests (for demos, manual exploration)
./test/integration/Run-IntegrationTests.ps1 -Scenario Scenario-001-HRToIdentityDirectory -SetupOnly

# Set log level (overrides .env for this run, restores afterwards)
./test/integration/Run-IntegrationTests.ps1 -LogLevel Warning

# Disable change tracking (reduces database writes for large tests)
./test/integration/Run-IntegrationTests.ps1 -DisableChangeTracking

# Large-scale test with reduced logging and no change tracking
./test/integration/Run-IntegrationTests.ps1 -Template Large -LogLevel Warning -DisableChangeTracking
```

**What the runner does automatically:**
1. Resets environment (stops containers, removes volumes)
2. Rebuilds and starts JIM stack + Samba AD
3. Waits for all services to be ready
4. Creates infrastructure API key
5. Generates test data (CSV, Samba AD users)
6. Configures JIM with Connected Systems and Synchronisation Rules
7. Runs the scenario
8. Tears down all containers

**For detailed integration testing guide, see:** [`docs/INTEGRATION_TESTING.md`](docs/INTEGRATION_TESTING.md)

**Metrics streaming** (optional): Set `JIM_BENCH_API_URL` and `JIM_BENCH_API_KEY` environment variables to stream performance metrics to the JIM-Bench ingestion API during test runs. When set, the runner automatically:
- Captures a host fingerprint at the start of the run
- Streams diagnostic log lines to the API in the background (no post-run processing overhead)
- Submits a final summary with pass/fail, duration, and host profile
- Prints a Grafana dashboard URL for the run

When not set, tests run normally with local-only results. See `test/integration/README.md` for full details.

**CRITICAL: Always use default runner behaviour, no `-SkipReset` or `-SkipBuild` flags.**
These flags are for human developer iteration only. Claude must not use them because:
- `-SkipBuild` can run stale container images that don't reflect the current code, masking real bugs
- `-SkipReset` carries over state from previous runs, producing results that are not reproducible
- Integration tests must always prove the code works from a clean state with freshly built containers

**Parallel lanes (`-Parallel`, #636).** With `-DirectoryType All`, `-Parallel` runs each directory pass in its own runner process and its own copy of the stack. Samba AD keeps the usual names and `localhost:5200`; the OpenLDAP lane's JIM is on `localhost:5300` (containers `jim.web-openldap` and so on) and the 389 Directory Server lane's on `localhost:5400` (`-dirsrv`). When adding harness code, never hardcode a JIM container name, volume, `http://localhost:5200`, a `docker compose -f ...` file list or a fixed path under `test/test-data` or the temp directory: use `Get-IntegrationLane` (`.WorkerContainer`, `.DatabaseContainer`, `.JimUrl`, ...), `Get-JimComposeArgs` / `Get-IntegrationComposeArgs`, `Get-IntegrationTestDataPath` and `Get-IntegrationTempPath` from `utils/IntegrationLane.ps1`, which resolve to the historic values in a serial run. Anything host-wide (image prune, monitor sweeps, `.env` edits) must stay out of lanes; the parent does it once. Full model in `engineering/INTEGRATION_TESTING.md` (search "-Parallel").

**CRITICAL: A single-page run is not a sign-off for synchronisation or worker changes.**
The worker synchronises in pages (`Sync.PageSize`, 500 by default) and clears its change tracker between them, so a template whose users fit in one page (Nano, Micro, Small) never runs the code between pages: tracker clear, cross-page reference fix-up, re-attaching bulk-created rows. The in-memory unit suite cannot see that code's faults either. Micro is fine for iterating, but before calling a change that touches synchronisation, the worker, or a sync-path repository write done, run its scenario at **Medium or above**, and preferably at the template Pre-Release uses for that directory (Medium for Samba AD, Large for OpenLDAP and 389 Directory Server), since that is the gate it will face anyway. The runner prints a `⚠ Single-page run` warning under a passing template-relevant scenario that did not cross a page boundary; treat it as "not verified", not as a pass. (Rule added after Scenario 023, Unique Value Generation, was signed off at Micro and then failed Pre-Release at Medium: page 2's bulk-created Metaverse Objects were left Modified, and the next EF save threw `DbUpdateConcurrencyException`.)

### Keeping scenarios in step with the code

A broken unit or workflow test fails the PR within minutes. A broken scenario does not: no scenario runs on a pull request, only in Pre-Release (`pre-release.yml`, on a `VERSION` change) and in the nightly AD lab (`ad-lab.yml`), so it surfaces on `main` after the merge, often in a scenario nobody on the PR could run. Scenarios read JIM the way an operator does, through the REST API and the PowerShell module, so they depend on things unit tests do not pin: response field names, which list or parent an object appears under, Activity statuses and message wording, and how long work takes to settle.

When a change alters any of those:

1. **Search every scenario for readers of the old behaviour,** not only the scenario you are working in: `grep -rn` over `test/integration` (scenarios, `Setup-Scenario-*.ps1` and `utils/`) for the cmdlet, the camelCase field name, the enum value and a distinctive fragment of any message text. #2677 updated Scenario 017; the same search for `PasswordSynchronisation` would also have found Scenario 024.
2. **Update each reader in the same PR,** including scenarios you cannot run. Where two scenarios read the same thing, move the read into a shared helper in `utils/Test-Helpers.ps1` so the next change updates one place.
3. **Run what you can,** per the sections above.
4. **Account for the AD-lab-only scenarios.** `Get-ScenarioSupportedDirectoryTypes` is the list; today it is 003, 024, 025, 030, 031 and 034. They run only on the self-hosted lab, and `ad-lab.yml` runs only from `main`, so they cannot be run before merge. If you changed one, say so in the PR, and after the merge run it on its own (`./scripts/Start-AdLabRun.ps1 -Scenario 24 -Wait`) and report the result on the PR.
5. **Record it in the PR's Testing section:** what you searched for, which scenarios you changed, which you ran, and which wait for the AD lab.

### Running the FULL runner in the Claude Code cloud sandbox (when Docker is available)

When the sandbox has a working Docker daemon (the SessionStart hook starts one where the environment supports it; `docker info` confirms), the full `Run-IntegrationTests.ps1` path works, including the Docker image builds, with ONE bridge: `dotnet restore` inside the build stages fails with `NU1301 ... UntrustedRoot` because the egress proxy re-terminates TLS and the build containers do not trust its CA.

**Set one environment variable; do not edit the Dockerfiles.** All three build stages already accept an `EXTRA_CA_CERTS_BASE64` build argument for exactly this case (corporate TLS inspection), and `docker-compose.yml` wires it to `JIM_BUILD_EXTRA_CA_BASE64` for `jim.web`, `jim.worker` and `jim.scheduler`. **Do NOT base64 the whole of `/root/.ccr/ca-bundle.crt` into it**: at ~310KB encoded it exceeds the kernel's 128KB per-argument `execve` limit, so every child process in the pipeline dies with "Argument list too long" before Docker is even reached. And `agent-proxy-ca.crt` alone is not enough either: containers cannot reach the local agent proxy on 127.0.0.1, so their traffic is intercepted by the **outer egress gateway**, which signs with a different CA ("Egress Gateway SDS Issuing CA") that only appears inside the big bundle. Capture the gateway's own chain from inside a container and use that (verified 2026-08-18):

```bash
docker run --rm mcr.microsoft.com/dotnet/sdk:10.0-resolute bash -c \
  'echo | openssl s_client -connect api.nuget.org:443 -servername api.nuget.org -showcerts 2>/dev/null' \
  | awk '/BEGIN CERTIFICATE/,/END CERTIFICATE/' | awk 'BEGIN{c=-1} /BEGIN CERTIFICATE/{c++} c>=1' > /tmp/egress-cas.pem
cat /root/.ccr/agent-proxy-ca.crt >> /tmp/egress-cas.pem   # ~9KB base64 total; well under the limit
export JIM_BUILD_EXTRA_CA_BASE64=$(base64 -w0 /tmp/egress-cas.pem)
./test/integration/Run-IntegrationTests.ps1 -Scenario Scenario-014-AttributePriority -DirectoryType OpenLDAP
```

OpenLDAP is the sensible directory type here; Samba AD images may not be cached. Because the bridge is an environment variable, there is nothing in the working tree to revert and nothing that can leak into a commit.

**When Docker Hub answers `429 Too Many Requests` and retries do not clear it, pull through Google's Docker Hub mirror and retag.** The harness needs `bitnamilegacy/openldap:latest`, `diegogslomp/samba-ad-dc:latest` and `389ds/dirsrv:3.1` (the image builds resolve all three even for an OpenLDAP-only run) plus `busybox:1.37.0` for volume seeding; a `429` on any of them fails the run before a test executes. The runner's end-of-run prune keeps `busybox:1.37.0` and `alpine:3.20` (the helper images, #3340) but removes the directory images again, so repeat this before each run:

```bash
for img in bitnamilegacy/openldap:latest diegogslomp/samba-ad-dc:latest 389ds/dirsrv:3.1 library/busybox:1.37.0; do
  docker pull -q "mirror.gcr.io/$img" && docker tag "mirror.gcr.io/$img" "${img#library/}"
done
```

(Verified 2026-09-24: Docker Hub refused every pull for over five minutes while the mirror served all four at once.)

(This section previously prescribed copying the CA bundle into the repo root and hand-editing a `COPY`/`ENV SSL_CERT_FILE` pair into each Dockerfile, with a warning to revert it all before committing. That predates the `EXTRA_CA_CERTS_BASE64` argument and is no longer necessary; the build arg installs the CA properly via `update-ca-certificates` instead of overriding `SSL_CERT_FILE` wholesale.)

Mind host resources: a Small-template Scenario 008 run fits in a 15 GB sandbox; the Scale templates do not.

**The proxy's port changes when a session resumes, and `.env` remembers the old one.** A previous session may have written `JIM_BUILD_HTTPS_PROXY=http://127.0.0.1:<port>` (and `JIM_BUILD_NETWORK=host`) into `.env`, which `docker-compose.yml` passes to every build stage. On resume the agent proxy comes back on a **different** port, so the stored value points at nothing and `dotnet restore` fails inside the build with:

```
error NU1301: Unable to load the service index for source https://api.nuget.org/v3/index.json.
error NU1301: Connection refused (127.0.0.1:42447)
```

Note this is `Connection refused`, **not** the `UntrustedRoot` failure the CA bridge above fixes; reaching for `JIM_BUILD_EXTRA_CA_BASE64` here will not help. Re-point the stored value at the live port before blaming anything else:

```bash
PORT=$(curl -sS "$HTTPS_PROXY/__agentproxy/status" | grep -o '"port": *[0-9]*' | grep -o '[0-9]*')
sed -i -E "s#^JIM_BUILD_HTTPS_PROXY=http://127\.0\.0\.1:[0-9]+#JIM_BUILD_HTTPS_PROXY=http://127.0.0.1:$PORT#" .env
```

`.env` is gitignored, so this never reaches a commit. **Re-run that on every resume, not once per session**: it bit twice within an hour of first being written down, because each resume moves the port again (42447, then 42933, then 44067), and a value corrected earlier in the same session is stale by the next resume. Two further things make the failure hard to recognise:

- **It hides until the build cache goes cold.** The restore layer depends only on the `.csproj`/`packages.lock.json` files, so a cached one is reused and the stale proxy is never contacted; builds keep working for hours. When the disk fills, buildkit's GC evicts that layer, restore runs for real, and the "new" failure looks like something the session just changed.
- **`JIM_BUILD_NETWORK=host` is required and is already set.** The agent proxy binds loopback only, so a build container cannot reach it via the bridge gateway or `host.docker.internal` (both time out); only host networking works, and `docker-compose.yml` already parameterises `network: ${JIM_BUILD_NETWORK:-default}` for this. Do not add a network override to a compose file.

Related, from the same class of "believe the tooling, not the warning": the SessionStart hook prints `WARNING: Docker daemon failed to start` when its wait expires, and the daemon frequently comes up moments later. **Run `docker info` before accepting that warning** (root `CLAUDE.md` says the same); treating a working sandbox as Docker-less costs an entire session.

### Running a scenario in the Claude Code cloud sandbox (native stack; no Docker daemon)

When the sandbox has NO working Docker daemon, `Run-IntegrationTests.ps1` cannot run unmodified: Step 2/3 do `docker compose build` + `up -d` for the `jim.web`/`jim.worker` containers, and building those images fails here (the egress proxy re-terminates TLS, so `dotnet restore` inside a Docker build stage cannot validate certificates, and the SDK/runtime base images are not cached). This is why root `CLAUDE.md` says never `jim-build` in a sandbox. You can still run a **single scenario** against the **native light stack** (`dotnet run`, which restores through the proxy fine). The scenario scripts talk to the JIM Web API over HTTP and drive the worker via run profiles, so they do not care whether web/worker are containers or native, *provided* you bridge these sandbox-specific gaps first (each one bit us; documented so future sessions skip the discovery):

1. **Build natively, then start the light stack:** `dotnet build JIM.sln`, then bring up db/keycloak/openldap containers and the native worker + web. `pwsh ./scripts/Start-SandboxStack.ps1` does most of this, but it does **not** set `JIM_INFRASTRUCTURE_API_KEY`, which scenarios need, so export it in the same environment before starting web+worker so the API accepts the scenario's key. **The key must be at least 32 characters** (e.g. `jim_ak_sandbox_0123456789abcdef01234567`); a shorter value is silently not created (`JIM.Web` logs "JIM_INFRASTRUCTURE_API_KEY is too short" at Warning and every scenario API call then fails with "Authentication failed").
   - **Start the light stack before `openldap-primary`, and never pre-create `jim-network` by hand.** The integration compose (`test/integration/docker/docker-compose.integration-tests.yml`) declares `jim-network` and `jim-connector-files-volume` as external: the main compose creates the network with its own labels when the light stack starts, and a hand-made `docker network create jim-network` is rejected by the main compose ("incorrect label"), requiring the network to be torn down and recreated. The volume is normally created by the full stack, so in a fresh sandbox run `docker volume create jim-connector-files-volume` once before `docker compose -f test/integration/docker/docker-compose.integration-tests.yml up -d openldap-primary`.
2. **Start JIM.Web via `dotnet run --project src/JIM.Web`, not by invoking the built DLL directly.** Running `dotnet .../JIM.Web.dll` leaves `WebRootPath` null and the app crashes at `Program.cs` (`Path.Combine(... WebRootPath ...)`). `dotnet run --project` sets the content root so `wwwroot` resolves. The worker has no web root and can be started either way.
3. **Bridge the connector-files volume to the native worker.** Scenarios seed CSVs into the `jim-connector-files-volume` Docker volume (via a `busybox --user 1654:1654` sidecar) and configure the File connector path as `/connector-files/...`. The native worker reads a host path, so symlink it to the in-sandbox volume data dir: `ln -s /var/lib/docker/volumes/jim-connector-files-volume/_data /connector-files`. Then `chown -R 1654:1654` that data dir so the UID-1654 sidecar can write it (the `jim.worker` container that normally sets this ownership never runs here). Root (the native worker) can still read the 1654-owned files.
4. **Make the directory hostname resolve.** `Get-DirectoryConfig` uses Docker-network hostnames (`openldap-primary`, `samba-ad-*`), and the native worker/web resolve via `/etc/hosts`. The integration compose publishes **no** ports for `openldap-primary` ("internal to Docker network only"), so `127.0.0.1` does NOT work; point the hostname at the container's bridge IP instead, which host processes can reach directly: `LDAP_IP=$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' openldap-primary)` then add `$LDAP_IP openldap-primary` to `/etc/hosts` (re-derive after any container restart; the IP can change). Only `openldap-primary` runs in the sandbox by default, so pass `-DirectoryConfig (Get-DirectoryConfig -DirectoryType OpenLDAP -Instance Primary)` to the scenario. The 389 Directory Server lab works the same way (`--profile dirsrv up -d dirsrv-primary`, `/etc/hosts` entry for `dirsrv-primary`, `-DirectoryConfig (Get-DirectoryConfig -DirectoryType DirectoryServer389 -Instance Primary)`), with one extra step: its Connected Systems connect over LDAPS on 3636, so add the image's lab CA (`docker cp dirsrv-primary:/data/tls/ca/jim-dirsrv-lab-ca.crt`) to JIM's certificate store with `Add-JIMCertificate` first, which is what the runner's `Add-DirsrvCertificateToJimStore` does.
5. **Start from a clean database.** `DROP DATABASE jim; CREATE DATABASE jim OWNER jim;` (terminate connections first), then start the worker: it applies migrations and seeds on first boot. Do this between runs; scenario state (MVOs keyed on the same test attribute values) otherwise contaminates a re-run.
6. **Invoke the scenario directly**, e.g. `Invoke-Scenario-005-MatchingRules.ps1 -Step CaseSensitivity -Template Nano -JIMUrl http://localhost:5200 -ApiKey <key> -DirectoryConfig <openldap>`. This is the sanctioned sandbox exception to "never invoke scenario scripts directly / never `-SkipBuild`" above; those rules assume the Docker path, which is unavailable here. To prove red→green on a fix, revert just the fix files, `dotnet build src/JIM.Worker`, restart the worker, and re-run.

**Corrections to the above, from a full Scenario 014 run on the native stack (2026-08-15).** Every one of these cost a failed run before it was understood:

- **Do not invent an API key; read it from `.env`.** `JIM_INFRASTRUCTURE_API_KEY` is already defined there, and `Start-SandboxStack.ps1` loads `.env` into its own process *after* inheriting the environment, so a key exported before the call is overwritten by the one in the file. Exporting your own value gets you "Authentication failed" on the first scenario call. Pass the `.env` value to the scenario's `-ApiKey`.
- **Reset the directory, not just the database, between runs.** Scenario steps add users (Scenario 014's Grace), delete entries and withdraw attributes; the populate scripts layer over whatever they find. Without a directory reset the first import sees 7 objects where 6 are expected and the run stops on the isolation check. Remove the container *and its volume* (`docker compose -f test/integration/docker/docker-compose.integration-tests.yml --profile openldap rm -sfv openldap-primary` then `docker volume rm -f jim-integration-openldap-primary-data`) and bring it back up; the volume is named `jim-integration-openldap-primary-data`, not the service name.
- **Re-derive the container IP into `/etc/hosts` on every reset**, since recreating the container changes it (step 4 above says this; it bites again on every iteration, so automate it rather than remembering it).
- **A scenario that mutates configuration needs `-Force` on destructive cmdlets.** A `ConfirmImpact = 'High'` cmdlet prompts without it, unless the script sets `$ConfirmPreference = 'None'` (which JIM's cmdlets see, and another module's may not), and with no interactive host the prompt fails with "Exception calling ShouldProcess with 2 argument(s): Object reference not set to an instance of an object". If a setup script stops there, that is what it means.
- **Wrap the whole loop in a script.** Reset database, reset directory, refresh `/etc/hosts`, restart the stack, run the scenario: roughly six minutes per iteration, entirely unattended, and it is what makes iterating on a scenario in the sandbox practical rather than painful.
- **`dotnet run` on JIM.Web can fail with "You must install or update .NET to run this application"** when the SDK's targeting packs are a patch ahead of the installed shared runtime (10.0.11 versus 10.0.10). The Worker rolls forward and starts; the Web app pins both `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` to the targeting pack version and cannot roll backwards. Fix with `curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0 --runtime aspnetcore --install-dir /root/.dotnet`.

See `engineering/SANDBOX_RUNTIME_VERIFICATION.md` for the broader sandbox runtime-verification workflow.

### Running Samba AD in the cloud sandbox (AD-family runtime verification)

Verified working 2026-08-02 (used to runtime-verify #230). The baked snapshot image (`ghcr.io/tetronio/jim-samba-ad:primary`) needs GHCR auth the sandbox does not have; the public base image works with these bridging steps, each of which bit before being documented:

1. **Start with the public image:** `SAMBA_IMAGE_PRIMARY=diegogslomp/samba-ad-dc docker compose -f test/integration/docker/docker-compose.integration-tests.yml up -d samba-ad-primary` (light stack first, `jim-connector-files-volume` created, per the section above). First boot provisions the domain from scratch; expect 10+ minutes of forest/domain updates, and do not trust the healthcheck: it probes SMB, which comes up before LDAP.
2. **Fix the interface binding after ANY restart.** Provisioning writes `interfaces = lo eth0@ifNN` into `smb.conf` with the veth index captured at provision time; after a container restart the index changes and LDAP silently binds loopback only (symptom: `smbclient -L localhost` works, host connections to 389/636 refused). Fix once: `docker exec samba-ad-primary sed -i 's/interfaces = lo eth0@if[0-9]*/interfaces = lo eth0/' /usr/local/samba/etc/smb.conf` then restart the container.
3. **Use the certificate's name, not the service name.** LDAPS certificate validation is always on, and the autogenerated DC certificate carries only `dc1.panoply.local`. Point `/etc/hosts` at the container bridge IP for BOTH names (`<ip> samba-ad-primary dc1.panoply.local dc1`, re-derive the IP after restarts), set the Connected System's Host to `dc1.panoply.local` (override `$cfg.Host` after `Get-DirectoryConfig`), and add the DC's CA to the JIM certificate store: `docker cp samba-ad-primary:/usr/local/samba/private/tls/ca.pem /tmp/ && Add-JIMCertificate -Name "Samba AD test CA" -Path /tmp/ca.pem`.
4. **Extend the schema.** The baked image's build-time extensions (extensionAttribute1-15, sshPublicKey) are missing from a raw base-image provision, and Scenario 001 requires them: `docker cp test/integration/docker/samba-ad-prebuilt/post-provision.sh samba-ad-primary:/tmp/ && docker exec samba-ad-primary bash /tmp/post-provision.sh`, then restart the container (re-applying step 2's sed if needed). It is idempotent.
5. **Scenario limits on the native stack:** `Assert-ConnectorVolumeCsvParity` does `docker exec jim.worker`, which does not exist natively, so scripted scenarios stop after the baseline steps. Baseline Full Import/Full Sync, direct Run Profile invocations (`Start-JIMRunProfile`), and database-level assertions (`docker exec jim.database psql`) all work and are sufficient for targeted runtime verification.

**Common templates by data size:**
- **Nano**: 3 users, 1 group (~10 sec) - Fast dev iteration
- **Micro**: 10 users, 3 groups (~30 sec) - Quick smoke tests
- **Small**: 100 users, 20 groups (~2 min) - Small business scenarios
- **Medium**: 1,000 users, 100 groups (~2 min) - Medium enterprise
- **Large**: 10,000 users, 500 groups (~15 min) - Large enterprise
- **Scale100k50Groups**: 100,000 users, 50 groups - Requires 20+ GB host RAM (OOM-killed on 16 GB machines; a 16 GB Codespace is not sufficient)
- **Scale100k5kGroups**: 100,000 users, ~5,027 groups (realistic long-tail shape) - OpenLDAP only, Scenario 008 only. Hard-fails if combined with `-DirectoryType SambaAD` or any non-Scenario-8 scenario. Recommend a 32+ GB host: measured post-#917-quick-wins (2026-07-04), the run completes on a 29 GB host with minimal other load, but the delta membership import still spikes the worker to ~20 GB transiently (from a ~4 GB between-task floor) until #917's structural bounding of the delta materialisation lands. Pre-fix, the same run OOM-killed the host.
- **Scale200k10kGroups / Scale500k25kGroups / Scale750k40kGroups / Scale1m60kGroups**: long-tail templates extending the Scale100k5kGroups model to 200k/500k/750k/1m users. OpenLDAP only, Scenario 008 only; same hard-fail behaviour as Scale100k5kGroups. RAM requirements scale roughly with user count. The (28+ / 40+ / 48+ / 64+ GB) figures were estimated from the 50-group baseline; the delta membership import spike scales with group count, so treat them as understated floors until #917's structural work lands. The 1m60k tier also needs the OpenLDAP accesslog `olcDbMaxSize` raised proportionally; see the section below.

**Directory service accounts and access control (two-identity model):**

The lab binds JIM's Connected Systems as a delegated service account (`cn=svc-jim,ou=Services,<suffix>`), never the rootDN, under an explicit `olcAccess` set and a ppolicy password policy; the directory administrator (rootDN) is kept for populating data, out-of-band assertions and the healthcheck. The five LDIF files behind this live in `test/integration/docker/openldap/acl/` and are the single source for both the lab and the customer-facing recipe in `docs/connectors/jim-ldap-connector.md`. Samba AD works the same way: JIM binds as `CN=svc-jim,OU=Services,<domain DN>`, a member of `CN=JIM Connectors,OU=Services,<domain DN>` which carries the delegation, while `samba-tool` population, assertions and the healthcheck stay on the domain Administrator; the access control entries live in `test/integration/docker/samba-ad-prebuilt/delegation/jim-ad-delegation.acl` and are likewise published verbatim in the connector documentation. The full explanation for both directories, including which identity does what and why, lives in "Two Bind Identities" in `engineering/INTEGRATION_TESTING.md`; it is not repeated here.

**OpenLDAP MDB map sizes (accesslog and main databases):**

OpenLDAP's MDB databases have a fixed maximum map size (`olcDbMaxSize`). A full **main** database rejects writes with `MDB_MAP_FULL` errors. A full **accesslog** database is far worse: slapo-accesslog **silently stops recording changes** (main-database writes still succeed), so delta imports find zero modifications and sync changes are lost; the only evidence is `MDB_MAP_FULL` lines in slapd's own log.

Both are configured in `test/integration/docker/openldap/scripts/01-add-second-suffix.sh` (fresh builds) and reconciled at every container start by `start-openldap.sh` via offline `slapmodify`, so snapshot images baked with older, smaller values converge automatically. Current settings: **accesslog 128 GB, main databases (Yellowstone/Glitterband) 32 GB each**, sized for the full long-tail template range up to Scale1m60kGroups (measured: one ~210K-object write cycle consumes ~8 GB of accesslog; 200K users + 10K groups consume ~634 MB of main database). MDB maps are sparse: disk is only consumed as data is written, so the large caps cost nothing on small templates or small machines. Keep the two scripts' values in sync when changing them.

**OpenLDAP sorted multi-valued attributes (`sortvals member`):**

The test image enables `olcSortVals: member` (on `olcDatabase={-1}frontend,cn=config`, applied by `01-add-second-suffix.sh` at image build). Without it, slapd duplicate-checks each added member against every existing value with a linear scan, so appending members to a large group costs O(current size) per modify and big-group exports degrade quadratically (measured on Scale500k25kGroups: ~0.02s per 100-member modify on a small entry, rising to ~1.3s at 350K members). `sortvals` stores the values sorted, making the check a binary search. Customer-facing guidance for this lives in `docs/connectors/jim-ldap-connector.md` (Directory Tuning for Large Groups).

Unlike the map sizes above, `sortvals` is deliberately **NOT** reconciled by `start-openldap.sh`: it only affects entries written while active, and applying it to snapshot data stored unsorted breaks value lookups (binary search over unsorted values, causing silent duplicate misdetection and failing value deletes). The init script is part of the OpenLDAP base image hash, which every snapshot records as the base it was baked from, so pre-sortvals snapshots invalidate and rebuild automatically with sorted data. Never "fix" this by adding a reconcile.

**OpenLDAP accesslog `logold` is off, and must stay off:**

The init script (`01-add-second-suffix.sh`) removes `olcAccessLogOld`/`olcAccessLogOldAttr` from every accesslog overlay, including the one Bitnami creates for the primary suffix with `logold (objectClass=*)` by default (#1066). `logold` matches entries, not operations, and logs the old values of every modified attribute, so each membership modify of a large group re-logged its whole member list: 34 GB of accesslog against 4.5 GB of directory data at Scale750k40kGroups, 93 GB at Scale500k25kGroups, and enough sustained writes to exhaust a DRAM-less drive's write cache and time out export modifies. JIM needs none of it: an OpenLDAP deletion is reported by `reqEntryUUID` and `reqDN` only, without an Object Type, and the import types it from the object it holds (`TypeUntypedDeletions` in `SyncImportTaskProcessor`). Verified on the lab's OpenLDAP 2.6.10 that `reqEntryUUID` is recorded on deletes with `logold` off. Do not reintroduce `logold` to "help" delete handling.

**OpenLDAP container memory scales per template:**

`Run-IntegrationTests.ps1` sets `OPENLDAP_PRIMARY_MEMORY` from the template size before compose up (2G default; 3G at Scale100k, 4G at Scale200k, 8G at Scale500k, 10G at Scale750k, 12G at Scale1m). back-mdb has no internal entry cache; it relies wholly on the OS page cache over its memory-mapped databases, so the cap must fit the working set (both suffixes plus the hot accesslog tail) or scale runs thrash. Limits are caps, not reservations: small templates on modest dev machines are unaffected.

**PostgreSQL scales per template too:**

`docker-compose.override.yml` parameterises the database's tuning with `JIM_DB_*` environment variables (shared_buffers, max_wal_size, checkpoint_timeout, wal_compression, work_mem, shm_size and friends), defaulting to the low-footprint dev profile (256MB shared_buffers, 1GB max_wal_size) when unset. `Run-IntegrationTests.ps1` assigns a profile per Scale template before compose up (e.g. Scale500k: 4GB shared_buffers, 16GB max_wal_size, 15min checkpoint_timeout, lz4 wal_compression) and clears the variables for smaller templates. Rationale: on the dev defaults, the Scale500k25kGroups run triggered WAL-pressure checkpoints every ~12 seconds (PostgreSQL logged "checkpoints are occurring too frequently" 1,488 times over the run) and each checkpoint's fsync storm stalled bulk COPY streams for up to 78s; frequent checkpoints also amplify WAL volume itself via full-page writes. Diagnostics: the database writes jsonlog to `/var/log/jim/database/` inside the container, and the override preloads `pg_stat_statements` (run `CREATE EXTENSION IF NOT EXISTS pg_stat_statements;` once to expose the view).

**OpenLDAP write durability: tests run ARTIFICIALLY FAST by default (IMPORTANT):**

The OpenLDAP integration containers default to relaxed MDB durability (`olcDbEnvFlags: nosync` on all three databases), skipping the per-transaction fsync. Measured effect: ~34 adds/sec durable vs ~308 adds/sec relaxed on the same host. Test data is disposable, so this is the right default for iteration speed, especially at the large templates where the initial export writes 200K+ entries.

**This is NOT the customer experience.** Real customer directories fsync their writes; export throughput against them is bounded by the directory's write path (LDAP provisioning at a customer will look like the durable numbers, not the fast ones). Do not draw customer-facing performance conclusions, publish benchmark figures, or size hardware from fast-mode runs.

- To run customer-representative tests: `./test/integration/Run-IntegrationTests.ps1 ... -DurableDirectoryWrites`
- The mode is printed in the run configuration ("Directory Writes:") and recorded in separate performance baselines (durable runs use a `-durable` suffix in `results/performance/`), so fast and durable wall-clocks are never compared against each other.
- Mechanics: the runner sets `OPENLDAP_FAST_WRITES`, compose forwards it as `LDAP_TEST_FAST_WRITES`, and `start-openldap.sh` adds/removes the nosync flags in `cn=config` offline at every container start. Snapshot images are mode-agnostic; switching modes does not invalidate any cached snapshot.
- Samba AD runs are unaffected (always durable).

## CSV cache

The three large, deterministic HR CSVs (`hr-users.csv`, `departments.csv`, `training-records.csv`) are cached by `test/integration/Get-OrGenerate-TestCSV.ps1`. At Scale100k50Groups the cache turns ~100 s of CSV generation into a sub-second tar extraction.

**Callers that use the cache (templated by the caller, potentially large):**
- `Invoke-IntegrationTests.ps1` (main runner, Step 3 populate)
- `Run-IntegrationTests.ps1` (scenario orchestrator)
- `scenarios/Invoke-Scenario-001-HRToIdentityDirectory.ps1` (scenario-internal reset to baseline)
- `scenarios/Invoke-Scenario-007-ClearConnectedSystemObjects.ps1` (scenario-internal seed)

**Callers that deliberately bypass the cache (call `Generate-TestCSV.ps1` directly):**
- `scenarios/Invoke-Scenario-004-DeletionRules.ps1` — hard-coded `Nano` template then overlays scenario-specific HR/Training CSVs from `scenarios/data/`. Caching would save negligible time (3 users) and the overlay would immediately replace the wrapper's output.
- `scenarios/Invoke-Scenario-005-MatchingRules.ps1` — hard-coded `Nano`, same overlay pattern as Scenario 004.
- `scenarios/Invoke-Scenario-006-SchedulerService.ps1` — hard-coded `Micro` (10 users); too small for caching to be worth the wrapper complexity.

When adding a new scenario, ask: does it use `-Template $Template` with a potentially large template, and does it consume the generator's pristine output without further file-level tampering? If both yes, call `Get-OrGenerate-TestCSV.ps1`. Otherwise stick with `Generate-TestCSV.ps1` directly.

**Cache location:** `test/integration/test-data/.cache/csv-<template>-<hash16>.tar` (gitignored).

**Cache key inputs:** whole-file SHA256 over `Generate-TestCSV.ps1` + `utils/Test-Helpers.ps1`, plus the template name and PowerShell major version. Editing either script invalidates every template's cache entry. This is intentional (matches the Samba snapshot precedent in `Build-SambaSnapshots.ps1`).

**Determinism requirement:** the CSVs MUST be byte-identical across runs, otherwise the cache silently serves stale data. The two places this is enforced:
- `Generate-TestCSV.ps1` uses `$script:TrainingEpoch` (a fixed `2026-01-01` UTC date) instead of `Get-Date` for `completionDate`.
- `utils/Test-Helpers.ps1 > New-TestUser` uses a fixed `2030-01-01` UTC epoch instead of `Get-Date` for `AccountExpires`.
Do NOT reintroduce `Get-Date` into these code paths. If you add a new deterministic date field, derive it from a fixed epoch too.

**Not cached:** `cross-domain-users.csv`. It is a header-only export target that the File connector appends to during the test. The wrapper regenerates it fresh on every run (including cache hits) to avoid leaking state between runs.

**Docker seeding runs every time.** The cache archive holds file contents only; the `jim-connector-files-volume` state is not cached. Both cache-hit and cache-miss paths call `Write-FilesToConnectorVolume` (plural) to copy the four CSVs into the volume via a single rootless `docker run --user 1654:1654 busybox` that mounts the volume and the source directory. Files land owned by UID 1654 directly (no `chown` or `jim.worker` exec required), which is both faster and better aligned with the read-only rootfs hardening. Wall-clock is ~1 s for a full Scale100k50Groups-sized payload (~70 MB across four files). The legacy per-file `Write-FileToConnectorVolume` still exists as a thin wrapper for single-file callers.

**Flags:**
- `-IgnoreCache` — force regeneration and overwrite any existing cache entry
- `-NoCache` — generate as normal but neither read nor write the cache
- `-CachePath <dir>` — override the default `<OutputPath>/.cache` location

**Verifying the cache:** `test/integration/Test-CsvCache.ps1` is a standalone acceptance-test script that proves generator determinism, cache round-trip byte-identity, key sensitivity, and invalidation on script edits. Runs in a few seconds against the `Nano` template without needing Docker or `jim.worker`. Run it whenever you touch `Generate-TestCSV.ps1`, `utils/Test-Helpers.ps1 > New-TestUser`, or the cache wrapper.

**GitHub Actions wiring** (for the future pre-release workflow; out of scope for this iteration):

```yaml
- uses: actions/cache@v4
  with:
    path: test/integration/test-data/.cache
    key:  csv-${{ matrix.template }}-${{ hashFiles('test/integration/Generate-TestCSV.ps1','test/integration/utils/Test-Helpers.ps1') }}
    restore-keys: |
      csv-${{ matrix.template }}-
- run: ./test/integration/Get-OrGenerate-TestCSV.ps1 -Template ${{ matrix.template }}
```
