#requires -Modules Pester
# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

# The lab scenarios that run against Microsoft Entra ID and leave the lab's virtual machines alone, so that ad-lab.yml
# can run them on a second runner while the suite drives the domain controllers from the first (#3396).

Describe 'The lab scenarios that use no lab machine' {
    BeforeAll {
        . "$PSScriptRoot/ActiveDirectoryLab-Helpers.ps1"

        $path = Join-Path $PSScriptRoot '..' 'Run-IntegrationTests.ps1'
        $script:runner = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$null, [ref]$null)
        $definition = $script:runner.Find({
                param($node)
                $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                $node.Name -eq 'Get-ActiveDirectoryLabRunContext'
            }, $true)
        . ([scriptblock]::Create($definition.Extent.Text))
    }

    It 'gives Scenario <_> no lab machine' -ForEach 35, 36, 37, 38 {
        @(Get-ActiveDirectoryLabInstance -ScenarioNumber $_).Count | Should -Be 0
    }

    It 'asks the control plane nothing about Scenario <_>' -ForEach 35, 36, 37, 38 {
        Mock Get-ActiveDirectoryLabState { throw 'the control plane was asked' }

        $context = Get-ActiveDirectoryLabRunContext -ScenarioNumber $_

        $context.Configs.Count | Should -Be 0
        @($context.States).Count | Should -Be 0
    }

    # The reset also stops every Exchange server the scenario does not use, which would take one from under the suite.
    It 'resets the lab only for a scenario that has machines' {
        $call = $script:runner.Find({
                param($node)
                $node -is [System.Management.Automation.Language.CommandAst] -and
                $node.GetCommandName() -eq 'Invoke-ActiveDirectoryLabReset'
            }, $true)
        $conditions = for ($node = $call.Parent; $node; $node = $node.Parent) {
            if ($node -is [System.Management.Automation.Language.IfStatementAst]) {
                $node.Clauses | ForEach-Object { $_.Item1.Extent.Text }
            }
        }

        ($conditions -join ' ') | Should -Match 'AdLabContext\.Configs\.Count'
    }
}
