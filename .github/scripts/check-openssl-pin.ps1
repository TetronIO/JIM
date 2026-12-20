# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Detects when OpenSSL has published a newer release in the series JIM's images build
    their FIPS mode OpenSSL from, and (optionally) moves the core library's pin to it.

.DESCRIPTION
    Every production image builds OpenSSL from source into /opt/jim-openssl for FIPS mode
    (#256): the core library and the OpenSSL FIPS Provider, pinned separately in the three
    production Dockerfiles as OPENSSL_CORE_VERSION/OPENSSL_CORE_SHA256 and
    OPENSSL_FIPS_PROVIDER_VERSION/OPENSSL_FIPS_PROVIDER_SHA256. Nothing else watches that
    build: Trivy reads package databases, so it cannot see a library built from source, and
    Dependabot has no ecosystem for a source tarball named by a build argument. Without this
    check an OpenSSL security release would reach JIM's images only if someone noticed it.

    The check:

      1. Reads the core library's pinned version and checksum from each Dockerfile. They
         should agree; if they have drifted, the lowest is taken as current, and -Apply
         moves every one of them.
      2. Lists OpenSSL's release tags (`git ls-remote`, which needs no API token and has no
         rate limit) and takes the highest full release in the pinned version's series:
         openssl-3.5.10 for a 3.5.9 pin, never openssl-3.6.0 or a pre-release.
      3. Takes that release's SHA-256 from its published .sha256 asset. A tag OpenSSL has
         pushed before publishing the release has no asset yet; the pin is kept and the next
         run picks it up.
      4. When the pin is already on the newest release, compares its checksum with the one
         the release publishes. A released source tarball does not change, so a difference
         is reported as a failure for a person to investigate, never proposed as a bump.

    It never moves the FIPS provider. The provider moves only to a version with its own
    FIPS 140-3 certificate (3.5.9 is CMVP #5586), and that move is made by hand, together
    with FipsModeEvaluator.ValidatedProviderVersion and test/ci/fips/Invoke-FipsModeCheck.ps1
    (see engineering/DEPENDENCY_PINNING.md, row 11). The provider may run under the same or
    a later core library, so moving the core alone is always safe; the bump pull request's
    `JIM CI: FIPS mode` run proves it.

    Default mode reports. -Apply also rewrites the pins in place and writes the pull request
    body to openssl-pin-pr-body.md (used by the openssl-pin-check workflow).

    Runnable locally from the repository root:

        pwsh -NoProfile -File .github/scripts/check-openssl-pin.ps1

    Requires git, and outbound HTTPS to github.com.

.PARAMETER Apply
    Rewrite the core library's pins in place. Without it, the script only reports.

.NOTES
    Exit codes:
      0  the core library is on the newest published release in its series
      1  an error occurred (the tags or a checksum could not be read, a pin could not be found)
      2  a newer release is available (and, with -Apply, has been written to the pin files)
      3  the pinned release now publishes a different checksum from the one pinned

    An upstream that cannot be read is an error, never "current": a silent false negative
    would leave the pin unwatched while looking healthy.
#>

[CmdletBinding()]
param(
    [switch]$Apply
)

$ErrorActionPreference = 'Stop'

$repoRoot = (Get-Location).Path
$tagSource = 'https://github.com/openssl/openssl'
$releaseBase = 'https://github.com/openssl/openssl/releases/download'

# --- The pin sites -----------------------------------------------------------
# Each pattern's ENTIRE match is the value, so applying a bump is a straight replace.
$dockerfiles = @('src/JIM.Web/Dockerfile', 'src/JIM.Worker/Dockerfile', 'src/JIM.Scheduler/Dockerfile')
$coreVersionPattern = '(?m)(?<=^ARG OPENSSL_CORE_VERSION=)\S+'
$coreShaPattern = '(?m)(?<=^ARG OPENSSL_CORE_SHA256=)[0-9a-f]{64}'
$providerVersionPattern = '(?m)(?<=^ARG OPENSSL_FIPS_PROVIDER_VERSION=)\S+'
# The third-party notices give the version of what JIM ships; only the core library's half moves.
$noticesFile = 'third-party-notices/README.md'
$noticesPattern = '(?<=Core library )\d+\.\d+\.\d+(?=, FIPS Provider )'

function Write-Outputs {
    param([bool]$HasUpdates, [bool]$ChecksumMismatch)
    if (-not $env:GITHUB_OUTPUT) { return }
    "has_updates=$($HasUpdates.ToString().ToLowerInvariant())" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
    "checksum_mismatch=$($ChecksumMismatch.ToString().ToLowerInvariant())" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
}

function Stop-WithError {
    param([string]$Message)
    Write-Host "ERROR: $Message"
    Write-Host 'Refusing to report a result; the OpenSSL pin is NOT confirmed current.'
    exit 1
}

function Read-Match {
    param([string]$File, [string]$Pattern, [string]$What)
    $path = Join-Path $repoRoot $File
    if (-not (Test-Path $path)) { Stop-WithError "Pin file not found: $File" }
    $m = [regex]::Match((Get-Content -Path $path -Raw), $Pattern)
    if (-not $m.Success) { Stop-WithError "No $What found in $File." }
    return $m.Value
}

# --- Read the pins -----------------------------------------------------------

$pins = foreach ($file in $dockerfiles) {
    [pscustomobject]@{
        File     = $file
        Version  = Read-Match $file $coreVersionPattern 'OPENSSL_CORE_VERSION'
        Sha      = Read-Match $file $coreShaPattern 'OPENSSL_CORE_SHA256'
        Provider = Read-Match $file $providerVersionPattern 'OPENSSL_FIPS_PROVIDER_VERSION'
    }
}

foreach ($pin in $pins) {
    if ($pin.Version -notmatch '^\d+\.\d+\.\d+$') { Stop-WithError "OPENSSL_CORE_VERSION in $($pin.File) is '$($pin.Version)', not a release version." }
}
$distinct = @($pins.Version | Select-Object -Unique)
if ($distinct.Count -gt 1) {
    Write-Host "WARNING: the Dockerfiles pin different core library versions: $($distinct -join ', '). Will move them all together."
}
# Checked up front so a format change is found by the daily report, not first by the run that needs to write it.
$null = Read-Match $noticesFile $noticesPattern "'Core library X, FIPS Provider Y' version"
$current = (@($distinct | Sort-Object { [version]$_ }))[0]
$currentSha = ($pins | Where-Object Version -eq $current | Select-Object -First 1).Sha
$provider = ($pins.Provider | Select-Object -Unique) -join ', '
$series = ([version]$current).ToString(2)

# --- Read upstream -----------------------------------------------------------

$listing = & git ls-remote --tags --refs $tagSource "refs/tags/openssl-$series.*" 2>&1
if ($LASTEXITCODE -ne 0) { Stop-WithError "Could not list OpenSSL's tags: $($listing -join ' ')" }

$seriesPattern = '^openssl-' + [regex]::Escape($series) + '\.\d+$'
$releases = @($listing | ForEach-Object { ($_ -split "`t")[-1] -replace '^refs/tags/', '' } |
    Where-Object { $_ -match $seriesPattern } |
    ForEach-Object { $_ -replace '^openssl-', '' } |
    Sort-Object { [version]$_ })
if ($releases.Count -eq 0) { Stop-WithError "OpenSSL lists no $series.x release tags." }

function Get-PublishedSha {
    # The release's published checksum, or $null when the release (and so its asset) is not out yet.
    param([string]$Version)
    $uri = "$releaseBase/openssl-$Version/openssl-$Version.tar.gz.sha256"
    try {
        $resp = Invoke-WebRequest -Uri $uri -TimeoutSec 30 -SkipHttpErrorCheck -UserAgent 'jim-openssl-pin-check'
    } catch {
        Stop-WithError "Could not fetch $uri : $_"
    }
    if ($resp.StatusCode -eq 404) { return $null }
    if ($resp.StatusCode -ne 200) { Stop-WithError "Fetching $uri returned HTTP $($resp.StatusCode)." }
    $text = if ($resp.Content -is [byte[]]) { [System.Text.Encoding]::ASCII.GetString($resp.Content) } else { [string]$resp.Content }
    $m = [regex]::Match($text, '^\s*([0-9a-fA-F]{64})\b')
    if (-not $m.Success) { Stop-WithError "$uri does not hold a SHA-256." }
    return $m.Groups[1].Value.ToLowerInvariant()
}

# The newest release that has actually been published, tags without one skipped.
$latest = $null
$latestSha = $null
foreach ($candidate in ($releases | Sort-Object { [version]$_ } -Descending)) {
    if (([version]$candidate) -lt ([version]$current)) { break }
    $sha = Get-PublishedSha $candidate
    if ($sha) { $latest = $candidate; $latestSha = $sha; break }
    Write-Host "  NOTE: openssl-$candidate is tagged but its release is not published yet; the next run will look again."
}
if (-not $latest) { Stop-WithError "No published release at or above the pinned $current was found." }

Write-Host ("  OpenSSL core library   {0,-10} -> {1,-10} (FIPS Provider stays at {2})" -f ($distinct -join ', '), $latest, $provider)

# --- Decide ------------------------------------------------------------------

$behind = ([version]$latest) -gt ([version]$current)

if (-not $behind) {
    $drifted = @($pins | Where-Object { $_.Version -ne $current -or $_.Sha -ne $latestSha })
    if ($latestSha -ne $currentSha) {
        Write-Host ''
        Write-Host "FATAL: openssl-$current now publishes SHA-256 $latestSha; the Dockerfiles pin $currentSha."
        Write-Host 'A released source tarball does not change. Find out why before changing the pin; nothing has been proposed.'
        Write-Outputs -HasUpdates $false -ChecksumMismatch $true
        exit 3
    }
    if ($drifted.Count -eq 0) {
        Write-Host ''
        Write-Host "The core library is on openssl-$latest, the newest $series.x release. Nothing to evaluate."
        Write-Outputs -HasUpdates $false -ChecksumMismatch $false
        exit 0
    }
}

# --- Propose -----------------------------------------------------------------

$body = @(
    '| Component | Pinned | Available | Files |'
    '| --- | --- | --- | --- |'
    "| OpenSSL core library | $($distinct -join ', ') | $latest | $($dockerfiles -join ', '), $noticesFile |"
    "| OpenSSL FIPS Provider | $provider | unchanged | |"
    ''
    "Release: https://github.com/openssl/openssl/releases/tag/openssl-$latest (SHA-256 ``$latestSha``, from the release's published ``.sha256``)."
    ''
    "The FIPS Provider stays at $provider. It moves only to a version with its own FIPS 140-3 certificate, by hand; see engineering/DEPENDENCY_PINNING.md, row 11. A provider runs under the same or a later core library, and this pull request's ``JIM CI: FIPS mode`` run proves the images still start in FIPS mode."
) -join "`n"
Set-Content -Path (Join-Path $repoRoot 'openssl-pin-pr-body.md') -Value $body -Encoding utf8

Write-Host ''
Write-Host "openssl-$latest is available to evaluate."

if ($Apply) {
    Write-Host 'Applying the bump ...'
    foreach ($file in $dockerfiles) {
        $path = Join-Path $repoRoot $file
        $text = Get-Content -Path $path -Raw
        $new = [regex]::Replace($text, $coreVersionPattern, $latest)
        $new = [regex]::Replace($new, $coreShaPattern, $latestSha)
        if ($new -ne $text) {
            Set-Content -Path $path -Value $new -NoNewline
            Write-Host "  $file -> $latest"
        }
    }
    $path = Join-Path $repoRoot $noticesFile
    if (Test-Path $path) {
        $text = Get-Content -Path $path -Raw
        if (-not [regex]::IsMatch($text, $noticesPattern)) { Stop-WithError "No 'Core library X, FIPS Provider Y' version found in $noticesFile." }
        $new = [regex]::Replace($text, $noticesPattern, $latest)
        if ($new -ne $text) {
            Set-Content -Path $path -Value $new -NoNewline
            Write-Host "  $noticesFile -> $latest"
        }
    }
}

Write-Outputs -HasUpdates $true -ChecksumMismatch $false
exit 2
