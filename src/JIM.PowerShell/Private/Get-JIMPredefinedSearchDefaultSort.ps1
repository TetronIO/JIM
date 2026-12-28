# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function Get-JIMPredefinedSearchDefaultSort {
    <#
    .SYNOPSIS
        Internal function turning a cmdlet's default sort parameters into the API's defaultSort object.

    .PARAMETER Bound
        The calling cmdlet's $PSBoundParameters.

    .OUTPUTS
        The defaultSort object to send, or nothing when no default sort was asked for. Throws when the parameters do not
        make one sort.
    #>
    [CmdletBinding()]
    [OutputType([hashtable])]
    param(
        [Parameter(Mandatory)]
        [System.Collections.Generic.IDictionary[string, object]]$Bound
    )

    $targets = @('DefaultSortAttributeId', 'DefaultSortAttributeName', 'DefaultSortProperty' |
        Where-Object { $Bound.ContainsKey($_) })
    if ($targets.Count -gt 1) {
        throw "Provide only one of -DefaultSortAttributeId, -DefaultSortAttributeName and -DefaultSortProperty."
    }
    if ($targets.Count -eq 0) {
        if ($Bound.ContainsKey('DefaultSortDirection')) {
            throw "-DefaultSortDirection needs -DefaultSortAttributeId, -DefaultSortAttributeName or -DefaultSortProperty."
        }
        return
    }

    $sort = @{ descending = $Bound.ContainsKey('DefaultSortDirection') -and $Bound['DefaultSortDirection'] -eq 'desc' }
    if ($Bound.ContainsKey('DefaultSortProperty')) {
        $sort.objectProperty = $Bound['DefaultSortProperty']
    }
    elseif ($Bound.ContainsKey('DefaultSortAttributeId')) {
        $sort.metaverseAttributeId = $Bound['DefaultSortAttributeId']
    }
    else {
        $sort.metaverseAttributeId = (Resolve-JIMMetaverseAttribute -Name $Bound['DefaultSortAttributeName']).id
    }
    $sort
}
