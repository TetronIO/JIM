# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for the Pause Synchronisation cmdlets and the parameters other cmdlets gained for it.
#>

BeforeAll {
    $ModulePath = Join-Path $PSScriptRoot '..' 'JIM.psd1'
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
    Import-Module $ModulePath -Force
}

AfterAll {
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
}

Describe 'Get-JIMSynchronisationState' {

    It 'Is exported by the module' {
        Get-Command Get-JIMSynchronisationState -Module JIM | Should -Not -BeNullOrEmpty
    }

    It 'Errors when not connected' {
        InModuleScope JIM {
            $script:JIMConnection = $null
            { Get-JIMSynchronisationState -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    It 'Reads the state from the synchronisation-state endpoint' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ isPaused = $false; runsUnderWay = 0 } }

            $state = Get-JIMSynchronisationState

            $state.isPaused | Should -BeFalse
            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                $Endpoint -eq '/api/v1/synchronisation-state' -and (-not $Method -or $Method -eq 'GET')
            }
        }
    }
}

Describe 'Suspend-JIMSynchronisation' {

    It 'Is exported by the module' {
        Get-Command Suspend-JIMSynchronisation -Module JIM | Should -Not -BeNullOrEmpty
    }

    It 'Requires a Reason' {
        $param = (Get-Command Suspend-JIMSynchronisation).Parameters['Reason']
        $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory } | Should -Not -BeNullOrEmpty
    }

    It 'Supports ShouldProcess, -Force and a TimeSpan -WarnAfter' {
        $command = Get-Command Suspend-JIMSynchronisation
        $command.Parameters['WhatIf'] | Should -Not -BeNullOrEmpty
        $command.Parameters['Force'].SwitchParameter | Should -BeTrue
        $command.Parameters['WarnAfter'].ParameterType | Should -Be ([TimeSpan])
    }

    It 'Posts the reason and the warning threshold in the invariant TimeSpan format' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ isPaused = $true } }

            $state = Suspend-JIMSynchronisation -Reason 'Directory migration' -WarnAfter ([TimeSpan]::FromHours(36)) -Force

            $state.isPaused | Should -BeTrue
            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                $Endpoint -eq '/api/v1/synchronisation-state/pause' -and $Method -eq 'POST' -and
                $Body.reason -eq 'Directory migration' -and $Body.warnAfter -eq '1.12:00:00'
            }
        }
    }

    It 'Omits warnAfter when -WarnAfter is not given' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ isPaused = $true } }

            Suspend-JIMSynchronisation -Reason 'Maintenance' -Force | Out-Null

            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter { -not $Body.ContainsKey('warnAfter') }
        }
    }

    It 'Does nothing under -WhatIf, even with -Force' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ isPaused = $true } }

            Suspend-JIMSynchronisation -Reason 'Maintenance' -Force -WhatIf | Out-Null

            Should -Invoke Invoke-JIMApi -Times 0 -Exactly
        }
    }
}

Describe 'Resume-JIMSynchronisation' {

    It 'Is exported by the module' {
        Get-Command Resume-JIMSynchronisation -Module JIM | Should -Not -BeNullOrEmpty
    }

    It 'Posts the note to the resume endpoint' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ isPaused = $false } }

            $state = Resume-JIMSynchronisation -Note 'Migration done' -Force

            $state.isPaused | Should -BeFalse
            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                $Endpoint -eq '/api/v1/synchronisation-state/resume' -and $Method -eq 'POST' -and $Body.note -eq 'Migration done'
            }
        }
    }

    It 'Posts without a note when none is given' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ isPaused = $false } }

            Resume-JIMSynchronisation -Force | Out-Null

            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter { -not $Body -or -not $Body.ContainsKey('note') }
        }
    }

    It 'Does nothing under -WhatIf, even with -Force' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ isPaused = $false } }

            Resume-JIMSynchronisation -Force -WhatIf | Out-Null

            Should -Invoke Invoke-JIMApi -Times 0 -Exactly
        }
    }
}

Describe 'Start-JIMRunProfile -RunWhilePaused' {

    It 'Has a RunWhilePaused switch' {
        (Get-Command Start-JIMRunProfile).Parameters['RunWhilePaused'].SwitchParameter | Should -BeTrue
    }

    It 'Appends runWhilePaused=true to the execute endpoint only when asked' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ activityId = [guid]::NewGuid(); taskId = [guid]::NewGuid() } }

            Start-JIMRunProfile -ConnectedSystemId 1 -RunProfileId 2
            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter { $Endpoint -notmatch 'runWhilePaused' }

            Start-JIMRunProfile -ConnectedSystemId 1 -RunProfileId 2 -RunWhilePaused
            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter { $Endpoint -match '/execute\?runWhilePaused=true$' }
        }
    }
}

Describe 'Start-JIMSchedule -RunWhilePaused' {

    It 'Has a RunWhilePaused switch' {
        (Get-Command Start-JIMSchedule).Parameters['RunWhilePaused'].SwitchParameter | Should -BeTrue
    }

    It 'Appends runWhilePaused=true to the run endpoint only when asked' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ executionId = [guid]::NewGuid() } }
            $id = [guid]::NewGuid()

            Start-JIMSchedule -Id $id -Confirm:$false
            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter { $Endpoint -match '/run$' }

            Start-JIMSchedule -Id $id -RunWhilePaused -Confirm:$false
            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter { $Endpoint -match '/run\?runWhilePaused=true$' }
        }
    }
}

Describe 'Clear-JIMConnectedSystem -PauseSynchronisation' {

    It 'Has PauseSynchronisation and PauseReason parameters' {
        $command = Get-Command Clear-JIMConnectedSystem
        $command.Parameters['PauseSynchronisation'].SwitchParameter | Should -BeTrue
        $command.Parameters['PauseReason'].ParameterType | Should -Be ([string])
    }

    It 'Sends pauseSynchronisation and pauseReason on the POST' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi {
                if ($Method -eq 'POST') { return [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); TaskId = [guid]::NewGuid() } }
                [PSCustomObject]@{ id = 1; name = 'HR System' }
            }

            Clear-JIMConnectedSystem -Id 1 -Force -PauseSynchronisation -PauseReason 'Reloading HR'

            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                $Method -eq 'POST' -and $Endpoint -match 'pauseSynchronisation=true' -and $Endpoint -match 'pauseReason=Reloading%20HR'
            }
        }
    }

    It 'Refuses -PauseSynchronisation without a reason, before calling the API' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'HR System' } }

            { Clear-JIMConnectedSystem -Id 1 -Force -PauseSynchronisation -ErrorAction Stop } | Should -Throw '*PauseReason*'
            Should -Invoke Invoke-JIMApi -Times 0 -Exactly -ParameterFilter { $Method -eq 'POST' }
        }
    }

    It 'Omits the pause parameters when not pausing' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi {
                if ($Method -eq 'POST') { return [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); TaskId = [guid]::NewGuid() } }
                [PSCustomObject]@{ id = 1; name = 'HR System' }
            }

            Clear-JIMConnectedSystem -Id 1 -Force

            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter { $Method -eq 'POST' -and $Endpoint -notmatch 'pause' }
        }
    }
}

Describe 'Get-JIMActivity pause filters' {

    It 'Accepts the new operations, the Synchronisation target type, and sends them as filters' {
        $command = Get-Command Get-JIMActivity
        $operations = ($command.Parameters['Operation'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }).ValidValues
        $operations | Should -Contain 'Pause'
        $operations | Should -Contain 'Resume'
        $operations | Should -Contain 'RefuseRun'

        $targetTypes = ($command.Parameters['TargetType'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }).ValidValues
        $targetTypes | Should -Contain 'Synchronisation'
    }

    It 'Repeats targetType once per value' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ items = @(); totalCount = 0 } }

            Get-JIMActivity -TargetType Synchronisation -Operation Pause, RefuseRun | Out-Null

            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                $Endpoint -match 'targetType=Synchronisation' -and $Endpoint -match 'operation=Pause' -and $Endpoint -match 'operation=RefuseRun'
            }
        }
    }
}

Describe 'Get-JIMScheduleExecution -Status' {

    It 'Accepts Skipped' {
        $set = (Get-Command Get-JIMScheduleExecution).Parameters['Status'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
        $set.ValidValues | Should -Contain 'Skipped'
    }
}
