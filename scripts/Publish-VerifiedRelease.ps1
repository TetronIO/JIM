# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Publishes a draft GitHub release once every file uploaded to it is known to be the file that was built.

.DESCRIPTION
    v1.1.1's air-gapped bundle was published with only its first 11 MB of 599: gh release create reported success for
    an upload that was cut short, and nothing compared the two (#3384).

    GitHub reports the SHA-256 of each file attached to a release. This compares it with the local file's, uploads
    again any file that is missing or differs, and publishes the release only when every one matches. A file that
    still differs after the last attempt leaves the release a draft, which the public cannot see, and exits 1.

    release.yml runs it straight after creating the draft. It uses the GitHub CLI, with GH_TOKEN and GH_REPO from the
    environment.

.PARAMETER Tag
    The draft release's tag, for example v1.1.1.

.PARAMETER File
    The files the release must hold. Wildcards are expanded, and each must match at least one file.

.PARAMETER Attempt
    How many times to compare the files, uploading those that differ between one and the next.

.EXAMPLE
    pwsh -File ./scripts/Publish-VerifiedRelease.ps1 -Tag v1.1.1 -File "./artifacts/*.tar.gz,./setup.sh"
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Tag,

    [Parameter(Mandatory)]
    [string[]]$File,

    [ValidateRange(1, 10)]
    [int]$Attempt = 3
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# -File passes a comma-separated list as one string.
$expected = [ordered]@{}
foreach ($pattern in @($File -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })) {
    $found = @(Get-Item -Path $pattern -Force -ErrorAction SilentlyContinue | Where-Object { -not $_.PSIsContainer })
    if ($found.Count -eq 0) { throw "No file matches $pattern, so the release cannot be checked against it." }
    foreach ($item in $found) {
        $expected[$item.Name] = [pscustomobject]@{
            Path   = $item.FullName
            Digest = 'sha256:' + (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }
}

for ($try = 1; $try -le $Attempt; $try++) {
    $json = gh release view $Tag --json isDraft,assets
    if ($LASTEXITCODE -ne 0) { throw "The release $Tag could not be read." }
    $release = ($json -join "`n") | ConvertFrom-Json
    if (-not $release.isDraft) { throw "The release $Tag is already published; this checks a draft before it is." }

    $uploaded = @{}
    foreach ($asset in @($release.assets)) { $uploaded[$asset.name] = $asset.digest }
    $wrong = @($expected.Keys | Where-Object { $uploaded[$_] -ne $expected[$_].Digest })
    if ($wrong.Count -eq 0) { break }

    foreach ($name in $wrong) {
        $actual = if (-not $uploaded.ContainsKey($name)) { 'missing' } elseif ($uploaded[$name]) { $uploaded[$name] } else { 'without a checksum' }
        Write-Host "::warning title=Release upload differs::$name is $actual on the release and $($expected[$name].Digest) here (check $try of $Attempt)."
    }
    if ($try -eq $Attempt) {
        Write-Host "::error title=Release not published::$($wrong -join ', ') on $Tag did not match the built file after $Attempt checks. The release is still a draft."
        exit 1
    }
    gh release upload $Tag @($wrong | ForEach-Object { $expected[$_].Path }) --clobber
    if ($LASTEXITCODE -ne 0) { Write-Host "::warning::Uploading again failed (exit $LASTEXITCODE)." }
}

Write-Host "All $($expected.Count) files on $Tag match the ones built."
gh release edit $Tag --draft=false
if ($LASTEXITCODE -ne 0) { throw "The release $Tag could not be published (exit $LASTEXITCODE)." }
Write-Host "Published $Tag."
exit 0
