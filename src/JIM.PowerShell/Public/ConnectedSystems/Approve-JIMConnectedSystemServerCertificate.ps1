# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function Approve-JIMConnectedSystemServerCertificate {
    <#
    .SYNOPSIS
        Trusts the certificate a Connected System's server is presenting.

    .DESCRIPTION
        Reads the certificate from the server again, checks it against the SHA-256 fingerprint (or SHA-1
        thumbprint) you supply, and adds it to the Trusted Certificates store through the audited path, so the
        addition carries an Activity naming who trusted it and why.

        Naming the certificate is required. Reading again at the moment of the decision is what makes a
        certificate that changed since you looked at it detectable rather than waved through: if the server is
        presenting anything else, nothing is trusted and both certificates' fingerprints are reported.

        Any certificate in the server's chain can be trusted: the server's own, an intermediate certificate
        authority, or the root. Each makes the connection work; the higher in the chain, the more renewals
        the decision survives, so the root (rootFingerprintSha256) is the one that does not have to be repeated.
        Read the chain with Get-JIMConnectedSystemServerCertificate. Certificate authorities JIM had to
        download, rather than the server sending them, are stored alongside the one you trust.

    .PARAMETER ConnectedSystemId
        The ID of the Connected System whose server is asked.

    .PARAMETER FingerprintSha256
        The SHA-256 fingerprint of the certificate to trust, as read from the server. JIM reads the server again
        and trusts whichever certificate in the chain matches. Spaces and colons between the pairs are ignored.

    .PARAMETER Thumbprint
        The SHA-1 thumbprint of the certificate to trust: the alternative to FingerprintSha256, matched the same
        way. Spaces and colons between the pairs are ignored.

    .PARAMETER ChangeReason
        Why the certificate was trusted, recorded on the Activity and in the certificate's change history. JIM
        records a sentence naming the Connected System when none is given.

    .PARAMETER SettingValues
        Connectivity settings entered but not yet saved, keyed by setting ID, as for
        Get-JIMConnectedSystemServerCertificate.

    .PARAMETER PassThru
        Returns the outcome, with the certificate as it now sits in the certificate store.

    .OUTPUTS
        With -PassThru, the outcome; otherwise nothing.

    .EXAMPLE
        Approve-JIMConnectedSystemServerCertificate -ConnectedSystemId 42 `
            -FingerprintSha256 'A3F19C0E5B7D2468E1C93A0F7B25D8146CE90B3A7F12D4E85B60C9A31E7F2D48'

        Trusts the certificate, having checked that the server is still presenting the one named.

    .EXAMPLE
        $reading = Get-JIMConnectedSystemServerCertificate -ConnectedSystemId 42
        $reading.certificate.chain | Format-Table subject, source, downloadedFrom
        Approve-JIMConnectedSystemServerCertificate -ConnectedSystemId 42 `
            -FingerprintSha256 $reading.certificate.rootFingerprintSha256 `
            -ChangeReason 'Unblocking the HR Cloud connection test.'

        Looks at the chain the server presents, then trusts its root rather than the server's own
        certificate, so the decision survives renewal of everything beneath it. Check the fingerprint against the one
        the server's administrator gives you before running the second command.

    .EXAMPLE
        Approve-JIMConnectedSystemServerCertificate -ConnectedSystemId 42 `
            -Thumbprint '7B44E1902CF6A83D5518BE7719A0C4D62F8E3B01' `
            -SettingValues @{ 40 = 'https://hr.corp.local/scim/v2' } -PassThru

        Trusts the certificate presented by an endpoint that has been entered but not saved, naming it by its
        SHA-1 thumbprint.

    .LINK
        Get-JIMConnectedSystemServerCertificate
        Get-JIMCertificate
        Remove-JIMCertificate
    #>
    [CmdletBinding(SupportsShouldProcess, DefaultParameterSetName = 'BySha256')]
    [OutputType('JIM.TrustServerCertificateResponse')]
    param(
        # Aliased so a Connected System object pipes in; the noun here is the certificate, not the system,
        # so -Id unambiguously means "the Connected System" (see src/JIM.PowerShell/CLAUDE.md).
        [Parameter(Mandatory, ValueFromPipelineByPropertyName)]
        [Alias('Id')]
        [int]$ConnectedSystemId,

        [Parameter(Mandatory, ParameterSetName = 'BySha256')]
        [ValidateNotNullOrEmpty()]
        [string]$FingerprintSha256,

        [Parameter(Mandatory, ParameterSetName = 'ByThumbprint')]
        [ValidateNotNullOrEmpty()]
        [string]$Thumbprint,

        [ValidateNotNullOrEmpty()]
        [string]$ChangeReason,

        [hashtable]$SettingValues,

        [switch]$PassThru
    )

    process {
        # Check connection first
        if (-not $script:JIMConnection) {
            Write-Error "You are not connected to JIM. Run Connect-JIM -Url <your JIM URL> to authenticate, then try again."
            return
        }

        $named = if ($PSCmdlet.ParameterSetName -eq 'ByThumbprint') { $Thumbprint } else { $FingerprintSha256 }
        if (-not (Confirm-JIMAction -Cmdlet $PSCmdlet -Target "Connected System $ConnectedSystemId" -Action "Trust the server certificate $named")) {
            return
        }

        Write-Verbose "Trusting the server certificate for Connected System: $ConnectedSystemId"

        try {
            $body = if ($PSCmdlet.ParameterSetName -eq 'ByThumbprint') { @{ thumbprint = $Thumbprint } } else { @{ fingerprintSha256 = $FingerprintSha256 } }
            if ($ChangeReason) { $body.changeReason = $ChangeReason }
            if ($PSBoundParameters.ContainsKey('SettingValues')) {
                $body.settingValues = ConvertTo-JIMSettingValueUpdates -SettingValues $SettingValues
            }

            $response = Invoke-JIMApi -Endpoint "/api/v1/synchronisation/connected-systems/$ConnectedSystemId/server-certificate/trust" -Method 'POST' -Body $body

            Write-Verbose "Outcome: $($response.outcome)"

            if ($PassThru) {
                $response
            }
        }
        catch {
            # A refused fingerprint or thumbprint is a considered outcome rather than a fault, so say what happened
            # rather than leaving the caller with a bare conflict status.
            Write-Error "Failed to trust the server certificate: $_"
        }
    }
}
