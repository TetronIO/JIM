---
title: JIM Microsoft Entra ID Connector
description: Synchronise users and groups with a Microsoft Entra ID tenant through Microsoft Graph, and the settings the Connector takes.
type: object
audience: administrator
---

# JIM Microsoft Entra ID Connector

The JIM Microsoft Entra ID Connector synchronises users and groups with a Microsoft Entra ID tenant. It reaches the tenant through Microsoft Graph, signing in as an app registration in that tenant, with no agent or other software to install.

It imports users and groups, with their managers, members and owners, and exports changes to them. It works out where each object is managed, its Source of Authority, so export Synchronisation Rules can leave objects that Active Directory owns alone. With the right permission, it also takes JIM's passwords: Initial Password, Set Password and Password Synchronisation.

```jim-diagram
archetype: flow
title: How the Connector reaches a tenant
desc: "The Connected System holds the tenant, the app registration's client ID and a credential. The Connector uses the credential to get an access token from Microsoft Entra ID, for the app registration, then reads and writes the tenant's users and groups through Microsoft Graph with that token, as the app registration's permissions allow."
in: { label: Connected System, note: in JIM }
out: { label: Users and groups, note: in the tenant }
steps:
  - { id: token, label: Access token, note: from Entra ID, next: "permissions as granted" }
  - { id: graph, label: Microsoft Graph, note: "`$batch`, paced" }
```

## :material-rocket-launch-outline: Setting it up

The Connector needs an app registration in the tenant, with Microsoft Graph application permissions granted with admin consent, and a credential.

**With PowerShell (recommended).** [`Register-JIMEntraIdConnector`](../powershell/entra-id-connector.md) creates the app registration with least-privilege permissions, grants admin consent, makes a certificate whose private key only JIM holds, and creates the Connected System with everything set. Run it again later to check and repair the setup.

**By hand.** In the Microsoft Entra admin centre:

1. Under **App registrations**, select **New registration**. Name it, and choose **Accounts in this organizational directory only** <!-- conformance: allow LANG-2 "Microsoft's own label, quoted exactly" -->. No redirect URI is needed.
2. Under **API permissions**, add the **Microsoft Graph** **Application permissions** in [Permissions](#permissions) below, then select **Grant admin consent**. Delegated permissions do not work: the Connector signs in as the application, with no person present.
3. Under **Certificates & secrets**, add a credential:
    - **A certificate (recommended).** Upload the public part of a certificate with an RSA key of at least 2,048 bits. Give JIM the PFX, private key included, in the **Certificate** setting.
    - **A federated credential**, where JIM runs on an Azure virtual machine with a user-assigned managed identity attached. Add a federated credential for **Managed identity**, choosing that identity.
    - **A client secret**, for a quick trial only: it is sent with every token request, and expires.
4. From the app registration's **Overview**, copy the **Directory (tenant) ID** and **Application (client) ID**.

Then, in JIM, create a Connected System with this Connector, and give it the tenant, the client ID and the credential. Saving the settings tests the connection, and names any permission the app registration is missing.

### Permissions

| Permission | What the Connector uses it for |
|------------|--------------------------------|
| `User.ReadWrite.All` | Reading and writing users. `User.Read.All` is enough to import only. |
| `Group.ReadWrite.All` | Reading and writing groups and their members and owners. `Group.Read.All` is enough to import only. |
| `Member.Read.Hidden` | Reading the members of groups whose membership is hidden. See [Hidden membership](#hidden-membership). |
| `Directory.Read.All` | Optional: offering the tenant's directory extensions in the schema. |
| `User-PasswordProfile.ReadWrite.All` | Optional: setting passwords. See [Passwords](#passwords). |

Only import and export need the first two; the Connector warns about the others when it tests the connection, and carries on without them. Without `Directory.Read.All` the schema is the Connector's own list of user and group attributes, without the tenant's directory extensions.

## :material-star-four-points-outline: Features

### Users, groups and their relationships

The schema offers the users' and groups' identity attributes from Microsoft Graph, Exchange's `extensionAttribute1` to `extensionAttribute15`, and any directory extensions. Each object's External ID is its Entra ID `id`, which never changes.

A user's `manager`, and a group's `members` and `owners`, are references. Members that are users or groups are imported; devices, contacts and service principals are left out, and since the Connector adds and removes members one at a time, leaving them out never removes them. A group's membership is read in full on every import that reads it, so a group is never staged with only part of its members.

### Source of Authority

An object's Source of Authority is the directory it is managed in. In a tenant that synchronises from Active Directory, Microsoft's directory synchronisation copies objects into Entra ID, and those objects are managed in Active Directory: Entra ID refuses changes to most of their attributes. Every other object is managed in Entra ID itself.

JIM writing to an object does not change its Source of Authority. Everything this Connector creates or changes, it writes through Microsoft Graph, so the objects it manages are Entra ID objects. Nor is Source of Authority JIM's [Attribute Priority](../concepts/attribute-priority.md): that decides which Connected System's value the Metaverse keeps, while Source of Authority decides which directory will accept a change.

Every object carries `sourceOfAuthority`, which the Connector works out:

| Value | Where the object is managed |
|-------|-----------------------------|
| `cloud` | In Entra ID, so JIM can write to it through this Connector. |
| `onPremisesDirectory` | In Active Directory, synchronised to Entra ID. Write its attributes in Active Directory instead. |
| `externalEntraDirectory` | A guest from another tenant. |

So there are two routes for JIM to manage an object in Entra ID:

| The object is managed in | JIM writes it through | And Entra ID gets the change |
|--------------------------|-----------------------|------------------------------|
| Entra ID | This Connector | Straight away |
| Active Directory | The [JIM LDAP Connector](jim-ldap-connector.md), to Active Directory | From Microsoft's directory synchronisation, on its next cycle |

**Scoping on it.** Export Synchronisation Rules scope on Metaverse Attributes, so flow `sourceOfAuthority` into one with an import Attribute Flow from this Connected System, then scope this Connected System's export rule on that attribute equalling `cloud`. Keep its [Deprovisioning Action](../configuration/deprovisioning.md) as **Disconnect**, the default: an object that leaves scope because it moved back to Active Directory is then left in place, still joined through the import rule (see [When an import rule holds the join](../configuration/deprovisioning.md#when-an-import-rule-holds-the-join)). An export refused because Active Directory owns the attribute says so, and names `sourceOfAuthority`.

**Objects whose Source of Authority is switched.** Entra ID lets an administrator switch a synchronised object's Source of Authority to Entra ID, and back again. The Connector follows a switch with no setting to turn on and no extra permission:

| The object | Reads as |
|------------|----------|
| Is switched to Entra ID | `cloud` |
| Is switched back, and Microsoft's directory synchronisation has not yet taken it over | `cloud`. Until the takeover Entra ID still manages the object, and accepts what JIM writes to it. |
| Is switched back, and taken over again | `onPremisesDirectory` |

The object moves into or out of an export rule's scope on the import that reads the change. After a takeover, Microsoft's directory synchronisation writes Active Directory's values over what JIM wrote while Entra ID managed the object. JIM never switches an object's Source of Authority, and the Connector does not ask for the permissions that would let it (`User-OnPremisesSyncBehavior.ReadWrite.All` and `Group-OnPremisesSyncBehavior.ReadWrite.All`).

### Eventual consistency

Entra ID is eventually consistent. It keeps copies of a tenant's directory in several datacentres: a change is written to one, reaches the others afterwards, and Microsoft Graph can answer a request from a copy the change has not reached. An application that signs in as itself, as this Connector does, is not promised that a read sees the write before it, as Microsoft describes under [Data consistency](https://learn.microsoft.com/entra/architecture/architecture#data-consistency). The delay is often a few seconds, and Microsoft says it [can be several minutes](https://learn.microsoft.com/troubleshoot/entra/entra-id/app-integration/404-not-found-error-manage-objects-microsoft-graph). It is how the service works in every tenant, not a fault in one.

A Connected System that JIM reads and writes on one server differs: the [JIM LDAP Connector](jim-ldap-connector.md), for one, pins a domain controller, which answers a read with what was last written to it. So a run against Entra ID can meet answers that are behind, where a run against such a system does not. The Connector asks again where it can tell an answer is behind, and what it cannot settle within a run, the next run picks up with nothing to repeat by hand:

| Entra ID | Within the run, the Connector | The next run |
|----------|-------------------------------|--------------|
| Refuses a write that refers to an object created moments before, as not found | Sends the write again after 2, 5 and 10 seconds | The next export sends it again, as a Missing Dependency ([Export](#export)) |
| Does not list an object JIM created, when the import after the export runs | Stages what Entra ID lists. JIM holds the create for ten minutes from its export ([Exports awaiting confirmation](#exports-awaiting-confirmation)): nothing is sent again, and the Activity has no warning | The next import judges it again: a Delta Import reads the object by its id, and a Full Import reads every object. Either confirms the create once Entra ID shows the object. If JIM does send the create again, after the ten minutes, the Connector finds the object already made and updates it, so nothing is created twice ([Export](#export)) |
| Answers the import after an export with an object's values from before the export | Stages what Entra ID answered. JIM holds the change for ten minutes from its export ([Exports awaiting confirmation](#exports-awaiting-confirmation)): nothing is sent again, and the Activity has no warning | The next import reads the object and judges the change again, whether or not Microsoft Graph reports the object as changed, and confirms it once Entra ID shows it |
| Answers a read of a changed object with its values from before the change | Compares the read with the change Microsoft Graph reported, and reads the object again while they differ | The next Delta Import reads the object again ([Full and Delta Import](#full-and-delta-import)) |
| Lists a group created moments ago, and answers that it does not exist when asked for its members or owners | Asks again after 2, 5 and 10 seconds | The next Delta Import reads the group again ([Full and Delta Import](#full-and-delta-import)) |
| Does not report a change made moments ago to a Delta Import | Has nothing to read | The next Delta Import is told of the change |

So read one import as what Entra ID answered at that moment, not as the last word on a change made just before it:

- **Run Delta Imports on a [Schedule](../configuration/schedules.md).** Each one reads what the one before could not.
- **Before concluding that a change was missed, run another Delta Import.**
- **In a tenant that synchronises from Active Directory, allow for Microsoft's directory synchronisation as well.** A change made in Active Directory reaches Entra ID on its next cycle, and only then can an import read it ([Source of Authority](#source-of-authority)).

#### Exports awaiting confirmation

An import that follows an export closely can be answered with an object's values from before the export. JIM does not treat that as a change that failed. The Connector declares a settling window of ten minutes, and for that long after a change was last exported, an import that does not show it leaves it as it is:

- **The change is held.** Its Pending Export stays **Exported**, and the next export does not send it again.
- **A synchronisation leaves it held.** The import records what Entra ID answered, so until a later import shows the change, the Connected System Object in JIM holds the value from before the export. A synchronisation inside the ten minutes does not correct that as drift and does not queue the change again, and a synchronisation preview proposes neither. A different value from the Metaverse, or drift on another attribute of the object, is still exported.
- **The Activity has no warning for it.** The import completes as it would with nothing unconfirmed.
- **The object's Run Profile Execution Item says so.** It carries the outcome **Export awaiting confirmation** and a statement that names the attributes: `We exported a change, and this import does not show it yet. Details: 1 attribute(s): jobTitle. This is expected of an eventually consistent Connected System, which can answer with earlier values for a while after a change. Nothing has been sent again, and the next import will judge the change again.` The Activity counts these objects as **Exports Awaiting Confirmation**.

Every import judges the change again. One that shows the value confirms it, inside the ten minutes or after them. One that still does not show it after the ten minutes reports it as [Export Pending](../administration/troubleshooting-exports.md#export-pending-we-exported-a-change-but-did-not-get-confirmation-of-it), a warning on the Activity, and the next export sends it again, as for any other Connected System. A value Entra ID stores differently from what JIM sent is therefore reported ten minutes later than it would be elsewhere, and no later. A synchronisation that runs after the ten minutes, before any import has judged the change again, treats the difference as it would for any other Connected System: a Synchronisation Rule that enforces state corrects it.

An import judges the change whether or not Entra ID gives it a reason to look at the object:

- **A Full Import compares the object again.** It does not pass the object over as unchanged because Entra ID answers as it did last time.
- **A Delta Import reads the object by its id.** Microsoft Graph reports a change once, so an object that then answers with its earlier values is not reported again. JIM therefore names every object that has an export awaiting confirmation, and the Delta Import reads each one, and a group's members and owners with it, as well as the objects Microsoft Graph reports ([Full and Delta Import](#full-and-delta-import)).
- **An object Microsoft Graph cannot find is judged all the same.** The import holds the change, or after the ten minutes reports it, from what JIM holds for the object, with the same statement or the same error. It never confirms a change this way: only an import that reads the value does.

Each import confirms, holds or reports a change, and holds nothing [once confirmed](../administration/troubleshooting-exports.md#export-pending-we-exported-a-change-but-did-not-get-confirmation-of-it).

The ten minutes are measured from the change's last export to the moment the import began reading Entra ID. The window belongs to the Connector and has no setting. You can see it in three places:

- **The Connector's page.** Under **Capabilities**, the **Export** group lists **Eventually consistent: exports settle within 10 minutes**. For an administrator, the statement on the Run Profile Execution Item links there.
- **`Get-JIMConnectorDefinition`** and the REST API return it as `ExportSettlingWindow`, a duration: `00:10:00`. See [Connectors](../powershell/connectors.md).
- **The Changes tab of the Connector's page** records it with the other capabilities, as **Export settling window**.

With the [sync outcome tracking level](../administration/configuration.md) set to `None`, the statement is still recorded on the execution item, but the outcome and the Activity's count are not.

**An object JIM created that an import does not list is held the same way.** Where an import that read every object does not list an object whose create was exported less than ten minutes before the import began, the create is held: its Pending Export stays **Exported**, nothing is sent again, and an execution item for the object carries the outcome **Export awaiting confirmation** and the statement `We exported the creation of this object, and this import read every object and does not list it yet. This is expected of an eventually consistent Connected System, which can take a while to list an object it has just created. Nothing has been sent again, and the next import will judge it again.` After the ten minutes, an import that still does not list the object reports it as Export Pending and the next export sends the create again, which the Connector answers by finding the object already made (see the table above).

A Delta Import is not told of every object, so it reads an object JIM created by its id, and confirms the create when Microsoft Graph finds it. Where Microsoft Graph cannot find it yet, the Delta Import holds the create with the statement `We exported the creation of this object, and this import did not return it yet. This is expected of an eventually consistent Connected System, which can take a while to show an object it has just created. Nothing has been sent again, and the next import will judge it again.` After the ten minutes it reports the create as Export Pending, with `The Create export succeeded, but this import did not return the object, and the time its Connector allows for the Connected System to show it has passed. The Create will be retried on the next export.`

**A new group's members are held until an import reads them.** Where Microsoft Graph lists a group JIM created and cannot yet answer for its members ([Full and Delta Import](#full-and-delta-import)), the import confirms the group itself and holds the members JIM exported, on the same execution item that reports them as unreadable. The next import that reads the members confirms them. One that still cannot read them after the ten minutes reports them as Export Pending, and the next export sends them again; Entra ID accepts a member it already has.

### Full and Delta Import

A Full Import reads every user and group, and records where the next Delta Import starts from. A Delta Import asks Microsoft Graph what changed since then, reads each changed object again in full, and stages a removed object as deleted.

A Delta Import reads every object instead, and says why on its Activity, when:

- there is nothing to start from, as before the first Full Import, or for an Object Type selected since;
- Microsoft Graph no longer accepts where it was to start from. That happens after **seven days** without a Delta Import, so run one at least weekly;
- the selected attributes have changed since the last import, since Microsoft Graph reports changes only to what was read then.

Microsoft Graph reports a change once, and for a short while afterwards it can still answer a read of the object with the values from before the change. So a Delta Import compares each object it reads with the change Microsoft Graph reported, including a group's members and owners and a user's manager. Where they differ, it reads the object again at the end of the run, waiting up to seventeen seconds for users and as long again for groups while the two still differ. If they still differ, it stages what it read, and the next Delta Import reads the object again whether or not Microsoft Graph reports it again. A run holds up to 200 objects this way; the worker log names the attributes that differed.

A Delta Import also reads every object that has an export awaiting confirmation, whether or not Microsoft Graph reports it ([Exports awaiting confirmation](#exports-awaiting-confirmation)). That costs one read of each such object in each Delta Import, twenty to a request, and for a group one read of its members and of its owners, until an import confirms the export or reports it. Nothing is read this way when no export awaits confirmation, and an object Microsoft Graph also reports as changed is read once.

In the same way, Microsoft Graph can list a group that was created moments ago and still answer that it does not exist when asked for its members or owners. A Full or Delta Import asks again, waiting up to seventeen seconds. If Microsoft Graph still answers so, the group is imported with that relationship (its members or its owners) reported as unreadable, and the next Delta Import reads the group again.

### Hidden membership

A Microsoft 365 group can hide its membership. Reading it needs `Member.Read.Hidden`. Without that permission, such a group's members are reported as unreadable rather than read as empty, and JIM keeps the members it already holds, so it never removes members it could not see. With it, anyone who can view the group in JIM sees its members.

### Export

Changes are written through Microsoft Graph's `$batch`, twenty requests at a time, paced to the **Maximum Writes Per Second** setting. Microsoft Graph allows each application 20 writes a second in a tenant. The Connector slows down further by itself while Microsoft Graph reports the tenant is near its limit, and waits as long as Graph asks when it throttles.

A new user is created with a long random password, which Microsoft Graph requires and nobody knows; it is never stored. Give users a password they can use with [Initial Password](../concepts/passwords.md), or sign them in another way, such as a Temporary Access Pass.

Entra ID takes a few seconds to make a new object visible everywhere, so a write that refers to one created moments before (a nested group, a new user's manager) can be refused as not found. The Connector sends such a write again after 2, 5 and 10 seconds before reporting it as a Missing Dependency, which JIM retries on the next export. If an import runs before Entra ID lists a new object and JIM sends its create again, the Connector finds the object it already made and updates it, so a group is never created twice.

A deletion deletes the object, which Entra ID keeps for 30 days in case it needs restoring. To keep a leaver's account instead, set the export Synchronisation Rule's [Deprovisioning Action](../configuration/deprovisioning.md) to **Disable**: the Connector sets `accountEnabled` to false, and JIM then disconnects the user. A group cannot be disabled, so a rule for groups deprovisions with **Delete** or **Disconnect**.

### Object Matching Rules

In simple mode, give users and groups [Object Matching Rules](../configuration/object-matching-rules.md), so JIM joins an existing object rather than creating another:

| Object Type | Match |
|-------------|-------|
| `user` | `employeeId` to Employee ID, where JIM writes it; otherwise `mailNickname` to Account Name. `userPrincipalName` only if the Metaverse holds exactly what JIM writes. |
| `group` | `mailNickname` to Account Name |

Never match on `displayName`, which is not unique; `id`, which Entra ID assigns, cannot be matched on.

A user restored after JIM staged recreating it costs one refused export; the next import and synchronisation join it back. In advanced mode, put the rule on an import Synchronisation Rule; an export rule's never joins on import.

### Passwords

The Connector takes passwords from JIM: [Initial Password](../concepts/passwords.md), Set Password and [Password Synchronisation](../concepts/password-synchronisation.md). Microsoft Graph needs two things for that: the `User-PasswordProfile.ReadWrite.All` permission, and the app registration holding the **User Administrator** directory role across the tenant. That role is privileged: it can manage every user and group and reset any password but an administrator's. Password management is therefore off unless asked for, and reading and writing users and groups never needs the role. `Register-JIMEntraIdConnector -PasswordManagement` grants the permission and assigns the role; `-PasswordManagement:$false` takes both away.

Every expiry choice JIM offers is applied as asked: a change required at the next sign-in, expiry by the tenant's policy, or a password that never expires. Some passwords cannot be set here, and the delivery stops with Entra ID's reason rather than retrying:

- An administrator's password, which needs a more privileged role than JIM should hold.
- A user synchronised from Active Directory, whose password lives there; set it through the [JIM LDAP Connector](jim-ldap-connector.md).
- A user who signs in through another identity provider.

**Check password channel**, on the Connected System's Passwords tab, confirms the permission and the role. A role assigned in the last hour can be missing from what JIM sees until its access token is renewed, so the check then says it cannot confirm the role rather than that it is missing.

### National clouds

The **Cloud** setting reaches a tenant in the US Government L4 (GCC High), US Government L5 (DoD) or China (operated by 21Vianet) cloud. A tenant is found only in its own cloud.

## :material-lan-connect: Connection Settings

### Microsoft Entra ID Tenant

| Setting | Required | Description |
|---------|----------|-------------|
| Tenant ID | Yes | The tenant's ID, a GUID, or one of its verified domain names, such as `contoso.onmicrosoft.com`. |
| Cloud | No | The cloud the tenant is in. Default `Global`. |

### Authentication

| Setting | Required | Description |
|---------|----------|-------------|
| Client ID | Yes | The app registration's Application (client) ID. |
| Authentication Method | Yes | `Certificate` (the default), `Federated Credential` or `Client Secret`. |
| Certificate | With Certificate | The certificate and its private key, as a PFX file's contents Base64-encoded. JIM stores it encrypted. It needs an RSA key of at least 2,048 bits; saving warns within 30 days of its expiry. |
| Certificate Password | No | The password protecting the PFX, if it has one. |
| Managed Identity Client ID | With Federated Credential | The client ID of the user-assigned managed identity attached to the Azure virtual machine JIM runs on. A system-assigned identity cannot be a federated credential. |
| Client Secret | With Client Secret | The secret's **Value**, not its **Secret ID**. JIM stores it encrypted. |
| Connection Timeout | No | Seconds to wait for Microsoft Graph or the token service to answer, up to 600. Default 100. |

### Rate Limiting

| Setting | Required | Description |
|---------|----------|-------------|
| Maximum Writes Per Second | No | The most writes JIM sends each second, from 1 to 20. Default 10, which leaves room for the tenant's other applications. |
| Maximum Retries | No | How many times a request that failed for a temporary reason, such as throttling, is retried, from 0 to 10. Default 5. |

Throttling never fails a run. When the waits Microsoft Graph asks for cost a real share of an import or export, at least a tenth of the run and at least ten seconds in all, the Activity completes with a warning that says how many times Graph made JIM wait and for how long. Lighter throttling is only logged. The Connector's own spacing of writes, set by **Maximum Writes Per Second**, is not counted as throttling.

## :material-shield-lock-outline: Security Considerations

- **The Connector needs internet access.** JIM must reach `login.microsoftonline.com` and `graph.microsoft.com` on HTTPS (port 443), or the hosts of the tenant's national cloud. Every other part of JIM works without internet access; this Connector cannot, since the tenant is a Microsoft cloud service.
- **Prefer a certificate or a federated credential to a client secret.** A certificate's private key never leaves JIM; a federated credential needs no secret at all.
- **Grant the least the Connected System needs.** Read permissions are enough for import only, the password permission and role only where JIM sets passwords, and the Source of Authority permissions only where you track switched objects.
- **Traffic is encrypted.** Microsoft Graph is reached over TLS 1.2 or later.
- **A proxy that inspects TLS traffic presents its own certificate.** It replaces Microsoft's certificates with ones its own certificate authority issues, which JIM does not trust until you say so. Testing the connection, a failed run and **Fetch certificate** on the Connected System's settings all show the certificate the proxy presents; trust its certificate authority with **Choose what to trust**, as for a [SCIM service provider's certificate](jim-scim-connector.md#when-a-connection-test-fails-on-the-certificate), or add it under **Admin > Certificates**. `Get-JIMConnectedSystemServerCertificate` and `Approve-JIMConnectedSystemServerCertificate` do the same from PowerShell.

### Outbound proxy {#outbound-proxy}

Where JIM reaches the internet through a proxy, set `HTTPS_PROXY`, and `NO_PROXY` for the hosts JIM reaches directly, in `.env` on Docker or `jim-config.yaml` on Podman, as the [Configuration Reference](../administration/configuration.md#outbound-proxy) describes; the installer asks for both. JIM reads a server's certificate through the same proxy, so behind a TLS-inspecting proxy the certificate you are shown is the proxy's.

## :material-wrench-outline: Troubleshooting

| What you see | What to do |
|--------------|------------|
| Saving the settings names a missing permission | Add it under the app registration's **API permissions**, as an application permission, and grant admin consent. |
| Saving the settings, or a run, shows a certificate JIM does not trust | A proxy is inspecting TLS traffic. Check its SHA-256 fingerprint against the one for the proxy's certificate authority, then trust it with **Choose what to trust**. See [Security Considerations](#security-considerations). |
| `AADSTS7000215` | The **Client Secret** is not valid: supply the secret's **Value**, not its **Secret ID**. |
| `AADSTS700027` | The certificate is not on the app registration: upload its public part under **Certificates & secrets**. Entra ID takes several minutes to apply a certificate uploaded moments ago, and can accept it and then refuse it again in that time, so JIM asks again before reporting this: for up to ten minutes during an import or export, and for about half a minute when testing the connection. Each wait is logged as a warning. If the refusal persists after that, try again a few minutes later before changing anything. |
| `AADSTS700213`, `AADSTS70021` | No federated credential matches the managed identity: add one for the identity in **Managed Identity Client ID**. |
| A Delta Import read every object | Its Activity says why; see [Full and Delta Import](#full-and-delta-import). |
| A group created in Entra ID moments ago is imported with an error saying its members or owners could not be read (HTTP 404) | Microsoft Graph had listed the group before every part of it could be read. Run a Delta Import, which reads the group again. See [Full and Delta Import](#full-and-delta-import). |
| A change made in Entra ID moments ago is not in JIM after a Delta Import | Microsoft Graph was still answering with the object's old values. Run another Delta Import, which reads the object again. See [Full and Delta Import](#full-and-delta-import). |
| An export refused because the object is synchronised from Active Directory | Scope the export Synchronisation Rule on the Metaverse Attribute that holds `sourceOfAuthority`, or write the attribute in Active Directory. See [Source of Authority](#source-of-authority). |
| An object switched back to Active Directory still reads as `cloud` | Microsoft's directory synchronisation has not taken it over yet, and until it does Entra ID manages the object. See [Source of Authority](#source-of-authority). |

## :material-book-open-variant-outline: Related

- [Microsoft Entra ID Connector setup](../powershell/entra-id-connector.md): `Register-JIMEntraIdConnector`.
- [Passwords](../concepts/passwords.md) and [Password Synchronisation](../concepts/password-synchronisation.md).
- [Connected Systems](../configuration/connected-systems.md).
