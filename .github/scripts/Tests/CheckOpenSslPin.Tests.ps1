# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for .github/scripts/check-openssl-pin.ps1.

.DESCRIPTION
    Every production image builds OpenSSL from source for FIPS mode (#256), and nothing
    else watches that build: Trivy reads package databases and Dependabot has no ecosystem
    for a source tarball. These tests pin down what the check proposes and, as much, what it
    must never touch: the FIPS provider moves only to a version with its own certificate, so
    a core bump leaves OPENSSL_FIPS_PROVIDER_VERSION and its checksum exactly as they were.

    Upstream is faked by shadowing `git` (the tag listing) and Invoke-WebRequest (the
    release's published .sha256) with functions, which beat both an application and a
    cmdlet in PowerShell's command resolution. State lives in $global: for the reason
    CheckToolingPins.Tests.ps1 gives.
#>

BeforeAll {
    $script:ScriptPath = (Resolve-Path (Join-Path $PSScriptRoot '..' 'check-openssl-pin.ps1')).Path
    $script:Dockerfiles = @('src/JIM.Web/Dockerfile', 'src/JIM.Worker/Dockerfile', 'src/JIM.Scheduler/Dockerfile')

    # A checksum per release, so a test can tell which release a file was moved to.
    function Get-FakeSha {
        param([string]$Version)
        $hex = [System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($Version))
        return ([System.Convert]::ToHexString($hex)).ToLowerInvariant()
    }

    function New-FakeUpstream {
        param(
            # Tags as `git ls-remote --tags --refs` lists them; other series and pre-releases
            # are there so the script has to ignore them.
            [string[]]$Tags = @('openssl-3.5.8', 'openssl-3.5.9', 'openssl-3.6.0', 'openssl-3.5.10-alpha1', 'OpenSSL_1_1_1w'),
            # Releases whose .sha256 asset is published; a tag can exist before its release does.
            [string[]]$Published = @('3.5.8', '3.5.9', '3.6.0'),
            # A checksum the release publishes in place of the one Get-FakeSha gives.
            [hashtable]$ShaOverride = @{}
        )
        $global:FakeUpstream = @{
            Tags        = $Tags
            Published   = $Published
            ShaOverride = $ShaOverride
            GitFailing  = $false
            WebFailing  = $false
            Uris        = [System.Collections.ArrayList]::new()
        }
    }

    function global:git {
        $joined = $args -join ' '
        if ($joined -notmatch '^ls-remote ') { throw "the fake git does not know: git $joined" }
        if ($global:FakeUpstream.GitFailing) {
            $global:LASTEXITCODE = 128
            return 'fatal: unable to access https://github.com/openssl/openssl/'
        }
        $global:LASTEXITCODE = 0
        $i = 0
        foreach ($tag in $global:FakeUpstream.Tags) {
            $i++
            "$('{0:x40}' -f $i)`trefs/tags/$tag"
        }
    }

    function global:Invoke-WebRequest {
        param([string]$Uri, [int]$TimeoutSec, [switch]$SkipHttpErrorCheck, [string]$UserAgent)
        $global:FakeUpstream.Uris.Add($Uri) | Out-Null
        if ($global:FakeUpstream.WebFailing) { throw 'the fake release host is refusing connections' }
        if ($Uri -notmatch '/releases/download/openssl-(?<v>[^/]+)/openssl-\k<v>\.tar\.gz\.sha256$') {
            throw "the fake release host does not know $Uri"
        }
        $version = $Matches.v
        if ($global:FakeUpstream.Published -notcontains $version) {
            return [pscustomobject]@{ StatusCode = 404; Content = 'Not Found' }
        }
        $sha = if ($global:FakeUpstream.ShaOverride.ContainsKey($version)) { $global:FakeUpstream.ShaOverride[$version] } else { Get-FakeSha $version }
        # GitHub serves the asset as application/octet-stream, which Invoke-WebRequest hands back as bytes.
        return [pscustomobject]@{ StatusCode = 200; Content = [System.Text.Encoding]::ASCII.GetBytes("$sha *openssl-$version.tar.gz`n") }
    }

    # A working tree holding the pin sites as the real files write them, so the script's own
    # patterns are what is under test.
    function New-PinTree {
        param(
            [string]$CoreVersion = '3.5.9',
            [string]$ProviderVersion = '3.5.9',
            # One Dockerfile's core version, to model the three drifting apart.
            [string]$SchedulerCoreVersion = $CoreVersion
        )
        $root = Join-Path $TestDrive ('Pins_' + [guid]::NewGuid().ToString('N'))
        foreach ($file in $script:Dockerfiles) {
            New-Item -ItemType Directory -Path (Join-Path $root (Split-Path $file)) -Force | Out-Null
            $core = if ($file -like '*Scheduler*') { $SchedulerCoreVersion } else { $CoreVersion }
            Set-Content -Path (Join-Path $root $file) -Value @"
FROM mcr.microsoft.com/dotnet/sdk:10.0-resolute AS openssl
# than the validated $ProviderVersion. Every image builds this stage from identical instructions.
ARG OPENSSL_CORE_VERSION=$core
ARG OPENSSL_CORE_SHA256=$(Get-FakeSha $core)
ARG OPENSSL_FIPS_PROVIDER_VERSION=$ProviderVersion
ARG OPENSSL_FIPS_PROVIDER_SHA256=$(Get-FakeSha $ProviderVersion)
RUN fetch "`$OPENSSL_CORE_VERSION" "`$OPENSSL_CORE_SHA256"
"@
        }
        New-Item -ItemType Directory -Path (Join-Path $root 'third-party-notices') -Force | Out-Null
        Set-Content -Path (Join-Path $root 'third-party-notices/README.md') -Value @"
| Component | Version | Used for | Licence | Text |
| --- | --- | --- | --- | --- |
| OpenSSL, with the OpenSSL FIPS Provider, built from source into ``/opt/jim-openssl`` | Core library $CoreVersion, FIPS Provider $ProviderVersion | Cryptography in FIPS mode | Apache License 2.0 | [OpenSSL-LICENSE.txt](OpenSSL-LICENSE.txt) |
"@
        return $root
    }

    function Invoke-CheckOpenSslPin {
        param([string]$Tree, [switch]$Apply)
        $script:OutputFile = Join-Path $TestDrive ('out_' + [guid]::NewGuid().ToString('N'))
        Push-Location $Tree
        try {
            $env:GITHUB_OUTPUT = $script:OutputFile
            $script:Output = & $script:ScriptPath -Apply:$Apply *>&1 | Out-String
            $script:ExitCode = $LASTEXITCODE
        } finally {
            $env:GITHUB_OUTPUT = $null
            Pop-Location
        }
        $script:Outputs = @{}
        if (Test-Path $script:OutputFile) {
            foreach ($line in Get-Content $script:OutputFile) {
                $name, $value = $line -split '=', 2
                $script:Outputs[$name] = $value
            }
        }
    }

    function Get-Pin {
        param([string]$Tree, [string]$File, [string]$Name)
        $text = Get-Content -Path (Join-Path $Tree $File) -Raw
        return [regex]::Match($text, "(?m)(?<=^ARG $Name=)\S+").Value
    }

    function Get-NoticeVersions {
        param([string]$Tree)
        return [regex]::Match((Get-Content -Path (Join-Path $Tree 'third-party-notices/README.md') -Raw), 'Core library \S+, FIPS Provider [\d.]+').Value
    }
}

AfterAll {
    # Global so the script under test can see them; remove them, or they shadow the real
    # git and Invoke-WebRequest in every test file Pester runs after this one.
    Remove-Item -Path Function:git -ErrorAction SilentlyContinue
    Remove-Item -Path Function:Invoke-WebRequest -ErrorAction SilentlyContinue
    Remove-Variable -Name FakeUpstream -Scope Global -ErrorAction SilentlyContinue
}

Describe 'check-openssl-pin.ps1' {

    BeforeEach {
        New-FakeUpstream
    }

    Context 'when the core library is on the latest 3.5 release' {

        It 'reports nothing to evaluate and changes nothing' {
            $tree = New-PinTree
            Invoke-CheckOpenSslPin -Tree $tree -Apply

            $script:ExitCode | Should -Be 0 -Because $script:Output
            $script:Outputs.has_updates | Should -Be 'false'
            Get-Pin $tree 'src/JIM.Web/Dockerfile' 'OPENSSL_CORE_VERSION' | Should -Be '3.5.9'
        }

        It 'ignores other series, pre-releases and old-style tags' {
            # 3.6.0 and 3.5.10-alpha1 are both "newer" than 3.5.9, and neither is a 3.5 release.
            $tree = New-PinTree
            Invoke-CheckOpenSslPin -Tree $tree

            $script:ExitCode | Should -Be 0 -Because $script:Output
        }
    }

    Context 'when a newer 3.5 release is published' {

        BeforeEach {
            New-FakeUpstream -Tags @('openssl-3.5.9', 'openssl-3.5.10', 'openssl-3.6.0') -Published @('3.5.9', '3.5.10', '3.6.0')
        }

        It 'reports the bump and, without -Apply, leaves the files alone' {
            $tree = New-PinTree
            Invoke-CheckOpenSslPin -Tree $tree

            $script:ExitCode | Should -Be 2 -Because $script:Output
            $script:Outputs.has_updates | Should -Be 'true'
            foreach ($file in $script:Dockerfiles) {
                Get-Pin $tree $file 'OPENSSL_CORE_VERSION' | Should -Be '3.5.9'
            }
        }

        It 'moves the core version and checksum in all three Dockerfiles with -Apply' {
            $tree = New-PinTree
            Invoke-CheckOpenSslPin -Tree $tree -Apply

            $script:ExitCode | Should -Be 2 -Because $script:Output
            foreach ($file in $script:Dockerfiles) {
                Get-Pin $tree $file 'OPENSSL_CORE_VERSION' | Should -Be '3.5.10'
                Get-Pin $tree $file 'OPENSSL_CORE_SHA256' | Should -Be (Get-FakeSha '3.5.10')
            }
        }

        It 'never moves the FIPS provider' {
            $tree = New-PinTree
            Invoke-CheckOpenSslPin -Tree $tree -Apply

            foreach ($file in $script:Dockerfiles) {
                Get-Pin $tree $file 'OPENSSL_FIPS_PROVIDER_VERSION' | Should -Be '3.5.9'
                Get-Pin $tree $file 'OPENSSL_FIPS_PROVIDER_SHA256' | Should -Be (Get-FakeSha '3.5.9')
            }
        }

        It 'moves the core library version in the third-party notices and leaves the provider''s' {
            $tree = New-PinTree
            Invoke-CheckOpenSslPin -Tree $tree -Apply

            Get-NoticeVersions $tree | Should -Be 'Core library 3.5.10, FIPS Provider 3.5.9'
        }

        It 'writes a pull request body naming both versions and the provider left behind' {
            $tree = New-PinTree
            Invoke-CheckOpenSslPin -Tree $tree -Apply

            $body = Get-Content -Path (Join-Path $tree 'openssl-pin-pr-body.md') -Raw
            $body | Should -Match '3\.5\.9'
            $body | Should -Match '3\.5\.10'
            $body | Should -Match 'FIPS Provider'
        }

        It 'takes the newest release when several have come out' {
            New-FakeUpstream -Tags @('openssl-3.5.9', 'openssl-3.5.10', 'openssl-3.5.11') -Published @('3.5.9', '3.5.10', '3.5.11')
            $tree = New-PinTree
            Invoke-CheckOpenSslPin -Tree $tree -Apply

            Get-Pin $tree 'src/JIM.Worker/Dockerfile' 'OPENSSL_CORE_VERSION' | Should -Be '3.5.11'
        }

        It 'heals Dockerfiles that have drifted apart' {
            $tree = New-PinTree -SchedulerCoreVersion '3.5.8'
            Invoke-CheckOpenSslPin -Tree $tree -Apply

            $script:ExitCode | Should -Be 2 -Because $script:Output
            foreach ($file in $script:Dockerfiles) {
                Get-Pin $tree $file 'OPENSSL_CORE_VERSION' | Should -Be '3.5.10'
            }
        }
    }

    Context 'when the newest tag has no published release yet' {

        It 'keeps the pin and reports nothing to evaluate' {
            # OpenSSL pushes the tag before the release and its assets; the next run picks it up.
            New-FakeUpstream -Tags @('openssl-3.5.9', 'openssl-3.5.10') -Published @('3.5.9')
            $tree = New-PinTree
            Invoke-CheckOpenSslPin -Tree $tree -Apply

            $script:ExitCode | Should -Be 0 -Because $script:Output
            Get-Pin $tree 'src/JIM.Web/Dockerfile' 'OPENSSL_CORE_VERSION' | Should -Be '3.5.9'
        }
    }

    Context 'when the pinned release now publishes a different checksum' {

        It 'fails and proposes nothing' {
            # A source tarball does not change after release. If its checksum has, that wants a person, not a bump.
            New-FakeUpstream -Tags @('openssl-3.5.9') -Published @('3.5.9') -ShaOverride @{ '3.5.9' = ('f' * 64) }
            $tree = New-PinTree
            Invoke-CheckOpenSslPin -Tree $tree -Apply

            $script:ExitCode | Should -Be 3 -Because $script:Output
            $script:Outputs.checksum_mismatch | Should -Be 'true'
            Get-Pin $tree 'src/JIM.Web/Dockerfile' 'OPENSSL_CORE_SHA256' | Should -Be (Get-FakeSha '3.5.9')
        }
    }

    Context 'when upstream cannot be read' {

        It 'fails rather than reporting the pin current when the tag listing fails' {
            $global:FakeUpstream.GitFailing = $true
            Invoke-CheckOpenSslPin -Tree (New-PinTree)

            $script:ExitCode | Should -Be 1 -Because $script:Output
        }

        It 'fails rather than reporting the pin current when the checksum cannot be fetched' {
            $global:FakeUpstream.WebFailing = $true
            Invoke-CheckOpenSslPin -Tree (New-PinTree)

            $script:ExitCode | Should -Be 1 -Because $script:Output
        }

        It 'fails when a Dockerfile has no core library pin to read' {
            $tree = New-PinTree
            $path = Join-Path $tree 'src/JIM.Web/Dockerfile'
            (Get-Content $path -Raw) -replace 'OPENSSL_CORE_VERSION=', 'OPENSSL_VERSION=' | Set-Content $path
            Invoke-CheckOpenSslPin -Tree $tree

            $script:ExitCode | Should -Be 1 -Because $script:Output
        }
    }
}
