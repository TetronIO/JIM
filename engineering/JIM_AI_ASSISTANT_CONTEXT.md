# JIM - AI Assistant Context Document

> **Purpose**: This document provides context for AI assistants to help with ideation, research, and discussions about JIM (Junctional Identity Manager).
>
> **Repository**: https://github.com/TetronIO/JIM
>
> **Document Version**: 2.9
>
> **Last Updated**: 2027-01-02
>
> **Note**: This is a snapshot. For current implementation details, check the repository or ask the user to provide updated code/docs.

---

## Quick Reference

| Aspect | Detail |
|--------|--------|
| **Product** | JIM - Junctional Identity Manager |
| **Company** | Tetron |
| **Type** | Enterprise Identity Lifecycle Management (ILM) |
| **Stack** | .NET 10.0, EF Core, PostgreSQL, Blazor Server |
| **UI Framework** | MudBlazor (Material Design) |
| **Auth** | OpenID Connect (OIDC) with PKCE |
| **Deployment** | Docker or Podman containers, HTTPS by default, air-gapped capable |
| **License** | Source-available (free non-production, commercial for production) |
| **Status** | Active development, v0.18.0 released |
| **Language** | British English (en-GB) for all text |

---

## 1. What is JIM?

JIM is a self-hosted, on-premises identity management platform that synchronises identity data between Connected Systems through a central "metaverse" hub.

### Core Value Proposition

- **Modern Architecture**: Container-native, no legacy infrastructure
- **Air-Gapped Ready**: Works without internet connectivity
- **Self-Hosted**: Full control, no cloud dependencies
- **Source Available**: Transparent, auditable code

### Target Scenarios

1. **Joiner/Mover/Leaver (JML) Automation** - HR to directory sync
2. **Attribute Writeback** - IT-managed attributes back to HR
3. **Entitlement Management** - Centralised group membership
4. **Domain Consolidation/Migration** - M&A, cloud prep, divestitures
5. **Identity Correlation** - Unified view across disparate systems

---

## 2. Architecture

### The Metaverse Pattern

```
+-------------------+      +----------------+      +-------------------+
|   Source Systems  |      |   Metaverse    |      |   Target Systems  |
|                   |----->|                |----->|                   |
|  - HR System      |      |  - Identity    |      |  - Active Dir     |
|  - Badge System   |      |    Objects     |      |  - ServiceNow     |
+-------------------+      +----------------+      +-------------------+
         |                         |                         |
         v                         v                         v
       IMPORT                     SYNC                    EXPORT
```

**Key Principle**: All identity data flows through the metaverse. Never sync directly between Connected Systems.

### Core Entities

| Entity | Purpose |
|--------|---------|
| **MetaverseObject (MVO)** | Central identity entity (Person, Group, custom types) |
| **ConnectedSystemObject (CSO)** | External system's representation of an identity |
| **SyncRule** | Bidirectional mapping defining data flow |
| **ConnectedSystem** | Configuration for an external system |
| **Connector** | Adapter that communicates with external systems |

### Data Flow Operations

1. **Import** - Pull data from Connected Systems into connector space (CSOs)
2. **Sync** - Apply Synchronisation Rules to project CSO data to/from MVOs
3. **Export** - Push pending changes from connector space to Connected Systems

### Software Components

| Component | Role | Technology |
|-----------|------|------------|
| **JIM.Web** | UI + REST API (at `/api/`) + SCIM 2.0 Service Provider endpoints (at `/scim/v2/{connectedSystemId}`) | Blazor Server |
| **JIM.Worker** | Background task processor; also hosts the Password Delivery Service, and stops its running work before memory is exhausted | .NET Console |
| **JIM.Scheduler** | Scheduled job execution | .NET Console |
| **JIM.Database** | Data persistence | PostgreSQL 18 |
| **JIM.PowerShell** | Automation module | PowerShell 7+ |

### Layer Structure

```
+------------------------------------------+
|  Presentation: JIM.Web (Blazor + API)    |
+------------------------------------------+
|  Application: JIM.Application (Servers)  |
+------------------------------------------+
|  Domain: JIM.Models (Entities, DTOs)     |
+------------------------------------------+
|  Data: JIM.PostgresData (EF Core)        |
+------------------------------------------+
|  Integration: JIM.Connectors (+ JIM.Scim)|
+------------------------------------------+
```

---

## 3. Key Concepts

### Attributes

Properties on MVOs and CSOs with typed values:

| Type | Example |
|------|---------|
| Text | "John Smith" |
| Number | 42 |
| LongNumber | 9223372036854775807 |
| Decimal | 1234.56 |
| DateTime | 2026-01-23T10:30:00Z |
| Boolean | true/false |
| Binary | byte[] |
| Reference | Pointer to another MVO |
| Guid | UUID |

Attributes can be single-valued or multi-valued, except Boolean, which is always single-valued. Dates are held in UTC to the microsecond, and each Connected System date attribute has a Date Resolution (the finest step its system keeps), at which JIM exports and compares it. A Connected System attribute can be declared case-exact; every other identifier ignores case.

### Attribute Flows

Rules defining how attributes map between CSOs and MVOs:

- **Inbound** (Import): CSO attribute → MVO attribute
- **Outbound** (Export): MVO attribute → CSO attribute

Flows can include transformations using expressions. Two further kinds of flow exist:

- **Generated Value**: generates a unique value once (adding a number only if a value is taken, a forward-only sequence, or a random token) and keeps it; retired values are never reissued by default. Before choosing a value JIM can probe the target systems for it, and when a target refuses one as already in use, Collision Remediation corrects it or waits for an administrator's decision.
- **Derived Attribute Flow**: an import flow whose expression reads `mv["..."]` derives one Metaverse attribute from others (Email from Account Name), evaluated in dependency order within one synchronisation; a loop is refused when saved.

Attribute Flows, Generated Values, Scoping Criteria and Object Matching Rules can each be tried against sample or real objects before saving, and saved configuration test cases warn when a change would stop one passing.

### Object Lifecycle

```
+---------------+
|    Joiner     |  New identity appears in source
+-------+-------+
        |
        v
+---------------+
|    Active     |  Identity exists, attributes flow
+-------+-------+
        |
        v
+---------------+
|    Mover      |  Attributes change (dept, title, etc.)
+-------+-------+
        |
        v
+---------------+
|    Leaver     |  Identity removed/disabled in source
+---------------+
```

### Provisioning vs Deprovisioning

- **Provisioning**: Creating accounts in target systems when MVO is created/joined
- **Deprovisioning**: Disabling/deleting accounts when MVO is disconnected/deleted

### Deletion Rules

| Rule | Behaviour |
|------|-----------|
| Manual | Admin must manually delete MVO |
| WhenLastConnectorDisconnected | Delete MVO when no CSOs remain connected |
| WhenAuthoritativeSourceDisconnected | Delete MVO when the authoritative source CSO disconnects |

Grace periods allow time before actual deletion (e.g., 30 days).

---

## 4. Connectors

### Available Connectors

| Connector | Import | Export | Notes |
|-----------|--------|--------|-------|
| **LDAP/Active Directory** | ✓ | ✓ | Full CRUD, includes Samba AD, SSL/TLS, container creation; provisions on-premises Exchange mailboxes, mail users, mail contacts and mail-enabled groups an export Synchronisation Rule declares |
| **OpenLDAP/RFC 4512** | ✓ | ✓ | OpenLDAP, 389 Directory Server, RFC 4512-compliant directories; parallel, paged Full Imports, delta import from OpenLDAP's accesslog or a changelog (389 Directory Server's Retro Changelog, deletions and renames included), partition-scoped imports with a Delta Import watermark per partition |
| **Microsoft Entra ID** | ✓ | ✓ | Users and groups (managers, members, owners) through Microsoft Graph as an app registration, no agent; certificate, federated credential or client secret; `Register-JIMEntraIdConnector` sets up the app registration, permissions, certificate and Connected System; full and delta import; passwords (Initial Password, Set Password, Password Synchronisation); each object's Source of Authority, so export rules can leave objects Active Directory owns alone; exports held for a ten-minute settling window while Entra ID catches up; Disable deprovisioning |
| **File (CSV/Text)** | ✓ | ✓ | Configurable delimiters, multi-valued columns split by the Multi-Value Delimiter, auto-confirm export |
| **SCIM 2.0 Client** | ✓ | ✓ | Any RFC 7643/7644 service provider; last-modified delta import, optional bulk operations, rate-limit aware |
| **SCIM 2.0 Service Provider** (Preview) | ✓ | | Identity providers push Users and Groups to JIM's own SCIM endpoint with a key scoped to one Connected System; JIM keeps what arrives in a SCIM store and imports it on a Schedule (full and delta import), journalling every request |
| **SQL** | ✓ | ✓ | Microsoft SQL Server, Oracle Database and PostgreSQL through managed ADO.NET drivers; one Connected System per database with an Object Types document naming tables/views, anchors, references and related tables; keyset-paged full import; delta import from a change-log table or a watermark column; transactional export with generated-key capture; auto-confirm export |

### Planned Connectors

| Connector | Notes |
|-----------|-------|
| **SQL: MySQL and MariaDB** | Further dialects of the same SQL Connector |
| **PowerShell** | Custom scripts |
| **Web Services/REST** | OAuth2/API key auth |

### Connector Capabilities

Connectors implement capability interfaces:

```csharp
IConnector                    // Base interface
IConnectorImportUsingCalls    // Pull data via API calls
IConnectorImportUsingFiles    // Read from files
IConnectorExportUsingCalls    // Push data via API calls (async with CancellationToken)
IConnectorExportUsingFiles    // Write to files (async with CancellationToken)
IConnectorPasswordManagement  // Set a password over the password channel (LDAP today)
IConnectorPhases              // Declare the sub-phases a run goes through
IConnectorUniquenessProbe     // Ask the target whether a generated value is already in use (LDAP, SCIM, SQL)
```

All four interaction interfaces take a never-null `IConnectorProgress`, which connectors use to move between the sub-phases they declared through `IConnectorPhases`, narrate within a phase ("Querying root DSE...", "Fetching User objects (page 3)...") and report object counts. See `engineering/notes/CONNECTOR_SUB_PHASE_PROGRESS.md`.

Passwords never travel through the Metaverse, Attribute Flow or Pending Exports: a separate password channel (initial passwords for provisioned objects, Password Synchronisation, and administrator Set Password) delivers them through `IConnectorPasswordManagement`, driven by the Password Delivery Service in the Worker.

Connectors also declare capability flags via `IConnectorCapabilities`:
- `SupportsParallelExport`: enables per-system `MaxExportParallelism` setting for parallel batch processing
- LDAP connectors additionally support configurable "Export Concurrency" (1-16) for async LDAP operation pipelining

---

## 5. Synchronisation Rules

Synchronisation Rules define the relationship between Connected Systems and the metaverse.

### Rule Components

| Component | Purpose |
|-----------|---------|
| **Direction** | Inbound (source→MV) or Outbound (MV→target) |
| **Scope** | Filter which CSOs the rule applies to |
| **Join Rules** | How to match CSO to existing MVO |
| **Projection** | What to do when no MVO match (create new) |
| **Attribute Flows** | Which attributes to sync and how |

### Expression Language

Attribute Flows, Generated Values, Object Matching Rules and Scoping Criteria can use expressions. An expression reads the Connected System Object's attributes as `cs["..."]` and the Metaverse Object's as `mv["..."]`:

```
// Simple mapping
cs["employeeId"]

// Concatenation
cs["firstName"] + " " + cs["lastName"]

// Conditional
IIF(Eq(cs["department"], "IT"), "tech-" + cs["username"], cs["username"])

// Functions
Left(cs["employeeId"], 4) + "-" + Right(cs["employeeId"], 4)
Upper(cs["countryCode"])
FormatDate(mv["Hire Date"], "yyyy-MM-dd")
RegexReplace(cs["telephoneNumber"], "[^0-9+]", "")
Where(cs["proxyAddresses"], "starts with", "SMTP:")
```

Expressions read every value of a multi-valued attribute, compare text character by character, read dates in UTC (text only in ISO 8601, or through `ParseDate` with a format), and refuse .NET reflection both when saved and when run. A save is refused for an expression that does not parse, reads the wrong side or an unknown attribute, or returns a type its target can never hold.

### Built-in Functions

| Category | Functions |
|----------|-----------|
| Text | `Trim`, `Upper`, `Lower`, `Capitalise`, `Left`, `Right`, `Substring`, `Length`, `Replace`, `StartsWith`, `EndsWith`, `Contains`, `HasValue`, `IsNullOrEmpty`, `IsNullOrWhitespace` |
| Pattern | `IsMatch`, `RegexReplace`, `RegexExtract` (patterns checked and time-limited) |
| Conditional | `IIF`, `Eq`, `Coalesce` |
| Multi-valued | `Count`, `Min`, `Max`, `Where`, `Join`, `Split` |
| Date | `FormatDate`, `ParseDate`, `Now`, `Today`, `ToFileTime`, `FromFileTime` |
| Conversion | `ToString`, `ToInt`, `ToDecimal` |
| Account control | `EnableUser`, `DisableUser`, `HasBit`, `SetBit`, `ClearBit` |
| Distinguished name | `EscapeDN` |
| Password | `RandomPassword`, `RandomPassphrase` |

The catalogue, with each function's signature, parameters and an example, is available over REST (`/api/v1/synchronisation/expression-functions`) and `Get-JIMExpressionFunction`, and the portal's expression editor suggests functions and attribute names as you type.

---

## 6. API

### Authentication

| Method | Use Case |
|--------|----------|
| **JWT Bearer** | Interactive applications, SSO |
| **API Key** | Automation, CI/CD, scripts |

Both are sent as a bearer token in the `Authorization` header (`Authorization: Bearer <credential>`); an API key is recognised by its `jim_ak_` prefix, and no custom key header is accepted. A key can instead be scoped to one Connected System, for a SCIM 2.0 client pushing to that system's SCIM endpoint: a scoped key carries no roles and opens nothing outside `/scim`, and must expire (365 days by default, 730 at most).

### Key Endpoints (v1)

27 API controllers. Key examples:

| Endpoint | Purpose |
|----------|---------|
| `GET /api/v1/metaverse/objects` | Query MVOs |
| `GET /api/v1/metaverse/object-types` | List/manage MVO types and attributes |
| `GET /api/v1/synchronisation/connected-systems` | List Connected Systems |
| `POST /api/v1/synchronisation/connected-systems/{csId}/run-profiles/{rpId}/execute` | Trigger sync |
| `GET /api/v1/activities` | Monitor operations |
| `GET /api/v1/schedules` | Manage schedules |
| `GET /api/v1/schedule-executions` | Monitor schedule runs |
| `GET /api/v1/health` | Health/readiness/liveness probes |
| `GET /api/v1/certificates` | Manage trusted certificates |
| `GET /api/v1/history/deleted-objects/mvo` | View deleted objects |
| `GET /api/v1/logs` | Unified log viewer (app + PostgreSQL) |
| `GET /api/v1/synchronisation/sync-rules/{id}/matching-rules` | Manage Object Matching Rules |
| `GET /api/v1/password-synchronisation/queue` | Password Synchronisation queue (list, retry, cancel) |
| `GET /api/v1/exchange/queue` | Exchange recipient change queue (list, retry) |
| `GET /api/v1/metaverse/objects/{id}/sync-preview` | Sync Preview: what synchronising an object would do |
| `GET /api/v1/previews/{activityId}` | Configuration Change Preview results |
| `GET /api/v1/features` | Feature flags (list, enable and disable Preview features) |
| `GET /api/v1/synchronisation/expression-functions` | The expression function catalogue |
| `GET /api/v1/generated-values/decisions` | Generated values waiting for a decision (allow the rename, try again) |
| `GET /api/v1/configuration-tests` | Saved configuration test cases |
| `GET /api/v1/synchronisation/connected-systems/{id}/scim/keys` | Scoped SCIM keys for a SCIM 2.0 Service Provider Connected System |

Full interactive Scalar API reference available at `/api/reference` in all environments, including air-gapped deployments. The OpenAPI document is pre-generated at build time and served as a static file at `/api/openapi/v1.json`.

### PowerShell Module

221 cmdlets for automation:

```powershell
# Connect interactively (opens browser for SSO)
Connect-JIM -Url "http://localhost:5200"

# Connect with API key (for automation/scripts)
Connect-JIM -Url "http://localhost:5200" -ApiKey "jim_ak_xxx"

# Query
Get-JIMMetaverseObject -ObjectTypeName User
Get-JIMMetaverseObject -ObjectTypeName User -All  # Auto-paginate all results
Get-JIMConnectedSystem -Name "HR System"

# Execute
Start-JIMRunProfile -ConnectedSystemName "HR System" -RunProfileName "Full Import"
Get-JIMActivity -Status InProgress

# Configure
New-JIMSyncRule -Name "HR Import" -ConnectedSystemName "HR System" -ConnectedSystemObjectTypeId 1 -MetaverseObjectTypeId 1 -Direction Import
New-JIMConnectedSystem -Name "AD" -ConnectorDefinitionId 1
```

---

## 7. Security Model

### Authentication

- **SSO/OIDC Required**: No local accounts
- **PKCE Flow**: Enhanced security for web auth
- **IdP Agnostic**: Works with any OIDC-compliant identity provider; `Register-JIMIdentityProvider` registers JIM with AD FS or Keycloak in one command
- **Internal Certificate Authorities**: an identity provider whose HTTPS certificate comes from the organisation's own certificate authority is trusted through JIM's certificate store; each Trusted Certificate is trusted for Connectors, for sign-in, or both
- **Signing Key Rollover**: a key the identity provider publishes without notice is accepted on first use, and a token signed by a retired key is refused at once
- **API Credentials**: SSO access tokens and API keys are both bearer tokens; SCIM 2.0 clients use keys scoped to one Connected System

### Authorisation

- **Role-Based**: Claims from OIDC mapped to roles
- **Metaverse-Driven**: Roles defined in Metaverse Objects

### Data Protection

- **Credential Encryption**: AES-256-GCM at rest
- **No Credential Flows**: Credential attributes (`unicodePwd`, `userPassword`, `password` and the rest) cannot be imported or exported through an Attribute Flow; passwords travel only through the password channel, and a password pushed over SCIM is refused
- **Portal Hardening**: a Content Security Policy limits the portal's connections, WebSockets included, to JIM's own origin
- **No Cloud Dependencies**: All secrets stored locally
- **Air-Gapped Support**: Works without internet

---

## 8. Current Status

### Core Platform (Complete)

- ✅ Connector framework with LDAP (Active Directory, OpenLDAP, 389 Directory Server), Microsoft Entra ID, File, SQL (SQL Server, Oracle, PostgreSQL) and SCIM 2.0 Client connectors (import and export), and the SCIM 2.0 Service Provider Connector (import, Preview)
- ✅ Full inbound sync (join, project, Attribute Flow)
- ✅ Full outbound sync (provisioning, export)
- ✅ LDAP/AD export (create, update, delete, container creation)
- ✅ File connector export
- ✅ MVO deletion rules with grace periods
- ✅ Background processing (Worker service)
- ✅ Scheduler service with cron/interval triggers and multi-step execution
- ✅ Admin UI (operations, config, monitoring)
- ✅ Dashboard home page with system overview
- ✅ API with JWT and API key auth (27 controllers)
- ✅ PowerShell module (221 cmdlets)
- ✅ Docker and Podman deployment (rootful or rootless, systemd, Ansible) with air-gapped bundles and HTTPS by default
- ✅ Integration testing framework (42 scenarios, Scenarios 001-042, including an Active Directory lab with AD FS and Exchange servers, and Microsoft Entra ID test tenants, one of them hybrid)
- ✅ Credential encryption
- ✅ Change history/audit with timeline UI and deleted objects view
- ✅ Real-time progress indication on Operations page
- ✅ Unified log viewer (application + PostgreSQL logs)

### Recent Enhancements (v1.2.0)

- ✅ **Workloads** (#3350) - A built-in Metaverse Object Type for service accounts and other software that signs in, with its own attributes, navigation, Predefined Search and Example Data Template; it replaces the Service Principals search
- ✅ **Import Rules Keep to Their Own Type** (#3391) - A rule never joins or writes to a Metaverse Object of another type; JIM reports a Metaverse Object Type Conflict instead
- ✅ **Your Own Predefined Searches** (#3400, #3401, #3402) - Create, change and delete them in the portal, with PowerShell or with the REST API, with a default sort and criteria on the dates an object was created or last updated
- ✅ **Joiner and Leaver Searches** (#3404) - Built-in Joining Soon, Leaving Soon, Have Left, and Left but Still Enabled searches; the People search (`people`) is deprecated in favour of `users`
- ✅ **Created and Updated Columns** (#3403) - On every Metaverse Object list, sortable in the portal, REST API and PowerShell
- ✅ **PowerShell Follows the Caller's Preferences** (#3419, #3422) - `-WhatIf` and `-Confirm` set by the calling script reach every cmdlet, and `-Force -WhatIf` always previews
- ✅ **NTLM Deprecated** (#3299) - The LDAP Connector's NTLM Authentication Type, which never worked in JIM's containers, goes in JIM 2.0; use Simple over LDAPS

### Recent Enhancements (v1.1.1)

- ✅ **Re-enabling Returning People's Accounts** (#3356) - An export rule set to **Disable** can re-enable an account JIM disabled once it covers the person again; on for new rules, off for existing ones

### Recent Enhancements (v1.1.0)

- ✅ **Microsoft Entra ID Connector** (#361) - Users and groups through Microsoft Graph, passwords included, set up with `Register-JIMEntraIdConnector`; hybrid tenants handled through each object's Source of Authority; exports held while Entra ID catches up (#3210)
- ✅ **Portal Languages** (#3030, #3103) - The portal in English (UK and US), French and German, including what Connectors report; Activity history stored as message keys so it reads in each reader's language
- ✅ **FIPS Mode** (#256) - `JIM_FIPS_MODE=true` runs every service's cryptography in the FIPS 140-3 validated OpenSSL FIPS Provider; hybrid post-quantum key exchange on Ubuntu 26.04 images; ML-DSA-signed tokens accepted; database connections over verified TLS
- ✅ **Pause Synchronisation** (#1619) - One switch stops Schedules and scripted runs while an administrator makes a change
- ✅ **Several Export Rules per Account** (#2826) - Each rule writes its own attributes, with an Out-of-Scope Action, Recall or Keep on deletion, and a **Disable** Deprovisioning Action (#2085)
- ✅ **Merge and Accumulate** (#3059) - Contribution modes for multi-valued Metaverse attributes
- ✅ **Ambiguous Import Matches** (#3327) - Two unjoined objects matching one Metaverse Object join neither, and Sync Preview predicts it

### Recent Enhancements (v0.18.0)

- ✅ **Exchange Recipient Provisioning** (#2021) - The LDAP Connector makes on-premises Exchange mailboxes, mail users, mail contacts and mail-enabled groups an export Synchronisation Rule declares, through a queued, retried Exchange Delivery Service in the Worker, with an Exchange tab on the Operations page
- ✅ **Import Rule Changes at the Next Synchronisation** (#2615) - A saved import Synchronisation Rule, Attribute Flow or Object Matching Rule change takes effect at the next Delta or Full Synchronisation, which processes the affected Object Type in full; saving says when and how much
- ✅ **Bounded-Memory Full Import** (#2521) - A Full Import saves in units of up to 2,000 objects, LDAP directories other than Active Directory are read a page at a time, and a stopped import holds synchronisation back until a Full Import completes
- ✅ **Per-Partition LDAP Watermarks** (#2712, #2715) - Each LDAP partition keeps its own Delta Import watermark, so partition-targeted imports no longer skip changes
- ✅ **Several Synchronisation Rules per Object Type** (#2820, #2821, #2822, #2823) - Rule order no longer matters, overlapping export rules are reported, and a person moving between export rules keeps their account
- ✅ **Run Profiles Can Be Disabled** (#2740) - In the portal, REST API and PowerShell
- ✅ **Credentials Encrypted from the Portal** (#2680, #2684) - Connector credentials entered in the portal are encrypted at rest, and the plain-text OpenID Connect secret copy is gone
- ✅ **Scale Performance** (#2598, #2669, #2929, #2834 and many more) - Large groups no longer cost the square of their size anywhere in import, synchronisation or export; time-ordered ids, leaner indexes and JIT off on the bundled PostgreSQL

### Recent Enhancements (v0.17.0)

- ✅ **Unique Value Generation** (#242) - Generated Value Attribute Flows for account names, employee numbers and badge codes, with a retired values register, probing of target systems before a value is chosen, and Collision Remediation with a Needs Decision state, across portal, REST and PowerShell
- ✅ **Metaverse-Derived Attribute Flows** (#1750) - Import flows reading `mv["..."]` derive one Metaverse attribute from others, in dependency order, with loops refused when saved
- ✅ **SCIM 2.0 Service Provider** (#124, Preview) - Identity providers push Users and Groups to JIM's own SCIM endpoint with keys scoped to one Connected System; requests are journalled and summarised per key, and the SCIM 2.0 Service Provider Connector imports them on a Schedule
- ✅ **Configuration Test Harness** (#2055) - Try an Attribute Flow, Generated Value, Scope or Object Matching Rule against typed values or a real object, save test cases, and be asked before a save stops one passing
- ✅ **Expression Function Library** (#2053) - Pattern, multi-valued and date functions, an editor that suggests functions and attributes, syntax highlighting, every value of a multi-valued attribute read, and the catalogue over REST and PowerShell
- ✅ **Object Matching on Expressions** (#2052) - Match on an expression, list every candidate behind an Ambiguous Match, and name the rule and value behind every join
- ✅ **Case and Data Type Fidelity** (#2051, #2153) - Case-exact declarations on Connected System attributes, multi-valued dates and Booleans kept whole, dates held in UTC to the microsecond, and a Date Resolution per date attribute
- ✅ **Explaining Outcomes** (#399, #348, #2100, #959) - Value provenance in the Inspect view, why a Metaverse Object is or is not connected, the Causality Explorer, and unresolved references listed with their likely cause
- ✅ **Previews Before Change** (#1530, #134) - Preview a Connected System's Full Synchronisation, or its deletion, before running it
- ✅ **Object Changes Search** (#1901, #2460) - Find changes across every Metaverse Object by time, type, name and attribute value
- ✅ **Pending Exports Never Give Up** (#2119) - The Failed status, retry limit and backoff are gone; a refused export is attempted again at every export run and reported until fixed
- ✅ **Full Synchronisation Evaluates Every Object** (#891) - Delta Synchronisation is the fast path; Full Synchronisation is the complete one, correcting anything a delta missed
- ✅ **Large Group Performance** (#2492, #2496, #2498) - Object Types synchronised in dependency order, export batch reads that cost the same at any queue size, and very large groups opened and changed without loading every member
- ✅ **Memory Guard** (#2487) - Service memory reported in Service Health, and the Worker stops its running work near memory exhaustion with the reason recorded, instead of being killed part-way
- ✅ **Single Sign-On Hardening** (#2363, #2364, #2442, #2088) - Identity providers behind internal certificate authorities, one-command registration with AD FS and Keycloak, signing key rollover handled, and API keys sent only as bearer tokens
- ✅ **SQL Connector Object Types Editor** - Configure a SQL Connected System's Object Types in the portal from the database's own tables, columns and keys, and browse its catalogue over REST and PowerShell; Oracle TCPS can trust a root from JIM's certificate store and checks the certificate names the host
- ✅ **Operations Activity Tab** (#2549) - Queued, running and finished work in one time-ordered view, with progress for parallel Schedule steps and estimated start and finish times
- ✅ **Leaner Worker Start-Up** (#2246) - The process-wide Connected System Object cache and its start-up load are gone; import matching uses a per-run lookup

### Recent Enhancements (v0.16.0)

- ✅ **Podman Support** (#1808) - Rootful or rootless Podman under systemd (Quadlet), with no Docker required; one installer for connected and air-gapped installs, Ansible deployment, and `setup.sh --upgrade` for Docker installations
- ✅ **HTTPS by Default** (#1808) - JIM serves HTTPS on port 443 with the organisation's certificate or one the setup script creates; services wait for the database at start-up and exit non-zero on failure
- ✅ **Feature Flags** (#1781) - Preview features switched on from Service Settings, PowerShell (`Get/Enable/Disable-JIMFeature`) or REST, fully audited; features still In development stay hidden
- ✅ **Schedule Failure Handling** (#1787, #1768) - Stop or continue per Schedule, with a per-step override (`Set-JIMScheduleStep`); a run that carried on past a failed step ends Complete With Error; a step that cannot be queued fails the run before anything runs
- ✅ **Active Directory Hardening** (#1853) - Ranged retrieval of large group memberships (MaxValRange), paged schema, container and domain controller discovery, and a clear invocationId-change message; a real Active Directory lab in the integration tests
- ✅ **Pending Export Accuracy** - Pending Exports confirmed on import only; queued changes withdrawn once nothing authorises them or the target already holds the value; Failed Pending Exports auto-clear on a confirming import; Executing ones recovered at worker start
- ✅ **Import Watermark Integrity** (#1868) - The connector's watermark is recorded only once the run has staged what it read, so a failed or cancelled import never skips changes
- ✅ **Auxiliary Class Contributions** - Adding an auxiliary class lists the attributes each class contributes, across portal, REST and `Get-JIMConnectedSystemAuxiliaryClass`

### Recent Enhancements (v0.15.0)

- ✅ **SCIM 2.0 Client Connector** (#545) - Any RFC 7643/7644 service provider; delta import, partial-update exports, optional bulk operations, rate-limit aware
- ✅ **JIM SQL Connector** (#170) - Built-in Connector for SQL Server, Oracle and PostgreSQL: schema discovery, full and delta import, export
- ✅ **Initial Password Provisioning** (#1121) - Provisioned Connected System Objects receive a generated or static first password; retry, park and expiry states
- ✅ **Password Synchronisation** (#1119, #1635) - A person's password change fans out to every Connected System they have an account in, through an encrypted queue with retry and cancel, delivered by the Password Delivery Service; one Set Password operation across portal, REST API and PowerShell; Require Secure Transport per Connected System
- ✅ **Sync Preview** (#288, #1519) - Answers "what would synchronising this object do?" end to end, including the destructive cascade, without writing anything
- ✅ **Configuration Change Preview** (#827) - Preview Scoping Criteria, Attribute Flow, Object Matching, behaviour and destructive toggles, schema and container selection changes before saving
- ✅ **Schema Refresh Decision** (#421, #1485) - Review a schema refresh before applying it: Cancel, Apply and Disable Dependents, or Apply and Remove
- ✅ **Container Scope** (#351, #1255) - Subtree or OneLevel per Container, exclusions, scope as text, and per-Container object counts
- ✅ **LDAP Auxiliary Object Classes** (#492) - Auxiliary class support and discovery on RFC 4512 directories; JIM composes `objectClass` on export
- ✅ **Run Profile Safeguards** (#1618) - Export caps on creates, updates and deletes; Full Import deletion-detection limits
- ✅ **Deprovisioning on Connected System Deletion** (#809) - Deleting a Connected System can deprovision through synchronisation
- ✅ **Attribute Value Recall Choice** (#1537) - Deleting a Synchronisation Rule or mapping asks whether to recall its contributed values; mappings can be disabled
- ✅ **Lineage and Timeline** (#1495) - The causality panel becomes Lineage, Timeline and Table views, with export chains traced to their root
- ✅ **Service Health** (#1636) - Worker, Password Delivery Service and Scheduler heartbeats on Administration > Operations
- ✅ **Schedule-Driven History Retention** (#1118) - A built-in History Retention Cleanup schedule, with its own retention period for password events
- ✅ **Data Flow View** (#1199) - A system-wide view of every attribute flow, with Attribute Priority in the Attribute Flow editor

### Recent Enhancements (v0.8.0)

- ✅ **OpenLDAP Connector Support** (#72) - Full OpenLDAP/RFC 4512 LDAP directory support with parallel imports, accesslog delta import, and partition-scoped imports; also supports 389 Directory Server (changelog delta import via the Retro Changelog plug-in) and other RFC 4512-compliant directories
- ✅ **Worker Redesign** (#394) - ISyncEngine (pure domain engine) and ISyncRepository (data access boundary) with full DI throughout Worker/Scheduler, ParallelBatchWriter, and COPY binary protocol for bulk persistence
- ✅ **Bundled Keycloak IdP** (#197) - Zero-config SSO for development environments with pre-configured identity provider
- ✅ **O(1) Import Matching** (#440) - Constant-time import matching eliminates linear scans for large connector spaces
- ✅ **Cross-Batch Fixup Elimination** (#427) - Removes redundant cross-batch CSO reference fixup passes during synchronisation
- ✅ **MVO COPY Binary Protocol** (#338) - Binary COPY protocol for bulk MVO persistence, dramatically reducing database round-trips
- ✅ **Object Type Icons** (#92) - Visual object type icons throughout the UI for improved navigation
- ✅ **Pending Export Detail** - Drill into Pending Export changes before they are sent to target systems
- ✅ **Activity Auto-Refresh** - Activities page automatically refreshes to show real-time operation progress
- ✅ **Run Profile Editing** - Edit existing Run Profile configurations without recreating them
- ✅ **Tabs View** - Tabbed navigation for Connected System and Metaverse Object views
- ✅ **Healthchecks** (#185) - Container health probes for orchestration readiness and liveness monitoring
- ✅ **MVA to SVA Flow** (#435) - Attribute Flow support for multi-valued to single-valued attribute mappings
- ✅ **Case-Insensitive Expression Lookups** (#341) - Expression attribute lookups are now case-insensitive, matching expected behaviour
- ✅ **PE Reconciliation for All Data Types** (#263) - Pending Export reconciliation extended to cover all attribute data types

### Recent Enhancements (v0.10.0)

- ✅ **Service Identity** (#583) - Service Name and Service ID for distinguishing JIM instances; appears in sidebar, tab title, footer; Service ID is an immutable GUID
- ✅ **Role Membership Management** (#467) - REST API and PowerShell cmdlets (`Get/Add/Remove-JIMRoleMember`, `Get-JIMMetaverseObjectRole`) with lockout safety checks
- ✅ **Predefined Searches Toggle** (#555) - Enable/disable Predefined Searches without deletion; disabled searches hidden from portal, search API, and sidebar navigation
- ✅ **System Endpoint Cmdlets** (#468) - `Get-JIMHealth`, `Get-JIMVersion`, `Get-JIMAuthConfig`, `Get-JIMUserInfo` with health/version/auth config callable without `Connect-JIM`
- ✅ **Public API Reference** - Interactive Scalar API reference available at `/api/reference` in every environment (including air-gapped); public snapshot hosted at docs.junctional.io/api/reference/
- ✅ **Build-Time OpenAPI Generation** - OpenAPI document pre-generated at Docker build time for instant Scalar load with zero runtime overhead
- ✅ **Count API Endpoints** (#154) - New count endpoints for Metaverse Objects, connector space, and Pending Exports
- ✅ **OIDC Sign-Out** (#49) - Sign out with the identity provider, gated by `SSOEnableLogOut` service setting; new user menu with sign-out in navigation drawer
- ✅ **EF Core AsNoTracking by Default** (#484) - All queries now default to AsNoTracking; write paths opt in via `withChangeTracking` parameter
- ✅ **GetConnectedSystemCoreAsync** (#494) - Lightweight Connected System retrieval and flat container tree loading replacing the previous 11-level Include chain
- ✅ **Nested Container Hierarchy** (#586) - Partition hierarchy API now returns the full nested container tree so administrators can select nested OUs
- ✅ **Partition Validation Diagnostics** (#564) - Validation errors now pinpoint the exact gap (hierarchy not imported, no partitions selected, or selected partitions have no container selected) and name the partition involved
- ✅ **OWASP Top 10:2025 Assessment** (#500) - Full assessment completed with targeted remediation plan
- ✅ **Supply Chain Hardening** - Docker base image digests pinned (#520), GitHub Actions pinned by SHA (#517), main branch protection with required status checks (#521), signed commits enforced
- ✅ **Sync Integrity Overhaul** - Cross-page reference resolution merges into existing RPEIs, CSO/MVO change records persist during RPEI flush, graph traversal fixes across sync/worker paths
- ✅ **File Connector Named Volume** - Docker named volume `jim-connector-files-volume` at `/connector-files` replaces the previous `/var/connector-files` bind mount, so default deployments get working File Connector exports out of the box
- ✅ **Integration Test Metrics Streaming** (#476) - Automated metrics streaming to central tracking system with Grafana dashboards and host fingerprinting for fair cross-environment comparison
- ✅ **Clear Connected System Stats** (#74) - Clear Connected System activity tracks and displays removal statistics

### Recent Enhancements (v0.9.0)

- ✅ **100K Object Scale** (#451, #437, #438) - Bounded memory sync/export pipelines, partition-scoped deletion detection, and throughput/ETA progress tracking for 100K+ object deployments
- ✅ **.NET 10 Migration** (#174) - Migrated to .NET 10.0 (LTS), non-root Docker containers, read-only filesystem hardening, Ubuntu 24.04 base images
- ✅ **Service Settings REST API** - New `GET/PUT/DELETE /api/v1/service-settings` endpoints with PowerShell cmdlets for managing operational settings
- ✅ **Data Integrity Validation** (#465) - Structured validation errors for metaverse attribute operations that would corrupt state
- ✅ **PowerShell Module Enhancements** - `-Name` parameter on six `Get-JIM*` cmdlets, `Get-JIMPendingDeletion`, `Get-JIMActivityChildren`
- ✅ **Safe Cancellation** (#339) - Full Sync/Delta Sync cancellation now completes the current flush pipeline before exiting
- ✅ **LDAP Export Auto-Tuning** - Export concurrency auto-tuned based on detected directory server type

### Recent Enhancements (v0.8.1)

- ✅ **Pre-Export CREATE→DELETE Reconciliation** (#218) - When an object is created and then deleted before export runs, the redundant Pending Exports are automatically cancelled
- ✅ **Export Rule Evaluation Optimisation** (#417) - Export rule evaluation optimised to reduce per-MVO processing cost
- ✅ **AD Schema Discovery Batching** (#433) - Active Directory schema discovery now batches LDAP queries, reducing connection round-trips
- ✅ **Cross-Page Reference Resolution Fix** (#449) - Full Sync no longer fails with entity tracking conflicts when groups share members across resolution batches (10,000+ users)
- ✅ **Error Message Cleanup** (#448) - Error messages no longer display the internal "EMERGENCY UPDATE" prefix
- ✅ **Context-Aware Breadcrumbs** - Activity and RPEI detail page breadcrumbs are now context-aware
- ✅ **Log Injection Prevention** (#444) - Sanitised Request.Method in global exception handler logging to prevent log injection (CWE-117)

### Previous Enhancements

- ✅ **Disconnection Causality Tracking** (#392) - Causality tree traces MVO attribute changes and deletion fate during disconnection and recall
- ✅ **Self-Contained Object Matching Rules** (#386) - Synchronisation Rules carry their own matching logic for import and export, enabling portable rule definitions
- ✅ **One-Command Deployment** - Interactive installer auto-detects latest release, configures SSO and database, and starts JIM in minutes
- ✅ **Sync Outcome Graph** (#363) - Full causal tracing of every change during synchronisation with configurable tracking levels (None/Standard/Detailed)
- ✅ **CSO Large MVA Pagination** (#320) - Paginated attribute values with server-side search for objects with 10K+ multi-valued attributes
- ✅ **Large-Scale Import Optimisation** - 100K+ object imports without out-of-memory through batch processing and raw SQL persistence
- ✅ **Worker Database Performance Optimisation** (#338) - Raw SQL bulk operations, service-lifetime CSO lookup index, lightweight ID-only MVO join lookups (~34% faster FullSync, ~37% faster ProcessConnectedSystemObjects)
- ✅ **Export Performance Optimisation** - Batch DB operations, LDAP async pipelining (Export Concurrency 1-16), parallel batch export (MaxExportParallelism), parallel schedule step execution
- ✅ **Granular Activity Stats** (#332) - 16 per-change-type stat fields, run-type-aware display, scheduler step failure detection
- ✅ **Export Change History** - Drill into exactly which attributes changed on each exported object with before/after values
- ✅ **Hardened Release Pipeline** - Container scanning, SBOM attestation, and build validation
- ✅ **Interactive PowerShell Auth** (#296) - Browser-based SSO authentication for PowerShell module
- ✅ **Security Compliance Documentation** - NCSC, CISA, OWASP ASVS compliance mapping

### Roadmap

Development follows sequenced milestones (see [GitHub Milestones](https://github.com/TetronIO/JIM/milestones)):

| Milestone | Focus |
|-----------|-------|
| **v0.9-STABILISATION** | Configuration controls, identity fusing, lifecycle state management (JML triggers), sync engine refinement, architectural foundation for extensibility |
| **v1.0-ILM-COMPLETE** | First production-ready release: robust Synchronisation Rules, lifecycle automation, scheduling, error handling, operational monitoring |
| **v1.x-CONNECTORS** | Expanding connector coverage: Microsoft Entra ID Connector shipped (v1.1.0), SQL Connector shipped for SQL Server, Oracle and PostgreSQL (MySQL and MariaDB dialects next), SCIM 2.0 Client shipped, SCIM 2.0 Service Provider in Preview, HR systems, connector framework improvements |
| **v2.0-IGA-FOUNDATION** | Direct in-JIM management of MVOs (no longer dependent on Source-of-Record systems): Entitlement Management (group management + governance: reviews/attestation, delegated admin, dynamic & time-based memberships, self-service, approvals, etc.), Identity Lifecycle Management (user management, self-service for locally-managed attributes, lifecycle workflows), and fine-grained RBAC for custom permission models |

---

## 9. Design Principles

### Self-Contained

- No cloud service dependencies
- Works in air-gapped environments
- All features work on-premises only

### UI-First Configuration

- Prefer admin UI over environment variables
- Guided setup wizards
- Environment variables only for bootstrap/secrets

### Synchronisation Integrity

- Data integrity is paramount
- Fail fast rather than corrupt data
- Comprehensive error reporting
- All errors visible in Activities

### British English

All text uses British spelling:
- synchronisation, authorisation, behaviour
- colour, centre, licence (noun)
- organise, analyse, minimise

---

## 10. How to Use This Document

### For Ideation Sessions

When discussing new features:
1. Check Section 8 (Current Status) to understand what exists
2. Reference Section 3 (Key Concepts) for domain terminology
3. Consider Section 9 (Design Principles) for constraints

### For Architecture Discussions

1. Review Section 2 (Architecture) for the metaverse pattern
2. Check Section 4 (Connectors) for integration capabilities
3. Reference Section 5 (Synchronisation Rules) for data flow mechanics

### For API/Integration Questions

1. See Section 6 (API) for endpoint patterns
2. Check Section 7 (Security Model) for auth requirements

### For Current Code/Implementation

Ask the user to provide:
- Specific files from the repository
- Current state of a feature
- Recent changes or PRs

### Repository Structure

```
JIM/
+-- src/                     # Source projects
|   +-- JIM.Web/             # Blazor UI + REST API
|   +-- JIM.Application/     # Business logic (Servers)
|   +-- JIM.Models/          # Domain entities
|   +-- JIM.Data/            # Repository interfaces
|   +-- JIM.PostgresData/    # EF Core data access
|   +-- JIM.Connectors/      # Connector implementations
|   +-- JIM.Scim/            # SCIM 2.0 wire-protocol library (client and server)
|   +-- JIM.Utilities/       # Shared utilities
|   +-- JIM.Worker/          # Background processor
|   +-- JIM.Scheduler/       # Scheduled tasks
|   +-- JIM.PowerShell/      # PowerShell module
+-- test/                    # Unit, workflow, integration tests
+-- docs/                    # Public documentation (MkDocs site)
+-- engineering/             # Developer guides, PRDs and plans
+-- .devcontainer/           # GitHub Codespaces config
```

---

## 11. Glossary

| Term | Definition |
|------|------------|
| **Activity** | Logged operation (import, sync, export) with status and timing |
| **Attribute Flow** | Rule mapping attribute between CSO and MVO |
| **Connector** | Adapter for communicating with external systems |
| **Connector Space** | Staging area for CSOs before/after sync |
| **CSO** | ConnectedSystemObject - external system's identity representation |
| **Deprovisioning** | Removing/disabling accounts in target systems |
| **Expression** | Formula for transforming attribute values |
| **Generated Value** | An Attribute Flow that generates a unique value once (account name, employee number) and keeps it |
| **Grace Period** | Time before scheduled deletion executes |
| **Join** | Linking a CSO to an existing MVO |
| **Metaverse** | Central authoritative identity repository |
| **MVO** | MetaverseObject - central identity entity |
| **Obsoletion** | Marking a CSO as no longer existing in source |
| **Partition** | Logical division within a Connected System (e.g., OU) |
| **Pending Export** | Queued change waiting to be sent to target system |
| **Projection** | Creating a new MVO when no match found |
| **SCIM Store** | JIM-owned store of what SCIM clients push to the SCIM 2.0 Service Provider, imported by its Connector |
| **Provisioning** | Creating accounts in target systems |
| **Run Profile** | Configured operation (Full Import, Full Sync, Export) |
| **Synchronisation Rule** | Complete mapping configuration between systems and metaverse |

---

## 12. Links

- **Repository**: https://github.com/TetronIO/JIM
- **Website**: https://junctional.io
- **Licensing**: https://junctional.io/license

---

*This document is designed to be uploaded to AI assistant projects. Update periodically as JIM evolves. Check the Document Version in the header to verify you have the latest version deployed.*
