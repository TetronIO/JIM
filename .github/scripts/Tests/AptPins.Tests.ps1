# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for .github/scripts/AptPins.ps1, the Dockerfile parsing behind check-apt-pins.ps1.

.DESCRIPTION
    The apt pin check read only production Dockerfiles, one pin per line. The remoting harness's test image pins
    several packages on one apt-get install line under FROM ${BASE_IMAGE}, so Ubuntu's krb5 security release of
    2026-12-21 broke its build with no bump proposed (#3362).
#>

BeforeAll {
    . (Join-Path $PSScriptRoot '..' 'AptPins.ps1')
    $script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
    function Get-RepoDockerfile([string]$Path) { Get-Content -LiteralPath (Join-Path $script:RepoRoot $Path) -Raw }
}

Describe 'Get-DockerfileAptPin' {

    It 'reads one pin per line, as the production images write them' {
        $content = @'
FROM mcr.microsoft.com/dotnet/runtime:10.0@sha256:abc AS base
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        libldap2=2.6.13+dfsg-0ubuntu0.26.04.1 \
        cifs-utils=2:7.4-1ubuntu0.26.04.4 \
    && rm -rf /var/lib/apt/lists/*
'@
        $pins = @(Get-DockerfileAptPin -Content $content)

        $pins.package | Should -Be @('libldap2', 'cifs-utils')
        $pins.version | Should -Be @('2.6.13+dfsg-0ubuntu0.26.04.1', '2:7.4-1ubuntu0.26.04.4')
        $pins.image_ref | Select-Object -Unique | Should -Be 'mcr.microsoft.com/dotnet/runtime:10.0@sha256:abc'
        $pins.stage | Select-Object -Unique | Should -Be 'base'
    }

    It 'reads several pins on one line, and the base image a global ARG names' {
        $content = @'
ARG BASE_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:def
FROM ${BASE_IMAGE} AS build
RUN attempt=0 \
    && until ( apt-get update \
    && apt-get install -y --no-install-recommends python3-dev=3.12.3-0ubuntu2.1 gcc=4:13.2.0-7ubuntu1 libkrb5-dev=1.20.1-6ubuntu2.13 \
    ); do attempt=$((attempt + 1)); done
FROM $BASE_IMAGE
RUN apt-get install -y libkrb5-3=1.20.1-6ubuntu2.13 && echo done=1
'@
        $pins = @(Get-DockerfileAptPin -Content $content)

        $pins.package | Should -Be @('python3-dev', 'gcc', 'libkrb5-dev', 'libkrb5-3')
        $pins.image_ref | Select-Object -Unique | Should -Be 'mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:def'
        $pins.stage | Should -Be @('build', 'build', 'build', '1')
    }

    It 'ignores shell assignments, ENV values and unpinned packages' {
        $content = @'
FROM ubuntu:24.04
ENV DOTNET_gcServer=0 attempt=0
RUN attempt=0 && apt-get install -y curl wget=1.21.4-1ubuntu4.1 && retries=3
'@
        @(Get-DockerfileAptPin -Content $content).package | Should -Be @('wget')
    }

    It 'skips comment lines inside a continuation' {
        $content = @'
FROM ubuntu:24.04
RUN apt-get install -y \
    # libfoo=1.0 is not installed
    libbar=2.0-1 \
    && true
'@
        @(Get-DockerfileAptPin -Content $content).package | Should -Be @('libbar')
    }

    It 'attributes a pin in a stage built FROM another stage to that stage''s external image' {
        $content = @'
FROM ubuntu:24.04@sha256:111 AS base
FROM base AS final
RUN apt-get install -y libbar=2.0-1
'@
        $pin = Get-DockerfileAptPin -Content $content
        $pin.image_ref | Should -Be 'ubuntu:24.04@sha256:111'
        $pin.stage | Should -Be 'final'
    }

    It 'refuses a pin whose base image it cannot work out, rather than leaving it unchecked' {
        $content = @'
ARG BASE_IMAGE
FROM ${BASE_IMAGE}
RUN apt-get install -y libbar=2.0-1
'@
        { Get-DockerfileAptPin -Content $content -Path 'x/Dockerfile' } | Should -Throw '*x/Dockerfile pins libbar=2.0-1*'
    }

    It 'finds the remoting harness''s krb5 pins in both its stages' {
        $pins = @(Get-DockerfileAptPin -Content (Get-RepoDockerfile 'test/integration/remoting-harness/winrm-server/Dockerfile'))

        ($pins | Where-Object package -eq 'libkrb5-dev').stage | Should -Be 'krb5-build'
        ($pins | Where-Object package -eq 'libkrb5-3').stage | Should -Be '1'
        $pins.image_ref | Select-Object -Unique | Should -Match '^mcr\.microsoft\.com/dotnet/sdk:10\.0-noble@sha256:[0-9a-f]{64}$'
    }

    It 'still finds every pin in the production images' -ForEach @(
        @{ Path = 'src/JIM.Web/Dockerfile'; Packages = @('libldap-common', 'libldap2', 'libgssapi-krb5-2', 'build-essential') }
        @{ Path = 'src/JIM.Worker/Dockerfile'; Packages = @('libldap-common', 'libldap2', 'cifs-utils', 'libgssapi-krb5-2', 'build-essential') }
        @{ Path = 'src/JIM.Scheduler/Dockerfile'; Packages = @('build-essential') }
    ) {
        $found = @(Get-DockerfileAptPin -Content (Get-RepoDockerfile $Path)).package
        foreach ($package in $Packages) { $found | Should -Contain $package }
    }
}

Describe 'Update-DockerfileAptPin' {

    It 'rewrites a pin wherever it appears, inline or on its own line' {
        $content = "RUN apt-get install -y libkrb5-dev=1.0 \`n    libkrb5-3=1.0 \`n    && apt-get install -y libkrb5-3=1.0`n"

        Update-DockerfileAptPin -Content $content -Package 'libkrb5-3' -From '1.0' -To '1.1' |
            Should -Be "RUN apt-get install -y libkrb5-dev=1.0 \`n    libkrb5-3=1.1 \`n    && apt-get install -y libkrb5-3=1.1`n"
    }

    It 'leaves alone a package whose name ends the same way, and a longer version' {
        $content = 'RUN apt-get install -y libkrb5-3=1.0 krb5-3=1.0 krb5-3=1.0.1'

        Update-DockerfileAptPin -Content $content -Package 'krb5-3' -From '1.0' -To '1.1' |
            Should -Be 'RUN apt-get install -y libkrb5-3=1.0 krb5-3=1.1 krb5-3=1.0.1'
    }
}
