# Development Environment Reference

> Commands, workflows, environment setup, and troubleshooting. See root `CLAUDE.md` for behavioural rules and guardrails.

## Commands

**Build & Test:**
- `dotnet build JIM.sln` - Build entire solution (use for final pre-PR check)
- `dotnet build test/JIM.Worker.Tests/` - Build a specific project and its dependencies (preferred during development)
- `dotnet test JIM.sln` - Run all tests (use for final pre-PR check)
- `dotnet test test/JIM.Worker.Tests/` - Run a specific test project (preferred during development)
- `dotnet test --filter "FullyQualifiedName~TestName"` - Run specific test
- `dotnet clean && dotnet build` - Clean build

**Database:**
- `dotnet ef migrations add [Name] --project src/JIM.PostgresData` - Add migration
- `dotnet ef database update --project src/JIM.PostgresData` - Apply migrations
- `docker compose exec jim.web dotnet ef database update` - Apply migrations in Docker

**Shell Aliases (Recommended):**
- Aliases are automatically configured from `.devcontainer/jim-aliases.sh`
- If aliases don't work, run: `source ~/.zshrc` (or restart terminal)
- `jim` - List all available jim aliases
- `jim-compile` - Build entire solution (dotnet build)
- `jim-test` - Run unit + workflow tests (excludes Explicit)
- `jim-test-db` - Run the database-backed (real-PostgreSQL) test tier against a throwaway container (see `engineering/TESTING_STRATEGY.md`)
- `jim-test-all` - Run ALL tests (incl. Explicit + Pester)
- `jim-db` - Start PostgreSQL (for local debugging)
- `jim-db-stop` - Stop PostgreSQL
- `jim-migrate` - Apply migrations
- `jim-postgres-tune` - Re-tune PostgreSQL for current CPU/RAM

**Docker Stack Management:**
- `jim-stack` - Start Docker stack
- `jim-stack-logs` - View Docker stack logs
- `jim-stack-down` - Stop Docker stack
- `jim-restart` - Restart stack (re-reads .env, no rebuild)

**Docker Builds (rebuild and start services):**
- `jim-build` - Build all services and start the whole stack together. Use this to bring the stack up from zero (first boot, after `jim-stack-down`, or after `jim-reset`) and whenever you want a reliable full rebuild before verifying a change at runtime.
- `jim-build-light` - Start db + Keycloak containers, run JIM.Web natively under `dotnet watch` (`jim-web-watch`), so Razor, C# and CSS edits apply on save. Removes any `jim.web`, `jim.worker` or `jim.scheduler` container first (a leftover one holds port 5200); `jim-stack` or `jim-build` recreates them. If `dotnet watch` crashes (its polling watcher can throw when a `dotnet build` or `dotnet test` elsewhere rewrites `bin/` mid-scan), `jim-web-watch` starts it again; Ctrl+C still stops it.
- `jim-build-web` - Rebuild and restart only jim.web. Incremental: use ONLY when the full stack is already running healthy. Not for starting from zero.
- `jim-build-worker` - Rebuild and restart only jim.worker. Incremental (same caveat as `jim-build-web`).
- `jim-build-scheduler` - Rebuild and restart only jim.scheduler. Incremental (same caveat as `jim-build-web`).

**Every `jim-build*` command builds the same `jim.web` image a release does**, including the Dockerfile's `openapi-gen` stage, which boots the app to generate the OpenAPI document and bakes it in. It takes seconds. Local builds used to skip it through an `OPENAPI_STAGE` build argument when generation took minutes, which meant a successful `jim-build` was no evidence the image could be released: #1238 landed a serialisation cycle that failed generation and no local build showed it. That switch is gone, so a generation failure now fails `jim-build` itself. To reproduce one without Docker, a database or Keycloak, run `jim-openapi-generate` (`scripts/Generate-OpenApiDoc.ps1`; add `-NoBuild` when the solution is already built).

**Reset:**
- `jim-reset` - Full reset (containers, images, volumes). Keeps Scenario 016's database servers (`sqlserver-hris-a`, `oracle-hris-b`, their volumes and images), exactly as the integration runner's own reset does: Oracle's first boot takes tens of minutes and Scenario 016 recreates its schema every run, so a kept one is never stale
- `jim-reset-all` - `jim-reset`, and also removes Scenario 016's database servers. Only when you genuinely need them rebuilt; the next Scenario 016 run pays the full Oracle download and first-boot cost
- Both also remove the OpenLDAP and 389 Directory Server lanes a parallel Pre-Release (`Run-IntegrationTests.ps1 -Parallel`) can leave running after a failure: containers in the `jim-openldap`, `jim-integration-openldap`, `jim-dirsrv` and `jim-integration-dirsrv` Compose projects, their `-openldap`/`-dirsrv` volumes and networks. The Samba AD lane uses the normal names, so the normal reset covers it. The next integration run removes leftover lanes too

**Documentation:**
- `jim-docs` - Preview docs site at http://localhost:8000 (live-reloading)
- `jim-docs-build` - Build static docs site to site/

**Planning:**
- `jim-prd` - Create a new PRD from template (prompts for feature name)

**Docker (Manual Commands):**
- `jim-db` / `jim-db-stop` - Start / stop the standalone database. Not `docker compose -f .devcontainer/db.yml` directly: `db.yml` takes its image from `JIM_DEV_DB_IMAGE`, which the aliases set from the PostgreSQL pin in `docker-compose.yml` (#2075)
- `docker compose logs [service]` - View service logs

**IMPORTANT - Rebuilding Containers After Code Changes:**
First decide whether the full stack is already up. **Starting from zero (no stack running, or after `jim-reset` / `jim-stack-down`): use `jim-build`**, which builds and starts every service together. It is the reliable way to get a healthy stack for runtime verification.

Only once the full stack is already running healthy, and you then change JIM.Web, JIM.Worker, or JIM.Scheduler, rebuild just the affected container(s) with the incremental commands:
- `jim-build-web` - Rebuild and restart jim.web service
- `jim-build-worker` - Rebuild and restart jim.worker service
- `jim-build-scheduler` - Rebuild and restart jim.scheduler service

These targeted commands assume the rest of the stack is already up; they are not a way to start from zero. If a targeted rebuild leaves its service unhealthy or not serving, do not keep restarting that one container: run `jim-build` to rebuild and start the whole stack together.

Blazor pages, API controllers, and other compiled code require container rebuilds. Simply refreshing the browser will not show changes.

**PostgreSQL Auto-Tuning:**
PostgreSQL is automatically tuned during devcontainer setup (`.devcontainer/postgres-tune.sh`). The script:
- Auto-detects CPU cores and available RAM
- Calculates optimal pgtune settings for OLTP workloads
- Generates two gitignored overlay files: `docker-compose.local.yml` and `db.local.yml`
- The `jim-*` aliases automatically include these overlays when present (later files win)

If you later increase devcontainer resources (e.g., scale from 4c/8GB to 8c/32GB), re-tune and restart:
- `jim-postgres-tune` then `jim-db-stop && jim-db` (local dev)
- `jim-postgres-tune` then `jim-restart` (Docker stack)

## Dependency Update Policy

All dependency updates from Dependabot require human review before merging - there is no auto-merge. This applies to all ecosystems: NuGet packages, Docker base images, and GitHub Actions. A maintainer must review each PR, verify the changes are appropriate, and merge manually.

**NuGet Packages:**
- Pin dependency versions in `.csproj` files (avoid floating versions)
- Dependabot proposes weekly PRs for patch and minor updates
- Review each update for compatibility, changelog notes, and known issues before merging
- Run `dotnet list package --vulnerable` to check for known vulnerabilities

**Docker Base Images:**
- Production Dockerfiles pin base image digests (`@sha256:...`) and functional apt package versions for reproducible builds
- **NEVER** remove the `@sha256:` digest from `FROM` lines
- **NEVER** remove version pins from functional apt packages (libldap, cifs-utils)
- Diagnostic utilities (curl, iputils-ping) are intentionally unpinned
- If updating a base image digest, check and update pinned apt versions to match (see `docs/DEVELOPER_GUIDE.md` "Dependency Pinning" section)

**GitHub Actions:**
- Pin action versions by major version tag (e.g., `@v4`) in workflow files
- Dependabot proposes weekly PRs for patch and minor updates
- Review each update before merging

## Development Workflows

**Choose one of two workflows:**

**Workflow 1 - Local Debugging (Recommended):**
1. Run `jim-build-light` (removes any JIM app containers, starts db + Keycloak, waits for readiness, launches JIM.Web natively)
2. Edits apply on save through hot reload (`dotnet watch`). It uses file-change events where the workspace mount delivers them, and polls where it does not (a Windows host with the repo on a Windows drive, mounted over 9p; allow a couple of seconds per edit there). It says which at startup. An edit it cannot apply restarts JIM.Web by itself; Ctrl+R in its terminal forces one. To debug with breakpoints instead, run plain `jim-web` and attach.
3. Services: Web + API (http://localhost:5200), API reference at `/api/reference`

**Workflow 2 - Full Docker Stack:**
1. Start all services: `jim-stack`
2. Access containerized services
3. Services: Web + API (http://localhost:5200), API reference at `/api/reference`

**Use Workflow 1** for active development and debugging.
**Use Workflow 2** for integration testing or production-like environment.

## Environment Setup

**Required:**
- .NET 10.0 SDK
- PostgreSQL 18 (via Docker)
- Docker & Docker Compose

**Configuration:**
- Copy `.env.example` to `.env`
- Set database credentials
- Configure SSO/OIDC settings (required)

**Optional Environment Variables:**
- `JIM_ENCRYPTION_KEY_PATH` - Custom path for encryption key storage (default: `/data/keys` for Docker, or app data directory)
- `JIM_BENCH_API_URL` - JIM-Bench ingestion API base URL (e.g. `https://bench-api.junctional.io`) for integration test metrics streaming (see `test/integration/README.md`)
- `JIM_BENCH_API_KEY` - API key for JIM-Bench ingestion authentication

**GitHub Codespaces:**
- PostgreSQL memory settings automatically optimized
- Use `jim-db` or `jim-stack` aliases (already configured)

## Host SSH config inside the container

Your host `~/.ssh` directory is bind-mounted **read-only** at `/host-ssh` and `setup.sh` mirrors it into the container's writable `~/.ssh` on every create (with `vscode` ownership and the permissions ssh expects). Whatever `Host` aliases, keys, and `known_hosts` you have configured on the host will work inside the devcontainer — useful for SSH-based diagnostic access to anything you've already set up.

The mount is read-only, so the container can never modify your host keys. Nothing project-specific is encoded here; the public repo doesn't know which hosts you've aliased.

If your host doesn't have `~/.ssh` yet, create it before opening the devcontainer:

```bash
mkdir -p ~/.ssh && chmod 700 ~/.ssh
```

## Persistent State Across Rebuilds

`/home/vscode/.claude` is mounted from a Docker named volume `jim-claude-state` so Claude Code's project memory, user-level settings, credentials and session backups survive `Rebuild Container`. Without the volume, that directory sits in the container's writable layer and is wiped on every rebuild.

**Why JIM-scoped (not a generic shared name):** A host-wide volume shared across every devcontainer-based project means signing in to Claude Code in any project authenticates all of them as the same Anthropic account. That's a footgun if you want different accounts per project (e.g. personal vs work). The JIM-scoped name keeps user-level state (auth, global settings) isolated to this project. Per-project memories are already isolated by Claude's path slugs under `.claude/projects/<workspace-slug>/`; the volume scope is purely about user-level state.

**Permissions:** Fresh named volumes mount as `root:root` 0755, so the `vscode` user can't write into `/home/vscode/.claude` until ownership is fixed. `postStartCommand` in `devcontainer.json` runs `sudo chown -R vscode:vscode /home/vscode/.claude` on every container start; this is idempotent. Without that chown, Claude Code's OAuth flow completes against the server but the local credential write fails with `EACCES` and the extension stays in "No authentication found".

**Cross-platform:** Works identically on Docker Desktop (macOS / Windows) and native Linux Docker. Lives inside Docker Desktop's VM or under `/var/lib/docker/volumes/` respectively. Lost only on explicit `docker volume rm jim-claude-state` or a Docker factory reset.

**Codespaces caveat:** Codespaces honours the named-volume mount, but each Codespace is its own VM and the volume is scoped to that one VM. State survives container rebuilds within the same Codespace (the common case) but does not survive Codespace deletion.

**To start fresh:** `docker volume rm jim-claude-state` (Docker Desktop / Linux Docker) before the next rebuild. Codespaces users delete the Codespace. If you have a stale `claude-state` volume from an earlier version of this devcontainer, remove it with `docker volume rm claude-state` to free disk space.

## Profiling a Running Service Container

The JIM service containers run with read-only root filesystems, so profiling tools cannot be copied in with `docker cp`. To capture managed thread stacks from a live process (e.g. `jim.worker` pinned at high CPU), run the tool from the devcontainer instead; the container's `/tmp` (a tmpfs holding the .NET diagnostics socket) is reachable through `/proc`:

```bash
# One-off: install the tool in the devcontainer
dotnet tool install --tool-path /tmp/dttools dotnet-stack

WPID=$(docker inspect -f '{{.State.Pid}}' jim.worker)
sudo env TMPDIR=/proc/$WPID/root/tmp PATH=$PATH DOTNET_ROOT=/usr/share/dotnet \
  /tmp/dttools/dotnet-stack report -p 1
```

- `-p 1` is the container-internal PID (the app is PID 1 inside the container); the tool locates the diagnostics socket via `TMPDIR`.
- Threads doing real work show a `CPU_TIME` marker with the hot managed frame at the top; idle threads show wait frames. This pinpoints app-side hot loops (e.g. EF Core `DetectChanges`) that logs and spans cannot see.
- The same trick works for `dotnet-trace`, `dotnet-counters` and `dotnet-dump`.
- Pair with a `pg_stat_activity` sampling loop against `jim.database` to split app-side CPU from database time. Note `pg_stat_statements` is not loaded in freshly built stacks, and enabling it requires a database restart; never restart the database mid-run to get it.

## Troubleshooting

**Build fails:**
- Check .NET 10.0 SDK installed: `dotnet --version`
- Restore packages: `dotnet restore JIM.sln`

**Tests fail:**
- Verify test method signature: `public async Task TestNameAsync()`
- Check `Assert.ThrowsAsync` is awaited: `await Assert.ThrowsAsync<Exception>(...)`

**Database connection:**
- Verify PostgreSQL running: `docker compose ps`
- Check `.env` connection string
- Apply migrations if needed
- The stack's database serves TLS only and JIM's services verify it (`JIM_DB_SSL_MODE=VerifyFull` in `docker-compose.override.yml`), exactly as an installation does. The certificate lives in the gitignored `database-tls/` and is made by `scripts/Initialize-DevDatabaseTls.ps1` (from `setup.sh`'s own functions), which `jim-stack`, the `jim-build*` helpers and the integration runner run first. A plain `docker compose up` does not, so start the stack through them.
- Services stop at start with "JIM_DB_SSL_ROOT_CERT ... does not exist": the certificate was never made. Run `pwsh scripts/Initialize-DevDatabaseTls.ps1`. If it says `database-tls` cannot be written, Docker created the folder as root (the stack was started before the certificate existed): `sudo rm -rf database-tls` and run it again.
- Services refuse the database's certificate after `database-tls/` was recreated: the running database still serves the old one. `docker restart jim.database`.
- To connect from the devcontainer, use TLS (`psql "host=localhost sslmode=require ..."`; psql's default `prefer` also works). The bundled database refuses plain connections over the network; `docker exec jim.database psql -U jim` uses the socket and needs none.

**Image pull / build fails with `error getting credentials - err: exit status 255`:**
- Symptom: `jim-build`, `jim-stack`, or integration tests fail at the BuildKit image-resolve step, even for public images like `docker/dockerfile:1`.
- Cause: the VS Code Dev Containers credential-forwarding shim (`credsStore: dev-containers-<uuid>` in `~/.docker/config.json`) proxies credential lookups to the host VS Code over a `/tmp` IPC. When that peer is momentarily unreachable (reconnect, extension reload, or a build firing before VS Code re-establishes it) the shim exits 255 and BuildKit aborts resolving even public images. The shim is unreliable even when its helper binary is present, so the heal strips it on sight rather than only when the binary is missing.
- Prevented at source: `dev.containers.dockerCredentialHelper: false` in `devcontainer.json` tells VS Code not to inject the credsStore at all. This setting is read host-side, so it is not guaranteed to apply on every client (plain `devcontainer` CLI, Codespaces, older extension versions); the heal below is the safety net.
- Auto-heal: `.devcontainer/heal-docker-creds.sh` strips any `dev-containers-*` credsStore unconditionally (`docker login` credentials under `auths` are preserved). It runs at container create (`setup.sh`), on every start (`postStartCommand`), and at command time before every build/stack/test via the `jim-*` aliases, which all delegate to that one script. The command-time run is what catches mid-session re-poisoning, since VS Code re-injects the credsStore on reconnect after `postStartCommand` has already run.
- Manual fix if you ever hit it: `bash .devcontainer/heal-docker-creds.sh` then retry.

**Sync Activities Failing with UnhandledError:**
- UnhandledError items in Activities indicate code/logic bugs, not data problems
- Check worker logs for the full exception stack trace using: `docker compose logs jim.worker --tail=1000 | grep -A 5 "Unhandled.*sync error"`
- Common causes:
  - Query returning unexpected number of results (e.g., `SingleOrDefaultAsync` with duplicates)
  - Missing or null data where code expected values
  - Type casting errors or invalid data states
- DO NOT silently ignore UnhandledErrors - they indicate data integrity risk

**Sync Statistics Not What Expected:**
- Check log for summary statistics at end of import/sync/export (look for "SUMMARY - Total objects")
- Verify Run Profile is selecting correct partition/container
- Verify Synchronisation Rules are correctly scoped to object types
- Check for DuplicateObject errors - indicates deduplication is working
