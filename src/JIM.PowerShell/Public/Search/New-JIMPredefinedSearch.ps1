# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function New-JIMPredefinedSearch {
    <#
    .SYNOPSIS
        Creates a Predefined Search in JIM.

    .DESCRIPTION
        Creates a custom Predefined Search for a Metaverse Object Type, with the columns its list shows and the criteria
        it filters by, as one change. The Object Type cannot be changed afterwards.

        Without -CriteriaGroup the search returns every object of its type, and unless -IsEnabled is $false it does so
        as soon as it is created. Criteria can also be changed later with New-JIMPredefinedSearchCriteriaGroup and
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
        Sorts by a date of the Metaverse Object itself instead of an attribute: Created, or LastUpdated. Objects that
        have never changed have no LastUpdated value.

    .PARAMETER DefaultSortDirection
        The direction of the default sort given by one of the three parameters above: asc, which is the default, or desc.
        Without a default sort, the list opens by Display Name, ascending.

    .PARAMETER CriteriaGroup
        The criteria the search filters by, as one or more groups, each a hashtable or object. Top-level groups are
        combined with OR. A group has the keys Type ('All', meaning every criterion must match, which is the default,
        or 'Any'), Criteria, and ChildGroups for groups nested within it. A criterion has one of MetaverseAttributeName,
        MetaverseAttributeId and ObjectProperty (Created or LastUpdated, a date of the Metaverse Object itself),
        ComparisonType, and the value key for the data type (StringValue, IntValue,
        LongValue, DecimalValue, DateTimeValue, BoolValue or GuidValue), with the meanings of the parameters of the
        same names on New-JIMPredefinedSearchCriterion. CaseSensitive applies to Text. A relative date is given by
        RelativeCount, RelativeUnit and RelativeDirection.

    .PARAMETER IsDefaultForMetaverseObjectType
        $true makes this search the list of its Metaverse Object Type. Only for a type that is not built in. Whichever
        search was the type's default stops being it. A disabled search gives the type no list until it is enabled.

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

    .EXAMPLE
        New-JIMPredefinedSearch -Name 'Finance starters' -Uri 'finance-starters' -ObjectTypeName 'User' -ColumnAttributeName 'Display Name' -CriteriaGroup @{
            Type     = 'All'
            Criteria = @(
                @{ MetaverseAttributeName = 'Department'; ComparisonType = 'Equals'; StringValue = 'Finance' }
                @{ MetaverseAttributeName = 'Employee Start Date'; ComparisonType = 'GreaterThan'; RelativeCount = 30; RelativeUnit = 'Days'; RelativeDirection = 'Ago' }
            )
        }

        Creates a search, with its criteria, of the Finance Users who started in the last 30 days or are yet to start.

    .EXAMPLE
        New-JIMPredefinedSearch -Name 'Untouched Users' -Uri 'untouched-users' -ObjectTypeName 'User' -ColumnAttributeName 'Display Name' -DefaultSortProperty LastUpdated -CriteriaGroup @{
            Type     = 'Any'
            Criteria = @(
                @{ ObjectProperty = 'LastUpdated'; ComparisonType = 'LessThan'; RelativeCount = 90; RelativeUnit = 'Days'; RelativeDirection = 'Ago' }
                @{ ObjectProperty = 'LastUpdated'; ComparisonType = 'HasNoValue' }
            )
        }

        Creates a search of the Users nothing has changed for 90 days, including those never changed.

    .EXAMPLE
        New-JIMPredefinedSearch -Name 'All Devices' -Uri 'all-devices' -ObjectTypeName 'Device' -ColumnAttributeName 'Asset Tag' -IsDefaultForMetaverseObjectType $true

        Gives the custom Metaverse Object Type 'Device' its list of objects.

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
        [ValidateSet('Created', 'LastUpdated')]
        [string]$DefaultSortProperty,

        [Parameter()]
        [ValidateSet('asc', 'desc')]
        [string]$DefaultSortDirection = 'asc',

        [Parameter()]
        [object[]]$CriteriaGroup,

        [Parameter()]
        [bool]$IsDefaultForMetaverseObjectType,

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
            $attributeIds = @{}
            $criteriaGroups = @(foreach ($group in @($CriteriaGroup | Where-Object { $null -ne $_ })) {
                    ConvertTo-JIMPredefinedSearchCriteriaGroup -Group $group -AttributeIds $attributeIds
                })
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
        if ($criteriaGroups.Count -gt 0) {
            $body.criteriaGroups = $criteriaGroups
        }
        if ($PSBoundParameters.ContainsKey('IsDefaultForMetaverseObjectType')) {
            $body.isDefaultForMetaverseObjectType = $IsDefaultForMetaverseObjectType
        }
        if ($PSBoundParameters.ContainsKey('IsEnabled')) {
            $body.isEnabled = $IsEnabled
        }
        if ($ChangeReason) {
            $body.changeReason = $ChangeReason
        }

        if (-not (Confirm-JIMAction -Cmdlet $PSCmdlet -Target $Name -Action "Create Predefined Search")) {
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
