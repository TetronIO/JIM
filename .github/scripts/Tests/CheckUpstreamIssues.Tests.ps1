# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for .github/scripts/check-upstream-issues.ps1.

.DESCRIPTION
    Some JIM issues can only move once another project closes an issue of its own (a
    Keycloak feature, an IdentityModel fix). The watcher reads .github/upstream-watch.json
    and, when a watched upstream issue closes, comments once on the JIM issue waiting on it.
    These tests pin down when it comments, that it never comments twice, and that it fails
    loudly when it has become redundant: an entry whose JIM issue is closed, or an empty
    list, which means the workflow itself should be deleted.

    The GitHub REST API is faked by shadowing Invoke-RestMethod with a function, which beats
    the cmdlet in PowerShell's command resolution. State lives in $global: for the reason
    CheckToolingPins.Tests.ps1 gives.
#>

BeforeAll {
    $script:ScriptPath = (Resolve-Path (Join-Path $PSScriptRoot '..' 'check-upstream-issues.ps1')).Path

    function New-FakeGitHub {
        param(
            # "owner/repo#n" => @{ state; state_reason; closed_at }
            [hashtable]$Issues = @{},
            # "owner/repo#n" => array of comment bodies
            [hashtable]$Comments = @{}
        )
        $global:FakeGitHub = @{
            Issues   = $Issues
            Comments = $Comments
            Posted   = [System.Collections.ArrayList]::new()
            Failing  = $false
        }
    }

    function global:Invoke-RestMethod {
        param([string]$Uri, [string]$Method = 'Get', [hashtable]$Headers, $Body, [string]$ContentType)
        if ($global:FakeGitHub.Failing) { throw 'Response status code does not indicate success: 500' }
        if ($Uri -notmatch '^https://api\.github\.com/repos/(?<repo>[^/]+/[^/]+)/issues/(?<n>\d+)(?<rest>/comments)?(\?(?<query>.*))?$') {
            throw "the fake API does not know: $Method $Uri"
        }
        $key = "$($Matches.repo)#$($Matches.n)"
        if ($Matches.rest) {
            if ($Method -eq 'Post') {
                [void]$global:FakeGitHub.Posted.Add(@{ Issue = $key; Body = ($Body | ConvertFrom-Json).body })
                return [pscustomobject]@{ id = 1 }
            }
            $page = if ($Matches.query -match '(?:^|&)page=(\d+)') { [int]$Matches[1] } else { 1 }
            $all = @($global:FakeGitHub.Comments[$key])
            $slice = @($all | Select-Object -Skip (($page - 1) * 100) -First 100)
            return , @($slice | Where-Object { $null -ne $_ } | ForEach-Object { [pscustomobject]@{ body = $_ } })
        }
        if (-not $global:FakeGitHub.Issues.ContainsKey($key)) { throw 'Response status code does not indicate success: 404 (Not Found).' }
        $i = $global:FakeGitHub.Issues[$key]
        return [pscustomobject]@{
            state        = $i.state
            state_reason = $i.state_reason
            closed_at    = $i.closed_at
            title        = "Issue $key"
            html_url     = "https://github.com/$($key -replace '#', '/issues/')"
        }
    }

    function Invoke-Watch {
        param([object[]]$Entries, [switch]$DryRun, [string]$RawConfig)
        $config = Join-Path $TestDrive 'upstream-watch.json'
        if ($PSBoundParameters.ContainsKey('RawConfig')) { Set-Content -Path $config -Value $RawConfig }
        else { ConvertTo-Json -InputObject @($Entries) -Depth 5 | Set-Content -Path $config }
        $env:GITHUB_REPOSITORY = 'TetronIO/JIM'
        $env:GITHUB_TOKEN = 'fake-token'
        $argsList = @{ ConfigPath = $config }
        if ($DryRun) { $argsList.DryRun = $true }
        $output = & $script:ScriptPath @argsList *>&1 | Out-String
        return @{ ExitCode = $LASTEXITCODE; Output = $output }
    }

    $script:Keycloak = [pscustomobject]@{ upstream = 'keycloak/keycloak#44143'; issue = 3363; reason = 'Keycloak signing tokens with ML-DSA' }
}

AfterAll {
    Remove-Item function:global:Invoke-RestMethod -ErrorAction SilentlyContinue
    Remove-Variable -Name FakeGitHub -Scope Global -ErrorAction SilentlyContinue
}

Describe 'check-upstream-issues.ps1' {
    It 'does nothing while the upstream issue is open' {
        New-FakeGitHub -Issues @{ 'keycloak/keycloak#44143' = @{ state = 'open' }; 'TetronIO/JIM#3363' = @{ state = 'open' } }
        $r = Invoke-Watch -Entries @($script:Keycloak)
        $r.ExitCode | Should -Be 0
        $global:FakeGitHub.Posted.Count | Should -Be 0
    }

    It 'comments on the JIM issue once the upstream issue closes' {
        New-FakeGitHub -Issues @{
            'keycloak/keycloak#44143' = @{ state = 'closed'; state_reason = 'completed'; closed_at = '2027-03-01T10:00:00Z' }
            'TetronIO/JIM#3363'       = @{ state = 'open' }
        }
        $r = Invoke-Watch -Entries @($script:Keycloak)
        $r.ExitCode | Should -Be 0
        $global:FakeGitHub.Posted.Count | Should -Be 1
        $posted = $global:FakeGitHub.Posted[0]
        $posted.Issue | Should -Be 'TetronIO/JIM#3363'
        $posted.Body | Should -Match 'keycloak/keycloak#44143'
        $posted.Body | Should -Match 'completed'
        $posted.Body | Should -Match '<!-- upstream-watch:keycloak/keycloak#44143 -->'
    }

    It 'tells the reader to remove the entry when it comments' {
        New-FakeGitHub -Issues @{
            'keycloak/keycloak#44143' = @{ state = 'closed'; state_reason = 'completed'; closed_at = '2027-03-01T10:00:00Z' }
            'TetronIO/JIM#3363'       = @{ state = 'open' }
        }
        $null = Invoke-Watch -Entries @($script:Keycloak)
        $global:FakeGitHub.Posted[0].Body | Should -Match 'upstream-watch\.json'
    }

    It 'says when the upstream issue was closed without being done' {
        New-FakeGitHub -Issues @{
            'keycloak/keycloak#44143' = @{ state = 'closed'; state_reason = 'not_planned'; closed_at = '2027-03-01T10:00:00Z' }
            'TetronIO/JIM#3363'       = @{ state = 'open' }
        }
        $null = Invoke-Watch -Entries @($script:Keycloak)
        $global:FakeGitHub.Posted[0].Body | Should -Match 'not planned'
    }

    It 'never comments twice' {
        New-FakeGitHub -Issues @{
            'keycloak/keycloak#44143' = @{ state = 'closed'; state_reason = 'completed'; closed_at = '2027-03-01T10:00:00Z' }
            'TetronIO/JIM#3363'       = @{ state = 'open' }
        } -Comments @{ 'TetronIO/JIM#3363' = @('unrelated', "earlier alert`n<!-- upstream-watch:keycloak/keycloak#44143 -->") }
        $r = Invoke-Watch -Entries @($script:Keycloak)
        $r.ExitCode | Should -Be 0
        $global:FakeGitHub.Posted.Count | Should -Be 0
    }

    It 'finds an earlier alert beyond the first page of comments' {
        $comments = @(1..150 | ForEach-Object { "comment $_" }) + "<!-- upstream-watch:keycloak/keycloak#44143 -->"
        New-FakeGitHub -Issues @{
            'keycloak/keycloak#44143' = @{ state = 'closed'; state_reason = 'completed'; closed_at = '2027-03-01T10:00:00Z' }
            'TetronIO/JIM#3363'       = @{ state = 'open' }
        } -Comments @{ 'TetronIO/JIM#3363' = $comments }
        $null = Invoke-Watch -Entries @($script:Keycloak)
        $global:FakeGitHub.Posted.Count | Should -Be 0
    }

    It 'posts nothing in a dry run' {
        New-FakeGitHub -Issues @{
            'keycloak/keycloak#44143' = @{ state = 'closed'; state_reason = 'completed'; closed_at = '2027-03-01T10:00:00Z' }
            'TetronIO/JIM#3363'       = @{ state = 'open' }
        }
        $r = Invoke-Watch -Entries @($script:Keycloak) -DryRun
        $r.ExitCode | Should -Be 0
        $global:FakeGitHub.Posted.Count | Should -Be 0
        $r.Output | Should -Match '3363'
    }

    It 'fails, naming the entry to remove, when the JIM issue is already closed' {
        New-FakeGitHub -Issues @{ 'keycloak/keycloak#44143' = @{ state = 'open' }; 'TetronIO/JIM#3363' = @{ state = 'closed' } }
        $r = Invoke-Watch -Entries @($script:Keycloak)
        $r.ExitCode | Should -Be 1
        $r.Output | Should -Match 'keycloak/keycloak#44143'
        $r.Output | Should -Match 'remove'
        $global:FakeGitHub.Posted.Count | Should -Be 0
    }

    It 'fails, saying to delete the workflow, when nothing is left to watch' {
        New-FakeGitHub
        $r = Invoke-Watch -RawConfig '[]'
        $r.ExitCode | Should -Be 1
        $r.Output | Should -Match 'delete'
        $r.Output | Should -Match 'upstream-watch\.yml'
    }

    It 'checks every entry and still fails when one of them errors' {
        $other = [pscustomobject]@{ upstream = 'AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet#3725'; issue = 3323; reason = 'a hash for ML-DSA at_hash' }
        New-FakeGitHub -Issues @{
            'AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet#3725' = @{ state = 'closed'; state_reason = 'completed'; closed_at = '2027-03-01T10:00:00Z' }
            'TetronIO/JIM#3323' = @{ state = 'open' }
        }
        $r = Invoke-Watch -Entries @($script:Keycloak, $other)
        $r.ExitCode | Should -Be 1
        $global:FakeGitHub.Posted.Count | Should -Be 1
        $global:FakeGitHub.Posted[0].Issue | Should -Be 'TetronIO/JIM#3323'
    }

    It 'fails on an entry it cannot parse' {
        New-FakeGitHub
        $r = Invoke-Watch -Entries @([pscustomobject]@{ upstream = 'keycloak 44143'; issue = 3363 })
        $r.ExitCode | Should -Be 1
        $r.Output | Should -Match 'keycloak 44143'
    }

    It 'fails when the API fails' {
        New-FakeGitHub
        $global:FakeGitHub.Failing = $true
        $r = Invoke-Watch -Entries @($script:Keycloak)
        $r.ExitCode | Should -Be 1
    }
}
