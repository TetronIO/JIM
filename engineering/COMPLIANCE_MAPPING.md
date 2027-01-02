# JIM Security Compliance Mapping

| | |
|---|---|
| **Version** | 1.5 |
| **Last Updated** | 2026-10-29 |
| **Status** | Active |

---

## Purpose

This document helps customers understand how JIM aligns with international security frameworks and standards. Use this mapping to evaluate JIM's security features against your organisation's regulatory requirements, whether you're subject to government procurement rules, financial services regulations, healthcare standards, critical infrastructure guidance, or data protection legislation.

The frameworks and standards covered include those commonly required by:
- UK Government and Defence procurement
- US Federal and Defence procurement
- EU regulatory requirements
- Australian and New Zealand Government procurement
- Healthcare organisations
- Financial Services
- Critical National Infrastructure

---

## Standards Alignment Summary

| Standard / Framework | Region | Sector | JIM Alignment Status |
|----------------------|--------|--------|----------------------|
| ISO 27001 | International | All | Aligned - ISMS practices followed, security management embedded in development lifecycle |
| NCSC Secure Development Principles | UK | All | Aligned - embedded in CLAUDE.md |
| UK Software Security Code of Practice | UK | All | Aligned - 14 principles mapped below |
| CISA Secure by Design | US/International | All | Aligned - embedded in CLAUDE.md |
| Cyber Essentials / CE Plus | UK | Government | Supported - deployment guidance addresses required controls |
| OWASP ASVS v4.0 | International | All | Aligned - development guidelines reference |
| OWASP Top 10:2025 | International | All | Assessed - see assessment document below |
| NIST SP 800-53 Rev 5 | US | Federal | Mapped - see control families below |
| NIST SP 800-171 Rev 2 | US | Defence (CUI) | Aligned - relevant controls addressed |
| NIST CSF 2.0 | US/International | All | Mapped - see functions below |
| ASD Essential Eight | Australia | Government/CNI | Supported - application-level controls aligned |
| NZISM | New Zealand | Government | Supported - application-level controls aligned |
| NIS2 Directive | EU | Essential/Important Entities | Aligned - security measures implemented |
| GDPR | EU/UK | All (personal data) | Aligned - data protection by design |

---

## Operational Considerations

### Upstream-only base image CVEs

JIM's container images derive from Microsoft's `mcr.microsoft.com/dotnet/<runtime|aspnet|sdk>:10.0-resolute` images (Ubuntu 26.04). Every production stage applies Ubuntu's published fixes at build time (`apt-get upgrade`), so an Ubuntu security release reaches the shipped image on the next build without waiting for Microsoft's refresh of the `10.0-resolute` digest. Vulnerability scanning (Trivy via the `scan-images` CI job, run against the built images) can still correctly flag a CVE as "fixable upstream" in the gap between an advisory and the fix reaching the Ubuntu archive, or, for the .NET runtime itself, Microsoft's servicing release. JIM cannot apply the fix directly in those cases; the fix lives in a layer JIM does not own.

The response procedure for this situation is documented in [`engineering/DEVELOPER_GUIDE.md`](DEVELOPER_GUIDE.md) under "When the scan-images gate blocks on an upstream-only CVE". The available options range from waiting for Microsoft's next rebuild (default), through targeted in-Dockerfile mitigations, to documented temporary gate downgrades. The choice is case-by-case based on CVE severity and timing rather than a pre-baked policy, because the right answer genuinely depends on the specific CVE.

This is a known and intentional limitation of digest-pinned base images. It is not a compliance gap: digest pinning, vulnerability scanning, and SBOM generation all operate correctly. The constraint is purely on remediation latency for one class of finding.

### Controls scale with team size

Tetron currently runs small, focused development teams on JIM. The security and compliance controls described in this document are designed to provide consistent baseline enforcement at any team size, with additional human-review layers that can be added as development capacity grows.

- **Branch protection ruleset ("Protect Main")**: all changes to `main` must land via a pull request, all required status checks must pass before merge, branches must be up to date with `main`, and all review comment threads must be resolved. Direct pushes and force-pushes are blocked. See [`DEVELOPER_GUIDE.md`](DEVELOPER_GUIDE.md) section 7 for the full ruleset specification.
- **Automated baseline review**: every pull request receives automated review before it can be merged, regardless of author: CodeQL static analysis (three required `Analyze` checks) posts review comments on the diff via the github-code-quality integration, and unresolved review threads block the merge. An additional AI-assisted review can be requested on demand by commenting `@claude review this PR` on any pull request.
- **CI-enforced quality gates**: build and test success (including the real-PostgreSQL `database-tests` tier, the `ldaps-tests` tier, which proves LDAPS certificate validation against real directory servers, the `sql-tls-tests` tier, which proves the SQL Connector's certificate validation against a real Microsoft SQL Server (and `postgres-tls-tests` against a real PostgreSQL, when the SQL Connector changes), and the SCIM 2.0 Client Connector's certificate validation, proven over a real TLS handshake within `build-and-test` itself), CodeQL static analysis, OpenAPI document generation, production base image digest-pinning, vulnerability scanning of every built production image, and changelog lint are all required status checks in the branch protection ruleset. The Oracle Database TCPS tier, `oracle-tls-tests`, which proves the SQL Connector's Oracle certificate trust against a real TCPS listener, runs on pull requests that change it but is not a required check. These gates are machine-enforced (not advisory) and operate identically whether the team has one developer or many.
- **Signed commits**: all contributors sign their commits via the devcontainer's automated signing setup. The pre-commit hook at `.githooks/pre-commit` enforces this locally, and the branch protection ruleset's `required_signatures` rule enforces it server-side: an unsigned commit cannot be merged to `main`.
- **Scalable human review**: additional reviewer requirements can be layered onto the branch protection ruleset as team composition supports them. The current configuration is designed to extend cleanly; no restructuring is needed to add reviewer requirements.

### Commit provenance and author attribution

All commits to JIM's `main` branch carry cryptographic signatures verifying the committer's identity. The signing setup is automated in `.devcontainer/setup.sh` (which delegates to `.devcontainer/configure-signing.sh`) and works in both GitHub Codespaces (via the built-in `gh-gpgsign` helper) and local devcontainers (via forwarded SSH agent keys). Contributors cannot commit without signing: the pre-commit hook at `.githooks/pre-commit` refuses unsigned commits with clear recovery instructions. See [`engineering/DEVELOPER_GUIDE.md`](DEVELOPER_GUIDE.md) under "Commit Signing" for the full setup and policy.

This directly supports NIST SP 800-53 SI-7 (Software, Firmware, and Information Integrity) and NCSC Secure Development Principle "Protect your code repository".

### Post-quantum cryptography and the cryptographic inventory

JIM's post-quantum position and its cryptographic inventory are published at [`docs/administration/cryptography.md`](../docs/administration/cryptography.md) (epic #3238). The page lists every place JIM encrypts, signs, hashes or verifies, with the algorithm, what it protects, whether JIM, the platform or a third party chooses it, and its quantum status, so an organisation can answer a supplier questionnaire from it alone. In summary:

- **Symmetric encryption and hashes are unaffected:** data at rest is AES-256-GCM (one shared key set with a ten-year key, #3241), API keys are stored as SHA-384 hashes marked with their algorithm (#3243; older SHA-256 hashes are accepted and upgraded on use), configuration history hashes secrets with HMAC-SHA-256.
- **Key exchange is hybrid post-quantum wherever the peer supports it:** every TLS connection JIM accepts or makes offers `X25519MLKEM768` first (#3239), including JIM's own database connection (#3240). Two non-TLS exceptions are recorded under SC-8: Exchange remote PowerShell (Kerberos, AES only; symmetric, so unaffected) and Oracle Native Network Encryption (classical Diffie-Hellman key agreement; the page recommends TCPS instead).
- **Signatures stay classical because third parties choose them:** identity provider tokens, public and private CAs, and Sigstore release signing. JIM's certificate trust accepts ML-DSA chains (#3245); ML-DSA token validation is #3288, and the installer stays on P-384 until browsers accept ML-DSA from public CAs.

**Owner and upkeep.** The page is owned by the JIM maintainers at Tetron. A pull request that adds a place JIM uses cryptography, or changes an algorithm, key size, protocol version or who chooses one, updates the page's inventory in the same pull request, as it would any other customer-facing documentation (see `engineering/CLAUDE.md`, "Keeping Documentation Current"). Re-check the inventory against the code at each minor release, and whenever an item listed as blocked upstream on the page (browser ML-DSA support, identity provider ML-DSA signing, post-quantum release signing) changes.

---

## NIST Cybersecurity Framework (CSF) 2.0 Mapping

### GOVERN (GV) - Establish and maintain cybersecurity governance

| CSF Control | JIM Feature / Practice | Status |
|-------------|------------------------|--------|
| GV.OC - Organisational Context | JIM designed for regulated environments; air-gapped deployment supported | Implemented |
| GV.RM - Risk Management Strategy | Threat modelling required for new features (CLAUDE.md) | Implemented |
| GV.SC - Supply Chain Risk Management | Dependency review, SBOM generation, pinned versions (CLAUDE.md). Production Docker base images are digest-pinned and the policy is enforced by CI (`.github/workflows/ci.yml` `discover-base-images` job), not just documented. The exact apt package versions pinned within those images are monitored for available updates by the `apt-pin-check` workflow, which raises a reviewed PR when a newer, installable version is published. | Implemented |

### IDENTIFY (ID) - Understand cybersecurity risks

| CSF Control | JIM Feature / Practice | Status |
|-------------|------------------------|--------|
| ID.AM - Asset Management | Metaverse provides central identity inventory | Implemented |
| ID.RA - Risk Assessment | Threat assessment required for security-sensitive features | Implemented |

### PROTECT (PR) - Safeguard against cybersecurity risks

| CSF Control | JIM Feature / Practice | Status |
|-------------|------------------------|--------|
| PR.AA - Identity Management, Authentication, Access Control | SSO/OIDC mandatory, RBAC, API key auth, JWT Bearer; API keys scoped to one Connected System for SCIM 2.0 clients (see AC-6) | Implemented |
| PR.AT - Awareness and Training | Security development guidelines in CLAUDE.md | Implemented |
| PR.DS - Data Security | AES-256-GCM encryption at rest, TLS in transit, parameterised queries. Passwords JIM delivers to Connected Systems are encrypted at rest under their own key purpose, retained only for a configurable period, and refused on any transport JIM cannot confirm is encrypted (see SC-8 and SC-28). Exchange recipient changes travel to Exchange only over a Kerberos-encrypted session (see SC-8) | Implemented |
| PR.PS - Platform Security | Docker containerisation, minimal base images, non-root execution | Implemented |
| PR.IR - Technology Infrastructure Resilience | Air-gapped deployment, no cloud dependencies | Implemented |

### DETECT (DE) - Find cybersecurity attacks and compromises

| CSF Control | JIM Feature / Practice | Status |
|-------------|------------------------|--------|
| DE.CM - Continuous Monitoring | Activity logging, structured logging via Serilog, OpenTelemetry-ready. Every service's heartbeat records its memory and the memory it can draw on, and Service Health reports a service running short of memory before it fails; the Worker stops its running work near exhaustion and records why on each Activity, rather than being killed with nothing recorded | Implemented |
| DE.AE - Adverse Event Analysis | Activity/RPEI error tracking, UnhandledError detection | Implemented |

### RESPOND (RS) - Act regarding detected cybersecurity incidents

| CSF Control | JIM Feature / Practice | Status |
|-------------|------------------------|--------|
| RS.MA - Incident Management | Vulnerability disclosure policy (SECURITY.md), 48hr acknowledgement SLA | Implemented |
| RS.AN - Incident Analysis | Structured logging with correlation IDs, diagnostic spans | Implemented |

### RECOVER (RC) - Restore operations after incidents

| CSF Control | JIM Feature / Practice | Status |
|-------------|------------------------|--------|
| RC.RP - Incident Recovery Plan Execution | Sync operations are idempotent; re-run to recover state | Implemented |
| RC.CO - Recovery Communication | SECURITY.md defines coordinated disclosure process | Implemented |

---

## UK Software Security Code of Practice (May 2025) Mapping

The UK Government's Software Security Code of Practice defines 14 principles across 4 themes.

### Theme 1: Secure Design and Development

| Principle | Requirement | JIM Alignment | Status |
|-----------|-------------|---------------|--------|
| 1 | Ensure senior management commitment to software security | Security requirements take precedence over feature velocity (CLAUDE.md) | Aligned |
| 2 | Carry out risk assessments for software | Threat modelling required for security-sensitive features | Aligned |
| 3 | Adopt secure development practices | OWASP ASVS, NCSC Secure Development Principles embedded in CLAUDE.md | Aligned |
| 4 | Ensure secure by default configuration | SSO mandatory, encryption enabled, no default credentials | Aligned |

### Theme 2: Build Environment Security

| Principle | Requirement | JIM Alignment | Status |
|-----------|-------------|---------------|--------|
| 5 | Protect the build environment | GitHub Actions CI/CD with every action pinned by immutable 40-character commit SHA (not mutable version tags), preventing tag-rewrite supply chain attacks. Dependabot tracks SHA-pinned updates. All CI checks are required status checks in the branch protection ruleset, ensuring the pipeline cannot be bypassed. See DEVELOPER_GUIDE.md "GitHub Actions" and "Branch Protection Ruleset" sections. | Aligned |
| 6 | Secure the development tools and processes | Devcontainer with controlled toolchain, dependency pinning | Aligned |
| 7 | Manage and secure third-party components | Dependency review policy, SBOM generation. Every production container image is built and scanned for vulnerabilities on every push and PR, with results surfaced to GitHub code scanning (SARIF); the built image rather than its base is scanned, because it is what customers run. Digest-pinning of production base images is enforced by CI rather than by convention. | Aligned |

### Theme 3: Deployment and Maintenance

| Principle | Requirement | JIM Alignment | Status |
|-----------|-------------|---------------|--------|
| 8 | Deploy securely | Docker containerisation, deployment best practices in SECURITY.md. **Implemented for Active Directory**: no release can be cut unless the tagged commit has a green `jim-ad-lab` commit status, the nightly and on-demand run of every Active Directory scenario against real Windows Server domain controllers; the `/release` skill and the `release-gates` job in `release.yml` both enforce it, with no override (the `JIM_AD_LAB_GATE_ENFORCED` repository variable is on; see `engineering/RELEASE_PROCESS.md`). **Implemented for the integration suite**: no release can be cut unless the tagged commit has a green `jim-pre-release` commit status, the full pre-release integration suite against Samba AD, OpenLDAP and 389 Directory Server, which starts by itself when the release pull request merges; enforced the same way, with no override, (the `JIM_PRE_RELEASE_GATE_ENFORCED` repository variable is on) (#518). **Implemented for installs and upgrades**: a release is also refused unless the tagged commit has a green `jim-deploy-lab` commit status (the deployment lab: the release bundle installed, upgraded and rolled back on fresh air-gapped VMs across Docker, Podman, Ubuntu and AlmaLinux with SELinux enforcing, run nightly and when the release pull request merges), enforced the same way (the `JIM_DEPLOY_LAB_GATE_ENFORCED` repository variable is on) (#1876). **Implemented for single sign-on**: a release is also refused unless the tagged commit has a green `jim-ad-lab-adfs` commit status (the same Active Directory lab run signing people in to JIM through a real AD FS server, posted apart from `jim-ad-lab`), enforced the same way (the `JIM_AD_LAB_ADFS_GATE_ENFORCED` repository variable is on) (#2441). **Deferred**: attaching the gates' results to the release artefacts; each gate's commit status (state, counts, run link) stays on the tagged commit, which is the evidence until an audit asks for more (#518). | Aligned |
| 9 | Provide timely security updates | SECURITY.md defines 30-day critical vulnerability resolution SLA | Aligned |
| 10 | Manage end of life securely | Only latest version supported, clear update guidance | Aligned |

### Theme 4: Communication and Vulnerability Management

| Principle | Requirement | JIM Alignment | Status |
|-----------|-------------|---------------|--------|
| 11 | Report vulnerabilities responsibly | SECURITY.md with dedicated security@junctional.io email | Aligned |
| 12 | Provide vulnerability information to customers | Coordinated disclosure, security advisories | Aligned |
| 13 | Publish accurate CVE information | In progress - GitHub Security Advisories integration | Aligned |
| 14 | Provide security documentation | SECURITY.md, deployment guidance, this compliance mapping | Aligned |

---

## NCSC Secure Development and Deployment Principles Mapping

| NCSC Principle | JIM Alignment | Status |
|----------------|---------------|--------|
| Secure development is everyone's concern | Security guidelines in CLAUDE.md for all developers | Aligned |
| Keep your security knowledge sharp | OWASP Top 10 awareness documented, security testing requirements | Aligned |
| Produce clean and maintainable code | Code style conventions, one class per file, async patterns | Aligned |
| Secure your development environment | Devcontainer with controlled toolchain, secrets via .env (gitignored) | Aligned |
| Protect your code repository | GitHub with branch protection ruleset enforcing: required PRs, required status checks (build, test, CodeQL, vulnerability scanning, automated code review), up-to-date branches (met through a merge queue that tests every PR against the latest `main` before it merges), conversation resolution, signed commits, anti-deletion, and anti-force-push. No secrets in code. See DEVELOPER_GUIDE.md section 7. | Aligned |
| Secure the build and deployment pipeline | GitHub Actions CI/CD, SHA256 checksums on releases | Aligned |
| Continually test your security | Security test requirements in CLAUDE.md, input validation tests | Aligned |
| Plan for security flaws | SECURITY.md vulnerability disclosure, fast/hard failure philosophy | Aligned |

---

## NIST SP 800-53 Rev 5 - Relevant Control Families

This maps JIM's features to the NIST SP 800-53 control families most relevant to an identity management application.

### AC - Access Control

| Control | Description | JIM Implementation |
|---------|-------------|-------------------|
| AC-2 | Account Management | Metaverse identity lifecycle (join, provision, deprovision) |
| AC-3 | Access Enforcement | RBAC via claims-based authorisation |
| AC-6 | Least Privilege | Role-based access, API scopes. The SCIM 2.0 Service Provider accepts only an API key scoped to the one Connected System it pushes to: a scoped key carries no role claims and is refused on every other path, an unscoped Administrator key is refused on `/scim`, and at most two are active per Connected System, for rotation. The REST API refuses an administrator's removal of themselves from the Administrator role |
| AC-7 | Unsuccessful Logon Attempts | Delegated to OIDC identity provider |
| AC-14 | Permitted Actions Without Identification | Anonymous access on the REST API is limited to what a caller needs before it can authenticate (the health probes, version, sign-in configuration and the identity provider's trust status), which the OpenAPI document declares endpoint by endpoint; the portal's anonymous pages only explain why sign-in failed or is unavailable. The readiness check returns status and reason only, never the error behind a failure, which could carry database connection details (the cause is logged instead). The SCIM 2.0 Service Provider's discovery endpoints require authentication like the rest of `/scim` |
| AC-17 | Remote Access | OIDC/SSO with PKCE for all remote access |

### AU - Audit and Accountability

| Control | Description | JIM Implementation |
|---------|-------------|-------------------|
| AU-2 | Event Logging | Activity logging for all sync operations and admin actions. Failed authentications (API keys, SSO sign-ins and refused SSO access tokens) are recorded in the security audit log. Every write a SCIM client makes to the SCIM 2.0 Service Provider is journalled in the same transaction (resource, operation, the attributes changed and ignored, by name, the API key and the client address), with a summary Activity per key every 15 minutes counting creates, updates, deletes and refused requests |
| AU-3 | Content of Audit Records | Structured logging with Serilog (timestamp, user, action, outcome). A REST write whose caller cannot be attributed to an API key or a Metaverse Object is refused before it changes anything, so no Activity is recorded against nobody |
| AU-6 | Audit Record Review | Activity history UI, API for programmatic access |
| AU-12 | Audit Record Generation | Automatic logging via Serilog, Activity/RPEI system |

### IA - Identification and Authentication

| Control | Description | JIM Implementation |
|---------|-------------|-------------------|
| IA-2 | Identification and Authentication (Users) | SSO/OIDC mandatory with PKCE. A token signed by a key the identity provider has retired is refused at once, rather than accepted for up to an hour after a rollover, while a key published without notice is fetched and accepted on first use |
| IA-5 | Authenticator Management | API keys: cryptographically random; credentials: AES-256-GCM encrypted. Passwords JIM sets on accounts: generated Initial Passwords are produced at the moment they are set and stored nowhere; a static Initial Password and queued Password Synchronisation changes are stored encrypted. Attributes holding credential material (such as `unicodePwd`, `userPassword`, and an attribute named `password` on any Connector) cannot be imported, managed or used in an Attribute Flow, and export evaluation never stages one. API keys scoped for SCIM must expire: 365 days by default, 730 at most. The SCIM 2.0 Service Provider refuses a pushed password and stores none. The PowerShell module keeps its API key, passwords and other credential values out of its debug output |
| IA-8 | Identification and Authentication (Non-Org Users) | JWT Bearer tokens for API access; API keys are sent as bearer tokens too (`Authorization: Bearer`), and no custom key header is accepted |

### SC - System and Communications Protection

| Control | Description | JIM Implementation |
|---------|-------------|-------------------|
| SC-8 | Transmission Confidentiality | JIM serves the portal and REST API over HTTPS, with a certificate the installer creates or the organisation supplies, and its HTTPS-based Connectors (SCIM 2.0 Client, Microsoft Entra ID) and its own identity provider connections use TLS. Connector transport is otherwise the administrator's choice per Connected System, and can be unencrypted: the LDAP Connector's **Use Secure Connection (LDAPS)?** setting defaults to off, and the SQL Connector's encryption can be set to none. Files the File Connector reads and writes are on storage mounted into the container, protected by whatever protects that mount. REST endpoints that accept a password refuse the request unless JIM can confirm the transport is encrypted (a build-time test fails if a new one lacks the guard). A Connected System's **Only send passwords over an encrypted connection** setting governs every password JIM sends to it (Initial Passwords, administrator-set and synchronised). The SCIM 2.0 Client Connector refuses plain HTTP to anything but a loopback address, for both its Base URL and its OAuth Token Endpoint URL (which receives the Client Secret), at configuration validation and again when a client is built; the SCIM 2.0 Service Provider refuses a request over a connection JIM cannot confirm is encrypted, before authentication reads its key; the SQL Connector encrypts by default (TLS for SQL Server and PostgreSQL, Native Network Encryption or TCPS for Oracle Database). JIM's own database connection is TLS-protected and verified (`JIM_DB_SSL_MODE=VerifyFull`) wherever the installer deploys the bundled PostgreSQL, which refuses plaintext connections over the network (`hostnossl ... reject`) and requires TLS 1.2 or later; the server certificate comes from a P-384 certificate authority created for it alone and name-constrained to the database's container names, and the services bind SCRAM authentication to the TLS session (channel binding). For an operator's own PostgreSQL the mode is configurable, every service logs a warning at start when the server's certificate is not verified, and the unset default (`Prefer`) is deprecated in favour of `VerifyFull` in 2.0 (#3240). Key exchange is hybrid post-quantum wherever the other end supports it (#3239): JIM's images run Ubuntu 26.04, whose OpenSSL 3.5 offers `X25519MLKEM768` (ML-KEM-768 from FIPS 203, combined with X25519) first on every TLS connection JIM accepts or makes, falling back to classical groups only for a peer without it, and JIM fixes no cipher suites or groups of its own; the bundled PostgreSQL prefers the hybrid group (`ssl_groups`). The deployment-boot check fails if JIM's HTTPS listener, or any service's connection to the bundled database, stops negotiating it. The LDAP Connector does not chase referrals, so it never opens an unauthenticated connection to a server it was not configured for. **One documented exception to TLS** (#2021): Exchange Remote PowerShell, which JIM uses to make Active Directory objects Exchange recipients, connects over HTTP to `/PowerShell` with Kerberos message encryption (AES-256 with integrity protection, the `HTTP-Kerberos-session-encrypted` WinRM framing) rather than over TLS. This is the connection Microsoft documents and supports: its documentation gives `http://<server>/PowerShell/` as the connection URI because the Kerberos token encrypts the session, and states that modifying the `/PowerShell` virtual directory is unsupported unless Microsoft support advises it. Over HTTPS, a Kerberos session to a newly installed Exchange Server SE did not establish in the AD lab. Safeguards: Kerberos only (no NTLM or Basic); AES encryption types only, set in the `krb5.conf` JIM generates; JIM refuses an unencrypted HTTP session and never falls back to one; HTTPS stays available where a customer's Exchange accepts it. Like Oracle Native Network Encryption in the SQL Connector, this is non-TLS encryption chosen because the target system's supported configuration requires it. |
| SC-17 | Public Key Infrastructure Certificates | Server certificates for LDAPS, SCIM, SQL Server and PostgreSQL connections are always validated (issuer chain, validity period, host name) against the operating system's trust anchors plus the JIM certificate store (Admin > Certificates), which adds trust and never replaces it. Whether a certificate in a chain is one the store holds is decided by comparing the whole certificate, never the SHA-1 thumbprint, whose collision resistance is broken (`CertificateIdentity`, #3241); thumbprints remain identifiers for display and lookup, and the confirmation step when trusting a certificate from a failure still identifies the administrator's choice by the SHA-1 thumbprint the REST API carries. **One deprecated exception** (#3241): the SCIM 2.0 Client Connector's `Skip Validation (Insecure)` Certificate Validation option accepts any certificate the service provider presents. It is off by default, recorded on the Connected System (and so in its configuration change history), warned about on every save across the portal, REST API and PowerShell and logged as a warning on every connection, and is removed in JIM 2.0. JIM's connection to its own database, at `VerifyFull`, validates the issuer chain against the configured root (or the operating system's trust anchors) and the host name. An Oracle Database TCPS connection checks the certificate names the host JIM connects to, and trusts a root from the JIM certificate store through a wallet written for that connection alone. Sign-in reaches the identity provider the same way: a chain the operating system trusts, or one a certificate trusted for sign-in vouches for, never with a host name mismatch waived; each Trusted Certificate is trusted for Connectors, for sign-in, or both. A refused certificate is shown to the administrator, and trusting it from that failure re-reads it from the server and confirms it is unchanged before adding it |
| SC-12 | Cryptographic Key Management | Secrets at rest are encrypted under keys ASP.NET Core Data Protection manages, configured once in `DataProtectionHelper` and shared by all three services through the key directory (`JIM_ENCRYPTION_KEY_PATH`, by default the `jim-keys-volume` volume at `/data/keys`); keys never leave it and are not stored in the database. **Keys do not rotate automatically**: each key encrypts new values for ten years (`DataProtectionHelper.KeyLifetime`), after which Data Protection creates a new one and keeps every expired key to decrypt what it encrypted (#3241). This is longer than NIST SP 800-57's suggested originator-usage period for a symmetric data-encryption key, accepted because the key set is local, backed up with the database as a pair, and never exposed through any API. Keys are not encrypted at rest themselves (an air-gapped product has no external key-management service to wrap them with), so the key volume is as sensitive as the database, as the backup guidance states |
| SC-13 | Cryptographic Protection | Secrets at rest: AES-256-GCM (FIPS 197 with SP 800-38D), authenticated encryption whose GCM tag provides integrity, so no separate MAC is applied. API keys: 256 bits from `RandomNumberGenerator`, stored only as SHA-384 hashes, prefixed `sha384$` so the algorithm can change without reissuing keys (#3243); an unprefixed SHA-256 hash from an earlier version is still accepted and rewritten as SHA-384 when the key is next used. Configuration change history records a secret's change as an HMAC-SHA-256 of it, never the value. Microsoft Entra ID client assertions are signed with PS256 and carry a SHA-256 certificate thumbprint (`x5t#S256`). SHA-256 also serves as a content hash for import change detection and SCIM unique-value checks. In transit, the TLS library negotiates algorithms (see SC-8); JIM fixes none of its own. SHA-1 is used only for certificate thumbprints shown as identifiers, never for a trust decision (see SC-17). **FIPS 140-3** (#256): JIM's services perform no cryptography of their own; .NET passes every operation to OpenSSL, so validation is a property of the OpenSSL module JIM runs against. Every image carries the OpenSSL FIPS Provider 3.5.9 (CMVP certificate #5586, ML-KEM and ML-DSA approved), built from the SHA-256-pinned source with `enable-fips` under OpenSSL's 3.5 core library, pinned separately and at the provider's version or later (3.5.10), in `/opt/jim-openssl` (Ubuntu's 3.5.5 core is older than the provider, which a validated provider cannot run under). `JIM_FIPS_MODE=true` is a strict switch: the image entrypoint runs `openssl fipsinstall -pedantic` at every container start (the module's self-tests, on each platform as the security policy requires, with the resulting integrity MAC compared against the MAC recorded at image build so a module changed after the build is refused) and loads only the FIPS and base providers with `default_properties = fips=yes`; each service then reads its own OpenSSL state and refuses to start (exit 78) unless the FIPS provider is active at 3.5.9, the default provider is absent and FIPS properties are the default. The mode is reported per service on the heartbeat, `GET /api/v1/system/health`, `Get-JIMServiceHealth` and the portal. Stated limits: Ubuntu 26.04 is not among the certificate's tested operational environments (the security policy sets no operational environment restrictions for approved mode); entropy comes from the Linux kernel through OpenSSL's seed source, and the certificate carries the caveat that the module gives no assurance of the minimum strength of generated keys. With the switch off, Ubuntu's OpenSSL runs in its default mode, which is not a validated module. The `JIM CI: FIPS mode` workflow (`.github/workflows/fips-mode.yml`, non-required) starts the shipped images with `JIM_FIPS_MODE=true` on every push to `main`, and on pull requests that change what the check is built from, and checks the provider and its version in each container, each service's own report of FIPS mode, start-up on empty volumes, sign-in, API keys and the encryption of stored secrets, that no error is logged, and that a module changed since the build or a configuration that also loads the default provider makes a service refuse to start. Cryptography outside OpenSSL, which FIPS mode does not cover: Kerberos for Exchange Remote PowerShell (the image's Kerberos library uses its own implementation) and Oracle Native Network Encryption (the driver's own; TCPS uses OpenSSL). The LDAP Connector's NTLM Authentication Type (MD4 and HMAC-MD5) performs no cryptography: .NET's LDAP client on Linux refuses it before contacting the directory, JIM refuses to save it, and it is deprecated for removal in JIM 2.0 (#3299). RSA keys under 2,048 bits are refused in FIPS mode |
| SC-28 | Protection of Information at Rest | Credential encryption via Data Protection API. A Connected System's credentials are encrypted by the application layer on every save, whichever surface (portal, REST API, PowerShell) supplied them; any found stored unencrypted are encrypted at startup, and decryption refuses an unencrypted value rather than using it. Queued Password Synchronisation changes are encrypted under a separate Data Protection purpose, so code that can decrypt configuration credentials cannot decrypt a queued password; terminal queue rows are removed by the `History.PasswordEventRetentionPeriod` retention period, which bounds how long JIM holds a password it can no longer use |

### SI - System and Information Integrity

| Control | Description | JIM Implementation |
|---------|-------------|-------------------|
| SI-2 | Flaw Remediation | Vulnerability disclosure policy, dependency scanning |
| SI-3 | Malicious Code Protection | Every production container image built and scanned (Trivy) on every push/PR with results in GitHub code scanning; dependency vulnerability checks via Dependabot |
| SI-7 | Software Integrity | SHA256 checksums on releases, signed commits |
| SI-10 | Information Input Validation | Input validation at all API boundaries, DTO annotations. Expressions refuse .NET reflection (`GetType()`, `typeof` and anything reached through them) when saved as well as when run, so no expression can hold a type, assembly or method (see [`EXPRESSION_SECURITY.md`](EXPRESSION_SECURITY.md)) |

### SA - System and Services Acquisition

| Control | Description | JIM Implementation |
|---------|-------------|-------------------|
| SA-11 | Developer Testing and Evaluation | Mandatory build/test before commit, security test requirements. **Implemented for Active Directory**: a release is refused unless the tagged commit has a green `jim-ad-lab` commit status (the Hyper-V Active Directory lab, run nightly and on demand), enforced by the `/release` skill and by the `release-gates` job in `release.yml` with no override (the `JIM_AD_LAB_GATE_ENFORCED` repository variable is on). **Implemented for the integration suite**: a release is also refused unless the tagged commit has a green `jim-pre-release` commit status (the full pre-release integration suite against every container directory type, started automatically when the release pull request merges), enforced by the `/release` skill and the `release-gates` job in `release.yml` with no override (the `JIM_PRE_RELEASE_GATE_ENFORCED` repository variable is on) (#518). **Implemented for installs and upgrades**: a release is also refused unless the tagged commit has a green `jim-deploy-lab` commit status (the deployment lab: the release bundle installed, upgraded and rolled back on fresh air-gapped VMs across Docker, Podman, Ubuntu and AlmaLinux with SELinux enforcing, run nightly and when the release pull request merges), enforced the same way (the `JIM_DEPLOY_LAB_GATE_ENFORCED` repository variable is on) (#1876). **Implemented for single sign-on**: a release is also refused unless the tagged commit has a green `jim-ad-lab-adfs` commit status (the same Active Directory lab run signing people in to JIM through a real AD FS server, posted apart from `jim-ad-lab`), enforced the same way (the `JIM_AD_LAB_ADFS_GATE_ENFORCED` repository variable is on) (#2441). **Deferred**: attaching the gates' results to the release artefacts; each gate's commit status (state, counts, run link) stays on the tagged commit, which is the evidence until an audit asks for more (#518). |
| SA-15 | Development Process | Secure SDLC documented in CLAUDE.md |
| SA-22 | Unsupported System Components | Dependency management, outdated package monitoring |

---

## CISA Secure by Design Principles Mapping

| CISA Principle | JIM Alignment | Status |
|----------------|---------------|--------|
| Take ownership of customer security outcomes | Secure defaults, encryption by default, SSO mandatory | Aligned |
| Embrace radical transparency and accountability | SECURITY.md, vulnerability disclosure, CVE publishing via GitHub Security Advisories | Aligned |
| Build organisational structure so secure by design is a top priority | Security requirements in CLAUDE.md take precedence over velocity | Aligned |
| Eliminate default passwords | No default credentials; SSO/OIDC required | Aligned |
| Conduct field testing | Integration testing framework with real Connected Systems | Aligned |
| Drive adoption of MFA | OIDC with PKCE (MFA delegated to identity provider) | Aligned |
| Reduce attack surface | Minimal container images, no unnecessary services, air-gapped support | Aligned |
| Evidence of intrusion detection | Activity logging, RPEI error tracking, structured logging | Aligned |

---

## ASD Essential Eight Mapping (Australia)

| Essential Eight Control | JIM Application-Level Alignment | Status |
|-------------------------|--------------------------------|--------|
| Application Control | Not directly applicable (infrastructure control) | N/A |
| Patch Applications | Dependency management, vulnerability scanning | Aligned |
| Configure Microsoft Office Macro Settings | Not applicable | N/A |
| User Application Hardening | Content Security Policy (connections, WebSockets included, to JIM's own origin only, so script injected into the portal cannot send data to another host; the API reference page alone may also reach the identity provider's token endpoint, for its Try It sign-in), MIME-sniffing protection (`X-Content-Type-Options`), clickjacking denial (`X-Frame-Options` + `frame-ancestors`), Referrer-Policy, Permissions-Policy | Aligned |
| Restrict Administrative Privileges | RBAC, claims-based authorisation, least privilege | Aligned |
| Patch Operating Systems | Docker base image updates, .NET runtime updates | Aligned |
| Multi-Factor Authentication | SSO/OIDC with PKCE (MFA via identity provider) | Aligned |
| Regular Backups | Database backup guidance in deployment docs | Aligned |

---

## Cyber Essentials (UK) Mapping

| CE Control | JIM Alignment | Status |
|------------|---------------|--------|
| Firewalls | Deployment guidance recommends network isolation | Aligned |
| Secure Configuration | Secure defaults, no unnecessary services | Aligned |
| User Access Control | SSO/OIDC, RBAC, API key authentication | Aligned |
| Malware Protection | Container scanning, dependency vulnerability checks | Aligned |
| Patch Management | Dependency updates, .NET runtime updates | Aligned |

---

## NHS DSPT v8 (UK Healthcare) Mapping

| DSPT Assertion | JIM Alignment | Status |
|----------------|---------------|--------|
| 4.5.6 - Identity federation support | SSO/OIDC with any compliant identity provider (including NHS CIS, NHSmail) | Aligned |
| 4.5.6 - MFA support | OIDC with PKCE (MFA delegated to identity provider) | Aligned |
| Incident notification | Aligned - configurable incident response SLAs to meet sector requirements | Aligned |
| Software Security Code of Practice | Mapped above - 14 principles aligned | Aligned |
| Audit logging | Activity logging for all operations | Aligned |

---

## NIS2 Directive (EU) Mapping

| NIS2 Requirement | JIM Alignment | Status |
|------------------|---------------|--------|
| Risk analysis and information system security | Threat modelling, secure development practices | Aligned |
| Incident handling | SECURITY.md vulnerability disclosure, activity logging | Aligned |
| Business continuity and crisis management | Air-gapped deployment, idempotent sync operations | Aligned |
| Supply chain security | Dependency management, SBOM, vulnerability scanning | Aligned |
| Security in network and information systems acquisition | Secure SDLC, security testing requirements | Aligned |
| Policies and procedures for cryptography and encryption | AES-256-GCM, TLS, NIST-approved algorithms | Aligned |
| Use of MFA or continuous authentication | SSO/OIDC with PKCE | Aligned |

---

## GDPR / UK Data Protection Act 2018 Mapping

| Requirement | JIM Alignment | Status |
|-------------|---------------|--------|
| Data protection by design (Article 25) | Encryption at rest, access controls, audit logging | Aligned |
| Data protection by default (Article 25) | Secure defaults, minimal data exposure; credential attributes cannot be imported or flowed, the SCIM journal records attribute names and never values, and each class of history (general, configuration change, security event, password) has its own retention period | Aligned |
| Security of processing (Article 32) | AES-256-GCM encryption, access controls, pseudonymisation support | Aligned |
| Records of processing activities (Article 30) | Activity logging, sync operation audit trail; every change a SCIM client pushes is journalled with who sent it and from where, and linked from the Connected System Object change it caused | Aligned |
| Data portability (Article 20) | API access to metaverse data, export capabilities | Aligned |

---

## OWASP Top 10:2025 Assessment

A full assessment against the OWASP Top 10:2025 is documented in [`engineering/plans/done/OWASP_TOP_10_ASSESSMENT.md`](plans/done/OWASP_TOP_10_ASSESSMENT.md) (first published 2026-04-09). The DynamicExpresso expression evaluation review (A03/A05 gap 5) is documented separately in [`engineering/EXPRESSION_SECURITY.md`](EXPRESSION_SECURITY.md).

**Overall result:** Strong. The fundamentals (authentication, access control, cryptography, injection prevention, exception handling) are solid and well-implemented. Five gaps were identified; none represent critical vulnerabilities, but all are tracked for remediation to maintain the security posture expected by JIM's target deployment environments.

| Category | Rating | Gaps |
|----------|--------|------|
| A01:2025 - Broken Access Control | Strong | None |
| A02:2025 - Security Misconfiguration | Strong | None (rate limiting and defence-in-depth response headers, including CSP, both remediated) |
| A03:2025 - Software Supply Chain Failures | Strong | None (transitive NuGet pinning implemented, see [`DEPENDENCY_PINNING.md`](DEPENDENCY_PINNING.md); DynamicExpresso review complete, see [`EXPRESSION_SECURITY.md`](EXPRESSION_SECURITY.md)) |
| A04:2025 - Cryptographic Failures | Strong | None |
| A05:2025 - Injection | Strong | None |
| A06:2025 - Insecure Design | Strong | None |
| A07:2025 - Identification and Authentication Failures | Strong | None |
| A08:2025 - Software and Data Integrity Failures | Strong | Covered by supply chain hardening (see below) |
| A09:2025 - Security Logging and Monitoring Failures | Strong | None (authentication events audited via the Activity system with aggregation and dedicated retention; see assessment document) |
| A10:2025 - Server-Side Request Forgery | Strong | None |

See the assessment document for the full evidence table and remediation plan.

### Supply Chain Hardening (A03 / A08)

As of JIM v0.10.0 the following supply chain controls are in place:

- **Docker base images digest-pinned**: all `FROM` lines in `src/JIM.Web/Dockerfile`, `src/JIM.Worker/Dockerfile`, and `src/JIM.Scheduler/Dockerfile` pin `image:tag@sha256:<digest>`. Enforced by the CI `discover-base-images` job; the `scan-images` job then builds and scans each production image. Updates are driven by Dependabot.
- **NuGet transitive dependencies locked**: every project carries a `packages.lock.json`; `RestoreLockedMode` is enforced whenever `CI=true`, so CI, the release workflow, and production container image builds can never silently resolve a different transitive dependency graph. Dependabot NuGet PRs get their lock files regenerated automatically by the `regenerate-nuget-lock-files` workflow, since Dependabot itself does not reliably update them. See [`DEPENDENCY_PINNING.md`](DEPENDENCY_PINNING.md) for the full policy across every pinned layer.
- **GitHub Actions pinned by SHA**: every reusable action referenced from `.github/workflows/` is pinned to a commit SHA rather than a mutable tag. Dependabot raises digest/SHA bumps on a weekly cadence.
- **Main branch protection**: all changes to `main` must land via pull request with required status checks (build, test, CodeQL, digest-pinning enforcement, container image scan, automated baseline review). Direct pushes and force-pushes are blocked.
- **Signed commits**: contributors cannot commit without signing; the pre-commit hook enforces this locally and the branch protection ruleset's `required_signatures` rule enforces it server-side.

---

## References

- [NCSC Secure Development and Deployment Guidance](https://www.ncsc.gov.uk/collection/developers-collection)
- [UK Software Security Code of Practice](https://www.gov.uk/government/publications/software-security-code-of-practice)
- [CISA Secure by Design](https://www.cisa.gov/resources-tools/resources/secure-by-design)
- [OWASP Application Security Verification Standard](https://owasp.org/www-project-application-security-verification-standard/)
- [OWASP Top 10:2025](https://owasp.org/Top10/2025/)
- [NIST SP 800-53 Rev 5](https://csrc.nist.gov/publications/detail/sp/800-53/rev-5/final)
- [NIST Cybersecurity Framework 2.0](https://www.nist.gov/cyberframework)
- [ASD Essential Eight](https://www.cyber.gov.au/resources-business-and-government/essential-cyber-security/essential-eight)
- [NIS2 Directive](https://digital-strategy.ec.europa.eu/en/policies/nis2-directive)
- [UK Cyber Essentials](https://www.ncsc.gov.uk/cyberessentials/overview)
- [NHS DSPT](https://www.dsptoolkit.nhs.uk/)
- [NZISM](https://nzism.gcsb.govt.nz/ism-document)
