# JIM SQL Connector: PostgreSQL, MySQL and MariaDB

- **Status:** Doing (Phases 1 and 2 complete; Phase 3 needs the 500,000-row import on PostgreSQL and an Oracle matrix run; the four decisions below were approved on 2027-01-02)
- **Issue:** [#1452](https://github.com/TetronIO/JIM/issues/1452)
- **PRD:** [PRD_SQL_DATABASE_CONNECTOR.md](../../prd/done/PRD_SQL_DATABASE_CONNECTOR.md) (requirement 4, Priority 2 providers)
- **Builds on:** [SQL_DATABASE_CONNECTOR.md](../done/SQL_DATABASE_CONNECTOR.md)

## Overview

Add PostgreSQL, MySQL and MariaDB to the JIM SQL Connector, behind the existing `ISqlProvider` seam. One connector, the same Object Types document, the same import, delta import and export behaviour.

The seam is still the right design, and nothing about the connector's shape needs to change. The issue's claim that the new engines are purely additive does not hold, though: it was written from the Priority 1 code, before either engine had been run. This plan records what was measured against real servers and what that changes.

## What was measured

A throwaway project ran Npgsql 10.0.4 and MySqlConnector 3.1.1 against PostgreSQL 16, MySQL 8.4.13 and MariaDB 11.4.14 on 2027-01-02. It tested the drivers and servers, not JIM's own code; what each finding means for JIM is read from the connector's source.

### Would lose or corrupt data without an error

| Finding | Effect on JIM | Design response |
|---|---|---|
| **PostgreSQL's session time zone decides what a zoneless watermark matches.** JIM carries a watermark as a UTC `DateTime`, which Npgsql sends as `timestamptz`. Of three rows, one newer than the watermark, a UTC session returned 1, New York 3 and Tokyo **0** | The issue's "`SET TIME ZONE`", done as Oracle does it (the Database Time Zone), would make Delta Imports skip changes | Pin every PostgreSQL session to **UTC**. Also bind dates in the column's own type (`NeedsColumnTypeToBind`) |
| **MySQL and MariaDB cut values short when strict mode is off.** With `sql_mode=''`, a 12-character value written to `varchar(5)` stored 5 characters and reported success | `SupportsAutoConfirmExport` would record a shortened value as correct | Add `STRICT_ALL_TABLES` to each session's `sql_mode` when it opens; fail the connection if it does not hold |
| **MyISAM tables ignore transactions.** A rolled-back insert stayed in the table | A failed export would leave a partly written object | Refuse to export to a table whose engine is not transactional, naming the table. Import is unaffected |
| **PostgreSQL's `infinity` reads as 9999-12-31, and `-infinity` as 0001-01-01** | An invented date would reach the Metaverse | Report an error on that object. Npgsql's opt-out is process-wide and JIM's own database uses the same driver, so it must not be changed |

### Would fail, or quietly do less

| Finding | Design response |
|---|---|
| PostgreSQL's catalogue says `character varying`, `timestamp without time zone` and `USER-DEFINED`; none is in `SqlTypeMapper`. `TIMESTAMPTZ` is only in the offset set, not in the shared type table | Per-dialect type maps, tested against the names each catalogue reports |
| PostgreSQL's `information_schema` shows **no primary key** to a read-only account (0 rows, against 1 from `pg_constraint`), and MariaDB's `table_constraints` does the same | Read PostgreSQL keys from `pg_catalog`, and MySQL and MariaDB keys from `key_column_usage`. Otherwise key suggestions vanish for the least-privilege account JIM's docs recommend |
| PostgreSQL will not write text to an `enum` or `jsonb` column, and a `char(10)` value read back does not match its own row | Bind text as `NpgsqlDbType.Unknown`, which lets the server use the column's type. It fixed all three |
| The uniqueness probe's `LOWER(column)` fails on a PostgreSQL `enum` | Cast to `text` inside the dialect |
| PostgreSQL `date` columns arrive as `DateOnly`, which `Convert.ToDateTime` cannot convert | Convert to `DateTime` at the seam |
| `numeric` `NaN` cannot be read as a decimal; `SqlValueReader` would fail the whole run and blame the number's width | Report it with its true cause |
| MySQL and MariaDB `int unsigned` overflows `Int32`, and `bigint unsigned` overflows `Int64` | Map to LongNumber and Decimal. `information_schema` shows unsigned only in `COLUMN_TYPE`; for a `select` statement it is only in the CLR type, which `SqlCatalogueReader` does not read today |
| MySqlConnector turns `char(36)` into a `Guid` and `tinyint(1)` into a Boolean by default | Set `GuidFormat=None` and `TreatTinyAsBoolean=false`, so the catalogue decides, not the driver |
| MySQL's zero date (`0000-00-00`) makes the driver throw | Report an error on that object |
| `LAST_INSERT_ID()` returns **0** for a UUID default, with the row written | Return an error and roll back when the key is 0. On MariaDB use `INSERT ... RETURNING`, which worked; MySQL has no equivalent, so document that a UUID-default key must be supplied by an Attribute Flow |
| A MySQL or MariaDB duplicate key is SQLSTATE `23000`, error 1062. The PostgreSQL rows in the two classifiers match any provider by SQLSTATE | Without its own rows, a duplicate is reported as a plain refusal and Unique Value Generation never retries. Classify `MySqlException` by error number, and tie the PostgreSQL rows to PostgreSQL |
| PostgreSQL and MySQL round fractional seconds up, moving a value into the next second | Teach `DateTimeResolutionOf` the new type names, so export floors to what the column holds |
| MySQL and MariaDB `TIMESTAMP` is converted to the session's time zone but arrives with no offset | Pin the session to `+00:00` and treat it as UTC. Import decides from the CLR type today, so it needs the column's type as well. A named zone would depend on optional server tables and be ambiguous for an hour each autumn |

### Certificate trust is not "the same path as SQL Server"

Pinning the server's own certificate, which is how SQL Server works, was refused on all three engines. Both drivers accept a validation callback instead, which SqlClient and ODP.NET do not. JIM can therefore apply its own rule directly, the way its HTTP Connectors already do (`TrustedCertificateValidator`), with no temporary file and no second connection attempt.

- The callback only works with PostgreSQL `SSL Mode=Require` and MySQL `SslMode=Required`. In those modes **a connection with no callback opens without validating anything**, so a provider must refuse to open an encrypted connection unless the callback is set. That needs a test of its own.
- The "trust this certificate" card still has to read the certificate separately. Both protocols start in plain text before TLS, so `SecureHandshakeFraming` gains a PostgreSQL and a MySQL member, as it did for SQL Server in #1472.

### The settings framework cannot express the form

`RequiredWhenValue` holds one value. **Database Name** and **Encrypt Connection** are tied to "Microsoft SQL Server" and now have to appear for every Database Type except Oracle. Setting names are permanent, so adding near-duplicates per engine would be a lasting cost.

Add `RequiredWhenValues` (a list) beside `RequiredWhenValue`. It is additive and needs a migration, the validator, connector seeding and sync, configuration snapshots, the REST DTO, PowerShell output, and API docs.

### Existing installations would never be offered a new Database Type

Connector seeding writes a drop-down's options when it first adds the setting and never updates them, so an upgraded installation would keep showing only Microsoft SQL Server and Oracle Database. Found when implementation started; fixed in Phase 1.

### Smaller corrections to the issue

- The compose service is `postgres-test` (container `postgres-target`), and there is **no MariaDB container**.
- `mysql:8` now resolves to 8.4.
- The issue does not mention: the uniqueness probe and rejection classifier (#1941), the export refusal classifier (#2118), date resolution (#2153), the catalogue browser, portal localisation (French and German), and the cryptography page's FIPS and per-connection tables.

## Decisions (approved 2027-01-02)

1. **Dependencies** (Third-Party Dependency Governance).

   | Package | Version | Licence | Maintainer | Notes |
   |---|---|---|---|---|
   | `Npgsql` | 10.0.4 | PostgreSQL | Npgsql team | Already shipped in JIM through the EF Core provider, so nothing new reaches customers. Version stays in step with `JIM.PostgresData` |
   | `MySqlConnector` | 3.1.1 | MIT | Bradley Grainger | New to JIM. Only adds `Microsoft.Extensions.Logging.Abstractions`. Covers MySQL and MariaDB |

   MySqlConnector must be **3.1.1 or later**. Per its version history, 3.1.0 and 3.1.1 (2026-12-31) fixed four advisories, including forged, expired and (on Windows) wrong-host certificates being accepted with `SslCa`, and an authentication relay. 3.1.1 was two days old at assessment. The maintainer is one person, which is the main supply-chain reservation. Alternatives, including Oracle's `MySql.Data`, have not been compared. NuGet's vulnerability data (sourced from GitHub's advisory database) was checked on 2027-01-02: no advisory covers either version. Npgsql's only one affects versions before 8.0.3, and MySqlConnector's only one affects versions before 2.6.1, so the four certificate fixes above are not listed there.

2. **MariaDB is its own Database Type**, not "MySQL / MariaDB". Recommended: they differ on generated keys, catalogue visibility and JSON and UUID types, and a customer should see exactly what is tested. The MariaDB provider derives from the MySQL one. Cost: a fifth engine in the matrix.

3. **PostgreSQL ships first**, then MySQL and MariaDB. Recommended: MySQL and MariaDB bring the new dependency and the strict mode, storage engine and unsigned type work, and PostgreSQL should not wait for it.

4. **Extend the settings framework** with `RequiredWhenValues`, rather than adding per-engine copies of settings.

## Implementation phases

Test-driven throughout. Phases 1 to 3 are one pull request; 4 and 5 a second.

### Phase 1: Groundwork ✅

- Keep drop-down options in step with the Connector on upgrade.
- `RequiredWhenValues` across the model, migration, validator, seeding, snapshots, REST, PowerShell and docs.
- Tie the PostgreSQL classifier rows to PostgreSQL.
- Moved to Phase 4, where MySQL first needs them: pass the column's type to import's date handling, and the CLR type to statement discovery. PostgreSQL reads each value in its own provider instead.

### Phase 2: PostgreSQL provider ✅

- `PostgresProvider`, type map, `pg_catalog` queries, `RETURNING` keys, UTC session, `Unknown` text binding, `DateOnly`, `infinity` and `NaN`.
- Validation callback and handshake framing; a `RequiresPostgresTls` test tier like `RequiresSqlTls`.
- Messages in `SqlConnectorMessages` with French, German and en-US entries.

### Phase 3: PostgreSQL proof and docs

- Scenario 016 gains `-Provider Postgres`: seeding, setup, helpers, runner, lanes, `Wait-SystemsReady.ps1`, preserved volumes. `Both` keeps its meaning; add `All`.
- The seeded account defaults to a time zone other than UTC, so every row runs against one. A read-only account, an `enum` column and a `char(n)` key are covered by `PostgresProviderDatabaseTests` instead of new matrix rows: that tier runs on every pull request, and no scenario does.
- Full matrix and the 500,000-row import. The default tier passes (17 of 17). The import is outstanding: it needs more memory than the 15 GiB cloud sandbox has. Measured there on PostgreSQL 16 alone, at 500,000 rows: a page deep in the table takes 0.3 ms, and a composite key 0.5 ms with the row comparison against 117 ms written out.
- Docs: connector page, security (grants), both delta import guides, values in use, examples, troubleshooting, cryptography, case sensitivity, roadmap, connector index, AI assistant context, changelog.

### Phase 4: MySQL and MariaDB providers

- Pass the column's type to import's date handling, and the CLR type to statement discovery. No behaviour change for the databases already supported.
- `MySqlProvider`, and `MariaDbProvider` deriving from it: strict mode, engine check, unsigned types, `+00:00` session, generated keys, error-number classification, `tinyint(1)` as Boolean.
- Validation callback, handshake framing and a TLS test tier.

### Phase 5: MySQL and MariaDB proof and docs

- A `mariadb-test` container; `-Provider MySql` and `-Provider MariaDb`.
- New rows: a server with strict mode off, a MyISAM table, an unsigned key, `TIMESTAMP` across an autumn clock change, a duplicate value retried.
- Full matrix and the 500,000-row import on both, and the same documentation set.

## Still to check during implementation

- FIPS mode: PostgreSQL `md5` password authentication is expected to fail, since no FIPS module offers MD5; `scram-sha-256` should work. The MySQL and MariaDB sign-in methods are untested.
- Whether MySQL uses an index for the composite keyset predicate at 500,000 rows.
- Behaviour against server versions other than the three measured, which decides the supported versions the docs state.

## Success criteria

- Every row of the Scenario 016 matrix passes for an engine before the docs call it supported (a PRD requirement), the 500,000-row import included.
- Each "without an error" finding above has a test that fails without its fix.
- SQL Server and Oracle behaviour is unchanged, shown by their full matrix.

## Risks and mitigations

| Risk | Mitigation |
|---|---|
| An encrypted connection opens with no certificate check | The provider refuses to open without its callback; unit test plus the TLS tiers |
| JIM's own PostgreSQL use is affected through the shared driver | No process-wide Npgsql switches; `database-tests` covers it |
| Npgsql versions drift between two projects | Both references are bumped together |
| CI time grows with three more engines | TLS tiers run only when the SQL Connector or certificate trust changes, as `oracle-tls-tests` does |
