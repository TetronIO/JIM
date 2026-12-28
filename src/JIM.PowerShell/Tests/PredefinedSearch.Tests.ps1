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
