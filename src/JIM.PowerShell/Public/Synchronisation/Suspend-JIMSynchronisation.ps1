# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function Suspend-JIMSynchronisation {
    <#
    .SYNOPSIS
        Pauses synchronisation.

    .DESCRIPTION
        Pauses synchronisation for the whole of JIM, so no new run starts until it is resumed. Runs already under
        way finish. Schedule runs that come due are skipped, and a run requested through the REST API or
        PowerShell is refused unless it is started with -RunWhilePaused.

        Pausing is refused if synchronisation is already paused. Resume with Resume-JIMSynchronisation.

    .PARAMETER Reason
        Why synchronisation is being paused, up to 500 characters. It is recorded on the pause's Activity and shown
        to anyone whose run is refused.

    .PARAMETER WarnAfter
        How long the pause may last before JIM warns that it has gone on longer than expected, for example
        ([TimeSpan]::FromHours(8)). The pause is not ended when it passes. Omit it for no warning.

    .PARAMETER Force
        Suppresses the confirmation prompt.

    .OUTPUTS
        The synchronisation state once paused.

    .EXAMPLE
        Suspend-JIMSynchronisation -Reason 'Directory migration weekend'

        Pauses synchronisation, prompting for confirmation.

    .EXAMPLE
        Suspend-JIMSynchronisation -Reason 'Reloading HR' -WarnAfter ([TimeSpan]::FromHours(8)) -Force

        Pauses synchronisation without prompting, and warns if the pause is still in place after eight hours.

    .LINK
        Resume-JIMSynchronisation
        Get-JIMSynchronisationState
        Clear-JIMConnectedSystem
    #>
    [CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
    [OutputType('JIM.SynchronisationStateDto')]
    param(
        [Parameter(Mandatory)]
        [ValidateNotNullOrEmpty()]
        [ValidateLength(1, 500)]
        [string]$Reason,

        [TimeSpan]$WarnAfter,

        [switch]$Force
    )

    process {
        # Check connection first
        if (-not $script:JIMConnection) {
            Write-Error "You are not connected to JIM. Run Connect-JIM -Url <your JIM URL> to authenticate, then try again."
            return
        }

        if (Confirm-JIMAction -Cmdlet $PSCmdlet -Target 'Synchronisation' -Action 'Pause synchronisation' -Force:$Force) {
            Write-Verbose "Pausing synchronisation"

            $body = @{ reason = $Reason }
            if ($PSBoundParameters.ContainsKey('WarnAfter')) {
                # The API reads a TimeSpan as [d.]hh:mm:ss, which is what the invariant 'c' format writes.
                $body.warnAfter = $WarnAfter.ToString('c')
            }

            try {
                Invoke-JIMApi -Endpoint '/api/v1/synchronisation-state/pause' -Method 'POST' -Body $body
            }
            catch {
                Write-Error "Failed to pause synchronisation: $_"
            }
        }
    }
}
