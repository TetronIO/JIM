# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function Set-JIMPredefinedSearch {
    <#
    .SYNOPSIS
        Updates a Predefined Search in JIM.

    .DESCRIPTION
        Applies a partial update to a Predefined Search identified by its ID. Only the
        parameters that are explicitly provided are sent to the server; omitted fields
        are left unchanged.

        Disabled searches are hidden from the portal and from the end-user search API
        (Search-JIMMetaverseObject). They remain visible in the admin UI and to this cmdlet.

    .PARAMETER Id
        The ID of the Predefined Search to update.

    .PARAMETER IsEnabled
        Whether end users can see and run the search: $true to enable it, $false to disable it. Left as it is when
        omitted.

    .PARAMETER ChangeReason
        Why the change was made, recorded on the audit Activity and shown in the search's Configuration Change
        History.

    .PARAMETER PassThru
        Returns the updated search.

    .OUTPUTS
        With -PassThru, the updated search in full, as Get-JIMPredefinedSearch -Id returns it; otherwise nothing.

    .EXAMPLE
        Set-JIMPredefinedSearch -Id 3 -IsEnabled $false

        Disables the Predefined Search with ID 3.

    .EXAMPLE
        Get-JIMPredefinedSearch -Uri 'distribution-groups' | Set-JIMPredefinedSearch -IsEnabled $false

        Disables the 'distribution-groups' Predefined Search by piping its header in.

    .EXAMPLE
        Set-JIMPredefinedSearch -Id 3 -IsEnabled $true -PassThru

        Enables the search and returns the updated header.

    .EXAMPLE
        Set-JIMPredefinedSearch -Id 3 -IsEnabled $false -ChangeReason "Retiring in favour of new search (CHG0128)"

        Disables the search and records the reason on its Configuration Change History.

    .LINK
        Get-JIMPredefinedSearch
        Search-JIMMetaverseObject
    #>
    [CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'Medium')]
    [OutputType('JIM.PredefinedSearchDetailDto')]
    param(
        [Parameter(Mandatory, ValueFromPipelineByPropertyName)]
        [int]$Id,

        [Parameter()]
        [bool]$IsEnabled,

        [ValidateNotNullOrEmpty()]
        [string]$ChangeReason,

        [switch]$PassThru
    )

    process {
        if (-not $script:JIMConnection) {
            Write-Error "You are not connected to JIM. Run Connect-JIM -Url <your JIM URL> to authenticate, then try again."
            return
        }

        # Build a partial update body that only contains fields the caller explicitly bound.
        # Checking $PSBoundParameters distinguishes "-IsEnabled $false" (intentional) from
        # "-IsEnabled not provided" (leave unchanged) — [bool] alone cannot express this.
        $body = @{}
        if ($PSBoundParameters.ContainsKey('IsEnabled')) {
            $body.isEnabled = $IsEnabled
        }
        if ($ChangeReason) {
            $body.changeReason = $ChangeReason
        }

        if ($body.Count -eq 0) {
            Write-Warning "No updates specified."
            return
        }

        if (-not (Confirm-JIMAction -Cmdlet $PSCmdlet -Target "Predefined Search ID $Id" -Action "Update")) {
            return
        }

        Write-Verbose "Updating Predefined Search: $Id"

        try {
            Invoke-JIMApi -Endpoint "/api/v1/predefined-searches/$Id" -Method 'PATCH' -Body $body | Out-Null
        }
        catch {
            Write-Error "Failed to update Predefined Search: $_"
            return
        }

        if ($PassThru) {
            Get-JIMPredefinedSearch -Id $Id
        }
    }
}
