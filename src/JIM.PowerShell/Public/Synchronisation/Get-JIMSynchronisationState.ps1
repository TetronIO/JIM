# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function Get-JIMSynchronisationState {
    <#
    .SYNOPSIS
        Gets whether synchronisation is paused.

    .DESCRIPTION
        Reports whether synchronisation is paused, and if it is, who paused it, why, and for how long. It also
        reports how many runs are under way and the next Schedule that is due, so you can see what a pause is
        holding back.

        Pause synchronisation with Suspend-JIMSynchronisation and resume it with Resume-JIMSynchronisation.

    .OUTPUTS
        The synchronisation state. Its Pause is empty while synchronisation is running.

    .EXAMPLE
        Get-JIMSynchronisationState

        Shows whether synchronisation is paused.

    .EXAMPLE
        (Get-JIMSynchronisationState).IsPaused

        Returns $true while synchronisation is paused.

    .LINK
        Suspend-JIMSynchronisation
        Resume-JIMSynchronisation
        Get-JIMActivity
    #>
    [CmdletBinding()]
    [OutputType('JIM.SynchronisationStateDto')]
    param()

    process {
        # Check connection first
        if (-not $script:JIMConnection) {
            Write-Error "You are not connected to JIM. Run Connect-JIM -Url <your JIM URL> to authenticate, then try again."
            return
        }

        Write-Verbose "Getting the synchronisation state"
        Invoke-JIMApi -Endpoint '/api/v1/synchronisation-state'
    }
}
