#requires -Modules Pester
# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

# What Run-IntegrationTests.ps1 does between the scenarios of an "-Scenario All" sweep.

Describe 'The full-regression sweep' {
    BeforeAll {
        $path = Join-Path $PSScriptRoot '..' 'Run-IntegrationTests.ps1'
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$null, [ref]$null)

        $loop = $ast.Find({
                param($node)
                $node -is [System.Management.Automation.Language.ForStatementAst] -and
                $node.Condition.Extent.Text -match '\$implementedScenarios'
            }, $true)

        # Every command the loop runs, following calls into the script's own functions.
        $functions = @{}
        foreach ($definition in $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true)) {
            $functions[$definition.Name] = $definition.Body
        }
        $pending = [System.Collections.Generic.Queue[object]]::new()
        $pending.Enqueue($loop.Body)
        $visited = @{}
        $script:commands = while ($pending.Count -gt 0) {
            foreach ($command in $pending.Dequeue().FindAll({ param($node) $node -is [System.Management.Automation.Language.CommandAst] }, $true)) {
                $name = $command.GetCommandName()
                $name
                if ($name -and $functions.ContainsKey($name) -and -not $visited.ContainsKey($name)) {
                    $visited[$name] = $true
                    $pending.Enqueue($functions[$name])
                }
            }
        }
    }

    # Each scenario is a child run whose own Step 1 takes every stack down with its volumes, so a stack started between
    # two scenarios is thrown away unused. Doing so cost the nightly AD lab about half an hour (#3396).
    It 'leaves starting the stack to each scenario' {
        $commands | Should -Not -BeNullOrEmpty
        $commands | Should -Not -Contain 'docker'
    }
}
