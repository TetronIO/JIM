# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Builds OpenSSL's FIPS provider from source, for the FIPS-mode check.

.DESCRIPTION
    Ubuntu's OpenSSL package does not include the FIPS provider (Ubuntu ships its validated modules only under a
    subscription), so the FIPS-mode check builds OpenSSL's own from the release source. The source is pinned by
    SHA-256 below and refused if it does not match.

    The build follows OpenSSL's instructions for the FIPS provider (Configure enable-fips), and the module is then
    installed with the same version's own `openssl fipsinstall`, which runs the module's self-tests and writes the
    fipsmodule.cnf that records its integrity check. The output folder holds the two files the check mounts into
    JIM's containers: fips.so and fipsmodule.cnf.

    This is a stock build for testing, not a validated deployment: a validated module is one built and installed
    exactly as its CMVP security policy says, on a platform it lists, and the check needs only a provider that refuses
    what a validated one refuses. See issue #256.

    Linux only. Needs a C compiler, make and Perl, which GitHub's Ubuntu runners and the development container have.

.PARAMETER Version
    The OpenSSL version whose FIPS provider to build. 3.1.2 is the version with an active FIPS 140-3 certificate
    (CMVP #4985) and has no post-quantum algorithms; 3.5.5 is the version JIM's images run, with ML-KEM and ML-DSA,
    from the series in CMVP review.

.PARAMETER OutputPath
    The folder to write fips.so and fipsmodule.cnf to. Created if missing.

.EXAMPLE
    ./test/ci/fips/Build-FipsProvider.ps1 -Version 3.1.2 -OutputPath /tmp/fips-3.1.2
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('3.1.2', '3.5.5')]
    [string]$Version,

    [Parameter(Mandatory)]
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# The SHA-256 of each release tarball, as OpenSSL publishes it beside the tarball. Change a version only together with
# its hash, taken from the release's own .sha256 file.
$sourceHashes = @{
    '3.1.2' = 'a0ce69b8b97ea6a35b96875235aa453b966ba3cba8af2de23657d8b6767d6539'
    '3.5.5' = 'b28c91532a8b65a1f983b4c28b7488174e4a01008e29ce8e69bd789f28bc2a89'
}

if (-not $IsLinux) { throw 'Build-FipsProvider.ps1 builds a Linux module and runs only on Linux.' }

$work = Join-Path ([System.IO.Path]::GetTempPath()) "jim-fips-$Version-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $tarball = Join-Path $work "openssl-$Version.tar.gz"
    $url = "https://github.com/openssl/openssl/releases/download/openssl-$Version/openssl-$Version.tar.gz"
    Write-Host "Downloading $url"
    Invoke-WebRequest -Uri $url -OutFile $tarball -MaximumRetryCount 3 -RetryIntervalSec 10

    $actual = (Get-FileHash -Path $tarball -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $sourceHashes[$Version]) {
        throw "openssl-$Version.tar.gz has SHA-256 $actual, not the pinned $($sourceHashes[$Version]). Refusing to build it."
    }

    tar -xzf $tarball -C $work
    if ($LASTEXITCODE -ne 0) { throw "Could not extract $tarball." }
    $source = Join-Path $work "openssl-$Version"

    Push-Location $source
    try {
        Write-Host "Configuring OpenSSL $Version with the FIPS provider"
        ./Configure enable-fips no-tests | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Configure failed.' }

        $jobs = [Environment]::ProcessorCount
        Write-Host "Building with $jobs jobs"
        make -j $jobs | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'make failed.' }

        New-Item -ItemType Directory -Path $OutputPath -Force | Out-Null
        $module = Join-Path $OutputPath 'fips.so'
        Copy-Item -Path (Join-Path $source 'providers/fips.so') -Destination $module -Force

        # The same version's openssl, run against the libraries it was just built with, installs the module.
        $env:LD_LIBRARY_PATH = $source
        try {
            $output = & ./apps/openssl fipsinstall -module $module -out (Join-Path $OutputPath 'fipsmodule.cnf') 2>&1
            if ($LASTEXITCODE -ne 0) { throw "fipsinstall failed:`n$($output -join "`n")" }
        }
        finally {
            Remove-Item Env:LD_LIBRARY_PATH
        }
    }
    finally {
        Pop-Location
    }

    Write-Host "Built the OpenSSL $Version FIPS provider into $OutputPath"
}
finally {
    Remove-Item -Path $work -Recurse -Force -ErrorAction SilentlyContinue
}
