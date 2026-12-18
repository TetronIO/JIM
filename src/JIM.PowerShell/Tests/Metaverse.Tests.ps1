# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for Metaverse cmdlets.
#>

BeforeAll {
    $ModulePath = Join-Path $PSScriptRoot '..' 'JIM.psd1'
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
    Import-Module $ModulePath -Force
}

AfterAll {
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
}

Describe 'Get-JIMMetaverseObject' {

    Context 'Parameter Sets' {

        BeforeAll {
            $command = Get-Command Get-JIMMetaverseObject
        }

        It 'Should have a List parameter set as default' {
            $command.DefaultParameterSet | Should -Be 'List'
        }

        It 'Should have a ById parameter set' {
            $command.ParameterSets.Name | Should -Contain 'ById'
        }

        It 'Should have a ListAll parameter set' {
            $command.ParameterSets.Name | Should -Contain 'ListAll'
        }
    }

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Get-JIMMetaverseObject
        }

        It 'Should have Id parameter that accepts GUID' {
            $param = $command.Parameters['Id']
            $param.ParameterType.Name | Should -Be 'Guid'
        }

        It 'Should have Id parameter that accepts pipeline by property name' {
            $param = $command.Parameters['Id']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.ValueFromPipelineByPropertyName } | Should -Not -BeNullOrEmpty
        }

        It 'Should have ObjectTypeId parameter' {
            $command.Parameters['ObjectTypeId'] | Should -Not -BeNullOrEmpty
        }

        It 'Should have ObjectTypeName parameter' {
            $command.Parameters['ObjectTypeName'] | Should -Not -BeNullOrEmpty
        }

        It 'Should have ObjectTypeName parameter with validation' {
            $param = $command.Parameters['ObjectTypeName']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateNotNullOrEmptyAttribute] } | Should -Not -BeNullOrEmpty
        }

        It 'Should have Search parameter that supports wildcards' {
            $param = $command.Parameters['Search']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.SupportsWildcardsAttribute] } | Should -Not -BeNullOrEmpty
        }

        It 'Should have Attributes parameter as string array' {
            $param = $command.Parameters['Attributes']
            $param.ParameterType.Name | Should -Be 'String[]'
        }

        It 'Should have Page parameter with validation' {
            $param = $command.Parameters['Page']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateRangeAttribute] } | Should -Not -BeNullOrEmpty
        }

        It 'Should have PageSize parameter with validation' {
            $param = $command.Parameters['PageSize']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateRangeAttribute] } | Should -Not -BeNullOrEmpty
        }

        It 'Should have PageSize max of 100' {
            $param = $command.Parameters['PageSize']
            $rangeAttr = $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateRangeAttribute] }
            $rangeAttr.MaxRange | Should -Be 100
        }

        It 'Should have All switch parameter' {
            $param = $command.Parameters['All']
            $param | Should -Not -BeNullOrEmpty
            $param.SwitchParameter | Should -BeTrue
        }

        It 'Should have All parameter in ListAll parameter set' {
            $param = $command.Parameters['All']
            $paramAttr = $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.ParameterSetName -eq 'ListAll' }
            $paramAttr | Should -Not -BeNullOrEmpty
            $paramAttr.Mandatory | Should -BeTrue
        }

        It 'Should not allow Page and All together' {
            $pageParam = $command.Parameters['Page']
            $pageParamSets = $pageParam.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] } | ForEach-Object { $_.ParameterSetName }
            $pageParamSets | Should -Not -Contain 'ListAll'
        }
    }

    Context 'Requires Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should throw when not connected' {
            { Get-JIMMetaverseObject -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Help Documentation' {

        BeforeAll {
            $help = Get-Help Get-JIMMetaverseObject -Full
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

    Context 'Pagination safety (-All bounding)' {

        It 'Should expose a Force switch in the ListAll parameter set' {
            $param = (Get-Command Get-JIMMetaverseObject).Parameters['Force']
            $param | Should -Not -BeNullOrEmpty
            $param.SwitchParameter | Should -BeTrue
            $paramAttr = $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.ParameterSetName -eq 'ListAll' }
            $paramAttr | Should -Not -BeNullOrEmpty
        }

        It '-All stops at the page cap and warns when the cap is reached without -Force' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $original = $script:JIMMaxAllPages
                try {
                    $script:JIMMaxAllPages = 3
                    # Always report another page so, without a cap, this would page forever.
                    Mock Invoke-JIMApi { [PSCustomObject]@{ items = @([PSCustomObject]@{ id = [guid]::NewGuid() }); hasNextPage = $true; totalPages = 999999; totalCount = 100 } }

                    Get-JIMMetaverseObject -All -WarningVariable warnings -WarningAction SilentlyContinue | Out-Null

                    Should -Invoke Invoke-JIMApi -Times 3 -Exactly
                    ($warnings -join ' ') | Should -Match 'stopped after 3 pages'
                    ($warnings -join ' ') | Should -Match '-Force'
                }
                finally {
                    $script:JIMMaxAllPages = $original
                }
            }
        }

        It '-Force overrides the page cap and fetches every page' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $original = $script:JIMMaxAllPages
                try {
                    $script:JIMMaxAllPages = 2
                    $script:allPollCount = 0
                    # Five pages of data; the cap is 2, so only -Force should reach page 5.
                    Mock Invoke-JIMApi {
                        $script:allPollCount++
                        [PSCustomObject]@{ items = @([PSCustomObject]@{ id = [guid]::NewGuid() }); hasNextPage = ($script:allPollCount -lt 5); totalPages = 5; totalCount = 100 }
                    }

                    Get-JIMMetaverseObject -All -Force -WarningVariable warnings -WarningAction SilentlyContinue | Out-Null

                    Should -Invoke Invoke-JIMApi -Times 5 -Exactly
                    ($warnings -join ' ') | Should -Not -Match 'stopped after'
                }
                finally {
                    $script:JIMMaxAllPages = $original
                }
            }
        }

        It '-All warns up front when the result set is large' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                # Single page, but a large totalCount should trigger the up-front warning.
                Mock Invoke-JIMApi { [PSCustomObject]@{ items = @(); hasNextPage = $false; totalPages = 500; totalCount = 50000 } }

                Get-JIMMetaverseObject -All -WarningVariable warnings -WarningAction SilentlyContinue | Out-Null

                ($warnings -join ' ') | Should -Match 'large result set'
            }
        }
    }
}

Describe 'Search-JIMMetaverseObject' {

    Context 'Endpoint routing' {

        It 'Forwards HasAttribute as a hasAttribute query parameter' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ items = @(); hasNextPage = $false; totalPages = 1 } }

                Search-JIMMetaverseObject -PredefinedSearchUri "users" -HasAttribute "costCentre" | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -like '*hasAttribute=costCentre*'
                }
            }
        }
    }
}

Describe 'Get-JIMMetaverseObjectType' {

    Context 'Parameter Sets' {

        BeforeAll {
            $command = Get-Command Get-JIMMetaverseObjectType
        }

        It 'Should have a List parameter set as default' {
            $command.DefaultParameterSet | Should -Be 'List'
        }

        It 'Should have a ById parameter set' {
            $command.ParameterSets.Name | Should -Contain 'ById'
        }

        It 'Should have a ByName parameter set' {
            $command.ParameterSets.Name | Should -Contain 'ByName'
        }
    }

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Get-JIMMetaverseObjectType
        }

        It 'Should have Id parameter' {
            $command.Parameters['Id'] | Should -Not -BeNullOrEmpty
        }

        It 'Should have Name parameter' {
            $command.Parameters['Name'] | Should -Not -BeNullOrEmpty
        }

        It 'Should have Name parameter with validation' {
            $param = $command.Parameters['Name']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateNotNullOrEmptyAttribute] } | Should -Not -BeNullOrEmpty
        }

        It 'Should have IncludeChildObjects switch parameter' {
            $command.Parameters['IncludeChildObjects'].SwitchParameter | Should -BeTrue
        }
    }

    Context 'Requires Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should throw when not connected' {
            { Get-JIMMetaverseObjectType -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Help Documentation' {

        BeforeAll {
            $help = Get-Help Get-JIMMetaverseObjectType -Full
        }

        It 'Should have a synopsis' {
            $help.Synopsis | Should -Not -BeNullOrEmpty
        }

        It 'Should have examples' {
            $help.Examples.Example.Count | Should -BeGreaterThan 0
        }
    }
}

Describe 'Get-JIMMetaverseAttribute' {

    Context 'Parameter Sets' {

        BeforeAll {
            $command = Get-Command Get-JIMMetaverseAttribute
        }

        It 'Should have a List parameter set as default' {
            $command.DefaultParameterSet | Should -Be 'List'
        }

        It 'Should have a ById parameter set' {
            $command.ParameterSets.Name | Should -Contain 'ById'
        }

        It 'Should have a ByName parameter set' {
            $command.ParameterSets.Name | Should -Contain 'ByName'
        }
    }

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Get-JIMMetaverseAttribute
        }

        It 'Should have Id parameter' {
            $command.Parameters['Id'] | Should -Not -BeNullOrEmpty
        }

        It 'Should have Name parameter' {
            $command.Parameters['Name'] | Should -Not -BeNullOrEmpty
        }

        It 'Should have Name parameter with validation' {
            $param = $command.Parameters['Name']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateNotNullOrEmptyAttribute] } | Should -Not -BeNullOrEmpty
        }

        It 'Should have Id parameter that accepts pipeline by property name' {
            $param = $command.Parameters['Id']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.ValueFromPipelineByPropertyName } | Should -Not -BeNullOrEmpty
        }
    }

    Context 'Requires Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should throw when not connected' {
            { Get-JIMMetaverseAttribute -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Help Documentation' {

        BeforeAll {
            $help = Get-Help Get-JIMMetaverseAttribute -Full
        }

        It 'Should have a synopsis' {
            $help.Synopsis | Should -Not -BeNullOrEmpty
        }

        It 'Should have examples' {
            $help.Examples.Example.Count | Should -BeGreaterThan 0
        }
    }
}

Describe 'Get-JIMMetaverseAttributePriority' {

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Get-JIMMetaverseAttributePriority
        }

        It 'Should have a mandatory AttributeId parameter' {
            $param = $command.Parameters['AttributeId']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory } | Should -Not -BeNullOrEmpty
        }

        It 'Should have a mandatory ObjectTypeId parameter' {
            $param = $command.Parameters['ObjectTypeId']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory } | Should -Not -BeNullOrEmpty
        }
    }

    Context 'Requires Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should throw when not connected' {
            { Get-JIMMetaverseAttributePriority -AttributeId 1 -ObjectTypeId 1 -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Help Documentation' {

        BeforeAll {
            $help = Get-Help Get-JIMMetaverseAttributePriority -Full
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

Describe 'Set-JIMMetaverseAttributePriority' {

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Set-JIMMetaverseAttributePriority
        }

        It 'Should have a mandatory MappingId array parameter' {
            $param = $command.Parameters['MappingId']
            $param.ParameterType.Name | Should -Be 'Int32[]'
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory } | Should -Not -BeNullOrEmpty
        }

        It 'Should have PassThru switch parameter' {
            $command.Parameters['PassThru'].SwitchParameter | Should -BeTrue
        }

        It 'Should support ShouldProcess' {
            $command.Parameters['WhatIf'] | Should -Not -BeNullOrEmpty
            $command.Parameters['Confirm'] | Should -Not -BeNullOrEmpty
        }
    }

    Context 'Requires Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should throw when not connected' {
            { Set-JIMMetaverseAttributePriority -AttributeId 1 -ObjectTypeId 1 -MappingId 1, 2 -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Awaiting synchronisation' {

        It 'Should hand the response''s AwaitingSynchronisation to the warning, with or without -PassThru' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:PriorityAwaiting = @([PSCustomObject]@{ ConnectedSystemName = 'HR'; ObjectTypeName = 'user'; ObjectCount = 3; EstimatedDuration = $null })
                Mock Invoke-JIMApi { [PSCustomObject]@{ Contributors = @(); AwaitingSynchronisation = $script:PriorityAwaiting } }
                Mock Write-JIMAwaitingSynchronisationWarning { }

                Set-JIMMetaverseAttributePriority -AttributeId 12 -ObjectTypeId 1 -MappingId 45, 12 -Confirm:$false | Out-Null

                Should -Invoke Write-JIMAwaitingSynchronisationWarning -Times 1 -Exactly -ParameterFilter {
                    @($AwaitingSynchronisation).Count -eq 1 -and $AwaitingSynchronisation[0].ObjectTypeName -eq 'user'
                }
            }
        }

        It 'Should not warn when -WhatIf makes no change' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { }
                Mock Write-JIMAwaitingSynchronisationWarning { }

                Set-JIMMetaverseAttributePriority -AttributeId 12 -ObjectTypeId 1 -MappingId 45, 12 -WhatIf

                Should -Invoke Invoke-JIMApi -Times 0 -Exactly
                Should -Invoke Write-JIMAwaitingSynchronisationWarning -Times 0 -Exactly
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll {
            $help = Get-Help Set-JIMMetaverseAttributePriority -Full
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

Describe 'Move-JIMMetaverseAttributePriority' {

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Move-JIMMetaverseAttributePriority
        }

        It 'Should have a mandatory MappingId parameter' {
            $param = $command.Parameters['MappingId']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory } | Should -Not -BeNullOrEmpty
        }

        It 'Should have a mandatory Position parameter' {
            $param = $command.Parameters['Position']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory } | Should -Not -BeNullOrEmpty
        }

        It 'Should have NullIsValue as a switch parameter' {
            $command.Parameters['NullIsValue'].SwitchParameter | Should -BeTrue
        }

        It 'Should support ShouldProcess' {
            $command.Parameters['WhatIf'] | Should -Not -BeNullOrEmpty
            $command.Parameters['Confirm'] | Should -Not -BeNullOrEmpty
        }
    }

    Context 'Requires Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should throw when not connected' {
            { Move-JIMMetaverseAttributePriority -AttributeId 1 -ObjectTypeId 1 -MappingId 1 -Position 1 -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Awaiting synchronisation' {

        It 'Should hand the response''s AwaitingSynchronisation to the warning, with or without -PassThru' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:PriorityAwaiting = @([PSCustomObject]@{ ConnectedSystemName = 'HR'; ObjectTypeName = 'user'; ObjectCount = 3; EstimatedDuration = $null })
                Mock Invoke-JIMApi { [PSCustomObject]@{ Contributors = @(); AwaitingSynchronisation = $script:PriorityAwaiting } }
                Mock Write-JIMAwaitingSynchronisationWarning { }

                Move-JIMMetaverseAttributePriority -AttributeId 12 -ObjectTypeId 1 -MappingId 78 -Position 1 -Confirm:$false | Out-Null

                Should -Invoke Write-JIMAwaitingSynchronisationWarning -Times 1 -Exactly -ParameterFilter {
                    @($AwaitingSynchronisation).Count -eq 1 -and $AwaitingSynchronisation[0].ObjectTypeName -eq 'user'
                }
            }
        }

        It 'Should not warn when -WhatIf makes no change' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { }
                Mock Write-JIMAwaitingSynchronisationWarning { }

                Move-JIMMetaverseAttributePriority -AttributeId 12 -ObjectTypeId 1 -MappingId 78 -Position 1 -WhatIf

                Should -Invoke Invoke-JIMApi -Times 0 -Exactly
                Should -Invoke Write-JIMAwaitingSynchronisationWarning -Times 0 -Exactly
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll {
            $help = Get-Help Move-JIMMetaverseAttributePriority -Full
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

Describe 'New-JIMMetaverseAttribute' {

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command New-JIMMetaverseAttribute
        }

        It 'Should have a Type parameter whose ValidateSet includes Decimal after LongNumber' {
            $set = $command.Parameters['Type'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
            $set.ValidValues | Should -Contain 'LongNumber'
            $set.ValidValues | Should -Contain 'Decimal'
        }
    }

    Context 'The Boolean rule' {

        It 'Sends a multi-valued Boolean as asked and surfaces the API''s refusal' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { throw 'JIM API error (400): A Boolean attribute holds one value, true or false, so it cannot be multi-valued.' }

                { New-JIMMetaverseAttribute -Name 'isContractor' -Type Boolean -AttributePlurality MultiValued -Confirm:$false -ErrorAction Stop } |
                    Should -Throw '*cannot be multi-valued*'

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'POST' -and $Body.type -eq 'Boolean' -and $Body.attributePlurality -eq 'MultiValued'
                }
            }
        }

        It 'Creates a single-valued Boolean by default' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 7 } }

                New-JIMMetaverseAttribute -Name 'isContractor' -Type Boolean -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'POST' -and $Body.type -eq 'Boolean' -and $Body.attributePlurality -eq 'SingleValued'
                }
            }
        }
    }
}

Describe 'Set-JIMMetaverseAttribute' {

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Set-JIMMetaverseAttribute
        }

        It 'Should have a Type parameter whose ValidateSet includes Decimal after LongNumber' {
            $set = $command.Parameters['Type'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
            $set.ValidValues | Should -Contain 'LongNumber'
            $set.ValidValues | Should -Contain 'Decimal'
        }

        It 'Should have a RenderingHint parameter with the expected values' {
            $set = $command.Parameters['RenderingHint'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
            $set.ValidValues | Should -Contain 'Default'
            $set.ValidValues | Should -Contain 'Table'
            $set.ValidValues | Should -Contain 'ChipSet'
            $set.ValidValues | Should -Contain 'List'
        }

        It 'Should no longer expose an ObjectTypeIds parameter (bindings are managed separately)' {
            $command.Parameters.Keys | Should -Not -Contain 'ObjectTypeIds'
        }

        It 'Should support ShouldProcess' {
            $command.Parameters['WhatIf'] | Should -Not -BeNullOrEmpty
            $command.Parameters['Confirm'] | Should -Not -BeNullOrEmpty
        }
    }

    Context 'Requires Connection' {

        BeforeEach { Disconnect-JIM }

        It 'Should throw when not connected' {
            { Set-JIMMetaverseAttribute -Id 1 -Name 'X' -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Leaving Accumulate (#3059)' {

        It 'Reads the impact under -WhatIf and states how many Metaverse Objects would lose values (#3059, PRD Scenario 7)' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -like '*contribution-mode-impact*' } -MockWith {
                    [PSCustomObject]@{ objectsLosingValues = 1200; valuesNoLongerSupplied = 3000; objectsKeepingOneContributor = 0; objectsGainingValues = 0; requiresConfirmation = $true }
                }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Account Audit Log'; contributionMode = 'Accumulate' } }

                # The What if line is written to the host, which Pester cannot read; the sentence it carries is the
                # helper's, tested below.
                Set-JIMMetaverseAttribute -Id 1 -ContributionMode Merge -Force -WhatIf

                Should -Invoke Invoke-JIMApi -Times 1 -ParameterFilter { $Endpoint -eq '/api/v1/metaverse/attributes/1/contribution-mode-impact?mode=Merge' }
                Should -Invoke Invoke-JIMApi -Times 0 -ParameterFilter { $Method -eq 'PATCH' }
                Get-JIMContributionModeImpactText -Impact ([PSCustomObject]@{ objectsLosingValues = 1200; valuesNoLongerSupplied = 3000 }) |
                    Should -Be "At their next synchronisation, at least 1,200 Metaverse Object(s) lose values (3,000 value(s) no contributor supplies any more)."
            }
        }

        It 'States the impact when refusing to leave Accumulate without -Force' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -like '*contribution-mode-impact*' } -MockWith {
                    [PSCustomObject]@{ objectsLosingValues = 1200; valuesNoLongerSupplied = 3000; objectsKeepingOneContributor = 0; objectsGainingValues = 0; requiresConfirmation = $true }
                }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Account Audit Log'; contributionMode = 'Accumulate' } }

                { Set-JIMMetaverseAttribute -Id 1 -ContributionMode Merge -Confirm:$false -ErrorAction Stop } | Should -Throw '*1,200 Metaverse Object(s) lose values*'
            }
        }

        It 'Refuses to leave Accumulate without -Force and sends nothing' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Account Audit Log'; contributionMode = 'Accumulate' } }

                { Set-JIMMetaverseAttribute -Id 1 -ContributionMode Priority -Confirm:$false -ErrorAction Stop } | Should -Throw '*-Force*'

                Should -Invoke Invoke-JIMApi -Times 0 -ParameterFilter { $Method -eq 'PATCH' }
            }
        }

        It 'Leaves Accumulate with -Force, confirming the removal to JIM' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Account Audit Log'; contributionMode = 'Accumulate' } }

                Set-JIMMetaverseAttribute -Id 1 -ContributionMode Priority -Force -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'PATCH' -and $Body.contributionMode -eq 'Priority' -and $Body.confirmLeavingAccumulate -eq $true
                }
            }
        }

        It 'Refuses to leave Accumulate for Merge without -Force' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Account Audit Log'; contributionMode = 'Accumulate' } }

                { Set-JIMMetaverseAttribute -Id 1 -ContributionMode Merge -Confirm:$false -ErrorAction Stop } | Should -Throw '*-Force*'

                Should -Invoke Invoke-JIMApi -Times 0 -ParameterFilter { $Method -eq 'PATCH' }
            }
        }

        It 'Moves from Merge to Accumulate without -Force, since nothing is removed' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Email Addresses'; contributionMode = 'Merge' } }

                Set-JIMMetaverseAttribute -Id 1 -ContributionMode Accumulate -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'PATCH' -and $Body.contributionMode -eq 'Accumulate' -and -not $Body.ContainsKey('confirmLeavingAccumulate')
                }
            }
        }

        It 'Does not confirm anything when the attribute is not in Accumulate' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Department'; contributionMode = 'Priority' } }

                Set-JIMMetaverseAttribute -Id 1 -ContributionMode Priority -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'PATCH' -and -not $Body.ContainsKey('confirmLeavingAccumulate')
                }
            }
        }

        It 'Does not preview a change under -WhatIf even with -Force' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Account Audit Log'; contributionMode = 'Accumulate' } }

                Set-JIMMetaverseAttribute -Id 1 -ContributionMode Priority -Force -WhatIf | Out-Null

                Should -Invoke Invoke-JIMApi -Times 0 -ParameterFilter { $Method -eq 'PATCH' }
            }
        }
    }

    Context 'Endpoint routing' {

        It 'Routes a rename to a PATCH on the attribute endpoint' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1 } }

                Set-JIMMetaverseAttribute -Id 1 -Name 'Renamed' -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'PATCH' -and $Endpoint -eq '/api/v1/metaverse/attributes/1' -and $Body.name -eq 'Renamed'
                }
            }
        }

        It 'Routes a type change to the schema endpoint, filling plurality from the current schema' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Method -ne 'PATCH' } { [PSCustomObject]@{ id = 1; type = 'Text'; attributePlurality = 'MultiValued' } }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'PATCH' } { $null }

                Set-JIMMetaverseAttribute -Id 1 -Type Integer -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'PATCH' -and $Endpoint -eq '/api/v1/metaverse/attributes/1/schema' -and
                    $Body.type -eq 'Number' -and $Body.attributePlurality -eq 'MultiValued'
                }
            }
        }

        It 'Makes the attribute single-valued when -Type Boolean is given without -AttributePlurality' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Method -ne 'PATCH' } { [PSCustomObject]@{ id = 1; type = 'Text'; attributePlurality = 'MultiValued' } }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'PATCH' } { $null }

                Set-JIMMetaverseAttribute -Id 1 -Type Boolean -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'PATCH' -and $Endpoint -eq '/api/v1/metaverse/attributes/1/schema' -and
                    $Body.type -eq 'Boolean' -and $Body.attributePlurality -eq 'SingleValued'
                }
            }
        }

        It 'Passes a widening to multi-valued through to the schema endpoint, keeping the current type' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Method -ne 'PATCH' } { [PSCustomObject]@{ id = 1; type = 'DateTime'; attributePlurality = 'SingleValued' } }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'PATCH' } { $null }

                Set-JIMMetaverseAttribute -Id 1 -AttributePlurality MultiValued -ChangeReason 'Widen after upgrade' -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'PATCH' -and $Endpoint -eq '/api/v1/metaverse/attributes/1/schema' -and
                    $Body.type -eq 'DateTime' -and $Body.attributePlurality -eq 'MultiValued' -and
                    $Body.changeReason -eq 'Widen after upgrade'
                }
            }
        }

        It 'Sends the plurality the attribute already has, leaving the no-op to the API rather than raising an error' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Method -ne 'PATCH' } { [PSCustomObject]@{ id = 1; type = 'Text'; attributePlurality = 'MultiValued' } }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'PATCH' } { [PSCustomObject]@{ id = 1; type = 'Text'; attributePlurality = 'MultiValued' } }

                { Set-JIMMetaverseAttribute -Id 1 -AttributePlurality MultiValued -Confirm:$false -ErrorAction Stop } | Should -Not -Throw

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'PATCH' -and $Endpoint -eq '/api/v1/metaverse/attributes/1/schema' -and
                    $Body.type -eq 'Text' -and $Body.attributePlurality -eq 'MultiValued'
                }
            }
        }

        It 'Sends an explicit multi-valued Boolean as asked and surfaces the API''s refusal' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Method -ne 'PATCH' } { [PSCustomObject]@{ id = 1; type = 'Text'; attributePlurality = 'SingleValued' } }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'PATCH' } { throw 'JIM API error (400): A Boolean attribute holds one value, true or false, so it cannot be multi-valued.' }

                { Set-JIMMetaverseAttribute -Id 1 -Type Boolean -AttributePlurality MultiValued -Confirm:$false -ErrorAction Stop } |
                    Should -Throw '*cannot be multi-valued*'

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'PATCH' -and $Body.type -eq 'Boolean' -and $Body.attributePlurality -eq 'MultiValued'
                }
            }
        }

        It 'Surfaces a refused schema change as an error and sends nothing further' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Method -ne 'PATCH' } { [PSCustomObject]@{ id = 1; type = 'Text'; attributePlurality = 'MultiValued' } }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'PATCH' -and $Endpoint -like '*/schema' } { throw 'Response status code does not indicate success: 409 (Conflict).' }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'PATCH' -and $Endpoint -notlike '*/schema' } { $null }

                { Set-JIMMetaverseAttribute -Id 1 -AttributePlurality SingleValued -Name 'Renamed' -Confirm:$false -ErrorAction Stop } |
                    Should -Throw '*409*'

                Should -Invoke Invoke-JIMApi -Times 0 -Exactly -ParameterFilter { $Method -eq 'PATCH' -and $Endpoint -eq '/api/v1/metaverse/attributes/1' }
            }
        }

        It 'Sends -Type Decimal to the schema endpoint verbatim (no alias normalisation)' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Method -ne 'PATCH' } { [PSCustomObject]@{ id = 1; type = 'Text'; attributePlurality = 'SingleValued' } }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'PATCH' } { $null }

                Set-JIMMetaverseAttribute -Id 1 -Type Decimal -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'PATCH' -and $Endpoint -eq '/api/v1/metaverse/attributes/1/schema' -and
                    $Body.type -is [string] -and $Body.type -eq 'Decimal' -and $Body.attributePlurality -eq 'SingleValued'
                }
            }
        }

        It 'Sends Standard Mappings as a normalised array on the attribute PATCH body' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1 } }

                Set-JIMMetaverseAttribute -Id 1 -StandardMappings @(
                    @{ Standard = 'Scim'; CounterpartName = 'costCenter'; Notes = 'SCIM Enterprise User extension.' },
                    @{ Standard = 'Ldap'; CounterpartName = 'costCentre' }
                ) -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'PATCH' -and $Endpoint -eq '/api/v1/metaverse/attributes/1' -and
                    $Body.standardMappings.Count -eq 2 -and
                    $Body.standardMappings[0].standard -eq 'Scim' -and
                    $Body.standardMappings[0].counterpartName -eq 'costCenter' -and
                    $Body.standardMappings[0].notes -eq 'SCIM Enterprise User extension.' -and
                    $Body.standardMappings[1].standard -eq 'Ldap' -and
                    $Body.standardMappings[1].counterpartName -eq 'costCentre'
                }
            }
        }

        It 'Sends an empty Standard Mappings array to clear all mappings' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1 } }

                Set-JIMMetaverseAttribute -Id 1 -StandardMappings @() -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'PATCH' -and $Endpoint -eq '/api/v1/metaverse/attributes/1' -and
                    $Body.ContainsKey('standardMappings') -and $Body.standardMappings.Count -eq 0
                }
            }
        }

        It 'Rejects a Standard Mapping with an unknown standard before calling the API' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1 } }

                { Set-JIMMetaverseAttribute -Id 1 -StandardMappings @(@{ Standard = 'Bogus'; CounterpartName = 'x' }) -Confirm:$false -ErrorAction Stop } |
                    Should -Throw '*Standard*'

                Should -Invoke Invoke-JIMApi -Times 0 -Exactly -ParameterFilter { $Method -eq 'PATCH' }
            }
        }

        It 'Rejects a Standard Mapping without a counterpart attribute name before calling the API' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1 } }

                { Set-JIMMetaverseAttribute -Id 1 -StandardMappings @(@{ Standard = 'Scim' }) -Confirm:$false -ErrorAction Stop } |
                    Should -Throw '*CounterpartName*'

                Should -Invoke Invoke-JIMApi -Times 0 -Exactly -ParameterFilter { $Method -eq 'PATCH' }
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll { $help = Get-Help Set-JIMMetaverseAttribute -Full }

        It 'Should have a synopsis' { $help.Synopsis | Should -Not -BeNullOrEmpty }
        It 'Should have examples' { $help.Examples.Example.Count | Should -BeGreaterThan 0 }
        It 'Should have related links' { $help.RelatedLinks | Should -Not -BeNullOrEmpty }
    }
}

Describe 'Remove-JIMMetaverseAttribute' {

    Context 'Requires Connection' {

        BeforeEach { Disconnect-JIM }

        It 'Should throw when not connected' {
            { Remove-JIMMetaverseAttribute -Id 1 -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Safeguards' {

        It 'Refuses deletion and does not call DELETE when stored values exist' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -like '*deletion-preview*' } {
                    [PSCustomObject]@{ attributeId = 1; attributeName = 'CostCentre'; builtIn = $false; blockedByValues = $true; totalObjectsWithValues = 3; references = @() }
                }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'DELETE' } { $null }

                Remove-JIMMetaverseAttribute -Id 1 -Force -ErrorAction SilentlyContinue

                Should -Invoke Invoke-JIMApi -Times 0 -Exactly -ParameterFilter { $Method -eq 'DELETE' }
            }
        }

        It 'Refuses deletion, names each reader and does not call DELETE when configuration reads the attribute' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -like '*deletion-preview*' } {
                    [PSCustomObject]@{
                        attributeId = 1; attributeName = 'CostCentre'; builtIn = $false; blockedByValues = $false; totalObjectsWithValues = 0; references = @()
                        blockedByReaders = $true
                        readers = @([PSCustomObject]@{ description = "Scoping Criterion on 'CostCentre' in Synchronisation Rule 'Export users'" })
                    }
                }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'DELETE' } { $null }

                Remove-JIMMetaverseAttribute -Id 1 -Force -ErrorAction SilentlyContinue -ErrorVariable refusal

                Should -Invoke Invoke-JIMApi -Times 0 -Exactly -ParameterFilter { $Method -eq 'DELETE' }
                "$refusal" | Should -BeLike "*Export users*"
            }
        }

        It 'Sends the attribute name as confirmationName when references cascade' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -like '*deletion-preview*' } {
                    [PSCustomObject]@{ attributeId = 1; attributeName = 'CostCentre'; builtIn = $false; blockedByValues = $false; totalObjectsWithValues = 0; references = @(1, 2, 3) }
                }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'DELETE' } { $null }

                Remove-JIMMetaverseAttribute -Id 1 -Force

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'DELETE' -and $Endpoint -like '*confirmationName=CostCentre*'
                }
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll { $help = Get-Help Remove-JIMMetaverseAttribute -Full }

        It 'Should have a synopsis' { $help.Synopsis | Should -Not -BeNullOrEmpty }
        It 'Should have examples' { $help.Examples.Example.Count | Should -BeGreaterThan 0 }
    }
}

Describe 'Add-JIMMetaverseObjectTypeAttribute' {

    Context 'Requires Connection' {

        BeforeEach { Disconnect-JIM }

        It 'Should throw when not connected' {
            { Add-JIMMetaverseObjectTypeAttribute -AttributeId 1 -ObjectTypeId 1 -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Endpoint routing' {

        It 'Posts to the bind endpoint' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1 } }

                Add-JIMMetaverseObjectTypeAttribute -AttributeId 42 -ObjectTypeId 7 -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'POST' -and $Endpoint -like '/api/v1/metaverse/attributes/42/object-types/7*'
                }
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll { $help = Get-Help Add-JIMMetaverseObjectTypeAttribute -Full }

        It 'Should have a synopsis' { $help.Synopsis | Should -Not -BeNullOrEmpty }
        It 'Should have examples' { $help.Examples.Example.Count | Should -BeGreaterThan 0 }
    }
}

Describe 'Remove-JIMMetaverseObjectTypeAttribute' {

    Context 'Requires Connection' {

        BeforeEach { Disconnect-JIM }

        It 'Should throw when not connected' {
            { Remove-JIMMetaverseObjectTypeAttribute -AttributeId 1 -ObjectTypeId 1 -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Safeguards' {

        It 'Does nothing when the attribute is not bound' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -like '*unassign-preview*' } {
                    [PSCustomObject]@{ attributeName = 'CostCentre'; metaverseObjectTypeName = 'User'; builtIn = $false; wasBound = $false; blockedByValues = $false; objectsWithValues = 0; references = @() }
                }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'DELETE' } { $null }

                Remove-JIMMetaverseObjectTypeAttribute -AttributeId 1 -ObjectTypeId 1 -Force -WarningAction SilentlyContinue

                Should -Invoke Invoke-JIMApi -Times 0 -Exactly -ParameterFilter { $Method -eq 'DELETE' }
            }
        }

        It 'Refuses, names each reader and does not call DELETE when configuration on the type reads the attribute' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -like '*unassign-preview*' } {
                    [PSCustomObject]@{
                        attributeName = 'CostCentre'; metaverseObjectTypeName = 'User'; builtIn = $false; wasBound = $true; blockedByValues = $false; objectsWithValues = 0; references = @()
                        blockedByReaders = $true
                        readers = @([PSCustomObject]@{ description = "Attribute Flow Expression into 'description' in Synchronisation Rule 'Export users'" })
                    }
                }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'DELETE' } { $null }

                Remove-JIMMetaverseObjectTypeAttribute -AttributeId 1 -ObjectTypeId 1 -Force -ErrorAction SilentlyContinue -ErrorVariable refusal

                Should -Invoke Invoke-JIMApi -Times 0 -Exactly -ParameterFilter { $Method -eq 'DELETE' }
                "$refusal" | Should -BeLike "*Export users*"
            }
        }

        It 'Sends confirmationName when type-scoped references cascade' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -like '*unassign-preview*' } {
                    [PSCustomObject]@{ attributeName = 'CostCentre'; metaverseObjectTypeName = 'User'; builtIn = $false; wasBound = $true; blockedByValues = $false; objectsWithValues = 0; references = @([PSCustomObject]@{ kind = 'Binding' }, [PSCustomObject]@{ kind = 'AttributeFlow' }) }
                }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'DELETE' } { $null }

                Remove-JIMMetaverseObjectTypeAttribute -AttributeId 1 -ObjectTypeId 1 -Force

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'DELETE' -and $Endpoint -like '*confirmationName=CostCentre*'
                }
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll { $help = Get-Help Remove-JIMMetaverseObjectTypeAttribute -Full }

        It 'Should have a synopsis' { $help.Synopsis | Should -Not -BeNullOrEmpty }
        It 'Should have examples' { $help.Examples.Example.Count | Should -BeGreaterThan 0 }
    }
}

Describe 'Test-JIMMetaverseAttributeName' {

    Context 'Requires Connection' {

        BeforeEach { Disconnect-JIM }

        It 'Should throw when not connected' {
            { Test-JIMMetaverseAttributeName -Name 'X' -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Behaviour' {

        It 'Returns the boolean availability and forwards excludeId' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ name = 'CostCentre'; available = $false } }

                $result = Test-JIMMetaverseAttributeName -Name 'CostCentre' -ExcludeId 42

                $result | Should -BeOfType [bool]
                $result | Should -BeFalse
                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -like '*name-availability*name=CostCentre*' -and $Endpoint -like '*excludeId=42*'
                }
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll { $help = Get-Help Test-JIMMetaverseAttributeName -Full }

        It 'Should have a synopsis' { $help.Synopsis | Should -Not -BeNullOrEmpty }
        It 'Should have examples' { $help.Examples.Example.Count | Should -BeGreaterThan 0 }
    }
}

Describe 'Get-JIMMetaverseAttributeDeletionPreview' {

    Context 'Requires Connection' {

        BeforeEach { Disconnect-JIM }

        It 'Should throw when not connected' {
            { Get-JIMMetaverseAttributeDeletionPreview -Id 1 -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Behaviour' {

        It 'Gets the deletion-preview endpoint' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ attributeId = 1; attributeName = 'CostCentre' } }

                Get-JIMMetaverseAttributeDeletionPreview -Id 1 | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -eq '/api/v1/metaverse/attributes/1/deletion-preview'
                }
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll { $help = Get-Help Get-JIMMetaverseAttributeDeletionPreview -Full }

        It 'Should have a synopsis' { $help.Synopsis | Should -Not -BeNullOrEmpty }
        It 'Should have examples' { $help.Examples.Example.Count | Should -BeGreaterThan 0 }
    }
}

Describe 'New-JIMMetaverseObjectType' {

    Context 'Parameter Validation' {

        It 'Rejects a -DeletionTriggerMode value outside the ValidateSet' {
            { New-JIMMetaverseObjectType -Name 'Test' -PluralName 'Tests' -DeletionTriggerMode 'Sometimes' -ErrorAction Stop } |
                Should -Throw '*does not belong to the set*'
        }
    }

    Context 'Requires Connection' {

        BeforeEach { Disconnect-JIM }

        It 'Should throw when not connected' {
            { New-JIMMetaverseObjectType -Name 'Test' -PluralName 'Tests' -Confirm:$false -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Request body' {

        It 'Omits deletionTriggerMode when -DeletionTriggerMode is not supplied (server default applies)' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1; name = 'Test' } }

                New-JIMMetaverseObjectType -Name 'Test' -PluralName 'Tests' -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'POST' -and -not $Body.ContainsKey('deletionTriggerMode')
                }
            }
        }
    }

    Context 'Deletion source warnings (#1256)' {

        It 'Writes one warning per projecting system that is not an authoritative source' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    [PSCustomObject]@{
                        id = 5
                        name = 'Person'
                        deletionSourceWarnings = @(
                            [PSCustomObject]@{ connectedSystemId = 7; connectedSystemName = 'Partner Portal' },
                            [PSCustomObject]@{ connectedSystemId = 8; connectedSystemName = 'Badge System' }
                        )
                    }
                }

                New-JIMMetaverseObjectType -Name 'Person' -PluralName 'People' -DeletionRule WhenAuthoritativeSourceDisconnected -DeletionTriggerConnectedSystemIds 1 -Confirm:$false `
                    -WarningVariable sourceWarnings -WarningAction SilentlyContinue | Out-Null

                $sourceWarnings | Should -HaveCount 2
                $sourceWarnings[0].Message | Should -Match 'Partner Portal'
                $sourceWarnings[1].Message | Should -Match 'Badge System'
            }
        }

        It 'Emits no warning when the API lists no deletion source warnings' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 5; name = 'Person'; deletionSourceWarnings = @() } }

                New-JIMMetaverseObjectType -Name 'Person' -PluralName 'People' -DeletionRule WhenAuthoritativeSourceDisconnected -DeletionTriggerConnectedSystemIds 1 -Confirm:$false `
                    -WarningVariable sourceWarnings -WarningAction SilentlyContinue | Out-Null

                $sourceWarnings | Should -BeNullOrEmpty
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll { $help = Get-Help New-JIMMetaverseObjectType -Full }

        It 'Should have a synopsis' { $help.Synopsis | Should -Not -BeNullOrEmpty }
        It 'Should have examples' { $help.Examples.Example.Count | Should -BeGreaterThan 0 }
        It 'Should have related links' { $help.RelatedLinks | Should -Not -BeNullOrEmpty }
    }
}

Describe 'Set-JIMMetaverseObjectType' {

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Set-JIMMetaverseObjectType
        }

        It 'Should expose NewName, PluralName and Icon parameters' {
            $command.Parameters.Keys | Should -Contain 'NewName'
            $command.Parameters.Keys | Should -Contain 'PluralName'
            $command.Parameters.Keys | Should -Contain 'Icon'
        }

        It 'Rejects a -DeletionTriggerMode value outside the ValidateSet' {
            { Set-JIMMetaverseObjectType -Id 1 -DeletionTriggerMode 'Sometimes' -ErrorAction Stop } |
                Should -Throw '*does not belong to the set*'
        }

        It 'Should not put ValidateNotNullOrEmpty on the clearable Icon parameter' {
            $validators = $command.Parameters['Icon'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateNotNullOrEmptyAttribute] }
            $validators | Should -BeNullOrEmpty
        }

        It 'Should support ShouldProcess' {
            $command.Parameters['WhatIf'] | Should -Not -BeNullOrEmpty
            $command.Parameters['Confirm'] | Should -Not -BeNullOrEmpty
        }
    }

    Context 'Requires Connection' {

        BeforeEach { Disconnect-JIM }

        It 'Should throw when not connected' {
            { Set-JIMMetaverseObjectType -Id 1 -NewName 'X' -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Endpoint routing' {

        It 'Routes a rename to a PUT on the object type endpoint with the new name' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 5 } }

                Set-JIMMetaverseObjectType -Id 5 -NewName 'Gadget' -PluralName 'Gadgets' -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'PUT' -and $Endpoint -eq '/api/v1/metaverse/object-types/5' -and
                    $Body.name -eq 'Gadget' -and $Body.pluralName -eq 'Gadgets'
                }
            }
        }

        It 'Sends an empty icon when -Icon $null is passed (clear semantics)' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 5 } }

                Set-JIMMetaverseObjectType -Id 5 -Icon $null -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'PUT' -and $Body.ContainsKey('icon') -and $Body.icon -eq ''
                }
            }
        }

        It 'Omits deletionTriggerMode from the PUT body when -DeletionTriggerMode is not supplied (stored mode unchanged)' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 5 } }

                Set-JIMMetaverseObjectType -Id 5 -NewName 'Gadget' -Confirm:$false | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'PUT' -and -not $Body.ContainsKey('deletionTriggerMode')
                }
            }
        }
    }

    Context 'Deletion rule advisory (#1570)' {

        It 'Surfaces the deletion rule advisory the API attaches as a warning' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 5; deletionRuleAdvisory = 'Provisioned target Connected System Objects count as connectors under When Last Connector Disconnected.' } }

                Set-JIMMetaverseObjectType -Id 5 -DeletionRule WhenLastConnectorDisconnected -Confirm:$false `
                    -WarningVariable advisoryWarnings -WarningAction SilentlyContinue | Out-Null

                $advisoryWarnings | Should -HaveCount 1
                $advisoryWarnings[0].Message | Should -Match 'Provisioned target Connected System Objects'
            }
        }

        It 'Emits no warning when the API attaches no advisory' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 5 } }

                Set-JIMMetaverseObjectType -Id 5 -DeletionRule Manual -Confirm:$false `
                    -WarningVariable advisoryWarnings -WarningAction SilentlyContinue | Out-Null

                $advisoryWarnings | Should -BeNullOrEmpty
            }
        }
    }

    Context 'Deletion source warnings (#1256)' {

        It 'Writes one warning per projecting system that is not an authoritative source' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    [PSCustomObject]@{
                        id = 5
                        name = 'Person'
                        deletionSourceWarnings = @(
                            [PSCustomObject]@{ connectedSystemId = 7; connectedSystemName = 'Partner Portal' },
                            [PSCustomObject]@{ connectedSystemId = 8; connectedSystemName = 'Badge System' }
                        )
                    }
                }

                Set-JIMMetaverseObjectType -Id 5 -DeletionRule WhenAuthoritativeSourceDisconnected -Confirm:$false `
                    -WarningVariable sourceWarnings -WarningAction SilentlyContinue | Out-Null

                $sourceWarnings | Should -HaveCount 2
                $sourceWarnings[0].Message | Should -Match 'Partner Portal'
                $sourceWarnings[1].Message | Should -Match 'Badge System'
            }
        }

        It 'Emits no warning when the API lists no deletion source warnings' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { [PSCustomObject]@{ id = 5; name = 'Person'; deletionSourceWarnings = @() } }

                Set-JIMMetaverseObjectType -Id 5 -DeletionRule WhenAuthoritativeSourceDisconnected -Confirm:$false `
                    -WarningVariable sourceWarnings -WarningAction SilentlyContinue | Out-Null

                $sourceWarnings | Should -BeNullOrEmpty
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll { $help = Get-Help Set-JIMMetaverseObjectType -Full }

        It 'Should have a synopsis' { $help.Synopsis | Should -Not -BeNullOrEmpty }
        It 'Should have examples' { $help.Examples.Example.Count | Should -BeGreaterThan 0 }
        It 'Should have related links' { $help.RelatedLinks | Should -Not -BeNullOrEmpty }
    }
}

Describe 'Remove-JIMMetaverseObjectType' {

    Context 'Requires Connection' {

        BeforeEach { Disconnect-JIM }

        It 'Should throw when not connected' {
            { Remove-JIMMetaverseObjectType -Id 1 -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Safeguards' {

        It 'Refuses and does not call DELETE when Metaverse Objects of the type exist' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -like '*delete-preview*' } {
                    [PSCustomObject]@{ objectTypeId = 5; objectTypeName = 'Device'; builtIn = $false; blockedByObjects = $true; metaverseObjectCount = 12; blockedBySynchronisationRules = $false; synchronisationRules = @(); cascadeReferences = @() }
                }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'DELETE' } { $null }

                Remove-JIMMetaverseObjectType -Id 5 -Force -ErrorAction SilentlyContinue

                Should -Invoke Invoke-JIMApi -Times 0 -Exactly -ParameterFilter { $Method -eq 'DELETE' }
            }
        }

        It 'Refuses and does not call DELETE when Synchronisation Rules target the type' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -like '*delete-preview*' } {
                    [PSCustomObject]@{ objectTypeId = 5; objectTypeName = 'Device'; builtIn = $false; blockedByObjects = $false; metaverseObjectCount = 0; blockedBySynchronisationRules = $true; synchronisationRules = @([PSCustomObject]@{ description = 'Import Devices' }); cascadeReferences = @() }
                }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'DELETE' } { $null }

                Remove-JIMMetaverseObjectType -Id 5 -Force -ErrorAction SilentlyContinue

                Should -Invoke Invoke-JIMApi -Times 0 -Exactly -ParameterFilter { $Method -eq 'DELETE' }
            }
        }

        It 'Refuses and does not call DELETE for a built-in type' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -like '*delete-preview*' } {
                    [PSCustomObject]@{ objectTypeId = 1; objectTypeName = 'User'; builtIn = $true; blockedByObjects = $false; metaverseObjectCount = 0; blockedBySynchronisationRules = $false; synchronisationRules = @(); cascadeReferences = @() }
                }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'DELETE' } { $null }

                Remove-JIMMetaverseObjectType -Id 1 -Force -ErrorAction SilentlyContinue

                Should -Invoke Invoke-JIMApi -Times 0 -Exactly -ParameterFilter { $Method -eq 'DELETE' }
            }
        }

        It 'Sends the type name as confirmationName when references cascade' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -like '*delete-preview*' } {
                    [PSCustomObject]@{ objectTypeId = 5; objectTypeName = 'Device'; builtIn = $false; blockedByObjects = $false; metaverseObjectCount = 0; blockedBySynchronisationRules = $false; synchronisationRules = @(); cascadeReferences = @([PSCustomObject]@{ kind = 'PredefinedSearch'; description = 'All Devices' }) }
                }
                Mock Invoke-JIMApi -ParameterFilter { $Method -eq 'DELETE' } { $null }

                Remove-JIMMetaverseObjectType -Id 5 -Force

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Method -eq 'DELETE' -and $Endpoint -like '*confirmationName=Device*'
                }
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll { $help = Get-Help Remove-JIMMetaverseObjectType -Full }

        It 'Should have a synopsis' { $help.Synopsis | Should -Not -BeNullOrEmpty }
        It 'Should have examples' { $help.Examples.Example.Count | Should -BeGreaterThan 0 }
        It 'Should have related links' { $help.RelatedLinks | Should -Not -BeNullOrEmpty }
    }
}

Describe 'Get-JIMMetaverseObjectProvenance' {

    Context 'Parameter Sets' {

        BeforeAll {
            $command = Get-Command Get-JIMMetaverseObjectProvenance
        }

        It 'Should have a Summary parameter set as default' {
            $command.DefaultParameterSet | Should -Be 'Summary'
        }

        It 'Should have a ByAttributeName parameter set' {
            $command.ParameterSets.Name | Should -Contain 'ByAttributeName'
        }

        It 'Should have a ByAttributeId parameter set' {
            $command.ParameterSets.Name | Should -Contain 'ByAttributeId'
        }

        It 'Should not allow AttributeName and AttributeId together' {
            { Get-JIMMetaverseObjectProvenance -Id ([guid]::NewGuid()) -AttributeName Department -AttributeId 1 -ErrorAction Stop } |
                Should -Throw
        }
    }

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Get-JIMMetaverseObjectProvenance
        }

        It 'Should have a mandatory Id parameter that accepts GUID' {
            $param = $command.Parameters['Id']
            $param.ParameterType.Name | Should -Be 'Guid'
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory } | Should -Not -BeNullOrEmpty
        }

        It 'Should have Id parameter that accepts pipeline by property name' {
            $param = $command.Parameters['Id']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.ValueFromPipelineByPropertyName } | Should -Not -BeNullOrEmpty
        }

        It 'Should have AttributeName parameter with validation' {
            $param = $command.Parameters['AttributeName']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateNotNullOrEmptyAttribute] } | Should -Not -BeNullOrEmpty
        }
    }

    Context 'Requires Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should throw when not connected' {
            { Get-JIMMetaverseObjectProvenance -Id ([guid]::NewGuid()) -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Request Binding' {

        It 'Requests the object-level provenance endpoint with just -Id' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $mvoId = [guid]::NewGuid()
                Mock Invoke-JIMApi { [PSCustomObject]@{ MetaverseObjectId = $mvoId; Attributes = @() } }

                Get-JIMMetaverseObjectProvenance -Id $mvoId | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -eq "/api/v1/metaverse/objects/$mvoId/provenance"
                }
            }
        }

        It 'Returns a sign-in claim origin with its claim type as the API sent it' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $mvoId = [guid]::NewGuid()
                Mock Invoke-JIMApi {
                    [PSCustomObject]@{
                        MetaverseObjectId = $mvoId
                        Attributes        = @([PSCustomObject]@{
                                AttributeId   = 7
                                AttributeName = 'First Name'
                                Origins       = @([PSCustomObject]@{ Kind = 'SignInClaim'; ClaimType = 'given_name' })
                            })
                    }
                }

                $result = Get-JIMMetaverseObjectProvenance -Id $mvoId

                $result.Attributes[0].Origins[0].Kind | Should -Be 'SignInClaim'
                $result.Attributes[0].Origins[0].ClaimType | Should -Be 'given_name'
            }
        }

        It 'Requests the attribute-level provenance endpoint directly with -AttributeId' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $mvoId = [guid]::NewGuid()
                Mock Invoke-JIMApi { [PSCustomObject]@{ AttributeId = 42; AttributeName = 'Department' } }

                Get-JIMMetaverseObjectProvenance -Id $mvoId -AttributeId 42 | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -eq "/api/v1/metaverse/objects/$mvoId/attributes/42/provenance"
                }
            }
        }

        It 'Resolves -AttributeName to an id via the summary, then requests attribute-level provenance' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $mvoId = [guid]::NewGuid()
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -eq "/api/v1/metaverse/objects/$mvoId/provenance" } {
                    [PSCustomObject]@{
                        MetaverseObjectId = $mvoId
                        Attributes        = @(
                            [PSCustomObject]@{ AttributeId = 7; AttributeName = 'Display Name'; Origins = @() }
                            [PSCustomObject]@{ AttributeId = 42; AttributeName = 'Department'; Origins = @() }
                        )
                    }
                }
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -eq "/api/v1/metaverse/objects/$mvoId/attributes/42/provenance" } {
                    [PSCustomObject]@{ AttributeId = 42; AttributeName = 'Department' }
                }

                $result = Get-JIMMetaverseObjectProvenance -Id $mvoId -AttributeName Department

                $result.AttributeId | Should -Be 42
                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter { $Endpoint -eq "/api/v1/metaverse/objects/$mvoId/attributes/42/provenance" }
            }
        }

        It 'Resolves -AttributeName case-insensitively' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $mvoId = [guid]::NewGuid()
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -eq "/api/v1/metaverse/objects/$mvoId/provenance" } {
                    [PSCustomObject]@{ MetaverseObjectId = $mvoId; Attributes = @([PSCustomObject]@{ AttributeId = 42; AttributeName = 'Department'; Origins = @() }) }
                }
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -eq "/api/v1/metaverse/objects/$mvoId/attributes/42/provenance" } {
                    [PSCustomObject]@{ AttributeId = 42; AttributeName = 'Department' }
                }

                $result = Get-JIMMetaverseObjectProvenance -Id $mvoId -AttributeName 'department'

                $result.AttributeId | Should -Be 42
            }
        }

        It 'Errors clearly when -AttributeName does not match any attribute holding a value' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $mvoId = [guid]::NewGuid()
                Mock Invoke-JIMApi -ParameterFilter { $Endpoint -eq "/api/v1/metaverse/objects/$mvoId/provenance" } {
                    [PSCustomObject]@{ MetaverseObjectId = $mvoId; Attributes = @([PSCustomObject]@{ AttributeId = 42; AttributeName = 'Department'; Origins = @() }) }
                }

                { Get-JIMMetaverseObjectProvenance -Id $mvoId -AttributeName 'NoSuchAttribute' -ErrorAction Stop } |
                    Should -Throw "*No attribute named 'NoSuchAttribute'*"

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll { $help = Get-Help Get-JIMMetaverseObjectProvenance -Full }

        It 'Should have a synopsis' { $help.Synopsis | Should -Not -BeNullOrEmpty }
        It 'Should have examples' { $help.Examples.Example.Count | Should -BeGreaterThan 0 }
        It 'Should have related links' { $help.RelatedLinks | Should -Not -BeNullOrEmpty }
        It 'Should declare the shape each parameter set returns' {
            # The declared output types generate the published property tables (ACC-5), so they are the documentation.
            $outputs = (Get-Command Get-JIMMetaverseObjectProvenance).OutputType.Name
            $outputs | Should -Contain 'JIM.MetaverseObjectProvenanceDto'
            $outputs | Should -Contain 'JIM.MetaverseAttributeProvenanceDto'
        }
    }
}

Describe 'Get-JIMMetaverseObjectConnection' {

    BeforeAll {
        # The connections endpoint's response, as Invoke-JIMApi returns it (PascalCase): one joined connection and
        # two enabled export rules whose Connected Systems hold no joined object.
        function New-ConnectionsResponse {
            param([guid]$MetaverseObjectId)
            [PSCustomObject]@{
                MetaverseObjectId = $MetaverseObjectId
                DisplayName       = 'Jane Smith'
                EvaluatedAt       = [datetime]'2026-10-04T10:41:00Z'
                Connections       = @(
                    [PSCustomObject]@{
                        ConnectedSystemObjectId = [guid]::NewGuid()
                        ExternalId              = 'jsmith'
                        ConnectedSystemId       = 5
                        ConnectedSystemName     = 'HR'
                        ObjectTypeName          = 'person'
                        JoinType                = 'Projected'
                        IsSource                = $true
                        IsTarget                = $false
                        State                   = 'InSync'
                        Join                    = [PSCustomObject]@{ Method = 'Projection'; SyncRuleName = 'HR Users Import'; Description = 'Projected by the Synchronisation Rule "HR Users Import"' }
                        Scoping                 = @([PSCustomObject]@{ SyncRuleName = 'HR Users Import'; Outcome = 'InScope'; Hint = ''; Criteria = @() })
                        Conflicts               = @()
                    }
                )
                NotConnected      = @(
                    [PSCustomObject]@{
                        ConnectedSystemId     = 10
                        ConnectedSystemName   = 'Finance App'
                        ConnectedSystemStatus = 'Active'
                        SyncRuleId            = 42
                        SyncRuleName          = 'Finance App Users Export'
                        ObjectTypeName        = 'account'
                        Reason                = 'NotInScope'
                        Hint                  = 'Fails on Department'
                        BulletsTitle          = 'To come into scope'
                        Bullets               = @([PSCustomObject]@{ Text = 'Department must equal "Finance" (currently "Engineering")'; Segments = @() })
                        Summary               = "Jane Smith is not provisioned to Finance App.`nReason: not in scope."
                        Scoping               = [PSCustomObject]@{
                            SyncRuleName = 'Finance App Users Export'
                            Outcome      = 'OutOfScope'
                            Criteria     = @([PSCustomObject]@{ Path = '1.1'; Met = $false; AttributeName = 'Department' })
                        }
                    },
                    [PSCustomObject]@{
                        ConnectedSystemId     = 20
                        ConnectedSystemName   = 'Learning Platform'
                        ConnectedSystemStatus = 'Active'
                        SyncRuleId            = 43
                        SyncRuleName          = 'Learning Platform Export'
                        ObjectTypeName        = 'learner'
                        Reason                = 'NotYetProvisioned'
                        Hint                  = 'In scope; nothing staged yet'
                        BulletsTitle          = 'What happens next'
                        Bullets               = @()
                        Summary               = 'Jane Smith is not provisioned to Learning Platform.'
                        Scoping               = [PSCustomObject]@{ SyncRuleName = 'Learning Platform Export'; Outcome = 'InScope'; Criteria = @() }
                    }
                )
            }
        }
    }

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Get-JIMMetaverseObjectConnection
        }

        It 'Should have a mandatory Id parameter that accepts GUID' {
            $param = $command.Parameters['Id']
            $param.ParameterType.Name | Should -Be 'Guid'
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory } | Should -Not -BeNullOrEmpty
        }

        It 'Should have Id parameter that accepts pipeline by property name' {
            $param = $command.Parameters['Id']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.ValueFromPipelineByPropertyName } | Should -Not -BeNullOrEmpty
        }

        It 'Should have a ConnectedSystemName parameter with validation' {
            $param = $command.Parameters['ConnectedSystemName']
            $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateNotNullOrEmptyAttribute] } | Should -Not -BeNullOrEmpty
        }

        It 'Should have an IncludeNotConnected switch' {
            $command.Parameters['IncludeNotConnected'].ParameterType.Name | Should -Be 'SwitchParameter'
        }
    }

    Context 'Requires Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should throw when not connected' {
            { Get-JIMMetaverseObjectConnection -Id ([guid]::NewGuid()) -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Request Binding' {

        It 'Requests the connections endpoint without the not-connected entries by default' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $mvoId = [guid]::NewGuid()
                Mock Invoke-JIMApi { [PSCustomObject]@{ MetaverseObjectId = $mvoId; Connections = @(); NotConnected = $null } }

                Get-JIMMetaverseObjectConnection -Id $mvoId | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -eq "/api/v1/metaverse/objects/$mvoId/connections"
                }
            }
        }

        It 'Requests the not-connected entries with -IncludeNotConnected' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $mvoId = [guid]::NewGuid()
                Mock Invoke-JIMApi { [PSCustomObject]@{ MetaverseObjectId = $mvoId; Connections = @(); NotConnected = @() } }

                Get-JIMMetaverseObjectConnection -Id $mvoId -IncludeNotConnected | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -eq "/api/v1/metaverse/objects/$mvoId/connections?includeNotConnected=true"
                }
            }
        }

        It 'Accepts a Metaverse Object piped from Get-JIMMetaverseObject' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $mvoId = [guid]::NewGuid()
                Mock Invoke-JIMApi { [PSCustomObject]@{ MetaverseObjectId = $mvoId; Connections = @(); NotConnected = $null } }

                [PSCustomObject]@{ Id = $mvoId; DisplayName = 'Jane Smith' } | Get-JIMMetaverseObjectConnection | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -eq "/api/v1/metaverse/objects/$mvoId/connections"
                }
            }
        }
    }

    Context 'Output' {

        It 'Emits one object per connection and per not-connected entry, with a uniform top level' {
            InModuleScope JIM -Parameters @{ Response = (New-ConnectionsResponse -MetaverseObjectId ([guid]::NewGuid())) } {
                param($Response)
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { $Response }

                $results = @(Get-JIMMetaverseObjectConnection -Id $Response.MetaverseObjectId -IncludeNotConnected)

                $results.Count | Should -Be 3
                $joined = $results[0]
                $joined.ConnectedSystem | Should -Be 'HR'
                $joined.Object | Should -Be 'jsmith'
                $joined.Connected | Should -BeTrue
                $joined.Role | Should -Be 'Source'
                $joined.State | Should -Be 'InSync'
                $joined.Join.Description | Should -Be 'Projected by the Synchronisation Rule "HR Users Import"'
                $joined.Scoping[0].SyncRuleName | Should -Be 'HR Users Import'

                $notInScope = $results[1]
                $notInScope.ConnectedSystem | Should -Be 'Finance App'
                $notInScope.Connected | Should -BeFalse
                $notInScope.Object | Should -BeNullOrEmpty
                $notInScope.Role | Should -Be 'Target'
                $notInScope.State | Should -Be 'NotInScope'
                $notInScope.SyncRule | Should -Be 'Finance App Users Export'
                $notInScope.Hint | Should -Be 'Fails on Department'
                $notInScope.Bullets | Should -Be @('Department must equal "Finance" (currently "Engineering")')
                $notInScope.Summary | Should -BeLike 'Jane Smith is not provisioned to Finance App.*'
                @($notInScope.Scoping)[0].Criteria[0].Path | Should -Be '1.1'
            }
        }

        It 'Names an object by its Secondary External ID where it has one, as the portal does' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $mvoId = [guid]::NewGuid()
                Mock Invoke-JIMApi {
                    [PSCustomObject]@{
                        MetaverseObjectId = $mvoId
                        DisplayName       = 'Alice Smith'
                        Connections       = @(
                            [PSCustomObject]@{
                                ConnectedSystemObjectId = [guid]::NewGuid()
                                ConnectedSystemName     = 'Glitterband EMEA'
                                ExternalId              = '599cfaa8-668c-1041-905c-a36b0fa4c127'
                                SecondaryExternalId     = 'CN=Alice Smith,OU=Users,DC=glitterband,DC=local'
                                IsTarget                = $true
                                State                   = 'InSync'
                            },
                            [PSCustomObject]@{
                                ConnectedSystemObjectId    = [guid]::NewGuid()
                                ConnectedSystemName        = 'Bluewater NA'
                                PendingSecondaryExternalId = 'CN=Alice Smith,OU=Users,DC=bluewater,DC=local'
                                IsTarget                   = $true
                                State                      = 'ProvisioningExportPending'
                            }
                        )
                        NotConnected      = $null
                    }
                }

                $results = @(Get-JIMMetaverseObjectConnection -Id $mvoId)

                $results[0].Object | Should -Be 'CN=Alice Smith,OU=Users,DC=glitterband,DC=local'
                $results[0].ExternalId | Should -Be '599cfaa8-668c-1041-905c-a36b0fa4c127'
                $results[0].SecondaryExternalId | Should -Be 'CN=Alice Smith,OU=Users,DC=glitterband,DC=local'
                $results[1].Object | Should -Be 'CN=Alice Smith,OU=Users,DC=bluewater,DC=local'
                $results[1].ExternalId | Should -BeNullOrEmpty
                $results[1].PendingSecondaryExternalId | Should -Be 'CN=Alice Smith,OU=Users,DC=bluewater,DC=local'
            }
        }

        It 'Lets failing criteria be filtered without walking the tree' {
            InModuleScope JIM -Parameters @{ Response = (New-ConnectionsResponse -MetaverseObjectId ([guid]::NewGuid())) } {
                param($Response)
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { $Response }

                $failing = Get-JIMMetaverseObjectConnection -Id $Response.MetaverseObjectId -IncludeNotConnected |
                    ForEach-Object { $_.Scoping } | ForEach-Object { $_.Criteria } | Where-Object { -not $_.Met }

                @($failing).Count | Should -Be 1
                @($failing)[0].AttributeName | Should -Be 'Department'
            }
        }

        It 'Filters by -ConnectedSystemName case-insensitively' {
            InModuleScope JIM -Parameters @{ Response = (New-ConnectionsResponse -MetaverseObjectId ([guid]::NewGuid())) } {
                param($Response)
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { $Response }

                $results = @(Get-JIMMetaverseObjectConnection -Id $Response.MetaverseObjectId -IncludeNotConnected -ConnectedSystemName 'finance app')

                $results.Count | Should -Be 1
                $results[0].SyncRule | Should -Be 'Finance App Users Export'
            }
        }

        It 'Errors when -ConnectedSystemName matches nothing' {
            InModuleScope JIM -Parameters @{ Response = (New-ConnectionsResponse -MetaverseObjectId ([guid]::NewGuid())) } {
                param($Response)
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { $Response }

                { Get-JIMMetaverseObjectConnection -Id $Response.MetaverseObjectId -ConnectedSystemName 'Nowhere' -ErrorAction Stop } |
                    Should -Throw "*No connection to a Connected System named 'Nowhere'*"
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll { $help = Get-Help Get-JIMMetaverseObjectConnection -Full }

        It 'Should have a synopsis' { $help.Synopsis | Should -Not -BeNullOrEmpty }
        It 'Should have examples' { $help.Examples.Example.Count | Should -BeGreaterThan 0 }
        It 'Should have related links' { $help.RelatedLinks | Should -Not -BeNullOrEmpty }
        It 'Should document its output shape' { $help.returnValues | Out-String | Should -Match 'ConnectedSystem' }
    }
}

Describe 'Get-JIMGeneratedValue' {

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Get-JIMGeneratedValue
        }

        It 'Should have a MetaverseObjectId parameter that accepts a Guid' {
            $command.Parameters['MetaverseObjectId'].ParameterType.Name | Should -Be 'Guid'
        }

        It 'Should require MetaverseObjectId' {
            $command.Parameters['MetaverseObjectId'].Attributes |
                Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] } |
                ForEach-Object { $_.Mandatory } | Should -Contain $true
        }

        It 'Should accept pipeline input by property name' {
            $command.Parameters['MetaverseObjectId'].Attributes |
                Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] } |
                ForEach-Object { $_.ValueFromPipelineByPropertyName } | Should -Contain $true
        }

        It 'Should alias MetaverseObjectId to Id, so a Metaverse Object pipes straight in' {
            $command.Parameters['MetaverseObjectId'].Aliases | Should -Contain 'Id'
        }
    }

    Context 'Request composition' {

        It 'Requests the Metaverse Object-scoped generated-values endpoint' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $id = [guid]'8f1c2d3e-4a5b-6c7d-8e9f-0a1b2c3d4e5f'
                Mock Invoke-JIMApi { @() }

                Get-JIMGeneratedValue -MetaverseObjectId $id | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -eq "/api/v1/metaverse/objects/$id/generated-values"
                }
            }
        }

        It 'Emits one object per generated value' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    @(
                        [PSCustomObject]@{ AssignmentId = [guid]::NewGuid(); AttributeName = 'Account Name'; Value = 'j.smith'; TokenKind = 'OnlyIfTaken' }
                        [PSCustomObject]@{ AssignmentId = [guid]::NewGuid(); AttributeName = 'Employee Number'; Value = '100042'; TokenKind = 'Sequence' }
                    )
                }

                $results = @(Get-JIMGeneratedValue -MetaverseObjectId ([guid]::NewGuid()))

                $results.Count | Should -Be 2
                $results[0].AttributeName | Should -Be 'Account Name'
                $results[1].AttributeName | Should -Be 'Employee Number'
            }
        }

        It 'Pipes a Metaverse Object straight in via its Id property' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $id = [guid]::NewGuid()
                Mock Invoke-JIMApi { @() }

                [PSCustomObject]@{ Id = $id } | Get-JIMGeneratedValue | Out-Null

                Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -eq "/api/v1/metaverse/objects/$id/generated-values"
                }
            }
        }

        It 'Requires a connection' {
            InModuleScope JIM {
                $script:JIMConnection = $null
                Mock Invoke-JIMApi { @() }

                Get-JIMGeneratedValue -MetaverseObjectId ([guid]::NewGuid()) -ErrorAction SilentlyContinue -ErrorVariable err | Out-Null

                Should -Invoke Invoke-JIMApi -Times 0 -Exactly
                $err | Should -Not -BeNullOrEmpty
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll { $help = Get-Help Get-JIMGeneratedValue -Full }

        It 'Should have a synopsis' { $help.Synopsis | Should -Not -BeNullOrEmpty }
        It 'Should have examples' { $help.Examples.Example.Count | Should -BeGreaterThan 0 }
        It 'Should have related links' { $help.RelatedLinks | Should -Not -BeNullOrEmpty }
    }
}

Describe 'Get-JIMRetiredGeneratedValue' {

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Get-JIMRetiredGeneratedValue
        }

        It 'Should offer a parameter set per way of naming the attribute' {
            $command.ParameterSets.Name | Should -Contain 'ByMetaverseAttributeId'
            $command.ParameterSets.Name | Should -Contain 'ByMetaverseAttributeName'
            $command.ParameterSets.Name | Should -Contain 'ByConnectedSystemAttribute'
        }

        It 'Should alias MetaverseAttributeId to Id, so a Metaverse Attribute pipes straight in' {
            $command.Parameters['MetaverseAttributeId'].Aliases | Should -Contain 'Id'
        }

        It 'Should have an optional Search parameter' {
            $command.Parameters['Search'].ParameterType.Name | Should -Be 'String'
        }
    }

    Context 'Request composition' {

        It 'Reads every page of the Metaverse Attribute endpoint' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Get-JIMPagedItems { , @() }

                Get-JIMRetiredGeneratedValue -MetaverseAttributeId 6 | Out-Null

                Should -Invoke Get-JIMPagedItems -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -eq '/api/v1/metaverse/attributes/6/retired-generated-values'
                }
            }
        }

        It 'Passes Search as an encoded query parameter' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Get-JIMPagedItems { , @() }

                Get-JIMRetiredGeneratedValue -MetaverseAttributeId 6 -Search 'o''brien & co' | Out-Null

                Should -Invoke Get-JIMPagedItems -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -eq '/api/v1/metaverse/attributes/6/retired-generated-values?search=o%27brien%20%26%20co'
                }
            }
        }

        It 'Resolves a Metaverse Attribute name to its id' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Resolve-JIMMetaverseAttribute { [PSCustomObject]@{ id = 42; name = 'Account Name' } }
                Mock Get-JIMPagedItems { , @() }

                Get-JIMRetiredGeneratedValue -MetaverseAttributeName 'Account Name' | Out-Null

                Should -Invoke Resolve-JIMMetaverseAttribute -Times 1 -Exactly -ParameterFilter { $Name -eq 'Account Name' }
                Should -Invoke Get-JIMPagedItems -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -eq '/api/v1/metaverse/attributes/42/retired-generated-values'
                }
            }
        }

        It 'Reads a Connected System attribute''s register for an export flow' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Get-JIMPagedItems { , @() }

                Get-JIMRetiredGeneratedValue -ConnectedSystemId 3 -ObjectTypeId 7 -AttributeId 70 | Out-Null

                Should -Invoke Get-JIMPagedItems -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -eq '/api/v1/synchronisation/connected-systems/3/object-types/7/attributes/70/retired-generated-values'
                }
            }
        }

        It 'Pipes a Metaverse Attribute straight in via its Id property' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Get-JIMPagedItems { , @() }

                [PSCustomObject]@{ Id = 9; Name = 'Employee Number' } | Get-JIMRetiredGeneratedValue | Out-Null

                Should -Invoke Get-JIMPagedItems -Times 1 -Exactly -ParameterFilter {
                    $Endpoint -eq '/api/v1/metaverse/attributes/9/retired-generated-values'
                }
            }
        }

        It 'Emits one object per retired value' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Get-JIMPagedItems {
                    , @(
                        [PSCustomObject]@{ Value = 'marisol.fenwick1'; Reason = 'ObjectDeleted'; FromObjectDisplayName = 'Marisol Fenwick' }
                        [PSCustomObject]@{ Value = 'j.okafor'; Reason = 'Superseded'; FromObjectDisplayName = 'Jide Okafor' }
                    )
                }

                $results = @(Get-JIMRetiredGeneratedValue -MetaverseAttributeId 6)

                $results.Count | Should -Be 2
                $results[0].Value | Should -Be 'marisol.fenwick1'
                $results[1].Reason | Should -Be 'Superseded'
            }
        }

        It 'Adds a HeldBy that marks a deleted holder' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Get-JIMPagedItems {
                    , @(
                        [PSCustomObject]@{ Value = 'marisol.fenwick1'; FromObjectDisplayName = 'Marisol Fenwick'; FromObjectExists = $false }
                        [PSCustomObject]@{ Value = 'j.okafor'; FromObjectDisplayName = 'Jide Okafor'; FromObjectExists = $true }
                    )
                }

                $results = @(Get-JIMRetiredGeneratedValue -MetaverseAttributeId 6)

                $results[0].HeldBy | Should -Be 'Marisol Fenwick (deleted)'
                $results[1].HeldBy | Should -Be 'Jide Okafor'
            }
        }

        It 'Requires a connection' {
            InModuleScope JIM {
                $script:JIMConnection = $null
                Mock Get-JIMPagedItems { , @() }

                Get-JIMRetiredGeneratedValue -MetaverseAttributeId 6 -ErrorAction SilentlyContinue -ErrorVariable err | Out-Null

                Should -Invoke Get-JIMPagedItems -Times 0 -Exactly
                $err | Should -Not -BeNullOrEmpty
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll { $help = Get-Help Get-JIMRetiredGeneratedValue -Full }

        It 'Should have a synopsis' { $help.Synopsis | Should -Not -BeNullOrEmpty }
        It 'Should have examples' { $help.Examples.Example.Count | Should -BeGreaterThan 0 }
        It 'Should have related links' { $help.RelatedLinks | Should -Not -BeNullOrEmpty }
    }
}
