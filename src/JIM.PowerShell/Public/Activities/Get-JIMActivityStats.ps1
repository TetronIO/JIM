# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function Get-JIMActivityStats {
    <#
    .SYNOPSIS
        Gets execution statistics for an activity.

    .DESCRIPTION
        Retrieves detailed execution statistics for an activity, including
        counts of processed items, errors, and timing information. For an export run,
        followUps also says where the work it set in motion stands now: its Initial
        Passwords and Exchange recipient changes, counted by kind and state.

        Works for any activity, not only Run Profile executions. outcomeTypeCounts
        says how many outcomes of each type the activity's execution items record,
        which is the breakdown for an activity that is not a Run Profile execution,
        such as the recall a deleted Synchronisation Rule runs. An activity that
        records no execution items returns zero counts.

    .PARAMETER Id
        The activity to get statistics for.

    .OUTPUTS
        The activity's execution statistics.

    .EXAMPLE
        Get-JIMActivityStats -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890"

        Gets execution statistics for the specified activity.

    .EXAMPLE
        Get-JIMActivity | Select-Object -First 1 | Get-JIMActivityStats

        Gets statistics for the most recent activity.

    .EXAMPLE
        Start-JIMRunProfile -ConnectedSystemId 1 -RunProfileId 1 -PassThru |
            ForEach-Object { Get-JIMActivityStats -Id $_.activityId }

        Executes a Run Profile and gets its statistics.

    .LINK
        Get-JIMActivity
        Start-JIMRunProfile
    #>
    [CmdletBinding()]
    [OutputType('JIM.ActivityRunProfileExecutionStatsDto')]
    param(
        [Parameter(Mandatory, ValueFromPipelineByPropertyName)]
        [Alias('ActivityId')]
        [guid]$Id
    )

    process {
        # Check connection first
        if (-not $script:JIMConnection) {
            Write-Error "You are not connected to JIM. Run Connect-JIM -Url <your JIM URL> to authenticate, then try again."
            return
        }

        Write-Verbose "Getting execution statistics for Activity ID: $Id"

        $result = Invoke-JIMApi -Endpoint "/api/v1/activities/$Id/stats"
        $result
    }
}
