# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    The object counts a data scale template gives a scenario, as the interactive template menu shows them.

.DESCRIPTION
    Dot-source this file. A template's group count means nothing to a scenario that synchronises no groups (Scenario
    001 among them), and Scenarios 008 and 032 size their groups by tables of their own. The menu used to show one fixed
    list for every scenario, so it promised groups that never appeared. The counts are read from the functions
    the scenarios themselves use, so the two cannot drift apart.
#>

function Get-ScenarioTemplateSummary {
    <#
    .SYNOPSIS
        "1,000 users" or "1,000 users, 118 groups" for Scenario $ScenarioNumber at $Template; $null when the
        scenario does not support the template. A $null scenario number means all scenarios.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory = $true)]
        [AllowNull()]
        [Nullable[int]]$ScenarioNumber,

        [Parameter(Mandatory = $true)]
        [string]$Template
    )

    . "$PSScriptRoot/Test-Helpers.ps1"
    $scale = Get-TemplateScale -Template $Template
    $users = $scale.Users

    switch ($ScenarioNumber) {
        # Cross-Domain Entitlement Sync
        8 {
            . "$PSScriptRoot/Test-GroupHelpers.ps1"
            $groups = (Get-Scenario8GroupScale -Template $Template).TotalGroups
        }
        # Intra-type References: its own users as well as groups, and only some of the templates
        32 {
            . "$PSScriptRoot/Scenario32-Helpers.ps1"
            $supported = ((Get-Command Get-Scenario32Scale).Parameters['Template'].Attributes |
                Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }).ValidValues
            if ($Template -notin $supported) { return $null }
            $scenarioScale = Get-Scenario32Scale -Template $Template
            $users = $scenarioScale.Users
            $groups = $scenarioScale.Groups
        }
        # The Entra ID Connector at scale, against a tenant (039) and the stand-in Graph service (040)
        { $_ -in 39, 40 } { $groups = $scale.Groups }
        # Every other scenario synchronises no groups sized by the template
        default { $groups = $null }
    }

    $summary = '{0:N0} users' -f $users
    if ($null -eq $ScenarioNumber) { return "$summary; groups only in the scenarios that use them" }
    if ($null -eq $groups) { return $summary }
    $groupNoun = if ($groups -eq 1) { 'group' } else { 'groups' }
    return ('{0}, {1:N0} {2}' -f $summary, $groups, $groupNoun)
}
