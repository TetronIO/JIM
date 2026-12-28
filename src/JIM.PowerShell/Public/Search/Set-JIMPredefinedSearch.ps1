# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function Set-JIMPredefinedSearch {
    <#
    .SYNOPSIS
        Updates a Predefined Search in JIM.

    .DESCRIPTION
        Applies a partial update to a Predefined Search identified by its ID. Only the
        parameters that are explicitly provided are sent to the server; omitted fields
        are left unchanged. Everything given in one call is recorded as one change.

        A built-in search's name and URI cannot be changed; its columns, default sort and enabled state can.

        Disabled searches are hidden from the portal and from the end-user search API
        (Search-JIMMetaverseObject). They remain visible in the admin UI and to this cmdlet.

    .PARAMETER Id
        The ID of the Predefined Search to update.

    .PARAMETER Name
        A new name for the search, unique among Predefined Searches, ignoring case; at most 200 characters.

    .PARAMETER Uri
        A new URI: lower case letters and digits, in words joined by single hyphens, unique among Predefined Searches.
        Anything that runs the search by its old URI stops finding it.

    .PARAMETER ColumnAttributeId
        The IDs of the Metaverse Attributes to show as columns, in display order, replacing all of the search's columns.
        If the list leaves out the attribute the search is sorted by, give a new default sort, or -ClearDefaultSort, in
        the same call.

    .PARAMETER ColumnAttributeName
        The names of the Metaverse Attributes to show as columns, instead of their IDs.

    .PARAMETER IsDefaultForMetaverseObjectType
        $true makes this search the list of its Metaverse Object Type, taking over from whichever search was; $false
        leaves the type without one. Only for a type that is not built in, and not for a built-in search. A disabled
        search gives the type no list until it is enabled. Left as it is when omitted.

    .PARAMETER IsEnabled
        Whether end users can see and run the search: $true to enable it, $false to disable it. Left as it is when
        omitted.

    .PARAMETER DefaultSortAttributeId
        Sorts the search's list in the portal by this Metaverse Attribute when it opens. It must be one of the search's
        columns, and single-valued Text, Number, LongNumber, Decimal, DateTime, Boolean or Guid.

    .PARAMETER DefaultSortAttributeName
        The name of the Metaverse Attribute to sort by, instead of its ID.

    .PARAMETER DefaultSortProperty
        Sorts by a date of the Metaverse Object itself instead of an attribute: Created, or LastUpdated. Objects that
        have never changed have no LastUpdated value.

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
        Set-JIMPredefinedSearch -Id 12 -Name 'New starters' -ColumnAttributeName 'Display Name', 'Department'

        Renames a custom search and replaces its columns.

    .EXAMPLE
        Set-JIMPredefinedSearch -Id 12 -IsDefaultForMetaverseObjectType $true

        Makes the search the list of its custom Metaverse Object Type.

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

        [ValidateNotNullOrEmpty()]
        [string]$Name,

        [ValidateNotNullOrEmpty()]
        [string]$Uri,

        [int[]]$ColumnAttributeId,

        [string[]]$ColumnAttributeName,

        [Parameter()]
        [bool]$IsDefaultForMetaverseObjectType,

        [Parameter()]
        [bool]$IsEnabled,

        [Parameter()]
        [int]$DefaultSortAttributeId,

        [ValidateNotNullOrEmpty()]
        [string]$DefaultSortAttributeName,

        [Parameter()]
        [ValidateSet('Created', 'LastUpdated')]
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

        if ($PSBoundParameters.ContainsKey('ColumnAttributeId') -and $PSBoundParameters.ContainsKey('ColumnAttributeName')) {
            Write-Error "Provide only one of -ColumnAttributeId and -ColumnAttributeName."
            return
        }
        $setsSort = $PSBoundParameters.Keys | Where-Object { $_ -like 'DefaultSort*' }
        if ($ClearDefaultSort -and $setsSort) {
            Write-Error "-ClearDefaultSort cannot be combined with the parameters that set a default sort."
            return
        }

        # Build a partial update body that only contains fields the caller explicitly bound.
        # Checking $PSBoundParameters distinguishes "-IsEnabled $false" (intentional) from
        # "-IsEnabled not provided" (leave unchanged) — [bool] alone cannot express this.
        $body = @{}
        if ($PSBoundParameters.ContainsKey('IsEnabled')) {
            $body.isEnabled = $IsEnabled
        }
        if ($PSBoundParameters.ContainsKey('IsDefaultForMetaverseObjectType')) {
            $body.isDefaultForMetaverseObjectType = $IsDefaultForMetaverseObjectType
        }
        if ($PSBoundParameters.ContainsKey('Name')) {
            $body.name = $Name
        }
        if ($PSBoundParameters.ContainsKey('Uri')) {
            $body.uri = $Uri
        }
        if ($ClearDefaultSort) {
            $body.clearDefaultSort = $true
        }
        try {
            $sort = Get-JIMPredefinedSearchDefaultSort -Bound $PSBoundParameters
            if ($sort) {
                $body.defaultSort = $sort
            }
            if ($PSBoundParameters.ContainsKey('ColumnAttributeName')) {
                $body.columnAttributeIds = @($ColumnAttributeName | ForEach-Object { (Resolve-JIMMetaverseAttribute -Name $_).id })
            }
            elseif ($PSBoundParameters.ContainsKey('ColumnAttributeId')) {
                $body.columnAttributeIds = @($ColumnAttributeId)
            }
        }
        catch {
            Write-Error $_
            return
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
