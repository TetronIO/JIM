# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Configure JIM for Scenario 038: the Microsoft Entra ID Connector against objects synchronised from Active Directory

.DESCRIPTION
    Configures JIM for the scenario (#3029), around a Connected System that Register-JIMEntraIdConnector has already
    created with Track Source of Authority Changes on (the scenario script does that, as the hybrid tenant's CI app,
    before calling this):

      - the Entra ID Connected System's schema imported, and users and groups selected, with Entra ID's id as the
        External ID and sourceOfAuthority read;
      - inbound rules projecting users and groups into the Metaverse, each scoped to display names carrying the run's
        prefix, so the tenant's own accounts are imported and never projected. Each flows sourceOfAuthority into a
        Metaverse Attribute, Source of Authority, made here;
      - an outbound rule writing a fixed job title to the one person p01, who stays synchronised from Active Directory,
        so the export is refused by Entra ID and reported. The other projected people are outside its scope, and JIM
        leaves them alone: they stay joined to their Metaverse Objects, since the rule never covered their accounts;
      - the outbound rules the Connector's documentation tells an administrator to make: one for users and one for
        groups, each scoped to Source of Authority equalling cloud, writing a department and a description. Nothing is
        in their scope until the scenario switches an object to Entra ID;
      - Run Profiles for Full and Delta Import, Synchronisation and Export.

    Nothing here writes to Entra ID or Active Directory: the scenario creates its objects in Active Directory itself.

.PARAMETER JIMUrl
    The URL of the JIM instance (default: http://localhost:5200)

.PARAMETER ApiKey
    API key for authentication

.PARAMETER ConnectedSystemId
    The Entra ID Connected System Register-JIMEntraIdConnector created.

.PARAMETER Prefix
    The run prefix (jimit-<run id>-) every user and group is named with.

.PARAMETER ExportedDisplayName
    The display name of the one person the outbound rule writes to.

.PARAMETER Template
    Accepted for runner compatibility. This scenario creates its own data.

.PARAMETER DirectoryConfig
    Accepted for runner compatibility. This scenario uses the hybrid forest, which it resolves itself.

.EXAMPLE
    ./Setup-Scenario-038.ps1 -ApiKey "jim_abc123..." -ConnectedSystemId 1 -Prefix "jimit-a1b2c3-" -ExportedDisplayName "jimit-a1b2c3-Person 01"
#>

param(
    [Parameter(Mandatory=$false)]
    [string]$JIMUrl = ($env:JIM_INTEGRATION_URL ?? "http://localhost:5200"),

    [Parameter(Mandatory=$false)]
    [string]$ApiKey,

    [Parameter(Mandatory=$true)]
    [int]$ConnectedSystemId,

    [Parameter(Mandatory=$true)]
    [string]$Prefix,

    [Parameter(Mandatory=$true)]
    [string]$ExportedDisplayName,

    [Parameter(Mandatory=$false)]
    [string]$Template = "Nano",

    [Parameter(Mandatory=$false)]
    [hashtable]$DirectoryConfig
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$ConfirmPreference = 'None'

$null = $DirectoryConfig
$null = $Template

. "$PSScriptRoot/utils/Test-Helpers.ps1"
. "$PSScriptRoot/utils/EntraIdConnectorLab-Helpers.ps1"
. "$PSScriptRoot/utils/Scenario-038-Data.ps1"

Write-TestSection "Scenario 038 Setup: Microsoft Entra ID Connector, hybrid and Source of Authority"
Write-Host "Run prefix: $Prefix" -ForegroundColor Gray
Write-Host ""

# Step 1: Import JIM PowerShell module and connect
Write-TestStep "Step 1" "Connecting to JIM at $JIMUrl"

if (-not $ApiKey) { throw "API key required for authentication" }
$modulePath = "$PSScriptRoot/../../src/JIM.PowerShell/JIM.psd1"
if (-not (Get-Module JIM)) { Import-Module $modulePath -Force -ErrorAction Stop }
Connect-JIM -Url $JIMUrl -ApiKey $ApiKey | Out-Null
Write-Host "  OK Connected to JIM" -ForegroundColor Green

function Get-CsAttribute {
    param($ObjectType, [string]$Name)
    $attribute = $ObjectType.attributes | Where-Object { $_.name -eq $Name }
    if (-not $attribute) { throw "Attribute '$Name' not found on '$($ObjectType.name)'." }
    return $attribute
}

function Select-CsAttributes {
    param([int]$ConnectedSystemId, $ObjectType, [string[]]$Names, [string]$ExternalId)
    $updates = @{}
    foreach ($name in $Names) {
        $attribute = Get-CsAttribute $ObjectType $name
        $updates[$attribute.id] = @{ selected = $true; isExternalId = ($name -eq $ExternalId) }
    }
    Set-JIMConnectedSystemAttribute -ConnectedSystemId $ConnectedSystemId -ObjectTypeId $ObjectType.id -AttributeUpdates $updates | Out-Null
}

# Step 2: The Entra ID Connected System
Write-TestStep "Step 2" "Configuring the Entra ID Connected System"

$entraSystem = Get-JIMConnectedSystem -Id $ConnectedSystemId
# The certificate was made moments ago. The Connector itself asks again while Entra ID is still applying it, for about
# half a minute; this waits out a slower tenant, as the setup command does.
$deadline = [DateTime]::UtcNow.AddMinutes(3)
while ($true) {
    try { Import-JIMConnectedSystemSchema -Id $entraSystem.id | Out-Null; break }
    catch {
        if ("$($_.Exception.Message)" -notmatch 'AADSTS700027|AADSTS7000215|AADSTS700016' -or [DateTime]::UtcNow -ge $deadline) { throw }
        Write-Host "  Entra ID does not yet know the new certificate everywhere; reading the schema again in 15 seconds" -ForegroundColor DarkGray
        Start-Sleep -Seconds 15
    }
}
$entraObjectTypes = Get-JIMConnectedSystem -Id $entraSystem.id -ObjectTypes
$entraUserType = $entraObjectTypes | Where-Object { $_.name -eq "user" }
$entraGroupType = $entraObjectTypes | Where-Object { $_.name -eq "group" }
if (-not $entraUserType -or -not $entraGroupType) { throw "The Entra ID schema has no 'user' or 'group' object type." }

foreach ($type in @($entraUserType, $entraGroupType)) {
    Set-JIMConnectedSystemObjectType -ConnectedSystemId $entraSystem.id -ObjectTypeId $type.id -Selected $true | Out-Null
}
Select-CsAttributes -ConnectedSystemId $entraSystem.id -ObjectType $entraUserType -ExternalId "id" `
    -Names @("id", "userPrincipalName", "displayName", "mailNickname", "givenName", "surname", "jobTitle", "department", "sourceOfAuthority")
Select-CsAttributes -ConnectedSystemId $entraSystem.id -ObjectType $entraGroupType -ExternalId "id" `
    -Names @("id", "displayName", "mailNickname", "description", "members", "securityEnabled", "sourceOfAuthority")
Write-Host "  OK '$($entraSystem.name)' (ID: $($entraSystem.id)): user and group selected (id is the External ID)" -ForegroundColor Green

# Step 3: Resolve the Metaverse
Write-TestStep "Step 3" "Resolving Metaverse object types"

$mvUserType = Get-JIMMetaverseObjectType | Where-Object { $_.name -eq "User" } | Select-Object -First 1
$mvGroupType = Get-JIMMetaverseObjectType | Where-Object { $_.name -eq "Group" } | Select-Object -First 1
if (-not $mvUserType -or -not $mvGroupType) { throw "Metaverse 'User' or 'Group' object type not found in seed data" }
$mvAttributes = @(Get-JIMMetaverseAttribute)

function Get-MvAttribute {
    param([string]$Name)
    $attribute = $mvAttributes | Where-Object { $_.name -eq $Name }
    if (-not $attribute) { throw "Metaverse attribute '$Name' not found." }
    return $attribute
}
# Where each object is managed, for the outbound rules to scope on. JIM seeds no such attribute: an administrator makes
# one, as here.
$authorityAttribute = New-JIMMetaverseAttribute -Name $script:Scenario038AuthorityAttributeName -Type Text `
    -AttributePlurality SingleValued -ObjectTypeIds @($mvUserType.id, $mvGroupType.id)
if (-not $authorityAttribute -or -not $authorityAttribute.id) { throw "The Metaverse Attribute '$($script:Scenario038AuthorityAttributeName)' was not created." }
$mvAttributes = @($mvAttributes) + $authorityAttribute
Write-Host "  OK Metaverse 'User' and 'Group' resolved, and '$($script:Scenario038AuthorityAttributeName)' made on both" -ForegroundColor Green

# Step 4: Inbound Synchronisation Rules
Write-TestStep "Step 4" "Creating inbound Synchronisation Rules, scoped to the run's prefix"

# No Object Matching Rules: every object projects, and the Metaverse holds nothing else of the run's to match.
$userRule = New-JIMSyncRule -Name $script:Scenario038UserImportRuleName -ConnectedSystemId $entraSystem.id `
    -ConnectedSystemObjectTypeId $entraUserType.id -MetaverseObjectTypeId $mvUserType.id -Direction Import -ProjectToMetaverse -PassThru
foreach ($flow in @(
    @{ Cs = "mailNickname";      Mv = "Account Name" },
    @{ Cs = "displayName";       Mv = "Display Name" },
    @{ Cs = "userPrincipalName"; Mv = "User Principal Name" },
    @{ Cs = "givenName";         Mv = "First Name" },
    @{ Cs = "surname";           Mv = "Last Name" },
    @{ Cs = "sourceOfAuthority"; Mv = $script:Scenario038AuthorityAttributeName })) {
    New-JIMSyncRuleMapping -SyncRuleId $userRule.id -TargetMetaverseAttributeId (Get-MvAttribute $flow.Mv).id `
        -SourceConnectedSystemAttributeId (Get-CsAttribute $entraUserType $flow.Cs).id | Out-Null
}
$userScope = New-JIMScopingCriteriaGroup -SyncRuleId $userRule.id -Type All -PassThru
New-JIMScopingCriterion -SyncRuleId $userRule.id -GroupId $userScope.id -ConnectedSystemAttributeName 'displayName' `
    -ComparisonType StartsWith -StringValue $Prefix | Out-Null

$groupRule = New-JIMSyncRule -Name $script:Scenario038GroupImportRuleName -ConnectedSystemId $entraSystem.id `
    -ConnectedSystemObjectTypeId $entraGroupType.id -MetaverseObjectTypeId $mvGroupType.id -Direction Import -ProjectToMetaverse -PassThru
foreach ($flow in @(
    @{ Cs = "mailNickname"; Mv = "Account Name" },
    @{ Cs = "displayName";  Mv = "Display Name" },
    @{ Cs = "members";      Mv = "Static Members" },
    @{ Cs = "sourceOfAuthority"; Mv = $script:Scenario038AuthorityAttributeName })) {
    New-JIMSyncRuleMapping -SyncRuleId $groupRule.id -TargetMetaverseAttributeId (Get-MvAttribute $flow.Mv).id `
        -SourceConnectedSystemAttributeId (Get-CsAttribute $entraGroupType $flow.Cs).id | Out-Null
}
# Security groups grant access; anything else Entra ID holds (mail-enabled distribution lists, Microsoft 365 groups)
# is for mail and collaboration. Group Type is what the built-in group Predefined Searches filter on (#2576).
New-JIMSyncRuleMapping -SyncRuleId $groupRule.id -TargetMetaverseAttributeId (Get-MvAttribute "Group Type").id `
    -Expression 'Eq(cs["securityEnabled"], true) ? "Security" : "Distribution"' | Out-Null
$groupScope = New-JIMScopingCriteriaGroup -SyncRuleId $groupRule.id -Type All -PassThru
New-JIMScopingCriterion -SyncRuleId $groupRule.id -GroupId $groupScope.id -ConnectedSystemAttributeName 'displayName' `
    -ComparisonType StartsWith -StringValue $Prefix | Out-Null
Write-Host "  OK Inbound rules created (users and groups named '$Prefix...' project into the Metaverse)" -ForegroundColor Green

# Step 5: The outbound rule Entra ID must refuse
Write-TestStep "Step 5" "Creating an outbound rule that writes to an object Active Directory owns"

# Joined, not provisioned: p01 is already in Entra ID, synchronised from Active Directory, which owns its job title.
# The scope names p01 alone, so the other projected people are outside it. The rule never covered their accounts, so
# JIM leaves them joined to their Metaverse Objects.
$exportRule = New-JIMSyncRule -Name $script:Scenario038UserExportRuleName -ConnectedSystemId $entraSystem.id `
    -ConnectedSystemObjectTypeId $entraUserType.id -MetaverseObjectTypeId $mvUserType.id -Direction Export -PassThru
New-JIMSyncRuleMapping -SyncRuleId $exportRule.id -TargetConnectedSystemAttributeId (Get-CsAttribute $entraUserType "jobTitle").id `
    -Expression "`"$($script:Scenario038ExportedJobTitle)`"" | Out-Null
$exportScope = New-JIMScopingCriteriaGroup -SyncRuleId $exportRule.id -Type All -PassThru
New-JIMScopingCriterion -SyncRuleId $exportRule.id -GroupId $exportScope.id `
    -MetaverseAttributeId (Get-MvAttribute "Display Name").id -ComparisonType Equals -StringValue $ExportedDisplayName | Out-Null
Write-Host "  OK Outbound rule created (a job title for '$ExportedDisplayName' alone)" -ForegroundColor Green

# Step 5b: The outbound rules that write only what Entra ID manages
Write-TestStep "Step 5b" "Creating outbound rules scoped to cloud-managed users and groups"

# As docs/connectors/jim-graph-connector.md, Source of Authority, has it: scoped on the Metaverse Attribute holding
# sourceOfAuthority, with the Deprovisioning Action left at its default, Disconnect. Joined, not provisioned. Nothing
# is in scope while Active Directory owns every object; an object enters when its Source of Authority is switched to
# Entra ID, and leaves when it is switched back.
$cloudUserRule = New-JIMSyncRule -Name $script:Scenario038CloudUserExportRuleName -ConnectedSystemId $entraSystem.id `
    -ConnectedSystemObjectTypeId $entraUserType.id -MetaverseObjectTypeId $mvUserType.id -Direction Export -PassThru
New-JIMSyncRuleMapping -SyncRuleId $cloudUserRule.id -TargetConnectedSystemAttributeId (Get-CsAttribute $entraUserType "department").id `
    -Expression "`"$($script:Scenario038CloudDepartment)`"" | Out-Null
$cloudUserScope = New-JIMScopingCriteriaGroup -SyncRuleId $cloudUserRule.id -Type All -PassThru
New-JIMScopingCriterion -SyncRuleId $cloudUserRule.id -GroupId $cloudUserScope.id `
    -MetaverseAttributeId $authorityAttribute.id -ComparisonType Equals -StringValue $script:Scenario038CloudAuthority | Out-Null

$cloudGroupRule = New-JIMSyncRule -Name $script:Scenario038CloudGroupExportRuleName -ConnectedSystemId $entraSystem.id `
    -ConnectedSystemObjectTypeId $entraGroupType.id -MetaverseObjectTypeId $mvGroupType.id -Direction Export -PassThru
New-JIMSyncRuleMapping -SyncRuleId $cloudGroupRule.id -TargetConnectedSystemAttributeId (Get-CsAttribute $entraGroupType "description").id `
    -Expression "`"$($script:Scenario038CloudDescription)`"" | Out-Null
$cloudGroupScope = New-JIMScopingCriteriaGroup -SyncRuleId $cloudGroupRule.id -Type All -PassThru
New-JIMScopingCriterion -SyncRuleId $cloudGroupRule.id -GroupId $cloudGroupScope.id `
    -MetaverseAttributeId $authorityAttribute.id -ComparisonType Equals -StringValue $script:Scenario038CloudAuthority | Out-Null
Write-Host "  OK Outbound rules created (a department and a description, for users and groups Entra ID manages)" -ForegroundColor Green

# Step 6: Run Profiles
Write-TestStep "Step 6" "Creating Run Profiles"

New-JIMRunProfile -ConnectedSystemId $entraSystem.id -Name "Full Import" -RunType FullImport | Out-Null
New-JIMRunProfile -ConnectedSystemId $entraSystem.id -Name "Delta Import" -RunType DeltaImport | Out-Null
New-JIMRunProfile -ConnectedSystemId $entraSystem.id -Name "Full Synchronisation" -RunType FullSynchronisation | Out-Null
New-JIMRunProfile -ConnectedSystemId $entraSystem.id -Name "Delta Synchronisation" -RunType DeltaSynchronisation | Out-Null
New-JIMRunProfile -ConnectedSystemId $entraSystem.id -Name "Export" -RunType Export | Out-Null
Write-Host "  OK Run Profiles created" -ForegroundColor Green

Write-Host ""
Write-Host "Scenario 038 setup complete." -ForegroundColor Green
