# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function Remove-JIMPredefinedSearch {
    <#
    .SYNOPSIS
        Deletes a custom Predefined Search from JIM.

    .DESCRIPTION
        Deletes a custom Predefined Search with its columns and criteria. This cannot be undone. Built-in searches
        cannot be deleted; disable one with Set-JIMPredefinedSearch -IsEnabled $false to hide it.

    .PARAMETER Id
        The ID of the Predefined Search to delete.

    .PARAMETER ChangeReason
        Why the search was deleted, recorded on the audit Activity.

    .PARAMETER Force
        Suppresses the confirmation prompt.

    .OUTPUTS
        None.

    .EXAMPLE
        Remove-JIMPredefinedSearch -Id 12

        Deletes the Predefined Search with ID 12, after confirmation.

    .EXAMPLE
        Get-JIMPredefinedSearch -Uri 'starters' | Remove-JIMPredefinedSearch -Force -ChangeReason "Retired (CHG0128)"

        Deletes the 'starters' search without a prompt and records why.

    .LINK
        Get-JIMPredefinedSearch
        New-JIMPredefinedSearch
    #>
    [CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
    [OutputType([void])]
    param(
        [Parameter(Mandatory, ValueFromPipelineByPropertyName)]
        [int]$Id,

        [ValidateNotNullOrEmpty()]
        [string]$ChangeReason,

        [switch]$Force
    )

    process {
        if (-not $script:JIMConnection) {
            Write-Error "You are not connected to JIM. Run Connect-JIM -Url <your JIM URL> to authenticate, then try again."
            return
        }

        $target = "Predefined Search ID $Id"
        try {
            $search = Invoke-JIMApi -Endpoint "/api/v1/predefined-searches/$Id"
            if ($search.name) {
                $target = $search.name
            }
        }
        catch {
            Write-Verbose "Could not read the search's name: $_"
        }

        # Not Confirm-JIMAction: it does not see -WhatIf from a caller outside the module.
        if ($Force -and -not $PSBoundParameters.ContainsKey('Confirm')) {
            $ConfirmPreference = 'None'
        }
        if (-not $PSCmdlet.ShouldProcess($target, "Delete Predefined Search")) {
            return
        }

        $endpoint = "/api/v1/predefined-searches/$Id"
        if ($ChangeReason) {
            $endpoint += "?changeReason=$([uri]::EscapeDataString($ChangeReason))"
        }

        try {
            $null = Invoke-JIMApi -Endpoint $endpoint -Method 'DELETE'
        }
        catch {
            Write-Error "Failed to delete Predefined Search: $_"
        }
    }
}
