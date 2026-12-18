# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Helpers the FIPS-mode check (Invoke-FipsModeCheck.ps1) reads its evidence with.

.DESCRIPTION
    Dot-source this file. Nothing here talks to Docker or the network, so each helper is tested on its own
    (Tests/FipsCheckHelpers.Tests.ps1).
#>

# Reads the output of `openssl list -providers` into one object per provider: its id (the indented heading), and the
# name, version and status listed under it.
function Get-OpenSslProvider {
    param(
        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string]$Listing
    )
    $current = $null
    foreach ($line in $Listing -split "`r?`n") {
        if ($line -match '^\s{2}(\S+)\s*$') {
            if ($current) { [pscustomobject]$current }
            $current = [ordered]@{ Id = $Matches[1]; Name = $null; Version = $null; Status = $null }
        }
        elseif ($current -and $line -match '^\s{4}(name|version|status):\s*(.*?)\s*$') {
            $key = (Get-Culture).TextInfo.ToTitleCase($Matches[1])
            $current[$key] = $Matches[2]
        }
    }
    if ($current) { [pscustomobject]$current }
}

# The check's standard of "in FIPS mode": the FIPS provider is active, and the only other active provider is the base
# provider, which supplies encoders and decoders and no cryptographic algorithm. An active default or legacy provider
# would let an algorithm be fetched from outside the module.
function Test-FipsOnlyProvider {
    param(
        [Parameter(Mandatory)]
        [AllowEmptyCollection()]
        [object[]]$Provider
    )
    $active = @($Provider | Where-Object Status -eq 'active')
    $fips = @($active | Where-Object { $_.Name -match '\bFIPS\b' })
    if ($fips.Count -eq 0) {
        return [pscustomobject]@{ Passed = $false; Reason = 'No FIPS provider is active.' }
    }
    $others = @($active | Where-Object { $_.Name -notmatch '\bFIPS\b' -and $_.Id -ne 'base' })
    if ($others.Count -gt 0) {
        return [pscustomobject]@{ Passed = $false; Reason = "Providers other than FIPS and base are active: $(($others.Id) -join ', ')." }
    }
    [pscustomobject]@{ Passed = $true; Reason = "Active: $(($active.Id) -join ', ')." }
}

# The lines of a JIM container's log the check fails on: JIM's own errors and fatal errors, and the framework's fail
# and crit lines (its console format, for messages logged before JIM's logger takes over).
function Select-JimLogProblem {
    param(
        [Parameter(Mandatory)]
        [AllowEmptyCollection()]
        [AllowEmptyString()]
        [string[]]$Line
    )
    $Line | Where-Object { $_ -match '^\[\d{2}:\d{2}:\d{2} (ERR|FTL)\]' -or $_ -match '^(fail|crit): ' }
}

# Reads an HTML form: its action and its named inputs, in order, with HTML entities decoded. -Id picks the form with
# that id; without it, the first form. Returns nothing if there is no such form. Enough for the two forms the sign-in
# meets (the identity provider's sign-in form and its form_post response), not a general HTML parser.
function ConvertFrom-HtmlForm {
    param(
        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string]$Html,

        [string]$Id
    )
    $attributePattern = '(?i)\b{0}\s*=\s*(?:"([^"]*)"|''([^'']*)''|([^\s>]+))'
    function Get-Attribute([string]$Tag, [string]$Name) {
        $match = [regex]::Match($Tag, ($attributePattern -f [regex]::Escape($Name)))
        if (-not $match.Success) { return $null }
        $raw = ($match.Groups[1..3] | Where-Object Success | Select-Object -First 1).Value
        [System.Net.WebUtility]::HtmlDecode($raw)
    }

    foreach ($form in [regex]::Matches($Html, '(?is)<form\b([^>]*)>(.*?)</form>')) {
        $tag = $form.Groups[1].Value
        if ($Id -and (Get-Attribute $tag 'id') -ne $Id) { continue }
        $fields = [ordered]@{}
        foreach ($input in [regex]::Matches($form.Groups[2].Value, '(?is)<input\b[^>]*>')) {
            $name = Get-Attribute $input.Value 'name'
            if (-not $name -or (Get-Attribute $input.Value 'type') -eq 'submit') { continue }
            $value = Get-Attribute $input.Value 'value'
            $fields[$name] = if ($null -eq $value) { '' } else { $value }
        }
        return [pscustomobject]@{ Action = (Get-Attribute $tag 'action'); Fields = $fields }
    }
}

# Applies a response's Set-Cookie headers to a jar of name and value. Every cookie is kept, Secure or not: the check
# signs in over plain HTTP, where a browser would not send a Secure cookie back, but both the identity provider and
# JIM mark some of theirs Secure regardless of the scheme. A cookie set empty, with Max-Age=0, or with an expiry in the
# past is removed.
function Update-CookieJar {
    param(
        [Parameter(Mandatory)]
        [System.Collections.IDictionary]$Jar,

        [AllowEmptyCollection()]
        [string[]]$SetCookie = @()
    )
    foreach ($header in $SetCookie) {
        $parts = $header -split ';'
        $pair = $parts[0]
        $separator = $pair.IndexOf('=')
        if ($separator -lt 1) { continue }
        $name = $pair.Substring(0, $separator).Trim()
        $value = $pair.Substring($separator + 1).Trim()

        $expired = $value -eq ''
        foreach ($attribute in $parts | Select-Object -Skip 1) {
            if ($attribute -match '^\s*max-age\s*=\s*(-?\d+)\s*$' -and [int]$Matches[1] -le 0) { $expired = $true }
            if ($attribute -match '^\s*expires\s*=\s*(.+?)\s*$') {
                $expires = [datetimeoffset]::MinValue
                if ([datetimeoffset]::TryParse($Matches[1], [cultureinfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::AssumeUniversal, [ref]$expires) -and $expires -lt [datetimeoffset]::UtcNow) {
                    $expired = $true
                }
            }
        }

        if ($expired) { $Jar.Remove($name) } else { $Jar[$name] = $value }
    }
}

# Renders a jar as the value of a Cookie request header.
function Get-CookieHeader {
    param(
        [Parameter(Mandatory)]
        [System.Collections.IDictionary]$Jar
    )
    (@($Jar.Keys) | ForEach-Object { "$_=$($Jar[$_])" }) -join '; '
}
