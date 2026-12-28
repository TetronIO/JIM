# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for Predefined Search criteria-group and criterion cmdlets.
#>

BeforeAll {
    $ModulePath = Join-Path $PSScriptRoot '..' 'JIM.psd1'
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
    Import-Module $ModulePath -Force
}

AfterAll {
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
}

Describe 'Predefined Search criteria cmdlets are exported' {
    It 'Exports <_>' -ForEach @(
        'Get-JIMPredefinedSearchCriteriaGroup'
        'New-JIMPredefinedSearchCriteriaGroup'
        'Set-JIMPredefinedSearchCriteriaGroup'
        'Remove-JIMPredefinedSearchCriteriaGroup'
        'New-JIMPredefinedSearchCriterion'
        'Set-JIMPredefinedSearchCriterion'
        'Remove-JIMPredefinedSearchCriterion'
    ) {
        Get-Command $_ -ErrorAction SilentlyContinue | Should -Not -BeNullOrEmpty
    }
}

Describe 'New-JIMPredefinedSearchCriteriaGroup' {

    BeforeAll { $command = Get-Command New-JIMPredefinedSearchCriteriaGroup }

    It 'Has a mandatory PredefinedSearchId parameter' {
        $param = $command.Parameters['PredefinedSearchId']
        $param.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory } | Should -Not -BeNullOrEmpty
    }

    It 'Restricts Type to All or Any' {
        $vs = $command.Parameters['Type'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
        $vs.ValidValues | Should -Contain 'All'
        $vs.ValidValues | Should -Contain 'Any'
    }

    It 'Supports ShouldProcess' {
        $binding = $command.ScriptBlock.Attributes | Where-Object { $_ -is [System.Management.Automation.CmdletBindingAttribute] }
        $binding.SupportsShouldProcess | Should -BeTrue
    }

    It 'Throws when not connected' {
        Disconnect-JIM
        { New-JIMPredefinedSearchCriteriaGroup -PredefinedSearchId 1 -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
    }

    It 'Has help with examples and links' {
        $help = Get-Help New-JIMPredefinedSearchCriteriaGroup -Full
        $help.Synopsis | Should -Not -BeNullOrEmpty
        $help.Examples.Example.Count | Should -BeGreaterThan 0
        $help.RelatedLinks | Should -Not -BeNullOrEmpty
    }
}

Describe 'New-JIMPredefinedSearchCriterion' {

    BeforeAll { $command = Get-Command New-JIMPredefinedSearchCriterion }

    It 'Has ById and ByName parameter sets' {
        $command.ParameterSets.Name | Should -Contain 'ById'
        $command.ParameterSets.Name | Should -Contain 'ByName'
    }

    It 'Has a mandatory ComparisonType restricted to the supported operators' {
        $vs = $command.Parameters['ComparisonType'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
        foreach ($op in 'Equals','NotEquals','GreaterThan','GreaterThanOrEquals','LessThan','LessThanOrEquals','Contains','StartsWith','HasValue','HasNoValue') {
            $vs.ValidValues | Should -Contain $op
        }
    }

    It 'Does not offer the pattern operators, which Predefined Searches cannot run' {
        $vs = $command.Parameters['ComparisonType'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
        $vs.ValidValues | Should -Not -Contain 'MatchesPattern'
        $vs.ValidValues | Should -Not -Contain 'NotMatchesPattern'
    }

    It 'Has typed value parameters' {
        foreach ($p in 'StringValue','IntValue','LongValue','DecimalValue','DateTimeValue','BoolValue','GuidValue','CaseSensitive') {
            $command.Parameters[$p] | Should -Not -BeNullOrEmpty
        }
    }

    It 'Types DateTimeValue as datetime and GuidValue as guid' {
        $command.Parameters['DateTimeValue'].ParameterType.FullName | Should -Be 'System.DateTime'
        $command.Parameters['GuidValue'].ParameterType.FullName | Should -Be 'System.Guid'
    }

    It 'Types DecimalValue as decimal' {
        $command.Parameters['DecimalValue'].ParameterType.FullName | Should -Be 'System.Decimal'
    }

    It 'Sends decimalValue as a decimal in the request body when -DecimalValue is bound' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1 } }

            New-JIMPredefinedSearchCriterion -PredefinedSearchId 3 -GroupId 10 -MetaverseAttributeId 15 -ComparisonType GreaterThan -DecimalValue 123.456789012345678d -Confirm:$false | Out-Null

            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                $Method -eq 'POST' -and
                $Body.decimalValue -is [decimal] -and
                $Body.decimalValue -eq 123.456789012345678d
            }
        }
    }

    It 'Omits decimalValue from the request body when -DecimalValue is not bound' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ id = 1 } }

            New-JIMPredefinedSearchCriterion -PredefinedSearchId 3 -GroupId 10 -MetaverseAttributeId 15 -ComparisonType Equals -StringValue 'x' -Confirm:$false | Out-Null

            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                $Method -eq 'POST' -and -not $Body.ContainsKey('decimalValue')
            }
        }
    }

    It 'Throws when not connected' {
        Disconnect-JIM
        { New-JIMPredefinedSearchCriterion -PredefinedSearchId 1 -GroupId 1 -MetaverseAttributeId 1 -ComparisonType Equals -StringValue 'x' -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
    }

    It 'Has help with examples and links' {
        $help = Get-Help New-JIMPredefinedSearchCriterion -Full
        $help.Synopsis | Should -Not -BeNullOrEmpty
        $help.Examples.Example.Count | Should -BeGreaterThan 0
        $help.RelatedLinks | Should -Not -BeNullOrEmpty
    }
}

Describe 'Set-JIMPredefinedSearchCriterion' {

    BeforeAll { $command = Get-Command Set-JIMPredefinedSearchCriterion }

    It 'Has a mandatory CriterionId parameter aliased Id' {
        $param = $command.Parameters['CriterionId']
        $param | Should -Not -BeNullOrEmpty
        $param.Aliases | Should -Contain 'Id'
    }

    It 'Has a DecimalValue parameter typed as decimal' {
        $command.Parameters['DecimalValue'] | Should -Not -BeNullOrEmpty
        $command.Parameters['DecimalValue'].ParameterType.FullName | Should -Be 'System.Decimal'
    }

    It 'Sends decimalValue as a decimal in the request body when -DecimalValue is bound' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ id = 15 } }

            Set-JIMPredefinedSearchCriterion -PredefinedSearchId 3 -GroupId 10 -CriterionId 15 -MetaverseAttributeId 7 -ComparisonType LessThanOrEquals -DecimalValue 99999.99d -Confirm:$false | Out-Null

            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                $Method -eq 'PUT' -and
                $Body.decimalValue -is [decimal] -and
                $Body.decimalValue -eq 99999.99d
            }
        }
    }

    # The update keeps a criterion's stored case sensitivity when the request leaves it out (#2051).
    It 'Omits caseSensitive from the request body when -CaseSensitive is not bound' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ id = 15 } }

            Set-JIMPredefinedSearchCriterion -PredefinedSearchId 3 -GroupId 10 -CriterionId 15 -MetaverseAttributeId 7 -ComparisonType Equals -StringValue 'Sales' -Confirm:$false | Out-Null

            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                $Method -eq 'PUT' -and -not $Body.ContainsKey('caseSensitive')
            }
        }
    }

    It 'Sends caseSensitive in the request body when -CaseSensitive is bound' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ id = 15 } }

            Set-JIMPredefinedSearchCriterion -PredefinedSearchId 3 -GroupId 10 -CriterionId 15 -MetaverseAttributeId 7 -ComparisonType Equals -StringValue 'Sales' -CaseSensitive $false -Confirm:$false | Out-Null

            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                $Method -eq 'PUT' -and $Body.ContainsKey('caseSensitive') -and $Body.caseSensitive -eq $false
            }
        }
    }

    It 'Omits decimalValue from the request body when -DecimalValue is not bound' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ id = 15 } }

            Set-JIMPredefinedSearchCriterion -PredefinedSearchId 3 -GroupId 10 -CriterionId 15 -MetaverseAttributeId 7 -ComparisonType Equals -StringValue 'x' -Confirm:$false | Out-Null

            Should -Invoke Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
                $Method -eq 'PUT' -and -not $Body.ContainsKey('decimalValue')
            }
        }
    }

    It 'Throws when not connected' {
        Disconnect-JIM
        { Set-JIMPredefinedSearchCriterion -PredefinedSearchId 1 -GroupId 1 -CriterionId 1 -MetaverseAttributeId 1 -ComparisonType Equals -StringValue 'x' -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
    }
}

Describe 'Predefined Search criteria on a date of the Metaverse Object' {

    BeforeAll {
        InModuleScope JIM { $script:JIMConnection = @{ Url = 'https://jim.example.com' } }
    }

    AfterAll {
        InModuleScope JIM { $script:JIMConnection = $null }
    }

    BeforeEach {
        Mock -ModuleName JIM Invoke-JIMApi { [pscustomobject]@{ id = 15 } }
    }

    It '<_> takes -ObjectProperty, Created or LastUpdated, in place of an attribute' -ForEach @(
        'New-JIMPredefinedSearchCriterion'
        'Set-JIMPredefinedSearchCriterion'
    ) {
        $command = Get-Command $_
        $set = $command.ParameterSets | Where-Object Name -eq 'ByObjectProperty'

        ($command.Parameters['ObjectProperty'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }).ValidValues |
            Should -Be @('Created', 'LastUpdated')
        $set.Parameters.Name | Should -Contain 'ObjectProperty'
        $set.Parameters.Name | Should -Not -Contain 'MetaverseAttributeId'
        $set.Parameters.Name | Should -Not -Contain 'MetaverseAttributeName'
    }

    It 'New-JIMPredefinedSearchCriterion sends the date and no attribute' {
        New-JIMPredefinedSearchCriterion -PredefinedSearchId 3 -GroupId 10 -ObjectProperty LastUpdated -ComparisonType HasNoValue -Confirm:$false

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $Method -eq 'POST' -and $Body.objectProperty -eq 'LastUpdated' -and -not $Body.ContainsKey('metaverseAttributeId')
        }
    }

    It 'Set-JIMPredefinedSearchCriterion sends the date and no attribute' {
        Set-JIMPredefinedSearchCriterion -PredefinedSearchId 3 -GroupId 10 -CriterionId 15 -ObjectProperty Created -ComparisonType LessThan `
            -DateTimeValue ([datetime]::new(2030, 1, 2, 0, 0, 0, [System.DateTimeKind]::Utc)) -Confirm:$false

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $Method -eq 'PUT' -and $Body.objectProperty -eq 'Created' -and -not $Body.ContainsKey('metaverseAttributeId') -and
                $Body.dateTimeValue -eq '2030-01-02T00:00:00.0000000Z'
        }
    }

    It '<_> refuses an attribute and a date together' -ForEach @(
        'New-JIMPredefinedSearchCriterion'
        'Set-JIMPredefinedSearchCriterion'
    ) {
        $parameters = @{ PredefinedSearchId = 3; GroupId = 10; MetaverseAttributeId = 7; ObjectProperty = 'Created'; ComparisonType = 'HasValue' }
        if ($_ -like 'Set-*') { $parameters.CriterionId = 15 }

        { & $_ @parameters -Confirm:$false } | Should -Throw '*Parameter set cannot be resolved*'
        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 0 -Exactly
    }
}

Describe 'Relative date parameters' {

    It '<_> exposes ValueMode, RelativeCount, RelativeUnit and RelativeDirection' -ForEach @(
        'New-JIMPredefinedSearchCriterion'
        'Set-JIMPredefinedSearchCriterion'
        'New-JIMScopingCriterion'
        'Set-JIMScopingCriterion'
    ) {
        $command = Get-Command $_
        foreach ($p in 'ValueMode', 'RelativeCount', 'RelativeUnit', 'RelativeDirection') {
            $command.Parameters[$p] | Should -Not -BeNullOrEmpty
        }
    }

    It 'New-JIMPredefinedSearchCriterion restricts ValueMode, RelativeUnit and RelativeDirection' {
        $command = Get-Command New-JIMPredefinedSearchCriterion
        ($command.Parameters['ValueMode'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }).ValidValues | Should -Contain 'Relative'
        ($command.Parameters['RelativeUnit'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }).ValidValues | Should -Contain 'Days'
        ($command.Parameters['RelativeDirection'].Attributes | Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }).ValidValues | Should -Contain 'FromNow'
    }
}

Describe 'Set-JIMScopingCriterion' {

    BeforeAll { $command = Get-Command Set-JIMScopingCriterion }

    It 'Has a mandatory CriterionId parameter aliased Id' {
        $param = $command.Parameters['CriterionId']
        $param | Should -Not -BeNullOrEmpty
        $param.Aliases | Should -Contain 'Id'
    }

    It 'Throws when not connected' {
        Disconnect-JIM
        { Set-JIMScopingCriterion -SyncRuleId 1 -GroupId 1 -CriterionId 1 -MetaverseAttributeId 1 -ComparisonType Equals -StringValue 'x' -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
    }
}

Describe 'Remove-JIMPredefinedSearchCriterion' {

    BeforeAll { $command = Get-Command Remove-JIMPredefinedSearchCriterion }

    It 'Supports ShouldProcess with High confirm impact' {
        $binding = $command.ScriptBlock.Attributes | Where-Object { $_ -is [System.Management.Automation.CmdletBindingAttribute] }
        $binding.SupportsShouldProcess | Should -BeTrue
        $binding.ConfirmImpact | Should -Be 'High'
    }

    It 'Throws when not connected' {
        Disconnect-JIM
        { Remove-JIMPredefinedSearchCriterion -PredefinedSearchId 1 -GroupId 1 -CriterionId 1 -Confirm:$false -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
    }
}
