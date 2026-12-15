# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for Scenario-038-Data.ps1: the names Scenario 038 (hybrid and Source of Authority, #3029) gives what it
    creates in Active Directory, which must fit Active Directory's limits and stay inside the run's own organisational
    unit. Neither Active Directory nor Entra ID is called.
#>

BeforeAll {
    Set-StrictMode -Version Latest
    . (Join-Path $PSScriptRoot 'EntraIdConnectorLab-Helpers.ps1')
    . (Join-Path $PSScriptRoot 'Scenario-038-Data.ps1')
    # A GitHub run id and attempt, the longest prefix the scenario meets in Actions.
    $script:ActionsPrefix = 'jimit-452638152201-'
    $script:SyncOu = 'OU=CloudSync,DC=meridian,DC=local'
}

Describe 'Get-Scenario038SamAccountName' {

    It 'fits Active Directory''s 20 characters for every object the scenario makes, from a GitHub run prefix' {
        $names = @('p01', 'p02', 'p03', 'p04', 'staff', 'switched') | ForEach-Object { Get-Scenario038SamAccountName -Prefix $script:ActionsPrefix -Name $_ }

        $names | ForEach-Object { $_.Length | Should -BeLessOrEqual 20 }
    }

    It 'differs between two consecutive GitHub runs' {
        $first = Get-Scenario038SamAccountName -Prefix 'jimit-452638152201-' -Name 'p01'
        $second = Get-Scenario038SamAccountName -Prefix 'jimit-452638152211-' -Name 'p01'

        $first | Should -Not -Be $second
    }

    It 'keeps a short run id whole' {
        Get-Scenario038SamAccountName -Prefix 'jimit-a1b2c3-' -Name 'p01' | Should -Be 'ja1b2c3-p01'
    }

    It 'refuses anything but a run prefix' {
        { Get-Scenario038SamAccountName -Prefix 'jimit-' -Name 'p01' } | Should -Throw '*not a run prefix*'
    }
}

Describe 'Get-Scenario038RunOuDn' {

    It 'puts the run''s unit directly under the synchronised one' {
        Get-Scenario038RunOuDn -Prefix 'jimit-a1b2c3-' -SyncOuDn $script:SyncOu | Should -Be "OU=jimit-a1b2c3,$($script:SyncOu)"
    }
}

Describe 'New-Scenario038People and New-Scenario038Groups' {

    BeforeAll {
        $script:RunOu = Get-Scenario038RunOuDn -Prefix $script:ActionsPrefix -SyncOuDn $script:SyncOu
        $script:People = @(New-Scenario038People -Prefix $script:ActionsPrefix -RunOuDn $script:RunOu)
        $script:Groups = @(New-Scenario038Groups -Prefix $script:ActionsPrefix -RunOuDn $script:RunOu)
    }

    It 'places every object in the run''s own unit, so deleting the unit deletes the run' {
        @($script:People) + @($script:Groups) | ForEach-Object { $_.Dn | Should -BeLike "*,$($script:RunOu)" }
    }

    It 'names every object with the run prefix, which the inbound rules scope on' {
        @($script:People) + @($script:Groups) | ForEach-Object { $_.DisplayName | Should -BeLike "$($script:ActionsPrefix)*" }
    }

    It 'gives every object its own account name' {
        $names = @(@($script:People) + @($script:Groups) | ForEach-Object { $_.SamAccountName })

        @($names | Sort-Object -Unique).Count | Should -Be $names.Count
    }

    It 'lists only the scenario''s own people as members' {
        $keys = @($script:People | ForEach-Object { $_.Key })

        $script:Groups | ForEach-Object { $_.Members | ForEach-Object { $_ | Should -BeIn $keys } }
    }

    It 'makes four people, the fourth switched while the Connected System is not tracking' {
        @($script:People | ForEach-Object { $_.Key }) | Should -Be @('p01', 'p02', 'p03', 'p04')
        ($script:People | Where-Object Key -eq 'p04').Role | Should -Be 'Switched without tracking'
    }

    It 'keeps the person switched without tracking out of both groups, so no group changes with it' {
        $script:Groups | ForEach-Object { $_.Members | Should -Not -Contain 'p04' }
    }
}

Describe 'Test-Scenario038TakeoverBlocked' {

    It 'is true for a tenant with the block on' {
        $synchronisation = [pscustomobject]@{ id = 'tenant'; features = [pscustomobject]@{ blockCloudObjectTakeoverThroughHardMatchEnabled = $true } }

        Test-Scenario038TakeoverBlocked -Synchronisation $synchronisation | Should -BeTrue
    }

    It 'is false for a tenant with the block off, as the lab''s new tenant was found' {
        $synchronisation = [pscustomobject]@{ id = 'tenant'; features = [pscustomobject]@{ blockCloudObjectTakeoverThroughHardMatchEnabled = $false } }

        Test-Scenario038TakeoverBlocked -Synchronisation $synchronisation | Should -BeFalse
    }

    It 'is false when Graph leaves the feature out, or returns nothing' {
        Test-Scenario038TakeoverBlocked -Synchronisation ([pscustomobject]@{ id = 'tenant'; features = [pscustomobject]@{ } }) | Should -BeFalse
        Test-Scenario038TakeoverBlocked -Synchronisation ([pscustomobject]@{ id = 'tenant' }) | Should -BeFalse
        Test-Scenario038TakeoverBlocked -Synchronisation $null | Should -BeFalse
    }
}

Describe 'Get-Scenario038TakeoverBlockReading' {

    It 'says what Graph returned for the feature, so a run records the tenant as it found it' {
        $on = [pscustomobject]@{ id = 'tenant'; features = [pscustomobject]@{ blockCloudObjectTakeoverThroughHardMatchEnabled = $true } }
        $off = [pscustomobject]@{ id = 'tenant'; features = [pscustomobject]@{ blockCloudObjectTakeoverThroughHardMatchEnabled = $false } }

        Get-Scenario038TakeoverBlockReading -Synchronisation $on | Should -Be 'true'
        Get-Scenario038TakeoverBlockReading -Synchronisation $off | Should -Be 'false'
    }

    It 'tells a feature Graph left out from one that is off' {
        Get-Scenario038TakeoverBlockReading -Synchronisation ([pscustomobject]@{ id = 'tenant'; features = [pscustomobject]@{ } }) | Should -Be 'not returned'
        Get-Scenario038TakeoverBlockReading -Synchronisation ([pscustomobject]@{ id = 'tenant' }) | Should -Be 'not returned'
        Get-Scenario038TakeoverBlockReading -Synchronisation $null | Should -Be 'not returned'
    }
}

Describe 'Get-Scenario038TakeoverBlockBody' {

    It 'changes the one feature and nothing else' {
        $body = Get-Scenario038TakeoverBlockBody -Enabled $false

        @($body.Keys) | Should -Be @('features')
        @($body.features.Keys) | Should -Be @('blockCloudObjectTakeoverThroughHardMatchEnabled')
        $body.features.blockCloudObjectTakeoverThroughHardMatchEnabled | Should -BeFalse
    }

    It 'turns the block back on' {
        (Get-Scenario038TakeoverBlockBody -Enabled $true).features.blockCloudObjectTakeoverThroughHardMatchEnabled | Should -BeTrue
    }
}

Describe 'Get-Scenario038ChangeLdif' {

    It 'replaces the description of each object, and nothing else' {
        $ldif = Get-Scenario038ChangeLdif -Dn @('CN=jimit-a1b2c3-Person 02,OU=jimit-a1b2c3,OU=CloudSync,DC=meridian,DC=local', 'CN=jimit-a1b2c3-Switched,OU=jimit-a1b2c3,OU=CloudSync,DC=meridian,DC=local') -Description 'Switched back'

        ($ldif -replace "`r`n", "`n") | Should -Be (@(
                'dn: CN=jimit-a1b2c3-Person 02,OU=jimit-a1b2c3,OU=CloudSync,DC=meridian,DC=local'
                'changetype: modify'
                'replace: description'
                'description: Switched back'
                '-'
                ''
                'dn: CN=jimit-a1b2c3-Switched,OU=jimit-a1b2c3,OU=CloudSync,DC=meridian,DC=local'
                'changetype: modify'
                'replace: description'
                'description: Switched back'
                '-'
                ''
            ) -join "`n")
    }

    It 'refuses a name or a description LDIF would need to encode' {
        { Get-Scenario038ChangeLdif -Dn @('CN=Zoë,OU=CloudSync,DC=meridian,DC=local') -Description 'Switched back' } | Should -Throw '*plain ASCII*'
        { Get-Scenario038ChangeLdif -Dn @('CN=p01,OU=CloudSync,DC=meridian,DC=local') -Description " leading space" } | Should -Throw '*plain ASCII*'
        { Get-Scenario038ChangeLdif -Dn @('CN=p01,OU=CloudSync,DC=meridian,DC=local') -Description "two`nlines" } | Should -Throw '*plain ASCII*'
    }
}
