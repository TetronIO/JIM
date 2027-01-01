---
title: Troubleshooting Sign-in
description: Fix a JIM that will not let you, a script or the PowerShell module sign in, by the page or message it shows.
type: troubleshooting
audience: operator
---

# Troubleshooting Sign-in

This page covers signing in to the portal, the PowerShell module and the REST API, each problem titled by what you see. For a JIM that does not start, or that a browser cannot reach over HTTPS, see [Troubleshooting](troubleshooting.md).

```jim-diagram
archetype: decision
title: Finding the fix for a sign-in problem
desc: "First, where does sign-in fail? If a script's API key is refused, send it as a bearer token and check that it is enabled and has not expired. If Connect-JIM opens a browser and the identity provider rejects the redirect URI, register the module's redirect URI there. If it fails in the portal, which page does it show? Sign-in is unavailable means JIM cannot reach the identity provider or does not trust its certificate. Sign-in could not complete means the browser lost JIM's sign-in cookies, so serve JIM over HTTPS. A setting stopped sign-in names a setting: JIM_SSO_MV_ATTRIBUTE means two Users share an identifier, and any other setting has to match what the identity provider sends."
questions:
- {id: where, label: 'Where does sign-in fail?'}
- {id: page, label: 'Which page does it show?'}
- {id: setting, label: 'Which setting does it name?'}
outcomes:
- {id: key, label: Send a bearer token, sub: and check the key}
- {id: redirect, label: Register the redirect URI, sub: at your identity provider}
- {id: trust, label: Reach the provider, sub: and trust its certificate}
- {id: https, label: Serve JIM over HTTPS, sub: so its cookies survive}
- {id: duplicate, label: Two Users to put right, sub: they share an identifier}
- {id: match, label: Match the setting, sub: to what the provider sends}
answers:
- {from: where, to: key, label: 'a script''s API key'}
- {from: where, to: redirect, label: '`Connect-JIM`'}
- {from: where, to: page, label: 'in the portal'}
- {from: page, to: trust, label: 'Sign-in is unavailable'}
- {from: page, to: https, label: 'Sign-in could not complete'}
- {from: page, to: setting, label: 'A setting stopped sign-in'}
- {from: setting, to: duplicate, label: '`JIM_SSO_MV_ATTRIBUTE`'}
- {from: setting, to: match, label: 'any other'}
```

## :material-shield-key-outline: The portal

### Sign-in loops between JIM and the identity provider

You open JIM, sign in at your identity provider, and land on a page titled **Sign-in could not complete** instead of the portal. The `jim.web` log records a warning beginning `Sign-in stopped` that names the cause, next to one like this:

```text
'.AspNetCore.Correlation.<random characters>' cookie not found.
```

and the [security audit log](security-audit-events.md) records a failed sign-in with the reason `OIDC correlation failed`.

**What it means.** When sign-in starts, JIM sets short-lived cookies and checks for them when the identity provider sends the browser back; without them, JIM cannot match the identity provider's response to the sign-in it started. JIM's sign-in cookies are HTTPS-only in a production deployment, so a browser reaching JIM over plain HTTP at an address other than `localhost` discards them. A standard installation serves HTTPS only, so this happens when JIM's plain HTTP port has been published to other machines, typically by a compose override of your own or by starting JIM without `docker-compose.production.yml`. Safari can do the same even at `http://localhost`. JIM restarts a sign-in once when its cookies go missing, which recovers a one-off loss such as cookies cleared mid-sign-in or the Back button onto the sign-in callback. When the connection means the cookies can never survive, or the restart fails the same way, JIM stops on this page instead of starting sign-in over and over. Nothing is lost when it stops: try again once the cause is fixed. [TLS and Reverse Proxy](tls-and-reverse-proxy.md) explains the HTTPS requirement.

**How to fix.**

1. Serve JIM over HTTPS: start it with `docker-compose.production.yml`, which does, and remove any override that publishes port `8080` beyond the host's loopback interface. If a reverse proxy in front of JIM forwards plain HTTP to it, [set `JIM_TRUSTED_PROXIES`](tls-and-reverse-proxy.md#trusting-the-reverse-proxy) so JIM knows its requests arrived over HTTPS. Without it, JIM sees only the proxy's plain HTTP connection even though your address bar shows `https://`.
2. Register JIM's `https://` sign-in and sign-out callback URLs at your identity provider, and remove any `http://` ones you added for a plain-HTTP address (see the [SSO Setup Guide](sso-setup.md)).
3. Open JIM at its `https://` address.

If JIM is already served over HTTPS and trusts its proxy but you still see the page, the browser is blocking cookies for JIM's address, or something between the browser and JIM is removing the `Set-Cookie` or `Cookie` headers. Allow cookies for the JIM site, and make sure any proxy or security appliance passes them through unchanged.

### A setting stopped sign-in

You sign in at your identity provider and land on a page titled **A setting stopped sign-in**, which names a setting such as `JIM_SSO_CLIENT_ID`, the value JIM expected and the value it received. Or the PowerShell module, or another client of JIM's API, is refused with `401 Unauthorized` although your identity provider signed it in. Either way, the `jim.web` log records a warning beginning `Sign-in problem` with the same details.

**What it means.** A value JIM is configured with does not match what your identity provider sends. JIM recognises these:

| Setting | What did not match |
|---------|--------------------|
| `JIM_SSO_CLIENT_ID` | The ID token is for another client, or the identity provider does not let the portal's client sign people in with an authorisation code (`unauthorized_client`). |
| `JIM_SSO_SECRET` | The identity provider refused the portal's client ID or secret (`invalid_client`). |
| `JIM_SSO_API_SCOPE` | The identity provider refused the scopes JIM asked for (`invalid_scope`, or `invalid_resource` from AD FS), or an access token is not for JIM's API: it has the wrong audience, or lacks the API scope, as an ID token always does. |
| `JIM_SSO_VALID_ISSUERS` | The token came from an issuer JIM does not accept. |
| `JIM_SSO_VALID_ALGORITHMS` | The token's signing algorithm is not listed. |
| `JIM_SSO_CLAIM_TYPE` | The sign-in carried no claim of the type JIM identifies people by. JIM lists the claim types it did carry, never their values. |
| `JIM_SSO_MV_ATTRIBUTE` | More than one User has this person's value for the attribute it names, so JIM cannot tell which is signing in. See [Two Users have the same identifier](#two-users-have-the-same-identifier). |

JIM reports an access token only once its signature shows your identity provider issued it, so nobody else can make JIM report a problem. JIM still refuses the token: an API caller sees only `401`, and the details go to the log and to administrators.

**How to fix.** Change the setting JIM names, or your identity provider's configuration, so the two values match. Before you restart JIM, test the new value: **Test sign-in settings** on **Admin > Service Settings**, or `Test-JIMSsoConfiguration`, checks it against the identity provider without changing anything. Restart JIM after changing a setting. To list every problem JIM has met since it started, connect as an administrator, or with the infrastructure API key when nobody can sign in, and run `Get-JIMSignInDiagnostic`:

```powershell
Connect-JIM -Url https://jim.example.com -ApiKey $env:JIM_INFRASTRUCTURE_API_KEY
(Get-JIMSignInDiagnostic).Problems | Format-Table Source, Setting, Expected, Received, Count
```

`Get-JIMSignInDiagnostic` also shows the redirect URIs JIM sends your identity provider when reached at the address you connected to. When sign-in stops on the identity provider's own error page about a redirect URI, compare them with the ones registered for the portal's client: JIM never sees that error, because the identity provider does not send the browser back.

### Two Users have the same identifier

The setting named is `JIM_SSO_MV_ATTRIBUTE`, and JIM expected `1` User and found more. An API caller is refused with `403 Forbidden`. Only the person whose identifier is shared is affected. The `jim.web` log records `More than one Metaverse Object has the same`, with the ID of each User.

How to put it right depends on where the extra User came from:

- **From a Connected System.** Correct the identifier there, then run an import and a synchronisation.
- **From the initial administrator's first sign-in.** In v1.2.0 and earlier, signing in for the first time in two browsers at once could create the initial administrator twice. On a new installation with nothing configured yet, start again: connect with the infrastructure API key, run the command below, then sign in. It removes **all** data and configuration.

    ```powershell
    Connect-JIM -Url https://jim.example.com -ApiKey $env:JIM_INFRASTRUCTURE_API_KEY
    Reset-JIMSystem -IncludeAdministrators
    ```

    On an installation you have already configured, do not reset it. Set `JIM_SSO_INITIAL_ADMIN` to another person's identifier and restart JIM: they become an administrator when they sign in.

### Opening JIM shows **Sign-in is unavailable**

The page says why, with the fix filled in, and the `jim.web` log records a warning beginning `Sign-in is unavailable`.

**What it means.** JIM cannot sign anyone in: it does not trust your identity provider's HTTPS certificate, usually because your organisation's own certificate authority issued it, or it cannot reach the identity provider at all. JIM keeps running: synchronisation, Schedules and API keys carry on.

**How to fix.** For a certificate JIM does not trust, trust it for sign-in, as [Trust Your Identity Provider's Certificate](sso-setup/trusting-your-identity-provider.md) shows; before anyone can sign in, that needs the [infrastructure API key](configuration.md#infrastructure-api-key). For an identity provider JIM cannot reach, check `JIM_SSO_AUTHORITY`, and that the JIM host can reach it over HTTPS.

## :material-console: PowerShell and the API

### A script's API key is refused with `401 Unauthorized`

**What it means.** JIM reads an API key only from the `Authorization` header, as `Bearer jim_ak_...`, so a key sent anywhere else, such as in the `X-API-Key` header the PowerShell module of v0.16.0 or earlier sends, is refused. So is a key JIM has no record of, or one that is disabled or has expired; `Connect-JIM -ApiKey` then stops with `JIM rejected the API key`. A refused request changes nothing.

**How to fix.** Send the key as a bearer token ([API Keys](../api/authentication.md#api-keys)), and keep the PowerShell module at JIM's own version. Check the key under **Admin > API Keys**; an expired infrastructure key is renewed when JIM restarts with `JIM_INFRASTRUCTURE_API_KEY` still set.

### `Invalid parameter: redirect_uri` when running `Connect-JIM` interactively

You clicked **Login** (or let `Connect-JIM` open your browser) and the identity provider returned an error page saying `Invalid parameter: redirect_uri` (Keycloak), `AADSTS50011` (Entra ID), or a similar redirect-mismatch message.

**What it means.** The PowerShell module is trying to authenticate as the identity provider client whose ID came from JIM's `/api/v1/auth/config` endpoint, but that client does not have a loopback redirect URI (`http://localhost:8400/callback/` through `http://localhost:8409/callback/`) registered. This typically happens because JIM is advertising the web application's client ID (a confidential client), but the PowerShell module needs a public client configured for PKCE/loopback.

**How to fix.**

1. Confirm your identity provider has a public client registered with at least the redirect URI `http://localhost:8400/callback/`. The per-provider guides cover this: [Entra ID Step 1](sso-setup/microsoft-entra-id.md#step-1-register-jim-with-entra-id), [AD FS Step 1](sso-setup/ad-fs.md#step-1-register-jim-with-ad-fs), [Keycloak Step 1](sso-setup/keycloak.md#step-1-register-jim-with-keycloak).
2. If the public client is a **separate registration** from the web application (always the case for Keycloak and AD FS), set `JIM_SSO_PUBLIC_CLIENT_ID` on the JIM server to the public client's client ID and restart JIM.
3. If the public client **shares a registration** with the web application (Entra ID with both platforms added to one app), you do not need to set `JIM_SSO_PUBLIC_CLIENT_ID`; make sure the web app registration has the loopback redirect URI added under its native/mobile platform.

Verify the config the server is advertising:

```bash
curl https://your-jim-url/api/v1/auth/config
```

The `clientId` in the response must be the client that has the loopback redirect URI registered at your identity provider.

## :material-lifebuoy: Still stuck?

Collect these before asking for help:

- **The JIM version,** shown at the foot of every portal page and by `Connect-JIM`, or the release you installed.
- **Your identity provider,** and whether JIM is behind a reverse proxy.
- **The `jim.web` warning** beginning `Sign-in stopped`, `Sign-in problem` or `Sign-in is unavailable`: `docker logs jim.web`, or `sudo podman logs jim-web` on Podman.
- **What `Get-JIMSignInDiagnostic` shows,** and the failed sign-in in the [security audit log](security-audit-events.md).

Then ask in the [Q&A](https://github.com/TetronIO/JIM/discussions/categories/q-a) category of GitHub Discussions, or open a [GitHub Issue](https://github.com/TetronIO/JIM/issues) for a bug. Leave secrets out of anything you share: `.env` and `jim-config.yaml` hold them.
