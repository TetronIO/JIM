# Post-quantum signatures: does JIM accept ML-DSA certificates and tokens?

## Status: Assessed 2026-12-18 (#3245). JIM's own certificate handling accepts ML-DSA. Three follow-ups: #3286 (a classical bug the spike exposed), #3288 (tokens), #3289 (SHA-256 fingerprint). Installer certificates and release signing are blocked upstream.

## How this was tested

We built a throwaway console harness against JIM's real trust code: `CertificateStoreTrust`, `TrustedCertificateValidator`, `ServerCertificateProbe` and `LdapTrustedCertificateDirectory`. It ran inside the `jim-worker` image (Ubuntu 26.04, .NET 10.0.16, OpenSSL 3.5.5), because the host's OpenSSL 3.0 has no ML-DSA. The harness:

- generated an ML-DSA chain (ML-DSA-87 root, ML-DSA-65 issuing CA, ML-DSA-65 `localhost` leaf) and a classical P-384 chain;
- served HTTPS from .NET (`SslStream`) and LDAPS-shaped TLS from `openssl s_server`, both presenting the leaf with its intermediate;
- validated ML-DSA JSON Web Tokens with Microsoft.IdentityModel 8.19.2, the version JIM resolves today, and with 8.25.0.

Every positive check has a negative control: an empty store, an unrelated root, or a tampered token. Every control was refused.

.NET 10 needs no help to use ML-DSA in TLS or X.509. JIM never calls the `[Experimental]` `MLDsa` API directly. The one gap in the platform is that `CertificateRequest.Create(issuerCertificate, ...)` cannot sign with an ML-DSA issuer, so the harness signed with `X509SignatureGenerator.CreateForMLDsa`. That only matters for code that issues certificates (the installer is a shell script that uses OpenSSL), not for code that validates them.

## Results

| Item | Result | Detail |
|---|---|---|
| Certificate store: add, parse, display | **Works** | DER and PEM both load. The signature algorithm reads `ML-DSA-65`. No code path is specific to a key type, except the JIM Microsoft Entra ID Connector's RSA requirement for its client certificate, which is Entra ID's rule (#3244). |
| Chain building (`CertificateStoreTrust`) | **Works** | The store trusts an ML-DSA chain through its root or through its issuing CA. The Oracle rule, where the root must be the anchor, holds. An unrelated root is refused. |
| Classical and ML-DSA anchors side by side | **Works** | With both roots in one store, each chain is trusted and neither trusts the other's chain. |
| Certificate diagnosis and trust-from-failure probe | **Works** | It describes an untrusted ML-DSA server correctly (issuer, signature `ML-DSA-65`, untrusted issuer), and reports it trusted once the root is in the store. |
| HTTPS Connectors (SCIM, Microsoft Entra ID) | **Works, but with a classical bug** | ML-DSA servers are accepted when trusted through the issuing CA. When trusted through the root they are refused, and so is a classical P-384 chain of the same shape: see #3286. OpenSSL's own client negotiated `mldsa65` with `X25519MLKEM768` against the .NET server. |
| LDAPS (libldap, which links OpenSSL in the worker image) | **Works** | The handshake completes against an ML-DSA server when its root is in the JIM store. With only an unrelated root it is refused (`unknown ca`). The directory server needs ML-DSA support of its own: OpenLDAP on OpenSSL 3.5 has it. Active Directory gained post-quantum TLS authentication in the Windows Server 2025 October 2026 update, which we have not tested. |
| SQL Server, Oracle, PostgreSQL | **Client side works; server support varies** | JIM's side is `SslStream` plus `CertificateStoreTrust`, both verified above. SQL Server: no ML-DSA announcement. Oracle 26ai can store and present ML-DSA certificates, which we have not tested. PostgreSQL accepts an ML-DSA server certificate, but SCRAM channel binding fails (no hash is defined for ML-DSA under RFC 5929; [pgsql-hackers](https://www.postgresql.org/message-id/flat/CAFjYY%2BJCCQeh03nzVG6Rs9MUgU_kOvhMbNaaS6kn_c4CcAZkTg%40mail.gmail.com)). JIM's installer issues P-384 database certificates, so this does not affect a default deployment. |
| Certificate identity (SHA-256 fingerprint) | **Decided: add it** | SHA-256 fingerprints compute for ML-DSA certificates as for any other. Since #3241 trust decisions compare whole certificates, so the fingerprint matters for what administrators compare and for the trust-from-failure selector: #3289. |
| Tokens (Microsoft.IdentityModel) | **Needs work in JIM, and no identity provider issues them yet** | 8.19.2 validates an ML-DSA-65 JWS against a key handed over directly. However, `JsonWebKeySet.GetSigningKeys()` returns nothing for a `kty: AKP` key, and that is the JWKS discovery path JIM's sign-in and bearer validation use. 8.25.0 resolves the key, and the whole path works: see #3288. No identity provider ships ML-DSA token signing; Keycloak's is in review ([keycloak#44143](https://github.com/keycloak/keycloak/issues/44143)). |
| Installer: post-quantum HTTPS certificate | **Blocked upstream** | Chrome 150 accepts ML-DSA certificates only from private PKI ([Chrome policy](https://googlechrome.github.io/chromerootprogram/cqrp/policy/)). Firefox has it behind a preference ([bug 2068282](https://bugzilla.mozilla.org/show_bug.cgi?id=2068282)). The CA/Browser Forum ballot was dropped without a vote. An ML-DSA-only portal certificate would lock out most browsers, so the installer stays on P-384 (#3237). Revisit when a stable release of every major browser validates ML-DSA chains. |
| Release signing (cosign) | **Blocked upstream** | No post-quantum support. Experimental ML-DSA-44 is planned for cosign v4 ([cosign#5269](https://github.com/sigstore/cosign/issues/5269), [#5278](https://github.com/sigstore/cosign/issues/5278)) with no date. |

## Things that will matter later

- GnuTLS supports ML-DSA only when built against leancrypto, and Ubuntu's and Debian's builds are not. A GnuTLS-linked client on those systems will reject an ML-DSA server. JIM's worker uses OpenSSL throughout, so this does not affect JIM. It may affect the tools an administrator runs alongside it.
- Composite (hybrid) ML-DSA is available in .NET 10 (`CompositeMLDsa`), but the JOSE libraries only gate it internally. There is nothing for JIM to do until identity providers choose between pure and composite signatures.
- Re-run the token check when the lab's identity provider gains ML-DSA signing (#3288 step 4). Re-run the browser check before revisiting the installer.
