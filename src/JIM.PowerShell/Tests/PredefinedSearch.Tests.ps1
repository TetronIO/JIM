# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

BeforeAll {
    $ModulePath = Join-Path $PSScriptRoot '..' 'JIM.psd1'
    Import-Module $ModulePath -Force -ErrorAction Stop
}

Describe 'Get-JIMPredefinedSearch' {

    BeforeAll {
        # The endpoint answers with a plain list, not a page with an items property.
        Mock -ModuleName JIM Invoke-JIMApi {
            , @(
                [pscustomobject]@{ Uri = 'distribution-groups' }
                [pscustomobject]@{ Uri = 'people' }
                [pscustomobject]@{ Uri = 'security-groups' }
            )
        }
        InModuleScope JIM { $script:JIMConnection = @{ Url = 'https://jim.example.com' } }
    }

    AfterAll {
        InModuleScope JIM { $script:JIMConnection = $null }
    }

    It 'Returns every search when none is named' {
        (Get-JIMPredefinedSearch).Uri | Should -Be @('distribution-groups', 'people', 'security-groups')
    }

    It 'Returns the searches a wildcard URI matches' {
        (Get-JIMPredefinedSearch -Uri '*-groups').Uri | Should -Be @('distribution-groups', 'security-groups')
    }
}

Describe 'Set-JIMPredefinedSearch default sort' {

    BeforeAll {
        InModuleScope JIM { $script:JIMConnection = @{ Url = 'https://jim.example.com' } }
    }

    AfterAll {
        InModuleScope JIM { $script:JIMConnection = $null }
    }

    BeforeEach {
        Mock -ModuleName JIM Invoke-JIMApi { $script:body = $Body }
        Mock -ModuleName JIM Resolve-JIMMetaverseAttribute { [pscustomobject]@{ id = 7; name = $Name } }
    }

    It 'Sends a sort by attribute ID, ascending unless told otherwise' {
        Set-JIMPredefinedSearch -Id 3 -DefaultSortAttributeId 12 -Confirm:$false

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $Method -eq 'PATCH' -and $Body.defaultSort.metaverseAttributeId -eq 12 -and $Body.defaultSort.descending -eq $false -and
                -not $Body.defaultSort.ContainsKey('objectProperty') -and -not $Body.ContainsKey('clearDefaultSort')
        }
    }

    It 'Resolves a sort attribute named rather than numbered' {
        Set-JIMPredefinedSearch -Id 3 -DefaultSortAttributeName 'Employee End Date' -DefaultSortDirection desc -Confirm:$false

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $Body.defaultSort.metaverseAttributeId -eq 7 -and $Body.defaultSort.descending -eq $true
        }
    }

    It 'Sends a sort by a date of the Metaverse Object' {
        Set-JIMPredefinedSearch -Id 3 -DefaultSortProperty Created -Confirm:$false

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $Body.defaultSort.objectProperty -eq 'Created' -and -not $Body.defaultSort.ContainsKey('metaverseAttributeId')
        }
    }

    It 'Sends a sort by the date each object was last updated' {
        Set-JIMPredefinedSearch -Id 3 -DefaultSortProperty LastUpdated -DefaultSortDirection desc -Confirm:$false

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $Body.defaultSort.objectProperty -eq 'LastUpdated' -and $Body.defaultSort.descending -eq $true
        }
    }

    It 'Asks for the sort to be cleared' {
        Set-JIMPredefinedSearch -Id 3 -ClearDefaultSort -Confirm:$false

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $Body.clearDefaultSort -eq $true -and -not $Body.ContainsKey('defaultSort')
        }
    }

    It 'Refuses <Case> before any request' -ForEach @(
        @{ Case = 'two sort columns'; Parameters = @{ DefaultSortAttributeId = 1; DefaultSortAttributeName = 'Department' } }
        @{ Case = 'an attribute and a date'; Parameters = @{ DefaultSortAttributeName = 'Department'; DefaultSortProperty = 'Created' } }
        @{ Case = 'setting and clearing'; Parameters = @{ DefaultSortProperty = 'Created'; ClearDefaultSort = $true } }
        @{ Case = 'clearing with a direction'; Parameters = @{ ClearDefaultSort = $true; DefaultSortDirection = 'desc' } }
        @{ Case = 'a direction with nothing to sort by'; Parameters = @{ DefaultSortDirection = 'desc'; IsEnabled = $true } }
    ) {
        Set-JIMPredefinedSearch -Id 3 @Parameters -Confirm:$false -ErrorAction SilentlyContinue -ErrorVariable failure

        $failure | Should -Not -BeNullOrEmpty
        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 0 -Exactly
        Should -Invoke -ModuleName JIM Resolve-JIMMetaverseAttribute -Times 0 -Exactly
    }
}

Describe 'New-JIMPredefinedSearch' {

    BeforeAll {
        InModuleScope JIM { $script:JIMConnection = @{ Url = 'https://jim.example.com' } }
    }

    AfterAll {
        InModuleScope JIM { $script:JIMConnection = $null }
    }

    BeforeEach {
        Mock -ModuleName JIM Invoke-JIMApi { [pscustomobject]@{ id = 42; name = 'Starters' } }
        Mock -ModuleName JIM Resolve-JIMMetaverseObjectType { [pscustomobject]@{ id = 1; name = $Name } }
        Mock -ModuleName JIM Resolve-JIMMetaverseAttribute { [pscustomobject]@{ id = @{ 'Display Name' = 8; 'Department' = 9 }[$Name]; name = $Name } }
    }

    It 'Posts the search with its columns in the order given and returns it' {
        $result = New-JIMPredefinedSearch -Name 'Starters' -Uri 'starters' -ObjectTypeId 1 -ColumnAttributeId 9, 8 -Confirm:$false

        $result.id | Should -Be 42
        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $Method -eq 'POST' -and $Endpoint -eq '/api/v1/predefined-searches' -and $Body.name -eq 'Starters' -and $Body.uri -eq 'starters' -and
                $Body.metaverseObjectTypeId -eq 1 -and ($Body.columnAttributeIds -join ',') -eq '9,8' -and
                -not $Body.ContainsKey('isEnabled') -and -not $Body.ContainsKey('defaultSort') -and -not $Body.ContainsKey('changeReason')
        }
    }

    It 'Resolves the Object Type, the columns and the sort by name' {
        New-JIMPredefinedSearch -Name 'Starters' -Uri 'starters' -ObjectTypeName 'User' -ColumnAttributeName 'Display Name', 'Department' `
            -DefaultSortAttributeName 'Department' -DefaultSortDirection desc -IsEnabled $false -ChangeReason 'CHG1' -Confirm:$false

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $Body.metaverseObjectTypeId -eq 1 -and ($Body.columnAttributeIds -join ',') -eq '8,9' -and
                $Body.defaultSort.metaverseAttributeId -eq 9 -and $Body.defaultSort.descending -eq $true -and
                $Body.isEnabled -eq $false -and $Body.changeReason -eq 'CHG1'
        }
    }

    It 'Creates nothing under -WhatIf' {
        New-JIMPredefinedSearch -Name 'Starters' -Uri 'starters' -ObjectTypeId 1 -ColumnAttributeId 8 -WhatIf

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 0 -Exactly
    }

    It 'Sends criteria groups nested as given, resolving attributes by name' {
        New-JIMPredefinedSearch -Name 'S' -Uri 's' -ObjectTypeId 1 -ColumnAttributeId 8 -Confirm:$false -CriteriaGroup @(
            @{
                Type        = 'Any'
                Criteria    = @(
                    @{ MetaverseAttributeName = 'Department'; ComparisonType = 'Equals'; StringValue = 'Finance'; CaseSensitive = $false }
                )
                ChildGroups = @(
                    @{ Criteria = @{ MetaverseAttributeId = 8; ComparisonType = 'LessThan'; RelativeCount = 7; RelativeUnit = 'Days'; RelativeDirection = 'Ago' } }
                )
            }
        )

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $group = $Body.criteriaGroups[0]
            $child = $group.childGroups[0]
            $Body.criteriaGroups -is [array] -and $group.type -eq 'Any' -and
                $group.criteria[0].metaverseAttributeId -eq 9 -and $group.criteria[0].stringValue -eq 'Finance' -and
                $group.criteria[0].caseSensitive -eq $false -and -not $group.criteria[0].ContainsKey('metaverseAttributeName') -and
                $child.type -eq 'All' -and $child.criteria -is [array] -and $child.criteria[0].metaverseAttributeId -eq 8 -and
                $child.criteria[0].valueMode -eq 'Relative' -and $child.criteria[0].relativeCount -eq 7
        }
    }

    It 'Accepts a group given as an object, and sends a date in ISO 8601' {
        $group = [pscustomobject]@{ Type = 'All'; Criteria = @([pscustomobject]@{ MetaverseAttributeId = 8; ComparisonType = 'GreaterThan'; DateTimeValue = [datetime]::new(2030, 1, 2, 0, 0, 0, [System.DateTimeKind]::Utc) }) }

        New-JIMPredefinedSearch -Name 'S' -Uri 's' -ObjectTypeId 1 -ColumnAttributeId 8 -CriteriaGroup $group -Confirm:$false

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $Body.criteriaGroups[0].criteria[0].dateTimeValue -eq '2030-01-02T00:00:00.0000000Z'
        }
    }

    It 'Sends a criterion on a date of the Metaverse Object, naming no attribute, and a sort by it' {
        New-JIMPredefinedSearch -Name 'S' -Uri 's' -ObjectTypeId 1 -ColumnAttributeId 8 -DefaultSortProperty LastUpdated -Confirm:$false -CriteriaGroup @{
            Criteria = @{ ObjectProperty = 'Created'; ComparisonType = 'GreaterThan'; RelativeCount = 7; RelativeUnit = 'Days'; RelativeDirection = 'Ago' }
        }

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $criterion = $Body.criteriaGroups[0].criteria[0]
            $criterion.objectProperty -eq 'Created' -and -not $criterion.ContainsKey('metaverseAttributeId') -and
                $criterion.valueMode -eq 'Relative' -and $Body.defaultSort.objectProperty -eq 'LastUpdated'
        }
    }

    It 'Refuses <Case>, and creates nothing' -ForEach @(
        @{ Case = 'a misspelt key'; Group = @{ Criteria = @{ MetaverseAttributeId = 8; ComparisonType = 'Equals'; StringVal = 'x' } } }
        @{ Case = 'a criterion with no attribute'; Group = @{ Criteria = @{ ComparisonType = 'HasValue' } } }
        @{ Case = 'a criterion with an attribute id and a date'; Group = @{ Criteria = @{ MetaverseAttributeId = 8; ObjectProperty = 'Created'; ComparisonType = 'HasValue' } } }
        @{ Case = 'a criterion with an attribute name and a date'; Group = @{ Criteria = @{ MetaverseAttributeName = 'Department'; ObjectProperty = 'Created'; ComparisonType = 'HasValue' } } }
        @{ Case = 'a criterion with no comparison'; Group = @{ Criteria = @{ MetaverseAttributeId = 8 } } }
    ) {
        New-JIMPredefinedSearch -Name 'S' -Uri 's' -ObjectTypeId 1 -ColumnAttributeId 8 -CriteriaGroup $Group `
            -ErrorVariable failure -ErrorAction SilentlyContinue -Confirm:$false

        $failure | Should -Not -BeNullOrEmpty
        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 0 -Exactly
    }

    It 'Sends whether the search is the default for its type only when asked' {
        New-JIMPredefinedSearch -Name 'S' -Uri 's' -ObjectTypeId 1 -ColumnAttributeId 8 -IsDefaultForMetaverseObjectType $true -Confirm:$false
        New-JIMPredefinedSearch -Name 'T' -Uri 't' -ObjectTypeId 1 -ColumnAttributeId 8 -Confirm:$false

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter { $Body.name -eq 'S' -and $Body.isDefaultForMetaverseObjectType -eq $true }
        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter { $Body.name -eq 'T' -and -not $Body.ContainsKey('isDefaultForMetaverseObjectType') -and -not $Body.ContainsKey('criteriaGroups') }
    }

    It 'Refuses two kinds of default sort' {
        New-JIMPredefinedSearch -Name 'S' -Uri 's' -ObjectTypeId 1 -ColumnAttributeId 8 -DefaultSortAttributeId 8 -DefaultSortProperty Created `
            -ErrorVariable failure -ErrorAction SilentlyContinue -Confirm:$false

        $failure | Should -Not -BeNullOrEmpty
        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 0 -Exactly
    }
}

Describe 'Set-JIMPredefinedSearch name, URI and columns' {

    BeforeAll {
        InModuleScope JIM { $script:JIMConnection = @{ Url = 'https://jim.example.com' } }
    }

    AfterAll {
        InModuleScope JIM { $script:JIMConnection = $null }
    }

    BeforeEach {
        Mock -ModuleName JIM Invoke-JIMApi { }
        Mock -ModuleName JIM Resolve-JIMMetaverseAttribute { [pscustomobject]@{ id = @{ 'Display Name' = 8; 'Department' = 9 }[$Name]; name = $Name } }
    }

    It 'Sends the name, URI and columns by ID' {
        Set-JIMPredefinedSearch -Id 3 -Name 'Starters' -Uri 'starters' -ColumnAttributeId 9, 8 -Confirm:$false

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $Method -eq 'PATCH' -and $Body.name -eq 'Starters' -and $Body.uri -eq 'starters' -and ($Body.columnAttributeIds -join ',') -eq '9,8'
        }
    }

    It 'Resolves columns by name, keeping one column as a list' {
        Set-JIMPredefinedSearch -Id 3 -ColumnAttributeName 'Department' -Confirm:$false

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $Body.columnAttributeIds -is [array] -and ($Body.columnAttributeIds -join ',') -eq '9' -and -not $Body.ContainsKey('name')
        }
    }

    It 'Sends whether the search is the default for its type, including $false' {
        Set-JIMPredefinedSearch -Id 3 -IsDefaultForMetaverseObjectType $false -Confirm:$false

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $Method -eq 'PATCH' -and $Body.isDefaultForMetaverseObjectType -eq $false -and $Body.Count -eq 1
        }
    }

    It 'Refuses columns given both by ID and by name' {
        Set-JIMPredefinedSearch -Id 3 -ColumnAttributeId 8 -ColumnAttributeName 'Department' -ErrorVariable failure -ErrorAction SilentlyContinue -Confirm:$false

        $failure | Should -Not -BeNullOrEmpty
        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 0 -Exactly
    }
}

Describe 'Remove-JIMPredefinedSearch' {

    BeforeAll {
        InModuleScope JIM { $script:JIMConnection = @{ Url = 'https://jim.example.com' } }
    }

    AfterAll {
        InModuleScope JIM { $script:JIMConnection = $null }
    }

    BeforeEach {
        Mock -ModuleName JIM Invoke-JIMApi { if ($Method -ne 'DELETE') { [pscustomobject]@{ id = 3; name = 'Starters' } } }
    }

    It 'Deletes by ID, with the reason on the query string' {
        Remove-JIMPredefinedSearch -Id 3 -ChangeReason 'No longer used (CHG 1)' -Force

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $Method -eq 'DELETE' -and $Endpoint -eq '/api/v1/predefined-searches/3?changeReason=No%20longer%20used%20%28CHG%201%29'
        }
    }

    It 'Accepts a search from the pipeline' {
        [pscustomobject]@{ Id = 3 } | Remove-JIMPredefinedSearch -Force

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 1 -Exactly -ParameterFilter {
            $Method -eq 'DELETE' -and $Endpoint -eq '/api/v1/predefined-searches/3'
        }
    }

    It 'Deletes nothing under -WhatIf, even with -Force' {
        Remove-JIMPredefinedSearch -Id 3 -Force -WhatIf

        Should -Invoke -ModuleName JIM Invoke-JIMApi -Times 0 -Exactly -ParameterFilter { $Method -eq 'DELETE' }
    }

    It 'Is a high impact action' {
        $attribute = (Get-Command Remove-JIMPredefinedSearch).ScriptBlock.Attributes.Where({ $_ -is [System.Management.Automation.CmdletBindingAttribute] })

        $attribute.ConfirmImpact | Should -Be 'High'
    }
}

Describe 'Invoke-JIMApi request bodies' {

    BeforeAll {
        InModuleScope JIM { $script:JIMConnection = @{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey'; ApiKey = 'jim_test' } }
    }

    AfterAll {
        InModuleScope JIM { $script:JIMConnection = $null }
    }

    It 'Sends a deeply nested body whole' {
        Mock -ModuleName JIM Invoke-RestMethod { $Body }

        $sent = InModuleScope JIM {
            $body = @{ value = 'bottom' }
            foreach ($i in 1..24) { $body = @{ childGroups = @($body) } }
            Invoke-JIMApi -Endpoint '/api/v1/anything' -Method 'POST' -Body $body
        }

        $sent | Should -Match '"value":\s*"bottom"'
    }
}
