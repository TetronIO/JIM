# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for Get-ScenarioTemplateSummary: the object counts the template menu shows for the chosen scenario.
#>

BeforeAll {
    . "$PSScriptRoot/Test-Helpers.ps1"
    . "$PSScriptRoot/Test-GroupHelpers.ps1"
    . "$PSScriptRoot/Scenario32-Helpers.ps1"
    . "$PSScriptRoot/Get-ScenarioTemplateSummary.ps1"
}

Describe 'Get-ScenarioTemplateSummary' {
    It 'gives no group count for Scenario <_>, which synchronises no groups' -ForEach 1, 5, 7, 9, 41 {
        $summary = Get-ScenarioTemplateSummary -ScenarioNumber $_ -Template Medium
        $summary | Should -Match ('{0:N0}' -f (Get-TemplateScale -Template Medium).Users)
        $summary | Should -Not -Match 'group'
    }

    It 'gives the group count Scenario 008 creates, not the shared template''s' {
        $expected = (Get-Scenario8GroupScale -Template Medium).TotalGroups
        $expected | Should -Not -Be (Get-TemplateScale -Template Medium).Groups
        Get-ScenarioTemplateSummary -ScenarioNumber 8 -Template Medium | Should -Match ('\b{0:N0} groups' -f $expected)
    }

    It 'gives the users and groups Scenario 032 creates' {
        $scale = Get-Scenario32Scale -Template Medium
        $summary = Get-ScenarioTemplateSummary -ScenarioNumber 32 -Template Medium
        $summary | Should -Match ('{0:N0} users' -f $scale.Users)
        $summary | Should -Match ('\b{0:N0} groups' -f $scale.Groups)
    }

    It 'returns nothing for a template Scenario 032 does not support' {
        Get-ScenarioTemplateSummary -ScenarioNumber 32 -Template MediumLarge | Should -BeNullOrEmpty
    }

    It 'gives the shared template''s group count for Scenario <_>' -ForEach 39, 40 {
        $expected = (Get-TemplateScale -Template Medium).Groups
        Get-ScenarioTemplateSummary -ScenarioNumber $_ -Template Medium | Should -Match ('\b{0:N0} groups' -f $expected)
    }

    It 'gives no single group count for all scenarios, which differ' {
        Get-ScenarioTemplateSummary -ScenarioNumber $null -Template Medium | Should -Not -Match '\d groups'
    }
}
