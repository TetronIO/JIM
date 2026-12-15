# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Runs JIM integration tests with automatic environment setup.

.DESCRIPTION
    Single entry point for running integration tests. This script:
    1. Resets the JIM environment (stops containers, removes volumes)
    2. Rebuilds and starts the JIM stack and the selected directory (Samba AD, OpenLDAP or
       389 Directory Server; for -DirectoryType ActiveDirectory the directory is the Hyper-V
       lab's domain controllers, reverted to a checkpoint rather than started)
    3. Waits for all services to be ready
    4. Creates an infrastructure API key
    5. Configures JIM with connected systems and sync rules (via scenario setup)
    6. Runs the specified test scenario

    When run without parameters, displays interactive menus to select a scenario
    and template size using arrow keys.

    Use -SetupOnly to stop after environment setup and configuration (step 5),
    leaving the environment running for manual exploration, demos, or development.

.PARAMETER Scenario
    The test scenario to run. If not specified, an interactive menu will be displayed.
    Available scenarios are in test/integration/scenarios/
    Pass the full name (Scenario-005-MatchingRules) or a short form that resolves to it: the
    number (5 or 005), Scenario-NNN (Scenario-005) or the descriptive part (MatchingRules). An unknown
    name fails immediately, before any container starts, and lists the valid names.
    Use "All" to run every implemented (non-stub) scenario sequentially. Docker images
    are built once on the first scenario; subsequent scenarios reset the environment
    without rebuilding. A pass/fail summary is printed at the end.

.PARAMETER Template
    The test data template size. Default: "Nano"
    Options: Nano, Small, Medium, Large

.PARAMETER Step
    Specific test step to run. Default: "All"
    Options vary by scenario (e.g., Joiner, Mover, Leaver, Reconnection, All)

.PARAMETER SkipReset
    Skip the reset step (useful for re-running tests without full rebuild).

.PARAMETER SkipBuild
    Skip rebuilding Docker images (use existing images).

.PARAMETER SetupOnly
    Stop after environment setup and scenario configuration. The JIM stack, Samba AD,
    and all connected systems/sync rules will be configured, but no test steps will run.
    Use this for demos, manual exploration, or iterative development.

.PARAMETER ExportConcurrency
    Export Concurrency setting for LDAP connectors. Controls how many LDAP operations
    are pipelined concurrently during export. Omit it to test what customers get: the
    LDAP Connector tunes it from the directory type on schema import (16 for 389 Directory
    Server and Active Directory; 8 for OpenLDAP; 4 for Samba AD).
    Only applies to scenarios with LDAP exports (Scenarios 001, 002, 008, 010).

.PARAMETER MaxExportParallelism
    Maximum number of parallel export batches for Connected Systems. Omit it to test what
    customers get: the Connector's recommendation (for an LDAP Export Concurrency of 8 or
    more, 32 / Export Concurrency clamped to 2-4, so 2 at 16 and 4 at 8; otherwise 1).
    Only applies to scenarios with LDAP exports (Scenarios 001, 002, 008, 010).

.PARAMETER TimeoutSeconds
    Maximum time to wait for services to be ready. Default: 180 seconds.

.PARAMETER CaptureMetrics
    Force capture of detailed performance metrics even for large templates (MediumLarge+).
    By default, metrics capture is skipped for large templates because parsing the worker
    logs is prohibitively slow. Use this flag when you need performance data for comparison.

.PARAMETER LogLevel
    Sets the JIM log level in the .env file before starting containers.
    Valid levels: Verbose, Debug, Information, Warning, Error, Fatal.
    If not specified, uses whatever is currently set in .env (default: Debug).
    The original .env value is restored after the test run completes.
    Use Warning or higher for large tests to reduce log volume.

.PARAMETER DisableChangeTracking
    Disables both CSO and MVO change tracking via the service settings API after
    services are ready. This reduces database writes during large test runs.
    Change tracking is enabled by default.

.PARAMETER DatabaseSetting
    Extra PostgreSQL settings for this run, as a hashtable, for tuning experiments (#2834):
    -DatabaseSetting @{ jit = 'off'; work_mem = '256MB' }. They go last on the database's command line,
    so they override the per-template profile, the development defaults and ALTER SYSTEM. Names must be
    PostgreSQL setting names and values plain words (letters, digits and . _ : -). The run's
    performance results carry a -db-... tag, so they are never compared with the untuned baseline.
    Single directory type only.

.PARAMETER ContinueOnFailure
    When running multiple scenarios (-Scenario All or -DirectoryType All), keep
    running subsequent scenarios after one fails instead of aborting immediately.
    The default is fail-fast: as soon as a scenario fails the runner prints the
    summary of what ran and exits non-zero. Use -ContinueOnFailure when you are
    diagnosing whether a regression is localised to one scenario or widespread.

.PARAMETER DirectoryType
    The directory the scenario runs against. Default: "SambaAD".
    Options: SambaAD, OpenLDAP, DirectoryServer389, ActiveDirectory, All.
    OpenLDAP and DirectoryServer389 share the same lab shape (two suffixes, dc=yellowstone,dc=local
    and dc=glitterband,dc=local, on one container, populated live on every run). Which of the four
    directory types a scenario supports is one table (utils/Get-ScenarioDirectoryTypes.ps1): a type the
    scenario does not support is refused when it was asked for, and a scenario with exactly one
    supported type is moved to it when no directory type was asked for. Scenarios 014, 019 and 022 are
    OpenLDAP only; Scenario 017 runs on the Active Directory family (Samba AD and ActiveDirectory)
    only. Scenarios 024 and 025 run on the ActiveDirectory lab only: they are moved
    to it when no directory type was asked for, refused on any other type that was (-DirectoryType All
    included, since it never includes ActiveDirectory), and skipped by a -Scenario All sweep of any
    other directory. "All" runs the suite against SambaAD, then OpenLDAP, then
    DirectoryServer389, with a full environment teardown between them.
    ActiveDirectory is the real thing: Windows Server domain controllers running as Hyper-V virtual
    machines (test/integration/ad-lab/README.md). No Samba container runs; every domain controller the
    scenario uses is reverted to a Hyper-V checkpoint over the lab control plane (SSH to the host), the
    LDAP client tools run in the jim-ldap-toolbox container, and the domain controllers' LDAPS
    certificates are read off the wire and trusted in JIM. It needs the lab host, so it is NOT part of
    "All" or -PreRelease (which never include it); ask for it by name. Configure it with the
    JIM_AD_LAB_* environment variables: JIM_AD_LAB_CONTROL_HOST (required), _CONTROL_USER,
    _CONTROL_KEY, _CONTROL_PORT, JIM_AD_LAB_SCRIPT_ROOT, JIM_AD_LAB_<PRIMARY|SOURCE|TARGET>_ADDRESS
    (required for the instances the scenario uses), _HOST and _VM (defaults follow the topology), and the
    two passwords, JIM_AD_LAB_ADMIN_PASSWORD and JIM_AD_LAB_JIM_PASSWORD. A missing one stops the run
    before anything starts and names the variable. Scenarios 002 and 008 use all three domain
    controllers, every other scenario only the Primary. The long-tail templates are refused, as on
    Samba AD.

.PARAMETER Parallel
    Runs the directory passes of a -DirectoryType All run (including -PreRelease) side by side instead
    of one after another, each in its own isolated copy of the stack (a "lane"), so the run takes about
    as long as its slowest pass (#636). JIM's images are built once before the lanes start. The Samba AD
    lane keeps the usual ports (JIM on 5200); the OpenLDAP lane's JIM is on 5300 and the 389 Directory
    Server lane's on 5400, and only the Samba AD lane can be signed in to from a browser. The console
    shows one short line per lane event; each lane's full output goes to
    results/logs/lane-<DirectoryType>-<timestamp>.log. A failing lane does not stop the others.
    Requires -DirectoryType All; refused with -SetupOnly or -SkipReset.

.PARAMETER TemplateSambaAD
    Template for the Samba AD leg of a -DirectoryType All run. Falls back to -Template.

.PARAMETER TemplateOpenLDAP
    Template for the OpenLDAP leg of a -DirectoryType All run. Falls back to -Template.

.PARAMETER TemplateDirectoryServer389
    Template for the 389 Directory Server leg of a -DirectoryType All run. Falls back to -Template.
    The long-tail templates are OpenLDAP only and are rejected here.

.EXAMPLE
    ./Run-IntegrationTests.ps1

    Displays interactive menus to select a scenario and template size.

.EXAMPLE
    ./Run-IntegrationTests.ps1 -Template Small

    Displays scenario menu, then runs with Small template (skips template menu).

.EXAMPLE
    ./Run-IntegrationTests.ps1 -Step Joiner

    Runs only the Joiner test step.

.EXAMPLE
    ./Run-IntegrationTests.ps1 -SkipReset

    Re-runs tests without resetting the environment.

.EXAMPLE
    ./Run-IntegrationTests.ps1 -Scenario "Scenario-001-HRToIdentityDirectory" -Template Nano -Step All

    Explicit full specification of all parameters.

.EXAMPLE
    ./Run-IntegrationTests.ps1 -Scenario "Scenario-002-CrossDomainSync" -Template Small

    Runs Scenario 002 (cross-domain sync between APAC and EMEA directories).

.EXAMPLE
    ./Run-IntegrationTests.ps1 -Scenario "Scenario-001-HRToIdentityDirectory" -SetupOnly

    Sets up the full environment with Scenario 001 configuration, then stops for manual use.

.EXAMPLE
    ./Run-IntegrationTests.ps1 -Scenario "Scenario-008-CrossDomainEntitlementSync" -Template MediumLarge -CaptureMetrics

    Runs Scenario 008 with MediumLarge template and forces performance metrics capture.

.EXAMPLE
    ./Run-IntegrationTests.ps1 -Scenario All -Template Small

    Runs all implemented (non-stub) scenarios sequentially with the Small template.
    Docker images are built once; the environment is reset between each scenario.
    A pass/fail summary is printed at the end.

.EXAMPLE
    ./Run-IntegrationTests.ps1 -Scenario All -Template Small -DirectoryType All

    Runs all scenarios against Samba AD first, then against OpenLDAP, then against
    389 Directory Server. Full environment teardown and rebuild between directory types.

.EXAMPLE
    ./Run-IntegrationTests.ps1 -Scenario Scenario-001-HRToIdentityDirectory -DirectoryType All

    Runs Scenario 001 against Samba AD, then OpenLDAP, then 389 Directory Server.

.EXAMPLE
    ./Run-IntegrationTests.ps1 -Scenario All -DirectoryType OpenLDAP -Template Small

    Runs all scenarios against OpenLDAP only with the Small template.

.EXAMPLE
    ./Run-IntegrationTests.ps1 -Scenario Scenario-009-PartitionScopedImports -DirectoryType DirectoryServer389 -Template Small

    Runs Scenario 009 against 389 Directory Server (both suffixes on the dirsrv-primary container).

.EXAMPLE
    ./Run-IntegrationTests.ps1 -Scenario Scenario-001-HRToIdentityDirectory -Template Large -LogLevel Warning -DisableChangeTracking

    Runs Scenario 001 with Large template, reduced logging (Warning level), and
    change tracking disabled for maximum throughput during large-scale testing.

.EXAMPLE
    ./Run-IntegrationTests.ps1 -Scenario All -DirectoryType All -TemplateSambaAD Medium -TemplateOpenLDAP Scale100k50Groups

    Runs all scenarios against every directory type with different template sizes.
    Samba AD uses Medium (faster population), OpenLDAP uses Scale100k50Groups, and
    389 Directory Server falls back to -Template (add -TemplateDirectoryServer389 to change it).

.EXAMPLE
    ./Run-IntegrationTests.ps1 -Scenario Scenario-008-CrossDomainEntitlementSync -DirectoryType ActiveDirectory -Template Small

    Runs Scenario 008 against the Active Directory lab (three Hyper-V domain controllers). The runner
    reverts each to its checkpoint (the populated one when it is current, else baseline and then
    populates and checkpoints it), so the JIM_AD_LAB_* environment variables must be set.

.EXAMPLE
    ./Run-IntegrationTests.ps1 -PreRelease

    Runs the full pre-release regression: every implemented scenario against every
    directory type, with Samba AD at the Medium template and OpenLDAP and 389 Directory
    Server at Large. Equivalent to: -Scenario All -DirectoryType All -TemplateSambaAD Medium
    -TemplateOpenLDAP Large -TemplateDirectoryServer389 Large.

.EXAMPLE
    ./Run-IntegrationTests.ps1 -PreRelease -Parallel

    Runs the same pre-release regression with the three directory passes side by side, one isolated
    stack each. Takes about as long as the slowest pass rather than the sum of all three.
#>

param(
    [Parameter(Mandatory=$false)]
    [string]$Scenario,

    [Parameter(Mandatory=$false)]
    [ValidateSet("Nano", "Micro", "Small", "Medium", "MediumLarge", "Large", "Scale100k50Groups", "Scale200k55Groups", "Scale500k65Groups", "Scale750k70Groups", "Scale1m80Groups", "Scale100k5kGroups", "Scale200k10kGroups", "Scale500k25kGroups", "Scale750k40kGroups", "Scale1m60kGroups")]
    [string]$Template = "Nano",

    [Parameter(Mandatory=$false)]
    [string]$Step = "All",

    [Parameter(Mandatory=$false)]
    [switch]$SkipReset,

    [Parameter(Mandatory=$false)]
    [switch]$SkipBuild,

    [Parameter(Mandatory=$false)]
    [switch]$SetupOnly,

    [Parameter(Mandatory=$false)]
    [int]$ExportConcurrency,

    [Parameter(Mandatory=$false)]
    [int]$MaxExportParallelism,

    [Parameter(Mandatory=$false)]
    [int]$TimeoutSeconds = 180,

    [Parameter(Mandatory=$false)]
    [switch]$CaptureMetrics,

    [Parameter(Mandatory=$false)]
    [switch]$IgnoreSnapshots,

    [Parameter(Mandatory=$false)]
    [ValidateSet("SambaAD", "OpenLDAP", "DirectoryServer389", "ActiveDirectory", "All")]
    [string]$DirectoryType = "SambaAD",

    [Parameter(Mandatory=$false)]
    [ValidateSet("Verbose", "Debug", "Information", "Warning", "Error", "Fatal")]
    [string]$LogLevel,

    [Parameter(Mandatory=$false)]
    [switch]$DisableChangeTracking,

    # OpenLDAP integration containers default to relaxed MDB durability (nosync; no
    # per-transaction fsync) so large-template test cycles run fast. That is a TEST-ONLY
    # speed-up and NOT the customer experience: real directories fsync their writes and
    # that bounds export throughput. Pass this switch to run with durable,
    # customer-representative directory writes. Performance baselines are kept separate
    # per mode. Has no effect on Samba AD runs (always durable).
    [Parameter(Mandatory=$false)]
    [switch]$DurableDirectoryWrites,

    # Extra PostgreSQL settings for tuning experiments (#2834), e.g. @{ jit = 'off'; work_mem = '256MB' }.
    [Parameter(Mandatory=$false)]
    [hashtable]$DatabaseSetting,

    [Parameter(Mandatory=$false)]
    [ValidateSet("Nano", "Micro", "Small", "Medium", "MediumLarge", "Large", "Scale100k50Groups", "Scale200k55Groups", "Scale500k65Groups", "Scale750k70Groups", "Scale1m80Groups", "Scale100k5kGroups", "Scale200k10kGroups", "Scale500k25kGroups", "Scale750k40kGroups", "Scale1m60kGroups")]
    [string]$TemplateSambaAD,

    [Parameter(Mandatory=$false)]
    [ValidateSet("Nano", "Micro", "Small", "Medium", "MediumLarge", "Large", "Scale100k50Groups", "Scale200k55Groups", "Scale500k65Groups", "Scale750k70Groups", "Scale1m80Groups", "Scale100k5kGroups", "Scale200k10kGroups", "Scale500k25kGroups", "Scale750k40kGroups", "Scale1m60kGroups")]
    [string]$TemplateOpenLDAP,

    [Parameter(Mandatory=$false)]
    [ValidateSet("Nano", "Micro", "Small", "Medium", "MediumLarge", "Large", "Scale100k50Groups", "Scale200k55Groups", "Scale500k65Groups", "Scale750k70Groups", "Scale1m80Groups", "Scale100k5kGroups", "Scale200k10kGroups", "Scale500k25kGroups", "Scale750k40kGroups", "Scale1m60kGroups")]
    [string]$TemplateDirectoryServer389,

    [Parameter(Mandatory=$false)]
    [switch]$PreRelease,

    [Parameter(Mandatory=$false)]
    [switch]$ContinueOnFailure,

    # Run the directory passes of a -DirectoryType All run side by side, one isolated stack each (#636).
    [Parameter(Mandatory=$false)]
    [switch]$Parallel,

    # ─── Scenario 011 (Scoping Criteria Matrix) — coverage and shape options ───
    # Mutually exclusive: pick one tier, or neither for Default. Ignored by every
    # scenario except Scenario-011-ScopingCriteriaMatrix.

    [Parameter(Mandatory=$false)]
    [switch]$Quick,

    [Parameter(Mandatory=$false)]
    [switch]$Exhaustive,

    [Parameter(Mandatory=$false)]
    [string]$OperatorFilter,

    [Parameter(Mandatory=$false)]
    [bool]$IncludeNegativeCells,

    # ─── Scenario 016 (JIM SQL Connector matrix) — provider and coverage options ───
    # Ignored by every scenario except Scenario-016-SqlConnectorMatrix.

    # Which database provider to exercise. "Both" runs the whole matrix against each in turn, and is
    # what the pre-release gate uses; naming one provider is the quicker loop while working on it.
    [Parameter(Mandatory=$false)]
    [ValidateSet("SqlServer", "Oracle", "Both")]
    [string]$Provider = "Both",

    # The full matrix including the 500,000-row scale import. Off by default because the scale row
    # alone is the bulk of the runtime; -Quick is the representative subset for the regular gate.
    [Parameter(Mandatory=$false)]
    [switch]$FullMatrix,

    # Runs the suite from a linked git worktree, which the preflight below otherwise refuses. Only
    # correct when no other JIM stack is running on this host; see the preflight for why.
    [Parameter(Mandatory=$false)]
    [switch]$AllowWorktree,

    # Internal: set by the -DirectoryType All loop on every leg after the first, so that a
    # directory-agnostic scenario (011, 015, 016) picked up by a -Scenario All sweep runs once
    # rather than once per directory type. Never set this directly - a plain -Scenario All
    # -DirectoryType <single type> run must still cover every implemented scenario.
    [Parameter(Mandatory=$false, DontShow)]
    [switch]$SkipDirectoryAgnosticScenarios
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$ConfirmPreference = 'None'

# Colour codes
$ESC = [char]27
$BLUE = "$ESC[34m"
$GREEN = "$ESC[32m"
$YELLOW = "$ESC[33m"
$RED = "$ESC[31m"
$GRAY = "$ESC[90m"
$CYAN = "$ESC[36m"
$NC = "$ESC[0m"

# Script root
$scriptRoot = $PSScriptRoot
$repoRoot = (Get-Item $scriptRoot).Parent.Parent.FullName

# Preflight: refuse to run from a linked git worktree, because the reset below removes the JIM volumes
# by their global names and would take the primary checkout's instance with them.
. "$repoRoot/scripts/Assert-PrimaryCheckout.ps1"
Assert-PrimaryCheckout -RepoRoot $repoRoot -Allow:$AllowWorktree -ScriptName "the integration suite"

# Import helpers early so Get-DirectoryConfig is available
. "$scriptRoot/utils/Test-Helpers.ps1"
. "$scriptRoot/utils/Initialize-WorkerLogDirectories.ps1"
. "$scriptRoot/utils/Initialize-JimWebTlsCertificate.ps1"
. "$scriptRoot/utils/Invoke-IntegrationScenario.ps1"
. "$scriptRoot/utils/Resolve-IntegrationScenarioName.ps1"
# The Active Directory lab (-DirectoryType ActiveDirectory): control-plane calls over SSH, the LDAP
# toolbox helpers, and the runner's checkpoint and compose decisions.
. "$scriptRoot/utils/LDAP-Helpers.ps1"
. "$scriptRoot/utils/Directory-Helpers.ps1"
. "$scriptRoot/utils/Invoke-LabControl.ps1"
. "$scriptRoot/utils/ActiveDirectoryLab-Helpers.ps1"
. "$scriptRoot/utils/EntraIdLab-Helpers.ps1"
. "$scriptRoot/utils/Get-ScenarioDirectoryTypes.ps1"
. "$scriptRoot/utils/Invoke-IntegrationLanes.ps1"

# The lane this process belongs to (#636). Outside a -Parallel run there is none, and every name, port
# and Compose argument below resolves to what the harness has always used. Inside one, the parent sets
# JIM_INTEGRATION_LANE on this process and everything this run creates, resets or removes is its own.
$script:Lane = Get-IntegrationLane
Set-IntegrationLaneComposeEnvironment -RepoRoot $repoRoot
$script:JimComposeArgs = @(Get-JimComposeArgs)
$script:IntegrationComposeArgs = @(Get-IntegrationComposeArgs)
# The certificate jim.web serves HTTPS with (jim-web-https.override.yml), before anything starts the stack. A
# -Parallel parent mints it here before its lanes start, and each lane then finds it valid and keeps it.
Initialize-JimWebTlsCertificate -Directory (Join-Path $scriptRoot "results" "jim-web-tls")
# Result and log file names carry the lane's directory type, so two lanes finishing the same scenario
# at the same template in the same second cannot overwrite each other's files. Serial names are unchanged.
$script:ResultNameTag = if ($script:Lane.Active) { "-$($script:Lane.Name)" } else { "" }
# A serial run's performance baseline must be a serial run too: a lane's files (named with the tag above)
# were measured on a contended host, so the baseline lookups skip them. A lane compares like with like, as
# its own lookup pattern already includes its tag.
$script:LaneResultNamePattern = "-(" + ((Get-IntegrationLaneNames) -join '|') + ")(-durable)?-\d{4}-\d{2}-\d{2}_\d{6}\.json$"

# Hydrate JIM_BENCH_* from .env when not already set in the process environment.
# .env is the canonical config surface for the project, but Docker Compose only
# reads it for containers; PowerShell doesn't auto-load it. Shell wins (so a
# deliberate `export` still overrides), .env is the fallback. Scoped to the two
# bench keys only; we don't want to silently leak unrelated .env values into
# the host environment.
$envFilePath = Join-Path $repoRoot ".env"
if (Test-Path $envFilePath) {
    foreach ($key in @("JIM_BENCH_API_URL", "JIM_BENCH_API_KEY")) {
        if ([string]::IsNullOrEmpty([Environment]::GetEnvironmentVariable($key))) {
            $match = Select-String -Path $envFilePath -Pattern "^\s*$key\s*=\s*(.*)$" | Select-Object -First 1
            if ($match) {
                $value = $match.Matches[0].Groups[1].Value.Trim()
                # Strip surrounding single or double quotes if present
                if ($value -match '^"(.*)"$' -or $value -match "^'(.*)'$") {
                    $value = $matches[1]
                }
                if (-not [string]::IsNullOrEmpty($value)) {
                    Set-Item -Path "env:$key" -Value $value
                }
            }
        }
    }
}

# Hard-fail: the long-tail templates (Scale100k5kGroups through Scale1m60kGroups)
# are OpenLDAP only. Reject early at the orchestrator level so users discover
# the constraint at selection time, not hours into population. The populator
# scripts have matching guards (defence in depth).
$script:LongTailTemplates = @("Scale100k5kGroups", "Scale200k10kGroups", "Scale500k25kGroups", "Scale750k40kGroups", "Scale1m60kGroups")
function Test-LongTailTemplateCompatibility {
    param([string]$Template, [string]$DirectoryType, [string]$TemplateSambaAD, [string]$TemplateOpenLDAP, [string]$TemplateDirectoryServer389)
    $offendingValues = @()
    if ($Template -in $script:LongTailTemplates -and $DirectoryType -in @("SambaAD", "DirectoryServer389", "ActiveDirectory", "All")) {
        $offendingValues += "-Template $Template -DirectoryType $DirectoryType"
    }
    if ($TemplateSambaAD -in $script:LongTailTemplates) {
        $offendingValues += "-TemplateSambaAD $TemplateSambaAD"
    }
    if ($TemplateDirectoryServer389 -in $script:LongTailTemplates) {
        $offendingValues += "-TemplateDirectoryServer389 $TemplateDirectoryServer389"
    }
    if ($offendingValues.Count -gt 0) {
        $msg = "The long-tail templates ($($script:LongTailTemplates -join ', ')) are OpenLDAP only (Scenario 008 long-tail group shape). Samba AD cannot populate thousands of groups within the time budget, and the 389 Directory Server lab has not been sized for that shape. Rejected: $($offendingValues -join ', '). Use -Template Scale100k50Groups or another capped-groups template for Samba AD or 389 Directory Server scale testing, or pin to -DirectoryType OpenLDAP."
        throw $msg
    }
}
Test-LongTailTemplateCompatibility -Template $Template -DirectoryType $DirectoryType `
    -TemplateSambaAD $TemplateSambaAD -TemplateOpenLDAP $TemplateOpenLDAP -TemplateDirectoryServer389 $TemplateDirectoryServer389

# NOTE: Scenario 014 (Attribute Priority) is OpenLDAP only (two-suffix topology). Its
# directory-type handling runs *after* scenario/directory resolution (see "Scenario 014
# directory coercion" below), not here, because when the scenario is chosen from the
# interactive menu $Scenario is still empty at this point.

# Resolve directory configuration (used throughout for Docker profiles, population, setup)
# Skip for "All" — the DirectoryType All handler orchestrates multiple runs with specific types.
if ($DirectoryType -ne "All") {
    $script:DirectoryConfig = Get-DirectoryConfig -DirectoryType $DirectoryType
}

# ============================================================================
# Docker image pruning (preserves snapshot/build images)
# ============================================================================

# NOTE: docker image prune --filter "label!=X" with multiple filters is broken —
# it deletes labelled images despite the exclusion. Work around this by collecting
# the IDs of images to preserve, pruning everything else, then cleaning up dangling.
function Invoke-ImagePrunePreservingSnapshots {
    $labels = @("jim.samba.snapshot-hash", "jim.samba.build-hash", "jim.openldap.snapshot-hash", "jim.openldap.build-hash", "jim.dirsrv.snapshot-hash", "jim.dirsrv.build-hash")
    $preserveIds = @()
    foreach ($label in $labels) {
        $ids = docker images --filter "label=$label" -q 2>$null
        if ($ids) { $preserveIds += $ids }
    }
    # Wrap with @(...) so that when zero images carry a preserve label the pipeline yields an empty
    # array rather than $null; under Set-StrictMode -Version Latest, $null.Count throws
    # "The property 'Count' cannot be found on this object" and aborts Step 7 cleanup on an otherwise
    # green run (same idiom used elsewhere in this file for StrictMode-safe .Count access).
    $preserveIds = @($preserveIds | Sort-Object -Unique | Where-Object { $_ -ne "" })

    if ($preserveIds.Count -eq 0) {
        $result = docker image prune -af 2>&1
        return $result
    }

    # Get all image IDs, subtract the ones to preserve, remove the rest
    $allIds = docker images -a -q 2>$null | Sort-Object -Unique
    $removeIds = $allIds | Where-Object { $_ -notin $preserveIds }

    $result = @()
    if ($removeIds) {
        $result += docker rmi -f $removeIds 2>&1
    }
    # Clean up any remaining dangling images
    $result += docker image prune -f 2>&1
    return $result
}

# ============================================================================
# Snapshot detection utilities
# ============================================================================

function Get-PopulateScriptHash {
    param([string]$ScenarioName)
    $filesToHash = @(
        "$scriptRoot/utils/Test-Helpers.ps1",
        "$scriptRoot/utils/Test-GroupHelpers.ps1",
        "$scriptRoot/Build-SambaSnapshots.ps1"
    )
    switch ($ScenarioName) {
        "Scenario-001" {
            # S001 no longer populates test users — no extra files to hash
        }
        "Scenario-008" {
            $filesToHash += "$scriptRoot/Populate-SambaAD-Scenario-008.ps1"
        }
    }
    $combinedContent = ""
    foreach ($file in $filesToHash) {
        if (Test-Path $file) { $combinedContent += Get-Content -Path $file -Raw }
    }
    $hashBytes = [System.Security.Cryptography.SHA256]::HashData(
        [System.Text.Encoding]::UTF8.GetBytes($combinedContent)
    )
    return [System.BitConverter]::ToString($hashBytes).Replace("-", "").Substring(0, 16).ToLower()
}

function Get-SnapshotImageTag {
    param([string]$Role, [string]$Size)
    return "jim-samba-ad:${Role}-$($Size.ToLower())"
}

function Get-SambaBaseBuildHash {
    # Compute expected build hash for the base Samba AD images from the files that affect
    # them. Must match the hash computed by Build-SambaImages.ps1 (same file list, same order):
    # this list and that one are the same contract in two places, and a file added to one but not
    # the other silently disables staleness detection rather than failing.
    $sambaScriptDir = Join-Path $scriptRoot "docker" "samba-ad-prebuilt"
    $filesToHash = @(
        (Join-Path $sambaScriptDir "post-provision.sh"),
        (Join-Path $sambaScriptDir "start-samba.sh"),
        # The build script performs the provisioning, so the flags it passes (the container hostname
        # above all, which Samba bakes into the DC's dNSHostName and TLS certificate) are image content.
        (Join-Path $sambaScriptDir "Build-SambaImages.ps1"),
        # JIM's delegation is applied to the domain during post-provisioning and both files are baked
        # into the image, so either changing makes every existing image and snapshot stale.
        (Join-Path $sambaScriptDir "delegation" "jim-ad-delegation.acl"),
        (Join-Path $sambaScriptDir "delegation" "jim-delegate.sh")
    )
    $combinedContent = ($filesToHash | ForEach-Object { Get-Content -Path $_ -Raw }) -join ""
    return [System.BitConverter]::ToString(
        [System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($combinedContent))
    ).Replace("-", "").Substring(0, 16).ToLower()
}

function Test-SnapshotAvailable {
    param([string]$ImageTag, [string]$ExpectedHash)
    $inspect = docker image inspect $ImageTag --format '{{index .Config.Labels "jim.samba.snapshot-hash"}}' 2>&1
    if ($LASTEXITCODE -ne 0) { return $false }
    if ("$inspect" -ne $ExpectedHash) { return $false }

    # Also verify the snapshot was baked from the current base image build. Snapshots
    # capture the base's provisioned state (e.g. password policy, TLS, OUs), so checking
    # the base image on disk is not enough: a snapshot built from an older base stays
    # stale even after the base itself is rebuilt. Snapshots without the base-hash label
    # predate this check and are treated as stale.
    $snapshotBaseHash = docker image inspect $ImageTag --format '{{index .Config.Labels "jim.samba.base-hash"}}' 2>&1
    if ($LASTEXITCODE -ne 0) { return $false }
    $expectedBuildHash = Get-SambaBaseBuildHash
    if ("$snapshotBaseHash" -ne $expectedBuildHash) {
        Write-Host "  ${YELLOW}Snapshot '$ImageTag' was built from a stale base image (base hash '$snapshotBaseHash' != $expectedBuildHash) — snapshot needs rebuild${NC}"
        return $false
    }

    return $true
}

# Track whether snapshots are being used (set during container startup). UsingSnapshots is Samba AD;
# UsingRfcDirectorySnapshots is one fact for both RFC directories: an OpenLDAP or a 389 Directory
# Server snapshot is in use, so the shared population step and the scenario's SkipPopulate are skipped.
$script:UsingSnapshots = $false
$script:UsingRfcDirectorySnapshots = $false

# Discover scenario Invoke-*.ps1 scripts in numeric order. The three-digit numbers (Scenario-001,
# Scenario-010) already sort lexically; sorting on the parsed number keeps that true if a name ever
# drifts from the padding. Single source of truth so the interactive menu and the -Scenario All
# regression run present scenarios in the same order.
function Get-ScenarioInvokeScriptsSorted {
    param([string]$ScenariosPath)
    return Get-ChildItem $ScenariosPath -Filter "Invoke-*.ps1" | Sort-Object {
        if ($_.BaseName -match 'Scenario-(\d{3})-') { [int]$Matches[1] } else { [int]::MaxValue }
    }, Name
}

# Interactive scenario selection function
function Show-ScenarioMenu {
    # Discover available scenarios in numeric order (see Get-ScenarioInvokeScriptsSorted).
    $scenariosPath = Join-Path $scriptRoot "scenarios"
    $scenarioFiles = Get-ScenarioInvokeScriptsSorted -ScenariosPath $scenariosPath

    if ($scenarioFiles.Count -eq 0) {
        Write-Host "${RED}No scenario scripts found in $scenariosPath${NC}"
        exit 1
    }

    # Build scenario list with descriptions — "All Scenarios" first, then "Pre-Release"
    $scenarios = @(
        @{
            Name = "All"
            Description = "Run every implemented scenario sequentially (full regression)"
            Disabled = $false
            SeparatorAfter = $false
        }
        @{
            Name = "Pre-Release"
            Description = "Runs every implemented scenario sequentially for Samba AD (Medium), OpenLDAP (Large) and 389 Directory Server (Large)"
            Disabled = $false
            SeparatorAfter = $true
        }
    )
    foreach ($file in $scenarioFiles) {
        $scenarioName = $file.BaseName -replace '^Invoke-', ''

        # Extract description from the .SYNOPSIS block inside the script's comment-based help.
        # The first `# ...` line in a scenario file is the copyright header, so we explicitly
        # look inside the <# ... #> block for the line following `.SYNOPSIS`.
        $description = ""
        $content = Get-Content $file.FullName -TotalCount 40
        for ($i = 0; $i -lt $content.Count; $i++) {
            if ($content[$i] -match '^\s*\.SYNOPSIS\s*$') {
                # Take the first non-empty line after .SYNOPSIS that isn't another help tag or block terminator
                for ($j = $i + 1; $j -lt $content.Count; $j++) {
                    $line = $content[$j].Trim()
                    if (-not $line) { continue }
                    if ($line -match '^\.[A-Z]+' -or $line -match '^#>') { break }
                    $description = $line
                    break
                }
                break
            }
        }

        if (-not $description) {
            # Default descriptions based on scenario name
            $description = switch (Get-IntegrationScenarioNumber -Scenario $scenarioName) {
                1 { "HR to Identity Directory synchronisation" }
                2 { "Cross-domain synchronisation (APAC ↔ EMEA)" }
                3 { "Global Address List (GAL) synchronisation" }
                4 { "Deletion rules and attribute recall" }
                5 { "Matching rules and join logic" }
                6 { "Scheduler service end-to-end testing" }
                7 { "Clear Connected System Objects testing" }
                8 { "Cross-domain entitlement synchronisation" }
                9 { "Partition-scoped import run profiles" }
                10 { "Sync rule scoping behaviour" }
                11 { "Sync rule scoping criteria evaluation matrix" }
                12 { "Relative-date inbound scoping (joiner / leaver)" }
                13 { "Relative-date outbound scoping (staged provisioning)" }
                14 { "Attribute priority (multi-source winner resolution)" }
                15 { "SCIM 2.0 Client Connector (import, join, bulk export, confirm)" }
                16 { "JIM SQL Connector provider x capability matrix (SQL Server, Oracle)" }
                17 { "Initial Password provisioning (account holder signs in and changes it)" }
                18 { "Writeback into the source Connected System (derived values flow; contributed values are not echoed)" }
                19 { "Auxiliary classes (merge, import, export class convergence, discovery)" }
                20 { "Password Synchronisation (held while a system is off, delivered when it is switched on, newest password only)" }
                22 { "OpenLDAP password policy (discovered as published; generated Initial Passwords satisfy an enforcing ppolicy overlay)" }
                24 { "Active Directory password policy (domain policy and Fine-Grained Password Policy discovered; generated Initial Passwords satisfy it; lab only)" }
                25 { "Active Directory delta import integrity (Recycle Bin on and off; a checkpoint revert fails a Delta Import fast; lab only)" }
                27 { "Your First Synchronisation (the tested tutorial, run from its docs page)" }
                default { "Integration test scenario" }
            }
        }

        # Detect stub/unimplemented scenarios by checking for the banner pattern used in placeholder scripts.
        # Must match the exact Write-Host banner to avoid false positives from incidental mentions
        # (e.g., a test step warning containing "not yet implemented" in its message text).
        $disabled = $false
        $fileContent = Get-Content $file.FullName -Raw
        if ($fileContent -match 'Write-Host\s+"[\s]*NOT YET IMPLEMENTED[\s]*"') {
            $disabled = $true
            $description = "$description (not yet implemented)"
        }

        $scenarios += @{
            Name = $scenarioName
            Description = $description
            Disabled = $disabled
            SeparatorAfter = $false
        }
    }

    # Find the first selectable (non-disabled) index
    $selectedIndex = 0
    for ($i = 0; $i -lt $scenarios.Count; $i++) {
        if (-not $scenarios[$i].Disabled) {
            $selectedIndex = $i
            break
        }
    }
    $exitMenu = $false

    # Helper: find the next selectable index in a given direction (1=down, -1=up)
    function Find-NextSelectable {
        param([int]$Current, [int]$Direction)
        $next = $Current + $Direction
        while ($next -ge 0 -and $next -lt $scenarios.Count) {
            if (-not $scenarios[$next].Disabled) {
                return $next
            }
            $next += $Direction
        }
        return $Current  # Stay put if no selectable item found
    }

    # Hide cursor
    [Console]::CursorVisible = $false

    try {
        while (-not $exitMenu) {
            Clear-Host

            Write-Host ""
            Write-Host "${CYAN}$("=" * 70)${NC}"
            Write-Host "${CYAN}  JIM Integration Test - Scenario Selection${NC}"
            Write-Host "${CYAN}$("=" * 70)${NC}"
            Write-Host ""
            Write-Host "${GRAY}Use ↑/↓ arrow keys to navigate, Enter to select, Esc to exit${NC}"
            Write-Host ""

            # Display menu options
            for ($i = 0; $i -lt $scenarios.Count; $i++) {
                $scenario = $scenarios[$i]

                if ($scenario.Disabled) {
                    # Disabled items shown greyed out, not selectable
                    Write-Host "${GRAY}  $($scenario.Name) (deferred)${NC}"
                    Write-Host "${GRAY}  $($scenario.Description)${NC}"
                }
                elseif ($i -eq $selectedIndex) {
                    Write-Host "${GREEN}► $($scenario.Name)${NC}"
                    Write-Host "${GRAY}  $($scenario.Description)${NC}"
                }
                else {
                    Write-Host "  $($scenario.Name)"
                    Write-Host "${GRAY}  $($scenario.Description)${NC}"
                }
                Write-Host ""

                # Separator after designated items (e.g. the "special" group above the scenario list)
                if ($scenario.SeparatorAfter) {
                    Write-Host "${GRAY}  $("-" * 60)${NC}"
                    Write-Host ""
                }
            }

            # Wait for key press
            $key = $host.UI.RawUI.ReadKey("NoEcho,IncludeKeyDown")

            switch ($key.VirtualKeyCode) {
                38 { # Up arrow
                    $selectedIndex = Find-NextSelectable -Current $selectedIndex -Direction (-1)
                }
                40 { # Down arrow
                    $selectedIndex = Find-NextSelectable -Current $selectedIndex -Direction 1
                }
                13 { # Enter
                    $exitMenu = $true
                }
                27 { # Escape
                    Write-Host ""
                    Write-Host "${YELLOW}Cancelled by user${NC}"
                    [Console]::CursorVisible = $true
                    exit 0
                }
            }
        }
    }
    finally {
        # Restore cursor
        [Console]::CursorVisible = $true
    }

    Clear-Host
    return $scenarios[$selectedIndex].Name
}

# Interactive template selection function
function Show-TemplateMenu {
    # Define templates with descriptions
    $templates = @(
        @{
            Name = "Nano"
            Users = 3
            Groups = 1
            Description = "Minimal data for quick iteration"
            Time = "~10 sec"
        }
        @{
            Name = "Micro"
            Users = 10
            Groups = 3
            Description = "Quick smoke tests"
            Time = "~30 sec"
        }
        @{
            Name = "Small"
            Users = 100
            Groups = 20
            Description = "Small business scenarios"
            Time = "~2 min"
        }
        @{
            Name = "Medium"
            Users = 1000
            Groups = 100
            Description = "Medium enterprise"
            Time = "~5 min"
        }
        @{
            Name = "MediumLarge"
            Users = 5000
            Groups = 250
            Description = "Growing enterprise"
            Time = "~10 min"
        }
        @{
            Name = "Large"
            Users = 10000
            Groups = 500
            Description = "Large enterprise"
            Time = "~15 min"
        }
        @{
            Name = "Scale100k50Groups"
            Users = 100000
            Groups = 50
            Description = "100K users"
            Time = "~1 hour"
        }
        @{
            Name = "Scale100k5kGroups"
            Users = 100000
            Groups = 5027
            Description = "100K users, realistic long-tail group shape (OpenLDAP + Scenario 008 only)"
            Time = "~1.5 hours"
        }
        @{
            Name = "Scale200k55Groups"
            Users = 200000
            Groups = 55
            Description = "200K users"
            Time = "~2 hours"
        }
        @{
            Name = "Scale200k10kGroups"
            Users = 200000
            Groups = 9984
            Description = "200K users, long-tail group shape (OpenLDAP + Scenario 008 only)"
            Time = "~3 hours"
        }
        @{
            Name = "Scale500k65Groups"
            Users = 500000
            Groups = 65
            Description = "500K users"
            Time = "~3 hours"
        }
        @{
            Name = "Scale500k25kGroups"
            Users = 500000
            Groups = 24997
            Description = "500K users, long-tail group shape (OpenLDAP + Scenario 008 only)"
            Time = "~6 hours"
        }
        @{
            Name = "Scale750k70Groups"
            Users = 750000
            Groups = 70
            Description = "750K users"
            Time = "~4 hours"
        }
        @{
            Name = "Scale750k40kGroups"
            Users = 750000
            Groups = 40011
            Description = "750K users, long-tail group shape (OpenLDAP + Scenario 008 only)"
            Time = "~9 hours"
        }
        @{
            Name = "Scale1m80Groups"
            Users = 1000000
            Groups = 80
            Description = "1M users, stress testing"
            Time = "~6 hours"
        }
        @{
            Name = "Scale1m60kGroups"
            Users = 1000000
            Groups = 60073
            Description = "1M users, long-tail group shape (OpenLDAP + Scenario 008 only)"
            Time = "~12 hours"
        }
    )

    $selectedIndex = 0
    $exitMenu = $false

    # Hide cursor
    [Console]::CursorVisible = $false

    try {
        while (-not $exitMenu) {
            Clear-Host

            Write-Host ""
            Write-Host "${CYAN}$("=" * 70)${NC}"
            Write-Host "${CYAN}  JIM Integration Test - Template Size Selection${NC}"
            Write-Host "${CYAN}$("=" * 70)${NC}"
            Write-Host ""
            Write-Host "${GRAY}Use ↑/↓ arrow keys to navigate, Enter to select, Esc to exit${NC}"
            Write-Host ""

            # Display menu options
            for ($i = 0; $i -lt $templates.Count; $i++) {
                $template = $templates[$i]
                $userCount = $template.Users.ToString("N0")
                $groupCount = $template.Groups.ToString("N0")
                $stats = "$userCount users, $groupCount groups"

                if ($i -eq $selectedIndex) {
                    Write-Host "${GREEN}► $($template.Name)${NC} ${GRAY}($stats)${NC}"
                    Write-Host "${GRAY}  $($template.Description) - $($template.Time)${NC}"
                }
                else {
                    Write-Host "  $($template.Name) ${GRAY}($stats)${NC}"
                    Write-Host "${GRAY}  $($template.Description) - $($template.Time)${NC}"
                }
                Write-Host ""
            }

            # Wait for key press
            $key = $host.UI.RawUI.ReadKey("NoEcho,IncludeKeyDown")

            switch ($key.VirtualKeyCode) {
                38 { # Up arrow
                    $selectedIndex = [Math]::Max(0, $selectedIndex - 1)
                }
                40 { # Down arrow
                    $selectedIndex = [Math]::Min($templates.Count - 1, $selectedIndex + 1)
                }
                13 { # Enter
                    $exitMenu = $true
                }
                27 { # Escape
                    Write-Host ""
                    Write-Host "${YELLOW}Cancelled by user${NC}"
                    [Console]::CursorVisible = $true
                    exit 0
                }
            }
        }
    }
    finally {
        # Restore cursor
        [Console]::CursorVisible = $true
    }

    Clear-Host
    return $templates[$selectedIndex].Name
}

# Interactive directory type selection function
function Show-DirectoryTypeMenu {
    param(
        # The scenario the menu is offering directory types for; only the types the table allows for it are listed.
        [AllowNull()]
        [Nullable[int]]$ScenarioNumber
    )

    $directoryTypes = @(
        @{
            Name = "SambaAD"
            Description = "Samba Active Directory (default)"
            Details = "LDAPS on port 636, objectGUID, AD schema"
        }
        @{
            Name = "OpenLDAP"
            Description = "OpenLDAP with multi-suffix partitions"
            Details = "LDAP on port 1389, entryUUID, RFC 4512 schema"
        }
        @{
            Name = "DirectoryServer389"
            Description = "389 Directory Server with multi-suffix partitions"
            Details = "LDAP on port 3389, RFC 4512 schema"
        }
        @{
            Name = "ActiveDirectory"
            Description = "Real Windows Server domain controllers (needs the lab host)"
            Details = "Hyper-V lab reverted to a checkpoint over SSH, LDAPS on port 636, configured by the JIM_AD_LAB_* environment variables; see test/integration/ad-lab/README.md"
        }
        @{
            Name = "All"
            Description = "Every container directory type (full regression)"
            Details = "Runs all scenarios against SambaAD first, then OpenLDAP, then DirectoryServer389; never includes ActiveDirectory, which needs the lab host"
        }
    )

    # Offer only what the scenario can run on (Get-ScenarioDirectoryTypes.ps1): a type the table refuses is not
    # worth listing, and "All" is left out for a scenario with no container leg, because All never includes the lab.
    $offered = @(Get-ScenarioDirectoryTypeMenuEntry -ScenarioNumber $ScenarioNumber)
    $directoryTypes = @($directoryTypes | Where-Object { $_.Name -in $offered })

    $selectedIndex = 0
    $exitMenu = $false

    [Console]::CursorVisible = $false

    try {
        while (-not $exitMenu) {
            Clear-Host

            Write-Host ""
            Write-Host "${CYAN}$("=" * 70)${NC}"
            Write-Host "${CYAN}  JIM Integration Test - Directory Type Selection${NC}"
            Write-Host "${CYAN}$("=" * 70)${NC}"
            Write-Host ""
            Write-Host "${GRAY}Use ↑/↓ arrow keys to navigate, Enter to select, Esc to exit${NC}"
            Write-Host ""

            for ($i = 0; $i -lt $directoryTypes.Count; $i++) {
                $dt = $directoryTypes[$i]

                if ($i -eq $selectedIndex) {
                    Write-Host "${GREEN}► $($dt.Name)${NC} ${GRAY}— $($dt.Description)${NC}"
                    Write-Host "${GRAY}  $($dt.Details)${NC}"
                }
                else {
                    Write-Host "  $($dt.Name) ${GRAY}— $($dt.Description)${NC}"
                    Write-Host "${GRAY}  $($dt.Details)${NC}"
                }
                Write-Host ""
            }

            $key = $host.UI.RawUI.ReadKey("NoEcho,IncludeKeyDown")

            switch ($key.VirtualKeyCode) {
                38 { $selectedIndex = [Math]::Max(0, $selectedIndex - 1) }
                40 { $selectedIndex = [Math]::Min($directoryTypes.Count - 1, $selectedIndex + 1) }
                13 { $exitMenu = $true }
                27 {
                    Write-Host ""
                    Write-Host "${YELLOW}Cancelled by user${NC}"
                    [Console]::CursorVisible = $true
                    exit 0
                }
            }
        }
    }
    finally {
        [Console]::CursorVisible = $true
    }

    Clear-Host
    return $directoryTypes[$selectedIndex].Name
}

# Interactive log level selection function
function Show-LogLevelMenu {
    # Read current value from .env
    $envFilePath = Join-Path $repoRoot ".env"
    $currentLevel = "Debug"
    $envContent = Get-Content $envFilePath -Raw
    if ($envContent -match "(?m)^JIM_LOG_LEVEL=(.+)$") {
        $currentLevel = $Matches[1].Trim()
    }

    $logLevels = @(
        @{ Name = "Verbose"; Description = "All messages including detailed tracing" }
        @{ Name = "Debug"; Description = "Diagnostic messages for development (default)" }
        @{ Name = "Information"; Description = "General operational messages" }
        @{ Name = "Warning"; Description = "Potential issues and unexpected situations" }
        @{ Name = "Error"; Description = "Errors that prevent operations from completing" }
        @{ Name = "Fatal"; Description = "Critical failures only" }
    )

    # Default selection to current .env value
    $selectedIndex = 0
    for ($i = 0; $i -lt $logLevels.Count; $i++) {
        if ($logLevels[$i].Name -eq $currentLevel) {
            $selectedIndex = $i
            break
        }
    }
    $exitMenu = $false

    [Console]::CursorVisible = $false

    try {
        while (-not $exitMenu) {
            Clear-Host

            Write-Host ""
            Write-Host "${CYAN}$("=" * 70)${NC}"
            Write-Host "${CYAN}  JIM Integration Test - Log Level Selection${NC}"
            Write-Host "${CYAN}$("=" * 70)${NC}"
            Write-Host ""
            Write-Host "${GRAY}Use ↑/↓ arrow keys to navigate, Enter to select, Esc to exit${NC}"
            Write-Host "${GRAY}Current .env value: ${CYAN}$currentLevel${NC}"
            Write-Host ""

            for ($i = 0; $i -lt $logLevels.Count; $i++) {
                $level = $logLevels[$i]

                if ($i -eq $selectedIndex) {
                    Write-Host "${GREEN}► $($level.Name)${NC}"
                    Write-Host "${GRAY}  $($level.Description)${NC}"
                }
                else {
                    Write-Host "  $($level.Name)"
                    Write-Host "${GRAY}  $($level.Description)${NC}"
                }
                Write-Host ""
            }

            $key = $host.UI.RawUI.ReadKey("NoEcho,IncludeKeyDown")

            switch ($key.VirtualKeyCode) {
                38 { $selectedIndex = [Math]::Max(0, $selectedIndex - 1) }
                40 { $selectedIndex = [Math]::Min($logLevels.Count - 1, $selectedIndex + 1) }
                13 { $exitMenu = $true }
                27 {
                    Write-Host ""
                    Write-Host "${YELLOW}Cancelled by user${NC}"
                    [Console]::CursorVisible = $true
                    exit 0
                }
            }
        }
    }
    finally {
        [Console]::CursorVisible = $true
    }

    Clear-Host
    return $logLevels[$selectedIndex].Name
}

# Interactive change tracking selection function
function Show-ChangeTrackingMenu {
    $options = @(
        @{
            Name = "Enabled"
            Description = "Record CSO and MVO changes (default)"
            Details = "Full audit trail — recommended for most tests"
        }
        @{
            Name = "Disabled"
            Description = "Skip change tracking for CSO and MVO"
            Details = "Reduces database writes — recommended for large-scale tests"
        }
    )

    $selectedIndex = 0
    $exitMenu = $false

    [Console]::CursorVisible = $false

    try {
        while (-not $exitMenu) {
            Clear-Host

            Write-Host ""
            Write-Host "${CYAN}$("=" * 70)${NC}"
            Write-Host "${CYAN}  JIM Integration Test - Change Tracking${NC}"
            Write-Host "${CYAN}$("=" * 70)${NC}"
            Write-Host ""
            Write-Host "${GRAY}Use ↑/↓ arrow keys to navigate, Enter to select, Esc to exit${NC}"
            Write-Host ""

            for ($i = 0; $i -lt $options.Count; $i++) {
                $opt = $options[$i]

                if ($i -eq $selectedIndex) {
                    Write-Host "${GREEN}► $($opt.Name)${NC} ${GRAY}— $($opt.Description)${NC}"
                    Write-Host "${GRAY}  $($opt.Details)${NC}"
                }
                else {
                    Write-Host "  $($opt.Name) ${GRAY}— $($opt.Description)${NC}"
                    Write-Host "${GRAY}  $($opt.Details)${NC}"
                }
                Write-Host ""
            }

            $key = $host.UI.RawUI.ReadKey("NoEcho,IncludeKeyDown")

            switch ($key.VirtualKeyCode) {
                38 { $selectedIndex = [Math]::Max(0, $selectedIndex - 1) }
                40 { $selectedIndex = [Math]::Min($options.Count - 1, $selectedIndex + 1) }
                13 { $exitMenu = $true }
                27 {
                    Write-Host ""
                    Write-Host "${YELLOW}Cancelled by user${NC}"
                    [Console]::CursorVisible = $true
                    exit 0
                }
            }
        }
    }
    finally {
        [Console]::CursorVisible = $true
    }

    Clear-Host
    # Return $true if Disabled was selected (index 1)
    return ($selectedIndex -eq 1)
}

function Show-ParallelMenu {
    # Pre-Release only: run the three directory passes one after another (the default) or side by side
    # in isolated lanes (#636). Returns $true for side by side.
    $options = @(
        @{
            Name = "One after another"
            Description = "Run the directory passes in turn (default)"
            Details = "One stack at a time; JIM on http://localhost:5200 throughout"
        }
        @{
            Name = "Side by side"
            Description = "Run the three directory passes at the same time (-Parallel)"
            Details = "About as long as the slowest pass; needs ~20 GB free memory and 12 cores"
        }
    )

    $selectedIndex = 0
    $exitMenu = $false

    [Console]::CursorVisible = $false

    try {
        while (-not $exitMenu) {
            Clear-Host

            Write-Host ""
            Write-Host "${CYAN}$("=" * 70)${NC}"
            Write-Host "${CYAN}  JIM Integration Test - Pre-Release Directory Passes${NC}"
            Write-Host "${CYAN}$("=" * 70)${NC}"
            Write-Host ""
            Write-Host "${GRAY}Use ↑/↓ arrow keys to navigate, Enter to select, Esc to exit${NC}"
            Write-Host ""

            for ($i = 0; $i -lt $options.Count; $i++) {
                $opt = $options[$i]

                if ($i -eq $selectedIndex) {
                    Write-Host "${GREEN}► $($opt.Name)${NC} ${GRAY}- $($opt.Description)${NC}"
                    Write-Host "${GRAY}  $($opt.Details)${NC}"
                }
                else {
                    Write-Host "  $($opt.Name) ${GRAY}- $($opt.Description)${NC}"
                    Write-Host "${GRAY}  $($opt.Details)${NC}"
                }
                Write-Host ""
            }

            $key = $host.UI.RawUI.ReadKey("NoEcho,IncludeKeyDown")

            switch ($key.VirtualKeyCode) {
                38 { $selectedIndex = [Math]::Max(0, $selectedIndex - 1) }
                40 { $selectedIndex = [Math]::Min($options.Count - 1, $selectedIndex + 1) }
                13 { $exitMenu = $true }
                27 {
                    Write-Host ""
                    Write-Host "${YELLOW}Cancelled by user${NC}"
                    [Console]::CursorVisible = $true
                    exit 0
                }
            }
        }
    }
    finally {
        [Console]::CursorVisible = $true
    }

    Clear-Host
    return ($selectedIndex -eq 1)
}

function Show-Scenario11CoverageMenu {
    # Scenario 011 (Scoping Criteria Matrix) coverage tier picker.
    # Returns one of 'Quick', 'Default', or 'Exhaustive'.
    $options = @(
        @{
            Name = "Default (Full)"
            Description = "Full matrix at default coverage"
            Details = "Every applicable (operator x type) pair plus 3 group structures (~41 cells, < 5 min)"
            Value = "Default"
        }
        @{
            Name = "Quick"
            Description = "One cell per operator"
            Details = "Fast PR-feedback subset, no group nesting or CS variants (~12 cells, < 90s)"
            Value = "Quick"
        }
        @{
            Name = "Exhaustive"
            Description = "Full Cartesian on (operator x type x group)"
            Details = "Pre-release / post-evaluator-refactor verification (~152 cells, < 10 min)"
            Value = "Exhaustive"
        }
    )

    $selectedIndex = 0
    $exitMenu = $false

    [Console]::CursorVisible = $false

    try {
        while (-not $exitMenu) {
            Clear-Host

            Write-Host ""
            Write-Host "${CYAN}$("=" * 70)${NC}"
            Write-Host "${CYAN}  JIM Integration Test - Scenario 011 Coverage Tier${NC}"
            Write-Host "${CYAN}$("=" * 70)${NC}"
            Write-Host ""
            Write-Host "${GRAY}Use ↑/↓ arrow keys to navigate, Enter to select, Esc to exit${NC}"
            Write-Host ""

            for ($i = 0; $i -lt $options.Count; $i++) {
                $opt = $options[$i]

                if ($i -eq $selectedIndex) {
                    Write-Host "${GREEN}► $($opt.Name)${NC} ${GRAY}— $($opt.Description)${NC}"
                    Write-Host "${GRAY}  $($opt.Details)${NC}"
                }
                else {
                    Write-Host "  $($opt.Name) ${GRAY}— $($opt.Description)${NC}"
                    Write-Host "${GRAY}  $($opt.Details)${NC}"
                }
                Write-Host ""
            }

            $key = $host.UI.RawUI.ReadKey("NoEcho,IncludeKeyDown")

            switch ($key.VirtualKeyCode) {
                38 { $selectedIndex = [Math]::Max(0, $selectedIndex - 1) }
                40 { $selectedIndex = [Math]::Min($options.Count - 1, $selectedIndex + 1) }
                13 { $exitMenu = $true }
                27 {
                    Write-Host ""
                    Write-Host "${YELLOW}Cancelled by user${NC}"
                    [Console]::CursorVisible = $true
                    exit 0
                }
            }
        }
    }
    finally {
        [Console]::CursorVisible = $true
    }

    Clear-Host
    return $options[$selectedIndex].Value
}

# Track if user explicitly set Template parameter
$TemplateWasExplicitlySet = $PSBoundParameters.ContainsKey('Template')
$DirectoryTypeWasExplicitlySet = $PSBoundParameters.ContainsKey('DirectoryType')
$LogLevelWasExplicitlySet = $PSBoundParameters.ContainsKey('LogLevel')
$ChangeTrackingWasExplicitlySet = $PSBoundParameters.ContainsKey('DisableChangeTracking')
$ParallelWasExplicitlySet = $PSBoundParameters.ContainsKey('Parallel')
$Scenario11CoverageWasExplicitlySet = $Quick -or $Exhaustive

# Scenarios that provision their own fixed test data and don't use the Template parameter
# for data sizing. These scenarios accept Template but it has no effect on test execution.
$templateIrrelevantScenarioNumbers = @(
    2,   # Cross-Domain Sync - uses fixed test users (crossdomain.test1, etc.)
    3,   # GAL Sync - a handful of named recipients at Nano; every one costs Exchange commands in two forests
    4,   # Deletion Rules - provisions individual test users, ignores template
    6,   # Scheduler Service - tests scheduler functionality, no data template needed
    10,  # Sync Rule Scoping - template-independent, only a handful of explicit test users
    11,  # Scoping Criteria Matrix - bespoke deterministic seed, template informational
    12,  # Relative-Date Scoping - fixed test users positioned relative to "now"
    13,  # Relative-Date Outbound Scoping - fixed test users positioned relative to "now"
    14,  # Attribute Priority - fixed six-user dataset per suffix, no template scaling
    15,  # SCIM Connector - data comes from the SCIM test provider's own seed and a bespoke CSV
    16,  # JIM SQL Connector matrix - its own deterministic SQL seeder sizes the data, not Template
    17,  # Initial Password - asserts against one account; a larger template only lengthens the export
    18,  # Writeback To Source - three seeded people; the question is per-object, not per-population
    19,  # Auxiliary Classes - fixed six-user dataset per suffix, no template scaling
    20,  # Password Synchronisation - asserts against three accounts; a larger template only lengthens the export
    21,  # Run Profile Safeguards - limits are asserted relative to the population; a larger template only lengthens the runs
    22,  # OpenLDAP Password Policy - asserts against one Micro export
    24,  # Active Directory Password Policy - asserts against one Micro export (Active Directory lab only)
    25,  # Active Directory Delta Import Integrity - creates and deletes its own users (Active Directory lab only)
    27,  # First Synchronisation (the tested tutorial) - the tutorial's sample data is fixed at 25 people
    28,  # SCIM Connector against Keycloak - its own HR CSV, sized to put one group over Keycloak's 100-operation PATCH cap
    29,  # JIM provisioning its own SCIM endpoint - its own small HR CSV; the question is the round trip, not the population
    33,  # Initial Administrator Provisioning - two header-only files of its own; there is no population to size
    36,  # Entra ID as a target - its own 24 people in a real tenant, sized to put one group over Graph's 20 members on a create
    37,  # Entra ID as a source - seven people and six groups the harness seeds in a real tenant, each shaped by what it proves
    38   # Hybrid and Source of Authority - three people and two groups in the hybrid forest, each shaped by what it proves
)

function Test-TemplateRelevant {
    param([string]$ScenarioName)
    return (Get-IntegrationScenarioNumber -Scenario $ScenarioName) -notin $templateIrrelevantScenarioNumbers
}

# -PreRelease is shorthand for: -Scenario All -DirectoryType All -TemplateSambaAD Medium -TemplateOpenLDAP Large -TemplateDirectoryServer389 Large
if ($PreRelease) {
    $Scenario               = "All"
    $DirectoryType          = "All"
    $TemplateSambaAD        = "Medium"
    $TemplateOpenLDAP       = "Large"
    $TemplateDirectoryServer389 = "Large"
    $DirectoryTypeWasExplicitlySet = $true
    $TemplateWasExplicitlySet      = $true
}

# Resolve -Scenario to its canonical name before anything touches Docker: short forms ("5",
# "Scenario-005", "MatchingRules") become "Scenario-005-MatchingRules", which every later branch on
# $Scenario depends on, and an unknown name fails here in seconds instead of after the stack is up.
if ($Scenario) {
    try {
        $Scenario = Resolve-IntegrationScenarioName -Scenario $Scenario -ScenariosPath (Join-Path $scriptRoot "scenarios")
    }
    catch {
        Write-Failure $_.Exception.Message
        exit 1
    }
}

# Scenario-specific branches compare this number, never the name: the unpadded names'
# "*Scenario1*" wildcard once matched Scenarios 010-019 too (#1762). $null for All, which no scenario-specific branch matches.
$scenarioNumber = Get-IntegrationScenarioNumber -Scenario $Scenario

# If no scenario specified, show interactive menu
if (-not $Scenario) {
    $Scenario = Show-ScenarioMenu

    # "Pre-Release" is a special menu entry that expands to all-scenarios, every directory
    # type, with Samba AD at Medium and OpenLDAP and 389 Directory Server at Large. It bypasses
    # the Template and DirectoryType sub-menus since those are fixed by the Pre-Release preset.
    if ($Scenario -eq "Pre-Release") {
        $Scenario                      = "All"
        $DirectoryType                 = "All"
        $TemplateSambaAD               = "Medium"
        $TemplateOpenLDAP              = "Large"
        $TemplateDirectoryServer389    = "Large"
        $DirectoryTypeWasExplicitlySet = $true
        $TemplateWasExplicitlySet      = $true

        if (-not $ParallelWasExplicitlySet) {
            $Parallel = Show-ParallelMenu
        }
    }
    $scenarioNumber = Get-IntegrationScenarioNumber -Scenario $Scenario

    # Show template menu only if Template wasn't explicitly provided AND the scenario uses it
    if (-not $TemplateWasExplicitlySet) {
        if (Test-TemplateRelevant -ScenarioName $Scenario) {
            $Template = Show-TemplateMenu
        }
        else {
            $Template = "Nano"
        }
    }

    # Show directory type menu only if not explicitly provided. A scenario that supports exactly
    # one directory type (see Get-ScenarioDirectoryTypes.ps1: 14, 19 and 22 on OpenLDAP, 24 and 25 on
    # the Active Directory lab) doesn't offer a choice; go straight to it.
    if (-not $DirectoryTypeWasExplicitlySet) {
        $menuSupportedTypes = @(Get-ScenarioSupportedDirectoryTypes -ScenarioNumber $scenarioNumber)
        if ($menuSupportedTypes.Count -eq 1) {
            $DirectoryType = $menuSupportedTypes[0]
        }
        else {
            $DirectoryType = Show-DirectoryTypeMenu -ScenarioNumber $scenarioNumber
        }
        # Re-resolve directory config with the selected type (skip for "All" — handled below)
        if ($DirectoryType -ne "All") {
            $script:DirectoryConfig = Get-DirectoryConfig -DirectoryType $DirectoryType
        }
    }

    # Show log level menu only if not explicitly provided
    if (-not $LogLevelWasExplicitlySet) {
        $LogLevel = Show-LogLevelMenu
    }

    # Show change tracking menu only if not explicitly provided
    if (-not $ChangeTrackingWasExplicitlySet) {
        $DisableChangeTracking = Show-ChangeTrackingMenu
    }

    # Scenario 011 coverage tier prompt - only shown when running Scenario 011 and
    # the user didn't already pass -Quick or -Exhaustive on the command line.
    if ($scenarioNumber -eq 11 -and -not $Scenario11CoverageWasExplicitlySet) {
        $tierChoice = Show-Scenario11CoverageMenu
        switch ($tierChoice) {
            'Quick'      { $Quick = $true }
            'Exhaustive' { $Exhaustive = $true }
            'Default'    { } # neither switch set
        }
    }
}

# ---------------------------------------------------------------------------
# Directory type gating, from the scenario table (Get-ScenarioDirectoryTypes.ps1)
# ---------------------------------------------------------------------------
# One rule for every scenario, read from Get-ScenarioSupportedDirectoryTypes: 14, 19 and 22 are OpenLDAP
# only, 17 is the Active Directory family only (Samba AD and the lab), 23 excludes 389 Directory Server,
# and 24 and 25 run on the Active Directory lab only. See that file for the per-scenario reasoning. This
# runs after scenario/directory resolution (whether the values came from parameters or the interactive
# menu) and before the build, so the constraint is enforced whichever way they were chosen.
#   - A type the scenario does not support is refused, naming the scenario, what it supports and the
#     rejected type, when it was asked for (-DirectoryType on the command line), and also when it came
#     from the menu for a scenario with several supported types (there is no single obvious type to
#     move to).
#   - A type nobody asked for (the SambaAD default, or a choice made before the scenario was known) is
#     moved to the scenario's only supported type, with a notice, when it has exactly one.
# -DirectoryType All is not a directory type: its own handler below intersects the container
# directory types with the table.
$scenarioSupportedTypes = @(Get-ScenarioSupportedDirectoryTypes -ScenarioNumber $scenarioNumber)
if ($DirectoryType -ne "All" -and $DirectoryType -notin $scenarioSupportedTypes) {
    if ($scenarioSupportedTypes.Count -eq 1 -and -not $DirectoryTypeWasExplicitlySet) {
        Write-Host "${YELLOW}This scenario supports $($scenarioSupportedTypes[0]) only; using -DirectoryType $($scenarioSupportedTypes[0]).${NC}"
        $DirectoryType = $scenarioSupportedTypes[0]
        $script:DirectoryConfig = Get-DirectoryConfig -DirectoryType $DirectoryType
    }
    else {
        throw "$Scenario supports $($scenarioSupportedTypes -join ', ') only. Rejected -DirectoryType $DirectoryType. Use -DirectoryType $($scenarioSupportedTypes -join ' or ')."
    }
}

# ---------------------------------------------------------------------------
# Default-to-OpenLDAP directory coercion (Scenario 023)
# ---------------------------------------------------------------------------
# Scenario 023 (Unique Value Generation) supports OpenLDAP, Samba AD and the Active Directory lab; unlike
# the single-type scenarios above, an explicit -DirectoryType SambaAD is honoured, not refused - its
# Collision test step needs a real directory-wide unique-value constraint, which only Samba AD's substrate
# exercises in this harness. 389 Directory Server is refused by the gating above, matching
# Setup-Scenario-023.ps1's own refusal, but fails there in seconds rather than after the stack is
# built. When no -DirectoryType was given at all, OpenLDAP is the faster default: the scenario's
# whole point is an empty target directory, and OpenLDAP stands up faster than Samba AD.
if ($scenarioNumber -eq 23) {
    if (-not $DirectoryTypeWasExplicitlySet) {
        Write-Host "${YELLOW}This scenario defaults to OpenLDAP; using -DirectoryType OpenLDAP. Pass -DirectoryType SambaAD explicitly to also exercise its Samba-AD-only Collision test step.${NC}"
        $DirectoryType = "OpenLDAP"
        $script:DirectoryConfig = Get-DirectoryConfig -DirectoryType "OpenLDAP"
    }
}

# ---------------------------------------------------------------------------
# Compose files for every JIM stack call (build, up, down)
# ---------------------------------------------------------------------------
# One list, used at every call site, so that compose always sees the same project. An Active Directory run
# adds the lab overlay, which gives jim.web, jim.worker and jim.scheduler extra_hosts entries for the
# domain controllers' FQDNs (their names are in no DNS the containers can see, and their LDAPS certificates
# name the FQDN). Decided here, after the directory type has been chosen by parameter, menu or coercion. A
# scenario that signs in through the lab's AD FS server adds the AD FS overlay, making it JIM's identity provider
# (each scenario of an "All" sweep is its own invocation, so this is decided per scenario).
$script:JimComposeArgs = Get-JimComposeArgument -DirectoryType $DirectoryType -BaseArguments (Get-JimComposeArgs) -ScenarioNumber $scenarioNumber

# ---------------------------------------------------------------------------
# Handle "-DirectoryType All": run the suite for each directory type
# ---------------------------------------------------------------------------

# -Parallel (#636) runs the directory passes of a -DirectoryType All run side by side. Validate it here,
# after the scenario and directory type are resolved (from parameters or the menu) and before anything
# touches Docker.
if ($Parallel) {
    $parallelRefusal = $null
    if ($script:Lane.Active) {
        $parallelRefusal = "-Parallel cannot be used inside a lane (JIM_INTEGRATION_LANE=$($script:Lane.Name))."
    }
    elseif ($DirectoryType -ne "All") {
        $parallelRefusal = "-Parallel runs the three directory passes side by side, so it needs -DirectoryType All (or -PreRelease)."
    }
    elseif ($SetupOnly) {
        $parallelRefusal = "-Parallel cannot be combined with -SetupOnly: set-up leaves one environment running for you to explore, so run it against a single directory type."
    }
    elseif ($SkipReset) {
        $parallelRefusal = "-Parallel cannot be combined with -SkipReset: each lane must start from its own clean stack."
    }
    if ($parallelRefusal) {
        Write-Host "${RED}ERROR: $parallelRefusal${NC}"
        exit 1
    }
}

# -DatabaseSetting (#2834): check the settings before anything touches Docker, so a typo fails in a second
# rather than after the build.
if ($DatabaseSetting -and $DatabaseSetting.Count -gt 0) {
    $databaseSettingRefusal = $null
    if ($DirectoryType -eq "All") {
        $databaseSettingRefusal = "-DatabaseSetting is for tuning runs against one directory type; it cannot be combined with -DirectoryType All."
    }
    else {
        try { $null = ConvertTo-PostgresSettingArgument -Setting $DatabaseSetting }
        catch { $databaseSettingRefusal = "-DatabaseSetting: $($_.Exception.Message)" }
    }
    if ($databaseSettingRefusal) {
        Write-Host "${RED}ERROR: $databaseSettingRefusal${NC}"
        exit 1
    }
}

if ($DirectoryType -eq "All") {
    $selfScript = Join-Path $PSScriptRoot "Run-IntegrationTests.ps1"
    $directoryTypesToRun = @(Get-ContainerDirectoryType)

    # Intersect $directoryTypesToRun (the container directory types: All never includes
    # ActiveDirectory, which needs the lab host) with what this single scenario supports (see
    # Get-ScenarioDirectoryTypes.ps1 for the per-scenario reasoning), keeping the canonical
    # SambaAD, OpenLDAP, DirectoryServer389 order. $scenarioNumber is $null for "-Scenario All", in
    # which case every directory type stays here; the -Scenario All sweep in each per-directory-type
    # leg below applies its own per-scenario filtering instead.
    if ($scenarioNumber) {
        $supportedTypes = @(Get-ScenarioSupportedDirectoryTypes -ScenarioNumber $scenarioNumber)
        $restrictedTypes = @($directoryTypesToRun | Where-Object { $_ -in $supportedTypes })

        # Nothing left (Scenarios 024 and 025) means the scenario runs on the Active Directory lab only.
        # Refuse here rather than fan out into legs that cannot run it.
        if ($restrictedTypes.Count -eq 0) {
            throw "$Scenario runs on the Active Directory lab only, which -DirectoryType All never includes (it runs the container directory types only: $($directoryTypesToRun -join ', ')). Rejected -DirectoryType All. Use -DirectoryType $($supportedTypes -join ' or ')."
        }

        # Directory-agnostic scenarios (011, 015, 016) don't use a directory at all; running it
        # once for every directory type would produce three identical results.
        if ((Test-ScenarioIsDirectoryAgnostic -ScenarioNumber $scenarioNumber) -and $restrictedTypes.Count -gt 1) {
            $restrictedTypes = @($restrictedTypes[0])
        }

        if ($restrictedTypes.Count -lt $directoryTypesToRun.Count) {
            $skippedTypes = @($directoryTypesToRun | Where-Object { $_ -notin $restrictedTypes })
            if (Test-ScenarioIsDirectoryAgnostic -ScenarioNumber $scenarioNumber) {
                Write-Host "${YELLOW}This scenario does not use a directory; running only the $($restrictedTypes[0]) leg.${NC}"
            }
            else {
                Write-Host "${YELLOW}This scenario supports $($restrictedTypes -join ', ') only; skipping the $($skippedTypes -join ', ') leg(s).${NC}"
            }
            $directoryTypesToRun = $restrictedTypes
        }
    }

    # Build common parameters to pass through (excluding DirectoryType and Template)
    $passThruParams = @{}
    if ($Scenario)   { $passThruParams.Scenario = $Scenario }
    if ($Step -ne "All") { $passThruParams.Step = $Step }
    if ($PSBoundParameters.ContainsKey('ExportConcurrency'))    { $passThruParams.ExportConcurrency = $ExportConcurrency }
    if ($PSBoundParameters.ContainsKey('MaxExportParallelism')) { $passThruParams.MaxExportParallelism = $MaxExportParallelism }
    if ($TimeoutSeconds -ne 180)                                { $passThruParams.TimeoutSeconds = $TimeoutSeconds }
    if ($CaptureMetrics)                                        { $passThruParams.CaptureMetrics = $true }
    if ($IgnoreSnapshots)                                       { $passThruParams.IgnoreSnapshots = $true }
    if ($LogLevel)                                              { $passThruParams.LogLevel = $LogLevel }
    if ($DisableChangeTracking)                                 { $passThruParams.DisableChangeTracking = $true }
    if ($ContinueOnFailure)                                     { $passThruParams.ContinueOnFailure = $true }

    # Resolve per-directory-type templates. -TemplateSambaAD/-TemplateOpenLDAP/
    # -TemplateDirectoryServer389 override the base -Template for the respective directory type.
    $templateForSambaAD  = if ($TemplateSambaAD)  { $TemplateSambaAD }  else { $Template }
    $templateForOpenLDAP = if ($TemplateOpenLDAP) { $TemplateOpenLDAP } else { $Template }
    $templateForDirectoryServer389 = if ($TemplateDirectoryServer389) { $TemplateDirectoryServer389 } else { $Template }
    $templateForDirectoryType = @{
        SambaAD            = $templateForSambaAD
        OpenLDAP           = $templateForOpenLDAP
        DirectoryServer389 = $templateForDirectoryServer389
    }

    if ($Parallel) {
        # Side by side: one lane process per directory type, each with its own isolated stack. The
        # directory-agnostic scenarios run in the first lane only, exactly as the serial loop below does.
        $laneOutcome = Invoke-IntegrationLanes -RunnerScript $selfScript -RepoRoot $repoRoot -ScriptRoot $scriptRoot `
            -DirectoryTypes $directoryTypesToRun -TemplateForDirectoryType $templateForDirectoryType `
            -PassThruParams $passThruParams -Scenario $Scenario -LogLevel $LogLevel

        # Host-wide clean-up runs once, here, after every lane has finished: inside a lane it could
        # remove an image another lane is about to start a container from.
        Write-Host ""
        Write-Host "${GRAY}Pruning unused images and build cache (preserving snapshots)...${NC}"
        Invoke-ImagePrunePreservingSnapshots | Out-Null
        docker builder prune -af 2>&1 | Out-Null

        exit $laneOutcome.ExitCode
    }

    $allStart = Get-Date
    $allResults = @()
    $anyFailed = $false

    Write-Host ""
    Write-Host "${CYAN}$("=" * 65)${NC}"
    Write-Host "${CYAN}  JIM Integration Tests — All Directory Types${NC}"
    Write-Host "${CYAN}$("=" * 65)${NC}"
    Write-Host ""
    Write-Host "${GRAY}Scenario:  ${CYAN}$($Scenario ?? 'All')${NC}"
    $distinctTemplates = @($directoryTypesToRun | ForEach-Object { $templateForDirectoryType[$_] } | Sort-Object -Unique)
    if ($distinctTemplates.Count -eq 1) {
        Write-Host "${GRAY}Template:  ${CYAN}$($distinctTemplates[0])${NC}"
    } else {
        $templateSummary = ($directoryTypesToRun | ForEach-Object { "$_=$($templateForDirectoryType[$_])" }) -join ', '
        Write-Host "${GRAY}Template:  ${CYAN}$templateSummary${NC}"
    }
    Write-Host "${GRAY}Directory: ${CYAN}$($directoryTypesToRun -join ' → ')${NC}"
    Write-Host ""

    foreach ($dt in $directoryTypesToRun) {
        $dtStart = Get-Date

        # Select the template for this directory type
        $dtTemplate = $templateForDirectoryType[$dt]

        # For a full "-Scenario All" sweep, every leg after the first is told to skip
        # directory-agnostic scenarios (011, 015, 016): they don't use a directory, so the first
        # leg's run of them already covers every leg. A single-scenario run never sets this; the
        # restriction above has already reduced $directoryTypesToRun to one entry for those.
        $dtParams = $passThruParams.Clone()
        if ($Scenario -eq "All" -and $dt -ne $directoryTypesToRun[0]) {
            $dtParams.SkipDirectoryAgnosticScenarios = $true
        }

        Write-Host ""
        Write-Host "${CYAN}$("=" * 65)${NC}"
        Write-Host "${CYAN}  Directory Type: $dt (Template: $dtTemplate)${NC}"
        Write-Host "${CYAN}$("=" * 65)${NC}"
        Write-Host ""

        & $selfScript @dtParams -DirectoryType $dt -Template $dtTemplate
        $dtExitCode = $LASTEXITCODE
        $dtDuration = (Get-Date) - $dtStart

        $dtPassed = ($dtExitCode -eq 0)
        $dtStatus = if ($dtPassed) { "${GREEN}PASSED${NC}" } else { "${RED}FAILED (exit code $dtExitCode)${NC}" }

        Write-Host ""
        Write-Host "  $dt Result: $dtStatus  Duration: $($dtDuration.ToString('hh\:mm\:ss'))"

        $allResults += @{
            DirectoryType   = $dt
            Success         = $dtPassed
            ExitCode        = $dtExitCode
            Duration        = $dtDuration.ToString('hh\:mm\:ss')
            DurationSeconds = $dtDuration.TotalSeconds
        }
        if (-not $dtPassed) {
            $anyFailed = $true

            # Fail-fast: don't run the next directory type when one has already failed.
            if (-not $ContinueOnFailure) {
                Write-Host ""
                Write-Host "${RED}Aborting remaining directory types after '$dt' failure (fail-fast default).${NC}"
                Write-Host "${GRAY}Pass -ContinueOnFailure to run all directory types regardless.${NC}"
                Write-Host ""
                break
            }
        }
    }

    # Print summary. Wrap with @(...) so Where-Object returning $null (zero matches)
    # or a single hashtable (unwrapped on exactly one match) doesn't trip Set-StrictMode.
    $allDuration = (Get-Date) - $allStart
    $passCount = @($allResults | Where-Object { $_.Success }).Count

    Write-Host ""
    Write-Host "${CYAN}$("=" * 65)${NC}"
    Write-Host "${CYAN}  All Directory Types — Summary${NC}"
    Write-Host "${CYAN}$("=" * 65)${NC}"
    Write-Host ""

    foreach ($r in $allResults) {
        $icon = if ($r.Success) { "${GREEN}PASS${NC}" } else { "${RED}FAIL${NC}" }
        Write-Host ("  [{0}]  {1,-20} {2}" -f $icon, $r.DirectoryType, $r.Duration)
    }

    Write-Host ""
    Write-Host "${CYAN}Total Duration: ${NC}$($allDuration.ToString('hh\:mm\:ss'))"
    Write-Host "${CYAN}Passed: ${NC}$passCount / $($allResults.Count)    ${CYAN}Failed: ${NC}$($allResults.Count - $passCount) / $($allResults.Count)"
    Write-Host ""

    # Re-run Command
    Write-Host "${CYAN}Re-run Command:${NC}"
    Write-Host ""
    $rerunParts = @("jim-reset && pwsh ./test/integration/Run-IntegrationTests.ps1")
    $rerunParts += "-Scenario `"$($Scenario ?? 'All')`""
    $rerunParts += "-Template $Template"
    if ($Step -ne "All") { $rerunParts += "-Step $Step" }
    $rerunParts += "-DirectoryType All"
    if ($LogLevel) { $rerunParts += "-LogLevel $LogLevel" }
    if ($DisableChangeTracking) { $rerunParts += "-DisableChangeTracking" }
    if ($PSBoundParameters.ContainsKey('ExportConcurrency')) { $rerunParts += "-ExportConcurrency $ExportConcurrency" }
    if ($PSBoundParameters.ContainsKey('MaxExportParallelism')) { $rerunParts += "-MaxExportParallelism $MaxExportParallelism" }
    if ($TimeoutSeconds -ne 180) { $rerunParts += "-TimeoutSeconds $TimeoutSeconds" }
    if ($CaptureMetrics) { $rerunParts += "-CaptureMetrics" }
    if ($IgnoreSnapshots) { $rerunParts += "-IgnoreSnapshots" }
    Write-Host "  $($rerunParts -join ' ')"
    Write-Host ""

    if ($anyFailed) {
        Write-Host "${RED}One or more directory types failed.${NC}"
        exit 1
    }
    else {
        Write-Host "${GREEN}All directory types passed.${NC}"
        exit 0
    }
}

# ---------------------------------------------------------------------------
# Handle "-Scenario All": run every implemented scenario sequentially
# ---------------------------------------------------------------------------

# ============================================================================
# Active Directory lab (-DirectoryType ActiveDirectory)
# ============================================================================
# The lab is Hyper-V virtual machines, so the reset is a checkpoint revert over the control plane rather than
# a container recreation. The decisions (which machines, which checkpoint, whether to populate) are the
# tested functions in utils/ActiveDirectoryLab-Helpers.ps1; these are the runner's thin, impure wrappers.

function Wait-JimWebApiHealthy {
    # Polls /api/v1/health until it answers 200 or the time is up; true when it did. For a wait after jim.web is
    # recreated part-way through setup (Step 4e); the first wait (Step 4) is written out where it runs.
    param(
        [Parameter(Mandatory=$true)][string]$Url,
        [Parameter(Mandatory=$true)][int]$TimeoutSeconds
    )

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            if ((Invoke-WebRequest -Uri "$Url/api/v1/health" -Method GET -TimeoutSec 5 -ErrorAction Stop).StatusCode -eq 200) { return $true }
        }
        catch {
            Write-Verbose "JIM Web API not ready yet: $($_.Exception.Message)"
        }
        Start-Sleep -Seconds 3
    }
    return $false
}

function Get-ActiveDirectoryLabRunContext {
    # The configs of the lab machines a scenario uses, and their state from the control plane. Throws, naming
    # the variable, when a JIM_AD_LAB_* variable the scenario needs is missing, and, naming the machine, when
    # its baseline checkpoint is.
    param([AllowNull()][Nullable[int]]$ScenarioNumber)

    $configs = @{}
    foreach ($instance in (Get-ActiveDirectoryLabInstance -ScenarioNumber $ScenarioNumber)) {
        $configs[$instance] = if ($instance -eq 'AdfsPrimary') {
            Get-ActiveDirectoryLabFederationConfig
        }
        elseif ($instance -like 'Exchange*') {
            Get-ActiveDirectoryLabExchangeConfig -Instance $instance
        }
        else {
            Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance $instance
        }
    }
    return @{ Configs = $configs; States = (Get-ActiveDirectoryLabState -DirectoryConfig $configs) }
}

function Invoke-ActiveDirectoryLabReset {
    # Reverts every lab machine in the context to the checkpoint chosen for it and returns the plan (which
    # says which of them still need populating). The LDAPS bind and clock check are Invoke-ActiveDirectoryLabReady.
    param(
        [hashtable]$Context,
        [AllowNull()][Nullable[int]]$ScenarioNumber,
        [string]$Template
    )

    # Make room first: stop the heavy machines this scenario does not use (the Exchange servers, and for a scenario
    # using both of them, dc-target and the AD FS server). Decided from the scenario alone, so a run that crashed
    # with an Exchange server up cannot starve this one.
    $stoppable = @{}
    foreach ($stoppableInstance in 'Target', 'AdfsPrimary', 'ExchangePrimary', 'ExchangeSource') {
        $stoppable[$stoppableInstance] = Get-ActiveDirectoryLabVmName -Instance $stoppableInstance
    }
    $powerPlan = @(Get-ActiveDirectoryLabPowerPlan -Instance @($Context.Configs.Keys) -VmName $stoppable)
    Invoke-ActiveDirectoryLabPowerPlan -VmName $powerPlan

    $populateHash = Get-ActiveDirectoryLabPopulateHash -ScriptRoot $scriptRoot
    $plan = Get-ActiveDirectoryLabRestorePlan -State $Context.States -ScenarioNumber $ScenarioNumber -Template $Template -Hash $populateHash
    Invoke-ActiveDirectoryLabRestore -Plan $plan
    return $plan
}

function Invoke-ActiveDirectoryLabToolbox {
    # Starts or stops the LDAP toolbox container (compose profile ad-lab). Stop leaves the stopped container
    # in place on purpose: the end-of-run image prune keeps the image of any existing container, so the next
    # run does not rebuild it from nothing.
    param([ValidateSet("Up", "Stop")][string]$Action)

    if ($Action -eq "Up") {
        # The certificates folder is bind-mounted into the toolbox; create it first, or Docker creates it as root.
        New-Item -ItemType Directory -Path (Join-Path $scriptRoot "ad-lab-certs") -Force | Out-Null
        # Built once per run, with the JIM images: the lab runner keeps its images between runs, so without a build a
        # change to the toolbox's Dockerfile (kpasswd, #2286) would never reach the image. The scenarios after the
        # first arrive with -SkipBuild and reuse it. It used to be rebuilt before every scenario; cached that cost
        # about 25 seconds each, and when the cache missed, every scenario repeated the apt and PowerShell downloads
        # (nightly 45144900858 lost about 75 minutes that way and ran out of time). The output is shown so a slow
        # build can be diagnosed from the log. Under -SkipBuild, "up" still builds the image if it does not exist.
        if (-not $SkipBuild) {
            $buildStart = Get-Date
            $buildResult = docker compose @script:IntegrationComposeArgs --profile ad-lab build ldap-toolbox 2>&1
            $buildExit = $LASTEXITCODE
            Write-Host "${GRAY}$($buildResult | Out-String)${NC}"
            if ($buildExit -ne 0) {
                throw "Could not build the LDAP toolbox (jim-ldap-toolbox): $($buildResult | Out-String)"
            }
            Write-Host ("${GRAY}  LDAP toolbox image built in {0:N0}s${NC}" -f ((Get-Date) - $buildStart).TotalSeconds)
        }
        $toolboxResult = docker compose @script:IntegrationComposeArgs --profile ad-lab up -d ldap-toolbox 2>&1
    }
    else {
        $toolboxResult = docker compose @script:IntegrationComposeArgs --profile ad-lab stop ldap-toolbox 2>&1
    }
    if ($LASTEXITCODE -ne 0) {
        throw "Could not $($Action.ToLower()) the LDAP toolbox (jim-ldap-toolbox): $($toolboxResult | Out-String)"
    }
}

function Invoke-ActiveDirectoryLabReady {
    # Waits for every lab machine in the configs to accept an LDAPS bind as svc-jim with its clock within 5
    # seconds of this machine's. The first poll of each also fetches its LDAPS certificate for the toolbox,
    # before anything needs to verify it. A revert plus boot can outlast the runner's 180 second default, so
    # the wait is never shorter than 300.
    param(
        [hashtable]$Configs,
        [int]$TimeoutSeconds
    )

    foreach ($instance in @("Primary", "Source", "Target")) {
        if (-not $Configs.ContainsKey($instance)) { continue }
        & "$scriptRoot/Wait-ActiveDirectoryReady.ps1" -DirectoryConfig $Configs[$instance] -TimeoutSeconds ([Math]::Max($TimeoutSeconds, 300))
        if ($LASTEXITCODE -ne 0) {
            Write-Failure "Active Directory ($($Configs[$instance].VmName)) did not become ready in time"
            return $false
        }
    }

    # The AD FS server, for the scenarios that sign in through it: its discovery document, verified against its
    # own certificate and service name. AD FS is a delayed-start service, a couple of minutes after the machine
    # answers, so the wait is never shorter than 600.
    if ($Configs.ContainsKey("AdfsPrimary")) {
        if (-not (Wait-ActiveDirectoryLabFederationReady -FederationConfig $Configs["AdfsPrimary"] -TimeoutSeconds ([Math]::Max($TimeoutSeconds, 600)))) {
            Write-Failure "The AD FS server ($($Configs["AdfsPrimary"].VmName)) did not become ready in time"
            return $false
        }
    }
    return $true
}

# Lightweight reset: stop JIM containers, remove JIM DB volume, clean Samba AD
# OUs, generate a new API key, and restart JIM — without rebuilding images.
# For an Active Directory run the directory step is skipped: each child scenario reverts the lab itself.
function Reset-JIMForNextScenario {
    param(
        [string]$RepoRoot,
        [string]$ScriptRoot,
        [int]$TimeoutSeconds = 180
    )

    Write-Host ""
    Write-Host "${BLUE}--- Lightweight Reset ---${NC}"

    # 0. Empty the shared File Connector volume in place. See Clear-ConnectorFilesVolume
    # for the full rationale; briefly, `docker compose down -v` below can't remove
    # jim-connector-files-volume while Samba AD / OpenLDAP keep it pinned.
    Clear-ConnectorFilesVolume

    # 1. Stop JIM containers (keep Samba AD running)
    Write-Host "${GRAY}  Stopping JIM containers...${NC}"
    $downOutput = docker compose @script:JimComposeArgs --profile with-db down -v 2>&1
    # The directory containers stay up across scenarios and hold this lane's network and connector files
    # volume, so `down -v` can never remove those two; step 0 has emptied (and checked) the volume, and the
    # network is reused as it is. Anything else still in use is held from outside the integration stack, so
    # say which (#2056).
    $unexpectedInUse = @(Get-UnexpectedComposeResourcesInUse -DownOutput $downOutput -ExpectedInUse @($script:Lane.Network, $script:Lane.ConnectorFilesVolume))
    if ($unexpectedInUse.Count -gt 0) {
        Write-Host "${YELLOW}  Warning: still in use after the reset, held by something outside the integration stack:${NC}"
        foreach ($line in $unexpectedInUse) {
            Write-Host "${YELLOW}    $line${NC}"
        }
    }

    # 2. Remove JIM database volume (ensures clean schema + data)
    Write-Host "${GRAY}  Removing JIM database volume...${NC}"
    docker volume rm $script:Lane.DbVolume 2>&1 | Out-Null

    # 3. Active Directory lab: nothing to do here. No container runs, and every scenario in a sweep is a child
    # process whose own Step 1 reverts the domain controllers it uses, Step 3 starts the toolbox and Step 4 waits
    # for readiness, so a revert here would only be a second, wasted one.
    # The Samba AD data cleaning below is unchanged and deliberately not re-indented (diff hygiene); it is
    # skipped for an Active Directory run.
    if ($DirectoryType -ne "ActiveDirectory") {
    # 3. Clean Samba AD test data (delete OUs with --force-subtree-delete; much faster than container restart)
    # A -Parallel lane for another directory type must never reach into the Samba AD lane's containers.
    if (-not $script:Lane.Active -or $script:Lane.Name -eq "SambaAD") {
    Write-Host "${GRAY}  Cleaning Samba AD test data...${NC}"

    # Primary (panoply.local) — used by Scenarios 001, 004, 005, 006
    foreach ($ou in @("OU=Corp,DC=panoply,DC=local", "OU=TestUsers,DC=panoply,DC=local", "OU=TestGroups,DC=panoply,DC=local")) {
        docker exec samba-ad-primary samba-tool ou delete $ou --force-subtree-delete 2>&1 | Out-Null
    }
    # Legacy department OUs from Populate-SambaAD.ps1
    foreach ($dept in @("Marketing", "Operations", "Finance", "Sales", "Human Resources", "Procurement", "Information Technology", "Research & Development", "Executive", "Legal", "Facilities", "Catering")) {
        docker exec samba-ad-primary samba-tool ou delete "OU=$dept,DC=panoply,DC=local" --force-subtree-delete 2>&1 | Out-Null
    }
    # Scenario 023's probe steps: the brownfield account's out-of-scope OU and the restricted bind account
    docker exec samba-ad-primary samba-tool ou delete "OU=Legacy,DC=panoply,DC=local" --force-subtree-delete 2>&1 | Out-Null
    docker exec samba-ad-primary samba-tool user delete svc-jim-restricted 2>&1 | Out-Null

    # Source (resurgam.local) — used by Scenarios 002, 008
    $sourceRunning = docker ps --filter "name=samba-ad-source" --format '{{.Names}}' 2>$null
    if ($sourceRunning) {
        foreach ($ou in @("OU=TestUsers,DC=resurgam,DC=local", "OU=Corp,DC=resurgam,DC=local")) {
            docker exec samba-ad-source samba-tool ou delete $ou --force-subtree-delete 2>&1 | Out-Null
        }
    }

    # Target (gentian.local) — used by Scenarios 002, 008
    $targetRunning = docker ps --filter "name=samba-ad-target" --format '{{.Names}}' 2>$null
    if ($targetRunning) {
        foreach ($ou in @("OU=TestUsers,DC=gentian,DC=local", "OU=CorpManaged,DC=gentian,DC=local")) {
            docker exec samba-ad-target samba-tool ou delete $ou --force-subtree-delete 2>&1 | Out-Null
        }
    }
    } # end: Samba AD clean-up (a lane other than Samba AD has no Samba containers to clean)
    } # end: not an Active Directory run (Samba AD data cleaning)

    # 3b. No OpenLDAP cleanup is needed here, and none belongs here. The same holds for 389 Directory
    # Server: Step 1 force-removes dirsrv-primary and its jim-integration-dirsrv-primary-data volume,
    # so the directory is recreated from the base image and populated afresh at every scenario.
    #
    # An earlier version of this reset purged ou=People / ou=Groups in both OpenLDAP suffixes with
    # `ldapdelete -r`, on the belief that the openldap-primary data volume survives between scenarios
    # and that the purge was the only thing cleaning it. It is not. An "-Scenario All" sweep re-invokes
    # this script once per scenario (see the loop below), passing only -SkipBuild and never -SkipReset,
    # so every scenario runs Step 1 in full: Step 1 takes the integration compose project down with -v,
    # force-removes openldap-primary by name, and removes every volume matching 'jim-integration',
    # which includes jim-integration-openldap-primary-data. The container and its directory are
    # recreated from the base (or per-scenario snapshot) image at the start of every scenario.
    #
    # The purge deleted one entry at a time over LDAP, so it cost O(entries): ~15 minutes at
    # Scale100k50Groups, spent cleaning state that the next scenario's Step 1 destroyed seconds later.
    # See #961, which records the runtime proof: 250 marker entries injected into each suffix were gone
    # before the next scenario's first import, with no purge in between.
    #
    # If a scenario ever appears to inherit an earlier scenario's OpenLDAP objects, the cause is not a
    # missing purge here. Check the snapshot image environment variables instead; a leaked
    # $env:OPENLDAP_IMAGE_PRIMARY once initialised a fresh volume from a populated snapshot image,
    # which is what the explicit clearing further down guards against.

    # 4. Generate new API key and update .env
    Write-Host "${GRAY}  Generating new API key...${NC}"
    $randomBytes = New-Object byte[] 32
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $rng.GetBytes($randomBytes)
    $randomString = [Convert]::ToBase64String($randomBytes).Replace("+", "").Replace("/", "").Replace("=", "")
    $newApiKey = "jim_ak_$randomString"

    if ($script:Lane.Active) {
        # A lane never writes the shared .env (three lanes would race on it). Compose prefers the process
        # environment over .env when interpolating JIM_INFRASTRUCTURE_API_KEY, so the lane's own key reaches
        # its own JIM from here, and the scenario receives it as -ApiKey.
        $env:JIM_INFRASTRUCTURE_API_KEY = $newApiKey
    }
    else {
        $envFilePath = Join-Path $RepoRoot ".env"
        $envContent = Get-Content $envFilePath -Raw
        if ($null -eq $envContent) { $envContent = "" }
        if ($envContent -match "JIM_INFRASTRUCTURE_API_KEY=") {
            # Strip any leading comment marker (# ) so a commented-out line becomes active
            $envContent = $envContent -replace "(?m)^#\s*JIM_INFRASTRUCTURE_API_KEY=.*", "JIM_INFRASTRUCTURE_API_KEY=$newApiKey"
            $envContent = $envContent -replace "(?m)^JIM_INFRASTRUCTURE_API_KEY=.*", "JIM_INFRASTRUCTURE_API_KEY=$newApiKey"
        } else {
            $newLine = if ($envContent.EndsWith("`n")) { "" } else { "`n" }
            $envContent = $envContent + $newLine + "JIM_INFRASTRUCTURE_API_KEY=$newApiKey`n"
    }
        $envContent | Set-Content $envFilePath -NoNewline

        $keyFilePath = Join-Path $ScriptRoot ".api-key"
        $newApiKey | Out-File -FilePath $keyFilePath -NoNewline -Encoding UTF8
    }

    # 5. Pre-create the worker log bind-mount directory so Docker doesn't create it as root
    # (see utils/Initialize-WorkerLogDirectories.ps1 and docker-compose.override.yml).
    Initialize-WorkerLogDirectories -LogDirectory (Join-Path $ScriptRoot "results" "logs") -WorkerDirectoryName $script:Lane.WorkerLogDirectoryName

    # 6. Restart JIM containers
    Write-Host "${GRAY}  Starting JIM containers...${NC}"
    docker compose @script:JimComposeArgs --profile with-db up -d 2>&1 | Out-Null

    # 7. Wait for JIM API health check
    Write-Host "${GRAY}  Waiting for JIM API...${NC}"
    $jimApiReady = $false
    $jimApiElapsed = 0
    $jimApiUrl = "$($script:Lane.JimUrl)/api/v1/health"
    while (-not $jimApiReady -and $jimApiElapsed -lt $TimeoutSeconds) {
        try {
            $healthResponse = Invoke-WebRequest -Uri $jimApiUrl -Method GET -TimeoutSec 5 -ErrorAction SilentlyContinue
            if ($healthResponse.StatusCode -eq 200) { $jimApiReady = $true }
        } catch { }
        if (-not $jimApiReady) {
            Start-Sleep -Seconds 3
            $jimApiElapsed += 3
        }
    }

    if (-not $jimApiReady) {
        Write-Host "  ${RED}JIM API did not become ready within ${TimeoutSeconds}s${NC}"
        $script:ResetSuccess = $false
        return
    }

    Write-Host "  ${GREEN}Lightweight reset complete${NC}"
    Write-Host ""
    $script:ResetSuccess = $true
}

if ($Scenario -eq "All") {

    # Incompatible with -SetupOnly
    if ($SetupOnly) {
        Write-Host "${RED}ERROR: -SetupOnly cannot be combined with -Scenario All${NC}"
        exit 1
    }

    # Discover scenario scripts in numeric order (same ordering as the interactive menu) and filter
    # out stubs.
    $scenariosPath = Join-Path $scriptRoot "scenarios"
    $scenarioFiles = Get-ScenarioInvokeScriptsSorted -ScenariosPath $scenariosPath
    $implementedScenarios = @()

    foreach ($file in $scenarioFiles) {
        $fileContent = Get-Content $file.FullName -Raw
        if ($fileContent -match 'Write-Host\s+"[\s]*NOT YET IMPLEMENTED[\s]*"') {
            continue
        }
        $implementedScenarios += ($file.BaseName -replace '^Invoke-', '')
    }

    # Skip scenarios whose supported directory types (Get-ScenarioSupportedDirectoryTypes) do not include
    # this sweep's directory type (14, 19 and 22 are OpenLDAP only; 17 is Samba AD and the Active
    # Directory lab only; 23 supports OpenLDAP, Samba AD and the lab only; 24 and 25 run on the lab only)
    # rather than recording a guaranteed failure. Scenario 020 runs on every directory: OpenLDAP's
    # RFC 3062 Password Modify path works over plain LDAP against the test container (no TLS required
    # there), verified end to end (#1697); its parked-change retry test also runs on OpenLDAP now that
    # the lab's ppolicy overlay genuinely refuses an under-length password there. 389 Directory Server
    # is the same family as OpenLDAP for this purpose. See Get-ScenarioDirectoryTypes.ps1 for the full
    # per-scenario reasoning, including why 23 is skipped here too (it used to slip through and fail
    # on the 389 Directory Server pass). One rule for every directory type: the Active Directory lab
    # is a column of that table, so an ActiveDirectory sweep is judged by its own column, and
    # -DirectoryType All (which runs the three container types) never runs 24 and 25.
    $unsupportedOnThisDirectory = @($implementedScenarios | Where-Object {
        $DirectoryType -notin (Get-ScenarioSupportedDirectoryTypes -ScenarioNumber (Get-IntegrationScenarioNumber -Scenario $_))
    })
    if ($unsupportedOnThisDirectory.Count -gt 0) {
        Write-Host "${YELLOW}Skipping scenario(s) not supported on ${DirectoryType}: $($unsupportedOnThisDirectory -join ', ')${NC}"
        $implementedScenarios = @($implementedScenarios | Where-Object { $_ -notin $unsupportedOnThisDirectory })
    }

    # A scenario the lab workflow runs in a step of its own, and reports as a status of its own, is not run by the
    # sweep too (Test-ScenarioRunsOnItsOwn: Scenario 031, the AD FS sign-in checks, reported as jim-ad-lab-adfs).
    $runOnItsOwn = @($implementedScenarios | Where-Object { Test-ScenarioRunsOnItsOwn -ScenarioNumber (Get-IntegrationScenarioNumber -Scenario $_) })
    if ($runOnItsOwn.Count -gt 0) {
        Write-Host "${YELLOW}Leaving out scenario(s) run on their own: $($runOnItsOwn -join ', ')${NC}"
        $implementedScenarios = @($implementedScenarios | Where-Object { $_ -notin $runOnItsOwn })
    }

    # Directory-agnostic scenarios (011, 015, 016) don't use a directory at all. A -DirectoryType
    # All run sets -SkipDirectoryAgnosticScenarios on every leg after the first so they run once
    # rather than once per directory type with identical results each time; a plain -Scenario All
    # sweep against a single directory type never sets it, so it still covers them.
    if ($SkipDirectoryAgnosticScenarios) {
        $directoryAgnostic = @($implementedScenarios | Where-Object { Test-ScenarioIsDirectoryAgnostic -ScenarioNumber (Get-IntegrationScenarioNumber -Scenario $_) })
        if ($directoryAgnostic.Count -gt 0) {
            Write-Host "${YELLOW}Skipping directory-agnostic scenario(s) already run on an earlier directory type: $($directoryAgnostic -join ', ')${NC}"
            $implementedScenarios = @($implementedScenarios | Where-Object { $_ -notin $directoryAgnostic })
        }
    }

    if ($implementedScenarios.Count -eq 0) {
        Write-Host "${RED}ERROR: No implemented scenarios found in $scenariosPath${NC}"
        exit 1
    }

    # Display plan
    Write-Host ""
    Write-Host "${CYAN}$("=" * 65)${NC}"
    Write-Host "${CYAN}  JIM Integration Test Runner — Full Regression${NC}"
    Write-Host "${CYAN}$("=" * 65)${NC}"
    Write-Host ""
    Write-Host "${GRAY}Template:  ${CYAN}$Template${NC}  ${GRAY}(used by template-relevant scenarios; others use Nano)${NC}"
    Write-Host "${GRAY}Directory: ${CYAN}$DirectoryType${NC}"
    Write-Host ""
    Write-Host "${GRAY}Scenarios to run ($($implementedScenarios.Count)):${NC}"
    foreach ($s in $implementedScenarios) {
        $templateNote = if (Test-TemplateRelevant -ScenarioName $s) { $Template } else { "Nano (fixed data)" }
        Write-Host "  ${CYAN}$s${NC}  ${GRAY}[$templateNote]${NC}"
    }
    Write-Host ""

    # Active Directory lab: record the domain controllers' operating system builds with the results (the lab is
    # patched by rebuild, so which build a result came from is part of what it means). Best effort here: a
    # lab that cannot be asked fails the first scenario's Step 0 with the real cause, and that is the failure
    # that matters.
    $adLabGuestBuilds = $null
    if ($DirectoryType -eq "ActiveDirectory") {
        try {
            # The domain controllers only: the report is about their builds, and Get-DirectoryConfig knows no other
            # instance (asking it for AdfsPrimary threw, which lost the whole report whenever Scenario 030 was in the sweep).
            $adSweepInstances = @($implementedScenarios | ForEach-Object { Get-ActiveDirectoryLabInstance -ScenarioNumber (Get-IntegrationScenarioNumber -Scenario $_) } |
                    Where-Object { Test-ActiveDirectoryLabDomainController -Instance $_ } | Sort-Object -Unique)
            $adSweepConfigs = @{}
            foreach ($adSweepInstance in $adSweepInstances) {
                $adSweepConfigs[$adSweepInstance] = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance $adSweepInstance
            }
            $adLabGuestBuilds = Get-ActiveDirectoryLabGuestBuild -State (Get-ActiveDirectoryLabState -DirectoryConfig $adSweepConfigs)
            Write-ActiveDirectoryLabLine "${GRAY}Domain controller builds: ${CYAN}$(Format-ActiveDirectoryLabGuestBuild -GuestBuilds $adLabGuestBuilds)${NC}"
            Write-ActiveDirectoryLabLine ""
        }
        catch {
            Write-ActiveDirectoryLabLine "${YELLOW}Could not read the domain controller builds for the report: $($_.Exception.Message)${NC}"
            Write-ActiveDirectoryLabLine ""
        }
    }

    # Build common parameters — Template is overridden per-scenario inside Invoke-SingleScenario
    $commonParams = @{ DirectoryType = $DirectoryType }
    if ($Template)   { $commonParams.Template = $Template }
    if ($Step)       { $commonParams.Step = $Step }
    if ($PSBoundParameters.ContainsKey('ExportConcurrency'))    { $commonParams.ExportConcurrency = $ExportConcurrency }
    if ($PSBoundParameters.ContainsKey('MaxExportParallelism')) { $commonParams.MaxExportParallelism = $MaxExportParallelism }
    if ($TimeoutSeconds -ne 180)                                { $commonParams.TimeoutSeconds = $TimeoutSeconds }
    if ($CaptureMetrics)                                        { $commonParams.CaptureMetrics = $true }
    if ($LogLevel)                                              { $commonParams.LogLevel = $LogLevel }
    if ($DisableChangeTracking)                                 { $commonParams.DisableChangeTracking = $true }

    # Run each scenario, collecting results
    $results = @()
    $allStart = Get-Date
    $selfScript = Join-Path $scriptRoot "Run-IntegrationTests.ps1"
    $anyFailed = $false
    $regressionTimings = @{}

    for ($i = 0; $i -lt $implementedScenarios.Count; $i++) {
        $scenarioName = $implementedScenarios[$i]

        # First scenario: full build + reset. Subsequent scenarios: lightweight reset + skip build.
        if ($i -gt 0) {
            $resetStart = Get-Date
            Reset-JIMForNextScenario -RepoRoot $repoRoot -ScriptRoot $scriptRoot -TimeoutSeconds $TimeoutSeconds
            $regressionTimings["Reset before $scenarioName"] = ((Get-Date) - $resetStart).TotalSeconds
            if (-not $script:ResetSuccess) {
                Write-Host "${RED}Lightweight reset failed before $scenarioName — skipping${NC}"
                $results += @{
                    Name            = $scenarioName
                    Success         = $false
                    ExitCode        = 1
                    Duration        = "00:00:00"
                    DurationSeconds = 0
                }
                $anyFailed = $true
                continue
            }
        }

        $index = $i + 1
        Write-Host ""
        Write-Host "${CYAN}$("=" * 65)${NC}"
        Write-Host "${CYAN}  [$index/$($implementedScenarios.Count)] $scenarioName${NC}"
        Write-Host "${CYAN}$("=" * 65)${NC}"
        Write-Host ""

        $scenarioStart = Get-Date

        # Build per-scenario params — override Template to Nano for template-irrelevant scenarios
        $scenarioParams = @{ Scenario = $scenarioName } + $commonParams
        if (-not (Test-TemplateRelevant -ScenarioName $scenarioName)) {
            $scenarioParams.Template = "Nano"
        }
        # A -Parallel lane arrives with -SkipBuild because the parent built the images once for every lane.
        if ($i -gt 0 -or $SkipBuild) {
            $scenarioParams.SkipBuild = $true
        }

        $scenarioError = $null
        try {
            & $selfScript @scenarioParams
            $exitCode = $LASTEXITCODE
        }
        catch {
            # The child invocation threw an unhandled exception. Record the failure
            # in $results so the regression summary below still runs, rather than
            # letting the exception propagate and kill the whole loop.
            $scenarioError = $_
            $exitCode = 1
            Write-Host ""
            Write-Host "${RED}  ✗ Scenario invocation raised an exception:${NC}"
            Write-Host "${RED}    $($_.Exception.Message)${NC}"
            Write-Host ""
        }
        $scenarioDuration = (Get-Date) - $scenarioStart

        $passed = ($exitCode -eq 0)
        $status = if ($passed) { "${GREEN}PASSED${NC}" } else { "${RED}FAILED (exit code $exitCode)${NC}" }
        Write-Host ""
        Write-Host "  Result: $status  Duration: $($scenarioDuration.ToString('hh\:mm\:ss'))"
        Write-Host ""

        $results += @{
            Name            = $scenarioName
            Success         = $passed
            ExitCode        = $exitCode
            Duration        = $scenarioDuration.ToString('hh\:mm\:ss')
            DurationSeconds = $scenarioDuration.TotalSeconds
            Error           = if ($scenarioError) { $scenarioError.Exception.Message } else { $null }
            Skipped         = $false
        }
        $regressionTimings[$scenarioName] = $scenarioDuration.TotalSeconds
        if (-not $passed) {
            $anyFailed = $true

            # Fail-fast (default): abort the regression the moment one scenario fails.
            # Record the remaining scenarios as skipped so the summary is honest about
            # what ran vs what was intentionally not run. Pass -ContinueOnFailure to
            # run every scenario regardless, which is useful when diagnosing whether
            # a regression is localised or widespread.
            if (-not $ContinueOnFailure) {
                Write-Host ""
                Write-Host "${RED}Aborting regression after failure of '$scenarioName' (fail-fast default).${NC}"
                Write-Host "${GRAY}Pass -ContinueOnFailure to run remaining scenarios anyway.${NC}"
                Write-Host ""

                for ($j = $i + 1; $j -lt $implementedScenarios.Count; $j++) {
                    $skippedName = $implementedScenarios[$j]
                    $results += @{
                        Name            = $skippedName
                        Success         = $false
                        ExitCode        = $null
                        Duration        = "00:00:00"
                        DurationSeconds = 0
                        Error           = $null
                        Skipped         = $true
                    }
                }
                break
            }
        }

    }

    # Calculate totals. Wrap the Where-Object and the outer array with @(...) so
    # we always get an array: under Set-StrictMode, calling .Count on $null (zero
    # matches) or on a single hashtable (exactly one match, unwrapped by Where-Object)
    # either throws or returns the wrong value.
    $allDuration = (Get-Date) - $allStart
    $passCount = @($results | Where-Object { $_.Success }).Count
    $skipCount = @($results | Where-Object { $_.Skipped }).Count
    $failCount = @($results).Count - $passCount - $skipCount

    # Print summary
    Write-Host ""
    Write-Host "${CYAN}$("=" * 65)${NC}"
    Write-Host "${CYAN}  Full Regression — Summary${NC}"
    Write-Host "${CYAN}$("=" * 65)${NC}"
    Write-Host ""

    foreach ($r in $results) {
        $icon = if ($r.Skipped) {
            "${YELLOW}SKIP${NC}"
        } elseif ($r.Success) {
            "${GREEN}PASS${NC}"
        } else {
            "${RED}FAIL${NC}"
        }
        Write-Host ("  [{0}]  {1,-50} {2}" -f $icon, $r.Name, $r.Duration)
    }

    Write-Host ""
    Write-Host "${CYAN}Total Duration: ${NC}$($allDuration.ToString('hh\:mm\:ss'))"
    if ($adLabGuestBuilds) {
        Write-ActiveDirectoryLabLine "${CYAN}Domain controller builds: ${NC}$(Format-ActiveDirectoryLabGuestBuild -GuestBuilds $adLabGuestBuilds)"
    }
    $totalCount = @($results).Count
    if ($skipCount -gt 0) {
        Write-Host "${CYAN}Passed: ${NC}$passCount / $totalCount    ${CYAN}Failed: ${NC}$failCount / $totalCount    ${CYAN}Skipped (fail-fast): ${NC}$skipCount / $totalCount"
    }
    else {
        Write-Host "${CYAN}Passed: ${NC}$passCount / $totalCount    ${CYAN}Failed: ${NC}$failCount / $totalCount"
    }
    Write-Host ""

    # Write aggregated results JSON
    $resultsDir = Join-Path $scriptRoot "results"
    if (-not (Test-Path $resultsDir)) {
        New-Item -ItemType Directory -Path $resultsDir -Force | Out-Null
    }

    $regressionResults = @{
        Mode              = "FullRegression"
        DirectoryType     = $DirectoryType
        Template          = $Template
        Step              = $Step
        LogLevel          = if ($LogLevel) { $LogLevel } else { "(from .env)" }
        ChangeTracking    = if ($DisableChangeTracking) { "Disabled" } else { "Enabled" }
        ExportConcurrency = if ($PSBoundParameters.ContainsKey('ExportConcurrency')) { $ExportConcurrency } else { $null }
        StartTime         = $allStart.ToString("yyyy-MM-dd HH:mm:ss")
        Duration          = $allDuration.ToString('hh\:mm\:ss')
        OverallSuccess    = (-not $anyFailed)
        AbortedEarly      = ($skipCount -gt 0)
        ContinueOnFailure = [bool]$ContinueOnFailure
        Scenarios         = @($results | ForEach-Object {
            @{
                Name     = $_.Name
                Success  = $_.Success
                Duration = $_.Duration
                ExitCode = $_.ExitCode
                Skipped  = [bool]$_.Skipped
            }
        })
        Timings        = $regressionTimings
    }
    if ($adLabGuestBuilds) {
        # The domain controllers' guest operating system builds, by machine name (Active Directory runs only).
        $regressionResults.DomainControllerBuilds = $adLabGuestBuilds
    }

    $timestamp = (Get-Date).ToString("yyyy-MM-dd_HHmmss")
    $resultsFile = Join-Path $resultsDir "full-regression$($script:ResultNameTag)-$timestamp.json"
    $regressionResults | ConvertTo-Json -Depth 10 | Set-Content $resultsFile
    Write-Host "${GRAY}Results saved to: $resultsFile${NC}"
    Write-Host ""

    # Re-run Command
    Write-Host "${CYAN}Re-run Command:${NC}"
    Write-Host ""
    $rerunParts = @("jim-reset && pwsh ./test/integration/Run-IntegrationTests.ps1")
    $rerunParts += "-Scenario All"
    $rerunParts += "-Template $Template"
    if ($Step -ne "All") { $rerunParts += "-Step $Step" }
    $rerunParts += "-DirectoryType $DirectoryType"
    if ($LogLevel) { $rerunParts += "-LogLevel $LogLevel" }
    if ($DisableChangeTracking) { $rerunParts += "-DisableChangeTracking" }
    if ($PSBoundParameters.ContainsKey('ExportConcurrency')) { $rerunParts += "-ExportConcurrency $ExportConcurrency" }
    if ($PSBoundParameters.ContainsKey('MaxExportParallelism')) { $rerunParts += "-MaxExportParallelism $MaxExportParallelism" }
    if ($TimeoutSeconds -ne 180) { $rerunParts += "-TimeoutSeconds $TimeoutSeconds" }
    if ($CaptureMetrics) { $rerunParts += "-CaptureMetrics" }
    if ($DatabaseSetting -and $DatabaseSetting.Count -gt 0) {
        $rerunParts += "-DatabaseSetting @{ " + (($DatabaseSetting.Keys | Sort-Object | ForEach-Object { "$_ = '$($DatabaseSetting[$_])'" }) -join '; ') + " }"
    }
    if ($IgnoreSnapshots) { $rerunParts += "-IgnoreSnapshots" }
    Write-Host "  $($rerunParts -join ' ')"
    Write-Host ""

    if ($anyFailed) {
        Write-Host "${RED}One or more scenarios failed.${NC}"
        exit 1
    }
    else {
        Write-Host "${GREEN}All scenarios passed.${NC}"
        exit 0
    }
}

function Write-Banner {
    param([string]$Title)
    Write-Host ""
    Write-Host "${CYAN}$("=" * 65)${NC}"
    Write-Host "${CYAN}  $Title${NC}"
    Write-Host "${CYAN}$("=" * 65)${NC}"
}

function Write-Section {
    param([string]$Title)
    Write-Host ""
    Write-Host "${BLUE}$("-" * 65)${NC}"
    Write-Host "${BLUE}  $Title${NC}"
    Write-Host "${BLUE}$("-" * 65)${NC}"
    Write-Host ""
}

function Write-Step {
    param([string]$Message)
    Write-Host "${GRAY}$Message${NC}"
}

function Write-Success {
    param([string]$Message)
    Write-Host "  ${GREEN}$Message${NC}"
}

function Write-Failure {
    param([string]$Message)
    Write-Host "  ${RED}$Message${NC}"
}

# Not named Write-Warning: a script function of that name shadows the cmdlet for everything the runner invokes,
# scenarios and the JIM module included, turning every warning into host text that no `3>&1` or
# -WarningVariable can capture (it hid the dependent derived flow warnings Scenario 026 asserts on).
function Write-RunnerWarning {
    param([string]$Message)
    Write-Host "  ${YELLOW}$Message${NC}"
}

# Record start time
$startTime = Get-Date
$timings = @{}

Write-Banner "JIM Integration Test Runner"

$templateRelevant = Test-TemplateRelevant -ScenarioName $Scenario

# Directory family for this run. OpenLDAP and 389 Directory Server share the RFC 4512 lab shape
# (two suffixes on one container, plain LDAP, no Samba AD containers); everything below that
# branches on "Samba AD or not" keys on this rather than on the directory type's name.
$isRfcDirectoryRun = Test-IsRfcDirectory $script:DirectoryConfig

# A real Active Directory run (the Hyper-V lab) is in the Active Directory family for scenario decisions, but
# runs no Samba container, so everything below that starts, waits for or cleans a Samba container keys on
# $usesSambaContainers, not on "not an RFC directory".
$isActiveDirectoryRun = ($DirectoryType -eq "ActiveDirectory")
$usesSambaContainers = (-not $isRfcDirectoryRun) -and (-not $isActiveDirectoryRun)

# Set by the Active Directory branches of Steps 0, 1 and 4: the lab machines' configs and state, the revert plan,
# the populate hash the checkpoints are named by, and the guest builds recorded with the results.
$script:AdLabContext = $null
$script:AdLabPlan = $null
$script:AdLabGuestBuilds = $null
$script:UsingAdLabCheckpoints = $false


Write-Host "${GRAY}Configuration:${NC}"
Write-Host "  Scenario:                ${CYAN}$Scenario${NC}"
Write-Host "  Directory:               ${CYAN}$DirectoryType${NC}"
if ($script:DirectoryConfig -and $script:DirectoryConfig.JimBindDN) {
    Write-Host "  JIM Bind Identity:       ${CYAN}$($script:DirectoryConfig.JimBindDN)${NC}"
}
if ($templateRelevant) {
    Write-Host "  Template:                ${CYAN}$Template${NC}"
} else {
    Write-Host "  Template:                ${GRAY}N/A (scenario uses fixed test data)${NC}"
}
Write-Host "  Step:                    ${CYAN}$Step${NC}"
Write-Host "  Skip Reset:              ${CYAN}$SkipReset${NC}"
Write-Host "  Skip Build:              ${CYAN}$SkipBuild${NC}"
Write-Host "  Setup Only:              ${CYAN}$SetupOnly${NC}"
if ($PSBoundParameters.ContainsKey('ExportConcurrency')) {
    Write-Host "  LDAP Export Concurrency: ${CYAN}$ExportConcurrency${NC}"
} else {
    Write-Host "  LDAP Export Concurrency: ${GRAY}(JIM default: 4)${NC}"
}
if ($PSBoundParameters.ContainsKey('MaxExportParallelism')) {
    Write-Host "  Max Export Parallelism:  ${CYAN}$MaxExportParallelism${NC}"
} else {
    Write-Host "  Max Export Parallelism:  ${GRAY}(JIM default: 1)${NC}"
}
Write-Host "  Service Timeout:         ${CYAN}${TimeoutSeconds}s${NC}"
if ($LogLevel) {
    Write-Host "  Log Level:               ${CYAN}$LogLevel${NC}"
} else {
    Write-Host "  Log Level:               ${GRAY}(from .env)${NC}"
}
if ($DisableChangeTracking) {
    Write-Host "  Change Tracking:         ${YELLOW}Disabled${NC}"
} else {
    Write-Host "  Change Tracking:         ${CYAN}Enabled${NC}"
}
if ($DirectoryType -in @("OpenLDAP", "All")) {
    if ($DurableDirectoryWrites) {
        Write-Host "  Directory Writes:        ${CYAN}Durable (customer-representative)${NC}"
    } else {
        Write-Host "  Directory Writes:        ${YELLOW}Fast/nosync (TEST-ONLY speed-up; not customer-representative)${NC}"
    }
}

# Wire the durability mode through to the OpenLDAP container (compose reads
# OPENLDAP_FAST_WRITES; the container's boot reconcile applies or removes the
# MDB nosync flags accordingly). Snapshot images are mode-agnostic.
$env:OPENLDAP_FAST_WRITES = if ($DurableDirectoryWrites) { 'no' } else { 'yes' }

# Performance baselines are per durability mode: fast-write and durable runs have very
# different export wall-clocks, so comparing across modes would mislead.
$script:PerfModeSuffix = if ($DurableDirectoryWrites) { "-durable" } else { "" }
# A run with -DatabaseSetting is a tuning experiment (#2834): tag its results so it is never taken for, or
# compared with, a run on the standard settings.
$script:PerfModeSuffix += Get-PostgresSettingTag -Setting $DatabaseSetting

# Metrics streaming status.
# Hydrate JIM_BENCH_* from .env into the process env when not already set,
# so a single .env definition both configures the Docker stack and enables
# the runner's streaming path. The devcontainer setup script reminds users
# to populate JIM_BENCH_API_KEY in .env for this reason.
$envFilePath = Join-Path $repoRoot ".env"
if (Test-Path $envFilePath) {
    $envContent = Get-Content $envFilePath -Raw
    foreach ($benchVar in @('JIM_BENCH_API_URL', 'JIM_BENCH_API_KEY')) {
        if (-not [Environment]::GetEnvironmentVariable($benchVar)) {
            if ($envContent -match "(?m)^$benchVar=(.+)$") {
                $benchValue = $Matches[1].Trim()
                if ($benchValue) {
                    Set-Item "env:$benchVar" $benchValue
                }
            }
        }
    }
}
# A -Parallel lane never streams to JIM-Bench: its timings are taken while two other stacks compete for
# the same host, and the submission carries nothing that would let JIM-Bench tell them apart from a
# nominal run. Parallel runs are a correctness gate; performance data comes from serial runs.
$metricsStreamingEnabled = $env:JIM_BENCH_API_URL -and $env:JIM_BENCH_API_KEY -and -not $script:Lane.Active
# Pre-declare metrics tracking vars so the resolved-config banner and the
# post-scenario submission block can reference them under Set-StrictMode
# even on code paths where streaming is disabled or never started.
$metricsRunId = if ($metricsStreamingEnabled) { [Guid]::NewGuid().ToString() } else { $null }
$metricsStreamJob = $null
$metricsHostFingerprint = $null
if ($metricsStreamingEnabled) {
    Write-Host "  Metrics Streaming:       ${GREEN}Enabled${NC}"
    Write-Host "                           ${GRAY}$($env:JIM_BENCH_API_URL)${NC}"
} elseif ($script:Lane.Active) {
    Write-Host "  Metrics Streaming:       ${GRAY}Disabled (a -Parallel lane's timings are not nominal)${NC}"
} else {
    Write-Host "  Metrics Streaming:       ${GRAY}Disabled (set JIM_BENCH_API_URL and JIM_BENCH_API_KEY to enable)${NC}"
}
Write-Host ""

# Change to repository root
Set-Location $repoRoot

# Reap monitor processes/containers leaked by a previous crashed or hard-killed runner
# (#918). Runs for every invocation, including each -Scenario All child: between scenarios
# no monitors are live, so anything matched is a genuine stray.
# A -Parallel lane skips it: the other lanes' monitors are live, and the parent swept once before any
# lane started.
if (-not $script:Lane.Active) {
    Clear-StaleIntegrationMonitors -ResultsPath (Join-Path $scriptRoot 'results')
}

# Step 0: Ensure Samba AD images exist
$step0Start = Get-Date
Write-Section "Step 0: Checking Samba AD Images"

# OpenLDAP and 389 Directory Server scenarios never use Samba AD containers, so skip the image
# build entirely. Building Samba AD images takes 30-600+ seconds and can time out under disk
# pressure, causing false failures for those runs.
if ($isRfcDirectoryRun -or $isActiveDirectoryRun) {
    Write-Step "Skipping Samba AD image check (DirectoryType=$DirectoryType)"
}
else {

$buildScript = Join-Path $scriptRoot "docker" "samba-ad-prebuilt" "Build-SambaImages.ps1"

# Compute current build content hash from source scripts (shared with Test-SnapshotAvailable)
$currentBuildHash = Get-SambaBaseBuildHash

# Function to check if a Samba image needs rebuilding (missing or stale)
function Test-SambaImageNeedsRebuild {
    param([string]$ImageTag)

    $imageExists = docker images -q $ImageTag 2>$null
    if (-not $imageExists) {
        return @{ NeedsRebuild = $true; Reason = "not found" }
    }

    # Check the build hash label to detect stale images
    $imageHash = docker inspect --format '{{ index .Config.Labels "jim.samba.build-hash" }}' $ImageTag 2>$null
    if ($imageHash -ne $currentBuildHash) {
        $detail = if ($imageHash) { "hash $imageHash != $currentBuildHash" } else { "no build hash label (pre-hash image)" }
        return @{ NeedsRebuild = $true; Reason = "stale ($detail)" }
    }

    return @{ NeedsRebuild = $false; Reason = $null }
}

# Check if the pre-built Samba AD primary image exists and is up to date
$sambaImageTag = "ghcr.io/tetronio/jim-samba-ad:primary"
$primaryCheck = Test-SambaImageNeedsRebuild -ImageTag $sambaImageTag

if ($primaryCheck.NeedsRebuild) {
    Write-RunnerWarning "Samba AD Primary image needs rebuilding: $($primaryCheck.Reason)"
    Write-Step "Building Samba AD Primary image (this takes ~2-3 minutes)..."

    if (-not (Test-Path $buildScript)) {
        Write-Failure "Build script not found: $buildScript"
        exit 1
    }

    # Remove stale image if it exists
    $existingImage = docker images -q $sambaImageTag 2>$null
    if ($existingImage) {
        Write-Step "Removing stale image..."
        docker rmi $sambaImageTag 2>$null | Out-Null
    }

    & $buildScript -Images Primary
    if ($LASTEXITCODE -ne 0) {
        Write-Failure "Failed to build Samba AD Primary image"
        exit 1
    }

    Write-Success "Samba AD Primary image built successfully"
}
else {
    Write-Success "Samba AD Primary image found and up to date: $sambaImageTag"
}

# For Scenario 002 and Scenario 008 with Samba AD, also check for Source and Target images
if ($scenarioNumber -in 2, 8 -and -not $isRfcDirectoryRun) {
    # Check Source image
    $sourceImageTag = "ghcr.io/tetronio/jim-samba-ad:source"
    $sourceCheck = Test-SambaImageNeedsRebuild -ImageTag $sourceImageTag

    if ($sourceCheck.NeedsRebuild) {
        Write-RunnerWarning "Samba AD Source image needs rebuilding: $($sourceCheck.Reason)"
        Write-Step "Building Samba AD Source image (this takes ~2-3 minutes)..."

        if (-not (Test-Path $buildScript)) {
            Write-Failure "Build script not found: $buildScript"
            exit 1
        }

        # Remove stale image if it exists
        $existingImage = docker images -q $sourceImageTag 2>$null
        if ($existingImage) {
            Write-Step "Removing stale image..."
            docker rmi $sourceImageTag 2>$null | Out-Null
        }

        & $buildScript -Images Source
        if ($LASTEXITCODE -ne 0) {
            Write-Failure "Failed to build Samba AD Source image"
            exit 1
        }

        Write-Success "Samba AD Source image built successfully"
    }
    else {
        Write-Success "Samba AD Source image found and up to date: $sourceImageTag"
    }

    # Check Target image
    $targetImageTag = "ghcr.io/tetronio/jim-samba-ad:target"
    $targetCheck = Test-SambaImageNeedsRebuild -ImageTag $targetImageTag

    if ($targetCheck.NeedsRebuild) {
        Write-RunnerWarning "Samba AD Target image needs rebuilding: $($targetCheck.Reason)"
        Write-Step "Building Samba AD Target image (this takes ~2-3 minutes)..."

        if (-not (Test-Path $buildScript)) {
            Write-Failure "Build script not found: $buildScript"
            exit 1
        }

        # Remove stale image if it exists
        $existingImage = docker images -q $targetImageTag 2>$null
        if ($existingImage) {
            Write-Step "Removing stale image..."
            docker rmi $targetImageTag 2>$null | Out-Null
        }

        & $buildScript -Images Target
        if ($LASTEXITCODE -ne 0) {
            Write-Failure "Failed to build Samba AD Target image"
            exit 1
        }

        Write-Success "Samba AD Target image built successfully"
    }
    else {
        Write-Success "Samba AD Target image found and up to date: $targetImageTag"
    }
}

} # end: not an RFC directory run (Samba AD image check)

$timings["0. Check Samba Image"] = (Get-Date) - $step0Start

# Step 0 (Active Directory): check the lab instead. Validates the JIM_AD_LAB_* variables (Get-DirectoryConfig
# throws naming the missing one), asks the control plane about every domain controller the scenario uses,
# requires each to have its baseline checkpoint, and records the guest operating system builds for the results.
if ($isActiveDirectoryRun) {
    $step0AdStart = Get-Date
    Write-Section "Step 0: Checking the Active Directory Lab"
    try {
        $script:AdLabContext = Get-ActiveDirectoryLabRunContext -ScenarioNumber $scenarioNumber
    }
    catch {
        Write-Failure "The Active Directory lab is not ready for a run: $($_.Exception.Message)"
        exit 1
    }
    foreach ($adState in $script:AdLabContext.States) {
        $adBuildText = if ($adState.GuestBuild) { $adState.GuestBuild } else { "unknown (guest not reachable)" }
        Write-Success "$($adState.VmName) ($($adState.Instance)): $($adState.State), checkpoints: $($adState.CheckpointNames -join ', '), guest build $adBuildText"
    }
    $script:AdLabGuestBuilds = Get-ActiveDirectoryLabGuestBuild -State $script:AdLabContext.States
    Write-Step "Domain controller builds recorded with the results: $(Format-ActiveDirectoryLabGuestBuild -GuestBuilds $script:AdLabGuestBuilds)"
    $timings["0a. Check AD Lab"] = (Get-Date) - $step0AdStart
}

# Step 1: Reset (unless skipped)
$step1Start = Get-Date
if (-not $SkipReset) {
    Write-Section "Step 1: Resetting JIM Environment"

    Write-Step "Stopping all containers and removing volumes..."
    # A serial run also takes down any lane stacks a previous -Parallel run left behind (#636): they
    # would otherwise keep their containers, ports and volumes indefinitely. A lane touches only itself.
    if (-not $script:Lane.Active) {
        Remove-SuffixedIntegrationLaneStacks
    }
    docker compose @script:JimComposeArgs --profile with-db down -v 2>&1 | Out-Null
    # Use --profile to stop containers from all scenarios (scenario-002, scenario-008, etc.)
    # Without specifying profiles, containers started with profiles won't be stopped
    # The phase2 profile is deliberately absent. Its two database servers are the only integration
    # containers whose start-up is measured in tens of minutes rather than seconds: the Oracle image is
    # 13.6GB and its first boot creates the database from scratch. Destroying them on every reset makes
    # Scenario 016 unusable as a local loop, and buys nothing, because their contents are guaranteed by
    # New-Scenario-016-TestDatabase.ps1 rather than by their being new: it drops and recreates its whole
    # schema, and a content hash of the generated script decides whether it needs to. A stale Scenario 016
    # database is therefore not reachable. Everything else here stays ephemeral.
    docker compose @script:IntegrationComposeArgs --profile scenario-002 --profile scenario-008 --profile openldap --profile dirsrv --profile scim --profile keycloak-scim --profile graph down -v --remove-orphans 2>&1 | Out-Null
    if ($isActiveDirectoryRun) {
        # The ad-lab profile (the LDAP toolbox) is named only for an Active Directory run: taking it down for
        # every run would also release its image to the end-of-run prune, and rebuild it next time.
        docker compose @script:IntegrationComposeArgs --profile ad-lab down -v --remove-orphans 2>&1 | Out-Null
    }

    # Force-remove any leftover integration test containers by name.
    # This handles containers that were created under a different Docker Compose project name
    # (e.g., 'jim' instead of 'jim-integration') and are therefore not cleaned up by 'down -v'.
    # The phase2 databases are excluded for the reason above.
    Write-Step "Removing any leftover integration test containers..."
    # A lane force-removes only its own directory's containers; a serial run keeps its historic list.
    $integrationContainers = $script:Lane.DirectoryContainers
    foreach ($container in $integrationContainers) {
        docker rm -f $container 2>&1 | Out-Null
    }

    # Also remove any orphan integration test volumes that might have different names
    # This ensures a completely clean state even if volume naming has changed
    Write-Step "Removing any orphan integration test volumes..."
    $preservedVolumes = @("jim-integration-oracle-data", "jim-integration-sqlserver-data")
    $orphanVolumes = docker volume ls --format '{{.Name}}' | Where-Object { Test-VolumeBelongsToIntegrationLane -VolumeName $_ -PreservedVolumes $preservedVolumes }
    foreach ($vol in $orphanVolumes) {
        docker volume rm $vol 2>&1 | Out-Null
    }

    # Remove the JIM database volume to ensure completely fresh state
    docker volume rm $script:Lane.DbVolume 2>&1 | Out-Null

    # Remove the connector-files volume. With the containers force-rm'd above, no
    # one should be holding this volume anymore, so it normally goes outright; if
    # something outside the stack still does, it is wiped in place instead, and the
    # run stops if even that fails. A volume that does not exist yet (a fresh host)
    # is left alone, since the wipe's image is not built until Step 2 (#2056).
    Remove-ConnectorFilesVolume

    Write-Success "Containers stopped and all volumes removed"

    # Active Directory: there are no directory containers to recreate, so the directory is reset by reverting
    # every domain controller the scenario uses to its checkpoint: baseline (a clean, delegated OU=Corp), or
    # for Scenario 8's Source and Target the populated checkpoint when it is current. This only reverts and
    # starts them; the readiness check (Step 4) needs the LDAP toolbox, which Step 3 starts.
    if ($isActiveDirectoryRun) {
        Write-Step "Reverting the Active Directory lab's machines to their checkpoints (an Exchange server takes minutes to start)..."
        try {
            $script:AdLabPlan = Invoke-ActiveDirectoryLabReset -Context $script:AdLabContext -ScenarioNumber $scenarioNumber -Template $Template
        }
        catch {
            Write-Failure "Could not revert the Active Directory lab: $($_.Exception.Message)"
            exit 1
        }
        foreach ($adPlanEntry in $script:AdLabPlan) {
            Write-Success "$($adPlanEntry.VmName) reverted to '$($adPlanEntry.Checkpoint)'$(if ($adPlanEntry.NeedsPopulation) { ' (to be populated and checkpointed)' })"
        }
        $script:UsingAdLabCheckpoints = [bool]@($script:AdLabPlan | Where-Object { $_.Checkpoint -ne 'baseline' }).Count
    }
}
else {
    Write-Section "Step 1: Reset Skipped"
    Write-RunnerWarning "Using existing environment (SkipReset specified)"
}
$timings["1. Reset"] = (Get-Date) - $step1Start

# Step 2: Build (unless skipped)
$step2Start = Get-Date
if (-not $SkipBuild -and -not $SkipReset) {
    Write-Section "Step 2: Building Docker Images"

    Write-Step "Building JIM stack..."
    $now = (Get-Date).ToUniversalTime()
    $minutesSinceMidnight = $now.Hour * 60 + $now.Minute
    $env:VERSION_SUFFIX = "dev.$($now.ToString('yyyyMMdd')).$minutesSinceMidnight"
    # One image at a time. Built together, each image's publish runs its own C# compiler server, and the three held
    # about 11 GB between them at their peak (measured on the AD lab's 16 GB runner, 2026-12-15): the night before,
    # with the Scenario 016 databases still resident, the kernel ran out of memory 30 minutes into this step and
    # killed the build and the SQL Server fixture (run 49437737218).
    $configJson = (docker compose @script:JimComposeArgs config --format json 2>$null | Out-String)
    if ($LASTEXITCODE -ne 0) {
        Write-Failure "Failed to read the JIM stack's Compose configuration"
        Write-Host "${GRAY}$(docker compose @script:JimComposeArgs config --quiet 2>&1 | Out-String)${NC}"
        exit 1
    }
    $buildServices = @(Get-ComposeBuildServiceName -ConfigJson $configJson)
    if ($buildServices.Count -eq 0) {
        Write-Failure "The JIM stack's Compose configuration builds no image"
        exit 1
    }
    foreach ($buildService in $buildServices) {
        $imageStart = Get-Date
        $buildOutput = docker compose @script:JimComposeArgs build $buildService 2>&1
        if ($LASTEXITCODE -ne 0) {
            Write-Failure "Failed to build JIM stack ($buildService)"
            Write-Host "${GRAY}$buildOutput${NC}"
            exit 1
        }
        Write-Host ("${GRAY}  $buildService built in {0:N0}s${NC}" -f ((Get-Date) - $imageStart).TotalSeconds)
    }
    Write-Success "JIM stack built successfully"
    # Records the commit these images were built from, so a later run of this script in the same CI job can pass
    # -SkipBuild rather than build the same commit again (ad-lab.yml's AD FS, Entra ID and Entra ID Connector steps,
    # about 6 minutes each). Untracked and ignored, so the CI checkout removes it at the start of every job.
    $builtCommit = git -C $repoRoot rev-parse HEAD 2>$null
    if ($LASTEXITCODE -eq 0 -and $builtCommit) {
        Set-Content -LiteralPath (Join-Path $scriptRoot ".jim-images-built") -Value $builtCommit -Encoding utf8
    }
}
elseif ($SkipBuild) {
    Write-Section "Step 2: Build Skipped"
    Write-RunnerWarning "Using existing images (SkipBuild specified)"
}
else {
    Write-Section "Step 2: Build Skipped"
    Write-RunnerWarning "Using existing images (SkipReset implies existing environment)"
}
$timings["2. Build"] = (Get-Date) - $step2Start

# Step 2b: Generate API Key (before starting JIM so it picks up the key on first startup)
Write-Section "Step 2b: Generating API Key"

Write-Step "Generating infrastructure API key..."
$randomBytes = New-Object byte[] 32
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
$rng.GetBytes($randomBytes)
$randomString = [Convert]::ToBase64String($randomBytes).Replace("+", "").Replace("/", "").Replace("=", "")
$apiKey = "jim_ak_$randomString"
Write-Success "Generated key prefix: $($apiKey.Substring(0, 12))"

$script:OriginalLogLevel = $null
if ($script:Lane.Active) {
    # A lane never writes the shared .env: three lanes would race on it, and the -Parallel parent has
    # already set the run's log level there. Compose prefers the process environment over .env when
    # interpolating JIM_INFRASTRUCTURE_API_KEY, so this lane's key reaches only this lane's JIM.
    $env:JIM_INFRASTRUCTURE_API_KEY = $apiKey
    Write-Success "Set this lane's API key in its process environment (.env untouched)"
}
else {
# Update .env file
Write-Step "Updating .env file..."
$envFilePath = Join-Path $repoRoot ".env"
$envContent = Get-Content $envFilePath -Raw
if ($null -eq $envContent) { $envContent = "" }

if ($envContent -match "JIM_INFRASTRUCTURE_API_KEY=") {
    # Strip any leading comment marker (# ) so a commented-out line becomes active
    $envContent = $envContent -replace "(?m)^#\s*JIM_INFRASTRUCTURE_API_KEY=.*", "JIM_INFRASTRUCTURE_API_KEY=$apiKey"
    $envContent = $envContent -replace "(?m)^JIM_INFRASTRUCTURE_API_KEY=.*", "JIM_INFRASTRUCTURE_API_KEY=$apiKey"
}
else {
    $newLine = if ($envContent.EndsWith("`n")) { "" } else { "`n" }
    $envContent = $envContent + $newLine + "JIM_INFRASTRUCTURE_API_KEY=$apiKey`n"
}
# Update log level if specified
$script:OriginalLogLevel = $null
if ($LogLevel) {
    # Save original value for restoration later
    if ($envContent -match "(?m)^JIM_LOG_LEVEL=(.+)$") {
        $script:OriginalLogLevel = $Matches[1].Trim()
    }
    $envContent = $envContent -replace "(?m)^JIM_LOG_LEVEL=.*", "JIM_LOG_LEVEL=$LogLevel"
    Write-Step "Set JIM_LOG_LEVEL=$LogLevel (was: $($script:OriginalLogLevel ?? 'not set'))"
}

$envContent | Set-Content $envFilePath -NoNewline
Write-Success "Updated .env file"

# Save API key to file for scenario scripts
$keyFilePath = Join-Path $scriptRoot ".api-key"
$apiKey | Out-File -FilePath $keyFilePath -NoNewline -Encoding UTF8
Write-Success "Saved API key to .api-key"
} # end: serial .env and .api-key update

# Step 3: Start services
$step3Start = Get-Date
Write-Section "Step 3: Starting Services"

# Pre-create the worker log bind-mount directory (owned by the current user) so the Docker
# daemon does not auto-create it as root, and make it writable for the non-root worker UID
# (1654, baked into JIM.Worker/Dockerfile). Fails fast with a remediation if a prior
# non-runner stack-up (jim-stack/jim-reset) already created it as root and we cannot repair
# it. See utils/Initialize-WorkerLogDirectories.ps1 for the full rationale.
Initialize-WorkerLogDirectories -LogDirectory (Join-Path $scriptRoot "results" "logs") -WorkerDirectoryName $script:Lane.WorkerLogDirectoryName

# Scale PostgreSQL with template size (mirrors the per-template OpenLDAP memory scaling
# further below). docker-compose.override.yml parameterises the database's command with
# JIM_DB_* variables, defaulting to the low-footprint dev profile (256MB shared_buffers,
# 1GB max_wal_size) when unset, so small templates stay laptop-friendly. At scale that
# profile is punishing: the Scale500k25kGroups run triggered WAL-pressure checkpoints
# every ~12 seconds (PostgreSQL logged "checkpoints are occurring too frequently" 1,488
# times) and each checkpoint's fsync storm stalled bulk COPY streams for up to 78s.
# Frequent checkpoints also amplify WAL volume itself (every checkpoint resets full-page
# writes), so spacing them out reduces total I/O, not just stalls. lz4 WAL compression
# shrinks the full-page images that dominate bulk-load WAL. shm_size must exceed
# shared_buffers with ~25% headroom (see docker-compose.yml).
#
# Scenario 016 does not use the templates (its data lives in the phase2 database servers), but its
# -FullMatrix tier imports 500,000 rows into JIM, which is exactly the load the Scale500k profile was
# sized for; the default profile would checkpoint-storm through it just as it did for the CSV template.
$jimDbProfileTemplate = if ($FullMatrix -and $scenarioNumber -eq 16) { "Scale500k65Groups" } else { $Template }
$jimDbProfile = Get-JimDatabaseProfile -Template $jimDbProfileTemplate
# Always assign (clearing to $null removes the variable), so a Scale run in this shell
# cannot leak its profile into a later small-template run; compose then falls back to
# the dev defaults in docker-compose.override.yml. Mirrors OPENLDAP_PRIMARY_MEMORY below.
$env:JIM_DB_SHARED_BUFFERS       = $jimDbProfile.SharedBuffers
$env:JIM_DB_EFFECTIVE_CACHE_SIZE = $jimDbProfile.EffectiveCache
$env:JIM_DB_SHM_SIZE             = $jimDbProfile.ShmSize
$env:JIM_DB_MAX_WAL_SIZE         = $jimDbProfile.MaxWal
$env:JIM_DB_MIN_WAL_SIZE         = $jimDbProfile.MinWal
$env:JIM_DB_MAINTENANCE_WORK_MEM = $jimDbProfile.MaintenanceWorkMem
$env:JIM_DB_WORK_MEM             = $jimDbProfile.WorkMem
$env:JIM_DB_WAL_BUFFERS          = $jimDbProfile.WalBuffers
$env:JIM_DB_CHECKPOINT_TIMEOUT   = $jimDbProfile.CheckpointTimeout
$env:JIM_DB_WAL_COMPRESSION      = $jimDbProfile.WalCompression
# -DatabaseSetting goes last on the database's command line (docker-compose.override.yml), so it overrides
# the profile above. Always assigned, like the profile, so nothing leaks into a later run in this shell.
$env:JIM_DB_EXTRA_ARGS = ConvertTo-PostgresSettingArgument -Setting $DatabaseSetting
if (-not $env:JIM_DB_EXTRA_ARGS) { $env:JIM_DB_EXTRA_ARGS = $null }
if ($env:JIM_DB_EXTRA_ARGS) {
    Write-Host "  PostgreSQL extra settings (-DatabaseSetting): $($env:JIM_DB_EXTRA_ARGS)" -ForegroundColor Yellow
}
if ($jimDbProfile.SharedBuffers) {
    Write-Host "  PostgreSQL scaled for $jimDbProfileTemplate profile: shared_buffers=$($jimDbProfile.SharedBuffers), max_wal_size=$($jimDbProfile.MaxWal), checkpoint_timeout=$($jimDbProfile.CheckpointTimeout), wal_compression=$($jimDbProfile.WalCompression)" -ForegroundColor Gray
}

Write-Step "Starting JIM stack..."
$jimResult = docker compose @script:JimComposeArgs --profile with-db up -d 2>&1
if ($LASTEXITCODE -ne 0) {
    Write-Failure "Failed to start JIM stack"
    Write-Host "${GRAY}$jimResult${NC}"
    exit 1
}
Write-Success "JIM stack started"

# Start socat bridge so Keycloak is accessible at localhost:8181 for browser access.
# Docker-in-Docker proxy ports aren't forwarded by VS Code Dev Containers automatically.
# Uses setsid + disown to fully detach socat from the PowerShell process tree,
# so the bridge survives after this script exits (e.g. -SetupOnly mode).
# Only the stack that publishes Keycloak gets the bridge (a suffixed -Parallel lane publishes none).
if ($script:Lane.PublishesKeycloak -and (Get-Command socat -ErrorAction SilentlyContinue)) {
    $bridgeScript = "#!/bin/bash`npkill -f 'socat.*TCP:127.0.0.1:8180' 2>/dev/null || true`nsetsid socat TCP-LISTEN:8181,fork,reuseaddr,bind=0.0.0.0 TCP:127.0.0.1:8180 </dev/null >/dev/null 2>&1 &`ndisown`n"
    $bridgePath = [System.IO.Path]::GetTempPath() + "jim-keycloak-bridge.sh"
    [System.IO.File]::WriteAllText($bridgePath, $bridgeScript)
    & bash $bridgePath
    Write-Success "Keycloak bridge started (localhost:8181)"
}

Start-Sleep -Seconds 2

# Snapshot image selection communicates with docker compose via process-level environment
# variables (Samba AD, OpenLDAP and 389 Directory Server each have their own), and an
# all-scenarios sweep invokes each scenario in this same process. Clear them all up front so a
# scenario that skips snapshot selection (Scenario 001's empty target, Scenario 014's bespoke
# six-user dataset) or whose snapshot check fails gets the compose defaults, not the previous
# scenario's snapshot. Leaked state here put Scenario 014 on the previous scenario's
# general-small image (50 baked-in users), tripping its isolation check.
$env:SAMBA_IMAGE_PRIMARY = $null
$env:SAMBA_IMAGE_SOURCE = $null
$env:SAMBA_IMAGE_TARGET = $null
$env:OPENLDAP_IMAGE_PRIMARY = $null
$env:DIRSRV_IMAGE_PRIMARY = $null

# Check for pre-populated snapshot images (Scenario 001 / primary)
# The scenario set is the one the old "*Scenario1*" wildcard selected once its hand-written
# exclusions (14 and 19, OpenLDAP only; 15 and 16, no directory) were applied, carried over
# unchanged when the runner moved to comparing numbers (#1762).
# Samba AD only, as the Scenario 008 block below already guards: an OpenLDAP run uses the
# openldap-primary container and its own snapshots (handled further down), and has no use for a
# Samba image. Without this the OpenLDAP path still built a Samba AD snapshot, which costs minutes
# where the base image is available and fails the run outright where it is not (the prebuilt
# ghcr.io image is private, so the snapshot build waits 120s for a domain controller that never
# starts, and the scenario never runs).
# S023 (Unique Value Generation) is included: its substrate is Setup-Scenario-001.ps1
# -GenerateAccountName, so the "OUs only, no test users" snapshot is exactly what it wants too - a
# schema-ready, empty target directory, faster than live population. S026 (Metaverse-Derived Attribute
# Flows) composes the same substrate (-GenerateAccountName -DeriveFromAccountName) and wants the same.
if (-not $IgnoreSnapshots -and $usesSambaContainers -and $scenarioNumber -in 1, 10, 11, 12, 13, 17, 18, 23, 26) {
    $s1Hash = Get-PopulateScriptHash -ScenarioName "Scenario-001"
    $s1Tag = Get-SnapshotImageTag -Role "primary" -Size $Template
    if (Test-SnapshotAvailable -ImageTag $s1Tag -ExpectedHash $s1Hash) {
        $env:SAMBA_IMAGE_PRIMARY = $s1Tag
        $script:UsingSnapshots = $true
        Write-Host "  ${GREEN}Using snapshot: $s1Tag${NC}"
    } else {
        Write-Host "  ${YELLOW}No snapshot found for $s1Tag — building (first run only)...${NC}"
        & "$scriptRoot/Build-SambaSnapshots.ps1" -Scenario Scenario-001 -Template $Template
        if ($LASTEXITCODE -ne 0) {
            Write-RunnerWarning "Snapshot build failed — falling back to live population"
        } elseif (Test-SnapshotAvailable -ImageTag $s1Tag -ExpectedHash $s1Hash) {
            $env:SAMBA_IMAGE_PRIMARY = $s1Tag
            $script:UsingSnapshots = $true
            Write-Host "  ${GREEN}Snapshot built and ready: $s1Tag${NC}"
        }
    }
}

if ($DirectoryType -eq "OpenLDAP") {
    # Ensure the base OpenLDAP image is current before any snapshot handling, so snapshot
    # rebuilds use a fresh base image. Docker compose starts a stale base image as-is (the
    # build: fallback only applies when the image is absent), so changes to the Dockerfile,
    # init script or bootstrap LDIF would otherwise be silently ignored.
    # The hash, tag and currency-check contract shared with Build-OpenLdapImage.ps1 and
    # Build-OpenLDAPSnapshots.ps1, so the three cannot drift apart (#1757).
    . (Join-Path $scriptRoot "docker" "openldap" "Get-OpenLDAPBuildHash.ps1")
    $expectedOlBuildHash = Get-OpenLDAPBuildHash
    $olBaseImage = "ghcr.io/tetronio/jim-openldap:primary"
    $olBaseBuildHash = docker image inspect $olBaseImage --format '{{index .Config.Labels "jim.openldap.build-hash"}}' 2>&1
    $olBaseImageMissing = $LASTEXITCODE -ne 0
    if ($olBaseImageMissing -or "$olBaseBuildHash" -ne $expectedOlBuildHash) {
        $olRebuildReason = if ($olBaseImageMissing) { "not found" } else { "stale (hash $olBaseBuildHash != $expectedOlBuildHash)" }
        Write-RunnerWarning "OpenLDAP base image needs rebuilding: $olRebuildReason"
        Write-Step "Building OpenLDAP base image..."
        & "$scriptRoot/docker/openldap/Build-OpenLdapImage.ps1"
        if ($LASTEXITCODE -ne 0) {
            Write-Failure "Failed to build OpenLDAP base image"
            exit 1
        }
        Write-Success "OpenLDAP base image built successfully"
    }
    else {
        Write-Success "OpenLDAP base image is current (hash $expectedOlBuildHash)"
    }

    # Check for pre-populated OpenLDAP snapshot images
    # S001 does not need pre-populated data — the target directory starts empty
    # S014 and S019 have their own tiny, bespoke six-user-per-suffix datasets
    # (Populate-OpenLDAP-Scenario-014.ps1 / Populate-OpenLDAP-Scenario-019.ps1) populated by their
    # invoke scripts; they are fast enough that snapshotting would add complexity for negligible
    # benefit, so they are excluded from snapshot handling entirely.
    # S022 is the same shape (Populate-OpenLDAP-Scenario-022.ps1 seeds a policy, a provisioner and
    # one probe user, and its Scenario 001 substrate needs an EMPTY ou=People).
    # S023 (Unique Value Generation) is the same shape again: its substrate is Setup-Scenario-001.ps1
    # -GenerateAccountName, and every value it generates depends on the target directory starting
    # empty, so it must not be pre-populated with general test data either. S026 (Metaverse-Derived
    # Attribute Flows) composes the same substrate and asserts on every account it provisions.
    # S010-S013 and S015-S018 are excluded because the old "*Scenario1*" wildcard excluded them; the
    # set was carried over unchanged when the runner moved to comparing numbers (#1762).
    # S033 (Initial Administrator Provisioning) uses no directory at all, only two header-only files of its own.
    # S039 and S040 (the Entra ID Connector at scale) use no directory either, and their template sizes the tenant's population.
    if (-not $IgnoreSnapshots -and $scenarioNumber -notin 1, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 22, 23, 26, 28, 29, 32, 33, 39, 40) {
        $olSnapshotScenario = if ($scenarioNumber -eq 8) { "Scenario-008" } else { "General" }
        $olSnapshotRole = if ($scenarioNumber -eq 8) { "s8" } else { "general" }
        $olHash = Get-OpenLDAPSnapshotHash -Scenario $olSnapshotScenario
        $olTag = Get-OpenLDAPSnapshotImageTag -Role $olSnapshotRole -Template $Template
        if (Test-OpenLDAPSnapshotCurrent -ImageTag $olTag -ExpectedSnapshotHash $olHash -ExpectedBaseHash $expectedOlBuildHash) {
            $env:OPENLDAP_IMAGE_PRIMARY = $olTag
            $script:UsingRfcDirectorySnapshots = $true
            Write-Host "  ${GREEN}Using OpenLDAP snapshot: $olTag${NC}"
        } else {
            Write-Host "  ${YELLOW}No current OpenLDAP snapshot for $olTag - building...${NC}"
            & "$scriptRoot/Build-OpenLDAPSnapshots.ps1" -Scenario $olSnapshotScenario -Template $Template
            if ($LASTEXITCODE -ne 0) {
                Write-RunnerWarning "OpenLDAP snapshot build failed - falling back to live population"
            } elseif (Test-OpenLDAPSnapshotCurrent -ImageTag $olTag -ExpectedSnapshotHash $olHash -ExpectedBaseHash $expectedOlBuildHash) {
                $env:OPENLDAP_IMAGE_PRIMARY = $olTag
                $script:UsingRfcDirectorySnapshots = $true
                Write-Host "  ${GREEN}OpenLDAP snapshot built and ready: $olTag${NC}"
            } else {
                Write-RunnerWarning "OpenLDAP snapshot $olTag was built but is still not current (reason above) - falling back to live population"
            }
        }
    }

    # Scale the OpenLDAP container's memory limit with template size. back-mdb has
    # no internal entry cache; it relies entirely on the OS page cache over its
    # memory-mapped databases, so the limit must accommodate the working set (both
    # suffixes plus the hot accesslog tail) or large-template runs thrash: the
    # Scale500k25kGroups big-group export measurably degraded at the old fixed 2G
    # cap with slapd pinned at 1.94G. Unlike the Samba scaling above, this applies
    # regardless of snapshots; the memory pressure comes at run time (import and
    # export), not during population. Limits are caps, not reservations, so the
    # low default keeps small templates safe on modest dev machines while costing
    # scale runs nothing.
    $env:OPENLDAP_PRIMARY_MEMORY = switch -Wildcard ($Template) {
        "Scale1m*"   { "12G"; break }
        "Scale750k*" { "10G"; break }
        "Scale500k*" { "8G"; break }
        "Scale200k*" { "4G"; break }
        "Scale100k*" { "3G"; break }
        default      { "2G" }
    }
    if ($env:OPENLDAP_PRIMARY_MEMORY -ne "2G") {
        Write-Host "  OpenLDAP memory limit scaled to $($env:OPENLDAP_PRIMARY_MEMORY) for $Template template" -ForegroundColor Gray
    }

    Write-Step "Starting OpenLDAP (Primary)..."
    # A lane names the service: samba-ad-primary carries no profile, so an unqualified `up -d` would also
    # try to create it, a container the Samba AD lane already owns under that fixed name.
    # @(...) around the whole if is load-bearing: a one-element array returned from an if is unwrapped to
    # a bare string, and splatting a string passes it one character at a time ("no such service: o").
    $openldapServices = @(if ($script:Lane.Active) { "openldap-primary" })
    $openldapResult = docker compose @script:IntegrationComposeArgs --profile openldap up -d @openldapServices 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Failure "Failed to start OpenLDAP"
        Write-Host "${GRAY}$openldapResult${NC}"
        exit 1
    }
    Write-Success "OpenLDAP Primary started"
}
elseif ($DirectoryType -eq "DirectoryServer389") {
    # Ensure the 389 Directory Server image is current. Docker compose starts a stale image as-is
    # (the build: fallback only applies when the image is absent), so fixture changes would otherwise
    # be silently ignored. The expected hash comes from the fixture's own script, the same one
    # Build-DirsrvImage.ps1 stamps into the jim.dirsrv.build-hash label, so the file list that
    # defines "stale" lives in exactly one place.
    . (Join-Path $scriptRoot "docker" "dirsrv" "Get-DirsrvBuildHash.ps1")
    $expectedDsBuildHash = Get-DirsrvBuildHash
    $dsBaseImage = "ghcr.io/tetronio/jim-dirsrv:primary"
    $dsBaseBuildHash = docker image inspect $dsBaseImage --format '{{index .Config.Labels "jim.dirsrv.build-hash"}}' 2>&1
    $dsBaseImageMissing = $LASTEXITCODE -ne 0
    if ($dsBaseImageMissing -or "$dsBaseBuildHash" -ne $expectedDsBuildHash) {
        $dsRebuildReason = if ($dsBaseImageMissing) { "not found" } else { "stale (hash $dsBaseBuildHash != $expectedDsBuildHash)" }
        Write-RunnerWarning "389 Directory Server image needs rebuilding: $dsRebuildReason"
        Write-Step "Building 389 Directory Server image..."
        & "$scriptRoot/docker/dirsrv/Build-DirsrvImage.ps1"
        if ($LASTEXITCODE -ne 0) {
            Write-Failure "Failed to build 389 Directory Server image"
            exit 1
        }
        Write-Success "389 Directory Server image built successfully"
    }
    else {
        Write-Success "389 Directory Server image is current (hash $expectedDsBuildHash)"
    }

    # Check for pre-populated 389 Directory Server snapshot images, in the same shape as the OpenLDAP
    # block above and with the same exclusions. S001 does not need pre-populated data: the target
    # directory starts empty. S014, S019 and S022 never run on 389 at all (their fixtures are written
    # against cn=config, the ppolicy overlay and DIT content rules, so the runner coerces them to
    # OpenLDAP), but they are excluded here too for symmetry with the OpenLDAP block, whose
    # scenario set this is (#1762). S023 (Unique Value Generation) does not run on 389 either
    # (Setup-Scenario-023.ps1 only accepts OpenLDAP and Samba AD) and is excluded for the same
    # symmetry reason, plus safety: were it ever passed -DirectoryType DirectoryServer389 anyway,
    # the target directory must still start empty rather than be filled by this snapshot's general
    # population before Setup-Scenario-023.ps1 gets the chance to refuse the combination. The helpers
    # come from the fixture's Get-DirsrvBuildHash.ps1 (dot-sourced above), so the snapshot hash, the
    # tag shape and the currency test live in one place.
    # A snapshot is only current when its base-hash label matches the base image that was just
    # verified: a snapshot baked from a stale base is stale. S026 is excluded for S023's reasons.
    if (-not $IgnoreSnapshots -and $scenarioNumber -notin 1, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 22, 23, 26, 28, 29, 32, 33, 39, 40) {
        $dsSnapshotScenario = if ($scenarioNumber -eq 8) { "Scenario-008" } else { "General" }
        $dsSnapshotRole = if ($scenarioNumber -eq 8) { "s8" } else { "general" }
        $dsSnapshotHash = Get-DirsrvSnapshotHash -Scenario $dsSnapshotScenario
        $dsTag = Get-DirsrvSnapshotImageTag -Role $dsSnapshotRole -Template $Template
        if (Test-DirsrvSnapshotCurrent -ImageTag $dsTag -ExpectedSnapshotHash $dsSnapshotHash -ExpectedBaseHash $expectedDsBuildHash) {
            $env:DIRSRV_IMAGE_PRIMARY = $dsTag
            $script:UsingRfcDirectorySnapshots = $true
            Write-Host "  ${GREEN}Using 389 Directory Server snapshot: $dsTag${NC}"
        } else {
            Write-Host "  ${YELLOW}No current 389 Directory Server snapshot for $dsTag - building...${NC}"
            & "$scriptRoot/Build-DirsrvSnapshots.ps1" -Scenario $dsSnapshotScenario -Template $Template
            if ($LASTEXITCODE -ne 0) {
                Write-RunnerWarning "389 Directory Server snapshot build failed - falling back to live population"
            } elseif (Test-DirsrvSnapshotCurrent -ImageTag $dsTag -ExpectedSnapshotHash $dsSnapshotHash -ExpectedBaseHash $expectedDsBuildHash) {
                $env:DIRSRV_IMAGE_PRIMARY = $dsTag
                $script:UsingRfcDirectorySnapshots = $true
                Write-Host "  ${GREEN}389 Directory Server snapshot built and ready: $dsTag${NC}"
            } else {
                Write-RunnerWarning "389 Directory Server snapshot $dsTag was built but is still not current (reason above) - falling back to live population"
            }
        }
    }

    # Scale the container's memory limit with template size, on the same mapping as OpenLDAP's
    # above; the pressure comes at run time (import and export), not during population.
    $env:DIRSRV_PRIMARY_MEMORY = switch -Wildcard ($Template) {
        "Scale1m*"   { "12G"; break }
        "Scale750k*" { "10G"; break }
        "Scale500k*" { "8G"; break }
        "Scale200k*" { "4G"; break }
        "Scale100k*" { "3G"; break }
        default      { "2G" }
    }
    if ($env:DIRSRV_PRIMARY_MEMORY -ne "2G") {
        Write-Host "  389 Directory Server memory limit scaled to $($env:DIRSRV_PRIMARY_MEMORY) for $Template template" -ForegroundColor Gray
    }

    Write-Step "Starting 389 Directory Server (Primary)..."
    $dirsrvResult = docker compose @script:IntegrationComposeArgs --profile dirsrv up -d dirsrv-primary 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Failure "Failed to start 389 Directory Server"
        Write-Host "${GRAY}$dirsrvResult${NC}"
        exit 1
    }
    Write-Success "389 Directory Server Primary started"
}
elseif ($isActiveDirectoryRun) {
    # No Samba containers: the domain controllers are the Hyper-V machines Step 1 reverted. What runs here is the
    # LDAP toolbox, the container every LDAP client tool (ldapsearch, ldapwhoami, ldapadd, openssl s_client)
    # runs in, since a domain controller has no container to docker exec into.
    Write-Step "Starting the LDAP toolbox for the Active Directory lab..."
    try {
        Invoke-ActiveDirectoryLabToolbox -Action Up
    }
    catch {
        Write-Failure $_.Exception.Message
        exit 1
    }
    Write-Success "LDAP toolbox started (jim-ldap-toolbox)"
}
else {
    Write-Step "Starting Samba AD (Primary)..."
    $sambaResult = docker compose @script:IntegrationComposeArgs up -d 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Failure "Failed to start Samba AD"
        Write-Host "${GRAY}$sambaResult${NC}"
        exit 1
    }
    Write-Success "Samba AD Primary started"
}

# Start the SCIM test service provider if running Scenario 015. Always --build: the image is built
# from the working tree (test/JIM.TestScimServiceProvider), and running a stale provider against
# current connector code is exactly the masked-bug class the no-SkipBuild rule exists to prevent.
if ($scenarioNumber -eq 15) {
    Write-Step "Building and starting the SCIM test service provider..."
    $scimServices = @(if ($script:Lane.Active) { "scim-provider" })
    $scimProviderResult = docker compose @script:IntegrationComposeArgs --profile scim up -d --build @scimServices 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Failure "Failed to start the SCIM test service provider"
        Write-Host "${GRAY}$scimProviderResult${NC}"
        exit 1
    }

    # The provider writes its self-signed certificate at startup, so the file appearing is the
    # readiness signal that matters: the scenario cannot trust a certificate that does not exist yet.
    Write-Step "Waiting for the SCIM test service provider's certificate..."
    $scimCertReady = $false
    for ($scimWait = 0; $scimWait -lt 24; $scimWait++) {
        docker exec scim-provider test -f /certificates/scim-provider.pem 2>&1 | Out-Null
        if ($LASTEXITCODE -eq 0) { $scimCertReady = $true; break }
        Start-Sleep -Seconds 5
    }
    if (-not $scimCertReady) {
        Write-Failure "The SCIM test service provider did not write its certificate within 120s"
        docker logs scim-provider --tail 20 2>&1 | ForEach-Object { Write-Host "${GRAY}$_${NC}" }
        exit 1
    }
    Write-Success "SCIM test service provider started"
}

# Start the stand-in Microsoft Graph service for Scenario 040 (#3053), the Entra ID Connector at scale without Graph's
# rate limits. Always --build, as for the SCIM provider: the image is built from the working tree
# (test/JIM.TestGraphService), the same simulated tenant the unit suite drives. While it runs it answers for
# login.microsoftonline.com and graph.microsoft.com on jim-network, which is why only Scenario 040 starts it.
if ($scenarioNumber -eq 40) {
    Write-Step "Building and starting the stand-in Microsoft Graph service..."
    $graphServices = @(if ($script:Lane.Active) { "graph-service" })
    $graphServiceResult = docker compose @script:IntegrationComposeArgs --profile graph up -d --build @graphServices 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Failure "Failed to start the stand-in Microsoft Graph service"
        Write-Host "${GRAY}$graphServiceResult${NC}"
        exit 1
    }

    Write-Step "Waiting for the stand-in Microsoft Graph service's certificate..."
    $graphCertReady = $false
    for ($graphWait = 0; $graphWait -lt 24; $graphWait++) {
        docker exec graph-service test -f /certificates/graph-service.pem 2>&1 | Out-Null
        if ($LASTEXITCODE -eq 0) { $graphCertReady = $true; break }
        Start-Sleep -Seconds 5
    }
    if (-not $graphCertReady) {
        Write-Failure "The stand-in Microsoft Graph service did not write its certificate within 120s"
        docker logs graph-service --tail 20 2>&1 | ForEach-Object { Write-Host "${GRAY}$_${NC}" }
        exit 1
    }
    Write-Success "Stand-in Microsoft Graph service started"
}

# Start Keycloak for Scenario 028 (#2349), the SCIM Connector against Keycloak's own SCIM API. Readiness is Keycloak's
# own health endpoint: the scenario configures the realm with kcadm.sh as soon as it starts, and the certificate it
# copies out is written before Keycloak begins listening.
if ($scenarioNumber -eq 28) {
    Write-Step "Starting Keycloak with its SCIM API..."
    $keycloakScimServices = @(if ($script:Lane.Active) { "keycloak-scim" })
    $keycloakScimResult = docker compose @script:IntegrationComposeArgs --profile keycloak-scim up -d @keycloakScimServices 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Failure "Failed to start Keycloak for the SCIM scenario"
        Write-Host "${GRAY}$keycloakScimResult${NC}"
        exit 1
    }

    Write-Step "Waiting for Keycloak to report ready..."
    $keycloakScimReady = $false
    for ($keycloakScimWait = 0; $keycloakScimWait -lt 36; $keycloakScimWait++) {
        $health = docker inspect --format '{{.State.Health.Status}}' keycloak-scim 2>$null
        if ($health -eq 'healthy') { $keycloakScimReady = $true; break }
        Start-Sleep -Seconds 5
    }
    if (-not $keycloakScimReady) {
        Write-Failure "Keycloak did not report ready within 180s"
        docker logs keycloak-scim --tail 30 2>&1 | ForEach-Object { Write-Host "${GRAY}$_${NC}" }
        exit 1
    }
    Write-Success "Keycloak started"
}

# Start Scenario 002 containers if running Scenario 002 with Samba AD
# For OpenLDAP and 389 Directory Server, S002 uses the two suffixes of the single container (already started above)
if ($scenarioNumber -eq 2 -and $usesSambaContainers) {
    Write-Step "Starting Samba AD (Source and Target for Scenario 002)..."
    $scenario2Result = docker compose @script:IntegrationComposeArgs --profile scenario-002 up -d 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Failure "Failed to start Scenario 002 Samba AD containers"
        Write-Host "${GRAY}$scenario2Result${NC}"
        exit 1
    }
    Write-Success "Samba AD Source and Target started"
}

# Start Scenario 008 containers if running Scenario 008 with Samba AD
# For OpenLDAP and 389 Directory Server, S008 uses the same single container (already started above)
if ($scenarioNumber -eq 8 -and $usesSambaContainers) {
    # Check for pre-populated snapshot images
    if (-not $IgnoreSnapshots) {
        $s8Hash = Get-PopulateScriptHash -ScenarioName "Scenario-008"
        $s8SourceTag = Get-SnapshotImageTag -Role "source-s8" -Size $Template
        $s8TargetTag = Get-SnapshotImageTag -Role "target-s8" -Size $Template
        if ((Test-SnapshotAvailable -ImageTag $s8SourceTag -ExpectedHash $s8Hash) -and
            (Test-SnapshotAvailable -ImageTag $s8TargetTag -ExpectedHash $s8Hash)) {
            $env:SAMBA_IMAGE_SOURCE = $s8SourceTag
            $env:SAMBA_IMAGE_TARGET = $s8TargetTag
            $script:UsingSnapshots = $true
            Write-Host "  ${GREEN}Using snapshots: $s8SourceTag, $s8TargetTag${NC}"
        } else {
            Write-Host "  ${YELLOW}No snapshots found for Scenario 008 — building (first run only)...${NC}"
            & "$scriptRoot/Build-SambaSnapshots.ps1" -Scenario Scenario-008 -Template $Template
            if ($LASTEXITCODE -ne 0) {
                Write-RunnerWarning "Snapshot build failed — falling back to live population"
            } elseif ((Test-SnapshotAvailable -ImageTag $s8SourceTag -ExpectedHash $s8Hash) -and
                      (Test-SnapshotAvailable -ImageTag $s8TargetTag -ExpectedHash $s8Hash)) {
                $env:SAMBA_IMAGE_SOURCE = $s8SourceTag
                $env:SAMBA_IMAGE_TARGET = $s8TargetTag
                $script:UsingSnapshots = $true
                Write-Host "  ${GREEN}Snapshots built and ready: $s8SourceTag, $s8TargetTag${NC}"
            }
        }
    }

    # Scale Samba container memory for larger templates (ldbadd is memory-intensive —
    # it loads the full LDB into memory, so memory needs grow with user count)
    # Only needed when NOT using snapshots (snapshots don't run ldbadd)
    if (-not $script:UsingSnapshots -and $Template -in @("Scale100k50Groups", "Scale200k55Groups", "Scale500k65Groups", "Scale750k70Groups", "Scale1m80Groups", "Scale100k5kGroups", "Scale200k10kGroups", "Scale500k25kGroups", "Scale750k40kGroups", "Scale1m60kGroups")) {
        $env:SAMBA_SOURCE_MEMORY = "8G"
        $env:SAMBA_TARGET_MEMORY = "4G"
        Write-Host "  Samba source memory scaled to 8G for $Template template" -ForegroundColor Gray
    }
    Write-Step "Starting Samba AD (Source and Target for Scenario 008)..."
    $scenario8Result = docker compose @script:IntegrationComposeArgs --profile scenario-008 up -d 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Failure "Failed to start Scenario 008 Samba AD containers"
        Write-Host "${GRAY}$scenario8Result${NC}"
        exit 1
    }
    Write-Success "Samba AD Source and Target started for Scenario 008"
}

# Start the phase2 database containers for Scenario 016 (JIM SQL Connector matrix). The profile carries
# four services, but only the ones the requested provider needs are named here: Oracle alone is a 13.6GB
# image and several minutes of start-up, so bringing it up for a SQL-Server-only run would be pure cost.
# PostgreSQL and MySQL stay dormant; they are staged for the priority 2 providers, which Scenario 016
# does not yet cover.
if ($scenarioNumber -eq 16) {
    # @(...) around the switch is load-bearing: PowerShell unwraps a single-element array returned from
    # a switch to a bare string, and splatting a string passes it one character at a time, so a
    # single-provider run asked Compose to start a service called "o". Only -Provider Both survived.
    $phase2Services = @(switch ($Provider) {
        "SqlServer" { @("sqlserver-hris-a") }
        "Oracle"    { @("oracle-hris-b") }
        default     { @("sqlserver-hris-a", "oracle-hris-b") }
    })

    Write-Step "Starting database containers for Scenario 016 ($($phase2Services -join ', '))..."
    # Kept between runs, but jim-network is not: a kept container still naming a network since removed would never
    # start, so it is recreated over its volumes. Each service's container_name is the service name.
    foreach ($recreated in (Remove-ContainerWithMissingNetwork -ContainerName $phase2Services)) {
        Write-Host "  ${GRAY}$recreated named a network that no longer exists; recreating it over its volumes${NC}"
    }
    $phase2Result = docker compose @script:IntegrationComposeArgs --profile phase2 up -d @phase2Services 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Failure "Failed to start the Scenario 016 database containers"
        Write-Host "${GRAY}$phase2Result${NC}"
        exit 1
    }
    Write-Success "Database containers started"

    # Both images report health through their own healthchecks, and neither is usable before it does:
    # SQL Server accepts TCP connections well before it will answer a query, and Oracle's pluggable
    # database spends its first stretch MOUNTED rather than open. Waiting on the healthcheck is the
    # only readiness signal that means anything for either.
    foreach ($phase2Service in $phase2Services) {
        Write-Step "Waiting for $phase2Service to report healthy..."
        $phase2Healthy = $false
        # Oracle's first start creates the database; the ceiling is generous for that path and is
        # reached quickly on the far more common warm-volume start.
        for ($phase2Wait = 0; $phase2Wait -lt 120; $phase2Wait++) {
            $phase2Health = docker inspect --format='{{.State.Health.Status}}' $phase2Service 2>$null
            if ($phase2Health -eq "healthy") { $phase2Healthy = $true; break }
            Start-Sleep -Seconds 10
        }
        if (-not $phase2Healthy) {
            Write-Failure "$phase2Service did not report healthy within 20 minutes"
            docker logs $phase2Service --tail 40 2>&1 | ForEach-Object { Write-Host "${GRAY}$_${NC}" }
            exit 1
        }
        Write-Success "$phase2Service is healthy"
    }
}
$timings["3. Start Services"] = (Get-Date) - $step3Start

# Step 4: Wait for services
$step4Start = Get-Date
Write-Section "Step 4: Waiting for Services"

if ($DirectoryType -eq "OpenLDAP") {
    # Wait for OpenLDAP
    Write-Step "Waiting for OpenLDAP to be ready..."
    $openldapReady = $false
    $elapsed = 0
    while (-not $openldapReady -and $elapsed -lt $TimeoutSeconds) {
        $status = docker inspect --format='{{.State.Health.Status}}' openldap-primary 2>&1
        if ($status -eq "healthy") {
            $openldapReady = $true
            Write-Success "OpenLDAP is healthy"
        }
        else {
            Start-Sleep -Seconds 3
            $elapsed += 3
        }
    }
    if (-not $openldapReady) {
        Write-Failure "OpenLDAP did not become ready in time"
        Write-Host "${YELLOW}  Check logs: docker logs openldap-primary${NC}"
        exit 1
    }
}
elseif ($DirectoryType -eq "DirectoryServer389") {
    # Wait for 389 Directory Server (its Docker healthcheck reports healthy once the server answers)
    Write-Step "Waiting for 389 Directory Server to be ready..."
    $dirsrvReady = $false
    $elapsed = 0
    while (-not $dirsrvReady -and $elapsed -lt $TimeoutSeconds) {
        $status = docker inspect --format='{{.State.Health.Status}}' dirsrv-primary 2>&1
        if ($status -eq "healthy") {
            $dirsrvReady = $true
            Write-Success "389 Directory Server is healthy"
        }
        else {
            Start-Sleep -Seconds 3
            $elapsed += 3
        }
    }
    if (-not $dirsrvReady) {
        Write-Failure "389 Directory Server did not become ready in time"
        Write-Host "${YELLOW}  Check logs: docker logs dirsrv-primary${NC}"
        exit 1
    }
}
elseif ($isActiveDirectoryRun) {
    # Wait for every domain controller the scenario uses: an LDAPS bind as svc-jim must succeed and the root DSE
    # clock must be within 5 seconds of this machine's. Wait-ActiveDirectoryReady.ps1 also fetches each
    # controller's LDAPS certificate on its first poll, so the toolbox trusts it before its first bind (the
    # upload to JIM is Step 4a).
    Write-Step "Waiting for the Active Directory domain controllers to be ready..."
    if (-not (Invoke-ActiveDirectoryLabReady -Configs $script:AdLabContext.Configs -TimeoutSeconds $TimeoutSeconds)) {
        Write-ActiveDirectoryLabLine "${YELLOW}  Check the machines: Get-LabDomainController.ps1 (over the lab control plane), and docker logs jim-ldap-toolbox${NC}"
        exit 1
    }
    Write-Success "Active Directory domain controllers are ready"
}
else {
    # Wait for Samba AD Primary
    Write-Step "Waiting for Samba AD Primary to be ready..."
    $waitScript = Join-Path $scriptRoot "Wait-SambaReady.ps1"
    if (Test-Path $waitScript) {
        & $waitScript -TimeoutSeconds $TimeoutSeconds
        if ($LASTEXITCODE -ne 0) {
            Write-Failure "Samba AD did not become ready in time"
            Write-Host "${YELLOW}  Check logs: docker logs samba-ad-primary${NC}"
            exit 1
        }
    }
    else {
        Write-RunnerWarning "Wait-SambaReady.ps1 not found, waiting 60 seconds..."
        Start-Sleep -Seconds 60
    }
}

# Wait for Scenario 002 or Scenario 008 Samba AD containers if applicable
# For OpenLDAP and 389 Directory Server, the single container's wait is handled above
if ($scenarioNumber -in 2, 8 -and $usesSambaContainers) {
    Write-Step "Waiting for Samba AD Source to be ready..."
    $sourceReady = $false
    $elapsed = 0
    while (-not $sourceReady -and $elapsed -lt $TimeoutSeconds) {
        $status = docker inspect --format='{{.State.Health.Status}}' samba-ad-source 2>&1
        if ($status -eq "healthy") {
            $sourceReady = $true
            Write-Success "Samba AD Source is healthy"
        }
        else {
            Start-Sleep -Seconds 5
            $elapsed += 5
        }
    }
    if (-not $sourceReady) {
        Write-Failure "Samba AD Source did not become ready in time"
        Write-Host "${YELLOW}  Check logs: docker logs samba-ad-source${NC}"
        exit 1
    }

    Write-Step "Waiting for Samba AD Target to be ready..."
    $targetReady = $false
    $elapsed = 0
    while (-not $targetReady -and $elapsed -lt $TimeoutSeconds) {
        $status = docker inspect --format='{{.State.Health.Status}}' samba-ad-target 2>&1
        if ($status -eq "healthy") {
            $targetReady = $true
            Write-Success "Samba AD Target is healthy"
        }
        else {
            Start-Sleep -Seconds 5
            $elapsed += 5
        }
    }
    if (-not $targetReady) {
        Write-Failure "Samba AD Target did not become ready in time"
        Write-Host "${YELLOW}  Check logs: docker logs samba-ad-target${NC}"
        exit 1
    }
}
# Wait for JIM Web API
Write-Step "Waiting for JIM Web API to be ready..."
$jimApiReady = $false
$jimApiElapsed = 0
$jimApiUrl = "$($script:Lane.JimUrl)/api/v1/health"

while (-not $jimApiReady -and $jimApiElapsed -lt $TimeoutSeconds) {
    try {
        $healthResponse = Invoke-WebRequest -Uri $jimApiUrl -Method GET -TimeoutSec 5 -ErrorAction SilentlyContinue
        if ($healthResponse.StatusCode -eq 200) {
            $jimApiReady = $true
            Write-Success "JIM Web API is healthy (HTTP 200)"
        }
    }
    catch {
        # Ignore connection errors during startup
    }

    if (-not $jimApiReady) {
        Start-Sleep -Seconds 3
        $jimApiElapsed += 3
        if ($jimApiElapsed % 15 -eq 0) {
            Write-Step "  Still waiting for JIM Web API... (${jimApiElapsed}s / ${TimeoutSeconds}s)"
        }
    }
}

if (-not $jimApiReady) {
    Write-Failure "JIM Web API did not become ready within ${TimeoutSeconds}s"
    Write-Host "${YELLOW}  Check logs: docker logs $($script:Lane.WebContainer)${NC}"
    exit 1
}

$timings["4. Wait for Services"] = (Get-Date) - $step4Start

# Step 4a: Trust Samba AD certificates in the JIM certificate store (#1141)
# LDAPTLS_REQCERT=never no longer disables LDAPS certificate validation for jim.web / jim.worker, so
# every Samba AD scenario connection from here on is validated for real. Trust each running instance's
# self-signed CA (it doubles as its own CA) before any scenario setup script connects to it, so the
# very first LDAPS connection succeeds instead of failing with a validation error that reads exactly
# like "server unavailable". 389 Directory Server connects over LDAPS too (Password Modify needs a
# secure connection there), so its lab CA is trusted the same way. Skipped entirely for OpenLDAP-only
# runs, which connect unencrypted and have no certificate to trust. Both branches sit here, after the
# JIM Web API readiness wait above and the directory readiness waits before it, because the upload
# needs JIM up and docker cp needs the directory container running.
if ($DirectoryType -eq "SambaAD") {
    Write-Section "Step 4a: Trusting Samba AD Certificates"

    Add-SambaCertificateToJimStore -ContainerName "samba-ad-primary" -JIMUrl $script:Lane.JimUrl -ApiKey $apiKey

    # samba-ad-source / samba-ad-target only run under the scenario-002 / scenario-008 Compose profiles, and
    # may be left running across scenarios in -Scenario All mode (see Get-DirectoryConfig and
    # Clear-ConnectorFilesVolume's remarks on containers kept alive between scenarios). Detect with
    # docker ps rather than the scenario name, so a container kept alive from an earlier scenario in
    # this run is trusted too.
    foreach ($otherSambaContainer in @("samba-ad-source", "samba-ad-target")) {
        $otherSambaRunning = docker ps --filter "name=^/${otherSambaContainer}$" --format '{{.Names}}' 2>$null
        if ($otherSambaRunning) {
            Add-SambaCertificateToJimStore -ContainerName $otherSambaContainer -JIMUrl $script:Lane.JimUrl -ApiKey $apiKey
        }
    }
}
elseif ($DirectoryType -eq "DirectoryServer389") {
    Write-Section "Step 4a: Trusting the 389 Directory Server Lab CA"

    # One container hosts both suffixes, so one CA covers Primary, Source and Target alike.
    Add-DirsrvCertificateToJimStore -ContainerName "dirsrv-primary" -JIMUrl $script:Lane.JimUrl -ApiKey $apiKey
}
elseif ($isActiveDirectoryRun) {
    Write-Section "Step 4a: Trusting the Active Directory Domain Controller Certificates"

    # Each domain controller's self-signed LDAPS certificate is read off the wire (openssl s_client in the
    # toolbox), its Subject Alternative Names checked for the FQDN JIM will connect by, and uploaded to JIM's
    # certificate store, for every controller the scenario uses. The controllers were reverted and are ready
    # (Step 4), so each answers on 636.
    foreach ($adInstance in @("Primary", "Source", "Target")) {
        if (-not $script:AdLabContext.Configs.ContainsKey($adInstance)) { continue }
        Add-ActiveDirectoryCertificateToJimStore -DirectoryConfig $script:AdLabContext.Configs[$adInstance] -JIMUrl "http://localhost:5200" -ApiKey $apiKey
    }
}

# Step 4e (Active Directory, AD FS): set JIM up to sign people in through the lab's AD FS server, as a customer does
# before turning AD FS sign-in on (#2441), for the scenarios that use it:
#   1. register JIM on AD FS with Register-JIMIdentityProvider, from a host copy of the module checked to be this
#      commit's. The AD FS server was reverted to a baseline with no registration, so this is a fresh one with a new
#      client secret;
#   2. create the account that signs in as JIM's initial administrator, jim-sso-admin in dc-primary, with a password
#      drawn for this run;
#   3. recreate jim.web with all of it, through this process's environment (never a file), and wait for it: the
#      registration's oid claim matched to the built-in Object GUID attribute, and jim-sso-admin's objectGUID as the
#      initial administrator. Both only exist once the AD FS server and dc-primary answer, after JIM first started.
# The client secret and the password are masked in the log and removed from every artefact
# (Protect-ActiveDirectoryLabSecret).
if ($isActiveDirectoryRun -and $script:AdLabContext.Configs.ContainsKey("AdfsPrimary")) {
    Write-Section "Step 4e: Setting JIM Up to Sign People In Through AD FS"
    try {
        $moduleDigest = Get-ActiveDirectoryLabModuleDigest -RepositoryRoot $repoRoot
        Write-Step "Making sure the host holds this commit's JIM PowerShell module..."
        $moduleOutcome = Sync-ActiveDirectoryLabModule -ModuleDigest $moduleDigest
        Write-Success "The host's copy of the module is this commit's ($moduleOutcome)"
        Write-Step "Registering JIM on the AD FS server..."
        $adfsRegistration = Register-ActiveDirectoryLabIdentityProvider -FederationConfig $script:AdLabContext.Configs["AdfsPrimary"] `
            -Url (Get-ActiveDirectoryLabJimUrl) -ModuleDigest $moduleDigest
        Write-Success "JIM is registered on AD FS (portal client $($adfsRegistration.ClientId))"

        Write-Step "Creating the sign-in administrator in $($script:AdLabContext.Configs["Primary"].VmName)..."
        $adfsAdministrator = New-ActiveDirectoryLabSignInAdministrator -DirectoryConfig $script:AdLabContext.Configs["Primary"]
        Write-Success "$($adfsAdministrator.UserPrincipalName) created (objectGUID $($adfsAdministrator.ObjectGuid))"
    }
    catch {
        Write-Failure "Could not set JIM up to sign people in through AD FS: $($_.Exception.Message)"
        exit 1
    }

    Set-ActiveDirectoryLabSsoEnvironment -Registration $adfsRegistration
    Set-ActiveDirectoryLabSignInEnvironment -Registration $adfsRegistration -Administrator $adfsAdministrator
    Write-Step "Restarting jim.web with AD FS sign-in..."
    $webResult = docker compose @script:JimComposeArgs --profile with-db up -d jim.web 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Failure "Failed to restart jim.web with AD FS sign-in"
        Write-Host "${GRAY}$webResult${NC}"
        exit 1
    }
    if (-not (Wait-JimWebApiHealthy -Url $script:Lane.JimUrl -TimeoutSeconds $TimeoutSeconds)) {
        Write-Failure "JIM Web API did not become ready within ${TimeoutSeconds}s after restarting with AD FS sign-in"
        Write-Host "${YELLOW}  Check logs: docker logs $($script:Lane.WebContainer)${NC}"
        exit 1
    }
    Write-Success "jim.web signs people in through AD FS: $($adfsRegistration.ClaimType) matched to '$($adfsRegistration.MvAttribute)', $($adfsAdministrator.UserPrincipalName) as initial administrator"
}

# Step 4f (Active Directory, Entra ID): set JIM up to sign people in through the JIM test tenant in Microsoft Entra ID
# (#2367), for Scenario 035, as a customer does:
#   1. get a Microsoft Graph token: in GitHub Actions from the CI app's federated credential (GitHub's OIDC token for the
#      job, so nothing is stored), elsewhere from JIM_SSO_ENTRA_GRAPH_TOKEN (Get-EntraIdLabGraphToken);
#   2. register JIM in the tenant, or repair its registration, with this checkout's Register-JIMIdentityProvider, and
#      replace its client secret. The CI app owns the registration, so Application.ReadWrite.OwnedBy is all it needs;
#      the consent the registration depends on was given once by an administrator;
#   3. recreate jim.web with it, through this process's environment (never a file), with jim-test-admin's object ID
#      (JIM_SSO_ENTRA_ADMIN_OBJECT_ID) as the initial administrator, and wait for it.
# The client secret is masked in the log and removed from every artefact (Protect-ActiveDirectoryLabSecret).
if ($isActiveDirectoryRun -and (Test-ActiveDirectoryLabEntraIdScenario -ScenarioNumber $scenarioNumber)) {
    Write-Section "Step 4f: Setting JIM Up to Sign People In Through Entra ID"
    try {
        foreach ($name in 'JIM_SSO_ENTRA_TENANT_ID', 'JIM_SSO_ENTRA_CI_CLIENT_ID', 'JIM_SSO_ENTRA_ADMIN_OBJECT_ID') {
            if (-not [Environment]::GetEnvironmentVariable($name)) { throw "$name is not set: it comes from the jim-ad-lab environment." }
        }
        Write-Step "Getting a Microsoft Graph token for the test tenant..."
        $graphToken = Get-EntraIdLabGraphToken -TenantId $env:JIM_SSO_ENTRA_TENANT_ID -ClientId $env:JIM_SSO_ENTRA_CI_CLIENT_ID
        Write-Step "Registering JIM in the test tenant..."
        Import-Module (Join-Path $repoRoot 'src' 'JIM.PowerShell' 'JIM.psd1') -Force -ErrorAction Stop
        $entraRegistration = Register-EntraIdLabIdentityProvider -TenantId $env:JIM_SSO_ENTRA_TENANT_ID -AccessToken $graphToken
        Write-Success "JIM is registered in Entra ID (application $($entraRegistration.ClientId)): $(@($entraRegistration.Changes).Count) change(s)"
        foreach ($change in @($entraRegistration.Changes)) { Write-Host "${GRAY}    $change${NC}" }
    }
    catch {
        Write-Failure "Could not set JIM up to sign people in through Entra ID: $($_.Exception.Message)"
        exit 1
    }

    Set-EntraIdLabSsoEnvironment -Registration $entraRegistration -InitialAdmin $env:JIM_SSO_ENTRA_ADMIN_OBJECT_ID
    Write-Step "Restarting jim.web with Entra ID sign-in..."
    $webResult = docker compose @script:JimComposeArgs --profile with-db up -d jim.web 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Failure "Failed to restart jim.web with Entra ID sign-in"
        Write-Host "${GRAY}$webResult${NC}"
        exit 1
    }
    if (-not (Wait-JimWebApiHealthy -Url $script:Lane.JimUrl -TimeoutSeconds $TimeoutSeconds)) {
        Write-Failure "JIM Web API did not become ready within ${TimeoutSeconds}s after restarting with Entra ID sign-in"
        Write-Host "${YELLOW}  Check logs: docker logs $($script:Lane.WebContainer)${NC}"
        exit 1
    }
    Write-Success "jim.web signs people in through Entra ID: $($entraRegistration.ClaimType) matched to '$($entraRegistration.MvAttribute)', $($env:JIM_SSO_ENTRA_ADMIN_OBJECT_ID) as initial administrator"
}

# Step 4b: Prepare Samba AD for testing
# For Scenario 001, we need a clean Corp OU - delete if exists and recreate
# Scenario 002 uses TestUsers OU which is handled by the scenario setup script
# Skip when using snapshots — the snapshot already has populated data
# Scenarios 015 and 016 are excluded: they are database and SCIM scenarios with no directory. The
# set is the one the old "*Scenario1*" wildcard selected, carried over unchanged (#1762).
# S023 (Unique Value Generation) needs the same clean Corp OU as S001 when it runs live (no snapshot):
# its substrate is Setup-Scenario-001.ps1 -GenerateAccountName, and it supports Samba AD as well as
# OpenLDAP. S026 (Metaverse-Derived Attribute Flows) composes the same substrate.
if ($scenarioNumber -in 1, 10, 11, 12, 13, 14, 17, 18, 19, 23, 26 -and -not $script:UsingSnapshots -and $DirectoryType -eq "SambaAD") {
    Write-Section "Step 4b: Preparing Samba AD for Testing"

    # First, try to delete the Corp OU if it exists (to ensure clean state)
    Write-Step "Cleaning up any existing Corp OU..."
    $result = docker exec samba-ad-primary samba-tool ou delete "OU=Corp,DC=panoply,DC=local" --force-subtree-delete 2>&1
    if ($LASTEXITCODE -eq 0) {
        Write-Success "Deleted existing OU: Corp"
    }
    elseif ($result -match "No such object") {
        Write-Success "OU does not exist (clean state)"
    }
    else {
        Write-RunnerWarning "Could not delete OU Corp: $result (continuing anyway)"
    }

    # Create the Corp base OU and its sub-OUs (Users, Groups)
    Write-Step "Creating Corp OU structure..."
    $result = docker exec samba-ad-primary samba-tool ou create "OU=Corp,DC=panoply,DC=local" 2>&1
    if ($LASTEXITCODE -eq 0) {
        Write-Success "Created OU: Corp"
    }
    elseif ($result -match "already exists") {
        Write-Success "OU already exists: Corp"
    }
    else {
        Write-RunnerWarning "Failed to create OU Corp: $result"
    }

    # Create Users OU under Corp
    $result = docker exec samba-ad-primary samba-tool ou create "OU=Users,OU=Corp,DC=panoply,DC=local" 2>&1
    if ($LASTEXITCODE -eq 0) {
        Write-Success "Created OU: Users (under Corp)"
    }
    elseif ($result -match "already exists") {
        Write-Success "OU already exists: Users"
    }
    else {
        Write-RunnerWarning "Failed to create OU Users: $result"
    }

    # Create Groups OU under Corp
    $result = docker exec samba-ad-primary samba-tool ou create "OU=Groups,OU=Corp,DC=panoply,DC=local" 2>&1
    if ($LASTEXITCODE -eq 0) {
        Write-Success "Created OU: Groups (under Corp)"
    }
    elseif ($result -match "already exists") {
        Write-Success "OU already exists: Groups"
    }
    else {
        Write-RunnerWarning "Failed to create OU Groups: $result"
    }

    # The subtree delete above took the image's baked delegation over OU=Corp with it, so grant it
    # again: JIM provisions into this OU and would otherwise fail at export with an access error.
    # The Users and Groups OUs below Corp inherit the delegation.
    Write-Step "Delegating JIM's access over the Corp OU..."
    Grant-JimAdDelegation -ContainerName "samba-ad-primary" -ContainerDn "OU=Corp,DC=panoply,DC=local"
    Write-Success "Delegated JIM's access over OU: Corp"
}

# Step 4b (Active Directory): nothing to prepare. The baseline checkpoint the domain controllers were reverted to
# already holds a clean OU=Corp (with Users and Groups below it), delegated to JIM, so there is no Corp OU to
# delete and recreate and no delegation to re-grant.

# Step 4c (Active Directory): populate Scenario 8's Source and Target forests when Step 1 reverted them to
# baseline (no populated checkpoint for this template and populate script hash), then checkpoint the populated
# state as populated-<template>-<hash> so the next run reverts straight to it. The population is delivered as
# the domain administrator over LDAPS through the toolbox (Populate-SambaAD-Scenario-008.ps1 -DirectoryConfig);
# it runs here rather than in the scenario so that the checkpoint is taken between population and setup. With
# -SkipReset nothing was reverted, so nothing is decided here and the scenario populates for itself (idempotently).
$adPopulateEntries = @()
if ($isActiveDirectoryRun -and $script:AdLabPlan) {
    $adPopulateEntries = @($script:AdLabPlan | Where-Object { $_.NeedsPopulation })
}
if ($adPopulateEntries.Count -gt 0) {
    Write-Section "Step 4c: Populating the Active Directory Lab for Scenario 8"

    $adPopulateHash = Get-ActiveDirectoryLabPopulateHash -ScriptRoot $scriptRoot
    $adPopulatedCheckpoint = Get-ActiveDirectoryLabCheckpointName -Template $Template -Hash $adPopulateHash
    try {
        foreach ($adEntry in $adPopulateEntries) {
            Write-Step "Populating $($adEntry.VmName) ($($adEntry.Instance)) with the $Template template..."
            & "$scriptRoot/Populate-SambaAD-Scenario-008.ps1" -Template $Template -Instance $adEntry.Instance -DirectoryConfig $script:AdLabContext.Configs[$adEntry.Instance]
            if ($LASTEXITCODE -ne 0) {
                throw "Populate-SambaAD-Scenario-008.ps1 exited with code $LASTEXITCODE for $($adEntry.VmName)"
            }
        }
        foreach ($adEntry in $adPopulateEntries) {
            Invoke-ActiveDirectoryLabCheckpoint -VmName $adEntry.VmName -Checkpoint $adPopulatedCheckpoint
            Write-Success "$($adEntry.VmName): checkpoint '$adPopulatedCheckpoint' taken"
        }
    }
    catch {
        Write-Failure "Active Directory population failed: $($_.Exception.Message)"
        exit 1
    }
    $script:UsingAdLabCheckpoints = $true
}

# Step 4c: Populate OpenLDAP or 389 Directory Server with test data
# Both start empty from their base image (only base OUs from bootstrap), and both have snapshot
# images with pre-populated data, like Samba AD. This step populates live via Populate-OpenLDAP.ps1
# (shared by both; -DirectoryType selects the container, port and administrator binds) only when
# no snapshot was selected above ($script:UsingRfcDirectorySnapshots), for either directory.
# Skip for S001 — the target directory starts empty (HR-driven provisioning into clean directory).
# Skip for S008 — it has its own population script (Populate-OpenLDAP-Scenario-008.ps1) that only
# populates Source. The base script populates both suffixes, which would create pre-existing
# objects in Target and cause CouldNotJoinDueToExistingJoin errors during initial sync.
# Skip for S014 — it has its own population script (Populate-OpenLDAP-Scenario-014.ps1), called by
# Invoke-Scenario-014-AttributePriority.ps1 itself (self-populating, like S8), which seeds both
# suffixes with its own small deterministic six-user set sharing Employee IDs so they join.
# Skip for S019 — self-populating for the same reason (Populate-OpenLDAP-Scenario-019.ps1, called
# by Invoke-Scenario-019-AuxiliaryClasses.ps1).
# Skip for S022: self-populating (Populate-OpenLDAP-Scenario-022.ps1, called by
# Invoke-Scenario-022-OpenLdapPasswordPolicy.ps1), and its Scenario 001 substrate provisions into an
# ou=People that must start empty; the general population would fill it.
# Skip for S032 (Intra-type References): self-populating (Populate-OpenLDAP-Scenario-032.ps1), and it asserts on
# everything it provisions into an empty target suffix.
# Skip for S023 (Unique Value Generation): its substrate is Setup-Scenario-001.ps1
# -GenerateAccountName, and every value it asserts on is generated, not sourced, so the target
# directory must start empty exactly as it must for S001. S026 (Metaverse-Derived Attribute Flows) composes
# the same substrate and asserts on every account it provisions, so it too needs an empty directory.
# Skip for S033 (Initial Administrator Provisioning): it uses no directory, only two header-only files of its own.
# Skip for S039 and S040 (the Entra ID Connector at scale): they use no directory; the template sizes the tenant's population.
if ($isRfcDirectoryRun -and $scenarioNumber -notin 1, 8, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 22, 23, 26, 28, 29, 32, 33, 39, 40 -and -not $script:UsingRfcDirectorySnapshots) {
    Write-Section "Step 4c: Populating $DirectoryType with Test Data"
    Write-Step "Running Populate-OpenLDAP.ps1 -DirectoryType $DirectoryType -Template $Template..."
    $populateScript = Join-Path $scriptRoot "Populate-OpenLDAP.ps1"
    if (Test-Path $populateScript) {
        & $populateScript -Template $Template -DirectoryType $DirectoryType
        if ($LASTEXITCODE -ne 0) {
            Write-Failure "$DirectoryType population failed"
            exit 1
        }
        Write-Success "$DirectoryType populated with $Template template data"
    }
    else {
        Write-Failure "Populate-OpenLDAP.ps1 not found at $populateScript"
        exit 1
    }
}

# Step 4d: Disable change tracking if requested
if ($DisableChangeTracking) {
    Write-Step "Disabling change tracking via service settings API..."

    $modulePath = Join-Path $repoRoot "src" "JIM.PowerShell" "JIM.psd1"
    Remove-Module JIM -Force -ErrorAction SilentlyContinue
    Import-Module $modulePath -Force -ErrorAction Stop
    Connect-JIM -Url $script:Lane.JimUrl -ApiKey $apiKey | Out-Null

    Set-JIMServiceSetting -Key "ChangeTracking.CsoChanges.Enabled" -Value "false"
    Set-JIMServiceSetting -Key "ChangeTracking.MvoChanges.Enabled" -Value "false"

    Disconnect-JIM -ErrorAction SilentlyContinue
    Remove-Module JIM -Force -ErrorAction SilentlyContinue

    Write-Success "Change tracking disabled (CSO + MVO)"
}

# Step 5: Setup / Run test scenario
$step5Start = Get-Date

# Extract scenario number from name (e.g., "Scenario-001-HRToIdentityDirectory" -> "1")
$isScenario11 = ($scenarioNumber -eq 11)
$isScenario16 = ($scenarioNumber -eq 16)

if ($SetupOnly) {
    # SetupOnly mode: configure JIM with connected systems and sync rules, then stop
    Write-Section "Step 5: Setting Up Scenario Configuration (SetupOnly)"

    # Validate that a setup script exists for this scenario
    $setupScript = Get-IntegrationScenarioSetupScript -ScenarioNumber $scenarioNumber -SetupScriptsPath $scriptRoot

    if (-not $setupScript) {
        Write-RunnerWarning "No dedicated setup script found for '$Scenario'"
        Write-RunnerWarning "SetupOnly mode requires a Setup-Scenario*.ps1 script"
        Write-Host "${GRAY}Environment is running but not configured with scenario-specific connected systems.${NC}"
    }
    else {
        # Generate test data (CSV files) if scenario uses template-based data
        if ($templateRelevant) {
            Write-Step "Generating test data (Template: $Template)..."
            try {
                & "$scriptRoot/Get-OrGenerate-TestCSV.ps1" -Template $Template -OutputPath (Get-IntegrationTestDataPath)
                Write-Success "Test data generated"
            }
            catch {
                Write-Failure "Test data generation failed: $($_.Exception.Message)"
                exit 1
            }
        }

        # Run the scenario setup script to configure connected systems, sync rules, and run profiles
        Write-Step "Running scenario setup: $(Split-Path -Leaf $setupScript)..."
        $setupParams = @{
            JIMUrl = $script:Lane.JimUrl
            ApiKey = $apiKey
            Template = $Template
            DirectoryConfig = $script:DirectoryConfig
        }
        if ($PSBoundParameters.ContainsKey('ExportConcurrency')) {
            $setupParams.ExportConcurrency = $ExportConcurrency
        }
        if ($PSBoundParameters.ContainsKey('MaxExportParallelism')) {
            $setupParams.MaxExportParallelism = $MaxExportParallelism
        }
        # The switches the scenario itself passes to its setup (Scenario 001: generated and derived
        # identifiers, plus an Initial Password on the Active Directory lab), so the environment left for
        # exploration is the one the scenario runs against.
        $scenarioSetupParams = Get-IntegrationScenarioSetupParameters -ScenarioNumber $scenarioNumber -DirectoryType $script:DirectoryConfig.DirectoryType
        foreach ($key in $scenarioSetupParams.Keys) {
            $setupParams[$key] = $scenarioSetupParams[$key]
        }
        $config = & $setupScript @setupParams
        if ($config) {
            Write-Success "Scenario configured successfully"
        }
        else {
            Write-Failure "Scenario setup returned no configuration"
        }
    }

    $timings["5. Setup (SetupOnly)"] = (Get-Date) - $step5Start

    # Print a helpful summary for the user
    $endTime = Get-Date
    $duration = $endTime - $startTime

    Write-Banner "SetupOnly Complete - Environment Ready"
    Write-Host ""

    Write-Host "${GRAY}Services:${NC}"
    Write-Host "  JIM Web:            ${CYAN}http://localhost:5200${NC}"
    Write-Host "  JIM API:            ${CYAN}http://localhost:5200/api${NC}"
    Write-Host "  API Reference:      ${CYAN}http://localhost:5200/api/reference${NC}"
    Write-Host ""
    Write-Host "${GRAY}API Key:${NC}"
    Write-Host "  ${CYAN}$apiKey${NC}"
    Write-Host ""
    Write-Host "${GRAY}Scenario:${NC}              ${CYAN}$Scenario${NC}"
    if ($templateRelevant) {
        Write-Host "${GRAY}Template:${NC}              ${CYAN}$Template${NC}"
    }
    Write-Host ""
    Write-Host "${GRAY}To run tests manually:${NC}"
    Write-Host "  ${BLUE}pwsh test/integration/scenarios/Invoke-$Scenario.ps1 -Template $Template -ApiKey `"$apiKey`"${NC}"
    Write-Host ""
    Write-Host "${GRAY}To re-run with existing environment:${NC}"
    Write-Host "  ${BLUE}pwsh ./test/integration/Run-IntegrationTests.ps1 -Scenario `"$Scenario`" -Template $Template -SkipReset -SkipBuild${NC}"
    Write-Host ""

    # Docker Cleanup (prune unused images and build cache to prevent disk space accumulation)
    Write-Step "Pruning unused images and build cache (preserving snapshots)..."
    $imagePrune = Invoke-ImagePrunePreservingSnapshots
    $builderPrune = docker builder prune -af 2>&1
    $imageReclaimed = $imagePrune | Select-String "Total reclaimed space:\s*(.+)"
    $builderReclaimed = $builderPrune | Select-String "Total reclaimed space:\s*(.+)"
    $parts = @()
    if ($imageReclaimed) { $parts += "images: $($imageReclaimed.Matches[0].Groups[1].Value)" }
    if ($builderReclaimed) { $parts += "build cache: $($builderReclaimed.Matches[0].Groups[1].Value)" }
    if ($parts.Count -gt 0) {
        Write-Success "Reclaimed ($($parts -join ', '))"
    }

    # Performance Summary
    Write-Section "Performance Summary"
    Write-Host "${CYAN}Stage Timings:${NC}"

    $sortedTimings = [ordered]@{}
    foreach ($timing in $timings.GetEnumerator() | Sort-Object Name) { $sortedTimings[$timing.Name] = $timing.Value }
    $totalSeconds = [math]::Round(($timings.Values | Measure-Object -Property TotalSeconds -Sum).Sum, 1)
    Write-TimingChart -Timings $sortedTimings

    Write-Host ""
    Write-Host "${CYAN}Total Duration: ${NC}$($duration.ToString('hh\:mm\:ss')) (${totalSeconds}s)"
    Write-Host ""
    Write-Host "${GREEN}Environment is ready for use. No tests were executed.${NC}"
    Write-Host ""
    exit 0
}

Write-Section "Step 5: Running Test Scenario"

$scenarioScript = Join-Path $scriptRoot "scenarios" "Invoke-$Scenario.ps1"
if (-not (Test-Path $scenarioScript)) {
    Write-Failure "Scenario script not found: $scenarioScript"
    Write-Host "${GRAY}Available scenarios:${NC}"
    Get-ChildItem (Join-Path $scriptRoot "scenarios") -Filter "Invoke-*.ps1" | ForEach-Object {
        Write-Host "  - $($_.BaseName -replace 'Invoke-', '')" -ForegroundColor Gray
    }
    exit 1
}

# Check for unimplemented/deferred scenarios
$scenarioContent = Get-Content $scenarioScript -Raw
if ($scenarioContent -match 'Write-Host\s+"[\s]*NOT YET IMPLEMENTED[\s]*"') {
    Write-Failure "Scenario '$Scenario' is not yet implemented (deferred)"
    Write-Host "${GRAY}This scenario exists as a placeholder but has no test logic yet.${NC}"
    Write-Host "${GRAY}Select a different scenario or check the project backlog for status.${NC}"
    exit 1
}

$displayParams = @()
if ($PSBoundParameters.ContainsKey('ExportConcurrency')) { $displayParams += "-ExportConcurrency $ExportConcurrency" }
if ($PSBoundParameters.ContainsKey('MaxExportParallelism')) { $displayParams += "-MaxExportParallelism $MaxExportParallelism" }
if ($LogLevel) { $displayParams += "-LogLevel $LogLevel" }
if ($DisableChangeTracking) { $displayParams += "-DisableChangeTracking" }
if ($displayParams.Count -gt 0) {
    Write-Step "Running: Invoke-$Scenario.ps1 -Template $Template -Step $Step $($displayParams -join ' ')"
} else {
    Write-Step "Running: Invoke-$Scenario.ps1 -Template $Template -Step $Step"
}
Write-Host ""

# Capture scenario console output to a log file for diagnostics.
# The log preserves all PASSED/FAILED step details, warnings, and errors that would
# otherwise only be visible in the live console output.
# Uses Start-Transcript because scenario scripts use Write-Host which bypasses the
# standard output pipeline (Tee-Object/redirection cannot capture Write-Host output).
$logDir = Join-Path $scriptRoot "results" "logs"
if (-not (Test-Path $logDir)) {
    New-Item -ItemType Directory -Path $logDir -Force | Out-Null
}
$logTimestamp = (Get-Date).ToString("yyyy-MM-dd_HHmmss")
$scenarioLogFile = Join-Path $logDir "$Scenario-$Template$($script:ResultNameTag)-$logTimestamp.log"

Start-Transcript -Path $scenarioLogFile -Append | Out-Null
$transcriptActive = $true
try {

# Log resolved configuration so the transcript is self-contained and reviewable
Write-Host ""
Write-Host "-----------------------------------------------------------------"
Write-Host "  Test Configuration (resolved)"
Write-Host "-----------------------------------------------------------------"
Write-Host ""
Write-Host "  Scenario:                $Scenario"
if ($templateRelevant) {
    Write-Host "  Template:                $Template"
} else {
    Write-Host "  Template:                N/A (scenario uses fixed test data)"
}
Write-Host "  Step:                    $Step"
Write-Host "  Directory Type:          $DirectoryType"
if ($script:DirectoryConfig -and $script:DirectoryConfig.JimBindDN) {
    Write-Host "  JIM Bind Identity:       $($script:DirectoryConfig.JimBindDN)"
}
Write-Host "  Skip Reset:              $SkipReset"
Write-Host "  Skip Build:              $SkipBuild"
Write-Host "  Setup Only:              $SetupOnly"
if ($PSBoundParameters.ContainsKey('ExportConcurrency')) {
    Write-Host "  LDAP Export Concurrency: $ExportConcurrency"
} else {
    Write-Host "  LDAP Export Concurrency: (JIM default: 4)"
}
if ($PSBoundParameters.ContainsKey('MaxExportParallelism')) {
    Write-Host "  Max Export Parallelism:  $MaxExportParallelism"
} else {
    Write-Host "  Max Export Parallelism:  (JIM default: 1)"
}
Write-Host "  Service Timeout:         ${TimeoutSeconds}s"
if ($LogLevel) {
    Write-Host "  Log Level:               $LogLevel"
} else {
    Write-Host "  Log Level:               (from .env)"
}
if ($DisableChangeTracking) {
    Write-Host "  Change Tracking:         Disabled"
} else {
    Write-Host "  Change Tracking:         Enabled"
}
if ($CaptureMetrics) {
    Write-Host "  Capture Metrics:         Yes"
}
if ($metricsStreamingEnabled) {
    Write-Host "  Metrics Streaming:       Enabled ($($env:JIM_BENCH_API_URL))"
    Write-Host "  Metrics Run ID:          $metricsRunId"
}
if ($isScenario11) {
    $tierLabel = if ($Quick) { 'Quick' } elseif ($Exhaustive) { 'Exhaustive' } else { 'Default' }
    Write-Host "  Coverage Tier:           $tierLabel"
    if ($PSBoundParameters.ContainsKey('OperatorFilter') -and -not [string]::IsNullOrWhiteSpace($OperatorFilter)) {
        Write-Host "  Operator Filter:         $OperatorFilter"
    }
    if ($PSBoundParameters.ContainsKey('IncludeNegativeCells')) {
        Write-Host "  Include Negative Cells:  $IncludeNegativeCells"
    }
}

if ($isScenario16) {
    $matrixTier = if ($Quick) { 'Quick' } elseif ($FullMatrix) { 'Full matrix (includes the scale import)' } else { 'Default' }
    Write-Host "  Database Provider:       $Provider"
    Write-Host "  Coverage Tier:           $matrixTier"
}
if ($IgnoreSnapshots) {
    Write-Host "  Ignore Snapshots:        Yes"
}
Write-Host ""

# Build scenario invocation params — only pass export tuning params to scenarios that accept them
$scenarioParams = @{
    Template = $Template
    Step = $Step
    ApiKey = $apiKey
    DirectoryConfig = $script:DirectoryConfig
}

# Skip population if using snapshot images (Samba AD, or an RFC directory snapshot: OpenLDAP or
# 389 Directory Server).
# Scenarios 014, 019 and 022 are excluded: each self-populates its own bespoke OpenLDAP dataset
# (Populate-OpenLDAP-Scenario-014.ps1 / -Scenario-019.ps1 / -Scenario-022.ps1) and has no snapshot of
# its own, so it must ALWAYS populate. Without this guard, an "All" regression that snapshots an
# unrelated scenario earlier in the same process leaves $script:UsingSnapshots set when their
# turn comes, which would wrongly pass SkipPopulate to the scenario and leave its directory empty, so the
# Employee ID join finds nothing (14, 19) or the policy fixture is missing (22). Mirrors the
# exclusions already on the snapshot-detection and general-population guards above.
if (($script:UsingSnapshots -or $script:UsingRfcDirectorySnapshots -or $script:UsingAdLabCheckpoints) -and $scenarioNumber -notin 14, 19, 22, 32) {
    $scenarioParams.SkipPopulate = $true
}

# Export tuning params only apply to scenarios that accept them and have LDAP exports
# Scenarios 001, 002, 008: pass through to their setup scripts
# Scenario 006: passes through to its internal Setup-Scenario-001 call
$scenariosAcceptingExportParams = @(1, 2, 6, 8, 10)
if ($scenarioNumber -and $scenariosAcceptingExportParams -contains $scenarioNumber) {
    if ($PSBoundParameters.ContainsKey('ExportConcurrency')) {
        $scenarioParams.ExportConcurrency = $ExportConcurrency
    }
    if ($PSBoundParameters.ContainsKey('MaxExportParallelism')) {
        $scenarioParams.MaxExportParallelism = $MaxExportParallelism
    }
}

# Scenario 011 (Scoping Criteria Matrix) accepts -Quick, -Exhaustive, -OperatorFilter,
# -IncludeNegativeCells. Only pass these when running Scenario 011; other scenarios
# don't define them and would error on unexpected parameters.
if ($isScenario11) {
    if ($Quick)       { $scenarioParams.Quick = $true }
    if ($Exhaustive)  { $scenarioParams.Exhaustive = $true }
    if ($PSBoundParameters.ContainsKey('OperatorFilter') -and -not [string]::IsNullOrWhiteSpace($OperatorFilter)) {
        $scenarioParams.OperatorFilter = $OperatorFilter
    }
    if ($PSBoundParameters.ContainsKey('IncludeNegativeCells')) {
        $scenarioParams.IncludeNegativeCells = $IncludeNegativeCells
    }
}

# Scenario 016 (JIM SQL Connector matrix) accepts -Provider, -Quick and -FullMatrix. Gated the same way
# as Scenario 011's switches: a scenario that does not declare a parameter fails the splat outright.
if ($isScenario16) {
    $scenarioParams.Provider = $Provider
    if ($Quick)      { $scenarioParams.Quick = $true }
    if ($FullMatrix) { $scenarioParams.FullMatrix = $true }
}

# Start metrics streaming background job (if enabled).
# $metricsRunId / $metricsStreamJob / $metricsHostFingerprint were pre-declared
# earlier alongside $metricsStreamingEnabled so the resolved-config banner can
# reference them under Set-StrictMode.
if ($metricsStreamingEnabled) {
    Write-Step "Capturing host fingerprint..."
    $metricsHostFingerprint = & "$scriptRoot/Get-HostFingerprint.ps1"

    Write-Step "Starting metrics streaming to $($env:JIM_BENCH_API_URL)..."
    # Stream-WorkerLogs.ps1 follows the worker container via `docker logs -f`,
    # not the bind-mounted log file. The file sink writes CLEF JSON, which the
    # bench server-side parser (a port of the runner's Step 6 regex) cannot
    # ingest; the docker logs plaintext output matches the parser format.
    $metricsStreamJob = Start-Job -FilePath "$scriptRoot/Stream-WorkerLogs.ps1" -ArgumentList @(
        $script:Lane.WorkerContainer,
        $env:JIM_BENCH_API_URL,
        $env:JIM_BENCH_API_KEY,
        $metricsRunId,
        $Scenario,
        $Template,
        $metricsHostFingerprint.hostClass
    )
    Write-Success "Metrics streaming started (Run ID: $metricsRunId)"
}

# Start docker stats capture as a detached pwsh process so we can correlate per-container
# memory and CPU with the scenario phases. Uses Start-Process rather than Start-Job
# because Start-Job's runspace adds unnecessary overhead for a fire-and-forget script.
# NOTE (#918): "pwsh" resolves via PATH to the .NET global-tool SHIM, which spawns the real
# `dotnet .../pwsh.dll` sampler as a child it never forwards signals to. The Process handle
# below therefore cannot be used to stop the sampler; stopping is done via the stop-file in
# the finally block, with -ParentPid as the crash safety net (the sampler self-exits when
# this runner process dies).
$dockerStatsProcess = $null
$dockerStatsPath = $null
if (Get-Command docker -ErrorAction SilentlyContinue) {
    $dockerStatsPath = Join-Path $scriptRoot "results" "docker-stats-$Scenario-$Template$($script:ResultNameTag)-$(Get-Date -Format 'yyyy-MM-dd_HHmmss').csv"
    Write-Step "Starting docker stats capture -> $dockerStatsPath"
    $dockerStatsArgs = @(
        "-NoProfile", "-File", "$scriptRoot/Capture-DockerStats.ps1",
        "-OutputPath", $dockerStatsPath, "-IntervalSeconds", "2",
        "-ParentPid", "$PID"
    )
    if ($script:Lane.Active) {
        # A lane records its own stack only: its JIM containers and its directory's containers.
        $laneStatsContainers = @($script:Lane.WebContainer, $script:Lane.WorkerContainer, $script:Lane.SchedulerContainer,
            $script:Lane.DatabaseContainer, $script:Lane.KeycloakContainer) + @($script:Lane.DirectoryContainers)
        $dockerStatsArgs += @("-Containers", ($laneStatsContainers -join ','))
    }
    $dockerStatsProcess = Start-Process -FilePath 'pwsh' -ArgumentList $dockerStatsArgs -PassThru -RedirectStandardOutput "$dockerStatsPath.stdout.log" -RedirectStandardError "$dockerStatsPath.stderr.log"
}

# Start the connector-files volume auditor. inotifywait sidecar logs every
# write/create/delete/rename to jim-connector-files-volume so we can pin down
# any out-of-band writers that the transcript can't name. See the 08:47:22
# Scale100k50Groups incident for the failure mode this was added to diagnose.
$volumeAuditLogPath = Join-Path $scriptRoot "results" "volume-audit-$Scenario-$Template$($script:ResultNameTag)-$(Get-Date -Format 'yyyy-MM-dd_HHmmss').log"
Write-Step "Starting connector-files volume auditor -> $volumeAuditLogPath"
$volumeAuditor = Start-ConnectorVolumeAuditor -LogPath $volumeAuditLogPath

# Start the docker events capture. Streams all container/image/volume lifecycle
# events to disk so throwaway `docker run` calls (our busybox seed helper,
# rogue calls from other sessions) can be identified retroactively.
$dockerEventsLogPath = Join-Path $scriptRoot "results" "docker-events-$Scenario-$Template$($script:ResultNameTag)-$(Get-Date -Format 'yyyy-MM-dd_HHmmss').log"
Write-Step "Starting docker events capture -> $dockerEventsLogPath"
$dockerEventsProcess = Start-DockerEventsCapture -LogPath $dockerEventsLogPath

# Start the JIM error watcher. This tails jim.web / jim.worker / jim.scheduler
# logs for Error/Fatal level lines (text-template '[HH:mm:ss ERR]'/'[HH:mm:ss FTL]'
# markers and CLEF '"@l":"Error"'/'"@l":"Fatal"') and writes any matches to a
# sentinel file. Start-JIMRunProfile -Wait loops check the sentinel between polls
# (via the JIM_RUNPROFILE_ABORT_SENTINEL env var) so a stalled activity
# accompanied by an error aborts immediately rather than polling forever.
$errWatcherSentinel = Join-Path $scriptRoot "results" "errors-$Scenario-$Template$($script:ResultNameTag)-$(Get-Date -Format 'yyyy-MM-dd_HHmmss').log"
Write-Step "Starting JIM error watcher (sentinel: $errWatcherSentinel)"
# Error lines a scenario step provokes on purpose are declared by the step (Add-JimExpectedError) into this
# file; the watcher's jobs and the end-of-run scan both read it, so a declared line inside its step's window
# neither aborts a Run Profile wait nor fails the run. Created empty so a stale file from a re-run cannot excuse
# anything.
$expectedErrorsPath = Join-Path $scriptRoot "results" "expected-errors-$Scenario-$Template$($script:ResultNameTag)-$(Get-Date -Format 'yyyy-MM-dd_HHmmss').jsonl"
Set-Content -Path $expectedErrorsPath -Value '' -NoNewline -Encoding UTF8
$env:JIM_EXPECTED_ERRORS_PATH = $expectedErrorsPath
# Activities the Worker warned were short of memory are passed rather than failed (see Assert-ActivitySuccess) and
# recorded here, so the summary can say the host was near its limit beside the verdict.
$memoryWarningsPath = Join-Path $scriptRoot "results" "memory-warnings-$Scenario-$Template$($script:ResultNameTag)-$(Get-Date -Format 'yyyy-MM-dd_HHmmss').log"
Set-Content -Path $memoryWarningsPath -Value '' -NoNewline -Encoding UTF8
$env:JIM_MEMORY_WARNINGS_PATH = $memoryWarningsPath
$errWatcher =Start-JimErrorWatcher -SentinelPath $errWatcherSentinel -Since $step5Start -ExpectedErrorsPath $expectedErrorsPath
$env:JIM_RUNPROFILE_ABORT_SENTINEL = $errWatcherSentinel

try {
    # Not `& $scenarioScript; $scenarioExitCode = $LASTEXITCODE`. PowerShell does not set
    # $LASTEXITCODE for a .ps1 that returns rather than exits, so that read picked up
    # whatever the last native command inside the scenario had left behind and the
    # scenario's own verdict was never consulted. See Invoke-IntegrationScenario and #1382.
    $scenarioOutcome = Invoke-IntegrationScenario -Path $scenarioScript -Parameters $scenarioParams
    $scenarioExitCode = $scenarioOutcome.ExitCode
}
catch {
    $scenarioExitCode = 1
    Write-Host ""
    Write-Host "${RED}✗ Scenario failed with error: $_${NC}"
    Write-Host ""
}
finally {
    if ($dockerStatsPath) {
        # Signal the sampler to exit on its own (it checks for this file every interval),
        # then reap any survivor by command-line identity. Stop-Process on the stored PID
        # is useless here: it only reaches the .NET global-tool shim, never the dotnet
        # child that actually runs the sampler (#918).
        New-Item -ItemType File -Path "$dockerStatsPath.stop" -Force | Out-Null
        Start-Sleep -Seconds 3   # one sample interval plus margin for a graceful exit

        # Scope the pattern to script name + this run's output path so the match can never
        # hit this runner's own command line; keep the $PID guard as belt and braces.
        $samplerPattern = [regex]::Escape('Capture-DockerStats.ps1') + '.*' + [regex]::Escape($dockerStatsPath)
        Get-Process -ErrorAction SilentlyContinue |
            Where-Object { $_.Id -ne $PID -and $_.CommandLine -and $_.CommandLine -match $samplerPattern } |
            Stop-Process -Force -ErrorAction SilentlyContinue
        if ($dockerStatsProcess -and -not $dockerStatsProcess.HasExited) {
            # The shim parent, if still around, is harmless but tidy it anyway.
            Stop-Process -Id $dockerStatsProcess.Id -Force -ErrorAction SilentlyContinue
        }
        Remove-Item "$dockerStatsPath.stop" -Force -ErrorAction SilentlyContinue
    }
    if ($dockerStatsPath -and (Test-Path $dockerStatsPath)) {
        # Wrap with @(...) so a zero- or one-line file doesn't trip Set-StrictMode:
        # Get-Content returns $null for an empty file and a single string for a
        # one-line file, neither of which expose a usable .Count property.
        $rowCount = @(Get-Content $dockerStatsPath).Count - 1
        if ($rowCount -lt 0) { $rowCount = 0 }
        # Only claim "stopped" when no sampler for this run survives; a survivor means the
        # CSV keeps growing and past-run data cannot be trusted (#918).
        $samplerPattern = [regex]::Escape('Capture-DockerStats.ps1') + '.*' + [regex]::Escape($dockerStatsPath)
        $samplerSurvivors = @(Get-Process -ErrorAction SilentlyContinue |
            Where-Object { $_.Id -ne $PID -and $_.CommandLine -and $_.CommandLine -match $samplerPattern })
        if ($samplerSurvivors.Count -eq 0) {
            Write-Step "Docker stats capture stopped ($rowCount samples recorded)"
        }
        else {
            Write-RunnerWarning "Docker stats sampler survived the stop (PIDs: $($samplerSurvivors.Id -join ', ')); the CSV may keep growing"
        }
    }

    # Stop the connector-files volume auditor and record the line count so
    # reviewers can tell at a glance whether anything wrote to the volume.
    try {
        $auditLineCount = Stop-ConnectorVolumeAuditor -Handle $volumeAuditor
        if ($volumeAuditor) {
            Write-Step "Volume auditor stopped ($auditLineCount events recorded in $volumeAuditLogPath)"
        }
    }
    catch {
        Write-Host "${YELLOW}  Warning: volume auditor stop failed: $_${NC}"
    }

    # Stop the docker events capture.
    try {
        $eventLineCount = Stop-DockerEventsCapture -Process $dockerEventsProcess -LogPath $dockerEventsLogPath
        if ($dockerEventsProcess) {
            Write-Step "Docker events capture stopped ($eventLineCount events recorded in $dockerEventsLogPath)"
        }
    }
    catch {
        Write-Host "${YELLOW}  Warning: docker events capture stop failed: $_${NC}"
    }

    # Stop the live watcher and run the post-scenario belt-and-braces scan.
    # Always run these, even if the scenario threw; we want to know whether JIM
    # logged errors regardless of how the scenario ended.
    $capturedLines = @()
    if ($errWatcher) {
        $capturedLines = @(Stop-JimErrorWatcher -Handle $errWatcher)
    }
    Remove-Item Env:JIM_RUNPROFILE_ABORT_SENTINEL -ErrorAction SilentlyContinue

    if ($capturedLines.Count -gt 0) {
        Write-Host ""
        Write-Host "${RED}✗ JIM error watcher captured $($capturedLines.Count) Error/Fatal line(s) during the scenario:${NC}"
        foreach ($line in $capturedLines | Select-Object -First 10) {
            Write-Host "    $line" -ForegroundColor Red
        }
        if ($capturedLines.Count -gt 10) {
            Write-Host "    ... ($($capturedLines.Count - 10) more in $errWatcherSentinel)" -ForegroundColor Red
        }
        Write-Host ""
        $scenarioExitCode = 1
    }

    # Belt-and-braces: one-shot scan in case the live watcher missed shutdown-race lines.
    try {
        Assert-NoWorkerErrors -Since $step5Start -ExpectedErrorsPath $expectedErrorsPath
    }
    catch {
        Write-Host "${RED}✗ Post-scenario log scan failed: $_${NC}"
        $scenarioExitCode = 1
    }

    # A service the kernel killed for lack of memory logs nothing on its way out, so neither scan above can see it;
    # its restart can, and the failure then names the cause.
    try {
        Assert-JimServicesNotRestarted -Since $step5Start
    }
    catch {
        Write-Host "${RED}✗ Post-scenario restart check failed: $_${NC}"
        $scenarioExitCode = 1
    }
    Remove-Item Env:JIM_EXPECTED_ERRORS_PATH -ErrorAction SilentlyContinue

    # Invariant sweep across EVERY Connected System, not just the ones the scenario asserts on: a defect is
    # happiest in the system nobody is looking at (see Assert-SyncStateInvariants). Always run, whatever the
    # scenario's own outcome, so a scenario failure does not hide a state defect behind it.
    try {
        Assert-SyncStateInvariants
        Write-Step "Synchronisation state invariants hold across all Connected Systems"
    }
    catch {
        Write-Host "${RED}✗ Post-scenario invariant sweep failed: $_${NC}"
        $scenarioExitCode = 1
    }

    # The next run resets the stack, and with it the item error messages that say what went wrong, so a failed
    # scenario's are written out now, while its database still holds them.
    if ($scenarioExitCode -ne 0) {
        $failureDiagnosticsPath = Join-Path $scriptRoot "results" "failure-diagnostics-$Scenario-$Template$($script:ResultNameTag)-$(Get-Date -Format 'yyyy-MM-dd_HHmmss').json"
        try {
            $captured = Export-FailedScenarioDiagnostics -Path $failureDiagnosticsPath
            Write-Step "Failure diagnostics saved to: $failureDiagnosticsPath ($($captured.Activities) Activities not cleanly complete, $($captured.Items) errored execution items)"
        }
        catch {
            Write-RunnerWarning "Could not capture failure diagnostics: $_"
        }
    }
}
$timings["5. Run Tests"] = (Get-Date) - $step5Start

Write-Host ""
Write-Step "Scenario log saved to: $scenarioLogFile"

# Step 6: Capture Performance Metrics
$step6Start = Get-Date
$currentFile = $null
Write-Section "Step 6: Capturing Performance Metrics"

# Skip detailed metrics capture for large templates - parsing the worker logs becomes
# prohibitively expensive (CPU and memory) due to the volume of DiagnosticListener lines.
# Use -CaptureMetrics to force capture regardless of template size.
$metricsSkippedTemplates = @("MediumLarge", "Large", "Scale100k50Groups", "Scale200k55Groups", "Scale500k65Groups", "Scale750k70Groups", "Scale1m80Groups", "Scale100k5kGroups", "Scale200k10kGroups", "Scale500k25kGroups", "Scale750k40kGroups", "Scale1m60kGroups")
if ($Template -in $metricsSkippedTemplates -and -not $CaptureMetrics) {
    Write-RunnerWarning "Skipping detailed performance metrics for '$Template' template (log volume too large for efficient parsing)"
    Write-Step "Use -CaptureMetrics to force capture (this will be slow)"

    # Save wall-clock duration so we can still compare total run time between runs
    $testDurationMs = $timings["5. Run Tests"].TotalMilliseconds
    Write-Step "Recording wall-clock duration for performance comparison..."

    $wallClockMetrics = @{
        Timestamp = (Get-Date).ToString("yyyy-MM-dd HH:mm:ss")
        Scenario = $Scenario
        Template = $Template
        Step = $Step
        WallClockOnly = $true
        TestDurationMs = $testDurationMs
        Operations = @()
    }
    if ($script:AdLabGuestBuilds) {
        # The domain controllers' guest operating system builds, by machine name (Active Directory runs only).
        $wallClockMetrics.DomainControllerBuilds = $script:AdLabGuestBuilds
    }

    # Create performance results directory (per hostname)
    $hostname = [System.Net.Dns]::GetHostName()
    $perfDir = Join-Path $scriptRoot "results" "performance" $hostname
    if (-not (Test-Path $perfDir)) {
        New-Item -ItemType Directory -Path $perfDir -Force | Out-Null
    }

    # Save current wall-clock metrics
    $timestamp = (Get-Date).ToString("yyyy-MM-dd_HHmmss")
    $currentFile = Join-Path $perfDir "$Scenario-$Template$($script:ResultNameTag)$($script:PerfModeSuffix)-$timestamp.json"
    $wallClockMetrics | ConvertTo-Json -Depth 10 | Set-Content $currentFile
    Write-Success "Saved wall-clock metrics to: results/performance/$hostname/$Scenario-$Template$($script:ResultNameTag)$($script:PerfModeSuffix)-$timestamp.json"

    # Find most recent previous baseline (excluding current run)
    $previousFiles = Get-ChildItem $perfDir -Filter "$Scenario-$Template$($script:ResultNameTag)$($script:PerfModeSuffix)-*.json" |
        Where-Object { $_.Name -ne "$Scenario-$Template$($script:ResultNameTag)$($script:PerfModeSuffix)-$timestamp.json" } |
        # Same mode and settings only: a durable or tuned (-db-...) run shares this prefix but must not be the baseline.
        Where-Object { $_.Name -match ('^' + [regex]::Escape("$Scenario-$Template$($script:ResultNameTag)$($script:PerfModeSuffix)-") + '\d{4}-\d{2}-\d{2}_\d{6}\.json$') } |
        Where-Object { $script:ResultNameTag -ne "" -or $_.Name -notmatch $script:LaneResultNamePattern } |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1

    if ($previousFiles) {
        $baseline = Get-Content $previousFiles.FullName | ConvertFrom-Json

        # Determine baseline duration - could be a wall-clock-only file or a full metrics file
        $baselineDurationMs = if ($null -ne $baseline.TestDurationMs) {
            $baseline.TestDurationMs
        }
        elseif ($baseline.Operations -and $baseline.Operations.Count -gt 0) {
            # Full metrics file - sum the top-level operation durations as an approximation
            ($baseline.Operations | Where-Object { -not $_.Parent } | Measure-Object -Property DurationMs -Sum).Sum
        }
        else {
            $null
        }

        if ($null -ne $baselineDurationMs -and $baselineDurationMs -gt 0) {
            Write-Host ""
            Write-Host "${CYAN}Performance Comparison (Wall-Clock):${NC}"
            Write-Host "${GRAY}(Detailed per-operation breakdown skipped for large templates)${NC}"
            Write-Host ""

            $delta = $testDurationMs - $baselineDurationMs
            $percentChange = ($delta / $baselineDurationMs) * 100

            $symbol = if ($delta -lt 0) { "↓" } elseif ($delta -gt 0) { "↑" } else { "=" }
            $colour = if ($delta -lt 0) { $GREEN } elseif ($delta -gt ($baselineDurationMs * 0.1)) { $RED } else { $YELLOW }

            # Format durations as friendly time strings
            function Format-WallClockTime {
                param([double]$Ms)
                if ($Ms -lt 1000) { return "$($Ms.ToString('F1'))ms" }
                elseif ($Ms -lt 60000) { return "$([math]::Round($Ms / 1000, 1))s" }
                else {
                    $totalSecs = [int]($Ms / 1000)
                    $mins = [Math]::Floor($totalSecs / 60)
                    $secs = $totalSecs % 60
                    if ($secs -eq 0) { return "${mins}m" }
                    return "${mins}m ${secs}s"
                }
            }

            $currentFormatted = Format-WallClockTime -Ms $testDurationMs
            $baselineFormatted = Format-WallClockTime -Ms $baselineDurationMs
            $deltaFormatted = Format-WallClockTime -Ms ([Math]::Abs($delta))

            $deltaSign = if ($delta -lt 0) { "-" } elseif ($delta -gt 0) { "+" } else { "" }

            Write-Host ("  {0,-35} {1,12}  {2}{3} {4}{5} ({6:+0.0;-0.0;0}%)${NC}" -f `
                "Total Test Duration", $currentFormatted, $colour, $symbol, $deltaSign, $deltaFormatted, $percentChange)
            Write-Host ("  {0,-35} {1,12}" -f "Previous Baseline", $baselineFormatted)

            Write-Host ""
            Write-Host "${GRAY}Baseline: $($previousFiles.Name) ($($baseline.Timestamp))${NC}"
        }
    }
    else {
        Write-Host ""
        Write-Host "${YELLOW}No previous baseline found for comparison.${NC}"
        Write-Host "${GRAY}This is the first performance capture for $Scenario-$Template$($script:ResultNameTag)$($script:PerfModeSuffix) on $hostname${NC}"
    }
}
else {
Write-Step "Extracting diagnostic timing from worker logs..."

# Capture worker logs with diagnostic output
$workerLogs = docker logs $script:Lane.WorkerContainer 2>&1 | Where-Object { $_ -match "DiagnosticListener:" }

# Parse metrics into structured data using parallel processing
$metrics = @{
    Timestamp = (Get-Date).ToString("yyyy-MM-dd HH:mm:ss")
    Scenario = $Scenario
    Template = $Template
    Step = $Step
    TestDurationMs = $timings["5. Run Tests"].TotalMilliseconds
    Operations = @()
}
if ($script:AdLabGuestBuilds) {
    # The domain controllers' guest operating system builds, by machine name (Active Directory runs only).
    $metrics.DomainControllerBuilds = $script:AdLabGuestBuilds
}

# Use parallel processing for log parsing (PowerShell 7+)
$operations = $workerLogs | ForEach-Object -Parallel {
    $logLine = $_
    # Example: DiagnosticListener: [SLOW] Parent > Child completed in 1234.56ms [connectedSystemId=1, objectCount=100]
    # Or: DiagnosticListener: OperationName completed in 1234.56ms [tags]
    if ($logLine -match 'DiagnosticListener:\s+(?:\[SLOW\]\s+)?(?:(.+?)\s+>\s+)?(.+?)\s+completed in\s+([\d.]+)ms(?:\s+\[(.*)\])?') {
        $parentName = $Matches[1]  # May be empty for root operations
        $operationName = $Matches[2]
        $durationMs = [double]$Matches[3]
        $tags = $Matches[4]

        $operation = @{
            Parent = if ($parentName) { $parentName } else { $null }
            Name = $operationName
            DurationMs = $durationMs
            Tags = @{}
        }

        # Parse tags if present (e.g., "connectedSystemId=1, objectCount=100")
        if ($tags) {
            $tagPairs = $tags -split ',\s*'
            foreach ($tagPair in $tagPairs) {
                if ($tagPair -match '(.+?)=(.+)') {
                    $operation.Tags[$Matches[1]] = $Matches[2]
                }
            }
        }

        # Return the operation (will be collected)
        $operation
    }
} -ThrottleLimit ([Environment]::ProcessorCount)

# Add parsed operations to metrics
if ($operations) {
    $metrics.Operations = @($operations)
}

if ($metrics.Operations.Count -eq 0) {
    Write-RunnerWarning "No performance metrics found in worker logs"

    # A scenario that runs no synchronisation (an identity provider check, say) logs no timings. Its duration and
    # domain controller builds are still saved, wall-clock only, as for the large templates above: the AD lab's run
    # summary counts a single-scenario run from this file, and without it reports that no scenarios ran.
    $metrics.WallClockOnly = $true
    $hostname = [System.Net.Dns]::GetHostName()
    $perfDir = Join-Path -Path $scriptRoot -ChildPath "results" -AdditionalChildPath "performance", $hostname
    if (-not (Test-Path $perfDir)) {
        New-Item -ItemType Directory -Path $perfDir -Force | Out-Null
    }
    $timestamp = (Get-Date).ToString("yyyy-MM-dd_HHmmss")
    $currentFile = Join-Path $perfDir "$Scenario-$Template$($script:ResultNameTag)$($script:PerfModeSuffix)-$timestamp.json"
    $metrics | ConvertTo-Json -Depth 10 | Set-Content $currentFile
    Write-Success "Saved wall-clock metrics to: results/performance/$hostname/$Scenario-$Template$($script:ResultNameTag)$($script:PerfModeSuffix)-$timestamp.json"
}
else {
    Write-Success "Captured $($metrics.Operations.Count) operation timings"

    # Display hierarchical tree view of operations
    Write-Host ""
    Write-Host "${CYAN}Performance Breakdown (Hierarchical):${NC}"
    Write-Host "${GRAY}Note: Times show CUMULATIVE totals across all invocations. Child totals may exceed${NC}"
    Write-Host "${GRAY}parent totals when operations are called multiple times within loops (e.g., per page).${NC}"
    Write-Host ""

    # Build parent-child relationships and calculate totals
    # NOTE: Child times represent CUMULATIVE time across all invocations, not time within a single parent invocation.
    # When a child operation is called multiple times within a loop (e.g., once per page), the sum of all child
    # invocations may exceed the parent's single invocation time. This is expected behaviour.
    $operationsByName = @{}
    foreach ($op in $metrics.Operations) {
        $key = $op.Name
        # Skip operations with empty or null names
        if ([string]::IsNullOrWhiteSpace($key)) {
            continue
        }

        if (-not $operationsByName.ContainsKey($key)) {
            $operationsByName[$key] = @{
                Name = $key
                Parent = $op.Parent
                TotalMs = 0
                Count = 0
                Children = @()
            }
        }
        $operationsByName[$key].TotalMs += $op.DurationMs
        $operationsByName[$key].Count += 1
    }

    # Link children to parents
    foreach ($opName in $operationsByName.Keys) {
        $op = $operationsByName[$opName]
        if ($op.Parent -and $operationsByName.ContainsKey($op.Parent)) {
            $operationsByName[$op.Parent].Children += $op
        }
    }

    # Helper function to format milliseconds into friendly time values
    function Format-FriendlyTime {
        param([double]$Ms)

        if ($Ms -lt 1000) {
            # Less than 1 second - show milliseconds
            return "$($Ms.ToString('F1'))ms"
        }
        elseif ($Ms -lt 60000) {
            # Less than 1 minute - show seconds with 1 decimal place
            $secs = $Ms / 1000
            return "$($secs.ToString('F1'))s"
        }
        elseif ($Ms -lt 3600000) {
            # Less than 1 hour - show minutes and seconds
            $totalSecs = [int]($Ms / 1000)
            $mins = [Math]::Floor($totalSecs / 60)
            $secs = $totalSecs % 60
            if ($secs -eq 0) {
                return "${mins}m"
            }
            return "${mins}m ${secs}s"
        }
        else {
            # 1 hour or more - show hours, minutes, seconds
            $totalSecs = [int]($Ms / 1000)
            $hours = [Math]::Floor($totalSecs / 3600)
            $mins = [Math]::Floor(($totalSecs % 3600) / 60)
            $secs = $totalSecs % 60
            if ($mins -eq 0 -and $secs -eq 0) {
                return "${hours}h"
            }
            elseif ($secs -eq 0) {
                return "${hours}h ${mins}m"
            }
            return "${hours}h ${mins}m ${secs}s"
        }
    }

    # Recursive function to display tree with ASCII art
    function Show-OperationTree {
        param(
            [hashtable]$Operation,
            [string]$Prefix = "",
            [bool]$IsLast = $true,
            [bool]$IsRoot = $false
        )

        # Guard against null operation or divide by zero
        if ($null -eq $Operation -or $Operation["Count"] -eq 0) {
            return
        }

        $avgMs = $Operation["TotalMs"] / $Operation["Count"]
        $totalTime = Format-FriendlyTime -Ms $Operation["TotalMs"]
        $avgTime = Format-FriendlyTime -Ms $avgMs
        $countSuffix = if ($Operation["Count"] -gt 1) { " (${GRAY}$($Operation["Count"])x, avg $avgTime${NC})" } else { "" }

        # Tree characters for display
        $connector = if ($IsLast) { "└─ " } else { "├─ " }
        $displayPrefix = if ($IsRoot) { "" } else { $Prefix + $connector }

        Write-Host ("$displayPrefix{0,-50} {1,12}$countSuffix" -f $Operation["Name"], $totalTime)

        # Sort children by total time descending (handle null/empty)
        $children = $Operation["Children"]
        if ($null -ne $children -and $children.Count -gt 0) {
            $sortedChildren = @($children | Sort-Object -Property TotalMs -Descending)

            # Calculate prefix for children
            if ($IsRoot) {
                # Root's children get no inherited prefix (they start the tree branches)
                $childPrefix = ""
            }
            else {
                # Non-root: extend prefix with continuation line or spaces
                $extension = if ($IsLast) { "   " } else { "│  " }
                $childPrefix = $Prefix + $extension
            }

            for ($i = 0; $i -lt $sortedChildren.Count; $i++) {
                $isLastChild = ($i -eq ($sortedChildren.Count - 1))
                Show-OperationTree -Operation $sortedChildren[$i] -Prefix $childPrefix -IsLast $isLastChild -IsRoot $false
            }
        }
    }

    # Find and display root operations (those without parents or whose parents aren't in the data)
    $roots = $operationsByName.Values | Where-Object {
        -not $_.Parent -or -not $operationsByName.ContainsKey($_.Parent)
    } | Sort-Object -Property TotalMs -Descending

    for ($i = 0; $i -lt $roots.Count; $i++) {
        $isLastRoot = ($i -eq ($roots.Count - 1))
        Show-OperationTree -Operation $roots[$i] -Prefix "" -IsLast $isLastRoot -IsRoot $true
    }

    Write-Host ""

    # Create performance results directory (per hostname)
    $hostname = [System.Net.Dns]::GetHostName()
    $perfDir = Join-Path $scriptRoot "results" "performance" $hostname
    if (-not (Test-Path $perfDir)) {
        New-Item -ItemType Directory -Path $perfDir -Force | Out-Null
    }

    # Save current metrics
    $timestamp = (Get-Date).ToString("yyyy-MM-dd_HHmmss")
    $currentFile = Join-Path $perfDir "$Scenario-$Template$($script:ResultNameTag)$($script:PerfModeSuffix)-$timestamp.json"
    $metrics | ConvertTo-Json -Depth 10 | Set-Content $currentFile
    Write-Success "Saved metrics to: results/performance/$hostname/$Scenario-$Template$($script:ResultNameTag)$($script:PerfModeSuffix)-$timestamp.json"

    # Find most recent previous baseline (excluding current run)
    $previousFiles = Get-ChildItem $perfDir -Filter "$Scenario-$Template$($script:ResultNameTag)$($script:PerfModeSuffix)-*.json" |
        Where-Object { $_.Name -ne "$Scenario-$Template$($script:ResultNameTag)$($script:PerfModeSuffix)-$timestamp.json" } |
        # Same mode and settings only: a durable or tuned (-db-...) run shares this prefix but must not be the baseline.
        Where-Object { $_.Name -match ('^' + [regex]::Escape("$Scenario-$Template$($script:ResultNameTag)$($script:PerfModeSuffix)-") + '\d{4}-\d{2}-\d{2}_\d{6}\.json$') } |
        Where-Object { $script:ResultNameTag -ne "" -or $_.Name -notmatch $script:LaneResultNamePattern } |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1

    if ($previousFiles) {
        Write-Host ""
        Write-Host "${CYAN}Performance Comparison:${NC}"
        Write-Host ""

        $baseline = Get-Content $previousFiles.FullName | ConvertFrom-Json

        # Compare key operations - use parallel grouping for better performance
        $currentOps = $metrics.Operations | Group-Object -Property Name -AsHashTable -AsString
        # A wall-clock-only baseline has no operations to compare, and grouping nothing gives $null, not a table.
        $baselineOps = if (@($baseline.Operations).Count -gt 0) { $baseline.Operations | Group-Object -Property Name -AsHashTable -AsString } else { @{} }

        # Display comparison for key operations
        $keyOperations = @("FullImport", "FullSync", "Export", "ProcessConnectedSystemObjects")

        foreach ($opName in $keyOperations) {
            if ($currentOps.ContainsKey($opName) -and $baselineOps.ContainsKey($opName)) {
                $currentAvg = ($currentOps[$opName].DurationMs | Measure-Object -Average).Average
                $baselineAvg = ($baselineOps[$opName].DurationMs | Measure-Object -Average).Average
                $delta = $currentAvg - $baselineAvg
                $percentChange = if ($baselineAvg -gt 0) { ($delta / $baselineAvg) * 100 } else { 0 }

                $symbol = if ($delta -lt 0) { "↓" } elseif ($delta -gt 0) { "↑" } else { "=" }
                $colour = if ($delta -lt 0) { $GREEN } elseif ($delta -gt ($baselineAvg * 0.1)) { $RED } else { $YELLOW }

                Write-Host ("  {0,-35} {1,8:F1}ms  {2}{3} {4,6:F1}ms ({5:+0.0;-0.0;0}%)${NC}" -f `
                    $opName, $currentAvg, $colour, $symbol, $delta, $percentChange)
            }
        }

        Write-Host ""
        Write-Host "${GRAY}Baseline: $($previousFiles.Name) ($($baseline.Timestamp))${NC}"
    }
    else {
        Write-Host ""
        Write-Host "${YELLOW}No previous baseline found for comparison.${NC}"
        Write-Host "${GRAY}This is the first performance capture for $Scenario-$Template$($script:ResultNameTag)$($script:PerfModeSuffix) on $hostname${NC}"
    }
}
} # end else (metrics not skipped)

$timings["6. Capture Metrics"] = (Get-Date) - $step6Start

# Stop metrics streaming and submit final results
if ($metricsStreamJob) {
    Write-Step "Stopping metrics streaming..."
    Stop-Job $metricsStreamJob -ErrorAction SilentlyContinue
    # Allow final flush to complete
    $jobOutput = Receive-Job $metricsStreamJob -ErrorAction SilentlyContinue
    if ($jobOutput) {
        $jobOutput | ForEach-Object { Write-Host "  ${GRAY}$_${NC}" }
    }
    Remove-Job $metricsStreamJob -Force -ErrorAction SilentlyContinue

    Write-Step "Submitting test results to JIM-Bench..."
    $scenarioSuccess = ($scenarioExitCode -eq 0)
    $testDurationMs = $timings["5. Run Tests"].TotalMilliseconds
    try {
        & "$scriptRoot/Submit-TestResults.ps1" `
            -RunId $metricsRunId `
            -Scenario $Scenario `
            -Template $Template `
            -Step $Step `
            -DirectoryType $DirectoryType `
            -Success $scenarioSuccess `
            -ExitCode $scenarioExitCode `
            -TestDurationMs $testDurationMs `
            -HostFingerprint $metricsHostFingerprint `
            -ApiUrl $env:JIM_BENCH_API_URL `
            -ApiKey $env:JIM_BENCH_API_KEY `
            -ResultFile $(if ($currentFile) { $currentFile } else { "" })
    }
    catch {
        Write-RunnerWarning "MetricsSubmission: Failed to submit results: $($_.Exception.Message)"
    }
}

# Restore original .env log level if we changed it
if ($script:OriginalLogLevel) {
    $envFilePath = Join-Path $repoRoot ".env"
    $envContent = Get-Content $envFilePath -Raw
    $envContent = $envContent -replace "(?m)^JIM_LOG_LEVEL=.*", "JIM_LOG_LEVEL=$($script:OriginalLogLevel)"
    $envContent | Set-Content $envFilePath -NoNewline
    Write-Step "Restored JIM_LOG_LEVEL=$($script:OriginalLogLevel) in .env"
}

# Step 7: Docker Cleanup
$step7Start = Get-Date
Write-Section "Step 7: Docker Cleanup"

if ($script:Lane.Active) {
    # Host-wide: pruning here could remove an image another lane is about to use. The -Parallel parent
    # prunes once, after every lane has finished.
    Write-Step "Skipped in a -Parallel lane (the parent prunes once all lanes finish)"
}
else {
Write-Step "Pruning unused images and build cache (preserving snapshots)..."
$imagePrune = Invoke-ImagePrunePreservingSnapshots
$builderPrune = docker builder prune -af 2>&1
$imageReclaimed = $imagePrune | Select-String "Total reclaimed space:\s*(.+)"
$builderReclaimed = $builderPrune | Select-String "Total reclaimed space:\s*(.+)"
$parts = @()
if ($imageReclaimed) { $parts += "images: $($imageReclaimed.Matches[0].Groups[1].Value)" }
if ($builderReclaimed) { $parts += "build cache: $($builderReclaimed.Matches[0].Groups[1].Value)" }
if ($parts.Count -gt 0) {
    Write-Success "Reclaimed ($($parts -join ', '))"
}
else {
    Write-Success "Docker cleanup complete (nothing to reclaim)"
}
}

$timings["7. Docker Cleanup"] = (Get-Date) - $step7Start

# Summary
$endTime = Get-Date
$duration = $endTime - $startTime

Write-Banner "Test Run Complete"

if ($script:AdLabGuestBuilds) {
    Write-ActiveDirectoryLabLine ""
    Write-ActiveDirectoryLabLine "${GRAY}Domain controller builds:${NC} ${CYAN}$(Format-ActiveDirectoryLabGuestBuild -GuestBuilds $script:AdLabGuestBuilds)${NC}"
}

# Performance Summary
Write-Section "Performance Summary"
Write-Host "${CYAN}Stage Timings:${NC}"

# Sort timings by key (which has stage number prefix)
$sortedTimings = [ordered]@{}
foreach ($timing in $timings.GetEnumerator() | Sort-Object Name) { $sortedTimings[$timing.Name] = $timing.Value }
$totalSeconds = [math]::Round(($timings.Values | Measure-Object -Property TotalSeconds -Sum).Sum, 1)
Write-TimingChart -Timings $sortedTimings

Write-Host ""
Write-Host "${GRAY}Note: '5. Run Tests' breakdown shown in 'Performance Breakdown (Test Steps)' section above${NC}"
Write-Host ""
Write-Host "${CYAN}Total Duration: ${NC}$($duration.ToString('hh\:mm\:ss')) (${totalSeconds}s)"
Write-Host ""

if ($scenarioExitCode -eq 0) {
    Write-Host "${GREEN}✓ All tests passed!${NC}"

    # A pass that never crossed a synchronisation page boundary proves nothing about the code the worker runs
    # between pages; see Test-TemplateSpansSyncPages. Say so where the pass is reported, so a reader cannot
    # mistake an iteration run for a sign-off. Template-irrelevant scenarios assert against fixed data and
    # are exempt.
    if ((Test-TemplateRelevant -ScenarioName $Scenario) -and -not (Test-TemplateSpansSyncPages -Template $Template)) {
        Write-Host "${YELLOW}⚠ Single-page run: -Template $Template fits in one synchronisation page, so page-boundary code was not exercised.${NC}"
        Write-Host "${YELLOW}  Not a sign-off for synchronisation or worker changes; re-run at Medium or above (Pre-Release uses Medium for Samba AD, Large for OpenLDAP and 389 Directory Server).${NC}"
    }
}
else {
    Write-Host "${RED}✗ Some tests failed. Exit code: $scenarioExitCode${NC}"
}

# Memory warnings do not fail a run, so they are repeated beside the verdict: a pass the host only just managed is
# worth knowing about before the next, larger, run.
$memoryWarnings = @(if ($memoryWarningsPath -and (Test-Path $memoryWarningsPath)) {
    Get-Content -Path $memoryWarningsPath | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
})
if ($memoryWarnings.Count -gt 0) {
    Write-Host "${YELLOW}⚠ Memory was low on this host during $($memoryWarnings.Count) Activit$(if ($memoryWarnings.Count -eq 1) { 'y' } else { 'ies' }); the Worker warned rather than failed them:${NC}"
    foreach ($memoryWarning in $memoryWarnings) {
        Write-Host "${YELLOW}  - $memoryWarning${NC}"
    }
}


# Output Files
Write-Section "Output Files"
Write-Host "  ${GRAY}Scenario log:${NC}       $scenarioLogFile"
if ($currentFile) {
    Write-Host "  ${GRAY}Performance metrics:${NC} $currentFile"
}
if ($volumeAuditLogPath -and (Test-Path $volumeAuditLogPath)) {
    Write-Host "  ${GRAY}Volume audit log:${NC}   $volumeAuditLogPath"
}
if ($dockerEventsLogPath -and (Test-Path $dockerEventsLogPath)) {
    Write-Host "  ${GRAY}Docker events log:${NC}  $dockerEventsLogPath"
}

# Re-run Command
Write-Section "Re-run Command"
$rerunParts = @("jim-reset && pwsh ./test/integration/Run-IntegrationTests.ps1")
$rerunParts += "-Scenario `"$Scenario`""
$rerunParts += "-Template $Template"
if ($Step -ne "All") { $rerunParts += "-Step $Step" }
$rerunParts += "-DirectoryType $DirectoryType"
if ($LogLevel) { $rerunParts += "-LogLevel $LogLevel" }
if ($DisableChangeTracking) { $rerunParts += "-DisableChangeTracking" }
if ($PSBoundParameters.ContainsKey('ExportConcurrency')) { $rerunParts += "-ExportConcurrency $ExportConcurrency" }
if ($PSBoundParameters.ContainsKey('MaxExportParallelism')) { $rerunParts += "-MaxExportParallelism $MaxExportParallelism" }
if ($TimeoutSeconds -ne 180) { $rerunParts += "-TimeoutSeconds $TimeoutSeconds" }
if ($CaptureMetrics) { $rerunParts += "-CaptureMetrics" }
if ($DatabaseSetting -and $DatabaseSetting.Count -gt 0) {
    $rerunParts += "-DatabaseSetting @{ " + (($DatabaseSetting.Keys | Sort-Object | ForEach-Object { "$_ = '$($DatabaseSetting[$_])'" }) -join '; ') + " }"
}
if ($IgnoreSnapshots) { $rerunParts += "-IgnoreSnapshots" }
if ($isScenario11) {
    if ($Quick)      { $rerunParts += "-Quick" }
    if ($Exhaustive) { $rerunParts += "-Exhaustive" }
    if ($PSBoundParameters.ContainsKey('OperatorFilter') -and -not [string]::IsNullOrWhiteSpace($OperatorFilter)) {
        $rerunParts += "-OperatorFilter $OperatorFilter"
    }
    if ($PSBoundParameters.ContainsKey('IncludeNegativeCells')) {
        $rerunParts += "-IncludeNegativeCells `$$IncludeNegativeCells"
    }
}
Write-Host "  $($rerunParts -join ' ')"
Write-Host ""

# Stop transcript so the total execution time and summary are captured in the log file
} finally {
    if ($transcriptActive) {
        Stop-Transcript | Out-Null
    }

    # Active Directory: stop the LDAP toolbox. The domain controllers are left as they are; the next run
    # reverts them. (The stopped container is kept so the end-of-run image prune does not remove its image.)
    if ($isActiveDirectoryRun) {
        try {
            Invoke-ActiveDirectoryLabToolbox -Action Stop
        }
        catch {
            Write-RunnerWarning "Could not stop the LDAP toolbox: $($_.Exception.Message)"
        }
    }
}
exit $scenarioExitCode
