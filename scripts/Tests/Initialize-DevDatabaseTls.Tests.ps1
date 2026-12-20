# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for scripts/Initialize-DevDatabaseTls.ps1.

.DESCRIPTION
    The development stack's database serves TLS only and JIM verifies its certificate, as an installation does. The
    script makes that certificate with the installer's own functions, keeps one that is current, and refuses a folder
    it cannot write (which Docker leaves, owned by root, when the stack starts before the certificate exists).
#>

BeforeAll {
    $script:ScriptPath = (Resolve-Path (Join-Path $PSScriptRoot '..' 'Initialize-DevDatabaseTls.ps1')).Path

    function New-TestFolder {
        $path = Join-Path ([System.IO.Path]::GetTempPath()) "jim-dbtls-$([Guid]::NewGuid().ToString('N'))"
        New-Item -ItemType Directory -Path $path | Out-Null
        $path
    }
}

Describe 'Initialize-DevDatabaseTls.ps1' -Skip:($IsWindows) {
    BeforeEach {
        $script:Folder = New-TestFolder
        $script:Tls = Join-Path $script:Folder 'database-tls'
    }

    AfterEach {
        if (Test-Path $script:Folder) {
            & chmod -R u+rwx $script:Folder
            Remove-Item -Recurse -Force $script:Folder
        }
    }

    It 'creates a certificate for jim.database that verifies against the certificate authority JIM trusts' {
        & $script:ScriptPath -Path $script:Folder

        $ca = Join-Path $script:Tls 'trust/ca.crt'
        $certificate = Join-Path $script:Tls 'server/server.crt'
        Join-Path $script:Tls 'server/server.key' | Should -Exist
        & openssl verify -CAfile $ca -verify_hostname jim.database $certificate | Should -BeLike '*: OK'
    }

    It 'keeps a certificate that is current' {
        & $script:ScriptPath -Path $script:Folder
        $before = Get-Content -Raw (Join-Path $script:Tls 'server/server.crt')

        & $script:ScriptPath -Path $script:Folder

        Get-Content -Raw (Join-Path $script:Tls 'server/server.crt') | Should -BeExactly $before
    }

    It 'makes a new pair when a file is missing' {
        & $script:ScriptPath -Path $script:Folder
        $before = Get-Content -Raw (Join-Path $script:Tls 'trust/ca.crt')
        Remove-Item (Join-Path $script:Tls 'server/server.key') -Force

        & $script:ScriptPath -Path $script:Folder

        Join-Path $script:Tls 'server/server.key' | Should -Exist
        Get-Content -Raw (Join-Path $script:Tls 'trust/ca.crt') | Should -Not -BeExactly $before
    }

    It 'works when checked out with CRLF line endings, as .gitattributes checks out every .ps1' {
        # A copy of the script with CRLF endings, beside a deploy/setup.sh where it looks for the installer.
        $copyRoot = Join-Path $script:Folder 'checkout'
        New-Item -ItemType Directory -Path (Join-Path $copyRoot 'scripts'), (Join-Path $copyRoot 'deploy') | Out-Null
        $setup = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' 'deploy' 'setup.sh')).Path
        Copy-Item $setup (Join-Path $copyRoot 'deploy' 'setup.sh')
        $crlf = ((Get-Content -Raw $script:ScriptPath) -replace "`r`n", "`n") -replace "`n", "`r`n"
        $copy = Join-Path $copyRoot 'scripts' 'Initialize-DevDatabaseTls.ps1'
        [System.IO.File]::WriteAllText($copy, $crlf)

        & $copy -Path $script:Folder

        Join-Path $script:Tls 'server/server.crt' | Should -Exist
    }

    It 'refuses a folder it cannot write, saying how to remove it' -Skip:((& id -u) -eq '0') {
        New-Item -ItemType Directory -Path (Join-Path $script:Tls 'server') -Force | Out-Null
        & chmod 555 (Join-Path $script:Tls 'server')

        { & $script:ScriptPath -Path $script:Folder } | Should -Throw "*rm -rf*database-tls*"
    }
}
