# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function Get-JIMCertificateExpiry {
    <#
    .SYNOPSIS
        Reports when the certificates JIM itself depends on expire, and the command that renews each.

    .DESCRIPTION
        Returns one object per certificate JIM depends on, each where JIM is configured with it: WebServer (the HTTPS
        certificate JIM serves), DatabaseServer (the database server's certificate) and DatabaseCertificateAuthority
        (the certificate authority JIM checks the database server's certificate against). These are the certificates
        the warning on the portal's pages and the Certificates panel on the Operations page are about; the
        certificates JIM trusts when it connects to Connected Systems are Get-JIMCertificate's.

        Each certificate's Status is one of:

        - Valid: more than 60 days left. Nothing to do.
        - Within60Days, Within30Days, Within7Days: renew it soon. RenewalCommand is the command to run on the JIM
          server; renewing restarts the database or the web tier, so run it outside a synchronisation run.
        - Expired: renew it now. An expired HTTPS certificate stops browsers and scripts reaching JIM; an expired
          database certificate stops JIM's services connecting to the database.
        - Unavailable: JIM could not read it; Reason says why.

        JIM reads its certificates when it starts and every hour after, so DaysRemaining is as of that reading.
        RenewalCommand is empty for your own database server's certificate, which you renew the way your organisation
        renews any other. RenewalCommandAssumesDefaultLocation is true when the installation does not record where it
        is (JIM_SETUP_COMMAND is not set), so the command assumes JIM is installed in /opt/jim.

        Needs a Connect-JIM session with the Administrator role.

    .OUTPUTS
        One object per certificate, in the order WebServer, DatabaseServer, DatabaseCertificateAuthority, leaving out
        any JIM is not configured with: there is no WebServer certificate when a reverse proxy in front of JIM serves
        HTTPS, and no database certificates when JIM's connection to the database does not use TLS. Nothing until JIM
        has first read them, shortly after it starts.

    .EXAMPLE
        Get-JIMCertificateExpiry

        Lists the certificates with when each expires and how to renew it.

    .EXAMPLE
        Get-JIMCertificateExpiry | Format-Table Certificate, Status, DaysRemaining, NotAfter, RenewalCommand

        The columns that matter when planning a renewal.

    .EXAMPLE
        $due = Get-JIMCertificateExpiry | Where-Object Status -in 'Within7Days', 'Expired', 'Unavailable'
        if ($due) {
            $due | Format-List Certificate, Status, NotAfter, RenewalCommand, Reason
            exit 1
        }

        A monitoring check. Exits non-zero when a certificate expires within a week, has expired or could not be read,
        printing which and how to renew it, so a scheduler or pipeline can raise an alert on the exit code.

    .LINK
        Get-JIMServiceHealth
        Get-JIMCertificate
    #>
    [CmdletBinding()]
    [OutputType('JIM.CertificateExpiry')]
    param()

    process {
        if (-not $script:JIMConnection) {
            Write-Error "You are not connected to JIM. Run Connect-JIM -Url <your JIM URL> to authenticate, then try again."
            return
        }

        Write-Verbose "Getting when JIM's certificates expire"
        $response = Invoke-JIMApi -Endpoint '/api/v1/system/health'
        if ($null -eq $response) {
            return
        }

        foreach ($certificate in @($response.Certificates)) {
            $certificate.PSObject.TypeNames.Insert(0, 'JIM.CertificateExpiry')
            $certificate
        }
    }
}
