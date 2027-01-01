---
title: Identity Providers
description: "The cmdlets that register JIM with its identity provider, repair the registration, test sign-in settings, and show which setting stopped a sign-in."
type: reference
audience: automation-author
---

# Identity Providers

Registering JIM with an identity provider by hand means following a guide click by click, and a missed step shows up only when nobody can sign in. `Register-JIMIdentityProvider` creates the registration the [SSO setup guide](../administration/sso-setup.md) describes, and returns the `JIM_SSO_*` values JIM needs. Run it again whenever you like: it changes nothing if the registration is right, corrects what has drifted, and with `-WhatIf` lists what it would change.

```jim-diagram
archetype: anatomy
title: What Register-JIMIdentityProvider hands back, value by value
desc: "Register-JIMIdentityProvider returns the values JIM's single sign-on needs, each named for its environment variable: Authority for JIM_SSO_AUTHORITY, ClientId for JIM_SSO_CLIENT_ID, ClientSecret for JIM_SSO_SECRET, PublicClientId for JIM_SSO_PUBLIC_CLIENT_ID, ApiScope for JIM_SSO_API_SCOPE, ClaimType for JIM_SSO_CLAIM_TYPE and MvAttribute for JIM_SSO_MV_ATTRIBUTE; for Entra ID, InitialAdmin for JIM_SSO_INITIAL_ADMIN. ClientSecret is a secure string, and is empty unless the run created or replaced the secret. Changes lists what the run changed, and is empty when the registration was already right; with -WhatIf nothing is returned."
subject:
  kind: object
  label: "What `Register-JIMIdentityProvider` returns"
  parts:
    - { label: "`Authority`", detail: "`JIM_SSO_AUTHORITY`" }
    - { label: "`ClientId`", detail: "`JIM_SSO_CLIENT_ID`" }
    - { label: "`ClientSecret`", detail: "`JIM_SSO_SECRET`, only if created or replaced" }
    - { label: "`PublicClientId`", detail: "`JIM_SSO_PUBLIC_CLIENT_ID`" }
    - { label: "`ApiScope`", detail: "`JIM_SSO_API_SCOPE`" }
    - { label: "`ClaimType`", detail: "`JIM_SSO_CLAIM_TYPE`" }
    - { label: "`MvAttribute`", detail: "`JIM_SSO_MV_ATTRIBUTE`" }
properties:
  - { name: Each value, value: "for the variable beside it" }
  - { name: Changes, value: "empty when already right" }
  - { name: "`InitialAdmin`", value: "Entra ID: `JIM_SSO_INITIAL_ADMIN`" }
```

It configures the identity provider, not JIM, so it does not need `Connect-JIM`. AD FS, Keycloak and Microsoft Entra ID are supported. Before you change JIM's `JIM_SSO_*` settings, `Test-JIMSsoConfiguration` checks the new values against the identity provider and the Metaverse. When sign-in fails because a value does not match, `Get-JIMSignInDiagnostic` names the setting involved.

---

## :material-shield-key-outline: Register-JIMIdentityProvider

Registers JIM with its identity provider, or repairs the registration.

For AD FS, it creates an Application Group with three applications:

| Application | AD FS type | What it is for |
|-------------|------------|----------------|
| *Name* - Portal | Server application | The portal signs people in with it, using a client secret. Its redirect URIs are JIM's `/signin-oidc` and `/signout-callback-oidc`. |
| *Name* - PowerShell | Native application | The PowerShell module signs people in with it, using PKCE and loopback redirect URIs for ports 8400 to 8409. The API reference's **Try It** signs in with it too, redirected to JIM's `/api/reference/`; that also needs CORS on for JIM's address, which is farm-wide, so the command leaves it to you ([AD FS guide](../administration/sso-setup/ad-fs.md#let-the-api-reference-sign-in-optional)). |
| *Name* - API | Web API | JIM's API. Open to everyone, because what someone may do is decided by their roles in JIM. Its one claim rule issues the person's `objectGUID` as `oid`, with their name and email. Only the portal and the PowerShell module may ask for it. |

It uses the ADFS PowerShell module, which only an AD FS server has. Run it on the federation server, or from another Windows computer with `-Session` and a PowerShell session to the server.

For Keycloak, it creates two clients and a client scope in the realm `-Authority` names:

| What | Keycloak type | What it is for |
|------|---------------|----------------|
| `jim` (`-ClientId`) | Confidential client | The portal signs people in with it, using a client secret and PKCE. Its redirect URI is JIM's `/signin-oidc`, and its post-logout redirect URI is `/signout-callback-oidc`. Only the standard flow is on. |
| `jim-powershell` (`-PublicClientId`) | Public client | The PowerShell module signs people in with it, using PKCE and loopback redirect URIs for ports 8400 to 8409. It may also ask for `offline_access`, for a refresh token. The API reference's **Try It** signs in with it too, redirected to JIM's `/api/reference/`, and JIM's address is its web origin, so Keycloak answers the browser's token request. |
| `jim-api` | Client scope | Puts the portal's client ID in an access token's audience, which JIM requires. It is an optional scope of JIM's two clients and of no other client, and never a realm default, so no other client can get a token JIM accepts. |

Both clients also get Keycloak's `basic`, `profile` and `email` scopes as default scopes, so tokens carry `sub`, the person's name and email. It uses Keycloak's admin REST API, so it runs from any computer that can reach Keycloak. Sign in with `-Credential` as a Keycloak administrator, or with `-ClientCredential` as a client's service account, for running it unattended. The account needs the `realm-admin` role in JIM's realm, or the master realm's `admin` role.

For Microsoft Entra ID, it creates one application in the tenant `-TenantId` names, which Entra ID lets serve every client type at once, so a person has one object ID whichever way they sign in:

| Platform or setting | What it is for |
|---------------------|----------------|
| Web | The portal signs people in with it, using a client secret. Its redirect URIs are JIM's `/signin-oidc` and `/signout-callback-oidc`. |
| Mobile and desktop | The PowerShell module signs people in with it, using PKCE and loopback redirect URIs for ports 8400 to 8409. |
| Single-page application | The API reference's **Try It** signs in with it, redirected to JIM's `/api/reference/`; Entra ID lets a browser redeem its code only on this platform. |
| Expose an API | JIM's API: `api://{client ID}`, offering the `access_as_user` scope, issuing version 2 access tokens, whose audience is the client ID. |
| API permissions | `openid`, `profile`, `email` and `offline_access` from Microsoft Graph, with each person's email address in their tokens. |

When you may, it also consents to those permissions for everyone, so nobody signing in is asked. It uses Microsoft Graph, so it runs from any computer that can reach it. Sign in through the browser it opens, as a person who administers the tenant's applications, and it returns your object ID as `InitialAdmin`, ready to make you JIM's first administrator. The sign-in is an ordinary one, so your tenant's Conditional Access, multifactor authentication and device compliance policies apply as usual. On a computer with no browser, add `-UseDeviceCode` to sign in with a code on another device instead, where your tenant allows it; Microsoft recommends blocking device code sign-in, and many tenants do. For running it unattended, pass `-AccessToken` with a Graph token; one holding only `Application.ReadWrite.OwnedBy` keeps a registration its application owns right, but cannot give consent, and the command warns that an administrator must.

When people reach JIM at more than one address, give each to `-Url`, and the portal gets redirect URIs for each.

The client secret is returned only when the run created, replaced or set it, as a secure string, so it never appears on screen. AD FS shows a secret once: keep it then, or run again with `-ResetClientSecret` for a new one. For a Keycloak test or development realm whose secret is known in advance, `-ClientSecret` gives the portal that secret instead of one Keycloak makes, and sets it again if it changes.

<!-- BEGIN GENERATED: Register-JIMIdentityProvider -->
### Syntax

```powershell
# ADFS (default)
Register-JIMIdentityProvider -Provider <string> -Url <string[]> [-Name <string>] [-Session <PSSession>] [-ResetClientSecret] [-WhatIf] [-Confirm]

# EntraIdToken
Register-JIMIdentityProvider -Provider <string> -Url <string[]> -TenantId <string> -AccessToken <SecureString> [-Name <string>] [-ResetClientSecret] [-WhatIf] [-Confirm]

# EntraId
Register-JIMIdentityProvider -Provider <string> -Url <string[]> -TenantId <string> [-Name <string>] [-UseDeviceCode] [-ResetClientSecret] [-WhatIf] [-Confirm]

# KeycloakServiceAccount
Register-JIMIdentityProvider -Provider <string> -Url <string[]> -Authority <string> -ClientCredential <PSCredential> [-AdminRealm <string>] [-ClientId <string>] [-PublicClientId <string>] [-ResetClientSecret] [-ClientSecret <SecureString>] [-WhatIf] [-Confirm]

# Keycloak
Register-JIMIdentityProvider -Provider <string> -Url <string[]> -Authority <string> -Credential <PSCredential> [-AdminRealm <string>] [-ClientId <string>] [-PublicClientId <string>] [-ResetClientSecret] [-ClientSecret <SecureString>] [-WhatIf] [-Confirm]
```

### Parameters

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `Provider` | `string` | Yes |  | The identity provider to register JIM with. One of `ADFS`, `Keycloak` or `EntraId`. |
| `Url` | `string[]` | Yes |  | JIM's address as people reach it, such as https://jim.example.com, with the port if it is not 443. The portal's sign-in and sign-out redirect URIs are made from it. Give more than one when people reach JIM at more than one address. For Keycloak, an http address is accepted for JIM on this computer only, such as http://localhost:5200. |
| `Name` | `string` | No (ADFS, EntraIdToken, EntraId) | `'JIM Identity Management'` | For AD FS, the name of the Application Group, which is also its identifier; the applications in it are named after it, with " - Portal", " - PowerShell" and " - API". For Entra ID, the application's display name, by which it is found. |
| `Session` | `PSSession` | No (ADFS) |  | A PowerShell session to the AD FS server, from New-PSSession. When omitted, the command runs on this computer, which must be an AD FS server. The session is left open. |
| `Authority` | `string` | Yes (KeycloakServiceAccount, Keycloak) |  | The Keycloak realm JIM signs people in from, such as https://sso.example.com/realms/jim. It is also the value for JIM_SSO_AUTHORITY. The realm must exist. |
| `Credential` | `PSCredential` | Yes (Keycloak) |  | The username and password of a Keycloak administrator, who signs in through Keycloak's admin-cli client in the realm `-AdminRealm` names. The account needs the realm-admin role in JIM's realm, or the master realm's admin role. |
| `ClientCredential` | `PSCredential` | Yes (KeycloakServiceAccount) |  | The client ID and secret of a Keycloak client whose service account administers JIM's realm, for running this unattended. The client is in the realm `-AdminRealm` names. On Keycloak 26.8.2 or later, the client also needs the kc-admin-api client scope as a default scope. |
| `AdminRealm` | `string` | No (KeycloakServiceAccount, Keycloak) | `'master'` | The Keycloak realm `-Credential` or `-ClientCredential` signs in to. |
| `ClientId` | `string` | No (KeycloakServiceAccount, Keycloak) | `'jim'` | The client ID of the portal's Keycloak client, the value for JIM_SSO_CLIENT_ID. |
| `PublicClientId` | `string` | No (KeycloakServiceAccount, Keycloak) | `'jim-powershell'` | The client ID of the PowerShell module's Keycloak client, the value for JIM_SSO_PUBLIC_CLIENT_ID. |
| `TenantId` | `string` | Yes (EntraIdToken, EntraId) |  | The Entra ID tenant to register JIM in, by its ID or a domain name, such as contoso.onmicrosoft.com. |
| `AccessToken` | `SecureString` | Yes (EntraIdToken) |  | A Microsoft Graph access token for the tenant, for running this unattended, such as from a workload identity. It needs Application.ReadWrite.All, or Application.ReadWrite.OwnedBy once its application owns JIM's; giving consent also needs DelegatedPermissionGrant.ReadWrite.All. Without it, you sign in through a browser. |
| `UseDeviceCode` | `switch` | No (EntraId) |  | Signs in with a device code instead of a browser, for a console with no browser. Microsoft recommends that Conditional Access blocks device code sign-in, so many tenants refuse it; pass `-AccessToken` there instead. |
| `ResetClientSecret` | `switch` | No |  | Replaces the portal's client secret, and returns the new one. JIM cannot sign anyone in until JIM_SSO_SECRET is given the new secret. |
| `ClientSecret` | `SecureString` | No (KeycloakServiceAccount, Keycloak) |  | For Keycloak, the portal's client secret, in place of one Keycloak makes: the client is created with it, or given it if its secret differs. Meant for test and development realms, whose secret is known in advance; elsewhere, let Keycloak make one. |

### Output

With `-WhatIf`, nothing is returned when there is something to change; when everything is already right, the result comes back with no Changes.

| Property | Type | Description |
|----------|------|-------------|
| `Provider` | `string` | The identity provider, ADFS, Keycloak or EntraId. |
| `Authority` | `string` | The value for JIM_SSO_AUTHORITY. |
| `ClientId` | `string` | The portal's client identifier, the value for JIM_SSO_CLIENT_ID. |
| `ClientSecret` | `securestring` | The portal's client secret, the value for JIM_SSO_SECRET. Empty unless this run created, replaced or set it. |
| `PublicClientId` | `string` | The PowerShell module's client identifier, the value for JIM_SSO_PUBLIC_CLIENT_ID. |
| `ApiScope` | `string` | The API's identifier, the value for JIM_SSO_API_SCOPE. |
| `ClaimType` | `string` | The claim JIM identifies people by, the value for JIM_SSO_CLAIM_TYPE. |
| `MvAttribute` | `string` | The Metaverse attribute that claim is matched with, the value for JIM_SSO_MV_ATTRIBUTE. |
| `InitialAdmin` | `string` | For Entra ID, the object ID of the person who ran this, the value for JIM_SSO_INITIAL_ADMIN when they are to be JIM's first administrator. Empty for the other providers, and when run with a token that is not a person's. |
| `Changes` | `string[]` | The changes this run made. Empty when the registration was already right. |
<!-- END GENERATED: Register-JIMIdentityProvider -->

### Examples

```powershell title="Register JIM, on the AD FS server"
$registration = Register-JIMIdentityProvider -Provider ADFS -Url 'https://jim.example.com'
$registration | Select-Object Authority, ClientId, PublicClientId, ApiScope
```

```powershell title="Check a remote AD FS server for drift, changing nothing"
$session = New-PSSession -ComputerName 'adfs1.example.com'
Register-JIMIdentityProvider -Provider ADFS -Url 'https://jim.example.com' -Session $session -WhatIf
Remove-PSSession -Session $session
```

```powershell title="Register JIM in a Keycloak realm"
$registration = Register-JIMIdentityProvider -Provider Keycloak -Url 'https://jim.example.com' -Authority 'https://sso.example.com/realms/jim' -Credential (Get-Credential)
$registration | Select-Object Authority, ClientId, PublicClientId, ApiScope
```

```powershell title="Register JIM at two addresses in a Keycloak test realm, with a known secret"
$secret = Read-Host -AsSecureString 'Client secret'
Register-JIMIdentityProvider -Provider Keycloak -Url 'http://localhost:5200', 'https://localhost:7000' -Authority 'http://localhost:8181/realms/jim' -Credential (Get-Credential) -ClientId 'jim-web' -ClientSecret $secret
```

```powershell title="Register JIM in an Entra ID tenant"
$registration = Register-JIMIdentityProvider -Provider EntraId -Url 'https://jim.example.com' -TenantId 'contoso.onmicrosoft.com'
$registration.InitialAdmin   # your object ID, for JIM_SSO_INITIAL_ADMIN
```

```powershell title="Check a Keycloak realm for drift, as a service account"
$serviceAccount = [pscredential]::new('jim-registrar', (Read-Host -AsSecureString 'Client secret'))
Register-JIMIdentityProvider -Provider Keycloak -Url 'https://jim.example.com' -Authority 'https://sso.example.com/realms/jim' -ClientCredential $serviceAccount -AdminRealm 'jim' -WhatIf
```

```powershell title="Replace the portal's client secret"
$registration = Register-JIMIdentityProvider -Provider ADFS -Url 'https://jim.example.com' -ResetClientSecret
[System.Net.NetworkCredential]::new('', $registration.ClientSecret).Password | Set-Clipboard
```

JIM cannot sign anyone in after the secret is replaced until `JIM_SSO_SECRET` holds the new one.

---

## :material-stethoscope: Get-JIMSignInDiagnostic

Shows the sign-in problems JIM has met, and the redirect URIs it sends the identity provider.

When a value JIM is configured with does not match what the identity provider sends, such as an access token's audience or a client secret, JIM records the setting involved, the value it expected and the value it received. `Get-JIMSignInDiagnostic` lists each problem met since JIM started, the one seen most recently first, with where to fix it. None holds a token, a secret or a claim's value, and an access token is listed only when the identity provider signed it. [Troubleshooting Sign-in](../administration/troubleshooting-sign-in.md#a-setting-stopped-sign-in) explains each setting.

It also shows the redirect URIs JIM sends the identity provider when reached at the address you connected to, to compare with those registered for the portal's client. A redirect URI the identity provider does not have stops sign-in on its own error page, which JIM never sees.

It needs the Administrator role. Before anyone can sign in, connect with the infrastructure API key.

<!-- BEGIN GENERATED: Get-JIMSignInDiagnostic -->
### Syntax

```powershell
Get-JIMSignInDiagnostic
```

### Parameters

None.

### Output

The sign-in problems, and the redirect URIs.

| Property | Type | Description |
|----------|------|-------------|
| `RedirectUri` | `string` | The redirect URI JIM sends the identity provider when reached at the address of this request. The identity provider must have it registered for the portal's client, or it shows its own error page and never returns to JIM. |
| `PostLogoutRedirectUri` | `string` | The post-logout redirect URI JIM sends the identity provider when reached at the address of this request. |
| `Problems` | `object[]` | The sign-in problems JIM has met since it started, the one seen most recently first. Empty when there are none. Each has `Source`, `Setting`, `Description`, `Expected`, `Received`, `Fix`, `FirstSeenUtc`, `LastSeenUtc` and `Count`. |
<!-- END GENERATED: Get-JIMSignInDiagnostic -->

### Examples

```powershell title="List the sign-in problems JIM has met"
(Get-JIMSignInDiagnostic).Problems | Format-Table Source, Setting, Expected, Received, Count
```

```powershell title="Show the redirect URIs to register for the portal"
Get-JIMSignInDiagnostic | Select-Object RedirectUri, PostLogoutRedirectUri
```

---

## :material-clipboard-check-outline: Test-JIMSsoConfiguration

Tests sign-in settings against the identity provider and the Metaverse before you apply them.

JIM's sign-in settings are environment variables, so a mistake in one shows only after JIM restarts: as a JIM that will not start, or as a sign-in that fails for everyone. `Test-JIMSsoConfiguration` checks the values you plan to set while JIM keeps running on the ones it has, and changes nothing. A setting you leave out is tested as JIM is running with it, so give only the ones you are changing.

It runs these checks in order, and reports for each whether it passed, failed or gave a warning, or why it was not checked:

1. Every required setting has a value.
2. The identity provider publishes its OpenID Connect configuration at the authority, over an HTTPS certificate JIM trusts for sign-in.
3. It publishes keys to sign tokens with.
4. It accepts the client ID and secret. JIM asks for a token with the client credentials grant, and where the identity provider does not allow that grant, redeems a made-up authorisation code, which an identity provider rejects as a bad code only once it has accepted the client and its secret. Any token issued is discarded.
5. The API scope gives an audience that access tokens can carry.
6. The identity provider lists the identity claim among the claims it issues.
7. The Metaverse Attribute exists and can hold the claim's values.

A check whose input is missing, or that needs an earlier one that failed, is not checked. Two things need a person to sign in, so no test can reach them: the issuer of a real token, and the redirect URIs. After you restart JIM, sign in once, and if it fails, run `Get-JIMSignInDiagnostic`.

JIM sends the secret it is running with only to the identity provider it is running with. To test another authority, give that identity provider's secret with `-ClientSecret`. Nothing returned holds a secret or a token.

It needs the Administrator role. Before anyone can sign in, connect with the infrastructure API key. The portal offers the same test from **Test sign-in settings** on **Admin > Service Settings**.

<!-- BEGIN GENERATED: Test-JIMSsoConfiguration -->
### Syntax

```powershell
Test-JIMSsoConfiguration [-Authority <string>] [-ClientId <string>] [-ClientSecret <SecureString>] [-ApiScope <string>] [-ClaimType <string>] [-MetaverseAttribute <string>] [-InitialAdmin <string>]
```

### Parameters

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `Authority` | `string` | No |  | The identity provider's address to test, as for JIM_SSO_AUTHORITY. |
| `ClientId` | `string` | No |  | The portal's client ID to test, as for JIM_SSO_CLIENT_ID. |
| `ClientSecret` | `SecureString` | No |  | The portal's client secret to test, as for JIM_SSO_SECRET, as a SecureString. Leave it out to test the secret JIM is running with, which JIM sends only to the identity provider it is running with. |
| `ApiScope` | `string` | No |  | The scope access tokens for the REST API are granted under, as for JIM_SSO_API_SCOPE. An empty value tests the setting left empty. |
| `ClaimType` | `string` | No |  | The claim that identifies a person, as for JIM_SSO_CLAIM_TYPE. |
| `MetaverseAttribute` | `string` | No |  | The name of the Metaverse Attribute that holds the claim's value, as for JIM_SSO_MV_ATTRIBUTE. |
| `InitialAdmin` | `string` | No |  | The initial administrator's claim value, as for JIM_SSO_INITIAL_ADMIN. |

### Output

What each check found. Passed is true when no check failed; a warning does not stop it.

| Property | Type | Description |
|----------|------|-------------|
| `Passed` | `bool` | Whether no check failed. A warning does not stop sign-in settings passing. |
| `FailedCount` | `int` | How many checks failed. |
| `WarningCount` | `int` | How many checks passed with a warning. |
| `Checks` | `object[]` | Every check, in the order they run. Each has `Check`, `Outcome`, `Settings`, `Summary`, `Expected`, `Received` and `Fix`. |
<!-- END GENERATED: Test-JIMSsoConfiguration -->

### Examples

```powershell title="Test the sign-in settings JIM is running with"
Test-JIMSsoConfiguration
```

```powershell title="Test a new authority and its secret, and list what each check found"
$secret = Read-Host -AsSecureString "Client secret"
$result = Test-JIMSsoConfiguration -Authority "https://login.example.com/realms/jim" -ClientSecret $secret
$result.Checks | Format-Table Check, Outcome, Summary -Wrap
```

```powershell title="Show each failed check in full"
(Test-JIMSsoConfiguration -MetaverseAttribute "Object GUID").Checks |
    Where-Object Outcome -eq 'Failed' |
    Format-List Check, Settings, Summary, Expected, Received, Fix
```
