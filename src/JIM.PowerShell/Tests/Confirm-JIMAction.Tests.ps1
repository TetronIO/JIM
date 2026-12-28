# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for Confirm-JIMAction: when a cmdlet acts, asks or only previews, given -WhatIf, -Confirm, -Force and
    the caller's preferences.

.DESCRIPTION
    Twenty-two cmdlets wrote "if ($Force -or $PSCmdlet.ShouldProcess(...))", so -Force short-circuited
    ShouldProcess and "-WhatIf -Force" carried the action out instead of previewing it: Reset-JIMSystem
    -WhatIf -Force wiped the system. Confirm-JIMAction is now the one place a cmdlet combines the two.

    Its first version still did, for a cmdlet called from outside the module (#3419), which the tests missed because
    they called through InModuleScope. Test what an administrator runs from outside it.

    A cmdlet that called ShouldProcess itself also missed a $WhatIfPreference or $ConfirmPreference its caller set, so a
    script run with -WhatIf changed JIM for real (#3422). Every cmdlet now decides through Confirm-JIMAction.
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
        @{ Cmdlet = 'Remove-JIMPredefinedSearch'; Parameters = @{ Id = 7 } }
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

    # The rest of the cmdlets that support -WhatIf. The two that register JIM with another system change it through a plan
    # rather than Invoke-JIMApi, so they have tests of their own.
    $otherCmdlets = @(
        @{ Cmdlet = 'Add-JIMExampleDataTemplateAttribute'; Parameters = @{ TemplateId = 7; ObjectType = 'Example'; MetaverseAttribute = 8; Pattern = 'Example' } }
        @{ Cmdlet = 'Add-JIMMetaverseObjectTypeAttribute'; Parameters = @{ AttributeId = 7; ObjectTypeId = 8 } }
        @{ Cmdlet = 'Add-JIMRoleMember'; Parameters = @{ RoleId = 7; MetaverseObjectId = $id } }
        @{ Cmdlet = 'Add-JIMScheduleStep'; Parameters = @{ ScheduleId = $id; StepType = 'RunProfile'; ConnectedSystemId = 7; RunProfileId = 8 } }
        @{ Cmdlet = 'Approve-JIMConnectedSystemServerCertificate'; Parameters = @{ ConnectedSystemId = 7; FingerprintSha256 = 'A' * 64 } }
        @{ Cmdlet = 'Copy-JIMExampleDataTemplate'; Parameters = @{ Id = 7; NewName = 'Example copy' } }
        @{ Cmdlet = 'Disable-JIMFeature'; Parameters = @{ Name = 'Example' } }
        @{ Cmdlet = 'Disable-JIMSchedule'; Parameters = @{ Id = $id } }
        @{ Cmdlet = 'Enable-JIMFeature'; Parameters = @{ Name = 'Example' } }
        @{ Cmdlet = 'Enable-JIMSchedule'; Parameters = @{ Id = $id } }
        @{ Cmdlet = 'Import-JIMConnectedSystemHierarchy'; Parameters = @{ Id = 7 } }
        @{ Cmdlet = 'Import-JIMConnectedSystemSchema'; Parameters = @{ Id = 7 } }
        @{ Cmdlet = 'Invoke-JIMExampleDataTemplate'; Parameters = @{ Id = 7 } }
        @{ Cmdlet = 'Invoke-JIMHistoryCleanup'; Parameters = @{} }
        @{ Cmdlet = 'Move-JIMMetaverseAttributePriority'; Parameters = @{ AttributeId = 7; ObjectTypeId = 8; MappingId = 9; Position = 1 } }
        @{ Cmdlet = 'New-JIMApiKey'; Parameters = @{ Name = 'Example' } }
        @{ Cmdlet = 'New-JIMConfigurationTestCase'; Parameters = @{ Name = 'Example'; SyncRuleMappingId = 7; Expect = 'NoValue' } }
        @{ Cmdlet = 'New-JIMConnectedSystem'; Parameters = @{ Name = 'Example'; ConnectorDefinitionId = 7 } }
        @{ Cmdlet = 'New-JIMExampleDataSet'; Parameters = @{ Name = 'Example'; Culture = 'en-GB' } }
        @{ Cmdlet = 'New-JIMExampleDataTemplate'; Parameters = @{ Name = 'Example'; ObjectType = @{ MetaverseObjectType = 7; ObjectsToCreate = 1 } } }
        @{ Cmdlet = 'New-JIMMatchingRule'; Parameters = @{ ConnectedSystemId = 7; ObjectTypeId = 8; MetaverseObjectTypeId = 9; SourceAttributeId = 10; TargetMetaverseAttributeId = 11 } }
        @{ Cmdlet = 'New-JIMMetaverseAttribute'; Parameters = @{ Name = 'Example'; Type = 'Text' } }
        @{ Cmdlet = 'New-JIMMetaverseObjectType'; Parameters = @{ Name = 'Example'; PluralName = 'Examples' } }
        @{ Cmdlet = 'New-JIMPredefinedSearch'; Parameters = @{ Name = 'Example'; Uri = 'example'; ObjectTypeId = 7; ColumnAttributeId = 8 } }
        @{ Cmdlet = 'New-JIMPredefinedSearchCriteriaGroup'; Parameters = @{ PredefinedSearchId = 7 } }
        @{ Cmdlet = 'New-JIMPredefinedSearchCriterion'; Parameters = @{ PredefinedSearchId = 7; GroupId = 8; MetaverseAttributeId = 9; ComparisonType = 'Equals'; StringValue = 'Example' } }
        @{ Cmdlet = 'New-JIMRunProfile'; Parameters = @{ ConnectedSystemId = 7; Name = 'Example'; RunType = 'FullSynchronisation' } }
        @{ Cmdlet = 'New-JIMSchedule'; Parameters = @{ Name = 'Example'; TriggerType = 'Manual' } }
        @{ Cmdlet = 'New-JIMScimKey'; Parameters = @{ ConnectedSystemId = 7; Name = 'Example' } }
        @{ Cmdlet = 'New-JIMScopingCriteriaGroup'; Parameters = @{ SyncRuleId = 7 } }
        @{ Cmdlet = 'New-JIMScopingCriterion'; Parameters = @{ SyncRuleId = 7; GroupId = 8; MetaverseAttributeId = 9; ComparisonType = 'Equals'; StringValue = 'Example' } }
        @{ Cmdlet = 'New-JIMSyncRule'; Parameters = @{ Name = 'Example'; ConnectedSystemId = 7; ConnectedSystemObjectTypeId = 8; MetaverseObjectTypeId = 9; Direction = 'Import' } }
        @{ Cmdlet = 'New-JIMSyncRuleMapping'; Parameters = @{ SyncRuleId = 7; TargetMetaverseAttributeId = 8; SourceConnectedSystemAttributeId = 9 } }
        @{ Cmdlet = 'New-JIMSyncRuleMatchingRule'; Parameters = @{ SyncRuleId = 7; SourceAttributeId = 8; TargetMetaverseAttributeId = 9 } }
        @{ Cmdlet = 'Remove-JIMPredefinedSearchCriteriaGroup'; Parameters = @{ PredefinedSearchId = 7; GroupId = 8 } }
        @{ Cmdlet = 'Remove-JIMPredefinedSearchCriterion'; Parameters = @{ PredefinedSearchId = 7; GroupId = 8; CriterionId = 9 } }
        @{ Cmdlet = 'Remove-JIMScopingCriteriaGroup'; Parameters = @{ SyncRuleId = 7; GroupId = 8 } }
        @{ Cmdlet = 'Remove-JIMScopingCriterion'; Parameters = @{ SyncRuleId = 7; GroupId = 8; CriterionId = 9 } }
        @{ Cmdlet = 'Reset-JIMServiceSetting'; Parameters = @{ Key = 'Example' } }
        @{ Cmdlet = 'Restart-JIMGeneratedValues'; Parameters = @{ SyncRuleId = 7; MappingId = 8 } }
        @{ Cmdlet = 'Set-JIMApiKey'; Parameters = @{ Id = $id; Name = 'Example' } }
        @{ Cmdlet = 'Set-JIMConfigurationTestCase'; Parameters = @{ Id = 7; Name = 'Example' } }
        @{ Cmdlet = 'Set-JIMConnectedSystem'; Parameters = @{ Id = 7; Name = 'Example' } }
        @{ Cmdlet = 'Set-JIMConnectedSystemAttribute'; Parameters = @{ ConnectedSystemId = 7; ObjectTypeId = 8; AttributeId = 9; Selected = $true } }
        @{ Cmdlet = 'Set-JIMConnectedSystemAuxiliaryClass'; Parameters = @{ ConnectedSystemId = 7; ObjectTypeId = 8; AuxiliaryClassObjectTypeId = 9 } }
        @{ Cmdlet = 'Set-JIMConnectedSystemContainer'; Parameters = @{ ConnectedSystemId = 7; ContainerId = 8; Selected = $true } }
        @{ Cmdlet = 'Set-JIMConnectedSystemContainerScopeText'; Parameters = @{ ConnectedSystemId = 7; Text = 'Example' } }
        @{ Cmdlet = 'Set-JIMConnectedSystemObjectType'; Parameters = @{ ConnectedSystemId = 7; ObjectTypeId = 8; Selected = $true } }
        @{ Cmdlet = 'Set-JIMConnectedSystemPartition'; Parameters = @{ ConnectedSystemId = 7; PartitionId = 8; Selected = $true } }
        @{ Cmdlet = 'Set-JIMConnectedSystemPasswordSynchronisation'; Parameters = @{ Id = 7; Enabled = $true } }
        @{ Cmdlet = 'Set-JIMConnectedSystemStructuralCarrierClass'; Parameters = @{ ConnectedSystemId = 7; ObjectTypeId = 8; StructuralCarrierObjectTypeId = 9 } }
        @{ Cmdlet = 'Set-JIMExampleDataSet'; Parameters = @{ Id = 7; Name = 'Example' } }
        @{ Cmdlet = 'Set-JIMExampleDataTemplate'; Parameters = @{ Id = 7; NewName = 'Example' } }
        @{ Cmdlet = 'Set-JIMMatchingRule'; Parameters = @{ ConnectedSystemId = 7; Id = 8; Order = 1 } }
        @{ Cmdlet = 'Set-JIMMetaverseAttributePriority'; Parameters = @{ AttributeId = 7; ObjectTypeId = 8; MappingId = 9 } }
        @{ Cmdlet = 'Set-JIMMetaverseObjectType'; Parameters = @{ Id = 7; PluralName = 'Examples' } }
        @{ Cmdlet = 'Set-JIMPredefinedSearch'; Parameters = @{ Id = 7; IsEnabled = $true } }
        @{ Cmdlet = 'Set-JIMPredefinedSearchCriteriaGroup'; Parameters = @{ PredefinedSearchId = 7; GroupId = 8; Type = 'Any' } }
        @{ Cmdlet = 'Set-JIMPredefinedSearchCriterion'; Parameters = @{ PredefinedSearchId = 7; GroupId = 8; CriterionId = 9; MetaverseAttributeId = 10; ComparisonType = 'Equals'; StringValue = 'Example' } }
        @{ Cmdlet = 'Set-JIMRunProfile'; Parameters = @{ ConnectedSystemId = 7; RunProfileId = 8; Name = 'Example' } }
        @{ Cmdlet = 'Set-JIMSchedule'; Parameters = @{ Id = $id; Name = 'Example' } }
        @{ Cmdlet = 'Set-JIMScheduleStep'; Parameters = @{ ScheduleId = $id; StepId = $id; OnFailure = 'Stop' } }
        @{ Cmdlet = 'Set-JIMScimKey'; Parameters = @{ ConnectedSystemId = 7; Id = $id; Enable = $true } }
        @{ Cmdlet = 'Set-JIMScopingCriteriaGroup'; Parameters = @{ SyncRuleId = 7; GroupId = 8; Type = 'Any' } }
        @{ Cmdlet = 'Set-JIMScopingCriterion'; Parameters = @{ SyncRuleId = 7; GroupId = 8; CriterionId = 9; MetaverseAttributeId = 10; ComparisonType = 'Equals'; StringValue = 'Example' } }
        @{ Cmdlet = 'Set-JIMServiceSetting'; Parameters = @{ Key = 'Example'; Value = 'Example' } }
        @{ Cmdlet = 'Set-JIMSyncRule'; Parameters = @{ Id = 7; Name = 'Example' } }
        @{ Cmdlet = 'Set-JIMSyncRuleInitialPassword'; Parameters = @{ Id = 7; Disable = $true } }
        @{ Cmdlet = 'Set-JIMSyncRuleMapping'; Parameters = @{ SyncRuleId = 7; MappingId = 8; Enabled = $true } }
        @{ Cmdlet = 'Set-JIMSyncRuleMatchingRule'; Parameters = @{ SyncRuleId = 7; Id = 8; Order = 1 } }
        @{ Cmdlet = 'Start-JIMConnectedSystemAuxiliaryClassDiscovery'; Parameters = @{ ConnectedSystemId = 7; Scope = 'QuickSample' } }
        @{ Cmdlet = 'Start-JIMRunProfile'; Parameters = @{ ConnectedSystemId = 7; RunProfileId = 8 } }
        @{ Cmdlet = 'Start-JIMSchedule'; Parameters = @{ Id = $id } }
        @{ Cmdlet = 'Stop-JIMConfigurationChangePreview'; Parameters = @{ ActivityId = $id } }
        @{ Cmdlet = 'Switch-JIMMatchingMode'; Parameters = @{ ConnectedSystemId = 7; Mode = 'SyncRule' } }
    )
    $registrationCmdlets = 'Register-JIMEntraIdConnector', 'Register-JIMIdentityProvider'
}

Describe '-WhatIf, -Force and the caller''s preferences on the exported cmdlets, called from outside the module' {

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
                steps               = @([PSCustomObject]@{ id = '7f3e0000-0000-0000-0000-000000000001'; stepIndex = 0; name = 'Example' })
                state               = 'Untrusted'
                suggestedThumbprint = 'AA'
                presentedChain      = @([PSCustomObject]@{ commonName = 'Example CA'; thumbprint = 'AA'; fingerprintSha256 = 'BB'; validTo = '2030-01-01' })
                objectTypes         = @([PSCustomObject]@{ metaverseObjectTypeId = 7; metaverseObjectTypeName = 'Example'; templateAttributes = @() })
            }
        }

        # Asks for a person whatever $ConfirmPreference says, which is not what is tested here.
        Mock -ModuleName JIM Request-JIMConfirmation { $true }
    }

    AfterAll {
        InModuleScope JIM { $script:JIMConnection = $null }
    }

    BeforeEach {
        $changes = [System.Collections.Generic.List[string]]::new()
    }

    It 'covers every exported cmdlet that supports -WhatIf' -ForEach @{ Force = @($forceCmdlets.Cmdlet); Other = @($otherCmdlets.Cmdlet) + $registrationCmdlets } {
        $supported = Get-Command -Module JIM -CommandType Function | Where-Object { $_.Parameters.ContainsKey('WhatIf') }
        $withForce, $without = $supported.Where({ $_.Parameters.ContainsKey('Force') }, 'Split')
        $withForce.Name | Where-Object { $_ -notin $Force } |
            Should -BeNullOrEmpty -Because 'a cmdlet with -Force and -WhatIf needs a row in $forceCmdlets, so that these tests cover it'
        $without.Name | Where-Object { $_ -notin $Other } |
            Should -BeNullOrEmpty -Because 'a cmdlet with -WhatIf needs a row in $otherCmdlets, so that these tests cover it'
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

    It '<Cmdlet> -WhatIf changes nothing' -ForEach $otherCmdlets {
        & $Cmdlet @Parameters -WhatIf | Out-Null
        $changes | Should -BeNullOrEmpty
    }

    Context 'when the caller sets $WhatIfPreference' {

        It '<Cmdlet> previews when a script sets it in its own scope' -ForEach ($forceCmdlets + $otherCmdlets) {
            & { $WhatIfPreference = $true; & $Cmdlet @Parameters } | Out-Null
            $changes | Should -BeNullOrEmpty
        }

        It '<Cmdlet> -Force previews when a script sets it in its own scope' -ForEach $forceCmdlets {
            & { $WhatIfPreference = $true; & $Cmdlet @Parameters -Force } | Out-Null
            $changes | Should -BeNullOrEmpty
        }

        # PowerShell sets the preference in a function or script run with -WhatIf, so this is how most callers set it.
        It '<Cmdlet> previews inside a function run with -WhatIf' -ForEach @(
            @{ Cmdlet = 'Remove-JIMMetaverseAttribute'; Parameters = @{ Id = 7; Force = $true } }
            @{ Cmdlet = 'Start-JIMRunProfile'; Parameters = @{ ConnectedSystemId = 7; RunProfileId = 8 } }
        ) {
            function Invoke-Wrapper {
                [CmdletBinding(SupportsShouldProcess)]
                param($Name, $With)
                & $Name @With
            }
            Invoke-Wrapper -Name $Cmdlet -With $Parameters -WhatIf | Out-Null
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

    # Also what shows that each row above reaches the decision: a cmdlet that stopped before it would send nothing here.
    It '<Cmdlet> acts without a prompt when a script sets $ConfirmPreference to None' -ForEach ($forceCmdlets + $otherCmdlets) {
        & { $ConfirmPreference = 'None'; & $Cmdlet @Parameters -WarningAction SilentlyContinue } | Out-Null
        $changes | Should -Not -BeNullOrEmpty
    }
}

Describe 'Prompting, called from outside the module' {

    BeforeAll {
        # A runspace of its own has no host to ask, so a cmdlet that would prompt fails instead, whether or not the
        # tests are run from a terminal.
        $shell = [powershell]::Create()
        $null = $shell.AddScript({
                param($ModulePath)
                Import-Module $ModulePath
                & (Get-Module JIM) {
                    $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com' }
                    function script:Invoke-JIMApi {
                        param($Endpoint, $Method, $Body)
                        if ($Method -and $Method -ne 'GET') { $global:changes.Add("$Method $Endpoint") }
                        [PSCustomObject]@{ id = 8; name = 'Example'; attributeName = 'Example' }
                    }
                }
            }).AddArgument((Join-Path $PSScriptRoot '..' 'JIM.psd1')).Invoke()

        # Whether the script "Prompts" or "Acts".
        function Get-Outcome([string]$Script) {
            $shell.Commands.Clear()
            $shell.Streams.ClearStreams()
            $failure = $null
            try { $null = $shell.AddScript("`$global:changes = [System.Collections.Generic.List[string]]::new(); $Script").Invoke() }
            catch { $failure = "$_" }
            $shell.Commands.Clear()
            $sent = $shell.AddScript('$global:changes.Count').Invoke()[0]
            if ($shell.Streams.Error.Count) { $failure = "$failure $($shell.Streams.Error)" }
            if ($sent -and -not $failure) { return 'Acts' }
            if (-not $sent -and $failure -match 'ShouldProcess') { return 'Prompts' }
            "Sent $sent, failed with: $failure"
        }
    }

    AfterAll {
        $shell.Dispose()
    }

    It '<Expected>: <Script>' -ForEach @(
        # The confirmation impact decides on its own.
        @{ Expected = 'Prompts'; Script = 'Remove-JIMMetaverseAttribute -Id 7' }
        @{ Expected = 'Prompts'; Script = 'Remove-JIMScopingCriterion -SyncRuleId 7 -GroupId 8 -CriterionId 9' }
        @{ Expected = 'Acts'; Script = 'Set-JIMServiceSetting -Key a -Value b' }
        @{ Expected = 'Acts'; Script = 'Start-JIMRunProfile -ConnectedSystemId 7 -RunProfileId 8' }
        @{ Expected = 'Acts'; Script = 'Invoke-JIMHistoryCleanup' }

        # The caller's preference changes that, and -Force or -Confirm on the cmdlet overrides the preference.
        @{ Expected = 'Prompts'; Script = '& { $ConfirmPreference = "Low"; Set-JIMServiceSetting -Key a -Value b }' }
        @{ Expected = 'Prompts'; Script = 'function Wrap { [CmdletBinding(SupportsShouldProcess)] param() Set-JIMServiceSetting -Key a -Value b }; Wrap -Confirm' }
        @{ Expected = 'Acts'; Script = 'function Wrap { [CmdletBinding(SupportsShouldProcess)] param() Remove-JIMMetaverseAttribute -Id 7 }; Wrap -Confirm:$false' }
        @{ Expected = 'Acts'; Script = '& { $ConfirmPreference = "Low"; Remove-JIMRunProfile -ConnectedSystemId 7 -RunProfileId 8 -Force }' }
        @{ Expected = 'Acts'; Script = '& { $ConfirmPreference = "Low"; Set-JIMServiceSetting -Key a -Value b -Confirm:$false }' }
        @{ Expected = 'Prompts'; Script = '& { $ConfirmPreference = "None"; Set-JIMServiceSetting -Key a -Value b -Confirm }' }

        # -Confirm asks, even with -Force.
        @{ Expected = 'Prompts'; Script = 'Remove-JIMMetaverseAttribute -Id 7 -Force -Confirm' }
        @{ Expected = 'Prompts'; Script = 'Remove-JIMSyncRuleMapping -SyncRuleId 7 -MappingId 8 -Force -Confirm' }
        @{ Expected = 'Prompts'; Script = 'Remove-JIMRunProfile -ConnectedSystemId 7 -RunProfileId 8 -Force -Confirm' }
        @{ Expected = 'Acts'; Script = 'Remove-JIMRunProfile -ConnectedSystemId 7 -RunProfileId 8 -Force -Confirm:$false' }
    ) {
        Get-Outcome $Script | Should -Be $Expected
    }
}

Describe 'Every decision to act is made in one place' {

    It 'calls ShouldProcess only in Confirm-JIMAction' {
        $module = Join-Path $PSScriptRoot '..'
        $offenders = foreach ($file in Get-ChildItem -LiteralPath (Join-Path $module 'Public'), (Join-Path $module 'Private') -Filter '*.ps1' -Recurse) {
            if ($file.Name -eq 'Confirm-JIMAction.ps1') { continue }
            $ast = [System.Management.Automation.Language.Parser]::ParseFile($file.FullName, [ref]$null, [ref]$null)
            $calls = $ast.FindAll({ param($node)
                    $node -is [System.Management.Automation.Language.InvokeMemberExpressionAst] -and "$($node.Member)" -eq 'ShouldProcess' }, $true)
            foreach ($call in $calls) { "$($file.Name):$($call.Extent.StartLineNumber)" }
        }
        $offenders | Should -BeNullOrEmpty -Because 'ShouldProcess called directly misses the preferences the calling script set, and combined with $Force it acts under -WhatIf; call Confirm-JIMAction instead'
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
