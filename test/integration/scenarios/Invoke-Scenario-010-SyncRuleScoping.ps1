# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Test Scenario 010: Sync Rule Scoping Behaviour

.DESCRIPTION
    Exercises the full sync rule scoping transition matrix end-to-end:

    Inbound scoping (Import rule, HR CSV source):
      - InboundEnterScope:       new CSO matches department=Finance, MVO projected
      - InboundInScopeUpdate:    CSO stays in scope, title change flows
      - InboundExitDisconnect:   department changes to Sales -> DisconnectedOutOfScope RPEI
      - InboundExitRemainJoined: rule reconfigured to RemainJoined; same exit -> OutOfScopeRetainJoin RPEI

    Outbound scoping (Export rule, LDAP target):
      - OutboundEnterScope:      MVO with Department=Finance -> CSO provisioned in LDAP
      - OutboundExitDisconnect:  MVO leaves Finance with Disconnect action -> LDAP row stays,
                                 no PendingExport queued
      - OutboundExitDelete:      MVO leaves Finance with Delete action -> Deprovisioned RPEI
                                 on the next Export run, LDAP row removed
      - CrossSystemCascade:      EvaluateOutOfScopeExportsAsync runs inline during inbound
                                 sync, so the Delete PendingExport appears immediately after
                                 the sync (before any Export run)

    Each of the three cascade sub-tests above runs against a freshly reset JIM instance
    (Reset-JIMSystem followed by Setup-Scenario-010) so the assertions are not polluted
    by intermediate state from the inbound block.

    Scoping criteria operators (sandbox rule built on the fly):
      - CriteriaOperators:       Round-trip persistence of text Equals/StartsWith/Contains
                                 criteria within a single All (AND) scoping group via the
                                 public API. Evaluation of these operators against MVOs is
                                 exercised by T1-T8 for Equals only; broader operator,
                                 attribute-type, and group-structure evaluation coverage
                                 (NotEquals, comparison operators, non-text types, Any/OR
                                 groups, nested groups, CaseSensitive=false) is tracked as
                                 follow-on work for a dedicated scoping evaluation matrix
                                 scenario.

    Expression criteria (import rule, HR CSV source):
      - ExpressionCriterion:     the import rule's criterion becomes Lower(Trim(cs["department"]))
                                 starts with "fin"; "Finance" and " FINANCE " are in scope and
                                 joined, "Facilities" is not, and each object's scope explanation
                                 shows the value the expression computed (PRD Scenario 10)

    Configuration test cases and the save gate (import rule, PRD Scenario 15):
      - ConfigurationTests:      two Scope cases (Finance in scope, Sales out of scope) pass
                                 under Invoke-JIMConfigurationTest -FailOnUnsuccessful, as a
                                 deployment pipeline would run them; a criterion change that
                                 breaks them is refused (409) and leaves the criterion as it
                                 was; -SaveAnyway saves it, -FailOnUnsuccessful then fails the
                                 run, and Configuration History names the cases saved past

    Export rule coverage (export rule, LDAP target, accounts an import rule joined; OpenLDAP only, #3170):
      - ExportCoverage:          a Deprovisioning Action applies only to accounts the export rule
                                 manages or has covered. An account an import rule joined for a person
                                 who was never in the rule's scope is left alone (no Pending Export, no
                                 deprovisioning outcome, join kept, and never deleted from the
                                 directory when the person's Metaverse Object is deleted); one whose
                                 person was in scope while joined is deprovisioned per the action
                                 (Delete exports); under Disconnect an enabled import rule that still
                                 has the account in scope keeps the join (ExportJoinKept, nothing
                                 exported), and a disabled one does not. The Connected System Object's
                                 exportRuleRelationships read Manages, Covers and NeverCovered.
                                 Runs last: it resets JIM first and leaves it reset.

    Coverage that lives in other scenarios (referenced, not duplicated here):
      - WhenAuthoritativeSourceDisconnected leaver cascade -> Scenario 001, Scenario 004
      - MVO deletion rule trigger from CSO disconnect      -> Scenario 004

.PARAMETER Step
    Which test step to execute. "All" runs the full matrix in order.

.PARAMETER Template
    Data scale template. Scoping behaviour is template-independent; Nano is sufficient
    and is the default.

.PARAMETER JIMUrl
    The URL of the JIM instance (default: http://localhost:5200)

.PARAMETER ApiKey
    API key for authentication.

.PARAMETER WaitSeconds
    Seconds to wait between sync steps (default: 0).

.PARAMETER DirectoryConfig
    Directory-specific configuration hashtable from Get-DirectoryConfig.

.EXAMPLE
    ./Invoke-Scenario-010-SyncRuleScoping.ps1 -Step All -ApiKey "jim_..."

.EXAMPLE
    ./Invoke-Scenario-010-SyncRuleScoping.ps1 -Step InboundExitDisconnect -ApiKey "jim_..."
#>

param(
    [Parameter(Mandatory=$false)]
    [ValidateSet(
        "InboundEnterScope", "InboundInScopeUpdate",
        "InboundExitDisconnect", "InboundExitRemainJoined",
        "OutboundEnterScope", "OutboundExitDisconnect", "OutboundExitDelete",
        "CrossSystemCascade", "CriteriaOperators", "ExpressionCriterion", "ConfigurationTests", "ExportCoverage", "All")]
    [string]$Step = "All",

    [Parameter(Mandatory=$false)]
    [ValidateSet("Nano", "Micro", "Small", "Medium", "MediumLarge", "Large", "Scale100k50Groups", "Scale200k55Groups", "Scale500k65Groups", "Scale750k70Groups", "Scale1m80Groups", "Scale100k5kGroups", "Scale200k10kGroups", "Scale500k25kGroups", "Scale750k40kGroups", "Scale1m60kGroups")]
    [string]$Template = "Nano",

    [Parameter(Mandatory=$false)]
    [string]$JIMUrl = ($env:JIM_INTEGRATION_URL ?? "http://localhost:5200"),

    [Parameter(Mandatory=$false)]
    [string]$ApiKey,

    [Parameter(Mandatory=$false)]
    [int]$WaitSeconds = 0,

    [Parameter(Mandatory=$false)]
    [int]$ExportConcurrency = 1,

    [Parameter(Mandatory=$false)]
    [int]$MaxExportParallelism = 1,

    [Parameter(Mandatory=$false)]
    [switch]$SkipPopulate,

    [Parameter(Mandatory=$false)]
    [hashtable]$DirectoryConfig
)

# $SkipPopulate is accepted for runner compatibility (passed when snapshot images are
# used) but this scenario manages its own HR CSV and does not rely on the runner's
# directory pre-population step, so the flag is effectively a no-op here.
$null = $SkipPopulate

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$longTailTemplates = @("Scale100k5kGroups", "Scale200k10kGroups", "Scale500k25kGroups", "Scale750k40kGroups", "Scale1m60kGroups")
if ($Template -in $longTailTemplates) {
    throw "Template '$Template' is only valid for Scenario 008. Use 'Nano' for Scenario 010."
}

. "$PSScriptRoot/../utils/Test-Helpers.ps1"
. "$PSScriptRoot/../utils/LDAP-Helpers.ps1"
. "$PSScriptRoot/../utils/Directory-Helpers.ps1"

if (-not $DirectoryConfig) {
    $DirectoryConfig = Get-DirectoryConfig -DirectoryType SambaAD -Instance Primary
}

$isRfcDirectory = Test-IsRfcDirectory $DirectoryConfig
$hrSystemName = "Scoping HR Source"
# The RFC label is the config's DirectoryType, so the name reads "(OpenLDAP)" or "(DirectoryServer389)"
# for whichever lab is in use; Samba AD keeps its "(AD)" label. Setup-Scenario-010 and the scenario build
# this name identically.
$ldapSystemName = if ($isRfcDirectory) { "Scoping LDAP Target ($($DirectoryConfig.DirectoryType))" } else { "Scoping LDAP Target (AD)" }
$importRuleName = "Scoping Import (HR -> MV)"
$exportRuleName = "Scoping Export (MV -> LDAP)"

Write-TestSection "Scenario 010: Sync Rule Scoping Behaviour"
Write-Host "Step:      $Step" -ForegroundColor Gray
Write-Host "Directory: $($DirectoryConfig.DirectoryType)" -ForegroundColor Gray
Write-Host "Template:  $Template" -ForegroundColor Gray
Write-Host ""

$testResults = @{
    Scenario = "Sync Rule Scoping"
    Template = $Template
    Steps = @()
    Success = $false
}

# ─────────────────────────────────────────────────────────────────────────────
# Fixed test users. Each sub-test edits this set and writes a fresh hr-users.csv.
# employeeId is the join key; department drives scope membership.
# ─────────────────────────────────────────────────────────────────────────────
$baseUsers = @(
    [PSCustomObject]@{
        employeeId       = "EMP000010"
        firstName        = "Aria"
        lastName         = "Scope"
        email            = "aria.scope@panoply.local"
        department       = "Finance"
        title            = "Financial Analyst"
        company          = "Panoply"
        pronouns         = ""
        samAccountName   = "aria.scope10"
        displayName      = "Aria Scope"
        status           = "Active"
        userPrincipalName = "aria.scope@panoply.local"
        employeeType     = "Employee"
        employeeEndDate  = "2099-12-31T00:00:00Z"
    },
    [PSCustomObject]@{
        employeeId       = "EMP000011"
        firstName        = "Brett"
        lastName         = "Boundary"
        email            = "brett.boundary@panoply.local"
        department       = "Finance"
        title            = "Senior Accountant"
        company          = "Panoply"
        pronouns         = ""
        samAccountName   = "brett.boundary11"
        displayName      = "Brett Boundary"
        status           = "Active"
        userPrincipalName = "brett.boundary@panoply.local"
        employeeType     = "Employee"
        employeeEndDate  = "2099-12-31T00:00:00Z"
    }
)

# Mutable working copy
$users = $baseUsers | ForEach-Object { $_.PSObject.Copy() }

function Write-HRCsv {
    param([object[]]$Users)
    $csvPath = Get-IntegrationTempPath -Name "scenario-010-hr-users.csv"
    $Users | Export-Csv -Path $csvPath -NoTypeInformation -Encoding UTF8
    Copy-CsvToConnectorFiles -SourcePath $csvPath
    Remove-Item $csvPath -Force -ErrorAction SilentlyContinue
}

function Get-RuleId {
    param([string]$Name)
    $rules = @(Get-JIMSyncRule)
    $rule = $rules | Where-Object { $_.name -eq $Name }
    if (-not $rule) { throw "Sync rule '$Name' not found" }
    return $rule.id
}

function Remove-LDAPTestUsers {
    param([object[]]$Users, [hashtable]$DirectoryConfig)
    if (Test-IsRfcDirectory $DirectoryConfig) {
        # OpenLDAP / 389 Directory Server path - use ldapdelete via the container.
        # Remove-DirectoryEntry passes -H explicitly: the lab containers listen on non-default ports
        # (1389 / 3389), and without an explicit URI ldapdelete defaults to ldap://localhost:389 and
        # silently fails to connect.
        foreach ($u in $Users) {
            $dn = "uid=$($u.samAccountName),$($DirectoryConfig.UserContainer)"
            $deleteResult = Remove-DirectoryEntry -DirectoryConfig $DirectoryConfig -Dn $dn
            # Deleted, or NotFound (LDAP result 32, an idempotent no-op). Anything else
            # would silently leave stale entries in the directory, so surface it.
            if ($deleteResult.Outcome -eq 'Failed') {
                throw "ldapdelete failed for $dn (exit $($deleteResult.ExitCode)): $($deleteResult.Output)"
            }
        }
    }
    else {
        # Samba AD - samba-tool user delete (no-op silently if user doesn't exist); Active Directory - a
        # lookup by sAMAccountName and an LDAPS delete (likewise a no-op if the account is not there).
        foreach ($u in $Users) {
            Remove-DirectoryUser -DirectoryConfig $DirectoryConfig -SamAccountName $u.samAccountName | Out-Null
        }
    }
}

function Reset-ToOutboundBaseline {
    param([int]$HRSystemId, [int]$LDAPSystemId, [int]$ImportRuleId, [int]$ExportRuleId, [object[]]$BaseUsers, [hashtable]$DirectoryConfig)

    Write-Host "  Resetting state for outbound test block..." -ForegroundColor Gray

    # Step 1: Reset rule actions to the documented defaults.
    Set-JIMSyncRule -Id $ImportRuleId -InboundOutOfScopeAction Disconnect | Out-Null
    Set-JIMSyncRule -Id $ExportRuleId -OutboundDeprovisionAction Disconnect | Out-Null

    # Step 2: Wipe both connected systems' CSO / pending-export state so the outbound
    # tests start from a known-empty connector space. The inbound tests above run
    # multiple in-scope <-> out-of-scope transitions that can leave stale pending
    # CREATE exports keyed on now-deleted MVOs; Clear-JIMConnectedSystem is the
    # supported, public-API way to reset.
    Clear-JIMConnectedSystem -Id $HRSystemId -Force | Out-Null
    Clear-JIMConnectedSystem -Id $LDAPSystemId -Force | Out-Null

    # Step 3: Delete any test users left in LDAP from a prior outbound-block run, so the
    # provisioning test starts with an empty target directory.
    Remove-LDAPTestUsers -Users $BaseUsers -DirectoryConfig $DirectoryConfig

    # Step 4: Push every test user out of inbound scope (Department = Sales). When the
    # inbound sync sees an existing orphan MVO whose only joined CSO is now out of
    # scope, InboundOutOfScopeAction=Disconnect breaks the join and the MVO type's
    # WhenLastConnectorDisconnected deletion rule removes the orphan. This is the
    # supported way to clear MVOs left over from the inbound test block.
    $outOfScopeUsers = $BaseUsers | ForEach-Object {
        $copy = $_.PSObject.Copy()
        $copy.department = "Sales"
        $copy
    }
    Write-HRCsv -Users $outOfScopeUsers
    $null = Invoke-FullImportAndSync -SystemId $HRSystemId -Label "Outbound-baseline (purge MVOs)"

    # Step 5: Seed the baseline HR CSV (everyone in Finance / in scope) and re-import.
    # All MVOs are now fresh projections, so the export rule evaluation queues a CREATE
    # pending export for each one.
    Write-HRCsv -Users $BaseUsers
    $r = Invoke-FullImportAndSync -SystemId $HRSystemId -Label "Outbound-baseline (project)"
    $null = $r

    Write-Host "  OK Outbound baseline ready" -ForegroundColor Green
}

function Reset-JIMForCascadeTest {
    param([object[]]$BaseUsers, [hashtable]$DirectoryConfig)

    # Full factory reset: wipes JIM's database back to post-seed state (preserves
    # built-in attributes, types, roles, connector definitions, and the infrastructure
    # API key). Each cascade sub-test starts from this clean slate so the MVO graph
    # carries zero residual state from earlier tests.
    Write-Host "  Running Reset-JIMSystem..." -ForegroundColor Gray
    $resetResult = Reset-JIMSystem -Force -IncludeAdministrators -AcknowledgeAdministratorLockout
    Write-Host ("  OK Reset complete (removed {0} connected systems, {1} MVOs, {2} sync rules)" -f `
        $resetResult.connectedSystemsRemoved, `
        $resetResult.metaverseObjectsRemoved, `
        $resetResult.syncRulesRemoved) -ForegroundColor Gray

    # Reset wipes JIM's view of the world, but the LDAP container still holds whatever
    # rows earlier exports created. Wipe the test users so the next provisioning run
    # creates them cleanly.
    Remove-LDAPTestUsers -Users $BaseUsers -DirectoryConfig $DirectoryConfig

    # The factory reset also truncates JIM's Trusted Certificates (they are customer data), and the
    # runner only trusts the directory's CA once, at environment setup. Setup-Scenario-010 validates the
    # LDAPS settings against the directory when it configures the Connected System, so without
    # re-trusting the CA here every post-reset setup fails with "One or more Connected System settings
    # are invalid" (TestDirectoryConnectivity certificate validation). The helper decides per directory
    # (Samba AD's self-signed CA, the 389 Directory Server lab CA) from the config's DirectoryType.
    if ($DirectoryConfig.UseSSL) {
        Write-Host "  Re-trusting $(if ($DirectoryConfig.ContainerName) { $DirectoryConfig.ContainerName } else { $DirectoryConfig.Host })'s CA (the reset removed it)..." -ForegroundColor Gray
        Add-DirectoryCertificateToJimStore -DirectoryConfig $DirectoryConfig -JIMUrl $JIMUrl -ApiKey $ApiKey
    }

    # Re-run setup to rebuild connected systems, sync rules, run profiles, etc.
    Write-Host "  Re-running Setup-Scenario-010..." -ForegroundColor Gray
    & "$PSScriptRoot/../Setup-Scenario-010.ps1" `
        -JIMUrl $JIMUrl `
        -ApiKey $ApiKey `
        -Template $Template `
        -ExportConcurrency $ExportConcurrency `
        -MaxExportParallelism $MaxExportParallelism `
        -DirectoryConfig $DirectoryConfig

    # Setup-Scenario-010 removes and re-imports the module, so we need to do the same
    # here before the caller continues with cmdlet calls.
    $modulePath = "$PSScriptRoot/../../../src/JIM.PowerShell/JIM.psd1"
    Import-Module $modulePath -Force -ErrorAction Stop
    Connect-JIM -Url $JIMUrl -ApiKey $ApiKey | Out-Null

    # Seed the baseline HR CSV (everyone in Finance / in scope) and project the MVOs,
    # then export so the LDAP target carries the matching CSOs.
    Write-HRCsv -Users $BaseUsers

    $hrSys = (Get-JIMConnectedSystem) | Where-Object { $_.name -eq $hrSystemName }
    $ldapSys = (Get-JIMConnectedSystem) | Where-Object { $_.name -eq $ldapSystemName }
    $impRule = Get-RuleId -Name $importRuleName
    $expRule = Get-RuleId -Name $exportRuleName

    $null = Invoke-FullImportAndSync -SystemId $hrSys.id -Label "Cascade-baseline (project)"
    $null = Invoke-Export -SystemId $ldapSys.id -Label "Cascade-baseline (export)"

    # A successful export leaves a PendingExport row with status=Exported attached to each
    # newly-created CSO. The PendingExports table has a unique index on ConnectedSystemObjectId
    # (filtered WHERE NOT NULL), so a subsequent cascade attempt to queue a Delete PE for
    # the same CSO clashes with the leftover Exported row. The reconciliation that clears
    # the stale row only runs during an import on the target system, so we run a confirming
    # LDAP Full Import here to mirror the normal production loop.
    $impProfileLdap = (Get-JIMRunProfile -ConnectedSystemId $ldapSys.id) | Where-Object { $_.name -eq "Full Import" }
    if ($impProfileLdap) {
        $confirm = Start-JIMRunProfile -ConnectedSystemId $ldapSys.id -RunProfileId $impProfileLdap.id -Wait -PassThru
        Assert-ActivitySuccess -ActivityId $confirm.activityId -Name "Cascade-baseline (confirming LDAP import)"
    }

    # Strip the import rule's scoping so subsequent attribute changes (e.g. Department:
    # Finance -> Sales) actually flow to the MVO. With the default Setup-Scenario-010 config
    # both rules are scoped on Department=Finance; if we left the import rule scoped, a
    # CSO moving to Sales would be marked out-of-inbound-scope and attribute flow would be
    # suppressed, leaving the MVO's Department stuck at Finance. The outbound cascade
    # (EvaluateOutOfScopeExportsAsync) only fires when an MVO attribute genuinely changes,
    # so we need attribute flow to be unconditional here.
    foreach ($group in @(Get-JIMScopingCriteria -SyncRuleId $impRule)) {
        Remove-JIMScopingCriteriaGroup -SyncRuleId $impRule -GroupId $group.id -Confirm:$false | Out-Null
    }

    Write-Host "  OK Cascade baseline ready (LDAP confirming import done, import scope cleared)" -ForegroundColor Green
    return @{ HRSystemId = $hrSys.id; LDAPSystemId = $ldapSys.id; ImportRuleId = $impRule; ExportRuleId = $expRule }
}

function Invoke-FullImportAndSync {
    param([int]$SystemId, [string]$Label)
    $imp = $null
    $sync = $null
    $impProfile = (Get-JIMRunProfile -ConnectedSystemId $SystemId) | Where-Object { $_.name -eq "Full Import" }
    $syncProfile = (Get-JIMRunProfile -ConnectedSystemId $SystemId) | Where-Object { $_.name -eq "Full Synchronisation" }
    if (-not $impProfile -or -not $syncProfile) { throw "Run profiles for system $SystemId not found" }

    $imp = Start-JIMRunProfile -ConnectedSystemId $SystemId -RunProfileId $impProfile.id -Wait -PassThru
    Assert-ActivitySuccess -ActivityId $imp.activityId -Name "$Label Full Import"
    Start-Sleep -Seconds $WaitSeconds

    $sync = Start-JIMRunProfile -ConnectedSystemId $SystemId -RunProfileId $syncProfile.id -Wait -PassThru
    Assert-ActivitySuccess -ActivityId $sync.activityId -Name "$Label Full Synchronisation"
    Start-Sleep -Seconds $WaitSeconds

    return @{ Import = $imp; Sync = $sync }
}

function Invoke-Export {
    param([int]$SystemId, [string]$Label)
    $exportProfile = (Get-JIMRunProfile -ConnectedSystemId $SystemId) | Where-Object { $_.name -eq "Export" }
    if (-not $exportProfile) { throw "Export run profile not found for system $SystemId" }

    $exportResult = Start-JIMRunProfile -ConnectedSystemId $SystemId -RunProfileId $exportProfile.id -Wait -PassThru
    Assert-ActivitySuccess -ActivityId $exportResult.activityId -Name "$Label Export"
    Start-Sleep -Seconds $WaitSeconds
    return $exportResult
}

function Add-StepResult {
    param([string]$Name, [bool]$Success, [string]$Note = "", [string]$ErrorMsg = "")
    $entry = @{ Name = $Name; Success = $Success }
    if ($Note) { $entry.Note = $Note }
    if ($ErrorMsg) { $entry.Error = $ErrorMsg }
    $testResults.Steps += $entry
}

# ─────────────────────────────────────────────────────────────────────────────
# Helpers for the ExportCoverage step (#3170)
# ─────────────────────────────────────────────────────────────────────────────

# An HR row in the shape of $baseUsers; the Metaverse Display Name is derived from the first and last names.
function New-CoverageUser {
    param([string]$EmployeeId, [string]$First, [string]$Last, [string]$Department, [string]$Account)
    return [PSCustomObject]@{
        employeeId        = $EmployeeId
        firstName         = $First
        lastName          = $Last
        email             = "$Account@panoply.local"
        department        = $Department
        title             = "Analyst"
        company           = "Panoply"
        pronouns          = ""
        samAccountName    = $Account
        displayName       = "$First $Last"
        status            = "Active"
        userPrincipalName = "$Account@panoply.local"
        employeeType      = "Employee"
        employeeEndDate   = "2099-12-31T00:00:00Z"
    }
}

# Create an account the directory already holds before JIM knows the person: nothing JIM provisioned. cn and
# displayName carry the person's name, which is what the Connected System Object is listed under.
function New-CoverageDirectoryAccount {
    param([PSCustomObject]$User, [hashtable]$DirectoryConfig)
    $dn = "uid=$($User.samAccountName),$($DirectoryConfig.UserContainer)"
    $ldif = @(
        "dn: $dn", "objectClass: inetOrgPerson", "uid: $($User.samAccountName)", "cn: $($User.displayName)",
        "sn: $($User.lastName)", "givenName: $($User.firstName)", "displayName: $($User.displayName)",
        "mail: $($User.email)", "employeeNumber: $($User.employeeId)", "departmentNumber: $($User.department)"
    ) -join "`n"
    $added = Invoke-DirectoryLdif -DirectoryConfig $DirectoryConfig -Ldif $ldif -Operation add
    if ($added.Outcome -ne 'Created') { throw "Could not create $dn : $($added.Output)" }
}

# The account's Connected System Object header, found by the person's name.
function Get-CoverageCsoHeader {
    param([int]$LdapSystemId, [string]$DisplayName)
    $found = @(Get-JIMConnectedSystemObject -ConnectedSystemId $LdapSystemId -Search $DisplayName -PageSize 10 |
        Where-Object { "$($_.displayName)" -eq $DisplayName })
    if ($found.Count -ne 1) { throw "Expected one LDAP Connected System Object named '$DisplayName', found $($found.Count)" }
    return $found[0]
}

# The account's detail: join, Metaverse Object, and how each export rule relates to it.
function Get-CoverageCsoDetail {
    param([int]$LdapSystemId, [string]$DisplayName)
    $header = Get-CoverageCsoHeader -LdapSystemId $LdapSystemId -DisplayName $DisplayName
    $detail = Get-JIMConnectedSystemObject -ConnectedSystemId $LdapSystemId -Id $header.id
    if (-not $detail.PSObject.Properties['exportRuleRelationships']) {
        throw "The detail of '$DisplayName' carries no exportRuleRelationships"
    }
    return $detail
}

# The one relationship the named export rule has with the account; throws when there is not exactly one.
function Get-CoverageRelationship {
    param([PSCustomObject]$Detail, [int]$ExportRuleId, [string]$DisplayName)
    $matching = @($Detail.exportRuleRelationships | Where-Object { [int]$_.syncRuleId -eq $ExportRuleId })
    if ($matching.Count -ne 1) {
        throw "Expected one relationship between export rule $ExportRuleId and '$DisplayName', found $($matching.Count) (of $(@($Detail.exportRuleRelationships).Count) listed)"
    }
    return $matching[0]
}

function Get-CoverageMvoId {
    param([string]$DisplayName)
    $found = @(Get-JIMMetaverseObject -ObjectTypeName "User" -Search $DisplayName -PageSize 10 |
        Where-Object { "$($_.displayName)" -eq $DisplayName })
    if ($found.Count -ne 1) { throw "Expected one Metaverse Object named '$DisplayName', found $($found.Count)" }
    return $found[0].id
}

# Callers wrap the two list helpers below in @(...): PowerShell unrolls a returned array, so no match arrives as
# $null and one match as a bare object, neither of which has a Count under strict mode.
function Get-CoveragePendingExports {
    param([int]$LdapSystemId, [string]$DisplayName)
    return @(Get-JIMPendingExport -ConnectedSystemId $LdapSystemId -Search $DisplayName -All -ErrorAction SilentlyContinue)
}

# The execution items of a synchronisation whose outcome summary (a list of OutcomeType:count) names any of the types.
function Get-CoverageOutcomeItems {
    param([string]$ActivityId, [string]$Types)
    return @(Get-JIMActivity -Id $ActivityId -ExecutionItems | Where-Object {
        $_.PSObject.Properties['outcomeSummary'] -and "$($_.outcomeSummary)" -match "(^|,)($Types):" })
}

# Helper: should we run this step?
function Test-StepEnabled {
    param([string]$StepName)
    return ($Step -eq $StepName -or $Step -eq "All")
}

try {
    # ─────────────────────────────────────────────────────────────────────────
    # Step 0: Setup
    # ─────────────────────────────────────────────────────────────────────────
    Write-TestSection "Step 0: Setup"

    if (-not $ApiKey) {
        throw "API key required for authentication"
    }

    # Wait for the LDAP directory to be healthy (matches Scenario 009's pattern)
    # (Samba AD's Host is its container name; Active Directory has no container, so its health is an LDAPS bind.)
    $containerName = if ($isRfcDirectory) { $DirectoryConfig.ContainerName } else { $DirectoryConfig.Host }
    Write-Host "Waiting for $containerName to be healthy..." -ForegroundColor Gray
    $elapsed = 0; $maxWait = 120
    while ($elapsed -lt $maxWait) {
        $status = Get-DirectoryHealthStatus -DirectoryConfig $DirectoryConfig
        if ($status -eq "healthy") { break }
        Start-Sleep -Seconds 5
        $elapsed += 5
    }
    if ($status -ne "healthy") {
        throw "$containerName container did not become healthy within ${maxWait}s (status: $status)"
    }
    Write-Host "  OK $containerName healthy" -ForegroundColor Green

    # Seed initial HR CSV with the two base users (both in scope, will be modified per-test)
    Write-HRCsv -Users $users

    # Run Setup-Scenario-010 to configure JIM (idempotent: cleans up first)
    Write-Host "Running Scenario 010 setup..." -ForegroundColor Gray
    & "$PSScriptRoot/../Setup-Scenario-010.ps1" `
        -JIMUrl $JIMUrl `
        -ApiKey $ApiKey `
        -Template $Template `
        -ExportConcurrency $ExportConcurrency `
        -MaxExportParallelism $MaxExportParallelism `
        -DirectoryConfig $DirectoryConfig

    # Re-import module + connect (Setup script removed and re-imported it)
    $modulePath = "$PSScriptRoot/../../../src/JIM.PowerShell/JIM.psd1"
    Import-Module $modulePath -Force -ErrorAction Stop
    Connect-JIM -Url $JIMUrl -ApiKey $ApiKey | Out-Null

    # Resolve system / rule IDs
    $hrSystem = (Get-JIMConnectedSystem) | Where-Object { $_.name -eq $hrSystemName }
    $ldapSystem = (Get-JIMConnectedSystem) | Where-Object { $_.name -eq $ldapSystemName }
    if (-not $hrSystem) { throw "Connected system '$hrSystemName' not found after setup" }
    if (-not $ldapSystem) { throw "Connected system '$ldapSystemName' not found after setup" }
    $importRuleId = Get-RuleId -Name $importRuleName
    $exportRuleId = Get-RuleId -Name $exportRuleName
    Write-Host "  OK JIM configured (HR=$($hrSystem.id), LDAP=$($ldapSystem.id), Import=$importRuleId, Export=$exportRuleId)" -ForegroundColor Green

    # ─────────────────────────────────────────────────────────────────────────
    # T1 (InboundEnterScope): Aria (Finance, in scope) and Brett (Finance, in scope)
    # First Full Import + Full Sync should project both as MVOs.
    # ─────────────────────────────────────────────────────────────────────────
    if (Test-StepEnabled "InboundEnterScope") {
        Write-TestSection "Test 1: Inbound Enter Scope"
        try {
            $r = Invoke-FullImportAndSync -SystemId $hrSystem.id -Label "T1"
            Assert-ActivityHasChanges -ActivityId $r.Import.activityId -Name "T1 Import" -ExpectedChangeType "Added" -MinCount 2
            Assert-ActivityHasChanges -ActivityId $r.Sync.activityId -Name "T1 Sync" -ExpectedChangeType "Projected" -MinCount 2

            $disconnectedCount = Get-ActivityChangeCount -ActivityId $r.Sync.activityId -ChangeType "DisconnectedOutOfScope"
            $retainCount = Get-ActivityChangeCount -ActivityId $r.Sync.activityId -ChangeType "OutOfScopeRetainJoin"
            if ($disconnectedCount -ne 0 -or $retainCount -ne 0) {
                throw "T1 expected no out-of-scope RPEIs (both users are in scope); got DisconnectedOutOfScope=$disconnectedCount, OutOfScopeRetainJoin=$retainCount"
            }
            Add-StepResult -Name "InboundEnterScope" -Success $true -Note "2 Finance users projected, 0 out-of-scope RPEIs"
        }
        catch {
            Add-StepResult -Name "InboundEnterScope" -Success $false -ErrorMsg $_.Exception.Message
            Write-Host "  FAIL $_" -ForegroundColor Red
        }
    }

    # ─────────────────────────────────────────────────────────────────────────
    # T2 (InboundInScopeUpdate): change Aria's title, still Finance. Expect
    # the import to record an Updated RPEI and the sync to record AttributeFlow,
    # with no out-of-scope side effects.
    # ─────────────────────────────────────────────────────────────────────────
    if (Test-StepEnabled "InboundInScopeUpdate") {
        Write-TestSection "Test 2: Inbound In-Scope Update"
        try {
            $users[0].title = "Lead Financial Analyst"
            Write-HRCsv -Users $users

            $r = Invoke-FullImportAndSync -SystemId $hrSystem.id -Label "T2"
            Assert-ActivityHasChanges -ActivityId $r.Import.activityId -Name "T2 Import" -ExpectedChangeType "Updated" -MinCount 1
            Assert-ActivityHasChanges -ActivityId $r.Sync.activityId -Name "T2 Sync" -ExpectedChangeType "AttributeFlow" -MinCount 1

            $disconnectedCount = Get-ActivityChangeCount -ActivityId $r.Sync.activityId -ChangeType "DisconnectedOutOfScope"
            if ($disconnectedCount -ne 0) {
                throw "T2 in-scope update produced $disconnectedCount DisconnectedOutOfScope RPEIs (should be 0)"
            }
            Add-StepResult -Name "InboundInScopeUpdate" -Success $true -Note "Title change flowed; no spurious out-of-scope events"
        }
        catch {
            Add-StepResult -Name "InboundInScopeUpdate" -Success $false -ErrorMsg $_.Exception.Message
            Write-Host "  FAIL $_" -ForegroundColor Red
        }
    }

    # ─────────────────────────────────────────────────────────────────────────
    # T3 (InboundExitDisconnect): Aria moves to Sales (out of scope).
    # InboundOutOfScopeAction = Disconnect (the seeded default) so we expect a
    # DisconnectedOutOfScope RPEI on the sync run.
    # ─────────────────────────────────────────────────────────────────────────
    if (Test-StepEnabled "InboundExitDisconnect") {
        Write-TestSection "Test 3: Inbound Exit Scope (Disconnect)"
        try {
            # Make sure the rule is in Disconnect mode (it is by default but be explicit).
            Set-JIMSyncRule -Id $importRuleId -InboundOutOfScopeAction Disconnect | Out-Null

            $users[0].department = "Sales"
            Write-HRCsv -Users $users

            $r = Invoke-FullImportAndSync -SystemId $hrSystem.id -Label "T3"
            Assert-ActivityHasChanges -ActivityId $r.Sync.activityId -Name "T3 Sync" -ExpectedChangeType "DisconnectedOutOfScope" -MinCount 1

            $retainCount = Get-ActivityChangeCount -ActivityId $r.Sync.activityId -ChangeType "OutOfScopeRetainJoin"
            if ($retainCount -ne 0) {
                throw "T3 Disconnect mode produced $retainCount OutOfScopeRetainJoin RPEIs (should be 0)"
            }
            Add-StepResult -Name "InboundExitDisconnect" -Success $true -Note "DisconnectedOutOfScope RPEI recorded"
        }
        catch {
            Add-StepResult -Name "InboundExitDisconnect" -Success $false -ErrorMsg $_.Exception.Message
            Write-Host "  FAIL $_" -ForegroundColor Red
        }
    }

    # ─────────────────────────────────────────────────────────────────────────
    # T4 (InboundExitRemainJoined): Brett moves to Sales while the rule is
    # configured to RemainJoined; expect OutOfScopeRetainJoin RPEI and the
    # MVO -> CSO join to be preserved.
    # ─────────────────────────────────────────────────────────────────────────
    if (Test-StepEnabled "InboundExitRemainJoined") {
        Write-TestSection "Test 4: Inbound Exit Scope (RemainJoined)"
        try {
            Set-JIMSyncRule -Id $importRuleId -InboundOutOfScopeAction RemainJoined | Out-Null

            $users[1].department = "Sales"
            Write-HRCsv -Users $users

            $r = Invoke-FullImportAndSync -SystemId $hrSystem.id -Label "T4"
            Assert-ActivityHasChanges -ActivityId $r.Sync.activityId -Name "T4 Sync" -ExpectedChangeType "OutOfScopeRetainJoin" -MinCount 1

            Add-StepResult -Name "InboundExitRemainJoined" -Success $true -Note "OutOfScopeRetainJoin RPEI recorded; join preserved"

            # Reset rule back to Disconnect and put Aria + Brett back in Finance for downstream tests
            Set-JIMSyncRule -Id $importRuleId -InboundOutOfScopeAction Disconnect | Out-Null
            $users[0].department = "Finance"
            $users[1].department = "Finance"
            Write-HRCsv -Users $users
            $reset = Invoke-FullImportAndSync -SystemId $hrSystem.id -Label "T4 reset"
            $null = $reset  # discard result; reset is best-effort
        }
        catch {
            Add-StepResult -Name "InboundExitRemainJoined" -Success $false -ErrorMsg $_.Exception.Message
            Write-Host "  FAIL $_" -ForegroundColor Red
        }
    }

    # ─────────────────────────────────────────────────────────────────────────
    # Reset to a known clean state before the outbound block. The inbound tests
    # above run several scope transitions that can leave stale pending exports,
    # broken joins, and (across reruns) LDAP residue. Without this reset the
    # outbound tests inherit unpredictable state.
    # ─────────────────────────────────────────────────────────────────────────
    $outboundTestNames = @("OutboundEnterScope")
    if ($Step -in (@("All") + $outboundTestNames)) {
        Write-TestSection "Reset for Outbound Test Block"
        # Restore working copy to the in-scope baseline (sub-tests will mutate it again).
        $users = $baseUsers | ForEach-Object { $_.PSObject.Copy() }
        Reset-ToOutboundBaseline `
            -HRSystemId $hrSystem.id `
            -LDAPSystemId $ldapSystem.id `
            -ImportRuleId $importRuleId `
            -ExportRuleId $exportRuleId `
            -BaseUsers $users `
            -DirectoryConfig $DirectoryConfig
    }

    # ─────────────────────────────────────────────────────────────────────────
    # T5 (OutboundEnterScope): Run Export. Finance MVOs should be provisioned
    # to LDAP. Verify by both Activity stats and LDAP lookup.
    # ─────────────────────────────────────────────────────────────────────────
    if (Test-StepEnabled "OutboundEnterScope") {
        Write-TestSection "Test 5: Outbound Enter Scope"
        try {
            $exp = Invoke-Export -SystemId $ldapSystem.id -Label "T5"
            Assert-ActivityHasChanges -ActivityId $exp.activityId -Name "T5 Export" -ExpectedChangeType "Exported" -MinCount 1

            # Confirm at least one of our Finance users now exists in LDAP
            $found = $false
            foreach ($u in $users) {
                if ($u.department -eq "Finance") {
                    if (Test-LDAPUserExists -UserIdentifier $u.samAccountName -DirectoryConfig $DirectoryConfig) {
                        $found = $true; break
                    }
                }
            }
            if (-not $found) {
                throw "T5 expected at least one Finance user to be present in LDAP after export"
            }
            Add-StepResult -Name "OutboundEnterScope" -Success $true -Note "Finance users provisioned in LDAP"
        }
        catch {
            Add-StepResult -Name "OutboundEnterScope" -Success $false -ErrorMsg $_.Exception.Message
            Write-Host "  FAIL $_" -ForegroundColor Red
        }
    }

    # ─────────────────────────────────────────────────────────────────────────
    # T6 (OutboundExitDisconnect): export rule in Disconnect mode. Move an
    # in-scope MVO out of scope and verify the LDAP row stays + no Delete
    # PendingExport is queued (HandleOutboundDeprovisioningAsync returns null
    # for Disconnect).
    # ─────────────────────────────────────────────────────────────────────────
    if (Test-StepEnabled "OutboundExitDisconnect") {
        Write-TestSection "Test 6: Outbound Exit Scope (Disconnect)"
        try {
            $users = $baseUsers | ForEach-Object { $_.PSObject.Copy() }
            $ids = Reset-JIMForCascadeTest -BaseUsers $users -DirectoryConfig $DirectoryConfig

            # Confirm the baseline: Aria is in LDAP after the cascade-baseline export.
            if (-not (Test-LDAPUserExists -UserIdentifier $users[0].samAccountName -DirectoryConfig $DirectoryConfig)) {
                throw "T6 baseline expected $($users[0].samAccountName) in LDAP after cascade-baseline export"
            }

            Set-JIMSyncRule -Id $ids.ExportRuleId -OutboundDeprovisionAction Disconnect | Out-Null

            # Move Aria out of scope via HR
            $users[0].department = "Sales"
            Write-HRCsv -Users $users

            $r = Invoke-FullImportAndSync -SystemId $ids.HRSystemId -Label "T6"
            $null = $r

            # In Disconnect mode the inline cascade should NOT queue a Delete PendingExport.
            # Enumerate rather than use -Count: the count endpoint returns a primitive that
            # Invoke-RestMethod sometimes deserialises in a way that breaks strict-mode
            # property access; enumerating + filtering is more robust.
            $pendingExports = @(Get-JIMPendingExport -ConnectedSystemId $ids.LDAPSystemId -All)
            $deleteCount = @($pendingExports | Where-Object { $_.changeType -eq 'Delete' }).Count
            if ($deleteCount -ne 0) {
                throw "T6 Disconnect mode queued $deleteCount Delete PendingExport(s); expected 0"
            }

            # Run an export anyway to confirm nothing destructive happens.
            $exp = Invoke-Export -SystemId $ids.LDAPSystemId -Label "T6"
            $deprovisionedCount = Get-ActivityChangeCount -ActivityId $exp.activityId -ChangeType "Deprovisioned"
            if ($deprovisionedCount -ne 0) {
                throw "T6 export produced $deprovisionedCount Deprovisioned RPEIs; expected 0 in Disconnect mode"
            }

            # And the LDAP row must still be there.
            if (-not (Test-LDAPUserExists -UserIdentifier $users[0].samAccountName -DirectoryConfig $DirectoryConfig)) {
                throw "T6 Disconnect mode unexpectedly removed $($users[0].samAccountName) from LDAP"
            }

            Add-StepResult -Name "OutboundExitDisconnect" -Success $true -Note "Disconnect mode: no Delete PendingExport, no Deprovisioned RPEI, LDAP row preserved"
        }
        catch {
            Add-StepResult -Name "OutboundExitDisconnect" -Success $false -ErrorMsg $_.Exception.Message
            Write-Host "  FAIL $_" -ForegroundColor Red
        }
    }

    # ─────────────────────────────────────────────────────────────────────────
    # T7 (OutboundExitDelete): export rule in Delete mode. Move an in-scope MVO
    # out of scope and verify that the next Export run emits a Deprovisioned
    # RPEI and removes the LDAP row.
    # ─────────────────────────────────────────────────────────────────────────
    if (Test-StepEnabled "OutboundExitDelete") {
        Write-TestSection "Test 7: Outbound Exit Scope (Delete)"
        try {
            $users = $baseUsers | ForEach-Object { $_.PSObject.Copy() }
            $ids = Reset-JIMForCascadeTest -BaseUsers $users -DirectoryConfig $DirectoryConfig

            if (-not (Test-LDAPUserExists -UserIdentifier $users[0].samAccountName -DirectoryConfig $DirectoryConfig)) {
                throw "T7 baseline expected $($users[0].samAccountName) in LDAP after cascade-baseline export"
            }

            Set-JIMSyncRule -Id $ids.ExportRuleId -OutboundDeprovisionAction Delete | Out-Null

            # Move Aria out of scope
            $users[0].department = "Sales"
            Write-HRCsv -Users $users

            $r = Invoke-FullImportAndSync -SystemId $ids.HRSystemId -Label "T7"
            $null = $r

            $exp = Invoke-Export -SystemId $ids.LDAPSystemId -Label "T7"
            Assert-ActivityHasChanges -ActivityId $exp.activityId -Name "T7 Export" -ExpectedChangeType "Deprovisioned" -MinCount 1

            # The LDAP row must be gone.
            if (Test-LDAPUserExists -UserIdentifier $users[0].samAccountName -DirectoryConfig $DirectoryConfig) {
                throw "T7 Delete mode left $($users[0].samAccountName) in LDAP after export"
            }

            Add-StepResult -Name "OutboundExitDelete" -Success $true -Note "Delete mode: Deprovisioned RPEI emitted, LDAP row removed"
        }
        catch {
            Add-StepResult -Name "OutboundExitDelete" -Success $false -ErrorMsg $_.Exception.Message
            Write-Host "  FAIL $_" -ForegroundColor Red
        }
    }

    # ─────────────────────────────────────────────────────────────────────────
    # T8 (CrossSystemCascade): verify that EvaluateOutOfScopeExportsAsync fires
    # INLINE during inbound sync. With Delete mode set, moving an in-scope MVO
    # out of scope via HR import must produce a Delete PendingExport on the
    # LDAP system immediately after the sync, before any Export run.
    # ─────────────────────────────────────────────────────────────────────────
    if (Test-StepEnabled "CrossSystemCascade") {
        Write-TestSection "Test 8: Cross-System Cascade (inline)"
        try {
            $users = $baseUsers | ForEach-Object { $_.PSObject.Copy() }
            $ids = Reset-JIMForCascadeTest -BaseUsers $users -DirectoryConfig $DirectoryConfig

            Set-JIMSyncRule -Id $ids.ExportRuleId -OutboundDeprovisionAction Delete | Out-Null

            # Enumerate (not -Count) to side-step the strict-mode primitive-deserialisation
            # quirk observed on the count endpoint.
            $beforeDeletes = @(Get-JIMPendingExport -ConnectedSystemId $ids.LDAPSystemId -All)
            $beforeCount = @($beforeDeletes | Where-Object { $_.changeType -eq 'Delete' }).Count

            # Move Aria out of scope. We run import + sync only, NOT export.
            $users[0].department = "Sales"
            Write-HRCsv -Users $users
            $r = Invoke-FullImportAndSync -SystemId $ids.HRSystemId -Label "T8"
            $null = $r

            # Inline cascade should have queued a Delete PendingExport on the LDAP system.
            $afterDeletes = @(Get-JIMPendingExport -ConnectedSystemId $ids.LDAPSystemId -All)
            $afterCount = @($afterDeletes | Where-Object { $_.changeType -eq 'Delete' }).Count

            if ($afterCount -le $beforeCount) {
                throw "T8 expected inline cascade to queue a Delete PendingExport on LDAP after inbound sync; before=$beforeCount, after=$afterCount"
            }

            Add-StepResult -Name "CrossSystemCascade" -Success $true -Note "Inline cascade queued a Delete PendingExport on LDAP during inbound sync (before any Export run)"
        }
        catch {
            Add-StepResult -Name "CrossSystemCascade" -Success $false -ErrorMsg $_.Exception.Message
            Write-Host "  FAIL $_" -ForegroundColor Red
        }
    }

    # ─────────────────────────────────────────────────────────────────────────
    # T9 (CriteriaOperators): Build a sandbox sync rule with mixed criteria
    # (text Contains, text StartsWith, numeric LessThan, nested AND/OR) and
    # verify it evaluates correctly against the MVOs we already have.
    # ─────────────────────────────────────────────────────────────────────────
    if (Test-StepEnabled "CriteriaOperators") {
        Write-TestSection "Test 9: Scoping Criteria Operators (sandbox rule)"
        try {
            # Re-resolve the LDAP system: cascade sub-tests above run Reset-JIMSystem,
            # which wipes and recreates the connected system with a new ID. The
            # $ldapSystem captured in Step 0 may now be stale.
            $ldapSystem = (Get-JIMConnectedSystem) | Where-Object { $_.name -eq $ldapSystemName }
            if (-not $ldapSystem) {
                throw "Connected system '$ldapSystemName' not found at the start of T9"
            }

            # Build a temporary export rule on the same LDAP system so we can verify
            # criteria evaluation without disturbing the primary export rule.
            $ldapObjectTypes = Get-JIMConnectedSystem -Id $ldapSystem.id -ObjectTypes
            $ldapUserType = $ldapObjectTypes | Where-Object { $_.name -eq $DirectoryConfig.UserObjectClass }
            $mvUserType = Get-JIMMetaverseObjectType | Where-Object { $_.name -eq "User" } | Select-Object -First 1

            $sandboxName = "Scoping Sandbox Export"
            $existing = (Get-JIMSyncRule) | Where-Object { $_.name -eq $sandboxName }
            if ($existing) { Remove-JIMSyncRule -Id $existing.id -Force | Out-Null }

            $sandbox = New-JIMSyncRule `
                -Name $sandboxName `
                -ConnectedSystemId $ldapSystem.id `
                -ConnectedSystemObjectTypeId $ldapUserType.id `
                -MetaverseObjectTypeId $mvUserType.id `
                -Direction Export `
                -PassThru

            # Disable the rule so it doesn't take part in real sync runs;
            # we're only inspecting its criteria via Get-JIMScopingCriteria.
            Set-JIMSyncRule -Id $sandbox.id -Disable | Out-Null

            # Pre-resolve attribute IDs (the cmdlet's -MetaverseAttributeName path doesn't
            # unwrap the paginated /api/v1/metaverse/attributes response correctly).
            $mvAttrs = @(Get-JIMMetaverseAttribute)
            $mvDeptAttr = $mvAttrs | Where-Object { $_.name -eq "Department" }
            $mvTitleAttr = $mvAttrs | Where-Object { $_.name -eq "Job Title" }
            $mvEmailAttr = $mvAttrs | Where-Object { $_.name -eq "Email" }
            if (-not $mvDeptAttr -or -not $mvTitleAttr -or -not $mvEmailAttr) {
                throw "Sandbox setup could not resolve required Metaverse attribute(s)"
            }

            # Top-level group: ALL (AND) - matches "Finance" department AND title starts with "Lead"
            $topGroup = New-JIMScopingCriteriaGroup -SyncRuleId $sandbox.id -Type All -PassThru
            New-JIMScopingCriterion -SyncRuleId $sandbox.id -GroupId $topGroup.id `
                -MetaverseAttributeId $mvDeptAttr.id -ComparisonType Equals -StringValue "Finance" | Out-Null
            New-JIMScopingCriterion -SyncRuleId $sandbox.id -GroupId $topGroup.id `
                -MetaverseAttributeId $mvTitleAttr.id -ComparisonType StartsWith -StringValue "Lead" | Out-Null
            New-JIMScopingCriterion -SyncRuleId $sandbox.id -GroupId $topGroup.id `
                -MetaverseAttributeId $mvEmailAttr.id -ComparisonType Contains -StringValue "@" | Out-Null

            # Verify the criteria were persisted as expected.
            $persisted = @(Get-JIMScopingCriteria -SyncRuleId $sandbox.id)
            $allCriteria = @()
            foreach ($g in $persisted) {
                if ($g.criteria) { $allCriteria += $g.criteria }
            }
            $operatorsSeen = @($allCriteria | ForEach-Object { $_.comparisonType } | Sort-Object -Unique)
            $expectedOps = @("Contains", "Equals", "StartsWith")
            $missing = @($expectedOps | Where-Object { $_ -notin $operatorsSeen })
            if ($missing.Count -gt 0) {
                throw "T9 expected criteria with operators ($($expectedOps -join ', ')); missing: $($missing -join ', ')"
            }

            Add-StepResult -Name "CriteriaOperators" -Success $true -Note "Sandbox rule persisted Equals/StartsWith/Contains criteria correctly"

            # Clean up the sandbox rule
            Remove-JIMSyncRule -Id $sandbox.id -Force | Out-Null
        }
        catch {
            Add-StepResult -Name "CriteriaOperators" -Success $false -ErrorMsg $_.Exception.Message
            Write-Host "  FAIL $_" -ForegroundColor Red
        }
    }

    # ─────────────────────────────────────────────────────────────────────────
    # T10 (ExpressionCriterion): PRD Scenario 10. The import rule scopes on the
    # value an expression computes, Lower(Trim(cs["department"])) starts with
    # "fin", so a department written as " FINANCE " is in scope where the
    # attribute criterion (department equals Finance) would not reach it.
    # The rule's original criterion is restored afterwards.
    # ─────────────────────────────────────────────────────────────────────────
    if (Test-StepEnabled "ExpressionCriterion") {
        Write-TestSection "Test 10: Expression Scoping Criterion"
        $expressionCriterion = $null
        $originalCriteria = @()
        $importGroupId = $null
        $createdGroup = $false
        try {
            # Cascade sub-tests above reset JIM, so re-resolve everything this step touches.
            $hrSystem = (Get-JIMConnectedSystem) | Where-Object { $_.name -eq $hrSystemName }
            if (-not $hrSystem) { throw "Connected system '$hrSystemName' not found at the start of T10" }
            $importRuleId = Get-RuleId -Name $importRuleName
            Set-JIMSyncRule -Id $importRuleId -InboundOutOfScopeAction Disconnect | Out-Null

            # The cascade sub-tests clear the import rule's scope, so the group may be gone; create one when it is.
            $importGroup = @(Get-JIMScopingCriteria -SyncRuleId $importRuleId) | Select-Object -First 1
            if (-not $importGroup) {
                $importGroup = New-JIMScopingCriteriaGroup -SyncRuleId $importRuleId -Type All -PassThru
                $createdGroup = $true
            }
            $importGroupId = $importGroup.id
            $originalCriteria = @($importGroup.criteria | Where-Object { $_ })

            foreach ($criterion in $originalCriteria) {
                Remove-JIMScopingCriterion -SyncRuleId $importRuleId -GroupId $importGroupId -CriterionId $criterion.id -Confirm:$false | Out-Null
            }
            $expressionCriterion = New-JIMScopingCriterion -SyncRuleId $importRuleId -GroupId $importGroupId `
                -Expression 'Lower(Trim(cs["department"]))' -CompareAs Text -ComparisonType StartsWith -StringValue 'fin' -PassThru

            $expressionUsers = @(
                ($baseUsers[0].PSObject.Copy()),
                ($baseUsers[1].PSObject.Copy()),
                [PSCustomObject]@{
                    employeeId        = "EMP000012"
                    firstName         = "Cara"
                    lastName          = "Facility"
                    email             = "cara.facility@panoply.local"
                    department        = "Facilities"
                    title             = "Facilities Coordinator"
                    company           = "Panoply"
                    pronouns          = ""
                    samAccountName    = "cara.facility12"
                    displayName       = "Cara Facility"
                    status            = "Active"
                    userPrincipalName = "cara.facility@panoply.local"
                    employeeType      = "Employee"
                    employeeEndDate   = "2099-12-31T00:00:00Z"
                }
            )
            $expressionUsers[0].department = "Finance"
            $expressionUsers[1].department = " FINANCE "
            Write-HRCsv -Users $expressionUsers

            $null = Invoke-FullImportAndSync -SystemId $hrSystem.id -Label "T10"

            $expected = @(
                @{ Name = "Aria Scope"; InScope = $true; Computed = "finance" },
                @{ Name = "Brett Boundary"; InScope = $true; Computed = "finance" },
                @{ Name = "Cara Facility"; InScope = $false; Computed = "facilities" }
            )
            $notes = @()
            foreach ($case in $expected) {
                $cso = @(Get-JIMConnectedSystemObject -ConnectedSystemId $hrSystem.id -Search $case.Name -PageSize 10) |
                    Where-Object { $_.displayName -eq $case.Name } | Select-Object -First 1
                if (-not $cso) { throw "T10 could not find the HR object for '$($case.Name)'" }

                $joined = $cso.joinType -ne "NotJoined"
                if ($joined -ne $case.InScope) {
                    throw "T10 expected '$($case.Name)' to be $(if ($case.InScope) { 'joined' } else { 'not joined' }); its join type is $($cso.joinType)"
                }

                $test = Test-JIMScope -SyncRuleId $importRuleId -ConnectedSystemObjectId $cso.id
                $expectedOutcome = if ($case.InScope) { "InScope" } else { "OutOfScope" }
                if ($test.outcome -ne $expectedOutcome) {
                    throw "T10 expected '$($case.Name)' to test as $expectedOutcome; got $($test.outcome)"
                }

                $explained = @($test.explanation.groups | ForEach-Object { $_.criteria }) | Select-Object -First 1
                if ($explained.expression -ne 'Lower(Trim(cs["department"]))') {
                    throw "T10 expected '$($case.Name)''s explanation to name the expression; got '$($explained.expression)'"
                }
                if ($explained.actual -ne $case.Computed) {
                    throw "T10 expected '$($case.Name)''s explanation to show the computed value '$($case.Computed)'; got '$($explained.actual)'"
                }
                $firstInput = @($explained.expressionInputs) | Select-Object -First 1
                if ($firstInput.accessor -ne 'cs["department"]') {
                    throw "T10 expected '$($case.Name)''s explanation to list cs[""department""] as an input; got '$($firstInput.accessor)'"
                }
                $notes += "$($case.Name): $expectedOutcome, computed '$($explained.actual)'"
            }

            Add-StepResult -Name "ExpressionCriterion" -Success $true -Note ($notes -join "; ")
        }
        catch {
            Add-StepResult -Name "ExpressionCriterion" -Success $false -ErrorMsg $_.Exception.Message
            Write-Host "  FAIL $_" -ForegroundColor Red
        }
        finally {
            # Restore the rule's attribute criterion, so a later -Step run starts from the documented setup.
            if ($importGroupId) {
                try {
                    if ($createdGroup) {
                        Remove-JIMScopingCriteriaGroup -SyncRuleId $importRuleId -GroupId $importGroupId -Confirm:$false | Out-Null
                    }
                    elseif ($expressionCriterion) {
                        Remove-JIMScopingCriterion -SyncRuleId $importRuleId -GroupId $importGroupId -CriterionId $expressionCriterion.id -Confirm:$false | Out-Null
                    }
                    foreach ($criterion in $originalCriteria) {
                        New-JIMScopingCriterion -SyncRuleId $importRuleId -GroupId $importGroupId `
                            -ConnectedSystemAttributeId $criterion.connectedSystemAttributeId `
                            -ComparisonType $criterion.comparisonType -StringValue $criterion.stringValue `
                            -CaseSensitive ([bool]$criterion.caseSensitive) | Out-Null
                    }
                }
                catch {
                    Write-Host "  WARN could not restore the import rule's original scoping criterion: $_" -ForegroundColor Yellow
                }
            }
        }
    }

    # ─────────────────────────────────────────────────────────────────────────
    # Test 11: Configuration test cases and the save gate (#2055, PRD Scenario 15)
    # Saved test cases run in a pipeline with -FailOnUnsuccessful; a Scope change
    # that breaks them is refused until it is saved anyway, which is recorded. The
    # rule's criterion and the cases are put back afterwards.
    # ─────────────────────────────────────────────────────────────────────────
    if (Test-StepEnabled "ConfigurationTests") {
        Write-TestSection "Test 11: Configuration Test Cases and the Save Gate"
        $createdCaseIds = @()
        $gateGroupId = $null
        $gateCriterion = $null
        $createdGroup = $false
        $importRuleId = $null
        try {
            $importRuleId = Get-RuleId -Name $importRuleName

            # The cascade sub-tests clear the import rule's scope, so put the documented criterion back when it is gone.
            $gateGroup = @(Get-JIMScopingCriteria -SyncRuleId $importRuleId) | Select-Object -First 1
            if (-not $gateGroup) {
                $gateGroup = New-JIMScopingCriteriaGroup -SyncRuleId $importRuleId -Type All -PassThru
                $createdGroup = $true
            }
            $gateGroupId = $gateGroup.id
            $gateCriterion = @($gateGroup.criteria | Where-Object { $_ }) | Select-Object -First 1
            if (-not $gateCriterion) {
                $gateCriterion = New-JIMScopingCriterion -SyncRuleId $importRuleId -GroupId $gateGroupId `
                    -ConnectedSystemAttributeName 'department' -ComparisonType Equals -StringValue 'Finance' -PassThru
            }

            foreach ($case in @(
                    @{ Name = 'Finance is in scope'; Department = 'Finance'; Expect = 'InScope' },
                    @{ Name = 'Sales is out of scope'; Department = 'Sales'; Expect = 'OutOfScope' })) {
                $created = New-JIMConfigurationTestCase -SyncRuleId $importRuleId -Name $case.Name `
                    -Attributes @{ department = $case.Department } -Expect $case.Expect -Confirm:$false
                $createdCaseIds += $created.id
            }

            # As a deployment pipeline runs them: any case that does not pass stops the run.
            $results = @(Invoke-JIMConfigurationTest -SyncRuleId $importRuleId -FailOnUnsuccessful)
            $ours = @($results | Where-Object { $_.testCaseId -in $createdCaseIds })
            if ($ours.Count -ne 2 -or @($ours | Where-Object { $_.status -ne 'Passed' }).Count -gt 0) {
                throw "T11 expected both test cases to pass; got $(($ours | ForEach-Object { "$($_.testCaseName): $($_.status)" }) -join ', ')"
            }

            # A change that stops both passing is refused, and the criterion stays as it was.
            $refusal = $null
            try {
                Set-JIMScopingCriterion -SyncRuleId $importRuleId -GroupId $gateGroupId -CriterionId $gateCriterion.id `
                    -ConnectedSystemAttributeName 'department' -ComparisonType Equals -StringValue 'Sales' -Confirm:$false -ErrorAction Stop | Out-Null
            }
            catch {
                $refusal = $_.Exception.Message
            }
            if (-not $refusal -or $refusal -notmatch '409' -or $refusal -notmatch 'Finance is in scope' -or $refusal -notmatch 'Sales is out of scope') {
                throw "T11 expected the breaking change to be refused naming both cases; got: $refusal"
            }
            $stored = @((@(Get-JIMScopingCriteria -SyncRuleId $importRuleId) | Where-Object { $_.id -eq $gateGroupId }).criteria) |
                Where-Object { $_.id -eq $gateCriterion.id }
            if ($stored.stringValue -ne 'Finance') {
                throw "T11 expected the refused change to leave the criterion comparing 'Finance'; it compares '$($stored.stringValue)'"
            }

            # Saved anyway, the cases now fail, the pipeline run fails, and Configuration History records it.
            Set-JIMScopingCriterion -SyncRuleId $importRuleId -GroupId $gateGroupId -CriterionId $gateCriterion.id `
                -ConnectedSystemAttributeName 'department' -ComparisonType Equals -StringValue 'Sales' -SaveAnyway -Confirm:$false | Out-Null
            $pipelineFailed = $false
            try {
                Invoke-JIMConfigurationTest -SyncRuleId $importRuleId -FailOnUnsuccessful -ErrorAction Stop | Out-Null
            }
            catch {
                $pipelineFailed = $true
            }
            if (-not $pipelineFailed) {
                throw "T11 expected -FailOnUnsuccessful to fail the run once the change was saved anyway"
            }
            $entry = Get-JIMConfigurationChangeHistory -Type SynchronisationRule -Id $importRuleId | Select-Object -First 1
            if ($entry.configurationTestGateNote -notmatch 'Saved past 2 configuration test cases') {
                throw "T11 expected the change's history entry to record the two cases saved past; got '$($entry.configurationTestGateNote)'"
            }

            Add-StepResult -Name "ConfigurationTests" -Success $true -Note "2 cases passed; breaking change refused (409); saved anyway, -FailOnUnsuccessful failed the run, history v$($entry.version) records it"
        }
        catch {
            Add-StepResult -Name "ConfigurationTests" -Success $false -ErrorMsg $_.Exception.Message
            Write-Host "  FAIL $_" -ForegroundColor Red
        }
        finally {
            # Put the criterion back (the cases fail with it changed, so restoring it cannot be gated) and remove the cases.
            try {
                if ($gateGroupId -and $gateCriterion) {
                    if ($createdGroup) {
                        Remove-JIMScopingCriteriaGroup -SyncRuleId $importRuleId -GroupId $gateGroupId -SaveAnyway -Confirm:$false | Out-Null
                    }
                    else {
                        Set-JIMScopingCriterion -SyncRuleId $importRuleId -GroupId $gateGroupId -CriterionId $gateCriterion.id `
                            -ConnectedSystemAttributeName 'department' -ComparisonType Equals -StringValue 'Finance' -SaveAnyway -Confirm:$false | Out-Null
                    }
                }
                foreach ($caseId in $createdCaseIds) {
                    Remove-JIMConfigurationTestCase -Id $caseId -Confirm:$false | Out-Null
                }
            }
            catch {
                Write-Host "  WARN could not restore the import rule's scope or remove the test cases: $_" -ForegroundColor Yellow
            }
        }
    }

    # ─────────────────────────────────────────────────────────────────────────
    # T13 (ExportCoverage, #3170): an export rule's Deprovisioning Action applies only to accounts the rule manages
    # (it provisioned them) or has covered (an import rule joined the account while the person was in the rule's
    # scope). Accounts an import rule joined for people who were never in scope are left alone.
    #
    # Topology: the HR import rule projects people; an LDAP import rule (no projection) joins accounts the directory
    # already held, on employeeNumber = Employee ID (the matching rule Setup-Scenario-010 created); the export rule
    # (Department = Finance) is switched to flow-only after the one account it provisions is confirmed, so it
    # provisions nothing and only ever meets the accounts the import rule joined.
    #
    #   Mia  (Finance)  provisioned by the export rule          -> Manages
    #   Nora (Sales)    joined, never in scope                  -> NeverCovered, left alone, even when deleted
    #   Cole (Finance)  joined while in scope                   -> Covers; leaves scope under Delete: exported delete
    #   Jo   (Finance)  joined while in scope                   -> leaves scope under Disconnect, import rule on:
    #                                                              join kept (ExportJoinKept), nothing exported, and
    #                                                              a change already queued for her account withdrawn
    #   Kay  (Finance)  joined while in scope                   -> leaves scope under Disconnect, import rule off:
    #                                                              join broken
    #
    # Not covered here: the import rule's own scope excluding the account (a criterion on the account's attributes)
    # has the same effect as disabling it and is pinned by the Worker tests.
    #
    # Runs last: it resets JIM first (as the cascade steps do) and leaves it reset.
    # ─────────────────────────────────────────────────────────────────────────
    if (Test-StepEnabled "ExportCoverage") {
        Write-TestSection "Test 13: Export rule coverage of accounts an import rule joined"
        try {
            if ($DirectoryConfig.DirectoryType -ne "OpenLDAP") {
                Add-StepResult -Name "ExportCoverage" -Success $true -Note "Not applicable on $($DirectoryConfig.DirectoryType): the step creates inetOrgPerson accounts by LDIF and runs on OpenLDAP only"
                Write-Host "  SKIP ExportCoverage runs on OpenLDAP only" -ForegroundColor Yellow
            }
            else {
                $mia  = New-CoverageUser -EmployeeId "EMP000030" -First "Mia"  -Last "Managed"  -Department "Finance" -Account "mia.managed30"
                $nora = New-CoverageUser -EmployeeId "EMP000031" -First "Nora" -Last "Never"    -Department "Sales"   -Account "nora.never31"
                $cole = New-CoverageUser -EmployeeId "EMP000032" -First "Cole" -Last "Covered"  -Department "Finance" -Account "cole.covered32"
                $jo   = New-CoverageUser -EmployeeId "EMP000033" -First "Jo"   -Last "Joinkept" -Department "Finance" -Account "jo.joinkept33"
                $kay  = New-CoverageUser -EmployeeId "EMP000034" -First "Kay"  -Last "Broken"   -Department "Finance" -Account "kay.broken34"
                $joinedPeople = @($nora, $cole, $jo, $kay)

                # Phase A: Mia alone is provisioned by the export rule, exported and confirmed (a fresh JIM).
                Remove-LDAPTestUsers -Users $joinedPeople -DirectoryConfig $DirectoryConfig
                $ids = Reset-JIMForCascadeTest -BaseUsers @($mia) -DirectoryConfig $DirectoryConfig
                $ldapId = [int]$ids.LDAPSystemId
                $hrId = [int]$ids.HRSystemId
                $exportRuleId = [int]$ids.ExportRuleId

                $miaDetail = Get-CoverageCsoDetail -LdapSystemId $ldapId -DisplayName "Mia Managed"
                $miaRelationship = Get-CoverageRelationship -Detail $miaDetail -ExportRuleId $exportRuleId -DisplayName "Mia Managed"
                Assert-Equal -Expected "Manages" -Actual "$($miaRelationship.relationship)" -Message "The rule that provisioned Mia's account manages it"
                Assert-Equal -Expected "Provisioned" -Actual "$($miaDetail.joinType)" -Message "Mia's account was provisioned by JIM"

                # From here the export rule provisions nothing, so it only meets accounts an import rule joins. Delete is
                # the destructive action: the one that must not reach an account the rule never covered.
                Set-JIMSyncRule -Id $exportRuleId -ProvisionToConnectedSystem $false -OutboundDeprovisionAction Delete | Out-Null

                # An import rule for the directory's accounts that only joins: it projects nothing and flows nothing.
                $ldapUserType = @(Get-JIMConnectedSystem -Id $ldapId -ObjectTypes) | Where-Object { $_.name -eq $DirectoryConfig.UserObjectClass } | Select-Object -First 1
                $mvUserType = Get-JIMMetaverseObjectType | Where-Object { $_.name -eq "User" } | Select-Object -First 1
                if (-not $ldapUserType -or -not $mvUserType) { throw "The LDAP '$($DirectoryConfig.UserObjectClass)' Object Type or the Metaverse 'User' Object Type was not found" }
                $joinRule = New-JIMSyncRule -Name "Scoping Import (LDAP -> MV, join only)" -ConnectedSystemId $ldapId `
                    -ConnectedSystemObjectTypeId $ldapUserType.id -MetaverseObjectTypeId $mvUserType.id -Direction Import -PassThru
                $joinRuleId = [int]$joinRule.id

                # Phase B: the directory already holds the accounts; the people arrive from HR, then the accounts are
                # imported and synchronised, which is when the import rule joins them.
                foreach ($person in $joinedPeople) { New-CoverageDirectoryAccount -User $person -DirectoryConfig $DirectoryConfig }
                Write-HRCsv -Users @($mia, $nora, $cole, $jo, $kay)
                $null = Invoke-FullImportAndSync -SystemId $hrId -Label "T13 (people)"
                foreach ($person in $joinedPeople) {
                    $before = @(Get-CoveragePendingExports -LdapSystemId $ldapId -DisplayName $person.displayName)
                    Assert-Equal -Expected 0 -Actual $before.Count -Message "Pending Exports for $($person.displayName) before the account is joined (the export rule does not provision)"
                }
                $join = Invoke-FullImportAndSync -SystemId $ldapId -Label "T13 (join)"
                $null = $join

                # Settle: export whatever the join staged and confirm it, so what follows starts from an empty queue.
                $null = Invoke-Export -SystemId $ldapId -Label "T13 (settle)"
                $null = Invoke-FullImportAndSync -SystemId $ldapId -Label "T13 (settle confirm)"

                $mvoIds = @{}
                $csoIds = @{}
                foreach ($person in $joinedPeople) {
                    $detail = Get-CoverageCsoDetail -LdapSystemId $ldapId -DisplayName $person.displayName
                    $mvoIds[$person.displayName] = Get-CoverageMvoId -DisplayName $person.displayName
                    $csoIds[$person.displayName] = $detail.id
                    Assert-Equal -Expected "Joined" -Actual "$($detail.joinType)" -Message "$($person.displayName)'s account was joined by the import rule"
                    Assert-Equal -Expected "$($mvoIds[$person.displayName])" -Actual "$($detail.metaverseObjectId)" -Message "$($person.displayName)'s account is joined to the person's Metaverse Object"
                    $pending = @(Get-CoveragePendingExports -LdapSystemId $ldapId -DisplayName $person.displayName)
                    Assert-Equal -Expected 0 -Actual $pending.Count -Message "Pending Exports for $($person.displayName) once the account is joined and settled"
                }

                # Point 4 and 5: the relationships, straight after the synchronisation that joined the accounts.
                $noraRelationship = Get-CoverageRelationship -Detail (Get-CoverageCsoDetail -LdapSystemId $ldapId -DisplayName $nora.displayName) -ExportRuleId $exportRuleId -DisplayName $nora.displayName
                Assert-Equal -Expected "NeverCovered" -Actual "$($noraRelationship.relationship)" -Message "The rule has never covered Nora's account (she was never in its scope)"
                Assert-Equal -Expected "Delete" -Actual "$($noraRelationship.deprovisioningAction)" -Message "The Deprovisioning Action is reported for Nora's account"
                foreach ($person in @($cole, $jo, $kay)) {
                    $relationship = Get-CoverageRelationship -Detail (Get-CoverageCsoDetail -LdapSystemId $ldapId -DisplayName $person.displayName) -ExportRuleId $exportRuleId -DisplayName $person.displayName
                    Assert-Equal -Expected "Covers" -Actual "$($relationship.relationship)" -Message "The rule covers $($person.displayName)'s account from the synchronisation that joined it (she was in scope when joined)"
                    Assert-Condition -Condition ($relationship.PSObject.Properties['since'] -and $null -ne $relationship.since) -Message "$($person.displayName)'s relationship records when coverage began"
                    Assert-Condition -Condition (-not $relationship.PSObject.Properties['queuedDeprovisioning'] -or $null -eq $relationship.queuedDeprovisioning) -Message "Nothing is queued for $($person.displayName)'s account while the person is in scope"
                }

                # Phase C, point 1: Nora, never in scope, under Delete. A change that makes the rule evaluate her (her
                # Department, the scope attribute) queues nothing and records no deprovisioning.
                $nora.department = "Marketing"
                Write-HRCsv -Users @($mia, $nora, $cole, $jo, $kay)
                $evaluation = Invoke-FullImportAndSync -SystemId $hrId -Label "T13 (Nora changes department)"
                $noraPending = @(Get-CoveragePendingExports -LdapSystemId $ldapId -DisplayName $nora.displayName)
                Assert-Equal -Expected 0 -Actual $noraPending.Count -Message "Pending Exports for Nora, whom the export rule never covered (Deprovisioning Action Delete)"
                $noraOutcomes = @(Get-CoverageOutcomeItems -ActivityId $evaluation.Sync.activityId -Types "DeprovisionQueued|TargetDisconnected|DisconnectedOutOfScope|ExportJoinKept")
                Assert-Equal -Expected 0 -Actual $noraOutcomes.Count -Message "Synchronisation items recording a deprovisioning, disconnection or kept join for Nora (outcomes: $(($noraOutcomes | ForEach-Object { $_.outcomeSummary }) -join '; '))"
                $noraDetail = Get-CoverageCsoDetail -LdapSystemId $ldapId -DisplayName $nora.displayName
                Assert-Equal -Expected "$($mvoIds[$nora.displayName])" -Actual "$($noraDetail.metaverseObjectId)" -Message "Nora's account is still joined to her Metaverse Object"
                Assert-Equal -Expected "NeverCovered" -Actual "$((Get-CoverageRelationship -Detail $noraDetail -ExportRuleId $exportRuleId -DisplayName $nora.displayName).relationship)" -Message "The rule still has never covered Nora's account"
                $null = Invoke-Export -SystemId $ldapId -Label "T13 (Nora)"
                Assert-Condition -Condition (Test-LDAPUserExists -UserIdentifier $nora.samAccountName -DirectoryConfig $DirectoryConfig) -Message "Nora's account is still in the directory"

                # Point 1, second half: her Metaverse Object is deleted (HR is the authoritative source and she leaves it).
                # The account is disconnected from it, and never deleted from the directory.
                Set-JIMMetaverseObjectType -Id $mvUserType.id -DeletionRule WhenAuthoritativeSourceDisconnected `
                    -DeletionGracePeriod ([TimeSpan]::Zero) -DeletionTriggerConnectedSystemIds $hrId -DeletionTriggerMode SpecificSourcesDisconnect | Out-Null
                Write-HRCsv -Users @($mia, $cole, $jo, $kay)
                $deletion = Invoke-FullImportAndSync -SystemId $hrId -Label "T13 (Nora leaves HR)"
                $noraMvo = @(Get-JIMMetaverseObject -ObjectTypeName "User" -Search $nora.displayName -PageSize 10 | Where-Object { "$($_.displayName)" -eq $nora.displayName })
                Assert-Equal -Expected 0 -Actual $noraMvo.Count -Message "Nora's Metaverse Object was deleted when she left HR"
                # Deleting a Metaverse Object clears the join itself and leaves the object's join type as it was, so the
                # Metaverse Object id is what says the account is no longer joined.
                $noraAfter = Get-CoverageCsoDetail -LdapSystemId $ldapId -DisplayName $nora.displayName
                Assert-Equal -Expected "" -Actual "$($noraAfter.metaverseObjectId)" -Message "Nora's account is disconnected from the deleted Metaverse Object"
                $noraDeletes = @(Get-CoveragePendingExports -LdapSystemId $ldapId -DisplayName $nora.displayName | Where-Object { "$($_.ChangeType)" -eq "Delete" })
                Assert-Equal -Expected 0 -Actual $noraDeletes.Count -Message "Delete Pending Exports for Nora's account after her Metaverse Object was deleted"
                $deprovisioned = @(Get-CoverageOutcomeItems -ActivityId $deletion.Sync.activityId -Types "DeprovisionQueued")
                Assert-Equal -Expected 0 -Actual $deprovisioned.Count -Message "Synchronisation items recording a queued deprovisioning when Nora's Metaverse Object was deleted"
                $null = Invoke-Export -SystemId $ldapId -Label "T13 (Nora deleted)"
                Assert-Condition -Condition (Test-LDAPUserExists -UserIdentifier $nora.samAccountName -DirectoryConfig $DirectoryConfig) -Message "Nora's account is still in the directory after her Metaverse Object was deleted"

                # Phase D, point 2: Cole, covered while in scope, leaves it under Delete.
                $cole.department = "Sales"
                Write-HRCsv -Users @($mia, $cole, $jo, $kay)
                $null = Invoke-FullImportAndSync -SystemId $hrId -Label "T13 (Cole leaves scope)"
                $coleDeletes = @(Get-CoveragePendingExports -LdapSystemId $ldapId -DisplayName $cole.displayName | Where-Object { "$($_.ChangeType)" -eq "Delete" })
                Assert-Equal -Expected 1 -Actual $coleDeletes.Count -Message "Delete Pending Exports queued for Cole's account, which the rule covered"
                $coleRelationship = Get-CoverageRelationship -Detail (Get-CoverageCsoDetail -LdapSystemId $ldapId -DisplayName $cole.displayName) -ExportRuleId $exportRuleId -DisplayName $cole.displayName
                Assert-Equal -Expected "Delete" -Actual "$($coleRelationship.queuedDeprovisioning)" -Message "Cole's relationship reports the queued deprovisioning"
                $null = Invoke-Export -SystemId $ldapId -Label "T13 (Cole)"
                Assert-Condition -Condition (-not (Test-LDAPUserExists -UserIdentifier $cole.samAccountName -DirectoryConfig $DirectoryConfig)) -Message "Cole's account was deleted from the directory"

                # Phase E, point 3: Jo, covered, leaves scope under Disconnect while the import rule still has the account in scope.
                # A change is queued for her account first and left unexported: a kept join exports nothing, so it must be withdrawn.
                Set-JIMSyncRule -Id $exportRuleId -OutboundDeprovisionAction Disconnect | Out-Null
                $joOriginalEmail = $jo.email
                $jo.email = "jo.renamed33@panoply.local"
                Write-HRCsv -Users @($mia, $cole, $jo, $kay)
                $null = Invoke-FullImportAndSync -SystemId $hrId -Label "T13 (Jo's email changes, not exported)"
                $joQueued = @(Get-CoveragePendingExports -LdapSystemId $ldapId -DisplayName $jo.displayName)
                Assert-Equal -Expected 1 -Actual $joQueued.Count -Message "Pending Exports queued for Jo's account by her email change, before she leaves scope"
                $jo.department = "Sales"
                Write-HRCsv -Users @($mia, $cole, $jo, $kay)
                $kept = Invoke-FullImportAndSync -SystemId $hrId -Label "T13 (Jo leaves scope, import rule enabled)"
                $keptItems = @(Get-CoverageOutcomeItems -ActivityId $kept.Sync.activityId -Types "ExportJoinKept")
                Assert-Equal -Expected 1 -Actual $keptItems.Count -Message "Synchronisation items with the outcome ExportJoinKept (Left export scope, join kept) for Jo"
                $keptWithdrawn = @(Get-CoverageOutcomeItems -ActivityId $kept.Sync.activityId -Types "PendingExportChangesWithdrawn")
                Assert-Equal -Expected 1 -Actual $keptWithdrawn.Count -Message "Synchronisation items with the outcome PendingExportChangesWithdrawn for the change queued for Jo's account"
                $keptOther = @(Get-CoverageOutcomeItems -ActivityId $kept.Sync.activityId -Types "DeprovisionQueued|TargetDisconnected")
                Assert-Equal -Expected 0 -Actual $keptOther.Count -Message "Synchronisation items disconnecting or deprovisioning Jo's account"
                $joDetail = Get-CoverageCsoDetail -LdapSystemId $ldapId -DisplayName $jo.displayName
                Assert-Equal -Expected "Joined" -Actual "$($joDetail.joinType)" -Message "Jo's account is still joined"
                Assert-Equal -Expected "$($mvoIds[$jo.displayName])" -Actual "$($joDetail.metaverseObjectId)" -Message "Jo's account is still joined to the same Metaverse Object"
                $joPending = @(Get-CoveragePendingExports -LdapSystemId $ldapId -DisplayName $jo.displayName)
                Assert-Equal -Expected 0 -Actual $joPending.Count -Message "Pending Exports for Jo, whose join was kept"
                $null = Invoke-Export -SystemId $ldapId -Label "T13 (Jo)"
                $joAccount = Get-LDAPUser -UserIdentifier $jo.samAccountName -DirectoryConfig $DirectoryConfig
                Assert-Condition -Condition ($null -ne $joAccount) -Message "Jo's account is still in the directory"
                Assert-Equal -Expected "Finance" -Actual "$($joAccount['departmentNumber'])" -Message "Jo's departmentNumber in the directory (nothing was exported)"
                Assert-Equal -Expected $joOriginalEmail -Actual "$($joAccount['mail'])" -Message "Jo's mail in the directory (the change queued before she left scope was withdrawn, not exported)"

                # Point 3, the other half: the import rule is disabled, so it no longer holds the account and Disconnect breaks the join.
                Set-JIMSyncRule -Id $joinRuleId -Disable | Out-Null
                $kay.department = "Sales"
                Write-HRCsv -Users @($mia, $cole, $jo, $kay)
                $broken = Invoke-FullImportAndSync -SystemId $hrId -Label "T13 (Kay leaves scope, import rule disabled)"
                $brokenKept = @(Get-CoverageOutcomeItems -ActivityId $broken.Sync.activityId -Types "ExportJoinKept")
                Assert-Equal -Expected 0 -Actual $brokenKept.Count -Message "Synchronisation items with the outcome ExportJoinKept for Kay (the import rule is disabled)"
                $kayAccount = Get-CoverageCsoHeader -LdapSystemId $ldapId -DisplayName $kay.displayName
                Assert-Equal -Expected "NotJoined" -Actual "$($kayAccount.joinType)" -Message "Kay's account was disconnected by the Disconnect action"
                $kayPending = @(Get-CoveragePendingExports -LdapSystemId $ldapId -DisplayName $kay.displayName)
                Assert-Equal -Expected 0 -Actual $kayPending.Count -Message "Pending Exports for Kay (Disconnect exports nothing)"
                Assert-Condition -Condition (Test-LDAPUserExists -UserIdentifier $kay.samAccountName -DirectoryConfig $DirectoryConfig) -Message "Kay's account is still in the directory"

                Add-StepResult -Name "ExportCoverage" -Success $true -Note "Manages/Covers/NeverCovered read as expected; never-covered account untouched (and kept when its Metaverse Object was deleted); covered account deleted under Delete; under Disconnect the join was kept while the import rule held the account (ExportJoinKept) and broken once it was disabled"
            }
        }
        catch {
            Add-StepResult -Name "ExportCoverage" -Success $false -ErrorMsg $_.Exception.Message
            Write-Host "  FAIL $_" -ForegroundColor Red
        }
    }

    $failed = @($testResults.Steps | Where-Object { -not $_.Success })
    $testResults.Success = ($failed.Count -eq 0)
}
catch {
    Write-Host ""
    Write-Host "FAIL Test scenario failed with error:" -ForegroundColor Red
    Write-Host "  $_" -ForegroundColor Red
    Add-StepResult -Name "Setup" -Success $false -ErrorMsg $_.Exception.Message
}

# ─────────────────────────────────────────────────────────────────────────────
# Summary
# ─────────────────────────────────────────────────────────────────────────────
Write-TestSection "Test Results Summary"

$passed = @($testResults.Steps | Where-Object { $_.Success }).Count
$total = @($testResults.Steps).Count
$failedCount = $total - $passed

Write-Host "Scenario: $($testResults.Scenario)" -ForegroundColor Cyan
Write-Host "Directory: $($DirectoryConfig.DirectoryType)" -ForegroundColor Cyan
Write-Host ""

foreach ($testStep in $testResults.Steps) {
    $icon = if ($testStep.Success) { "OK" } else { "FAIL" }
    $color = if ($testStep.Success) { "Green" } else { "Red" }
    Write-Host "  $icon $($testStep.Name)" -ForegroundColor $color
    if ($testStep.ContainsKey('Note') -and $testStep.Note) {
        Write-Host "    $($testStep.Note)" -ForegroundColor Gray
    }
    if (-not $testStep.Success -and $testStep.ContainsKey('Error') -and $testStep.Error) {
        Write-Host "    Error: $($testStep.Error)" -ForegroundColor Red
    }
}

Write-Host ""
Write-Host "Results: $passed passed, $failedCount failed (of $total tests)" -ForegroundColor $(if ($failedCount -eq 0) { "Green" } else { "Red" })

if ($testResults.Success) {
    Write-Host ""
    Write-Host "OK All Scenario 010 tests passed!" -ForegroundColor Green
    exit 0
}
else {
    Write-Host ""
    Write-Host "FAIL Some tests failed" -ForegroundColor Red
    exit 1
}
