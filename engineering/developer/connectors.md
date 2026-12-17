# Writing Connectors

JIM runs only the Connectors built into it: `ConnectorFactory` (`src/JIM.Connectors/ConnectorFactory.cs`) creates each built-in Connector by name and refuses any other, and `SeedingServer.BuiltInConnectors()` registers them. A new Connector is therefore written inside JIM's own source, beside the LDAP, File, SCIM 2.0 Client, SCIM 2.0 Service Provider and SQL Connectors, and added to both.

> [!NOTE]
> The guidance below on respecting scope, classifying Object Types and reporting progress and errors is complete; the guide to the capability interfaces and registration is still to be written.

<!-- TODO: Guide for implementing custom connectors: IConnector interface, capability interfaces (IConnectorImportUsingCalls, IConnectorExportUsingCalls), ConnectorCapabilities, registration, and packaging -->

## Naming your Connector

Every Connector declares an `Identifier` on `IConnector` beside its `Name`: lower case, a publisher then a name, separated by full stops (`jim.ldap`, `jim.scim.client`, `jim.entraid`). The built-in Connectors' identifiers are constants in `ConnectorConstants`, and `ConnectorIdentifierTests` checks every Connector's against that pattern and against each other's.

- **Never change an identifier once the Connector has shipped.** It names the Connector's message catalogue, `connector:<identifier>/Messages`, and every record the Connector writes stores that name; a changed identifier leaves those records readable in their stored English only. The `Name` is free to change.
- **The catalogue is yours.** A built-in Connector's is a resource file of its own under `src/JIM.Connectors/Resources/` (`LdapConnectorMessages.resx` for `jim.ldap`), listed in `BuiltInConnectorCatalogues`; write a message in it with `JimMessage.Create(BuiltInConnectorCatalogues.Ldap, nameof(LdapConnectorMessages.SomeKey), ...)`. The design is `engineering/plans/done/CONNECTOR_MESSAGE_CATALOGUES.md`, and how to write what goes in it is [Writing what your Connector says](#writing-what-your-connector-says).
- **What you declare reads from it too.** Your description, every setting's label, description and choices, setting groups, and the steps you declare are looked up in your catalogue by conventional key (`Connector_Description`, `Setting_<Setting>_Label`, `Phase_<StepKey>` and the rest, listed in `engineering/LOCALISATION.md`), with French and German beside the English. The English must match what the Connector declares; `ConnectorSettingDisplayTests` and `RunPhaseDisplayTests` fail the build for one that is missing or differs.

## Respecting the scope an administrator manages

Implement `IConnectorManagedScope` when your Connected System has a containment model your Connector understands. JIM calls `SetManagedScope` before an export, passing the external identifiers of the containers the administrator has selected, and your Connector refuses to write anything outside their subtrees.

Whether a given identifier sits within a container is your Connector's knowledge, not the framework's: JIM does not know that an LDAP Distinguished Name is hierarchical, or how your system spells containment.

Two rules matter:

- **An unstated scope permits everything.** JIM does not call `SetManagedScope` at all when a Connected System has no container selections, so treat an empty or never-set scope as "no restriction", never as "nothing allowed".
- **A container you create during a run is in scope.** If your Connector provisions containers on demand, objects written into one it has just created must be permitted; JIM selects those containers as soon as the run finishes.

Refuse per object rather than aborting the run, so one misdirected object does not stop the rest, and say in the error where the object would have gone and what an administrator should change.

### Answering where an object sits

Implement `IConnectorContainment` alongside it. `IsWithinContainer` answers whether one of your objects is at or beneath one of your containers, and JIM uses it to tell an administrator what deselecting a container would cost before they save it: how many objects would leave import scope, how many of those would disconnect from their Metaverse Object, and how many Metaverse Objects that would put on course for deletion.

- **Use the same rule your import builds its search scope from, and your export guard enforces.** Copies of containment would let a preview state a count your Connector then contradicts, which is worse than not answering at all.
- **The container is passed whole, not just its identifier, because its scope is part of the question.** A container the administrator has narrowed to one level covers only what sits directly within it and does not cover its own entry; treating it as a subtree would report objects as managed that no import will ever return.
- **Never throw, and never open a connection.** JIM asks this about data it already holds, sometimes for a Connected System that is currently unreachable. Answer `false` for an empty or unparseable identifier: that under-counts a preview and refuses a write, which are the safe failures.
- **Not implementing it is a valid answer.** A Connector with containers that cannot express containment gets a preview that says so, rather than one reporting a zero an administrator would read as "this change is safe".

## Classifying the Object Types you discover

A Connected System's schema usually contains more than an administrator wants to manage, and the Connector is the only thing that can tell the difference. Say so during schema discovery by attaching **classification tags** to each `ConnectorSchemaObjectType`.

Tags are open key/value pairs rather than an enum, so a Connector can express something JIM does not model without a schema change. The well-known keys and values JIM itself consumes are in `ObjectTypeTags` (`JIM.Models.Staging`):

| Key | Values | What it says |
|-----|--------|--------------|
| `class-kind` | `structural`, `auxiliary`, `abstract` | What kind of class this is in the Connected System's own schema model. |
| `visibility` | `internal` | The Connected System uses this Object Type for its own configuration or operation. The Schema tab hides these by default, and `Get-JIMConnectedSystemObjectType` omits them unless `-IncludeInternal` is passed. |
| `superior-class` | A class name, once per class | A class this Object Type inherits from, for every class up the chain and not only the nearest. The LDAP Connector uses it to resolve an entry carrying two selected classes to the more specific one (a `computer` rather than the `user` it inherits from), whatever order the directory lists them in. |

```csharp
var objectType = new ConnectorSchemaObjectType(name);
objectType.Tags.Add(new ConnectorSchemaObjectTypeTag(
    ObjectTypeTags.Keys.ClassKind, ObjectTypeTags.Values.ClassKindStructural));
```

Four rules matter:

- **Say nothing rather than guess.** An Object Type carrying no tags is *unclassified*, and every consumer treats that as "show it, do not group it". Where your Connected System has no equivalent of a classification, leave it unset; a wrong tag is worse than no tag, because `visibility = internal` hides something an administrator may need.
- **Tags are Connector-owned and replaced on refresh.** JIM overwrites an Object Type's tags with whatever you report on each schema refresh, so a classification that changes at the Connected System is reflected rather than accumulated. Do not expect a tag you stopped reporting to persist.
- **Classify from something stable, not from a name.** The LDAP Connector decides `visibility` from the class's OID arc, because an arc is assigned to an enterprise by IANA and does not change, whereas matching `olc*` or `audit*` by name would hide a customer's own class that happens to be spelled similarly. Prefer whatever your system's equivalent of a durable identifier is.
- **Only report what is true of the system, not what is convenient for the UI.** Tags describe the Connected System's schema. Which of them a screen chooses to act on is JIM's decision, not yours.

You may add keys of your own alongside JIM's. They are persisted and returned on the REST API's Object Type representation, so an automation author can act on them even where JIM's own surfaces do not.

## Attributes your Connector defines

Sometimes a Connector needs a value the Connected System does not hold as an attribute of its own: a capability the Connector carries out by other means. Declare it as a **Connector-defined Attribute** (#2756): a `ConnectorSchemaAttribute` with `IsConnectorDefined = true`, added to the Object Type it applies to during schema discovery. The LDAP Connector's Exchange attributes are the worked example (`LdapExchangeAttributes`): Exchange Alias, for instance, is derived on import from what Exchange stamped, and turned into an Exchange cmdlet on export, never written to the directory as it stands.

JIM marks these attributes in the portal (a **Connector-defined** chip, with a tooltip naming your Connector and giving the attribute's `Description`) and returns `isConnectorDefined` on the REST API, so give every one a description an administrator can act on.

Three rules apply:

- **Name it as the capability followed by the property, in Title Case words:** "Exchange Alias", "Exchange Primary SMTP Address". Where the Connected System's own naming grammar allows, choose names it cannot produce: no LDAP attribute name can contain a space, so the LDAP Connector's names can never collide with a directory attribute. A CSV header or a quoted SQL column can contain spaces, so there the capability prefix is what keeps the names apart.
- **A name collision is refused.** A schema refresh that reports a Connector-defined Attribute with the same name (ignoring case) as one of the system's own attributes on the same Object Type fails, naming your Connector, and changes nothing. Detect the clash in your own code and rename, rather than relying on the guard.
- **Declare the attribute it is realised through, where there is one.** Set `SourceAttributeName` to the Connected System attribute, on the same Object Type, that your Connector writes when it acts on the Connector-defined one (Exchange Alias declares `mailNickname`). An export Synchronisation Rule that flows both, from different sources, then gets a warning on saving, because each export may overwrite the other's value. JIM's check reads only this declaration; it knows nothing about your Connector. Leave it null where the attribute has no single counterpart.

Both flags are Connector-owned: a schema refresh restates them, so stop reporting one and it is cleared.

## Saying whether an External ID is unique across Object Types

JIM recognises a Connected System Object by its External ID within one Object Type. Set `ExternalIdsUniqueAcrossObjectTypes` on your Connector (an `IConnectorCapabilities` member, `false` unless you override it) to `true` only when an External ID value names one object across **every** Object Type of the Connected System: the LDAP Connector does, because a directory never reuses an objectGUID, entryUUID or nsUniqueId, whatever class an entry carries.

With it set, an object that arrives under one Object Type with an External ID JIM holds under another is recognised as the same object changing type. The import refuses the change by default, records an Object Type Changed error, and keeps the object JIM holds, unless the Full Import's Run Profile allows Object Type changes (see [When an object changes Object Type](../../docs/configuration/connected-system-schema.md#when-an-object-changes-object-type)). It also lets a deletion you report under one Object Type reach the object JIM holds under another.

- **Leave it unset when values can repeat across your Object Types.** A SQL view shares its table's keys, and two tables' identity columns overlap, so the SQL Connector leaves it unset: the same value under two Object Types is two objects there, and declaring otherwise would refuse the second object of each such pair as a type change.
- **Declare it because it is true of the system, not because your Object Types happen not to overlap today.** If your system never moves an object between types, there is nothing for the guard to catch, and an unset flag costs nothing.

## Saying that your Connected System is eventually consistent

An import confirms an export: a change the import does not show is reported on the object's execution item (Export Not Confirmed), warns on the Activity on every import that misses it, and is sent again once, at the next export (#2119, #3247). That is right for a system that answers a read with what was last written to it. It is wrong for one that can answer a read from before a write it has already accepted, where the change was only early: the resend is a redundant write, and the warning teaches an administrator to ignore it.

Implement `IConnectorExportSettling` (`JIM.Models.Interfaces`) on such a Connector and return the time your system can take to show a write from `ExportSettlingWindow` (#3210). The Microsoft Entra ID Connector returns ten minutes. No other built-in Connector implements it.

| While a change's `LastExportedAt` is inside the window, measured back from the moment the import began reading | After it |
|---|---|
| A change the import does not show is held: it stays `ExportedPendingConfirmation`, its Pending Export keeps its status, and nothing is sent again | The change is reported and sent again, as for any other Connector |
| The object's execution item carries the outcome `ExportAwaitingConfirmation` and an information statement (`InformationMessage`), with no error type, so the Activity does not complete with a warning | The item carries the `ExportNotConfirmed` error, and the Activity completes with a warning |

- **A change the import shows is confirmed at once, inside the window or outside it.** The window only delays the verdict on a change that is not shown.
- **Declare the time your system needs, not a comfortable margin.** A value your system stores differently from what JIM sent is a real mismatch, and it is reported one window later than it would be without the declaration.
- **It is not a capability flag, and it is shown as a capability.** Null, zero or a negative value means no window. JIM reads the window from the Connector instance when an import starts, and again when a synchronisation builds its export evaluation cache (`ConnectedSystemServer.GetExportSettlingWindows`). It is also stored on the Connector Definition (`ConnectorDefinition.ExportSettlingWindow`, #3217), for people to read: the Connector's page shows it in the Export group of capabilities (**Eventually consistent: exports settle within 10 minutes**, or **Eventually consistent** unticked where there is none), the REST API and `Get-JIMConnectorDefinition` return it as `ExportSettlingWindow`, and a configuration snapshot records it beside the capability flags. The synchronisation never reads the stored copy.
- **Declaring it is the only step.** `ConnectorCapabilityMirror` copies the window onto the Connector Definition with the flags it reflects from `IConnectorCapabilities`, and `SeedingServer.ApplyConnectorDeclarations` runs it for every built-in Connector at each startup. A Connector that gains, changes or drops a window therefore shows the change after the next start, recorded in the Connector Definition's change history, with no migration that names a duration.
- **A create your system does not list yet is held the same way.** Where an import that read every object does not list an object whose create was last sent inside the window, the create is not marked for retry, and an execution item for the object carries the same outcome and its own statement. After the window it is reported and sent again, so make your create safe to repeat.
- **Every import judges every change it holds, whether or not it returns the object (#3224).** At its start, an import of a Connected System whose Connector declares a window reads which objects have a change in `ExportedPendingConfirmation` (`ISyncRepository.GetExportAwaitingConfirmationSummariesAsync`: one query; every import makes it for changes already found not confirmed, and only with a window does it include these). A Full Import does not skip those objects by their content hash, so the same earlier answer is compared and reconciled again. A change on an object the import did not return is judged from what JIM holds (`SyncEngine.JudgeChangesAwaitingConfirmationNotReconciled`): held and stated inside the window, marked `ExportedNotConfirmed` and reported after it, and never confirmed, because what JIM holds for the object is what the export wrote there. A create is judged whole the same way, with statements that do not claim the import read every object (`ExportedCreateNotReturnedAwaitingConfirmation`, `ExportedCreateNotReturnedNotConfirmed`).
- **Let JIM hand you the objects to read, if you can read one object.** A Delta Import returns what your system reports as changed, and a system that reports a change once never brings the object back when it then reads as it did before. Implement `IConnectorObjectsToReadAgain` as well: before each Delta Import opens its connection, JIM calls `SetObjectsToReadAgain` with the External IDs of the objects that have an export awaiting confirmation, by Object Type name (an empty map when there are none). Read each as it stands and return it among the run's objects; leave out one you cannot find, without failing the run or staging a deletion; read once an object your system also reports. The export is then judged from a real read, and can be confirmed by a Delta Import. The cost is one read of each named object per Delta Import until its export is confirmed or reported. Without the interface, such a change is still held and then reported, but only an import that returns the object can confirm it. JIM asks this only of a Connector that also declares a window; one that declares none is not handed objects to read (#3247).
- **Without the interface, a create a Delta Import does not return is sent again unread.** After the window it is marked for retry and goes out as a Create, though the object may exist and simply not have been reported. Implement `IConnectorObjectsToReadAgain`, or make a repeated create find and update the object it made earlier, as the Microsoft Entra ID Connector does with the id the first create returned; a create that makes a second object when sent twice must not be paired with a window and no way to read one object again.
- **A change to an attribute the import could not read is not confirmed, by any Connector (#3247).** Where the import object names an attribute in `AttributeValueErrors`, JIM leaves that attribute as it held it, which after an export is the exported value. Reconciliation does not take that for confirmation: the change is held (inside a window) or reported and sent again, like any other the import does not show.

A Connector that declares no window gets the same verdicts without the hold, from these imports: every Full Import compares every object an export wrote to (the export clears its content hash, #3247), and a Delta Import judges the objects it returns and nothing else, so a write your system accepted and lost, and so never reports, is judged by the next Full Import. Once an import has found a change not confirmed, every import after it reports it again, whether or not it returns the object, until one shows it; the Pending Export counts those imports (`NotConfirmedCount`, #3247).

## Describing your import watermark

Whatever your Connector returns as persisted connector data is stored on the Connected System and recorded on every import's Activity, before and after the run. JIM never reads it, so the Activity page cannot say what it means unless you do, and a Connector Space clear cannot remove the watermark unless you say which part it is. Implement `IConnectorImportWatermark` if your Connector keeps a Delta Import watermark there (a Connector with Partitions keeps one per Partition instead; see [Keeping a watermark per Partition](#keeping-a-watermark-per-partition)): `DescribeImportWatermark` parses one recorded value and returns an `ImportWatermarkDescription`, its `Kind` (what the watermark counts in, phrased to follow a value: `access log`, `change sequence`) and one `ImportWatermarkPoint` per position you keep, each a `Number`, a UTC `Time` or a `Text`. `RemoveImportWatermark` returns the persisted data without the watermark, or null when nothing else is left; JIM calls it when the Connector Space is cleared and writes the result in the clear's own transaction, so the next Delta Import reads every object (#2724). Persisted data JIM keeps through a clear must therefore hold no Delta Import position: the LDAP Connector's record of the directory (its pinned domain controller among it) survives a clear untouched, which is correct only because its watermarks are per Partition. `ConnectorImportWatermarkTests.EveryBuiltInConnectorSupportingDeltaImport_KeepsItsWatermarkWhereAConnectorSpaceClearRemovesIt` fails for a built-in Connector that supports Delta Import and implements neither interface.

- **Describe only the watermark.** Persisted data can carry more; leave the rest to `IConnectorDetectedCapabilities`, as the LDAP Connector does with the detected view of the directory it keeps there.
- **Give each position its own point, with a `Scope`, when you keep more than one.** The SQL Connector keeps one per Object Type and related table; one value standing for all of them would misstate what the next Delta Import reads.
- **A date you only compare against its own column is `Text`, not `Time`.** `Time` is shown in the reader's local time, which is right only for a real point in time.
- **Never throw.** It runs while a page or an API response is being built; return null for anything you cannot read, including values recorded before your Connector kept a watermark. Cover each shape in `ConnectorImportWatermarkTests` (JIM.Worker.Tests), whose shared case checks null, empty and unreadable data for every built-in Connector listed in it.

## Keeping a watermark per Partition

A Connector whose Connected System has Partitions, and whose Run Profiles can each target one, must not keep its Delta Import watermark in persisted connector data. That value belongs to the whole Connected System, so an import of one Partition would move the starting point of every other past changes their own Delta Imports have not read yet: they would skip them for good, and JIM would report success. Implement `IConnectorPartitionWatermarks` (`JIM.Models.Interfaces`) instead. JIM then keeps one opaque value per Partition, hands each run the values of the Partitions it targets, and records what the run reached. The LDAP Connector is the worked example.

| Member | What it does |
|--------|--------------|
| `IConnectorPartitionWatermarks.SetPartitionWatermarks` | JIM hands over the watermark it holds for every Partition the run targets, by Partition id, null where it holds none. Called once per run, before `OpenImportConnection`, and only for a Connector that imports using calls (`IConnectorImportUsingCalls`). |
| `IConnectorPartitionWatermarks.DescribePartitionWatermark` | Describes one recorded value for the Activity page, the REST API and PowerShell, by the rules for `DescribeImportWatermark` above. JIM scopes each point you return to the Partition's name; a `Scope` you set yourself is nested under it. |
| `ConnectedSystemImportResult.PartitionWatermarks` | What the run reached for each Partition it read, by Partition id. |

What JIM hands you:

- **Every target Partition is a key, and nothing else is.** A null value means read that Partition in full: it has never been imported, or its watermark was cleared (the Connector Space was cleared, or the Partition deselected). The map is empty when the run targets no Partition; read nothing then rather than claim a complete read of nothing, as the LDAP Connector does, with a warning saying why.
- **The map is fixed for the run.** Every page is handed the same values, so whatever you build from them on the first page stays valid on the next: the LDAP Connector's accesslog search names each Partition's watermark in its filter, and its paging cookie is valid only for that filter. Decide whether to read changes or every object from the map alone, not from anything a page reads, so every page decides alike.

What you return in `PartitionWatermarks`:

- **A value records it, null clears it, and a Partition left out keeps what it has.** A cleared Partition's next Delta Import reads every object in it. A value equal to the one you were handed is still recorded, which refreshes when JIM says the Partition was last read.
- **JIM takes the map from the first page that carries one** and ignores the maps of later pages, as it does `PersistedConnectorData`. Take the watermarks on the first page, before you read anything, so that a change made while the run reads is read again by the next run rather than missed.
- **Every page's map is checked before that page's objects are processed.** Each key must be one of the Partitions JIM handed you; any other fails the run as a fault in the Connector, before anything is staged, because recording it would move a Partition this run did not read past changes no import of it has read. A Connector that does not implement the interface must leave the property null: any map from it, even an empty one, fails the run the same way.

When JIM records it:

- **Only at the end of a run that staged everything it read**, in one write with the Connected System's persisted connector data. Nothing is recorded when the run fails or is cancelled, when a Delta Import withholds the deletes you reported (the Run Profile's deletion limits), when a Delta Import that read every object does not finish deletion detection, or when `CloseImportConnection` returns data. A run that records also removes the watermarks of Partitions that are no longer selected; deselecting a Partition and clearing the Connector Space remove them too.

Reading in full, and refusing:

- **`CompleteRead` covers every Partition the run targets, and is the whole answer.** A run cannot say it read some Partitions in full and others by their changes: deletion detection is scoped to the Run Profile's Partition, or to the whole Connected System, never to a subset of the Partitions a run targets (detecting deletions in only the Partitions a run read in full is [#2739](https://github.com/TetronIO/JIM/issues/2739)). So when any target Partition has no usable watermark, read every target Partition in full, set `CompleteRead` on every page, say so with `WarningMessage` (and `WarningErrorType = ActivityRunProfileExecutionItemErrorType.DeltaImportFallbackToFullImport`) naming the Partitions that had none, and return a watermark for every Partition you read, so the next Delta Import reads changes.
- **Refuse rather than read from a watermark that no longer applies**, naming the Partitions that hold it and asking for a Full Import that reads them: a Full Import of another Partition does not re-establish this one's baseline. Check every distinct watermark before refusing, so one run names every Partition to repair (`LdapConnectorImport.VerifyEveryWatermark`).

Keep `PersistedConnectorData` for anything else you need between runs: the LDAP Connector keeps its record of the directory there (its type, capabilities and pinned domain controller), with no watermark in it.

The processor's side of the contract is covered by `ImportPartitionWatermarkTests`, driving `PartitionWatermarkTestConnector` (`test/JIM.Worker.Tests/Workflows/`). Cover your Connector's side with a scripted directory holding two Partitions with different watermarks, showing that a Delta Import of one leaves the other's change for the other's Delta Import to read; `LdapConnectorImportPartitionWatermarkTests` is the pattern.

## Reading Object Types in reference order

A Connector that reads its Object Types one search at a time can implement `IConnectorObjectTypeReadOrder` (`JIM.Models.Interfaces`) to read them in the order a Full Synchronisation pages them (#2492): each type after the types its mapped reference attributes point at, so the people a group's members name have usually been read before the group. JIM computes the order with `SyncObjectTypeOrdering`, from the schema's declared reference targets or, where the schema declares none (LDAP's `member` and `manager`), from the types the values JIM already holds point at, and hands it over once per Full Import, before `OpenImportConnection`. It is a list of groups of Object Type ids in reading order: the types of a group reference one another and may be read together, and a group should not start until every group before it has been read. A selected type the order does not name is still read, after the rest. The order is about speed, never correctness: JIM resolves a reference whichever page its target arrives on, so a Connector that ignores it imports the same result.

The LDAP Connector is the worked example: for a directory whose paging cookies are scoped to the connection, it reads each Container and Object Type on a connection of its own, a group's searches starting once the group before has been read (`LdapFullReadCursor`). `ImportObjectTypeReadOrderTests` (`test/JIM.Worker.Tests/Workflows/`) covers what JIM hands over.

## Saying which Partition an object is in

A Connector whose Connected System has Partitions must also say which Partition each of its objects is in, by implementing `IConnectorPartitionPlacement` (`JIM.Models.Interfaces`). Every reader scoped to a Partition selects Connected System Objects by the Partition JIM recorded for them: a Partition-scoped run's deletion detection, the base of its deletion limits, its retry of an exported Create no import confirmed, its retirement of an object whose Object Type changed, its content-hash skip, and `Get-JIMConnectedSystemObject -Count -PartitionId`. An object recorded against the wrong Partition, or none, is invisible to all of them, so its deletion in the Connected System goes unnoticed by every Partition-scoped run ([#2723](https://github.com/TetronIO/JIM/issues/2723)). `ConnectorPartitionPlacementConformanceTests` (JIM.Worker.Tests) fails for any Connector whose `SupportsPartitions` is true without it. The LDAP Connector is the worked example (`LdapPartitionPlacer`).

| Member | What it does |
|--------|--------------|
| `IConnectorPartitionPlacement.PreparePartitionPlacement` | Returns an `IConnectorPartitionPlacer` over the Partitions it is given. JIM calls it once per run, twice where some Partitions are deselected (once over the selected Partitions, once over them all), and places every object the run reads with what it returns, so parse whatever you need from a Partition (the LDAP Connector parses its distinguished name) here, once, not once per object. The collection may be empty; the placer then places nothing. A Partition whose identifier cannot be read holds nothing: do not throw. |
| `IConnectorPartitionPlacer.GetPartition` | The Partition, of those the placer was prepared with, that an object is in; where Partitions nest (a directory hosting one suffix beneath another), the most specific. Null when the object is in none of them, or its identifier is empty or cannot be read. **Must not throw**: an object JIM cannot place keeps the Partition it already holds, which is better than a failed run. |

What JIM passes:

- **The object's Secondary External ID, else its External ID**, as an import reads it: for the LDAP Connector, the distinguished name. JIM places every object a run might create or update from, so never a delete, and never an object you reported you could not read (an object-level import error); one with an unreadable attribute value is still placed. Make sure every such object carries its identifier: the LDAP Connector synthesises `distinguishedName` where the directory does not return it.
- **After an export creates or renames an object**, the Secondary External ID the export reported (`ConnectedSystemExportResult.SecondaryExternalId`), else the one JIM holds, else the External ID, reported then held, so a provisioned object is placed before any import confirms it. The Partition is written once the export's result is recorded and never fails the export: one JIM could not record is reported as a warning on the export Activity, and the next import that reads the object records it.

Rules for the answer:

- **Use the one rule your Connector attributes anything to a Partition by.** The LDAP Connector judges which Partition's Delta Import watermark covers a change ([Keeping a watermark per Partition](#keeping-a-watermark-per-partition)) with `LdapConnectorUtilities.PartitionForDn`, which delegates to `LdapPartitionPlacer`; two copies of the rule would let a change and the object it changes be attributed to different Partitions.
- **Compare identifiers as your Connected System compares them.** The LDAP placer matches a Partition's distinguished name against the object's last RDNs, RDN by RDN, case-insensitively and with values unescaped; a raw string suffix would put `uid=pat,adc=corp,dc=local`, or a leaf RDN holding an escaped comma, in `dc=corp,dc=local`.
- **Say where the object is, not which Partition to prefer.** Preference is JIM's policy, below; your placer answers the most specific Partition, of those it was prepared with, that holds the object.

The policy JIM applies (`ConnectedSystemPartitionPlacement`, JIM.Models):

- **The most specific selected Partition holding the object, then the most specific of any.** An object in a deselected Partition nested beneath a selected one is recorded against the selected one: that is the Partition a Run Profile reads, and so the only one whose Full Import can notice the object has gone. An object no selected Partition holds is still recorded truthfully, against the deselected Partition it is in.
- **No answer keeps the Partition JIM holds for the object; where it holds none, the Run Profile's.** So a new object the placer cannot place takes the Run Profile's Partition (none, for a Run Profile that targets no Partition), and nothing is ever cleared. The run counts the objects it placed in no Partition and logs one warning for them in its placement summary, since it usually means a Partition is missing from the Connected System (its hierarchy needs retrieving).
- **Every read restamps.** Each import that reads an object records the Partition again when it differs from the stored one, with no execution item and no backfill migration; a Partition-only change is counted in the run's placement summary line. The content-hash skip requires the stored Partition to equal the one the run would record, so an object whose Partition would change is not skipped.
- **A Connected System with no Partitions has no placement**, since placing among none would only count every object as placed nowhere.

A Connector that does not implement the capability keeps the behaviour from before it existed: each object it creates is recorded against the Partition of the Run Profile that read it (none for an unscoped Run Profile), and a Partition-scoped run that reads it again fills in a missing one. Partition-scoped runs then miss the deletion of every object an unscoped run created and no scoped run has read since, which is why a Connector with Partitions must implement it.

Cover your placer with the cases `LdapConnectorPartitionPlacementTests` covers: one Partition; nested Partitions return the most specific; outside every Partition and an unreadable identifier return null; a look-alike identifier is not placed in a Partition it only resembles. The policy is covered by `ConnectedSystemPartitionPlacementTests` (JIM.Models.Tests) and the processor's side by `ImportPartitionPlacementTests`, driving `PartitionPlacementTestConnector` (`test/JIM.Worker.Tests/Workflows/`).

## Describing what your source contains

Implement `IConnectorCatalogue` when an administrator configures your Connected System by naming things in its source (tables, views, columns) that your Connector can list. JIM uses it to offer those names to choose from instead of making the administrator know and type each one, and to suggest anchors and references from the source's own keys. It is read-only: nothing it returns changes a setting, and the setting changes only by the administrator's own edit.

| Member | What JIM asks |
|--------|---------------|
| `Catalogue` | Which setting the catalogue helps write, as a `ConnectorCatalogueDeclaration` naming it. A property of the Connector rather than of any Connected System, so JIM can read it before anything is configured. |
| `GetCatalogueObjectsAsync` | Every table and view the configured account can see, as narrow `ConnectorCatalogueObject` rows (schema, name, kind). Called once per editing session and searched in memory, so keep it to one query; detail comes later, per object. |
| `GetCatalogueObjectAsync` | One object's columns, primary key in key order, and foreign keys, as a `ConnectorCatalogueObjectDetail`. Return null where the account cannot see an object of that name. |
| `DescribeStatementAsync` | The columns a query would return, learnt without reading a row (the SQL Connector uses `CommandBehavior.SchemaOnly`). |

- **Read with the settings you are handed, not the saved ones.** The portal passes the settings as they stand on screen, so an administrator can browse the source while filling in the connection settings, before saving them. REST and PowerShell pass the saved settings.
- **Throw `ArgumentException` for a request the administrator can correct** (a name in more than one schema with no schema given, a statement that is not a single query), with a message that says what to change. Anything else you throw (the source is unreachable, the credentials are refused) is shown as the reason the catalogue cannot be read, beside a Retry, and the administrator types names instead; configuration stays editable either way. Let cancellation propagate.
- **Validate a statement before running it, by the same rule your parser applies to it.** The SQL Connector's `DescribeStatementAsync` and its Object Types parser share `CheckSelectStatement`, so the catalogue can never accept a statement that saving would then refuse.
- **The declaration is what places the editor.** The settings tab renders its catalogue-driven editor for the setting `Catalogue` names, and nothing there knows which Connector it is. That editor today edits the SQL Connector's Object Types document, though: a second Connector whose document has another shape needs an editor of its own, chosen by the same declaration, before it can use this.
- **The vocabulary is database-shaped on purpose.** Do not stretch it to describe a directory or a file; a Connector with a different kind of source needs a different interface.

REST serves the same three reads at `/api/v1/synchronisation/connected-systems/{connectedSystemId}/catalogue`, `/api/v1/synchronisation/connected-systems/{connectedSystemId}/catalogue/object` and `/api/v1/synchronisation/connected-systems/{connectedSystemId}/catalogue/statement`, and PowerShell as `Get-JIMConnectedSystemCatalogue`; implementing the interface makes all three surfaces work for your Connector with nothing else to add.

## Reporting progress and errors

A Connector is the only thing that knows what is happening inside a Connected System. JIM can count the objects you hand back and time how long you took, but everything else (which container you are reading, why one object could not be exported, that a Delta Import quietly became a Full Import) is invisible unless you report it.

Administrators see all of it in one place: the [Activity](../../docs/configuration/activities.md) for the Run Profile execution. Choose a channel by **when** the administrator needs to know and **how serious** it is.

| Channel | Use it for | Where it surfaces |
|---------|-----------|-------------------|
| `ValidateSettingValues` | Bad or incomplete configuration, before any run happens | Inline in the portal when settings are saved or tested |
| `IConnectorPhases` | Declaring the steps your work goes through, before it starts | The Activity's step list, so an administrator sees what is still to come |
| `IConnectorProgress` | Moving between those steps, and narrating one while it runs | The Activity's stepper and message |
| `ConnectedSystemExportResult.Failed(...)` | One Pending Export failed; the rest are fine | One Run Profile Execution Item per failed object |
| `ConnectedSystemImportObject.ErrorType` | One imported object has a problem; the rest are fine | One Run Profile Execution Item per flagged object |
| `IConnectorProgress.ReportWarningAsync` | The run (import or export) succeeded but the administrator should know something, noticed anywhere in your call | A warning on the Activity |
| `IConnectorProgress.ReportThrottlingAsync` | The Connected System made you wait (raw counts; JIM decides) | A warning on the Activity, when the waits cost a real share of the run |
| `ConnectedSystemImportResult.WarningMessage` | The same, for an import page, set on the result | A warning on the Activity |
| Throwing an exception | The run cannot produce trustworthy data | The Activity fails, carrying your message |
| The supplied `ILogger` | Diagnostics for whoever reads the logs | JIM's log output, never the portal |

### Validating settings

`IConnectorSettings.ValidateSettingValues` runs when an administrator saves or tests a Connected System's settings. Return one `ConnectorSettingValueValidationResult` per problem, built with `ConnectorSettingValueValidationResult.Failure(settingValue, message)` from a message in your catalogue, that says what is wrong **and how to fix it**. Attach the offending `SettingValue` where the problem belongs to one setting, and leave it null where the problem is a combination of settings.

This is the cheapest feedback in the whole system: it costs the administrator seconds at configuration time instead of a failed run later. Validate as much as you reasonably can here, including a live connection attempt if your Connected System supports one.

### Declaring the steps of your work

A Connector owns work JIM cannot see inside: loading a file before merging changes into it, asking a directory what has changed, fetching page after page from a container. Left undeclared, that time reads as one long unexplained pause in the middle of a run.

Implement `IConnectorPhases` to say up-front what your work goes through. JIM reads it once, before the run starts, and shows your steps inside the JIM step that calls you:

```csharp
public IReadOnlyList<ConnectorPhase> GetPhases(ConnectedSystem connectedSystem, ConnectedSystemRunProfile runProfile)
{
    return runProfile.RunType switch
    {
        ConnectedSystemRunType.Export =>
        [
            new ConnectorPhase("load-existing-file", "Loading existing export file"),
            new ConnectorPhase("merge", "Merging changes into file"),
            new ConnectorPhase("write", "Writing the output file")
        ],
        ConnectedSystemRunType.FullImport or ConnectedSystemRunType.DeltaImport =>
        [
            new ConnectorPhase("read", "Reading the file")
        ],
        _ => []
    };
}
```

Declaring up-front is what makes the steps you have not reached yet visible; steps discovered as they happen can only ever show where you are, never how much is left.

Rules worth following:

- **Declare the steps you can perform, in the order they would occur.**<br /> A step this run turns out not to need is recorded as skipped, not left looking like work still to come, so there is no need to predict the run exactly.
- **A step is a phase of work, not a progress tick.**<br /> JIM's File Connector declares one step for an import, because reading and parsing are one pass over the file; declaring "read" then "parse" would be a fiction. Its export declares three, because loading, merging and writing genuinely happen in turn.
- **Keys are internal and permanent; names are what people read.**<br /> Keys are stored against historic Activities, so renaming one orphans the runs that used it. Improve the name instead.
- **Return an empty list for run types you do not act in.**<br /> Synchronisation never calls a Connector, so a step declared there could never be entered.
- **Keep it cheap and deterministic.**<br /> It is called before the run, so no calls to the Connected System. The list may vary with the Connected System's configuration; it must not vary between two calls with the same configuration.
- **Declaring nothing is a valid answer.**<br /> JIM's LDAP Connector declares no export steps: its export iterates per object, and JIM already reports accurate per-item counts, so a step would say less than the counts do.

A `ConnectorPhaseConformanceTests` base class in the test suite enforces these rules; derive from it in your Connector's tests and supply an instance.

### Narrating progress during a run

All four interaction interfaces (`IConnectorImportUsingCalls`, `IConnectorImportUsingFiles`, `IConnectorExportUsingCalls`, `IConnectorExportUsingFiles`) are handed an `IConnectorProgress`. It is never null, so there is nothing to check before using it:

```csharp
public async Task<ConnectedSystemImportResult> ImportAsync(
    ConnectedSystem connectedSystem,
    ConnectedSystemRunProfile runProfile,
    ILogger logger,
    CancellationToken cancellationToken,
    IConnectorProgress progress)
{
    await progress.EnterPhaseAsync("read");

    // ... and as the read goes on
    await progress.ReportAsync(MyText.Of(nameof(MyConnectorMessages.Import_ReadingRegion), region));
}
```

`EnterPhaseAsync` moves to one of the steps you declared: the stepper advances, and the step's own name is shown unless you supply a message. `ReportAsync` narrates within the step already running, for detail the step's name cannot carry.

Rules worth following:

- **Emit on phase and page boundaries, never per object.**<br /> Each emit writes to the Activity. A phase that is naturally repetitive should pace itself: JIM's File Connector reports every 10,000 rows read, and its LDAP Connector reports once per page fetched.
- **The vocabulary is yours.**<br /> JIM owns the orchestration phase and the counts and does not interpret your message. Say what you are doing in the administrator's language, not your internal one: "Loading existing export file..." rather than "LoadExistingFileContent".
- **Write it in your catalogue, so it reads in the administrator's language.**<br /> Both methods take a `JimMessage`; JIM keeps its British English beside it for the REST API and logs. A string overload remains for Connectors outside JIM's source, and is shown as written in every language; a built-in Connector that passes one fails the build (see [Writing what your Connector says](#writing-what-your-connector-says)).
- **Say what the counts cannot.**<br /> How many objects have arrived, how fast, and how long is left are all shown from the counts below; a message that repeats them says the same thing twice. "Fetching User objects from Employees (page 3)..." earns its place, "Parsed 50,000 rows..." does not.
- **Entering a step you did not declare still works.**<br /> It is appended to the stepper rather than dropped, so nothing you narrate is lost; it just cannot be shown in advance.
- **Do not depend on it succeeding.**<br /> JIM serialises the emits (safe to call from parallel internal work) and swallows any failure to record one, because narration must never fail a synchronisation run. Blank messages are ignored rather than clearing the Activity message.

### Reporting how many objects there are

**Report an object count wherever your Connected System can be asked for one cheaply.** It is the difference between an administrator seeing how far through a long import a run is and seeing a bar with no end to it, and only your Connector is in a position to know.

Two figures, reported independently, through the same `IConnectorProgress`:

```csharp
// The whole run's total, as soon as you know it. Counting a file's records before parsing
// them, or reading the count a query's response states, is worth the extra pass.
await progress.ReportExpectedObjectCountAsync(recordCount);

// How many objects you have read so far within the call you are currently serving.
await progress.ReportObjectsReadAsync(rowsRead);
```

- **`ReportExpectedObjectCountAsync`** gives the fetching step a percentage and a time remaining. Report the whole run's expected total, not the current page's. It is your best answer rather than a guarantee: report it again to correct it, and if more objects turn up than you expected, JIM raises the total rather than letting the bar read past complete. Say nothing if answering would mean doing your own work twice; JIM shows the count and rate alone rather than inventing a figure.
- **`ReportObjectsReadAsync`** moves the counters while your call is still running. JIM cannot count what you have not returned yet, so a Connector that hands everything over in one call leaves the Activity frozen for the whole read unless it reports this. Count only what the current call has read; JIM adds it to what earlier calls delivered. A Connector that returns a page at a time gains little, because JIM counts each page as it arrives.

Between them these are what tell an administrator the difference between a healthy long phase and a stuck run, alongside a step that advances.

Counts are reported on the same terms as messages: serialised, and a failure to record one is swallowed rather than failing the run.

The design behind this, and the vocabulary the built-in Connectors use, is recorded in [`engineering/notes/RUN_PROFILE_PHASES.md`](https://github.com/TetronIO/JIM/blob/main/engineering/notes/RUN_PROFILE_PHASES.md).

### Reporting a single object that failed to export

`ExportAsync` returns one `ConnectedSystemExportResult` per Pending Export, **in the same order as the Pending Exports you were given**. That positional contract is how JIM attributes an outcome to an object, so never filter or reorder the list.

```csharp
results.Add(ConnectedSystemExportResult.Failed(
    MyText.Of(nameof(MyConnectorMessages.Export_Rejected), ex.Message),
    ConnectedSystemExportErrorType.General));
```

Each failure becomes a Run Profile Execution Item on the Activity, so the administrator can drill from "12 errors" to the twelve objects. `ConnectedSystemExportErrorType` classifies the failure for display and filtering, so classify for the human reading it. It does not decide whether the change is tried again: JIM attempts a failed Pending Export again at every export run, with no retry limit or backoff, and reports it on every run until the cause is fixed (#2119). The one type JIM acts on is `UniqueValueAlreadyInUse`, which starts Collision Remediation for a generated value; report it only where your Connected System says the value is already held by another object.

Succeed with feedback too: `ConnectedSystemExportResult.Succeeded(externalId, secondaryExternalId)` is how a system-assigned identifier (an `objectGUID`, an autonumber primary key) gets back into JIM's Connected System Object, so it can confirm the export on the next import.

### Stopping when the run is cancelled

JIM records a batch's results only once `ExportAsync` returns them, and reads a missing result as a success. So observe the cancellation token **only between Pending Exports** (#2083):

- Once you start writing a Pending Export, finish it, and do not hand the run's token to that write: a write cut off part-way leaves JIM no result for something the target may already hold. Do bound the wait: the built-in Connectors give a write under way 30 seconds after the cancellation (`InFlightCancellation`), then abandon it and report it `Failed`, never as written.
- Report every Pending Export you did not start as `ConnectedSystemExportResult.NotAttempted()`, and still return exactly one result per Pending Export. JIM records the results of the ones you wrote, puts the not-attempted ones back as they were (no attempt counted, no Run Profile Execution Item), and stops the run before the next batch.
- Throw `OperationCanceledException` only before anything in the batch has been written. JIM then puts the whole batch back, so anything you had written is sent again by the next run, and a Create is refused as already existing.

Finishing the whole batch regardless of the token is also compliant; it only makes a cancellation slower. The SQL and SCIM Connectors stop between objects; the LDAP Connector finishes the batch.

### Reporting a single object that failed to import

Set `ErrorType` and `ErrorMessage` on the `ConnectedSystemImportObject` and return it in the result as normal. Prefer `ErrorMessageDetail`, a `JimMessage` from your catalogue, to `ErrorMessage`: it sets `ErrorMessage` to its British English and lets the item read in the administrator's language. Each flagged object becomes a Run Profile Execution Item carrying your message, and the Activity completes with a warning (or fails, if every object was flagged).

**JIM honours the severity your classification implies**, so choose it deliberately:

| `ConnectedSystemImportObjectError` | Means | What JIM does |
|-----------------------------------|-------|---------------|
| `CouldNotDetermineObjectType` | The object's type is unknown, so nothing can be done with it | Reports it; the object is not imported |
| `ExternalIdAttributes` | The object arrived without the attribute that identifies it | Reports it; the object is not imported |
| `ConfigurationError` | The Connected System's configuration in JIM prevents processing it | Reports it; the object is not imported |
| `AttributeValueError` | One or more attribute values would not parse; the rest of the object is sound | Reports every value, **leaves those attributes as JIM already held them, and imports the rest of the object** |

The last row is the important distinction. An object-level problem means there is nothing importable. An attribute-level problem does not: the object's identity and every other attribute are intact, so withholding it would freeze that identity (name, department, leaver status) over a single malformed value, and for a new joiner would mean never provisioning them at all.

Report an unreadable value with `AddAttributeValueError`, once for **every** value that would not parse, then carry on reading the object's other values and return it:

```csharp
importObject.AddAttributeValueError("startDate", rawValue, "Not a valid date and time.");
```

It records the attribute, the value as you received it, and a reason the administrator can act on, and sets `ErrorType` for you; JIM writes the Activity's message from them, so leave `ErrorMessage` unset. Set `SourceLocation` too where you can say where in the Connected System the object came from, in words an administrator can follow to find it (the File Connector gives `hr-users.csv, row 4,182`; the LDAP Connector gives the entry's distinguished name); the execution item shows it beside the values. Leave the attribute itself off the object. A value you could not read is not the same as no value: JIM leaves an attribute named this way exactly as it already held it, rather than removing its stored values, and passes over whatever you did read of it, since part of a multi-valued attribute is not the attribute. A Connector that sets `ErrorType` and `ErrorMessage` alone still works, but JIM cannot tell which attribute to leave alone, and reads a missing attribute as one holding no value.

**Every type is a list, and you hand JIM what the source holds.** `DateTimeValues` and `BoolValues` are lists like every other type's; append every value you read, in any order, and do not normalise. JIM puts each date into the form it holds (UTC, floored to the microsecond), collapses exact duplicates, and itself reports two dates less than a microsecond apart and a true or false attribute carrying both values, with `Source = Jim`, so every Connector behaves alike. If your source can distinguish values finer than a `DateTime`'s 100 nanoseconds, two values that differ only there read as one: report both with `AddAttributeValueError` rather than keeping one (the LDAP Connector does this for GeneralizedTime fractions).

**State each date attribute's resolution at discovery.** Set `ConnectorSchemaAttribute.DateTimeResolution` to the finest step of time the Connected System keeps for a DateTime attribute (whole seconds for Active Directory, a SQL column's declared fractional digits). JIM floors every date it exports to it and compares at it, so your export code receives dates already at the resolution and need not round them; leave it null where the source keeps the microsecond or you cannot tell. Write a whole-second date in the form the system has always accepted, and a fraction only where the value has one.

An object you flag still counts as present in the Connected System for deletion detection, provided it carries a usable external ID, so a row that failed to parse never causes its Connected System Object to be deleted as absent. If the value you could not read is the external ID itself, report it the same way: JIM cannot match the object, so a Full Import does not check that Object Type for deleted objects, and says so on the Activity.

Do not use this channel for a problem that affects the whole run; throw instead, as below.

### Reporting something the whole run should carry

Set `ConnectedSystemImportResult.WarningMessage` (with an optional `WarningErrorType`) for a non-fatal operational note about **how** the run was performed. The run completes, and the warning is recorded on the Activity. As with an object's error, prefer `WarningMessageDetail`, a `JimMessage` from your catalogue, which sets `WarningMessage` to its British English.

The canonical example is JIM's LDAP Connector: when a Partition a Delta Import reads has no usable watermark, it reads every object in the run's Partitions instead and says so, naming the Partitions, rather than failing or silently returning a surprising number of objects.

The same channel is open to exports, and to code that has no result to hang a warning on: `IConnectorProgress.ReportWarningAsync`, with a message from your catalogue. Warnings from both routes are kept for the run, so a run that hit two conditions reports both; each shows as its own paragraph on the Activity, and none becomes a Run Profile Execution Item, so the error counts are unaffected. A warning reported again with the same text is shown once, and a page's `WarningMessage` is keyed by its `WarningErrorType`, so a fallback reported on every page shows once. A run keeps at most 20; the Activity says how many more there were, and the Worker log has every one.

Report a condition that recurs during a run as a running total under one `key`: each report under a key replaces the last, so the Activity shows the total as it stood at the end.

Throttling has a method of its own, `IConnectorProgress.ReportThrottlingAsync(times, waited)`: how many times the Connected System made you wait, and for how long, since your last report. Count a wait the Connected System asked for (an HTTP 429, a `Retry-After`, a pause because its rate-limit allowance is nearly spent), not a retry of a transient failure on your own back-off and not pacing you apply of your own accord. Report the raw figures and leave the judgement to JIM: it adds up every report in the run, from every Connector instance a parallel export uses, and warns once, with JIM's own wording, only when the waits cost at least a tenth of the run and ten seconds. A Connected System that throttles a little on every run is working as designed, and a warning each time would teach people to ignore the status. For an HTTP Connector, `HttpThrottleTally` (in `JIM.Connectors.Http`) does the counting: the SCIM and Microsoft Entra ID Connectors keep one in their HTTP clients and, after each call, hand JIM what `TakeUnreported()` returns. That is the pattern for anything noticed deep in your own layers: count it where it happens, and report it from where `IConnectorProgress` already is, rather than threading the reporter down.

Warn only where an administrator would act on it, or would otherwise be misled about the run. A condition that occurs on every run of a healthy Connected System is not a warning; log it.

### Failing the run

Throw when the run cannot produce data JIM should trust. JIM fails the Activity and records your exception against it, which is the correct outcome: a partially-imported Connected System that looks complete is far more damaging than a failed run. Prefer the specific exception types in `JIM.Models.Exceptions` (`InvalidSettingValuesException`, `CannotPerformDeltaImportException`, `LdapCommunicationException` and friends) so JIM can present the failure meaningfully.

Never swallow an exception to keep a run alive. If you can genuinely continue, the object-level and warning channels above exist precisely so you can report the problem without hiding it.

### Logging

Use the `ILogger` JIM passes you rather than your own static logger, so your entries carry the run's context. `Verbose` and `Debug` for flow, `Warning` for something unexpected that you handled, `Error` for a failure.

Logs are for whoever reads JIM's log output, not for the administrator watching the portal. Anything an administrator must act on belongs in one of the channels above as well.

Two hard rules:

- **Never log secrets, tokens, credentials or personal data**, sanitised or otherwise.
- **Wrap user-controlled strings with `LogSanitiser.Sanitise()`** (from `JIM.Utilities`) before passing them to a log call, to prevent log injection. Integers, GUIDs, enums and dates are safe as they are.

### Writing good messages

The same message is read by an administrator at 3am during an incident and by a support engineer six months later in a log:

- Say what is happening **now**, in the present tense: "Writing 100,000 rows to output file...".
- Name the thing: the container, the file, the object type, the watermark.
- Include the scale, so "large and slow" is distinguishable from "small and stuck". Pass the number as a message argument and it is formatted for the reader's language.
- Say what to do about it in errors. "Group Placeholder Member DN does not reference an existing entry; update it to point to a valid entry in the directory" beats "constraint violation".
- Use British English, and JIM's terms for JIM's concepts (Connected System, Pending Export, Run Profile).

## Writing what your Connector says

Everything your Connector tells an administrator is read in the portal in the administrator's own language, and in British English everywhere else (the REST API, PowerShell, logs). You make that possible by writing it as a **message** in your catalogue rather than as a string: a key, and the values that fill it. JIM renders the message in the reader's language, and stores its British English beside it, so every record still reads if your catalogue later changes or your Connector is removed.

### What is a message, and what is not

| Text | Write it as |
|------|-------------|
| An export failure, an import object's error, a run's warning, progress narration, a settings validation finding | A message from your catalogue, through the contract's message slots: `ConnectedSystemExportResult.Failed(JimMessage, ...)`, `ConnectedSystemImportObject.ErrorMessageDetail`, `ConnectedSystemImportResult.WarningMessageDetail`, `IConnectorProgress.EnterPhaseAsync` and `ReportAsync`, `ConnectorSettingValueValidationResult.Failure` |
| What you declare: your description, settings, setting groups, steps | Entries under conventional keys, read without any code of yours (see [Naming your Connector](#naming-your-connector)) |
| Another system's own words: a directory's error text, an HTTP response's message | An argument of one of your messages, shown as it is in every language |
| An exception's text, and log entries | British English. An exception that fails a run is shown on the Activity as its English. |

### A helper for your catalogue

Give your Connector one small helper, so every call site reads the same and names your catalogue once. Each built-in Connector has one (`LdapText`, `SqlText`, `GraphText`, `FileText`):

```csharp
internal static class MyText
{
    internal static JimMessage Of(string key, params MessageArgument[] arguments) =>
        JimMessage.Create(BuiltInConnectorCatalogues.My, key, arguments);
}

importObject.ErrorMessageDetail = MyText.Of(nameof(MyConnectorMessages.Import_AttributeNotInSchema), attributeName);
```

Name keys by area (`Import_`, `Export_`, `Discovery_`), and keep clear of the prefixes your declared text uses (`Connector_`, `Setting_`, `SettingGroup_`, `Phase_`, `Schema_`) and of the `One` and `Other` endings, which mark the singular and plural of a counted message (`JimMessage.Counted`). Give every entry a comment for its translator saying what each placeholder holds.

### Writing a message that translates

- **Write whole sentences, never fragments.**<br /> A sentence built from pieces ("refused to" + "create the user") cannot be translated: French and German nouns change with their gender and case, and the word order differs. Give each case its own message instead (`Action_CreateUser`, `Action_CreateGroup`), even where English would share the words. A translator can make a whole sentence correct; nobody can make a fragment correct in every sentence it is spliced into.
- **Nest a message where a phrase varies.**<br /> An argument can itself be a message, rendered in the same language: the LDAP Connector's "the partitions A, B and C" is one, filling a slot in its watermark warning. A setting's name is a nested message too, the setting's own label key, so it reads as the Settings tab shows it.
- **Pass values as arguments, typed.**<br /> A number or a date is formatted for the reader's language (`1,234` in English, `1 234` in French). Pass text you have already formatted, a page number or an Oracle error code with its leading zeros, as a string where its form is part of the meaning.
- **Another system's words stay its words.**<br /> Put them in an argument; never in the template, and never translated.
- **Write the French and German beside the English.**<br /> Use `engineering/localisation/glossary.json`'s word for each JIM term, and add an `en-US` entry where the American spelling differs ("synchronized", "canceled"). `LocalisationResourceTests` fails the build for a missing translation, a placeholder that differs between languages, or a glossary term not used.

### When you change what is already there

- **Keep the English exactly as it was** when you convert existing text, unless changing it is the point: integration scenarios, scripts and customers' own tooling read it through the REST API. Each built-in Connector pins its messages' English in a test (`LdapConnectorMessageTests` and its siblings), built from the same values as the text it replaced.
- **A published key is permanent.** The REST API names a message by its catalogue and key, listed in `test/JIM.Web.Api.Tests/PublishedMessageKeys.txt`. Add new keys with `JIM_UPDATE_PUBLISHED_MESSAGE_KEYS=1 dotnet test test/JIM.Web.Api.Tests --filter PublishedMessageKeyTests`, and do not rename or remove one: that is a breaking change, made only in a major version.

### The check that keeps it this way

`ConnectorTextConventionTests` reads every built-in Connector's source and fails the build where a string literal is passed where a message belongs: the text of an export failure, narration, or an `ErrorMessage` or `WarningMessage` assignment. For the rare text that genuinely must stay plain, say why on the line or one of the three above it:

```csharp
// connector-text: <why this text must stay plain English>
```
