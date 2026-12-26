# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for scripts/Add-SbomLicences.ps1, and for the release running it before the SBOM is attached.
#>

BeforeAll {
    $script:Script = Join-Path $PSScriptRoot '..' 'Add-SbomLicences.ps1'

    function New-SbomPackage {
        param([string]$Name, [string]$Version, [string]$Type = 'nuget')
        @{ name = $Name; versionInfo = $Version; licenseDeclared = 'NOASSERTION'
            externalRefs = @(@{ referenceCategory = 'PACKAGE-MANAGER'; referenceType = 'purl'; referenceLocator = "pkg:$Type/$Name@$Version" }) }
    }
    function Invoke-Script {
        param([array]$Packages, [array]$Licences)
        $sbom = Join-Path $TestDrive 'sbom.json'; $record = Join-Path $TestDrive 'licences.json'
        @{ spdxVersion = 'SPDX-2.3'; SPDXID = 'SPDXRef-DOCUMENT'; packages = $Packages; relationships = @(
                @{ spdxElementId = 'SPDXRef-DOCUMENT'; relatedSpdxElement = 'SPDXRef-Image'; relationshipType = 'DESCRIBES' }) } | ConvertTo-Json -Depth 8 | Set-Content $sbom
        ConvertTo-Json -InputObject $Licences | Set-Content $record
        & $script:Script -SbomPath $sbom -LicencesPath $record -WarningVariable script:Warnings -WarningAction SilentlyContinue
        Get-Content -Raw $sbom | ConvertFrom-Json
    }
}

Describe 'Add-SbomLicences.ps1' {

    It 'declares the licence of a NuGet package, whatever the case of its name' {
        $sbom = Invoke-Script @(New-SbomPackage 'alpha' '1.0.0') @(@{ name = 'Alpha'; version = '1.0.0'; licence = 'MIT' })
        $sbom.packages[0].licenseDeclared | Should -Be 'MIT'
    }

    It 'leaves other package types alone' {
        $sbom = Invoke-Script @((New-SbomPackage 'alpha' '1.0.0' 'deb'), (New-SbomPackage 'alpha' '1.0.0')) @(@{ name = 'Alpha'; version = '1.0.0'; licence = 'MIT' })
        $sbom.packages[0].licenseDeclared | Should -Be 'NOASSERTION'
    }

    It 'defines a licence that has no SPDX identifier, as SPDX requires' {
        $sbom = Invoke-Script @(New-SbomPackage 'Odd' '1.0.0') @(@{ name = 'Odd'; version = '1.0.0'; licence = 'LicenseRef-Odd-Terms' })
        $sbom.packages[0].licenseDeclared | Should -Be 'LicenseRef-Odd-Terms'
        $sbom.hasExtractedLicensingInfos.licenseId | Should -Contain 'LicenseRef-Odd-Terms'
    }

    It 'adds a package Syft missed, as it does those with only native files' {
        $sbom = Invoke-Script @(New-SbomPackage 'alpha' '1.0.0') @(@{ name = 'alpha'; version = '1.0.0'; licence = 'MIT' }, @{ name = 'Beta'; version = '2.0.0'; licence = 'MIT' })
        $added = $sbom.packages | Where-Object name -EQ 'Beta'
        $added.licenseDeclared | Should -Be 'MIT'
        $added.externalRefs[0].referenceLocator | Should -Be 'pkg:nuget/Beta@2.0.0'
        $relationship = $sbom.relationships | Where-Object relatedSpdxElement -EQ $added.SPDXID
        $relationship.spdxElementId | Should -Be 'SPDXRef-Image'
        $relationship.relationshipType | Should -Be 'CONTAINS'
    }

    It 'declares the licence of the .NET runtime and of JIM itself, which are not NuGet packages the build restored' {
        $sbom = Invoke-Script @((New-SbomPackage 'Microsoft.NETCore.App.Runtime.linux-x64' '10.0.16'), (New-SbomPackage 'JIM.Web' '1.1.1')) @(@{ name = 'Alpha'; version = '1.0.0'; licence = 'MIT' })
        $sbom.packages[0].licenseDeclared | Should -Be 'MIT'
        $sbom.packages[1].licenseDeclared | Should -Be 'LicenseRef-Tetron-Software-Licence-Agreement'
        $script:Warnings | Should -BeNullOrEmpty
    }

    It 'warns of a NuGet package it has no licence for, rather than failing a release whose images are already tagged' {
        $sbom = Invoke-Script @(New-SbomPackage 'Mystery' '1.0.0') @(@{ name = 'Alpha'; version = '1.0.0'; licence = 'MIT' })
        $sbom.packages[0].licenseDeclared | Should -Be 'NOASSERTION'
        "$script:Warnings" | Should -Match 'Mystery 1\.0\.0'
    }
}

Describe 'the SBOM in release.yml' {
    It 'gets its NuGet licences before it is attached to the image' {
        $workflow = Get-Content -Raw (Join-Path $PSScriptRoot '..' '..' '.github' 'workflows' 'release.yml')
        $add = $workflow.IndexOf('./scripts/Add-SbomLicences.ps1')
        $add | Should -BeGreaterThan $workflow.IndexOf('- name: Generate SBOM')
        $add | Should -BeLessThan $workflow.IndexOf('- name: Attach SBOM to image')
    }
}
