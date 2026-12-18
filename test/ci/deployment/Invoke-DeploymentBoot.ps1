# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Installs JIM from a release bundle with its own installer, on one runtime, and proves the result.

.DESCRIPTION
    One leg of the deployment-boot check. It does what a customer does, and then checks what they would:

      1. Installs JIM with the bundle's setup.sh, offline, with a certificate the installer generates.
      2. Waits until JIM answers ready over HTTPS, trusting only the installer's certificate authority.
      3. Waits until every container's own health check passes (podman healthcheck run on Podman), and checks
         that JIM accepts the infrastructure API key the installer was given, and refuses a key it was not.
      4. Writes a marker to the database and to the File Connector volume, stops JIM and starts it again
         (docker compose down and up; systemctl stop and start of the Quadlet units), and checks that JIM
         came back as new containers, ready over HTTPS, with both markers still there.
      5. Checks the bundled PostgreSQL runs with the memory settings the installer sized for the host, and with
         the TCP keepalives that drop a session whose client has gone.
      6. Backs up and restores the encryption keys with the commands in Backup & Disaster Recovery, as written
         (rootless, with jim-podman as Running on Podman says), checks the archive with the page's own check,
         and checks the commands fetched no image, which an air-gapped host could not, and put the key volume
         back as it was; then starts JIM again on the restored keys.
      7. Rolls the database back as the Upgrading guide does, with the backup and restore commands in Backup &
         Disaster Recovery, as written (rootless, with jim-podman), over the changes a newer release makes, and
         checks the restore succeeded and put back exactly the database the backup took; then starts JIM again
         on the restored database.
      8. Saves the containers' inspect output, for Compare-RuntimeParity.ps1.
      9. Stops JIM, freeing its port for the next leg, unless -KeepRunning.

    Before stopping JIM in step 4, and again before step 8, it checks that no container restarted, and that the
    kernel logged no AppArmor denial under a container's or a runtime's profile and no process killed for a fault
    since the leg began (Select-KernelFault.ps1). A service that crashes is restarted and soon passes its health
    check again, so readiness alone cannot show a crash (#1953).

    It saves the kernel's log for the leg to the output folder, and on failure each container's log too, before
    rethrowing.

.PARAMETER BundlePath
    The extracted release bundle, which holds setup.sh.

.PARAMETER Runtime
    docker or podman.

.PARAMETER Rootless
    Podman only: install JIM rootless, under the jim account the installer creates.

.PARAMETER Authority
    The OIDC authority to install JIM with; see Start-TestIdentityProvider.ps1.

.PARAMETER OutputPath
    Where to write the installer's log, the inspect output and, on failure, the containers' logs.

.PARAMETER KeepRunning
    Leave JIM running at the end, for looking at by hand, or for the deployment lab's own checks from outside the host.

.PARAMETER HostName
    The name JIM's certificate is issued for, and which the checks reach JIM at. Defaults to jim.ci.test.

.PARAMETER OpenFirewall
    Accept the installer's offer to open JIM's port in the host's firewall, as a customer reaching JIM from other
    machines does. Left out, the port stays closed, which the checks here, all made on the host itself, do not need.

.PARAMETER Port
    The port JIM serves HTTPS on. Defaults to 443, the installer's own default. CI passes another, because a
    GitHub-hosted runner can hold 443 itself (its outbound-proxy process, on 127.0.0.2), and the installer
    rightly refuses a port something else on the host listens on. A port below 1024 keeps the rootless Podman
    leg proving that the installer lowers the kernel's unprivileged-port threshold.

.EXAMPLE
    ./test/ci/deployment/Invoke-DeploymentBoot.ps1 -BundlePath ./release-output/jim-release-ci -Runtime podman -Rootless -Authority $authority -OutputPath ./deployment-boot
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$BundlePath,

    [Parameter(Mandatory)]
    [ValidateSet('docker', 'podman')]
    [string]$Runtime,

    [switch]$Rootless,

    [Parameter(Mandatory)]
    [string]$Authority,

    [Parameter(Mandatory)]
    [string]$OutputPath,

    [switch]$KeepRunning,

    [string]$HostName = 'jim.ci.test',

    [switch]$OpenFirewall,

    [ValidateRange(1, 65535)]
    [int]$Port = 443
)

$ErrorActionPreference = 'Stop'

if ($Rootless -and $Runtime -ne 'podman') {
    throw '-Rootless applies to Podman only'
}

$leg = if ($Runtime -eq 'docker') { 'docker' } elseif ($Rootless) { 'podman-rootless' } else { 'podman-rootful' }
$installPath = "/opt/jim-$leg"
$account = 'jim'
$containers = if ($Runtime -eq 'docker') {
    [ordered]@{ web = 'jim.web'; worker = 'jim.worker'; scheduler = 'jim.scheduler'; database = 'jim.database' }
}
else {
    [ordered]@{ web = 'jim-web'; worker = 'jim-worker'; scheduler = 'jim-scheduler'; database = 'jim-database-postgres' }
}
# Where the checks reach JIM: at the certificate's name, with the port only when it is not the HTTPS default.
$jimUrl = if ($Port -eq 443) { "https://$HostName" } else { "https://${HostName}:$Port" }
$composeFiles = @('-f', 'docker-compose.yml', '-f', 'docker-compose.production.yml', '--profile', 'with-db')

$BundlePath = (Resolve-Path $BundlePath).Path
New-Item -ItemType Directory -Path $OutputPath -Force | Out-Null
$OutputPath = (Resolve-Path $OutputPath).Path
$isRoot = (id -u) -eq '0'
# Always an array, possibly empty, so that it prefixes command lines rather than joining their words.
$elevate = @(if (-not $isRoot) { 'sudo' })
# The functions the documentation defines for operating a rootless JIM, read before installing anything, so a page
# that lost them fails the leg at once.
$rootlessHelpers = if ($Rootless) {
    & (Join-Path $PSScriptRoot 'Get-DocumentedCommand.ps1') -Heading 'Rootless commands' `
        -Path (Join-Path $PSScriptRoot '..' '..' '..' 'docs' 'administration' 'podman.md')
}

function Write-Step {
    param([string]$Message)
    Write-Host "[$(Get-Date -Format 'HH:mm:ss')] ${leg}: $Message"
}

# Runs a native command, returning its standard output as text; its standard error, where the runtimes put
# warnings, is kept out of what callers compare, and shown only if the command fails. Throws on a non-zero exit
# unless -AllowFailure, when the exit code is left in $LASTEXITCODE for the caller.
function Invoke-Native {
    param(
        [Parameter(Mandatory)]
        [string[]]$Command,

        [switch]$AllowFailure
    )
    $executable = $Command[0]
    $arguments = @($Command | Select-Object -Skip 1)
    $output = [System.Collections.Generic.List[string]]::new()
    $errors = [System.Collections.Generic.List[string]]::new()
    & $executable @arguments 2>&1 | ForEach-Object {
        if ($_ -is [System.Management.Automation.ErrorRecord]) { $errors.Add("$_") } else { $output.Add("$_") }
    }
    if ($LASTEXITCODE -ne 0 -and -not $AllowFailure) {
        throw "Failed (exit $LASTEXITCODE): $($Command -join ' ')`n$((@($output) + @($errors)) -join "`n")"
    }
    $output -join "`n"
}

# The runtime's command line, run as whoever owns this installation's containers: root, or the jim account.
function Get-RuntimeCommand {
    if (-not $Rootless) {
        return $elevate + $Runtime
    }
    $uid = Invoke-Native @('id', '-u', $account)
    $accountHome = (Invoke-Native @('getent', 'passwd', $account)).Split(':')[5]
    $asAccount = if ($isRoot) { @('runuser', '-u', $account, '--') } else { @('sudo', '-u', $account) }
    # With a clean environment, as setup.sh uses: sudo may keep the caller's XDG_CONFIG_HOME, which would point
    # Podman at a folder the account cannot read.
    $asAccount + @('env', '-i', 'PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin', "HOME=$accountHome",
        "XDG_RUNTIME_DIR=/run/user/$uid", 'podman')
}

function Invoke-Runtime {
    param(
        [Parameter(Mandatory)]
        [string[]]$Arguments,

        [switch]$AllowFailure
    )
    # Rootless Podman fails in a folder its account cannot read, as the workspace may be.
    Push-Location /
    try {
        Invoke-Native -Command (@(Get-RuntimeCommand) + $Arguments) -AllowFailure:$AllowFailure
    }
    finally {
        Pop-Location
    }
}

# Runs a command as the documentation gives it, as an administrator does: as root, in a shell of root's own, so
# with root's environment rather than this one, whose XDG folders would point the jim account's Podman at the
# runner's. -e, so that a step that fails stops it.
function Invoke-Documented {
    param(
        [Parameter(Mandatory)]
        [string]$Command,

        [switch]$AllowFailure
    )
    # By its path: run as root, with no sudo to find it, PowerShell would take the first env on PATH, executable or not.
    Invoke-Native -AllowFailure:$AllowFailure -Command ($elevate + @('/usr/bin/env', '-i',
        'PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin', 'HOME=/root', 'bash', '-ec', $Command))
}

function Invoke-Systemctl {
    param([string[]]$Arguments)
    if (-not $Rootless) {
        Invoke-Native -Command ($elevate + 'systemctl' + $Arguments) | Out-Null
        return
    }
    # As Running JIM on Podman has an administrator do it: with its jim-systemctl, from the page's own text. Until
    # #1955 the page gave systemctl --user -M jim@, which fails on a minimal RHEL-family host. The function runs
    # sudo itself.
    Invoke-Native -Command (@('bash', '-ec', "$rootlessHelpers`njim-systemctl `"`$@`"", 'bash') + $Arguments) | Out-Null
}

function Invoke-Compose {
    param([string[]]$Arguments)
    Push-Location $installPath
    try {
        Invoke-Native -Command ($elevate + @('docker', 'compose') + $composeFiles + $Arguments) | Out-Null
    }
    finally {
        Pop-Location
    }
}

function Wait-Until {
    param(
        [Parameter(Mandatory)]
        [string]$Description,

        [Parameter(Mandatory)]
        [scriptblock]$Condition,

        [int]$TimeoutMinutes = 10
    )
    $started = Get-Date
    $deadline = $started.AddMinutes($TimeoutMinutes)
    while (-not (& $Condition)) {
        if ((Get-Date) -gt $deadline) {
            throw "Timed out after $TimeoutMinutes minutes waiting for: $Description"
        }
        Start-Sleep -Seconds 5
    }
    Write-Step "$Description ($([int]((Get-Date) - $started).TotalSeconds)s)"
}

# The status JIM answers an API call that needs authentication with, made with the given API key.
function Get-ApiKeyStatus {
    param([string]$Key)
    Invoke-Native -AllowFailure -Command @(
        'curl', '-s', '-o', '/dev/null', '-w', '%{http_code}', '--max-time', '10', '--noproxy', $hostName,
        '--cacert', $caPath, '--resolve', "${hostName}:${Port}:127.0.0.1", '-H', "Authorization: Bearer $Key",
        "$jimUrl/api/v1/userinfo")
}

# Ready over HTTPS, at the certificate's name, trusting only the certificate authority the installer created.
function Test-ReadyOverHttps {
    $code = Invoke-Native -AllowFailure -Command @(
        'curl', '-s', '-o', '/dev/null', '-w', '%{http_code}', '--max-time', '10', '--noproxy', $hostName,
        '--cacert', $caPath, '--resolve', "${hostName}:${Port}:127.0.0.1", "$jimUrl/api/v1/health/ready")
    $code -eq '200'
}

function Test-ContainerHealthy {
    param([string]$Name)
    if ($Runtime -eq 'docker') {
        (Invoke-Runtime -AllowFailure @('inspect', '-f', '{{.State.Health.Status}}', $Name)) -eq 'healthy'
    }
    else {
        Invoke-Runtime -AllowFailure @('healthcheck', 'run', $Name) | Out-Null
        $LASTEXITCODE -eq 0
    }
}

function Wait-AllHealthy {
    foreach ($name in $containers.Values) {
        # Called afresh by Wait-Until, the condition sees this function's $name, and the script's functions.
        Wait-Until -TimeoutMinutes 5 -Description "$name healthy" -Condition { Test-ContainerHealthy $name }
    }
}

# What the kernel and the audit system logged since the leg began: AppArmor's denials go to one or the other,
# depending on whether auditd runs.
function Get-KernelLog {
    $log = Invoke-Native ($elevate + @('journalctl', '--no-pager', '--quiet', '--output', 'short-iso',
        '--since', "@$legStarted", '_TRANSPORT=kernel', '+', '_TRANSPORT=audit'))
    @($log -split "`n" | Where-Object { $_ })
}

# No container restarted, and the kernel logged nothing against them, since the leg began. A service that crashes is
# restarted by its runtime and soon passes its health check again, so readiness alone hid JIM's .NET services aborting
# on every start under rootful Podman on Ubuntu 24.04, until #1953.
function Assert-NoCrash {
    param([Parameter(Mandatory)][string]$Stage)
    $restarts = @(foreach ($name in $containers.Values) {
        $count = [int](Invoke-Runtime @('inspect', '-f', '{{.RestartCount}}', $name))
        if ($count -gt 0) { "$name restarted $count times" }
    })
    $faults = @(Get-KernelLog | & (Join-Path $PSScriptRoot 'Select-KernelFault.ps1'))
    if ($restarts.Count -gt 0 -or $faults.Count -gt 0) {
        $found = $restarts + @($faults | Select-Object -First 10)
        if ($faults.Count -gt 10) {
            $found += "... and $($faults.Count - 10) more in $leg-kernel.log"
        }
        throw "JIM's containers crashed, or the kernel denied them, by the end of $Stage`:`n$($found -join "`n")"
    }
    Write-Step "no container restarted by the end of $Stage, and the kernel logged no AppArmor denial or fault against them"
}

function Save-KernelLog {
    Get-KernelLog | Set-Content (Join-Path $OutputPath "$leg-kernel.log")
}

# The key exchange group a TLS handshake made from inside a container settles on, read with the openssl that
# container's image carries; empty when the handshake does not complete. The arguments go to openssl s_client through
# the container's shell, so they may name the container's own environment variables. OpenSSL 3.5 names a hybrid group
# on its "Negotiated TLS1.3 group" line, and a classical one on its "Peer Temp Key" line (X25519, or prime256v1 after
# "ECDH, "); a handshake that fails prints the first with <NULL>, and no cipher.
function Get-NegotiatedGroup {
    param(
        [Parameter(Mandatory)]
        [string]$Container,

        [Parameter(Mandatory)]
        [string]$Arguments
    )
    $output = Invoke-Runtime -AllowFailure @('exec', $Container, 'sh', '-c', "openssl s_client $Arguments < /dev/null 2>&1")
    if ($output -notmatch 'Cipher is TLS_') { return '' }
    if ($output -match 'Negotiated TLS1\.3 group: (\w+)') { return $Matches[1] }
    if ($output -match 'Peer Temp Key: (?:ECDH, )?(\w+)') { return $Matches[1] }
    ''
}

function Invoke-Sql {
    param([string]$Sql)
    Invoke-Runtime @('exec', $containers.database, 'psql', '-U', 'jim', '-d', 'jim', '-v', 'ON_ERROR_STOP=1', '-Atc', $Sql)
}

# Best effort: a failure here must not hide the failure being diagnosed.
function Save-Diagnostics {
    try {
        Invoke-Runtime -AllowFailure @('ps', '-a') | Set-Content (Join-Path $OutputPath "$leg-ps.txt")
        foreach ($service in $containers.Keys) {
            Invoke-Runtime -AllowFailure @('logs', '--tail', '300', $containers[$service]) |
                Set-Content (Join-Path $OutputPath "$leg-$service.log")
        }
        # The account's systemd manager: why a unit was not generated, or would not start.
        if ($Rootless -and (Invoke-Native -AllowFailure @('id', '-u', $account))) {
            $uid = Invoke-Native @('id', '-u', $account)
            Invoke-Native -AllowFailure ($elevate + @('journalctl', "_UID=$uid", '--no-pager', '-n', '200')) |
                Set-Content (Join-Path $OutputPath "$leg-journal.log")
        }
        Save-KernelLog
        # Every listening TCP port and the process holding it: the installer refuses a port something else holds, and
        # says only that it is held. Elevated, since ss names another account's process only for root.
        $listening = Invoke-Native -AllowFailure ($elevate + @('ss', '-ltnpH'))
        $listening | Set-Content (Join-Path $OutputPath "$leg-listening.txt")
        Write-Host "    Listening TCP ports:"
        $listening -split "`n" | ForEach-Object { Write-Host "      $_" }
    }
    catch {
        Write-Warning "Could not save the containers' logs: $_"
    }
}

$caPath = Join-Path $OutputPath "$leg-ca.crt"
# An infrastructure API key for the installer to give JIM, which until #1950 it did only on Podman.
$infrastructureKey = 'jim_ak_' + [System.Security.Cryptography.RandomNumberGenerator]::GetHexString(64, $true)
# Whole seconds, as journalctl --since takes them; a second early rather than late.
$legStarted = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds() - 1
try {
    # 1. Install, as a customer does, answering every question in advance.
    Write-Step "installing from $BundlePath"
    $installerArguments = @('--runtime', $Runtime)
    if ($Rootless) {
        $installerArguments += '--rootless'
    }
    $settings = @(
        "JIM_INSTALL_DIR=$installPath"
        'JIM_SETUP_DB_MODE=bundled'
        'JIM_SETUP_AUTO_START=true'
        "JIM_SSO_AUTHORITY=$Authority"
        'JIM_SSO_CLIENT_ID=jim-web'
        'JIM_SSO_SECRET=jim-dev-secret'
        'JIM_SSO_API_SCOPE=jim-api'
        'JIM_SSO_CLAIM_TYPE=sub'
        'JIM_SSO_MV_ATTRIBUTE=Subject Identifier'
        'JIM_SSO_INITIAL_ADMIN=00000000-0000-0000-0000-000000000001'
        "JIM_WEB_PORT=$Port"
        'JIM_SETUP_TLS_MODE=generate'
        "JIM_INFRASTRUCTURE_API_KEY=$infrastructureKey"
        "JIM_SETUP_TLS_NAMES=$hostName"
        'JIM_TRUSTED_PROXIES='
        'JIM_SETUP_HTTPS_PROXY='
        "JIM_SETUP_OPEN_FIREWALL=$(if ($OpenFirewall) { 'true' } else { 'false' })"
        # On Ubuntu 24.04, GitHub's runners among them, the installer must add the network and signal rules that
        # rootful Podman's AppArmor profiles need.
        'JIM_SETUP_FIX_APPARMOR=true'
    )
    $installLog = Join-Path $OutputPath "$leg-install.log"
    $started = Get-Date
    # Through bash, for its redirections: the installer reads no answers from standard input, and its whole
    # output goes to the log.
    $installer = $elevate + @('env') + $settings + @("$BundlePath/setup.sh") + $installerArguments
    & bash -c '"$@" < /dev/null > "$0" 2>&1' $installLog @installer
    $installExit = $LASTEXITCODE
    Get-Content $installLog | Select-Object -Last 25 | ForEach-Object { Write-Host "    $_" }
    if ($installExit -ne 0) {
        throw "The installer failed (exit $installExit); see $installLog"
    }
    Write-Step "installed and ready ($([int]((Get-Date) - $started).TotalSeconds)s)"

    Invoke-Native ($elevate + @('cat', "$installPath/tls/ca.crt")) | Set-Content $caPath

    # 2 and 3. Ready over HTTPS, every container's own health check passing, and the installer's API key working.
    Wait-Until -Description 'ready over HTTPS' -Condition { Test-ReadyOverHttps }
    Wait-AllHealthy
    Wait-Until -TimeoutMinutes 2 -Description 'JIM accepts the API key the installer was given' -Condition {
        (Get-ApiKeyStatus $infrastructureKey) -eq '200'
    }
    $unknownKeyStatus = Get-ApiKeyStatus ('jim_ak_' + [System.Security.Cryptography.RandomNumberGenerator]::GetHexString(64, $true))
    if ($unknownKeyStatus -ne '401') {
        throw "JIM answered an API key it was never given with $unknownKeyStatus, not 401"
    }

    # 4. Data survives JIM being stopped and started, as new containers.
    $marker = [Guid]::NewGuid().ToString('N')
    Invoke-Sql "CREATE TABLE ci_boot_marker (token text); INSERT INTO ci_boot_marker VALUES ('$marker');" | Out-Null
    Invoke-Runtime @('exec', $containers.worker, 'sh', '-c', "echo $marker > /connector-files/ci-boot-marker") | Out-Null
    $webIdBefore = Invoke-Runtime @('inspect', '-f', '{{.Id}}', $containers.web)
    # The first start, which prepares the database, is where the services work hardest; the restart below replaces
    # the containers, and their restart counts with them.
    Assert-NoCrash -Stage 'the first start'

    Write-Step 'stopping and starting JIM'
    if ($Runtime -eq 'docker') {
        Invoke-Compose @('down')
        Invoke-Compose @('up', '-d', '--pull', 'never')
    }
    else {
        Invoke-Systemctl @('stop', 'jim.service', 'jim-database.service')
        Invoke-Systemctl @('start', 'jim-database.service', 'jim.service')
    }
    Wait-Until -Description 'ready over HTTPS after the restart' -Condition { Test-ReadyOverHttps }
    Wait-AllHealthy

    if ((Invoke-Runtime @('inspect', '-f', '{{.Id}}', $containers.web)) -eq $webIdBefore) {
        throw 'JIM came back in the same containers: the restart did not recreate them'
    }
    if ((Invoke-Sql 'SELECT token FROM ci_boot_marker;') -ne $marker) {
        throw 'The database marker did not survive the restart'
    }
    if ((Invoke-Runtime @('exec', $containers.worker, 'cat', '/connector-files/ci-boot-marker')) -ne $marker) {
        throw 'The File Connector volume marker did not survive the restart'
    }
    Write-Step 'the database and the File Connector volume kept their data'

    # 5. The bundled PostgreSQL runs with the memory the installer sized for this host (#1943): the settings go from
    # .env through the compose file's command on Docker, and from jim-config.yaml through the pod's on Podman.
    $settingsFile = if ($Runtime -eq 'docker') { "$installPath/.env" } else { "$installPath/jim-config.yaml" }
    $settingsText = Invoke-Native ($elevate + @('cat', $settingsFile))
    $sized = foreach ($setting in 'shared_buffers', 'effective_cache_size', 'maintenance_work_mem', 'work_mem') {
        $key = "JIM_DB_$($setting.ToUpperInvariant())"
        if ($settingsText -notmatch "(?m)^\s*$key\s*[=:]\s*`"?(\d+)MB`"?\s*$") {
            throw "The installer did not size the database's ${setting}: $key is not set in $settingsFile"
        }
        $chosen = [long]$Matches[1]
        $actual = [long](Invoke-Sql "SELECT pg_size_bytes(current_setting('$setting'));")
        if ($actual -ne $chosen * 1MB) {
            throw "PostgreSQL runs with $setting = $actual bytes, not the ${chosen}MB the installer chose"
        }
        "$setting ${chosen}MB"
    }
    if ($Runtime -eq 'docker') {
        if ($settingsText -notmatch '(?m)^JIM_DB_SHM_SIZE=(\d+)mb\s*$') {
            throw "The installer did not size the database's /dev/shm: JIM_DB_SHM_SIZE is not set in $settingsFile"
        }
        $chosen = [long]$Matches[1]
        $actual = [long](Invoke-Runtime @('inspect', '-f', '{{.HostConfig.ShmSize}}', $containers.database))
        if ($actual -ne $chosen * 1MB) {
            throw "The database container's /dev/shm is $actual bytes, not the ${chosen}mb the installer chose"
        }
        $sized += "shm_size ${chosen}mb"
    }
    Write-Step "PostgreSQL runs with the memory the installer sized: $($sized -join ', ')"

    # And with the TCP keepalives that drop a session whose client has gone within two minutes: on Podman every stop of
    # JIM leaves its sessions so, since the pod's network goes before JIM's services close their connections (#1980).
    # Read over TCP, since on a local socket, which has none, PostgreSQL reports each of them as 0.
    $keepalives = Invoke-Runtime @('exec', $containers.database, 'sh', '-c',
        'PGPASSWORD="$POSTGRES_PASSWORD" exec psql -h 127.0.0.1 -U jim -d jim -v ON_ERROR_STOP=1 -Atc "$1"', 'sh',
        "SELECT string_agg(name || '=' || setting, ' ' ORDER BY name) FROM pg_settings WHERE name LIKE 'tcp_keepalives%';")
    if ($keepalives -ne 'tcp_keepalives_count=6 tcp_keepalives_idle=60 tcp_keepalives_interval=10') {
        throw "PostgreSQL does not run with the TCP keepalives that drop a session whose client has gone: $keepalives"
    }
    Write-Step "PostgreSQL drops a session whose client has gone within two minutes: $keepalives"

    # And with JIT compilation off: JIM's queries finish in milliseconds, where compiling them costs more than it
    # saves (#2834). The compose files are checked on every pull request; this covers the Podman pod as well.
    $jit = Invoke-Sql 'SHOW jit;'
    if ($jit -ne 'off') {
        throw "PostgreSQL runs with jit = $jit, not off"
    }
    Write-Step 'PostgreSQL runs with JIT compilation off'

    # And over TLS only (#3240): the installer gave the database a certificate and JIM the certificate authority to
    # verify it with, so every session JIM's services hold is encrypted, and a connection without TLS is refused. JIM
    # running at all shows its verification passed: a certificate it cannot verify fails every connection it makes.
    if ($settingsText -notmatch 'JIM_DB_SSL_MODE[=:] *"?VerifyFull') {
        throw "The installer did not set JIM_DB_SSL_MODE to VerifyFull in $settingsFile"
    }
    $sessions = Invoke-Sql "SELECT count(*) FILTER (WHERE s.ssl) || ' ' || count(*) FILTER (WHERE NOT s.ssl) FROM pg_stat_activity a JOIN pg_stat_ssl s USING (pid) WHERE a.backend_type = 'client backend' AND a.client_addr IS NOT NULL;"
    $encrypted, $unencrypted = $sessions.Split(' ')
    if ([int]$encrypted -eq 0 -or [int]$unencrypted -ne 0) {
        throw "JIM's sessions with PostgreSQL are not all encrypted: $encrypted encrypted, $unencrypted not"
    }
    $plaintext = Invoke-Runtime @('exec', $containers.database, 'sh', '-c',
        'PGPASSWORD="$POSTGRES_PASSWORD" psql "host=127.0.0.1 user=jim dbname=jim sslmode=disable" -Atc "SELECT 1" 2>&1; echo "exit=$?"')
    if ($plaintext -notmatch 'no encryption' -or $plaintext -match 'exit=0') {
        throw "PostgreSQL accepted, or did not refuse as expected, a connection without TLS: $plaintext"
    }
    Write-Step "PostgreSQL serves TLS only: JIM's $encrypted sessions are all encrypted, and a connection without TLS is refused"

    # And with hybrid post-quantum key exchange (#3239): JIM's images carry OpenSSL 3.5, which offers the ML-KEM hybrid
    # group X25519MLKEM768 first on every TLS connection JIM accepts or makes, and the bundled PostgreSQL is told to
    # prefer it. Nothing else here would notice it go: an image back on an older Ubuntu, a TLS setting in JIM that
    # narrows the groups, or the database's ssl_groups dropped, and every connection quietly falls back to X25519. Each
    # handshake is made from inside a JIM container with the openssl its image carries, offering what that image offers
    # by default, so it settles on what JIM's own connections settle on.
    $hybrid = 'X25519MLKEM768'
    $inbound = Get-NegotiatedGroup -Container $containers.web -Arguments '-connect 127.0.0.1:8443'
    if ($inbound -ne $hybrid) {
        throw "JIM's HTTPS listener did not negotiate $hybrid with a client offering it: '$inbound'"
    }
    # A client without post-quantum key exchange, as most are today, is still served.
    $classical = Get-NegotiatedGroup -Container $containers.web -Arguments '-connect 127.0.0.1:8443 -groups X25519:P-256'
    if ($classical -notin 'X25519', 'prime256v1') {
        throw "JIM's HTTPS listener did not serve a client offering only classical key exchange: '$classical'"
    }
    foreach ($service in 'web', 'worker', 'scheduler') {
        $toDatabase = Get-NegotiatedGroup -Container $containers[$service] `
            -Arguments '-starttls postgres -connect "$JIM_DB_HOSTNAME:5432"'
        if ($toDatabase -ne $hybrid) {
            throw "JIM's $service image and PostgreSQL did not negotiate ${hybrid}: '$toDatabase'"
        }
    }
    Write-Step "JIM's HTTPS listener, and each service's connection to PostgreSQL, negotiate $hybrid; a classical client gets $classical"

    # 6. The key backup and restore that Backup & Disaster Recovery gives work as written, with JIM stopped as the page
    # and the upgrade guide have it, and fetch no image. Until #1949 the Docker ones ran an image JIM does not ship,
    # which an air-gapped host cannot fetch; until #1954 the Podman backup wrote an empty archive rootless, and said
    # nothing. A marker in the key volume makes the round trip visible, and a file added after the backup must not
    # survive the restore.
    $docs = Join-Path $PSScriptRoot '..' '..' '..' 'docs' 'administration'
    $getCommand = Join-Path $PSScriptRoot 'Get-DocumentedCommand.ps1'
    $page = Join-Path $docs 'backup-recovery.md'
    $tab = if ($Runtime -eq 'docker') { 'Docker' } else { 'Podman' }
    $backup = & $getCommand -Path $page -Heading '2. Back up the encryption keys' -Tab $tab
    $check = & $getCommand -Path $page -Heading '2. Back up the encryption keys'
    $restore = & $getCommand -Path $page -Heading 'Restoring' -Tab $tab
    if ($Runtime -eq 'podman') {
        # The page's installation folder is /opt/jim; this leg's is its own.
        $backup = $backup.Replace('/opt/jim/', "$installPath/")
        $restore = $restore.Replace('/opt/jim/', "$installPath/")
    }
    if ($Rootless) {
        # As Running on Podman says: jim-podman wherever the page runs sudo podman, defined as that page defines it.
        $rootlessCommands = & $getCommand -Path (Join-Path $docs 'podman.md') -Heading 'Rootless commands'
        $jimPodman = @($rootlessCommands -split "`n" | Where-Object { $_ -match '^jim-podman\(\)' })
        if ($jimPodman.Count -ne 1) {
            throw "Running on Podman's Rootless commands no longer define jim-podman on a line of its own:`n$rootlessCommands"
        }
        $backup = $jimPodman[0] + "`n" + ($backup -replace '\bsudo podman\b', 'jim-podman')
        $restore = $jimPodman[0] + "`n" + ($restore -replace '\bsudo podman\b', 'jim-podman')
    }
    $keys = Invoke-Runtime @('volume', 'inspect', '-f', '{{.Mountpoint}}', 'jim-keys-volume')
    $keyVolumeState = {
        Invoke-Native ($elevate + @('sh', '-c',
            'cd "$1" && find . -printf "%U:%G %m %p\n" | sort && find . -type f -exec sha256sum {} + | sort', 'sh', $keys))
    }
    $images = { Invoke-Runtime @('image', 'ls', '--no-trunc', '--format', '{{.Repository}}:{{.Tag}} {{.ID}}') }

    Invoke-Runtime @('exec', $containers.web, 'sh', '-c', "echo $marker > /data/keys/ci-boot-marker") | Out-Null
    if ($Runtime -eq 'docker') {
        Invoke-Compose @('stop', $containers.web, $containers.worker, $containers.scheduler)
    }
    else {
        Invoke-Systemctl @('stop', 'jim.service')
    }
    $keysBefore = & $keyVolumeState
    if ($keysBefore -notmatch '\./key-') {
        throw "JIM has written no encryption key for the documented backup to take:`n$keysBefore"
    }
    $imagesBefore = (& $images) -split "`n"
    # In a folder of its own, outside the uploaded output: the archive holds the keys.
    $backupFolder = Invoke-Native @('mktemp', '-d')
    Push-Location $backupFolder
    try {
        Invoke-Documented $backup | Out-Null
        $listed = Invoke-Documented -AllowFailure $check
        if ($LASTEXITCODE -ne 0) {
            throw "The documented key backup wrote an archive without the keys in it, which the page's own check found:`n$backup"
        }
        Invoke-Native ($elevate + @('sh', '-c', 'echo changed > "$1/ci-boot-marker" && echo stray > "$1/ci-stray"', 'sh', $keys)) |
            Out-Null
        Invoke-Documented $restore | Out-Null
    }
    finally {
        Pop-Location
        Invoke-Native -AllowFailure ($elevate + @('rm', '-rf', $backupFolder)) | Out-Null
    }

    $fetched = @((& $images) -split "`n" | Where-Object { $_ -notin $imagesBefore })
    if ($fetched) {
        throw "The documented key backup or restore fetched an image, which an air-gapped host cannot: $($fetched -join ', ')"
    }
    $keysAfter = & $keyVolumeState
    if ($keysAfter -cne $keysBefore) {
        throw "The documented key restore did not put the key volume back as the backup took it.`nBefore:`n$keysBefore`nAfter:`n$keysAfter"
    }
    if ($Runtime -eq 'docker') {
        Invoke-Compose @('start', $containers.web, $containers.worker, $containers.scheduler)
    }
    else {
        Invoke-Systemctl @('start', 'jim.service')
    }
    Wait-Until -Description 'ready over HTTPS on the restored keys' -Condition { Test-ReadyOverHttps }
    Wait-AllHealthy
    Write-Step "the documented key backup ($(@($listed -split "`n").Count) key files) and restore put the key volume back, fetching no image"

    # 7. Rolling back: the database backup and restore that Backup & Disaster Recovery gives, run as written with JIM
    # stopped, put back exactly the database the backup took, after a newer release has changed it. Until #1951 the
    # restore went over the existing database (pg_restore --clean), which could not take away a table the newer
    # release had added referring to one of JIM's, as RetiredGeneratedValues does MetaverseAttributes: the tables it
    # refers to never loaded, pg_restore failed, and the database was left a mixture of the two releases, which the
    # older JIM started on without complaint.
    $databaseBackup = & $getCommand -Path $page -Heading '1. Back up the database' -Tab $tab
    $databaseRestore = & $getCommand -Path $page -Heading 'Restoring' -Step 'Restore the database' -Tab $tab
    if ($Rootless) {
        $databaseBackup = $jimPodman[0] + "`n" + ($databaseBackup -replace '\bsudo podman\b', 'jim-podman')
        $databaseRestore = $jimPodman[0] + "`n" + ($databaseRestore -replace '\bsudo podman\b', 'jim-podman')
    }
    # Everything the database holds, as text that is the same for the same database: a fixed key for psql's
    # \restrict line, which is otherwise random, and no planner statistics, which autovacuum can change.
    $databaseState = {
        Invoke-Runtime @('exec', $containers.database, 'pg_dump', '-U', 'jim', '-d', 'jim', '--no-statistics', '--restrict-key=ci')
    }

    if ($Runtime -eq 'docker') {
        Invoke-Compose @('stop', $containers.web, $containers.worker, $containers.scheduler)
    }
    else {
        Invoke-Systemctl @('stop', 'jim.service')
    }
    # In a folder of its own, outside the uploaded output: the dump holds the encrypted secrets.
    $backupFolder = Invoke-Native @('mktemp', '-d')
    Push-Location $backupFolder
    try {
        Invoke-Documented $databaseBackup | Out-Null
        $databaseBefore = & $databaseState
        # What a newer release does to the database: a table of its own, referring to one of JIM's, and changes
        # to what the backup holds.
        Invoke-Sql (@(
                'CREATE TABLE ci_newer_release ("Id" integer PRIMARY KEY,'
                '  "MetaverseAttributeId" integer NOT NULL REFERENCES "MetaverseAttributes" ("Id"));'
                'INSERT INTO ci_newer_release SELECT 1, min("Id") FROM "MetaverseAttributes";'
                "UPDATE ci_boot_marker SET token = 'written after the backup';"
            ) -join "`n") | Out-Null
        Invoke-Documented $databaseRestore | Out-Null
    }
    finally {
        Pop-Location
        Invoke-Native -AllowFailure ($elevate + @('rm', '-rf', $backupFolder)) | Out-Null
    }

    $databaseAfter = & $databaseState
    if ($databaseAfter -cne $databaseBefore) {
        $differences = Compare-Object ($databaseBefore -split "`n") ($databaseAfter -split "`n") |
            Select-Object -First 20 | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }
        throw "The documented database restore did not put back the database the backup took. First differences (<= backed up, => restored):`n$($differences -join "`n")"
    }
    if ($Runtime -eq 'docker') {
        Invoke-Compose @('start', $containers.web, $containers.worker, $containers.scheduler)
    }
    else {
        Invoke-Systemctl @('start', 'jim.service')
    }
    Wait-Until -Description 'ready over HTTPS on the restored database' -Condition { Test-ReadyOverHttps }
    Wait-AllHealthy
    if ((Invoke-Sql 'SELECT token FROM ci_boot_marker;') -ne $marker) {
        throw 'JIM does not run on the restored database: the marker the backup holds is not there'
    }
    Write-Step 'the documented database restore put back the database the backup took, over a newer release''s changes'

    Assert-NoCrash -Stage 'the leg'
    Save-KernelLog

    # 8. What each container runs, for the parity comparison.
    Invoke-Runtime (@('inspect') + @($containers.Values)) | Set-Content (Join-Path $OutputPath "$leg.inspect.json")
    Write-Step "saved $leg.inspect.json"

    if ($env:GITHUB_STEP_SUMMARY) {
        "- ✅ **$leg**: installed from the bundle, ready over HTTPS, $($containers.Count) of $($containers.Count) containers healthy, none restarted and none denied by the kernel, the installer's API key accepted, data kept through a stop and start, PostgreSQL sized to the host, the documented key backup and restore worked offline, the documented database restore rolled back a newer release's changes" |
            Add-Content $env:GITHUB_STEP_SUMMARY
    }
}
catch {
    Write-Step "FAILED: $_"
    Save-Diagnostics
    if ($env:GITHUB_STEP_SUMMARY) {
        "- ❌ **$leg**: $($_.Exception.Message.Split("`n")[0])" | Add-Content $env:GITHUB_STEP_SUMMARY
    }
    throw
}
finally {
    # 9. Free the port for the next leg.
    if (-not $KeepRunning -and (Test-Path $caPath)) {
        Write-Step 'stopping JIM'
        try {
            if ($Runtime -eq 'docker') {
                Invoke-Compose @('down')
            }
            else {
                Invoke-Systemctl @('stop', 'jim.service', 'jim-database.service')
            }
        }
        catch {
            Write-Warning "Could not stop JIM: $_"
        }
    }
}
