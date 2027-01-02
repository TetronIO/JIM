# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Stands up the PostgreSQL server needed by the RequiresPostgresTls test category.

.DESCRIPTION
    The JIM SQL Connector validates a PostgreSQL server's certificate itself, in a callback its driver makes during the
    TLS handshake, and PostgreSQL begins that handshake only after an SSLRequest. Only a real server exercises either.
    This script generates a certificate authority trusted by nobody and a server certificate it issues for
    'localhost', then starts one PostgreSQL container presenting it.

    One server covers every row: 'localhost' is the name the certificate carries, '127.0.0.1' reaches the same
    server by a name it does not, and the server takes unencrypted connections too. Nothing is written outside the
    working directory and Docker, so this needs no root.

    Certificates are generated on every run and expire after five days, so nothing with a fixed expiry is ever
    committed. It then prints the environment variables that PostgresTlsCertificateValidationTests reads.

    Requires Docker and OpenSSL.

.PARAMETER Stop
    Removes the container and deletes the working directory.

.PARAMETER WorkingDirectory
    Where certificates are generated. Defaults to a jim-pgtls-test directory under the system temporary path.

.EXAMPLE
    pwsh ./test/scripts/Start-PostgresTlsTestServer.ps1

.EXAMPLE
    pwsh ./test/scripts/Start-PostgresTlsTestServer.ps1 -Stop
#>
[CmdletBinding()]
param(
    [switch]$Stop,
    [string]$WorkingDirectory = (Join-Path ([System.IO.Path]::GetTempPath()) 'jim-pgtls-test')
)

$ErrorActionPreference = 'Stop'

# The image customers run, pinned in docker-compose.yml, where Dependabot maintains it.
$image = & (Join-Path $PSScriptRoot '..' '..' 'scripts' 'Get-PostgresImageReference.ps1')
$containerName = 'jim-pgtls'
$hostname = 'localhost'
$mismatchedHostname = '127.0.0.1'
$readyTimeoutSeconds = 60

function Assert-Prerequisites {
    foreach ($tool in @('docker', 'openssl')) {
        if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) {
            throw "$tool is required but was not found on PATH."
        }
    }
}

function Remove-TestServer {
    docker rm -f $containerName 2>$null | Out-Null

    if (Test-Path $WorkingDirectory) {
        Remove-Item $WorkingDirectory -Recurse -Force
    }

    Write-Host 'PostgreSQL TLS test server stopped and cleaned up.'
}

function Invoke-OpenSsl {
    param([string[]]$Arguments)

    $output = & openssl @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "openssl $($Arguments -join ' ') failed: $output"
    }
}

function New-Certificates {
    New-Item -ItemType Directory -Path (Join-Path $WorkingDirectory 'server') -Force | Out-Null
    Push-Location $WorkingDirectory
    try {
        Invoke-OpenSsl @('req', '-x509', '-newkey', 'rsa:2048', '-keyout', 'ca.key', '-out', 'ca.crt', '-days', '5', '-nodes', '-subj', '/CN=JIM PostgreSQL TLS Test CA')

        Set-Content -Path 'server.ext' -Value @(
            "subjectAltName=DNS:$hostname"
            'extendedKeyUsage=serverAuth'
        )
        Invoke-OpenSsl @('req', '-newkey', 'rsa:2048', '-keyout', 'server/server.key', '-out', 'server.csr', '-nodes', '-subj', "/CN=$hostname")
        Invoke-OpenSsl @('x509', '-req', '-in', 'server.csr', '-CA', 'ca.crt', '-CAkey', 'ca.key', '-CAcreateserial', '-out', 'server/server.crt', '-days', '5', '-extfile', 'server.ext')

        # Read by the container's root, which then copies them for the unprivileged postgres user.
        Get-ChildItem -Path (Join-Path $WorkingDirectory 'server') | ForEach-Object { & chmod 644 $_.FullName }
    }
    finally {
        Pop-Location
    }
}

function Get-PublishedHostPort {
    $mapping = docker port $containerName '5432/tcp' 2>$null | Select-Object -First 1
    if (-not $mapping -or $mapping -notmatch ':(\d+)\s*$') {
        throw "Could not determine the published host port for ${containerName}:5432. Is the container running?"
    }

    return [int]$Matches[1]
}

function Wait-ForPostgres {
    $deadline = (Get-Date).AddSeconds($readyTimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        # Over TCP: the image's first-run initialisation answers on its socket alone, before the real start.
        docker exec $containerName pg_isready -h 127.0.0.1 -U postgres 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) {
            return
        }

        Start-Sleep -Seconds 1
    }

    throw "PostgreSQL ($containerName) did not accept connections within $readyTimeoutSeconds seconds. Check 'docker logs $containerName'."
}

Assert-Prerequisites

if ($Stop) {
    Remove-TestServer
    return
}

docker rm -f $containerName 2>$null | Out-Null
New-Certificates
$password = [System.Convert]::ToHexString([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(16)).ToLowerInvariant()

# Disposable and loopback-only, but still a credential: keep it out of the Actions log.
if ($env:GITHUB_ACTIONS) {
    Write-Host "::add-mask::$password"
}

# PostgreSQL refuses a private key others can read or that it does not own, and a bind mount carries the host's
# ownership, so the entrypoint copies the key first. Docker chooses a free host port, bound to loopback only.
$start = 'install -o postgres -g postgres -m 600 /certs/server.key /certs/server.crt /var/lib/postgresql/ && ' +
    'exec docker-entrypoint.sh postgres -c ssl=on -c ssl_cert_file=/var/lib/postgresql/server.crt -c ssl_key_file=/var/lib/postgresql/server.key'
docker run -d --name $containerName -p '127.0.0.1::5432' `
    -e "POSTGRES_PASSWORD=$password" `
    -v "$(Join-Path $WorkingDirectory 'server'):/certs:ro" `
    --entrypoint sh `
    $image -c $start | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "docker run failed for $containerName."
}

Write-Host "Waiting for PostgreSQL ($containerName) to accept connections..."
Wait-ForPostgres
$port = Get-PublishedHostPort
Write-Host "Started $containerName on port $port, presenting a certificate for '$hostname'."
Write-Host ''

$environmentVariables = [ordered]@{
    JIM_TEST_PGTLS_HOST                    = $hostname
    JIM_TEST_PGTLS_PORT                    = "$port"
    JIM_TEST_PGTLS_USERNAME                = 'postgres'
    JIM_TEST_PGTLS_PASSWORD                = $password
    JIM_TEST_PGTLS_CA_PATH                 = (Join-Path $WorkingDirectory 'ca.crt')
    JIM_TEST_PGTLS_SERVER_CERTIFICATE_PATH = (Join-Path $WorkingDirectory 'server/server.crt')
    JIM_TEST_PGTLS_MISMATCH_HOST           = $mismatchedHostname
}

foreach ($variable in $environmentVariables.GetEnumerator()) {
    Write-Host "export $($variable.Key)=$($variable.Value)"
}

# Lets a CI workflow step consume these without a human copying and pasting the printout above.
if ($env:GITHUB_ENV) {
    foreach ($variable in $environmentVariables.GetEnumerator()) {
        Add-Content -Path $env:GITHUB_ENV -Value "$($variable.Key)=$($variable.Value)"
    }
    Write-Host ''
    Write-Host "Also appended to `$env:GITHUB_ENV ($($env:GITHUB_ENV))."
}
