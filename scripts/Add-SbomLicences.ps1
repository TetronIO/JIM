# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Declares the licence of each NuGet package in an SPDX SBOM.

.DESCRIPTION
    Syft cannot tell a NuGet package's licence from the DLLs in an image, so it records NOASSERTION for all of them,
    while section 6 of JIM's licence says the SBOM gives each component's licence identifier. The image build has
    already worked them out (docker/notices/Write-ThirdPartyNotices.ps1); this copies them across, and adds the packages
    Syft leaves out, which are those with only native files.

    It warns, rather than fails, about a NuGet package with no licence recorded: the release has tagged its images by the
    time it runs, so failing would leave a release half made.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$SbomPath,

    # nuget-licences.json from the image the SBOM describes.
    [Parameter(Mandatory)]
    [string]$LicencesPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$sbom = Get-Content -Raw -LiteralPath $SbomPath | ConvertFrom-Json -AsHashtable -DateKind String
$licences = @{}
foreach ($entry in Get-Content -Raw -LiteralPath $LicencesPath | ConvertFrom-Json) {
    $licences["$($entry.name) $($entry.version)"] = $entry.licence
}

# What Syft reports as NuGet packages from the files themselves, under names no restored package has.
$fromFiles = [ordered]@{
    'Microsoft.NETCore.App.Runtime.*'     = 'MIT'
    'Microsoft.AspNetCore.App.Runtime.*'  = 'MIT'
    'PowerShell 7'                        = 'MIT'
    'Microsoft.Management.Infrastructure' = 'MIT'
    'JIM.*'                               = 'LicenseRef-Tetron-Software-Licence-Agreement'
    'Tetron.*'                            = 'LicenseRef-Tetron-Software-Licence-Agreement'
}

$declared = @{}
$unknown = [System.Collections.Generic.List[string]]::new()
$used = [System.Collections.Generic.List[string]]::new([string[]]@($licences.Values))
foreach ($package in $sbom['packages']) {
    if (-not $package.ContainsKey('externalRefs')) { continue }
    if (-not ($package['externalRefs'] | Where-Object { $_['referenceLocator'] -like 'pkg:nuget/*' })) { continue }
    $key = "$($package['name']) $($package['versionInfo'])"
    if ($licences.ContainsKey($key)) {
        $package['licenseDeclared'] = $licences[$key]
        $declared[$key] = $true
        continue
    }
    $match = $fromFiles.Keys | Where-Object { $package['name'] -like $_ } | Select-Object -First 1
    if ($match) {
        $package['licenseDeclared'] = $fromFiles[$match]
        $used.Add($fromFiles[$match])
    }
    else { $unknown.Add($key) }
}

# The image itself is what the document describes; a package Syft missed belongs to it.
$image = @($sbom['relationships'] | Where-Object { $_['relationshipType'] -eq 'DESCRIBES' })[0]['relatedSpdxElement']
$added = 0
foreach ($key in $licences.Keys | Where-Object { -not $declared.ContainsKey($_) } | Sort-Object) {
    $name, $version = $key -split ' ', 2
    $id = "SPDXRef-Package-nuget-$name-$version" -replace '[^A-Za-z0-9.-]', '-'
    $sbom['packages'] += [ordered]@{
        name = $name; SPDXID = $id; versionInfo = $version; downloadLocation = 'NOASSERTION'; filesAnalyzed = $false
        licenseConcluded = 'NOASSERTION'; licenseDeclared = $licences[$key]; copyrightText = 'NOASSERTION'
        externalRefs = @([ordered]@{ referenceCategory = 'PACKAGE-MANAGER'; referenceType = 'purl'; referenceLocator = "pkg:nuget/$name@$version" })
    }
    $sbom['relationships'] += [ordered]@{ spdxElementId = $image; relatedSpdxElement = $id; relationshipType = 'CONTAINS' }
    $added++
}
if ($unknown.Count -gt 0) { Write-Warning "No licence recorded in ${SbomPath} for: $($unknown -join ', ')" }

# SPDX requires every LicenseRef- identifier a document uses to be defined in it.
$defined = [System.Collections.Generic.List[object]]::new()
if ($sbom.ContainsKey('hasExtractedLicensingInfos')) { $defined.AddRange([object[]]$sbom['hasExtractedLicensingInfos']) }
foreach ($reference in $used | Where-Object { $_ -like 'LicenseRef-*' } | Sort-Object -Unique) {
    if ($defined | Where-Object { $_['licenseId'] -eq $reference }) { continue }
    $defined.Add(@{ licenseId = $reference; extractedText = $(if ($reference -like 'LicenseRef-Tetron-*') { 'See https://junctional.io/license.' } else { 'See /app/third-party-notices in the image.' }) })
}
if ($defined.Count -gt 0) { $sbom['hasExtractedLicensingInfos'] = $defined.ToArray() }

$sbom | ConvertTo-Json -Depth 100 -Compress | Set-Content -LiteralPath $SbomPath
Write-Host "Declared the licences of $($declared.Count) NuGet packages in $SbomPath, and added $added that Syft had missed."
