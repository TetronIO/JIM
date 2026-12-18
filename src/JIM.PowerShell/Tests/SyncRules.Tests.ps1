# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for Synchronisation Rule cmdlets.
#>

BeforeAll {
    $ModulePath = Join-Path $PSScriptRoot '..' 'JIM.psd1'
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
    Import-Module $ModulePath -Force
}

AfterAll {
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
}

Describe 'Get-JIMSyncRule' {

    Context 'Parameter Sets' {

        BeforeAll {
            $command = Get-Command Get-JIMSyncRule
        }

        It 'Should have a List parameter set as default' {
            $command.DefaultParameterSet | Should -Be 'List'
        }

        It 'Should have a ById parameter set' {
            $command.ParameterSets.Name | Should -Contain 'ById'
        }
    }

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Get-JIMSyncRule
        }

        It 'Should have Id parameter' {
            $command.Parameters['Id'] | Should -Not -BeNullOrEmpty
        }

        It 'Should have ConnectedSystemId parameter that accepts pipeline by property name' {
            $param = $command.Parameters['ConnectedSystemId']
            $param | Should -Not -BeNullOrEmpty
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.ValueFromPipelineByPropertyName } | Should -Not -BeNullOrEmpty
        }

        It 'Should have ConnectedSystemName parameter' {
            $command.Parameters['ConnectedSystemName'] | Should -Not -BeNullOrEmpty
        }

        It 'Should have a Direction parameter with ValidateSet' {
            $param = $command.Parameters['Direction']
            $param | Should -Not -BeNullOrEmpty
            $validateSet = $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
            $validateSet | Should -Not -BeNullOrEmpty
            $validateSet.ValidValues | Should -Contain 'Import'
            $validateSet.ValidValues | Should -Contain 'Export'
        }

        It 'Should have an ActionType parameter with ValidateSet' {
            $param = $command.Parameters['ActionType']
            $param | Should -Not -BeNullOrEmpty
            $validateSet = $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
            $validateSet | Should -Not -BeNullOrEmpty
            $validateSet.ValidValues | Should -Contain 'Projects'
            $validateSet.ValidValues | Should -Contain 'Provisions'
            $validateSet.ValidValues | Should -Contain 'FlowOnly'
        }

        It 'Should have a Status parameter with ValidateSet' {
            $param = $command.Parameters['Status']
            $param | Should -Not -BeNullOrEmpty
            $validateSet = $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
            $validateSet | Should -Not -BeNullOrEmpty
            $validateSet.ValidValues | Should -Contain 'Enabled'
            $validateSet.ValidValues | Should -Contain 'Disabled'
        }

        It 'Should accept multiple values for Direction, ActionType and Status' {
            $command.Parameters['Direction'].ParameterType | Should -Be ([string[]])
            $command.Parameters['ActionType'].ParameterType | Should -Be ([string[]])
            $command.Parameters['Status'].ParameterType | Should -Be ([string[]])
        }
    }

    Context 'Filter composition' {

        It 'Sends no filter facets in the query string when none are specified' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ items = @(); hasNextPage = $false; totalPages = 1 } }

                Get-JIMSyncRule | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -notmatch 'directions=' -and
                    $Endpoint -notmatch 'actionTypes=' -and
                    $Endpoint -notmatch 'statuses=' -and
                    $Endpoint -notmatch 'connectedSystemIds=' -and
                    $Endpoint -notmatch 'search='
                }
            }
        }

        It 'Sends the Direction facet as a repeated query parameter' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ items = @(); hasNextPage = $false; totalPages = 1 } }

                Get-JIMSyncRule -Direction Import, Export | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -match 'directions=Import' -and $Endpoint -match 'directions=Export'
                }
            }
        }

        It 'Sends the ActionType facet in the query string' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ items = @(); hasNextPage = $false; totalPages = 1 } }

                Get-JIMSyncRule -ActionType Provisions | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -match 'actionTypes=Provisions'
                }
            }
        }

        It 'Sends the Status facet in the query string' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ items = @(); hasNextPage = $false; totalPages = 1 } }

                Get-JIMSyncRule -Status Disabled | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -match 'statuses=Disabled'
                }
            }
        }

        It 'Sends the Connected System facet in the query string rather than filtering client-side' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ items = @(); hasNextPage = $false; totalPages = 1 } }

                Get-JIMSyncRule -ConnectedSystemId 7 | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -match 'connectedSystemIds=7'
                }
            }
        }

        It 'Combines facets with the name filter, which stays client-side for wildcard support' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $rules = @(
                    [PSCustomObject]@{ id = 1; name = 'HR Inbound'; connectedSystemId = 1 },
                    [PSCustomObject]@{ id = 2; name = 'Payroll Inbound'; connectedSystemId = 1 }
                )
                Mock Invoke-JIMApi { [PSCustomObject]@{ items = $rules; hasNextPage = $false; totalPages = 1 } }

                $result = @(Get-JIMSyncRule -Direction Import -Name 'HR*')

                $result.Count | Should -Be 1
                $result[0].name | Should -Be 'HR Inbound'
                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -match 'directions=Import'
                }
            }
        }

        It 'Pages through every result so a filtered list is never silently truncated' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    if ($Endpoint -match 'page=1') {
                        [PSCustomObject]@{ items = @([PSCustomObject]@{ id = 1; name = 'Rule 1' }); hasNextPage = $true; totalPages = 2 }
                    }
                    else {
                        [PSCustomObject]@{ items = @([PSCustomObject]@{ id = 2; name = 'Rule 2' }); hasNextPage = $false; totalPages = 2 }
                    }
                }

                $result = @(Get-JIMSyncRule)

                $result.Count | Should -Be 2
                Should -Invoke Invoke-JIMApi -Times 2 -Exactly
            }
        }
    }

    Context 'Pipeline binding' {

        It 'Binds a piped Connected System (which exposes Id, not ConnectedSystemId), as documented' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ items = @(); hasNextPage = $false; totalPages = 1 } }

                # As returned by Get-JIMConnectedSystem: a PSCustomObject exposing Id.
                $connectedSystem = [PSCustomObject]@{ Id = 4; Name = 'HR System' }
                $connectedSystem | Get-JIMSyncRule | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -match 'connectedSystemIds=4'
                }
            }
        }

        It 'Prefers an explicit ConnectedSystemId over the piped object' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ items = @(); hasNextPage = $false; totalPages = 1 } }

                $connectedSystem = [PSCustomObject]@{ Id = 4; Name = 'HR System' }
                $connectedSystem | Get-JIMSyncRule -ConnectedSystemId 9 | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -match 'connectedSystemIds=9'
                }
            }
        }

        It 'Still binds an object exposing ConnectedSystemId by property name' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ items = @(); hasNextPage = $false; totalPages = 1 } }

                $syncRule = [PSCustomObject]@{ Id = 1; ConnectedSystemId = 6 }
                $syncRule | Get-JIMSyncRule | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -match 'connectedSystemIds=6'
                }
            }
        }

        It 'Applies the facet filters to a piped Connected System' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ items = @(); hasNextPage = $false; totalPages = 1 } }

                $connectedSystem = [PSCustomObject]@{ Id = 4; Name = 'HR System' }
                $connectedSystem | Get-JIMSyncRule -Direction Export -Status Enabled | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -match 'connectedSystemIds=4' -and
                    $Endpoint -match 'directions=Export' -and
                    $Endpoint -match 'statuses=Enabled'
                }
            }
        }
    }

    Context 'Requires Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should throw when not connected' {
            { Get-JIMSyncRule -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Help Documentation' {

        BeforeAll {
            $help = Get-Help Get-JIMSyncRule -Full
        }

        It 'Should have a synopsis' {
            $help.Synopsis | Should -Not -BeNullOrEmpty
        }

        It 'Should have examples' {
            $help.Examples.Example.Count | Should -BeGreaterThan 0
        }

        It 'Should have related links' {
            $help.RelatedLinks | Should -Not -BeNullOrEmpty
        }
    }
}

Describe 'New-JIMSyncRule' {

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command New-JIMSyncRule
        }

        It 'Should have a mandatory Name parameter' {
            $param = $command.Parameters['Name']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory } | Should -Not -BeNullOrEmpty
        }

        It 'Should have an optional Description parameter' {
            $param = $command.Parameters['Description']
            $param | Should -Not -BeNullOrEmpty
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory } | Should -BeNullOrEmpty
        }

        It 'Should have a mandatory ConnectedSystemId parameter in ById set' {
            $param = $command.Parameters['ConnectedSystemId']
            $paramAttr = $param.Attributes | Where-Object {
                $_ -is [System.Management.Automation.ParameterAttribute] -and
                $_.Mandatory -and
                $_.ParameterSetName -eq 'ById'
            }
            $paramAttr | Should -Not -BeNullOrEmpty
        }

        It 'Should have a ConnectedSystemName parameter' {
            $command.Parameters['ConnectedSystemName'] | Should -Not -BeNullOrEmpty
        }

        It 'Should have a mandatory ConnectedSystemObjectTypeId parameter' {
            $param = $command.Parameters['ConnectedSystemObjectTypeId']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory } | Should -Not -BeNullOrEmpty
        }

        It 'Should have a mandatory MetaverseObjectTypeId parameter' {
            $param = $command.Parameters['MetaverseObjectTypeId']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory } | Should -Not -BeNullOrEmpty
        }

        It 'Should have a mandatory Direction parameter' {
            $param = $command.Parameters['Direction']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory } | Should -Not -BeNullOrEmpty
        }

        It 'Should have Direction parameter with ValidateSet' {
            $param = $command.Parameters['Direction']
            $validateSet = $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
            $validateSet | Should -Not -BeNullOrEmpty
            $validateSet.ValidValues | Should -Contain 'Import'
            $validateSet.ValidValues | Should -Contain 'Export'
        }

        It 'Should have ProjectToMetaverse switch parameter' {
            $command.Parameters['ProjectToMetaverse'].SwitchParameter | Should -BeTrue
        }

        It 'Should have ProvisionToConnectedSystem switch parameter' {
            $command.Parameters['ProvisionToConnectedSystem'].SwitchParameter | Should -BeTrue
        }

        It 'Should have a PassThru switch parameter' {
            $command.Parameters['PassThru'].SwitchParameter | Should -BeTrue
        }

        It 'Should support ShouldProcess' {
            $command.Parameters['WhatIf'] | Should -Not -BeNullOrEmpty
        }

        It 'Should have OutboundOutOfScopeAction parameter with ValidateSet' {
            $validateSet = $command.Parameters['OutboundOutOfScopeAction'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
            $validateSet.ValidValues | Should -Be @('RecallValues', 'LeaveValues')
        }

        It 'Should have InboundOutOfScopeAction parameter with ValidateSet' {
            $validateSet = $command.Parameters['InboundOutOfScopeAction'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
            $validateSet.ValidValues | Should -Be @('Disconnect', 'RemainJoined')
        }

        It 'Should have OutboundDeprovisionAction parameter with ValidateSet' {
            $param = $command.Parameters['OutboundDeprovisionAction']
            $param | Should -Not -BeNullOrEmpty
            $validateSet = $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
            $validateSet | Should -Not -BeNullOrEmpty
            $validateSet.ValidValues | Should -Contain 'Disconnect'
            $validateSet.ValidValues | Should -Contain 'Disable'
            $validateSet.ValidValues | Should -Contain 'Delete'
        }
    }

    Context 'Request body composition' {

        It 'Sends outboundDeprovisionAction in the POST body when -OutboundDeprovisionAction is specified' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test' } }

                New-JIMSyncRule -Name 'Test' -ConnectedSystemId 1 -ConnectedSystemObjectTypeId 1 -MetaverseObjectTypeId 1 -Direction Export -OutboundDeprovisionAction Delete -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Body.outboundDeprovisionAction -eq 'Delete'
                }
            }
        }

        It 'Sends outboundOutOfScopeAction in the POST body when -OutboundOutOfScopeAction is specified' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test' } }

                New-JIMSyncRule -Name 'Test' -ConnectedSystemId 1 -ConnectedSystemObjectTypeId 1 -MetaverseObjectTypeId 1 -Direction Export -OutboundOutOfScopeAction LeaveValues -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Body.outboundOutOfScopeAction -eq 'LeaveValues'
                }
            }
        }

        It 'Sends inboundOutOfScopeAction in the POST body when -InboundOutOfScopeAction is specified' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test' } }

                New-JIMSyncRule -Name 'Test' -ConnectedSystemId 1 -ConnectedSystemObjectTypeId 1 -MetaverseObjectTypeId 1 -Direction Import -InboundOutOfScopeAction RemainJoined -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Body.inboundOutOfScopeAction -eq 'RemainJoined'
                }
            }
        }

        It 'Omits both Out-of-Scope Actions from the POST body when neither is specified' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test' } }

                New-JIMSyncRule -Name 'Test' -ConnectedSystemId 1 -ConnectedSystemObjectTypeId 1 -MetaverseObjectTypeId 1 -Direction Export -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    -not $Body.ContainsKey('outboundOutOfScopeAction') -and -not $Body.ContainsKey('inboundOutOfScopeAction')
                }
            }
        }

        It 'Omits outboundDeprovisionAction from the POST body when not specified' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test' } }

                New-JIMSyncRule -Name 'Test' -ConnectedSystemId 1 -ConnectedSystemObjectTypeId 1 -MetaverseObjectTypeId 1 -Direction Export -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    -not $Body.ContainsKey('outboundDeprovisionAction')
                }
            }
        }

        It 'Sends description in the POST body when -Description is specified' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test' } }

                New-JIMSyncRule -Name 'Test' -ConnectedSystemId 1 -ConnectedSystemObjectTypeId 1 -MetaverseObjectTypeId 1 -Direction Import -Description 'Imports users from the HR system' -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Body.description -eq 'Imports users from the HR system'
                }
            }
        }

        It 'Omits description from the POST body when -Description is not specified' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test' } }

                New-JIMSyncRule -Name 'Test' -ConnectedSystemId 1 -ConnectedSystemObjectTypeId 1 -MetaverseObjectTypeId 1 -Direction Import -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    -not $Body.ContainsKey('description')
                }
            }
        }
    }

    Context 'Save warnings' {

        It 'Writes each save warning the create returned, as Set-JIMSyncRule does' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $brokenFlow = "The expression for 'Display Name' reads cs[""surname""], which is not an attribute of 'user', so it never has a value."
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test'; Warnings = @($brokenFlow) } }

                New-JIMSyncRule -Name 'Test' -ConnectedSystemId 1 -ConnectedSystemObjectTypeId 1 -MetaverseObjectTypeId 1 -Direction Import -Confirm:$false `
                    -WarningVariable saveWarnings -WarningAction SilentlyContinue | Out-Null

                $saveWarnings | Should -HaveCount 1
                $saveWarnings[0].Message | Should -Be $brokenFlow
            }
        }
    }

    Context 'Deletion source warning (#1256)' {

        It 'Surfaces the deletion source warning the API attaches as a warning' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test'; deletionSourceWarning = 'Partner Portal will project Person objects it can never delete.' } }

                New-JIMSyncRule -Name 'Test' -ConnectedSystemId 1 -ConnectedSystemObjectTypeId 1 -MetaverseObjectTypeId 1 -Direction Import -ProjectToMetaverse -Confirm:$false `
                    -WarningVariable sourceWarnings -WarningAction SilentlyContinue | Out-Null

                $sourceWarnings | Should -HaveCount 1
                $sourceWarnings[0].Message | Should -Match 'Partner Portal'
            }
        }

        It 'Emits no warning when the API attaches no deletion source warning' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test'; deletionSourceWarning = $null } }

                New-JIMSyncRule -Name 'Test' -ConnectedSystemId 1 -ConnectedSystemObjectTypeId 1 -MetaverseObjectTypeId 1 -Direction Import -ProjectToMetaverse -Confirm:$false `
                    -WarningVariable sourceWarnings -WarningAction SilentlyContinue | Out-Null

                $sourceWarnings | Should -BeNullOrEmpty
            }
        }
    }

    Context 'Requires Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should throw when not connected' {
            { New-JIMSyncRule -Name "Test" -ConnectedSystemId 1 -ConnectedSystemObjectTypeId 1 -MetaverseObjectTypeId 1 -Direction Import -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Help Documentation' {

        BeforeAll {
            $help = Get-Help New-JIMSyncRule -Full
        }

        It 'Should have a synopsis' {
            $help.Synopsis | Should -Not -BeNullOrEmpty
        }

        It 'Should have examples' {
            $help.Examples.Example.Count | Should -BeGreaterThan 0
        }
    }
}

Describe 'Set-JIMSyncRule' {

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Set-JIMSyncRule
        }

        It 'Should have a mandatory Id parameter' {
            $param = $command.Parameters['Id']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory } | Should -Not -BeNullOrEmpty
        }

        It 'Should have an optional Description parameter' {
            $param = $command.Parameters['Description']
            $param | Should -Not -BeNullOrEmpty
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory } | Should -BeNullOrEmpty
        }

        It 'Should have Enable switch parameter' {
            $command.Parameters['Enable'].SwitchParameter | Should -BeTrue
        }

        It 'Should have Disable switch parameter' {
            $command.Parameters['Disable'].SwitchParameter | Should -BeTrue
        }

        It 'Should have a PassThru switch parameter' {
            $command.Parameters['PassThru'].SwitchParameter | Should -BeTrue
        }

        It 'Should support ShouldProcess' {
            $command.Parameters['WhatIf'] | Should -Not -BeNullOrEmpty
        }
    }

    Context 'Request body composition' {

        It 'Sends outboundOutOfScopeAction in the PUT body when -OutboundOutOfScopeAction is specified' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test' } }

                Set-JIMSyncRule -Id 1 -OutboundOutOfScopeAction RecallValues -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Body.outboundOutOfScopeAction -eq 'RecallValues'
                }
            }
        }

        It 'Sends description in the PUT body when -Description is specified' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test' } }

                Set-JIMSyncRule -Id 1 -Description 'Imports users from the HR system' -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Body.description -eq 'Imports users from the HR system'
                }
            }
        }

        It 'Sends an empty description in the PUT body when -Description is $null (clears the value)' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test' } }

                # the binder coerces $null to '' for [string] parameters, so this and -Description ''
                # are equivalent; $null is the documented convention for clearing
                Set-JIMSyncRule -Id 1 -Description $null -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Body.ContainsKey('description') -and $Body.description -eq ''
                }
            }
        }

        It 'Sends an empty description in the PUT body when -Description is an explicit empty string' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test' } }

                Set-JIMSyncRule -Id 1 -Description '' -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Body.ContainsKey('description') -and $Body.description -eq ''
                }
            }
        }

        It 'Omits description from the PUT body when -Description is not specified' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test' } }

                Set-JIMSyncRule -Id 1 -Name 'Updated Name' -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    -not $Body.ContainsKey('description')
                }
            }
        }
    }

    Context 'Deletion source warning (#1256)' {

        It 'Surfaces the deletion source warning the API attaches as a warning' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test'; deletionSourceWarning = 'Partner Portal will project Person objects it can never delete.' } }

                Set-JIMSyncRule -Id 1 -Name 'Test' -Confirm:$false `
                    -WarningVariable sourceWarnings -WarningAction SilentlyContinue | Out-Null

                $sourceWarnings | Should -HaveCount 1
                $sourceWarnings[0].Message | Should -Match 'Partner Portal'
            }
        }

        It 'Emits no warning when the API attaches no deletion source warning' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test'; deletionSourceWarning = $null } }

                Set-JIMSyncRule -Id 1 -Name 'Test' -Confirm:$false `
                    -WarningVariable sourceWarnings -WarningAction SilentlyContinue | Out-Null

                $sourceWarnings | Should -BeNullOrEmpty
            }
        }
    }

    Context 'Requires Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should throw when not connected' {
            { Set-JIMSyncRule -Id 1 -Name "Test" -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Help Documentation' {

        BeforeAll {
            $help = Get-Help Set-JIMSyncRule -Full
        }

        It 'Should have a synopsis' {
            $help.Synopsis | Should -Not -BeNullOrEmpty
        }

        It 'Should have examples' {
            $help.Examples.Example.Count | Should -BeGreaterThan 0
        }
    }

    Context 'Save warnings (#2055 Phase 3)' {

        It 'Writes each save warning, so disabling a rule with a broken Attribute Flow says what is broken' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $brokenFlow = "The expression for 'Display Name' reads cs[""surname""], which is not an attribute of 'user', so it never has a value."
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 5; name = 'Users'; Warnings = @($brokenFlow) } }

                Set-JIMSyncRule -Id 5 -Disable -Confirm:$false -WarningVariable saveWarnings -WarningAction SilentlyContinue | Out-Null

                $saveWarnings | Should -HaveCount 1
                $saveWarnings[0].Message | Should -Be $brokenFlow
            }
        }

        It 'Writes the warning for a Connector-defined Attribute flowed alongside the attribute it is realised through (#2756)' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $overlap = "'Exchange Alias' is defined by the JIM LDAP Connector and written to the Connected System through 'mailNickname', which this rule also flows, from a different source. Each export may overwrite the other's value. Flow one of them, or give both the same source."
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 5; name = 'AD Accounts'; Warnings = @($overlap) } }

                $result = Set-JIMSyncRule -Id 5 -Description 'Directory accounts' -PassThru -Confirm:$false -WarningVariable saveWarnings -WarningAction SilentlyContinue

                $result.id | Should -Be 5 -Because 'the save went ahead: a warning, never a refusal'
                $saveWarnings | Should -HaveCount 1
                $saveWarnings[0].Message | Should -Be $overlap
            }
        }
    }
}

Describe 'Remove-JIMSyncRule' {

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Remove-JIMSyncRule
        }

        It 'Should support ShouldProcess' {
            $command.Parameters['WhatIf'] | Should -Not -BeNullOrEmpty
            $command.Parameters['Confirm'] | Should -Not -BeNullOrEmpty
        }

        It 'Should have a Force switch parameter' {
            $command.Parameters['Force'].SwitchParameter | Should -BeTrue
        }

        It 'Should have a PassThru switch parameter' {
            $command.Parameters['PassThru'].SwitchParameter | Should -BeTrue
        }

        It 'Should have Id parameter that accepts pipeline by property name' {
            $param = $command.Parameters['Id']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.ValueFromPipelineByPropertyName } | Should -Not -BeNullOrEmpty
        }

        It 'Should have InputObject parameter that accepts pipeline input' {
            $param = $command.Parameters['InputObject']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.ValueFromPipeline } | Should -Not -BeNullOrEmpty
        }

        It 'Should have a KeepContributedValues switch parameter' {
            $command.Parameters['KeepContributedValues'].SwitchParameter | Should -BeTrue
        }

        It 'Should have a Wait switch parameter' {
            $command.Parameters['Wait'].SwitchParameter | Should -BeTrue
        }

        It 'Should have a Timeout parameter constrained to positive seconds' {
            $param = $command.Parameters['Timeout']
            $param.ParameterType | Should -Be ([int])
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateRangeAttribute] -and $_.MinRange -eq 1 } | Should -Not -BeNullOrEmpty
        }
    }

    Context 'Contributed-values recall choice (#1537)' {

        It 'Sends keepContributedValues=true on the DELETE when -KeepContributedValues is supplied' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') { return }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                Remove-JIMSyncRule -Id 1 -Force -KeepContributedValues

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'DELETE' -and $Endpoint -match 'keepContributedValues=true'
                }
            }
        }

        It 'Omits keepContributedValues from the DELETE when the switch is not supplied' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') { return }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                Remove-JIMSyncRule -Id 1 -Force

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'DELETE' -and $Endpoint -notmatch 'keepContributedValues'
                }
            }
        }

        It 'Sends previewActivityId, with the keep choice and the reason, in one query string' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $previewActivityId = [guid]::NewGuid()
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') { return }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                Remove-JIMSyncRule -Id 1 -Force -KeepContributedValues -ChangeReason 'Decommissioned' -PreviewActivityId $previewActivityId

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'DELETE' -and
                    $Endpoint -match 'keepContributedValues=true' -and
                    $Endpoint -match 'changeReason=Decommissioned' -and
                    $Endpoint -match "previewActivityId=$previewActivityId" -and
                    @($Endpoint -split '\?').Count -eq 2
                }
            }
        }

        It 'Omits previewActivityId when no preview was run' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') { return }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                Remove-JIMSyncRule -Id 1 -Force

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'DELETE' -and $Endpoint -notmatch 'previewActivityId'
                }
            }
        }

        It 'Refuses a preview id that is not a GUID before deleting anything' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { }

                { Remove-JIMSyncRule -Id 1 -PreviewActivityId 'last-week' -Force -ErrorAction Stop } |
                    Should -Throw -ErrorId 'ParameterArgumentTransformationError,Remove-JIMSyncRule'
                Should -Invoke Invoke-JIMApi -Times 0 -Exactly
            }
        }

        It 'Writes the warnings an immediate deletion returns, such as the preview being out of date' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $outOfDate = 'The preview was out of date (Run Profile ran after it started).'
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') {
                        return [PSCustomObject]@{ affectedValueCount = 0; affectedObjectCount = 0; dependentDerivedFlows = @(); warnings = @($outOfDate) }
                    }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                Remove-JIMSyncRule -Id 1 -KeepContributedValues -PreviewActivityId ([guid]::NewGuid()) -Force -WarningVariable written -WarningAction SilentlyContinue | Out-Null

                @($written | ForEach-Object { "$_" }) | Should -Contain $outOfDate
            }
        }

        It 'Writes the warnings a queued recall returns, and still returns the tracking object' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $outOfDate = 'The preview was out of date (Run Profile ran after it started).'
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') {
                        return [PSCustomObject]@{ activityId = [guid]::NewGuid(); affectedValueCount = 3; affectedObjectCount = 2; dependentDerivedFlows = @(); warnings = @($outOfDate) }
                    }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                $result = Remove-JIMSyncRule -Id 1 -PreviewActivityId ([guid]::NewGuid()) -Force -WarningVariable written -WarningAction SilentlyContinue

                @($written | ForEach-Object { "$_" }) | Should -Contain $outOfDate
                $result.ActivityId | Should -Not -BeNullOrEmpty
            }
        }

        It 'Combines keepContributedValues and changeReason into one query string' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') { return }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                Remove-JIMSyncRule -Id 1 -Force -KeepContributedValues -ChangeReason 'Decommissioned (CHG0123)'

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'DELETE' -and
                    $Endpoint -match 'keepContributedValues=true' -and
                    $Endpoint -match 'changeReason=' -and
                    @($Endpoint -split '\?').Count -eq 2
                }
            }
        }

        It 'Consults the contributed-values summary before the confirmation' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') { return }
                    if ($Endpoint -match 'contributed-values-summary') {
                        return [PSCustomObject]@{ Attributes = @(); TotalValues = 0; TotalObjects = 0 }
                    }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                Remove-JIMSyncRule -Id 1 -Confirm:$false

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -match 'sync-rules/1/contributed-values-summary'
                }
            }
        }

        It 'Skips the summary lookup when -Force suppresses the confirmation' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') { return }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                Remove-JIMSyncRule -Id 1 -Force

                Should -Invoke Invoke-JIMApi -Times 0 -Exactly -ParameterFilter {
                    $Endpoint -match 'contributed-values-summary'
                }
            }
        }

        It 'Feeds the summary and the recall choice into the confirmation impact text' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') { return }
                    if ($Endpoint -match 'contributed-values-summary') {
                        return [PSCustomObject]@{
                            Attributes   = @([PSCustomObject]@{ AttributeId = 1; AttributeName = 'Display Name'; ValueCount = 3; ObjectCount = 3 })
                            TotalValues  = 3
                            TotalObjects = 3
                        }
                    }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }
                Mock Get-JIMContributedValuesImpactText { 'IMPACT SENTENCE' }

                Remove-JIMSyncRule -Id 1 -Confirm:$false

                Should -Invoke Get-JIMContributedValuesImpactText -Times 1 -Exactly -ParameterFilter {
                    $Summary.TotalValues -eq 3 -and -not $KeepContributedValues
                }
            }
        }

        It 'Tells the impact text the values will be kept when -KeepContributedValues is supplied' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') { return }
                    if ($Endpoint -match 'contributed-values-summary') {
                        return [PSCustomObject]@{
                            Attributes   = @([PSCustomObject]@{ AttributeId = 1; AttributeName = 'Display Name'; ValueCount = 3; ObjectCount = 3 })
                            TotalValues  = 3
                            TotalObjects = 3
                        }
                    }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }
                Mock Get-JIMContributedValuesImpactText { 'IMPACT SENTENCE' }

                Remove-JIMSyncRule -Id 1 -KeepContributedValues -Confirm:$false

                Should -Invoke Get-JIMContributedValuesImpactText -Times 1 -Exactly -ParameterFilter {
                    $KeepContributedValues -eq $true
                }
            }
        }

        It 'Emits the recall tracking object when the deletion queues a recall (202)' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $activityId = [guid]'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') {
                        return [PSCustomObject]@{
                            ActivityId          = [guid]'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'
                            RecallActivityId    = [guid]'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'
                            AffectedValueCount  = 3204
                            AffectedObjectCount = 1204
                        }
                    }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                $result = Remove-JIMSyncRule -Id 1 -Force

                $result | Should -Not -BeNullOrEmpty
                $result.ActivityId | Should -Be $activityId
                $result.RecallActivityId | Should -Be $activityId
                $result.AffectedValueCount | Should -Be 3204
                $result.AffectedObjectCount | Should -Be 1204
            }
        }

        It 'Tracks the deletion by ActivityId alone, without the deprecated RecallActivityId' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') {
                        return [PSCustomObject]@{ ActivityId = [guid]'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'; AffectedValueCount = 1; AffectedObjectCount = 1 }
                    }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                $result = Remove-JIMSyncRule -Id 1 -Force

                $result.ActivityId | Should -Be ([guid]'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee')
            }
        }

        It 'Emits nothing when the deletion completes immediately (204)' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') { return }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                $result = Remove-JIMSyncRule -Id 1 -Force

                $result | Should -BeNullOrEmpty
            }
        }

        It 'Waits for the contributed-values recall to complete when -Wait is supplied' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:progressCalls = 0
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') {
                        return [PSCustomObject]@{
                            ActivityId          = [guid]'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'
                            RecallActivityId    = [guid]'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'
                            AffectedValueCount  = 3
                            AffectedObjectCount = 3
                        }
                    }
                    if ($Endpoint -match 'activities/.+/progress') {
                        $script:progressCalls++
                        if ($script:progressCalls -lt 2) { return [PSCustomObject]@{ status = 'Running' } }
                        return [PSCustomObject]@{ status = 'Complete' }
                    }
                    if ($script:progressCalls -ge 2) {
                        # The rule is gone once the recall has finished; the cmdlet confirms that.
                        throw 'Not found'
                    }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                Remove-JIMSyncRule -Id 1 -Force -Wait

                $script:progressCalls | Should -BeGreaterOrEqual 2
            }
        }

        It 'Does not poll the recall Activity when -Wait is not supplied' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') {
                        return [PSCustomObject]@{
                            ActivityId          = [guid]'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'
                            RecallActivityId    = [guid]'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'
                            AffectedValueCount  = 3
                            AffectedObjectCount = 3
                        }
                    }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                Remove-JIMSyncRule -Id 1 -Force

                Should -Invoke Invoke-JIMApi -Times 0 -Exactly -ParameterFilter { $Endpoint -match 'progress' }
            }
        }

        It 'Reports an error when the recall Activity ends in failure under -Wait' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') {
                        return [PSCustomObject]@{
                            ActivityId          = [guid]'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'
                            RecallActivityId    = [guid]'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'
                            AffectedValueCount  = 3
                            AffectedObjectCount = 3
                        }
                    }
                    if ($Endpoint -match 'activities/.+/progress') { return [PSCustomObject]@{ status = 'FailedWithError' } }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                { Remove-JIMSyncRule -Id 1 -Force -Wait -ErrorAction Stop } | Should -Throw '*FailedWithError*'
            }
        }

        It 'Reports an error when the rule survives a completed recall under -Wait' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') {
                        return [PSCustomObject]@{
                            ActivityId          = [guid]'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'
                            RecallActivityId    = [guid]'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee'
                            AffectedValueCount  = 3
                            AffectedObjectCount = 3
                        }
                    }
                    if ($Endpoint -match 'activities/.+/progress') { return [PSCustomObject]@{ status = 'Complete' } }
                    # The rule is still readable after the recall said it was done.
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                { Remove-JIMSyncRule -Id 1 -Force -Wait -ErrorAction Stop } | Should -Throw '*still present*'
            }
        }

        It 'Does not wait when the deletion completed immediately and queued no recall' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    if ($Method -eq 'DELETE') { return }
                    [PSCustomObject]@{ id = 1; name = 'HR Import' }
                }

                Remove-JIMSyncRule -Id 1 -Force -Wait

                Should -Invoke Invoke-JIMApi -Times 0 -Exactly -ParameterFilter { $Endpoint -match 'progress' }
            }
        }
    }

    Context 'Requires Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should throw when not connected' {
            { Remove-JIMSyncRule -Id 1 -Force -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Help Documentation' {

        BeforeAll {
            $help = Get-Help Remove-JIMSyncRule -Full
        }

        It 'Should have a synopsis' {
            $help.Synopsis | Should -Not -BeNullOrEmpty
        }

        It 'Should have examples' {
            $help.Examples.Example.Count | Should -BeGreaterThan 0
        }
    }
}
