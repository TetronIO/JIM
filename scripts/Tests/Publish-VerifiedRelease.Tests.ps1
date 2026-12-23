# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for scripts/Publish-VerifiedRelease.ps1 (#3384).

.DESCRIPTION
    A stand-in gh holds the release: which files it has and their checksums, and what an upload does to them. The
    script runs as release.yml runs it apart from that, so each test sees whether the release was published.
#>

BeforeAll {
    $script:ScriptPath = (Resolve-Path (Join-Path $PSScriptRoot '..' 'Publish-VerifiedRelease.ps1')).Path

    function Get-Digest([string]$Path) { 'sha256:' + (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }

    function global:gh {
        $state = $global:JimTestRelease
        $global:LASTEXITCODE = 0
        switch ($args[1]) {
            'view' {
                @{
                    isDraft = $state.IsDraft
                    assets  = @($state.Assets.Keys | ForEach-Object { @{ name = $_; digest = $state.Assets[$_] } })
                } | ConvertTo-Json -Depth 5
            }
            'upload' {
                foreach ($path in @($args | Select-Object -Skip 3 | ForEach-Object { $_ } | Where-Object { $_ -ne '--clobber' })) {
                    $state.Uploads.Add((Split-Path $path -Leaf))
                    if (-not $state.UploadsStayBroken) {
                        $state.Assets[(Split-Path $path -Leaf)] = 'sha256:' + (Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant()
                    }
                }
            }
            'edit' { $state.IsDraft = $false }
        }
    }
}

AfterAll {
    Remove-Item Function:\gh -ErrorAction SilentlyContinue
    Remove-Variable JimTestRelease -Scope Global -ErrorAction SilentlyContinue
}

Describe 'Publish-VerifiedRelease' {
    BeforeEach {
        $script:Folder = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $Folder | Out-Null
        'the bundle' | Set-Content (Join-Path $Folder 'bundle.tar.gz')
        'the installer' | Set-Content (Join-Path $Folder 'setup.sh')
        $global:JimTestRelease = @{
            IsDraft           = $true
            Uploads           = [System.Collections.Generic.List[string]]::new()
            UploadsStayBroken = $false
            Assets            = @{
                'bundle.tar.gz' = Get-Digest (Join-Path $Folder 'bundle.tar.gz')
                'setup.sh'      = Get-Digest (Join-Path $Folder 'setup.sh')
            }
        }
        $script:Files = "$Folder/*.tar.gz,$Folder/setup.sh"
    }

    It 'publishes a release whose files all match, uploading nothing again' {
        & $ScriptPath -Tag v1.2.3 -File $Files 6>$null
        $LASTEXITCODE | Should -Be 0
        $JimTestRelease.IsDraft | Should -BeFalse
        $JimTestRelease.Uploads.Count | Should -Be 0
    }

    It 'uploads a truncated file again, and only that file, before publishing' {
        $JimTestRelease.Assets['bundle.tar.gz'] = 'sha256:' + ('0' * 64)
        & $ScriptPath -Tag v1.2.3 -File $Files 6>$null
        $LASTEXITCODE | Should -Be 0
        @($JimTestRelease.Uploads) | Should -Be @('bundle.tar.gz')
        $JimTestRelease.IsDraft | Should -BeFalse
    }

    It 'uploads a file the release is missing' {
        $JimTestRelease.Assets.Remove('setup.sh')
        & $ScriptPath -Tag v1.2.3 -File $Files 6>$null
        @($JimTestRelease.Uploads) | Should -Be @('setup.sh')
        $JimTestRelease.IsDraft | Should -BeFalse
    }

    It 'leaves the release a draft when a file never matches' {
        $JimTestRelease.Assets['bundle.tar.gz'] = 'sha256:' + ('0' * 64)
        $JimTestRelease.UploadsStayBroken = $true
        & $ScriptPath -Tag v1.2.3 -File $Files 6>$null
        $LASTEXITCODE | Should -Be 1
        $JimTestRelease.Uploads.Count | Should -Be 2
        $JimTestRelease.IsDraft | Should -BeTrue
    }

    It 'does not trust a file GitHub reports no checksum for' {
        $JimTestRelease.Assets['bundle.tar.gz'] = $null
        $JimTestRelease.UploadsStayBroken = $true
        & $ScriptPath -Tag v1.2.3 -File $Files 6>$null
        $LASTEXITCODE | Should -Be 1
        $JimTestRelease.IsDraft | Should -BeTrue
    }

    It 'stops when a file it was told to check was not built' {
        { & $ScriptPath -Tag v1.2.3 -File "$Files,$Folder/*.json" 6>$null } | Should -Throw '*No file matches*json*'
        $JimTestRelease.IsDraft | Should -BeTrue
    }
}
