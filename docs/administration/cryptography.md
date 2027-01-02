---
title: Cryptography
description: Every place JIM encrypts, signs, hashes or verifies, with the algorithm, who chooses it, how it stands against quantum computers, and FIPS 140-3.
type: concept
audience: security-assessor
---

# Cryptography

JIM holds credentials for the systems it manages and moves identity data between them, so the algorithms protecting that data are part of what an organisation approves when it deploys JIM. This page lists every place JIM encrypts, signs, hashes or verifies, what each protects, whether JIM or something outside it chooses the algorithm, and where each stands against a large quantum computer. It is written to answer a supplier questionnaire on cryptography and post-quantum readiness without further correspondence.

```jim-diagram
archetype: comparison
title: What a quantum computer threatens, and where JIM stands
desc: "A large quantum computer threatens the three kinds of cryptography differently. Symmetric encryption and hashes are weakened but not broken: JIM uses AES-256-GCM, SHA-256 and HMAC-SHA-256, which keep a wide margin, and JIM chooses them. Key exchange is the urgent case, because traffic recorded today could be decrypted later: JIM offers hybrid X25519MLKEM768 first on every TLS connection, and the other end decides whether it is used. Signatures could be forged once such a computer exists, but not before, so recorded traffic is not at risk: certificates and tokens use RSA or ECDSA, JIM accepts ML-DSA certificates and tokens, and the certificate authorities and identity provider an organisation uses decide which algorithm signs."
columns:
  - { label: Encryption and hashes, sub: "data at rest, keys, integrity" }
  - { label: Key exchange, sub: TLS sessions }
  - { label: Signatures, sub: "certificates, tokens" }
rows:
  - label: The quantum threat
    cells:
      - { text: weakened, sub: a wide margin remains }
      - { text: recorded traffic decrypted later, sub: the urgent case }
      - { text: forgery, sub: "only once the computer exists" }
  - label: What JIM uses
    cells:
      - { text: "AES-256-GCM, SHA-256" }
      - { text: hybrid X25519MLKEM768 first }
      - { text: "RSA and ECDSA", sub: ML-DSA certificates and tokens accepted }
  - label: Who chooses
    cells:
      - { text: JIM }
      - { text: JIM and the other end }
      - { text: your CAs and identity provider }
```

## :material-shield-check-outline: Post-quantum position

A cryptographically relevant quantum computer would break today's public-key algorithms (RSA, elliptic curves and classical Diffie-Hellman) and weaken, without breaking, symmetric encryption and hashes. JIM's exposure divides the same way:

- **Symmetric encryption and hashes: unaffected**<br /> Everything JIM stores encrypted uses AES-256-GCM, and every hash JIM relies on for a security decision is SHA-256 or stronger. SHA-1 appears only in certificate thumbprints, which identify a certificate to a person and never decide trust, and inside the Kerberos AES encryption types, where it is part of an HMAC. A quantum search roughly halves their effective strength, which leaves AES-256 and SHA-256 with a margin no foreseeable machine closes. Nothing needs to change, and JIM chooses these algorithms itself.
- **Key exchange: hybrid post-quantum wherever the other end supports it**<br /> Every TLS connection JIM accepts or makes offers `X25519MLKEM768` first. It combines classical X25519 with ML-KEM-768, the key encapsulation mechanism standardised in FIPS 203, so a session stays confidential unless both are broken. This is the protection against "harvest now, decrypt later", where traffic is recorded today to be decrypted once a quantum computer exists. A peer without the hybrid group gets classical X25519 or another elliptic curve group, which is exposed to that attack; the browsers, directories and databases an organisation runs decide which. [TLS and Reverse Proxy](tls-and-reverse-proxy.md#key-exchange) shows how to check what a connection negotiates.
- **Signatures: classical, chosen by third parties**<br /> Certificates and tokens are signed with RSA or ECDSA by the certificate authorities and identity provider an organisation uses. A forged signature needs a quantum computer at the moment of the attack, so recorded traffic is not at risk from it. JIM's certificate store, chain building and the connections that check a server's certificate accept ML-DSA certificates (FIPS 204) beside classical ones, so an organisation can introduce an ML-DSA private CA without changing JIM. Mainstream browsers do not accept ML-DSA certificates from public certificate authorities, so the installer issues P-384 certificates. JIM also accepts ID tokens and API access tokens signed with ML-DSA, so an identity provider that signs with it needs no change in JIM; see [Token signing algorithms](sso-setup.md#token-signing-algorithms).
- **Kerberos: symmetric**<br /> JIM's Kerberos sign-in to Exchange uses AES only. Kerberos with a password involves no public-key cryptography, so it is not exposed to a quantum computer; its strength is the account password's.
- **Release signing: classical, chosen by the signing service**<br /> JIM's container images are signed with Sigstore's keyless signing, which uses ECDSA. No post-quantum signing is available in that toolchain.

What JIM does next on each line is listed, without dates, under [Post-quantum readiness](../reference/roadmap.md#post-quantum-readiness) on the roadmap.

## :material-shield-lock-outline: FIPS 140-3

JIM performs no cryptography of its own in its services: they pass every operation to OpenSSL in the container image. Every JIM image carries the **OpenSSL FIPS Provider 3.5.9**, a FIPS 140-3 validated cryptographic module ([CMVP certificate 5586](https://csrc.nist.gov/projects/cryptographic-module-validation-program/certificate/5586)), and runs its cryptography in that module when FIPS mode is on. The module includes ML-KEM (FIPS 203) and ML-DSA (FIPS 204).

### Turning on FIPS mode

Set `JIM_FIPS_MODE` for all three services, in `.env` for Docker Compose or in the `jim-config` ConfigMap for Podman, then restart them:

| Variable | Description | Default | Example |
|----------|-------------|---------|---------|
| `JIM_FIPS_MODE` | `true` runs the service in FIPS mode, approved algorithms only. `false` or unset runs it without. Any other value stops the service. | *(unset)*: off | `true` |

Each container in FIPS mode, every time it starts:

1. Installs the module for that container with `openssl fipsinstall -pedantic`, which runs the module's self-tests. The module's security policy requires this on each platform it runs on, and the `-pedantic` option selects its approved mode. The module's integrity MAC must match the one recorded when the image was built, so a module changed since is refused.
2. Loads only the FIPS provider and OpenSSL's base provider, and takes every algorithm from the FIPS provider. Anything the module does not offer is refused.
3. Checks for itself, before it does anything else, that it is in FIPS mode at the validated version.

If any step fails, the container stops with exit code `78` and its log says why. A container never runs believing it is in FIPS mode when it is not, and a mistyped value cannot leave FIPS mode off unnoticed.

In FIPS mode JIM uses its own OpenSSL configuration, so a container with `OPENSSL_CONF` set refuses to start rather than ignore it. To [raise the TLS floor](tls-and-reverse-proxy.md#raising-the-tls-floor) in FIPS mode, mount a file into `/etc/jim/fips/conf.d` instead, as that section shows.

To check, open **Operations**: each card's details on the Service Health strip show **FIPS mode**, and the strip's header shows **FIPS 140-3** while the portal and every running service are in FIPS mode. From PowerShell:

```powershell
$health = Get-JIMServiceHealth -Summary
$health.WebFipsMode
Get-JIMServiceHealth | Select-Object Service, FipsMode, FipsProviderVersion
```

FIPS mode is all or nothing: set `JIM_FIPS_MODE=true` on every JIM container. Once the portal or any running service is in FIPS mode, JIM reports every part that is not as out of step, which catches a container restarted without the setting or started from an older image:

- A service out of step is **Degraded**, with the reason **Not in FIPS mode**, and its card on the Service Health strip carries a **not FIPS** chip.
- A portal out of step puts **portal not FIPS** in the strip's header, and makes the overall status at least **Degraded**.
- Either way, the portal's administrator banner names the container to restart with the setting.

A stopped service is not reported as out of step; its health already says it is not running. The REST API reports the same through `GET /api/v1/system/health` (each service's `condition` is `FipsModeMismatch`; `webFipsModeMismatch` is true for the portal), and `Get-JIMServiceHealth` returns it as `Condition` and `WebFipsModeMismatch`. JIM cannot tell a deployment with FIPS mode off everywhere from one meant to run without it, so if FIPS mode is a requirement, have your monitoring check `WebFipsMode` too.

### What the validation covers

- **The module**<br /> JIM builds it from OpenSSL's published 3.5.9 source, checked against a pinned SHA-256, with the build option the security policy specifies (`enable-fips`), and installs it in approved mode in each container.
- **The operating environment**<br /> The certificate lists the environments the testing laboratory used. Ubuntu 26.04, the base of JIM's images, is not among them, so JIM runs the validated module on an environment the validation did not test. The security policy sets no operational environment restrictions for approved mode. Whether that meets your requirements is a question for your assessor; the certificate and security policy are public.
- **Entropy**<br /> The module seeds its random number generator from the Linux kernel's, through OpenSSL's operating system seed source. The certificate notes that the module itself gives no assurance of the minimum strength of generated keys, which is the calling environment's responsibility.
- **OpenSSL's core library**<br /> A FIPS provider runs under OpenSSL's core library, which must be the same version as the provider or later. Ubuntu's is older, so the images also carry OpenSSL's own core library for FIPS mode, from the same 3.5 series. JIM moves it to each new 3.5 release after OpenSSL publishes it, and each JIM release's third-party notices name the version that release carries. The core library is outside the module's validated boundary, and OpenSSL security releases update it without changing the module. With FIPS mode off, JIM uses Ubuntu's OpenSSL.

### What changes in FIPS mode

- **Key exchange**<br /> The FIPS provider offers the hybrid groups `X25519MLKEM768` and `SecP384r1MLKEM1024` and refuses X25519 on its own, so a peer without a hybrid group gets a classical elliptic curve group such as P-256.
- **RSA keys shorter than 2,048 bits are refused**<br /> A server, identity provider or certificate authority with one cannot be connected to or trusted; reissue it with a longer key, or an elliptic curve key.
- **Every connection made through OpenSSL is covered**: HTTPS to and from JIM, the database connection, LDAPS (the LDAP library in the images uses OpenSSL) and outbound HTTPS from Connectors.

Two things in JIM do cryptography outside OpenSSL, so FIPS mode does not cover them:

- **Exchange remote PowerShell**: Kerberos sign-in and, over `http`, Kerberos message encryption are performed by the image's Kerberos library. Over `https` the connection's encryption is TLS, through OpenSSL; Kerberos still signs JIM in.
- **Oracle Native Network Encryption**: performed by Oracle's database driver. TCPS is TLS, through OpenSSL.

The JIM LDAP Connector's NTLM Authentication Type depends on MD4 and HMAC-MD5, which no FIPS module offers. It does not work in JIM with FIPS mode on or off, is deprecated, and will be removed in JIM 2.0: use a Simple bind over LDAPS.

Every change to JIM, once merged, is tested in FIPS mode with the images as shipped: start-up, sign-in, API keys, the encryption of stored secrets, each service reporting FIPS mode at the validated version, and a refusal to start when the module differs from the one the image was built with or a non-approved provider is loaded.

## :material-format-list-checks: Cryptographic inventory

Each table lists where cryptography is used, the algorithm, what it protects, who chooses the algorithm, and its quantum status:

- :material-check-circle-outline:{ .jim-yes role="img" aria-label="Unaffected" } **Unaffected**: symmetric or hash-based, with a wide margin.
- :material-check-circle-outline:{ .jim-yes role="img" aria-label="Hybrid" } **Hybrid**: post-quantum key exchange wherever the other end supports it, classical otherwise.
- :material-alert-outline:{ .jim-warn role="img" aria-label="Classical" } **Classical**: a public-key algorithm a large quantum computer would break.
- :material-close-circle-outline:{ .jim-no role="img" aria-label="None" } **None**: no cryptography, unless an administrator turns it on.

### Data at rest

| Where | Algorithm | Protects | Chosen by | Quantum status |
|-------|-----------|----------|-----------|----------------|
| Stored secrets: Connected System credentials, the SSO client secret, Schedule SQL step connection strings, encrypted Service Settings | AES-256-GCM, with a 256-bit key held in JIM's encryption key set | Secrets in the database, and in its backups | JIM | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Unaffected" } Unaffected |
| Passwords awaiting delivery by Password Synchronisation | AES-256-GCM, under a key purpose separate from other secrets | A user's new password between capture and delivery to each Connected System | JIM | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Unaffected" } Unaffected |
| Sign-in cookies and anti-forgery tokens | AES-256-GCM, from the same key set | A signed-in session, against tampering and reading | JIM | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Unaffected" } Unaffected |
| The encryption key set itself | Files in `jim-keys-volume`, or the path in `JIM_ENCRYPTION_KEY_PATH`; not encrypted by JIM | Everything above | The operator, through file system and volume protection | Not applicable |
| Secrets recorded in Configuration Change History | HMAC-SHA-256, with a 256-bit random key stored encrypted; a value made with a different algorithm carries its name, so the algorithm can change later | Shows that a secret changed without storing or revealing it | JIM | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Unaffected" } Unaffected |
| The database files | None from JIM | Data on disk | The operator: volume or disk encryption | Depends on the operator's choice |

The encryption key set is generated by JIM on first start and does not rotate on its own; it must be backed up with the database ([Encryption Keys](configuration.md#encryption-keys), [Backup & Disaster Recovery](backup-recovery.md)).

### Credentials JIM issues

| Where | Algorithm | Protects | Chosen by | Quantum status |
|-------|-----------|----------|-----------|----------------|
| REST API keys and SCIM Service Provider keys | 256 bits from the operating system's cryptographic random number generator; only a SHA-384 hash is stored, marked with its algorithm so it can change without reissuing keys. A key created before that has a SHA-256 hash, which JIM still accepts and replaces with SHA-384 the next time the key is used | API access; a stolen database yields no usable key | JIM | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Unaffected" } Unaffected |
| Generated passwords: Initial Passwords and generated unique values | The operating system's cryptographic random number generator, drawn without bias | Unpredictability of new passwords and tokens | JIM | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Unaffected" } Unaffected |

### Connections to JIM

| Where | Algorithm | Protects | Chosen by | Quantum status |
|-------|-----------|----------|-----------|----------------|
| HTTPS to the portal, REST API and SCIM Service Provider | TLS 1.2 or 1.3; `X25519MLKEM768` offered first; the platform's default cipher suites | Everything a browser, script or SCIM client sends and receives | Key exchange: JIM and the client. Protocol versions: the container's OpenSSL configuration | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Hybrid" } Hybrid |
| JIM's HTTPS certificate, from the installer | ECDSA P-384, issued by a P-384 certificate authority the installer creates, or a certificate the organisation supplies | The server's identity to browsers and scripts | The installer, or the organisation | :material-alert-outline:{ .jim-warn role="img" aria-label="Classical" } Classical |
| Behind a reverse proxy | Whatever the proxy is configured for | The browser's connection to the proxy | The organisation | Depends on the proxy |

### Sign-in

| Where | Algorithm | Protects | Chosen by | Quantum status |
|-------|-----------|----------|-----------|----------------|
| The connection to the identity provider | TLS 1.2 or 1.3, `X25519MLKEM768` offered first | Discovery, token and key requests | JIM and the identity provider | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Hybrid" } Hybrid |
| ID tokens and access tokens for the REST API | Verified against the identity provider's published keys: RSA, ECDSA or ML-DSA signatures; `JIM_SSO_VALID_ALGORITHMS` can restrict which | Who the user is, and what the token grants | The identity provider, within any list you set | ML-DSA: unaffected. RSA and ECDSA: :material-alert-outline:{ .jim-warn role="img" aria-label="Classical" } Classical |
| The authorisation code exchange | PKCE with the S256 method (SHA-256) | Against an intercepted authorisation code | JIM | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Unaffected" } Unaffected |

### Connections JIM makes

| Where | Algorithm | Protects | Chosen by | Quantum status |
|-------|-----------|----------|-----------|----------------|
| JIM's database | TLS 1.2 or later, `X25519MLKEM768` offered and preferred by the bundled PostgreSQL; certificate verified with `JIM_DB_SSL_MODE=VerifyFull`; SCRAM authentication bound to the TLS session | Every identity, credential and setting JIM stores, in transit | The installer for the bundled PostgreSQL; the operator for their own | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Hybrid" } Hybrid |
| JIM LDAP Connector, with **Use Secure Connection (LDAPS)?** on | TLS, `X25519MLKEM768` offered first | Directory reads, writes and passwords | JIM and the directory server | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Hybrid" } Hybrid |
| JIM LDAP Connector, with LDAPS off (the default) | None | Nothing | The administrator | :material-close-circle-outline:{ .jim-no role="img" aria-label="None" } None |
| Exchange remote PowerShell, over `http` (the default) | Kerberos message encryption with AES-256 or AES-128 (`aes256-cts-hmac-sha1-96`, `aes128-cts-hmac-sha1-96`), the AES types Active Directory supports; RC4 and DES refused; an unencrypted session refused | Recipient commands sent to Exchange | JIM limits the set; the domain picks from it | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Unaffected" } Unaffected |
| Exchange remote PowerShell, over `https` | TLS, `X25519MLKEM768` offered first, inside which Kerberos signs in | The same | JIM and the Exchange server | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Hybrid" } Hybrid |
| JIM SQL Connector, SQL Server or PostgreSQL with TLS | TLS, `X25519MLKEM768` offered first | Queries, results and the sign-in | JIM and the database server | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Hybrid" } Hybrid |
| JIM SQL Connector, Oracle Database over TCPS | TLS, `X25519MLKEM768` offered first; the root CA must be in JIM's certificate store | Queries, results and the sign-in | JIM and the database server | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Hybrid" } Hybrid |
| JIM SQL Connector, Oracle Native Network Encryption | AES-256, AES-192 or AES-128 encryption, with SHA-512, SHA-384 or SHA-256 integrity, both required, which is every AES and SHA-2 strength Oracle offers; session keys agreed by classical Diffie-Hellman | Queries, results and the sign-in | JIM limits the set; the server picks from it | :material-alert-outline:{ .jim-warn role="img" aria-label="Classical" } Classical key agreement |
| JIM SQL Connector, encryption set to none | None required; a SQL Server or Oracle server that insists on encryption still gets it, and PostgreSQL refuses the connection | Nothing JIM insists on | The administrator | :material-close-circle-outline:{ .jim-no role="img" aria-label="None" } None |
| JIM SCIM 2.0 Client Connector | TLS, `X25519MLKEM768` offered first; plain HTTP refused except to a loopback address | Resources, and the client secret or token | JIM and the service provider | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Hybrid" } Hybrid |
| JIM Microsoft Entra ID Connector | TLS to Microsoft's endpoints, `X25519MLKEM768` offered first | Directory data and the access token | JIM and Microsoft | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Hybrid" } Hybrid |
| JIM Microsoft Entra ID Connector, certificate sign-in | A client assertion signed with RSA-PSS and SHA-256 (PS256), from an RSA key of at least 2,048 bits; `Register-JIMEntraIdConnector` makes a 3,072-bit key | The Connector's identity to Microsoft Entra ID | Microsoft Entra ID, which accepts only RSA certificates | :material-alert-outline:{ .jim-warn role="img" aria-label="Classical" } Classical |
| JIM File Connector | None from JIM | Files on storage mounted into the container | The storage's own protection | Depends on the storage |

Every encrypted connection in this table checks the server's certificate: its chain to a certificate authority the operating system or [JIM's certificate store](../configuration/certificates.md) trusts, its validity period and its name.

### Certificates and trust

| Where | Algorithm | Protects | Chosen by | Quantum status |
|-------|-----------|----------|-----------|----------------|
| Certificate authorities trusted in JIM's certificate store | Any the platform validates: RSA, ECDSA and ML-DSA | Which servers JIM's connections accept | The organisation | ML-DSA: unaffected. RSA and ECDSA: :material-alert-outline:{ .jim-warn role="img" aria-label="Classical" } Classical |
| Deciding a certificate is trusted | The whole certificate is compared, never a fingerprint | Against a certificate posing as one already trusted | JIM | Not applicable |
| Certificate fingerprints shown in the portal and API | SHA-256, with the SHA-1 thumbprint beside it | Identifying a certificate to a person, who can name it by either; never a trust decision | JIM | Not applicable |
| The bundled database's certificate authority and server certificate | ECDSA P-384, ten years, name-constrained to the database's container names | The database's identity to JIM's services | The installer | :material-alert-outline:{ .jim-warn role="img" aria-label="Classical" } Classical |

### Release and supply chain

| Where | Algorithm | Protects | Chosen by | Quantum status |
|-------|-----------|----------|-----------|----------------|
| Container image signatures | Sigstore keyless signing: ECDSA, with a short-lived certificate tied to the release workflow | That an image came from JIM's release workflow | Sigstore | :material-alert-outline:{ .jim-warn role="img" aria-label="Classical" } Classical |
| Container image digests | SHA-256 | That the image pulled is the image signed and listed in the SBOM | The container image format | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Unaffected" } Unaffected |

## :material-tune-variant: What you can configure

Most of JIM's cryptography needs no setting. These are the choices that are yours, and the stronger option for each:

- **Turn on LDAPS for every directory**<br /> **Use Secure Connection (LDAPS)?** is off by default, and plain LDAP carries directory data unencrypted. With it on, the connection gains hybrid key exchange wherever the directory server supports it. See [JIM LDAP Connector](../connectors/jim-ldap-connector.md).
- **For Oracle Database, prefer TCPS to Native Network Encryption**<br /> Native Network Encryption agrees its session keys with classical Diffie-Hellman, so traffic recorded today is exposed to a future quantum computer. TCPS is TLS, which gains hybrid key exchange wherever the database server's TLS supports it, and verifies the server's certificate. TCPS needs a certificate and a TCPS listener on the database; see [JIM SQL Connector Security](../connectors/jim-sql-connector-security.md#encryption-in-transit).
- **Verify your own PostgreSQL's certificate**<br /> The installer sets `JIM_DB_SSL_MODE=VerifyFull` for the bundled database. For your own server, set it too, and offer `X25519MLKEM768` in its TLS configuration. See [Database Connection Security](database-connection-security.md).
- **Allow AES-256 Kerberos for Exchange**<br /> JIM allows AES-256 and AES-128 and the domain chooses between them. Enabling AES-256 for JIM's account and the Exchange server makes AES-256 the one used. See [Exchange recipients](../connectors/jim-ldap-connector-exchange.md).
- **Prefer a federated credential or certificate for Microsoft Entra ID**<br /> A federated credential holds no secret at all; a certificate keeps its private key with JIM. A client secret is sent with every token request. See [JIM Microsoft Entra ID Connector](../connectors/jim-graph-connector.md).
- **Choose your certificates' algorithms**<br /> JIM's HTTPS certificate can be one your organisation issues, with any algorithm your users' browsers accept. Server certificates JIM checks can chain to an ML-DSA certificate authority in JIM's certificate store. See [TLS and Reverse Proxy](tls-and-reverse-proxy.md#the-certificate) and [Certificates](../configuration/certificates.md).
- **Protect the encryption key set as you protect the database**<br /> It is what makes the database's secrets readable. Keep it on encrypted storage, restrict access to it, and back it up with the database. See [Backup & Disaster Recovery](backup-recovery.md).
- **Require TLS 1.3 if your policy does**<br /> JIM accepts TLS 1.2 and 1.3 on every connection, as its containers' OpenSSL configuration allows. An OpenSSL configuration file of your own can require TLS 1.3, or offer fewer key exchange groups, for connections to JIM and connections JIM makes alike. See [TLS and Reverse Proxy](tls-and-reverse-proxy.md#raising-the-tls-floor).
- **Check what is negotiated**<br /> `openssl s_client`, run from one of JIM's containers, shows whether any connection uses `X25519MLKEM768`. See [TLS and Reverse Proxy](tls-and-reverse-proxy.md#key-exchange).

## :material-book-open-variant-outline: Related

- [TLS and Reverse Proxy](tls-and-reverse-proxy.md): JIM's HTTPS certificate and post-quantum key exchange
- [Database Connection Security](database-connection-security.md): the database connection's encryption and certificate checks
- [Certificates](../configuration/certificates.md): the certificate authorities JIM trusts for Connectors and sign-in
- [Security Headers](security-headers.md) and [Security Audit Events](security-audit-events.md): JIM's other security controls
- [Post-quantum readiness](../reference/roadmap.md#post-quantum-readiness): what comes next
