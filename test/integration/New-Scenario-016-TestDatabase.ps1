# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Seed a deterministic HR schema into a Scenario 016 database container

.DESCRIPTION
    Builds the schema the JIM SQL Connector matrix (Scenario 016) runs against, in one database server,
    with a caller-chosen row count. The Generate-TestCSV.ps1 model applies: the same inputs always
    produce the same database, and a content hash of the generated script lets an unchanged seed be
    skipped rather than rebuilt.

    Every value is derived arithmetically from the row number, so the data is identical at 50 rows and
    at 500,000, and an assertion written against row 7 holds at every scale. Rows are generated
    set-based (one INSERT ... SELECT over a generated series) rather than as one statement per row:
    500,000 individual INSERTs would take hours through sqlcmd or SQL*Plus, and the scale requirement
    is the whole reason the row count is a parameter.

    The schema deliberately includes the column shapes the connector's unit tests can only assume:
    an Oracle RAW(16) primary key defaulted from SYS_GUID(), a zoneless and an offset-carrying date and
    time column side by side, Oracle's TIMESTAMP WITH LOCAL TIME ZONE, and NUMBER columns of several
    declared precisions. See the matrix scenario for what each is asserted against.

.PARAMETER Provider
    Which database server to seed (SqlServer or Oracle).

.PARAMETER RowCount
    How many employee rows to generate. The default suits the functional rows of the matrix; the scale
    row passes 500000.

.PARAMETER Force
    Re-seed even when the content hash says the database already matches.

.EXAMPLE
    ./New-Scenario-016-TestDatabase.ps1 -Provider SqlServer
    ./New-Scenario-016-TestDatabase.ps1 -Provider Oracle -RowCount 500000
#>

param(
    [Parameter(Mandatory=$true)]
    [ValidateSet("SqlServer", "Oracle", "Postgres")]
    [string]$Provider,

    [Parameter(Mandatory=$false)]
    [ValidateRange(1, 5000000)]
    [int]$RowCount = 50,

    [Parameter(Mandatory=$false)]
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

. "$PSScriptRoot/utils/Test-Helpers.ps1"

$config = Get-DatabaseConfig -Provider $Provider

# Fixed points the generated data is derived from. Absolute rather than relative to "now" so that a
# database seeded today and one seeded next month are byte-for-byte the same, which is what makes the
# content hash meaningful and what keeps an assertion on a specific date from rotting.
$baseDate = "2020-01-06"

# ─────────────────────────────────────────────────────────────────────────────────────────────────
# Script generation
# ─────────────────────────────────────────────────────────────────────────────────────────────────

function New-SqlServerSourceRowInserts {
    <#
    .SYNOPSIS
        The INSERTs that author the source rows, shared by the full seed and the hash-match reset.
    .DESCRIPTION
        One authoring, two consumers, so the reset can never drift from the seed: the matrix's rows
        mutate the source tables (Export.Update rewrites an email and adds a phone number,
        Export.Delete disables employee 20), and the reset has to put back exactly what the seed
        would have written or the next run inherits the mutations as residue.
    #>
    param([int]$Rows)

    return @"
-- Set-based generation. sys.all_objects cross-joined with itself supplies far more rows than the
-- 500,000 ceiling, and ROW_NUMBER turns them into the series every value is derived from.
WITH Numbers AS (
    SELECT TOP ($Rows) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
    FROM sys.all_objects a CROSS JOIN sys.all_objects b
)
INSERT INTO hr.EMPLOYEES
    (EMPLOYEE_ID, EMPLOYEE_NUMBER, FIRST_NAME, LAST_NAME, EMAIL, DEPARTMENT, MANAGER_EMPLOYEE_ID,
     HEADCOUNT, FTE, IS_ACTIVE, START_DATE, LAST_MODIFIED, HIRED_AT, EMPLOYEE_GUID, PHOTO)
SELECT
    n,
    CONCAT('$($config.EmployeeNumberPrefix)', RIGHT(CONCAT('00000000', CAST(n AS varchar(20))), 8)),
    CHOOSE((n % 8) + 1, 'Ada', 'Bram', 'Cleo', 'Dara', 'Emil', 'Fern', 'Gita', 'Hugo'),
    CHOOSE((n % 6) + 1, 'Ashcroft', 'Brandt', 'Calder', 'Duquesne', 'Ellery', 'Fairhurst'),
    CONCAT('user', CAST(n AS varchar(20)), '@panoply.local'),
    CHOOSE((n % 4) + 1, 'Engineering', 'Finance', 'Operations', 'Research'),
    -- The first ten rows have no manager, so a reference that is legitimately absent is covered too.
    CASE WHEN n > 10 THEN ((n % 10) + 1) ELSE NULL END,
    CAST(n AS bigint) * 1000000000,
    -- Two decimal places that binary floating point cannot represent exactly, which is the point.
    CAST(0.25 + ((n % 4) * 0.25) AS $($config.Types.Decimal)),
    CASE WHEN (n % 7) = 0 THEN 0 ELSE 1 END,
    DATEADD(day, n, CAST('$baseDate' AS datetime2(3))),
    DATEADD(minute, n, CAST('$baseDate' AS datetime2(3))),
    -- A non-UTC stored offset, so normalisation to UTC is observable rather than a no-op.
    TODATETIMEOFFSET(DATEADD(minute, n, CAST('$baseDate' AS datetime2(3))), '-05:00'),
    -- Deterministic, not NEWID(): a re-seed must produce the same identifiers.
    CAST(CAST(RIGHT(CONCAT('00000000', CAST(n AS varchar(20))), 8) + '-0000-4000-8000-000000000000' AS char(36)) AS uniqueidentifier),
    CAST(n AS varbinary(64))
FROM Numbers;
GO

-- Two phone numbers for every third employee, and one for the rest, so the multi-valued assertions
-- have both cardinalities to work with.
INSERT INTO hr.EMPLOYEE_PHONES (EMPLOYEE_ID, PHONE_NUMBER, LAST_MODIFIED)
SELECT EMPLOYEE_ID, CONCAT('+44 20 7000 ', RIGHT(CONCAT('0000', CAST(EMPLOYEE_ID AS varchar(20))), 4)), LAST_MODIFIED
FROM hr.EMPLOYEES;
GO

INSERT INTO hr.EMPLOYEE_PHONES (EMPLOYEE_ID, PHONE_NUMBER, LAST_MODIFIED)
SELECT EMPLOYEE_ID, CONCAT('+44 161 496 ', RIGHT(CONCAT('0000', CAST(EMPLOYEE_ID AS varchar(20))), 4)), LAST_MODIFIED
FROM hr.EMPLOYEES WHERE (EMPLOYEE_ID % 3) = 0;
GO

-- The change logs are not seeded by hand: the triggers write one creation entry per employee (and the
-- phone rows' update entries) as the rows above go in, so a Delta Import from a zero watermark sees the
-- whole population and the log holds exactly what the triggers write.
"@
}

function New-SqlServerSeedScript {
    param([int]$Rows)

    # GO batches matter: sqlcmd sends everything up to a GO as one batch, and CREATE VIEW must be the
    # only statement in its own batch.
    return @"
SET NOCOUNT ON;
GO

IF DB_ID('JIMTEST') IS NULL
    CREATE DATABASE JIMTEST;
GO

USE JIMTEST;
GO

-- Drop in dependency order so a re-seed is clean rather than additive.
DROP TABLE IF EXISTS hr.APP_USER_ROLES;
DROP TABLE IF EXISTS hr.APP_USERS;
DROP TABLE IF EXISTS hr.APP_ACCOUNTS_NATURAL;
DROP TABLE IF EXISTS hr.V_EMPLOYEES_CHANGE_LOG;
DROP TABLE IF EXISTS hr.IDM_CHANGE_LOG;
DROP TABLE IF EXISTS hr.EMPLOYEE_PHONES;
DROP VIEW  IF EXISTS hr.V_EMPLOYEES;
DROP TABLE IF EXISTS hr.EMPLOYEES;
DROP TABLE IF EXISTS hr.JIM_SEED_MANIFEST;
GO

IF SCHEMA_ID('hr') IS NULL EXEC('CREATE SCHEMA hr');
GO

-- The import source. EMPLOYEE_ID is a natural, deterministic anchor rather than an identity, so that
-- keyset paging resumes from a value the test can predict; generated keys are exercised separately by
-- the export tables below.
CREATE TABLE hr.EMPLOYEES (
    EMPLOYEE_ID          $($config.Types.Integer)      NOT NULL PRIMARY KEY,
    EMPLOYEE_NUMBER      $($config.Types.NaturalAnchor) NOT NULL,
    FIRST_NAME           $($config.Types.Text)         NOT NULL,
    LAST_NAME            $($config.Types.Text)         NOT NULL,
    EMAIL                $($config.Types.Text)         NOT NULL,
    DEPARTMENT           $($config.Types.Text)         NOT NULL,
    MANAGER_EMPLOYEE_ID  $($config.Types.Integer)      NULL,
    HEADCOUNT            $($config.Types.BigInteger)   NOT NULL,
    FTE                  $($config.Types.Decimal)      NOT NULL,
    IS_ACTIVE            $($config.Types.Boolean)      NOT NULL,
    -- Zoneless: the Connected System's Database Time Zone decides what instant this names.
    START_DATE           $($config.Types.ZonelessDate) NOT NULL,
    -- The Watermark Column mode's column, defaulted on insert and moved by a trigger on update, exactly
    -- as docs/connectors/jim-sql-connector-delta-import-watermark.md prescribes.
    LAST_MODIFIED        $($config.Types.ZonelessDate) NOT NULL DEFAULT SYSUTCDATETIME(),
    -- Offset-carrying: unambiguous at the wire level, so no setting applies to it.
    HIRED_AT             $($config.Types.OffsetDate)   NOT NULL,
    EMPLOYEE_GUID        $($config.Types.Guid)         NOT NULL,
    PHOTO                $($config.Types.Binary)       NULL,
    -- SQL Server's own version stamp: unique and increasing across the database, maintained without a
    -- trigger, and discovered by JIM as a Binary attribute. The Delta.RowversionWatermark row names it
    -- as the watermark column to prove the Binary watermark round-trips.
    ROW_VERSION          rowversion                    NOT NULL
);
GO

-- A view over the same rows, so the matrix can prove a view-backed Object Type imports identically to
-- a table-backed one (and that its anchor stays read-only, views being unwritable).
CREATE VIEW hr.V_EMPLOYEES AS
    SELECT EMPLOYEE_ID, EMPLOYEE_NUMBER, FIRST_NAME, LAST_NAME, EMAIL, DEPARTMENT,
           MANAGER_EMPLOYEE_ID, FTE, IS_ACTIVE, START_DATE, LAST_MODIFIED, HIRED_AT, EMPLOYEE_GUID
    FROM hr.EMPLOYEES;
GO

-- Multi-valued attributes come from a related table joined on the parent anchor.
CREATE TABLE hr.EMPLOYEE_PHONES (
    PHONE_ID       $($config.Types.Anchor)       NOT NULL PRIMARY KEY,
    EMPLOYEE_ID    $($config.Types.Integer)      NOT NULL,
    PHONE_NUMBER   $($config.Types.Text)         NOT NULL,
    LAST_MODIFIED  $($config.Types.ZonelessDate) NOT NULL DEFAULT SYSUTCDATETIME(),
    ROW_VERSION    rowversion                    NOT NULL,
    CONSTRAINT FK_PHONES_EMPLOYEE FOREIGN KEY (EMPLOYEE_ID) REFERENCES hr.EMPLOYEES (EMPLOYEE_ID)
);
GO

-- The change-log Delta Import mode's source: the only mode that observes a deletion. The shape is the
-- one docs/connectors/jim-sql-connector-delta-import-change-log.md prescribes: an identity sequence as
-- the watermark, the anchor, a change type, and a timestamp JIM ignores.
CREATE TABLE hr.IDM_CHANGE_LOG (
    CHANGE_ID    $($config.Types.Anchor)       NOT NULL PRIMARY KEY,
    EMPLOYEE_ID  $($config.Types.Integer)      NOT NULL,
    CHANGE_TYPE  nchar(1)                      NOT NULL,
    CHANGED_AT   $($config.Types.ZonelessDate) NOT NULL DEFAULT SYSUTCDATETIME()
);
GO

-- The view's own change log, keyed on EMPLOYEE_ID: PersonView is anchored on the view's own key, the
-- same integer key space as Person, which is exactly the coexistence the matrix proves (#1285).
-- Written by the same triggers as IDM_CHANGE_LOG, logging the anchor as the view exposes it, which is
-- what the guide says to do for a view-backed Object Type.
CREATE TABLE hr.V_EMPLOYEES_CHANGE_LOG (
    CHANGE_ID    $($config.Types.Anchor)       NOT NULL PRIMARY KEY,
    EMPLOYEE_ID  int                           NOT NULL,
    CHANGE_TYPE  nchar(1)                      NOT NULL,
    CHANGED_AT   $($config.Types.ZonelessDate) NOT NULL DEFAULT SYSUTCDATETIME()
);
GO

-- The triggers the two Delta Import guides prescribe, verbatim in shape: the change-log triggers write
-- one row per changed employee (a related-table change is an update to its parent), and the
-- last-modified triggers move the watermark column on update. Created before the rows are seeded, so
-- the seeded population's creation entries come from the trigger rather than from a hand-written
-- insert that could drift from what the trigger writes.
CREATE TRIGGER hr.TR_EMPLOYEES_IDM_CHANGE_LOG
ON hr.EMPLOYEES
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    -- Inserts and updates: rows in "inserted"; an update also has the row in "deleted".
    INSERT INTO hr.IDM_CHANGE_LOG (EMPLOYEE_ID, CHANGE_TYPE)
    SELECT i.EMPLOYEE_ID, CASE WHEN d.EMPLOYEE_ID IS NULL THEN 'I' ELSE 'U' END
    FROM inserted AS i
    LEFT JOIN deleted AS d ON d.EMPLOYEE_ID = i.EMPLOYEE_ID;

    INSERT INTO hr.V_EMPLOYEES_CHANGE_LOG (EMPLOYEE_ID, CHANGE_TYPE)
    SELECT i.EMPLOYEE_ID, CASE WHEN d.EMPLOYEE_ID IS NULL THEN 'I' ELSE 'U' END
    FROM inserted AS i
    LEFT JOIN deleted AS d ON d.EMPLOYEE_ID = i.EMPLOYEE_ID;

    -- Deletes: rows in "deleted" with no counterpart in "inserted".
    INSERT INTO hr.IDM_CHANGE_LOG (EMPLOYEE_ID, CHANGE_TYPE)
    SELECT d.EMPLOYEE_ID, 'D'
    FROM deleted AS d
    LEFT JOIN inserted AS i ON i.EMPLOYEE_ID = d.EMPLOYEE_ID
    WHERE i.EMPLOYEE_ID IS NULL;

    INSERT INTO hr.V_EMPLOYEES_CHANGE_LOG (EMPLOYEE_ID, CHANGE_TYPE)
    SELECT d.EMPLOYEE_ID, 'D'
    FROM deleted AS d
    LEFT JOIN inserted AS i ON i.EMPLOYEE_ID = d.EMPLOYEE_ID
    WHERE i.EMPLOYEE_ID IS NULL;
END;
GO

-- A related table's change is a change to its parent.
CREATE TRIGGER hr.TR_EMPLOYEE_PHONES_IDM_CHANGE_LOG
ON hr.EMPLOYEE_PHONES
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO hr.IDM_CHANGE_LOG (EMPLOYEE_ID, CHANGE_TYPE)
    SELECT EMPLOYEE_ID, 'U' FROM inserted
    UNION
    SELECT EMPLOYEE_ID, 'U' FROM deleted;
END;
GO

CREATE TRIGGER hr.TR_EMPLOYEES_LAST_MODIFIED
ON hr.EMPLOYEES
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE e SET LAST_MODIFIED = SYSUTCDATETIME()
    FROM hr.EMPLOYEES AS e
    INNER JOIN inserted AS i ON i.EMPLOYEE_ID = e.EMPLOYEE_ID;
END;
GO

CREATE TRIGGER hr.TR_EMPLOYEE_PHONES_LAST_MODIFIED
ON hr.EMPLOYEE_PHONES
AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE p SET LAST_MODIFIED = SYSUTCDATETIME()
    FROM hr.EMPLOYEE_PHONES AS p
    INNER JOIN inserted AS i ON i.PHONE_ID = p.PHONE_ID;
END;
GO

-- Export target with a database-generated key, returned as the external ID via OUTPUT INSERTED.
-- The IDENTITY starts at 1, so generated keys deliberately overlap the seeded EMPLOYEE_ID range:
-- reference resolution is scoped by Object Type (#1285), so the overlap is harmless, and before #1285
-- the seed started at 1,000,000 to work around the flat lookup that made it fatal. It is the database
-- that authors the key, which is all the Export.Create row asserts.
CREATE TABLE hr.APP_USERS (
    ID            int IDENTITY(1,1)             NOT NULL PRIMARY KEY,
    USER_NAME     $($config.Types.Text)         NOT NULL,
    DISPLAY_NAME  $($config.Types.Text)         NULL,
    EMAIL         $($config.Types.Text)         NULL,
    MANAGER_ID    $($config.Types.Integer)      NULL,
    FTE           $($config.Types.Decimal)      NULL,
    IS_ENABLED    $($config.Types.Boolean)      NOT NULL,
    STARTS_ON     $($config.Types.ZonelessDate) NULL,
    STARTS_AT     $($config.Types.OffsetDate)   NULL
);
GO

CREATE TABLE hr.APP_USER_ROLES (
    ROLE_ID        $($config.Types.Anchor)       NOT NULL PRIMARY KEY,
    USER_ID        $($config.Types.Integer)      NOT NULL,
    ROLE_NAME      $($config.Types.Text)         NOT NULL,
    CONSTRAINT FK_ROLES_USER FOREIGN KEY (USER_ID) REFERENCES hr.APP_USERS (ID) ON DELETE CASCADE
);
GO

-- Export target with a natural primary key, which JIM must author itself (WritableOnCreate).
CREATE TABLE hr.APP_ACCOUNTS_NATURAL (
    ACCOUNT_CODE  $($config.Types.NaturalAnchor) NOT NULL PRIMARY KEY,
    DISPLAY_NAME  $($config.Types.Text)          NULL,
    IS_ENABLED    $($config.Types.Boolean)       NOT NULL
);
GO

-- The export targets carry no watermark column and no change log. Nothing outside JIM writes to them,
-- and the Connected Systems that select them never run a Delta Import; the delta-mode requirements
-- apply to the Object Types selected for synchronisation on a Connected System that has a mode set
-- (#1424), which is only the identity tables above.

CREATE TABLE hr.JIM_SEED_MANIFEST (
    SEED_HASH  nvarchar(64) NOT NULL PRIMARY KEY,
    ROW_COUNT  int          NOT NULL,
    SEEDED_AT  datetime2(3) NOT NULL
);
GO

$(New-SqlServerSourceRowInserts -Rows $Rows)

INSERT INTO hr.JIM_SEED_MANIFEST (SEED_HASH, ROW_COUNT, SEEDED_AT)
VALUES ('{0}', $Rows, SYSUTCDATETIME());
GO

SELECT 'SEEDED' AS Result, COUNT(*) AS Employees FROM hr.EMPLOYEES;
GO
"@
}

function New-OracleSourceRowInserts {
    <#
    .SYNOPSIS
        The Oracle sibling of New-SqlServerSourceRowInserts; same one-authoring rationale.
    #>
    param([int]$Rows)

    return @"
-- Set-based generation. CONNECT BY LEVEL against DUAL is Oracle's generated series.
INSERT INTO EMPLOYEES
    (EMPLOYEE_ID, EMPLOYEE_NUMBER, FIRST_NAME, LAST_NAME, EMAIL, DEPARTMENT, MANAGER_EMPLOYEE_ID,
     HEADCOUNT, FTE, IS_ACTIVE, START_DATE, LAST_MODIFIED, HIRED_AT, HIRED_AT_LOCAL, EMPLOYEE_GUID, PHOTO)
SELECT
    n,
    '$($config.EmployeeNumberPrefix)' || LPAD(TO_CHAR(n), 8, '0'),
    DECODE(MOD(n, 8), 0, 'Ada', 1, 'Bram', 2, 'Cleo', 3, 'Dara', 4, 'Emil', 5, 'Fern', 6, 'Gita', 'Hugo'),
    DECODE(MOD(n, 6), 0, 'Ashcroft', 1, 'Brandt', 2, 'Calder', 3, 'Duquesne', 4, 'Ellery', 'Fairhurst'),
    'user' || TO_CHAR(n) || '@panoply.local',
    DECODE(MOD(n, 4), 0, 'Engineering', 1, 'Finance', 2, 'Operations', 'Research'),
    CASE WHEN n > 10 THEN MOD(n, 10) + 1 ELSE NULL END,
    n * 1000000000,
    0.25 + (MOD(n, 4) * 0.25),
    CASE WHEN MOD(n, 7) = 0 THEN 0 ELSE 1 END,
    TIMESTAMP '$baseDate 00:00:00' + NUMTODSINTERVAL(n, 'DAY'),
    TIMESTAMP '$baseDate 00:00:00' + NUMTODSINTERVAL(n, 'MINUTE'),
    FROM_TZ(TIMESTAMP '$baseDate 00:00:00' + NUMTODSINTERVAL(n, 'MINUTE'), '-05:00'),
    TIMESTAMP '$baseDate 00:00:00' + NUMTODSINTERVAL(n, 'MINUTE'),
    -- Oracle stores a GUID in RAW(16) big-endian (RFC 4122), so the hex here is the same identifier
    -- SQL Server's uniqueidentifier column holds for the same row.
    HEXTORAW(LPAD(TO_CHAR(n), 8, '0') || '0000' || '4000' || '8000' || '000000000000'),
    UTL_RAW.CAST_FROM_NUMBER(n)
FROM (SELECT LEVEL AS n FROM DUAL CONNECT BY LEVEL <= $Rows)
/

INSERT INTO EMPLOYEE_PHONES (EMPLOYEE_ID, PHONE_NUMBER, LAST_MODIFIED)
SELECT EMPLOYEE_ID, '+44 20 7000 ' || LPAD(TO_CHAR(EMPLOYEE_ID), 4, '0'), LAST_MODIFIED FROM EMPLOYEES
/

INSERT INTO EMPLOYEE_PHONES (EMPLOYEE_ID, PHONE_NUMBER, LAST_MODIFIED)
SELECT EMPLOYEE_ID, '+44 161 496 ' || LPAD(TO_CHAR(EMPLOYEE_ID), 4, '0'), LAST_MODIFIED
FROM EMPLOYEES WHERE MOD(EMPLOYEE_ID, 3) = 0
/

-- The change logs are not seeded by hand: the triggers write the creation entries as the rows go in;
-- see the SQL Server script.
"@
}

function Get-OracleJimTestAccountScript {
    <#
    .SYNOPSIS
        Keep JIMTEST, the account JIM logs in as, able to log in however long the database is kept.
    .DESCRIPTION
        The AD lab keeps the oracle-data volume between runs, so the database outlives the DEFAULT
        profile's limits: its SYSTEM account was found locked. A profile with no lockout and no expiry
        stops that happening to JIMTEST, and setting the password again clears an expiry that already
        has. Both the seed and the reset run it, so a database the seed skips is put right too.
    #>
    return @"
DECLARE
    profile_exists NUMBER;
BEGIN
    SELECT COUNT(*) INTO profile_exists FROM DBA_PROFILES WHERE PROFILE = 'JIM_TEST_ACCOUNT';
    IF profile_exists = 0 THEN
        EXECUTE IMMEDIATE 'CREATE PROFILE JIM_TEST_ACCOUNT LIMIT FAILED_LOGIN_ATTEMPTS UNLIMITED PASSWORD_LIFE_TIME UNLIMITED';
    END IF;
    EXECUTE IMMEDIATE 'ALTER USER JIMTEST IDENTIFIED BY "$($config.Password)" PROFILE JIM_TEST_ACCOUNT ACCOUNT UNLOCK';
END;
/
"@
}

function Get-OracleSessionEncryptionRecordScript {
    <#
    .SYNOPSIS
        Record what each JIMTEST session negotiated, so the matrix can prove JIM's connections were encrypted.
    .DESCRIPTION
        Native Network Encryption leaves no trace in anything JIM reads back: an encrypted session and a
        plain one import the same rows. So a logon trigger writes each JIMTEST session's negotiated
        encryption and checksumming adapters (from V$SESSION_CONNECT_INFO) into a table, and the
        Connection.OracleEncryption row reads it. JIM opens no pool, so its sessions are gone before
        anything could inspect them afterwards; recording at logon is the only point they can be seen.

        The table and trigger live in JIM_S16_AUDIT, a schema-only account no one can log in as, so
        nothing JIM discovers or writes can touch them. The trigger never stops a logon: a failure to
        record is swallowed, and the row then fails for finding no encrypted session, which is the loud
        place for it. A trigger that does not compile would refuse every JIMTEST logon instead, so its
        status is checked here and the seed fails on it.

        Both the seed and the reset run this, and both empty the table, so the row sees this run's
        sessions only.
    #>
    return @"
DECLARE
    object_count NUMBER;
BEGIN
    SELECT COUNT(*) INTO object_count FROM ALL_USERS WHERE USERNAME = 'JIM_S16_AUDIT';
    IF object_count = 0 THEN
        EXECUTE IMMEDIATE 'CREATE USER JIM_S16_AUDIT NO AUTHENTICATION';
    END IF;
    EXECUTE IMMEDIATE 'GRANT ADMINISTER DATABASE TRIGGER TO JIM_S16_AUDIT';
    -- Granted directly, not through a role: a definer's-rights trigger cannot use a role's privileges.
    EXECUTE IMMEDIATE 'GRANT SELECT ON SYS.V_`$SESSION_CONNECT_INFO TO JIM_S16_AUDIT';
    EXECUTE IMMEDIATE 'ALTER USER JIM_S16_AUDIT QUOTA 10M ON USERS';

    SELECT COUNT(*) INTO object_count FROM DBA_TABLES WHERE OWNER = 'JIM_S16_AUDIT' AND TABLE_NAME = 'SESSION_ENCRYPTION';
    IF object_count = 0 THEN
        EXECUTE IMMEDIATE 'CREATE TABLE JIM_S16_AUDIT.SESSION_ENCRYPTION (LOGGED_AT TIMESTAMP DEFAULT SYSTIMESTAMP NOT NULL, ENCRYPTION VARCHAR2(30), CHECKSUM VARCHAR2(30))';
    END IF;
END;
/

-- ENCRYPTION and CHECKSUM hold the adapter's name (AES256, SHA256), or NULL where nothing was negotiated.
-- An autonomous transaction, because the logon's own transaction belongs to JIM, which may roll it back.
CREATE OR REPLACE TRIGGER JIM_S16_AUDIT.RECORD_SESSION_ENCRYPTION
AFTER LOGON ON DATABASE
DECLARE
    PRAGMA AUTONOMOUS_TRANSACTION;
BEGIN
    IF SYS_CONTEXT('USERENV', 'SESSION_USER') = 'JIMTEST' THEN
        INSERT INTO JIM_S16_AUDIT.SESSION_ENCRYPTION (ENCRYPTION, CHECKSUM)
        SELECT MAX(CASE WHEN NETWORK_SERVICE_BANNER LIKE '% Encryption service adapter%' THEN REGEXP_SUBSTR(NETWORK_SERVICE_BANNER, '^\S+') END),
               MAX(CASE WHEN NETWORK_SERVICE_BANNER LIKE '% Crypto-checksumming service adapter%' THEN REGEXP_SUBSTR(NETWORK_SERVICE_BANNER, '^\S+') END)
          FROM V`$SESSION_CONNECT_INFO
         WHERE SID = SYS_CONTEXT('USERENV', 'SID');
        COMMIT;
    END IF;
EXCEPTION
    WHEN OTHERS THEN
        ROLLBACK;
END;
/

DECLARE
    trigger_status VARCHAR2(10);
BEGIN
    SELECT STATUS INTO trigger_status FROM DBA_OBJECTS
     WHERE OWNER = 'JIM_S16_AUDIT' AND OBJECT_NAME = 'RECORD_SESSION_ENCRYPTION';
    IF trigger_status <> 'VALID' THEN
        RAISE_APPLICATION_ERROR(-20001, 'The session encryption logon trigger is ' || trigger_status || '; it would refuse every JIMTEST logon.');
    END IF;
END;
/

DELETE FROM JIM_S16_AUDIT.SESSION_ENCRYPTION;
COMMIT;
"@
}

function New-OracleSeedScript {
    param([int]$Rows)

    # WHENEVER SQLERROR EXIT FAILURE is what makes a broken seed fail the script rather than scroll past.
    # The drops are wrapped because Oracle has no DROP ... IF EXISTS and a missing object is not an error
    # worth stopping for on a first run.
    return @"
WHENEVER SQLERROR EXIT FAILURE
SET DEFINE OFF
SET SERVEROUTPUT ON
SET FEEDBACK OFF

-- The application schema JIM connects as. Created by SYS, which is who this script runs as.
DECLARE
    user_exists NUMBER;
BEGIN
    SELECT COUNT(*) INTO user_exists FROM ALL_USERS WHERE USERNAME = 'JIMTEST';
    IF user_exists = 0 THEN
        EXECUTE IMMEDIATE 'CREATE USER JIMTEST IDENTIFIED BY "$($config.Password)"';
    END IF;
    -- Least privilege is the documented deployment guidance, but a test schema has to be able to build
    -- itself; UNLIMITED TABLESPACE is what lets the 500,000-row seed fit.
    EXECUTE IMMEDIATE 'GRANT CREATE SESSION, CREATE TABLE, CREATE VIEW, CREATE SEQUENCE, CREATE TRIGGER, UNLIMITED TABLESPACE TO JIMTEST';
END;
/

$(Get-OracleJimTestAccountScript)

$(Get-OracleSessionEncryptionRecordScript)

-- Everything from here builds inside JIMTEST's own schema.
ALTER SESSION SET CURRENT_SCHEMA = JIMTEST;

BEGIN
    FOR t IN (SELECT table_name FROM ALL_TABLES WHERE OWNER = 'JIMTEST') LOOP
        EXECUTE IMMEDIATE 'DROP TABLE JIMTEST."' || t.table_name || '" CASCADE CONSTRAINTS PURGE';
    END LOOP;
    FOR v IN (SELECT view_name FROM ALL_VIEWS WHERE OWNER = 'JIMTEST') LOOP
        EXECUTE IMMEDIATE 'DROP VIEW JIMTEST."' || v.view_name || '"';
    END LOOP;
    FOR s IN (SELECT sequence_name FROM ALL_SEQUENCES WHERE SEQUENCE_OWNER = 'JIMTEST') LOOP
        EXECUTE IMMEDIATE 'DROP SEQUENCE JIMTEST."' || s.sequence_name || '"';
    END LOOP;
END;
/

CREATE TABLE EMPLOYEES (
    EMPLOYEE_ID          $($config.Types.Integer)      NOT NULL PRIMARY KEY,
    EMPLOYEE_NUMBER      $($config.Types.NaturalAnchor) NOT NULL,
    FIRST_NAME           $($config.Types.Text)         NOT NULL,
    LAST_NAME            $($config.Types.Text)         NOT NULL,
    EMAIL                $($config.Types.Text)         NOT NULL,
    DEPARTMENT           $($config.Types.Text)         NOT NULL,
    MANAGER_EMPLOYEE_ID  $($config.Types.Integer),
    HEADCOUNT            $($config.Types.BigInteger)   NOT NULL,
    FTE                  $($config.Types.Decimal)      NOT NULL,
    IS_ACTIVE            $($config.Types.Boolean)      NOT NULL,
    START_DATE           $($config.Types.ZonelessDate) NOT NULL,
    -- The Watermark Column mode's column, defaulted on insert and moved by a trigger on update, as
    -- docs/connectors/jim-sql-connector-delta-import-watermark.md prescribes.
    LAST_MODIFIED        $($config.Types.ZonelessDate) DEFAULT SYSTIMESTAMP NOT NULL,
    HIRED_AT             $($config.Types.OffsetDate)   NOT NULL,
    -- Oracle's third date and time shape, which has no SQL Server equivalent. The catalogue reports it
    -- as offset-carrying; what ODP.NET returns for it is what the matrix is here to establish.
    HIRED_AT_LOCAL       $($config.LocalZoneDateColumn) NOT NULL,
    EMPLOYEE_GUID        $($config.Types.Guid)         NOT NULL,
    PHOTO                $($config.Types.Binary)
)
/

CREATE VIEW V_EMPLOYEES AS
    SELECT EMPLOYEE_ID, EMPLOYEE_NUMBER, FIRST_NAME, LAST_NAME, EMAIL, DEPARTMENT,
           MANAGER_EMPLOYEE_ID, FTE, IS_ACTIVE, START_DATE, LAST_MODIFIED, HIRED_AT, EMPLOYEE_GUID
    FROM EMPLOYEES
/

CREATE TABLE EMPLOYEE_PHONES (
    PHONE_ID       $($config.Types.Integer) GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
    EMPLOYEE_ID    $($config.Types.Integer)      NOT NULL,
    PHONE_NUMBER   $($config.Types.Text)         NOT NULL,
    LAST_MODIFIED  $($config.Types.ZonelessDate) DEFAULT SYSTIMESTAMP NOT NULL,
    CONSTRAINT FK_PHONES_EMPLOYEE FOREIGN KEY (EMPLOYEE_ID) REFERENCES EMPLOYEES (EMPLOYEE_ID)
)
/

-- The change-log Delta Import mode's source, in the shape the guide prescribes; see the SQL Server
-- script for the commentary.
CREATE TABLE IDM_CHANGE_LOG (
    CHANGE_ID    $($config.Types.Integer) GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
    EMPLOYEE_ID  $($config.Types.Integer)      NOT NULL,
    CHANGE_TYPE  CHAR(1)                       NOT NULL,
    CHANGED_AT   $($config.Types.ZonelessDate) DEFAULT SYSTIMESTAMP NOT NULL
)
/

-- The view's own change log, keyed on EMPLOYEE_ID; see the SQL Server script for the commentary (#1285).
CREATE TABLE V_EMPLOYEES_CHANGE_LOG (
    CHANGE_ID    $($config.Types.Integer) GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
    EMPLOYEE_ID  $($config.Types.Integer)      NOT NULL,
    CHANGE_TYPE  CHAR(1)                       NOT NULL,
    CHANGED_AT   $($config.Types.ZonelessDate) DEFAULT SYSTIMESTAMP NOT NULL
)
/

-- The triggers the two Delta Import guides prescribe; see the SQL Server script for the commentary.
CREATE OR REPLACE TRIGGER TRG_EMPLOYEES_IDM_CHANGE_LOG
AFTER INSERT OR UPDATE OR DELETE ON EMPLOYEES
FOR EACH ROW
BEGIN
    IF INSERTING THEN
        INSERT INTO IDM_CHANGE_LOG (EMPLOYEE_ID, CHANGE_TYPE) VALUES (:NEW.EMPLOYEE_ID, 'I');
        INSERT INTO V_EMPLOYEES_CHANGE_LOG (EMPLOYEE_ID, CHANGE_TYPE) VALUES (:NEW.EMPLOYEE_ID, 'I');
    ELSIF UPDATING THEN
        INSERT INTO IDM_CHANGE_LOG (EMPLOYEE_ID, CHANGE_TYPE) VALUES (:NEW.EMPLOYEE_ID, 'U');
        INSERT INTO V_EMPLOYEES_CHANGE_LOG (EMPLOYEE_ID, CHANGE_TYPE) VALUES (:NEW.EMPLOYEE_ID, 'U');
    ELSE
        INSERT INTO IDM_CHANGE_LOG (EMPLOYEE_ID, CHANGE_TYPE) VALUES (:OLD.EMPLOYEE_ID, 'D');
        INSERT INTO V_EMPLOYEES_CHANGE_LOG (EMPLOYEE_ID, CHANGE_TYPE) VALUES (:OLD.EMPLOYEE_ID, 'D');
    END IF;
END;
/

-- A related table's change is a change to its parent.
CREATE OR REPLACE TRIGGER TRG_EMPLOYEE_PHONES_IDM_CHANGE_LOG
AFTER INSERT OR UPDATE OR DELETE ON EMPLOYEE_PHONES
FOR EACH ROW
BEGIN
    INSERT INTO IDM_CHANGE_LOG (EMPLOYEE_ID, CHANGE_TYPE)
    VALUES (COALESCE(:NEW.EMPLOYEE_ID, :OLD.EMPLOYEE_ID), 'U');
END;
/

CREATE OR REPLACE TRIGGER TRG_EMPLOYEES_LAST_MODIFIED
BEFORE UPDATE ON EMPLOYEES
FOR EACH ROW
BEGIN
    :NEW.LAST_MODIFIED := SYSTIMESTAMP;
END;
/

CREATE OR REPLACE TRIGGER TRG_EMPLOYEE_PHONES_LAST_MODIFIED
BEFORE UPDATE ON EMPLOYEE_PHONES
FOR EACH ROW
BEGIN
    :NEW.LAST_MODIFIED := SYSTIMESTAMP;
END;
/

-- Export target with a sequence-generated key, returned via RETURNING ... INTO an output parameter.
-- The identity starts at 1, so generated keys deliberately overlap the seeded EMPLOYEE_ID range; see
-- the SQL Server script for why that is now harmless (#1285).
CREATE TABLE APP_USERS (
    ID            $($config.Types.Integer) GENERATED BY DEFAULT AS IDENTITY (START WITH 1) PRIMARY KEY,
    USER_NAME     $($config.Types.Text)         NOT NULL,
    DISPLAY_NAME  $($config.Types.Text),
    EMAIL         $($config.Types.Text),
    MANAGER_ID    $($config.Types.Integer),
    FTE           $($config.Types.Decimal),
    IS_ENABLED    $($config.Types.Boolean)      NOT NULL,
    STARTS_ON     $($config.Types.ZonelessDate),
    STARTS_AT     $($config.Types.OffsetDate)
)
/

CREATE TABLE APP_USER_ROLES (
    ROLE_ID        $($config.Types.Integer) GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
    USER_ID        $($config.Types.Integer)      NOT NULL,
    ROLE_NAME      $($config.Types.Text)         NOT NULL,
    CONSTRAINT FK_ROLES_USER FOREIGN KEY (USER_ID) REFERENCES APP_USERS (ID) ON DELETE CASCADE
)
/

CREATE TABLE APP_ACCOUNTS_NATURAL (
    ACCOUNT_CODE  $($config.Types.NaturalAnchor) NOT NULL PRIMARY KEY,
    DISPLAY_NAME  $($config.Types.Text),
    IS_ENABLED    $($config.Types.Boolean)       NOT NULL
)
/

-- The RAW(16) anchor table. This exists for Oracle alone and is the reason the matrix has an Oracle
-- specific row: a key that is 16 opaque bytes defaulted from SYS_GUID() is what proves both that the
-- driver hands a RAW(16) back as bytes on import, and that a generated one comes back from
-- RETURNING ... INTO on export.
CREATE TABLE GUID_KEYED_PEOPLE (
    PERSON_ID      $($config.Types.Guid) DEFAULT SYS_GUID() NOT NULL PRIMARY KEY,
    FULL_NAME      $($config.Types.Text) NOT NULL,
    DEPARTMENT     $($config.Types.Text)
)
/

-- The export targets carry no watermark column and no change log; see the SQL Server script (#1424).

CREATE TABLE JIM_SEED_MANIFEST (
    SEED_HASH  VARCHAR2(64) NOT NULL PRIMARY KEY,
    ROW_COUNT  NUMBER(10)   NOT NULL,
    SEEDED_AT  TIMESTAMP(3) NOT NULL
)
/

$(New-OracleSourceRowInserts -Rows $Rows)

-- Three rows whose keys the database authors, so an import of a RAW(16) anchor has something to read
-- before any export has run.
INSERT INTO GUID_KEYED_PEOPLE (FULL_NAME, DEPARTMENT)
SELECT 'Guid Person ' || TO_CHAR(n), 'Research' FROM (SELECT LEVEL AS n FROM DUAL CONNECT BY LEVEL <= 3)
/

INSERT INTO JIM_SEED_MANIFEST (SEED_HASH, ROW_COUNT, SEEDED_AT)
VALUES ('{0}', $Rows, SYS_EXTRACT_UTC(SYSTIMESTAMP))
/

COMMIT
/

SET FEEDBACK ON
SELECT 'SEEDED' AS RESULT, COUNT(*) AS EMPLOYEES FROM EMPLOYEES;
EXIT SUCCESS
"@
}

function New-PostgresSourceRowInserts {
    <#
    .SYNOPSIS
        The PostgreSQL sibling of New-SqlServerSourceRowInserts; same one-authoring rationale.
    #>
    param([int]$Rows)

    return @"
INSERT INTO EMPLOYEES
    (EMPLOYEE_ID, EMPLOYEE_NUMBER, FIRST_NAME, LAST_NAME, EMAIL, DEPARTMENT, MANAGER_EMPLOYEE_ID,
     HEADCOUNT, FTE, IS_ACTIVE, START_DATE, LAST_MODIFIED, HIRED_AT, EMPLOYEE_GUID, PHOTO)
SELECT
    n,
    '$($config.EmployeeNumberPrefix)' || lpad(n::text, 8, '0'),
    (ARRAY['Ada', 'Bram', 'Cleo', 'Dara', 'Emil', 'Fern', 'Gita', 'Hugo'])[(n % 8) + 1],
    (ARRAY['Ashcroft', 'Brandt', 'Calder', 'Duquesne', 'Ellery', 'Fairhurst'])[(n % 6) + 1],
    'user' || n || '@panoply.local',
    (ARRAY['Engineering', 'Finance', 'Operations', 'Research'])[(n % 4) + 1],
    CASE WHEN n > 10 THEN (n % 10) + 1 END,
    n::bigint * 1000000000,
    0.25 + ((n % 4) * 0.25),
    (n % 7) <> 0,
    TIMESTAMP '$baseDate' + make_interval(days => n),
    TIMESTAMP '$baseDate' + make_interval(mins => n),
    (TIMESTAMP '$baseDate' + make_interval(mins => n)) AT TIME ZONE INTERVAL '-05:00',
    (lpad(n::text, 8, '0') || '-0000-4000-8000-000000000000')::uuid,
    decode(lpad(to_hex(n), 8, '0'), 'hex')
FROM generate_series(1, $Rows) AS n;

INSERT INTO EMPLOYEE_PHONES (EMPLOYEE_ID, PHONE_NUMBER, LAST_MODIFIED)
SELECT EMPLOYEE_ID, '+44 20 7000 ' || right('0000' || EMPLOYEE_ID, 4), LAST_MODIFIED FROM EMPLOYEES;

INSERT INTO EMPLOYEE_PHONES (EMPLOYEE_ID, PHONE_NUMBER, LAST_MODIFIED)
SELECT EMPLOYEE_ID, '+44 161 496 ' || right('0000' || EMPLOYEE_ID, 4), LAST_MODIFIED
FROM EMPLOYEES WHERE EMPLOYEE_ID % 3 = 0;

-- The change logs are not seeded by hand: the triggers write the creation entries as the rows go in;
-- see the SQL Server script.
"@
}

function New-PostgresSeedScript {
    param([int]$Rows)

    # Names are left unquoted, which is how most PostgreSQL schemas are written and which folds them to
    # lower case. Dollar signs in the function bodies are escaped from PowerShell with a backtick.
    return @"
-- A default every session inherits unless it asks otherwise, and nothing like the Connected System's
-- Database Time Zone or UTC: a connection that did not pin its own would compare dates hours out.
ALTER ROLE jimtest SET timezone = 'America/New_York';
SET client_min_messages = warning;

DROP SCHEMA IF EXISTS hr CASCADE;
CREATE SCHEMA hr;
SET search_path = hr;

CREATE TABLE EMPLOYEES (
    EMPLOYEE_ID          $($config.Types.Integer)      NOT NULL PRIMARY KEY,
    EMPLOYEE_NUMBER      $($config.Types.NaturalAnchor) NOT NULL,
    FIRST_NAME           $($config.Types.Text)         NOT NULL,
    LAST_NAME            $($config.Types.Text)         NOT NULL,
    EMAIL                $($config.Types.Text)         NOT NULL,
    DEPARTMENT           $($config.Types.Text)         NOT NULL,
    MANAGER_EMPLOYEE_ID  $($config.Types.Integer),
    HEADCOUNT            $($config.Types.BigInteger)   NOT NULL,
    FTE                  $($config.Types.Decimal)      NOT NULL,
    IS_ACTIVE            $($config.Types.Boolean)      NOT NULL,
    START_DATE           $($config.Types.ZonelessDate) NOT NULL,
    LAST_MODIFIED        $($config.Types.ZonelessDate) NOT NULL DEFAULT (clock_timestamp() AT TIME ZONE 'UTC'),
    HIRED_AT             $($config.Types.OffsetDate)   NOT NULL,
    EMPLOYEE_GUID        $($config.Types.Guid)         NOT NULL,
    PHOTO                $($config.Types.Binary)
);

CREATE VIEW V_EMPLOYEES AS
    SELECT EMPLOYEE_ID, EMPLOYEE_NUMBER, FIRST_NAME, LAST_NAME, EMAIL, DEPARTMENT,
           MANAGER_EMPLOYEE_ID, FTE, IS_ACTIVE, START_DATE, LAST_MODIFIED, HIRED_AT, EMPLOYEE_GUID
    FROM EMPLOYEES;

CREATE TABLE EMPLOYEE_PHONES (
    PHONE_ID       $($config.Types.Anchor)       PRIMARY KEY,
    EMPLOYEE_ID    $($config.Types.Integer)      NOT NULL REFERENCES EMPLOYEES (EMPLOYEE_ID),
    PHONE_NUMBER   $($config.Types.Text)         NOT NULL,
    LAST_MODIFIED  $($config.Types.ZonelessDate) NOT NULL DEFAULT (clock_timestamp() AT TIME ZONE 'UTC')
);

-- The change logs, in the shape the guide prescribes; see the SQL Server script for the commentary.
CREATE TABLE IDM_CHANGE_LOG (
    CHANGE_ID    $($config.Types.Anchor)       PRIMARY KEY,
    EMPLOYEE_ID  $($config.Types.Integer)      NOT NULL,
    CHANGE_TYPE  char(1)                       NOT NULL,
    CHANGED_AT   timestamptz                   NOT NULL DEFAULT clock_timestamp()
);

CREATE TABLE V_EMPLOYEES_CHANGE_LOG (
    CHANGE_ID    $($config.Types.Anchor)       PRIMARY KEY,
    EMPLOYEE_ID  $($config.Types.Integer)      NOT NULL,
    CHANGE_TYPE  char(1)                       NOT NULL,
    CHANGED_AT   timestamptz                   NOT NULL DEFAULT clock_timestamp()
);

-- The triggers the two Delta Import guides prescribe; see the SQL Server script for the commentary.
CREATE FUNCTION LOG_EMPLOYEE_CHANGE() RETURNS trigger LANGUAGE plpgsql AS `$`$
DECLARE
    CHANGED_ID integer := CASE WHEN TG_OP = 'DELETE' THEN OLD.EMPLOYEE_ID ELSE NEW.EMPLOYEE_ID END;
    CHANGE char(1) := CASE TG_OP WHEN 'INSERT' THEN 'I' WHEN 'UPDATE' THEN 'U' ELSE 'D' END;
BEGIN
    INSERT INTO hr.IDM_CHANGE_LOG (EMPLOYEE_ID, CHANGE_TYPE) VALUES (CHANGED_ID, CHANGE);
    INSERT INTO hr.V_EMPLOYEES_CHANGE_LOG (EMPLOYEE_ID, CHANGE_TYPE) VALUES (CHANGED_ID, CHANGE);
    RETURN NULL;
END;
`$`$;

CREATE TRIGGER TR_EMPLOYEES_IDM_CHANGE_LOG AFTER INSERT OR UPDATE OR DELETE ON EMPLOYEES
    FOR EACH ROW EXECUTE FUNCTION LOG_EMPLOYEE_CHANGE();

-- A related table's change is a change to its parent.
CREATE FUNCTION LOG_EMPLOYEE_PHONE_CHANGE() RETURNS trigger LANGUAGE plpgsql AS `$`$
BEGIN
    INSERT INTO hr.IDM_CHANGE_LOG (EMPLOYEE_ID, CHANGE_TYPE)
    VALUES (CASE WHEN TG_OP = 'DELETE' THEN OLD.EMPLOYEE_ID ELSE NEW.EMPLOYEE_ID END, 'U');
    RETURN NULL;
END;
`$`$;

CREATE TRIGGER TR_EMPLOYEE_PHONES_IDM_CHANGE_LOG AFTER INSERT OR UPDATE OR DELETE ON EMPLOYEE_PHONES
    FOR EACH ROW EXECUTE FUNCTION LOG_EMPLOYEE_PHONE_CHANGE();

CREATE FUNCTION SET_LAST_MODIFIED() RETURNS trigger LANGUAGE plpgsql AS `$`$
BEGIN
    NEW.LAST_MODIFIED := clock_timestamp() AT TIME ZONE 'UTC';
    RETURN NEW;
END;
`$`$;

CREATE TRIGGER TR_EMPLOYEES_LAST_MODIFIED BEFORE UPDATE ON EMPLOYEES
    FOR EACH ROW EXECUTE FUNCTION SET_LAST_MODIFIED();
CREATE TRIGGER TR_EMPLOYEE_PHONES_LAST_MODIFIED BEFORE UPDATE ON EMPLOYEE_PHONES
    FOR EACH ROW EXECUTE FUNCTION SET_LAST_MODIFIED();

-- Export targets; see the SQL Server script for why the generated keys overlap the seeded ones.
CREATE TABLE APP_USERS (
    ID            $($config.Types.Anchor)       PRIMARY KEY,
    USER_NAME     $($config.Types.Text)         NOT NULL,
    DISPLAY_NAME  $($config.Types.Text),
    EMAIL         $($config.Types.Text),
    MANAGER_ID    $($config.Types.Integer),
    FTE           $($config.Types.Decimal),
    IS_ENABLED    $($config.Types.Boolean)      NOT NULL,
    STARTS_ON     $($config.Types.ZonelessDate),
    STARTS_AT     $($config.Types.OffsetDate)
);

CREATE TABLE APP_USER_ROLES (
    ROLE_ID        $($config.Types.Anchor)       PRIMARY KEY,
    USER_ID        $($config.Types.Integer)      NOT NULL REFERENCES APP_USERS (ID) ON DELETE CASCADE,
    ROLE_NAME      $($config.Types.Text)         NOT NULL
);

CREATE TABLE APP_ACCOUNTS_NATURAL (
    ACCOUNT_CODE  $($config.Types.NaturalAnchor) NOT NULL PRIMARY KEY,
    DISPLAY_NAME  $($config.Types.Text),
    IS_ENABLED    $($config.Types.Boolean)       NOT NULL
);

CREATE TABLE JIM_SEED_MANIFEST (
    SEED_HASH  varchar(64)  NOT NULL PRIMARY KEY,
    ROW_COUNT  integer      NOT NULL,
    SEEDED_AT  timestamptz  NOT NULL
);

$(New-PostgresSourceRowInserts -Rows $Rows)

INSERT INTO JIM_SEED_MANIFEST (SEED_HASH, ROW_COUNT, SEEDED_AT) VALUES ('{0}', $Rows, clock_timestamp());

ANALYZE;
SELECT 'SEEDED', count(*) FROM EMPLOYEES;
"@
}

# The export-target tables are written by JIM, not by the seeder, so the seed hash says nothing about
# their state: a preserved database volume carries one run's exported rows into the next, where a fresh
# JIM stages Creates for people who already have rows. Natural-key inserts then die on the primary key,
# database-generated keys duplicate silently, and every export row of the matrix fails against residue
# rather than against the code under test. These scripts run on the hash-match path, so the expensive
# source seed is still skipped while JIM's own targets always start empty. Identity counters are
# deliberately NOT restarted: the matrix reads generated keys back from the database rather than
# asserting absolute values, and an overlap with the seeded EMPLOYEE_ID range is harmless now that
# reference resolution is scoped by Object Type (#1285).

function New-SqlServerExportTargetResetScript {
    param([int]$Rows)

    return @"
SET NOCOUNT ON;
GO

USE JIMTEST;
GO

DELETE FROM hr.APP_USER_ROLES;
DELETE FROM hr.APP_USERS;
DELETE FROM hr.APP_ACCOUNTS_NATURAL;
GO

-- The matrix's rows mutate the SOURCE tables too: Export.Update rewrites an email and adds a phone
-- number, Export.Delete disables employee 20. Those edits used to survive the hash-skip, so employee
-- 20 arrived at the next run's baseline already disabled, was never in the outbound rule's scope, and
-- the export rows failed against residue rather than against the code under test. The source rows are
-- restored wholesale from the same SQL the seed uses, so any cell mutation, present or future, is
-- undone without this script having to know about it.
-- The change logs are cleared AFTER the source rows go (the triggers log the deletions as they go)
-- and BEFORE they come back (the triggers log the creations), so the log ends exactly as a fresh
-- seed leaves it.
DELETE FROM hr.EMPLOYEE_PHONES;
DELETE FROM hr.EMPLOYEES;
DELETE FROM hr.IDM_CHANGE_LOG;
DELETE FROM hr.V_EMPLOYEES_CHANGE_LOG;
GO

$(New-SqlServerSourceRowInserts -Rows $Rows)

SELECT 'RESET' AS RESULT;
GO
"@
}

function New-OracleExportTargetResetScript {
    param([int]$Rows)

    return @"
WHENEVER SQLERROR EXIT FAILURE
SET DEFINE OFF
SET FEEDBACK OFF

$(Get-OracleJimTestAccountScript)

$(Get-OracleSessionEncryptionRecordScript)

ALTER SESSION SET CURRENT_SCHEMA = JIMTEST;

DELETE FROM APP_USER_ROLES;
DELETE FROM APP_USERS;
DELETE FROM APP_ACCOUNTS_NATURAL;
DELETE FROM GUID_KEYED_PEOPLE;

-- The matrix's rows mutate the SOURCE tables too (see the SQL Server reset above for the history);
-- restore them wholesale from the same SQL the seed uses.
-- Change logs cleared after the source rows go and before they come back; see the SQL Server reset.
DELETE FROM EMPLOYEE_PHONES;
DELETE FROM EMPLOYEES;
DELETE FROM IDM_CHANGE_LOG;
DELETE FROM V_EMPLOYEES_CHANGE_LOG;

$(New-OracleSourceRowInserts -Rows $Rows)

-- The three rows whose keys the database authors, restored exactly as the main seed writes them, so an
-- import of a RAW(16) anchor has something to read before any export has run.
INSERT INTO GUID_KEYED_PEOPLE (FULL_NAME, DEPARTMENT)
SELECT 'Guid Person ' || TO_CHAR(n), 'Research' FROM (SELECT LEVEL AS n FROM DUAL CONNECT BY LEVEL <= 3)
/

COMMIT
/

SET FEEDBACK ON
SELECT 'RESET' AS RESULT FROM DUAL;
EXIT SUCCESS
"@
}

function New-PostgresExportTargetResetScript {
    param([int]$Rows)

    # See the SQL Server reset for why the source rows are restored too, and why the change logs are
    # cleared between the source rows going and coming back.
    return @"
SET search_path = hr;

DELETE FROM APP_USER_ROLES;
DELETE FROM APP_USERS;
DELETE FROM APP_ACCOUNTS_NATURAL;

DELETE FROM EMPLOYEE_PHONES;
DELETE FROM EMPLOYEES;
DELETE FROM IDM_CHANGE_LOG;
DELETE FROM V_EMPLOYEES_CHANGE_LOG;

$(New-PostgresSourceRowInserts -Rows $Rows)

SELECT 'RESET';
"@
}

# ─────────────────────────────────────────────────────────────────────────────────────────────────
# Execution
# ─────────────────────────────────────────────────────────────────────────────────────────────────

function Invoke-ContainerSqlScript {
    <#
    .SYNOPSIS
        Copy a SQL script into the database container and run it there.
    .DESCRIPTION
        Running inside the container rather than from the test host is what keeps the seeder free of any
        client tooling requirement: sqlcmd, SQL*Plus and psql already ship in the respective images, and no
        port has to be published to reach them.
    #>
    param(
        [Parameter(Mandatory=$true)][hashtable]$Config,
        [Parameter(Mandatory=$true)][string]$ScriptText,
        [Parameter(Mandatory=$true)][string]$ScriptName
    )

    $localPath = Join-Path ([System.IO.Path]::GetTempPath()) $ScriptName

    # UTF-8 without a byte order mark: SQL*Plus reads a BOM as part of the first statement.
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($localPath, (ConvertTo-ContainerSqlScript -Config $Config -ScriptText $ScriptText), $utf8NoBom)

    try {
        docker cp $localPath "$($Config.ContainerName):/tmp/$ScriptName" 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "Could not copy $ScriptName into $($Config.ContainerName)."
        }

        $arguments = @("exec", $Config.ContainerName) + $Config.SqlCommand

        # SQL*Plus takes the script as '@/path' with no space; sqlcmd and psql take an option then the path.
        if ($Config.ScriptArgument -eq "@") {
            $arguments += "@/tmp/$ScriptName"
        }
        else {
            $arguments += @($Config.ScriptArgument, "/tmp/$ScriptName")
        }

        $output = & docker @arguments 2>&1
        $exitCode = $LASTEXITCODE

        # SQL*Plus exits 0 for a script that failed unless WHENEVER SQLERROR is set (it is, above), and
        # Oracle reports failures as ORA- text either way, so the output is checked as well as the code.
        $outputText = ($output | Out-String)
        $hasOracleError = $outputText -match 'ORA-\d{5}'
        $hasSqlServerError = $outputText -match 'Msg \d+, Level 1[6-9]'

        if ($exitCode -ne 0 -or $hasOracleError -or $hasSqlServerError) {
            throw "Seeding $($Config.DisplayName) failed (exit $exitCode):`n$outputText"
        }

        return $outputText
    }
    finally {
        Remove-Item $localPath -ErrorAction SilentlyContinue
    }
}

function Get-SeededHash {
    <#
    .SYNOPSIS
        Read the content hash of whatever is currently seeded, or $null if nothing is.
    #>
    param([Parameter(Mandatory=$true)][hashtable]$Config)

    if ($Config.Provider -eq "SqlServer") {
        $query = "SET NOCOUNT ON; IF DB_ID('JIMTEST') IS NOT NULL AND OBJECT_ID('JIMTEST.hr.JIM_SEED_MANIFEST') IS NOT NULL SELECT TOP 1 SEED_HASH FROM JIMTEST.hr.JIM_SEED_MANIFEST;"
        $arguments = @("exec", $Config.ContainerName) + $Config.SqlCommand + @("-h", "-1", "-W", "-Q", $query)
    }
    elseif ($Config.Provider -eq "Postgres") {
        # Fails, and so reads as nothing seeded, until the first seed has created the table.
        $arguments = @("exec", $Config.ContainerName) + $Config.SqlCommand + @("-c", "SELECT SEED_HASH FROM hr.JIM_SEED_MANIFEST LIMIT 1;")
    }
    else {
        $query = "SET HEADING OFF`nSET FEEDBACK OFF`nSET PAGESIZE 0`nSELECT SEED_HASH FROM JIMTEST.JIM_SEED_MANIFEST WHERE ROWNUM = 1;`nEXIT"
        return Get-OracleSeededHash -Config $Config -Query $query
    }

    $output = & docker @arguments 2>&1
    if ($LASTEXITCODE -ne 0) { return $null }

    $hash = ($output | Out-String).Trim()
    if ($hash -match '^[0-9A-Fa-f]{64}$') { return $hash }
    return $null
}

function Get-OracleSeededHash {
    param(
        [Parameter(Mandatory=$true)][hashtable]$Config,
        [Parameter(Mandatory=$true)][string]$Query
    )

    # SQL*Plus has no -Q equivalent, so the probe goes in as a script like everything else.
    $probeName = "jim-seed-probe.sql"
    $localPath = Join-Path ([System.IO.Path]::GetTempPath()) $probeName
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($localPath, (ConvertTo-ContainerSqlScript -Config $Config -ScriptText $Query), $utf8NoBom)

    try {
        docker cp $localPath "$($Config.ContainerName):/tmp/$probeName" 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { return $null }

        $arguments = @("exec", $Config.ContainerName) + $Config.SqlCommand + @("@/tmp/$probeName")
        $output = & docker @arguments 2>&1
        if ($LASTEXITCODE -ne 0) { return $null }

        foreach ($line in ($output | Out-String) -split "`n") {
            $candidate = $line.Trim()
            if ($candidate -match '^[0-9A-Fa-f]{64}$') { return $candidate }
        }
        return $null
    }
    finally {
        Remove-Item $localPath -ErrorAction SilentlyContinue
    }
}

# ─────────────────────────────────────────────────────────────────────────────────────────────────
# Main
# ─────────────────────────────────────────────────────────────────────────────────────────────────

Write-TestSection "Scenario 016 Seed: $($config.DisplayName)"
Write-Host "  Container:  $($config.ContainerName)" -ForegroundColor Gray
Write-Host "  Row count:  $RowCount" -ForegroundColor Gray

$scriptTemplate = switch ($Provider) {
    "SqlServer" { New-SqlServerSeedScript -Rows $RowCount }
    "Postgres"  { New-PostgresSeedScript -Rows $RowCount }
    default     { New-OracleSeedScript -Rows $RowCount }
}

# The hash covers the generated script itself, so it changes whenever the schema, the generated values
# or the row count change, and only then. That is the Generate-TestCSV.ps1 contract: identical inputs
# skip the work, and any edit to this file invalidates every cached database automatically.
$hashBytes = [System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($scriptTemplate))
$seedHash = [System.BitConverter]::ToString($hashBytes).Replace('-', '').ToLowerInvariant()

Write-Host "  Seed hash:  $seedHash" -ForegroundColor Gray

if (-not $Force) {
    $existingHash = Get-SeededHash -Config $config
    if ($existingHash -eq $seedHash) {
        # The hash covers the source data alone. The export targets hold whatever JIM wrote last run,
        # so they are reset here even when the seed itself is skipped; see the reset scripts above.
        Write-Host "  OK Source data already matches this seed; resetting export targets only (pass -Force to re-seed)" -ForegroundColor Green
        $resetScript = switch ($Provider) {
            "SqlServer" { New-SqlServerExportTargetResetScript -Rows $RowCount }
            "Postgres"  { New-PostgresExportTargetResetScript -Rows $RowCount }
            default     { New-OracleExportTargetResetScript -Rows $RowCount }
        }
        $resetResult = Invoke-ContainerSqlScript -Config $config -ScriptText $resetScript -ScriptName "jim-scenario-016-reset-$($Provider.ToLowerInvariant()).sql"
        if ($resetResult -notmatch 'RESET') {
            throw "Resetting $($config.DisplayName)'s export targets produced no completion marker. Output:`n$resetResult"
        }
        return @{ Provider = $Provider; RowCount = $RowCount; SeedHash = $seedHash; Reseeded = $false }
    }
    if ($existingHash) {
        Write-Host "  Existing seed $existingHash does not match; re-seeding" -ForegroundColor Yellow
    }
}

# The placeholder is filled only now, so the hash describes the script's meaning rather than including
# itself, which it could not.
$scriptText = $scriptTemplate -replace '\{0\}', $seedHash

$seedStart = Get-Date
$result = Invoke-ContainerSqlScript -Config $config -ScriptText $scriptText -ScriptName "jim-scenario-016-seed-$($Provider.ToLowerInvariant()).sql"
$elapsed = (Get-Date) - $seedStart

if ($result -notmatch 'SEEDED') {
    throw "Seeding $($config.DisplayName) produced no completion marker. Output:`n$result"
}

Write-Host "  OK Seeded $RowCount employee row(s) in $($elapsed.TotalSeconds.ToString('F1'))s" -ForegroundColor Green

return @{ Provider = $Provider; RowCount = $RowCount; SeedHash = $seedHash; Reseeded = $true }
