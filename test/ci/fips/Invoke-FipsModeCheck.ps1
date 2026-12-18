# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Starts JIM with OpenSSL in FIPS mode and checks that it works.

.DESCRIPTION
    The FIPS-mode check (issue #256, Phase 1). JIM performs no cryptography of its own: .NET hands every operation to
    OpenSSL. With OpenSSL in FIPS mode, anything the FIPS module does not offer is refused, so a change that makes JIM
    ask for an unapproved algorithm, a short key or a non-FIPS provider fails here, at the pull request that makes it,
    rather than at an organisation that runs JIM against a validated module.

    It starts the development stack (docker-compose.yml, docker-compose.override.yml) with docker-compose.fips.yml over
    it, from empty volumes of its own, and checks:

      1. Each JIM container (web, worker, scheduler) is in FIPS mode: the FIPS provider active, nothing beside it but
         the base provider, and MD5 refused. A check that ran outside FIPS mode would pass without proving anything.
      2. JIM starts: migrations, seeding and a new encryption key, and answers ready.
      3. API keys: JIM accepts the infrastructure API key it hashed at start-up (SHA-256), and refuses another.
      4. Stored secrets: the first configuration change makes JIM generate the configuration change hash key and store
         it encrypted (AES-256-GCM); the second reads it back. The stored value must be encrypted, and the same after
         the second change, since JIM replaces a key it cannot decrypt.
      5. Sign-in: a person signs in through the identity provider (the development realm's admin), so JIM exchanges
         the code, validates the identity provider's RS256 token and protects the session cookie, then reads the cookie
         back on the next request. Driven over HTTP, without a browser.
      6. No JIM container logged an error, or restarted.

    Each container's log is saved to -OutputPath, and a summary written to the job summary in GitHub Actions. The stack
    and its volumes are removed at the end unless -KeepRunning.

    Needs the jim-web, jim-worker and jim-scheduler images already built (the check runs them as they are, with
    --no-build), a .env in the repository root, and nothing else running under the container names the development
    stack uses.

.PARAMETER ModuleDirectory
    The folder Build-FipsProvider.ps1 wrote fips.so and fipsmodule.cnf to.

.PARAMETER OutputPath
    Where to save each container's log. Created if missing.

.PARAMETER KeepRunning
    Leave the stack running after the check, for investigation. Remove it afterwards with docker compose down -v, using
    the same project name and files.

.EXAMPLE
    ./test/ci/fips/Build-FipsProvider.ps1 -Version 3.1.2 -OutputPath /tmp/fips-3.1.2
    ./test/ci/fips/Invoke-FipsModeCheck.ps1 -ModuleDirectory /tmp/fips-3.1.2 -OutputPath /tmp/fips-check
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$ModuleDirectory,

    [Parameter(Mandatory)]
    [string]$OutputPath,

    [switch]$KeepRunning
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. (Join-Path $PSScriptRoot 'FipsCheckHelpers.ps1')

$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
$projectName = 'jim-fips-check'
$jimUrl = 'http://localhost:5200'
$jimContainers = @('jim.web', 'jim.worker', 'jim.scheduler')
$results = [System.Collections.Generic.List[object]]::new()

function Write-Step {
    param([string]$Message)
    Write-Host "[$(Get-Date -Format 'HH:mm:ss')] $Message"
}

function Add-Result {
    param([string]$Check, [string]$Detail)
    $results.Add([pscustomobject]@{ Check = $Check; Detail = $Detail })
    Write-Step "PASS  $Check - $Detail"
}

# Runs docker with the given arguments, returning standard output and error together. Throws on a non-zero exit
# unless -AllowFailure, when the exit code is left in $LASTEXITCODE.
function Invoke-Docker {
    param(
        [Parameter(Mandatory)]
        [string[]]$Arguments,

        [switch]$AllowFailure
    )
    $output = & docker @Arguments 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE -ne 0 -and -not $AllowFailure) {
        throw "docker $($Arguments -join ' ') failed (exit $LASTEXITCODE):`n$($output -join "`n")"
    }
    $output -join "`n"
}

function Invoke-Compose {
    param([string[]]$Arguments)
    $files = @('docker-compose.yml', 'docker-compose.override.yml', 'test/ci/fips/docker-compose.fips.yml')
    $composeArguments = @('compose', '--project-directory', $repositoryRoot, '-p', $projectName, '--profile', 'with-db')
    foreach ($file in $files) { $composeArguments += @('-f', (Join-Path $repositoryRoot $file)) }
    Invoke-Docker -Arguments ($composeArguments + $Arguments)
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
    while (-not (& $Condition)) {
        if ((Get-Date) -gt $started.AddMinutes($TimeoutMinutes)) {
            throw "Timed out after $TimeoutMinutes minutes waiting for: $Description"
        }
        Start-Sleep -Seconds 5
    }
    Write-Step "$Description ($([int]((Get-Date) - $started).TotalSeconds)s)"
}

# An HTTP client that follows no redirect and keeps no cookies of its own: the sign-in follows each step itself, so it
# can read what each response set, and keeps its own jar (Update-CookieJar says why).
function New-HttpClient {
    $handler = [System.Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $handler.UseCookies = $false
    $handler.UseProxy = $false
    $client = [System.Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds(30)
    $client
}

function Send-Request {
    param(
        [Parameter(Mandatory)]
        [System.Net.Http.HttpClient]$Client,

        [Parameter(Mandatory)]
        [string]$Method,

        [Parameter(Mandatory)]
        [string]$Uri,

        [System.Collections.IDictionary]$Jar,

        [System.Collections.IDictionary]$Form,

        [string]$Json,

        [string]$Bearer
    )
    $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::new($Method), $Uri)
    if ($Jar -and $Jar.Count -gt 0) { [void]$request.Headers.TryAddWithoutValidation('Cookie', (Get-CookieHeader -Jar $Jar)) }
    if ($Bearer) { $request.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $Bearer) }
    if ($Form) {
        $pairs = [System.Collections.Generic.List[System.Collections.Generic.KeyValuePair[string, string]]]::new()
        foreach ($key in $Form.Keys) { $pairs.Add([System.Collections.Generic.KeyValuePair[string, string]]::new($key, [string]$Form[$key])) }
        $request.Content = [System.Net.Http.FormUrlEncodedContent]::new($pairs)
    }
    elseif ($Json) {
        $request.Content = [System.Net.Http.StringContent]::new($Json, [System.Text.Encoding]::UTF8, 'application/json')
    }
    $response = $Client.SendAsync($request).GetAwaiter().GetResult()
    $setCookie = [string[]]@()
    $values = $null
    if ($response.Headers.TryGetValues('Set-Cookie', [ref]$values)) { $setCookie = @($values) }
    if ($Jar) { Update-CookieJar -Jar $Jar -SetCookie $setCookie }
    $location = if ($response.Headers.Location) {
        if ($response.Headers.Location.IsAbsoluteUri) { $response.Headers.Location.AbsoluteUri } else { [Uri]::new([Uri]$Uri, $response.Headers.Location).AbsoluteUri }
    }
    [pscustomobject]@{
        Status   = [int]$response.StatusCode
        Location = $location
        Body     = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    }
}

# Follows redirects from a GET, carrying the jar, until a response that is not one.
function Get-FollowingRedirects {
    param($Client, [string]$Uri, $Jar)
    for ($hop = 0; $hop -lt 10; $hop++) {
        $response = Send-Request -Client $Client -Method GET -Uri $Uri -Jar $Jar
        if ($response.Status -notin 301, 302, 303, 307, 308) { return $response }
        $Uri = $response.Location
    }
    throw "More than 10 redirects from $Uri."
}

function Invoke-Psql {
    param([string]$Sql)
    Invoke-Docker -Arguments @('exec', 'jim.database', 'sh', '-c', 'psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -tAc "$1"', 'psql', $Sql)
}

function Assert-FipsMode {
    foreach ($container in $jimContainers) {
        $listing = Invoke-Docker -Arguments @('exec', $container, 'openssl', 'list', '-providers')
        $providers = @(Get-OpenSslProvider -Listing $listing)
        $verdict = Test-FipsOnlyProvider -Provider $providers
        if (-not $verdict.Passed) { throw "$container is not in FIPS mode: $($verdict.Reason)`n$listing" }

        $null = Invoke-Docker -Arguments @('exec', $container, 'sh', '-c', 'echo check | openssl md5') -AllowFailure
        if ($LASTEXITCODE -eq 0) { throw "$container computed an MD5 digest, which the FIPS module refuses: it is not in FIPS mode." }

        $fips = $providers | Where-Object { $_.Name -match '\bFIPS\b' } | Select-Object -First 1
        Add-Result "FIPS mode: $container" "$($fips.Name) $($fips.Version) active, nothing beside it but base; MD5 refused"
    }
}

function Assert-ApiKey {
    param([string]$ApiKey)
    $client = New-HttpClient
    try {
        $route = "$jimUrl/api/v1/synchronisation/connected-systems"
        $accepted = Send-Request -Client $client -Method GET -Uri $route -Bearer $ApiKey
        if ($accepted.Status -ne 200) { throw "JIM answered $($accepted.Status) to its infrastructure API key, not 200." }
        $refused = Send-Request -Client $client -Method GET -Uri $route -Bearer ('jim_ak_' + ('0' * 64))
        if ($refused.Status -ne 401) { throw "JIM answered $($refused.Status) to an API key it was never given, not 401." }
        Add-Result 'API keys' 'the infrastructure key accepted, an unknown key refused'
    }
    finally { $client.Dispose() }
}

function Assert-StoredSecret {
    param([string]$ApiKey)
    $client = New-HttpClient
    try {
        $definitions = Send-Request -Client $client -Method GET -Uri "$jimUrl/api/v1/synchronisation/connector-definitions" -Bearer $ApiKey
        if ($definitions.Status -ne 200) { throw "Listing Connector definitions answered $($definitions.Status)." }
        $file = @($definitions.Body | ConvertFrom-Json | Where-Object name -eq 'JIM File Connector') | Select-Object -First 1
        if (-not $file) { throw 'The JIM File Connector definition was not found.' }

        $body = @{ name = 'FIPS-mode check'; connectorDefinitionId = $file.id; changeReason = 'FIPS-mode check' } | ConvertTo-Json
        $created = Send-Request -Client $client -Method POST -Uri "$jimUrl/api/v1/synchronisation/connected-systems" -Bearer $ApiKey -Json $body
        if ($created.Status -notin 200, 201) { throw "Creating a Connected System answered $($created.Status): $($created.Body)" }
        $id = ($created.Body | ConvertFrom-Json).id

        $keySql = "SELECT ""Value"" FROM ""ServiceSettingItems"" WHERE ""Key"" = 'Security.ConfigurationChangeHashKey'"
        $first = (Invoke-Psql -Sql $keySql).Trim()
        if (-not $first) { throw 'The first configuration change did not store a configuration change hash key.' }
        if (-not $first.StartsWith('$JIM$')) { throw 'The configuration change hash key is stored unencrypted.' }

        $update = @{ description = 'Changed by the FIPS-mode check'; changeReason = 'FIPS-mode check' } | ConvertTo-Json
        $changed = Send-Request -Client $client -Method PUT -Uri "$jimUrl/api/v1/synchronisation/connected-systems/$id" -Bearer $ApiKey -Json $update
        if ($changed.Status -ne 200) { throw "Changing the Connected System answered $($changed.Status): $($changed.Body)" }

        $second = (Invoke-Psql -Sql $keySql).Trim()
        if ($second -ne $first) { throw 'The configuration change hash key changed on the second change, so JIM could not decrypt it and replaced it.' }
        Add-Result 'Stored secrets' 'the configuration change hash key stored encrypted, and decrypted on the next change'
    }
    finally { $client.Dispose() }
}

function Assert-SignIn {
    $client = New-HttpClient
    try {
        $jar = [ordered]@{}
        $page = Get-FollowingRedirects -Client $client -Uri "$jimUrl/" -Jar $jar
        $login = ConvertFrom-HtmlForm -Html $page.Body -Id 'kc-form-login'
        if (-not $login) { throw "Visiting JIM did not lead to the identity provider's sign-in form (status $($page.Status))." }

        $fields = $login.Fields
        $fields['username'] = 'admin'
        $fields['password'] = 'admin'
        $posted = Send-Request -Client $client -Method POST -Uri $login.Action -Jar $jar -Form $fields
        $callback = ConvertFrom-HtmlForm -Html $posted.Body
        if ($posted.Status -ne 200 -or -not $callback -or -not $callback.Action.EndsWith('/signin-oidc')) {
            throw "Signing in to the identity provider did not return the form_post to JIM (status $($posted.Status))."
        }

        $signedIn = Send-Request -Client $client -Method POST -Uri $callback.Action -Jar $jar -Form $callback.Fields
        if ($signedIn.Status -ne 302 -or -not $jar.Contains('.AspNetCore.Cookies')) {
            throw "JIM did not complete the sign-in (status $($signedIn.Status), no session cookie). Its log has the reason."
        }

        $nextPage = Send-Request -Client $client -Method GET -Uri "$jimUrl/" -Jar $jar
        if ($nextPage.Status -ne 200) { throw "JIM answered $($nextPage.Status) to the signed-in session's next request, not 200 ($($nextPage.Location))." }
        Add-Result 'Sign-in' 'code exchanged, RS256 token validated, session cookie protected and read back'
    }
    finally { $client.Dispose() }
}

function Assert-CleanLogs {
    $problems = [System.Collections.Generic.List[string]]::new()
    foreach ($container in $jimContainers) {
        $restarts = [int](Invoke-Docker -Arguments @('inspect', '-f', '{{.RestartCount}}', $container))
        if ($restarts -gt 0) { $problems.Add("$container restarted $restarts time(s)") }
        $log = (Invoke-Docker -Arguments @('logs', $container)) -split "`r?`n"
        foreach ($line in @(Select-JimLogProblem -Line $log)) { $problems.Add("${container}: $line") }
    }
    if ($problems.Count -gt 0) { throw "JIM logged errors or restarted in FIPS mode:`n$($problems -join "`n")" }
    Add-Result 'Logs' 'no errors logged and no restarts'
}

function Save-ContainerLogs {
    New-Item -ItemType Directory -Path $OutputPath -Force | Out-Null
    foreach ($container in $jimContainers + @('jim.database', 'jim.keycloak')) {
        $log = Invoke-Docker -Arguments @('logs', $container) -AllowFailure
        Set-Content -LiteralPath (Join-Path $OutputPath "$container.log") -Value $log
    }
}

function Write-Summary {
    param([string]$Failure)
    $lines = @('## FIPS-mode check', '')
    if ($Failure) { $lines += @("**Failed:** $Failure", '') }
    if ($results.Count -gt 0) {
        $lines += @('| Check | Result |', '|---|---|')
        $lines += $results | ForEach-Object { "| $($_.Check) | $($_.Detail) |" }
    }
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value ($lines -join "`n") }
}

foreach ($file in 'fips.so', 'fipsmodule.cnf') {
    if (-not (Test-Path -LiteralPath (Join-Path $ModuleDirectory $file))) {
        throw "$ModuleDirectory has no $file. Build the module first with Build-FipsProvider.ps1."
    }
}
if (-not (Test-Path -LiteralPath (Join-Path $repositoryRoot '.env'))) { throw 'The repository root has no .env; copy .env.example.' }

# A key of the check's own, which JIM creates as its infrastructure API key at start-up. Compose reads the variable from
# this process before .env.
$bytes = [System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32)
$apiKey = 'jim_ak_' + [Convert]::ToHexString($bytes).ToLowerInvariant()
$env:JIM_INFRASTRUCTURE_API_KEY = $apiKey
$env:JIM_FIPS_MODULE_DIR = (Resolve-Path -LiteralPath $ModuleDirectory).Path

$failure = $null
try {
    Write-Step 'Starting JIM in FIPS mode on empty volumes'
    $null = Invoke-Compose -Arguments @('up', '-d', '--no-build')

    Wait-Until -Description 'JIM ready' -TimeoutMinutes 10 -Condition {
        $client = New-HttpClient
        try { (Send-Request -Client $client -Method GET -Uri "$jimUrl/api/v1/health/ready").Status -eq 200 }
        catch { $false }
        finally { $client.Dispose() }
    }
    Add-Result 'Start-up' 'migrations, seeding and a new encryption key; JIM ready'

    Assert-FipsMode
    Assert-ApiKey -ApiKey $apiKey
    Assert-StoredSecret -ApiKey $apiKey
    Assert-SignIn
    Assert-CleanLogs
}
catch {
    $failure = $_.Exception.Message
    throw
}
finally {
    Save-ContainerLogs
    Write-Summary -Failure $failure
    if ($KeepRunning) {
        Write-Step "Left running (project $projectName). Remove with docker compose -p $projectName ... down -v."
    }
    else {
        $null = Invoke-Compose -Arguments @('down', '-v')
    }
    Remove-Item Env:JIM_INFRASTRUCTURE_API_KEY -ErrorAction SilentlyContinue
}
Write-Step 'FIPS-mode check passed'
