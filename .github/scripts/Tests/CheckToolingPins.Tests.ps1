# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for .github/scripts/check-tooling-pins.ps1.

.DESCRIPTION
    The apt pin check learnt from #1374 that asking "is a NEWER version
    available?" leaves the more serious question unasked: is the version we
    already pin still obtainable? A withdrawn pin means the environment can no
    longer be built, and nothing else notices, because the drift comes from the
    registry rather than from any commit. npm unpublishes and NuGet hard-deletes
    are rarer than an Ubuntu archive rotation, but the failure mode is identical
    and the check costs nothing: both registries already return the full version
    list the script queries for "latest".

    The registry is faked by shadowing Invoke-RestMethod with a function, which
    beats a cmdlet in PowerShell's command resolution and is inherited by the
    scope the script under test runs in. State lives in $global: because a
    function's $script: scope resolves against the script running it, not the one
    that defined it.
#>

BeforeAll {
    $script:ScriptPath = (Resolve-Path (Join-Path $PSScriptRoot '..' 'check-tooling-pins.ps1')).Path

    # Image digests: the pinned one, and others an upstream re-push or release would give.
    $script:DigestA = 'sha256:' + ('a' * 64)
    $script:DigestB = 'sha256:' + ('b' * 64)
    $script:DigestC = 'sha256:' + ('c' * 64)

    # The registry documents the script reads, in the shape each registry
    # actually returns: npm a packument keyed by version, NuGet a flat-container
    # index listing versions ascending, Docker Hub pages of tags, each with its
    # digest, linked by `next`.
    function New-FakeRegistry {
        param(
            [string]$NpmLatest = '0.0.80',
            [string[]]$NpmVersions = @('0.0.78', '0.0.79', '0.0.80'),
            [string[]]$NuGetVersions = @('10.0.9', '10.0.10', '10.0.11'),
            # The floating, variant and moving tags are there so the script has to
            # ignore them: none of them is a release a pin should move to.
            [System.Collections.Specialized.OrderedDictionary]$DockerTags = ([ordered]@{
                'latest' = $script:DigestC; '0.24' = $script:DigestA; '0.24.2' = $script:DigestA; '0.24.2-alpine' = $script:DigestC
            }),
            # The Trivy scanner's tags, kept apart from the lychee ones above so each image's
            # pin can be tested on its own. Trivy also publishes per-architecture variants.
            [System.Collections.Specialized.OrderedDictionary]$TrivyTags = ([ordered]@{
                'latest' = $script:DigestC; '0.76' = $script:DigestA; '0.76.0' = $script:DigestA; '0.76.0-amd64' = $script:DigestC
            }),
            [int]$DockerPageSize = 100,
            # GitHub's PowerShell releases, newest first as the API lists them: version to asset digest.
            [System.Collections.Specialized.OrderedDictionary]$PowerShellReleases = ([ordered]@{ '7.6.11' = $script:DigestA })
        )

        $global:FakeRegistry = @{
            NpmLatest      = $NpmLatest
            NpmVersions    = $NpmVersions
            NuGetVersions  = $NuGetVersions
            DockerTags     = $DockerTags
            TrivyTags      = $TrivyTags
            DockerPageSize = $DockerPageSize
            PowerShellReleases = $PowerShellReleases
            Failing        = $false
            Uris           = [System.Collections.ArrayList]::new()
        }
    }

    function global:Invoke-RestMethod {
        param([string]$Uri, [int]$TimeoutSec)

        $global:FakeRegistry.Uris.Add($Uri) | Out-Null
        if ($global:FakeRegistry.Failing) { throw "the fake registry is refusing connections" }

        if ($Uri -match 'registry\.npmjs\.org') {
            $versions = [ordered]@{}
            foreach ($v in $global:FakeRegistry.NpmVersions) { $versions[$v] = @{ name = '@playwright/mcp'; version = $v } }
            return [pscustomobject]@{
                'dist-tags' = [pscustomobject]@{ latest = $global:FakeRegistry.NpmLatest }
                versions    = [pscustomobject]$versions
            }
        }

        if ($Uri -match 'api\.nuget\.org') {
            return [pscustomobject]@{ versions = @($global:FakeRegistry.NuGetVersions) }
        }

        if ($Uri -match 'hub\.docker\.com/v2/repositories/(?<repo>[^/]+/[^/]+)/tags') {
            # Taken before the page match below replaces $Matches.
            $repo = $Matches.repo
            $size = $global:FakeRegistry.DockerPageSize
            $page = if ($Uri -match '[?&]page=(\d+)') { [int]$Matches[1] } else { 1 }
            $tags = if ($repo -eq 'aquasec/trivy') { $global:FakeRegistry.TrivyTags } else { $global:FakeRegistry.DockerTags }
            $all = @($tags.GetEnumerator() | ForEach-Object { [pscustomobject]@{ name = $_.Key; digest = $_.Value } })
            $slice = @($all | Select-Object -Skip (($page - 1) * $size) -First $size)
            $next = if ($page * $size -lt $all.Count) { "https://hub.docker.com/v2/repositories/$repo/tags?page=$($page + 1)&page_size=$size&name=." } else { $null }
            return [pscustomobject]@{ count = $all.Count; next = $next; results = $slice }
        }

        if ($Uri -match 'api\.github\.com/repos/PowerShell/PowerShell/releases') {
            return @($global:FakeRegistry.PowerShellReleases.GetEnumerator() | ForEach-Object {
                $release = $_
                [pscustomobject]@{
                    tag_name   = "v$($release.Key)"
                    draft      = $false
                    prerelease = $release.Key -match '-'
                    assets     = @('arm64', 'x64' | ForEach-Object {
                        [pscustomobject]@{ name = "powershell-$($release.Key)-linux-$_.tar.gz"; digest = $release.Value }
                    })
                }
            })
        }

        throw "the fake registry does not know $Uri"
    }

    # A working tree holding the real pin files, so the script's own regexes are
    # what is under test rather than a simplified stand-in.
    function New-PinTree {
        param(
            [string]$PlaywrightVersion = '0.0.79',
            [string]$DotnetEfVersion = '10.0.10',
            # The EF Core version the projects reference, which dotnet-ef follows.
            [string]$EfCoreVersion = $DotnetEfVersion,
            [string]$LycheeTag = '0.24.2',
            [string]$LycheeDigest = $script:DigestA,
            [string]$TrivyTag = '0.76.0',
            [string]$TrivyDigest = $script:DigestA,
            [string]$PowerShellVersion = '7.6.11',
            [string]$PowerShellDigest = $script:DigestA
        )

        $root = Join-Path $TestDrive ("Pins_" + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path (Join-Path $root '.devcontainer') -Force | Out-Null
        New-Item -ItemType Directory -Path (Join-Path $root 'scripts') -Force | Out-Null
        New-Item -ItemType Directory -Path (Join-Path $root '.github') -Force | Out-Null
        New-Item -ItemType Directory -Path (Join-Path $root 'src/JIM.PostgresData') -Force | Out-Null

        Set-Content -Path (Join-Path $root 'src/JIM.PostgresData/JIM.PostgresData.csproj') -Value @"
<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <PackageReference Include="Microsoft.EntityFrameworkCore.Design" Version="$EfCoreVersion">
      <PrivateAssets>all</PrivateAssets>
    </PackageReference>
    <PackageReference Include="Microsoft.EntityFrameworkCore.Tools" Version="$EfCoreVersion">
      <PrivateAssets>all</PrivateAssets>
    </PackageReference>
  </ItemGroup>
</Project>
"@

        Set-Content -Path (Join-Path $root '.github/trivy-image.txt') -Value @"
# The Trivy scanner image the scan-images job runs, pinned by tag and digest.
aquasec/trivy:$TrivyTag@$TrivyDigest
"@

        Set-Content -Path (Join-Path $root 'scripts/Test-DocsSite.ps1') -Value @"
# lychee $LycheeTag, the official multi-architecture image, pinned by digest.
# Docker verifies the digest; the tag is kept beside it for readability.
`$LycheeImage = 'lycheeverse/lychee:$LycheeTag@$LycheeDigest'
"@

        Set-Content -Path (Join-Path $root '.devcontainer/setup.sh') -Value @"
#!/usr/bin/env bash
if dotnet tool install --global dotnet-ef --version $DotnetEfVersion; then
    print_success "dotnet-ef $DotnetEfVersion installed globally"
fi
PWSH_VERSION="$PowerShellVersion"
PWSH_SHA256_ARM64="$($PowerShellDigest -replace '^sha256:')"
PWSH_SHA256_X64="$($PowerShellDigest -replace '^sha256:')"
PLAYWRIGHT_MCP_VERSION="$PlaywrightVersion"
npm install -g "@playwright/mcp@`${PLAYWRIGHT_MCP_VERSION}" --silent
"@

        Set-Content -Path (Join-Path $root '.mcp.json') -Value @"
{
  "mcpServers": {
    "playwright": {
      "command": "npx",
      "args": ["-y", "@playwright/mcp@$PlaywrightVersion"]
    }
  }
}
"@

        return $root
    }

    function Invoke-CheckToolingPins {
        param([string]$Tree, [switch]$Apply, [string]$OutputFile)

        Push-Location $Tree
        try {
            $env:GITHUB_OUTPUT = $OutputFile
            $script:Output = & $script:ScriptPath -Apply:$Apply *>&1 | Out-String
            $script:ExitCode = $LASTEXITCODE
        } finally {
            $env:GITHUB_OUTPUT = $null
            Pop-Location
        }
    }
}

AfterAll {
    # The fake registry is global so the script under test can see it; remove it, or it shadows the real
    # Invoke-RestMethod in every test file Pester runs after this one.
    Remove-Item -Path Function:Invoke-RestMethod -ErrorAction SilentlyContinue
    Remove-Variable -Name FakeRegistry -Scope Global -ErrorAction SilentlyContinue
}

Describe 'check-tooling-pins.ps1' {

    BeforeEach {
        New-FakeRegistry
    }

    Context 'when every pin is current and still published' {

        It 'reports nothing to evaluate' {
            New-FakeRegistry -NpmLatest '0.0.79' -NpmVersions @('0.0.78', '0.0.79') -NuGetVersions @('10.0.9', '10.0.10')

            Invoke-CheckToolingPins -Tree (New-PinTree)

            $script:ExitCode | Should -Be 0
        }
    }

    Context 'when a newer version is available' {

        It 'proposes the bump' {
            $tree = New-PinTree
            Invoke-CheckToolingPins -Tree $tree

            $script:ExitCode | Should -Be 2
            Get-Content (Join-Path $tree 'tooling-pin-pr-body.md') -Raw | Should -Match '0\.0\.80'
        }
    }

    Context 'when the pinned version has been withdrawn from the registry' {

        It 'fails loudly rather than reporting the pin as current' {
            # 0.0.79 is pinned, unpublished upstream, and 0.0.78 is the latest
            # left: nothing is "behind", so the newer-version check alone sees a
            # perfectly healthy pin.
            New-FakeRegistry -NpmLatest '0.0.78' -NpmVersions @('0.0.77', '0.0.78') -NuGetVersions @('10.0.9', '10.0.10')

            Invoke-CheckToolingPins -Tree (New-PinTree)

            $script:ExitCode | Should -Be 3
            $script:Output | Should -Match 'WITHDRAWN'
            $script:Output | Should -Match '@playwright/mcp'
        }

        It 'catches a withdrawn NuGet pin as well as an npm one' {
            New-FakeRegistry -NuGetVersions @('10.0.9', '10.0.11')

            Invoke-CheckToolingPins -Tree (New-PinTree)

            $script:ExitCode | Should -Be 3
            $script:Output | Should -Match 'dotnet-ef'
        }

        It 'still proposes and applies the bump that clears it' {
            # Reporting the problem must not suppress the fix: the pinned 0.0.79
            # is gone AND 0.0.80 is available, so the run has to do both.
            New-FakeRegistry -NpmLatest '0.0.80' -NpmVersions @('0.0.78', '0.0.80') -NuGetVersions @('10.0.9', '10.0.10')
            $tree = New-PinTree

            Invoke-CheckToolingPins -Tree $tree -Apply

            $script:ExitCode | Should -Be 3
            Get-Content (Join-Path $tree 'tooling-pin-pr-body.md') -Raw | Should -Match '0\.0\.80'
            Get-Content (Join-Path $tree '.mcp.json') -Raw | Should -Match '@playwright/mcp@0\.0\.80'
            Get-Content (Join-Path $tree '.devcontainer/setup.sh') -Raw | Should -Match 'PLAYWRIGHT_MCP_VERSION="0\.0\.80"'
        }

        It 'tells the workflow, so the run can be failed after the PR is raised' {
            New-FakeRegistry -NpmLatest '0.0.78' -NpmVersions @('0.0.77', '0.0.78') -NuGetVersions @('10.0.9', '10.0.10')
            $outputFile = Join-Path $TestDrive ("out_" + [guid]::NewGuid().ToString('N') + '.txt')

            Invoke-CheckToolingPins -Tree (New-PinTree) -OutputFile $outputFile

            $written = Get-Content $outputFile -Raw
            $written | Should -Match 'unavailable=true'
            $written | Should -Match 'unavailable_tools=.*playwright'
        }
    }

    Context 'when a Docker Hub image pin is behind' {

        It 'proposes the newer release, moving the tag and its digest together' {
            New-FakeRegistry -NpmLatest '0.0.79' -NpmVersions @('0.0.79') -NuGetVersions @('10.0.10') -DockerTags ([ordered]@{
                '0.24.2' = $script:DigestA; '0.25' = $script:DigestB; '0.25.0' = $script:DigestB; '0.25.0-alpine' = $script:DigestC; 'latest' = $script:DigestB
            })
            $tree = New-PinTree

            Invoke-CheckToolingPins -Tree $tree -Apply

            $script:ExitCode | Should -Be 2
            $pin = Get-Content (Join-Path $tree 'scripts/Test-DocsSite.ps1') -Raw
            $pin | Should -Match "lycheeverse/lychee:0\.25\.0@$([regex]::Escape($script:DigestB))'"
            $pin | Should -Match '# lychee 0\.25\.0,'
            Get-Content (Join-Path $tree 'tooling-pin-pr-body.md') -Raw | Should -Match 'lycheeverse/lychee'
        }

        It 'proposes the new digest when the pinned release was pushed again upstream' {
            # Same tag, different image: a rebuild of the release (a base image
            # fix, say). The pin still pulls, but no longer what the tag names.
            New-FakeRegistry -NpmLatest '0.0.79' -NpmVersions @('0.0.79') -NuGetVersions @('10.0.10') -DockerTags ([ordered]@{ '0.24.2' = $script:DigestB })
            $tree = New-PinTree

            Invoke-CheckToolingPins -Tree $tree -Apply

            $script:ExitCode | Should -Be 2
            Get-Content (Join-Path $tree 'scripts/Test-DocsSite.ps1') -Raw | Should -Match "lycheeverse/lychee:0\.24\.2@$([regex]::Escape($script:DigestB))'"
        }

        It 'reads every page of tags, so a release past the first page is still found' {
            New-FakeRegistry -NpmLatest '0.0.79' -NpmVersions @('0.0.79') -NuGetVersions @('10.0.10') -DockerPageSize 2 -DockerTags ([ordered]@{
                'latest' = $script:DigestB; '0.24.2' = $script:DigestA; '0.24.2-alpine' = $script:DigestC; '0.26.1' = $script:DigestB
            })

            Invoke-CheckToolingPins -Tree (New-PinTree)

            $script:ExitCode | Should -Be 2
            $script:Output | Should -Match 'lycheeverse/lychee\s+0\.24\.2\s+->\s+0\.26\.1\s+UPDATE'
        }

        It 'fails loudly when the pinned release is gone from Docker Hub' {
            New-FakeRegistry -NpmLatest '0.0.79' -NpmVersions @('0.0.79') -NuGetVersions @('10.0.10') -DockerTags ([ordered]@{ '0.24.1' = $script:DigestB })

            Invoke-CheckToolingPins -Tree (New-PinTree)

            $script:ExitCode | Should -Be 3
            $script:Output | Should -Match 'lycheeverse/lychee.*WITHDRAWN'
        }

        It 'reports a current image as current' {
            New-FakeRegistry -NpmLatest '0.0.79' -NpmVersions @('0.0.79') -NuGetVersions @('10.0.10')

            Invoke-CheckToolingPins -Tree (New-PinTree)

            $script:ExitCode | Should -Be 0
            $script:Output | Should -Match 'lycheeverse/lychee\s+0\.24\.2\s+->\s+0\.24\.2\s+current'
        }
    }

    Context 'when the Trivy scanner image pin is behind' {

        It 'proposes the newer scanner release, moving its tag and digest together' {
            New-FakeRegistry -NpmLatest '0.0.79' -NpmVersions @('0.0.79') -NuGetVersions @('10.0.10') -TrivyTags ([ordered]@{
                '0.76.0' = $script:DigestA; '0.77.0' = $script:DigestB; '0.77.0-arm64' = $script:DigestC; 'latest' = $script:DigestB
            })
            $tree = New-PinTree

            Invoke-CheckToolingPins -Tree $tree -Apply

            $script:ExitCode | Should -Be 2
            Get-Content (Join-Path $tree '.github/trivy-image.txt') -Raw |
                Should -Match "(?m)^aquasec/trivy:0\.77\.0@$([regex]::Escape($script:DigestB))$"
            # The lychee pin is current, so it is left alone.
            Get-Content (Join-Path $tree 'scripts/Test-DocsSite.ps1') -Raw | Should -Match 'lycheeverse/lychee:0\.24\.2@'
        }

        It 'fails loudly when the pinned scanner release is gone from Docker Hub' {
            New-FakeRegistry -NpmLatest '0.0.79' -NpmVersions @('0.0.79') -NuGetVersions @('10.0.10') -TrivyTags ([ordered]@{ '0.77.0' = $script:DigestB })

            Invoke-CheckToolingPins -Tree (New-PinTree)

            $script:ExitCode | Should -Be 3
            $script:Output | Should -Match 'aquasec/trivy.*WITHDRAWN'
        }
    }

    Context 'when the PowerShell release pin is behind' {

        BeforeEach {
            $script:Current = @{ NpmLatest = '0.0.79'; NpmVersions = @('0.0.79'); NuGetVersions = @('10.0.10') }
        }

        It 'moves the version and both architectures'' checksums together' {
            New-FakeRegistry @script:Current -PowerShellReleases ([ordered]@{ '7.6.12' = $script:DigestB; '7.6.11' = $script:DigestA })
            $tree = New-PinTree

            Invoke-CheckToolingPins -Tree $tree -Apply

            $script:ExitCode | Should -Be 2
            $setup = Get-Content (Join-Path $tree '.devcontainer/setup.sh') -Raw
            $setup | Should -Match 'PWSH_VERSION="7\.6\.12"'
            $setup | Should -Match "PWSH_SHA256_ARM64=`"$('b' * 64)`""
            $setup | Should -Match "PWSH_SHA256_X64=`"$('b' * 64)`""
        }

        It 'stays on the 7.6 line and ignores previews' {
            New-FakeRegistry @script:Current -PowerShellReleases ([ordered]@{
                '7.7.1' = $script:DigestB; '7.6.12-preview.1' = $script:DigestB; '7.6.11' = $script:DigestA })

            Invoke-CheckToolingPins -Tree (New-PinTree)

            $script:ExitCode | Should -Be 0
            $script:Output | Should -Match 'PowerShell\s+7\.6\.11\s+->\s+7\.6\.11\s+current'
        }

        It 'fails loudly when the pinned release is gone from GitHub' {
            New-FakeRegistry @script:Current -PowerShellReleases ([ordered]@{ '7.6.10' = $script:DigestB })

            Invoke-CheckToolingPins -Tree (New-PinTree)

            $script:ExitCode | Should -Be 3
            $script:Output | Should -Match 'PowerShell.*WITHDRAWN'
        }

        It 'refuses to propose a release that lacks a checksum for an architecture' {
            New-FakeRegistry @script:Current -PowerShellReleases ([ordered]@{ '7.6.12' = $null; '7.6.11' = $script:DigestA })

            Invoke-CheckToolingPins -Tree (New-PinTree) -Apply

            $script:ExitCode | Should -Be 1
        }
    }

    Context 'when dotnet-ef has to follow the EF Core version the projects use' {

        # The CLI drives the projects' own EF Core design-time assemblies, so it has to stay on their
        # version; the newest dotnet-ef on NuGet is the wrong target as soon as a new EF Core major ships.

        It 'proposes no new major while the projects stay on the old one' {
            New-FakeRegistry -NpmLatest '0.0.79' -NpmVersions @('0.0.79') -NuGetVersions @('10.0.10', '10.0.11', '11.0.0')

            Invoke-CheckToolingPins -Tree (New-PinTree -DotnetEfVersion '10.0.10' -EfCoreVersion '10.0.10')

            $script:ExitCode | Should -Be 0
            $script:Output | Should -Match 'dotnet-ef\s+10\.0\.10\s+->\s+10\.0\.10\s+current'
        }

        It 'moves to the version EF Core moved to, not the newest published' {
            New-FakeRegistry -NpmLatest '0.0.79' -NpmVersions @('0.0.79') -NuGetVersions @('10.0.10', '10.0.11', '11.0.0')
            $tree = New-PinTree -DotnetEfVersion '10.0.10' -EfCoreVersion '10.0.11'

            Invoke-CheckToolingPins -Tree $tree -Apply

            $script:ExitCode | Should -Be 2
            $setup = Get-Content (Join-Path $tree '.devcontainer/setup.sh') -Raw
            $setup | Should -Match 'dotnet-ef --version 10\.0\.11;'
            $setup | Should -Match 'dotnet-ef 10\.0\.11 installed globally'
            $setup | Should -Not -Match '11\.0\.0'
        }

        It 'waits while the matching dotnet-ef is not yet on NuGet' {
            New-FakeRegistry -NpmLatest '0.0.79' -NpmVersions @('0.0.79') -NuGetVersions @('10.0.10', '11.0.0')

            Invoke-CheckToolingPins -Tree (New-PinTree -DotnetEfVersion '10.0.10' -EfCoreVersion '10.0.11')

            $script:ExitCode | Should -Be 0
            $script:Output | Should -Match 'dotnet-ef\s+10\.0\.10\s+->\s+10\.0\.10\s+current'
            $script:Output | Should -Match '10\.0\.11.*not yet published'
        }
    }

    Context "against the repository's own pin files" {

        It 'finds every pin, so a reworded pin line cannot leave a tool unwatched' {
            # The trees above are written to match the pin files, which is no proof the files still match the
            # patterns. Copy the real ones and read them: a pattern that no longer matches throws here.
            $repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
            $tree = Join-Path $TestDrive ("Real_" + [guid]::NewGuid().ToString('N'))
            foreach ($file in @('.devcontainer/setup.sh', '.mcp.json', 'scripts/Test-DocsSite.ps1', '.github/trivy-image.txt', 'src/JIM.PostgresData/JIM.PostgresData.csproj')) {
                New-Item -ItemType Directory -Path (Split-Path (Join-Path $tree $file)) -Force | Out-Null
                Copy-Item -Path (Join-Path $repoRoot $file) -Destination (Join-Path $tree $file)
            }

            Invoke-CheckToolingPins -Tree $tree

            # The fake registry knows none of the real versions, so they read as withdrawn (3) or behind (2);
            # what matters is that every tool was read.
            $script:ExitCode | Should -BeIn @(2, 3)
            foreach ($name in @('@playwright/mcp', 'dotnet-ef', 'lycheeverse/lychee', 'aquasec/trivy', 'PowerShell')) {
                $script:Output | Should -Match ([regex]::Escape($name))
            }
        }
    }

    Context 'when a registry cannot be reached' {

        It 'refuses to report a result' {
            New-FakeRegistry
            $global:FakeRegistry.Failing = $true

            Invoke-CheckToolingPins -Tree (New-PinTree)

            # A silent false negative would leave the pin unmonitored while
            # looking healthy, which is the failure mode this whole family of
            # checks exists to avoid.
            $script:ExitCode | Should -Be 1
        }
    }
}
