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
                [pscustomobject]@{ Uri = 'people'; IsDeprecated = $false }
                [pscustomobject]@{ Uri = 'security-groups'; IsDeprecated = $false }
                [pscustomobject]@{ Uri = 'service-principals'; IsDeprecated = $true }
            )
        }
        InModuleScope JIM { $script:JIMConnection = @{ Url = 'https://jim.example.com' } }
    }

    AfterAll {
        InModuleScope JIM { $script:JIMConnection = $null }
    }

    It 'Returns every search when none is named' {
        (Get-JIMPredefinedSearch).Uri | Should -Be @('people', 'security-groups', 'service-principals')
    }

    It 'Returns the searches a wildcard URI matches' {
        (Get-JIMPredefinedSearch -Uri 'se*').Uri | Should -Be @('security-groups', 'service-principals')
    }

    It 'Says which searches are deprecated' {
        Get-JIMPredefinedSearch | Where-Object IsDeprecated | ForEach-Object Uri | Should -Be 'service-principals'
    }
}
