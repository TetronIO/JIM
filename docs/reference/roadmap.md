---
title: Product Roadmap
description: "What JIM v1.0, Identity Lifecycle Complete, delivers, the milestones after it, and where to follow their progress."
type: reference
audience: evaluator
---

# Product Roadmap

JIM **v1.0, Identity Lifecycle Complete**, is JIM's first stable release. The core identity lifecycle (Import, Sync, Export and Schedule) is fully functional, and the platform is hardened for production with bounded-memory pipelines validated at 1,000,000-user scale (1,000,000 users and 60,000 groups synchronised cross-domain across two directories, with groups of up to 1,000,000 members), an OWASP Top 10:2025 assessment, supply chain hardening, and integration test coverage across its synchronisation scenarios. The roadmap below outlines what v1.0 delivers and the milestones after it.

```jim-diagram
archetype: flow
title: Where JIM is, and the milestones ahead
desc: "Pre-release stabilisation is complete, and v1.0, Identity Lifecycle Complete, the first stable release, has shipped: the core identity lifecycle of Import, Sync, Export and Schedule works, and the platform is hardened for production. The milestones ahead, in order, are v1.x, Connector Ecosystem, which expands the systems JIM connects to out of the box; and v2.0, IGA Foundation, so identities can be managed directly in JIM. The roadmap gives no dates."
steps:
- {id: pre, label: Pre-release stabilisation, sub: complete}
- {id: v1, label: v1.0, sub: Identity Lifecycle Complete, note: released}
- {id: v1x, label: v1.x, sub: Connector Ecosystem, note: more systems out of the box}
- {id: v2, label: v2.0, sub: IGA Foundation, note: manage identities in JIM}
```

For the latest status and issue tracking, see the public [JIM Roadmap project board](https://github.com/orgs/TetronIO/projects/1).

---

## :material-flag-checkered: v1.0: Identity Lifecycle Complete

Released. The first stable release: a production-ready identity lifecycle platform.

- Import, synchronisation, export and scheduling, with Schedule steps that run in sequence or in parallel and a per-step choice of what happens when one fails
- Expression engine enhancements: a wider function library, an editor that suggests functions and attributes as you type, checks when you save, and testers for every expression, Scoping Criterion and Object Matching Rule
- REST API coverage for administrative operations, with PowerShell module parity

---

## :material-puzzle-outline: v1.x: Connector Ecosystem

Expanding the range of systems JIM can connect to out of the box. The JIM SCIM 2.0 Client Connector, the JIM SQL Connector (Microsoft SQL Server, Oracle Database and PostgreSQL), the JIM SCIM 2.0 Service Provider Connector and the JIM Microsoft Entra ID Connector have already shipped; they are listed here for continuity.

| Connector | Description | Status |
|---|---|---|
| [JIM SCIM 2.0 Client Connector](../connectors/jim-scim-connector.md) | Any SCIM 2.0 service provider (RFC 7643/7644) | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Yes" } Available |
| [JIM SQL Connector](../connectors/jim-sql-connector.md) | Microsoft SQL Server, Oracle Database and PostgreSQL | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Yes" } Available |
| [JIM SCIM 2.0 Service Provider Connector](../connectors/jim-scim-service-provider-connector.md) | Identity providers and other SCIM 2.0 clients push Users and Groups to JIM | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Yes" } Available |
| [JIM Microsoft Entra ID Connector](../connectors/jim-graph-connector.md) | Microsoft Entra ID users and groups, through Microsoft Graph | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Yes" } Available |
| JIM SQL Connector: MySQL and MariaDB | The same connector, extended to two further engines | Planned |
| JIM PowerShell Connector | PowerShell Core scripts | Planned |
| JIM REST Connector | REST API web services | Planned |

Each connector follows JIM's established connector architecture, supporting schema discovery, full and delta import, and export with the same reliability guarantees as the built-in connectors.

### Post-quantum readiness

JIM's cryptography is listed, with its quantum status, on [Cryptography](../administration/cryptography.md). The remaining work depends partly on what browsers, identity providers and signing services support, so it carries no dates.

| Item | Description | Status |
|---|---|---|
| Hybrid post-quantum key exchange | `X25519MLKEM768` offered first on every TLS connection JIM accepts or makes | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Yes" } Available |
| ML-DSA certificate authorities | Servers JIM connects to can chain to an ML-DSA certificate authority in JIM's certificate store | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Yes" } Available |
| ML-DSA-signed tokens | Sign-in and REST API tokens signed by an identity provider with ML-DSA | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Yes" } Available |
| SHA-256 certificate fingerprints | A SHA-256 fingerprint shown and accepted beside each certificate's SHA-1 thumbprint | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Yes" } Available |
| Replaceable algorithms | API key hashing, Connectors and token validation can move to a different algorithm without invalidating existing API keys or breaking sign-in | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Yes" } Available |
| FIPS 140-3 validated cryptography | With `JIM_FIPS_MODE=true`, every service runs its cryptography in the validated OpenSSL FIPS Provider, ML-KEM and ML-DSA included; see [FIPS 140-3](../administration/cryptography.md#fips-140-3) | :material-check-circle-outline:{ .jim-yes role="img" aria-label="Yes" } Available |
| An ML-DSA certificate from the installer | The installer's HTTPS certificate signed with ML-DSA | Depends on browsers accepting ML-DSA certificates |
| Post-quantum release signing | Container images signed with a post-quantum algorithm | Depends on the signing service supporting one |

---

## :material-rocket-launch-outline: v2.0: IGA Foundation

Evolves JIM's core IDAM capabilities so identities can be managed directly in JIM, without depending on Source-of-Record systems for everyday changes. The focus is depth in the existing identity surface (Users, Groups, custom types) rather than branching into adjacent domains.

### Entitlement Management

- **Direct group management**<br /> Create, update, and delete groups directly within JIM rather than only synchronising them from Connected Systems.
- **Governance**<br /> Access reviews and attestation, delegated administration, dynamic memberships, time-based memberships, self-service requests, and approval workflows, etc.

### Identity Lifecycle Management

- **Direct user management**<br /> Create, update, and delete users directly within JIM rather than only synchronising them from Connected Systems.
- **Self-service for locally-managed attributes**<br /> Allow users to maintain attributes owned by JIM (photos, pronouns, bios, and similar) rather than relying on upstream systems.
- **Lifecycle Workflows**<br /> Event-driven workflows that automate joiner/mover/leaver processes end-to-end.

### Fine-grained RBAC

- **Custom permission models**<br /> Granular roles and permissions inside JIM itself, so administrators can shape access to JIM's functionality to match their organisation's structure.
