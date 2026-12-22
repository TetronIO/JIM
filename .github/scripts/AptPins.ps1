# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Finds the apt packages a Dockerfile pins, and rewrites a pin, for check-apt-pins.ps1.

.DESCRIPTION
    Kept apart from check-apt-pins.ps1, which needs Docker, so the parsing can be tested without it.

    The production images pin one package per line. The remoting harness's test image pins several on one
    apt-get install line, and names its base image with a build argument (FROM ${BASE_IMAGE}). The check read
    neither, so Ubuntu's krb5 security release of 2026-12-21 broke that image's build with no bump proposed (#3362).
#>

Set-StrictMode -Version Latest

# Dockerfile instructions with their continuation lines joined, and comment lines (which may sit inside a
# continuation) dropped.
function Get-DockerfileInstruction {
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Content)

    $current = $null
    foreach ($line in (($Content -replace "`r", '') -split "`n")) {
        if ($line -match '^\s*#') { continue }
        if ($line -match '\\\s*$') {
            $current = "$current$($line -replace '\\\s*$', '') "
            continue
        }
        $instruction = "$current$line"
        $current = $null
        if ($instruction.Trim()) { $instruction.Trim() }
    }
    if ($null -ne $current -and $current.Trim()) { $current.Trim() }
}

<#
.SYNOPSIS
    The packages a Dockerfile pins with apt-get install, each with the external base image of the build stage that
    installs it.
.OUTPUTS
    One object per pin: package, version, image_ref and stage (the stage's alias, or its number from 0).
#>
function Get-DockerfileAptPin {
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string]$Content,
        # For error messages.
        [string]$Path = 'Dockerfile'
    )

    # Only ARGs declared before the first FROM can be used in a FROM line.
    $globalArgs = @{}
    $aliasToImage = @{}
    $currentImage = $null
    $stage = $null
    $stageIndex = -1

    foreach ($instruction in (Get-DockerfileInstruction -Content $Content)) {
        if ($stageIndex -lt 0 -and $instruction -match '^ARG\s+([A-Za-z_][A-Za-z0-9_]*)=(\S*)') {
            $globalArgs[$Matches[1]] = $Matches[2].Trim('"', "'")
            continue
        }

        if ($instruction -match '^FROM\s+(?:--platform=\S+\s+)?(\S+)(?:\s+AS\s+(\S+))?' ) {
            $fromRef = $Matches[1]
            $alias = $Matches[2]
            $stageIndex++
            $stage = if ($alias) { $alias } else { "$stageIndex" }

            $expanded = [regex]::Replace($fromRef, '\$\{([A-Za-z_][A-Za-z0-9_]*)\}|\$([A-Za-z_][A-Za-z0-9_]*)', {
                param($m)
                $name = if ($m.Groups[1].Success) { $m.Groups[1].Value } else { $m.Groups[2].Value }
                if ($globalArgs.ContainsKey($name) -and $globalArgs[$name]) { $globalArgs[$name] } else { $m.Value }
            })
            $currentImage = if ($aliasToImage.ContainsKey($expanded)) { $aliasToImage[$expanded] } else { $expanded }
            if ($alias) { $aliasToImage[$alias] = $currentImage }
            continue
        }

        if ($instruction -notmatch '^RUN\s') { continue }

        # Each apt-get install command, up to the shell operator that ends it.
        foreach ($install in [regex]::Matches($instruction, 'apt-get(?:\s+-\S+)*\s+install\b(?<rest>[^;&|()]*)')) {
            foreach ($token in ($install.Groups['rest'].Value -split '\s+')) {
                # Debian package names: lower-case letters, digits and + - . ; a pinned version has a digit.
                if ($token -notmatch '^([a-z0-9][a-z0-9.+-]+)=(\S*\d\S*)$') { continue }
                $package = $Matches[1]
                $version = $Matches[2]
                if ($currentImage -eq 'scratch') { continue }
                if (-not $currentImage -or $currentImage -match '\$') {
                    throw "$Path pins $package=$version in a stage whose base image ($currentImage) could not be worked out; give its ARG a default before the first FROM."
                }
                [pscustomobject]@{
                    package   = $package
                    version   = $version
                    image_ref = $currentImage
                    stage     = $stage
                }
            }
        }
    }
}

<#
.SYNOPSIS
    Rewrites every pin of a package at a version to a new version, leaving other packages whose names end the same
    way (libkrb5-3 for krb5-3) alone.
#>
function Update-DockerfileAptPin {
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string]$Content,
        [Parameter(Mandatory)][string]$Package,
        [Parameter(Mandatory)][string]$From,
        [Parameter(Mandatory)][string]$To
    )

    $pattern = '(?<![a-z0-9.+-])' + [regex]::Escape("$Package=$From") + '(?=[\s\\''"]|$)'
    [regex]::Replace($Content, $pattern, { param($m) "$Package=$To" })
}
