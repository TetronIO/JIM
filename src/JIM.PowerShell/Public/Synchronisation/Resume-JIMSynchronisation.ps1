# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function Resume-JIMSynchronisation {
    <#
    .SYNOPSIS
        Resumes synchronisation after a pause.

    .DESCRIPTION
        Ends the pause started by Suspend-JIMSynchronisation, so runs can start again. Schedule runs skipped during
        the pause are not made up; the next one that comes due starts as normal.

        Resuming is refused if synchronisation is not paused.

    .PARAMETER Note
        A note on why synchronisation is being resumed, up to 500 characters, recorded on the resume's Activity.

    .PARAMETER Force
        Suppresses the confirmation prompt.

    .OUTPUTS
        The synchronisation state once resumed.

    .EXAMPLE
        Resume-JIMSynchronisation

        Resumes synchronisation.

    .EXAMPLE
        Resume-JIMSynchronisation -Note 'Migration complete and verified' -Force

        Resumes synchronisation without prompting, recording why.

    .LINK
        Suspend-JIMSynchronisation
        Get-JIMSynchronisationState
    #>
    [CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'Medium')]
    [OutputType('JIM.SynchronisationStateDto')]
    param(
        [ValidateLength(0, 500)]
        [string]$Note,

        [switch]$Force
    )

    process {
        # Check connection first
        if (-not $script:JIMConnection) {
            Write-Error "You are not connected to JIM. Run Connect-JIM -Url <your JIM URL> to authenticate, then try again."
            return
        }

        if (Confirm-JIMAction -Cmdlet $PSCmdlet -Target 'Synchronisation' -Action 'Resume synchronisation' -Force:$Force) {
            Write-Verbose "Resuming synchronisation"

            $request = @{
                Endpoint = '/api/v1/synchronisation-state/resume'
                Method   = 'POST'
            }
            # The body is optional on the endpoint; send one only when there is a note to record.
            if ($PSBoundParameters.ContainsKey('Note') -and $Note) {
                $request.Body = @{ note = $Note }
            }

            try {
                Invoke-JIMApi @request
            }
            catch {
                Write-Error "Failed to resume synchronisation: $_"
            }
        }
    }
}
