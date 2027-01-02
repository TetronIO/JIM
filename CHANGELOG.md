# Changelog

All notable changes to JIM (Junctional Identity Manager) will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- ✨ The JIM SQL Connector now synchronises with **PostgreSQL** databases, as a source, a target or both, with the same Full Import, Delta Import, Export and certificate trust as Microsoft SQL Server and Oracle Database. (#1452)

### Changed

- 🔄 **Workloads** in the navigation menu now opens to **All Workloads**, matching **Users** and **Groups**.
- 🔄 A Metaverse Object's **Connections** tab now shows when each Connected System Object was **Created** and **Last Updated**. They replace the misleading **Last synchronised**; the REST API and PowerShell likewise return `created` and `lastUpdated` in place of `lastSynchronised`.
- 🔄 When all of a Metaverse Object's values come from one source, its **Inspect** view now links to that Connected System and Synchronisation Rule.
- 🔄 A configuration change's Activity now says plainly whether the change has reached existing objects, in a panel naming the Connected System, the synchronisation that applied it and when. The REST API and PowerShell return that run's name as `appliedByActivityName`.
- 🔄 The **Scope** tab no longer shows each partition's Delta Import position. It now speaks up only when a partition's next Delta Import will read every object instead of just the changes, and so may take longer.
- 🔄 Tooltips that only repeated the text they were on are gone from the portal. Text cut short still shows in full when you point at it.

### Removed

- 🗑️ The built-in **People** Predefined Search (`people`), deprecated in v1.2.0, is removed: change scripts that name it to use **All Users** (`users`). The Users it listed are unchanged.

### Fixed

- 🐛 Signing in for the first time in two browsers at once no longer creates the initial administrator twice, which locked them out. If two Users do have the same sign-in identifier, JIM now says so instead of showing an error page. (#3447)
- 🐛 The **Scope** tab's Container names are readable on a phone or in a narrow window, where they ran down the page one letter per line.
- 🐛 A list of several hundred thousand rows no longer goes blank as you scroll it in Firefox. A list now shows up to its first 200,000 rows and says so; sort, search or filter to reach the rest. (#3446)
- 🐛 The panel that shows an **Object Changes** row in full is no longer cut off at the top, dims the page behind it as other panels do, and gives a large attribute, such as a group's members, a full-width table. (#3446)

### Performance

- ⚡ **Object Changes**, and the change history of an object or an Activity item, no longer slow down as the number of objects grows. With a million objects, **Object Changes** took about half a minute to show each set of rows. (#3444)
- ⚡ An import into a Connected System of a million objects no longer risks reading the whole table of objects for each page it processes, which slowed Delta Imports most. (#3440)
- ⚡ Opening a large group, or the Connected System Object behind it, no longer slows down as the number of objects grows. With a million objects, a group of 174,000 members took three to four seconds to appear. Searching a large group's members is faster too.

## [1.2.0] - 2026-12-28

### Added

- ✨ Service accounts and other software that signs in have a built-in Metaverse Object Type of their own, **Workload**, with its own attributes, navigation link, Predefined Search and Example Data Template. A documented procedure moves the ones you hold as Users. (#3350)
- ✨ You can create, change and delete your own Predefined Searches, with their columns and criteria, in the portal, with PowerShell or with the REST API, and make one the list for a Metaverse Object Type of your own. (#3401)
- ✨ Four built-in searches follow people through joining and leaving, one click away under **Users**: **Joining Soon**, **Leaving Soon**, **Have Left**, and **Left but Still Enabled** for leavers whose accounts still work.
- ✨ Lists of Metaverse Objects now have **Created** and **Updated** columns, so you can sort to see the newest objects or the latest changes. The REST API and `Search-JIMMetaverseObject` can sort by both dates too. (#3403)
- ✨ Predefined Search criteria can use the date a Metaverse Object was created or last updated, so a search can list what was added in the last 7 days, or what nothing has changed for 90 days. (#3400)
- ✨ A Predefined Search can set the column or date, and the direction, its list opens sorted by. (#3402)

### Changed

- 🔄 The built-in **People** Predefined Search (`people`) has left the menu and is deprecated; it will be removed in JIM 2.0. Use **All Users** (`users`), now that service accounts have their own type.
- 🔄 The LDAP Connector's **NTLM** Authentication Type, which has never worked, is deprecated and will be removed in JIM 2.0. Use **Simple**, over LDAPS. (#3299)
- 🔄 JIM's PowerShell cmdlets now follow the `-Confirm` or `$ConfirmPreference` of the script that calls them, so a script that sets `$ConfirmPreference = 'None'` is no longer asked before a deletion. `-Force -Confirm` now asks on every cmdlet that takes both. (#3422)
- 🔄 The portal's status bar makes the running task stand out, shows how far it has got where the run counts its objects, and no longer describes queued work as running.

### Removed

- 🗑️ The built-in **Service Principals** Predefined Search (`service-principals`) is removed: change scripts that name it to use **Workloads** (`workloads`). The Users it listed stay under **All Users**; the documentation explains how to turn them into Workloads. (#3350)

### Fixed

- 🐛 An import Synchronisation Rule no longer writes to, or joins, a Metaverse Object of another type, which could queue deletions of live accounts; JIM reports it and changes nothing. Deletions already queued this way are withdrawn. (#3391)
- 🐛 An export rule whose matching finds an account already joined to a Metaverse Object of another type now reports it instead of creating a second account. (#3391)
- 🐛 A group member whose account passed from one Metaverse Object to another before the next export, such as a person deleted and projected again, is no longer removed from the group in the target system. (#3350)
- 🐛 PowerShell's `-Force -WhatIf` now previews on every cmdlet that takes both. On 28 of them, including `Reset-JIMSystem` and `Remove-JIMConnectedSystem`, it carried the action out. (#3419)
- 🐛 A script or function run with `-WhatIf`, or that sets `$WhatIfPreference`, now previews the JIM PowerShell cmdlets it calls. Most ignored it and changed JIM. (#3422)
- 🐛 `Start-JIMRunProfile` and `Invoke-JIMHistoryCleanup` now support `-WhatIf` and `-Confirm`; neither prompts unless you ask it to. (#3422)
- 🐛 `Get-JIMPredefinedSearch` returned blank objects when listing searches, and nothing for a wildcard `-Uri`. (#3350)
- 🐛 JIM now records when a Metaverse Object last changed; the date was almost always empty. Upgrading fills it in for existing objects from their change history, which can add up to a minute to the first start for every million objects. (#3403)
- 🐛 Lists of Metaverse Objects now show date, number and Boolean columns, which appeared empty, and sort by them correctly in the portal, REST API and PowerShell module.
- 🐛 Sorting a list of Metaverse Objects by a value many of them share, such as Department, no longer repeats some objects and leaves others out as you scroll or page.
- 🐛 Relative dates in Predefined Search criteria and Synchronisation Rule scoping, such as "90 days ago", now read in the portal's language.
- 🐛 The air-gapped bundle's `checksums.sha256` now covers `compose/.env.example`, which it left out. (#3384)
- 📦 JIM's container images no longer carry the Windows-only files of the packages JIM is built on, which it never used on Linux.
- 📦 Each container image now carries the licence and copyright notices of every NuGet package in it, in `/app/third-party-notices/`, and explains where to find the source of its Ubuntu packages.
- 📦 The SBOMs published with each release now give the licence of every NuGet package.

## [1.1.1] - 2026-12-22

### Added

- ✨ An export Synchronisation Rule that disables leavers can re-enable an account JIM disabled when its person returns; the LDAP Connector gains an optional **Enable Value**. On for new rules; off for existing ones until you turn it on. (#3356)

### Changed

- 🔄 The Tetron Software Licence Agreement is now v2.1, which updates Tetron's company address; its terms are otherwise unchanged from v2.0.

## [1.1.0] - 2026-12-21

### Added

- ✨ The JIM Microsoft Entra ID Connector synchronises users and groups with Microsoft Entra ID through Microsoft Graph, passwords included; `Register-JIMEntraIdConnector` sets up its app registration, permissions and certificate in one command. (#361)
- ✨ Preview what deleting a Synchronisation Rule would do before you delete it: which values are recalled or kept, the export changes that follow and the queued changes withdrawn. The deletion records the preview it was based on, in the portal, REST API and PowerShell (#3282).
- ✨ The portal is now available in French, German and American English: it follows each browser's preferred language, anyone can choose another from the user menu, and the REST API and PowerShell module stay unchanged (#3030).
- ✨ What JIM's Connectors say now reads in the portal's language too: their settings and run steps, and the errors, warnings and progress the LDAP, SQL, SCIM, Microsoft Entra ID and File Connectors report (#3103).
- ✨ The REST API and `Get-JIMConnectedSystem -Id` now return a Connected System's setting values, so a script can check a configuration before changing it; an encrypted setting reports only whether a value is held.
- ✨ Export Synchronisation Rules can deprovision leavers with **Disable**: the account is disabled and kept, and re-enabled where the rule's Attribute Flows set its enabled state. For Active Directory, Samba AD, 389 Directory Server, OpenLDAP and Microsoft Entra ID. (#2085)
- ✨ The LDAP Connector's optional **Disable Attribute** and **Disable Value** set how a Connected System disables an account, so a generic LDAP directory such as NetIQ eDirectory can disable leavers too. Upgrading keeps a v1.0.0 Disable Attribute. (#3355)
- ✨ The REST API and PowerShell module now return each Activity message's key and values beside its English, so an integration can show it in another language; the portal's Operations queue shows live progress in the reader's language too (#3039).
- ✨ A multi-valued Metaverse attribute can **Accumulate** values from every Connected System and keep them after the accounts that supplied them are deleted, for audit records such as every account a person has held. (#3059)
- ✨ A multi-valued Metaverse attribute can **Merge** values from every Connected System, keeping each value while any system still supplies it, so a person's email addresses stay in step with every source; the Data Flow view names each attribute's contribution mode. (#3059)
- ✨ Values an **Accumulate** attribute has kept can be removed from the portal's Inspect view, `Remove-JIMMetaverseObjectAttributeValue` or the REST API; JIM refuses a value a Synchronisation Rule still supplies and names the rule, and records the removal as yours. (#3059)
- ✨ Before an attribute's contribution mode is changed, the portal, `Set-JIMMetaverseAttribute -WhatIf` and the REST API report how many Metaverse Objects would lose or gain values. (#3059)
- ✨ JIM can reach the internet through an outbound proxy, as the Microsoft Entra ID Connector may need: the installer asks for one, `HTTPS_PROXY` and `NO_PROXY` work on Docker and Podman, and the SCIM Connector fetches a certificate through it. (#3051)
- ✨ Several export Synchronisation Rules can now cover one account, each writing its own attributes, such as a base rule plus add-on rules for some people's extras; their changes go out as one export. An attribute two rules write is exported by neither and reported. (#2826)
- ✨ Export Synchronisation Rules gain an Out-of-Scope Action: when a rule stops covering an account another rule keeps, it recalls the attributes it wrote (the default) or leaves them in place. (#2826)
- ✨ Deleting an export Synchronisation Rule, or removing one of its Attribute Flows, now offers Recall or Keep for what it wrote, in the portal, the REST API and PowerShell. (#2826)
- ✨ Export runs can now carry Connector warnings too: a SCIM export that had to stop using the service provider's Bulk endpoint completes with a warning saying so. (#1468)
- ✨ In Advanced matching mode, a Synchronisation Rule's editor can preview what its edited Object Matching Rules would join or project before you save them. (#3145)
- ✨ Pause synchronisation across JIM while you make a change: Schedules are skipped and scripted runs refused, work under way finishes, and administrators can still run by hand. Pause from the portal's status bar, the REST API or `Suspend-JIMSynchronisation`. (#1619)
- ✨ Test sign-in settings before you change them: **Test sign-in settings** on **Admin > Service Settings**, `Test-JIMSsoConfiguration` and the REST API check them, client secret included, against your identity provider and the Metaverse, and change nothing. (#3151)
- ✨ An export Microsoft Entra ID has not caught up with yet is held for ten minutes rather than warned about and sent again; a Connector's page, the REST API and `Get-JIMConnectorDefinition` show how long it holds such exports. (#3210, #3217)
- ✨ `JIM_DB_SSL_MODE` and `JIM_DB_SSL_ROOT_CERT` set whether JIM's connection to PostgreSQL uses TLS and checks the server's certificate; each service logs at start how its connection is protected, as a warning when the certificate is not checked. (#3240)
- ✨ Administrators are warned from 60 days before JIM's HTTPS or database certificate expires, with the renewal command ready to copy; the Operations page's Certificates tab, the REST API and `Get-JIMCertificateExpiry` list every certificate's expiry. (#3259)
- ✨ Certificates now show a SHA-256 fingerprint beside the SHA-1 thumbprint in the portal, REST API and PowerShell, and trusting one accepts either (`-FingerprintSha256` on `Approve-JIMConnectedSystemServerCertificate` and `Add-JIMCertificate`). (#3289)
- ✨ FIPS mode: with `JIM_FIPS_MODE=true`, JIM uses only approved algorithms, through the FIPS 140-3 validated OpenSSL FIPS Provider 3.5.9 (CMVP certificate 5586) its images carry. A service that cannot enforce it refuses to start; one running without it is reported Degraded. (#256)
- ✨ `JIM_SSO_VALID_ALGORITHMS` restricts the algorithms JIM accepts on ID tokens and API access tokens, for policies that set a minimum strength; a token signed otherwise is refused as a sign-in problem naming the setting. (#3244)
- ✨ JIM accepts ID tokens and API access tokens signed with ML-DSA, the post-quantum signature algorithm standardised in FIPS 204; `JIM_SSO_VALID_ALGORITHMS` can name `ML-DSA-44`, `ML-DSA-65` and `ML-DSA-87`. (#3288)
- ✨ When the Worker crashes, the runs it interrupted now say where, such as in a system library, and name the crash report it writes to the log volume, which holds no memory contents. (#3339)

### Changed

- 🔄 The Microsoft Entra ID Connector, Exchange remote PowerShell and the SCIM Connector at **Minimum TLS Version** TLS 1.2 now accept the TLS versions the container's OpenSSL configuration allows, as JIM's other connections do: TLS 1.2 and 1.3 by default. (#3244)
- 🔄 `recallActivityId` on the REST API's response to deleting a Synchronisation Rule with Recall is deprecated and will be removed in JIM 2.0: read `activityId`, the deletion's Activity, which carries the same value. (#3310)
- 🔄 The LDAP Connector's **Delete Behaviour** gives way to the export Synchronisation Rule's **Disable** Deprovisioning Action; **Disable Attribute** now only says how. Upgrading turns a rule's Delete into Disable where Delete Behaviour was Disable. (#2085)
- 🔄 Deleting an export Synchronisation Rule now hands each object it manages to another enabled export rule that provisions and covers it; an object no rule takes over stays joined and is never deprovisioned, and the deletion says how many of each. (#3293)
- 🔄 The export Synchronisation Rule that provisioned or matched an account now alone decides its fate: another rule covering it never deletes it, and only a rule that also provisions can keep it once the managing rule stops covering the person. (#2826)
- 🔄 When an account is handed from one provisioning export rule to another, attributes only the rule it left wrote are now cleared; set that rule to **Leave the values in place** to keep them. (#2826)
- 🔄 A SCIM 2.0 Client or Microsoft Entra ID import or export slowed by rate limiting, by at least a tenth of the run and ten seconds, now completes with a warning saying how often JIM waited and for how long; lighter throttling is still only logged. (#1468)
- 🔄 `Register-JIMIdentityProvider -Provider EntraId` signs you in through your browser, so it works in tenants whose Conditional Access blocks device code sign-in, as Microsoft recommends; add `-UseDeviceCode` on a computer with no browser. (#3021)
- 🔄 A Connected System's Matching tab now holds Object Matching Rule changes until you select **Save Changes**: add, remove and reorder rules, preview them together, then save them as one change, or **Reset** to put them back. (#3145)
- 🔄 A join an import Synchronisation Rule made is now protected from an export rule's Disconnect, and from Disable once exported: JIM keeps the join, withdraws the rule's queued changes and records **Left export scope, join kept**. (#3170)
- 🔄 The first run after upgrading records which export rules cover each object. Where a scoped export rule targets a system JIM also imports from, review its queued deletes before the first export. (#3170)
- 🔄 An account an import Synchronisation Rule joins is now evaluated by export rules at the join: a rule with the person in scope starts covering the account there and sends every attribute it writes whose value differs, not at the person's next change. (#3170)
- 🔄 Leaving `JIM_DB_SSL_MODE` unset, which encrypts the database connection where the server offers TLS but checks no certificate, is deprecated: from JIM 2.0, unset means `VerifyFull`. Set it now to the mode you need. (#3240)
- 🔄 The SCIM 2.0 Client Connector's **Skip Validation (Insecure)** certificate option is deprecated and will be removed in JIM 2.0; saving a Connected System that uses it now warns. Switch to **Full Validation** and trust the server's certificate. (#3241)
- 🔄 Portal, Activity, documentation, REST API and PowerShell text now says Connected System Object, not account, wherever any type of object is meant; account still means a user or service account. (#3283)
- 🔄 Every import that still does not show an exported change now reports it, not only the first after each Export, and says how many imports in a row have missed it and since when; it is still sent again once, at the next Export. (#3247)
- 🔄 Run Profile names must now be unique within a Connected System, ignoring case and surrounding spaces. Upgrading renames existing duplicates, keeping the oldest and numbering the rest (" (2)", " (3)"), so update any script that starts a renamed Run Profile by name. (#3269)
- 🔄 Connected System names, and Synchronisation Rule names across all of JIM, must now be unique, ignoring case and surrounding spaces. Upgrading renames duplicates, keeping the oldest and numbering the rest, so update scripts that name a renamed one. (#3271)
- 🔄 Schedule names that differ only in case or surrounding spaces are now refused, and the REST API answers a taken name with `409 Conflict`. Upgrading renames duplicates, keeping a built-in Schedule's name, otherwise the oldest. (#3272)
- 🔄 Metaverse Attribute, Metaverse Object Type and Data Generation Template names must now be unique, ignoring case and surrounding spaces; a taken one gets `409 Conflict`. Upgrading renames duplicates, keeping a built-in one's name, so update scripts naming a renamed one. (#3298)

### Security

- 🔒 The installer now creates its certificate authority and server certificate with P-384 keys and SHA-384 signatures. An existing installation keeps its certificates until you run the installer again to create a new certificate authority.
- 🔒 The bundled PostgreSQL now accepts only TLS connections, with a certificate from a certificate authority the installer creates for it, which JIM verifies; `setup.sh --renew-database-certificate` renews it. (#3240)
- 🔒 JIM's containers now run on Ubuntu 26.04, whose OpenSSL 3.5 negotiates hybrid post-quantum key exchange (X25519MLKEM768) wherever the other end supports it, so traffic recorded today cannot later be decrypted by breaking classical key exchange alone. (#3239)
- 🔒 When JIM decides whether a certificate is in its trusted certificate store, it now compares the whole certificate rather than its SHA-1 thumbprint, which a forged certificate could share. (#3241)
- 🔒 Every JIM service now creates credential encryption keys the same way, each encrypting new values for ten years; some were created with a 90-day lifetime before. (#3241)
- 🔒 New API keys and SCIM Service Provider keys are stored as SHA-384 hashes marked with their algorithm, so a later change of algorithm needs no keys reissued. Existing keys keep working and move to SHA-384 the next time they are used. (#3243)
- 🔒 The December 2026 .NET security release: JIM moves to .NET and ASP.NET Core 10.0.16, fixing CVE-2026-133290, CVE-2026-133284 and CVE-2026-133301 (Negotiate and TLS authentication on Linux) and denial-of-service flaws in ASP.NET Core and System.Text.Json.
- 🔒 Microsoft.Bcl.Cryptography, which JIM's web app brings in indirectly, now also uses 10.0.16, fixing CVE-2026-128145 (.NET denial of service). (#3159)

### Fixed

- 🐛 The Worker no longer risks crashing when a session with Exchange closes: the connection's Kerberos security context could be freed while a reply was still being decrypted with it, and the Worker died with nothing in its logs. (#3339)
- 🐛 Sync Preview now predicts **Could Not Join Due To Existing Join** when an object matches a Metaverse Object already joined from the same Connected System, instead of a join and exports that will not happen; configuration-change previews and **Try it** agree. (#3325)
- 🐛 When two unjoined objects in one Connected System match the same Metaverse Object, such as a person's main and administrator accounts, JIM now joins neither and records an **Ambiguous Match** naming both; once only one matches, the next synchronisation joins it. (#3327, #3334)
- 🐛 An account restored in a Connected System, such as from Microsoft Entra ID's deleted items, after JIM staged creating it again is now joined back in place of the pending Create, rather than the join and the Create being refused at every run. (#3318)
- 🐛 When an export batch fails during a run that exports with more than one worker, the other workers now stop taking batches straight away. Before, they could take and send further batches while the failed batch's Connector was still closing. (#3235)
- 🐛 A Synchronisation Rule deleted with Recall now shows in the Activity list as its Delete, attributed to whoever deleted it; scripts finding rule deletions by the `RecallAttributeValues` operation type should look for `Delete`. (#3310)
- 🐛 Activities other than Run Profile runs, such as a rule deletion's recall or a Schema Refresh removal, now list the objects they acted on, in the portal, the REST API (`/activities/{id}/items` and `/stats`) and `Get-JIMActivity -ExecutionItems`. (#3306)
- 🐛 Deleting an export Synchronisation Rule with Recall now also clears what it wrote from the objects it manages, including when it is the system's only export rule; removing an export Attribute Flow with Recall does the same. (#3285, #3293)
- 🐛 When an export Synchronisation Rule's recall cannot find some of the Connected System Objects it was to clear, its Activity now completes with a warning saying how many, instead of only noting them in the service log (#3294).
- 🐛 The SCIM 2.0 Client and Microsoft Entra ID Connectors now accept a server whose issuing CA chains to a root CA in JIM's certificate store, as the LDAP and SQL Connectors and sign-in already did; trusting the certificate from the connection test stores any missing CA. (#3286)
- 🐛 Previewing a narrower export Synchronisation Rule scope now shows an account another rule takes over as **Handed to another rule**, naming that rule, and names the rule that provisions afresh; the REST API and PowerShell add `SyncRuleId` and `SyncRuleName`. (#3251)
- 🐛 When an object deleted at its source takes a person out of an export Synchronisation Rule's scope, the synchronisation's Activity and Sync Preview now record the values recalled, queued changes withdrawn and account handed over, as for any other scope exit. (#3263)
- 🐛 When a person leaves an export Synchronisation Rule's scope while another export rule keeps their account, the changes the rule had queued and not yet exported are now withdrawn, not sent after it has left; the Activity records **Pending Export changes withdrawn**. (#3192)
- 🐛 An account that has not been created yet is no longer created with an export Synchronisation Rule's values once the person has left that rule's scope: the values the rule queued for the new account are withdrawn. (#3195)
- 🐛 When the export Synchronisation Rule creating an account stops covering the person before the account exists, the rule that still covers them now creates it with its own values; the first rule's queued creation is cancelled, not taken over. (#3197)
- 🐛 An account whose creation was sent or attempted before the export Synchronisation Rules covering the person changed is no longer left out of date: the rule that starts covering it sends every attribute it writes, and the rule that left has its values recalled. (#3209)
- 🐛 A change queued for an account whose creation has been sent and not yet confirmed is now recorded on the Activity as Export queued, counting only what the creation did not already carry; Sync Preview proposes the same. (#3213)
- 🐛 When a synchronisation corrects drift on an account and also has further changes to send it, the Activity now records those changes as Export queued, counting only what the Drift Correction did not already carry; Sync Preview proposes the same. (#3227)
- 🐛 When a Drift Correction and an export Synchronisation Rule starting to cover the account add the same value, the export now adds it once. An LDAP directory refused it, and an auxiliary class added twice then failed with an object class violation. (#3277)
- 🐛 When an LDAP directory refuses a change because a value is already in place and the Connector applies it in parts, an auxiliary class now stays with the attributes it requires, rather than failing with an object class violation. (#3278)
- 🐛 Sync Preview now proposes everything an export Synchronisation Rule sends when it starts covering an account or takes one over, as the synchronisation does, with one Export queued entry per account. (#3214)
- 🐛 Previews of a Connected System deletion, a rule's scope change and a Deprovisioning Action change now list **Left export scope, join kept** where an import rule holds the join, with the queued changes withdrawn, as the run records them. (#3191)
- 🐛 Deleting a Connected System now treats an account it takes out of another system's export rule scope as synchronisation does: values recalled as its Out-of-Scope Action says, queued changes withdrawn, and the account handed over. (#3255)
- 🐛 Deleting an import Synchronisation Rule with its values recalled, and the stranded value sweep, now handle an account leaving another system's export rule scope as synchronisation does, recording each recall, withdrawal and hand-over on the Activity. (#3256)
- 🐛 An export Synchronisation Rule that starts covering an account, because the person moves into its scope or the rule is created or switched on, now sends every attribute it writes, not only those that changed since. (#2826)
- 🐛 Object Matching on a text attribute that respects case no longer risks reading every value the attribute holds for each object it matches, which could stall a first Full Synchronisation for minutes per page of objects. (#3100)
- 🐛 Example data no longer repeats values JIM already holds: `[UniqueInt]` patterns, Example Data Set patterns and numbers counting up now give each new object its own value, even when a template runs twice. (#1789)
- 🐛 A Delta Import that finds an object deleted now confirms JIM's exported Delete of it and its exported removals of references to it, such as a leaver's group memberships, rather than leaving them waiting for a Full Import or, for the Delete, for ever.
- 🐛 Following an import's consequences, in the Causality Explorer or with `Get-JIMActivityExecutionItem -Consequences`, now reaches the confirmation of an exported Delete, where the trail used to stop at the Delete. (#3087)
- 🐛 A queued group membership change or other reference to a Metaverse Object deleted before it was exported is now withdrawn at the next export, rather than holding its Pending Export open and being reported as awaiting provisioning on every run. (#3078)
- 🐛 Previewing a wider scope for an export Synchronisation Rule now lists what the rule would send to each account that already exists, attribute by attribute, rather than only reporting that the object enters export scope. (#3228)
- 🐛 Previewing a change to a Synchronisation Rule's Attribute Flow no longer fails with a database error once the rule covers 200 or more objects; the same fault could stop previews of its Scoping Criteria and Deprovisioning Action on larger systems. (#3231)
- 🐛 Previewing a Full Synchronisation now accounts for the accounts an identity already has when one joins during the preview: it no longer proposes creating an account that exists, and lists the values recalled or handed over. (#3248)
- 🐛 Previewing a Connected System's deletion now shows each value a lower-priority Connected System would take over, rather than reporting it as cleared; the deletion itself already handed them over correctly. (#3080)
- 🐛 A synchronisation that stops part-way, because the Worker stopped or a database write failed, no longer leaves duplicate Metaverse Objects or accounts with nothing queued to export: each page is now saved whole or not at all. (#2848)
- 🐛 A synchronisation that stops while resolving group memberships across pages, reviewing export scope or carrying a corrected generated value no longer leaves an export missing what was queued: each batch is saved whole or not at all. (#3085)
- 🐛 An import that hits more than one problem worth a warning, such as a Delta Import that had to read everything and an attribute value JIM could not hold, now reports every one on its Activity, each in its own paragraph, rather than only the first. (#1468)
- 🐛 An Exchange mailbox JIM could not make because Exchange briefly had no mailbox database available, or could not start the command, is now retried until Exchange recovers, rather than parked at once to wait for someone to retry it.
- 🐛 The SCIM 2.0 Client Connector's **Maximum Retries** now retries as many times as it says: set to 3, a throttled or briefly unavailable request was retried only twice. (#3023)
- 🐛 An export Synchronisation Rule no longer disconnects, disables or deletes accounts it never managed or covered, including when a Metaverse Object is deleted; joined objects were disconnected and projected again, and deletes queued on source systems. (#3170)
- 🐛 A member deleted in a source system that reports the member's deletion rather than a change to the group, as Microsoft Entra ID does, is now removed from its Metaverse group by the next Delta Synchronisation, not only by a Full Synchronisation. (#3205)
- 🐛 A user or group deleted in a source system and then restored there, as from Microsoft Entra ID's deleted items, now comes back to its groups at the next synchronisation. JIM kept the member's identifier on each group but never linked it to the restored account. (#3205)
- 🐛 An export of a value the target already held, such as a change someone also made there, is now confirmed or reported by the next Full Import; it could wait for confirmation indefinitely. (#3247)
- 🐛 An import that could not read an attribute no longer confirms an export that changed it: the change is reported and sent again until an import reads it. Microsoft Entra ID already worked this way; other Connectors did not. (#3247)
- 🐛 A group whose members are groups created by the same Export, however deeply nested, is now written with them in that one Export where the Connected System issues each new object its identifier, as Microsoft Entra ID does; it sometimes needed a second Export. (#3221)
- 🐛 The installer's HTTPS port check now considers the address JIM publishes on: it no longer refuses a port another service holds on a different address, nor accepts one held on any address when JIM publishes on every address, which left JIM unable to start. (#3252)

## [1.0.0] - 2026-11-20

### Added

- ✨ Connector-defined Attributes, such as the LDAP Connector's Exchange Alias, now carry a chip wherever you read or pick one, and saving a Synchronisation Rule warns when it flows one alongside the directory attribute it is written through from a different source. (#2756)
- ✨ `Register-JIMIdentityProvider` registers JIM with Microsoft Entra ID in one command: one application for the portal, the PowerShell module, Try It and JIM's API, with consent given for everyone and your object ID returned to make you JIM's first administrator. (#2367)
- ✨ Saving an export Synchronisation Rule warns you when another enabled export rule provisions the same Metaverse Object Type as a different Object Type in the same Connected System, such as people as users and as contacts: only one can provision a person both cover. (#2824)
- ✨ An object an import rejects, such as one of two sharing an External ID, shows what the Connector returned for it, in the portal, the REST API and PowerShell; credential values are never kept. (#874)

### Changed

- 🔄 JIM follows semantic versioning from v1.0.0: breaking changes to the REST API, the PowerShell module and configuration come only in a major version, after a deprecation in an earlier minor release.
- 🔄 With Microsoft Entra ID, JIM's API takes version 2 access tokens, as Microsoft recommends: their audience is the application's client ID and they must grant `access_as_user`. Version 1 tokens are no longer accepted, and JIM's sign-in diagnosis says how to switch. (#2367)
- 🔄 The SCIM 2.0 Service Provider is out of Preview: identity providers can push Users and Groups to JIM with no Preview feature to turn on first. (#124)
- 🔄 While an import of a Connected System has stopped part-way, every preview that evaluates its objects opens with a warning that the real synchronisation is refused, and why, in the portal, the REST API and PowerShell. (#2951, #3014)

### Security

- 🔒 JIM's API no longer accepts the portal's sign-in token in place of an access token where the identity provider gives both the same audience, as Keycloak does: a token must now grant JIM's API scope, so `JIM_SSO_API_SCOPE` must be set for single sign-on to the API. (#2367)

### Fixed

- 🐛 A Scope test case remembers the connections it was tested with, such as "Has user in PANOPLY AD", so it gives the same result every time it runs; set them in the portal, the REST API or PowerShell. (#2787)
- 🐛 Changing which Object Type a connection Scoping Criterion checks, such as "Has user in PANOPLY AD", is recorded in Configuration History as a change that affects synchronisation; it was saved with no change class and an error in the log. (#2994)
- 🐛 A Delta Import no longer fails when the Connector reports an object changed and then deleted under a different Object Type: the deletion now applies to the object JIM holds, as a later change to it. (#2911)
- 🐛 An imported object with no External ID is rejected with a Missing External ID error, rather than imported as a Connected System Object JIM could never match again. (#3013)

### Performance

- ⚡ A Full Import that confirms an export no longer looks up every group member to compare a group whose membership is already current, saving about 20 seconds at 500,000 users. (#2986)
- ⚡ An export's pass for references that resolve later starts its second set of exports alongside the first, so fewer workers sit idle at its start. (#2912)

## [0.18.0] - 2026-11-17

### Added

- ✨ The LDAP Connector provisions on-premises Exchange mailboxes, mail users, mail contacts and mail-enabled groups that an export Synchronisation Rule declares, retrying while Exchange is unreachable; each change shows on the Operations page's Exchange tab. (#2021)
- ✨ A built-in `Legacy Exchange DN` Metaverse Attribute for users and groups, mapped to `legacyExchangeDN`, from which an export Attribute Flow can build a mail contact's `X500:` proxy address. (#2021)
- ✨ Saving a Synchronisation Rule now says when the change takes effect and, for an import rule, how many objects the next synchronisation will process and about how long that takes; the REST API and PowerShell report the same. (#2615)
- ✨ The Connected System page lists changes awaiting synchronisation with **Run now**, and Activities say which run applied each change and why it processed a whole Object Type. (#2615)
- ✨ A Synchronisation Rule scope change's Activity shows what the Configuration Change Preview predicted beside what the synchronisation that applied it did, where the two are comparable; the REST API and `Get-JIMActivity` return it as `PredictionComparison`. (#2618)
- ✨ An Initial Password now sits under the export item that provisioned the account, which shows where it stands as a follow-up (also in the Causality Explorer, the REST API and PowerShell), so an export no longer adds one Activity per account to the Activity list. (#2668)
- ✨ An export run's Activity now counts where its Initial Passwords stand (delivered, retrying, parked and so on), its row on the Activity list shows them at a glance, and the REST API and `Get-JIMActivityStats` return the same counts. (#2021)
- ✨ An export Synchronisation Rule can be scoped by connection, such as "Has user in PANOPLY AD", in the portal, the REST API and PowerShell. A join, disconnect or source deletion moves the identity's scope in the same synchronisation. (#2021)
- ✨ Run Profiles can be disabled and enabled again, in the portal, the REST API and PowerShell; a disabled Run Profile cannot run, and the portal, `Get-JIMRunProfile` and a failed Schedule step say why. (#2740)

### Changed

- 🔄 The Operations page's Schedule step rail names each Run Profile step by its Connected System, so long Schedules fit, with full names on hover; the REST API and `Get-JIMScheduleExecution` add `connectedSystemName` to each step group's `progress`.
- 🔄 On the Connected Systems list, the Password Synchronisation filter is now on the Password Sync column's header, and **Create Connected System** sits in the table's toolbar.
- 🔄 A group membership change now exports only the members added or removed, so a member removed by hand is no longer re-added by the group's next change (with Enforce State on, drift correction still puts it back). A new group is still created with every member. (#2832)
- 🔄 The Activity list and the Operations page fit narrower windows: chips shrink to their icon or tag, long names and Schedule descriptions stay on one line, and the Queued and In Progress tables no longer scroll sideways and match Completed. Hover shows the full detail.
- 🔄 A Connector can now warn about a Connected System's settings without refusing them; the warning shows in the portal, as `settingWarnings` on the REST API's update response, and as a warning from `Set-JIMConnectedSystem`. (#2021)
- 🔄 On Active Directory, the attributes only Exchange may set (`homeMDB`, `msExchRecipientTypeDetails` and five more) are discovered read-only, so no Attribute Flow can write them: written directly, they create no mailbox. They are still imported. (#2755)
- 🔄 Server discovery in the REST API and PowerShell can name the setting it is for (`?setting=`, `Get-JIMConnectedSystemDirectoryServer -Setting`), and each server found carries its version where the directory records one. (#2021)
- 🔄 A change to an import Synchronisation Rule, Attribute Flow or Object Matching Rule now takes effect at the Connected System's next synchronisation, Delta or Full, which processes every object of the affected Object Type. (#2615)
- 🔄 The indicator for changes pending a Full Synchronisation counts only the net change since the last one, and no longer counts what a synchronisation applies by itself or a Full Synchronisation would not apply. (#2615, #2973)
- 🔄 JIM upgrades from v0.16.0 or any later release straight to the latest, skipping the releases in between, and every release is tested that way before it ships. An installation of v0.15.0 or earlier is reinstalled. (#2653)
- 🔄 OpenLDAP: keep the accesslog's purge age (`olcAccessLogPurge`) longer than twice the longest gap between Delta Imports, not once. A Delta Import now takes its watermark from its own partitions' latest write, which can already be almost a gap old. (#2712)
- 🔄 Each LDAP partition now keeps its own Delta Import watermark. After upgrading, the first Delta Import to read each partition reads every object in it once, which also picks up any change a partition-targeted import skipped. (#2715)
- 🔄 A hierarchy refresh selects a partition that a selected Container moves into, since a Container is only in scope while its partition is selected, and lists each partition it selected, with the Containers that moved in, in the portal, the REST API and PowerShell. (#2769)
- 🔄 If an import stops part-way through saving what it read, synchronisation of that Connected System waits until a Full Import completes, rather than acting on a partial import; the Connected System's page, the REST API and PowerShell show when it stopped. (#2521)
- 🔄 A Full Import now saves what it reads in units of up to 2,000 objects, so the Worker's memory no longer grows with the system's size (500,000 users peaked at 2.6 GiB rather than 8.3), and one that stops part-way keeps what it saved for the next to complete. (#2521)

### Fixed

- 🐛 Change history for a deleted multi-valued attribute now shows each value added and removed, rather than pairing them as one value replaced; history recorded before this release whose attribute is already gone still shows the old way. (#2936)
- 🐛 On long lists, the scroll position and the row kept in the page's address no longer drift from what is on screen, at either row spacing.
- 🐛 When two objects share an External ID, a Full Import no longer marks the wrong one deleted, such as one in another partition or awaiting provisioning; it now looks only among the objects it compared. (#2948)
- 🐛 Saving a Connected System's settings, or a synchronisation finishing during an import, no longer restores stale values JIM keeps for its runs, such as a Delta Import watermark from before **Clear Connector Space**, so the next Delta Import re-reads cleared objects. (#2950)
- 🐛 A Full Import that marks an object deleted no longer also records **Export Not Confirmed** against it for a Pending Export the deletion had already removed. (#2521)
- 🐛 JIM now records the name and External ID a target system reports as soon as an export creates, renames or moves an object, so a group the object joins in the same run is no longer given its old name as a member. (#2930)
- 🐛 When a confirming import confirms, or fails to confirm, an export to an object it found unchanged, the execution item it records now names the object's type, so the Activity's breakdown by Object Type counts it. (#2908)
- 🐛 An object leaving one import Synchronisation Rule's scope while another still covers it now gives up that rule's values under **Disconnect from Metaverse**; they no longer outrank the rules still covering it. The join stays, recorded as **Left scope, join kept**. (#2821)
- 🐛 Several import Synchronisation Rules for one Object Type no longer depend on rule order: disagreeing rules report an Ambiguous Match or a new Projection Type Conflict, and an object leaving them all stays joined if a rule that held it says **Remain joined**. (#2823)
- 🐛 When a Metaverse Object's reference resolves only after the rest of a synchronisation, and a Synchronisation Rule takes over the unchanged value, which rule contributed it is now saved. Attribute Priority could otherwise treat the previous contributor as the owner. (#2831)
- 🐛 A cleared or deleted Connected System now reads correctly in the Operations page's Completed list: the system under Connected System, the operation under Run Profile, and, for a clear, what it removed as outcomes.
- 🐛 A confirming import no longer reports **Export Not Confirmed**, and re-exports the change, when an Initial Password or Exchange recipient change is delivered while the import runs; it waits for the next import to read what the delivery wrote.
- 🐛 An export Synchronisation Rule with **Enforce State** no longer corrects drift on objects outside its scope. A lone such rule for an Object Type applied its values to every object of the type, or reported an expression error where its Attribute Flow could not evaluate.
- 🐛 Two enabled export Synchronisation Rules covering one identity in one Object Type no longer fail a page of a synchronisation: JIM exports nothing there for it, reports **Export Rules Overlap**, and warns when either rule is saved. (#2820)
- 🐛 A person moving between two export Synchronisation Rules that provision the same Object Type, such as Contractor to Staff, now keeps their account: the rule now covering them takes it over instead of it being deleted or disconnected. (#2822)
- 🐛 An import Synchronisation Rule scoped away from objects an export rule provisioned no longer disconnects them, which made JIM provision them again on every run. Leaving an import rule's scope now withdraws only the values that rule brought in. (#2021)
- 🐛 The Behaviour Impact preview no longer says that disabling a Synchronisation Rule clears the values only it contributed. They are kept, ready for the rule to be enabled again; values another rule also contributes pass to that rule.
- 🐛 `New-JIMSyncRule` now writes the warnings the save raises, such as an Attribute Flow expression that reads an attribute the Object Type does not have, as `Set-JIMSyncRule` already did.
- 🐛 A synchronisation's completion message and processed count now report the objects it processed, instead of the handful its final export review looked at (a million-object run read "1 objects ... avg 0 obj/s"). (#2790)
- 🐛 Cancelling the confirmation after moving a Connected System's Object Matching switch between Simple and Advanced now puts the switch back; before, it kept showing the mode that was never applied.
- 🐛 A schema refresh now lists an attribute that became harder to write, and flags each Attribute Flow writing one that became read-only, so **Apply & Disable Dependents** disables it. Before, the change applied silently and the flow kept writing it. (#2755)
- 🐛 A setting added to a Connector since JIM was installed now shows on the Settings tab where the Connector places it, rather than at the end of its section under whichever heading came last.
- 🐛 `Resume-JIMPendingPasswordChange` and `Stop-JIMPendingPasswordChange` now act on every piped change; given changes from several Connected Systems, they acted only on the last one's system and silently skipped the rest. `-ConnectedSystemId` no longer binds from the pipeline.
- 🐛 **Retry shown** and **Cancel shown** on the Passwords tab now act only on the changes the search box has narrowed the list to, rather than on every change matching the other filters; the REST API's and PowerShell's queue actions honour their search text the same way. (#2725)
- 🐛 The SQL Object Types editor's name pickers keep the first key typed, and take a name once it is chosen, Enter is pressed or focus moves on, so **Add column** no longer adds a column named after the first letter typed. (#2570, #2627)
- 🐛 People JIM creates or changes outside synchronisation, such as the initial administrator at first sign-in, now reach their accounts at the next synchronisation, changed and removed values included; the run's review step is now called **Export Review**. (#2615)
- 🐛 An object that leaves an import Synchronisation Rule's scope under the Disconnect action is now actually disconnected rather than staying joined, and is no longer deprovisioned when its Metaverse Object is deleted as a result.
- 🐛 An Activity's **CSOs Disconnected** figure now includes objects that left an import Synchronisation Rule's scope, so it agrees with the outcome counts beneath it. (#2629)
- 🐛 When a Synchronisation Rule starts or stops contributing to a Metaverse Attribute, the other rules contributing to it now record their renumbered priorities in their own Configuration History, instead of showing them later as changes nobody made. (#2630)
- 🐛 Changing an Attribute Priority order now says which Object Types the next synchronisation, Delta or Full, processes in full: the portal says so before you save rather than calling for a Full Synchronisation, the REST response lists them, and the cmdlets warn. (#2650)
- 🐛 A Delta Import that reads every object instead of its changes, as one with no watermark to continue from does, now marks the objects no longer there as deleted, within the Run Profile's deletion limits, rather than leaving them in JIM until a Full Import. (#2720)
- 🐛 An import that reads one LDAP partition, Full or Delta, no longer moves another partition's Delta Import starting point, so partition-targeted Delta Imports no longer skip changes. (#2715)
- 🐛 Clearing the Connector Space of a SQL or SCIM Connected System now removes its Delta Import watermark too, so the next Delta Import reads every object and rebuilds the Connector Space rather than only what changed. (#2724)
- 🐛 Importing a Connected System's hierarchy through the REST API or PowerShell no longer fails when a partition removed from the directory still holds objects; the partition is removed and its objects are kept. (#2723)
- 🐛 A partition-targeted import now detects the deletion of objects first imported by an unscoped Run Profile or provisioned by JIM, and retries a provisioned object no import has confirmed: JIM records each object in the partition it is in. (#2723)
- 🐛 A hierarchy refresh that fails while saving now finishes its Activity as failed with the reason, instead of leaving it in progress for ever, and reports the save's own error rather than one raised while recording it. (#2742)
- 🐛 Refreshing a Connected System's hierarchy now removes the partitions and Containers it no longer holds, with the Containers beneath them, where it reported them removed but kept them; the **Scope** tab's Refresh now asks before discarding unsaved selections. (#2743)
- 🐛 A hierarchy refresh that removes a partition a Run Profile targets no longer silently widens that Run Profile to every selected partition: you choose to disable those Run Profiles, or cancel the refresh. (#2740)
- 🐛 A hierarchy refresh keeps a Container moved to another partition, even a new one, or beneath a new Container, with its selection and scope, and reports the move, naming both partitions; it no longer vanishes or returns unselected. (#2763, #2769)
- 🐛 A deleted Connected System Object's history no longer includes the deletion of another object that once held the same external ID. (#2669)
- 🐛 After an export, JIM records a group's members by the object each one names, not by distinguished name, so a member sharing a stale or recreated object's name, or differing from it only in letter case, is recorded correctly and not exported again. (#2803)
- 🐛 Deleting a Metaverse Object, from any source, or a Connected System Object during synchronisation now writes the deletion and its change history record together, so a failure part-way can no longer leave an object deleted with no record of it. (#2669, #2807)
- 🐛 After a successful export, a Connected System Object's exported values are now recorded all at once or not at all, so a failure part-way no longer leaves some missing until the next confirming import. (#2894)
- 🐛 `Register-JIMIdentityProvider` run as a Keycloak service account now says what Keycloak 26.8.2 and later need, the `kc-admin-api` client scope on that client, instead of failing with a bare 401; the Keycloak guide covers the step. (#2785)
- 🐛 An export sending several batches at once could finish successfully even though a batch's Run Profile Execution Items had failed to be recorded; it now fails, as an export sending one batch at a time already did. (#2902)

### Security

- 🔒 JIM moves to .NET and ASP.NET Core 10.0.15, fixing CVE-2026-111497, an out-of-bounds write in the runtime's Brotli decoder (fixed in 10.0.14), and the ASP.NET Core vulnerabilities CVE-2026-114146, CVE-2026-114147 and CVE-2026-114149 (fixed in 10.0.15).
- 🔒 JIM no longer keeps a plain-text copy of its OpenID Connect client secret in the database; the copy it wrote at every start is removed on upgrade, and the encrypted copy JIM uses is unchanged. (#2684)
- 🔒 Connector credentials entered in the portal, such as an LDAP Connector password, are now encrypted at rest, as the REST API's already were; existing ones are encrypted when JIM next starts, and JIM refuses any stored credential it finds unencrypted. (#2680)

### Performance

- ⚡ Imports use less memory: a confirming import loads its Pending Exports batch by batch, each imported attribute holds one list of values, and the Worker reclaims memory as it goes, so a 500,000-user Full Import peaked 2.5 GiB lower. (#2521)
- ⚡ Full Imports from LDAP directories other than Active Directory hold one page of objects at a time and process it while the next is read: 500,000 users took 147 seconds rather than 185, with about 1.2 GiB less memory. (#2521)
- ⚡ Imports of large or many-paged systems finish sooner: a Full Import finds missing objects a thousand at a time, progress is written at most once a second, and group memberships are compared with one External ID lookup per page. (#2521)
- ⚡ Large groups and multi-valued attributes no longer slow down with the square of their size when loaded, compared, checked for drift or shrunk: a synchronisation page holding a 500,000-member group went from over a minute to seconds. (#2598, #2645, #2658, #2664, #2666, #2672)
- ⚡ Synchronising very large groups takes far less memory and work: a page ends at 100,000 values, Drift Detection asks the database which members disagree, unchanged Metaverse Objects are not rewritten, and member names are looked up once per run. (#2818, #2831, #2934, #2939)
- ⚡ Writing to large Connected Systems does less database work: new ids are time-ordered, and the attribute value indexes are leaner (two removed, the rest smaller), making value writes up to a third faster. (#2864, #2868, #2871, #2929)
- ⚡ Imports and synchronisations spread their writes, change history and queued group membership changes included, across several database connections sized by how many values they hold: medium batches write about 2.4 times faster on a 16-core server. (#2669, #2872, #2909, #2919)
- ⚡ Full and Delta Synchronisations write each page's history all at once while the next page is processed, saving about 157 seconds of a 500,000-person Full Synchronisation; a failed run no longer leaves a page's history half-written. (#2874, #2924)
- ⚡ Synchronisations that join or project many objects look up the identities a page matches in a few queries rather than one per object, which took about 90 seconds of a first Full Synchronisation of 500,000 people. (#2020)
- ⚡ The first Full Synchronisation after an initial Full Import is faster: its last step, which looks for objects created while it ran, no longer loads every object again only to set it aside, which took 90 seconds at 500,000 objects. (#2861)
- ⚡ Synchronisation is faster with the bundled PostgreSQL, which now runs with JIT compilation off; with 500,000 users some synchronisations ran 13% faster. With your own PostgreSQL server, run `ALTER DATABASE jim SET jit = off;` to do the same. (#2834)
- ⚡ Delta Imports of large systems start faster and use less memory: JIM looks up only the objects each page returns, checks deletions only against Object Types it holds, and compares changed group members in the database. (#2705, #2817, #2835)
- ⚡ Confirming imports are much faster on large groups: they recognise a group held exactly as imported, check memberships against a lookup, and confirm exports against the objects just saved; one page with a 500,000-member group took 285 seconds. (#2836, #2850, #2908)
- ⚡ OpenLDAP Delta Imports find their starting point faster, reading only what the accesslog gained since the last watermark and the selected partitions' changes first, saving up to 12 seconds per import at 500,000 objects. (#2704, #2712)
- ⚡ Exports to 389 Directory Server and OpenLDAP are faster: on schema import JIM now sets a higher Export Concurrency and more parallel batches (16 and two for 389 Directory Server, 8 and four for OpenLDAP); a value you have set yourself is kept. (#2897)
- ⚡ Exports sending several batches at once keep them busy: each batch's results are recorded concurrently, the largest groups start first, and the next groups are prepared while earlier ones are written, saving minutes in a 500,000-object initial load. (#2605, #2902, #2905)
- ⚡ Exports to large groups read and record only the members each batch changes, mark sent changes in one statement, and record resolved references as each batch finishes: one 200,000-member group's batch went from 2.8 seconds to 50 ms. (#2813, #2816, #2851, #2852)
- ⚡ Exports that follow a large synchronisation no longer stall at the start: each batch reads only its own queued changes and checks each once, saving about 50 seconds of a 500,000-person leaver export. (#2884, #2915)
- ⚡ Exports that create many objects write each new object once and read Initial Password and External ID settings once per run rather than per batch. (#2895)
- ⚡ Imports and exports no longer re-read change history to resolve references: an export records each reference as it writes it, saving 164 seconds after the first export of a 500,000-object system. (#2690, #2700, #2706)
- ⚡ Leaver cohorts process far faster: deletions take a few statements per page, leavers' large groups are not re-read, and deleting people, accounts or a Connector Space no longer rewrites the history and Activities naming them. (#2669, #2670)
- ⚡ Deleting an attribute no longer rewrites the change history naming it, and change history writes no longer wait on one another. (#2931)

### Removed

- 🗑️ The Card view of a Synchronisation Rule's Attribute Flows is gone; the table is the only view, and the saved view preference is no longer used.


## [0.17.0] - 2026-10-29

### Added

#### Generated Values and derived Attribute Flows

- ✨ JIM can now generate unique values such as account names, employee numbers and badge codes: a **Generated Value** Attribute Flow adds a number only if a value is taken, or uses a forward-only sequence or a random token, and keeps each value once issued. (#242)
- ✨ Generated values are never reissued by default: a leaver's value goes into a retired values register, viewable from the Attribute Flow, REST or `Get-JIMRetiredGeneratedValue`, so it can never pass to someone new. (#242)
- ✨ Before choosing a value, JIM checks the LDAP directories, SCIM services and SQL databases it is exported to, catching accounts it does not import or created since the last import; the Attribute Flow shows how each is checked and can exclude one. (#242, #1941)
- ✨ In Active Directory that check also looks in every object's `proxyAddresses`, and in a multi-domain forest it reaches forest-wide attributes such as `userPrincipalName` and `mail` through the new **Global Catalog Server** setting. (#1940)
- ✨ When a target refuses a generated value as already in use, JIM corrects it (`joe.bloggs` becomes `joe.bloggs1`) and carries the new value to every target; if another system already uses it, the export waits for a decision. Collision Remediation can be switched off. (#242)
- ✨ The **Generated Values** tab under Operations lists values waiting for a decision, with **Allow the rename…** and **Try again**; also via REST, `Get-JIMGeneratedValueDecision`, `Approve-JIMGeneratedValueRename` and `Reset-JIMGeneratedValueDecision`. (#242)
- ✨ A generated Account Name is issued only when the Email and User Principal Name built from it are free too, and a value built from a generated one has a **Keep unique** switch so that a target refusing it corrects the Account Name. (#2014, #2023)
- ✨ An import Attribute Flow can derive one Metaverse attribute from others with `mv["..."]`, such as Email from Account Name: JIM evaluates them in dependency order in one synchronisation, shows each flow's step, and refuses a loop when you save. (#1750)

#### Expressions

- ✨ New expression functions `HasValue`, `IsMatch`, `RegexReplace` and `RegexExtract`, plus `Count`, `Min`, `Max` and `Where` for Multi-Valued attributes, and an optional `ignoreCase` on `StartsWith`, `EndsWith` and `Contains`. (#2053)
- ✨ A new `ParseDate(text, format)` function reads a date written in any form, such as `ParseDate(cs["startDate"], "dd/MM/yyyy")`; text that does not match is an error, so an unexpected form never clears the attribute. (#2153)
- ✨ The expression editor highlights syntax, suggests functions and attribute names as you type, explains the parameter you are on, and gains **Insert function**, a browsable list of every function. (#2053)
- ✨ Scripts can list the expression functions, with each one's signature, parameters and an example: `Get-JIMExpressionFunction -Name '*Date*'`, or REST. (#2253)
- ✨ `Test-JIMExpression` and the REST expression tester return `ResultLines`, the result exactly as the portal's tester shows it. (#2179)

#### Scoping and Object Matching

- ✨ Scoping Criteria and Predefined Searches gain **has a value** and **has no value** for every attribute type, and scoping gains **matches pattern** and **does not match pattern** for text, using a regular expression checked when you save. (#2053)
- ✨ A Scoping Criterion can compare a value an expression computes, such as `Lower(Trim(cs["department"]))`; an object it cannot decide is left as it is with an error, never scoped on a guess. (#2054)
- ✨ Object Matching Rules can match on an expression, so identifiers formatted differently between systems still join: `"E" + Trim(cs["employeeId"])` finds `E1007` from `1007`. (#2052)
- ✨ A join says which Object Matching Rule matched and on what value, on the Activity item, the Connections tab and in Sync Preview, and an **Ambiguous Match** lists, and links, every Metaverse Object it found. (#2052)
- ✨ Connected System attributes say whether their values are case-exact, discovered from LDAP, Active Directory, SCIM and SQL schemas and adjustable on the Schema tab, REST or `-CaseExact`; new Object Matching Rules on them respect case. (#2051)

#### Testing configuration before it runs

- ✨ The Attribute Flow, Generated Value and Object Matching Rule testers, and a new scope tester, run exactly as a synchronisation does, on typed sample values or a real object, as of any date. Also via REST, `Test-JIMExpression`, `Test-JIMScope` and `Test-JIMMatchingRule`. (#2055)
- ✨ Save test cases on a Synchronisation Rule's new **Tests** tab: inputs, and the result an Attribute Flow, Generated Value, scope or Object Matching Rule should give. Saving a change that breaks one asks first. Also via REST and `Invoke-JIMConfigurationTest`. (#2055)
- ✨ Test an Example Data Template attribute's expression with sample values before generating anything, via REST or `Test-JIMExampleDataExpression`. (#2055)
- ✨ The portal now shows a Synchronisation Rule save's warnings about its Attribute Flows, as the REST API and PowerShell already did. (#2055)

#### Seeing why JIM did something

- ✨ The Causality Explorer follows one story across objects and runs: open it from any object or execution item to see every run that touched it and why, and share the view as a link. (#2100)
- ✨ An execution item's Lineage shows what its change went on to cause in later runs, down to the accounts and Groups it reached and where each branch stopped; also via `Get-JIMActivityExecutionItem -Causes` and `-Consequences`, and REST. (#1811)
- ✨ A Pending Export shows which synchronisation runs queued it and why; also via REST and `Get-JIMPendingExport -QueuedBy`. (#2100)
- ✨ A grace-period deletion's Activity links back to the run that scheduled it, and **Deprovision queued** and **Disconnected from target system** outcomes name the export Synchronisation Rule that decided them. (#1811)
- ✨ The Metaverse Object Table view is now **Inspect**, showing where every value came from and why it beat the other sources; also on the Changes tab, Pending Export detail, REST and `Get-JIMMetaverseObjectProvenance`. (#399)
- ✨ Values JIM sets outside synchronisation say where they came from instead of **Source not recorded**: the sign-in token claim they were read from, such as `given_name`, or **Set by JIM**. (#2472)
- ✨ A Metaverse Object's Connections tab explains how each connection joined and whether scoping still includes it, and a new **Not connected** section says why it has no account in a target system and what would bring it into scope. (#348)
- ✨ Find changes across every Metaverse Object by how their attributes changed, such as everyone disabled this month, on the new Object Changes page, and select one to see it in full; also via REST and `Search-JIMMetaverseObjectChange`. (#1901, #2460)
- ✨ See which references an import could not link and why, with the likely cause and next step, on the object and its execution items; the Connected System page counts them and shows what would fix them. Also via REST and PowerShell. (#959)
- ✨ An import's execution item lists every value a Connector could not read under **Attribute Values Not Imported**: what came in and why it was refused. (#2066)
- ✨ An import's Activity says what range a Delta Import read, or where a Full Import left the next one to start, in the Connector's own terms.
- ✨ Scripts can read everything an execution item page shows, even after the object is deleted, including its error and stack trace: `Get-JIMActivityExecutionItem -IncludeOutcomes -IncludeChanges`, or REST. (#2032, #2033)
- ✨ REST and `Get-JIMMetaverseObject` return a Metaverse Object's Created By and Last Updated By. (#348)

#### Previewing changes

- ✨ Preview what a Full Synchronisation of a Connected System would do, from the pending configuration notice, a Run Profile, REST or PowerShell: every change, here and in the systems it reaches, per object. (#1530)
- ✨ Preview what deleting a Connected System would do (values taken over or cleared, identities made eligible for deletion, downstream corrections) from its Danger Zone, `New-JIMConfigurationChangePreview -Deletion` or REST; the deletion records the preview it was made from. (#134)
- ✨ JIM warns when a Connected System projects into an Object Type deleted When Authoritative Source Disconnected without being one of its sources. (#1256)

#### Sign-in and identity providers

- ✨ Register JIM with AD FS or Keycloak in one command: `Register-JIMIdentityProvider` creates what the SSO guides describe and returns the `JIM_SSO_*` values; run it again to repair drift, or with `-WhatIf` to see it. (#2364)
- ✨ JIM signs people in through an identity provider whose HTTPS certificate comes from your own certificate authority: trust it with `Add-JIMCertificate -FromIdentityProvider`, REST or the portal, with no rebuild or restart. (#2363)
- ✨ Each Trusted Certificate is trusted for Connectors, for sign-in, or both, and removing one sign-in depends on asks first; existing certificates stay trusted for Connectors only. (#2363)
- ✨ When JIM cannot trust its identity provider, a **Sign-in is unavailable** page explains why with the fix filled in, and signed-in administrators are warned before new sign-ins fail. (#2363)
- ✨ When a setting does not match what the identity provider sends, sign-in names the setting, the value expected and the value received, instead of **Something went wrong**; `Get-JIMSignInDiagnostic` lists every problem. (#2443)
- ✨ Sign people in by a Guid Metaverse Attribute such as **Object GUID**, so AD FS administrators sign in as the objects Active Directory synchronisation created. (#2438)
- ✨ AD FS no longer needs `JIM_SSO_VALID_ISSUERS`: JIM accepts API tokens from the `access_token_issuer` the identity provider publishes as well as its `issuer`. (#2440)
- ✨ Each sign-in keeps an administrator's Display Name, First Name, Last Name, User Principal Name and Email current from the identity provider, unless a Synchronisation Rule supplies them. (#2383, #2439)
- ✨ The REST API and `Get-JIMActivity` return a failed authentication's reason, client IP, attempt count and timing, so a SIEM can tell a forged-token spray from one expired token. (#2108)

#### Connectors

- ✨ Configure a SQL Connected System's Object Types in the portal instead of writing a JSON document, choosing tables, views and columns from the database itself, with its primary and foreign keys offered as anchors and references; **View as JSON** marks each problem on its line. (#2570)
- ✨ See what a SQL database contains (its tables and views, a table's columns and keys, or the columns a SELECT would return) with `Get-JIMConnectedSystemCatalogue` or REST. (#2570)
- ✨ A refused server certificate shows its chain and where JIM found each certificate, and **Choose what to trust** offers any of them, recommending the root because it survives renewals; REST and `Get-JIMConnectedSystemServerCertificate` return the chain. (#1914)
- ✨ An Oracle Database connection over TCPS can use a server certificate from your own certificate authority, trusted from the failed connection test or **Admin > Certificates**. (#2581)
- ✨ Identity providers can push Users and Groups to JIM over SCIM 2.0 (Preview): the new JIM SCIM 2.0 Service Provider Connector gives a Connected System its own SCIM endpoint and keys, and an Activity per key every 15 minutes counts what arrived. (#124)
- ✨ LDAP schema discovery on OpenLDAP, 389 Directory Server and other RFC 4512 directories offers operational attributes such as `pwdFailureTime`, `createTimestamp` and `memberOf`, read-only. (#2153)
- ✨ Directory servers discovered over REST or `Get-JIMConnectedSystemDirectoryServer` name the setting they fill, so a script can set a Preferred Domain Controller in one step. (#2456)
- ✨ A File Connector column can hold several values, separated by the Multi-Value Delimiter: set it on the Schema tab, REST or `-Plurality`. (#2186)
- ✨ A Full Import Run Profile can **Allow Object Type Changes**, importing an object under its new Object Type and retiring the old one, and the schema preview warns when a selection would re-type objects already imported. (#2049)

#### Dates and multi-valued attributes

- ✨ Multi-valued date attributes import every value from every Connector, such as OpenLDAP's `pwdFailureTime`. (#2153)
- ✨ Each date attribute has a **Date Resolution**, the finest step of time its Connected System keeps, so dates export and compare at it and never re-export forever. (#2153)
- ✨ Widen a single-valued Metaverse Attribute to multi-valued while Metaverse Objects hold values, keeping every value. (#2153)

#### Operations and administration

- ✨ JIM warns when it is running short of memory: the Worker stops its running work before it would be killed part-way, its Activity says why, and the Operations page and `Get-JIMServiceHealth` show each service's memory. (#2487)
- ✨ Filter Pending Exports by change type as well as status, in the portal, REST and `Get-JIMPendingExport -ChangeType`.
- ✨ Create, edit, duplicate and delete Data Generation Templates in the portal, including duplicating a built-in template to customise it; copying is also via REST and `Copy-JIMExampleDataTemplate`. (#1466)
- ✨ A portal page's info button links to the documentation that explains it, and detail pages gain one of their own. (#1454)
- ✨ Each release publishes `jim-release-X.Y.Z.tar.gz.sha256`, so an air-gapped bundle can be checked before it is carried into the site. (#1942)

### Changed

- 🔄 A Full Synchronisation now evaluates every Connected System Object on every run, changed or not, correcting anything a Delta Synchronisation missed and applying JIM upgrades to existing data. It takes longer, so schedule Delta Synchronisation for routine runs. (#891)
- 🔄 API keys are now sent as a bearer token (`Authorization: Bearer jim_ak_...`), as SSO access tokens are; `X-API-Key` is no longer accepted, so update scripts that set it and upgrade the PowerShell module with JIM. (#2088)
- 🔄 Five built-in Metaverse attributes now use Proper Case names like the rest: **Object GUID**, **Object SID**, **SID History**, **Street Address** and **Web Page**. Reinstall rather than upgrade an existing installation, which would add the new attributes beside the old.
- 🔄 With AD FS, the portal asks for JIM's Web API as its resource with the `allatclaims` scope, so the Web API's claim rules shape portal sign-in too: permit `allatclaims` to JIM's server application in AD FS, or sign-in is refused. (#2439)
- 🔄 The bundled PostgreSQL's memory is now set in `.env` or `jim-config.yaml` (`JIM_DB_SHARED_BUFFERS` and four more), which `setup.sh --upgrade` sizes to the host. Upgrading on Podman, or by hand on a host over 4 GB, add them, or the database uses 4 GB defaults. (#1943)
- 🔄 JIM never gives up on a Pending Export: one the Connected System refuses, or that an import never confirms, is attempted again at every export run and reported until the cause is fixed, with **Failing Since** and a **Failing only** filter. (#2119)
- 🔄 The Operations page's Queue and History tabs are now one **Activity** tab: queued, running and finished work in time order, with full progress for every run, including parallel Schedule steps, and estimated start and finish times. (#2549)
- 🔄 The LDAP Connector discovers INTEGER attributes on OpenLDAP, 389 Directory Server and other non-Active Directory directories, such as `uidNumber`, as Long Number, so values beyond 2,147,483,647 import; map them to Long Number Metaverse Attributes. (#2154)
- 🔄 Delta Import from OpenLDAP no longer needs the accesslog to record old values (`logold`), which on directories with large groups logged the whole member list on every membership change, so you can turn it off. (#1066)
- 🔄 An LDAP object that starts importing under another Object Type is now refused as **Object Type Changed** and the existing object kept, instead of being imported again and the first retired, which could deprovision it everywhere. (#2049)
- 🔄 **Max detected deletions** and **Max detected deletions percent** can be set on a Delta Import Run Profile: one that reports more deletions than a limit marks none of them deleted and warns until you act. (#2089)
- 🔄 A Delta Import from Keycloak's SCIM API reads every resource and says why on the Activity, because Keycloak leaves a resource's last-modified date alone for most changes, so a filtered import missed them. (#2094)
- 🔄 Deleting, unassigning or renaming a Metaverse Attribute, or deselecting a Connected System attribute, is refused while a Scoping Criterion or an Expression still reads it, naming each one; JIM no longer removes Scoping Criteria for you. (#2265)
- 🔄 Saving an Attribute Flow or Example Data Template refuses an expression that does not parse, reads the wrong side or an unknown attribute, or returns a type its target can never hold; one left unchanged only warns. (#2055)
- 🔄 Saving an Object Matching Rule that could never match, such as one comparing attributes of different types, is refused with the reason. (#2052)
- 🔄 Expressions read every value of a Multi-Valued attribute, in a fixed order: transforms apply to each value, comparisons such as `StartsWith` are true when any value is, and several values where one is needed is an error. (#2053)
- 🔄 Scoping Criteria on a multi-valued attribute such as `objectClass` test every value, not whichever loaded first, so an object's scope no longer depends on value order. (#1923)
- 🔄 Predefined Search *does not* operators match as Synchronisation Rule scoping does, needing a value and no match. (#1962)
- 🔄 A criterion compared with an empty value is no longer accepted; use **has no value** or **has a value**, which existing criteria relying on an empty value have been converted to. (#2053)
- 🔄 Example Data dependencies use scoping's operators and names: `GreaterThanOrEqual`, `LessThanOrEqual` and `Like` become `GreaterThanOrEquals`, `LessThanOrEquals` and `Contains`, and each compares as the attribute's own type. (#2053)
- 🔄 `mv["..."]` in an import Attribute Flow expression now reads the Metaverse Object, where it read nothing; review any import expression that already reads `mv`, as it now derives a value. (#1750)
- 🔄 Expression `StartsWith` and `EndsWith` compare character by character, as `Eq` does, so a hidden character such as a soft hyphen no longer counts as a match. (#2051)
- 🔄 Expressions handle dates the same on every server whatever its language: dates are written as `2026-03-15 10:30:00Z`, and text is read as a date only in ISO 8601, so `03/04/2024` is refused rather than guessed at. (#2153)
- 🔄 The REST API returns every date attribute value in UTC, ending in `Z`, and expressions read every date in UTC, whatever the server's time zone. (#2153)
- 🔄 Exported dates keep their fraction of a second where the target holds one, on LDAP and SCIM; refresh existing schemas to pick up date resolutions. (#2153)
- 🔄 A Boolean attribute is always single-valued: a schema refresh or type override makes a Boolean Connected System attribute single-valued, and SCIM no longer discovers `roles.primary` and its siblings. (#2153)
- 🔄 On import, identifiers declared case-exact are told apart by case, and every other identifier, now including a Secondary External ID, ignores case. (#2051)
- 🔄 Names you give JIM ignore case across the REST API and PowerShell, such as an attribute name in a filter, a Connected System or Run Profile in an Activity filter, or a Predefined Search URI. (#2051)
- 🔄 Object Matching Rules created through the REST API or PowerShell take the portal's default: they ignore case unless a source attribute is case-exact. Existing rules are unchanged. (#2051)
- 🔄 An object whose values match different Metaverse Objects, such as two email addresses held by two people, is now an **Ambiguous Match** instead of joining whichever value was checked first. (#2052)
- 🔄 A password propagated to every configured system leaves Password never expires as each account has it, and the REST API and PowerShell refuse Never expires unless the accounts are named. (#2159)
- 🔄 Setting a password without choosing to enable the account, on an account still waiting for its first password, enables it as its Synchronisation Rule's Initial Password says. (#2160)
- 🔄 An Initial Password's **Enable the Connected System Object once the password is set** applies only where no export has written the account's enabled state, and off leaves the account as created rather than disabling it. (#2064)
- 🔄 When Active Directory refuses to enable an account that has no password, the export reports **Password Required** with the remedies, instead of an unhandled error. (#2039)
- 🔄 An export refused because a value such as an account name or email address is already in use is recorded as **Value Already in Use**, and completes the Activity with a warning. (#242)
- 🔄 An import's unresolved reference error counts every reference the object was left with, per attribute, and is headed **Reference Unresolved**. (#959)
- 🔄 A run or Connected System deletion made on an out-of-date preview records the preview and what overtook it; the portal asks before running from one, and PowerShell and the REST API warn. (#2022)
- 🔄 A Configuration Change Preview's summary shows one row per attribute when each object has values of its own, with each value named in the drill-down. (#1935)
- 🔄 Reviewing export scope after a rule change records an execution item only for objects it provisions or deprovisions, named after the Metaverse Object. (#1925)
- 🔄 `New-JIMConfigurationChangePreview` writes Warning-severity findings with `Write-Warning`, not `Write-Verbose`, so a script running with `-WarningAction Stop` stops on them. (#2049)
- 🔄 REST: deleting a Synchronisation Rule or one of its Attribute Flows returns 200 with the affected counts instead of an empty 204, and saving a whole Synchronisation Rule returns any save warnings. Scripts expecting 204 need updating.
- 🔄 The Connections tab names each object by its Secondary External ID where it has one, such as an LDAP distinguished name; REST and `Get-JIMMetaverseObjectConnection` return it and the External ID in place of `displayName`.
- 🔄 A Metaverse Object Type created over the REST API or with `New-JIMMetaverseObjectType` defaults to **When Last Connector Disconnected**, as in the portal, rather than **Manual**. Existing types keep their rule.
- 🔄 Change history returns each changed attribute's first ten value changes and a `valueChangeTotal`, rather than all 600,000 for a large group; page the rest with `Get-JIMConnectedSystemObjectChangeValue`, `Get-JIMMetaverseObjectChangeValue` or REST. (#2498)
- 🔄 **Resolving cross-page references** counts its progress in reference values rather than objects, so its rate and time remaining reflect a large group's real cost; the progress endpoint reports this as `countUnit`. (#2492)
- 🔄 `Start-JIMSchedule` and `Stop-JIMScheduleExecution -PassThru` return the Schedule Execution with its `StepDisplay`, as `Get-JIMScheduleExecution` does. (#1083)
- 🔄 A misspelt field in a SQL Connector Object Types document is named with the field you most likely meant ("Did you mean 'anchorColumns'?"), instead of a message naming internal types. (#2570)
- 🔄 The Attribute Flow dialog shows a **Try it** pane beside its settings, whose result follows as you type and as the settings change. (#2471)
- 🔄 **Initiated By** reads the same on every page, naming and linking the Schedule that started a run, and an execution item's **Operation** shows what was done even when it failed. (#2066)
- 🖥️ Who or what did something, and what an Activity acted on, are shown as linked chips across the portal: a Synchronisation Rule with its Connected System, a Schedule, a person as their Metaverse Object, an API key, or System.
- 🖥️ Lists show when a search, sort or filter is slow to answer, with a progress bar and the old rows faded until results arrive.

### Removed

- 🗑️ The Pending Export **Failed** status, its five-attempt limit and the wait between attempts are gone, as are `maxRetries`, `nextRetryAt` and `-Status Failed`; Pending Exports left Failed are queued again on upgrade. (#2119)
- 🗑️ The Worker no longer loads every Connected System Object into memory before it takes work, so it starts sooner and holds less memory; the `JIM_CACHE_WARM_PARALLELISM` setting is gone. (#2246)
- 🗑️ The File Connector no longer reads a repeated column header (`member,member`) as a multi-valued attribute and refuses such a file, naming the column; put the values in one column, separated by the Multi-Value Delimiter. (#2186)
- 🗑️ Export, Full Synchronisation and Delta Synchronisation Run Profiles no longer take a **File Path**, which did nothing: an export always writes to the Connected System's **File Path**. REST and `-FilePath` refuse it, and stored values are cleared on upgrade.
- 🗑️ Example Data Template attributes can no longer name a Connected System attribute, which produced nothing; `-ConnectedSystemObjectTypeAttributeId` and its REST field are gone.
- 🗑️ Data Generation Template attributes no longer take a **Boolean random** setting, which never changed what was generated; `-BoolShouldBeRandom` and its REST field are gone. (#2436)
- 🗑️ The `CollectionContains` expression function is removed: `Eq()` is now true when any value of a Multi-Valued attribute is equal, which is what it did. (#2053)
- 🗑️ Four Service Settings that did nothing are gone, on upgrade too: **Maintenance mode**, **Credential encryption** (always on), **Verbose no-change recording** and **SSO unique identifier claim type** (**SSO claim type** is the one JIM uses). (#2101)

### Fixed

- 🐛 The API reference's **Try It** signs in with the public client the PowerShell module uses (`JIM_SSO_PUBLIC_CLIENT_ID`), and asks for JIM's API in the form your identity provider issues it, so an OAuth sign-in returns a token JIM accepts. Before, it used the portal's confidential client, whose token request a browser cannot make. `Register-JIMIdentityProvider` now registers the redirect URI **Try It** needs, the API reference page at `/api/reference/`, and for Keycloak its web origin; the AD FS guide gives the CORS commands. The API reference's Content Security Policy lets it reach your identity provider's token endpoint, which browsers refused before. (#2594)
- 🐛 A running Activity's progress no longer reads "Finishing up" while objects are still being processed. A run slowed by large objects, such as groups with many members, used to show it from as early as 95%; its rate and time remaining now slow down instead, and "Finishing up" appears only once every object has been counted.
- 🐛 Enforce State corrects an Active Directory account's attributes while its Initial Password is still being delivered. Before, the whole account was skipped until the delivery, so a value changed in the directory in that window was put back a synchronisation late, or not until the account next changed. The enabled value JIM holds back until the password arrives is still never re-sent. Synchronisation previews propose the same corrections. (#2501)
- 🐛 The API reference's **Try It** signs in through your identity provider in released images. Before, choosing OAuth sent the browser to placeholder addresses written when the image was built, so only API keys worked. JIM now gives the document its identity provider's real endpoints as it serves it, and serves it unchanged when the identity provider cannot be reached. (#2544)
- 🐛 The Worker no longer logs an Entity Framework warning that a query "may lead to unpredictable results" when it completes an Activity or reads change history date ranges. The queries were always correct; they now say so.
- 🐛 An export's **Exporting deferred changes** step now shows its progress throughout, saying what it is loading, resolving and saving, and ends at its total. It sat at 0% while it prepared, then stopped one batch short.
- 🐛 The side panel for a finished run on the Operations page's **Activity** tab now shows why it completed with a warning, beneath its status, where it showed the status alone and the reason was only on the Activity page.
- 🐛 A portal tab that stops responding, such as one frozen in the background, no longer leaves errors in JIM.Web's log when its page is closed. Lists now finish closing cleanly, and the remaining "Unhandled exception in circuit" entry is logged as a warning, as it already was for a browser that had disconnected.
- 🐛 A member removed from a group in a Connected System is now removed from its Metaverse Object when the group also references an object JIM never joins, such as a contact or a member out of every Synchronisation Rule's scope. Before, any such reference stopped every removal from that group flowing, on Full and Delta Synchronisation alike.
- 🐛 A synchronisation's Activity and completion message count the objects it synchronised, not the reference values its cross-page reference step resolved: a run over 790,007 objects reported 4,352,113.
- 🐛 A reference to an object JIM never joins no longer logs a warning each time a group holding it is synchronised; each run logs one summary line instead.
- 🐛 An Oracle Database connection that fails during negotiation now names the cause, such as `ORA-12660` for a server that will not encrypt the way JIM requires, instead of only the driver's generic `ORA-50201` "failed to parse connect string", which pointed at a host and service name that were right (#2584).
- 🐛 `Get-JIMFileSystemItem` and the REST file system listing now say what they do with no path: they list the first allowed root directory, `/connector-files`, not the allowed roots; `-Roots` lists those.
- 🐛 The SQL Connector can now be configured in the portal: its required **Object Types** setting showed "Unknown setting type" instead of a field, so the JSON document describing your tables could only be set through REST or PowerShell. It is now a multi-line field with a complete example beneath it to copy, and saving with it empty is refused.
- 🐛 A run queued behind a parallel Schedule step now waits for the step to finish. It used to start alongside it, so a hand-queued Full Import could run at the same time as the Schedule's Full Import of the same Connected System.
- 🐛 A leaver whose end date passes, or a joiner whose start date arrives, is now processed by the next Delta Synchronisation once Temporal Scope Reconciliation has flagged them; until now only a Full Synchronisation applied the change, so a schedule of Delta Synchronisations never did.
- 🐛 Sorting or searching an Activity's execution items by name no longer times out on large runs; a 40,000-item Display Name sort took 48 seconds and showed an error page.
- 🐛 The Add Attribute Flow dialog widens when an Expression or Generated Value is chosen, so **Try it** sits beside the settings rather than beneath them.
- 🐛 A new Generated Value no longer opens with "Add a number only if the value is already taken" selected but unavailable and a save error showing: it starts on a sequence number and moves to "only if taken" once a base expression is typed, unless you have chosen a token yourself.
- 🐛 Sorting or searching a large Activity's Run Profile Execution Items by name no longer times out with an error page: 40,000 filtered items sort in under a second rather than 48, and all 790,000 items of a large sync in about 2.5 seconds.
- 🐛 When JIM refuses a PowerShell command with 403, the error no longer tells someone JIM knows that their identity has not been provisioned. It names the status and both causes (none of their roles allows the operation, or they are not provisioned), and for an API key, the key's roles. (#2441)
- 🐛 An SSO user's request to the REST API carries each of their JIM roles once, where `GET /api/v1/userinfo` listed them twice, and a role removed since they signed in to the portal no longer applies to the API calls the portal makes. (#2441)
- 🐛 `Connect-JIM` signs in with AD FS. JIM advertised the Web API's bare identifier (`api://{id}`) as a scope, which AD FS splits at its last slash and refuses with MSIS9602, so the sign-in in the browser ended in an error. With an AD FS authority, JIM now asks for the identifier's `openid` scope (`api://{id}/openid`), the form AD FS reads as the resource. (#2441)
- 🐛 The Logs page no longer shows a database query JIM cancelled on purpose, such as when someone leaves a page before it finishes loading, as an error: PostgreSQL's "canceling statement due to user request" now shows at Debug. A query stopped by the statement timeout is still an error.
- 🐛 A Delta Import from OpenLDAP or 389 Directory Server no longer reads the whole change log into memory at once, which could exhaust the server's memory after a large export to the same directory server. It reads a page at a time, OpenLDAP asks for the selected partitions' changes only, and 389 Directory Server reads a deleted entry's copy only for deletions. On OpenLDAP, a Delta Import stopped part-way by a size limit now fails, naming the limit, where it could miss changes. (#2486)
- 🐛 An import no longer fails with a foreign key error when change tracking is on and an object references another object of the same import that is written in a later batch, such as a manager or a nested group, in an import of more than 2,000 new objects. (#2492)
- 🐛 A running import's Activity page fills its Run Profile Execution Items table as the run saves them, rather than staying as it was when the page opened, and says items are still to come instead of that the run recorded none.
- 🐛 The Connector Space's Secondary External Id column now appears as soon as the list loads, rather than only once the list had been searched, sorted or filtered.
- 🐛 On the Operations page's Queue, a running task's name can now be clicked through to its Activity at any point in the run. While progress was arriving quickly, as during the import phase of a large Full Import, the click often did nothing.
- 🐛 In a Metaverse Object's Inspect view, clicking an attribute's value now opens its inspector, as clicking its name or source does; a linked value, such as an email address or a reference, still follows its link.
- 🐛 Every Metaverse Object change now links to the Activity it was made in, including deletions, scheduled deletions, the initial administrator's creation at sign-in and data generation; before, only changes a synchronisation recorded per object did. Also in `activityId` over REST and PowerShell. (#2460)
- 🐛 The initial administrator's creation at first sign-in is recorded as made by System, rather than by nobody. (#2460)
- 🐛 The Causality Explorer's timeline for a deleted Metaverse Object now includes the item that deleted it, such as the disconnection that triggered the deletion or the housekeeping run that carried it out. (#2460)
- 🐛 History retention no longer stops removing Activities when a Metaverse Object change recorded in one outlives it. The cleanup failed on the same batch every run, so Activities stopped expiring. (#2460)
- 🐛 When your identity provider changes its signing key without notice, the first API request and sign-in using the new key now succeed. They failed before, and could keep failing for up to 5 minutes. (#2442)
- 🐛 **Max Export Parallelism** applies to every export again, not only to those waiting on references: JIM sends that many batches at once, or the Connector's recommendation when it is empty, keeping one connection per batch stream for the whole run, so large provisioning runs finish sooner. (#1820)
- 🐛 With **Create containers as needed?** on, an LDAP export no longer fails an object because a parallel export batch created its new OU a moment earlier; the OU exists, so the object is created in it. (#1820)
- 🐛 Data Generation Templates now honour a true-or-false attribute's share of true values, which was accepted and ignored: at 20%, exactly 40 of 200 objects given a value are true. Set it as **Objects given true (%)** in the template editor, via REST or `-BoolTrueDistribution`; left empty, values stay random. (#877)
- 🐛 A Data Generation Template attribute's **Population %** now leaves exactly that share of objects with a value: at 50%, 100 of 200 objects. It left too many before, about 124 of 200. For an attribute that depends on another one's value, the share is of the objects meeting the condition, so 50% of 120 Staff gives exactly 60 values. (#2437, #2448)
- 🐛 When an auxiliary class attribute's value goes away before it is exported, JIM now withdraws the class add queued with it too. Left behind, the add was refused at every export because nothing wrote the class's required attributes. (#492)
- 🐛 The SCIM 2.0 Client Connector now sends a value added to, or set on, a multi-valued attribute such as a list of strings in a schema extension as a list, as SCIM requires. Service providers that check values against their schema refused it. (#2215)
- 🐛 The SCIM 2.0 Client Connector now always imports `meta.version` where the provider supports entity tags, so updates carry `If-Match` and cannot overwrite a change made in the provider. Schema import selects it and keeps it selected; a refresh selects it on existing Connected Systems. (#2404)
- 🐛 Decimal values are recorded after export, so clearing or reverting a value still reaches an auto-confirmed File Connector target. (#2185)
- 🐛 Export Activity items with no available name now show the Connected System Object id, including provisioning retries after a value collision. (#2397)
- 🐛 A File Connector export no longer loses rows it was not asked to change: a file JIM cannot read, one with rows but no External ID column, or one with two rows for one External ID now fails the export and is left untouched, and rows with no External ID are kept. (#2186)
- 🐛 File Connector exports now write every value of a multi-valued attribute, and an update adds or removes only the values that changed, instead of keeping just the last value. A value containing the Multi-Value Delimiter fails that object's export. (#2186)
- 🐛 JIM starts when its identity provider is unreachable or its certificate is not trusted, instead of stopping after five attempts; API keys keep working while sign-in is unavailable. (#2363)
- 🐛 After the encryption keys are lost, JIM.Worker starts and configuration changes save again, so the Connected System secrets the recovery asks for can be re-entered. JIM previously failed both on a key that records secret changes in Configuration History; it now replaces that key with a warning in the log. (#2124)
- 🐛 SSO access tokens are now accepted by the REST API and `Connect-JIM` when `JIM_SSO_API_SCOPE` is a bare identifier such as AD FS's `api://{client-identifier}` or Okta's `api://default`. JIM previously expected the audience `api:/`, which no token carries, so every such token was refused. (#2353)
- 🐛 Synchronisation no longer removes a Metaverse Object's references when a schema refresh has changed the source attribute to Reference and no import has read it since. The value the Connected System Object still holds under its old type is left as held, as it already was for every other data type, with a warning, until an import reads the attribute again. (#2330)
- 🐛 A Connected System Object attribute holding only an unresolved reference, left behind when a schema refresh changed the attribute away from Reference, is now treated as a held value by an Object Matching Rule, which waits for an import to read the attribute again rather than provisioning a second account beside that object. The attribute value inspector also no longer offers a Reference source's leftover text value as a candidate, since synchronisation does not flow it. (#2330)
- 🐛 The SCIM 2.0 Client Connector now imports and exports Keycloak group membership and email addresses. Keycloak's schema leaves out what is inside `members`, `groups` and `emails`, so they were missing; JIM fills it in from the SCIM specification, and asks for attributes such as `members` that Keycloak returns only when named. (#2094)
- 🐛 The SCIM 2.0 Client Connector now creates a group with members on Keycloak, which refuses members on a create: they are added once the group exists, and a create whose members could not be added is still recorded rather than posted again. (#2094)
- 🐛 SCIM exports of more than 100 changes to one object no longer fail against providers that cap a request, such as Keycloak: added members travel as one operation, and requests are split, and halved again if the provider refuses. (#2094)
- 🐛 A SCIM import now fails, rather than finishing, when the provider returns an empty page while its count says more remain; a Full Import would have treated the resources it never returned as deleted. (#2094)
- 🐛 A File Connector Full Import Run Profile with no **File Path** now imports the file the Connected System's **File Path** names, rather than failing with `ImportAsync: FilePath is missing or empty!`. A Run Profile's own **File Path** still takes precedence. (#2117)
- 🐛 A change an import commits while a Delta Synchronisation of the same Connected System is running, such as in the same Schedule parallel group, is now always synchronised. It could be skipped silently, by every later Delta and Full Synchronisation, until the object changed again. (#2092)
- 🐛 An account deleted directly in a Connected System that an export Synchronisation Rule provisions to is now recreated: the synchronisation that disconnects its obsolete Connected System Object stages a provisioning Create in the same run, while the Metaverse Object is still in the rule's scope and is not being deleted. It was left without an account until something else about the person changed. (#2318)
- 🐛 **Max detected deletions percent** on a Full Import no longer counts objects already marked as deleted, which let a run mark a larger share of what the Connected System still holds than the limit allowed. (#2089)
- 🐛 An export the target system refused, such as access denied, a schema violation or a write outside the selected containers, is now reported as **Access Denied**, **Export Rejected** or **Export Refused** with the remedy, completing the run with a warning rather than as an unanticipated error. (#2118)
- 🐛 The SCIM 2.0 Client Connector now exports every value of `roles`, `entitlements` and `x509Certificates`, adding or removing one without touching the rest; it sent only the first. `roles.type` and similar become read-only at the next schema refresh. (#2090)
- 🐛 When another Connected System replaces or clears a generated value, or a recall clears it, the generating system's next synchronisation now reconciles it: a replaced value is released, a cleared one reasserted. Before, nothing happened until the object's data changed. (#2309)
- 🐛 An object whose generated value was issued to another object at the same moment now moves to its next candidate on its next synchronisation, as its error says. Before, both objects could keep the same value until the object's data changed. (#2309)
- 🐛 Deleting a Synchronisation Rule, alone or with its Connected System, now makes the next Full Synchronisation apply the change to every object, as disabling one already did. (#2309)
- 🐛 Rolling back an air-gapped upgrade on Docker's containerd image store no longer tries to download the previous release's PostgreSQL image: the installer keeps it on the host, as `postgres:jim-previous`, when it upgrades. (#2299)
- 🐛 JIM's web portal, Worker and Scheduler no longer grow in memory with every page load, request and task until restarted; each kept every database session it had opened, so a long-running deployment would eventually run out of memory. (#2115)
- 🐛 The Pending Deletions page can now be reached from the portal: from the **Administration** page, and from an Object Type's Deletion Rules panel, which opens it filtered to that type. (#2059)
- 🐛 The API's OpenAPI document now states which endpoints need an SSO access token or API key, and that health, version and sign-in configuration need neither; it declared no authentication at all, so tools generating clients from it sent none. (#2088)
- 🐛 `Export-JIMCertificate` now works in a PowerShell session signed in with SSO; it previously sent only an API key, so the download was refused. (#2088)
- 🐛 Exporting a Trusted Certificate added by file path now works: JIM reads the certificate from that file. A certificate that cannot be found or read now gets a `404 Not Found` with a message saying why, which `Export-JIMCertificate` reports, instead of `406 Not Acceptable`. Every export is now DER-encoded, including certificates uploaded as PEM. (#2109)
- 🐛 A Delta Import that reads a deletion and a re-insert of the same object on different pages now keeps the object, instead of rejecting the re-insert as a duplicate and leaving the object to be deleted at the next synchronisation. An object changed on both sides of a page boundary is no longer reported as a duplicate either. (#2074)
- 🐛 Restarting JIM now renews the infrastructure API key (`JIM_INFRASTRUCTURE_API_KEY`) for another 24 hours once it has expired, so it can be used to recover access, such as after a Factory Reset that removed every administrator. A disabled key stays disabled. (#2278)
- 🐛 Previews of Attribute Flow, destructive toggle and Object Matching changes no longer fail as a whole when one object's scope cannot be decided: that object is listed as one the run would fail, with the reason, and the rest are previewed. (#2264)
- 🐛 A schema refresh's **Apply & Remove** could delete an attribute a Synchronisation Rule's Scoping Criteria still compared, leaving the rule's scope reading nothing and deprovisioning its objects. It is now refused, before anything changes, while a Scoping Criterion or an Expression reads a removed attribute. (#2265)
- 🐛 An export change a Connector returns no result for is now counted as a failed attempt and sent again, instead of being recorded as written. (#2197)
- 🐛 An export batch now records its results, and each new object's External ID with them, before anything that can fail while processing them. A failure there, such as Collision Remediation failing for one change, no longer sends again a change the Connected System already accepted, which could create a second copy of an object. (#2197)
- 🐛 A SCIM export request that fails before the service provider answers it, such as an authentication refresh failing, now fails only that change; the results of the requests already made, including the ids of resources already created, are kept instead of being sent again. (#2197)
- 🐛 A cancelled export run that is still putting its batch back no longer overwrites a change the next run has already taken. (#2197)
- 🐛 A container created by an export run that was cancelled or failed part-way, or by a parallel batch that failed, is now selected as one created by a completed run is, so the objects created in it are imported back and later exports there are no longer refused as outside the managed scope. (#2197)
- 🐛 Saving a Metaverse Attribute's current data type and plurality while Metaverse Objects hold values now succeeds as no change, instead of being refused, and records nothing in its change history. (#2153)
- 🐛 Changing only the case of a directory object's name, such as its `cn`, now renames the entry in the directory, instead of being skipped. (#2051)
- 🐛 File Connector imports match headers ignoring case, and fail naming a column the file lacks instead of clearing that attribute on every object. On upgrade, a file lacking a selected attribute's column fails to import until you add the column or deselect the attribute. (#2051)
- 🐛 SQL Connector imports on a collation that ignores case no longer drop a related table's values, or fail on a change-log row, when the key is written in a different case. (#2051)
- 🐛 `Get-JIMSyncRule` and the REST API now return an import Synchronisation Rule's out-of-scope action (**When objects fall out of scope** in the portal), which could be set over both but not read back.
- 🐛 `Get-JIMPendingExport -Count -Status Parked` now counts the Pending Exports held back for a decision about a generated value; the cmdlet rejected `Parked` before.
- 🐛 An External ID or reference containing the Turkish capital `İ` is now found by the lookups that compare in the database, instead of being missed and imported again as a new object. (#2051)
- 🐛 Changing an Object Matching Rule's source through the REST API or `Set-JIMMatchingRule` / `Set-JIMSyncRuleMatchingRule` now saves it. The change was reported as made while the rule kept matching on its old source. Updating a Synchronisation Rule's own Object Matching Rule over the REST API, or with `Set-JIMSyncRuleMatchingRule`, no longer fails with a server error. (#2234)
- 🐛 A Connected System Object deprovisioned after its Metaverse Object was deleted now keeps its deletion record when the confirming import removes it, so its change history stays findable, as every other deletion's does. (#2100)
- 🐛 Delivering a password to an Active Directory or Samba AD account no longer overrides Password never expires where a `userAccountControl` Attribute Flow sets it, and warns where that flag means no change will be asked for at the next sign-in. (#2159)
- 🐛 An account provisioned while the person's own password change was already waiting is now given that password and enabled as its Synchronisation Rule's Initial Password says, rather than left disabled with nothing recorded. (#2160)
- 🐛 A password change made by the person moments after their account was created is no longer overwritten by the account's Initial Password; it is delivered as the account's first password instead. (#2270)
- 🐛 A password set where the Connected System could not apply the requested expiry now completes with a warning naming what was applied, instead of a plain success, so a reset on OpenLDAP or 389 Directory Server asking for a change at the next sign-in shows a warning. (#2159)
- 🐛 The portal now refuses to save an Attribute Flow whose expression does not parse, naming the problem under the field (and suggesting the right case for a mistyped function name), instead of failing at synchronisation. (#2053)
- 🐛 A scoping pattern that runs past its time limit on one object now stops only that object, with an error, when JIM evaluates exports, cleans up references to deleted objects or deletes a Connected System, instead of failing the whole run. (#2053)
- 🐛 On Active Directory, an account your Attribute Flow enables while its Initial Password is queued, retrying or parked, like a pre-hire starting before it lands, waits disabled for it instead of failing the export; once it expires (7 days by default), it fails as before. (#2158)
- 🐛 Removing one value from a multi-valued SCIM attribute, such as a list of strings in a schema extension, now removes only that value; the service provider used to delete every other value with it, including any added in the same export. (#2181)
- 🐛 A schema refresh that finds an Object Type or attribute renamed only in case, such as `Mail` for `mail`, now keeps it and every Attribute Flow and Object Matching Rule using it, and takes the new name, instead of reporting it removed and added. (#2051)
- 🐛 Drift Detection no longer corrects a value its own Connected System supplied when an export expression names the attribute in a different case. (#2051)
- 🐛 `Set-JIMScopingCriterion` and `Set-JIMPredefinedSearchCriterion` without `-CaseSensitive`, and their REST updates, now keep a criterion's case setting instead of resetting it to case-sensitive. (#2051)
- 🐛 A DN, External ID or member reference a directory stores in its own case (`DC=PANOPLY` for JIM's `DC=panoply`) is now confirmed, no longer re-exported every run, and no longer reported as drift. Identifiers declared case-exact still compare exactly. (#2195)
- 🐛 `==` in an expression now compares an attribute's text by its characters, so `mv["Status"] == "Active"` is true when it should be rather than always false. (#2053)
- 🐛 `%`, `_` and `\` in a Predefined Search criterion or a list's search box now match themselves, so "starts with svc_" no longer also finds "svcX…" and a search agrees with a scoping criterion holding the same value. (#2053)
- 🐛 An export Attribute Flow expression returning text for a true or false, number or date attribute, such as `"TRUE"`, now exports and confirms the attribute's own value, instead of failing the confirming import with an unhandled error. (#2183)
- 🐛 An unchanged true or false or GUID value is no longer exported again each time its object's exports are evaluated, and removing a value from a multi-valued GUID attribute is now exported rather than skipped. (#2183)
- 🐛 Expression results are stored in the target attribute's type: an unchanged number, date or true/false no longer restages every run, a value the attribute can't hold is reported and kept rather than cleared, and lists never export as `System.String[]`. (#2179)
- 🐛 An expression failing on a missing value or a list position is an expression error on the object rather than an unhandled one, and Drift Detection no longer clears an export target when its expression fails. (#2179)
- 🐛 An attribute now exports as one replacement value where the target or source holds one value: a SQL update no longer fails, a SCIM clear is accepted, a target is no longer cleared in error or left with stray values, and a SQL related table no longer accumulates rows. (#2182)
- 🐛 Drift Detection now corrects expression-fed attributes as export writes them: a multi-valued target keeps the value export wrote, and a failing expression, missing input or several values for a single-valued target is reported on the object instead of clearing it. (#2180)
- 🐛 Sync Preview now shows that an object with no import Synchronisation Rule would join through its Object Type's Object Matching Rules in simple mode, and no longer predicts such joins in advanced mode, where the synchronisation ignores those rules. (#2176)
- 🐛 The REST API reference lists each enumerated field's values by name, as the API sends and accepts them, rather than describing the field as an integer.
- 🐛 Setting a password through the REST API with `enableAccount: false` is now refused rather than disabling the account: setting a password enables an account or leaves it as it is. (#2162)
- 🐛 A cancelled or failed export run no longer leaves its batch stuck as **Executing** until the Worker restarts. On cancel, changes already written are recorded and the rest wait for the next run, so the SQL and SCIM Connectors no longer send a Create twice. (#2083)
- 🐛 An export that times out is now recorded as a failed export, rather than ending as though someone had cancelled it. (#2083)
- 🐛 Sync Preview now shows an object that would join or project with no attribute flowing, instead of saying no changes are needed when the synchronisation would join or project it.
- 🐛 An upgrade with the installer that fails partway on Docker no longer leaves its `.previous` files and `.env.example` behind, where they replaced those an earlier upgrade left for rolling back to the release before. (#2155)
- 🐛 PowerShell's `-WhatIf` now always previews: on cmdlets that also take `-Force`, such as `Reset-JIMSystem` and `Remove-JIMConnectedSystem`, giving both carried the action out instead. (#2167)
- 🐛 PowerShell's Sync Preview cmdlets now return the generated values a synchronisation would check (`GeneratedValueProbes`), which the REST API already reported. (#1083)
- 🐛 `Invoke-JIMExampleDataTemplate -Wait -PassThru` reports how the generation finished, rather than `Queued`. (#1083)
- 🐛 `Start-JIMSchedule -Wait` that times out now returns the Schedule Execution as it stood at the last check, rather than as it was when it started. (#1083)
- 🐛 Listing Metaverse Attributes, through REST or `Get-JIMMetaverseAttribute`, now returns the Object Types each one is bound to (`metaverseObjectTypes`); the list always returned them empty. (#1083)
- 🐛 A value a Connector cannot read (a date that does not exist, letters in a number) no longer removes the value JIM held: the attribute is left as it was, and the run item lists every such value. One such value no longer drops a SCIM object or the rest of a SQL row. (#2066)
- 🐛 An import no longer ends **Failed with error** when every object it recorded failed but the rest were unchanged: one bad value among a hundred unchanged objects completes with a warning. (#2066)
- 🐛 An import's Activity message counts as updated only the objects that changed: objects compared and found unchanged count as unchanged, deletes as deleted, and objects a Full Import no longer found are reported apart from those it read. (#2129)
- 🐛 The LDAP Connector reports a value it cannot read (a Boolean other than TRUE or FALSE, letters in a number, a date that does not exist) instead of dropping or misreading it, and an `objectGUID` that is not 16 bytes no longer fails the import. (#2128)
- 🐛 Active Directory Enumeration attributes such as `sAMAccountType` are discovered as Number attributes, not as Booleans that read every value as false; after upgrading, refresh each Active Directory schema as **Refreshing the schema** describes. (#2128)
- 🐛 After a schema refresh changes an attribute's data type, the next import replaces the values held under the old type rather than keeping both, and the refresh names an Expression that reads the attribute among the mappings to disable. (#2128)
- 🐛 Connectors no longer drop or pick among the values of a multi-valued date or Boolean: LDAP cleared the value JIM held, a SQL related table kept one arbitrary row, and SCIM kept the last element of an array. (#2153)
- 🐛 Removing one date from a SCIM multi-valued attribute now finds it however the service provider writes it (`.000Z`, or an offset), instead of leaving it in place. (#2153)
- 🐛 Pending Export pages show true or false, Long Number, Decimal and GUID values instead of `[null]`, and every page shows a date's fraction of a second when it has one. (#2153)
- 🐛 A date with finer than microsecond precision, such as a SQL `datetime2(7)` value, no longer reads as changed on every Full Import, and no longer raises a false Verification Mode disagreement. JIM holds every date in UTC, to the microsecond. (#2153)
- 🐛 A date exported by JIM now confirms on the next import and is no longer reported as drift, however the server's time zone is set. (#2153)
- 🐛 Import Attribute Flows compare every type's values as a set: a multi-valued date or Boolean flows every value instead of the first, a Metaverse Object holding two dates no longer fails synchronisation, a reordered set changes nothing, and an object holding no value of the attribute's type follows "Null is a value" and priority instead of clearing it. (#2153)
- 🐛 After a schema refresh changes an attribute's data type, synchronising an object that still holds the value under the old type no longer clears the Metaverse Object's value or asserts null for it: the value is kept and a warning logged until an import reads the attribute again. (#2184)
- 🐛 The same applies to Expressions, Object Matching and Drift Detection: an Expression reading such a value no longer clears the Metaverse Object's value or flows one built without it, whatever its Missing Input Behaviour; an Object Matching Rule reading it stops the object with an **Object Matching Rule Failed** error instead of projecting a duplicate identity; Drift Detection no longer stages a correction against it; and the attribute inspector shows the value, noting that it is held as the old type until the next import. (#2319)
- 🐛 Before provisioning, an Object Matching Rule no longer reports no match while an unjoined object in the target system holds the rule's attribute only under its old data type: the identity is stopped with an **Object Matching Rule Failed** error naming that object, instead of being provisioned a second account, and is matched once a Full Import has read the attribute again. (#2323)
- 🐛 An import Synchronisation Rule's Scoping Criteria no longer read a value held under an attribute's old data type as no value: until a Full Import reads it again, the object is stopped with an error naming the value, instead of being disconnected, projected or joined on a guess, and deleting another Connected System leaves its identity as it was. (#2329)
- 🐛 When an object leaves a Metaverse Object (deleted at source, out of scope, its value withdrawn, or its Synchronisation Rule deleted) and a surviving contributor's Scoping Criteria cannot be evaluated, the object is now stopped with a Synchronisation Failed error and its Metaverse Object is left exactly as it was, instead of an unhandled error that could leave a deletion scheduled or a value cleared. A Synchronisation Rule whose values could not all be recalled is kept until they can, and previews report the object instead of failing. (#2336)
- 🐛 An object stopped because a surviving contributor's Scoping Criteria could not be evaluated is now retried by the next Delta Synchronisation, not only a Full Synchronisation: once a Full Import of the other Connected System makes the value readable, the next synchronisation finishes the deletion, scope exit or withdrawn value it held back. (#2343)
- 🐛 Causality now follows a change that a later synchronisation merged into an export still waiting: every synchronisation that staged an export reaches it and its confirmation, and the export names them all, instead of only the latest. (#2100)
- 🐛 A corrected Service Setting name or description now reaches existing installations, not only new ones; **Progress update interval** now says it paces Example Data generation, which is all it does. (#2101)
- 🐛 **Deleted By** on the Deleted Objects page linked the person who deleted an object to a page that does not exist; it now opens their Metaverse Object. (#2066)
- 🐛 A reference in a deleted Metaverse Object's change history, such as its manager, linked to a page that does not exist and showed its type as Unknown; it now opens the referenced Metaverse Object and names its type. (#2146)
- 🐛 Three Metaverse Object links led to pages that do not exist: a reference value in the Inspect view, the Source Metaverse Object on the Pending Exports list, and a Metaverse Object Activity in the Operations history panel. Each now opens the Metaverse Object, and a person who started an Activity but whose Metaverse Object has since been deleted is named without a dead link. (#2151)
- 🐛 Changes made through the REST API to Schedules, Example Data Templates and a factory reset are recorded as the API key or person who made them; they were recorded against a person who does not exist, so **Initiated By** linked nowhere. (#2066)
- 🐛 History already recorded when an API key changed Schedules or Example Data Templates, ran a Schedule or performed a factory reset through the REST API, including what those runs recorded, is corrected on upgrade to name the API key, where JIM can still tell it was one. (#2066)
- 🐛 The **Stale task timeout**, how long a running task may go without a heartbeat before JIM recovers it from a crashed Worker, now appears among the Service Settings and can be changed; until now every installation used five minutes. (#2060)
- 🐛 An object whose import already recorded another error no longer loses its unresolved references from the Activity: every execution item now records how many it was left with, under any handling, in the portal, REST and `Get-JIMActivityExecutionItem`. (#959)
#### Synchronisation

- 🐛 A member removed from a group in a Connected System is now removed from its Metaverse Object even when the group also references an object JIM never joins, such as a contact; any such reference used to stop every removal from that group.
- 🐛 A change an import commits while a Delta Synchronisation of the same Connected System is running, such as in the same Schedule parallel group, is now always synchronised; it could be skipped until the object changed again. (#2092)
- 🐛 A leaver whose end date passes, or a joiner whose start date arrives, is now processed by the next Delta Synchronisation once Temporal Scope Reconciliation has flagged them, not only by a Full Synchronisation.
- 🐛 Creating or re-enabling an export Synchronisation Rule, switching provisioning on, or changing its Scoping Criteria now reaches existing Metaverse Objects at the next synchronisation; changes saved before upgrading need saving again. (#1925)
- 🐛 Objects moved into or out of an export rule's scope by a relative date, or by a rule change saved mid-run, are provisioned or deprovisioned by the next synchronisation, even a Delta with nothing new to import, without a duplicate key error. (#1925)
- 🐛 A delete queued because an object left an export rule's scope shows on its execution item and in the run's Pending Exports total, and one left under a Disconnect Deprovisioning Action reads **Disconnected from target system**. (#1925, #1966)
- 🐛 An account deleted directly in a Connected System an export Synchronisation Rule provisions to is now recreated in the same synchronisation, instead of being left without an account until something else changed. (#2318)
- 🐛 Switching an export rule's Deprovisioning Action from Delete to Disconnect withdraws its queued deletes not yet exported and disconnects those objects instead. (#1970)
- 🐛 Deleting a Synchronisation Rule, alone or with its Connected System, makes the next Full Synchronisation apply the change to every object, as disabling one already did. (#2309)
- 🐛 A Synchronisation Rule that has synchronised objects can now be deleted, where it failed with a database error; its change history is kept. (#1990)
- 🐛 A schema refresh's **Apply & Remove** could delete an attribute a Scoping Criterion still compared, deprovisioning the rule's objects; it is now refused while a Scoping Criterion or an Expression reads a removed attribute. (#2265)
- 🐛 Values held under an attribute's old data type after a schema refresh are kept until an import reads the attribute again: synchronisation, Expressions and Drift Detection no longer clear the Metaverse Object's value or references because of them. (#2184, #2319, #2330)
- 🐛 An Object Matching Rule or Scoping Criterion reading a value held under an attribute's old data type stops the object with an error naming it, instead of projecting a duplicate identity, provisioning a second account or disconnecting it on a guess. (#2319, #2323, #2329, #2330)
- 🐛 When an object leaves a Metaverse Object and another contributor's Scoping Criteria cannot be evaluated, the object stops with an error, leaving the Metaverse Object as it was, and the next synchronisation finishes the change once the value is readable. (#2336, #2343)
- 🐛 An Object Matching Rule that cannot be worked out for an object stops it with an **Object Matching Rule Failed** error, instead of trying the next rule and projecting a duplicate identity or provisioning a duplicate account. (#2052)
- 🐛 When more than one existing account matches an identity before provisioning, JIM reports an **Ambiguous Provisioning Match** listing them, and matching looks up every value of a multi-valued attribute, instead of joining the first account found or creating a duplicate. (#2052)
- 🐛 Scoping Criteria and Predefined Search criteria groups nested more than two deep are now applied, and the editors show and keep them; the deeper groups were ignored, so objects the criteria excluded could be included. (#348, #1929)
- 🐛 A scoping pattern that runs past its time limit on one object stops only that object, with an error, instead of failing the whole run. (#2053)
- 🐛 Enforce State corrects an Active Directory account's attributes while its Initial Password is still being delivered, instead of skipping the account until it arrives. (#2501)
- 🐛 Drift Detection corrects expression-fed attributes as export writes them, no longer clears a target when its expression fails, and no longer corrects a value its own Connected System supplied when an expression names the attribute in a different case. (#2051, #2179, #2180)
- 🐛 Expression results are stored in the target attribute's type: an unchanged number, date or true/false no longer restages every run, a value the attribute cannot hold is reported and kept rather than cleared, and lists never export as `System.String[]`. (#2179)
- 🐛 An expression failing on a missing value or a list position is an expression error on the object rather than an unhandled one. (#2179)
- 🐛 `==` in an expression compares an attribute's text by its characters, so `mv["Status"] == "Active"` is true when it should be rather than always false. (#2053)
- 🐛 Import Attribute Flows compare every type's values as a set: a multi-valued date or Boolean flows every value, a reordered set changes nothing, and an object with no value of the attribute's type follows "Null is a value" and priority instead of clearing it. (#2153)
- 🐛 When deleting a Connected System or Synchronisation Rule withdraws values an export rule's scope depends on, the downstream account is deprovisioned per that rule's Deprovisioning Action, as a synchronisation would. (#134)
- 🐛 Deleting a Connected System with "Deprovision through synchronisation" keeps values from an Object Type whose Remove Contributed Attributes On Obsoletion is off, as a normal disconnection does. (#134)
- 🐛 Removing a Scoping Criteria group or criterion from a Synchronisation Rule now deletes it; it lingered unseen and stopped the Connected System it compared ever being deleted. (#134)
- 🐛 A synchronisation, Synchronisation Rule deletion or Connected System deletion that withdraws queued export changes records it on the Activity, and previews show it beforehand, instead of the changes silently disappearing. (#2001, #2011)
- 🐛 Deleting a Metaverse Object reports each account it leaves in place under a Disconnect Deprovisioning Action as **Disconnected from target system**. (#1811)
- 🐛 A synchronisation's Activity counts the objects it synchronised, not the reference values its cross-page reference step resolved: a run over 790,007 objects reported 4,352,113.
- 🐛 Causality follows a change a later synchronisation merged into an export still waiting: every synchronisation that staged it reaches the export and its confirmation. (#2100)
- 🐛 A Connected System Object deprovisioned after its Metaverse Object was deleted keeps its deletion record when the confirming import removes it, so its change history stays findable. (#2100)
- 🐛 A run queued behind a parallel Schedule step waits for the step to finish, instead of running alongside it, such as a hand-queued Full Import beside the Schedule's Full Import of the same Connected System.

#### Exports

- 🐛 An export batch records its results, and each new object's External ID, before anything that can fail, and a SCIM request failing before the provider answers fails only that change, so a change already accepted is never sent again as a second copy. (#2197)
- 🐛 A cancelled or failed export run no longer leaves its batch stuck as **Executing**, overwrites a change the next run has taken, or sends a SQL or SCIM Create twice: changes already written are recorded and the rest wait for the next run. (#2083, #2197)
- 🐛 An export that times out is recorded as a failed export, rather than as though someone had cancelled it, and a change a Connector returns no result for is sent again instead of being recorded as written. (#2083, #2197)
- 🐛 A container created by an export run that was cancelled or failed part-way is selected as one created by a completed run is, so objects created in it import back and later exports there are not refused. (#2197)
- 🐛 **Max Export Parallelism** applies to every export again, not only to those waiting on references, so large provisioning runs finish sooner. (#1820)
- 🐛 With **Create containers as needed?** on, an LDAP export no longer fails an object because a parallel batch created its new OU a moment earlier. (#1820)
- 🐛 An export the target refused, such as access denied, a schema violation or a write outside the selected containers, is reported as **Access Denied**, **Export Rejected** or **Export Refused** with the remedy, completing with a warning. (#2118)
- 🐛 An attribute exports as one replacement value where the target or source holds one value: a SQL update no longer fails, a SCIM clear is accepted, and a target is no longer cleared in error or left with stray values. (#2182)
- 🐛 An export Attribute Flow expression returning text for a true or false, number or date attribute, such as `"TRUE"`, exports and confirms the attribute's own value, instead of failing the confirming import. (#2183)
- 🐛 An unchanged true or false or GUID value is no longer exported again every time, and removing a value from a multi-valued GUID attribute is exported rather than skipped. (#2183)
- 🐛 A DN, External ID or member reference a directory stores in its own case (`DC=PANOPLY` for `DC=panoply`) is confirmed, no longer re-exported every run, and no longer reported as drift. (#2195)
- 🐛 When an auxiliary class attribute's value goes away before it is exported, JIM withdraws the class add queued with it, which was otherwise refused at every export. (#492)
- 🐛 A Pending Export rebuilt while one of its changes awaits confirmation keeps that change's export state and attempt count. (#2039)
- 🐛 Decimal values are recorded after export, so clearing or reverting a value still reaches an auto-confirmed File Connector target. (#2185)
- 🐛 A value cleared in the Metaverse is cleared from a File Connector file in Export Only mode; for files written before this release, the File Connector page explains how to bring JIM up to date. (#1936)
- 🐛 An export Synchronisation Rule's Attribute Flow Expression offers Metaverse attributes (`mv["..."]`) in its example and Insert attribute menu, instead of `cs["..."]`, which reads nothing on export.

#### Imports and Connectors

- 🐛 A value a Connector cannot read (a date that does not exist, letters in a number) no longer removes the value JIM held; the attribute is left as it was, and one such value no longer drops a SCIM object or the rest of a SQL row. (#2066)
- 🐛 An import whose recorded objects all failed while the rest were unchanged completes with a warning instead of **Failed with error**, and its Activity counts as updated only the objects that changed. (#2066, #2129)
- 🐛 An import no longer fails with a foreign key error when change tracking is on and an object references another object written in a later batch of the same large import. (#2492)
- 🐛 A Delta Import that reads a deletion and a re-insert of the same object on different pages keeps the object, instead of rejecting the re-insert as a duplicate. (#2074)
- 🐛 An LDAP, SCIM or SQL import that returns the same object twice in one page rejects both copies as duplicates, as file imports do. (#2063)
- 🐛 **Max detected deletions percent** on a Full Import no longer counts objects already marked as deleted. (#2089)
- 🐛 After a schema refresh changes an attribute's data type, the next import replaces the values held under the old type rather than keeping both. (#2128)
- 🐛 A schema refresh that finds an Object Type or attribute renamed only in case, such as `Mail` for `mail`, keeps it and every Attribute Flow and Object Matching Rule using it. (#2051)
- 🐛 An External ID or reference containing the Turkish capital `İ` is found by lookups instead of being imported again as a new object. (#2051)
- 🐛 Delta Imports from Active Directory, Samba AD, 389 Directory Server and OpenLDAP stop and ask for a Full Import when the directory was restored from backup or its change log purged past the last import, instead of silently missing changes. (#1869, #2004, #2008)
- 🐛 A Delta Import from OpenLDAP or 389 Directory Server reads the change log a page at a time, where it could exhaust the server's memory after a large export, and on OpenLDAP one stopped by a size limit fails rather than missing changes. (#2486)
- 🐛 The LDAP Connector's **Connection Timeout** applies to a directory server behind a firewall that drops traffic, so an unreachable domain controller fails in under a minute rather than holding up a run for about nine. (#2003)
- 🐛 When a domain controller requires LDAP signing (the Windows Server 2025 default), JIM says to enable LDAPS, instead of only "Strong authentication is required". (#2042)
- 🐛 The LDAP Connector reports a value it cannot read instead of dropping or misreading it, and an `objectGUID` that is not 16 bytes no longer fails the import. (#2128)
- 🐛 Active Directory Enumeration attributes such as `sAMAccountType` are discovered as Number attributes, not Booleans reading every value as false; after upgrading, refresh each Active Directory schema. (#2128)
- 🐛 A group over Active Directory's MaxValRange (1,500 members by default) imports its members once when the domain controller also returns an empty `member` attribute. (#2041)
- 🐛 An LDAP entry carrying two selected Object Types imports as the more specific one, whatever order its classes are listed in; refresh the schema of a Connected System with overlapping Object Types selected. (#2043)
- 🐛 A deletion a Delta Import reads for an LDAP object JIM holds under another Object Type retires that object, instead of being ignored until the next Full Import. (#2049)
- 🐛 An LDAP export that adds a member already in the group, or removes one already gone, no longer fails, and the rest of that membership change is applied.
- 🐛 Changing only the case of a directory object's name, such as its `cn`, renames the entry in the directory. (#2051)
- 🐛 The SCIM 2.0 Client Connector imports and exports Keycloak group membership and email addresses, and creates groups with members on Keycloak, which refuses members on a create. (#2094)
- 🐛 SCIM exports of more than 100 changes to one object no longer fail against providers that cap a request, such as Keycloak, and a SCIM import fails rather than finishing when the provider returns an empty page early. (#2094)
- 🐛 The SCIM 2.0 Client Connector exports every value of `roles`, `entitlements` and `x509Certificates`, sends multi-valued schema extension values as a list, and removes one value without removing the rest. (#2090, #2181, #2215)
- 🐛 The SCIM 2.0 Client Connector always imports `meta.version` where the provider supports entity tags, so updates carry `If-Match` and cannot overwrite a change made in the provider. (#2404)
- 🐛 SCIM `profileUrl` and `photos` import as text, where every User carrying one failed its import; refresh existing SCIM schemas, then run a Full Import. (#2095)
- 🐛 The Attribute Flow editor suggests SCIM counterparts for phone numbers, addresses, work email and the Enterprise User attributes in forms SCIM Connected Systems actually have. (#2095)
- 🐛 A File Connector export no longer loses rows it was not asked to change: a file JIM cannot read, or with no or duplicate External IDs, fails the export and is left untouched. (#2186)
- 🐛 File Connector exports write every value of a multi-valued attribute, and an update adds or removes only the values that changed, instead of keeping just the last value. (#2186)
- 🐛 File Connector imports match headers ignoring case, and fail naming a missing column instead of clearing that attribute on every object; on upgrade, add the column or deselect the attribute. (#2051)
- 🐛 A File Connector Full Import Run Profile with no **File Path** imports the file the Connected System's **File Path** names, instead of failing. (#2117)
- 🐛 SQL Connector imports on a collation that ignores case no longer drop a related table's values, or fail on a change-log row, when a key is written in a different case. (#2051)
- 🐛 Trusting a certificate authority or a server's own certificate now works for encrypted SQL Server connections, as for LDAPS and SCIM, and a refused certificate is reported with its reason. (#1472, #1914)
- 🐛 An Oracle Database connection that fails during negotiation names the cause, such as `ORA-12660`, instead of a generic "failed to parse connect string". (#2584)

#### Dates

- 🐛 Connectors no longer drop or pick among the values of a multi-valued date or Boolean: LDAP cleared the value JIM held, a SQL related table kept one arbitrary row, and SCIM kept the last element. (#2153)
- 🐛 A date exported by JIM confirms on the next import and is no longer reported as drift, whatever the server's time zone. (#2153)
- 🐛 A date with finer than microsecond precision, such as a SQL `datetime2(7)` value, no longer reads as changed on every Full Import or raises a false Verification Mode disagreement. (#2153)
- 🐛 Removing one date from a SCIM multi-valued attribute finds it however the service provider writes it. (#2153)
- 🐛 Saving a Metaverse Attribute's current data type and plurality while Metaverse Objects hold values succeeds as no change instead of being refused. (#2153)

#### Passwords

- 🐛 Provisioning an enabled Active Directory account whose Synchronisation Rule has an Initial Password no longer fails with `0000052D`: JIM creates it disabled and enables it once the password is set. (#2039)
- 🐛 On Active Directory, an account an Attribute Flow enables while its Initial Password is queued waits disabled for it instead of failing the export, until the password expires (7 days by default). (#2158)
- 🐛 Delivering a password to Active Directory or Samba AD no longer overrides Password never expires where a `userAccountControl` Attribute Flow sets it. (#2159)
- 🐛 An account provisioned while the person's own password change was waiting is given that password and enabled as its Initial Password says, and a change made moments after creation is no longer overwritten by the Initial Password. (#2160, #2270)
- 🐛 A password set where the Connected System could not apply the requested expiry, such as on OpenLDAP or 389 Directory Server, completes with a warning naming what was applied. (#2159)
- 🐛 Setting a password through the REST API with `enableAccount: false` is refused rather than disabling the account. (#2162)

#### Sync Preview and Configuration Change Previews

- 🐛 Sync Preview shows what a synchronisation would actually do: drift corrections where an export rule enforces state but not values changed elsewhere, the updates an object leaving import scope sends to targets, and only the error when an Expression would fail. (#1530)
- 🐛 Sync Preview hands an attribute to the next source when the one holding it stops supplying a value, and withdraws a value whose Attribute Flow has been deleted, as the synchronisation does. (#1899)
- 🐛 Sync Preview shows an object that would join or project with no attribute flowing, and its joins through an Object Type's Object Matching Rules in simple mode only, as the synchronisation does. (#2176)
- 🐛 Previews of Attribute Flow, destructive toggle and Object Matching changes no longer fail as a whole when one object's scope cannot be decided; that object is listed with the reason. (#2264)

#### Sign-in, API and PowerShell

- 🐛 The API reference's **Try It** signs in through your identity provider in released images, using the public client the PowerShell module uses, so it gets a token JIM accepts; `Register-JIMIdentityProvider` registers the redirect URI it needs. (#2544, #2594)
- 🐛 When your identity provider changes its signing key without notice, the first API request and sign-in using the new key succeed, where they could fail for up to 5 minutes. (#2442)
- 🐛 The REST API and `Connect-JIM` accept SSO access tokens when `JIM_SSO_API_SCOPE` is a bare identifier such as AD FS's `api://{client-identifier}`; every such token was refused. (#2353)
- 🐛 `Connect-JIM` signs in with AD FS, which refused JIM's scope with MSIS9602. (#2441)
- 🐛 An SSO user's API requests carry each JIM role once, and a role removed since they signed in no longer applies to the API calls the portal makes. (#2441)
- 🐛 A PowerShell command refused with 403 no longer tells a known person their identity is not provisioned; it names both possible causes and, for an API key, its roles. (#2441)
- 🐛 JIM starts when its identity provider is unreachable or its certificate is not trusted, instead of stopping after five attempts; API keys keep working while sign-in is unavailable. (#2363)
- 🐛 The API's OpenAPI document states which endpoints need an SSO access token or API key, so tools generating clients from it send one, and the API reference lists enumerated fields' values by name. (#2088)
- 🐛 `Export-JIMCertificate` works in a session signed in with SSO, a Trusted Certificate added by file path can be exported, and a certificate that cannot be read returns `404 Not Found` with the reason. (#2088, #2109)
- 🐛 `Connect-JIM -ApiKey` stops with "JIM rejected the API key" when JIM does not accept the key, instead of reporting an authorised connection. (#1950)
- 🐛 PowerShell's `-WhatIf` always previews: on cmdlets that also take `-Force`, such as `Reset-JIMSystem`, giving both carried the action out. (#2167)
- 🐛 `-MetaverseAttributeName` on the Predefined Search and scoping criterion cmdlets, and `Get-JIMHistoryCount -ConnectedSystemName`, find what they name, and `Get-JIMConnectedSystem` lists every system, not just 25. (#1965, #1967)
- 🐛 `Set-JIMScopingCriterion` and `Set-JIMPredefinedSearchCriterion` without `-CaseSensitive`, and their REST updates, keep a criterion's case setting. (#2051)
- 🐛 Changing an Object Matching Rule's source over REST, `Set-JIMMatchingRule` or `Set-JIMSyncRuleMatchingRule` saves it, and updating a Synchronisation Rule's own Object Matching Rule no longer fails with a server error. (#2234)
- 🐛 `Get-JIMSyncRule` and the REST API return an import Synchronisation Rule's out-of-scope action, which could be set but not read back.
- 🐛 The REST API's Activity lists return each Activity's `childActivityCount`, which always read 0, so a script can tell which Activities have children. (#2346)
- 🐛 Listing Metaverse Attributes through REST or `Get-JIMMetaverseAttribute` returns the Object Types each is bound to. (#1083)
- 🐛 `Invoke-JIMExampleDataTemplate -Wait -PassThru` reports how the generation finished, and `Start-JIMSchedule -Wait` that times out returns the Schedule Execution as it last stood. (#1083)
- 🐛 The REST API, `New-JIMSchedule` and `Set-JIMSchedule` create and retime Schedules from the Specific Times and Interval patterns, and a Sunday-only `New-JIMSchedule` no longer runs every day.

#### Portal

- 🐛 The Schedule editor no longer saves run times at different minutes past the hour, which all ran at the first time's minute; it keeps **Save** disabled until they share one. (#2070)
- 🐛 Every Metaverse Object change links to the Activity it was made in, including deletions and data generation, and the initial administrator's creation is recorded as made by System. (#2460)
- 🐛 Links to Metaverse Objects that led to pages that do not exist now open the object: **Deleted By**, references in a deleted object's change history, the Source Metaverse Object on Pending Exports, and Operations history. (#2066, #2146, #2151)
- 🐛 Changes made through the REST API to Schedules and Example Data Templates, and factory resets, are recorded as the API key or person who made them; upgrade corrects history already recorded where it can. (#2066)
- 🐛 Following a reference from one Metaverse Object to another shows the new object's details, where the first object's could stay on screen. (#348)
- 🐛 An export scope review's execution item reads as an **Export Scope Review** of its Metaverse Object, links it, and starts its causality from it. (#1971, #1982)
- 🐛 An Activity names each object it provisioned, deprovisioned or disconnected by its own type in a Connected System with more than one.
- 🐛 Sorting or searching a large Activity's execution items by name no longer times out: 40,000 items sort in under a second rather than 48.
- 🐛 A running import's Activity page fills its execution items as the run saves them, and a running Activity no longer reads "Finishing up" while objects are still being processed.
- 🐛 Pending Export pages show true or false, Long Number, Decimal and GUID values instead of `[null]`, and every page shows a date's fraction of a second when it has one. (#2153)
- 🐛 `%`, `_` and `\` in a Predefined Search criterion or a list's search box match themselves, so "starts with svc_" no longer also finds "svcX…". (#2053)
- 🐛 The Pending Deletions page can be reached from **Administration** and from an Object Type's Deletion Rules panel. (#2059)
- 🐛 Data Generation Templates honour a true-or-false attribute's share of true values (**Objects given true (%)**), which was accepted and ignored. (#877)
- 🐛 A Data Generation Template attribute's **Population %** leaves exactly that share of objects with a value (100 of 200 at 50%, not about 124), including attributes that depend on another's value. (#2437, #2448)

#### Operations and deployment

- 🐛 JIM's web portal, Worker and Scheduler no longer grow in memory with every page load, request and task until restarted. (#2115)
- 🐛 The bundled PostgreSQL starts on hosts with less than about 10 GB of memory, the documented 4 GB minimum included: the installer sizes its memory to the host, on Docker and Podman. (#1943)
- 🐛 History retention no longer stops removing Activities when a Metaverse Object change recorded in one outlives it. (#2460)
- 🐛 Restarting JIM renews an expired infrastructure API key (`JIM_INFRASTRUCTURE_API_KEY`) for another 24 hours, so it can recover access, such as after a Factory Reset; a disabled key stays disabled. (#2278)
- 🐛 After the encryption keys are lost, JIM.Worker starts and configuration changes save again, so the Connected System secrets the recovery asks for can be re-entered. (#2124)
- 🐛 The **Stale task timeout**, how long a running task may go without a heartbeat before JIM recovers it from a crashed Worker, appears among the Service Settings and can be changed. (#2060)
- 🐛 Changing a Run Profile's Safeguards limits or Verification Mode is recorded in its Connected System's configuration change history. (#2049)
- 🐛 JIM's logs are quieter: a query cancelled on purpose, such as by someone leaving a page, no longer logs as an error, and a reference to an object JIM never joins logs one summary per run instead of a warning per group.
- 🐛 On Podman, stopping or restarting JIM no longer leaves its connections open on the bundled PostgreSQL for about two hours. (#1980)
- 🐛 A rootful Podman JIM survives a firewalld reload, and on RHEL-family hosts a restart, instead of losing its database; upgrading from v0.16.0 or earlier, apply the settings the Podman page shows. (#2009)
- 🐛 On Ubuntu 24.04, a rootful Podman JIM's services no longer crash and restart; upgrading from v0.16.0 or earlier, add the AppArmor rule the Podman page shows and restart the server. (#1953)
- 🐛 The commands for operating a rootless Podman JIM work on a minimal RHEL-family host such as AlmaLinux 9: use the documented `jim-systemctl`. (#1955)
- 🐛 A service waiting for its database at start-up names the address the database's name led to. (#2009)
- 🐛 When `setup.sh`, run again over an installation, stops before starting JIM, it puts the installation's files back, and an upgrade that fails part-way on Docker no longer leaves its `.previous` files behind. (#1994, #2155)
- 🐛 Rolling back an air-gapped upgrade on Docker's containerd image store no longer tries to download the previous PostgreSQL image. (#2299)
- 🐛 When JIM is not ready after installing or upgrading, `setup.sh` names each container that is not running properly, with the end of its log. (#1944)
- 🐛 `setup.sh` stops before starting anything when given a `JIM_DB_SHARED_BUFFERS` the host cannot hold, and warns above half the host's memory. (#1948)
- 🐛 `setup.sh` writes a given `JIM_INFRASTRUCTURE_API_KEY` into `.env` on Docker, as it already did into Podman's secret, and refuses a key JIM would not create. (#1950)
- 🐛 Running `setup.sh` again over a Docker installation restarts `jim.web` when needed, so JIM serves the certificate that run issued. (#1956)
- 🐛 Declining `setup.sh`'s **Start JIM now?** prints commands that work, on Podman with systemd too. (#1984)
- 🐛 `sha256sum -c checksums.sha256` in an extracted release bundle now passes; it failed on every line in every earlier release. (#1942)

### Security

- 🔒 JIM's images and its own .NET packages move to .NET and ASP.NET Core 10.0.13, fixing the vulnerabilities in the earlier runtime and packages, including CVE-2026-88092, a critical ASP.NET Core security feature bypass.
- 🔒 JIM no longer accepts tokens signed by a key your identity provider has retired, which it did for up to an hour after a rollover, even one made because the key was compromised. (#2442)
- 🔒 The REST API refuses to let a signed-in administrator remove themselves from the Administrator role; the check compared the wrong identifier and never applied. (#2152)
- 🔒 The portal's Content Security Policy allows WebSocket connections only to JIM itself, where script injected into the portal could have opened one to any host to send data out. (#2603)
- 🔒 An Oracle Database connection over TCPS checks that the server's certificate was issued for the host JIM connects to, where it accepted any certificate chaining to a trusted authority. (#2589)
- 🔒 JIM no longer exports a `password` through an Attribute Flow on any Connector, so no password is sent or kept in cleartext; upgrading deletes those JIM held, as the upgrade guide's Credential errors after upgrading describes. (#2091)
- 🔒 The SCIM 2.0 Client Connector refuses a plain-HTTP OAuth Token Endpoint URL except for loopback addresses, so a Client Secret is never sent unencrypted; change an existing one to HTTPS. (#2093)
- 🔒 The unauthenticated readiness check (`/api/v1/health/ready`) no longer returns the error behind a failure, which could reveal database connection details. (#2188)
- 🔒 Expressions refuse .NET reflection (`GetType()`, `typeof` and anything reached through them) when you save them as well as when they run. (#2053)
- 🔒 An Initial Password no longer enables an account your `userAccountControl` Attribute Flow creates disabled, such as a pre-hire's. (#2064)
- 🔒 A password delivered to Active Directory or Samba AD as an export disables the account no longer re-enables it. (#2161, #2173)
- 🔒 API requests refused for an expired, mis-signed or malformed SSO access token are recorded in the security audit log, as failed API keys and sign-ins already are. (#2108)

### Performance

- ⚡ Synchronisation processes the Object Types groups refer to before the groups themselves, so membership resolves as each group is processed; on a directory of 750,000 people and 40,000 groups this removed a 29-minute **Resolving cross-page references** step. (#2492)
- ⚡ **Resolving cross-page references**, still needed for references within one Object Type such as managers and nested groups, is about four times faster per value, and joining groups no longer slows down as a synchronisation creates more of them. (#2492)
- ⚡ A group referencing an object JIM never joins, such as a contact, synchronises in the main pass instead of being redone every run; on 790,007 directory objects this took 11 minutes off a 26-minute repeat Full Synchronisation.
- ⚡ Synchronising a large group is much faster: creating its Metaverse Object no longer takes time that grows with the square of its membership, which cost 211 seconds for one page of groups in a directory of 750,000 people. (#2598)
- ⚡ Large exports no longer slow down as they progress: at 790,000 Pending Exports a batch read fell from about 137 ms to about 5 ms. (#2496)
- ⚡ An export's **Exporting deferred changes** step works through exports waiting on references a chunk at a time and shows its progress throughout, where it sat at 0% for six minutes and used most of the Worker's memory on 790,000 objects.
- ⚡ Very large groups open quickly: a Metaverse Object or Connected System Object page for a 594,000-member group loads in under half a second, where it took 5 to 18 seconds.
- ⚡ An execution item's page, causality panel and change history read a change's values a window at a time, so a change to a 600,000-member group opens instead of timing out. (#2498)
- ⚡ The Connected Systems list opens in a fraction of the time on large deployments, counting each system's objects once rather than up to six times per visit, and the Connectors and Synchronisation Rules lists load once per visit instead of three times.
- ⚡ Typing a new search in a large Connector Space cancels the search still running, so the database works only on the latest term.
- ⚡ Configuration Change Previews that weigh up every affected object evaluate them once rather than twice, so the full answer arrives in about half the time. (#1530)

## [0.16.0] - 2026-09-29

### Added

- ✨ JIM can now be deployed with Podman, rootful or rootless, with no Docker or other extra software, including air-gapped: the setup script installs it on RHEL and other Podman hosts, and systemd starts it at boot. Ansible can deploy it too. (#1808)
- ✨ Air-gapped installs use the same setup script: run it inside the extracted release bundle and it loads the images and installs without an internet connection. (#1808)
- ✨ `setup.sh --upgrade` upgrades a Docker installation, online or from a release bundle: it keeps your settings and compose files of your own, refuses to overwrite edited ones, and puts everything back if it fails before JIM restarts. (#1854)
- ✨ Adding an auxiliary class to a Connected System Object Type now lists the attributes each class would contribute, in a dialog that opens on the suggested classes and applies several at once; REST and `Get-JIMConnectedSystemAuxiliaryClass` return them too.
- ✨ Feature flags let JIM roll out a capability gradually: Preview features can be switched on from Service Settings, PowerShell (`Get/Enable/Disable-JIMFeature`) or REST, each change fully audited. (#1781)
- ✨ Set once per Schedule whether it stops or continues when a step fails, with each step able to follow the Schedule or override it (including via the new `Set-JIMScheduleStep` cmdlet); existing Schedules behave exactly as before. (#1787)
- ✨ A Schedule run that carried on past a failed step now ends **Complete With Error**, naming the failed steps, instead of a plain Complete, so the portal, PowerShell and monitoring scripts can tell it apart from a clean run. (#1787)
- ✨ The Connector Space list's new **Columns** menu shows or hides the External ID and Secondary External ID columns, remembered per Connected System in your browser, so an LDAP directory's list can show just the distinguished names.

### Changed

- 🔄 Multi-valued attributes on Connected System Object and Pending Export pages now list their values in the row, as on a Metaverse Object, instead of behind **+n more**; over 10 get a scrolling table in the row. The Metaverse Object Table view gains search and sorting.
- 🔄 The portal is more compact, with smaller text, denser forms, buttons and tables, so more fits on screen; lists open with dense rows unless you chose otherwise.
- 🔄 The Connected System's **Partitions & Containers** tab is now called **Scope**: it is where you choose what JIM manages in a system, whatever shape that takes. Links to the old tab name open the Details tab.
- 🔄 The Password Channel check and the discovered Password Policy now sit on the Connected System's **Passwords** tab, beneath the Password Synchronisation settings, rather than on the Schema tab.
- 🔄 A Connected System's Schema tab now opens on a one-line status with a Refresh Schema button instead of a warning band, and each Object Type shows Attribute Selection before its settings.
- 🔄 The Auxiliary Classes panel on a Connected System Object Type now shows what the type is made of (its class plus the merged auxiliary classes) instead of listing every auxiliary class in the schema, so Attribute Selection is no longer pushed off the screen.
- 🔄 The Directory Capabilities card on a Connected System's Details tab is now a compact strip of detected facts beneath the form, with its explanation in an info button.
- 🔄 A Schedule step's failure setting now also covers a step that cannot be queued when the Schedule starts, and in parallel steps only a step that actually failed decides whether the Schedule stops. (#1768)
- 🔄 Deselecting an Object Type now takes it out of management: the next Full Import obsoletes its objects, as for a partition, and it is refused while an enabled Synchronisation Rule manages the type. (#1474)
- 🔄 JIM now serves HTTPS out of the box, with your organisation's certificate or one the setup script creates, so sign-in works from any machine without a reverse proxy. Before upgrading, put the certificate in the `tls` folder beside the compose files. (#1808)
- 🔄 The production compose file now publishes the web UI and API over HTTPS on the standard port, 443, so JIM's address needs no port (set `JIM_WEB_PORT` to change it).
- 🔄 The setup script installs in `/opt/jim` when run as root, waits until JIM is ready, and keeps a copy of itself there to renew (`--renew-certificate`) or change (`--certificate`) JIM's certificate. (#1808)
- 🔄 The Worker now reports healthy while it upgrades the database or warms its caches at start-up, so a long upgrade no longer looks like a hung Worker. (#1808)
- 🔄 JIM's services now wait for the database at start-up, logging each attempt, instead of exiting and restarting until it is available; an external database that is briefly unreachable no longer takes the web portal down. (#1808)
- 🔄 A Delta Import stopped because an Active Directory or Samba AD domain controller's invocationId changed now says the directory was probably restored from a backup or snapshot, why continuing would miss changes, and that a Full Import fixes it. (#1853)

### Fixed

- 🐛 Sync Preview now reports an Attribute Flow whose Missing Input Behaviour is "Fail the object" as a blocking error, in the words the synchronisation records, instead of failing to preview, and lists generated values in the same order the synchronisation does.
- 🐛 A group with more members than Active Directory returns in one read (MaxValRange, 1,500 by default) now imports with every member, instead of failing as a configuration error naming `member;range=0-1499`. (#1853)
- 🐛 Schema, container and domain controller discovery on Active Directory now read page by page, so a forest with more attributes, organisational units or domain controllers than MaxPageSize (1,000 by default) no longer fails with "size limit exceeded". (#1853)
- 🐛 A signed-in administrator can now update or revert a Service Setting through the REST API (`PUT`/`DELETE api/v1/service-settings/{key}`); the change is attributed to them instead of being refused with a misleading 400. API key callers and the portal were unaffected. (#1802)
- 🐛 A queued Pending Export change is now withdrawn instead of exported once nothing authorises it (its Attribute Flow or Synchronisation Rule was disabled or removed, or the object left scope with Disconnect) or the Connected System already holds the value.
- 🐛 A Run Profile execution that fails while saving its changes to the database is now recorded as failed, with its error, instead of Complete. (#1874)
- 🐛 When a pinned domain controller stops answering, JIM now clears the pin as documented, so the next run re-discovers a domain controller instead of failing against the same unreachable one every time. (#1875)
- 🐛 An import that fails after reading its changes no longer moves the Connected System's change watermark on, so the next Delta Import reads those changes again instead of silently skipping them. (#1868)
- 🐛 Air-gapped installs with the bundled PostgreSQL now work on Docker's classic image store, which could not find the bundle's PostgreSQL image. (#1854)
- 🐛 Drift Correction now reverts an attribute edited in a Connected System whose import Attribute Flow reads a different attribute (a `displayName` edit where Display Name comes from `givenName` and `sn`), instead of leaving the two out of step. (#1864)
- 🐛 A Delta Sync that removes objects no longer skips others: when more than one page of changes included deleted objects, about half were left unprocessed until the next Full Sync (for example, a leaver's account deleted from a target directory stayed in JIM).
- 🐛 Running the setup script again over an installation with the bundled PostgreSQL no longer locks JIM out of its database: it keeps the database's password instead of generating a new one. (#1808)
- 🐛 New Docker installations no longer trust the development identity provider's token issuer, `http://localhost:8181/realms/jim`, which the settings template set. On an existing one, delete the `JIM_SSO_VALID_ISSUERS` line from `.env` unless you added it yourself. (#1808)
- 🐛 Installing with the setup script's bundled PostgreSQL works: it pointed JIM at `localhost` instead of the bundled database, so JIM never started.
- 🐛 The release bundle's PostgreSQL image now loads under its name, so an air-gapped install with the bundled database finds it.
- 🐛 The setup script no longer stops at `Failed to download .env.example`, and the manual download commands in the Deployment Guide and Quick Start work again: releases publish the environment template as `default.env.example`.
- 🐛 A Synchronisation Rule attribute flow created with every inbound value processing option turned off is now saved that way; previously it was saved with "treat whitespace as no value" switched back on.
- 🐛 The LDAP Connector's Delete Behaviour setting now shows Delete, the value export uses when it is unset, instead of an empty dropdown.
- 🐛 Connected Systems now receive settings their Connector gains in a later release, and unset settings take a newly declared default, when JIM starts; previously these reached only Connected Systems created afterwards, so a new setting never appeared on existing ones.
- 🐛 The File Connector's import no longer fails when Delimiter is blank; it uses the default comma, as export already did.
- 🐛 Discover Domain Controllers, refused on a directory that is not Active Directory or Samba AD, now names the detected directory as the portal does elsewhere ("389 Directory Server") rather than by its internal identifier.
- 🐛 An auxiliary class's contributed attribute count (portal, REST and PowerShell) no longer includes attributes the Object Type already carries, such as the directory's common entry attributes, which overstated every class by the same few.
- 🐛 Opening JIM over plain HTTP from another machine no longer loops endlessly between JIM and the identity provider; sign-in stops on a page explaining that browser access from other machines requires HTTPS. A one-off lost sign-in cookie is still recovered automatically.
- 🐛 `Get-JIMScheduleExecution -Status` and the REST API's Schedule Execution list now return only executions with the requested status, instead of every execution.
- 🐛 A Schedule with a step that cannot be queued, for example because its Connected System is being deleted, no longer runs its earlier steps and then reports Complete; it runs nothing, fails naming the step, and each step shows why it did not run. (#1768)
- 🐛 A Schedule Execution cancelled while a step is running now stays cancelled, instead of being marked Complete or Failed when that step finishes. (#1768)
- 🐛 An object that leaves scope but keeps its join is now recorded as **Left scope, join kept**, naming its Synchronisation Rule, rather than as an Attribute Flow that never happened and inflated the Activity's Attribute Flows count. (#1649)
- 🐛 A Synchronisation Rule or Attribute Flow disabled with a reason (as a schema refresh's "Apply and Disable Dependents" does), or re-enabled afterwards, is now classified in the configuration change history instead of being recorded without a classification. (#1753)
- 🐛 The SQL Connector now matches Microsoft SQL Server's legacy `datetime` columns exactly, so a Delta Import no longer skips changes sharing a timestamp, stalls on them, or re-reads unchanged rows, and an export keyed on such a column finds its row. (#1451)
- 🐛 Reordering an attribute's priority straight after deleting a contributing Synchronisation Rule no longer fails while its values are being recalled: the rule drops to the bottom and may be left out. A refused order now names what is missing. (#1597)
- 🐛 On Oracle Database, a Delta Import reading a `TIMESTAMP WITH TIME ZONE` watermark or change-log column no longer skips or re-reads changes when the Connected System's Database Time Zone is not UTC. (#1783)
- 🐛 A new deployment using the bundled PostgreSQL container now starts, instead of failing to create its database because of the `LANG` setting in `.env`.
- 🐛 A production deployment is now reachable at the address the setup script gives, and the `jim.web` container reports healthy instead of unhealthy.
- 🐛 The air-gapped release bundle no longer ships development settings (a demo Keycloak with `admin`/`admin`, PostgreSQL open on port 5432) that `docker compose` applied automatically when run without `-f`.
- 🐛 Case-insensitive Object Matching Rules treated `_` and `%` as wildcards, so `j_smith` could match `jxsmith` and join the wrong object, on inbound joins and export matching alike; they now require an exact case-insensitive match.
- 🐛 Filtering Metaverse Objects by attribute value (REST `filterAttributeValue`, `Get-JIMMetaverseObject -AttributeValue`) treated `_` and `%` as wildcards and could return objects with a different value; it now returns only exact case-insensitive matches.
- 🐛 JIM's services now exit with a failure code when they stop on an error, instead of reporting a clean stop to the container runtime, systemd or monitoring. (#1808)
- 🐛 A synchronisation that fails while saving its progress is now marked Failed straight away, instead of only after two further attempts that logged misleading database errors.
- 🐛 Deleting a Pending Export no longer leaves its attribute changes behind in the database, where they accumulated indefinitely. (#1818)
- 🐛 Synchronisation no longer reopens Failed Pending Exports, or counts errors against exports awaiting confirmation; this could silently strand an export outside both the export queue and the Failed list.
- 🐛 A Failed Pending Export now clears automatically once a confirming import shows every change it asserts has taken effect, without waiting for a manual retry.
- 🐛 A Pending Export interrupted by a worker crash or restart mid-export is recovered when the worker next starts, instead of being stranded in Executing forever.
- 🐛 A cancelled import no longer records the connector's new watermark when it staged nothing, so the next Delta Import reads from the watermark the cancelled run started with instead of silently skipping the changes it never imported. (#1853)

### Security

- 🔒 The setup script makes `.env`, which holds the database password and the identity provider's client secret, readable by its owner only. (#1808)
- 🔒 The Worker container no longer holds the `SYS_ADMIN` and `DAC_READ_SEARCH` Linux capabilities, which it never used. (#1808)
- 🔒 On Docker, the bundled database container no longer receives JIM's settings and secrets, such as the identity provider's client secret, which PostgreSQL never used. (#1862)

### Performance

- ⚡ Synchronisation no longer queries the database once per object to look for an existing target object before provisioning; it checks once per page, speeding up large initial synchronisations.
- ⚡ Large imports do much less database work: new objects are no longer looked up one at a time, the object type's schema is no longer reloaded for every object, and checking that provisioned objects were created no longer loads each one in full.
- ⚡ Synchronisation starts and writes faster: it skips a redundant lookup when provisioning, and writes each page of objects, Pending Exports and Activity results in bulk.

## [0.15.0] - 2026-09-23

### Added

- ✨ An info icon beside key terms such as Projection, Join, Connector Space and Pending Export explains each one where you first meet it, with a link to the glossary. (#1670)
- ✨ **Service Health** on Administration > Operations shows whether the Worker and Scheduler are healthy, what each is doing and which version it runs, with a portal-wide banner if one stops or stalls; also via REST and `Get-JIMServiceHealth`. (#1635)
- ✨ Run Profile Safeguards cap how many creates, updates and deletes an Export may attempt, and how many deletions a Full Import may detect, so a broken filter or mistaken rule change warns instead of making mass changes. (#1618)
- ✨ A new **Data Flow** view under Administration > Schema lists every Attribute Flow across all Connected Systems in both directions, showing where each attribute's value comes from and what writes it out; also via REST and `Get-JIMDataFlow`. (#1199)
- ✨ Data Generation Templates can now be created, updated and deleted through the REST API and PowerShell, validated as a whole before anything is saved; built-in templates stay protected. (#894)
- ✨ The Schema **Object Types** and **Attributes** tabs can now be filtered, by Deletion Rule, data type, plurality, built-in status and Metaverse Object Type.
- ✨ A Connected System's details page shows a **Directory Capabilities** card with what JIM has detected about an LDAP directory, such as its type, vendor, paging support and pinned domain controller; also via REST and PowerShell. (#231)
- ✨ The Synchronisation Rules list can now be filtered by Connected System, direction, action and status alongside the search box, with the same filters on the REST API and `Get-JIMSyncRule`.
- ✨ The Activity history can now be filtered from the REST API and `Get-JIMActivity` by operation, outcome, status, initiator, date range, Connected System, Run Profile and Schedule, with combined filters matching the portal's results exactly.
- ✨ Deleting Metaverse Objects when an authoritative source disconnects can now wait until **all** selected sources have gone (the new default), so one source system failing or being rebuilt cannot trigger deletions. (#119)
- ✨ The LDAP Connector now pins connections to a single Active Directory or Samba AD domain controller, avoiding the replication-lag and Delta Import risks of reaching a different one each run; a Preferred Domain Controller can be named instead. (#230)
- ✨ A **Discover...** action beside the LDAP Connector's Preferred Domain Controller lists every domain controller in the forest with its Site, in the portal, REST API and PowerShell (`Get-JIMConnectedSystemDirectoryServer`). (#1167)
- ✨ A directory's own configuration and operational object classes, such as OpenLDAP's `cn=config` classes and 389 Directory Server's console classes, are now hidden on a Connected System's Schema tab; **Show internal object types** reveals them. (#434, #1745)
- ✨ JIM now warns when a **When Last Connector Disconnected** Deletion Rule will keep Metaverse Objects alive because provisioned objects still count as connectors, and Activities record the values preserved at each disconnection. (#1570)
- ✨ Deleting a Connected System now offers **Deprovision through synchronisation** (the default), processing every object as a normal disconnection as a monitored, resumable operation, or immediate deletion that keeps contributed data. (#809)
- ✨ Deleting a Synchronisation Rule or Attribute Flow that contributed Metaverse values now asks whether to recall them (the default, letting surviving contributors take over by Attribute Priority) or keep them; rule recalls run as a monitored background operation. (#1533, #1537)
- ✨ `Remove-JIMSyncRule -Wait` blocks until a Synchronisation Rule's value recall has finished and the rule has gone, so scripts no longer race the background deletion; a recall that fails or times out is reported as an error. (#1597)
- ✨ After a Connector Space clear and re-import, the next Full Synchronisation applies each type's Deletion Rule to objects that did not return, honouring grace periods, and refuses if far fewer objects returned than were cleared. (#1605)

#### Sync Preview

- ✨ **Sync Preview** shows what synchronising a Connected System Object or Metaverse Object would do, including whether a Metaverse Object would be deleted and which downstream objects would be deprovisioned, without changing anything. (#1519)
- ✨ A Metaverse Object's new **Connections** tab lists every joined Connected System Object with its role, join type and State; the same detail is returned by the REST API and `Get-JIMMetaverseObject`. (#1519)
- ✨ The Connector Space list now shows each object's **State** (In sync, Update pending, Export failed, Obsolete and more), also on the REST API and `Get-JIMConnectedSystemObject`. (#1519)
- ✨ Attribute value changes now record which Synchronisation Rule contributed each value, across change history and Pending Exports, in the portal, REST API and PowerShell. (#1519)

#### Configuration Change Preview

- ✨ A configuration change can now be previewed before it is saved, starting with a Metaverse Object Type's deletion settings: see which Metaverse Objects would become, or stop being, eligible for deletion, and drill into them. (#827, #1114)
- ✨ Saving a configuration change that affects synchronisation now confirms what changed, with before and after values and a plain statement of anything that could delete or disconnect objects; cosmetic edits save without a prompt. (#827)
- ✨ Connected Systems now show when configuration changes are waiting on a Full Synchronisation to take effect, with a distinct warning when one is destructive; also on the REST API and `Get-JIMConnectedSystem`. (#827)
- ✨ A Configuration Change Preview opens with a plain-English summary of what saving would do, worst consequence first, and names the kind of edit each row describes, such as a domain change, a container move or a case-only change. (#827, #1275)
- ✨ Connected System changes can now be previewed before saving: deselecting Object Types, attributes, partitions or Containers, and changing Object Matching Rules, each report which objects would stop importing, disconnect or join differently. (#1251, #1457, #1475)
- ✨ Synchronisation Rule changes can now be previewed before saving: Attribute Flow, Scoping Criteria, deprovisioning actions and the rule's behaviour switches each report which objects would be affected and how. (#1115, #1436, #1437, #1443, #1462)

#### Schema Refresh

- ✨ **Refresh Schema** now shows what changed (additions, removals and data type changes) before anything is applied, so you can apply or discard it; also via REST and `Import-JIMConnectedSystemSchema -Preview`. (#421)
- ✨ A destructive schema refresh now offers a clear choice: cancel, apply as-is, apply and disable the Synchronisation Rules and Attribute Flows it invalidates, or apply and remove them for a decommissioned Object Type or attribute. (#1485)

#### Attribute Flow

- ✨ An individual Attribute Flow can now be disabled (or created disabled) without touching the rest of its Synchronisation Rule, in the portal, REST API and PowerShell. (#1485, #1537)
- ✨ An Attribute Flow's settings, such as its Expression or Initial Export Only, can now be changed in place over the REST API and `Set-JIMSyncRuleMapping`, keeping its Attribute Priority position. (#1361)
- ✨ An Expression can now choose what happens when an attribute it reads has no value: evaluate anyway (the default), contribute nothing, or fail the mapping or the object, so structurally broken values never flow. (#1361)
- ✨ An Expression can now be tested where it is written in the portal, with a box for each attribute it reads, so a malformed result is caught before the Synchronisation Rule is saved. (#1405)
- ✨ The Attribute Flow editor now shows where a new inbound mapping sits in its Metaverse Attribute's priority order, and **Null is a value** can be set there and via `New-JIMSyncRuleMapping`. (#1199)
- ✨ The Attribute Flow editor now suggests the Metaverse Attribute (or, for export, the Connected System attribute) a Standard Mapping pairs with your source, with one-click apply, and explains any suggestion it cannot apply. (#1122)

#### Partitions and Containers

- ✨ A selected Container can now import only the objects held directly in it (**This level only**) rather than its whole subtree, letting Containers beneath it carry their own scope. (#351)
- ✨ Each Container now shows how many objects it holds, read from the Connected System itself, so you can decide what to manage before the first import. (#1276)
- ✨ A Container can now be excluded from a selection made above it, with nesting and previews, and each import reports how many objects every exclusion removed. (#1255)
- ✨ Container Scope can now be edited as text, one statement per line, so it can be pasted, reviewed, kept under version control or copied between Connected Systems; also via PowerShell. (#1255)

#### LDAP Auxiliary Object Classes

- ✨ Auxiliary object classes on OpenLDAP and 389 Directory Server (such as `posixAccount`) can now be merged into an Object Type, making their attributes available to flow; JIM adds the class on export alongside the attributes that need it. (#492)
- ✨ Object Types defined by an auxiliary class can now be provisioned by naming the **Structural Carrier Class** to create them with. (#492)
- ✨ Auxiliary class discovery reports which classes a directory's entries actually carry, by quick sample or full scan, to guide which to merge; it changes no configuration. (#492)

#### SQL Connector

- ✨ The new SQL Connector synchronises with Microsoft SQL Server and Oracle Database tables and views, with Full and Delta Imports and exports, nothing native to install, and encrypted connections by default. (#170)
- ✨ An attribute can now be marked **Set on creation only**, so a table keyed on a natural identifier such as an employee number can be provisioned into without JIM ever rewriting the key. (#170)
- ✨ Oracle whole-number columns are now read as whole numbers, so they can flow into built-in numeric Metaverse Attributes such as Employee Number; refresh an existing Connected System's schema to adopt this. (#1354)
- ✨ The data type JIM inferred for a SQL or Oracle attribute can now be corrected per attribute on the Schema tab until the attribute is in use; also via REST and `Set-JIMConnectedSystemAttribute`. (#1354)

#### Certificates

- ✨ When an LDAPS connection fails because of the directory's certificate, JIM now shows that certificate, which check it failed and what to do, when testing settings and on the failed Activity. (#1132)
- ✨ A server's certificate can now be trusted straight from the failure that reported it, or fetched in advance from a Connected System's settings, after confirming its thumbprint; also via REST and PowerShell. (#1139)

#### Passwords

- ✨ Password Synchronisation now delivers: each change is queued encrypted per Connected System and sent by a dedicated Password Delivery Service within about a second, with retries, parking of refused changes, and only the newest password sent. (#1119, #1635)
- ✨ Password Synchronisation can now be configured per Connected System on a new Passwords tab, setting the target Object Type and retry behaviour, with a separate enable switch so it can be prepared ahead of a change window. (#1119)
- ✨ **Only send passwords over an encrypted connection** makes a Connected System refuse to send any password over a connection JIM cannot confirm is encrypted, leaving the work queued rather than warning and sending anyway. (#1119)
- ✨ REST endpoints that accept a password refuse requests unless the transport is confirmed encrypted, with guidance for TLS terminated at a reverse proxy JIM has not been told to trust. (#1119)
- ✨ **Set Password** resets a person's password on the accounts you choose (none selected by default), generated to satisfy the strictest policy among them, or propagates their own change to every system using Password Synchronisation. (#1119, #1172, #1635)
- ✨ An administrator can now set the password on a single account from its Connected System Object, typing one or generating one that meets the system's policy, with masked copy and every attempt recorded as an Activity. (#1121)
- ✨ Setting a password over the REST API or PowerShell (`-Wait`) can now wait up to 30 seconds and report what each Connected System did with it, so a service desk can confirm a reset has landed. (#1635)
- ✨ Automation can ask JIM to generate a password that satisfies each target system's discovered policy (`-Generate`), and read a system's policy with `Get-JIMConnectedSystemPasswordPolicy`. (#1121)
- ✨ A person's page now has an administrator-only **Password** tab showing what is still owed to each Connected System, with Retry, and what their recent password changes did on each. (#1119, #1635)
- ✨ A new **Passwords** tab on Administration > Operations lists every queued password change with the target system's own error, counts and filters, never the password itself; also via REST and `Get-JIMPendingPasswordChange`. (#1119, #1635)
- ✨ Queued password changes can be retried or cancelled, singly or in bulk, from the portal, REST API and PowerShell; a cancellation is recorded with who and when rather than silently deleted. (#1119)
- ✨ The Connected Systems list now shows each system's Password Synchronisation state with parked and expired counts, and a **Needs attention** filter. (#1119)
- ✨ Password Synchronisation history has its own retention period (a year by default), which also bounds how long JIM holds a password it cannot deliver; changes still owed are never removed. (#1119)
- ✨ A Synchronisation Rule now warns when an Attribute Flow targets an attribute whose name suggests a password, pointing you to Password Synchronisation instead. (#1119)
- ✨ Connected Systems that accept passwords show the password policy JIM read from the system and a safe, read-only **Check password channel** test covering encryption, mechanism, permissions and policy. (#1121)
- ✨ Password policy discovery now covers OpenLDAP (with the ppolicy overlay) and 389 Directory Server as well as Active Directory, so generated passwords meet each directory's own rules. (#1702)
- ✨ Newly provisioned accounts receive their initial password within seconds, owed for a window each Connected System sets; one the target refuses is parked until the Synchronisation Rule's initial password settings are corrected, and saving them retries it. (#1221, #1316, #1697)
- ✨ A Synchronisation Rule can now give every account it provisions one chosen initial password, so new starters can be told it; JIM advises against it, stores it encrypted and write-only, and requires a change at next sign-in by default. (#1273)
- ✨ The Synchronisation Rules list and each rule's **Passwords** tab now flag accounts parked or expired waiting on their initial password, grouped by what the target system said, and confirm how many a fix will release. (#1221)

#### Run Progress

- ✨ A Run Profile execution's Activity now shows its whole journey as a stepped progress bar, including the Connector's own steps, with durations for finished steps and the step a failed run stopped in. (#454)
- ✨ Imports now show how far through they are: file imports show a percentage and time remaining, and directory imports, including large Delta Imports, show counts and rate as objects arrive. (#454)
- ✨ Long-running File and LDAP Connector work now reports what it is doing on the Activity, so a healthy long phase can be told apart from a stuck run. (#637)
- ✨ The Operations queue now shows each running task's steps and progress, and each running Schedule as a step rail with every parallel task's outcome. (#1162)
- ✨ Automation sees the same steps: the REST API, `Start-JIMRunProfile -Wait`, `Get-JIMActivity -Follow`, `Get-JIMWorkerTask` and `Get-JIMScheduleExecution` report progress as "Step 3 of 7: Saving changes". (#454, #1162)

#### Causality

- ✨ A Run Profile Execution Item's Causality Tree is replaced by a redesigned causality panel: a plain-English summary above **Lineage**, **Timeline** and **Table** views, events in plain language, searchable attribute changes and links to every object involved. (#1087, #1495)
- ✨ The **Lineage** view, which opens first, traces an outcome from its source records through the Metaverse Object to its targets and back to the root cause, highlighting this run's events, and still reads correctly after the objects involved are deleted or renamed. (#1223, #1495)
- ✨ Export Run Profile Execution Items now trace their causal chain back through the synchronisation and import that led to each change, linking to each run along the way. (#1223)
- ✨ The **Table** view lists every change flat, filterable and sortable, grouped by the object each one touched. (#1519)
- ✨ Every card on the Lineage view, queued exports included, carries a coloured Created, Updated, Deleted or Joined marker, so an export states what it did rather than a bare "Exported". (#1495)
- ✨ The causality panel notes when a Metaverse Object was deleted after the run you are viewing, with a link to its deletion record, rather than leaving a dead end. (#1495)
- ✨ When a rejoin cancels a scheduled Metaverse Object deletion, the Lineage now records which Connected System rejoined and which Deletion Rule allowed it. (#1620)

#### SCIM 2.0 Client Connector (#545)

- ✨ JIM now synchronises with any system offering a SCIM 2.0 service provider interface, using one standards-based Connector: it reads the provider's schema, imports users and groups with their memberships, and exports changes back.
- ✨ Delta Imports request only what changed where the provider supports it, and exports send only what changed, preserving attributes JIM does not manage and guarding against overwriting changes JIM never saw.
- ✨ A SCIM connection refused over certificate trust now shows the certificate the provider presented, so you can verify its thumbprint and trust it under Admin > Certificates.
- ✨ Provider rate limits are respected: JIM honours `Retry-After`, backs off with jitter and paces itself, reporting throttling as a warning rather than failing the run.
- ✨ A schema import that had to work around gaps in what a provider publishes now says so, on the schema refresh summary and as a warning on its Activity.
- ✨ An optional **Use Bulk Operations** setting sends exports in batches to providers that support SCIM Bulk, considerably faster over high-latency links; it is off by default, and falls back to per-object requests if the provider does not serve it.

#### Schedule Execution visibility (#1196)

- ✨ The Schedules list now shows how each Schedule's last run ended, naming the step a failed run stopped on, and each Schedule's history button opens a list of all its executions.
- ✨ A new Schedule Execution view shows every step of a run with its outcome, duration and a link to its Activity, so a failed overnight run no longer has to be pieced together.
- ✨ Activities produced by a Schedule now link back to the run and step, and the Activity history can be filtered by Schedule, even after the Schedule is deleted.

### Changed

- 🔄 Delta Import against 389 Directory Server now refuses to run, and Schema Discovery warns, when the Retro Changelog plug-in is not recording deletions, naming the setting to turn on so no deletion is silently missed. (#1479)
- 🔄 An LDAP Delta Import with no change watermark to start from now performs a Full Import and completes with a warning, for every directory type and in line with the SQL and SCIM Connectors, instead of failing. (#1725)
- 🖥️ The Partitions & Containers tab has been redesigned around what you import: a summary of the selection, readable Container names, a filter, a clearer Container Scope control, and **Preview Changes** beside Save. (#351)
- 🖥️ In a Connector Space, a value still waiting on a Pending Export is shown muted and italic with a clock, and its tooltip says whether it is staged or exported and awaiting confirmation; the REST API and PowerShell gain `pendingExportStatus` to match.
- 🖥️ Page descriptions now open from an info button beside the page title rather than sitting as text beneath it, and alerts across the portal have a cleaner, borderless style.
- 🔄 The portal now speaks one vocabulary: Connected System Object and Metaverse Object are written in full, objects are named by type and Connected System ("user Jane Smith in Contoso AD"), and the causality panel uses the portal's own outcome names. (#1666, #1667, #1669)
- 🔄 An export no longer writes objects outside the Containers selected on a Connected System, where JIM cannot read them back; it fails with an error naming the Distinguished Name. **Behaviour change:** select any Container you deliberately export into before upgrading. (#827)
- 🔄 The Activity that deletes Metaverse Objects once their grace period ends is now called **Scheduled Metaverse Object Deletion** (formerly Metaverse Object Housekeeping); Activities recorded before this release keep their original name. (#1668)
- 🖥️ Every object the portal names, from Metaverse Objects to Synchronisation Rules and Pending Exports, now appears as the same linked chip everywhere, including the causality panel and Configuration Change Previews, with its external ID in the tooltip.
- 🔄 A Synchronisation Rule's Connected System, direction and Object Types now sit in a strip beneath the breadcrumbs, visible on every tab, with the arrow drawn the way data flows.
- 🔄 Clearing a Connector Space through the REST API or PowerShell now runs as a tracked background operation with a full audit trail, as it does in the portal; `Clear-JIMConnectedSystem` returns a tracking object and gains `-Wait`. (#1549)
- 🔄 An Object Matching Rule whose scope does not suit the Connected System's matching mode is now refused by the REST API and PowerShell rather than created silently inert, and switching matching mode warns about any rules it would strand. (#1569)
- 🔄 When a source disconnects, JIM now recalls its attribute values only while another source still stands behind the object; an object left with only provisioned target accounts keeps its last known values, protecting live accounts from a transient source outage. (#1570)
- 🖥️ A Connected System now shows how many of its objects are obsolete and waiting on a Synchronisation Run Profile, with a **Review** link, and the Connector Space can be filtered by the Obsolete status. (#1527)
- 🔄 A Synchronisation Rule now refuses a second Attribute Flow to an attribute it already flows to, which was accepted but never honoured; an existing duplicate is refused on its next save, so replace it with one `Coalesce` expression or a second Synchronisation Rule. (#1532)
- 🔄 History retention now runs as **History Retention Cleanup**, a built-in Schedule running daily at 02:30, so you can see when it last ran and what it removed, and re-time or pause it like any other Schedule. (#1118)
- 🔄 Built-in configuration added in a new release (Metaverse Object Types, Predefined Searches, Example Data Sets, Schedules and Roles) now reaches existing deployments on upgrade, leaving everything you have changed untouched. (#916)
- 🔄 A factory reset now restores all of JIM's built-in configuration, and re-applies read-only Service Settings (such as SSO endpoints) from the deployment's environment variables. (#916)
- 🔄 **Breaking:** REST API responses for Connector Definitions, Example Data Sets, Data Generation Templates and Predefined Searches are now purpose-built; scripts reading a Predefined Search's `metaverseObjectType` should read `metaverseObjectTypeName`. (#1447)
- 🔄 An outbound Synchronisation Rule can now write back into the Connected System an inbound rule reads from, so a derived value such as an email address reaches the system the data came from. (#1284)
- 🖥️ Lists and tables throughout the portal now scroll continuously instead of paging, showing their size beside the search box and searching and sorting across the whole list, so a list of eight hundred thousand objects reads as easily as one of eight.
- 🖥️ Scrolling table rows are now one line tall: a cell holding several values shows the first with **+n more** to open the rest, and long text shows in full on hover.
- 🔄 An account queued for removal now shows as **Deprovision queued** in the causality views rather than as an ordinary attribute export. (#1087)
- 🔄 **View deletion record** in the causality views now opens the deleted object's own change history, and Deleted Objects accepts bookmarkable `?mvo=<id>` and `?cso=<id>` links. (#1087)
- 🔄 A Pending Export in the causality views now links to that individual Pending Export rather than the Connected System's whole queue. (#1087)
- 🔄 Objects without a display name, such as LDAP groups, now show their common name or name throughout the portal instead of a raw identifier.
- 🔄 Search boxes across the portal now filter as you type; the query forms on Deleted Objects and Admin > Logs still run when you press Search. (#864)
- 🔄 The REST API now limits paging depth by rows retrieved (1,000,000) rather than page number, so far larger result sets can be paged through; every request accepted before is still accepted. (#487)
- 🔄 Error stack traces are now tucked behind a **Show stack trace** toggle wherever JIM reports an error, so the error message itself leads. (#1132)
- 🔄 A Delta Import against Active Directory or Samba AD now fails fast with a clear error if it reaches a different domain controller from the one its watermark came from; run a Full Import to re-establish the baseline. (#230)
- 🔄 A Connected System's **Connector Space** and **Pending Exports** now sit above its tabs with their counts, reachable from anywhere on its page. (#231)
- 🔄 A Metaverse Object reappearing during its deletion grace period now cancels the deletion only if it reverses the disconnection that triggered it. (#119)
- 🔄 Deletion decisions are now explained from facts recorded when they were made, on the Activity and the Pending Deletions page, so the explanation stays accurate after rules are edited. (#119)
- 🔄 **Breaking:** a successful Schedule Execution's status is now `Complete`, not `Completed`, matching Activities; update any REST or PowerShell script that filters on `Completed`. (#1196)
- 🖥️ A Run Profile execution item's detail page is now split into tabs, with any Pending Export the item created or failed on on its own tab.
- 🖥️ The Projection Details and Metaverse Impact sections have been retired from execution item pages; the causality panel now tells that story, including a **Metaverse Object not deleted** step giving the reason a Deletion Rule chose not to delete. (#1223)

### Removed

- 🗑️ The LDAP Connector's **Certificate Validation** setting has gone, and LDAPS certificates are now always validated; trust a directory's certificate in Admin > Certificates, and fix a name mismatch with a host entry rather than weakening validation. (#1132)

### Fixed

- 🐛 A Schedule that cannot start (for example, because one of its steps runs against a Connected System that is being deleted) now fails once per scheduled run and is tried again at its next run time, instead of failing again every few seconds until the cause is fixed. (#1765)
- 🐛 Delta Import from 389 Directory Server and other changelog-based directories now returns changes, applies deletions, follows renames, and no longer fails with "Duplicate external ID" when an object changed more than once since the last import. (#1479, #1725)
- 🐛 A Delta Import from OpenLDAP, 389 Directory Server or a generic LDAP directory now fails with a clear remedy when the account JIM connects as cannot read the accesslog or changelog, instead of completing with no changes; Schema Discovery warns of the same gap. (#1725)
- 🐛 A Delta Import from Active Directory or Samba AD now imports every deletion: it pages its search of the Deleted Objects container, and fails fast or warns when the account JIM connects as cannot list that container, instead of silently importing none. (#1723, #1724)
- 🐛 An import the directory stops at its search limit now refuses before importing anything from that container, naming the container and explaining that the account JIM connects as needs exempting from the directory's search limits.
- 🐛 The LDAP Connector's hierarchy import now skips, with a warning, any naming context the service account cannot read, rather than failing the whole import. (#1715)
- 🐛 A Full Synchronisation no longer loses a group's provisioning when the group is processed on an earlier page than its members; the group is now created with its members rather than failing at export.
- 🐛 Provisioning withdrawn before it was exported is now cancelled cleanly: JIM exports nothing and reports **Provisioning cancelled**, rather than failing a Delete export or later creating an account for someone out of scope.
- 🐛 Provisioning exported but not yet confirmed by an import is now handled correctly: later changes go as a single Update rather than a second Create, an unconfirmed Create is retried, and an object deprovisioned in the meantime is removed once its Delete is exported.
- 🐛 A synchronisation run no longer fails with a duplicate-key database error, or loses a scheduled deletion, when a Metaverse Object is scheduled for deletion or a joined Connected System Object falls out of scope partway through the run. (#1610)
- 🐛 Two outbound Synchronisation Rules targeting the same Connected System for one Metaverse Object no longer crash a synchronisation run with an unreported error; the clash is reported against the object and the run continues. (#1331)
- 🐛 Synchronisation runs no longer end with a warning for every correctly provisioned person when two outbound Synchronisation Rules with non-overlapping scopes export different Object Types to the same Connected System. (#1399)
- 🐛 An export whose reference cannot be resolved yet now writes everything else straight away and fills the reference in later, so an account whose manager is out of scope is still created, and a reference that can never resolve is reported. (#1398)
- 🐛 Import reference resolution now respects Object Types: two sharing anchor values no longer fail the import, an ambiguous reference is reported rather than guessed, and references to earlier-imported objects resolve whatever the anchor's data type. (#1285)
- 🐛 A deleted Connected System Object is now reported once, by the first import that finds it missing, rather than again on every import until a synchronisation runs, which inflated deletion totals and Causality. (#1527)
- 🐛 After a Connector Space is cleared and re-imported, the next Full Synchronisation now recalls the values its departed objects contributed, handing each attribute to a surviving contributor or clearing it, with the outcome reported on the Activity. (#1549)
- 🐛 A data type an administrator chose for a Connected System attribute now survives a schema refresh, instead of being silently reverted in a way that could write values to the wrong place on the Metaverse Object. (#1354)
- 🐛 Object Matching Rules added in the portal's Matching tab now name the Metaverse Object Type they search, so they match instead of silently projecting duplicate Metaverse Objects; rules that could never match are refused or flagged. (#1458)
- 🐛 Object Matching Rules are now kept and cleared correctly: saving an export Synchronisation Rule in advanced matching mode no longer wipes them, and clearing them deletes them rather than leaving hidden orphans that blocked deleting the Connected System. (#1589)
- 🐛 Switching a Connected System's matching mode now works with API key authentication, so `Switch-JIMMatchingMode` and the REST endpoint can be used from automation. (#1569)
- 🐛 Deleting a Synchronisation Rule, or removing one of its Attribute Flow mappings, now removes everything it owns rather than leaving hidden orphaned configuration behind; orphaned mappings from earlier removals are cleaned up on upgrade. (#1477, #1550)
- 🐛 A Connected System that imported a nested Container hierarchy (an OU inside an OU) can now be deleted instead of failing with a save error. (#1477)
- 🐛 Schedules now run on their cron trigger; a cron-triggered Schedule never fired on its own, and only running one by hand worked. (#1514)
- 🐛 The Worker's memory no longer grows with every task it runs, and its housekeeping now acts on Synchronisation Rule and Metaverse Object Type changes straight away, so an export rule switched from Delete to Disconnect stops deleting without a Worker restart.
- 🐛 A failed Worker task can no longer stop the Worker processing further queued operations until it is restarted. (#1568)
- 🐛 A Run Profile execution item's error heading now names the phase the problem happened in, so import errors a Connector reports, and some export errors, are no longer headed "Synchronisation Failed". (#1150)
- 🐛 An instance interrupted while creating its built-in configuration now recovers on the next start, and an upgraded instance now receives any built-in Connector added since it was installed. (#1287)
- 🐛 A factory reset now completes on deployments with SSO configured or custom configuration such as a Predefined Search's criteria, instead of failing with a 409 or foreign-key error. (#1477)
- 🐛 A finished import's Activity now summarises the whole run, with objects read, created, updated, errors and throughput, instead of showing "0 / 0" from its last internal step. (#170)
- 🐛 The causality view now nests Provisioning and Pending Export outcomes beneath the Attribute Flow that produced them, and an execution item's Attribute Flow count includes references resolved at the end of a batch. (#1428)
- 🐛 The Metaverse Object detail API now returns the object's joined Connected System Objects in its `connectedSystemObjects` field, which always came back empty. (#1606)
- 🐛 `Set-JIMApiKey` now updates an API Key with a single role, or no roles, without a validation error. (#1531)
- 🐛 PowerShell cmdlets that accept a name in place of an id now find it however long the list, rather than reporting "not found" for anything beyond the first page. (#894)
- 🐛 Client IP addresses from IPv4 connections are now recorded in plain IPv4 form on Authentication Activities and in logs, without the `::ffff:` prefix, so one client no longer occupies two rate limit buckets.
- 🐛 The home page's **Run your first synchronisation** step now ticks when any Run Profile is run, including by hand, not only when a Schedule fires. (#1482)
- 🐛 Button labels, chips and selected filter chips now meet WCAG AA contrast in every theme, including outlined and text buttons on the light themes and **Black Dark**. (#1495, #1527)
- 🐛 A long attribute value in a Change History card now ends in an ellipsis with the full value on hover, and uses the card's full width, instead of being cut off mid-value.
- 🐛 Several portal elements now read clearly on every theme: the Connector Space and Pending Exports button counts, the Created and Updated chips on hover, selected Object Types on the **Schema** tab, and selection highlights, which now take the theme's own accent.
- 🐛 The Pending Deletions summary cards, the REST API and `Get-JIMPendingDeletion -Summary` now count every object awaiting deletion rather than the first hundred, and honour the Metaverse Object Type filter.
- 🐛 **My Activity** now filters the list when chosen from the Activity page, the navigation no longer highlights both entries at once, and the **Initiator** filter is disabled on that view.
- 🐛 Returning to a stale sign-in page (a restored tab, the back button, or a refresh) now restarts sign-in cleanly and takes you where you were headed instead of showing an error page; every failed attempt is still recorded as a security Activity.
- 🐛 Partition discovery against Active Directory and Samba AD no longer fails with an access denial on a working, authenticated connection: JIM now declines LDAP referrals rather than following them anonymously. (#1352)
- 🐛 A Metaverse Attribute value is now credited to the Synchronisation Rule that wins Attribute Priority, so deleting a contributing Rule no longer leaves values unowned, and a lower-priority source can no longer overwrite the winner's value. (#1292)
- 🐛 Deleting an Attribute Flow from a Synchronisation Rule over the REST API or with `Remove-JIMSyncRuleMapping` now works; it previously failed every time.
- 🐛 Object Types anchored on a 64-bit whole number or a decimal now import correctly, with deletions detected and no duplicates created. Run a Full Import after upgrading to catch deletions missed while this was broken. (#1283)
- 🐛 An export no longer fails when Drift Correction and a fresh Metaverse value are staged against the same attribute of the same object; the new value now supersedes anything else staged for it. (#1199)
- 🐛 An import Synchronisation Rule's Scoping Criteria are now honoured when its Attribute Flows run, so one system can own a defined subset of objects while another holds the rest, and two Rules competing for a single-valued attribute no longer both write. (#1199)
- 🐛 Adding, removing or retargeting an inbound Attribute Flow in the portal now maintains the Metaverse Attribute's priority order, as the REST API and PowerShell already did. (#1199)
- 🐛 Delta Imports from OpenLDAP and other changelog-based directories now honour the selected Containers, so they no longer import objects a Full Import would never return. (#351)
- 🐛 The Connector Space now shows, searches and sorts on every Connected System Object's External Id, including Active Directory and Samba AD objects anchored on `objectGUID`. (#1286)
- 🐛 Containers discovered from directories other than Active Directory are now named after their leaf component (`Sales`) rather than their whole Distinguished Name; refresh the hierarchy to rename existing ones.
- 🐛 A Schedule Execution containing parallel steps now reports its true number of steps, so its progress reaches its own total in the portal and the REST API.
- 🐛 Deleting a Connected System that still had a queued Clear Connected System Objects task no longer empties the Operations queue.
- 🐛 A queued task whose Connected System or Run Profile has since been deleted now names what it was going to act on, rather than reporting "Run Profile not found!".
- 🐛 The Operations queue no longer opens a separate database connection for every row it displays, which on a busy queue added up to a connection per task per update.
- 🐛 A Connected System's settings can now be saved after changing a setting that controls which others apply: settings that no longer apply stop blocking **Save Settings** with leftover "is required" errors.
- 🐛 Saving a change while a Connected System's external system is temporarily unreachable no longer takes away its Schema, Partitions & Containers and Matching tabs.
- 🐛 Renaming or moving a Container in a directory no longer silently takes it out of import scope: JIM now tracks Containers by the directory's immutable identifier, so your selection survives. (#827)
- 🐛 A Container created in a directory since the last hierarchy refresh now appears on the **Partitions & Containers** tab, so it can be selected. (#827)
- 🐛 Deselecting a Partition now takes effect on every Run Profile, and a Run Profile left targeting a deselected or missing Partition is refused with a clear error and marked **Not selected** in the portal, REST API and PowerShell. (#827)
- 🐛 Problems a Connector reports with an individual imported object now appear on the Activity instead of being discarded, so an import of malformed data no longer finishes looking clean. (#637)
- 🐛 A Full Import no longer fails outright when one imported object names an Object Type missing from the schema; that object is reported and the rest import. (#637)
- 🐛 A setting withdrawn from a Connector no longer lingers on Connected Systems that already held a value for it. (#1132)
- 🐛 Saving an LDAPS Connected System's settings, or retrieving its schema or hierarchy, no longer hangs in the portal when certificates are present in **Admin > Certificates**. (#1132)
- 🐛 Retrieving or refreshing a Connected System's hierarchy from the portal no longer fails with a database error when it discovers a new Partition or Container.
- 🐛 A failed schema or hierarchy retrieval now finishes its Activity as failed with the reason, instead of leaving it in progress for ever.
- 🐛 Importing a schema through the REST API or PowerShell now auto-selects a Connected System's only Object Type, as the portal does, so every surface produces the same configuration.
- 🐛 The REST API's pagination depth limit now protects every paginated endpoint, including the largest lists such as the Connector Space and Pending Exports. (#487)
- 🐛 `-All -Force` on the paginated `Get-JIM*` cmdlets now stops at the API's maximum retrieval depth with a warning, after returning everything it could, instead of failing part-way. (#487)
- 🐛 `Get-JIMSyncRule` now returns every Synchronisation Rule rather than only the first 25.
- 🐛 Saving a Metaverse Object Type's Deletion Rules no longer fails with a database error on any type with attributes bound.
- 🐛 Piping a Connected System into `Get-JIMSyncRule`, as its documentation shows, now works.
- 🐛 The Pending Exports list can once again be sorted by its **Source Metaverse Object** column, and searching it by name once again returns matches.
- 🐛 Selecting a Partition for a domain the connected Active Directory or Samba AD domain controller does not host now fails the import with clear guidance, instead of silently importing nothing. (#230)
- 🐛 `Start-JIMSchedule -Wait` now waits for the run to finish rather than returning immediately while it is still queued. (#1196)
- 🐛 Re-running Schema Import after the directory gains new attributes no longer fails with a duplicate key error, and a failed Schema Import no longer partially applies. (#1171)
- 🐛 After an upgrade your browser now loads the new interface straight away, theme colours included, without a hard refresh, because the portal's stylesheets and scripts are versioned by their content.
- 🐛 A newly created Metaverse Object is no longer described as `00000000-0000-0000-0000-000000000000` in the causality record. (#1087)
- 🐛 The Pending Deletions page and API now list Metaverse Objects scheduled for deletion because an authoritative source disconnected, not only those whose last connector had gone. (#119)
- 🐛 A directory entry matching two selected Object Types, such as **user** and **person** on Active Directory, is now imported once rather than twice, and resolves to the same Object Type on every run. (#492)

### Security

- 🔒 LDAPS connections now fully validate the directory's certificate (issuer, validity and host name) before sending credentials, and honour certificates added in Admin > Certificates alongside the operating system's trust store. (#1132)
- 🔒 The container images now build on the current .NET 10.0.11 base images, clearing CVE-2026-62901 and the systemd advisories CVE-2026-15059 and CVE-2026-16742 (`libsystemd0`, `libudev1`).
- 🔒 The container images now apply Ubuntu's published security fixes at build time, resolving more than seventy low and medium advisories (in `openssl`, `util-linux`, `perl-base` and others) that waited on base image rebuilds.
- 🔒 The PowerShell module no longer writes your API key, passwords or Connected System setting values to debug output, so running a cmdlet with `-Debug` no longer leaks credentials into transcripts, CI logs or shared troubleshooting output. (#1119, #1516)
- 🔒 Attributes holding credential material, such as `unicodePwd` and `userPassword`, can no longer be imported, selected for management, or used in an Attribute Flow; any already selected are deselected and locked, leaving Synchronisation Rules intact.

## [0.14.0] - 2026-07-25

### Security

- 🔒 Values imported from connected systems can no longer forge or corrupt service log entries via embedded line breaks; every such value is now sanitised before logging. Identity display names are no longer written to service logs at all.
- 🔒 The expression evaluation engine has been security-reviewed and hardened with defence-in-depth guardrails, with no change to expression functionality.
- 🔒 Every response from JIM now carries defence-in-depth security headers, including a Content Security Policy, clickjacking denial, and MIME-sniffing protection.
- 🔒 Every NuGet dependency, including transitive packages, is now locked to exact known-good versions, making JIM's builds reproducible and tamper-evident from source through to container image.
- 🔒 Sign-ins and API key authentication attempts now appear in the Activity audit log, with failed attempts grouped by key, IP address and reason so the log stays bounded under a credential-spraying attack. Security events carry their own retention period, defaulting to one year.
- 🔒 Patched a transitive dependency (`System.Security.Cryptography.Xml`) to clear four newly published high-severity advisories. The package arrives via ASP.NET Core Data Protection and is not used by JIM at runtime.
- 🔒 LDAP Distinguished Name parsing is now built into the LDAP Connector, removing the third-party DNParser package, and its non-OSI-approved licence, from JIM's supply chain.

### Added

- ✨ Run Profile executions now report live progress with throughput and an estimated time remaining: on the Activity detail page, from a new lightweight progress REST endpoint, and in the terminal via `Get-JIMActivity -Follow` and `Start-JIMRunProfile -Wait`. (#202)
- ✨ The Operations page now updates in real time: the queue and history react the moment tasks are queued, progress or complete, pushed from the database rather than polled, with automatic fallback to polling if the notification channel is unavailable. (#307)
- ⚡ Schedules now advance between steps and complete near-instantly, instead of waiting up to 30 seconds for the Scheduler's next polling cycle. (#307)
- 🖥️ Executing an Example Data Template now shows a live progress bar on the template page itself, so you no longer have to switch to the Operations page to watch it. (#307)
- ✨ `Invoke-JIMExampleDataTemplate` gains `-Wait` (with an optional `-Timeout`), blocking until generation completes with a live progress display, and `-PassThru` now returns the tracking `ActivityId` and `TaskId`. (#1112)
- ✨ Administrators can now create, rename, re-icon and delete custom Metaverse Object Types, from the portal, the REST API or PowerShell. The built-in User and Group types are protected, and deletion is blocked while any object or Synchronisation Rule still uses the type.
- ✨ Administrators can now create, edit, delete and bind custom Metaverse Attributes, from the portal, the REST API or PowerShell, with a live duplicate-name check. Deletion is blocked only when objects hold a value; configuration-only references cascade behind a confirmation.
- ✨ New built-in Metaverse Attributes make SCIM 2.0 systems map cleanly onto JIM's schema: Emails, Account Enabled, Nickname, Preferred Language, Locale, Time Zone, Middle Name, Honorific Prefix and Honorific Suffix. Existing deployments gain them on upgrade. (#1104)
- ✨ Metaverse Attributes now carry Standard Mappings, recording how each corresponds to its SCIM 2.0 and LDAP/Active Directory counterparts so you can see which attribute to target. They are guidance only; what flows between systems is set solely by your Attribute Flows. (#1104)
- ✨ You can now filter a Metaverse Object Type's list to just the objects holding a value for a given attribute, from the portal (a `hasAttribute:` search), the REST API, or `Search-JIMMetaverseObject -HasAttribute`.
- ✨ Attribute Flows on export Synchronisation Rules can now be marked Initial Export Only: the attribute is set once when JIM provisions the object, then left to the Connected System so Drift Correction ignores it. Ideal for initial passwords and one-time tokens. (#223)
- ✨ Attributes can now be typed as Decimal, an exact fractional number for values like FTE fraction or contracted hours. Decimal values compare numerically in scoping and searches, and round-trip losslessly from import to export. (#1046)
- ✨ Each Connected System can now choose how imports treat reference values that cannot be resolved: raise an error on each affected object (the default), complete with a single warning summary, or ignore them entirely. (#873)
- ✨ The REST API is now protected by configurable rate limiting, tunable from Service Settings without a restart and returning standard 429 responses with Retry-After guidance. Infrastructure API keys are exempt, and the PowerShell module backs off and retries automatically.
- ✨ Background housekeeping that deletes Metaverse Objects past their grace period is now recorded as a Metaverse Object Housekeeping Activity, with every deletion and staged Pending Export visible and filterable on the Activities page. Previously it was only in the log.
- ✨ Full Import Run Profiles gain a Verification Mode toggle that temporarily disables the content-hash skip (see Performance) and reports any disagreement as an error, for validating after an upgrade or investigating a suspected discrepancy. (#1082)
- 🖥️ Multi-valued attribute values on Connected System Object and Metaverse Object detail pages are now browsed in a searchable, paginated table inline on the page, rather than behind a "+N more" dialog.

### Changed

- 🔄 An Attribute Flow mapping a Multi-Valued source attribute to a Single-Valued target now raises a per-object error when an object holds more than one value, instead of silently synchronising an arbitrary one. Pre-v1.0 breaking change: review yours before upgrading. (#435)
- 🔄 Deleting an identity now deprovisions downstream accounts according to each export Synchronisation Rule's Deprovisioning Action, rather than only deleting accounts JIM originally created. Existing rules keep the safe Disconnect default; set Delete per rule to opt in. (#655)
- 🔄 **Breaking (REST API and PowerShell):** the object type in Metaverse Object list responses is now a nested `type` object (`{ id, name }`), matching the single-object response, instead of flat `typeId`/`typeName`. Callers must switch to `.type.id`/`.type.name`. (#813)
- 🔄 The REST API now rejects numeric enum values in request bodies with a `400`; send the string name instead (`"mode": "AllOf"`). Responses and the PowerShell module are unaffected, so only a client hand-crafting request bodies must change. Pre-v1.0 breaking change. (#1060)
- 🔄 The JIM PowerShell module now returns PascalCase property names (`$obj.DisplayName`), following PowerShell convention rather than the REST API's camelCase. Member access is case-insensitive, so only scripts comparing property-name strings need updating.
- 🔄 Paginated list APIs and every `-All` auto-paginating cmdlet now guard against runaway pagination: a page beyond 1000 returns a `400` rather than being silently clamped, and `-All` stops at 1000 pages with a warning. A new `-Force` fetches everything. (#487)
- 🔄 Executing an Example Data Template through the REST API now queues the generation and returns the tracking Activity's id, exactly like the portal, instead of running it inside the HTTP request with no Activity recorded. Pre-v1.0 breaking change. (#1112)
- 🔄 Object Matching Rule sources no longer accept a Metaverse attribute as the source value; export matching always needs a Connected System attribute to compare accounts on, and the standard rule shape now serves both import and export matching. (#1053)
- 🔄 Exports now default to a conservative connector-recommended degree of parallelism when a Connected System's Max Export Parallelism is not set, instead of always running sequentially. An explicitly configured value is always respected.
- 🔄 The LDAP Connector's default Modify Batch Size is now 1000 values per request, up from 100, cutting the round trips needed for very large group memberships by an order of magnitude. Existing Connected Systems keep their stored value; raise it in Export settings to benefit.

### Fixed

- 🐛 Accounts queued for deletion when an identity is deleted are now reported on the Activity of the run that queued them, nested beneath the MVO Deleted outcome and counted in the run's Pending Exports total, instead of appearing only in service logs. (#1044)
- 🐛 A Pending Export execution item now shows its Pending Export's details, including its change type, rather than rendering the panel only for export errors; a queued deletion is now described as such. (#1044)
- 🐛 Provisioning now joins to a matching existing account instead of always creating a duplicate: export matching previously ignored every configured Object Matching Rule, so a rehire's retained account failed with errors such as "The object exists".
- 🐛 Two identities being provisioned at the same time can no longer both join the same pre-existing target system account; the join is now claimed atomically, and the identity that loses the race is provisioned a new account as normal. (#1051)
- 🐛 Export matching now works for Object Matching Rules on Long Number attributes, such as numeric badge identifiers, and rules on attribute types that cannot be matched are reported as a warning in the service log instead of silently doing nothing. (#1052)
- 🐛 Import matching now works for Object Matching Rules on Long Number and Decimal attributes; these previously never joined an incoming account to its existing identity, so synchronisation projected a duplicate instead. (#1046)
- 🐛 An object that left an export Synchronisation Rule's scope and returned before the deprovision executed no longer has its live target account deleted by the stale Pending Delete, even when the returning change touches only the scoping attribute.
- 🐛 Deprovisioning a group member no longer destroys the group's other pending exports: a group with an unexported Delete keeps it, and a group provisioned but not yet exported keeps its Create rather than being stranded unprovisioned.
- 🐛 Membership removals staged when deleting Metaverse Objects now appear on the run's Activity, named by their referencing group and counted into the run's totals; previously an Activity could stage thousands of removals while reporting zero Pending Exports.
- 🐛 Deleting identities referenced by many groups no longer over-reports the resulting membership-removal Pending Exports: each group is now recorded once with its coalesced export (on a 500,000-user run, a reported 21,824 became the 5,421 actually staged).
- 🐛 Deleting objects that other objects reference no longer leaves invisible empty entries behind: group member lists no longer show blank rows or inflated member counts, and later exports no longer stage empty attribute changes. Upgrading cleans up any left by earlier deletions.
- 🐛 Exports running with Max Export Parallelism above one no longer send unresolved reference values (raw internal identifiers) to the target system; reference resolutions are now persisted before the parallel batches execute.
- 🐛 Large exports with many reference-bearing objects no longer fail partway with "the connection pool has been exhausted"; each parallel batch's resources are now released as it completes, instead of being pinned for the rest of the run.
- 🐛 The progress shown while an export works through its deferred reference phase is now accurate. It previously restarted the processed count from zero against the full run total, producing a misleadingly low rate and a wildly inflated time remaining.
- 🐛 Very large imports no longer fail with a database statement timeout while Pending Exports are loaded for reconciliation; the load now runs in bounded chunks (measured at 525,000 Pending Exports with 9.8 million attribute value changes).
- 🐛 Very large synchronisation runs no longer fail with a database command timeout while change history reference links are resolved. Resolution now runs in bounded batches, and the export stage resolves the references its own change records create.
- 🐛 Connected System Objects now retain their partition assignment. The high-volume import write paths silently discarded it, leaving objects invisible to their partition's obsoletion sweep, so they could never be flagged as deleted. (#1046)
- 🐛 Long Number attributes now flow correctly everywhere the other data types already did: inbound flows no longer fail the object, expression results are no longer dropped or truncated, and export evaluation no longer skips a genuine change as no-net-change. (#1046)
- 🐛 The REST API now returns Long Number, Decimal and Binary attribute values instead of null, and every attribute type surfaces its real value in its natural JSON type when listing Metaverse Objects with requested attributes. Binary values are returned as Base64 text. (#1046)
- 🐛 Deletion audit records now retain Long Number, Decimal and reference values, which previously recorded blank, and values beyond the 32-bit range are no longer truncated to a wrong number. The stored attribute values themselves were never affected. (#1046, #871)
- 🐛 The File Connector now writes Binary attribute values to export files as Base64 text, instead of silently writing empty cells. (#1046)
- 🐛 Executing an Example Data Template through the REST API no longer crashes with an index-out-of-range error when generating pattern-based values; a template referencing a genuinely empty Example Data Set now fails with a clear message naming the set. (#1112)
- 🐛 Example Data generation no longer crashes intermittently under load. The parallel generator shared a random number generator that is not safe for concurrent use, so its internal state could be corrupted and abort generation partway.
- 🐛 The Example Data generation progress bar now advances about once a second instead of appearing frozen and then jumping; the CPU-bound parallel generation was consuming every worker thread and starving the progress reporter.
- 🐛 The Operations queue progress bar for Example Data generation now sweeps smoothly from 0% to 100% across the whole job, including the database-persistence phase where it previously sat frozen at 100%, with a rolling estimated time remaining.
- 🐛 The rate and time-remaining estimate on a running Activity now reflect recent throughput rather than a whole-run average, which misled badly on long runs with fast and slow phases. A stalled counter now reads "finishing up" instead of showing a fabricated estimate.
- 🐛 The Activity Operations tab no longer pegs the server at 100% CPU for Activities with tens of thousands of execution items; it now reads only the columns the grid needs (measured: a 26,824-item Activity page went from effectively unusable to about a second).
- 🐛 MVO Deleted and MVO Deletion Scheduled outcomes triggered by an out-of-scope disconnection no longer render as bare labels; each now shows the deleted identity's display name, why the deletion rule fired, and a link to the deletion record browser. (#1086)
- 🐛 Synchronisation runs whose only outcomes were out-of-scope disconnections no longer show an empty Outcomes cell in the Operations history and Activity list; new chips display out-of-scope disconnections and out-of-scope retained joins.
- 🐛 Temporal Scope Reconciliation tasks now display their name and type on the Operations queue, instead of "Unknown WorkerTask type".
- 🐛 LDAP Distinguished Names containing escaped separators (an escaped backslash before a Relative Distinguished Name comma, or a comma inside a quoted value) are now parsed correctly when resolving container hierarchies and parent containers.
- 🐛 Recording an API key's last-used timestamp no longer surfaces error-level log entries when the database is briefly saturated by a large synchronisation run. The last-used display is unaffected beyond a coarser precision.
- 🐛 Closing the browser or navigating away from a tabbed admin page no longer records spurious Error-level entries in the JIM.Web log. Remaining browser-disconnect noise is logged at Warning, so Error entries once again indicate genuine problems.
- 🐛 `Add-JIMScheduleStep` works again, sending step type and execution mode as enum names; it also now passes existing steps through verbatim, instead of silently rewriting any PowerShell or parallel step it did not recognise.
- 🐛 Piping a Schedule into `Get-JIMScheduleExecution` now filters executions to that Schedule. Previously the piped Schedule did not bind, so the cmdlet silently returned every execution in the system whilst appearing to filter.
- 🐛 `Reset-JIMServiceSetting` now accepts Service Settings from the pipeline, as its documentation described.

### Performance

- ⚡ Full Imports at large scale are dramatically faster, and confirming a very large group no longer gets disproportionately slower as its membership grows. A Full Import of 210,000 objects that took over 40 minutes now completes in around 8.
- ⚡ Full Import now skips loading and comparing objects whose content has not changed since the previous import, making its cost proportional to the number of changed objects rather than the size of the whole connector space. Any doubt falls back to the full comparison. (#1082)
- ⚡ Full Imports over existing objects are faster again: the per-object database work that dominated them at scale (over half a million separate lookups at 500,000 users) is now done in bulk.
- ⚡ Full Synchronisation at large scale no longer spends most of its time re-verifying large groups for drift; this accounted for 35 minutes of a 52-minute confirming synchronisation at 500,000 users, and is now effectively instant regardless of group size.
- ⚡ Synchronisation runs no longer slow down page by page as they work through a large Connected System. Each page used to take longer than the last (around 200ms early, degrading to 1.5s late; 16 minutes of waiting across a 525,000-object run); every page now costs the same.
- ⚡ Deleting Metaverse Objects that groups reference is now dramatically faster: a 2,000-user leaver cohort at 200,000 objects with 10,000 groups that took over 9 hours to synchronise is projected to finish in well under one.
- ⚡ Deleting Metaverse Objects during synchronisation is dramatically faster: a page of deletions that took around 50 seconds now completes in a fraction of that, and no longer gets slower as the number of objects grows.
- ⚡ Deprovisioning users who are members of large groups no longer slows synchronisation to a crawl, however large those groups are.
- ⚡ Exports no longer stall between batches at large scale. At 200,000 objects with 10,000 reference-bearing groups, an export previously spent hours getting organised before the first group reached the target system.
- ⚡ The tail of a large, reference-heavy export no longer crawls through work it has already identified, so an export that is mostly group memberships finishes promptly instead of trailing off.
- ⚡ Export runs no longer spend around 11 minutes preparing to retry previously deferred references at 525,000 Pending Exports, even when there is nothing left to resolve. (#1102)
- ⚡ Exports now update JIM's own record of an object the moment the export succeeds, rather than waiting for the next confirming import to read the values back, so that import has far less to do. Applies to LDAP and similar connectors; file-based exports are unchanged. (#1079)
- ⚡ Watching a Run Profile execute no longer competes with the run itself: refreshing its statistics cost around 85 minutes of cumulative database time over one 500,000-user run, and is now instant. (#1078)
- ⚡ The worker service no longer places constant background load on the database for the entire duration of any running task, competing with the very run it is monitoring.
- ⚡ Bookkeeping after an export no longer gets disproportionately slower as a batch grows; a batch containing a 100,000-member group spent over ten minutes in it. This also fixes a batch failure that could abort after the target system write had succeeded.

## [0.13.0] - 2026-07-10

### Added

- ✨ Synchronisation Rules can now carry an optional description recording what the rule is for. Set it in the admin portal, with `New-JIMSyncRule`/`Set-JIMSyncRule`, or the REST API; changes appear in the change history.
- ✨ Date/time scope filters and object searches can now be relative to "now" (a count, a unit from Hours to Years, and a direction, for example "30 to 364 days ago") rather than a fixed date, re-evaluating every run so the scope keeps moving with time.
- ✨ Relative-date scopes keep working when source data isn't changing: a new built-in hourly Temporal Scope Reconciliation schedule re-evaluates time-driven transitions, so leavers deprovision and joiners provision as their dates pass. It can be re-timed or disabled, not deleted.
- ✨ Predefined Searches can now filter on any attribute type (Number, Long Number, Date/Time, Boolean and GUID) with type-appropriate operators and case-sensitive or -insensitive text matching. Manage criteria from a new editor, the PowerShell module, or the REST API.
- ✨ Predefined Search criteria can now be combined with AND/OR logic and nested groups, for example "(Department is Finance or Sales) and active", rather than a flat list.
- ✨ Example data templates can now build a text attribute from an expression, using the same `mv["Attribute Name"]` syntax and functions as Attribute Flows, so a generated value can derive from other attributes on the same object. Circular references are detected up front.
- ✨ The Activity list is easier to audit: category (Configuration, Identity, Synchronisation, System), initiator (user, API key, system) and created-date filters narrow the view, and the filter state is reflected in the URL so a view can be bookmarked or shared.
- ✨ An API Key's Name and Description can now be edited directly from its Details tab in the admin portal, without PowerShell or the REST API.

#### Attribute Priority (#91)

- ✨ When more than one Connected System contributes a Metaverse attribute, a configurable per-attribute priority order now picks the winner, so a higher-priority source is never overwritten by a lower one; a "Null is a value" option lets an authoritative source assert "no value".
- ✨ Attribute Priority is manageable in the admin portal: a Metaverse Object Type's Attributes tab shows each attribute's contributor count, and expanding a multi-contributor one lets you drag its Synchronisation Rules into priority order and toggle "Null is a value".
- ✨ The REST API and `Get-JIMMetaverseObject` now show each attribute value's provenance: the Connected System and Synchronisation Rule that won priority resolution. Asserted nulls appear as flagged, value-less rows, distinguishing a deliberate blank from one with no contributor.
- ✨ Synchronisation Activities now report when an attribute became blank with nothing to replace it, as a distinct "MVO No Contributor" outcome alongside "MVO Null Asserted", so you can tell a deliberate clear from every source falling away.

#### Configuration Change History (#14)

- ✨ JIM now tracks a versioned history of who changed what and when across its configuration: Synchronisation Rules, Connected Systems, Schedules, Service Settings, Metaverse schema, and more. Retrieve it in the portal, via `Get-JIMConfigurationChangeHistory`, or the REST API.
- ✨ Secrets are never captured in the change history: encrypted setting values, a Schedule step's SQL connection string, certificate material, and API key secrets are all flagged as changed but never stored, not even as a hash.
- ✨ You can record a reason for any configuration change: `-ChangeReason` on the write cmdlets or an optional REST field, plus a "Reason for change" prompt when saving in the admin portal. The reason shows with the change and on its Activity.
- ✨ Deleting a Connected System records a final snapshot of its configuration, so a decommissioned system's last-known state and who removed it stay auditable; the captured state is shown on the delete Activity as a clearly-marked removal.
- ✨ Configuration change history is retained on its own schedule: a new Configuration change retention period Service Setting (default ~10 years) governs it, separate from general history retention.
- ✨ First-time seeding of built-in configuration now appears as a single System Initialisation Activity with the seeded objects as children, so a new deployment starts with one clear entry instead of a page of system rows.
- 🔄 A factory reset now preserves the change-history provenance of the built-in objects it keeps, re-recording their version-1 baselines under a fresh System Initialisation Activity instead of stripping their factory origin from the audit trail.
- 🔄 Data-generation runs are now a distinct "Data Generation" activity type, separated from Example Data Template configuration changes, so the Activities Configuration filter isn't cluttered by generation runs. Existing runs are reclassified on upgrade.

#### API & PowerShell Coverage (#154)

- ✨ Connected System Objects can now be listed and filtered via a paginated REST endpoint and the extended `Get-JIMConnectedSystemObject` cmdlet, rather than looked up one at a time.
- ✨ Example Data Sets now support full create, update, and delete via the REST API and the new `New-`, `Set-`, and `Remove-JIMExampleDataSet` cmdlets, alongside the existing read access.
- ✨ Queued and in-progress background operations can now be listed, inspected, and cancelled remotely via a new Worker Tasks REST endpoint and the `Get-JIMWorkerTask` / `Stop-JIMWorkerTask` cmdlets.
- ✨ File system browsing, log viewing, and Metaverse Attribute priority management (previously UI-only) are now available as PowerShell cmdlets, giving the module full parity with the REST API.
- ✨ A single Connected System Object Type can now be retrieved by id from the REST API, returning the object type with its attributes, to match the existing update endpoint.

#### PowerShell Log Streaming (#466)

- ✨ Service logs can now be streamed live from PowerShell with the new `Watch-JIMLog` cmdlet: it polls the Logs API, shows only new entries, supports the same filters as `Get-JIMLogEntry`, and keeps polling through transient failures until you stop it with Ctrl+C.

### Changed

- 🔄 Multi-source Metaverse attributes now resolve by attribute priority instead of synchronisation timing (last-writer-wins). Single-source attributes are unaffected; existing multi-source ones resolve deterministically until you set an explicit priority order.
- 🔄 When a source supplying a multi-source attribute disconnects, leaves scope, or stops providing the value, JIM now hands it to the next-priority contributor still supplying it (reference attributes included), clearing it only when none survives.
- 🔄 A deletion grace period no longer freezes attribute hand-over at scope exit: a re-elected attribute is still handed over, and only a single-source value with no surviving contributor is held for the grace window.
- 🔄 Activity displays no longer abbreviate "Synchronisation Rule" to "Sync Rule". The underlying `ActivityTargetType.SyncRule` enum value is renamed to `SynchronisationRule`, a breaking REST/OpenAPI change acceptable pre-v1.0.
- 🔄 The Activity children REST endpoint and `Get-JIMActivityChildren` are now paged, returning a paged envelope rather than every child at once; the cmdlet gains `-Page`, `-PageSize`, and `-All`, and is now exported from the module (previously unreachable).
- 🔄 A Connected System's Settings tab now groups its top-level setting categories into a collapsible accordion and separates second-level headings with a divider, making dense connector settings easier to scan.

### Performance

- ⚡ Synchronisation imports use far less memory: comparison no longer keeps every loaded object (plus a change-tracking snapshot) for the whole run, nor loads referenced objects in full just to compare group memberships; at 100,000 users with ~5,000 groups this had cost gigabytes.
- ⚡ The worker now returns memory to the operating system after each heavy operation completes, instead of holding its peak allocation while idle, and logs its garbage-collection configuration at startup.
- ⚡ Generating example data is dramatically faster: the built-in "Users & Groups" template (10,000 users) now completes in seconds rather than minutes, after moving blocking progress writes out of the parallel generation loop.
- ⚡ Example data value uniqueness is now tracked with constant-time lookups instead of rescanning an ever-growing list under a global lock, removing a cost that grew with the square of the object count at larger template sizes.

### Fixed

- 🐛 Adding a Trusted Certificate via the REST API or `Add-JIMCertificate` no longer returns a "No route matches" error on success (the certificate was stored regardless); `Get-JIMCertificate` on an empty store no longer emits the pagination envelope as a certificate.
- 🐛 Re-keying an identity in a source (so a new record re-matches an identity while the old one is removed) no longer fails a Full Synchronisation with a database constraint violation; two new records matching one identity fail cleanly on the second, not aborting the run.
- 🐛 A Full Synchronisation after a configuration change (attribute priority, enabling/disabling a rule, scoping) now applies it to every object; previously objects whose source data hadn't changed were skipped, so a pure configuration change never took effect for them.
- 🐛 A synchronisation run that both created a Metaverse Object and detected drift on it no longer fails with a database foreign-key violation; drift is now evaluated after new objects are saved, so the corrective export always references a real object.
- 🐛 A Full or Delta Synchronisation no longer aborts with a database concurrency error when updating a Metaverse Object created earlier in the same run, a race seen at scale; a page that fails to persist now reports which objects were affected instead of a generic error.
- 🐛 Deleting a Metaverse Object (for example a deprovisioned leaver) now stages membership-removal exports for every object that referenced it, so groups in target systems without referential integrity no longer keep the deleted user as a member forever.
- 🐛 Deleting a Connected System Object that other objects still reference no longer fails the whole run with a database foreign-key violation; the stale references are cleared as part of the deletion, with the raw strings preserved so the next confirming import reconciles.
- 🐛 A synchronisation run that fails while saving to the database no longer leaves its Activity stuck in progress; the failure is recorded via a fresh database session, since the failing one cannot save anything further.
- 🐛 A Connected System hierarchy refresh that returns no partitions no longer wipes the configured hierarchy: a transient connection or scope problem previously deleted every partition and container, including selected ones. JIM now leaves it untouched and records a warning.
- 🐛 A factory reset no longer strips the built-in "Users & Groups" example data template of its attributes (a side effect of the bulk wipe that left generated objects value-less); the template is now restored as part of the reset.
- 🐛 Editing an API Key or Trusted Certificate now records who made the change and when; previously the "last updated" attribution was silently lost on save.
- 🐛 Activity targets now deep-link to where their subject is managed: an Attribute Flow change to the rule's Attribute Flow tab, imports to the Connected System's Schema and Partitions tabs, and Schedule, Service Setting, and Metaverse activities to their pages.
- 🐛 The Schedules links on the home page now open the Schedules tab on the Operations page directly, instead of landing on the default Queue tab.
- 🐛 Save and create buttons across the admin portal now react as you type instead of waiting for the field to lose focus, and no longer start disabled when editing an existing item whose required fields are already filled in.
- 🐛 The Service Setting edit dialog no longer allows saving an unparseable duration into a time-period setting; the value is validated as you type and Save stays disabled until it is valid.
- 🐛 Updated the bundled Microsoft.OpenApi library to a patched release (2.7.5), clearing a high-severity advisory (GHSA-v5pm-xwqc-g5wc) in JIM's API documentation generation.
- 🐛 The `-ConnectedSystemAttributeName` parameter on `New-`/`Set-JIMScopingCriterion` now resolves the attribute correctly; it previously queried a non-existent endpoint, so scoping criteria specified by attribute name failed (the id-based parameter was unaffected).

## [0.12.0] - 2026-06-23

### Added

- ✨ Inbound attribute mappings can now clean and normalise imported text per mapping: treat whitespace-only and empty values as no value (on by default, so a stray space no longer masquerades as a real value), trim and collapse whitespace, and normalise case (Upper, Lower or Title), configurable in the mapping editor, REST API, and PowerShell module. Switch it off per mapping where whitespace is meaningful, and the portal then flags such values with a "(whitespace)" indicator instead of rendering them blank.
- ✨ Inbound text attribute mappings can now clean and normalise imported values per mapping: treat whitespace-only/empty as no value (default on), trim, collapse internal whitespace, and normalise case. Configurable in the mapping editor, REST API, and PowerShell module.
- ✨ The PowerShell module now persists your interactive SSO sign-in across terminal sessions: after `Connect-JIM`, new terminals reconnect silently, storing only the refresh token in the OS credential store. Use `-NoPersist`, `-Force`, and `Disconnect-JIM` to control it.
- ✨ Factory reset is now available in the portal: a new Administration danger area (`/admin/factory-reset`) with a backup warning, type-to-confirm, and an optional "delete administrators" path.
- ✨ The initial administrator can now be bootstrapped via the PowerShell module or REST API, not just the portal. Their first authenticated call just-in-time creates the identity and grants the Administrator role, so an air-gapped instance is fully CLI-administrable.

### Changed

- 🖥️ The Synchronisation Rule editor is now organised into deep-linkable tabs (Details, Matching, Scope, Attribute Flow, Danger Zone) instead of one long page, with a single save bar beneath every tab so the whole rule still saves in one action.
- 🖥️ The Connected System Schema tab is now split into sub-tabs: a searchable, filterable "Object Types" grid for choosing which types JIM manages, plus a tab per selected type for its attributes. This stays usable when a system exposes hundreds of object types.
- 🖥️ Connected System settings that only apply in certain configurations are now hidden until relevant and required once shown (for example, LDAP Certificate Validation appears only with LDAPS enabled), enforced in the form and for API callers.
- 🔄 The REST API now rejects an invalid Connected System settings update with HTTP 400 and a per-setting list of what failed and why, instead of silently saving it. `Set-JIMConnectedSystem` surfaces these field-level messages.
- 🔄 JIM now requests the `offline_access` scope at interactive sign-in so the identity provider issues a refresh token; this enables in-session token renewal and PowerShell token persistence. Existing SSO deployments must permit `offline_access` on the interactive client.
- 🔄 Factory reset now preserves administrator users by default (so you are not locked out) and records a Reset activity. Removing administrators too is opt-in via `-IncludeAdministrators` on `Reset-JIMSystem` (and `includeAdministrators` on the reset API).
- 🔄 The reconnection overlay now shows live attempt progress (for example, "Attempt 2 of 5...") while JIM re-establishes a dropped connection.
- 🔄 Running a PowerShell cmdlet before connecting now shows a clear one-line prompt to run `Connect-JIM -Url <your JIM URL>` instead of a raw internal error; it is non-terminating by default and can be made fatal with `-ErrorAction Stop`.
- 🔄 The "not authorised" message shown when an authenticated user has no JIM identity now explains that identities arrive via synchronisation or administrator provisioning, rather than directing them to sign in to the portal first.

### Fixed

- 🐛 Editing an existing Synchronisation Rule in the portal now saves. Changes such as disabling a rule appeared to succeed but were silently discarded; the editor now keeps a single database session and fails loudly rather than dropping the change.
- 🐛 Creating a Synchronisation Rule from scratch in the portal no longer fails (previously it raised a database foreign-key violation, so a new rule could not be saved at all), and the page now switches into edit mode once the rule is created.
- 🐛 The Synchronisation Rule expression tester now resolves attribute names case-insensitively, exactly as live synchronisation does, so an expression that works during a sync run no longer reports "no result" in the tester purely because an attribute name's casing differs.
- 🐛 A failed synchronisation expression is no longer silently swallowed, leaving stale metaverse data. The affected object is errored with a distinct "expression evaluation error" and its target left untouched, while the run continues (inbound and export mappings).
- 🐛 The File Connector now enforces "exactly one of Object Type Column or Object Type" at save time, with live form feedback and server-side validation, instead of failing later or silently ignoring a value. Connectors can declare such either/or setting groups generically.
- 🐛 Deleting a Connected System (including a synchronised one) no longer fails with a database error and is now atomic. Dependent objects are removed in the correct order, and metaverse values it contributed are kept with their contributor link cleared.

### Security

- 🔒 A factory reset now invalidates every existing portal sign-in session, so no stale access or privileges survive the wipe; users must re-authenticate. API key access is unaffected.
- 🔒 The REST API now rejects request bodies containing duplicate JSON property names, removing an ambiguous-parsing and request-smuggling vector.

## [0.11.0] - 2026-06-06

### Added

- ✨ Create custom Metaverse Object Types via the API and the new `New-JIMMetaverseObjectType` cmdlet, to model identity types beyond Users and Groups.
- ✨ Scoping criteria now support long-integer and case-sensitive comparisons via the API and `New-JIMScopingCriterion`.
- ✨ Synchronisation Rules can now set their out-of-scope and deprovisioning actions and drift detection via the API and `Set-JIMSyncRule`.
- ✨ New factory reset (`Reset-JIMSystem` / `POST /api/v1/system/reset`) wipes all customer data and configuration in one transaction while preserving the schema, built-ins, and infrastructure access.

### Fixed

- 🐛 Refreshing a Connected System's schema now persists the discovered object types and attributes, so the selection interface appears immediately instead of reading back empty.
- 🐛 Outbound deprovisioning no longer fails with a duplicate-key error when the target object still has a Pending Export from a prior run.
- 🐛 Adding scoping criteria to an existing Synchronisation Rule via the API no longer fails to save.

### Changed

- 🔄 JIM is now distributed under the Tetron Software License Agreement v2.0.

## [0.10.3] - 2026-05-10

### Added

- ✨ Metaverse Object change history is now available via the API and PowerShell module: new `GET /api/v1/metaverse/objects/{id}/change-history` endpoint returns paginated change records, and the new `Get-JIMMetaverseObjectChangeHistory` cmdlet wraps it for automation and compliance scenarios.
- ✨ Connected System Object change history is now available via the API and PowerShell module: new `GET /api/v1/synchronisation/connected-systems/{id}/connector-space/{csoId}/change-history` endpoint returns paginated change records, and the new `Get-JIMConnectedSystemObjectChangeHistory` cmdlet wraps it for automation and compliance scenarios.

### Performance

- ⚡ Metaverse Object detail pages load substantially faster on objects with long change histories: the page no longer materialises the entire change graph upfront, fetching only a count alongside the object and loading change rows on demand when the Changes tab is opened.
- ⚡ Connected System Object detail pages load substantially faster on objects with long import histories: the page no longer materialises the entire change graph upfront, fetching only a count alongside the object and loading change rows on demand when the Change History tab is opened.
- ⚡ Connector Space list pages load substantially faster: the per-page projection no longer materialises full pending-export graphs or attribute-value entities, returning only the scalar columns the table actually renders.

### Fixed

- 🐛 Export Run Profile Execution Items and their linked Connected System Object Change rows now persist with the correct `ConnectedSystemObjectId` foreign key, restoring causality navigation from Operations into the CSO detail page and preventing exported objects from being mis-labelled as "Deleted" on the activity item detail page (#683).
- 🐛 Pending-export reference values in the Causality Tree attribute change table now render the resolved identifier (e.g. group member DN) alongside a clickable link to the stub Connected System Object, instead of showing only a clock icon with no value.

### Changed

- 💄 The Activity Run Profile Execution Item detail page no longer duplicates the Connected System Object's external ID in the Execution Summary prose; the identifier is already shown as a chip directly below.

## [0.10.2] - 2026-04-29

### Added

- ✨ Predefined Searches can now be retrieved individually via the API and PowerShell module: new `GET /api/v1/predefined-searches/{id}` and `GET /api/v1/predefined-searches/by-uri/{uri}` endpoints return the full search graph, and `Get-JIMPredefinedSearch -Id` / `-Uri` now resolve directly against the server instead of filtering the list client-side (#154)

### Fixed

- 🐛 The "Initiated By" link on Activity and Activity Run Profile Execution Item detail pages now points to the correct Metaverse Object URL, derived dynamically from the initiator's Metaverse Object Type plural name (`/t/{typePluralName}/v/{id}`) instead of a broken hardcoded `/identity/person/{id}` path.
- 🐛 Safari sign-in against the development stack at `http://localhost:5200` no longer fails with `Correlation failed`; OIDC correlation cookies are now configured appropriately for plain-HTTP localhost in Development while production HTTPS defaults remain untouched.
- 🐛 The bundled "Users & Groups" example data template now persists at production speed without stalling the worker or pressuring memory; generation has been rewritten to use PostgreSQL `COPY` binary import in bounded batches, mirroring the proven pattern used on the synchronisation hot path.
- 🐛 Filled alerts in the `navy-o6` themes now meet WCAG AA contrast: light-theme info/success/warning/error variants and dark-theme filled info no longer place dark text on saturated backgrounds, and links inside filled alerts pick up the on-colour text colour rather than clashing with the semantic background.

### Changed

- 💄 Example data generation now reports live, batch-level persistence progress with a rolling ETA on the Activity record and progress bar, so administrators can see exactly where a large generation run is up to.
- 💄 Compact row spacing on the Metaverse Object detail Table view now extends to multi-valued reference rows (e.g. group Owners, Static Members), keeping large memberships readable at a glance.
- 🖥️ Refreshed the JIM portal and documentation typography to IBM Plex Sans and IBM Plex Mono, with a Space Grotesk accent on docs hero surfaces and the portal sidebar wordmark, for sharper identifier disambiguation and a more polished, designed feel across the product.
- 🖥️ The production error page now renders in the JIM brand (broken-cog illustration, Plex / Space Grotesk fonts, navy-o6 palette), honours the user's saved dark-mode preference and `prefers-reduced-motion`, and runs without a Blazor circuit so it remains reachable when middleware throws.
- 🛠️ `jim-reset` now stops any natively-run JIM.Web/Worker/Scheduler processes before tearing down the Docker stack, preventing port collisions (e.g. host port 5200) when the Docker stack is restarted after a `jim-build-light` debug session.

## [0.10.1] - 2026-04-27

### Added

- ✨ Interactive browser-based SSO for the JIM PowerShell module now works against identity providers that require a separate public client registration for desktop/CLI tools, including Keycloak. Two new optional environment variables let administrators advertise client-facing SSO configuration to interactive clients without affecting backend token validation: `JIM_SSO_PUBLIC_AUTHORITY` for deployments where the backend and clients reach the identity provider on different URLs (split-horizon reverse proxies, development containers), and `JIM_SSO_PUBLIC_CLIENT_ID` for deployments where the PowerShell module's public OAuth client is a distinct registration from the web application's confidential client. Both variables are optional and fall back to `JIM_SSO_AUTHORITY` / `JIM_SSO_CLIENT_ID` respectively, so single-URL single-client production deployments are unaffected.

### Changed

- 💄 Refined sidebar navigation styling: selected and hover items now show a contrasting rounded "pill" background that is inset from the drawer edges, with the hover background a stronger shade than the selected background so it remains visible when hovering an already-selected item. Active and hover backgrounds are theme-driven (`--jim-nav-active-bg` / `--jim-nav-hover-bg`) and tuned per theme, with sensible derived fallbacks for any future theme that does not set them.
- 🖥️ A more polished sidebar experience: the signed-in user menu is now anchored to the bottom of the drawer for quick access regardless of how many sections are above it, and pinning or collapsing the drawer is now a single click on a dedicated chevron in the drawer header.

### Fixed

- 🐛 Interactive `Connect-JIM` against Keycloak deployments previously failed with `Invalid parameter: redirect_uri` because JIM advertised the confidential web client ID to the PowerShell module. Administrators can now register a separate public client (as the [SSO Setup Guide](https://docs.junctional.io/administration/sso-setup/) has always instructed) and advertise it to interactive clients via the new `JIM_SSO_PUBLIC_CLIENT_ID` environment variable.
- 🐛 `Get-JIMRole` and the `GET /api/v1/security/roles` endpoint now report the correct static member count for each role; previously the count was always zero because the underlying query did not load role memberships. The count is now aggregated directly in SQL, so even roles with very large memberships are returned cheaply.
- 🐛 `Get-JIMRole -Id` and `GET /api/v1/security/roles/{id}` now report the correct static member count when retrieving a single role.
- 🐛 `Get-JIMMetaverseObjectRole` and `GET /api/v1/security/metaverse-objects/{id}/roles` now report the correct static member count for each role a Metaverse Object belongs to.
- 🐛 `GET /api/v1/synchronisation/connected-systems/{id}` now reports the correct Connected System Object count; previously it always returned zero because the navigation property was not loaded. The count is now sourced from a dedicated count query, mirroring how `pendingExportCount` is already computed.

### Security

- 🔒 Patched `Microsoft.AspNetCore.DataProtection` to 10.0.7 to address CVE-2026-40372 (GHSA-9mv3-2cwr-p262, high-severity elevation of privilege / authentication cookie forgery in ASP.NET Core Data Protection). Also drops the now-redundant transitive override of `System.Security.Cryptography.Xml`, which Data Protection 10.0.7 brings in at a patched version directly.

## [0.10.0] - 2026-04-22

### Added

- ✨ Added a Service Name and Service ID so you can tell JIM instances apart at a glance. Set a friendly name per instance on the Service Settings page and see it under "JIM" in the sidebar, in the browser tab title, and in the footer. The Service ID is generated once per instance and never changes, useful for tooling, logs, and telemetry (#583)
- ✨ Predefined Searches can now be disabled and re-enabled without deleting them; disabled searches are hidden from the portal, the search API, and the sidebar navigation, while administrators can still manage them via the admin UI, the new `/api/v1/predefined-searches` endpoints, and the new `Get-JIMPredefinedSearch` / `Set-JIMPredefinedSearch` PowerShell cmdlets (#555)
- ✨ PowerShell cmdlets for System endpoints: `Get-JIMHealth` (with `-Ready` and `-Live` probes), `Get-JIMVersion`, `Get-JIMAuthConfig`, and `Get-JIMUserInfo`; health, version, and auth config cmdlets work without `Connect-JIM` via a `-Url` parameter (#468)
- ✨ Interactive API reference powered by Scalar, available at `/api/reference` in all environments including air-gapped deployments; OpenAPI document is pre-generated at build time for instant loading with zero runtime overhead
- ✨ Public API reference published to the JIM documentation site at [docs.junctional.io/api/reference/](https://docs.junctional.io/api/reference/); automatically updated on every release to match the published JIM version
- ✨ Clear Connected System activity now tracks and displays removal statistics, showing how many Pending Exports and Connected System Objects were removed (#74)
- ✨ New count endpoints for Metaverse Objects, connector space, and Pending Exports, with filtering by object type, partition, change type, and status; suitable for dashboards, SIEM integration, and capacity monitoring (#154)
- ✨ New user menu in the navigation drawer showing the signed-in user's avatar (with initials), display name and username, with pinning, dark mode and sign-out controls in a single polished popover (#49)
- ✨ Automated integration test metrics streaming to central tracking system with Grafana dashboards (#476)
- 🔒 API and PowerShell support for managing Role membership on Metaverse Objects, enabling administrators to appoint or remove additional admins without restarting the service (#467)
- ✨ New API endpoints for Role member management: list members, add member, remove member, get Role by ID, and list the Roles a Metaverse Object is a member of
- ✨ New PowerShell cmdlets `Get-JIMRoleMember`, `Add-JIMRoleMember`, `Remove-JIMRoleMember`, and `Get-JIMMetaverseObjectRole` with full pipeline support
- ✨ `Get-JIMRole` cmdlet now supports `-Id` parameter for direct Role lookup by identifier
- 🔒 Safety checks prevent administrator lockout: self-removal from the Administrator role and removing the last Administrator are both blocked with clear error messages
- 🔒 Sign-out with identity provider, gated by the `SSOEnableLogOut` service setting, with a confirmation dialog to prevent accidental clicks (#49)

### Performance

- ⚡ Connected System detail lookups are much cheaper on write-path and validation API calls: introduced a lightweight `GetConnectedSystemCoreAsync` retrieval variant that loads only essential properties, and migrated the API controllers that previously paid for the full schema, partition and container graph just to verify the system exists (#494)
- ⚡ Connected System container hierarchy loading now handles arbitrary depth and avoids the cartesian-explosion risk of the previous 11-level hard-coded Include chain; containers are loaded flat and rebuilt into a tree in memory (#494)
- ⚡ Full Connected System loads now issue one database query for Object Matching Rules instead of four, eliminating the fan-out that split-query mode introduced when walking `Sources.ConnectedSystemAttribute`, `Sources.MetaverseAttribute`, `TargetMetaverseAttribute` and `MetaverseObjectType` as separate Include branches (#494)
- ⚡ Default all EF Core queries to `AsNoTracking`, reducing memory and CPU overhead for read-heavy operations; write paths explicitly opt in to change tracking (#484)
- ⚡ Enriched diagnostic spans with cumulative object count and wall-clock offset tags for throughput profiling (#476)
- ⚡ Added MetricsCheckpoint log lines for guaranteed throughput tracking at any log level (#476)

### Changed

- 🖥️ Partition-configuration validation errors now pinpoint the exact gap (hierarchy not imported, no partitions selected, or selected partitions have no container selected) and name the partition involved, replacing the previous generic "no partitions or containers have been selected" message and making misconfigurations far faster to diagnose (#564)
- 🖥️ Page footer now links the Tetron name to tetron.io and includes a GitHub link next to the version number (#49)
- 📦 File Connector storage uses the formal Docker named volume `jim-connector-files-volume`, mounted at `/connector-files` inside JIM Web and JIM Worker. Default deployments get working File Connector exports out of the box without any host-side permission setup. Customers integrating with external file shares bind-mount over a subdirectory of `/connector-files`. See the JIM File Connector documentation for both patterns.

### Fixed

- 🐛 Group and other multi-valued-reference sync activities no longer produce duplicate execution items; cross-page reference resolution now merges reference Attribute Flow into the original Projected/Joined record instead of creating a second standalone "Attribute Flow" record for the same object. Fixes inflated activity counts and removes the confusing split-outcome rows that appeared in activity detail
- 🐛 Static member values and other multi-valued references on group activity detail pages now render as clickable user chips with display names instead of raw GUIDs; reference change records now carry their target as a proper foreign key so the link can be materialised on display
- 🐛 Export failures caught by exception handlers now produce Run Profile Execution Items reliably; previously a thrown connector exception could mark a batch failed without producing any RPEI, so the activity appeared to complete successfully despite silent export failures
- 🐛 Metaverse Object and Connected System Object change history is now persisted during sync RPEI flush and on single-object create, ensuring the audit timeline reflects every sync run
- 🐛 Sign-out with the bundled Keycloak no longer fails with "Missing parameters: id_token_hint"; JIM now persists the ID token during sign-in so the OIDC middleware can include it on the end-session request per the OIDC spec (#49)
- 🐛 Keycloak hostname configuration corrected so that browsers and Docker back-channel clients each get the right endpoint URLs, fixing sign-in and sign-out for all four deployment scenarios (Codespaces, devcontainer native, devcontainer Docker, production) (#49)
- 🐛 Connected System partition trees now include nested containers below the top level. Directories with nested organisational units (e.g. `OU=Users,OU=Corp`) are loaded and returned through the API in full, so administrators can select nested containers for import and automation can address them via PowerShell (#586)

### Security

- 🔒 Supply chain hardening: all Docker base images are digest-pinned, all GitHub Actions are pinned by commit SHA, and the main branch is protected with required status checks including automated code review, CodeQL, container scan, and dependency scan (#520, #517, #521)
- 🔒 Patched transitive `System.Security.Cryptography.Xml` to 10.0.6 to address CVE-2026-33116 (low-severity DoS in `EncryptedXml`); the package is pulled in via ASP.NET Core Data Protection but not used by JIM at runtime
- 🔒 Patched `basic-ftp` CRLF injection vulnerabilities (GHSA-chqc-8p9q-pq6q and GHSA-rp42-5vxx-qpwr) and picked up Ubuntu Noble security updates for libldap and cifs-utils in all production container images

## [0.9.1] - 2026-04-08

### Added

#### Search Objects API (#482, #488)

- ✨ New `GET /api/v1/metaverse/objects/search/{predefinedSearchUri}` endpoint for fast, lightweight object searches optimised for 100K+ object deployments
- ✨ New `Search-JIMMetaverseObject` PowerShell cmdlet with predefined search support, sorting, filtering, and auto-pagination

### Performance

#### Paginated List Optimisation (#482, #485)

- ⚡ Metaverse Object list sorting now uses a pre-computed cached display name column, eliminating expensive per-query subqueries for display name resolution
- ⚡ New composite index on metaverse attribute values for faster attribute-based sorting and filtering
- ⚡ Paginated list queries for Metaverse Objects and Connected System Objects rewritten to use keyset pagination with optimised sort subqueries

### Fixed

- 🖥️ Fixed oversized text on avatar chips in Synchronisation Rule list and detail pages
- 🖥️ Multi-valued attribute value counts on Metaverse Object detail pages now display with thousand separators for readability

## [0.9.0] - 2026-04-07

### Added

#### 100K Object Scale (#451, #437, #438)

JIM now supports deployments of 100,000+ objects, validated by Scale100K integration tests across the full import, sync, and export pipeline. A bounded memory architecture ensures stable, predictable resource usage regardless of dataset size.

- ✨ Bounded memory sync and export pipelines: change tracker cleared at every page boundary and caches loaded per-page instead of upfront, enabling 100K+ object operations without out-of-memory crashes
- ✨ Partition-scoped deletion detection for full imports: deletion detection is now scoped to the imported partition, preventing CSOs from other partitions being incorrectly marked as obsolete during large-scale imports
- 🖥️ Import processing now displays throughput (objects/sec) and ETA in progress messages, completing progress tracking coverage across all long-running phases

#### .NET 10 Migration (#174)

- ✨ Migrated from .NET 9.0 (STS) to .NET 10.0 (LTS), extending support from November 2026 to November 2028
- ✨ Upgraded all NuGet packages to .NET 10-compatible versions, including EF Core 10, MudBlazor 9, and Humanizer 3
- ✨ Replaced Swashbuckle with built-in `Microsoft.AspNetCore.OpenApi` + Scalar for modern API documentation UI
- 🔒 All Docker containers now run as non-root (`USER app`, UID 1654), improving security posture for enterprise deployments
- 🔒 Docker container hardening (#333): read-only root filesystem, dropped all Linux capabilities with selective re-add, and `no-new-privileges` flag on all application containers
- 🔒 Moved CIFS/SMB utilities and capabilities from Web to Worker container, applying least-privilege principle (only the Worker executes file connector operations)
- 📦 Docker images migrated from Debian Bookworm to Ubuntu 24.04 Noble base with pinned SHA256 digests
- 📦 Added `global.json` to pin .NET 10 SDK version across all environments

#### Service Settings REST API & PowerShell Cmdlets

- ✨ New REST API for managing service settings (`GET/PUT/DELETE /api/v1/service-settings`), enabling automation of change tracking, sync page size, history retention, and other operational settings
- ✨ New PowerShell cmdlets: `Get-JIMServiceSetting`, `Set-JIMServiceSetting`, `Reset-JIMServiceSetting` for managing service settings from the command line or automation scripts

#### Data Integrity Validation (#465)

- 🔒 Metaverse attribute operations now validate data integrity before executing: deleting attributes with stored values, deleting attributes referenced by Synchronisation Rules, and removing object type mappings with existing data all return structured validation errors instead of silently corrupting state

#### PowerShell Module Enhancements

- ✨ `-Name` parameter added to six `Get-JIM*` cmdlets (`Get-JIMRunProfile`, `Get-JIMSyncRule`, `Get-JIMApiKey`, `Get-JIMCertificate`, `Get-JIMRole`, `Get-JIMConnectorDefinition`), enabling direct filtering without `Where-Object`
- ✨ New `Get-JIMPendingDeletion` cmdlet with List, Count, and Summary parameter sets for monitoring objects awaiting deletion
- ✨ New `Get-JIMActivityChildren` cmdlet for retrieving child activities of a parent activity

#### Integration Test Runner Enhancements

- ✨ `-LogLevel` parameter for integration test runner: override log verbosity (Verbose/Debug/Information/Warning/Error/Fatal) for the test run without permanently modifying `.env`
- ✨ `-DisableChangeTracking` switch for integration test runner: disable CSO and MVO change tracking during large-scale tests to reduce database writes and improve throughput
- 🖥️ Interactive menus for log level and change tracking selection when running tests without explicit parameters

### Fixed

- 🔒 Safe cancellation for sync operations (#339): when an admin cancels a running Full Sync or Delta Sync, the current page's flush pipeline now completes before exiting. Previously, cancellation could leave orphaned Metaverse Objects without corresponding Pending Exports, causing target systems to silently miss updates.
- 🐛 Fixed import tasks continuing to process after cancellation (#339); cancelling a Full Import or Delta Import from the Operations Queue now stops the import between pages and skips persistence. Previously, the import processor ignored the cancellation signal and ran to completion.
- 🐛 Fixed cancelled tasks having their status overwritten to Completed or Failed; the Worker now correctly preserves the Cancelled activity status instead of overwriting it when the processor finishes.
- 🐛 Fixed sync progress bar showing inflated object counts (CSOs + Pending Exports) instead of just CSOs; progress percentage and ETA are now accurate for Full Sync and Delta Sync

### Changed

- ⚡ LDAP export concurrency is now auto-tuned based on the detected directory server type; AD DS and OpenLDAP default to 16 concurrent operations (up from 4), while Samba AD and unknown directories remain at 4 for compatibility. Administrators who have manually configured the value will not be affected.

### Performance

- ⚡ Selective attribute loading for full sync: unchanged CSOs (based on watermark comparison) skip attribute value loading and Attribute Flow entirely, dramatically reducing I/O for large-scale repeat syncs
- ⚡ Eliminated redundant per-page COUNT queries during sync; total count is now passed from sync start, removing 200+ unnecessary full-table scans at 100K objects
- ⚡ Default sync page size increased from 500 to 1,000, halving the number of database round-trips per sync run
- ⚡ Sync progress updates now use direct SQL instead of EF Core change tracker, reducing per-page overhead
- ⚡ Removed explicit RepeatableRead transactions from sync page loading; PostgreSQL MVCC provides sufficient consistency without the round-trip overhead
- ⚡ Pending Exports table on CSO detail page now uses server-side paging; pages with thousands of pending changes (e.g. 10K member adds) load instantly instead of rendering all rows at once
- ⚡ All export evaluation and Pending Export cache queries now use `AsNoTracking`, eliminating unnecessary entity tracking overhead during sync
- ⚡ Per-page memory diagnostics logging: administrators can monitor memory usage across sync pages to verify bounded memory behaviour

## [0.8.1] - 2026-04-02

### Added

- ✨ Pre-export CREATE→DELETE reconciliation — when an object is created and then deleted before export runs, the redundant Pending Exports are automatically cancelled instead of failing during export (#218)

### Performance

- ⚡ Export rule evaluation optimised to reduce per-MVO processing cost, improving sync performance for configurations with many export rules (#417)
- ⚡ Active Directory schema discovery now batches LDAP queries, reducing connection round-trips during schema import (#433)

### Fixed

- 🐛 Fixed entity tracking conflict during cross-page reference resolution at scale — Full Sync no longer fails with "ConnectedSystemObject cannot be tracked" when groups share members across resolution batches (10,000+ users)
- 🐛 Error messages no longer display the internal "EMERGENCY UPDATE" prefix — user-facing messages now show clean, actionable text (#448)
- 🐛 Activity and RPEI detail page breadcrumbs are now context-aware, showing the correct navigation path based on how the page was reached
- 🔒 Sanitised `Request.Method` in global exception handler logging to prevent log injection (CWE-117) (#444)

## [0.8.0] - 2026-04-01

### Added

#### OpenLDAP Connector Support (#72)

- ✨ Full OpenLDAP and RFC 4512-compliant LDAP directory support — connect to OpenLDAP, 389 Directory Server, and other standards-based LDAP directories alongside Active Directory
- ✨ Automatic directory type detection from rootDSE (Active Directory, OpenLDAP, Generic LDAP) with per-type external ID handling (objectGUID vs entryUUID)
- ✨ RFC 4512 schema discovery — object classes and attribute types parsed from the subschemaSubentry with OID-based data type mapping and superclass hierarchy walking
- ✨ Multi-suffix partition discovery via rootDSE namingContexts for non-AD directories
- ✨ Accesslog-based delta import for OpenLDAP — queries `cn=accesslog` for incremental changes with automatic fallback to full import
- ✨ Parallel import with configurable concurrency — each container/objectType combination runs on its own LDAP connection, working around RFC 2696 paging cookie limitations
- ✨ Transparent `groupOfNames` placeholder member handling — automatically manages the RFC 4519 MUST constraint so administrators never see placeholder entries in the metaverse
- ✨ DN-aware RDN attribute detection for correct export naming
- ✨ Partition-scoped imports — Run Profiles can target a specific partition instead of importing all selected partitions (#353)

#### Worker Redesign (#394)

- ✨ Pure domain engine (`ISyncEngine`) — 7 stateless methods with zero I/O dependencies, making core sync logic independently testable with plain objects
- ✨ Formal data access boundary (`ISyncRepository`) — ~80-method interface separating Worker data access from shared EF Core repositories, with purpose-built in-memory implementation for tests
- ✨ Dependency injection throughout Worker and Scheduler — `IJimApplicationFactory`, `IConnectorFactory`, per-task context isolation

#### Bundled Keycloak IdP for Development (#197)

- ✨ Zero-config SSO — `jim-stack` starts a pre-configured Keycloak instance alongside JIM; developers sign in immediately with `admin` / `admin`
- ✨ Pre-configured realm with `jim-web` (confidential + PKCE) and `jim-powershell` (public + PKCE) clients, `jim-api` scope, and two test users
- ✨ `.env.example` defaults point to the bundled Keycloak — no manual IdP configuration needed for local development
- ✨ `jim-keycloak` / `jim-keycloak-stop` / `jim-keycloak-logs` aliases for standalone Keycloak (F5 debugging workflow)
- ✨ Keycloak admin console accessible at `http://localhost:8181`
- 🔒 HTTP OIDC authority support for development (RequireHttpsMetadata conditionally disabled)

#### Object Type Icons (#92)

- 🖥️ Configurable icons for Metaverse Object Types — assign icons to object types, displayed across the homepage, navigation menu, schema pages, and object detail views

#### Pending Export Management

- 🖥️ Pending Export detail page with grouped attribute changes, capped multi-valued attribute loading, and server-side paginated drill-down for large change sets
- 🖥️ `Get-JIMPendingExport` and `Get-JIMConnectedSystemObject` PowerShell cmdlets with corresponding API endpoints
- 🖥️ Pending Exports list now shows display names instead of raw GUIDs

#### Activity Monitoring

- 🖥️ Auto-refresh polling on the activity list page — data updates automatically without manual refresh
- 🖥️ Pause/resume toggle for auto-refresh polling
- 🖥️ Compact determinate progress bar on the History tab for in-progress activities
- 🖥️ Phase-specific activity messages during imports — "Connecting to Connected System" and "Importing objects from Connected System" show the current phase before object processing begins (#342)

#### Run Profile Editing

- 🖥️ Run Profile editing UI — edit name, file path, partition, and page size for existing Run Profiles
- ✨ `SupportsFilePaths` connector capability — File Path fields only appear for connectors that use file-based import/export
- ✨ `SupportsPaging` connector capability — Page Size controls only appear for connectors that support paged queries

#### Navigation and Layout

- 🖥️ Browser back/forward navigation support for all tabbed pages via URL query parameters
- 🖥️ Tabs view mode for Metaverse Object details — attribute categories displayed as horizontal tabs alongside existing form and table views
- 🖥️ Expanded Target section in the Operations sidebar with type-specific links
- 🖥️ Connector capabilities grouped by category on the detail page

#### Infrastructure

- 📦 Docker healthchecks for Worker and Scheduler — file-based heartbeat monitoring detects stalled service loops (#185)
- ✨ Multi-valued to single-valued import Attribute Flow — when a multi-valued source Attribute Flows to a single-valued target, JIM automatically selects the first value and records a warning (#435)

### Performance

#### Worker Redesign (#394)

- ⚡ Parallel multi-connection writes — `ParallelBatchWriter` splits bulk database writes across N concurrent PostgreSQL connections, utilising multiple CPU cores during save phases. Configurable via `JIM_WRITE_PARALLELISM` environment variable
- ⚡ COPY binary protocol for bulk inserts — CSO creates, RPEIs, MVO creates, and sync outcomes now use PostgreSQL's COPY binary import, eliminating SQL parsing overhead and parameter limits (#338)
- ⚡ Worker-exclusive bulk SQL in `SyncRepository` — hot-path operations (RPEI persistence, CSO bulk create, Pending Export operations) moved from shared repositories into dedicated partial classes, reducing shared repo surface by 1,200+ lines

#### Import Pipeline (#427, #440)

- ⚡ Import CSO matching now uses a pre-fetched dictionary for O(1) external ID lookups, replacing N per-object database queries with a single bulk query at import start — eliminates the dominant bottleneck in full imports (#440)
- ⚡ Import reference resolution is now case-insensitive (matching RFC 4514 DN semantics) and batches sort non-referencing objects first with committed ID tracking — eliminates the expensive post-import LOWER() fixup SQL query (#427)
- ⚡ Two-phase parallel write commits CSO rows before attribute values, giving cross-partition references full FK visibility and eliminating post-import fixup queries (#427)

#### Sync and Export

- ⚡ Immediate MVO deletion (zero grace period) skips unnecessary attribute recall and export evaluation, eliminating wasted database round-trips (#390)
- ⚡ Deferred export resolution progress reporting throttled to every 50 items instead of per-item, eliminating ~540 unnecessary database round-trips for typical batches (#426)
- ⚡ Bulk RPEI and CSO change persistence timeouts increased to 300 seconds for large imports (#426)
- ⚡ Log file rolling size reduced from 500 MB to 50 MB per file (100 files retained, ~5 GB max per service)

### Fixed

- 🔒 Attribute change history is no longer cascade-deleted when a metaverse or Connected System attribute definition is removed — the FK is set to null and snapshot `AttributeName`/`AttributeType` properties preserve the audit trail indefinitely (#58)
- 🐛 Expression attribute lookups (e.g. `mv["Department"]`) are now case-insensitive, preventing silent failures when attribute name casing in expressions did not exactly match stored names (#341)
- 🐛 Pending Export reconciliation now correctly matches all 8 attribute data types — Boolean, Guid, and LongNumber exports previously failed to reconcile and appeared permanently stuck (#263)
- 🐛 Deferred export progress bar no longer shows values exceeding 100%
- 🐛 Progress bars on the History tab now update in real-time instead of freezing after initial page load
- 🐛 Worker database operations no longer time out during large imports — command timeout increased from 30s default to 300s (#426)
- 🐛 Connector-level warnings (e.g. delta import fallback) now appear as activity banners instead of phantom RPEIs with no CSO association
- 🐛 MVO reference attribute foreign keys are now reliably persisted across cross-page and cross-batch scenarios
- 🐛 MVO change tracking no longer crashes when recording deletion changes for objects with unloaded reference navigation properties

### Changed

#### Worker Redesign (#394)

- 🔄 All Worker and Workflow tests (~1,300) migrated from mocked `DbContext` to purpose-built `InMemoryData.SyncRepository`, eliminating three-way code path divergence between production, workflow tests, and unit tests
- 🔄 Removed ~32 try/catch EF fallback blocks from repository files (-642 lines) — production and test code paths are now identical

- 🔄 Object type names from camelCase LDAP schemas (e.g. `groupOfNames`) now display correctly as "Group Of Names"
- 🔄 Error type column merged inline with outcome chips on the activity detail page

## [0.7.1] - 2026-03-19

### Fixed

- 🎨 Sidebar background colour in the Navy O6 theme now matches the page background for a seamless, cohesive look

## [0.7.0] - 2026-03-19

### Added

- ✨ `GET /api/v1/userinfo` endpoint — returns the authenticated user's JIM identity, roles, and authorisation status without requiring Administrator privileges
- ✨ `Connect-JIM` now verifies authorisation after authentication and warns if the user has no JIM identity, with clear guidance to sign in via the web portal first
- 🖥️ Improved 403 error messages in the PowerShell module — now explains the likely cause (no JIM identity) and how to resolve it
- 🖥️ Properties tab on the Metaverse Object detail page — shows creation date, last modified, and clickable initiator links
- 🖥️ Form and table view toggle on the Metaverse Object detail page
- 🖥️ Server-side paginated dialog for large multi-valued attributes on the MVO detail page
- 🖥️ Object type chip prefix on reference values in MVO table view
- 🖥️ Server-side paging on the schema attributes table
- 🖥️ Sortable columns on the staging object attribute table
- ✨ Activity tracking for initial admin user creation
- 🔒 `Connect-JIM` now skips the authorisation check when using API key authentication

### Changed

- 🎨 New default theme with a refined colour palette — deeper backgrounds, improved button and chip contrast across dark and light modes, and better visual hierarchy for a more polished, readable experience
- 🎨 Switched web font to Inter — self-hosted for air-gapped deployment, delivering improved readability and a modern feel
- 🗑️ Removed legacy themes consolidated into the new default
- 🔄 "Connected System Objects" pages renamed to "Staging" with cleaner URL structure and improved introductory UX
- 🔄 "Data Generation" renamed to "Example Data" across the entire stack for consistent naming — models, API routes (`/example-data/`), PowerShell cmdlets (`Get-JIMExampleDataTemplate`, `Invoke-JIMExampleDataTemplate`), database tables, and UI all now share the "Example Data" family prefix
- ⚡ Database migrations flattened into a single `InitialCreate` migration for faster first-start performance and simpler codebase
- 🖥️ Redesigned object matching tab layout and combined status chips on the RPEI detail page

### Fixed

- 🐛 Resolved intermittent DbContext concurrency errors across all Blazor Server pages — overlapping async lifecycle methods (e.g. data load and table pagination) no longer share a single database context
- 🐛 FK violation in import change history bulk persistence no longer causes import failures
- 🐛 `HasPredefinedSearches` now returns the correct value for object types with predefined searches
- 🐛 Spurious Pending Exports no longer surface during full sync operations

#### Deleted Object Change History

- 🐛 Deleted MVO change history now shows the full timeline of prior changes (Created, AttributeFlow, Disconnected) — previously only the Deleted record was visible due to a broken FK correlation after deletion
- 🐛 Final attribute values are now captured on MVO deletion change records, showing exactly what the object looked like before it was removed
- 🐛 Final attribute values are now captured on CSO deletion change records — previously only the external ID and display name were preserved
- 🐛 MVO deletion no longer fails with FK constraint violations when the deleted object is referenced by other MVOs (e.g., as a Manager) or by change history records

#### Pending Export Reference Display (#404)

- 🐛 Pending Export reference attributes (e.g. group members) now display meaningful identifiers (DN, External ID) instead of raw GUIDs with a misleading "unresolved reference" warning
- 🐛 References to objects processed later on the same sync page are now resolved via a post-page resolution pass
- 🐛 Resolved reference attributes (e.g. group members) now appear in export causality tree attribute changes — previously they were silently dropped
- 🖥️ Pending Export references show a "Pending Export" indicator to distinguish them from fully resolved and genuinely unresolved references

#### Database Resilience (#408, #409)

- 🐛 Transient database errors now return HTTP 503 (Service Unavailable) with a `Retry-After` header instead of HTTP 400 (Bad Request)
- 🐛 Cross-batch reference fixup hardened against database timeouts and FK gaps at scale
- ⚡ Transient database failures handled gracefully at API level with retry guidance
- ⚡ Connection pool sizing reduced from 50 to 30 per service to leave headroom within PostgreSQL's `max_connections`
- 📦 Development database (`db.yml`) now explicitly sets `max_connections=200` to match the full Docker stack

### Performance

- ⚡ MVO detail page now caps multi-valued attribute values with server-side pagination, dramatically reducing load time for objects with large MVAs
- ⚡ Pending Export reconciliation query optimised with sub-phase progress messages

## [0.6.1] - 2026-03-15

### Added

- ✨ Child activity tracking — sync activities now show nested child activities with drill-down navigation (#298)
- ✨ `Clear-JIMConnectedSystem` PowerShell cmdlet — wipe all objects from a Connected System without deleting the configuration (#365)
- 🛡️ Global error boundary catches unhandled rendering exceptions in the UI — instead of a broken page, users see a friendly error message with "Try Again" and "Go to Dashboard" recovery options (#167)
- 🖥️ "Has child activities" filter on the Activities list and Operations history pages
- 🖥️ Contextual page heading icons, refined operation/outcome chip colours, and improved causality tree display
- 🔒 Log injection sanitisation across all logging calls to prevent CWE-117 log forging
- 🔒 Trivy container image scanning added to CI pipeline

### Changed

- 🔄 Built-in "Employee Status" metaverse attribute replaced with the more generic "Status"

### Fixed

- 🐛 Cross-batch and cross-run reference resolution now correctly handles out-of-order LDAP imports and foreign key persistence
- 🐛 Cross-page reference RPEIs are now merged instead of creating duplicates
- 🐛 LDAP AddRequest now chunks large multi-valued attributes to avoid directory server size limits
- 🐛 Default `userAccountControl` to 512 on Create exports via Coalesce, preventing AD account creation failures
- 🐛 Parent activity progress messages no longer overwritten by child activities
- 🐛 Activity detail page correctly reloads when navigating between parent and child activities
- 🐛 Group member change history no longer shows "(identifier not recorded)" for members imported in a later batch — the DN string is now recorded when the referenced CSO hasn't been persisted yet at change history time

### Performance

- ⚡ Change history and RPEI persistence now uses PostgreSQL COPY binary import, dramatically reducing write time for large sync operations (#398)
- ⚡ Cross-batch reference fixup skipped entirely when no unresolved references exist (#398)
- ⚡ Partial database indexes added for cross-batch reference fixup queries (#397)

## [0.6.0] - 2026-03-12

### Added

- ✨ Disconnection causality tracking — causality tree now traces MVO attribute changes and deletion fate during disconnection and recall, showing exactly what happened and why (#392)
- ✨ Reference attributes rendered as clickable links on RPEI detail page for easy navigation to related objects
- 🖥️ Filter controls on the Activities list page for quick searching by status, connector, and profile
- 🖥️ Initiated-by name now included in activity search results

### Fixed

- 🐛 Export activity detail page now shows display name for Create-type exports even after the target CSO is later deleted — display name is now snapshotted from the Pending Export's attribute changes at export time
- 🐛 Causality tree no longer shows a spurious attribute count chip on MVO Projected nodes when reference attributes were merged into the projection
- 🐛 Export runs no longer silently skip Pending Exports when a batch contains only deferred or ineligible items — all staged exports are now reliably processed in a single export run
- 🐛 Activity detail page now shows display name and object context for Create-type Pending Exports surfaced during sync (previously showed dashes as no CSO exists yet)
- 🐛 RPEI detail page now shows Pending Export attribute changes for staged (informational) Pending Exports, not only for error states
- 🐛 Causality tree no longer shows unrelated Pending Exports when a secondary import connector syncs while a previous connector's Create exports are still queued — only exports caused by the current sync's attribute changes are shown
- 🐛 Group membership exports no longer arrive empty — resolved reference foreign keys are now persisted during import
- 🐛 Resolved reference values now correctly persisted after export, preventing data loss on subsequent sync runs
- 🐛 Duplicate Pending Exports no longer accumulate — stale entries are automatically self-healed
- 🐛 Activities with unhandled errors now correctly marked as completed with error instead of appearing successful
- 🐛 Multi-valued attributes in LDAP group member exports are now consolidated into a single AddRequest, fixing partial membership writes
- 🐛 Export batch queries now include CSO object type, resolving objectClass errors in LDAP targets
- 🐛 Single-valued attribute duplicates no longer occur during Pending Export merges

### Performance

#### CSO Large MVA Pagination (#320)
- ⚡ CSO detail page and API now load capped MVA values (first 100) instead of the full collection, dramatically reducing memory and load time for objects with 10K+ multi-valued attributes
- ✨ New paginated attribute values API endpoint (`GET /api/connected-systems/{csId}/objects/{csoId}/attributes/{attributeName}/values`) with server-side search and pagination
- 🖥️ MVA dialog now fetches data on demand with server-side search and pagination — no longer holds the full value set in Blazor circuit memory
- ✨ API responses include per-attribute value summaries showing total count, returned count, and whether more values are available

#### Large-Scale Import Optimisation
- ⚡ Full import operations now handle 100K+ objects without out-of-memory failures through batch processing, raw SQL persistence, and incremental memory release
- ⚡ Export operations at scale now batch-load to eliminate EF change tracker overhead
- ⚡ Real-time batch progress reporting during large CSO persistence operations

## [0.5.0] - 2026-03-08

### Added
- ✨ Self-contained Object Matching Rules — Synchronisation Rules now carry their own matching logic for import and export, enabling fully portable rule definitions (#386)
- ✨ CRUD API endpoints for Synchronisation Rule Object Matching Rules (`GET`, `POST`, `PUT`, `DELETE` `/api/v1/synchronisation/sync-rules/{id}/matching-rules`)
- ✨ Matching mode switching API — toggle between simple and advanced object matching per Connected System
- 🖥️ Sortable Object Mapping and Capabilities columns on the Synchronisation Rules page

### Fixed
- 🐛 Setup script now correctly detects Docker Desktop alongside Docker Engine

## [0.4.0] - 2026-03-05

### Added
- ✨ One-command deployment — new interactive installer auto-detects the latest release, configures SSO and database, and starts JIM in minutes
- 📦 Production-ready Docker Compose configuration — deploy JIM from pre-built images without needing source code
- 📦 Standalone deployment files attached to each GitHub release for easy download without cloning the repository
- ✨ Welcome banner displayed on successful PowerShell connection
- 📖 Comprehensive [Deployment Guide](https://docs.junctional.io/administration/deployment/) covering prerequisites, topology options, TLS, reverse proxy, upgrades, and monitoring
- 🖥️ Sortable columns on the Attribute Flow table
- 🖥️ Filter controls on the Attribute Flow table
- ✨ Edit Attribute Flow mappings inline on the Synchronisation Rule detail page
- 🖥️ Synchronisation Rule detail page redesign with expression highlighting, table/card views, and improved layout
- 🖥️ Synchronisation Rules quick link on the homepage dashboard
- 🖥️ Filter controls on the Connected System Objects list page
- 🖥️ Full-width layout option for table-heavy pages
- 🖥️ Confirmation dialog before deleting Attribute Flow mappings
- ✨ `Get-JIMMetaverseObject -All` — automatically paginates through all results in a single command
- ✨ Pronouns attribute support (#360, #362)
- ✨ Sync Outcome Graph — full causal tracing of every change during synchronisation, showing exactly why each object was projected, joined, updated, disconnected, or exported (#363)
- ✨ Configurable sync outcome tracking level (None / Standard / Detailed) — control how much causal detail is recorded per synchronisation (#363)
- 🖥️ Colour-coded outcome summary chips on Activity Detail rows for at-a-glance sync result visibility (#363)
- 🖥️ Filter activity results by outcome type — quickly find projections, joins, Attribute Flows, exports, and more (#363)
- ✨ Export change history — drill into exactly which attributes were changed on each exported object, with before/after values
- 🔒 Hardened release pipeline with container scanning, SBOM attestation, and build validation
- 📦 Application blocks readiness until database migrations are applied

### Changed
- 🔄 Replaced "Change Type" filter with richer outcome type filtering on the Activity Detail page (#363)
- 🔄 Renamed Activity statistics labels for clarity ("Stats" → "Outcomes", "Unchanged" → "CSOs Unchanged")

### Fixed
- 🐛 `Get-JIMMetaverseObject` now correctly returns all results when page size exceeds 100
- 🐛 Fixed spurious export operations being generated for objects queued for immediate deletion
- 🐛 Activity Attribute Flow statistics now show accurate object counts instead of inflated per-attribute counts
- 🐛 Connected System Object join state now reliably persisted during synchronisation
- 🐛 Activity Detail rows now show display name and object type even after the Connected System Object has been deleted (#363)
- 🐛 OIDC `Identity.Name` now correctly resolved when claims are unmapped
- 🐛 Two-pass CSO processing prevents false `CouldNotJoinDueToExistingJoin` errors during synchronisation

### Performance
- ⚡ Sync engine performance — up to 37% faster synchronisation through optimised batch persistence of activity results (#338)

## [0.3.0] - 2026-02-25

### Added

#### Scheduler Service (#168)
- Schedule data model with cron and interval-based trigger support
- Background scheduler service with 30-second polling cycle
- Multi-step schedule execution with sequential and parallel step modes
- Schedule management REST API (CRUD, enable/disable, manual trigger, execution monitoring)
- Schedule management UI integrated into Operations page with tabbed interface
- Custom cron expression support with pattern-based UI
- Queue all schedule steps upfront for near-instant step transitions
- PowerShell cmdlets: `New-JIMSchedule`, `Get-JIMSchedule`, `Set-JIMSchedule`, `Remove-JIMSchedule`, `Enable-JIMSchedule`, `Disable-JIMSchedule`, `Add-JIMScheduleStep`, `Remove-JIMScheduleStep`, `Start-JIMSchedule`, `Get-JIMScheduleExecution`, `Stop-JIMScheduleExecution`
- Scheduler integration tests (Scenario 6)

#### Change History (#14, #269)
- Full change tracking for Metaverse Objects and Connected System Objects with timeline UI
- Initiator and mechanism tracking (User, API, Sync, System)
- Deleted objects view with change audit trail
- Configurable retention and cleanup
- Change history records for data generation operations
- Granular per-change-type statistics replacing aggregate activity stats

#### Progress Indication (#246)
- Real-time progress bars for running operations on Operations page
- Percentage tracking and contextual messages
- Progress reporting for deferred exports and cross-page reference resolution
- Import progress tracking with pagination support
- Hidden page number indicator for single-page imports

#### Dashboard
- Home page redesigned as an informative dashboard
- Hover effect on clickable dashboard cards
- Application version displayed in page footer

#### Security and Authentication
- Interactive browser-based authentication for the PowerShell module
- API key authentication support for sync endpoints
- Just-in-time initial admin creation on first sign-in (replaces startup-time creation)

#### LDAP Schema Discovery
- Attribute writability detection during schema discovery
- Support for LDAP omSyntax 66 (Object(Replica-Link)) mapping to Binary data type
- LDAP description attribute plurality override on AD SAM-managed classes

#### Data Generation
- `Split` and `Join` functions for multi-valued attribute transforms
- Centralised GUID/UUID handling with `IdentifierParser` utility

#### PowerShell Module
- Flattened module directory structure
- Version endpoint with server version display on `Connect-JIM`
- Module now includes 75 cmdlets (11 new scheduler cmdlets added to the 64 from 0.2.0)

#### UI Enhancements
- Searchable dialog for large multi-valued CSO attributes
- CSO attribute table sizing and column order improvements
- Persist navigation drawer pin state to user preferences
- Persist category expansion state per object type in user preferences
- Show all attributes on RPEI projection detail page
- Culture-aware thousand separators on all numeric statistics
- Culture-specific day-of-week ordering in schedule configuration
- Theme preview page at `/admin/theme-preview`
- Demo mode for Operations Queue

#### Integration Testing
- `-SetupOnly` flag for integration test runner
- `-CaptureMetrics` flag for performance metrics on large templates
- `-ExportConcurrency` and `-MaxExportParallelism` runner parameters
- Scenario 8: Samba AD group existence checks with retry
- `Assert-ParallelExecutionTiming` validation helper
- `jim-test-all` alias for comprehensive test runs (unit + workflow + Pester)

#### Logging and Observability
- PostgreSQL logs integrated into unified Logs UI
- Diagnostic logging for cache operations and stale entry invalidation
- Separate Disconnected RPEI recorded when processing source deletions

#### Infrastructure
- Automated Structurizr diagram export via `jim-diagrams` alias
- Review-dependabot Claude Code skill for dependency PR review

### Changed
- Purple theme refresh with vibrant logo-inspired colours
- Navy-o5 dark theme improvements
- Execution detail API returns all parallel sub-steps with `ExecutionMode` and `ConnectedSystemId`
- Expression models and `IExpressionEvaluator` moved to JIM.Models for broader use
- Change tracking built into `MetaverseServer` Create/Update methods
- JIM version injected into diagram metadata from VERSION file
- Build timestamp added to dev version suffix
- Reduced logging level for high-rate sync events to improve log readability
- Removed hardcoded `JIM_LOG_LEVEL` overrides from compose files
- Removed fixed height constraint from MVA table on MVO detail page
- Description attribute categorised under Identity on MVO detail page

### Fixed
- Cross-page reference persistence and export evaluation for `AsSplitQuery` materialisation failures
- Post-load SQL repair for `AsSplitQuery` materialisation failures
- LDAP export consolidation and drift merge for multi-valued attributes
- Null-value Update exports now correctly confirmed during reconciliation
- MVO Type included in cross-page reference resolution query
- EF Core identity conflicts during cross-page reference resolution and Pending Export reconciliation
- Pending CSO disconnections now accounted for when validating join constraints
- Connected System settings not persisting on save
- Partition column hidden on Run Profiles tab when connector doesn't support partitions
- Run Profile create/delete and dropdown positioning
- Container tree duplicates and selection not persisting
- Matching rule creation failing with duplicate key violation
- `ExecuteDeleteAsync` used for Pending Export deletion with inner exception unwrapping
- Split child/parent `SaveChanges` calls to prevent FK constraint violation
- `FindTrackedOrAttach` used for untracked Pending Export persistence
- History cleanup interval respected across worker restarts
- Scheduler waits for full application readiness on startup
- Graceful worker cancellation instead of immediate task deletion
- Transient unresolved reference warnings downgraded to debug level
- Button styling improvements and error alert panel overflow prevention
- Visited link hover colour consistency
- Log external ID instead of empty GUID for unpersisted CSOs in reference resolution
- MVA table page size wired to global user preference
- Cache diagnostic logging and stale entry invalidation on external ID changes
- Integration test runner try/finally structure repaired
- Total execution time captured in integration test log files

### Performance
- Batch database operations for export processing (single `SaveChangesAsync` per batch instead of per-object)
- Bulk reference resolution for deferred exports (single query instead of N+1)
- LDAP connector async pipelining with configurable "Export Concurrency" setting (1-16)
- Parallel batch export processing with per-system `MaxExportParallelism` setting (1-16)
- `SupportsParallelExport` connector capability flag (LDAP: true, File: false)
- Parallel schedule step execution (steps at the same index run concurrently via `Task.WhenAll`)
- Raw SQL for import and export bulk write operations (replacing EF Core bulk writes)
- Lightweight ID-only matching for MVO join lookups
- Skip CSO lookups entirely for first-ever imports on empty Connected Systems
- Service-lifetime CSO lookup index to eliminate N+1 import queries
- Tracker-aware persistence for untracked Pending Export entities
- Parallel in-memory Pending Export reconciliation using `Parallel.ForEach`
- Lightweight `AsNoTracking` query for Pending Export reconciliation
- Skip Pending Export reconciliation for CSOs without exports
- Parallel in-memory reference resolution using `Parallel.ForEach`
- Lightweight DB queries for batch reference resolution
- Raw SQL for `MarkBatchAsExecuting` status update
- Diagnostic instrumentation spans for export DB operations
- Worker heartbeat-based stale task detection and crash recovery

## [0.2.0-alpha] - 2026-01-27

### Added

#### PowerShell Module (61 new cmdlets, 64 total)
- Connected Systems management: `Get-JIMConnectedSystem`, `New-JIMConnectedSystem`, `Set-JIMConnectedSystem`, `Remove-JIMConnectedSystem`
- Schema management: `Import-JIMConnectedSystemSchema`, `Set-JIMConnectedSystemObjectType`, `Set-JIMConnectedSystemAttribute`
- Hierarchy management: `Import-JIMConnectedSystemHierarchy`
- Partition and container management: `Get-JIMConnectedSystemPartition`, `Set-JIMConnectedSystemPartition`, `Set-JIMConnectedSystemContainer`
- Connector definitions: `Get-JIMConnectorDefinition`
- Synchronisation Rules: `Get-JIMSyncRule`, `New-JIMSyncRule`, `Set-JIMSyncRule`, `Remove-JIMSyncRule`
- Synchronisation Rule Mappings with expression support: `Get-JIMSyncRuleMapping`, `New-JIMSyncRuleMapping`, `Remove-JIMSyncRuleMapping`
- Object Matching Rules: `Get-JIMMatchingRule`, `New-JIMMatchingRule`, `Set-JIMMatchingRule`, `Remove-JIMMatchingRule`
- Scoping Criteria: `Get-JIMScopingCriteria`, `New-JIMScopingCriteriaGroup`, `Set-JIMScopingCriteriaGroup`, `Remove-JIMScopingCriteriaGroup`, `New-JIMScopingCriterion`, `Remove-JIMScopingCriterion`
- Run Profiles: `Get-JIMRunProfile`, `New-JIMRunProfile`, `Set-JIMRunProfile`, `Remove-JIMRunProfile`, `Start-JIMRunProfile`
- Real-time progress tracking for Run Profile executions
- Activities: `Get-JIMActivity`, `Get-JIMActivityStats`
- Metaverse: `Get-JIMMetaverseObject`, `Get-JIMMetaverseObjectType`, `Set-JIMMetaverseObjectType`, `Get-JIMMetaverseAttribute`, `New-JIMMetaverseAttribute`, `Set-JIMMetaverseAttribute`, `Remove-JIMMetaverseAttribute`
- MVO deletion rule configuration
- API Keys: `Get-JIMApiKey`, `New-JIMApiKey`, `Set-JIMApiKey`, `Remove-JIMApiKey`
- Certificates: `Get-JIMCertificate`, `Add-JIMCertificate`, `Set-JIMCertificate`, `Remove-JIMCertificate`, `Export-JIMCertificate`, `Test-JIMCertificate`
- Security: `Get-JIMRole`
- Example Data: `Get-JIMExampleDataTemplate`, `Get-JIMExampleDataSet`, `Invoke-JIMExampleDataTemplate`
- Expressions: `Test-JIMExpression`
- History: `Get-JIMDeletedObject`, `Get-JIMHistoryCount`, `Invoke-JIMHistoryCleanup`
- Name-based parameter alternatives for all cmdlets (e.g., `-ConnectedSystemName` instead of `-ConnectedSystemId`)

#### API Endpoints
- CRUD endpoints for Connected Systems (`POST`, `PUT` `/api/v1/synchronisation/connected-systems`)
- CRUD endpoints for Synchronisation Rules (`POST`, `PUT`, `DELETE` `/api/v1/synchronisation/sync-rules`)
- CRUD endpoints for Run Profiles (`POST`, `PUT`, `DELETE` `/api/v1/synchronisation/connected-systems/{id}/run-profiles`)

#### Infrastructure
- Release workflow for automated builds and publishing
- Air-gapped deployment bundle support
- PowerShell Gallery publishing

### Changed
- Server-side filtering and sorting for MVO type list pages

## [0.1.0-alpha] - 2025-12-12

### Added

#### Core Platform
- Initial development release
- Core identity management functionality
- Blazor web interface
- REST API
- PostgreSQL database support
- Docker containerisation
- CSV connector
- Basic synchronisation engine

#### PowerShell Module (3 cmdlets)
- Initial preview release published to [PSGallery](https://www.powershellgallery.com/packages/JIM/0.1.0-alpha)
- Connection management: `Connect-JIM`, `Disconnect-JIM`, `Test-JIMConnection`

#### Infrastructure
- Release workflow for automated builds and publishing
- Air-gapped deployment bundle support
- PowerShell Gallery publishing

[Unreleased]: https://github.com/TetronIO/JIM/compare/v1.2.0...HEAD
[1.2.0]: https://github.com/TetronIO/JIM/compare/v1.1.1...v1.2.0
[1.1.1]: https://github.com/TetronIO/JIM/compare/v1.1.0...v1.1.1
[1.1.0]: https://github.com/TetronIO/JIM/compare/v1.0.0...v1.1.0
[1.0.0]: https://github.com/TetronIO/JIM/compare/v0.18.0...v1.0.0
[0.18.0]: https://github.com/TetronIO/JIM/compare/v0.17.0...v0.18.0
[0.17.0]: https://github.com/TetronIO/JIM/compare/v0.16.0...v0.17.0
[0.16.0]: https://github.com/TetronIO/JIM/compare/v0.15.0...v0.16.0
[0.15.0]: https://github.com/TetronIO/JIM/compare/v0.14.0...v0.15.0
[0.14.0]: https://github.com/TetronIO/JIM/compare/v0.13.0...v0.14.0
[0.13.0]: https://github.com/TetronIO/JIM/compare/v0.12.0...v0.13.0
[0.12.0]: https://github.com/TetronIO/JIM/compare/v0.11.0...v0.12.0
[0.11.0]: https://github.com/TetronIO/JIM/compare/v0.10.3...v0.11.0
[0.10.3]: https://github.com/TetronIO/JIM/compare/v0.10.2...v0.10.3
[0.10.2]: https://github.com/TetronIO/JIM/compare/v0.10.1...v0.10.2
[0.10.1]: https://github.com/TetronIO/JIM/compare/v0.10.0...v0.10.1
[0.10.0]: https://github.com/TetronIO/JIM/compare/v0.9.1...v0.10.0
[0.9.1]: https://github.com/TetronIO/JIM/compare/v0.9.0...v0.9.1
[0.9.0]: https://github.com/TetronIO/JIM/compare/v0.8.1...v0.9.0
[0.8.1]: https://github.com/TetronIO/JIM/compare/v0.8.0...v0.8.1
[0.8.0]: https://github.com/TetronIO/JIM/compare/v0.7.1...v0.8.0
[0.7.1]: https://github.com/TetronIO/JIM/compare/v0.7.0...v0.7.1
[0.7.0]: https://github.com/TetronIO/JIM/compare/v0.6.1...v0.7.0
[0.6.1]: https://github.com/TetronIO/JIM/compare/v0.6.0...v0.6.1
[0.6.0]: https://github.com/TetronIO/JIM/compare/v0.5.0...v0.6.0
[0.5.0]: https://github.com/TetronIO/JIM/compare/v0.4.0...v0.5.0
[0.4.0]: https://github.com/TetronIO/JIM/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/TetronIO/JIM/compare/v0.2.0-alpha...v0.3.0
[0.2.0-alpha]: https://github.com/TetronIO/JIM/compare/v0.1.0-alpha...v0.2.0-alpha
[0.1.0-alpha]: https://github.com/TetronIO/JIM/releases/tag/v0.1.0-alpha
