# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for Confirm-JIMAction: -Force skips a cmdlet's confirmation prompt, and never its -WhatIf.

.DESCRIPTION
    Twenty-two cmdlets wrote "if ($Force -or $PSCmdlet.ShouldProcess(...))", so -Force short-circuited
    ShouldProcess and "-WhatIf -Force" carried the action out instead of previewing it: Reset-JIMSystem
    -WhatIf -Force wiped the system. Confirm-JIMAction is now the one place a cmdlet combines the two.

    Its first version still did, for a cmdlet called from outside the module (#3419), which the tests missed because
    they called through InModuleScope. Test what an administrator runs from outside it.
#>

BeforeAll {
    $ModulePath = Join-Path $PSScriptRoot '..' 'JIM.psd1'
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
    Import-Module $ModulePath -Force
}

AfterAll {
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
}

Describe 'Confirm-JIMAction' {

    BeforeAll {
        # A cmdlet whose confirmation impact is High, so without -Force or -Confirm:$false it would prompt.
        InModuleScope JIM {
            function script:Invoke-JIMProbe {
                [CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
                param([switch]$Force)
                Confirm-JIMAction -Cmdlet $PSCmdlet -Target 'the probe' -Action 'Probe' -Force:$Force
            }
        }
    }

    It 'proceeds without prompting when -Force is given' {
        InModuleScope JIM { Invoke-JIMProbe -Force } | Should -BeTrue
    }

    It 'does not proceed when -WhatIf is given with -Force' {
        InModuleScope JIM { Invoke-JIMProbe -WhatIf -Force } | Should -BeFalse
    }

    It 'does not proceed when -WhatIf is given' {
        InModuleScope JIM { Invoke-JIMProbe -WhatIf } | Should -BeFalse
    }

    It 'proceeds when the prompt is declined in advance with -Confirm:$false' {
        InModuleScope JIM { Invoke-JIMProbe -Confirm:$false } | Should -BeTrue
    }
}

# These call the exported cmdlets as an administrator does, from outside the module, and never through InModuleScope.
# A module function does not see its caller's scope, so inside InModuleScope the scope a cmdlet is called from and the
# scope its own -WhatIf applies to coincide, and "-WhatIf -Force" previewed there while carrying the action out for
# everyone who typed it.
BeforeDiscovery {
    $id = [guid]'7f3e0000-0000-0000-0000-000000000001'
    $password = [securestring]::new()
    'Example-Passw0rd'.ToCharArray() | ForEach-Object { $password.AppendChar($_) }

    $forceCmdlets = @(
        @{ Cmdlet = 'Add-JIMCertificate'; Parameters = @{ FromIdentityProvider = $true } }
        @{ Cmdlet = 'Approve-JIMGeneratedValueRename'; Parameters = @{ Id = $id } }
        @{ Cmdlet = 'Clear-JIMConnectedSystem'; Parameters = @{ Id = 7 } }
        @{ Cmdlet = 'Remove-JIMApiKey'; Parameters = @{ Id = $id } }
        @{ Cmdlet = 'Remove-JIMCertificate'; Parameters = @{ Id = $id } }
        @{ Cmdlet = 'Remove-JIMConfigurationTestCase'; Parameters = @{ Id = 7 } }
        @{ Cmdlet = 'Remove-JIMConnectedSystem'; Parameters = @{ Id = 7 } }
        @{ Cmdlet = 'Remove-JIMExampleDataSet'; Parameters = @{ Id = 7 } }
        @{ Cmdlet = 'Remove-JIMExampleDataTemplate'; Parameters = @{ Id = 7 } }
        @{ Cmdlet = 'Remove-JIMMatchingRule'; Parameters = @{ ConnectedSystemId = 7; Id = 8 } }
        @{ Cmdlet = 'Remove-JIMMetaverseAttribute'; Parameters = @{ Id = 7 } }
        @{ Cmdlet = 'Remove-JIMMetaverseObjectAttributeValue'; Parameters = @{ MetaverseObjectId = $id; AttributeId = 7; Value = 'Example' } }
        @{ Cmdlet = 'Remove-JIMMetaverseObjectType'; Parameters = @{ Id = 7 } }
        @{ Cmdlet = 'Remove-JIMMetaverseObjectTypeAttribute'; Parameters = @{ AttributeId = 7; ObjectTypeId = 8 } }
        @{ Cmdlet = 'Remove-JIMRoleMember'; Parameters = @{ RoleId = 7; MetaverseObjectId = $id } }
        @{ Cmdlet = 'Remove-JIMRunProfile'; Parameters = @{ ConnectedSystemId = 7; RunProfileId = 8 } }
        @{ Cmdlet = 'Remove-JIMSchedule'; Parameters = @{ Id = $id } }
        @{ Cmdlet = 'Remove-JIMScheduleStep'; Parameters = @{ ScheduleId = $id; StepIndex = 0 } }
        @{ Cmdlet = 'Remove-JIMScimKey'; Parameters = @{ ConnectedSystemId = 7; Id = $id } }
        @{ Cmdlet = 'Remove-JIMSyncRule'; Parameters = @{ Id = 7 } }
        @{ Cmdlet = 'Remove-JIMSyncRuleMapping'; Parameters = @{ SyncRuleId = 7; MappingId = 8 } }
        @{ Cmdlet = 'Remove-JIMSyncRuleMatchingRule'; Parameters = @{ SyncRuleId = 7; Id = 8 } }
        @{ Cmdlet = 'Reset-JIMGeneratedValueDecision'; Parameters = @{ Id = $id } }
        @{ Cmdlet = 'Reset-JIMSystem'; Parameters = @{} }
        @{ Cmdlet = 'Resume-JIMPendingExchangeChange'; Parameters = @{ Id = $id } }
        @{ Cmdlet = 'Resume-JIMPendingPasswordChange'; Parameters = @{ Id = $id } }
        @{ Cmdlet = 'Resume-JIMSynchronisation'; Parameters = @{} }
        @{ Cmdlet = 'Set-JIMCertificate'; Parameters = @{ Id = $id; Disable = $true } }
        @{ Cmdlet = 'Set-JIMConnectedSystemObjectPassword'; Parameters = @{ ConnectedSystemId = 7; Id = $id; Password = $password } }
        @{ Cmdlet = 'Set-JIMMetaverseAttribute'; Parameters = @{ Id = 7; Name = 'Example' } }
        @{ Cmdlet = 'Set-JIMMetaverseObjectPassword'; Parameters = @{ Id = $id; Password = $password } }
        @{ Cmdlet = 'Stop-JIMPendingPasswordChange'; Parameters = @{ ConnectedSystemId = 7 } }
        @{ Cmdlet = 'Stop-JIMScheduleExecution'; Parameters = @{ Id = $id } }
        @{ Cmdlet = 'Stop-JIMWorkerTask'; Parameters = @{ Id = $id } }
        @{ Cmdlet = 'Suspend-JIMSynchronisation'; Parameters = @{ Reason = 'Example' } }
    )
}

Describe '-WhatIf and -Force on the exported cmdlets, called from outside the module' {

    BeforeAll {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey'; BaseUri = 'https://jim.example.com' }
        }

        # Records every request that would change JIM. The response carries what the cmdlets read before they act.
        Mock -ModuleName JIM Invoke-JIMApi {
            if ($Method -and $Method -ne 'GET') { $changes.Add("$Method $Endpoint") }
            [PSCustomObject]@{
                id                  = 8
                name                = 'Example'
                attributeName       = 'Example'
                objectTypeName      = 'Example'
                items               = @()
                wasBound            = $true
                steps               = @([PSCustomObject]@{ stepIndex = 0; name = 'Example' })
                state               = 'Untrusted'
                suggestedThumbprint = 'AA'
                presentedChain      = @([PSCustomObject]@{ commonName = 'Example CA'; thumbprint = 'AA'; fingerprintSha256 = 'BB' })
            }
        }
    }

    AfterAll {
        InModuleScope JIM { $script:JIMConnection = $null }
    }

    BeforeEach {
        $changes = [System.Collections.Generic.List[string]]::new()
    }

    It 'covers every exported cmdlet that has both' -ForEach @{ Covered = @($forceCmdlets.Cmdlet) } {
        $expected = Get-Command -Module JIM -CommandType Function |
            Where-Object { $_.Parameters.ContainsKey('Force') -and $_.Parameters.ContainsKey('WhatIf') } |
            ForEach-Object { $_.Name }
        $expected | Where-Object { $_ -notin $Covered } |
            Should -BeNullOrEmpty -Because 'a cmdlet with -Force and -WhatIf needs a row in $forceCmdlets, so that these tests cover it'
    }

    It '<Cmdlet> -Force -WhatIf changes nothing' -ForEach $forceCmdlets {
        & $Cmdlet @Parameters -Force -WhatIf | Out-Null
        $changes | Should -BeNullOrEmpty -Because '-WhatIf must only preview, whatever else is given'
    }

    # Without this, a cmdlet that stopped before deciding whether to act would pass the test above for the wrong reason.
    It '<Cmdlet> -Force acts without a prompt' -ForEach $forceCmdlets {
        & $Cmdlet @Parameters -Force -WarningAction SilentlyContinue | Out-Null
        $changes | Should -Not -BeNullOrEmpty
    }

    # Reset-JIMSystem would prompt without -Force (ConfirmImpact High) and Resume-JIMSynchronisation would not, so
    # between them they show the preference reaching ShouldProcess rather than only turning -Force off.
    Context 'when the caller sets $WhatIfPreference' {

        It '<Cmdlet> -Force previews when a script sets it in its own scope' -ForEach @(
            @{ Cmdlet = 'Reset-JIMSystem' }
            @{ Cmdlet = 'Resume-JIMSynchronisation' }
        ) {
            & { $WhatIfPreference = $true; & $Cmdlet -Force } | Out-Null
            $changes | Should -BeNullOrEmpty
        }

        It '<Cmdlet> -Force previews when it is set for the session' -ForEach @(
            @{ Cmdlet = 'Reset-JIMSystem' }
            @{ Cmdlet = 'Resume-JIMSynchronisation' }
        ) {
            $before = $global:WhatIfPreference
            try {
                $global:WhatIfPreference = $true
                & $Cmdlet -Force | Out-Null
            }
            finally {
                $global:WhatIfPreference = $before
            }
            $changes | Should -BeNullOrEmpty
        }

        It 'lets -WhatIf:$false on the cmdlet override it' {
            & { $WhatIfPreference = $true; Reset-JIMSystem -Force -WhatIf:$false } | Out-Null
            $changes | Should -Be 'POST /api/v1/system/reset'
        }
    }
}

Describe 'No cmdlet lets -Force bypass -WhatIf' {

    It 'combines -Force with ShouldProcess only through Confirm-JIMAction' {
        $public = Join-Path $PSScriptRoot '..' 'Public'
        $offenders = foreach ($file in Get-ChildItem -LiteralPath $public -Filter '*.ps1' -Recurse) {
            $lineNumber = 0
            foreach ($line in Get-Content -LiteralPath $file.FullName) {
                $lineNumber++
                # Case-sensitive, and the call itself: a variable named $shouldProcess holding Confirm-JIMAction's answer is fine.
                if ($line -cmatch '\$Force\b.*\.ShouldProcess\(|\.ShouldProcess\(.*\$Force\b') { "$($file.Name):$lineNumber" }
            }
        }
        $offenders | Should -BeNullOrEmpty -Because 'a cmdlet that ORs $Force with ShouldProcess carries out the action under -WhatIf -Force; call Confirm-JIMAction -Force:$Force instead'
    }
}

Describe 'No module code skips work under -WhatIf' {

    It 'reads properties with ForEach-Object only through a script block, never by member name' {
        # ForEach-Object given a member name (ForEach-Object KeyId, or -MemberName) supports ShouldProcess, so under
        # -WhatIf it prints "What if: Retrieve the value for property" and returns nothing. Register-JIMEntraIdConnector
        # -WhatIf read no granted permissions that way, and so previewed revoking ones the application held.
        $module = Join-Path $PSScriptRoot '..'
        $offenders = foreach ($file in Get-ChildItem -LiteralPath (Join-Path $module 'Public'), (Join-Path $module 'Private') -Filter '*.ps1' -Recurse) {
            $ast = [System.Management.Automation.Language.Parser]::ParseFile($file.FullName, [ref]$null, [ref]$null)
            $calls = $ast.FindAll({ param($node)
                    $node -is [System.Management.Automation.Language.CommandAst] -and $node.GetCommandName() -in 'ForEach-Object', '%', 'foreach' }, $true)
            foreach ($call in $calls) {
                $byName = @($call.CommandElements | Select-Object -Skip 1 | Where-Object {
                        ($_ -is [System.Management.Automation.Language.CommandParameterAst] -and $_.ParameterName -like 'M*') -or
                        $_ -is [System.Management.Automation.Language.StringConstantExpressionAst] })
                if ($byName) { "$($file.Name):$($call.Extent.StartLineNumber)" }
            }
        }
        $offenders | Should -BeNullOrEmpty -Because 'ForEach-Object by member name returns nothing under -WhatIf; write ForEach-Object { $_.Name } instead'
    }
}
