# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function Test-JIMSsoConfiguration {
    <#
    .SYNOPSIS
        Tests sign-in settings against the identity provider and the Metaverse before you apply them.

    .DESCRIPTION
        Checks sign-in settings and changes nothing. Run it before you change JIM's JIM_SSO_* environment variables,
        so a mistake shows here rather than as a JIM that will not start or a sign-in that fails. A setting you leave
        out is tested as JIM is running with it.

        The checks, in order: every required setting has a value; the identity provider publishes its OpenID Connect
        configuration at the authority, over a TLS certificate JIM trusts for sign-in; it publishes keys to sign tokens
        with; it accepts the client ID and secret; the API scope gives an audience access tokens can carry; it lists the
        identity claim among those it issues; and the Metaverse Attribute exists and can hold the claim's values. A
        check whose input is missing, or that needs an earlier one that failed, reports NotChecked.

        The secret is tested by asking the identity provider for a token with the client credentials grant. Where it
        does not allow that grant, JIM redeems a made-up authorisation code instead, which an identity provider rejects
        as a bad code only once it has accepted the client and its secret. Any token issued is discarded. JIM sends its
        running secret only to the identity provider it is running with, so to test a different authority, give its
        secret with -ClientSecret. Nothing returned holds a secret or a token.

        Requires the Administrator role. Before anyone can sign in, connect with the infrastructure API key.

    .PARAMETER Authority
        The identity provider's address to test, as for JIM_SSO_AUTHORITY.

    .PARAMETER ClientId
        The portal's client ID to test, as for JIM_SSO_CLIENT_ID.

    .PARAMETER ClientSecret
        The portal's client secret to test, as for JIM_SSO_SECRET, as a SecureString. Leave it out to test the secret
        JIM is running with, which JIM sends only to the identity provider it is running with.

    .PARAMETER ApiScope
        The scope access tokens for the REST API are granted under, as for JIM_SSO_API_SCOPE. An empty value tests
        the setting left empty.

    .PARAMETER ClaimType
        The claim that identifies a person, as for JIM_SSO_CLAIM_TYPE.

    .PARAMETER MetaverseAttribute
        The name of the Metaverse Attribute that holds the claim's value, as for JIM_SSO_MV_ATTRIBUTE.

    .PARAMETER InitialAdmin
        The initial administrator's claim value, as for JIM_SSO_INITIAL_ADMIN.

    .OUTPUTS
        What each check found. Passed is true when no check failed; a warning does not stop it.

    .EXAMPLE
        Test-JIMSsoConfiguration

        Tests the sign-in settings JIM is running with.

    .EXAMPLE
        $secret = Read-Host -AsSecureString "Client secret"
        $result = Test-JIMSsoConfiguration -Authority "https://login.example.com/realms/jim" -ClientSecret $secret
        $result.Checks | Format-Table Check, Outcome, Summary -Wrap

        Tests a new authority and its secret, keeping JIM's other running settings, and lists what each check found.

    .EXAMPLE
        (Test-JIMSsoConfiguration -MetaverseAttribute "Object GUID").Checks |
            Where-Object Outcome -eq 'Failed' |
            Format-List Check, Settings, Summary, Expected, Received, Fix

        Shows each failed check in full, with the settings to change and how to fix them.

    .LINK
        Get-JIMSignInDiagnostic
        Register-JIMIdentityProvider
    #>
    [CmdletBinding()]
    [OutputType('JIM.SsoConfigurationTestDto')]
    param(
        [Parameter()]
        [string]$Authority,

        [Parameter()]
        [string]$ClientId,

        [Parameter()]
        [securestring]$ClientSecret,

        [Parameter()]
        [string]$ApiScope,

        [Parameter()]
        [string]$ClaimType,

        [Parameter()]
        [string]$MetaverseAttribute,

        [Parameter()]
        [string]$InitialAdmin
    )

    process {
        # Check connection first
        if (-not $script:JIMConnection) {
            Write-Error "You are not connected to JIM. Run Connect-JIM -Url <your JIM URL> to authenticate, then try again."
            return
        }

        # Only the settings given are sent: one left out is tested as JIM is running with it, while one given empty is
        # tested as empty.
        $body = @{}
        $names = @{
            Authority          = 'authority'
            ClientId           = 'clientId'
            ApiScope           = 'apiScope'
            ClaimType          = 'claimType'
            MetaverseAttribute = 'metaverseAttribute'
            InitialAdmin       = 'initialAdmin'
        }
        foreach ($parameter in $names.Keys | Where-Object { $PSBoundParameters.ContainsKey($_) }) {
            $body[$names[$parameter]] = $PSBoundParameters[$parameter]
        }

        if ($PSBoundParameters.ContainsKey('ClientSecret')) {
            # A SecureString on the parameter so the secret never sits in the session's command history in clear text.
            # It has to be unwrapped to be sent, since the wire format is JSON over TLS; the debug stream redacts it.
            $body.secret = ConvertFrom-SecureString -SecureString $ClientSecret -AsPlainText
        }

        try {
            Invoke-JIMApi -Endpoint '/api/v1/auth/sso-configuration-test' -Method 'POST' -Body $body
        }
        catch {
            Write-Error "Failed to test the sign-in settings: $_"
        }
    }
}
