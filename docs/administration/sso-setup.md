---
title: Single Sign-On Setup
description: What JIM needs from an OIDC identity provider for sign-in, how its two clients work, and how to test and secure the result.
type: concept
audience: implementer
---

# Single Sign-On Setup

JIM requires an OIDC-compliant identity provider for authentication. This page is the high-level guide to configuring Single Sign-On (SSO): what JIM needs from your identity provider, how the client model works, and how to test and troubleshoot the result. The provider-specific, step-by-step setup lives on its own page per provider (see [Choose your identity provider](#choose-your-identity-provider) below).

```jim-diagram
archetype: flow
title: How a person signs in to the JIM portal
desc: "A person opens JIM in a browser, and JIM sends them to the identity provider, where they sign in. The identity provider returns them to JIM with an authorisation code, which JIM's backend exchanges at the identity provider's token endpoint, sending the confidential client's secret; the browser never sees the secret. JIM then reads one claim from the token, JIM_SSO_CLAIM_TYPE (usually sub), and finds the User whose Metaverse Attribute JIM_SSO_MV_ATTRIBUTE holds the same value. The person is signed in as that Metaverse Object."
in: { label: Browser opens JIM }
steps:
  - { id: idp, label: Identity provider, sub: the person signs in }
  - { id: token, label: Token endpoint, sub: "code and client secret", note: from JIM's backend only }
  - { id: match, label: Match the claim, sub: "usually `sub`", note: to a Metaverse Attribute }
out: { label: Signed in, note: as a Metaverse Object }
```

!!! info "Before you begin"
    Ensure you have:

    - JIM deployed and accessible (see [Deployment Guide](deployment.md))
    - Administrative access to your identity provider
    - JIM's address: `https://` and the name users type, such as `https://jim.example.com`. If JIM serves HTTPS on a port other than the standard 443, the address carries it too (`https://jim.example.com:8443`), and so must every redirect URI you register, or sign-in fails with a redirect URI mismatch. The provider guides call this address `your-jim-url`.

    JIM serves both the web interface and API from a single application. The API is available at `/api/` on the same host.

## :material-shield-key-outline: Choose your identity provider

JIM works with any OIDC-compliant identity provider. Pick the guide that matches yours for exact, click-by-click setup instructions:

<div class="grid cards" markdown>

-   :material-microsoft:{ .lg .middle } **[Microsoft Entra ID](sso-setup/microsoft-entra-id.md)**

    ---

    App registration, client secret, exposed API scope, and PowerShell public-client platform, all on a single registration.

-   :material-microsoft-windows:{ .lg .middle } **[AD FS](sso-setup/ad-fs.md)**

    ---

    One PowerShell command registers JIM's Application Group, and JIM identifies people by their Active Directory `objectGUID`.

-   :material-account-key-outline:{ .lg .middle } **[Keycloak](sso-setup/keycloak.md)**

    ---

    Realm, confidential web client, API client scope, and a separate public client for the PowerShell module.

</div>

Using a different provider? The concepts on this page (a [confidential client](#confidential-vs-public-clients) for the web application, an optional [public client](#confidential-vs-public-clients) for interactive tooling, an API scope for token validation, and the `JIM_SSO_*` environment variables) apply to any OIDC provider. Follow the closest guide above as a template and substitute your provider's terminology.

Whichever provider you use, JIM is configured through a small set of `JIM_SSO_*` environment variables; the per-provider guides show the exact values to set. For the full list and defaults, see the [Configuration Reference](configuration.md).

### How JIM recognises people

JIM matches each person who signs in to a Metaverse Object: it reads one claim from their token (`JIM_SSO_CLAIM_TYPE`, usually `sub`) and finds the User whose Metaverse Attribute `JIM_SSO_MV_ATTRIBUTE` holds the same value. That attribute can hold text, such as `Subject Identifier`, or a GUID, such as `Object GUID`. Matching on `Object GUID` signs people in as the objects synchronisation from Active Directory created; see [Matching on a GUID](configuration.md#matching-on-a-guid).

Each sign-in also keeps the person's profile in step with their token: **Display Name**, **First Name**, **Last Name**, **User Principal Name** and **Email** come from the `name`, `given_name`, `family_name`, `preferred_username` and `email` claims. JIM fills any of these the person has no value for, and refreshes a value it took from a sign-in claim when the claim changes, so a rename in the identity provider reaches JIM at the next sign-in, and reaches the person's accounts in Connected Systems at the next synchronisation of any of them (see [When a change to an export rule takes effect](../configuration/deprovisioning.md#when-a-change-to-an-export-rule-takes-effect)). A value a Synchronisation Rule supplies is synchronisation's and is never changed by a sign-in, and a claim the token stops carrying leaves its value in place. Each change is recorded in the person's change history, made by JIM; the Inspect view shows which claim each value came from (see [Where a value comes from](../configuration/metaverse-objects.md#where-a-value-comes-from)).

---

## :material-lock-open-outline: Confidential vs Public Clients

JIM uses two kinds of OAuth 2.0 clients, and depending on your identity provider they may be the same registration or two separate ones. Understanding which is which makes the per-provider steps easier to follow.

| Client | Used by | Authentication | Configured via |
|--------|---------|----------------|----------------|
| **Confidential** | The JIM portal | A stored client secret sent directly from the backend to the IdP's token endpoint. Never exposed to the browser. | `JIM_SSO_CLIENT_ID` and `JIM_SSO_SECRET` |
| **Public** | Interactive clients that run on the user's machine (PowerShell module, future CLI tools) | PKCE with a loopback redirect URI (`http://localhost:8400/callback/`). No secret; the IdP relies on PKCE to bind the authorisation response to the original client. | `JIM_SSO_PUBLIC_CLIENT_ID` (falls back to `JIM_SSO_CLIENT_ID` when unset) |

**When are these the same registration?**

- **Microsoft Entra ID**: One application has both a Web platform (for the confidential flow) and a Mobile and desktop platform (for the public flow), which is how `Register-JIMIdentityProvider` registers JIM. Leave `JIM_SSO_PUBLIC_CLIENT_ID` unset; the PowerShell module uses the same client ID as the portal, so a person has one object ID whichever way they sign in.

**When must they be different?**

- **AD FS**: A Server application (confidential) and a Native application (public) are distinct applications with their own Client Identifiers, even inside a single Application Group. `Register-JIMIdentityProvider` creates both, and returns the Native application's identifier for `JIM_SSO_PUBLIC_CLIENT_ID`.
- **Keycloak**: A single Keycloak client cannot be both confidential and public. `Register-JIMIdentityProvider` creates two, `jim` and `jim-powershell`, and returns the public one for `JIM_SSO_PUBLIC_CLIENT_ID`.
- **Any IdP where your security policy forbids adding loopback redirects to a confidential client**: create a dedicated public client and point `JIM_SSO_PUBLIC_CLIENT_ID` at it.

**What does JIM do with these values?**

The JIM server exposes `/api/v1/auth/config`, an unauthenticated discovery endpoint that interactive clients call to learn how to authenticate. It returns:

- `authority`: the OIDC authority URL (`JIM_SSO_PUBLIC_AUTHORITY` if set, else `JIM_SSO_AUTHORITY`)
- `clientId`: the client ID for public/PKCE flows (`JIM_SSO_PUBLIC_CLIENT_ID` if set, else `JIM_SSO_CLIENT_ID`)
- `scopes`: the OAuth scopes to request: `openid`, `profile`, `offline_access`, and (when set) `JIM_SSO_API_SCOPE`

Backend token validation (the JWT bearer middleware that protects `/api/**` endpoints) always uses `JIM_SSO_AUTHORITY` for issuer and JWKS, regardless of which client the token was issued to. The audience (`aud`) it requires comes from `JIM_SSO_API_SCOPE`:

| `JIM_SSO_API_SCOPE` | Audience JIM requires | Scope the token must also grant |
|---|---|---|
| Microsoft Entra ID (`JIM_SSO_AUTHORITY` on `login.microsoftonline.com`), `api://{id}/access_as_user` | `JIM_SSO_CLIENT_ID`, as Entra ID's version 2 access tokens carry it | The permission, `access_as_user`, in the token's `scp` claim |
| Any other `api://` followed by an identifier and a permission, such as `api://{id}/access_as_user` | The value without the permission: `api://{id}` | None |
| A bare `api://{id}`, such as AD FS's identifier | The value as it stands | None |
| Anything else, such as Keycloak's `jim-api` | `JIM_SSO_CLIENT_ID` | The value, in the token's `scope` or `scp` claim |
| Unset | `JIM_SSO_CLIENT_ID` | One JIM cannot know, so JIM accepts no token |

When the audience is `JIM_SSO_CLIENT_ID`, the portal's ID token carries it too, so the audience alone cannot tell an access token from an ID token. JIM therefore also requires the access token to grant the API scope, which an ID token never does, and with no API scope set it accepts no token at all. API keys are unaffected.

As long as the public and confidential clients belong to the same realm or tenant and both request the same API scope, tokens from either are valid. JIM does not check which client a token was issued to, so give the audience only to the clients meant to call JIM's API. For AD FS and Keycloak, `Register-JIMIdentityProvider` gives it only to JIM's two clients, and takes it from any other; with Entra ID, review which applications your identity provider permits to request JIM's API scope.

!!! info "Why `offline_access`?"
    JIM requests the `offline_access` scope so the identity provider issues a **refresh token**. The PowerShell module uses this for two things: silent in-session token renewal (so long-running sessions don't expire mid-task), and optional cross-session token persistence (so opening a new terminal doesn't require re-authenticating in the browser). The refresh token is the only credential persisted, and it is stored in the operating system's credential store (Credential Manager on Windows, login Keychain on macOS, libsecret on Linux); never in plain text. Your public client must be permitted to receive `offline_access`. Most identity providers grant it to public clients by default; the per-provider guides note where it must be enabled explicitly.

---

## :material-test-tube: Testing Your Configuration

Once you have completed the setup for your provider, use these steps to verify sign-in, claims, sign-out, and API access.

To change the sign-in settings of a JIM that is already running, test the new values before you restart it. **Test sign-in settings** on **Admin > Service Settings**, or [`Test-JIMSsoConfiguration`](../powershell/identity-providers.md#test-jimssoconfiguration), checks them against your identity provider and the Metaverse and changes nothing: that the identity provider is reachable and publishes its configuration and signing keys, that it accepts the client ID and secret, that the API scope gives an audience, that it issues the identity claim, and that the Metaverse Attribute exists and can hold the claim's values. A mistake then shows there, rather than as a JIM nobody can sign in to.

### 1. Verify OIDC Discovery

Test that JIM can reach your identity provider's discovery document:

```bash
curl https://{your-authority}/.well-known/openid-configuration
```

You should see a JSON response with endpoints for `authorization_endpoint`, `token_endpoint`, etc. If your identity provider's certificate comes from your organisation's own certificate authority, JIM has to trust it before anyone can sign in; see [Trust Your Identity Provider's Certificate](sso-setup/trusting-your-identity-provider.md).

### 2. Start JIM and Test Login

1. Start JIM with your configuration
2. Open the JIM web interface. JIM sends you straight to your identity provider to sign in
3. After authentication, your identity provider returns you to JIM, signed in

### 3. Verify Claims

1. After logging in, navigate to `/claims`
2. Verify you see the expected claims:
    - `sub`: your unique identifier
    - `name`: your display name
    - `email`: your email address

### 4. Test Sign-Out

1. With an active JIM session, open the user menu in the navigation drawer (bottom-left)
2. Click **Sign out** and confirm the dialog
3. You should be redirected briefly to your identity provider's end-session endpoint, then returned to JIM
4. You should end up signed out of JIM; reopening a protected page should redirect you to your identity provider to sign in again

!!! info "Scope of sign-out"
    Sign-out clears the JIM session cookie and notifies the identity provider via RP-initiated logout (OIDC [end_session_endpoint](https://openid.net/specs/openid-connect-rpinitiated-1_0.html)). Whether the user is also signed out of other applications that share the same identity provider session depends entirely on the identity provider's single sign-out configuration, not JIM.

!!! tip "Hiding the sign-out button"
    For deployments where users cannot realistically sign out of their enterprise-managed SSO session (for example, on domain-joined devices with seamless SSO), administrators can hide the sign-out button entirely by setting the `SSO.EnableLogOut` service setting to `false`. See [Service Settings](configuration.md#service-settings) in the configuration reference.

### 5. Test the API

In production, the recommended way to test API access with SSO is via the JIM PowerShell module (see step 6 below), which supports interactive browser-based authentication.

Every JIM instance also serves the interactive API reference at `/api/reference`, and its **Try It** signs in through your identity provider. It signs in from the browser with no secret, so it uses the public client, as the PowerShell module does: `JIM_SSO_PUBLIC_CLIENT_ID`, or `JIM_SSO_CLIENT_ID` when that is unset. The public client needs `https://your-jim-url/api/reference/`, with the trailing slash, as a redirect URI, and the identity provider must answer the browser's token request from JIM's address:

- **Keycloak**: `Register-JIMIdentityProvider` registers both.
- **AD FS**: `Register-JIMIdentityProvider` registers the redirect URI. Turning on CORS for JIM's address is a farm-wide setting you make yourself; see [Let the API reference sign in](sso-setup/ad-fs.md#let-the-api-reference-sign-in-optional).
- **Microsoft Entra ID**: `Register-JIMIdentityProvider` registers the address as a single-page application redirect URI, which is all Entra ID needs; see [Step 1](sso-setup/microsoft-entra-id.md#step-1-register-jim-with-entra-id).

Without these, use an API key in **Try It** instead. To test it:

1. Navigate to `https://your-jim-url/api/reference`
2. Select an endpoint and choose the **OAuth2** security scheme
3. Log in with your identity provider
4. Try an API endpoint (e.g. `GET /api/v1/health`)

### 6. Test the PowerShell Module

If you configured PowerShell module authentication:

```powershell
# Import the module
Import-Module JIM

# Connect interactively -- opens browser for SSO
Connect-JIM -Url "https://your-jim-url"

# Verify the connection
Test-JIMConnection

# You should see:
# Connected      : True
# Url            : https://your-jim-url
# AuthMethod     : OAuth
# Status         : Healthy
# Message        : Connection successful
# TokenExpiresAt : <date/time>
```

---

## :material-logout: Sign-Out Troubleshooting

Sign-out uses OIDC [RP-initiated logout](https://openid.net/specs/openid-connect-rpinitiated-1_0.html): JIM clears its local session cookie, then redirects the browser to the identity provider's `end_session_endpoint` with an `id_token_hint` and a `post_logout_redirect_uri`. The identity provider ends its session and redirects the browser back to JIM.

The most common failure modes and how to fix them:

**"AADSTS50011: The reply URL specified in the request does not match..."** (Entra ID)
: The post-logout URI (`https://your-jim-url/signout-callback-oidc`) is not registered against the application. Run `Register-JIMIdentityProvider` again with JIM's address, which puts it back (see [Keep the registration right](sso-setup/microsoft-entra-id.md#keep-the-registration-right)).

**"Invalid post_logout_redirect_uri"** or similar (AD FS, Keycloak)
: Same root cause as above: the URI is not in the application's registered redirect URI list. Run `Register-JIMIdentityProvider` again with JIM's address: it puts back the portal's redirect URIs, `/signout-callback-oidc` among them (see Keep the registration right for [AD FS](sso-setup/ad-fs.md#keep-the-registration-right) and [Keycloak](sso-setup/keycloak.md#keep-the-registration-right)).

**"Missing parameters: id_token_hint"** (Keycloak and other strict providers)
: Keycloak and other strict OIDC providers require `id_token_hint` on the end-session request per the OIDC specification. JIM persists the ID token during sign-in automatically so the middleware can include it on sign-out. If you see this error, verify your identity provider is actually issuing an ID token (the `openid` scope must be requested, which JIM does by default) and that your client configuration is not stripping it.

**Sign-out appears to succeed, but refreshing the page keeps you signed in**
: This usually means the identity provider still has an active single sign-on session and is silently re-authenticating JIM via the `prompt=none` flow (or cached browser credentials). This is working as designed for SSO. To test a full sign-out flow, use a private/incognito browser window, or sign out of the identity provider session directly.

**The sign-out button is missing from the user menu**
: The sign-out button is gated by the `SSO.EnableLogOut` service setting, which is enabled by default. See [Service Settings](configuration.md#service-settings) in the configuration reference.

---

## :material-shield-lock-outline: Security Considerations

### Token Lifetimes

Configure appropriate token lifetimes in your identity provider:

- **Access tokens**<br /> 5–60 minutes (shorter is more secure)
- **Refresh tokens**<br /> Hours to days, depending on your security requirements
- **ID tokens**<br /> Same as access tokens

### Signing Key Rollover

When your identity provider changes the key it signs tokens with, you need do nothing in JIM. JIM reads the signing keys from the key set the identity provider publishes. It fetches that key set again every 12 hours, and straight away when a token arrives signed by a key it has not seen.

- **The new key is published before it is used**, as AD FS's automatic certificate rollover does: JIM already holds it when the first token signed by it arrives.
- **The key changes without notice**, as when a Keycloak administrator adds a new key: JIM fetches the key set before answering that first request, and accepts it. JIM fetches the key set this way at most once every 30 seconds, so a token signed by a new key in the 30 seconds after such a fetch is refused until they have passed. A sign-in refused this way restarts once by itself.
- **The old key is retired**: JIM stops accepting tokens signed by it as soon as it fetches a key set without it, which is when the first token signed by the new key arrives. If you retire a key because it was compromised (`Update-AdfsCertificate -Urgent` in AD FS), restart JIM's web container to drop it at once.

### Token Signing Algorithms

JIM accepts ID tokens and API access tokens signed with RSA (`RS256` to `RS512`, `PS256` to `PS512`), ECDSA (`ES256` to `ES512`) or ML-DSA (`ML-DSA-44`, `ML-DSA-65` and `ML-DSA-87`), the post-quantum signature algorithm standardised in FIPS 204. Your identity provider decides which it signs with; JIM reads the matching public key from the key set the identity provider publishes, where an ML-DSA key has the key type `AKP`. To accept only some of them, list them in `JIM_SSO_VALID_ALGORITHMS` (see [Configuration](configuration.md)).

An ML-DSA-signed ID token's `at_hash` claim is not checked. The claim is a hash of the access token, made with the hash the signing algorithm names, and ML-DSA names none. OpenID Connect makes the check optional in the authorisation code flow JIM uses, where JIM receives the access token directly from the identity provider over TLS. JIM checks the claim for every other algorithm, and checks everything else in an ML-DSA ID token as usual.

### Client Secrets

- **Rotate client secrets regularly**<br /> Every 6–12 months is recommended.
- **Use separate secrets for development and production**<br /> Never share credentials across environments.
- **Never commit secrets to source control**<br /> Keep all credentials out of repositories.
- **Consider using a secrets management solution**<br /> E.g. HashiCorp Vault for secret storage.

### Redirect URIs

- **Only register exact redirect URIs**<br /> No wildcards allowed.
- **Use HTTPS in production**<br /> Secure connections are required for production deployments.
- **Remove any development/test URIs**<br /> Before going to production, clean up test configurations.

### Scopes and Permissions

- **Request only the minimum scopes needed**<br /> Follow the principle of least privilege.
- **Regularly audit which permissions are granted**<br /> Review permissions periodically for security compliance.
- **Use admin consent for organisation-wide deployments**<br /> For widespread deployments, use organisation-level consent mechanisms.

### Brute-Force Protection and MFA

JIM delegates interactive authentication entirely to your identity provider and never sees or stores user credentials, whichever kind your provider is configured to require, i.e. Kerberos, passwords, smart cards, other certificate-based authentication types, FIDO2 passkeys, etc. Defences against credential attacks therefore belong **at the identity provider**, not in JIM:

- **Where password authentication is in use, we recommend you enable brute-force/lockout protection**<br /> Entra ID (Smart Lockout), AD FS (the built-in Extranet Lockout Policy), and Keycloak (**Realm settings > Security defences > Brute force detection**) all offer this.
- **Enable multi-factor authentication where available**<br /> MFA at the identity provider protects every application behind it, including JIM, without any JIM-side configuration.
- **Prefer phishing-resistant methods where your provider supports them**<br /> Kerberos, certificate-based authentication, and FIDO2 passkeys remove the guessable secret altogether, protecting users against credential-stuffing and password-guessing.

JIM's own [REST API rate limiting](../api/rate-limiting.md) throttles request volume at the application layer (see [Service Settings](../configuration/service-settings.md)); it complements, but does not replace, identity-provider-level credential protections for the interactive sign-in flow.
