#!/bin/bash
# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.
# JIM Development Aliases
# This file is sourced automatically by .zshrc

# Unset GITHUB_TOKEN to allow gh CLI to use its own authentication with project scopes
unset GITHUB_TOKEN

# Help - list all jim aliases
# A quoted heredoc, not a quoted alias: an apostrophe in the text ended the alias's quotes early, so sourcing this
# file a second time ran jim-reset-all and wiped the stack.
unalias jim 2>/dev/null || true
jim() {
  cat <<'JIM_HELP'
JIM Development Aliases:

.NET Local Development:
  jim-compile        - dotnet build JIM.sln
  jim-test           - Run unit + workflow tests (excludes Explicit)
  jim-test-db        - Run database-backed (real-PostgreSQL) tests in a throwaway container
  jim-test-all       - Run ALL tests (incl. Explicit + Pester)
  jim-test-ps        - Run PowerShell Pester tests
  jim-clean          - dotnet clean && build
  jim-msbuild-purge  - Kill cached MSBuild worker nodes (reclaims RAM)
  jim-web            - Run JIM.Web locally (sources .env)
  jim-web-watch      - Run JIM.Web locally with hot reload (dotnet watch)
  jim-worker         - Run JIM.Worker locally (sources .env)
  jim-scheduler      - Run JIM.Scheduler locally (sources .env)

Database Management:
  jim-migrate        - dotnet ef database update
  jim-migration      - dotnet ef migrations add
  jim-db             - Start PostgreSQL
  jim-db-stop        - Stop PostgreSQL
  jim-db-logs        - View database logs
  jim-postgres-tune  - Auto-tune PostgreSQL for current devcontainer specs

Identity Provider (Keycloak):
  jim-keycloak       - Start Keycloak IdP (for local F5 debugging)
  jim-keycloak-stop  - Stop Keycloak IdP
  jim-keycloak-logs  - View Keycloak logs

Docker Stack Management (auto-kills local JIM processes):
  jim-stack          - Start Docker stack
  jim-stack-logs     - View Docker stack logs
  jim-stack-down     - Stop Docker stack
  jim-restart        - Recreate stack (re-reads .env, no rebuild)

Docker Builds (auto-kills local JIM processes, rebuild + start):
  jim-build          - Rebuild all services + start
  jim-build-light    - Start db + Keycloak, run JIM.Web natively with hot reload
  jim-build-web      - Rebuild jim.web + start
  jim-build-worker   - Rebuild jim.worker + start
  jim-build-scheduler - Rebuild jim.scheduler + start
  Note: dev builds skip the OpenAPI doc generation Docker stage for speed.
        Run jim-openapi-generate to refresh src/JIM.Web/wwwroot/api/openapi/v1.json
        when API surface changes.

Reset:
  jim-reset          - Full reset (containers, images, volumes); keeps Scenario 016's database servers
  jim-reset-all      - jim-reset, and also removes Scenario 016's database servers (slow to recreate)
  jim-wipe           - Wipe JIM data (reset CSOs/MVOs/config, keep schema)
  jim-cleanup        - Free disk space (prune orphaned volumes and unused images)

Documentation:
  jim-docs           - Preview docs site at http://localhost:8000
  jim-docs-build     - Build static docs site to site/

OpenAPI:
  jim-openapi-generate - Generate static OpenAPI document (no DB/IdP required)

Planning:
  jim-prd            - Create a new PRD from template

Developer Setup:
  jim-unlock-signing  - Start in-container ssh-agent + load key (Zed: run once per container start)
  jim-setup-signing   - (Re)configure git commit signing for this environment
  jim-signing-status  - Show current commit signing state and readiness

Tooling:
  bat                - Syntax-highlighting cat (Ubuntu ships it as batcat)

Help:
  jim                - Show this help message
JIM_HELP
}

# Developer setup
# Resolve the signing script path dynamically so the aliases work from any
# shell invocation location. Prefer the mounted workspace path; fall back to
# the home directory copy if someone has installed the aliases outside a
# devcontainer.
_jim_signing_script() {
  if [ -x "/workspaces/JIM/.devcontainer/configure-signing.sh" ]; then
    echo "/workspaces/JIM/.devcontainer/configure-signing.sh"
  elif [ -x "$HOME/.devcontainer/configure-signing.sh" ]; then
    echo "$HOME/.devcontainer/configure-signing.sh"
  else
    return 1
  fi
}
jim-setup-signing() {
  local script
  if ! script=$(_jim_signing_script); then
    echo "configure-signing.sh not found in expected locations" >&2
    return 1
  fi
  "$script"
}
jim-signing-status() {
  local script
  if ! script=$(_jim_signing_script); then
    echo "configure-signing.sh not found in expected locations" >&2
    return 1
  fi
  "$script" --status
}

# In-container ssh-agent for commit signing under launchers that do NOT forward
# the host SSH agent (Zed; see zed-industries/zed#47121). On those launchers the
# /ssh-agent bind from devcontainer.json is a dead placeholder (it only carries a
# real agent on macOS Docker Desktop), so we run an ssh-agent *inside* the
# container at a fixed socket and load the key once per container start with
# `jim-unlock-signing`. Every shell that sources this file then reuses that one
# agent. On VS Code (host agent forwarded) and Codespaces (gh-gpgsign), this is
# unnecessary; the auto-adopt below simply no-ops because the fixed socket is
# absent, leaving the forwarded SSH_AUTH_SOCK untouched.
JIM_SIGNING_AGENT_SOCK="$HOME/.ssh/agent.sock"

# Auto-adopt a previously-unlocked in-container agent so new shells inherit it
# (overriding the dead /ssh-agent placeholder from containerEnv). This ONLY
# adopts an already-running agent that has a key loaded; it never starts one, so
# sourcing stays cheap and no stray agents are spawned.
if [ -S "$JIM_SIGNING_AGENT_SOCK" ] && SSH_AUTH_SOCK="$JIM_SIGNING_AGENT_SOCK" ssh-add -l >/dev/null 2>&1; then
  export SSH_AUTH_SOCK="$JIM_SIGNING_AGENT_SOCK"
fi

jim-unlock-signing() {
  # (Re)start a persistent agent only if the fixed socket has no reachable agent.
  # ssh-add -l exit codes: 0 = reachable with keys, 1 = reachable but empty,
  # 2 = cannot connect. Only restart on "cannot connect" (or a missing socket);
  # a reachable-but-empty agent is reused and just gets the key added below.
  SSH_AUTH_SOCK="$JIM_SIGNING_AGENT_SOCK" ssh-add -l >/dev/null 2>&1
  local rc=$?
  if [ "$rc" -eq 2 ] || [ ! -S "$JIM_SIGNING_AGENT_SOCK" ]; then
    rm -f "$JIM_SIGNING_AGENT_SOCK"
    eval "$(ssh-agent -a "$JIM_SIGNING_AGENT_SOCK")" >/dev/null
  fi
  export SSH_AUTH_SOCK="$JIM_SIGNING_AGENT_SOCK"

  # Load a signing key if the agent doesn't already hold one. Prompts for the
  # passphrase once per container start; subsequent commits reuse the agent.
  # Key discovery is name-agnostic so it works for any developer's key, not a
  # hardcoded filename:
  #   1. `ssh-add` with no arguments loads OpenSSH's standard default identities.
  #   2. If none of those exist (a non-default key name), fall back to the first
  #      private key file found in ~/.ssh (-type f skips the agent socket).
  if ! ssh-add -l >/dev/null 2>&1; then
    ssh-add 2>/dev/null
    if ! ssh-add -l >/dev/null 2>&1; then
      local key
      key=$(find "$HOME/.ssh" -maxdepth 1 -type f ! -name '*.pub' -exec grep -lE 'BEGIN [A-Z ]*PRIVATE KEY' {} + 2>/dev/null | head -1)
      if [ -z "$key" ] || ! ssh-add "$key"; then
        echo "jim-unlock-signing: no loadable SSH private key found in ~/.ssh" >&2
        return 1
      fi
    fi
  fi

  # Point git at the now-available agent (idempotent; configures global signing).
  jim-setup-signing
}

# .NET local development
alias jim-compile='dotnet build JIM.sln'
alias jim-test='dotnet test JIM.sln'
# Run the database-backed (real-PostgreSQL) test tier against a throwaway database.
# These fixtures are gated by JIM_TEST_RESET_DB and self-skip in a normal `jim-test`
# run. This spins up a disposable PostgreSQL container, points the tier at it, runs
# `Category=RequiresPostgres`, then tears the container down. It uses a dedicated
# `jim-test-db` container on port 5433 so it never collides with your dev database.
# The container is started by test/scripts/Start-PostgresTestServer.ps1, the same script
# CI's database-tests job runs, so both test against the image docker-compose.yml pins.
# See engineering/TESTING_STRATEGY.md.
jim-test-db() {
  local server='test/scripts/Start-PostgresTestServer.ps1'
  local started
  started="$(pwsh -NoProfile -File "$server" -HostPort 5433)" || {
    echo "$started"
    echo "Failed to start the throwaway PostgreSQL"
    pwsh -NoProfile -File "$server" -Stop >/dev/null 2>&1
    return 1
  }
  echo "$started" | grep -v '^export '

  # A subshell, so the throwaway database's settings do not linger in your shell.
  (
    eval "$(echo "$started" | grep '^export ')"
    dotnet test JIM.sln --filter "Category=RequiresPostgres" --verbosity normal
  )
  local rc=$?

  pwsh -NoProfile -File "$server" -Stop
  return $rc
}
# Kill cached MSBuild worker nodes that stack up across build/test iterations.
# `dotnet` spawns these with `/nodemode:1 /nodeReuse:true` and they hang around holding
# 150-220 MB each; `dotnet build-server shutdown` doesn't touch them. Safe to run at any
# time — does not affect running JIM.Web/Worker/Scheduler processes or the language server.
alias jim-msbuild-purge='count=$(pgrep -f "[M]SBuild.dll.*nodemode:1.*nodeReuse:true" 2>/dev/null | wc -l); if [ "$count" -gt 0 ]; then pkill -f "[M]SBuild.dll.*nodemode:1.*nodeReuse:true"; echo "Purged $count MSBuild worker node(s)."; else echo "No cached MSBuild worker nodes to purge."; fi'
jim-test-all() {
  local dotnet_log pester_log dotnet_rc pester_rc dotnet_summary pester_summary
  dotnet_log=$(mktemp)
  pester_log=$(mktemp)

  echo "=== Running .NET tests (including Explicit) ==="
  dotnet test JIM.sln --settings test/run-all.runsettings 2>&1 | tee "$dotnet_log"
  dotnet_rc=$?

  echo ""
  echo "=== Running Pester tests ==="
  pwsh -NoProfile -Command "Import-Module Pester; \$config = New-PesterConfiguration; \$config.Run.Path = './src/JIM.PowerShell/Tests'; \$config.Output.Verbosity = 'Detailed'; Invoke-Pester -Configuration \$config" 2>&1 | tee "$pester_log"
  pester_rc=$?

  dotnet_summary=$(grep -E "^(Passed!|Failed!)" "$dotnet_log")
  pester_summary=$(sed 's/\x1b\[[0-9;]*m//g' "$pester_log" | grep -E "^Tests completed|^Tests Passed")
  rm -f "$dotnet_log" "$pester_log"

  echo ""
  echo "========================================"
  echo "         TEST RESULTS SUMMARY"
  echo "========================================"
  echo ""
  echo ".NET Tests (dotnet test):"
  if [ -n "$dotnet_summary" ]; then
    echo "$dotnet_summary" | sed 's/^/  /'
  else
    echo "  No summary available (exit code: $dotnet_rc)"
  fi
  echo ""
  echo "Pester Tests:"
  if [ -n "$pester_summary" ]; then
    echo "$pester_summary" | sed 's/^/  /'
  else
    echo "  No summary available (exit code: $pester_rc)"
  fi
  echo ""
  if [ "$dotnet_rc" -eq 0 ] && [ "$pester_rc" -eq 0 ]; then
    echo "Overall: ALL TESTS PASSED"
  else
    echo "Overall: SOME TESTS FAILED"
    [ "$dotnet_rc" -ne 0 ] && echo "  - .NET tests failed (exit code: $dotnet_rc)"
    [ "$pester_rc" -ne 0 ] && echo "  - Pester tests failed (exit code: $pester_rc)"
  fi
  echo "========================================"

  [ "$dotnet_rc" -ne 0 ] || [ "$pester_rc" -ne 0 ] && return 1
  return 0
}
alias jim-test-ps='pwsh -NoProfile -Command "Import-Module Pester; \$config = New-PesterConfiguration; \$config.Run.Path = \"./src/JIM.PowerShell/Tests\"; \$config.Output.Verbosity = \"Detailed\"; Invoke-Pester -Configuration \$config"'
alias jim-clean='dotnet clean JIM.sln && dotnet build JIM.sln'

# Kill a specific locally-running JIM .NET project before restarting it
# PIDs of JIM .NET processes running natively in this devcontainer, matching the given pgrep pattern.
#
# The devcontainer's inner Docker engine shares its process view with this shell, so a plain pgrep for
# "dotnet.*JIM.Web" also matches the dotnet process inside the jim.web container. Killing that does not
# free port 5200 (Docker's port mapping holds it) and the container's `restart: always` policy brings it
# straight back, so it only produced a misleading "Stopping ..." line. Anything whose parent is a
# containerd shim is a container's process and is left to the container helpers below.
_jim_native_pids() {
  local pid parent
  for pid in $(pgrep -f "$1" 2>/dev/null); do
    parent=$(ps -o ppid= -p "$pid" 2>/dev/null | tr -d ' ')
    [ -n "$parent" ] || continue
    case "$(ps -o comm= -p "$parent" 2>/dev/null)" in
      containerd-shim*) ;;
      *) echo "$pid" ;;
    esac
  done
}

# Stop and remove the named JIM application containers (e.g. jim.web) if they exist, so a native run can
# bind their ports. Removed rather than stopped: with `restart: always` a stopped container comes back when
# the Docker daemon restarts. jim-stack and jim-build recreate them.
_jim_stop_app_containers() {
  local running=()
  local service
  for service in "$@"; do
    [ -n "$(docker ps -aq --filter "name=^${service}\$" 2>/dev/null)" ] && running+=("$service")
  done
  [ ${#running[@]} -gt 0 ] || return 0
  echo "Removing Docker container(s) so they run natively instead: ${running[*]}..."
  docker compose $(_jim_compose) rm -s -f "${running[@]}" >/dev/null
}

_jim_kill_project() {
  local project="$1"
  local pids
  pids=$(_jim_native_pids "dotnet.*JIM\.${project}")
  if [ -n "$pids" ]; then
    echo "Stopping existing JIM.${project} (PIDs: $(echo $pids | tr '\n' ' '))..."
    _jim_stop_pids $(echo $pids)
  fi
  [ "$project" = Web ] && _jim_free_ports 5200 5210
  return 0
}

# Stop the given PIDs and wait for them to exit, escalating to SIGKILL after 10 seconds. A plain `kill` is not
# enough: dotnet watch run with --non-interactive (as jim-web-watch does) can outlive SIGTERM, keep holding its
# ports, and make the next run fail with "address already in use".
_jim_stop_pids() {
  local pid alive i
  kill "$@" 2>/dev/null || true
  for i in $(seq 1 20); do
    alive=""
    for pid in "$@"; do kill -0 "$pid" 2>/dev/null && alive="$alive $pid"; done
    [ -z "$alive" ] && return 0
    sleep 0.5
  done
  echo "Process(es)$alive did not exit on SIGTERM; forcing them to stop."
  kill -9 $(echo $alive) 2>/dev/null || true
  sleep 1
}

# Stop any native (non-container) dotnet process still listening on the given ports, e.g. a dotnet watch orphaned by
# a closed terminal or another session, which the name-based search can miss.
_jim_free_ports() {
  local port pid
  for port in "$@"; do
    for pid in $(ss -ltnpH "sport = :$port" 2>/dev/null | grep -o 'pid=[0-9]*' | cut -d= -f2 | sort -u); do
      [ "$(ps -o comm= -p "$pid" 2>/dev/null)" = dotnet ] || continue
      echo "Port $port is still held by dotnet (PID $pid); stopping it..."
      _jim_stop_pids "$pid"
    done
  done
}

# Local run aliases - source .env and override DB hostname for local access. Each removes its own Docker
# container first: a jim.web container left over from a Docker session holds port 5200, and the native
# JIM.Web would otherwise fail with "address already in use".
jim-web()       { _jim_stop_app_containers jim.web       && _jim_kill_project Web       && (set -a && source .env && export JIM_DB_HOSTNAME=localhost && dotnet run --project src/JIM.Web); }
jim-worker()    { _jim_stop_app_containers jim.worker    && _jim_kill_project Worker    && (set -a && source .env && export JIM_DB_HOSTNAME=localhost && dotnet run --project src/JIM.Worker); }
jim-scheduler() { _jim_stop_app_containers jim.scheduler && _jim_kill_project Scheduler && (set -a && source .env && export JIM_DB_HOSTNAME=localhost && dotnet run --project src/JIM.Scheduler); }

# Whether file-change events reach this process for files under the workspace. dotnet watch's default watcher
# relies on them; without them it never sees an edit and has to poll instead. Whether they arrive depends on what
# the host mounts at /workspaces/JIM, not on the container: a Windows host with the repo on a Windows drive mounts
# it over 9p, which raises no inotify events even for writes made inside the container, while a repo cloned inside
# WSL, macOS Docker Desktop (virtiofs), a Linux host and Codespaces all deliver them. Probed rather than guessed from
# the filesystem type: create a file in a watched scratch directory and see whether an event arrives. Returns 0 when
# events arrive. Any failure to probe (no python3, an unwritable workspace) reports "no", so the caller falls back
# to polling, which works everywhere.
_jim_file_events_work() {
  command -v python3 >/dev/null 2>&1 || return 1
  local probe_dir
  probe_dir=$(mktemp -d "${PWD}/.jim-inotify-probe-XXXXXX" 2>/dev/null) || return 1
  python3 - "$probe_dir" <<'PY'
import ctypes, os, select, sys
d = sys.argv[1]
libc = ctypes.CDLL("libc.so.6", use_errno=True)
fd = libc.inotify_init1(os.O_NONBLOCK)
if fd < 0 or libc.inotify_add_watch(fd, d.encode(), 0x100 | 0x2) < 0:  # IN_CREATE | IN_MODIFY
    sys.exit(1)
with open(os.path.join(d, "probe"), "w") as f:
    f.write("x")
ready, _, _ = select.select([fd], [], [], 1.0)
sys.exit(0 if ready else 1)
PY
  local result=$?
  rm -rf "$probe_dir"
  return $result
}

# JIM.Web under dotnet watch: Razor markup, C# method bodies and CSS apply to the running app on save, keeping the
# page where it is; an edit hot reload cannot apply restarts the app on its own (--non-interactive, and
# DOTNET_WATCH_RESTART_ON_RUDE_EDIT). Ctrl+R in the terminal forces a full restart when hot-reloaded state looks
# stale. jim-web stays the plain `dotnet run`, for attaching a debugger.
#
# Polling (DOTNET_USE_POLLING_FILE_WATCHER) is switched on only where _jim_file_events_work says the workspace
# delivers no change events. It works everywhere but costs a pass over the ~1,600 watched files per check (about
# 2 s on a 9p mount), which is the delay between saving and the change applying, and constant background reads.
# DOTNET_WATCH_SUPPRESS_LAUNCH_BROWSER stops it trying to open a browser inside the container (launchSettings.json
# sets launchBrowser for Visual Studio).
#
# DOTNET_WATCH_AUTO_RELOAD_WS_PORT pins the WebSocket that dotnet watch uses to push CSS changes to the browser and
# to reload it after a restart. Left alone it picks a random port each run, which the browser on the host reaches
# only if VS Code happens to auto-forward it; 5210 is forwarded explicitly in devcontainer.json. Razor and C# edits
# do not depend on it: they reach the page over Blazor's own connection on 5200. (Undocumented, but read by the
# .NET 10 SDK's dotnet watch alongside the documented DOTNET_WATCH_AUTO_RELOAD_WS_HOSTNAME.)
jim-web-watch() {
  local polling=0
  if _jim_file_events_work; then
    echo "File change events arrive on this workspace; dotnet watch will use them."
  else
    polling=1
    echo "File change events do not arrive on this workspace (a host drive mounted over 9p, typically); dotnet watch will poll, so allow a couple of seconds per edit."
  fi
  _jim_stop_app_containers jim.web && _jim_kill_project Web && (set -a && source .env \
    && export JIM_DB_HOSTNAME=localhost \
              DOTNET_WATCH_SUPPRESS_LAUNCH_BROWSER=1 \
              DOTNET_WATCH_RESTART_ON_RUDE_EDIT=1 \
              DOTNET_WATCH_AUTO_RELOAD_WS_PORT=5210 \
    && { [ "$polling" = 1 ] && export DOTNET_USE_POLLING_FILE_WATCHER=1 || true; } \
    && _jim_watch_until_stopped)
}

# Runs dotnet watch, starting it again whenever it dies of an unhandled exception (exit 134, SIGABRT). Its polling
# watcher throws "An item with the same key has already been added" when a build elsewhere (a dotnet build or test
# from another terminal) rewrites bin/ mid-scan, and the watcher is gone with it. Ctrl+C exits cleanly and ends the
# loop, as does any other failure, so a genuine startup error is not retried forever.
_jim_watch_until_stopped() {
  local rc
  while :; do
    dotnet watch --project src/JIM.Web --non-interactive
    rc=$?
    [ "$rc" -eq 134 ] || return "$rc"
    echo "dotnet watch crashed (exit 134, usually a build elsewhere rewriting files mid-scan); starting it again in 2 seconds. Ctrl+C to stop."
    # The crash takes the watcher down but not the app it launched, which is left running as an orphan on port
    # 5200 with nothing watching it: the page keeps loading while edits never reach it, and the new watcher's app
    # cannot bind the port. Stop it before starting again.
    _jim_kill_project Web
    sleep 2
  done
}

# Database management
alias jim-migrate='dotnet ef database update --project src/JIM.PostgresData'
alias jim-migration='dotnet ef migrations add --project src/JIM.PostgresData'

# ============================================================================
# Compose file helpers
# ============================================================================
# These build the -f chain dynamically, appending the auto-tuned local overlay
# when it exists (generated by .devcontainer/postgres-tune.sh).
#
# Layering order (later files win):
#   docker-compose.yml          — production/deployment defaults
#   docker-compose.override.yml — tracked dev overrides (ports, env, LANG)
#   docker-compose.local.yml    — gitignored, machine-specific DB tuning
#
# For standalone db (jim-db):
#   .devcontainer/db.yml        — tracked defaults
#   .devcontainer/db.local.yml  — gitignored, machine-specific DB tuning

_jim_compose() {
  local args=(-f docker-compose.yml -f docker-compose.override.yml)
  [ -f docker-compose.local.yml ] && args+=(-f docker-compose.local.yml)
  args+=(--profile with-db)
  echo "${args[@]}"
}

# Runs docker compose against the standalone database's files. db.yml takes its image from
# JIM_DEV_DB_IMAGE, set here to the PostgreSQL pinned in docker-compose.yml, so the dev
# database runs what customers run and moves with every Dependabot bump of that pin (#2075).
_jim_db_compose() {
  local args=(-f .devcontainer/db.yml)
  [ -f .devcontainer/db.local.yml ] && args+=(-f .devcontainer/db.local.yml)
  local image
  image="$(pwsh -NoProfile -File scripts/Get-PostgresImageReference.ps1)" || return 1
  JIM_DEV_DB_IMAGE="$image" docker compose "${args[@]}" "$@"
}

# The bundled database serves TLS only and JIM's services verify its certificate (docker-compose.override.yml), as an
# installation does, so every function that starts the stack makes sure the certificate exists first. It is made by
# setup.sh's own functions and kept while it has more than 30 days to run.
_jim_database_tls() {
  pwsh -NoProfile -File scripts/Initialize-DevDatabaseTls.ps1
}

# Standalone database (local development workflow)
jim-db() {
  _jim_heal_docker_creds
  _jim_db_compose up -d
}
jim-db-stop() {
  _jim_db_compose down
}
jim-db-logs() {
  _jim_db_compose logs -f
}

# Standalone Keycloak IdP (local debugging workflow - use with jim-db + F5)
# Starts the bundled Keycloak from docker-compose.override.yml without the full stack.
jim-keycloak() {
  _jim_heal_docker_creds
  docker compose -f docker-compose.yml -f docker-compose.override.yml up -d jim.keycloak
  _jim_keycloak_bridge
}
jim-keycloak-stop() {
  pkill -f 'socat.*TCP:127.0.0.1:8180' 2>/dev/null || true
  docker compose -f docker-compose.yml -f docker-compose.override.yml stop jim.keycloak
  docker compose -f docker-compose.yml -f docker-compose.override.yml rm -f jim.keycloak
}
jim-keycloak-logs() {
  docker compose -f docker-compose.yml -f docker-compose.override.yml logs -f jim.keycloak
}

# Start a userspace port forwarder for Keycloak so VS Code can forward it.
# Docker-in-Docker proxy ports aren't forwarded by VS Code Dev Containers
# unless they were present at devcontainer build time. This socat bridge
# runs as the vscode user, which VS Code detects and forwards to the host.
# Always returns 0: the pkill is `|| true`, and an unmatched `if` exits 0 too. So any function that
# ends with a call to this reports success no matter what ran before it. jim-build did exactly that,
# and reported exit 0 through a Docker build that had aborted on a broken apt pin, leaving the stale
# containers running and nothing to say so. Callers must gate on their own command's status
# (`... || return $?`) rather than letting this decide their exit code.
_jim_keycloak_bridge() {
  pkill -f 'socat.*TCP:127.0.0.1:8180' 2>/dev/null || true
  if command -v socat &>/dev/null; then
    socat TCP-LISTEN:8181,fork,reuseaddr,bind=0.0.0.0 TCP:127.0.0.1:8180 &
  fi
}

# Wait for the Keycloak container to report healthy (used by jim-build-light).
# Polls docker health status rather than curling a port because Keycloak's
# health endpoint (port 9000) is not exposed to the host.
_jim_wait_keycloak() {
  echo "Waiting for Keycloak to be ready..."
  local attempts=0
  while [ $attempts -lt 60 ]; do
    local health_status
    health_status=$(docker inspect --format='{{.State.Health.Status}}' jim.keycloak 2>/dev/null || echo "not found")
    if [ "$health_status" = "healthy" ]; then
      echo "Keycloak is ready."
      return 0
    fi
    attempts=$((attempts + 1))
    sleep 2
  done
  echo "WARNING: Keycloak did not become healthy within 120 seconds. JIM.Web may fail to start."
  echo "Check logs with: jim-keycloak-logs"
  return 1
}

# Kill any locally-running JIM .NET processes (jim-web, jim-worker, jim-scheduler)
# so they don't hold ports that Docker containers need to bind
_jim_kill_local() {
  local pids
  pids=$(_jim_native_pids 'dotnet.*JIM\.(Web|Worker|Scheduler)')
  if [ -n "$pids" ]; then
    echo "Stopping local JIM process(es) (PIDs: $(echo $pids | tr '\n' ' '))..."
    _jim_stop_pids $(echo $pids)
  fi
  _jim_free_ports 5200 5210
}

# Self-heal stale Docker credential helper references at command time.
#
# The VS Code Dev Containers extension's per-session credsStore shim
# (docker-credential-dev-containers-<uuid>) is unreliable from BuildKit even
# when its helper binary is present: it proxies credential lookups to the host
# VS Code over a /tmp IPC, and when that peer is momentarily unreachable
# (extension reload, reconnect, a build firing before VS Code re-establishes
# it) the shim exits 255 and BuildKit aborts resolving even public images,
# failing with "error getting credentials - err: exit status 255". setup.sh
# and postStartCommand heal this at container create/start, but VS Code
# re-injects the credsStore on every reconnect, so we re-run the heal here,
# immediately before each docker build/up.
#
# Delegates to the canonical .devcontainer/heal-docker-creds.sh so heal logic
# lives in exactly one place. This was previously a separate inline copy that
# only stripped when the helper binary was *missing*; it drifted from the
# canonical script (which strips any dev-containers-* shim unconditionally),
# let the unreliable-but-present shim through, and broke jim-build. Do not
# reintroduce inline logic here - fix heal-docker-creds.sh instead.
_jim_heal_docker_creds() {
  local script
  if [ -f "$HOME/.devcontainer/heal-docker-creds.sh" ]; then
    script="$HOME/.devcontainer/heal-docker-creds.sh"
  elif [ -f "/workspaces/JIM/.devcontainer/heal-docker-creds.sh" ]; then
    script="/workspaces/JIM/.devcontainer/heal-docker-creds.sh"
  else
    return 0
  fi
  bash "$script"
}

# Clear any previous aliases before defining functions (zsh cannot redefine alias as function)
unalias jim-stack jim-stack-logs jim-stack-down jim-restart jim-build jim-build-light jim-build-web jim-build-worker jim-build-scheduler jim-cleanup jim-reset jim-reset-all jim-db jim-db-stop jim-db-logs jim-keycloak jim-keycloak-stop jim-keycloak-logs 2>/dev/null || true

# Docker stack management
jim-stack() {
  _jim_heal_docker_creds
  _jim_kill_local
  _jim_database_tls || return $?
  docker compose $(_jim_compose) up -d || return $?
  _jim_keycloak_bridge
}
jim-stack-logs() {
  local lines="${1:-100}"
  docker compose $(_jim_compose) logs -f --tail="$lines"
}
jim-stack-down() {
  docker compose $(_jim_compose) down
  docker compose -f test/integration/docker/docker-compose.integration-tests.yml --profile scenario-002 --profile scenario-008 down --remove-orphans 2>/dev/null || true
  docker rm -f samba-ad-primary samba-ad-source samba-ad-target 2>/dev/null || true
}
jim-restart() {
  _jim_heal_docker_creds
  _jim_kill_local
  _jim_database_tls || return $?
  docker compose $(_jim_compose) down && docker compose $(_jim_compose) up -d --force-recreate || return $?
  _jim_keycloak_bridge
}

# Docker builds (rebuild and start services)
# VERSION_SUFFIX is generated at build time so each Docker build gets a unique dev version.
# jim.web builds its openapi-gen stage here too, exactly as a release does (it takes seconds),
# so a successful jim-build means the image can be released. Run jim-openapi-generate to
# refresh the static OpenAPI doc on disk when the API surface changes.
_jim_version_suffix() {
  echo "dev.$(date -u +%Y%m%d).$((10#$(date -u +%H)*60+10#$(date -u +%M)))"
}
jim-build() {
  _jim_heal_docker_creds
  _jim_kill_local
  _jim_database_tls || return $?
  VERSION_SUFFIX="$(_jim_version_suffix)" docker compose $(_jim_compose) up -d --build || return $?
  _jim_keycloak_bridge
}
jim-build-web() {
  _jim_heal_docker_creds
  _jim_kill_local
  _jim_database_tls || return $?
  local vs="$(_jim_version_suffix)"
  VERSION_SUFFIX="$vs" docker compose $(_jim_compose) build jim.web && VERSION_SUFFIX="$vs" docker compose $(_jim_compose) up -d jim.web
}
jim-build-worker() {
  _jim_heal_docker_creds
  _jim_kill_local
  _jim_database_tls || return $?
  local vs="$(_jim_version_suffix)"
  VERSION_SUFFIX="$vs" docker compose $(_jim_compose) build jim.worker && VERSION_SUFFIX="$vs" docker compose $(_jim_compose) up -d jim.worker
}
jim-build-scheduler() {
  _jim_heal_docker_creds
  _jim_kill_local
  _jim_database_tls || return $?
  local vs="$(_jim_version_suffix)"
  VERSION_SUFFIX="$vs" docker compose $(_jim_compose) build jim.scheduler && VERSION_SUFFIX="$vs" docker compose $(_jim_compose) up -d jim.scheduler
}
jim-build-light() {
  _jim_heal_docker_creds
  _jim_kill_local
  _jim_database_tls || return $?
  # The light stack is db + Keycloak in Docker and JIM.Web native, nothing else: a web, worker or scheduler
  # container left from a Docker session would hold port 5200 or process work with stale code.
  _jim_stop_app_containers jim.web jim.worker jim.scheduler
  docker compose $(_jim_compose) up -d jim.database jim.keycloak
  _jim_keycloak_bridge
  _jim_wait_keycloak
  jim-web-watch
}

# Cleanup orphaned Docker resources to free disk space
jim-cleanup() {
  echo "Disk usage before cleanup:"
  df -h / | tail -1
  echo ""
  echo "Docker usage before cleanup:"
  docker system df
  echo ""
  echo "Removing orphaned volumes..."
  docker volume prune -f
  echo ""
  echo "Removing unused images..."
  docker image prune -a -f
  echo ""
  echo "Disk usage after cleanup:"
  df -h / | tail -1
}

# Prune unused images while preserving Samba AD, OpenLDAP and 389 Directory Server snapshot/build images.
# NOTE: docker image prune --filter "label!=X" with multiple filters is broken —
# it deletes labelled images despite the exclusion. Work around this by collecting
# the IDs of images to preserve, pruning everything, then checking nothing was lost.
# Any arguments are extra image references to preserve as well (jim-reset passes Scenario 016's database images).
_jim_prune_images_preserving_snapshots() {
  local preserve_ids
  preserve_ids=$(for ref in "$@"; do docker images -q "$ref" 2>/dev/null; done; \
                 docker images --filter "label=jim.samba.snapshot-hash" --filter "dangling=false" -q 2>/dev/null; \
                 docker images --filter "label=jim.samba.build-hash" --filter "dangling=false" -q 2>/dev/null; \
                 docker images --filter "label=jim.openldap.snapshot-hash" --filter "dangling=false" -q 2>/dev/null; \
                 docker images --filter "label=jim.openldap.build-hash" --filter "dangling=false" -q 2>/dev/null; \
                 docker images --filter "label=jim.dirsrv.snapshot-hash" --filter "dangling=false" -q 2>/dev/null; \
                 docker images --filter "label=jim.dirsrv.build-hash" --filter "dangling=false" -q 2>/dev/null)
  preserve_ids=$(echo "$preserve_ids" | sort -u | grep -v '^$')

  if [ -z "$preserve_ids" ]; then
    docker image prune -af 2>/dev/null || true
    return
  fi

  # Get all unused image IDs, subtract the ones to preserve, and remove the rest
  local all_ids remove_ids
  all_ids=$(docker images -a -q 2>/dev/null | sort -u)
  remove_ids=$(comm -23 <(echo "$all_ids") <(echo "$preserve_ids"))

  if [ -n "$remove_ids" ]; then
    echo "$remove_ids" | xargs -r docker rmi -f 2>/dev/null || true
  fi

  # Clean up any remaining dangling images (no label to preserve)
  docker image prune -f 2>/dev/null || true
}

# Reset (preserves Samba AD, OpenLDAP and 389 Directory Server snapshot and build images; they take a long time to build)
# Scenario 016's two database servers (the integration compose file's phase2 profile). Oracle's image is 13.6GB and its
# first boot creates the database from scratch (tens of minutes), so the integration runner's reset deliberately keeps
# them (Run-IntegrationTests.ps1, Step 1) and Scenario 016 recreates its schema every run, so a kept one is never stale.
# jim-reset keeps them for the same reason; jim-reset-all removes them too. Volume names mirror the runner's
# $preservedVolumes; image names come from the compose file.
_JIM_PHASE2_CONTAINERS=(sqlserver-hris-a oracle-hris-b)
_JIM_PHASE2_VOLUMES=(jim-integration-sqlserver-data jim-integration-oracle-data)

_jim_phase2_images() {
  docker compose -f test/integration/docker/docker-compose.integration-tests.yml --profile phase2 config --images \
    "${_JIM_PHASE2_CONTAINERS[@]}" 2>/dev/null
}

jim-reset() {
  _jim_reset keep-phase2
}

jim-reset-all() {
  _jim_reset all
}

_jim_reset() {
  local mode="$1"
  # Stop any natively-run JIM.Web/Worker/Scheduler processes so they don't squat on host ports (e.g. 5200)
  local native_pids
  native_pids=$(pgrep -f '/JIM\.(Web|Worker|Scheduler)$' 2>/dev/null || true)
  if [ -n "$native_pids" ]; then
    echo "Stopping native JIM processes: $(echo $native_pids | tr '\n' ' ')"
    echo "$native_pids" | xargs -r kill 2>/dev/null || true
    sleep 1
    # Force-kill any survivors
    native_pids=$(pgrep -f '/JIM\.(Web|Worker|Scheduler)$' 2>/dev/null || true)
    [ -n "$native_pids" ] && echo "$native_pids" | xargs -r kill -9 2>/dev/null || true
  fi

  docker compose $(_jim_compose) down --volumes
  docker compose -f test/integration/docker/docker-compose.integration-tests.yml --profile scenario-002 --profile scenario-008 --profile dirsrv down --volumes --remove-orphans 2>/dev/null || true
  docker rm -f samba-ad-primary samba-ad-source samba-ad-target postgres-target openldap-test dirsrv-primary mysql-test 2>/dev/null || true

  # The OpenLDAP and 389 Directory Server lanes of a parallel Pre-Release (Run-IntegrationTests.ps1
  # -Parallel) run under their own Compose projects, with suffixed container, volume and network names.
  # Remove their containers by project label, then their networks; their volumes go with the rest below.
  local lane_project
  for lane_project in jim-openldap jim-integration-openldap jim-dirsrv jim-integration-dirsrv; do
    docker ps -aq --filter "label=com.docker.compose.project=$lane_project" | xargs -r docker rm -f >/dev/null 2>&1 || true
  done
  docker network rm jim-network-openldap jim-network-dirsrv >/dev/null 2>&1 || true
  docker volume rm -f jim-db-volume-openldap jim-logs-volume-openldap jim-keys-volume-openldap jim-connector-files-volume-openldap \
    jim-db-volume-dirsrv jim-logs-volume-dirsrv jim-keys-volume-dirsrv jim-connector-files-volume-dirsrv >/dev/null 2>&1 || true

  local keep_volumes_pattern='^$'
  if [ "$mode" = "all" ]; then
    docker rm -f "${_JIM_PHASE2_CONTAINERS[@]}" 2>/dev/null || true
    _jim_prune_images_preserving_snapshots
  else
    # Keep the containers themselves (stopped or running), their images and their volumes.
    local phase2_images
    mapfile -t phase2_images < <(_jim_phase2_images)
    _jim_prune_images_preserving_snapshots "${phase2_images[@]}"
    keep_volumes_pattern="^($(IFS='|'; echo "${_JIM_PHASE2_VOLUMES[*]}"))\$"
  fi

  docker volume ls --format "{{.Name}}" | grep jim-integration | grep -Ev "$keep_volumes_pattern" | xargs -r docker volume rm 2>/dev/null || true
  docker volume rm -f jim-db-volume jim-logs-volume 2>/dev/null || true

  if [ "$mode" = "all" ]; then
    echo "JIM reset complete. Containers, images, and volumes removed, including Scenario 016's database servers (Samba AD, OpenLDAP and 389 Directory Server snapshot and build images preserved). Run jim-build to rebuild."
  else
    echo "JIM reset complete. Containers, images, and volumes removed (Samba AD, OpenLDAP and 389 Directory Server snapshot and build images preserved; Scenario 016's database servers kept, use jim-reset-all to remove them too). Run jim-build to rebuild."
  fi
}

# Documentation preview (MkDocs Material). The site's Markdown extensions live in docs/extensions and are
# imported by name, so it goes on PYTHONPATH (#2415); run from the repository root.
alias jim-docs='PYTHONPATH="$PWD/docs/extensions${PYTHONPATH:+:$PYTHONPATH}" mkdocs serve --dev-addr 0.0.0.0:8000'
alias jim-docs-build='PYTHONPATH="$PWD/docs/extensions${PYTHONPATH:+:$PYTHONPATH}" mkdocs build'

# bat (syntax-highlighting cat). Debian and Ubuntu package the binary as `batcat`
# because bacula-console already owns the `bat` name, so restore the upstream
# name everyone actually types.
alias bat='batcat'

# Create a new PRD from template
jim-prd() {
  local repo_root prd_dir template raw_name converted_name target_file
  repo_root="$(git rev-parse --show-toplevel 2>/dev/null || echo '/workspaces/JIM')"
  prd_dir="${repo_root}/engineering/prd"
  template="${prd_dir}/PRD_TEMPLATE.md"

  if [ ! -f "${template}" ]; then
    echo "ERROR: PRD template not found at ${template}"
    return 1
  fi

  # Prompt for feature name
  printf "Feature/task name: "
  read -r raw_name

  if [ -z "${raw_name}" ]; then
    echo "ERROR: No name provided."
    return 1
  fi

  # Convert to UPPER_SNAKE_CASE:
  # 1. Trim leading/trailing whitespace
  # 2. Replace non-alphanumeric characters (hyphens, spaces, etc.) with underscores
  # 3. Collapse multiple underscores into one
  # 4. Strip leading/trailing underscores
  # 5. Convert to uppercase
  converted_name=$(echo "${raw_name}" \
    | sed 's/^[[:space:]]*//;s/[[:space:]]*$//' \
    | sed 's/[^a-zA-Z0-9]/_/g' \
    | sed 's/__*/_/g' \
    | sed 's/^_//;s/_$//' \
    | tr '[:lower:]' '[:upper:]')

  if [ -z "${converted_name}" ]; then
    echo "ERROR: Name converted to empty string."
    return 1
  fi

  target_file="${prd_dir}/PRD_${converted_name}.md"

  if [ -f "${target_file}" ]; then
    echo "ERROR: ${target_file} already exists."
    return 1
  fi

  # Copy template, replace the title placeholder and set today's date
  sed -e "s/^# \[Feature Name\]/# ${converted_name//_/ }/" \
      -e "s/YYYY-MM-DD/$(date -u +%Y-%m-%d)/" "${template}" > "${target_file}"

  echo "Created: engineering/prd/PRD_${converted_name}.md"
  echo ""
  echo "Next steps:"
  echo "  1. Fill in the required sections in the PRD"
  echo "  2. Create a GitHub issue linking to it"
  echo "  3. Ask Claude to generate an implementation plan from the PRD"
  echo ""
  echo "Lifecycle: this PRD starts as 'Status: Planned' here in engineering/prd/."
  echo "  When work starts:  set 'Status: Doing' and git mv it into engineering/prd/doing/"
  echo "  When implemented:  set 'Status: Done'  and git mv it into engineering/prd/done/"
}

# Auto-tune PostgreSQL for devcontainer specs
jim-postgres-tune() {
  local repo_root script_path
  repo_root="$(git rev-parse --show-toplevel 2>/dev/null || echo '/workspaces/JIM')"
  script_path="${repo_root}/.devcontainer/postgres-tune.sh"

  if [ ! -f "${script_path}" ]; then
    echo "ERROR: postgres-tune.sh not found at ${script_path}"
    return 1
  fi

  "${script_path}" "$@"
}

# Generate static OpenAPI document (no DB or IdP required)
jim-openapi-generate() {
  local repo_root
  repo_root="$(git rev-parse --show-toplevel 2>/dev/null || echo '/workspaces/JIM')"
  pwsh -File "${repo_root}/scripts/Generate-OpenApiDoc.ps1" "$@"
}

# Wipe JIM data (reset to initial state without destroying database)
# Note: Preserves MetaverseObjects with Administrator role assignments
alias jim-wipe='echo "Wiping JIM data..." && _jim_db_compose exec -T jim.database psql -U ${JIM_DATABASE_USERNAME:-jim} -d ${JIM_DATABASE_NAME:-jim} -c "BEGIN; CREATE TEMP TABLE admin_mvos AS SELECT \"StaticMembersId\" as \"Id\" FROM \"MetaverseObjectRole\" WHERE \"RolesId\" = (SELECT \"Id\" FROM \"Roles\" WHERE \"Name\" = '\''Administrator'\''); DELETE FROM \"MetaverseObjectChangeAttributeValues\" WHERE \"MetaverseObjectChangeAttributeId\" IN (SELECT moca.\"Id\" FROM \"MetaverseObjectChangeAttributes\" moca JOIN \"MetaverseObjectChanges\" moc ON moca.\"MetaverseObjectChangeId\" = moc.\"Id\" WHERE moc.\"MetaverseObjectId\" NOT IN (SELECT \"Id\" FROM admin_mvos)); DELETE FROM \"MetaverseObjectChangeAttributes\" WHERE \"MetaverseObjectChangeId\" IN (SELECT \"Id\" FROM \"MetaverseObjectChanges\" WHERE \"MetaverseObjectId\" NOT IN (SELECT \"Id\" FROM admin_mvos)); DELETE FROM \"MetaverseObjectChanges\" WHERE \"MetaverseObjectId\" NOT IN (SELECT \"Id\" FROM admin_mvos); DELETE FROM \"ConnectedSystemObjectChangeAttributeValues\"; DELETE FROM \"ConnectedSystemObjectChangeAttributes\"; DELETE FROM \"ConnectedSystemObjectChanges\"; DELETE FROM \"PendingExportAttributeValueChanges\"; DELETE FROM \"PendingExports\"; DELETE FROM \"DeferredReferences\"; DELETE FROM \"ActivityRunProfileExecutionItems\"; DELETE FROM \"Activities\"; DELETE FROM \"WorkerTasks\"; DELETE FROM \"MetaverseObjectAttributeValues\" WHERE \"MetaverseObjectId\" NOT IN (SELECT \"Id\" FROM admin_mvos) AND \"ReferenceValueId\" IS NULL; DELETE FROM \"MetaverseObjectAttributeValues\" WHERE \"MetaverseObjectId\" NOT IN (SELECT \"Id\" FROM admin_mvos); DELETE FROM \"MetaverseObjects\" WHERE \"Id\" NOT IN (SELECT \"Id\" FROM admin_mvos); DELETE FROM \"ConnectedSystemObjectAttributeValues\"; DELETE FROM \"ConnectedSystemObjects\"; DELETE FROM \"SyncRuleMappingSourceParamValues\"; DELETE FROM \"SyncRuleMappingSources\"; DELETE FROM \"SyncRuleMappings\"; DELETE FROM \"SyncRuleScopingCriteria\"; DELETE FROM \"SyncRuleScopingCriteriaGroups\"; DELETE FROM \"ObjectMatchingRuleSourceParamValues\"; DELETE FROM \"ObjectMatchingRuleSources\"; DELETE FROM \"ObjectMatchingRules\"; DELETE FROM \"SyncRules\"; DELETE FROM \"ConnectedSystemRunProfiles\"; DELETE FROM \"ConnectedSystemSettingValues\"; DELETE FROM \"ConnectedSystemAttributes\"; DELETE FROM \"ConnectedSystemObjectTypes\"; DELETE FROM \"ConnectedSystemContainers\"; DELETE FROM \"ConnectedSystemPartitions\"; DELETE FROM \"ConnectedSystems\"; COMMIT;" > /dev/null 2>&1 && _jim_db_compose exec -T jim.database psql -U ${JIM_DATABASE_USERNAME:-jim} -d ${JIM_DATABASE_NAME:-jim} -c "VACUUM ANALYZE;" > /dev/null 2>&1 && echo "✓ JIM data wiped successfully (preserved admin users)"'
