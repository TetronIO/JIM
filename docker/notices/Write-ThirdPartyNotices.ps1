# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Writes the licence and copyright notices of every NuGet package in a published JIM service.

.DESCRIPTION
    Runs in the publish stage of each production Dockerfile. A NuGet package's notices are in the package, not in the
    DLLs the image carries, so without this an image distributes those DLLs without the notices their licences require.

    It reads the published *.deps.json files, so it covers exactly the packages that ship, and writes to
    third-party-notices in the publish folder:

      NUGET-PACKAGES.txt    each package's licence, copyright line and notice files
      nuget-licences.json   each package's licence identifier, which the release copies into the SBOM

    The build fails for a package whose licence is not in the reviewed lists below, and for any Windows file or lock file
    in the output. Adding to the lists is part of approving a dependency: see engineering/DEPENDENCY_PINNING.md.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$PublishPath,

    # Where the restore put the packages.
    [string]$PackagesPath = (Join-Path ($env:HOME ?? $env:USERPROFILE) '.nuget' 'packages')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Licences JIM may distribute under, and the standard text to give where a package carries none of its own.
$reviewedLicences = @{
    'MIT'                 = 'MIT'
    'Apache-2.0'          = 'Apache-2.0'
    'PostgreSQL'          = 'PostgreSQL'
    'MS-PL OR Apache-2.0' = 'Apache-2.0'
}

# Packages that name a licence file or address instead of a standard identifier, each read and approved.
$reviewedPackages = @{
    'NCrontab'                      = 'Apache-2.0'
    'Oracle.ManagedDataAccess.Core' = 'LicenseRef-Oracle-Free-Distribution-Hosting-and-Use'
}

$noticeFilePattern = '^(licen[cs]e|copying|notice|third[-_ ]?party[-_ ]?notices?)([-_.].*)?$'

$windowsFolders = @(Get-ChildItem -Path (Join-Path $PublishPath 'runtimes') -Directory -Filter 'win*' -ErrorAction SilentlyContinue)
if ($windowsFolders) {
    throw "The published output has Windows files ($($windowsFolders.Name -join ', ')), some of which JIM may not distribute. JimExcludeWindowsRuntimeAssets in Directory.Build.targets should have removed them."
}

if (Test-Path -LiteralPath (Join-Path $PublishPath 'packages.lock.json')) {
    throw 'The published output has a packages.lock.json, which would put packages that are not in the image into its SBOM. Remove it from the Content items of the project.'
}

# Every package that ships at least one file. The rest are build tools, or only bring other packages in.
$shipped = [System.Collections.Generic.SortedSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($depsFile in Get-ChildItem -Path $PublishPath -Filter '*.deps.json') {
    $deps = Get-Content -Raw -LiteralPath $depsFile.FullName | ConvertFrom-Json -AsHashtable
    foreach ($target in $deps['targets'].Values) {
        foreach ($key in $target.Keys) {
            if ($deps['libraries'][$key]['type'] -ne 'package') { continue }
            $files = foreach ($kind in 'runtime', 'native', 'runtimeTargets', 'resources') {
                if ($target[$key].ContainsKey($kind)) { $target[$key][$kind].Keys }
            }
            if ($files | Where-Object { $_ -notlike '*/_._' }) { [void]$shipped.Add($key) }
        }
    }
}
if ($shipped.Count -eq 0) { throw "No NuGet packages found in the *.deps.json files under $PublishPath." }

$problems = [System.Collections.Generic.List[string]]::new()
$record = [System.Collections.Generic.List[object]]::new()
$body = [System.Text.StringBuilder]::new()
# Many packages carry the same file (.NET's own repeat one of 50 KB), so each distinct text is printed once, at the end.
$texts = [System.Collections.Specialized.OrderedDictionary]::new([System.StringComparer]::Ordinal)
$rule = '=' * 100

foreach ($key in $shipped) {
    $name, $version = $key -split '/', 2
    $folder = Join-Path $PackagesPath $name.ToLowerInvariant() $version.ToLowerInvariant()
    $nuspec = Get-ChildItem -Path $folder -Filter '*.nuspec' -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $nuspec) { $problems.Add("$name ${version}: no package found in $folder"); continue }

    $metadata = ([xml](Get-Content -Raw -LiteralPath $nuspec.FullName)).SelectSingleNode("/*[local-name()='package']/*[local-name()='metadata']")
    $value = { param($element) $node = $metadata.SelectSingleNode("*[local-name()='$element']"); if ($node) { $node.InnerText.Trim() } }
    $licenceNode = $metadata.SelectSingleNode("*[local-name()='license']")
    $declared = if ($licenceNode) { $licenceNode.InnerText.Trim() } else { & $value 'licenseUrl' }

    if ($reviewedPackages.ContainsKey($name)) {
        $licence = $reviewedPackages[$name]
        $standardText = $null
    }
    elseif ($licenceNode -and $licenceNode.GetAttribute('type') -eq 'expression' -and $reviewedLicences.ContainsKey($declared)) {
        $licence = $declared
        $standardText = $reviewedLicences[$declared]
    }
    else {
        $problems.Add("$name ${version}: licence '$declared' has not been reviewed")
        continue
    }

    $noticeFiles = @(Get-ChildItem -Path $folder -File | Where-Object Name -Match $noticeFilePattern | Sort-Object Name)
    $hasLicenceText = [bool]($noticeFiles | Where-Object Name -Match '^(licen[cs]e|copying)')
    if (-not $hasLicenceText -and -not $standardText) { $problems.Add("$name ${version}: its licence file is missing"); continue }

    # Few packages state a copyright line, and MIT requires one where there is one; the authors are the next best thing.
    $copyright = & $value 'copyright'
    if (-not $copyright) { $copyright = "Copyright (c) $(& $value 'authors')" }

    [void]$body.AppendLine($rule).AppendLine("$name $version").AppendLine("Licence: $licence").AppendLine($copyright)
    if (-not $hasLicenceText) {
        [void]$body.AppendLine("Licence text: see ""Standard licence text: $standardText"" below.")
    }
    foreach ($file in $noticeFiles) {
        $text = (Get-Content -Raw -LiteralPath $file.FullName).Trim() -replace "`r`n", "`n"
        if (-not $texts.Contains($text)) { $texts.Add($text, "Notice text $($texts.Count + 1)") }
        [void]$body.AppendLine("$($file.Name): see ""$($texts[[object]$text])"" below.")
    }
    [void]$body.AppendLine()
    $record.Add([ordered]@{ name = $name; version = $version; licence = $licence })
}

if ($problems.Count -gt 0) {
    throw "Third-party licences need attention before this image can ship (see engineering/DEPENDENCY_PINNING.md):`n  $($problems -join "`n  ")"
}

foreach ($entry in $texts.GetEnumerator()) {
    [void]$body.AppendLine($rule).AppendLine($entry.Value).AppendLine().AppendLine($entry.Key).AppendLine()
}
foreach ($text in $reviewedLicences.Values | Sort-Object -Unique) {
    [void]$body.AppendLine($rule).AppendLine("Standard licence text: $text").AppendLine()
    [void]$body.AppendLine((Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'licence-texts' "$text.txt")).Trim()).AppendLine()
}

$output = Join-Path $PublishPath 'third-party-notices'
New-Item -ItemType Directory -Path $output -Force | Out-Null
$heading = "NuGet packages in this JIM image, with their licences and notices.`nWritten when the image was built. Other components are described in README.md, beside this file.`n`n"
Set-Content -LiteralPath (Join-Path $output 'NUGET-PACKAGES.txt') -Value ($heading + $body.ToString()) -NoNewline
ConvertTo-Json -InputObject $record.ToArray() | Set-Content -LiteralPath (Join-Path $output 'nuget-licences.json')
Write-Host "Wrote the notices of $($record.Count) NuGet packages to $output."
