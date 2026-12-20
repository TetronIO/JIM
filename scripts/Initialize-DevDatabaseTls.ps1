# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Makes sure the development stack's database has a TLS certificate, made the way the installer makes one.

.DESCRIPTION
    docker-compose.yml makes the bundled database serve TLS only when database-tls/server holds a certificate, and
    docker-compose.override.yml has JIM's services verify it (JIM_DB_SSL_MODE=VerifyFull) against
    database-tls/trust/ca.crt, as setup.sh sets up an installation. This creates that certificate authority and
    certificate by calling setup.sh's own functions, so the development stack, and every integration run, connects
    to its database exactly as a customer's installation does.

    A certificate with more than 30 days to run is kept, as setup.sh keeps one on upgrade. jim-stack, the jim-build
    helpers, the integration runner, the sandbox stack and the FIPS check run this before starting the stack.

    If the folder exists but cannot be written, Docker probably made it, owned by root, because the stack was started
    before the certificate existed; the error says how to remove it.

.PARAMETER Path
    The folder that holds database-tls. Defaults to the repository root, where docker-compose.yml mounts it from.

.EXAMPLE
    ./scripts/Initialize-DevDatabaseTls.ps1
#>
[CmdletBinding()]
param(
    [Parameter()]
    [string]$Path = (Split-Path -Parent $PSScriptRoot)
)

$ErrorActionPreference = 'Stop'

$setupScript = Join-Path (Split-Path -Parent $PSScriptRoot) 'deploy' 'setup.sh'
$folder = Join-Path $Path 'database-tls'

foreach ($tool in 'bash', 'openssl') {
    if (-not (Get-Command $tool -CommandType Application -ErrorAction SilentlyContinue)) {
        throw "$tool is required to create the development database's TLS certificate, but it is not installed."
    }
}

# Every folder the installer's function writes to must be writable, or it fails part-way with chmod and mv errors.
foreach ($directory in @($folder, (Join-Path $folder 'server'), (Join-Path $folder 'trust'))) {
    if (-not (Test-Path -LiteralPath $directory -PathType Container)) { continue }
    $probe = Join-Path $directory ".write-check-$([Guid]::NewGuid().ToString('N'))"
    try {
        [System.IO.File]::Create($probe).Dispose()
        Remove-Item -LiteralPath $probe -Force
    }
    catch {
        throw ("$directory cannot be written. Docker creates a bind-mounted folder, owned by root, when the stack " +
            "starts before the folder exists. Remove it and run this again: sudo rm -rf '$folder'")
    }
}

$replacing = Test-Path -LiteralPath (Join-Path $folder 'trust' 'ca.crt')

# setup.sh, sourced, only defines its functions (its own tests source it the same way).
$bashScript = @'
source "$1" || exit 2
if database_certificate_current "$2"; then
    echo kept
else
    create_database_certificate "$2" && echo created
fi
'@
# .gitattributes checks every .ps1 out with CRLF endings, which this here-string keeps and bash reads as part of each
# command ("syntax error near unexpected token `fi'").
$bashScript = $bashScript -replace "`r", ''
$output = & bash -c $bashScript 'Initialize-DevDatabaseTls' $setupScript $Path
if ($LASTEXITCODE -ne 0) {
    throw "Failed to create the development database's TLS certificate (exit code $LASTEXITCODE)."
}

$certificate = Join-Path $folder 'server' 'server.crt'
$expiry = (& openssl x509 -in $certificate -noout -enddate) -replace '^notAfter=', ''
if (($output | Select-Object -Last 1) -eq 'created') {
    Write-Host "Created the development database's TLS certificate; it expires on $expiry."
    if ($replacing) {
        # JIM's services now trust only the new authority, so a database still serving the old certificate is refused.
        Write-Host 'A database container already running still serves the previous certificate: restart it (docker restart jim.database).'
    }
}
else {
    Write-Verbose "Keeping the development database's TLS certificate; it expires on $expiry."
}
