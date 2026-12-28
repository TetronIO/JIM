# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function Set-JIMSyncRule {
    <#
    .SYNOPSIS
        Changes a Synchronisation Rule.

    .DESCRIPTION
        Changes a Synchronisation Rule. What you leave out stays as it is.

        Some changes go ahead with a warning rather than being refused. Disabling a rule that holds the last enabled
        contributor of a Metaverse attribute that a Metaverse-Derived Attribute Flow reads writes a warning naming
        each such flow. Taking the rule into projecting into a Metaverse Object Type deleted When Authoritative
        Source Disconnected, from a Connected System that is not one of its authoritative sources, writes a warning
        that objects only this system holds will never be deleted. Any other warning the save raises about the
        rule's Attribute Flows is written too.

    .PARAMETER Id
        The ID of the Synchronisation Rule to change.

    .PARAMETER InputObject
        A Synchronisation Rule from Get-JIMSyncRule, through the pipeline.

    .PARAMETER Name
        The new name of the Synchronisation Rule. Must be unique across JIM, ignoring case and surrounding spaces; its own name may change case.

    .PARAMETER Description
        What the Synchronisation Rule is for, for administrators. $null or an empty string clears it.

    .PARAMETER Enable
        Enables the rule, so it takes part in synchronisation.

    .PARAMETER Disable
        Disables the rule, so synchronisation skips it.

    .PARAMETER ProjectToMetaverse
        On an import rule, whether it creates a Metaverse Object for each Connected System Object in scope that
        matches none.

    .PARAMETER ProvisionToConnectedSystem
        On an export rule, whether it creates a Connected System Object for each Metaverse Object in scope that has
        none.

    .PARAMETER InboundOutOfScopeAction
        On an import rule, what happens when a Connected System Object leaves the rule's scope. Disconnect breaks
        the join; whether the values it contributed are recalled as well depends on the Connected System Object
        Type's settings and the Metaverse Object Type's deletion settings. RemainJoined keeps the join and stops the
        values flowing.

    .PARAMETER OutboundDeprovisionAction
        On an export rule, what happens to a Connected System Object when its Metaverse Object leaves the rule's
        scope or is deleted: Disconnect breaks the join and leaves the object in the Connected System, Disable
        disables it there and then breaks the join, and Delete removes it from there. Disable needs a Connector that
        can disable an account (SupportsDisable on Get-JIMConnectorDefinition).

    .PARAMETER OutboundOutOfScopeAction
        On an export rule, what happens to the values the rule wrote to a Connected System Object when a Metaverse Object leaves its
        scope and the Connected System Object stays, because another rule manages it or takes it over, or it was joined on import.
        RecallValues clears them, except any another rule still writes; LeaveValues leaves them in place. Refused on an
        import rule.

    .PARAMETER ReEnableOnReturn
        On an export rule that deprovisions with Disable, whether an account JIM disabled is re-enabled when the rule covers its
        person again. The account keeps its old password and any group memberships it still has. An Attribute Flow that sets
        the account's enabled state decides it instead. Refused on an import rule.

    .PARAMETER EnforceState
        On an export rule, whether a change imported from the Connected System re-evaluates the rule, so the value
        JIM exported is put back when the target drifts from it.

    .PARAMETER ChangeReason
        An optional reason for the change, recorded against this Synchronisation Rule's change history.

    .PARAMETER PreviewActivityId
        The Configuration Change Preview this change was made after reading, as returned by
        New-JIMConfigurationChangePreview -SyncRuleId. Recorded on the change's Activity so
        "previewed, then applied" is auditable rather than a claim.

    .PARAMETER SaveAnyway
        Saves even though the change stops configuration test cases passing. Without it, or
        -AcceptNewResult, such a change is refused, nothing is saved, and the error names each case.
        Configuration History records the cases saved past, by name.

    .PARAMETER AcceptNewResult
        Takes what the configuration now gives as what each configuration test case that stopped
        passing expects, rewriting those cases, and saves. A case whose new result cannot be
        expected (it needs review, could not run, or its Scope cannot be determined) still refuses
        the change unless -SaveAnyway is given too.

    .PARAMETER PassThru
        Returns the rule as changed.

    .OUTPUTS
        With -PassThru, the rule as changed; otherwise nothing. Its warnings are written to the warning stream
        either way. AwaitingSynchronisation lists each Connected System Object Type an import rule's change makes its
        Connected System's next synchronisation, Delta or Full, process in full, with how many objects that is and about
        how long it takes; it is empty for an export rule and for a change that needs none, and a line for each type
        saying the same is written to the warning stream.

    .EXAMPLE
        Set-JIMSyncRule -Id 1 -Name "Updated Rule Name"

        Updates the name of the Synchronisation Rule with ID 1.

    .EXAMPLE
        Set-JIMSyncRule -Id 1 -Description "Imports user accounts from the HR system"

        Updates the description of the Synchronisation Rule with ID 1. Pass -Description '' to clear it.

    .EXAMPLE
        Set-JIMSyncRule -Id 1 -Disable

        Disables the Synchronisation Rule with ID 1.

    .EXAMPLE
        Set-JIMSyncRule -Id 1 -Enable -ChangeReason "Re-enabled after maintenance (CHG0042)" -PassThru

        Enables the Synchronisation Rule, records a reason against its change history, and returns the updated object.

    .EXAMPLE
        Get-JIMSyncRule -Id 1 | Set-JIMSyncRule -ProjectToMetaverse $true

        Updates a Synchronisation Rule from the pipeline to enable projection.

    .LINK
        Get-JIMSyncRule
        New-JIMSyncRule
        Remove-JIMSyncRule
    #>
    [CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'Medium', DefaultParameterSetName = 'ById')]
    [OutputType('JIM.SyncRuleSaveResponse')]
    param(
        [Parameter(Mandatory, ParameterSetName = 'ById', ValueFromPipelineByPropertyName)]
        [Parameter(Mandatory, ParameterSetName = 'Enable', ValueFromPipelineByPropertyName)]
        [Parameter(Mandatory, ParameterSetName = 'Disable', ValueFromPipelineByPropertyName)]
        [int]$Id,

        [Parameter(Mandatory, ParameterSetName = 'ByInputObject', ValueFromPipeline)]
        [PSCustomObject]$InputObject,

        [Parameter()]
        [ValidateNotNullOrEmpty()]
        [string]$Name,

        [Parameter()]
        [string]$Description,

        [Parameter(Mandatory, ParameterSetName = 'Enable')]
        [switch]$Enable,

        [Parameter(Mandatory, ParameterSetName = 'Disable')]
        [switch]$Disable,

        [Parameter()]
        [bool]$ProjectToMetaverse,

        [Parameter()]
        [bool]$ProvisionToConnectedSystem,

        [Parameter()]
        [ValidateSet('Disconnect', 'RemainJoined')]
        [string]$InboundOutOfScopeAction,

        [Parameter()]
        [ValidateSet('Disconnect', 'Disable', 'Delete')]
        [string]$OutboundDeprovisionAction,

        [Parameter()]
        [ValidateSet('RecallValues', 'LeaveValues')]
        [string]$OutboundOutOfScopeAction,

        [Parameter()]
        [bool]$ReEnableOnReturn,

        [Parameter()]
        [bool]$EnforceState,

        [Parameter()]
        [ValidateNotNullOrEmpty()]
        [string]$ChangeReason,

        [Parameter()]
        [guid]$PreviewActivityId,

        [switch]$SaveAnyway,

        [switch]$AcceptNewResult,

        [switch]$PassThru
    )

    process {
        # Check connection first
        if (-not $script:JIMConnection) {
            Write-Error "You are not connected to JIM. Run Connect-JIM -Url <your JIM URL> to authenticate, then try again."
            return
        }

        $ruleId = if ($InputObject) { $InputObject.id } else { $Id }

        # Build update body
        $body = @{}

        if ($Name) {
            $body.name = $Name
        }

        if ($PSBoundParameters.ContainsKey('Description')) {
            $body.description = $Description
        }

        if ($Enable) {
            $body.enabled = $true
        }
        elseif ($Disable) {
            $body.enabled = $false
        }

        if ($PSBoundParameters.ContainsKey('ProjectToMetaverse')) {
            $body.projectToMetaverse = $ProjectToMetaverse
        }

        if ($PSBoundParameters.ContainsKey('ProvisionToConnectedSystem')) {
            $body.provisionToConnectedSystem = $ProvisionToConnectedSystem
        }

        if ($PSBoundParameters.ContainsKey('InboundOutOfScopeAction')) {
            $body.inboundOutOfScopeAction = $InboundOutOfScopeAction
        }

        if ($PSBoundParameters.ContainsKey('OutboundDeprovisionAction')) {
            $body.outboundDeprovisionAction = $OutboundDeprovisionAction
        }

        if ($PSBoundParameters.ContainsKey('OutboundOutOfScopeAction')) {
            $body.outboundOutOfScopeAction = $OutboundOutOfScopeAction
        }

        if ($PSBoundParameters.ContainsKey('ReEnableOnReturn')) {
            $body.reEnableOnReturn = $ReEnableOnReturn
        }

        if ($PSBoundParameters.ContainsKey('EnforceState')) {
            $body.enforceState = $EnforceState
        }

        # A change reason alone is not an update; require at least one actual property change first.
        if ($body.Count -eq 0) {
            Write-Warning "No updates specified."
            return
        }

        if ($PSBoundParameters.ContainsKey('ChangeReason')) {
            $body.changeReason = $ChangeReason
        }

        if ($PSBoundParameters.ContainsKey('PreviewActivityId')) {
            $body.previewActivityId = $PreviewActivityId
        }

        $displayName = $Name ?? $ruleId

        if (Confirm-JIMAction -Cmdlet $PSCmdlet -Target $displayName -Action "Update Synchronisation Rule") {
            Write-Verbose "Updating Synchronisation Rule: $ruleId"

            try {
                # The save gate (#2055 Phase 4b): what to do if the change stops configuration test cases passing.
                if ($SaveAnyway) { $body.saveAnyway = $true }
                if ($AcceptNewResult) { $body.acceptNewResults = $true }
                $result = Invoke-JIMApi -Endpoint "/api/v1/synchronisation/sync-rules/$ruleId" -Method 'PUT' -Body $body

                Write-Verbose "Updated Synchronisation Rule: $ruleId"

                # Non-blocking warnings the save raised (#1750); the save went ahead, and each is written as the
                # server phrased it.
                foreach ($saveWarning in @($result.Warnings | Where-Object { $_ })) {
                    Write-Warning $saveWarning
                }

                # Derived flows the update left with a missing input (#1750, FR 3): reported, never blocking.
                Write-JIMDependentDerivedFlowWarning -DependentDerivedFlows $result.DependentDerivedFlows

                # The update took the rule into projecting from a system that is not an authoritative source of the
                # type (#1256): reported, never blocking.
                if ($result.deletionSourceWarning) {
                    Write-Warning $result.deletionSourceWarning
                }

                # The Object Types the save made the next synchronisation process in full (#2615): advised, never blocking.
                Write-JIMAwaitingSynchronisationWarning -AwaitingSynchronisation $result.AwaitingSynchronisation

                if ($PassThru) {
                    $result
                }
            }
            catch {
                Write-Error "Failed to update Synchronisation Rule: $_"
            }
        }
    }
}
