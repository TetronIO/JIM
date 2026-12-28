# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function New-JIMPredefinedSearch {
    <#
    .SYNOPSIS
        Creates a Predefined Search in JIM.

    .DESCRIPTION
        Creates a custom Predefined Search for a Metaverse Object Type, with the columns its list shows. The Object Type
        cannot be changed afterwards. Add criteria to narrow the search with New-JIMPredefinedSearchCriteriaGroup and
        New-JIMPredefinedSearchCriterion.

    .PARAMETER Name
        The name users see. Unique among Predefined Searches, ignoring case; at most 200 characters.

    .PARAMETER Uri
        What the search is run by: lower case letters and digits, in words joined by single hyphens, unique among
        Predefined Searches; at most 200 characters.

    .PARAMETER ObjectTypeId
        The ID of the Metaverse Object Type whose objects the search returns.

    .PARAMETER ObjectTypeName
        The name of the Metaverse Object Type, instead of its ID.

    .PARAMETER ColumnAttributeId
        The IDs of the Metaverse Attributes to show as columns, in display order. Each must be assigned to the Object
        Type, and none may be Binary.

    .PARAMETER ColumnAttributeName
        The names of the Metaverse Attributes to show as columns, in display order, instead of their IDs.

    .PARAMETER DefaultSortAttributeId
        Sorts the search's list in the portal by this Metaverse Attribute when it opens. It must be one of the columns,
        and single-valued Text, Number, LongNumber, Decimal, DateTime, Boolean or Guid.

    .PARAMETER DefaultSortAttributeName
        The name of the Metaverse Attribute to sort by, instead of its ID.

    .PARAMETER DefaultSortProperty
        Sorts by a date of the Metaverse Object itself instead of an attribute: Created.

    .PARAMETER DefaultSortDirection
        The direction of the default sort given by one of the three parameters above: asc, which is the default, or desc.
        Without a default sort, the list opens by Display Name, ascending.

    .PARAMETER IsEnabled
        Whether end users can see and run the search. $true when omitted.

    .PARAMETER ChangeReason
        Why the search was created, recorded on the audit Activity and shown in the search's Configuration Change
        History.

    .OUTPUTS
        The created search in full, as Get-JIMPredefinedSearch -Id returns it.

    .EXAMPLE
        New-JIMPredefinedSearch -Name 'Starters' -Uri 'starters' -ObjectTypeName 'User' -ColumnAttributeName 'Display Name', 'Department'

        Creates a search of Users with two columns.

    .EXAMPLE
        New-JIMPredefinedSearch -Name 'Leavers by date' -Uri 'leavers-by-date' -ObjectTypeName 'User' -ColumnAttributeName 'Display Name', 'Employee End Date' -DefaultSortAttributeName 'Employee End Date' -DefaultSortDirection desc -IsEnabled $false

        Creates a disabled search that opens with the latest Employee End Date first.

    .LINK
        Get-JIMPredefinedSearch
        Set-JIMPredefinedSearch
        Remove-JIMPredefinedSearch
    #>
    [CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'Medium', DefaultParameterSetName = 'ByTypeIdColumnId')]
    [OutputType('JIM.PredefinedSearchDetailDto')]
    param(
        [Parameter(Mandatory)]
        [ValidateNotNullOrEmpty()]
        [string]$Name,

        [Parameter(Mandatory)]
        [ValidateNotNullOrEmpty()]
        [string]$Uri,

        [Parameter(Mandatory, ParameterSetName = 'ByTypeIdColumnId')]
        [Parameter(Mandatory, ParameterSetName = 'ByTypeIdColumnName')]
        [int]$ObjectTypeId,

        [Parameter(Mandatory, ParameterSetName = 'ByTypeNameColumnId')]
        [Parameter(Mandatory, ParameterSetName = 'ByTypeNameColumnName')]
        [ValidateNotNullOrEmpty()]
        [string]$ObjectTypeName,

        [Parameter(Mandatory, ParameterSetName = 'ByTypeIdColumnId')]
        [Parameter(Mandatory, ParameterSetName = 'ByTypeNameColumnId')]
        [int[]]$ColumnAttributeId,

        [Parameter(Mandatory, ParameterSetName = 'ByTypeIdColumnName')]
        [Parameter(Mandatory, ParameterSetName = 'ByTypeNameColumnName')]
        [string[]]$ColumnAttributeName,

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

        [Parameter()]
        [bool]$IsEnabled,

        [ValidateNotNullOrEmpty()]
        [string]$ChangeReason
    )

    process {
        if (-not $script:JIMConnection) {
            Write-Error "You are not connected to JIM. Run Connect-JIM -Url <your JIM URL> to authenticate, then try again."
            return
        }

        try {
            $sort = Get-JIMPredefinedSearchDefaultSort -Bound $PSBoundParameters
            if ($ObjectTypeName) {
                $ObjectTypeId = (Resolve-JIMMetaverseObjectType -Name $ObjectTypeName).id
            }
            $columnIds = if ($PSBoundParameters.ContainsKey('ColumnAttributeName')) {
                @($ColumnAttributeName | ForEach-Object { (Resolve-JIMMetaverseAttribute -Name $_).id })
            }
            else {
                @($ColumnAttributeId)
            }
        }
        catch {
            Write-Error $_
            return
        }

        $body = @{
            name                  = $Name
            uri                   = $Uri
            metaverseObjectTypeId = $ObjectTypeId
            columnAttributeIds    = @($columnIds)
        }
        if ($sort) {
            $body.defaultSort = $sort
        }
        if ($PSBoundParameters.ContainsKey('IsEnabled')) {
            $body.isEnabled = $IsEnabled
        }
        if ($ChangeReason) {
            $body.changeReason = $ChangeReason
        }

        if (-not $PSCmdlet.ShouldProcess($Name, "Create Predefined Search")) {
            return
        }

        try {
            Invoke-JIMApi -Endpoint '/api/v1/predefined-searches' -Method 'POST' -Body $body
        }
        catch {
            Write-Error "Failed to create Predefined Search: $_"
        }
    }
}
