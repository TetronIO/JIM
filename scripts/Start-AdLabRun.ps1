# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Dispatches an Active Directory lab run (ad-lab.yml) without cancelling anyone else's, and can wait for its result.

.DESCRIPTION
    The lab job of ad-lab.yml and the job of ad-lab-rebuild.yml share one concurrency group, jim-ad-lab, with
    cancel-in-progress off, so the lab runs one job at a time. GitHub keeps only one job waiting in such a group: a newer
    dispatch silently cancels the job already waiting. Two people or agents who each dispatch while the lab is busy
    therefore cancel each other's run, and neither is told. On 2026-12-18 one Claude session's dispatch cancelled
    another's queued Scenario 037 run this way.

    So never run `gh workflow run ad-lab.yml` directly; run this script. It:

      1. waits until neither workflow has a run that is not completed, printing what holds the lab;
      2. dispatches ad-lab.yml on main with the inputs given, and finds the run it made;
      3. waits for that run's lab job to start. If the run was cancelled before its lab job started (someone else
         dispatched in the same moment and displaced it), it goes back to step 1 and dispatches again, up to -Attempts
         times;
      4. with -Wait, waits for the run to finish.

    Exit codes: 0 the run started (or, with -Wait, finished with success); 1 with -Wait, the run finished without
    success; 2 the run could not be started (displaced every attempt, or never found after dispatching).

    Waiting can take hours while a nightly run holds the lab. Run it in the background and act on what it reports.

    Needs the gh CLI, signed in with write access to the repository.

.PARAMETER Scenario
    The scenario to run: All, or a number, Scenario-NNN or full name, as ad-lab.yml's scenario input takes it.

.PARAMETER Template
    The test data template, as ad-lab.yml's template input takes it.

.PARAMETER RunProbes
    Whether to run the RequiresActiveDirectory connector probes as well. Pass $false for a single Entra ID scenario.

.PARAMETER Wait
    Wait for the run to finish, and exit by its conclusion.

.PARAMETER IntervalSeconds
    How often to look at the lab and the run.

.PARAMETER Attempts
    How many times to dispatch when a run is displaced before its lab job starts.

.PARAMETER Repository
    The repository, owner/name.

.PARAMETER Runs
    For testing: judges whether these runs hold the lab, and returns the runs that do, without reading GitHub.

.PARAMETER OwnRun
    For testing: judges the state of this run (Status, Conclusion, LabJobStarted), without reading GitHub.

.EXAMPLE
    ./scripts/Start-AdLabRun.ps1 -Scenario 37 -RunProbes $false -Wait

    Runs Scenario 037 alone once the lab is free, and waits for its result.
#>
[CmdletBinding(DefaultParameterSetName = 'Dispatch')]
param(
    [Parameter(ParameterSetName = 'Dispatch')][string]$Scenario = 'All',
    [Parameter(ParameterSetName = 'Dispatch')][ValidateSet('Nano', 'Micro', 'Small', 'Medium', 'MediumLarge', 'Large')][string]$Template = 'Medium',
    [Parameter(ParameterSetName = 'Dispatch')][bool]$RunProbes = $true,
    [Parameter(ParameterSetName = 'Dispatch')][switch]$Wait,
    [Parameter(ParameterSetName = 'Dispatch')][ValidateRange(5, 3600)][int]$IntervalSeconds = 60,
    [Parameter(ParameterSetName = 'Dispatch')][ValidateRange(1, 10)][int]$Attempts = 3,
    [Parameter(ParameterSetName = 'Dispatch')][string]$Repository = 'TetronIO/JIM',
    [Parameter(Mandatory, ParameterSetName = 'Busy')][AllowEmptyCollection()][object[]]$Runs,
    [Parameter(Mandatory, ParameterSetName = 'Own')][object]$OwnRun
)

$ErrorActionPreference = 'Stop'

# The workflows whose jobs share the jim-ad-lab concurrency group.
$script:LabWorkflows = @('ad-lab.yml', 'ad-lab-rebuild.yml')
# The ad-lab.yml job in that group; its other job, the check for the host's nightly, runs outside it.
$script:LabJobName = 'jim-ad-lab'

# The runs that hold the lab: any not completed. A run in progress whose lab job has not started is waiting in the
# group, and a dispatch now would cancel it.
function Get-LabHoldingRun {
    param([AllowEmptyCollection()][object[]]$Runs)
    return @(@($Runs) | Where-Object { $null -ne $_ -and "$($_.Status)" -ne 'completed' })
}

# Where our own run stands: Waiting (its lab job has not started), Started, Displaced (cancelled before its lab job
# started: someone dispatched after it while it waited), or Finished.
function Get-OwnRunState {
    param([Parameter(Mandatory)][object]$Run)
    if ("$($Run.Status)" -eq 'completed') {
        if ("$($Run.Conclusion)" -eq 'cancelled' -and -not $Run.LabJobStarted) { return 'Displaced' }
        return 'Finished'
    }
    if ($Run.LabJobStarted) { return 'Started' }
    return 'Waiting'
}

if ($PSCmdlet.ParameterSetName -eq 'Busy') { return , (Get-LabHoldingRun -Runs $Runs) }
if ($PSCmdlet.ParameterSetName -eq 'Own') { return Get-OwnRunState -Run $OwnRun }

function Invoke-Gh {
    param([Parameter(Mandatory)][string[]]$Arguments)
    $output = & gh @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "gh $($Arguments -join ' ') failed: $output" }
    return $output
}

function Get-LabRun {
    $all = foreach ($workflow in $script:LabWorkflows) {
        $json = Invoke-Gh @('run', 'list', '--repo', $Repository, '--workflow', $workflow, '--limit', '20', '--json', 'databaseId,status,conclusion,createdAt,url,displayTitle')
        foreach ($run in @($json | ConvertFrom-Json)) {
            [pscustomobject]@{
                Id = [long]$run.databaseId; Status = "$($run.status)"; Conclusion = "$($run.conclusion)"
                CreatedAt = $run.createdAt; Url = "$($run.url)"; Workflow = $workflow; Title = "$($run.displayTitle)"
            }
        }
    }
    return @($all)
}

function Get-OwnRun {
    param([Parameter(Mandatory)][long]$Id)
    $run = Invoke-Gh @('run', 'view', "$Id", '--repo', $Repository, '--json', 'status,conclusion,url,jobs') | ConvertFrom-Json
    $labJob = @($run.jobs) | Where-Object { "$($_.name)" -eq $script:LabJobName } | Select-Object -First 1
    $started = $null -ne $labJob -and ("$($labJob.status)" -eq 'in_progress' -or @($labJob.steps).Count -gt 0)
    return [pscustomobject]@{ Id = $Id; Status = "$($run.status)"; Conclusion = "$($run.conclusion)"; Url = "$($run.url)"; LabJobStarted = $started }
}

function Wait-LabFree {
    $reported = ''
    while ($true) {
        $holding = @(Get-LabHoldingRun -Runs (Get-LabRun))
        if ($holding.Count -eq 0) { return }
        $now = ($holding | ForEach-Object { "$($_.Workflow) run $($_.Id) ($($_.Status), since $($_.CreatedAt))" }) -join '; '
        if ($now -ne $reported) {
            Write-Host "The lab is busy, waiting: $now"
            $reported = $now
        }
        Start-Sleep -Seconds $IntervalSeconds
    }
}

$inputs = @('-f', "scenario=$Scenario", '-f', "template=$Template", '-f', "run_probes=$($RunProbes.ToString().ToLowerInvariant())")
for ($attempt = 1; $attempt -le $Attempts; $attempt++) {
    Wait-LabFree
    $known = @(Get-LabRun | ForEach-Object { $_.Id })
    $null = Invoke-Gh (@('workflow', 'run', 'ad-lab.yml', '--repo', $Repository, '--ref', 'main') + $inputs)
    Write-Host "Dispatched ad-lab.yml (scenario $Scenario, template $Template, probes $RunProbes), attempt $attempt of $Attempts"

    $own = $null
    for ($look = 0; $look -lt 24 -and -not $own; $look++) {
        Start-Sleep -Seconds 5
        $own = Get-LabRun | Where-Object { $_.Workflow -eq 'ad-lab.yml' -and $_.Id -notin $known } |
            Sort-Object CreatedAt -Descending | Select-Object -First 1
    }
    if (-not $own) {
        Write-Host "No new ad-lab.yml run appeared within two minutes of dispatching; see the Actions tab."
        exit 2
    }
    Write-Host "Run $($own.Id): $($own.Url)"

    $state = 'Waiting'
    while ($state -eq 'Waiting') {
        $run = Get-OwnRun -Id $own.Id
        $state = Get-OwnRunState -Run $run
        if ($state -eq 'Waiting') { Start-Sleep -Seconds $IntervalSeconds }
    }
    if ($state -eq 'Displaced') {
        Write-Host "Run $($own.Id) was cancelled before its lab job started: another dispatch displaced it. Waiting for the lab again."
        continue
    }

    if (-not $Wait) {
        Write-Host "Run $($own.Id)'s lab job has started: $($run.Url)"
        exit 0
    }
    while ($state -ne 'Finished') {
        Start-Sleep -Seconds $IntervalSeconds
        $run = Get-OwnRun -Id $own.Id
        $state = Get-OwnRunState -Run $run
    }
    Write-Host "Run $($own.Id) finished: $($run.Conclusion) ($($run.Url))"
    if ($run.Conclusion -eq 'success') { exit 0 }
    exit 1
}

Write-Host "Every one of $Attempts dispatches was displaced before its lab job started; someone else is dispatching to the lab too."
exit 2
