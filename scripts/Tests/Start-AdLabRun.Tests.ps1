# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for scripts/Start-AdLabRun.ps1.

.DESCRIPTION
    The lab runs one job at a time and GitHub keeps one waiting, so a dispatch while the lab is busy cancels whatever
    was waiting. These tests pin down the two judgements the script makes so that it never does that: which runs hold
    the lab, and whether its own run started, is still waiting, or was displaced.
#>

BeforeAll {
    $script:ScriptPath = (Resolve-Path (Join-Path $PSScriptRoot '..' 'Start-AdLabRun.ps1')).Path

    function New-Run {
        param([long]$Id, [string]$Status, [string]$Conclusion = '')
        [pscustomobject]@{ Id = $Id; Status = $Status; Conclusion = $Conclusion }
    }

    function Get-Holding {
        param([object[]]$Runs)
        & $script:ScriptPath -Runs $Runs
    }

    function Get-State {
        param([string]$Status, [string]$Conclusion = '', [bool]$LabJobStarted)
        & $script:ScriptPath -OwnRun ([pscustomobject]@{ Status = $Status; Conclusion = $Conclusion; LabJobStarted = $LabJobStarted })
    }
}

Describe 'Start-AdLabRun: which runs hold the lab' {
    It 'finds the lab free when every run has completed' {
        @(Get-Holding @((New-Run 1 completed success), (New-Run 2 completed cancelled))).Count | Should -Be 0
    }

    It 'finds the lab free when there are no runs' {
        @(Get-Holding @()).Count | Should -Be 0
    }

    It 'counts a run in progress, a queued run and a pending run as holding the lab' {
        $holding = Get-Holding @((New-Run 1 in_progress), (New-Run 2 queued), (New-Run 3 pending), (New-Run 4 completed success))
        @($holding).Id | Should -Be @(1, 2, 3)
    }

    It 'counts a run waiting for approval as holding the lab' {
        @(Get-Holding @((New-Run 5 waiting))).Id | Should -Be @(5)
    }
}

Describe 'Start-AdLabRun: where its own run stands' {
    It 'is Waiting while the run is queued' {
        Get-State -Status queued -LabJobStarted $false | Should -Be 'Waiting'
    }

    It 'is Waiting while the run is in progress but its lab job has not started, since a dispatch can still displace it' {
        Get-State -Status in_progress -LabJobStarted $false | Should -Be 'Waiting'
    }

    It 'is Started once the lab job has started' {
        Get-State -Status in_progress -LabJobStarted $true | Should -Be 'Started'
    }

    It 'is Displaced when cancelled before its lab job started' {
        Get-State -Status completed -Conclusion cancelled -LabJobStarted $false | Should -Be 'Displaced'
    }

    It 'is Finished when cancelled after its lab job started, which is someone stopping it, not a displacement' {
        Get-State -Status completed -Conclusion cancelled -LabJobStarted $true | Should -Be 'Finished'
    }

    It 'is Finished when it completed with any other conclusion' {
        Get-State -Status completed -Conclusion success -LabJobStarted $true | Should -Be 'Finished'
        Get-State -Status completed -Conclusion failure -LabJobStarted $true | Should -Be 'Finished'
    }
}
