# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for the structure of .github/workflows/release.yml.

.DESCRIPTION
    Each Docker-using job on the self-hosted runners logs in to GHCR through its own copy of the Docker client config
    ($RUNNER_TEMP/docker-config, via DOCKER_CONFIG; #1776). actions/attest-build-provenance with push-to-registry
    reads registry credentials from $HOME/.docker/config.json only and ignores DOCKER_CONFIG, so it found no
    credentials and failed the v0.16.0 release. The attest step must therefore see a HOME whose .docker is the job's
    own config.

    The air-gapped bundle's checksums named every file under the build runner's folders, so the documented
    sha256sum -c failed on every line, and nothing covered the archive itself (#1942). The release must check both
    as a customer would before publishing them.
#>

BeforeAll {
    $script:Workflow = (Get-Content -LiteralPath (Join-Path $PSScriptRoot '..' '..' '.github' 'workflows' 'release.yml') -Raw) -replace "`r", ''

    # The text of one job, from its key to the next job's.
    function Get-WorkflowJob {
        param([string]$Name)
        [regex]::Match($script:Workflow, "(?ms)^  ${Name}:\s*$.*?(?=^  [a-z0-9-]+:\s*$|\z)").Value
    }
}

Describe 'the provenance attestation in release.yml' {

    It 'runs with a HOME whose .docker is the job''s own Docker config, since the action ignores DOCKER_CONFIG' {
        $attestStep = [regex]::Match($script:Workflow, '(?ms)^      - name: Attest build provenance\s*$.*?(?=^      - name:)').Value
        $attestStep | Should -Match 'push-to-registry: true'
        $attestStep | Should -Match '(?m)^\s+HOME: \$\{\{ runner\.temp \}\}/attest-home\s*$'

        $beforeAttest = $script:Workflow.Substring(0, $script:Workflow.IndexOf('      - name: Attest build provenance'))
        $beforeAttest | Should -Match 'ln -sfn "\$DOCKER_CONFIG" "\$RUNNER_TEMP/attest-home/\.docker"'
    }
}

Describe 'the air-gapped bundle in release.yml' {

    It 'checks the archive and every file in it against their checksums, as a customer would, before uploading it' {
        $job = Get-WorkflowJob 'create-bundle'
        $check = $job.IndexOf('./scripts/Test-ReleaseBundle.ps1 -ArchivePath ./release-output/jim-release-$version.tar.gz')
        $check | Should -BeGreaterThan -1
        $check | Should -BeLessThan $job.IndexOf('- name: Upload bundle artifact')
    }

    It 'publishes the archive''s checksum with the release' {
        Get-WorkflowJob 'create-bundle' | Should -Match '(?m)^\s+\./release-output/jim-release-\$\{\{ steps\.version\.outputs\.VERSION \}\}\.tar\.gz\.sha256\s*$'
        Get-WorkflowJob 'create-release' | Should -Match '(?m)^\s+\./artifacts/jim-release-\$\{VERSION\}\.tar\.gz\.sha256 \\$'
    }

    It 'creates the release as a draft, and publishes it only after checking every file it uploaded' {
        # v1.1.1's bundle was published truncated by an upload that reported success (#3384).
        $job = Get-WorkflowJob 'create-release'
        $create = [regex]::Match($job, '(?ms)^          gh release create .*?(?=^\s*$|\z)').Value
        $create | Should -Match '--draft'
        $verify = [regex]::Match($job, '(?ms)^          pwsh -NoProfile -File \./scripts/Publish-VerifiedRelease\.ps1.*?(?=^\s*$|\z)').Value
        $verify | Should -Not -BeNullOrEmpty

        $checked = @([regex]::Match($verify, '"(?<list>\./[^"]+)"').Groups['list'].Value -split ',')
        $uploaded = @([regex]::Matches($create, '(?m)^\s+(\./(?!release-notes)[^\s\\]+)') | ForEach-Object { $_.Groups[1].Value })
        $uploaded.Count | Should -BeGreaterThan 10
        foreach ($file in $uploaded) {
            @($checked | Where-Object { $file -eq $_ -or $file -like $_ }).Count | Should -BeGreaterThan 0 -Because "$file is uploaded, so it must be checked"
        }
    }

    It 'publishes the PowerShell module without its development-only files' {
        Get-WorkflowJob 'publish-powershell' | Should -Match "-Exclude 'Tests', 'CLAUDE\.md'"
    }
}

Describe 'publishing the screenshots in release.yml' {

    # v0.17.0's step ran the script with pwsh -File, which hands each argument over as a string, so the two sites never
    # became a list and the script stopped before merging either pull request (#582). The step's own run block is run
    # here as Actions runs it, against a stand-in script that records what it was given.
    # A merge that failed was a green job with an annotation, which is how v0.17.0's went unnoticed. The release is
    # published by then, so a red job holds nothing back and says the sites did not change.
    It 'fails the job when the screenshots are not published' {
        $step = [regex]::Match((Get-WorkflowJob 'publish-screenshots'),
            '(?ms)^      - name: Merge the screenshot pull requests\s*$.*?(?=^      - name:|\z)').Value
        $step | Should -Not -BeNullOrEmpty
        $step | Should -Not -Match 'continue-on-error'
    }

    It 'hands the merge script both sites and the release tag' {
        $step = [regex]::Match((Get-WorkflowJob 'publish-screenshots'),
            '(?ms)^      - name: Merge the screenshot pull requests\s*$.*?^        run: \|\s*$\n(?<run>(?:^          [^\n]*\n?)+)').Groups['run'].Value
        $step | Should -Not -BeNullOrEmpty
        $run = ($step -split "`n" | ForEach-Object { if ($_.Length -ge 10) { $_.Substring(10) } else { $_ } }) -join "`n"

        $record = Join-Path $TestDrive 'received.json'
        $stub = Join-Path $TestDrive 'Merge-ReleaseScreenshots.ps1'
        Set-Content -LiteralPath $stub -Value @"
param([string]`$Version, [string[]]`$Repository)
@{ Version = `$Version; Repository = `$Repository } | ConvertTo-Json | Set-Content -LiteralPath '$record'
"@
        $script = Join-Path $TestDrive 'step.ps1'
        Set-Content -LiteralPath $script -Value ($run.Replace('./scripts/screenshots/Merge-ReleaseScreenshots.ps1', $stub))

        $env:VERSION_TAG = 'v0.17.0'; $env:OWNER = 'TetronIO'
        try { & pwsh -NoProfile -NonInteractive -Command ". '$script'" 2>&1 | Out-Null }
        finally { Remove-Item Env:VERSION_TAG, Env:OWNER }

        $LASTEXITCODE | Should -Be 0
        $received = Get-Content -LiteralPath $record -Raw | ConvertFrom-Json
        $received.Version | Should -Be 'v0.17.0'
        @($received.Repository) | Should -Be @('TetronIO/junctional.io', 'TetronIO/tetron.io')
    }

    # The README shows junctional.io's homepage screenshots through GitHub's image proxy, which went on showing
    # v0.17.0's after v0.18.0 published new ones (#582).
    Context 'refreshing the README''s screenshots' {
        BeforeAll {
            $script:refresh = [regex]::Match((Get-WorkflowJob 'publish-screenshots'),
                '(?ms)^      - name: Refresh the README''s screenshots\s*$.*?(?=^      - name:|\z)').Value
        }

        It 'runs after the merge, even when one site failed to merge' {
            $refresh | Should -Not -BeNullOrEmpty
            $job = Get-WorkflowJob 'publish-screenshots'
            $job.IndexOf('- name: Refresh the README''s screenshots') | Should -BeGreaterThan $job.IndexOf('- name: Merge the screenshot pull requests')
            $refresh | Should -Match '(?m)^        if: \$\{\{ !cancelled\(\) \}\}\s*$'
            $refresh | Should -Not -Match 'continue-on-error'
        }

        It 'hands the refresh script the release tag and both tokens' {
            $run = [regex]::Match($refresh, '(?ms)^        run: \|\s*$\n(?<run>(?:^          [^\n]*\n?)+)').Groups['run'].Value
            $run = ($run -split "`n" | ForEach-Object { if ($_.Length -ge 10) { $_.Substring(10) } else { $_ } }) -join "`n"
            $refresh | Should -Match '(?m)^          GH_TOKEN: \$\{\{ steps\.app-token\.outputs\.token \}\}\s*$'
            $refresh | Should -Match '(?m)^          README_TOKEN: \$\{\{ github\.token \}\}\s*$'

            $record = Join-Path $TestDrive 'refresh.json'
            $stub = Join-Path $TestDrive 'Clear-ReadmeScreenshotCache.ps1'
            Set-Content -LiteralPath $stub -Value @"
param([string]`$Version, [string]`$SiteRepository)
@{ Version = `$Version; SiteRepository = `$SiteRepository } | ConvertTo-Json | Set-Content -LiteralPath '$record'
"@
            $script = Join-Path $TestDrive 'refresh-step.ps1'
            Set-Content -LiteralPath $script -Value ($run.Replace('./scripts/screenshots/Clear-ReadmeScreenshotCache.ps1', $stub))

            $env:VERSION_TAG = 'v0.18.0'; $env:OWNER = 'TetronIO'
            try { & pwsh -NoProfile -NonInteractive -Command ". '$script'" 2>&1 | Out-Null }
            finally { Remove-Item Env:VERSION_TAG, Env:OWNER }

            $LASTEXITCODE | Should -Be 0
            $received = Get-Content -LiteralPath $record -Raw | ConvertFrom-Json
            $received.Version | Should -Be 'v0.18.0'
            $received.SiteRepository | Should -Be 'TetronIO/junctional.io'
        }
    }
}
