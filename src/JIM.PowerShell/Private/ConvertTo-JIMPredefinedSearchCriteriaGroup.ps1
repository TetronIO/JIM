# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function ConvertTo-JIMPredefinedSearchCriteriaGroup {
    <#
    .SYNOPSIS
        Builds the request shape of a Predefined Search criteria group from a hashtable or object.

    .DESCRIPTION
        Internal helper. A group has the keys Type ('All', which is the default, or 'Any'), Criteria and ChildGroups.
        A criterion has one of MetaverseAttributeId, MetaverseAttributeName and ObjectProperty, ComparisonType, the
        value key for the data type, and for a relative date RelativeCount, RelativeUnit and RelativeDirection.
        An unknown key throws, rather than being ignored and saving a search that filters by less than was asked.
        Whether a criterion is usable is the server's to decide.

    .PARAMETER Group
        The group to convert.

    .PARAMETER AttributeIds
        Names already resolved to ids, shared across the calls for one search.
    #>
    [CmdletBinding()]
    [OutputType([hashtable])]
    param(
        [Parameter(Mandatory)]
        [object]$Group,

        [Parameter(Mandatory)]
        [hashtable]$AttributeIds
    )

    $toTable = {
        param($Value, [string[]]$Allowed, [string]$What)

        $table = @{}
        if ($Value -is [System.Collections.IDictionary]) {
            foreach ($key in $Value.Keys) { $table[[string]$key] = $Value[$key] }
        }
        else {
            foreach ($property in $Value.PSObject.Properties) { $table[$property.Name] = $property.Value }
        }
        $unknown = @($table.Keys | Where-Object { $_ -notin $Allowed })
        if ($unknown.Count -gt 0) {
            throw "Unknown $What key '$($unknown -join "', '")'. The keys are: $($Allowed -join ', ')."
        }
        $table
    }

    $source = & $toTable $Group @('Type', 'Criteria', 'ChildGroups') 'criteria group'
    $valueKeys = @('StringValue', 'IntValue', 'LongValue', 'DecimalValue', 'DateTimeValue', 'BoolValue', 'GuidValue',
        'CaseSensitive', 'ValueMode', 'RelativeCount', 'RelativeUnit', 'RelativeDirection')

    $criteria = @(foreach ($item in @($source['Criteria'] | Where-Object { $null -ne $_ })) {
            $subjectKeys = @('MetaverseAttributeId', 'MetaverseAttributeName', 'ObjectProperty')
            $criterion = & $toTable $item ($subjectKeys + 'ComparisonType' + $valueKeys) 'criterion'
            if (@($subjectKeys | Where-Object { $criterion.ContainsKey($_) }).Count -ne 1) {
                throw "Each criterion needs one of MetaverseAttributeId, MetaverseAttributeName and ObjectProperty."
            }
            if (-not $criterion['ComparisonType']) {
                throw "Each criterion needs a ComparisonType."
            }

            $attributeId = $criterion['MetaverseAttributeId']
            if ($criterion.ContainsKey('MetaverseAttributeName')) {
                $name = [string]$criterion['MetaverseAttributeName']
                if (-not $AttributeIds.ContainsKey($name)) {
                    $AttributeIds[$name] = (Resolve-JIMMetaverseAttribute -Name $name).id
                }
                $attributeId = $AttributeIds[$name]
            }

            $request = @{
                comparisonType = [string]$criterion['ComparisonType']
            }
            if ($criterion.ContainsKey('ObjectProperty')) {
                $request.objectProperty = [string]$criterion['ObjectProperty']
            }
            else {
                $request.metaverseAttributeId = $attributeId
            }
            foreach ($key in $valueKeys | Where-Object { $criterion.ContainsKey($_) }) {
                $value = $criterion[$key]
                if ($value -is [datetime]) { $value = $value.ToString('o') }
                elseif ($value -is [guid]) { $value = $value.ToString() }
                $request[$key.Substring(0, 1).ToLowerInvariant() + $key.Substring(1)] = $value
            }
            if (@($request.Keys | Where-Object { $_ -in 'relativeCount', 'relativeUnit', 'relativeDirection' }).Count -gt 0 -and -not $request.ContainsKey('valueMode')) {
                $request.valueMode = 'Relative'
            }
            $request
        })

    $childGroups = @(foreach ($child in @($source['ChildGroups'] | Where-Object { $null -ne $_ })) {
            ConvertTo-JIMPredefinedSearchCriteriaGroup -Group $child -AttributeIds $AttributeIds
        })

    @{
        type        = if ($source['Type']) { [string]$source['Type'] } else { 'All' }
        criteria    = $criteria
        childGroups = $childGroups
    }
}
