# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for the private Get-JIMContributedValuesImpactText helper (#1537).

.DESCRIPTION
    The Remove-JIMSyncRule and Remove-JIMSyncRuleMapping cmdlets include this helper's sentence in their
    ShouldProcess confirmation text, so an administrator sees the impact on contributed Metaverse attribute
    values before agreeing to a deletion. ShouldProcess prompt text cannot be captured from a test, so the
    composition is pinned here and the cmdlets' own tests prove the helper is invoked with the right inputs.
#>

BeforeAll {
    $ModulePath = Join-Path $PSScriptRoot '..' 'JIM.psd1'
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
    Import-Module $ModulePath -Force
}

AfterAll {
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
}

Describe 'Get-JIMContributedValuesImpactText' {

    It 'Returns nothing when the summary reports no contributed values' {
        InModuleScope JIM {
            $valueSummary = [PSCustomObject]@{ Attributes = @(); TotalValues = 0; TotalObjects = 0 }
            Get-JIMContributedValuesImpactText -Summary $valueSummary | Should -BeNullOrEmpty
        }
    }

    It 'Returns nothing when there is no summary at all (the lookup failed)' {
        InModuleScope JIM {
            Get-JIMContributedValuesImpactText -Summary $null | Should -BeNullOrEmpty
        }
    }

    It 'Describes the recall with attribute and Metaverse Object counts' {
        InModuleScope JIM {
            $valueSummary = [PSCustomObject]@{
                Attributes   = @(
                    [PSCustomObject]@{ AttributeId = 1; AttributeName = 'Display Name'; ValueCount = 1204; ObjectCount = 1204 },
                    [PSCustomObject]@{ AttributeId = 2; AttributeName = 'Department'; ValueCount = 1100; ObjectCount = 1100 },
                    [PSCustomObject]@{ AttributeId = 3; AttributeName = 'Job Title'; ValueCount = 900; ObjectCount = 900 }
                )
                TotalValues  = 3204
                TotalObjects = 1204
            }

            $text = Get-JIMContributedValuesImpactText -Summary $valueSummary

            $text | Should -Be '3 attribute(s) across 1,204 Metaverse Object(s) will be recalled'
        }
    }

    It 'Warns that kept values lose their provenance when -KeepContributedValues is supplied' {
        InModuleScope JIM {
            $valueSummary = [PSCustomObject]@{
                Attributes   = @(
                    [PSCustomObject]@{ AttributeId = 1; AttributeName = 'Display Name'; ValueCount = 1204; ObjectCount = 1204 }
                )
                TotalValues  = 1204
                TotalObjects = 1204
            }

            $text = Get-JIMContributedValuesImpactText -Summary $valueSummary -KeepContributedValues

            $text | Should -Be '1 attribute(s) across 1,204 Metaverse Object(s) will be KEPT with no provenance; nothing will ever recall these values'
        }
    }

    It 'Says a deferred recall happens at the next synchronisation of the contributing system' {
        InModuleScope JIM {
            $valueSummary = [PSCustomObject]@{
                Attributes   = @(
                    [PSCustomObject]@{ AttributeId = 5; AttributeName = 'Department'; ValueCount = 96; ObjectCount = 96 }
                )
                TotalValues  = 96
                TotalObjects = 96
            }

            $text = Get-JIMContributedValuesImpactText -Summary $valueSummary -DeferredRecall

            $text | Should -Be '1 attribute(s) across 96 Metaverse Object(s) will be recalled at the next synchronisation of the contributing system, Delta or Full'
        }
    }

    It 'The keep warning wins over the deferred wording when both apply' {
        # A mapping deletion with -KeepContributedValues never recalls anything, deferred or otherwise.
        InModuleScope JIM {
            $valueSummary = [PSCustomObject]@{
                Attributes   = @(
                    [PSCustomObject]@{ AttributeId = 5; AttributeName = 'Department'; ValueCount = 96; ObjectCount = 96 }
                )
                TotalValues  = 96
                TotalObjects = 96
            }

            $text = Get-JIMContributedValuesImpactText -Summary $valueSummary -KeepContributedValues -DeferredRecall

            $text | Should -Be '1 attribute(s) across 96 Metaverse Object(s) will be KEPT with no provenance; nothing will ever recall these values'
        }
    }

    It 'Counts Connected System Objects, and says the values are cleared, for an export rule' {
        # An export rule's values are on the Connected System Objects it covers alongside other rules (#2826).
        InModuleScope JIM {
            $valueSummary = [PSCustomObject]@{
                Attributes   = @(
                    [PSCustomObject]@{ AttributeId = 7; AttributeName = 'employeeType'; ValueCount = 312; ObjectCount = 312 },
                    [PSCustomObject]@{ AttributeId = 8; AttributeName = 'extensionAttribute10'; ValueCount = 287; ObjectCount = 287 }
                )
                TotalValues  = 599
                TotalObjects = 1312
                Holder       = 'ConnectedSystemObjects'
            }

            $text = Get-JIMContributedValuesImpactText -Summary $valueSummary -DeferredRecall

            $text | Should -Be '2 attribute(s) on 1,312 Connected System Object(s) will be cleared'
        }
    }

    It 'Says kept export values are no longer managed' {
        InModuleScope JIM {
            $valueSummary = [PSCustomObject]@{
                Attributes   = @(
                    [PSCustomObject]@{ AttributeId = 7; AttributeName = 'employeeType'; ValueCount = 312; ObjectCount = 312 }
                )
                TotalValues  = 312
                TotalObjects = 312
                Holder       = 'ConnectedSystemObjects'
            }

            $text = Get-JIMContributedValuesImpactText -Summary $valueSummary -KeepContributedValues

            $text | Should -Be '1 attribute(s) on 312 Connected System Object(s) will be KEPT, and JIM will no longer manage these values'
        }
    }

    It 'States the hand-over and the objects left unmanaged for an export rule that manages objects (#3293)' {
        InModuleScope JIM {
            $valueSummary = [PSCustomObject]@{
                Attributes        = @([PSCustomObject]@{ AttributeId = 7; AttributeName = 'employeeType'; ValueCount = 10; ObjectCount = 10 })
                TotalValues       = 10
                TotalObjects      = 10
                Holder            = 'ConnectedSystemObjects'
                ManagedObjects    = 10
                ObjectsToHandOver = 4
            }

            $text = Get-JIMContributedValuesImpactText -Summary $valueSummary

            $text | Should -Match '4 Connected System Object\(s\) it manages will be handed to another export rule'
            $text | Should -Match '6 Connected System Object\(s\) it manages will stay joined, managed by no export rule \(not deprovisioned\)'
        }
    }

    It 'Leaves out a hand-over clause whose count is zero' {
        InModuleScope JIM {
            $valueSummary = [PSCustomObject]@{
                Attributes        = @([PSCustomObject]@{ AttributeId = 7; AttributeName = 'employeeType'; ValueCount = 3; ObjectCount = 3 })
                TotalValues       = 3
                TotalObjects      = 3
                Holder            = 'ConnectedSystemObjects'
                ManagedObjects    = 3
                ObjectsToHandOver = 3
            }

            $text = Get-JIMContributedValuesImpactText -Summary $valueSummary

            $text | Should -Match 'handed to another export rule'
            $text | Should -Not -Match 'stay joined'
        }
    }

    It 'Still describes the managed objects when the export rule wrote no value to recall' {
        InModuleScope JIM {
            $valueSummary = [PSCustomObject]@{
                Attributes        = @()
                TotalValues       = 0
                TotalObjects      = 5
                Holder            = 'ConnectedSystemObjects'
                ManagedObjects    = 5
                ObjectsToHandOver = 0
            }

            $text = Get-JIMContributedValuesImpactText -Summary $valueSummary

            $text | Should -Be '5 Connected System Object(s) it manages will stay joined, managed by no export rule (not deprovisioned)'
        }
    }

    It 'Says nothing about managed objects for an import rule' {
        InModuleScope JIM {
            $valueSummary = [PSCustomObject]@{
                Attributes   = @([PSCustomObject]@{ AttributeId = 1; AttributeName = 'Department'; ValueCount = 2; ObjectCount = 2 })
                TotalValues  = 2
                TotalObjects = 2
                Holder       = 'MetaverseObjects'
            }

            Get-JIMContributedValuesImpactText -Summary $valueSummary | Should -Not -Match 'manages'
        }
    }
}
