# Junctional Identity Manager (JIM)

<p align="center">
  <img src="https://junctional.io/assets/jim-logo.png" alt="JIM" width="400"/>
</p>

[![CI](https://github.com/TetronIO/JIM/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/TetronIO/JIM/actions/workflows/ci.yml)&nbsp;
[![.NET 10.0](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)&nbsp;
[![PostgreSQL](https://img.shields.io/badge/PostgreSQL-18-336791)](https://www.postgresql.org/)&nbsp;
[![PowerShell Gallery](https://img.shields.io/powershellgallery/v/JIM?label=PSGallery&color=blue)](https://www.powershellgallery.com/packages/JIM/)&nbsp;
[![License](https://img.shields.io/badge/License-Source_Available-orange)](https://junctional.io/license)&nbsp;
[![Documentation](https://img.shields.io/badge/Docs-docs.junctional.io-green)](https://docs.junctional.io/)&nbsp;
[![Open in GitHub Codespaces](https://img.shields.io/badge/Open_in-Codespaces-black?logo=github)](https://codespaces.new/TetronIO/JIM?devcontainer_path=.devcontainer/devcontainer.json)

JIM is a modern Identity Management system designed for organisations with complex identity synchronisation requirements. It is self-hosted, container-deployable, and works in both connected and air-gapped networks. Features include:

- [Microsoft Entra ID](https://docs.junctional.io/connectors/jim-graph-connector/): synchronise users and groups with an Entra ID tenant through Microsoft Graph, passwords included, with no agent to install; one command, `Register-JIMEntraIdConnector`, sets up the app registration, its permissions and certificate, and in a hybrid tenant export rules leave objects Active Directory owns alone
- Hub-and-spoke architecture using a central metaverse for identity correlation
- Bidirectional synchronisation of Users, Groups, Workloads and custom object types
- [Attribute Priority](https://docs.junctional.io/concepts/attribute-priority/): deterministic precedence when multiple systems contribute the same attribute
- Extensible Metaverse schema: create your own Object Types and Attributes, with SCIM 2.0 and LDAP Standard Mappings on the built-ins
- Multi-directory LDAP support: AD DS, OpenLDAP, 389 Directory Server, and RFC 4512-compliant ones
- [Exchange recipient provisioning](https://docs.junctional.io/connectors/jim-ldap-connector-exchange/): the LDAP Connector creates on-premises mailboxes, mail users, mail contacts and mail-enabled groups that an export Synchronisation Rule declares, retrying while Exchange is unreachable
- Built-in scheduler that supports parallel operations
- Validated at 1,000,000-user scale, with very large groups handled comfortably: 60,000 groups synchronised between two directories, two of them holding all 1,000,000 users, one holding 800,000 and 19 holding more than 100,000
- Transform data using expressions with extensive built-in functions for common identity operations
- Built-in LDAP, File, SQL (Microsoft SQL Server, Oracle Database), SCIM 2.0 Client and [Microsoft Entra ID](https://docs.junctional.io/connectors/jim-graph-connector/) connectors, plus a [SCIM 2.0 Service Provider Connector](https://docs.junctional.io/connectors/jim-scim-service-provider-connector/) that lets identity providers push Users and Groups to JIM (more coming)
- [Generated Values](https://docs.junctional.io/configuration/generated-values/): unique account names, employee numbers and badge codes, checked against the target systems before they are issued and never reissued to someone new
- [Passwords](https://docs.junctional.io/concepts/passwords/): initial passwords for newly provisioned objects, on-demand password setting, and Password Synchronisation to every configured Connected System, queued, encrypted at rest and retried
- Preview before you commit: a [Configuration Change Preview](https://docs.junctional.io/configuration/configuration-changes/) shows which objects a proposed edit would affect, and [Sync Preview](https://docs.junctional.io/configuration/sync-preview/) shows what synchronising one object would do, changing nothing
- [Run Profile Safeguards](https://docs.junctional.io/configuration/run-profiles/#safeguards): cap how many creates, updates, deletes and detected deletions a single run may attempt, so one bad filter cannot become a mass change
- [Service Health](https://docs.junctional.io/configuration/operations/#service-health): see at a glance whether the Worker and Scheduler are alive, what each is doing, and whether JIM is running short of memory, before it fails
- Explain any outcome: the [Inspect view](https://docs.junctional.io/configuration/metaverse-objects/#where-a-value-comes-from) shows where each Metaverse Object value came from and why it won, the [Causality Explorer](https://docs.junctional.io/configuration/causality/) follows a change across objects and runs, and [Object Changes](https://docs.junctional.io/configuration/object-changes/) searches every change by attribute and value
- Test configuration before it runs: try Attribute Flows, Scoping Criteria, Object Matching Rules and Generated Values against sample values or real objects, and save [configuration test cases](https://docs.junctional.io/configuration/configuration-tests/) that catch a breaking change when you save
- Modern Web Portal and REST API with interactive Scalar [API reference](https://docs.junctional.io/api/reference/)
- PowerShell automation for Identity as Code (IDaC) - deploy JIM instances in minutes, not months
- Real-time activity monitoring, pushed from the database rather than polled
- [Pause Synchronisation](https://docs.junctional.io/configuration/pausing-synchronisation/) for the whole of JIM while you make a change, then resume
- [Configuration Change History](https://docs.junctional.io/configuration/activities/#configuration-change-history): versioned who/what/when audit across all configuration types
- [Single Sign-On (SSO)](https://docs.junctional.io/administration/sso-setup/) using OpenID Connect, with one-command registration for AD FS, Keycloak and Entra ID, and identity providers whose certificates come from your own certificate authority
- [FIPS mode](https://docs.junctional.io/administration/cryptography/#fips-140-3): every service's cryptography in a FIPS 140-3 validated module, and hybrid post-quantum key exchange offered first on every TLS connection JIM accepts or makes
- The portal in [English, French and German](https://docs.junctional.io/administration/portal-language/), following each browser's preferred language
- Dark/Light mode

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://junctional.io/assets/screenshots/homepage-dark.png">
  <img alt="A screenshot of JIM running" title="JIM Screenshot" src="https://junctional.io/assets/screenshots/homepage-light.png">
</picture>

<p align="center">
  <strong>📖 <a href="https://docs.junctional.io/">Read the full documentation</a></strong>
  <br>
  <sub>Getting started guides, architecture deep-dives, API reference, and PowerShell automation</sub>
</p>

## What Makes JIM Different

Enterprise identity synchronisation typically requires cloud connectivity, complex infrastructure, or expensive licensing. JIM takes a different approach; it deploys as a single container stack on Docker or Podman, runs entirely on-premises, and works in air-gapped networks with no external dependencies. Source-available code means you can inspect, audit, and verify everything JIM does with your identity data.

JIM is designed to solve both enterprise-scale identity management and micro-deployment challenges for edge-sync scenarios.

![Air-gapped deployment](https://img.shields.io/badge/%E2%9C%93-Air--gapped_deployment-2ea44f?style=for-the-badge)&nbsp;
![Container-native](https://img.shields.io/badge/%E2%9C%93-Container--native-2ea44f?style=for-the-badge)&nbsp;
![Source available](https://img.shields.io/badge/%E2%9C%93-Source_available-2ea44f?style=for-the-badge)&nbsp;
![SSO with any OIDC provider](https://img.shields.io/badge/%E2%9C%93-SSO_with_any_OIDC_provider-2ea44f?style=for-the-badge)&nbsp;
![Full REST API](https://img.shields.io/badge/%E2%9C%93-Full_REST_API-2ea44f?style=for-the-badge)&nbsp;
![PowerShell automation](https://img.shields.io/badge/%E2%9C%93-PowerShell_automation-2ea44f?style=for-the-badge)&nbsp;
![Deploy in minutes](https://img.shields.io/badge/%E2%9C%93-Deploy_in_minutes-2ea44f?style=for-the-badge)&nbsp;
![Enterprise scale](https://img.shields.io/badge/%E2%9C%93-Enterprise_scale-2ea44f?style=for-the-badge)&nbsp;
![Micro deployments for edge sync](https://img.shields.io/badge/%E2%9C%93-Micro_deployments_for_edge_sync-2ea44f?style=for-the-badge)

## Scenarios
JIM supports common Identity Governance & Administration (IGA) scenarios:

- **Joiner/Mover/Leaver (JML) Automation** - Synchronise users from HR systems to directories, dbs, etc.
- **Attribute Writeback** - Keep HR systems current by writing back IT attributes (e.g., emails, phone numbers)
- **Domain Consolidation** - Prepare for cloud migration, simplification, or organisational mergers
- **Domain Migration** - Support divestitures and system decommissioning
- **Identity Correlation** - Bring together user and entitlement data from disparate business applications

## Benefits
Why choose JIM?

- **Modern Architecture** - Container-native design with no legacy infrastructure requirements
- **Secure by Default** - SSO via OpenID Connect, no shared service accounts needed
- **Air-Gapped Ready** - Fully functional without internet connectivity for sensitive environments
- **Source Available** - Transparent, auditable code you can inspect and verify
- **Actively Developed** - Built by identity management practitioners with decades of real-world experience

## Architecture
JIM is a container-based distributed application implementing the metaverse pattern for centralised identity governance.

<a href=".github/diagrams/system-context-dark.svg">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset=".github/diagrams/system-context-dark.svg">
    <img alt="JIM System Context" src=".github/diagrams/system-context-light.svg">
  </picture>
</a>

**Components:**
- **JIM.Web** - A website with integrated REST API, built using [ASP.NET](https://asp.net/) Blazor Server. The API is available at `/api/`, with interactive [Scalar](https://scalar.com/) API documentation at `/api/reference`. It also serves the SCIM 2.0 endpoint at `/scim/v2/` that identity providers push Users and Groups to.
- **JIM.Scheduler** - A background service that triggers synchronisation runs using cron or interval-based schedules, with multi-step sequential and parallel execution
- **JIM.Worker** - A background service that processes import, sync, and export tasks with crash recovery and parallel execution support, delivers queued passwords, and stops its work before it runs out of memory, recording why
- **JIM.PowerShell** - A cross-platform PowerShell module (Windows, macOS, Linux) for full configuration and automation of JIM, enabling Identity as Code (IDaC)
- A database - PostgreSQL

<a href=".github/diagrams/containers-dark.svg">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset=".github/diagrams/containers-dark.svg">
    <img alt="JIM Containers" src=".github/diagrams/containers-light.svg">
  </picture>
</a>

For detailed architecture diagrams (Component level), see the [Architecture](https://docs.junctional.io/concepts/architecture/) documentation.

## Quick Start

### Deploy

The fastest way to get JIM running:

```bash
curl -fsSL https://junctional.io/get | sudo bash
```

This downloads everything you need, walks you through configuration, including JIM's HTTPS certificate, and starts JIM. For manual setup, air-gapped deployment, and production hardening, see the [Getting Started](https://docs.junctional.io/getting-started/) guide.

### Develop

[![Open in GitHub Codespaces](https://github.com/codespaces/badge.svg)](https://codespaces.new/TetronIO/JIM?devcontainer_path=.devcontainer/devcontainer.json)

The devcontainer includes everything pre-configured; .NET 10.0, PostgreSQL, Keycloak IdP with test users, shell aliases, and VS Code extensions. Or clone locally and open with the [Dev Containers](https://marketplace.visualstudio.com/items?itemName=ms-vscode-remote.remote-containers) extension. See the [Developer Guide](engineering/developer/README.md) for details.

> **Codespaces, one-time setup:** JIM requires verified-signed commits. Before you create your codespace, enable **GPG verification** once at [github.com/settings/codespaces](https://github.com/settings/codespaces) (set it to all repositories). GitHub then signs and verifies every commit you make in any codespace automatically, with no keys to manage. Enabling it after a codespace is already running needs a stop/restart to take effect, so do it first.

### Automate

```powershell
Install-Module -Name JIM
Connect-JIM -Url "https://jim.example.com"
```

JIM includes a cross-platform [PowerShell module](https://docs.junctional.io/powershell/) for scripting, automation, and Identity as Code (IDaC).

## State of Development
JIM v1.0, Identity Lifecycle Complete, is JIM's first stable release. The core identity lifecycle is fully functional:

- **Import** identities from source systems (LDAP directories, Microsoft Entra ID, SQL databases, SCIM 2.0 services, CSV files), or receive them from identity providers over SCIM 2.0
- **Sync** to reconcile identities in the central metaverse
- **Export** changes to target systems with Pending Export management
- **Schedule** automated synchronisation using cron or interval-based triggers

For what comes after v1.0, see the [Roadmap](https://docs.junctional.io/reference/roadmap/).

## Community & Support

JIM is built in the open and we'd love to hear from people running it, evaluating it, or thinking about it. The best place to engage with us and other users is [GitHub Discussions](https://github.com/TetronIO/JIM/discussions).

- **Questions and setup help:** Open a thread in the [Q&A](https://github.com/TetronIO/JIM/discussions/categories/q-a) category. Search existing threads first; if your question is already there, add to it rather than starting a new one.
- **Feature ideas and suggestions:** Post in the [Ideas](https://github.com/TetronIO/JIM/discussions/categories/ideas) category. Upvotes on existing ideas genuinely inform roadmap prioritisation, so prefer adding signal to a duplicate over creating a new thread.
- **Bug reports:** Open a [GitHub Issue](https://github.com/TetronIO/JIM/issues). If it turns out to be a usage question, we may convert it to a Discussion.
- **Security vulnerabilities:** Follow the responsible disclosure process in [SECURITY.md](.github/SECURITY.md); please do not report security issues in public Issues or Discussions.

## Licensing
JIM uses a Source-Available model where it is free to use in non-production scenarios, but requires a commercial license for use in production scenarios. [﻿Full details can be found here](https://junctional.io/license).

Third-party components shipped inside the images carry their own licences; see [third-party-notices](third-party-notices/README.md).

## More Information
- **Product site:** [junctional.io](https://junctional.io)
- **Documentation:** [docs.junctional.io](https://docs.junctional.io/)
- **Discussions:** [github.com/TetronIO/JIM/discussions](https://github.com/TetronIO/JIM/discussions)

