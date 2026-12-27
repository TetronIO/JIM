# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for docker/notices/Write-ThirdPartyNotices.ps1.

.DESCRIPTION
    Every production image build runs the script over the published application. It must list each NuGet package that
    ships, with its licence and copyright notice, and must fail the build for a package whose licence nobody has
    reviewed or whose terms forbid distribution.
#>

BeforeAll {
    $script:Script = Join-Path $PSScriptRoot '..' '..' 'docker' 'notices' 'Write-ThirdPartyNotices.ps1'

    function New-Package {
        param([string]$Name, [string]$Version = '1.0.0', [string]$LicenceXml, [string]$Copyright, [hashtable]$Files = @{})
        $id = $Name.ToLowerInvariant()
        $folder = Join-Path $script:Packages $id $Version
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
        $copyrightXml = if ($Copyright) { "<copyright>$Copyright</copyright>" }
        Set-Content -Path (Join-Path $folder "$id.nuspec") -Value @"
<?xml version="1.0"?><package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>$Name</id><version>$Version</version><authors>$Name Authors</authors>$LicenceXml$copyrightXml</metadata></package>
"@
        foreach ($file in $Files.Keys) { Set-Content -Path (Join-Path $folder $file) -Value $Files[$file] }
    }

    # Each entry is a package name and the assets its deps.json target lists.
    function Write-Deps {
        param([hashtable]$Targets)
        $target = @{}; $libraries = @{ 'JIM.Test/1.0.0' = @{ type = 'project' } }
        foreach ($key in $Targets.Keys) { $target[$key] = $Targets[$key]; $libraries[$key] = @{ type = 'package' } }
        @{ targets = @{ '.NETCoreApp,Version=v10.0' = $target }; libraries = $libraries } |
            ConvertTo-Json -Depth 8 | Set-Content -Path (Join-Path $script:Publish 'JIM.Test.deps.json')
    }

    function Invoke-Script { & $script:Script -PublishPath $script:Publish -PackagesPath $script:Packages }
    function Get-Notices { Get-Content -Raw (Join-Path $script:Publish 'third-party-notices' 'NUGET-PACKAGES.txt') }
    $script:Mit = '<license type="expression">MIT</license>'
    $script:Ships = @{ runtime = @{ 'lib/net10.0/A.dll' = @{} } }
}

Describe 'Write-ThirdPartyNotices.ps1' {

    BeforeEach {
        $script:Publish = Join-Path $TestDrive ([guid]::NewGuid()); $script:Packages = Join-Path $TestDrive ([guid]::NewGuid())
        New-Item -ItemType Directory -Path $script:Publish, $script:Packages | Out-Null
    }

    It 'gives a package without a licence file its standard licence text and its own copyright line' {
        New-Package 'Alpha' -LicenceXml $script:Mit -Copyright 'Copyright (c) Alpha People'
        Write-Deps @{ 'Alpha/1.0.0' = $script:Ships }
        Invoke-Script
        $notices = Get-Notices
        $notices | Should -Match 'Alpha 1\.0\.0'
        $notices | Should -Match 'Copyright \(c\) Alpha People'
        $notices | Should -Match 'Permission is hereby granted, free of charge'
    }

    It 'reproduces the licence and notice files a package carries' {
        New-Package 'Beta' -LicenceXml $script:Mit -Files @{ 'LICENSE.txt' = 'Beta licence words'; 'THIRD-PARTY-NOTICES.TXT' = 'Beta borrowed this' }
        Write-Deps @{ 'Beta/1.0.0' = $script:Ships }
        Invoke-Script
        Get-Notices | Should -Match 'Beta licence words'
        Get-Notices | Should -Match 'Beta borrowed this'
    }

    It 'records each package and licence identifier for the SBOM' {
        New-Package 'Alpha' -LicenceXml $script:Mit
        Write-Deps @{ 'Alpha/1.0.0' = $script:Ships }
        Invoke-Script
        $record = @(Get-Content -Raw (Join-Path $script:Publish 'third-party-notices' 'nuget-licences.json') | ConvertFrom-Json)
        $record.Count | Should -Be 1
        $record[0].name | Should -Be 'Alpha'
        $record[0].licence | Should -Be 'MIT'
    }

    It 'leaves out a package that ships no files' {
        New-Package 'Alpha' -LicenceXml $script:Mit
        Write-Deps @{ 'Alpha/1.0.0' = $script:Ships; 'BuildOnly/1.0.0' = @{ dependencies = @{ 'Alpha' = '1.0.0' } } }
        Invoke-Script
        Get-Notices | Should -Not -Match 'BuildOnly'
    }

    It 'fails for a licence nobody has reviewed' {
        New-Package 'Gamma' -LicenceXml '<license type="expression">GPL-3.0-only</license>'
        Write-Deps @{ 'Gamma/1.0.0' = $script:Ships }
        { Invoke-Script } | Should -Throw '*Gamma 1.0.0*GPL-3.0-only*'
    }

    It 'fails for a package with its own licence file that is not in the reviewed list' {
        New-Package 'Delta' -LicenceXml '<license type="file">LICENSE.txt</license>' -Files @{ 'LICENSE.txt' = 'Unknown terms' }
        Write-Deps @{ 'Delta/1.0.0' = $script:Ships }
        { Invoke-Script } | Should -Throw '*Delta 1.0.0*'
    }

    It 'fails when Windows files are published, whose terms forbid or restrict distribution' {
        New-Package 'Alpha' -LicenceXml $script:Mit
        Write-Deps @{ 'Alpha/1.0.0' = $script:Ships }
        New-Item -ItemType Directory -Path (Join-Path $script:Publish 'runtimes' 'win-x64') | Out-Null
        { Invoke-Script } | Should -Throw '*win-x64*'
    }

    It 'fails when a lock file is published, since the SBOM would then list packages the image does not have' {
        New-Package 'Alpha' -LicenceXml $script:Mit
        Write-Deps @{ 'Alpha/1.0.0' = $script:Ships }
        Set-Content -Path (Join-Path $script:Publish 'packages.lock.json') -Value '{}'
        { Invoke-Script } | Should -Throw '*packages.lock.json*'
    }
}

Describe 'the production Dockerfiles' {
    It '<_> writes the notices during the build' -ForEach 'Web', 'Worker', 'Scheduler' {
        Get-Content -Raw (Join-Path $PSScriptRoot '..' '..' 'src' "JIM.$_" 'Dockerfile') |
            Should -Match 'pwsh .*/docker/notices/Write-ThirdPartyNotices\.ps1 -PublishPath /app/publish'
    }
}
