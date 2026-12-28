# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    The built-in joiner and leaver Predefined Searches find the right Users, from imported HR data

.DESCRIPTION
    Imports and synchronises an HR file whose people sit either side of every boundary the searches draw, then
    runs each search the way an administrator's script does and compares who it returns, by name:

      JoiningSoon:         Employee Start Date from today up to 30 days ahead.
      LeavingSoon:         Employee End Date from today up to 30 days ahead.
      HaveLeft:            Employee End Date before today, whatever Account Enabled holds.
      LeftButStillEnabled: Employee End Date before today, and Account Enabled true. A leaver whose account is disabled,
                           and one JIM holds no Account Enabled value for, must both be left out.
      SortByDate:          Leaving Soon sorted by Employee End Date comes back in date order, both ways.
      SortByUpdated:       No User has a last updated date until one is changed in the HR file. That User alone then has
                           one, and sorts as the most recently updated; importing and synchronising the same file again
                           leaves the date as it was.
      ObjectDateCriteria:  Searches made here with criteria on when a User was created and last updated: every User was
                           added in the last 7 days, and "has no value" and "has a value" on the last updated date split
                           them into the unchanged and the changed.

    Dates are placed in whole days relative to today (UTC), at least one day clear of the 30-day edge, so the result does
    not depend on the time of day or on how long the run takes. A run that crosses midnight UTC between seeding and
    searching would be wrong by a day, so the scenario refuses to start in the last ten minutes before it.

.PARAMETER Step
    Which test step to execute. "All" runs every step.

.PARAMETER Template
    Accepted for runner compatibility and ignored; this scenario seeds its own users.

.PARAMETER JIMUrl
    The URL of the JIM instance (default: http://localhost:5200)

.PARAMETER ApiKey
    API key for authentication.

.PARAMETER DirectoryConfig
    Accepted for runner compatibility and ignored; this scenario uses no directory.

.EXAMPLE
    ./Invoke-Scenario-042-BuiltInUserSearches.ps1 -Step All -ApiKey "jim_..."
#>

param(
    [Parameter(Mandatory=$false)]
    [ValidateSet("JoiningSoon", "LeavingSoon", "HaveLeft", "LeftButStillEnabled", "SortByDate", "SortByUpdated", "ObjectDateCriteria", "All")]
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
    [switch]$SkipPopulate,

    [Parameter(Mandatory=$false)]
    [hashtable]$DirectoryConfig
)

$null = $SkipPopulate
$null = $DirectoryConfig
$null = $WaitSeconds

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

. "$PSScriptRoot/../utils/Test-Helpers.ps1"

$hrSystemName = "User Searches HR Source"
$csvName = "scenario-042-hr-users.csv"

Write-TestSection "Scenario 042: Built-in User Searches"
Write-Host "Step:     $Step" -ForegroundColor Gray
Write-Host "Template: $Template (ignored; fixed test users)" -ForegroundColor Gray
Write-Host ""

$testResults = @{
    Scenario = "Built-in User Searches"
    Steps = @()
    Success = $false
}

function Add-StepResult {
    param([string]$Name, [bool]$Success = $true, [string]$Note = "", [string]$ErrorMsg = "")
    $testResults.Steps += @{ Name = $Name; Success = $Success; Note = $Note; Error = $ErrorMsg }
}

$nowUtc = (Get-Date).ToUniversalTime()

function New-HrUser {
    # Days are relative to today at midnight UTC; omit one to leave the cell empty.
    param([int]$Number, [string]$Name, $StartsIn, $EndsIn, [string]$Enabled = "")
    $toIso = { param($days) if ($null -eq $days) { "" } else { $nowUtc.Date.AddDays($days).ToString("yyyy-MM-ddTHH:mm:ssZ") } }
    return [PSCustomObject]@{
        employeeId        = "EMP{0:D6}" -f (420000 + $Number)
        displayName       = $Name
        employeeStartDate = & $toIso $StartsIn
        employeeEndDate   = & $toIso $EndsIn
        accountEnabled    = $Enabled
    }
}

# Each name says why its owner is, or is not, in a search. The first row holds every value, so every column is typed.
$users = @(
    New-HrUser 1  "Established Employee"     -StartsIn -900 -EndsIn 400 -Enabled "true"
    New-HrUser 2  "Started Yesterday"        -StartsIn -1   -Enabled "true"
    New-HrUser 3  "Starts Today"             -StartsIn 0    -Enabled "true"
    New-HrUser 4  "Starts In 29 Days"        -StartsIn 29   -Enabled "false"
    New-HrUser 5  "Starts In 32 Days"        -StartsIn 32   -Enabled "false"
    New-HrUser 6  "Leaves Today"             -StartsIn -500 -EndsIn 0   -Enabled "true"
    New-HrUser 7  "Leaves In 10 Days"        -StartsIn -500 -EndsIn 10  -Enabled "true"
    New-HrUser 8  "Leaves In 29 Days"        -StartsIn -500 -EndsIn 29  -Enabled "true"
    New-HrUser 9  "Leaves In 32 Days"        -StartsIn -500 -EndsIn 32  -Enabled "true"
    New-HrUser 10 "Left Yesterday Enabled"   -StartsIn -500 -EndsIn -1  -Enabled "true"
    New-HrUser 11 "Left Last Year Enabled"   -StartsIn -900 -EndsIn -365 -Enabled "true"
    New-HrUser 12 "Left Yesterday Disabled"  -StartsIn -500 -EndsIn -1  -Enabled "false"
    New-HrUser 13 "Left Yesterday Unknown"   -StartsIn -500 -EndsIn -1
)

function Assert-SearchFinds {
    param([string]$Uri, [string[]]$Expected)

    $found = @(Search-JIMMetaverseObject -PredefinedSearchUri $Uri -All | ForEach-Object { $_.displayName } | Sort-Object)
    $wanted = @($Expected | Sort-Object)
    if (($found -join "|") -ne ($wanted -join "|")) {
        throw "Predefined Search '$Uri' returned [$($found -join ', ')]; expected [$($wanted -join ', ')]"
    }
    Write-Host "  OK '$Uri' returned exactly: $($found -join ', ')" -ForegroundColor Green
}

function Publish-HrFile {
    $csvPath = Get-IntegrationTempPath -Name $csvName
    $users | Export-Csv -Path $csvPath -NoTypeInformation -Encoding UTF8
    Copy-CsvToConnectorFiles -SourcePath $csvPath -DestinationName $csvName
    Remove-Item $csvPath -Force -ErrorAction SilentlyContinue
}

function Invoke-HrImportAndSynchronisation {
    foreach ($runName in "Full Import", "Full Synchronisation") {
        $runProfile = $runProfiles | Where-Object { $_.name -eq $runName }
        if (-not $runProfile) { throw "Run Profile '$runName' not found" }
        $run = Start-JIMRunProfile -ConnectedSystemId $hrSystem.id -RunProfileId $runProfile.id -Wait -PassThru
        Assert-ActivitySuccess -ActivityId $run.activityId -Name $runName
    }
}

# Only this scenario's Users: the search also returns the initial administrator, whose own dates are not the subject here.
function Get-UpdatedHrUsers {
    return @(Search-JIMMetaverseObject -PredefinedSearchUri "users" -Search "EMP42" -All | Where-Object { $_.lastUpdated })
}

$steps = [ordered]@{
    JoiningSoon         = { Assert-SearchFinds -Uri "joining-soon" -Expected "Starts Today", "Starts In 29 Days" }
    LeavingSoon         = { Assert-SearchFinds -Uri "leaving-soon" -Expected "Leaves Today", "Leaves In 10 Days", "Leaves In 29 Days" }
    HaveLeft            = { Assert-SearchFinds -Uri "have-left" -Expected "Left Yesterday Enabled", "Left Last Year Enabled", "Left Yesterday Disabled", "Left Yesterday Unknown" }
    LeftButStillEnabled = { Assert-SearchFinds -Uri "left-but-still-enabled" -Expected "Left Yesterday Enabled", "Left Last Year Enabled" }
    SortByDate          = {
        $expected = @("Leaves Today", "Leaves In 10 Days", "Leaves In 29 Days")
        $ascending = @(Search-JIMMetaverseObject -PredefinedSearchUri "leaving-soon" -SortBy "Employee End Date" -SortDirection asc | ForEach-Object { $_.displayName })
        $descending = @(Search-JIMMetaverseObject -PredefinedSearchUri "leaving-soon" -SortBy "Employee End Date" -SortDirection desc | ForEach-Object { $_.displayName })
        if (($ascending -join "|") -ne ($expected -join "|")) {
            throw "Sorted by Employee End Date ascending, got [$($ascending -join ', ')]; expected [$($expected -join ', ')]"
        }
        [array]::Reverse($expected)
        if (($descending -join "|") -ne ($expected -join "|")) {
            throw "Sorted by Employee End Date descending, got [$($descending -join ', ')]; expected [$($expected -join ', ')]"
        }
        Write-Host "  OK Sorted by Employee End Date in both directions" -ForegroundColor Green
    }
    SortByUpdated       = {
        $updated = @(Get-UpdatedHrUsers)
        if ($updated.Count -ne 0) {
            throw "Nothing has changed since the Users were created, but these have a last updated date: $(@($updated | ForEach-Object { $_.displayName }) -join ', ')"
        }

        $changedName = "Established Employee"
        ($users | Where-Object { $_.displayName -eq $changedName }).employeeEndDate = $nowUtc.Date.AddDays(401).ToString("yyyy-MM-ddTHH:mm:ssZ")
        Publish-HrFile
        Invoke-HrImportAndSynchronisation

        $updated = @(Get-UpdatedHrUsers)
        if ($updated.Count -ne 1 -or $updated[0].displayName -ne $changedName) {
            throw "Only '$changedName' changed, but these have a last updated date: [$(@($updated | ForEach-Object { $_.displayName }) -join ', ')]"
        }
        $newest = @(Search-JIMMetaverseObject -PredefinedSearchUri "users" -Search "EMP42" -SortBy "object-updated" -SortDirection desc)[0]
        $last = @(Search-JIMMetaverseObject -PredefinedSearchUri "users" -Search "EMP42" -SortBy "object-updated" -SortDirection asc)[-1]
        if ($newest.displayName -ne $changedName -or $last.displayName -ne $changedName) {
            throw "'$changedName' should sort as the most recently updated; got '$($newest.displayName)' first in descending order and '$($last.displayName)' last in ascending order"
        }

        Invoke-HrImportAndSynchronisation
        $again = @(Get-UpdatedHrUsers)
        if ($again.Count -ne 1 -or $again[0].lastUpdated -ne $updated[0].lastUpdated) {
            throw "Synchronising unchanged data moved a last updated date: was [$changedName $($updated[0].lastUpdated)], now [$(@($again | ForEach-Object { "$($_.displayName) $($_.lastUpdated)" }) -join ', ')]"
        }
        Write-Host "  OK Only the changed User has a last updated date, it sorts by it, and an unchanged run leaves it alone" -ForegroundColor Green
    }
    ObjectDateCriteria  = {
        # Which Users have changed depends on whether SortByUpdated ran, so take that from their lastUpdated.
        $everyone = @($users | ForEach-Object { $_.displayName })
        $changed = @(Get-UpdatedHrUsers | ForEach-Object { $_.displayName })
        $recent = @{ ComparisonType = 'GreaterThanOrEquals'; RelativeCount = 7; RelativeUnit = 'Days'; RelativeDirection = 'Ago' }
        $cases = @(
            @{ Uri = 's042-added-recently'; Criterion = $recent + @{ ObjectProperty = 'Created' }; Expected = $everyone }
            @{ Uri = 's042-never-updated'; Criterion = @{ ObjectProperty = 'LastUpdated'; ComparisonType = 'HasNoValue' }; Expected = @($everyone | Where-Object { $_ -notin $changed }) }
            @{ Uri = 's042-updated'; Criterion = @{ ObjectProperty = 'LastUpdated'; ComparisonType = 'HasValue' }; Expected = $changed }
        )
        foreach ($case in $cases) {
            $search = New-JIMPredefinedSearch -Name $case.Uri -Uri $case.Uri -ObjectTypeName 'User' -ColumnAttributeName 'Display Name' `
                -CriteriaGroup @{ Criteria = $case.Criterion } -DefaultSortProperty LastUpdated -Confirm:$false
            try {
                # Narrowed to this scenario's Users: the initial administrator is recent too.
                $found = @(Search-JIMMetaverseObject -PredefinedSearchUri $case.Uri -Search "EMP42" -All | ForEach-Object { $_.displayName } | Sort-Object)
                if (($found -join "|") -ne (@($case.Expected | Sort-Object) -join "|")) {
                    throw "Predefined Search '$($case.Uri)' returned [$($found -join ', ')]; expected [$($case.Expected -join ', ')]"
                }
                Write-Host "  OK '$($case.Uri)' returned the $($found.Count) Users expected" -ForegroundColor Green
            }
            finally {
                Remove-JIMPredefinedSearch -Id $search.id -Force
            }
        }
    }
}

try {
    Write-TestSection "Step 0: Setup"
    if (-not $ApiKey) { throw "API key required for authentication" }
    if ($nowUtc.AddMinutes(10).Date -ne $nowUtc.Date) {
        throw "Less than ten minutes to midnight UTC: 'today' could change between seeding and searching. Run it again after midnight UTC."
    }

    Publish-HrFile

    & "$PSScriptRoot/../Setup-Scenario-042.ps1" -JIMUrl $JIMUrl -ApiKey $ApiKey -Template $Template

    # Setup removes and re-imports the module, so reconnect before issuing cmdlets here.
    Import-Module "$PSScriptRoot/../../../src/JIM.PowerShell/JIM.psd1" -Force -ErrorAction Stop
    Connect-JIM -Url $JIMUrl -ApiKey $ApiKey | Out-Null

    $hrSystem = Get-JIMConnectedSystem | Where-Object { $_.name -eq $hrSystemName }
    if (-not $hrSystem) { throw "Connected System '$hrSystemName' not found after setup" }
    $runProfiles = @(Get-JIMRunProfile -ConnectedSystemId $hrSystem.id)
    Invoke-HrImportAndSynchronisation

    # Without this, a run that projected nobody would fail each search with a puzzling empty list.
    $imported = @(Search-JIMMetaverseObject -PredefinedSearchUri "users" -Search "EMP42" -All)
    if ($imported.Count -ne $users.Count) {
        throw "Expected $($users.Count) Users in the Metaverse after synchronisation; found $($imported.Count)"
    }
    Write-Host "  OK $($imported.Count) Users in the Metaverse" -ForegroundColor Green

    foreach ($name in @($steps.Keys | Where-Object { $Step -in $_, "All" })) {
        Write-TestSection "Test: $name"
        try {
            & $steps[$name]
            Add-StepResult -Name $name
        }
        catch {
            Add-StepResult -Name $name -Success $false -ErrorMsg $_.Exception.Message
            Write-Host "  FAIL $_" -ForegroundColor Red
        }
    }
}
catch {
    Write-Host "FAIL Test scenario failed with error:" -ForegroundColor Red
    Write-Host "  $_" -ForegroundColor Red
    Add-StepResult -Name "Setup" -Success $false -ErrorMsg $_.Exception.Message
}

Write-TestSection "Test Results Summary"
$failed = @($testResults.Steps | Where-Object { -not $_.Success })
$testResults.Success = ($failed.Count -eq 0 -and $testResults.Steps.Count -gt 0)

Write-Host "Scenario: $($testResults.Scenario)" -ForegroundColor Cyan
foreach ($testStep in $testResults.Steps) {
    if ($testStep.Success) {
        Write-Host "  OK $($testStep.Name)" -ForegroundColor Green
    }
    else {
        Write-Host "  FAIL $($testStep.Name)" -ForegroundColor Red
        Write-Host "    Error: $($testStep.Error)" -ForegroundColor Red
    }
}
Write-Host "Results: $($testResults.Steps.Count - $failed.Count) passed, $($failed.Count) failed (of $($testResults.Steps.Count) tests)"

if ($testResults.Success) {
    Write-Host "OK All Scenario 042 tests passed!" -ForegroundColor Green
    exit 0
}

Write-Host "FAIL Some tests failed" -ForegroundColor Red
exit 1
