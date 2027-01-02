# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Configure JIM for the Scenario 016 JIM SQL Connector matrix against one database provider

.DESCRIPTION
    Creates one Connected System per requested provider against the seeded HR schema, discovers its
    schema, selects the Object Types and attributes the matrix asserts on, creates the Run Profiles each
    capability row drives, and creates the inbound and outbound Synchronisation Rules the import-side and
    export-side rows need.

    Two configuration choices here are load-bearing rather than incidental:

    The Database Time Zone is deliberately NOT UTC. At the UTC default every zone conversion is the
    identity, so a zone-inversion defect (import and export applying the offset the same way round
    rather than inverting each other) passes unnoticed. Australia/Sydney is eleven hours off UTC over
    the seeded date range, which makes the two directions distinguishable. This is a PRD acceptance
    requirement, not a preference; see the parameter's own comment for why it is not Europe/London.

    Both Oracle opt-ins are turned on (NUMBER(1) as Boolean, RAW(16) as Guid), because the columns those
    settings reinterpret are exactly the ones the matrix exists to pin down.

.PARAMETER Provider
    Which database server to configure against (SqlServer, Oracle or Postgres).

.PARAMETER RowCount
    How many employee rows the database was seeded with; the scenario asserts against this.
#>

param(
    [Parameter(Mandatory=$false)]
    [string]$JIMUrl = ($env:JIM_INTEGRATION_URL ?? "http://localhost:5200"),

    [Parameter(Mandatory=$false)]
    [string]$ApiKey,

    [Parameter(Mandatory=$true)]
    [ValidateSet("SqlServer", "Oracle", "Postgres")]
    [string]$Provider,

    [Parameter(Mandatory=$false)]
    [int]$RowCount = 50,

    # The zone zoneless columns are declared to be in. Not UTC by default, on purpose; see above.
    #
    # Australia/Sydney rather than Europe/London. Every seeded date sits in January or February (the
    # generator derives START_DATE as 2020-01-06 plus n days, so a 50-row seed never leaves winter), and
    # Europe/London is UTC+00:00 for all of them: the conversion would be the identity and the assertion
    # would pass with a zone-inversion defect fully present, which is precisely the failure this setting
    # exists to prevent. Sydney is UTC+11:00 over the seeded range and UTC+10:00 in the southern winter,
    # so the offset is both non-zero and season-dependent.
    [Parameter(Mandatory=$false)]
    [string]$DatabaseTimeZone = "Australia/Sydney",

    [Parameter(Mandatory=$false)]
    [string]$Template = "Nano",

    [Parameter(Mandatory=$false)]
    [hashtable]$DirectoryConfig
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$ConfirmPreference = 'None'

# Accepted for runner compatibility; this scenario has no directory and no template-sized data.
$null = $DirectoryConfig
$null = $Template

. "$PSScriptRoot/utils/Test-Helpers.ps1"

$config = Get-DatabaseConfig -Provider $Provider
$systemName = "SQL Matrix $($config.DisplayName)"
$appUserSystemName = "SQL Matrix $($config.DisplayName) App Users"
$exportSystemName = "SQL Matrix $($config.DisplayName) Accounts"

Write-TestSection "Scenario 016 Setup: $($config.DisplayName)"
Write-Host "  Host:              $($config.Host):$($config.Port)" -ForegroundColor Gray
Write-Host "  Schema:            $($config.Schema)" -ForegroundColor Gray
Write-Host "  Database Time Zone: $DatabaseTimeZone" -ForegroundColor Gray
Write-Host "  Employee rows:     $RowCount" -ForegroundColor Gray
Write-Host ""

# ─── Step 1: JIM module and session ────────────────────────────────────────────

Write-TestStep "Step 1" "Importing the JIM PowerShell module"
$modulePath = "$PSScriptRoot/../../src/JIM.PowerShell/JIM.psd1"
Remove-Module JIM -Force -ErrorAction SilentlyContinue
Import-Module $modulePath -Force -ErrorAction Stop

Write-TestStep "Step 2" "Connecting to JIM"
if (-not $ApiKey) { throw "API key required for authentication" }
Connect-JIM -Url $JIMUrl -ApiKey $ApiKey | Out-Null

# ─── Step 3: Clean up any prior run or earlier provider pass ───────────────────

Write-TestStep "Step 3" "Removing every SQL Matrix Connected System an earlier pass or run left, and its Metaverse Objects"
# Every SQL Matrix system, not just this provider's, and the Metaverse Objects they projected with them: the
# matrix's row counts assume an empty Metaverse. An earlier provider's people stay in scope for the export rules
# this pass creates, and a new export rule provisions the Metaverse Objects already in its scope (#1925), so
# leaving them doubled every Oracle export count after the SQL Server pass (85 App Users where 43 were expected).
# For each provider, Accounts and App Users go before the identity source: they hold the Connected System Objects
# provisioned from it, so removing the source first would deprovision them on the way past rather than simply
# dropping them.
$staleSystems = @(Get-JIMConnectedSystem | Where-Object { $_.name -like 'SQL Matrix *' } | Sort-Object {
        if ($_.name -like '* Accounts') { 0 } elseif ($_.name -like '* App Users') { 1 } else { 2 }
    })

function Get-ProjectedUserCount {
    # Projected (Origin 0) only: an internal object such as the initial administrator, created on a first portal
    # sign-in, is never projected and is out of every matrix rule's scope, so it must not count. No API filters on
    # origin, so this reads the lane's database.
    $raw = docker exec -i (Get-IntegrationLane).DatabaseContainer psql -t -A -U jim -d jim -c `
        "SELECT count(*) FROM ""MetaverseObjects"" m JOIN ""MetaverseObjectTypes"" t ON t.""Id"" = m.""TypeId"" WHERE t.""Name"" = 'User' AND m.""Origin"" = 0;" 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Setup failed: could not count the projected User Metaverse Objects: $raw" }
    return [int]"$raw".Trim()
}

if ($staleSystems.Count -gt 0) {
    # The Metaverse Objects must go with their systems rather than wait out the User type's deletion grace period,
    # which would leave them in scope for this pass's export rules, so the grace period is lifted for the removal.
    $userType = Get-JIMMetaverseObjectType -Name 'User'
    $originalGracePeriod = if ($userType.deletionGracePeriod) { [TimeSpan]::Parse("$($userType.deletionGracePeriod)") } else { [TimeSpan]::Zero }
    if ($originalGracePeriod -ne [TimeSpan]::Zero) {
        Set-JIMMetaverseObjectType -Id $userType.id -DeletionGracePeriod ([TimeSpan]::Zero) | Out-Null
    }

    try {
        foreach ($system in $staleSystems) {
            Remove-JIMConnectedSystem -Id $system.id -DeleteImmediately -Force | Out-Null
            Write-Host "  Removed '$($system.name)'" -ForegroundColor Gray
        }

        # Removing a system only marks the Metaverse Objects it leaves without a connector; the worker's housekeeping
        # deletes them, at most once a minute and only while idle (Scheduled Metaverse Object Deletion), and a large
        # system's removal is itself queued. So wait for both before restoring the grace period the deletion is
        # evaluated under. Once the systems are gone, a count that has held for longer than one housekeeping interval
        # is not going to reach zero (objects no SQL Matrix system projected); the check below reports those, rather
        # than this waiting out the deadline for them.
        $deadline = (Get-Date).AddMinutes(15)
        $lastCount = -1
        $steadySince = Get-Date
        while ($true) {
            $systemsLeft = @(Get-JIMConnectedSystem | Where-Object { $_.name -like 'SQL Matrix *' }).Count
            $usersLeft = Get-ProjectedUserCount
            if ($systemsLeft -eq 0 -and $usersLeft -eq 0) { break }
            if ($usersLeft -ne $lastCount) { $lastCount = $usersLeft; $steadySince = Get-Date }
            if ($systemsLeft -eq 0 -and ((Get-Date) - $steadySince).TotalSeconds -ge 90) { break }
            if ((Get-Date) -gt $deadline) {
                throw "Setup failed: 15 minutes after removing the earlier SQL Matrix Connected Systems, $systemsLeft of them and $usersLeft projected User Metaverse Object(s) remain."
            }
            Start-Sleep -Seconds 2
        }
    }
    finally {
        if ($originalGracePeriod -ne [TimeSpan]::Zero) {
            Set-JIMMetaverseObjectType -Id $userType.id -DeletionGracePeriod $originalGracePeriod | Out-Null
        }
    }
}

# Holds on the first pass too: anything already in the Metaverse would be provisioned by this pass's export rules.
$usersPresent = Get-ProjectedUserCount
if ($usersPresent -ne 0) {
    throw "Setup failed: with no SQL Matrix Connected System left, the Metaverse still holds $usersPresent projected User object(s), which this pass's export rules would provision; the matrix's export counts assume it holds none. Run from a reset environment."
}
Write-Host "  The Metaverse holds no projected User objects" -ForegroundColor Gray

# ─── Step 4: Resolve the connector definition and its settings ─────────────────

Write-TestStep "Step 4" "Resolving the JIM SQL Connector definition"
$connectorSummary = Get-JIMConnectorDefinition | Where-Object { $_.name -eq "JIM SQL Connector" }
if (-not $connectorSummary) {
    throw "The 'JIM SQL Connector' Connector Definition was not found. JIM may not have re-seeded its built-in Connector Definitions."
}
$connector = Get-JIMConnectorDefinition -Id $connectorSummary.id

function Get-SettingId {
    param([string]$Name)
    $setting = $connector.settings | Where-Object { $_.name -eq $Name }
    if (-not $setting) {
        throw "JIM SQL Connector setting '$Name' not found. The connector definition may be stale, or the setting may have been renamed (a rename orphans stored values, so it is a breaking change)."
    }
    return $setting.id
}

# ─── Step 5: The Object Types document ─────────────────────────────────────────

Write-TestStep "Step 5" "Building the Object Types configuration"

# Oracle folds unquoted identifiers to upper case and JIM's seeded schema is upper case there; SQL
# Server's seeded schema is 'hr' with mixed-case table names. Each provider's document therefore names
# its own objects rather than sharing one spelling.
$schema = $config.Schema

# The reference column is a self-reference: MANAGER_EMPLOYEE_ID carries another Person's anchor. That
# is stated explicitly rather than inferred, which is the connector's contract; a foreign key would
# only ever be a suggestion, and a view carries none at all.
#
# The identity Object Types (Person, PersonView) carry BOTH a changeLog and a watermarkColumn, and
# Person's related table a watermarkColumn, because the delta rows switch the identity system between
# the two modes mid-run, so the document has to satisfy both. The export targets (AppUser and its Roles
# table, NaturalKeyAccount, GuidKeyedPerson) carry neither: nothing outside JIM writes to them, the
# Connected Systems that select them never run a Delta Import and set no Delta Import Mode, and a mode's
# requirements apply to the Object Types selected for synchronisation on the Connected System that has
# it set (#1424). The one document serves all three Connected Systems.
#
# PersonView is deliberately anchored on the view's own EMPLOYEE_ID, the same integer key space as
# Person: a view over a table has the table's keys by construction, and reference resolution is scoped
# by Object Type (#1285), so the shared value space is exactly what this pair of Object Types exists to
# prove. Person's MANAGER_EMPLOYEE_ID declares its target (referencesObjectType), so its references
# resolve within Person alone, whatever PersonView's partition holds. Before #1285 the view was
# anchored on EMAIL and APP_USERS' generated keys started at 1,000,000, both as workarounds for the
# flat, value-keyed lookup that made any overlap fatal.
$objectTypesJson = @"
{
  "objectTypes": [
    {
      "name": "Person",
      "schema": "$schema",
      "table": "EMPLOYEES",
      "anchorColumns": [ "EMPLOYEE_ID" ],
      "watermarkColumn": "LAST_MODIFIED",
      "columns": [
        { "name": "MANAGER_EMPLOYEE_ID", "referencesObjectType": "Person" }
      ],
      "relatedTables": [
        {
          "attributeName": "PhoneNumbers",
          "schema": "$schema",
          "table": "EMPLOYEE_PHONES",
          "valueColumn": "PHONE_NUMBER",
          "joinColumns": [ "EMPLOYEE_ID" ],
          "watermarkColumn": "LAST_MODIFIED"
        }
      ],
      "changeLog": {
        "schema": "$schema",
        "table": "IDM_CHANGE_LOG",
        "anchorColumns": [ "EMPLOYEE_ID" ],
        "sequenceColumn": "CHANGE_ID",
        "changeTypeColumn": "CHANGE_TYPE",
        "createValues": [ "I" ],
        "updateValues": [ "U" ],
        "deleteValues": [ "D" ]
      }
    },
    {
      "name": "PersonView",
      "schema": "$schema",
      "table": "V_EMPLOYEES",
      "anchorColumns": [ "EMPLOYEE_ID" ],
      "watermarkColumn": "LAST_MODIFIED",
      "changeLog": {
        "schema": "$schema",
        "table": "V_EMPLOYEES_CHANGE_LOG",
        "anchorColumns": [ "EMPLOYEE_ID" ],
        "sequenceColumn": "CHANGE_ID",
        "changeTypeColumn": "CHANGE_TYPE",
        "createValues": [ "I" ],
        "updateValues": [ "U" ],
        "deleteValues": [ "D" ]
      }
    },
    {
      "name": "AppUser",
      "schema": "$schema",
      "table": "APP_USERS",
      "anchorColumns": [ "ID" ],
      "columns": [
        { "name": "MANAGER_ID", "referencesObjectType": "AppUser" }
      ],
      "relatedTables": [
        {
          "attributeName": "Roles",
          "schema": "$schema",
          "table": "APP_USER_ROLES",
          "valueColumn": "ROLE_NAME",
          "joinColumns": [ "USER_ID" ]
        }
      ]
    },
    {
      "name": "NaturalKeyAccount",
      "schema": "$schema",
      "table": "APP_ACCOUNTS_NATURAL",
      "anchorColumns": [ "ACCOUNT_CODE" ]
    }$(if ($Provider -eq "Oracle") { @"
,
    {
      "name": "GuidKeyedPerson",
      "schema": "$schema",
      "table": "GUID_KEYED_PEOPLE",
      "anchorColumns": [ "PERSON_ID" ]
    }
"@ })
  ]
}
"@

# PostgreSQL folds the seed's unquoted names to lower case, and JIM quotes what the document says, so the
# document has to name them as PostgreSQL holds them. Table and column names are the only upper-case words
# of two letters or more in it; the change types (I, U, D) are values, and stay as they are.
if ($Provider -eq "Postgres") {
    $objectTypesJson = [regex]::Replace($objectTypesJson, '"[A-Z][A-Z0-9_]+"', { param($match) $match.Value.ToLowerInvariant() })
}

# ─── Step 6: Create and configure the Connected Systems ────────────────────────

# Two Connected Systems over the same database, and this is not an arbitrary split. A Metaverse Object
# can hold only one Connected System Object per Connected System, which is a deliberate, index-backed
# invariant (#1331). The Person import projects a Metaverse Object and takes that one slot, so a rule
# in the SAME system that provisions an AppUser for the same person has nowhere to put it: JIM reports
# the clash and stages nothing, which is correct behaviour and made every export row in this matrix
# unsatisfiable. Separating the source of identity from the accounts provisioned off it is also how a
# real deployment is arranged, so the matrix is now testing the shape we would recommend rather than
# one JIM is right to refuse.
function New-Scenario16ConnectedSystem {
    param(
        [Parameter(Mandatory=$true)][string]$Name,
        [Parameter(Mandatory=$true)][string]$Purpose,
        [Parameter(Mandatory=$true)][string[]]$SelectTypeNames,
        # Only the identity system runs Delta Imports, so only it declares how (#1424). The export-only
        # systems leave the mode unset, which is the answer for a Connected System that never runs one.
        [Parameter(Mandatory=$false)][string]$DeltaImportMode,
        # Oracle only. Left unset, the system takes the connector's default, Native Network Encryption,
        # which is what an administrator who never opens the setting gets and so what most runs exercise.
        [Parameter(Mandatory=$false)][string]$OracleEncryption
    )

Write-TestStep "Step 6" "Creating the Connected System '$Name'"
$system = New-JIMConnectedSystem -Name $Name `
    -Description "Scenario 016: JIM SQL Connector matrix against $($config.DisplayName). $Purpose" `
    -ConnectorDefinitionId $connector.id -PassThru

$settings = @{
    (Get-SettingId "Database Type")     = @{ stringValue = $config.DatabaseTypeSetting }
    (Get-SettingId "Host")              = @{ stringValue = $config.Host }
    (Get-SettingId "Port")              = @{ intValue    = $config.Port }
    (Get-SettingId "Username")          = @{ stringValue = $config.Username }
    (Get-SettingId "Password")          = @{ stringValue = $config.Password }
    (Get-SettingId "Database Time Zone")= @{ stringValue = $DatabaseTimeZone }
    (Get-SettingId "Object Types")      = @{ stringValue = $objectTypesJson }
}
if ($DeltaImportMode) {
    $settings[(Get-SettingId "Delta Import Mode")] = @{ stringValue = $DeltaImportMode }
}

if ($Provider -in @("SqlServer", "Postgres")) {
    $settings[(Get-SettingId "Database Name")] = @{ stringValue = $config.DatabaseName }

    # Deliberately unencrypted. SQL Server's container presents a self-signed certificate that nothing trusts
    # (PostgreSQL's presents none), and the connector offers no blanket trust-server-certificate toggle by design. This matrix is about what flows
    # through the connection, not how it is secured: encrypted connections with certificate validation applied
    # are the job of the RequiresSqlTls and RequiresPostgresTls tiers (the sql-tls-tests and postgres-tls-tests CI jobs).
    $settings[(Get-SettingId "Encrypt Connection")] = @{ checkboxValue = $false }
}
else {
    $settings[(Get-SettingId "Oracle Database Identified By")] = @{ stringValue = "Service Name" }
    $settings[(Get-SettingId "Oracle Service Name")] = @{ stringValue = $config.ServiceName }

    # The container's listener is left on Oracle's defaults, which accept encryption without requiring
    # it, so the connector's REQUIRED negotiation gets AES with SHA-2 checksumming. The
    # Connection.OracleEncryption row proves what each session actually negotiated.
    if ($OracleEncryption) {
        $settings[(Get-SettingId "Oracle Encryption")] = @{ stringValue = $OracleEncryption }
    }

    # Both opt-ins on: these two settings are what turn NUMBER(1) into Boolean and RAW(16) into Guid,
    # and both reinterpretations are matrix rows in their own right.
    $settings[(Get-SettingId "Treat NUMBER(1) Columns as Boolean")] = @{ checkboxValue = $true }
    $settings[(Get-SettingId "Treat RAW(16) Columns as Guid")] = @{ checkboxValue = $true }
}

Write-TestStep "Step 7" "Applying settings (this performs the save-time connectivity test)"

# -ErrorAction Stop on every mutating call, rather than relying on this script's $ErrorActionPreference.
# A cmdlet exported from a module reads the MODULE's preference variables, not the caller's, so a
# Write-Error inside JIM.psd1 is non-terminating here however this script sets its own preference. That
# is how the first run of this script printed "the live connectivity test passed" immediately after the
# save had been refused, and then failed four steps later with an unrelated-looking message.
Set-JIMConnectedSystem -Id $system.id -SettingValues $settings -ErrorAction Stop | Out-Null
Write-Host "  OK Settings saved; the live connectivity test passed" -ForegroundColor Green

# ─── Step 8: Schema discovery ──────────────────────────────────────────────────

Write-TestStep "Step 8" "Discovering the schema"
Import-JIMConnectedSystemSchema -Id $system.id -ErrorAction Stop | Out-Null

$objectTypes = Get-JIMConnectedSystem -Id $system.id -ObjectTypes
$expectedTypes = @("Person", "PersonView", "AppUser", "NaturalKeyAccount")
if ($Provider -eq "Oracle") { $expectedTypes += "GuidKeyedPerson" }

foreach ($expected in $expectedTypes) {
    if (-not ($objectTypes | Where-Object { $_.name -eq $expected })) {
        throw "Schema discovery did not return the '$expected' Object Type. Discovered: $(($objectTypes | ForEach-Object { $_.name }) -join ', ')"
    }
}
Write-Host "  OK Discovered $($objectTypes.Count) Object Type(s): $(($objectTypes | ForEach-Object { $_.name }) -join ', ')" -ForegroundColor Green

# ─── Step 9: Select Object Types and attributes ────────────────────────────────

Write-TestStep "Step 9" "Selecting Object Types and their attributes"

# Which column is the anchor for each Object Type. Schema discovery derives the recommendation from the
# primary key, but the External ID is stated here so a discovery regression fails loudly rather than
# quietly anchoring on something else.
$anchorColumns = @{
    Person            = "EMPLOYEE_ID"
    # The same integer key space as Person, deliberately: see the Object Types document above (#1285).
    PersonView        = "EMPLOYEE_ID"
    AppUser           = "ID"
    NaturalKeyAccount = "ACCOUNT_CODE"
    GuidKeyedPerson   = "PERSON_ID"
}

$selectedTypes = @{}
foreach ($typeName in $SelectTypeNames) {
    $objectType = $objectTypes | Where-Object { $_.name -eq $typeName }
    Set-JIMConnectedSystemObjectType -ConnectedSystemId $system.id -ObjectTypeId $objectType.id -Selected $true | Out-Null

    $anchor = $anchorColumns[$typeName]
    $attributeUpdates = @{}
    foreach ($attribute in $objectType.attributes) {
        $attributeUpdates[$attribute.id] = @{
            # SQL Server's rowversion is a version stamp, not a value anyone flows anywhere: it is here
            # only to serve as a Delta Import watermark (the Delta.RowversionWatermark row), and a
            # watermark column need not be a selected attribute.
            selected     = ($attribute.name -ne 'ROW_VERSION')
            isExternalId = ($attribute.name -eq $anchor)
        }
    }

    Set-JIMConnectedSystemAttribute -ConnectedSystemId $system.id -ObjectTypeId $objectType.id -AttributeUpdates $attributeUpdates | Out-Null

    # Oracle has one numeric type, so a column's declared precision is all JIM has to go on. It infers the
    # narrowest type guaranteed to hold every permitted value, which for NUMBER(10) is a 64-bit whole
    # number, and for NUMBER(19) a decimal. This estate knows more than the declaration does: these columns
    # hold an employee identifier and a headcount well inside a smaller type, so the administrator says so.
    # That is the practice we recommend, and it is what lets these columns flow into the built-in numeric
    # Metaverse Attributes without an expression (#1354). Set before any Synchronisation Rule references
    # them and before any values exist, which is when JIM will still accept it.
    if ($Provider -eq "Oracle") {
        foreach ($override in @(
            @{ Column = 'EMPLOYEE_ID'; Type = 'Integer'    }
            @{ Column = 'HEADCOUNT';   Type = 'LongNumber' }
        )) {
            $attribute = $objectType.attributes | Where-Object { $_.name -eq $override.Column } | Select-Object -First 1
            if ($attribute) {
                Set-JIMConnectedSystemAttribute -ConnectedSystemId $system.id -ObjectTypeId $objectType.id `
                    -AttributeId $attribute.id -Type $override.Type -ErrorAction Stop | Out-Null
                $attribute.type = if ($override.Type -eq 'Integer') { 'Number' } else { $override.Type }
                Write-Host "    Recorded $($override.Column) as $($override.Type), which its NUMBER declaration understates" -ForegroundColor Gray
            }
        }
    }

    # Which Connected System an Object Type belongs to, so a matrix row reading Connected System Objects
    # of that type resolves the right one without having to know how the two systems were divided.
    $objectType | Add-Member -NotePropertyName connectedSystemId -NotePropertyValue $system.id -Force

    $selectedTypes[$typeName] = $objectType
    Write-Host "  OK $typeName ($($objectType.attributes.Count) attributes, anchor $anchor)" -ForegroundColor Green
}

# ─── Step 10: Run Profiles ─────────────────────────────────────────────────────

Write-TestStep "Step 10" "Creating Run Profiles"

# A page size well below the row count, so keyset paging is genuinely exercised across several pages
# rather than swallowing the whole table in one. The functional matrix (50 rows) pages by ten; the scale
# row (500,000 rows) pages by a thousand, which is the size an administrator would actually configure and
# still gives keyset paging five hundred pages to get wrong.
$pageSize = if ($RowCount -ge 100000) { 1000 } else { 10 }

$runProfiles = @(
    @{ Name = "Full Import";           RunType = "FullImport"           }
    @{ Name = "Delta Import";          RunType = "DeltaImport"          }
    @{ Name = "Full Synchronisation";  RunType = "FullSynchronisation"  }
    @{ Name = "Delta Synchronisation"; RunType = "DeltaSynchronisation" }
    @{ Name = "Export";                RunType = "Export"               }
)

foreach ($runProfile in $runProfiles) {
    New-JIMRunProfile -ConnectedSystemId $system.id -Name $runProfile.Name -RunType $runProfile.RunType -PageSize $pageSize | Out-Null
    Write-Host "  OK $($runProfile.Name) (page size $pageSize)" -ForegroundColor Green
}

    return @{ System = $system; SelectedTypes = $selectedTypes; PageSize = $pageSize }
}

# The source of identity: the employee table and the view over it.
$importSystem = New-Scenario16ConnectedSystem -Name $systemName `
    -Purpose "The source of identity: employees and the view over them." `
    -SelectTypeNames @("Person", "PersonView") `
    -DeltaImportMode "Change-Log Table"

# AppUser gets a Connected System to itself, and that is not symmetry for its own sake. Its MANAGER_ID
# column is a self-reference: an AppUser's manager is another AppUser, so a manager can only be resolved
# if the manager is also in this rule's scope. That forces the scope to stay broad (every enabled
# employee), which in turn means it claims people the other two rules also want. Sharing a system with
# them would put two Connected System Objects on one Metaverse Object, which #1331 refuses. Narrowing
# this rule instead would be the wrong trade: scoped to one department only two of the ten referenced
# managers would have an account, and the reference row would be measuring the scope rather than the
# reference resolution it exists to test.
#
# On Oracle it is also the one system that connects with no encryption. None is still a supported
# setting (for a lab), so one system keeps exercising it, and the Connection.OracleEncryption row
# checks it really does send plain text while the other two encrypt.
$appUserSystem = New-Scenario16ConnectedSystem -Name $appUserSystemName `
    -Purpose "Application accounts, whose manager column references another account in this same system." `
    -SelectTypeNames @("AppUser") `
    -OracleEncryption $(if ($Provider -eq "Oracle") { "None" } else { $null })

# The remaining account shapes. These two can share, because their scopes are already disjoint by
# department (Research and Finance) and neither references the other.
$otherAccountTypeNames = @("NaturalKeyAccount")
if ($Provider -eq "Oracle") { $otherAccountTypeNames += "GuidKeyedPerson" }

$exportSystem = New-Scenario16ConnectedSystem -Name $exportSystemName `
    -Purpose "Accounts keyed the two other ways the matrix covers." `
    -SelectTypeNames $otherAccountTypeNames

$system        = $importSystem.System
$pageSize      = $importSystem.PageSize
$selectedTypes = @{}
foreach ($source in @($importSystem.SelectedTypes, $appUserSystem.SelectedTypes, $exportSystem.SelectedTypes)) {
    foreach ($key in $source.Keys) { $selectedTypes[$key] = $source[$key] }
}

# ─── Step 11: Metaverse plumbing ───────────────────────────────────────────────

Write-TestStep "Step 11" "Resolving the Metaverse schema"

$mvUserType = Get-JIMMetaverseObjectType | Where-Object { $_.name -eq "User" } | Select-Object -First 1
if (-not $mvUserType) { throw "The built-in Metaverse Object Type 'User' was not found; JIM may not have seeded." }

# Two column shapes the matrix cares about have no built-in Metaverse Attribute of the right data type:
# a NUMBER(9,4)/decimal(9,4) needs Decimal (the built-in numeric attributes are Integer), and a
# bigint/NUMBER(19) needs LongNumber. Mapping either onto an Integer attribute would either be refused
# or would silently round, and a rounded value is exactly the defect the exact-numeric row exists to
# catch, so the scenario contributes its own two attributes rather than borrowing an ill-fitting one.
function Add-Scenario16MetaverseAttribute {
    param(
        [Parameter(Mandatory=$true)][string]$Name,
        [Parameter(Mandatory=$true)][ValidateSet('Text','Integer','LongNumber','Decimal','DateTime','Boolean','Reference','Guid','Binary')][string]$Type
    )

    $attribute = Get-JIMMetaverseAttribute | Where-Object { $_.name -eq $Name } | Select-Object -First 1
    if ($attribute) {
        # Binding is idempotent from the caller's point of view: a second bind of the same attribute to
        # the same Object Type is a no-op the API accepts, and the setup runs once per provider.
        Add-JIMMetaverseObjectTypeAttribute -AttributeId $attribute.id -ObjectTypeId $mvUserType.id -ErrorAction SilentlyContinue | Out-Null
        return $attribute
    }

    # New-JIMMetaverseAttribute binds at creation via -ObjectTypeIds and returns the created attribute
    # directly; it has no -PassThru, and its plurality parameter is -AttributePlurality.
    $attribute = New-JIMMetaverseAttribute -Name $Name -Type $Type -AttributePlurality SingleValued -ObjectTypeIds @($mvUserType.id) -ErrorAction Stop
    Write-Host "  Created Metaverse Attribute '$Name' ($Type), bound to the User Object Type" -ForegroundColor Gray
    return $attribute
}

# Both providers share these, because both now present the same JIM types for the same columns: SQL
# Server's named types say so outright, and Oracle's are recorded by the administrator in Step 9 where
# its single NUMBER type understates them. An earlier revision gave each provider its own attributes to
# work around that, which was the wrong example to ship: using the built-in Metaverse Attributes wherever
# they fit is the practice we recommend, and a custom attribute created only to dodge a type is one no
# other Connected System will ever match on. EMPLOYEE_ID therefore flows into the built-in
# 'Employee Number' on both providers.
$mvFteAttribute       = Add-Scenario16MetaverseAttribute -Name "SQL Matrix FTE"       -Type Decimal
$mvHeadcountAttribute = Add-Scenario16MetaverseAttribute -Name "SQL Matrix Headcount" -Type LongNumber

$mvAttributes = @(Get-JIMMetaverseAttribute)

function Get-MvAttributeId {
    param([string]$Name)
    $attribute = $mvAttributes | Where-Object { $_.name -eq $Name } | Select-Object -First 1
    if (-not $attribute) { throw "Metaverse Attribute '$Name' was not found." }
    return $attribute.id
}

function Get-CsAttributeId {
    param([string]$ObjectTypeName, [string]$AttributeName)
    if (-not $selectedTypes.ContainsKey($ObjectTypeName)) {
        throw "Object Type '$ObjectTypeName' was not selected, so its attributes cannot be mapped."
    }
    $attribute = $selectedTypes[$ObjectTypeName].attributes | Where-Object { $_.name -eq $AttributeName } | Select-Object -First 1
    if (-not $attribute) {
        throw "Schema discovery did not return attribute '$AttributeName' on Object Type '$ObjectTypeName'. Discovered: $(($selectedTypes[$ObjectTypeName].attributes | ForEach-Object { $_.name }) -join ', ')"
    }
    return $attribute.id
}

# ─── Step 12: Object Matching Rule ─────────────────────────────────────────────

Write-TestStep "Step 12" "Creating the Object Matching Rule for Person"

# EMPLOYEE_NUMBER rather than EMPLOYEE_ID: the Metaverse's 'Employee ID' is a Text attribute and
# EMPLOYEE_ID is an integer column, so the text-shaped EMPLOYEE_NUMBER is the one that joins without a
# type coercion the mapping validator would have to invent.
New-JIMMatchingRule `
    -ConnectedSystemId $system.id `
    -ObjectTypeId $selectedTypes['Person'].id `
    -MetaverseObjectTypeId $mvUserType.id `
    -SourceAttributeId (Get-CsAttributeId -ObjectTypeName 'Person' -AttributeName 'EMPLOYEE_NUMBER') `
    -TargetMetaverseAttributeId (Get-MvAttributeId -Name 'Employee ID') | Out-Null
Write-Host "  OK Person.EMPLOYEE_NUMBER matches on Metaverse 'Employee ID'" -ForegroundColor Green

# ─── Step 13: Inbound Synchronisation Rule ─────────────────────────────────────

Write-TestStep "Step 13" "Creating the inbound Synchronisation Rule (Person to Metaverse)"

# The inbound rule is not decoration for the export rows: three driver-shape rows assert on the UTC
# instant JIM derived from a source column, and the only place that instant is observable is the
# Metaverse Object's attribute value. Without this rule those rows can only report the source wall
# clock back to themselves, which proves nothing.
$importRule = New-JIMSyncRule `
    -Name "SQL Matrix Person Import ($($config.DisplayName))" `
    -Description "Scenario 016 inbound rule: projects EMPLOYEES rows into the Metaverse so the driver-shape rows can read the values JIM derived." `
    -ConnectedSystemId $system.id `
    -ConnectedSystemObjectTypeId $selectedTypes['Person'].id `
    -MetaverseObjectTypeId $mvUserType.id `
    -Direction Import `
    -ProjectToMetaverse `
    -PassThru

# Metaverse attribute names are borrowed for their data type, not their business meaning: this schema
# has no 'hired at' concept, so the two extra date and time columns land on the closest-shaped built-ins.
# The mapping table below is the authoritative statement of which column is which.
$importMappings = @(
    @{ Cs = 'EMPLOYEE_NUMBER';     Mv = 'Employee ID'         }
    @{ Cs = 'EMPLOYEE_NUMBER';     Mv = 'Account Name'        }
    @{ Cs = 'EMPLOYEE_ID';         Mv = 'Employee Number'     }
    @{ Cs = 'FIRST_NAME';          Mv = 'First Name'          }
    @{ Cs = 'LAST_NAME';           Mv = 'Last Name'           }
    @{ Cs = 'EMAIL';               Mv = 'Email'               }
    @{ Cs = 'DEPARTMENT';          Mv = 'Department'          }
    @{ Cs = 'IS_ACTIVE';           Mv = 'Account Enabled'     }
    @{ Cs = 'HEADCOUNT';           Mv = $mvHeadcountAttribute.name  }
    @{ Cs = 'FTE';                 Mv = 'SQL Matrix FTE'      }
    # Zoneless: the Database Time Zone decides the instant. This is the DateTimeNonUtc row's subject.
    @{ Cs = 'START_DATE';          Mv = 'Employee Start Date' }
    # Offset-carrying (-05:00 in the seeded data): unambiguous on the wire, so no setting applies.
    @{ Cs = 'HIRED_AT';            Mv = 'Employee End Date'   }
    @{ Cs = 'EMPLOYEE_GUID';       Mv = 'Object GUID'         }
    @{ Cs = 'PHOTO';               Mv = 'Photo'               }
    @{ Cs = 'MANAGER_EMPLOYEE_ID'; Mv = 'Manager'             }
    @{ Cs = 'PhoneNumbers';        Mv = 'Other Telephones'    }
)

# Oracle's third date and time shape. TIMESTAMP WITH LOCAL TIME ZONE exists on Oracle alone, and it is
# the column where the connector's two oracles (catalogue type name on export, runtime CLR type on
# import) can disagree, so it gets its own Metaverse attribute to be read back from.
if ($Provider -eq "Oracle") {
    $importMappings += @{ Cs = 'HIRED_AT_LOCAL'; Mv = 'Account Expires' }
}

# -ErrorAction Stop is explicit rather than inherited: a mapping that fails to create leaves the rule
# short an Attribute Flow while the line below still reports the full count, so every matrix row after
# it would assert against a configuration nobody had described. That is exactly how two type mismatches
# on the Oracle leg went unnoticed from #1312 until now.
foreach ($mapping in $importMappings) {
    New-JIMSyncRuleMapping -SyncRuleId $importRule.id `
        -TargetMetaverseAttributeId (Get-MvAttributeId -Name $mapping.Mv) `
        -SourceConnectedSystemAttributeId (Get-CsAttributeId -ObjectTypeName 'Person' -AttributeName $mapping.Cs) `
        -ErrorAction Stop | Out-Null
}
Write-Host "  OK Inbound rule created with $($importMappings.Count) Attribute Flow(s)" -ForegroundColor Green

# ─── Step 14: Outbound Synchronisation Rules ───────────────────────────────────

Write-TestStep "Step 14" "Creating the outbound Synchronisation Rules"

# ── AppUser: the database-generated key target ──
#
# APP_USERS.ID is an IDENTITY column on both providers, so JIM never writes it and must read it back
# from the insert (OUTPUT INSERTED on SQL Server, RETURNING ... INTO on Oracle). That returned value
# becomes the Connected System Object's external ID, and the confirming Full Import has to compose the
# same token from the row it reads or the object is imported a second time as a stranger. That
# agreement is what the Export.Create row checks, and it cannot be checked any other way.
$appUserRule = New-JIMSyncRule `
    -Name "SQL Matrix AppUser Export ($($config.DisplayName))" `
    -Description "Scenario 016 outbound rule: provisions into APP_USERS, whose primary key the database generates." `
    -ConnectedSystemId $appUserSystem.System.id `
    -ConnectedSystemObjectTypeId $selectedTypes['AppUser'].id `
    -MetaverseObjectTypeId $mvUserType.id `
    -Direction Export `
    -ProvisionToConnectedSystem `
    -OutboundDeprovisionAction Delete `
    -PassThru

$appUserMappings = @(
    @{ Mv = 'Account Name';         Cs = 'USER_NAME'  }
    @{ Mv = 'Email';                Cs = 'EMAIL'      }
    @{ Mv = 'SQL Matrix FTE';       Cs = 'FTE'        }
    @{ Mv = 'Account Enabled';      Cs = 'IS_ENABLED' }
    @{ Mv = 'Employee Start Date';  Cs = 'STARTS_ON'  }
    @{ Mv = 'Employee End Date';    Cs = 'STARTS_AT'  }
    # The reference column. JIM writes the anchor of the manager's own object in THIS Connected System,
    # which means the manager must have been provisioned first; the seeded population puts every manager
    # in the first ten rows precisely so that ordering is exercised rather than avoided.
    @{ Mv = 'Manager';              Cs = 'MANAGER_ID' }
    # Related-table multi-valued maintenance: rows added to and removed from APP_USER_ROLES inside the
    # same transaction as the parent row.
    @{ Mv = 'Other Telephones';     Cs = 'Roles'      }
)

foreach ($mapping in $appUserMappings) {
    New-JIMSyncRuleMapping -SyncRuleId $appUserRule.id `
        -TargetConnectedSystemAttributeId (Get-CsAttributeId -ObjectTypeName 'AppUser' -AttributeName $mapping.Cs) `
        -SourceMetaverseAttributeId (Get-MvAttributeId -Name $mapping.Mv) | Out-Null
}

# An expression rather than a straight flow, so export-side expression evaluation is covered too.
New-JIMSyncRuleMapping -SyncRuleId $appUserRule.id `
    -TargetConnectedSystemAttributeId (Get-CsAttributeId -ObjectTypeName 'AppUser' -AttributeName 'DISPLAY_NAME') `
    -Expression 'mv["First Name"] + " " + mv["Last Name"]' | Out-Null

# Scoped on Account Enabled, which is what gives the Export.Delete row something to drive: flipping a
# source row's IS_ACTIVE takes its Metaverse Object out of scope, and OutboundDeprovisionAction Delete
# turns that into a delete export rather than a disconnect. The seeded data disables every seventh
# employee, so both sides of the scope are populated from the first import.
#
# Broad on purpose, and it has to stay broad: MANAGER_ID references another AppUser, so a manager can
# only be resolved if the manager is provisioned by this same rule. That is why AppUser has a Connected
# System to itself (see Step 6) rather than sharing one with the other account shapes, whose narrower
# scopes it would otherwise overlap.
$appUserScope = New-JIMScopingCriteriaGroup -SyncRuleId $appUserRule.id -Type All -PassThru
New-JIMScopingCriterion `
    -SyncRuleId $appUserRule.id `
    -GroupId $appUserScope.id `
    -MetaverseAttributeId (Get-MvAttributeId -Name 'Account Enabled') `
    -ComparisonType Equals `
    -BoolValue $true | Out-Null

Write-Host "  OK AppUser export rule created ($($appUserMappings.Count + 1) Attribute Flows, scoped on Account Enabled)" -ForegroundColor Green

# ── NaturalKeyAccount: the key JIM authors ──
#
# APP_ACCOUNTS_NATURAL.ACCOUNT_CODE is a natural primary key, so it is writable on create and JIM
# supplies it. The external ID is then a value JIM chose rather than one the database handed back,
# which is the opposite half of the anchor-agreement question the AppUser rule asks.
$naturalRule = New-JIMSyncRule `
    -Name "SQL Matrix NaturalKeyAccount Export ($($config.DisplayName))" `
    -Description "Scenario 016 outbound rule: provisions into a table whose primary key JIM authors." `
    -ConnectedSystemId $exportSystem.System.id `
    -ConnectedSystemObjectTypeId $selectedTypes['NaturalKeyAccount'].id `
    -MetaverseObjectTypeId $mvUserType.id `
    -Direction Export `
    -ProvisionToConnectedSystem `
    -OutboundDeprovisionAction Delete `
    -PassThru

New-JIMSyncRuleMapping -SyncRuleId $naturalRule.id `
    -TargetConnectedSystemAttributeId (Get-CsAttributeId -ObjectTypeName 'NaturalKeyAccount' -AttributeName 'ACCOUNT_CODE') `
    -SourceMetaverseAttributeId (Get-MvAttributeId -Name 'Account Name') | Out-Null

New-JIMSyncRuleMapping -SyncRuleId $naturalRule.id `
    -TargetConnectedSystemAttributeId (Get-CsAttributeId -ObjectTypeName 'NaturalKeyAccount' -AttributeName 'IS_ENABLED') `
    -SourceMetaverseAttributeId (Get-MvAttributeId -Name 'Account Enabled') | Out-Null

New-JIMSyncRuleMapping -SyncRuleId $naturalRule.id `
    -TargetConnectedSystemAttributeId (Get-CsAttributeId -ObjectTypeName 'NaturalKeyAccount' -AttributeName 'DISPLAY_NAME') `
    -Expression 'mv["First Name"] + " " + mv["Last Name"]' | Out-Null

# A narrower scope than the AppUser rule's, so the two outbound rules provision different populations
# and a row asserting on one cannot accidentally be satisfied by the other's work.
$naturalScope = New-JIMScopingCriteriaGroup -SyncRuleId $naturalRule.id -Type All -PassThru
New-JIMScopingCriterion `
    -SyncRuleId $naturalRule.id `
    -GroupId $naturalScope.id `
    -MetaverseAttributeId (Get-MvAttributeId -Name 'Department') `
    -ComparisonType Equals `
    -StringValue "Research" | Out-Null

Write-Host "  OK NaturalKeyAccount export rule created (3 Attribute Flows, scoped on Department = Research)" -ForegroundColor Green

# ── GuidKeyedPerson (Oracle only): the RAW(16) DEFAULT SYS_GUID() key ──
#
# The single most load-bearing outbound rule in the scenario. The generated key comes back through a
# bound output parameter as an ODP.NET wrapper struct rather than a plain byte[], and nothing in the
# unit suite can see that shape. This is the first end-to-end proof that provisioning into Oracle works.
$guidRule = $null
if ($Provider -eq "Oracle") {
    $guidRule = New-JIMSyncRule `
        -Name "SQL Matrix GuidKeyedPerson Export (Oracle)" `
        -Description "Scenario 016 outbound rule: provisions into a table keyed RAW(16) DEFAULT SYS_GUID()." `
        -ConnectedSystemId $exportSystem.System.id `
        -ConnectedSystemObjectTypeId $selectedTypes['GuidKeyedPerson'].id `
        -MetaverseObjectTypeId $mvUserType.id `
        -Direction Export `
        -ProvisionToConnectedSystem `
        -OutboundDeprovisionAction Delete `
        -PassThru

    New-JIMSyncRuleMapping -SyncRuleId $guidRule.id `
        -TargetConnectedSystemAttributeId (Get-CsAttributeId -ObjectTypeName 'GuidKeyedPerson' -AttributeName 'DEPARTMENT') `
        -SourceMetaverseAttributeId (Get-MvAttributeId -Name 'Department') | Out-Null

    New-JIMSyncRuleMapping -SyncRuleId $guidRule.id `
        -TargetConnectedSystemAttributeId (Get-CsAttributeId -ObjectTypeName 'GuidKeyedPerson' -AttributeName 'FULL_NAME') `
        -Expression 'mv["First Name"] + " " + mv["Last Name"]' | Out-Null

    $guidScope = New-JIMScopingCriteriaGroup -SyncRuleId $guidRule.id -Type All -PassThru
    New-JIMScopingCriterion `
        -SyncRuleId $guidRule.id `
        -GroupId $guidScope.id `
        -MetaverseAttributeId (Get-MvAttributeId -Name 'Department') `
        -ComparisonType Equals `
        -StringValue "Finance" | Out-Null

    Write-Host "  OK GuidKeyedPerson export rule created (2 Attribute Flows, scoped on Department = Finance)" -ForegroundColor Green
}

Write-TestSection "Scenario 016 Setup Complete: $($config.DisplayName)"
Write-Host "  Identity source:    $systemName (ID: $($system.id)) - Person, PersonView" -ForegroundColor Cyan
Write-Host "  App users:          $appUserSystemName (ID: $($appUserSystem.System.id)) - AppUser" -ForegroundColor Cyan
Write-Host "  Accounts:           $exportSystemName (ID: $($exportSystem.System.id)) - $($otherAccountTypeNames -join ', ')" -ForegroundColor Cyan
Write-Host "  Database Time Zone: $DatabaseTimeZone (deliberately not UTC)" -ForegroundColor Cyan
Write-Host "  Page size:          $pageSize" -ForegroundColor Cyan
Write-Host "  Synchronisation Rules: 1 inbound, $(if ($Provider -eq 'Oracle') { 3 } else { 2 }) outbound" -ForegroundColor Cyan

return @{
    Provider           = $Provider
    ConnectedSystemId  = $system.id

    # What the delta rows need to change the identity system's Delta Import Mode and its Object Types
    # document mid-run, and to put both back: the setting ids, and the document exactly as saved.
    SettingIds = @{
        DeltaImportMode = (Get-SettingId "Delta Import Mode")
        ObjectTypes     = (Get-SettingId "Object Types")
    }
    ObjectTypesJson    = $objectTypesJson
    DeltaImportMode    = "Change-Log Table"

    # The two account systems. Every Object Type also carries its own connectedSystemId, so a row that
    # reads Connected System Objects resolves the right system from the type rather than choosing
    # between these; these exist for the pipeline, which has to run each system's Export and confirming
    # import.
    AppUserConnectedSystemId = $appUserSystem.System.id
    ExportConnectedSystemId  = $exportSystem.System.id

    SystemName         = $systemName
    ExportSystemName   = $exportSystemName
    ObjectTypes        = $selectedTypes
    RowCount           = $RowCount
    DatabaseTimeZone   = $DatabaseTimeZone
    PageSize           = $pageSize
    MetaverseObjectTypeId = $mvUserType.id
    ImportRuleId       = $importRule.id
    AppUserRuleId      = $appUserRule.id
    NaturalKeyRuleId   = $naturalRule.id
    GuidKeyRuleId      = if ($guidRule) { $guidRule.id } else { $null }
    # The Metaverse Attributes the driver-shape rows read their derived values back from, named here so
    # a row does not have to re-derive which built-in was borrowed for which column.
    MetaverseAttributes = @{
        ZonelessDate    = 'Employee Start Date'
        OffsetDate      = 'Employee End Date'
        LocalZoneDate   = 'Account Expires'
        # Named for their column rather than their type, so a row reads what it is asserting on.
        Fte             = $mvFteAttribute.name
        Headcount       = $mvHeadcountAttribute.name
        EmployeeId      = 'Employee Number'
        MultiValued     = 'Other Telephones'
    }
}
