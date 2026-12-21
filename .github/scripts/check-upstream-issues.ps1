# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Comments on a JIM issue when the upstream issue it is waiting on closes.

.DESCRIPTION
    Some JIM issues can only move once another project closes an issue of its own: a
    Keycloak feature JIM needs to test against, an IdentityModel fix JIM needs to adopt.
    Nothing else tells us when that happens, so .github/upstream-watch.json lists each pair
    and this script, run weekly by the upstream-watch workflow, checks them:

      1. Reads each upstream issue. While it is open, there is nothing to do.
      2. Once it is closed, posts one comment on the JIM issue saying so, with how it was
         closed (completed or not planned) and a reminder to remove the entry. A hidden
         marker in the comment stops a second one on a later run.

    The watcher is meant to disappear when it has nothing left to do, so it fails loudly
    rather than run for nothing:

      - An entry whose JIM issue is closed fails the run until the entry is removed.
      - An empty list fails the run, saying to delete the workflow, this script and its tests.

    Every entry is checked even when an earlier one fails, and the run then exits 1.

.PARAMETER ConfigPath
    The watch list. Defaults to .github/upstream-watch.json under the current directory.

.PARAMETER DryRun
    Report what would be posted without posting it.

.NOTES
    Needs GITHUB_REPOSITORY and GITHUB_TOKEN (issues: write on this repository; read access
    to public repositories is all it needs elsewhere).
#>

[CmdletBinding()]
param(
    [string]$ConfigPath = (Join-Path (Get-Location) '.github/upstream-watch.json'),
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

$repository = $env:GITHUB_REPOSITORY
if ([string]::IsNullOrWhiteSpace($repository)) {
    Write-Host '::error::GITHUB_REPOSITORY is not set.'
    exit 1
}

$headers = @{
    Accept                 = 'application/vnd.github+json'
    'X-GitHub-Api-Version' = '2022-11-28'
    'User-Agent'           = 'jim-upstream-watch'
}
if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_TOKEN)) {
    $headers.Authorization = "Bearer $($env:GITHUB_TOKEN)"
}

function Get-Issue {
    param([string]$Repo, [int]$Number)
    return Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/issues/$Number" -Headers $headers
}

function Test-AlreadyNoted {
    param([string]$Repo, [int]$Number, [string]$Marker)
    $page = 1
    while ($true) {
        $raw = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/issues/$Number/comments?per_page=100&page=$page" -Headers $headers
        # A JSON array can arrive as one object or enumerated, depending on the PowerShell
        # version; flatten either way so Count is the number of comments on the page.
        $comments = [System.Collections.Generic.List[object]]::new()
        foreach ($item in @($raw)) {
            if ($item -is [System.Array]) { foreach ($c in $item) { $comments.Add($c) } }
            elseif ($null -ne $item) { $comments.Add($item) }
        }
        foreach ($comment in $comments) {
            if ($comment.body -and $comment.body.Contains($Marker)) { return $true }
        }
        if ($comments.Count -lt 100) { return $false }
        $page++
    }
}

$entries = @(Get-Content -Path $ConfigPath -Raw | ConvertFrom-Json)
$entries = @($entries | Where-Object { $null -ne $_ })

if ($entries.Count -eq 0) {
    Write-Host '::error::Nothing left to watch: .github/upstream-watch.json is empty. Delete .github/workflows/upstream-watch.yml, .github/upstream-watch.json, .github/scripts/check-upstream-issues.ps1 and its tests, and the "Upstream issue watch" section of engineering/DEVELOPER_GUIDE.md.'
    exit 1
}

$failed = $false

foreach ($entry in $entries) {
    $upstream = [string]$entry.upstream
    $jimIssue = [int]$entry.issue
    try {
        if ($upstream -notmatch '^(?<repo>[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)#(?<n>\d+)$' -or $jimIssue -le 0) {
            throw "entry '$upstream' (issue '$($entry.issue)') is not of the form {""upstream"": ""owner/repo#n"", ""issue"": n}"
        }
        $upstreamRepo = $Matches.repo
        $upstreamNumber = [int]$Matches.n

        $ours = Get-Issue -Repo $repository -Number $jimIssue
        if ($ours.state -eq 'closed') {
            throw "#$jimIssue is closed, so watching $upstream for it is redundant: remove its entry from .github/upstream-watch.json"
        }

        $theirs = Get-Issue -Repo $upstreamRepo -Number $upstreamNumber
        if ($theirs.state -ne 'closed') {
            Write-Host "$upstream is still open (#$jimIssue waits on it)."
            continue
        }

        $marker = "<!-- upstream-watch:$upstream -->"
        if (Test-AlreadyNoted -Repo $repository -Number $jimIssue -Marker $marker) {
            Write-Host "$upstream is closed and #$jimIssue already says so."
            continue
        }

        $how = switch ($theirs.state_reason) {
            'completed'   { 'as completed' }
            'not_planned' { 'as not planned, so what #' + $jimIssue + ' waits on may never arrive' }
            default       { 'without a reason given' }
        }
        $closedOn = if ($theirs.closed_at) { ([datetime]$theirs.closed_at).ToUniversalTime().ToString('yyyy-MM-dd') } else { 'an unknown date' }
        $why = if ($entry.reason) { " ($($entry.reason))" } else { '' }

        $body = @"
The upstream issue this one waits on$why has closed: [$upstream]($($theirs.html_url)) was closed on $closedOn $how.

Check whether a release ships it, then pick this issue up. When you act on this, remove its entry from ``.github/upstream-watch.json``; once the list is empty, delete the watcher (see the "Upstream issue watch" section of ``engineering/DEVELOPER_GUIDE.md``).

$marker
"@
        if ($DryRun) {
            Write-Host "Would comment on #${jimIssue}: $upstream closed $how."
            continue
        }
        $null = Invoke-RestMethod -Method Post -Uri "https://api.github.com/repos/$repository/issues/$jimIssue/comments" -Headers $headers `
            -ContentType 'application/json' -Body (@{ body = $body } | ConvertTo-Json)
        Write-Host "Commented on #${jimIssue}: $upstream closed $how."
    }
    catch {
        Write-Host "::error::$($_.Exception.Message)"
        $failed = $true
    }
}

if ($failed) { exit 1 }
exit 0
