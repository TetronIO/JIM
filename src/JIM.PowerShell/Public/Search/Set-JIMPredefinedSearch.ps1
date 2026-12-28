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

    .PARAMETER DefaultSortAttributeId
        Sorts the search's list in the portal by this Metaverse Attribute when it opens. It must be one of the search's
        columns, and single-valued Text, Number, LongNumber, Decimal, DateTime, Boolean or Guid.

    .PARAMETER DefaultSortAttributeName
        The name of the Metaverse Attribute to sort by, instead of its ID.

    .PARAMETER DefaultSortProperty
        Sorts by a date of the Metaverse Object itself instead of an attribute: Created.

    .PARAMETER DefaultSortDirection
        The direction of the default sort given by one of the three parameters above: asc, which is the default, or desc.

    .PARAMETER ClearDefaultSort
        Removes the default sort, so the search's list opens by Display Name, ascending.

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

    .EXAMPLE
        Set-JIMPredefinedSearch -Id 3 -DefaultSortAttributeName 'Employee End Date' -DefaultSortDirection desc

        Opens the search with the latest Employee End Date first.

    .EXAMPLE
        Set-JIMPredefinedSearch -Id 3 -ClearDefaultSort

        Opens the search by Display Name again.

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

        [Parameter()]
        [int]$DefaultSortAttributeId,

        [ValidateNotNullOrEmpty()]
        [string]$DefaultSortAttributeName,

        [Parameter()]
        [ValidateSet('Created')]
        [string]$DefaultSortProperty,

        [Parameter()]
        [ValidateSet('asc', 'desc')]
        [string]$DefaultSortDirection = 'asc',

        [switch]$ClearDefaultSort,

        [ValidateNotNullOrEmpty()]
        [string]$ChangeReason,

        [switch]$PassThru
    )

    process {
        if (-not $script:JIMConnection) {
            Write-Error "You are not connected to JIM. Run Connect-JIM -Url <your JIM URL> to authenticate, then try again."
            return
        }

        $sortTargets = @('DefaultSortAttributeId', 'DefaultSortAttributeName', 'DefaultSortProperty' |
            Where-Object { $PSBoundParameters.ContainsKey($_) })
        if ($sortTargets.Count -gt 1) {
            Write-Error "Provide only one of -DefaultSortAttributeId, -DefaultSortAttributeName and -DefaultSortProperty."
            return
        }
        if ($ClearDefaultSort -and ($sortTargets.Count -gt 0 -or $PSBoundParameters.ContainsKey('DefaultSortDirection'))) {
            Write-Error "-ClearDefaultSort cannot be combined with the parameters that set a default sort."
            return
        }
        if ($PSBoundParameters.ContainsKey('DefaultSortDirection') -and $sortTargets.Count -eq 0) {
            Write-Error "-DefaultSortDirection needs -DefaultSortAttributeId, -DefaultSortAttributeName or -DefaultSortProperty."
            return
        }

        # Build a partial update body that only contains fields the caller explicitly bound.
        # Checking $PSBoundParameters distinguishes "-IsEnabled $false" (intentional) from
        # "-IsEnabled not provided" (leave unchanged) — [bool] alone cannot express this.
        $body = @{}
        if ($PSBoundParameters.ContainsKey('IsEnabled')) {
            $body.isEnabled = $IsEnabled
        }
        if ($ClearDefaultSort) {
            $body.clearDefaultSort = $true
        }
        elseif ($sortTargets.Count -gt 0) {
            $sort = @{ descending = $DefaultSortDirection -eq 'desc' }
            if ($PSBoundParameters.ContainsKey('DefaultSortProperty')) {
                $sort.objectProperty = $DefaultSortProperty
            }
            elseif ($PSBoundParameters.ContainsKey('DefaultSortAttributeId')) {
                $sort.metaverseAttributeId = $DefaultSortAttributeId
            }
            else {
                try {
                    $sort.metaverseAttributeId = (Resolve-JIMMetaverseAttribute -Name $DefaultSortAttributeName).id
                }
                catch {
                    Write-Error $_
                    return
                }
            }
            $body.defaultSort = $sort
        }
        if ($ChangeReason) {
            $body.changeReason = $ChangeReason
        }

        if ($body.Count -eq 0) {
            Write-Warning "No updates specified."
            return
        }

        if (-not $PSCmdlet.ShouldProcess("Predefined Search ID $Id", "Update")) {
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
