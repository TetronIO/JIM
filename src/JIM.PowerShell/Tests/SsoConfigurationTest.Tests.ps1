# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for Test-JIMSsoConfiguration (#3151): testing sign-in settings before they are applied.
#>

BeforeAll {
    $ModulePath = Join-Path $PSScriptRoot '..' 'JIM.psd1'
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
    Import-Module $ModulePath -Force
}

AfterAll {
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
}

Describe 'Test-JIMSsoConfiguration' {

    It 'Should throw when not connected' {
        Disconnect-JIM
        { Test-JIMSsoConfiguration -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
    }

    It 'With no parameters, tests the settings JIM is running with' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ passed = $true; failedCount = 0; warningCount = 0; checks = @() } }

            $result = Test-JIMSsoConfiguration

            $result.passed | Should -BeTrue
            Should -Invoke Invoke-JIMApi -Times 1 -ParameterFilter {
                $Endpoint -eq '/api/v1/auth/sso-configuration-test' -and $Method -eq 'POST' -and $Body.Count -eq 0
            }
        }
    }

    It 'Sends only the settings given, by their API names' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ passed = $true; checks = @() } }

            Test-JIMSsoConfiguration -Authority 'https://idp.example.com/realms/jim' -ClaimType 'sub' -MetaverseAttribute 'Subject Identifier' -InitialAdmin 'admin' | Out-Null

            Should -Invoke Invoke-JIMApi -Times 1 -ParameterFilter {
                $Body.authority -eq 'https://idp.example.com/realms/jim' -and
                $Body.claimType -eq 'sub' -and
                $Body.metaverseAttribute -eq 'Subject Identifier' -and
                $Body.initialAdmin -eq 'admin' -and
                -not $Body.ContainsKey('clientId') -and
                -not $Body.ContainsKey('secret') -and
                -not $Body.ContainsKey('apiScope')
            }
        }
    }

    It 'Sends an empty value given explicitly, so the test treats that setting as empty' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ passed = $false; checks = @() } }

            Test-JIMSsoConfiguration -ApiScope '' | Out-Null

            Should -Invoke Invoke-JIMApi -Times 1 -ParameterFilter { $Body.ContainsKey('apiScope') -and $Body.apiScope -eq '' }
        }
    }

    It 'Takes the client secret as a SecureString and sends its value' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ passed = $true; checks = @() } }
            $secret = ConvertTo-SecureString -String 's3cr3t-value' -AsPlainText -Force

            Test-JIMSsoConfiguration -ClientSecret $secret | Out-Null

            Should -Invoke Invoke-JIMApi -Times 1 -ParameterFilter { $Body.secret -eq 's3cr3t-value' }
        }
    }

    It 'Refuses a client secret given as plain text' {
        { Test-JIMSsoConfiguration -ClientSecret 'plain-text' -ErrorAction Stop } | Should -Throw
    }

    It 'Reports a failure as an error' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { throw 'Forbidden' }

            { Test-JIMSsoConfiguration -ErrorAction Stop } | Should -Throw '*test the sign-in settings*'
        }
    }

    It 'Has help with examples' {
        (Get-Help Test-JIMSsoConfiguration -Full).Examples.Example.Count | Should -BeGreaterThan 0
    }
}
