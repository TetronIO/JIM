# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function New-JIMExampleDataSet {
    <#
    .SYNOPSIS
        Creates a new Example Data Set in JIM.

    .DESCRIPTION
        Creates a new Example Data Set: a named pool of string values (e.g. a list of
        cities, or first names) that Data Generation Templates can draw from when
        generating test identity data.

    .PARAMETER Name
        The name for the Example Data Set.

    .PARAMETER Culture
        The culture code the values are in, for example "en-GB".

    .PARAMETER Values
        The values that make up the Example Data Set.

    .PARAMETER ChangeReason
        A reason for the change, recorded on its Activity and shown in the Example Data Set's Configuration Change
        History.

    .PARAMETER PassThru
        Returns the created Example Data Set.

    .OUTPUTS
        With -PassThru, the created Example Data Set, with its values; otherwise nothing.

    .EXAMPLE
        New-JIMExampleDataSet -Name "UK Cities" -Culture "en-GB" -Values "London", "Manchester", "Bristol" -PassThru

        Creates a new Example Data Set of UK city names.

    .EXAMPLE
        New-JIMExampleDataSet -Name "UK Cities" -Culture "en-GB" -Values "London", "Bristol" -ChangeReason "Seeding UK test data (CHG0100)"

        Creates the Example Data Set and records the reason on its configuration change history.

    .LINK
        Get-JIMExampleDataSet
        Set-JIMExampleDataSet
        Remove-JIMExampleDataSet
    #>
    [CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'Medium')]
    [OutputType('JIM.ExampleDataSetDto')]
    param(
        [Parameter(Mandatory, Position = 0)]
        [ValidateNotNullOrEmpty()]
        [string]$Name,

        [Parameter(Mandatory)]
        [ValidateNotNullOrEmpty()]
        [string]$Culture,

        [Parameter()]
        [string[]]$Values,

        [ValidateNotNullOrEmpty()]
        [string]$ChangeReason,

        [switch]$PassThru
    )

    process {
        # Check connection first
        if (-not $script:JIMConnection) {
            Write-Error "You are not connected to JIM. Run Connect-JIM -Url <your JIM URL> to authenticate, then try again."
            return
        }

        if (Confirm-JIMAction -Cmdlet $PSCmdlet -Target $Name -Action "Create Example Data Set") {
            Write-Verbose "Creating Example Data Set: $Name"

            $body = @{
                name    = $Name
                culture = $Culture
            }
            if ($Values) {
                $body.values = @($Values)
            }
            if ($ChangeReason) {
                $body.changeReason = $ChangeReason
            }

            try {
                $response = Invoke-JIMApi -Endpoint "/api/v1/example-data/example-data-sets" -Method 'POST' -Body $body
                Write-Verbose "Created Example Data Set: $($response.id)"

                if ($PassThru) {
                    $response
                }
            }
            catch {
                Write-Error "Failed to create Example Data Set: $_"
            }
        }
    }
}
