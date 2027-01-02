---
title: Troubleshooting the SQL Connector
description: "Fix a SQL Connected System that cannot connect, import its schema, read its changes or export, by the message it shows."
type: troubleshooting
audience: administrator
---

# Troubleshooting the SQL Connector

Each entry is titled by what you see on a run, an Activity or a connection test. For a run that ends with a warning or an error whatever the Connector, see [Troubleshooting Synchronisation](../administration/troubleshooting-synchronisation.md).

```jim-diagram
archetype: decision
title: Where a SQL Connected System usually goes wrong
desc: "Work down four checks. Does the connection test pass? If it fails on the certificate (SQL Server or PostgreSQL), trust the certificate from the card the test shows. If it fails otherwise, check the host, port, database name, service name or SID, and password: the driver's message says which. If it passes, does the schema import see every table? If not, grant the account SELECT on the table, or correct its name or schema. If it does, are deleted rows still in JIM after a Delta Import? If so, Watermark Column mode cannot see deletions: use a change-log table or schedule a Full Import. If not, does an export report that no row was written? If so, check the table's triggers and the account's grants. If not, collect the Activity, the worker's log and the Object Types document, and ask for help."
questions:
  - { id: connect, label: "Connection test passes?" }
  - { id: schema, label: "Schema import sees every table?" }
  - { id: deletes, label: "Deleted rows still in JIM?", sub: after a Delta Import }
  - { id: export, label: "Export writes no row?", sub: "\"No row was written ...\"" }
outcomes:
  - { id: cert, label: Trust the certificate, sub: from the card the test shows }
  - { id: details, label: "Check host, name, password", sub: "the driver's message says which" }
  - { id: grant, label: "Grant `SELECT` on it", sub: or correct its name or schema }
  - { id: changelog, label: Use a change-log table, sub: or schedule a Full Import }
  - { id: triggers, label: Check triggers and grants, sub: on the table }
  - { id: stuck, label: Still stuck, sub: "collect the Activity, log and document" }
answers:
  - { from: connect, to: cert, label: "no, the certificate" }
  - { from: connect, to: details, label: "no, otherwise" }
  - { from: connect, to: schema, label: "yes" }
  - { from: schema, to: grant, label: "no" }
  - { from: schema, to: deletes, label: "yes" }
  - { from: deletes, to: changelog, label: "yes" }
  - { from: deletes, to: export, label: "no" }
  - { from: export, to: triggers, label: "yes" }
  - { from: export, to: stuck, label: "no" }
```

## :material-lan-disconnect: "Unable to connect. Message: ..."

The database driver's own message follows. A wrong host or blocked port times out after the Connection Timeout; a wrong database name, service name or SID is rejected immediately in the database's own words; a wrong password is an authentication failure. On Oracle, check you have chosen the right form (service name or SID) as well as the right value.

On Oracle with Native Network Encryption, `ORA-12660` (encryption or crypto-checksumming parameters incompatible) or `ORA-12650` (no common encryption or data integrity algorithm) means the server will not encrypt the way JIM requires. Check its `sqlnet.ora` against [What an Oracle server needs for Native Network Encryption](jim-sql-connector-security.md#what-an-oracle-server-needs-for-native-network-encryption). The driver reports both as `ORA-50201` ("failed to parse connect string"), which JIM shows after the cause; it does not mean the host or service name is wrong.

On PostgreSQL, `28000` with "no pg_hba.conf entry" means the server's `pg_hba.conf` does not allow this account to reach this database from the JIM host, or allows it only with encryption on or off.

## :material-clock-remove-outline: "The PostgreSQL session is in time zone ... although JIM asked for UTC"

Something between JIM and the server, usually a connection pooler, dropped the time zone JIM asks for as it connects. JIM refuses the connection because a Delta Import could otherwise compare dates in the wrong zone and miss changes. Have the pooler pass the `TimeZone` setting through, or connect JIM to the server directly.

## :material-certificate-outline: The connection test fails on the certificate (SQL Server, PostgreSQL)

See [When the connection test fails on the certificate](jim-sql-connector-security.md#when-the-connection-test-fails-on-the-certificate).

## :material-eye-off-outline: "Object Type 'X' reads from HR.TABLE, which this database account cannot see"

The name or schema is wrong, or the account has not been granted `SELECT` on it. On Oracle, grants are per table, and on PostgreSQL the account also needs `USAGE` on the schema; PostgreSQL holds a name created without quotes in lower case, so write it that way. See [Database account permissions](jim-sql-connector-security.md#database-account-permissions).

## :material-table-multiple: "Object Type 'X' names 'TABLE', which exists in more than one schema"

Add `"schema"` to that Object Type.

## :material-table-column-remove: An attribute is missing after the schema import

Check the import's warnings: a column whose type JIM cannot synchronise is named there. Expose it through a view that casts it to a supported type.

## :material-numeric: "The value has a fractional part, and this attribute's data type is Number"

The column holds fractional values but the attribute's type is a whole number, usually because the type was changed on the Schema tab. Change it to Decimal, or correct the source data.

## :material-infinity: A PostgreSQL date or number is reported as having no equivalent

The column holds `infinity` or `-infinity` (a date) or `NaN` (a number), which JIM cannot hold. It reports the value against that object rather than importing an invented one, and leaves the attribute as it was. Where `infinity` means "no end date", read the table through a view that turns it into `NULL`.

## :material-import: A Delta Import ran as a Full Import

Expected on the first run, and after changing the Delta Import Mode. If it happens every time, read the warning on the Activity for the reason.

## :material-delete-outline: Deleted rows are not removed by a Delta Import

Watermark Column mode cannot see deletions. Use a change-log table, or schedule a periodic Full Import. See [Delta Import with a watermark column](jim-sql-connector-delta-import-watermark.md).

## :material-export: An export reports "No row was written ... though the database raised no error"

A trigger or rule on the table discarded the insert, or the account cannot write to the table. Check the table's triggers and the account's grants.

## :material-pencil-off-outline: An export reports "No row ... is identified by this Connected System Object's external ID"

The row was deleted or re-keyed outside JIM. Run a Full Import to bring JIM back in line with the table.

## :material-database-alert-outline: An Oracle export reports "returned no value for its anchor column"

The table's key is neither flowed by a Synchronisation Rule nor generated by the database. Back the column with a sequence-based default or an identity column, or flow the key from JIM.

## :material-clock-alert-outline: Dates are out by an hour

The column carries no offset and the Database Time Zone does not match what the application records. Set it to the zone the application uses; columns that carry their own offset are unaffected.

## :material-lifebuoy: Still stuck?

Collect these before asking for help:

- **The database and its version,** and whether JIM connects with encryption.
- **The run's Activity,** with its message and one failing execution item's error.
- **The worker's log from the time of the run:** `docker logs jim.worker`, or `sudo podman logs jim-worker`.
- **The Object Types document,** and for a permission problem the account's grants on the tables involved; leave its password out.

Then ask in the [Q&A](https://github.com/TetronIO/JIM/discussions/categories/q-a) category of GitHub Discussions, or open a [GitHub Issue](https://github.com/TetronIO/JIM/issues) for a bug.

## :material-book-open-variant-outline: Related

- [JIM SQL Connector](jim-sql-connector.md)
- [SQL Connector Security](jim-sql-connector-security.md)
