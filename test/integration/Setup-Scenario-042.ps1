# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Configure JIM for Scenario 042: Built-in User Searches

.DESCRIPTION
    One HR CSV Connected System (JIM File Connector) and one unscoped import Synchronisation Rule that projects every
    row as a User, flowing the three attributes the built-in joiner and leaver Predefined Searches read: Employee Start
    Date, Employee End Date and Account Enabled. There is no export and no directory.

    The scenario seeds the CSV before calling this script, so that the File Connector types the date columns as DateTime
    and accountEnabled as Boolean.

.PARAMETER JIMUrl
    The URL of the JIM instance (default: http://localhost:5200)

.PARAMETER ApiKey
    API key for authentication

.PARAMETER Template
    Accepted for runner compatibility and ignored; the scenario seeds its own users.

.PARAMETER DirectoryConfig
    Accepted for runner compatibility and ignored; this scenario uses no directory.

.EXAMPLE
    ./Setup-Scenario-042.ps1 -JIMUrl "http://localhost:5200" -ApiKey "jim_abc123..."
#>

param(
    [Parameter(Mandatory=$false)]
    [string]$JIMUrl = ($env:JIM_INTEGRATION_URL ?? "http://localhost:5200"),

    [Parameter(Mandatory=$false)]
    [string]$ApiKey,

    [Parameter(Mandatory=$false)]
    [string]$Template = "Nano",

    [Parameter(Mandatory=$false)]
    [int]$ExportConcurrency = 1,

    [Parameter(Mandatory=$false)]
    [int]$MaxExportParallelism = 1,

    [Parameter(Mandatory=$false)]
    [hashtable]$DirectoryConfig
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$ConfirmPreference = 'None'

$null = $Template
$null = $DirectoryConfig
$null = $ExportConcurrency
$null = $MaxExportParallelism

. "$PSScriptRoot/utils/Test-Helpers.ps1"

$hrSystemName = "User Searches HR Source"
$hrCsvFilePath = "/connector-files/test-data/scenario-042-hr-users.csv"

Write-TestSection "Scenario 042 Setup: Built-in User Searches"

Write-TestStep "Step 1" "Connecting to JIM at $JIMUrl"
if (-not $ApiKey) { throw "API key required for authentication" }
Remove-Module JIM -Force -ErrorAction SilentlyContinue
Import-Module "$PSScriptRoot/../../src/JIM.PowerShell/JIM.psd1" -Force -ErrorAction Stop
Connect-JIM -Url $JIMUrl -ApiKey $ApiKey | Out-Null

foreach ($leftover in @(Get-JIMConnectedSystem | Where-Object { $_.name -eq $hrSystemName })) {
    Remove-JIMConnectedSystem -Id $leftover.id -DeleteImmediately -Force | Out-Null
}
Write-Host "  OK Connected" -ForegroundColor Green

Write-TestStep "Step 2" "Creating HR CSV Connected System ($hrSystemName)"
$connector = Get-JIMConnectorDefinition | Where-Object { $_.name -eq "JIM File Connector" }
if (-not $connector) { throw "JIM File Connector definition not found" }
$settings = (Get-JIMConnectorDefinition -Id $connector.id).settings

$hrSystem = New-JIMConnectedSystem -Name $hrSystemName -Description "HR source for the built-in User search tests" `
    -ConnectorDefinitionId $connector.id -PassThru
$settingValues = @{}
$settingValues[($settings | Where-Object { $_.name -eq "File Path" }).id] = @{ stringValue = $hrCsvFilePath }
$settingValues[($settings | Where-Object { $_.name -eq "Delimiter" }).id] = @{ stringValue = "," }
$settingValues[($settings | Where-Object { $_.name -eq "Object Type" }).id] = @{ stringValue = "person" }
Set-JIMConnectedSystem -Id $hrSystem.id -SettingValues $settingValues | Out-Null
Write-Host "  OK HR CSV configured (ID: $($hrSystem.id))" -ForegroundColor Green

Write-TestStep "Step 3" "Importing schema and selecting attributes"
Import-JIMConnectedSystemSchema -Id $hrSystem.id | Out-Null
$personType = Get-JIMConnectedSystem -Id $hrSystem.id -ObjectTypes | Where-Object { $_.name -eq "person" }
if (-not $personType) { throw "HR 'person' object type not found in schema" }

# A column typed as Text could not flow to these Metaverse Attributes, and the searches would find nothing.
$expectedTypes = @{ employeeStartDate = "DateTime"; employeeEndDate = "DateTime"; accountEnabled = "Boolean" }
foreach ($column in $expectedTypes.Keys) {
    $columnAttribute = $personType.attributes | Where-Object { $_.name -eq $column }
    if (-not $columnAttribute) { throw "HR schema is missing the '$column' column; check the seed CSV." }
    if ($columnAttribute.type -ne $expectedTypes[$column]) {
        throw "HR '$column' was typed as '$($columnAttribute.type)', expected '$($expectedTypes[$column])'."
    }
}

Set-JIMConnectedSystemObjectType -ConnectedSystemId $hrSystem.id -ObjectTypeId $personType.id -Selected $true | Out-Null
$attributeUpdates = @{}
foreach ($personAttribute in $personType.attributes) {
    $attributeUpdates[$personAttribute.id] = @{ selected = $true; isExternalId = ($personAttribute.name -eq "employeeId") }
}
Set-JIMConnectedSystemAttribute -ConnectedSystemId $hrSystem.id -ObjectTypeId $personType.id -AttributeUpdates $attributeUpdates | Out-Null
Write-Host "  OK Selected $($attributeUpdates.Count) attributes (employeeId is external ID)" -ForegroundColor Green

Write-TestStep "Step 4" "Creating import Synchronisation Rule and Attribute Flows"
$userType = Get-JIMMetaverseObjectType | Where-Object { $_.name -eq "User" } | Select-Object -First 1
if (-not $userType) { throw "Metaverse 'User' object type not found" }
$metaverseAttributes = @(Get-JIMMetaverseAttribute)

function Resolve-SourceAttributeId {
    param([string]$Name)
    $found = $personType.attributes | Where-Object { $_.name -eq $Name }
    if (-not $found) { throw "HR attribute '$Name' not found" }
    return $found.id
}

function Resolve-MetaverseAttributeId {
    param([string]$Name)
    $found = $metaverseAttributes | Where-Object { $_.name -eq $Name }
    if (-not $found) { throw "Metaverse Attribute '$Name' not found" }
    return $found.id
}

New-JIMMatchingRule -ConnectedSystemId $hrSystem.id -ObjectTypeId $personType.id -MetaverseObjectTypeId $userType.id `
    -SourceAttributeId (Resolve-SourceAttributeId "employeeId") `
    -TargetMetaverseAttributeId (Resolve-MetaverseAttributeId "Employee ID") | Out-Null

$importRule = New-JIMSyncRule -Name "User Searches Import (HR -> MV)" -ConnectedSystemId $hrSystem.id `
    -ConnectedSystemObjectTypeId $personType.id -MetaverseObjectTypeId $userType.id `
    -Direction Import -ProjectToMetaverse -PassThru

$flows = [ordered]@{
    employeeId        = "Employee ID"
    displayName       = "Display Name"
    employeeStartDate = "Employee Start Date"
    employeeEndDate   = "Employee End Date"
    accountEnabled    = "Account Enabled"
}
foreach ($source in $flows.Keys) {
    New-JIMSyncRuleMapping -SyncRuleId $importRule.id `
        -TargetMetaverseAttributeId (Resolve-MetaverseAttributeId $flows[$source]) `
        -SourceConnectedSystemAttributeId (Resolve-SourceAttributeId $source) | Out-Null
}
Write-Host "  OK Created import rule (ID: $($importRule.id)) with $($flows.Count) Attribute Flows" -ForegroundColor Green

Write-TestStep "Step 5" "Creating Run Profiles"
New-JIMRunProfile -Name "Full Import" -ConnectedSystemId $hrSystem.id -RunType "FullImport" -FilePath $hrCsvFilePath | Out-Null
New-JIMRunProfile -Name "Full Synchronisation" -ConnectedSystemId $hrSystem.id -RunType "FullSynchronisation" | Out-Null
Write-Host "  OK Full Import and Full Synchronisation" -ForegroundColor Green
