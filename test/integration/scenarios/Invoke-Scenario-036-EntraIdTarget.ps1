# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Test Scenario 036: Entra ID as a target (the Microsoft Entra ID Connector provisions to a real tenant)

.DESCRIPTION
    JIM provisions, updates, disables and deletes users and groups in the JIM test tenant in Microsoft Entra ID through
    the Microsoft Entra ID Connector (#361), from an HR CSV, and the harness checks each result through its own Microsoft
    Graph requests, never through JIM, so a mistake mirrored in JIM's import and export cannot cancel itself out. The
    plan is engineering/plans/doing/ENTRA_ID_CONNECTOR_INTEGRATION_SCENARIOS.md.

    Before the steps, as the CI app (Get-EntraIdLabGraphToken), the scenario:
      - runs Register-JIMEntraIdConnector -ResetCertificate against the permanent "JIM Entra ID Connector (CI)" app,
        which gives it a new certificate, hands the private key to JIM in a new Connected System, and removes the
        previous certificate. No credential for the app is stored anywhere;
      - adds the harness's own two-day certificate to the same app and signs in with it;
      - deletes anything an earlier, failed run left more than a day ago, and snapshots every account it did not make.

      1  Provision         24 people and four groups (one with more than the 20 members Graph takes on a create, one
                           whose members are groups) are created, with every exported attribute, manager and member
                           read back from Graph. One Export sends all of it, the group of groups with its member
                           groups included (#3221): nothing is left for a second Export to send.
      2  Initial Password  Every user's Initial Password, generated from the policy JIM discovered, is delivered through
                           the password channel; none is parked or expires.
      3  Update            A job title, a user principal name and a manager change.
      4  Membership        A member added to and one removed from a department group.
      5  Leaver (disable)  With the rule's Deprovisioning Action Disable, a person leaving scope is disabled, kept and
                           disconnected.
     5b  Returner          The disabled person comes back with no flow setting accountEnabled: JIM rejoins their account by
                           employee ID and re-enables it (#3356). They then leave again, and are disabled again.
      6  Leaver (delete)   With it switched to Delete, a person leaving scope is deleted, and is in deleted items.
      7  Idempotence       Synchronising again with nothing changed queues no Pending Exports.
      8  Restored outside  A department head's account is deleted in Entra ID outside JIM and restored from deleted items
         JIM               before JIM's next run. JIM takes it back as the account it manages, with no Create, and puts
                           back whatever the restore did not bring back of their reports' manager and their groups.
      9  Deleted outside   The other department head's account is deleted in Entra ID outside JIM. JIM creates it again,
         JIM               with a new id and an Initial Password, and points both their groups and every report's manager
                           at the new account: JIM's Connector Space held the old one on each reference (#3205).
     10  Back to back      A job title and a membership change are exported and confirmed by a Delta Import straight
                           after, with no wait, as a Schedule runs them. JIM settles within a few such rounds with
                           no warning: a change an import does not show yet is held and stated on its execution item.
     11  Untouchable       The tenant's own accounts are imported, stay disconnected, and are unchanged afterwards.

    No confirming import in any step may complete with a warning. Entra ID is eventually consistent, and the Connector
    declares a settling window of ten minutes (#3210): a change, or an object JIM created, that an import does not show
    that soon after its export is held, not reported as not confirmed and not sent again, and each step records how many
    execution items said so (the outcome ExportAwaitingConfirmation).

    A held export has to stay held through the synchronisation that follows the import, which finds the object holding
    the value from before the export. So wherever an import held something, the scenario checks that the
    synchronisation left every export awaiting confirmation as it was, still Exported and not queued again, and, where
    nothing else was left to send, that the next round's export wrote to nothing. Each step records the Pending Exports
    each round left and how many following exports sent nothing.

    Everything the run made carries its prefix and is deleted at the end, whatever happened; the snapshot is then
    compared, and a difference fails the run. The harness's certificate is removed as the CI app.

    It is reported as its own commit status, jim-entra-connector, by ad-lab.yml, which runs it apart from the LDAP
    scenarios (Test-ScenarioRunsOnItsOwn). It needs no directory, so it runs on any directory type given the tenant's
    settings: in GitHub Actions the CI app's federated credential, elsewhere JIM_SSO_ENTRA_GRAPH_TOKEN holding a Graph
    token that may manage the Connector app's credentials.

.PARAMETER Step
    Accepted for runner compatibility; the steps depend on each other, so only All is meaningful.

.PARAMETER Template
    Accepted for runner compatibility. The scenario's data is its own.

.PARAMETER JIMUrl
    The URL of the JIM instance (default: http://localhost:5200).

.PARAMETER ApiKey
    The infrastructure API key.

.PARAMETER Domain
    The tenant domain every user principal name is in (default: the JIM test tenant's).

.PARAMETER SkipPopulate
    Accepted for runner compatibility. The scenario seeds its own data.

.PARAMETER DirectoryConfig
    Accepted for runner compatibility. The scenario uses no directory.

.EXAMPLE
    ./Run-IntegrationTests.ps1 -Scenario 36 -DirectoryType ActiveDirectory
#>

[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Operator-facing progress output, coloured in the repository style.')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', '', Justification = 'Step, Template, WaitSeconds, SkipPopulate and DirectoryConfig are accepted for the runner, which passes the same parameters to every scenario.')]
param(
    [Parameter(Mandatory=$false)]
    [ValidateSet("All")]
    [string]$Step = "All",

    [Parameter(Mandatory=$false)]
    [string]$Template = "Nano",

    [Parameter(Mandatory=$false)]
    [string]$JIMUrl = ($env:JIM_INTEGRATION_URL ?? "http://localhost:5200"),

    [Parameter(Mandatory=$false)]
    [string]$ApiKey,

    [Parameter(Mandatory=$false)]
    [string]$Domain,

    [Parameter(Mandatory=$false)]
    [int]$WaitSeconds = 0,

    [Parameter(Mandatory=$false)]
    [switch]$SkipPopulate,

    [Parameter(Mandatory=$false)]
    [hashtable]$DirectoryConfig
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$ConfirmPreference = 'None'

$null = $DirectoryConfig
$null = $SkipPopulate
$null = $Template
$null = $WaitSeconds

. "$PSScriptRoot/../utils/Test-Helpers.ps1"
. "$PSScriptRoot/../utils/EntraIdLab-Helpers.ps1"
. "$PSScriptRoot/../utils/EntraIdConnectorLab-Helpers.ps1"
. "$PSScriptRoot/../utils/Scenario-036-Data.ps1"

if (-not $ApiKey) { throw "API key required for authentication." }
foreach ($name in 'JIM_SSO_ENTRA_TENANT_ID', 'JIM_SSO_ENTRA_CI_CLIENT_ID') {
    if (-not [Environment]::GetEnvironmentVariable($name)) {
        throw "Scenario 036 needs $name, which the jim-ad-lab environment sets: the JIM test tenant, and the CI app that owns the Connector's app registration."
    }
}
if (-not $Domain) { $Domain = $script:Scenario036DefaultDomain }
$tenantId = $env:JIM_SSO_ENTRA_TENANT_ID
$ciClientId = $env:JIM_SSO_ENTRA_CI_CLIENT_ID
$prefix = Get-EntraIdConnectorLabRunPrefix

$testResults = @{
    Scenario = "Entra ID as a target"
    Steps = @()
    Success = $false
}

function Add-StepResult {
    param([string]$Name, [bool]$Passed, [string]$Detail)
    $testResults.Steps += @{ Name = $Name; Passed = $Passed; Detail = $Detail }
}

# --- Microsoft Graph, as the harness ---------------------------------------------------------------------------------

# The object, or $null when Graph answers 404.
function Get-GraphObject {
    param([Parameter(Mandatory)][string]$Path)
    try { return Invoke-EntraIdConnectorLabGraph -Token $script:HarnessToken -Path $Path }
    catch {
        if ("$($_.Exception.Message)" -match '\(404\)') { return $null }
        throw
    }
}

# Polls until $Check returns no mismatches, since Graph is eventually consistent; throws with the last mismatches.
function Wait-EntraState {
    param(
        [Parameter(Mandatory)][string]$Description,
        [Parameter(Mandatory)][scriptblock]$Check,
        [int]$TimeoutSeconds = 180
    )
    $script:LastMismatches = @()
    try {
        $null = Wait-EntraIdConnectorLabCondition -Description $Description -TimeoutSeconds $TimeoutSeconds -IntervalSeconds 10 -Condition {
            $script:LastMismatches = @(& $Check)
            $script:LastMismatches.Count -eq 0
        }
    }
    catch {
        throw "$($_.Exception.Message) Still different: $(($script:LastMismatches | Select-Object -First 10) -join '; ')"
    }
}

$userSelect = 'id,userPrincipalName,displayName,mailNickname,accountEnabled,givenName,surname,department,jobTitle,employeeId'

# What Graph holds for a person that differs from the HR data; their manager is compared by mail nickname.
function Get-PersonMismatch {
    param([Parameter(Mandatory)][object]$Person, [Parameter(Mandatory)][string]$Key)
    $user = Get-GraphObject -Path "/users/$Key`?`$select=$userSelect"
    if (-not $user) { return "$($Person.AccountName) is not in Entra ID" }
    $expected = [ordered]@{
        userPrincipalName = $Person.Upn; displayName = $Person.DisplayName; mailNickname = $Person.AccountName
        accountEnabled = $Person.Active; givenName = $Person.FirstName; surname = $Person.LastName
        department = $Person.Department; jobTitle = $Person.JobTitle; employeeId = $Person.EmployeeId
    }
    $mismatches = @(foreach ($name in $expected.Keys) {
        if ("$($user.$name)" -ne "$($expected[$name])") { "$($Person.AccountName).$name is '$($user.$name)', expected '$($expected[$name])'" }
    })
    $manager = Get-GraphObject -Path "/users/$($user.id)/manager?`$select=mailNickname"
    $managerName = if ($manager) { "$($manager.mailNickname)" } else { "" }
    if ($managerName -ne "$($Person.Manager)") { $mismatches += "$($Person.AccountName).manager is '$managerName', expected '$($Person.Manager)'" }
    return $mismatches
}

function Get-EntraGroup {
    param([Parameter(Mandatory)][string]$MailNickname)
    return @((Invoke-EntraIdConnectorLabGraph -Token $script:HarnessToken -Path "/groups?`$filter=mailNickname eq '$MailNickname'&`$select=id,displayName,mailNickname,mailEnabled,securityEnabled").value) | Select-Object -First 1
}

function Get-GroupMismatch {
    param([Parameter(Mandatory)][object]$Group)
    $entraGroup = Get-EntraGroup -MailNickname $Group.AccountName
    if (-not $entraGroup) { return "group $($Group.AccountName) is not in Entra ID" }
    $mismatches = @()
    if ($entraGroup.displayName -ne $Group.DisplayName) { $mismatches += "$($Group.AccountName).displayName is '$($entraGroup.displayName)'" }
    if ($entraGroup.mailEnabled -ne $false -or $entraGroup.securityEnabled -ne $true) { $mismatches += "$($Group.AccountName) is not a security group" }
    # A group just created can be found before its members can be read (404): not there yet, so keep waiting.
    try {
        $members = @(Get-EntraIdConnectorLabGraphCollection -Token $script:HarnessToken -Path "/groups/$($entraGroup.id)/members?`$select=mailNickname&`$top=999" |
            ForEach-Object { "$($_.mailNickname)" } | Sort-Object)
    }
    catch {
        if ("$($_.Exception.Message)" -match '\(404\)') { return "the members of $($Group.AccountName) cannot be read yet" }
        throw
    }
    $expected = @($Group.Members | Sort-Object)
    $missing = @($expected | Where-Object { $_ -notin $members })
    $extra = @($members | Where-Object { $_ -notin $expected })
    if ($missing.Count -gt 0) { $mismatches += "$($Group.AccountName) lacks $($missing -join ', ')" }
    if ($extra.Count -gt 0) { $mismatches += "$($Group.AccountName) also holds $($extra -join ', ')" }
    return $mismatches
}

# --- JIM ---------------------------------------------------------------------------------------------------------------

function Invoke-HrImportAndSync {
    param([string]$Label)
    $result = Start-JIMRunProfile -ConnectedSystemId $hrSystem.id -RunProfileName "Full Import" -Wait -PassThru
    Assert-ActivitySuccess -ActivityId $result.activityId -Name "HR Full Import ($Label)"
    $result = Start-JIMRunProfile -ConnectedSystemId $hrSystem.id -RunProfileName "Full Synchronisation" -Wait -PassThru
    Assert-ActivitySuccess -ActivityId $result.activityId -Name "HR Full Synchronisation ($Label)"
}

# How many execution items of an import said an export was awaiting confirmation: a change, or an object's creation,
# that the import did not show and JIM held because Entra ID is eventually consistent (#3210).
function Get-ExportAwaitingConfirmationCount {
    param([Parameter(Mandatory)][string]$ActivityId)
    # outcomeSummary is left out of an item that has no outcome, so it is read through PSObject under strict mode.
    return @(Get-JIMActivity -Id $ActivityId -ExecutionItems |
        Where-Object { "$($_.PSObject.Properties['outcomeSummary']?.Value)" -match 'ExportAwaitingConfirmation:' }).Count
}

# What a step's detail says of the exports its confirming imports held: how many execution items said so, the Pending
# Exports each round left, and how many following exports had only held exports before them and sent nothing.
function Get-AwaitingConfirmationDetail {
    $detail = "$script:ExportsAwaitingConfirmation execution item(s) said an export was awaiting confirmation"
    if ($script:RoundLeftovers.Count -gt 0) { $detail += "; Pending Exports left: $($script:RoundLeftovers -join '; ')" }
    if ($script:ExportsThatSentNothing -gt 0) { $detail += "; $script:ExportsThatSentNothing following export(s) sent nothing, everything left being held" }
    if ($script:ConfirmedValuesReadAsBefore.Count -gt 0) {
        $detail += "; $($script:ConfirmedValuesReadAsBefore.Count) object(s) had a value already confirmed read as it was before and written again, the documented limit (#3220): $($script:ConfirmedValuesReadAsBefore -join '; ')"
    }
    return $detail
}

# --- Exports held awaiting confirmation, through the synchronisation and the next export (#3210) ---
# A held export keeps its Pending Export as the export left it, Exported, and is not sent again inside the settling
# window. The import that held it wrote the value it read onto the object, so the synchronisation after it finds the
# object differing from what was exported. It must leave the held export alone: queued again there (a Drift Correction
# restating it), the change would go out a second time at the next export, which is the redundant write the hold exists
# to spare the tenant. The import cannot show this, since it reports the hold either way; the Pending Exports do.

# Starts a step's record of what its rounds held and left.
function Reset-HeldExportRecord {
    $script:ExportsAwaitingConfirmation = 0
    $script:AwaitingAfterImport = @()
    $script:HeldAttributesByObject = @{}
    $script:OnlyAwaitingExportsLeft = 0
    $script:RoundLeftovers = [System.Collections.Generic.List[string]]::new()
    $script:ExportsThatSentNothing = 0
    $script:ConfirmedValuesReadAsBefore = [System.Collections.Generic.List[string]]::new()
}
Reset-HeldExportRecord

# How many of each change type and status a set of Pending Exports holds, for a round's line and a step's detail.
function Get-PendingExportSummary {
    param([object[]]$PendingExports)
    return (@($PendingExports) | Group-Object { "$($_.changeType) $($_.status)" } | Sort-Object Name |
        ForEach-Object { "$($_.Count) $($_.Name)" }) -join ', '
}

# The object a Pending Export is for, or the Pending Export itself where it names none.
function Get-PendingExportObjectKey {
    param([Parameter(Mandatory)]$PendingExport)
    $objectId = $PendingExport.PSObject.Properties['connectedSystemObjectId']?.Value
    if ($objectId) { return "$objectId" }
    return "export:$($PendingExport.id)"
}

# How many objects an export wrote to: its Exported outcomes, as the Activity counts them.
function Get-ExportedObjectCount {
    param([Parameter(Mandatory)][string]$ActivityId)
    $stats = (Get-JIMActivity -Id $ActivityId).PSObject.Properties['executionStats']?.Value
    if (-not $stats) { return 0 }
    return [int]$stats.totalExported
}

# After a round's import, where it said it held something: remembers every Create and Update still Exported, which is
# every export the import neither confirmed nor reported. The synchronisation that follows has no business with them.
function Save-ExportsAwaitingConfirmation {
    param([int]$Held)
    $script:AwaitingAfterImport = @()
    $script:HeldAttributesByObject = @{}
    if ($Held -eq 0) { return }
    $script:AwaitingAfterImport = @(Get-JIMPendingExport -ConnectedSystemId $entraSystem.id -All |
        Where-Object { "$($_.status)" -eq 'Exported' -and "$($_.changeType)" -in @('Create', 'Update') })
    # The attributes each held export carries, so the synchronisation's check can tell the held change queued again
    # (a fault) from a Drift Correction of another attribute, already confirmed, that Graph read as it was before (the
    # documented limit, #3220).
    foreach ($pendingExport in $script:AwaitingAfterImport) {
        $detail = Get-JIMPendingExport -Id $pendingExport.id
        $script:HeldAttributesByObject[(Get-PendingExportObjectKey -PendingExport $pendingExport)] = @($detail.AttributeChanges |
            Where-Object { "$($_.Status)" -eq 'ExportedPendingConfirmation' } | ForEach-Object { "$($_.AttributeName)" } | Select-Object -Unique)
    }
}

# Whether an export the synchronisation queued again is the documented limit (#3220) rather than a held change sent
# again: every change it now has still to send is for an attribute the held export did not carry. Graph read a value
# JIM had already confirmed as it was before, and a Synchronisation Rule enforcing state corrects it as drift. That
# writes the same value a second time and loses nothing; the hold deliberately ends at confirmation.
function Test-ConfirmedValueReadAsBefore {
    param([Parameter(Mandatory)]$PendingExport, [string[]]$HeldAttributes)
    $detail = Get-JIMPendingExport -Id $PendingExport.id
    $toSend = @($detail.AttributeChanges | Where-Object { "$($_.Status)" -eq 'Pending' } | ForEach-Object { "$($_.AttributeName)" } | Select-Object -Unique)
    if ($toSend.Count -eq 0) { return $null }
    if (@($toSend | Where-Object { $_ -in @($HeldAttributes) }).Count -gt 0) { return $null }
    return "$($PendingExport.PSObject.Properties['targetObjectIdentifier']?.Value ?? $PendingExport.id): $($toSend -join ', ')"
}

# After a round's synchronisation: records what the round left, and fails if an object whose export was awaiting
# confirmation after the import has an export that is no longer Exported, which is the synchronisation queueing a held
# change to be sent again. An object left with no Pending Export at all is not that, and is not judged. Where every
# export left is Exported, the next round's export has nothing to send, and Assert-NothingSentForHeldExports checks it.
function Assert-HeldExportsSurvivedSynchronisation {
    param([object[]]$PendingExports, [Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][int]$Round, [switch]$RecordOnly)

    $left = @($PendingExports)
    $awaiting = @($script:AwaitingAfterImport)
    $script:AwaitingAfterImport = @()
    $script:OnlyAwaitingExportsLeft = 0
    if ($left.Count -gt 0) { $script:RoundLeftovers.Add("round ${Round}: $(Get-PendingExportSummary -PendingExports $left)") }
    if ($RecordOnly -or $awaiting.Count -eq 0) { return }

    $statusByObject = @{}
    $leftByObject = @{}
    foreach ($pendingExport in $left) {
        $key = Get-PendingExportObjectKey -PendingExport $pendingExport
        $statusByObject[$key] = "$($pendingExport.status)"
        $leftByObject[$key] = $pendingExport
    }
    $queuedAgain = @($awaiting | Where-Object {
        $key = Get-PendingExportObjectKey -PendingExport $_
        $status = $statusByObject[$key]
        if (-not $status -or $status -eq 'Exported') { return $false }
        $readAsBefore = Test-ConfirmedValueReadAsBefore -PendingExport $leftByObject[$key] -HeldAttributes $script:HeldAttributesByObject[$key]
        if ($readAsBefore) {
            $script:ConfirmedValuesReadAsBefore.Add("round ${Round}: $readAsBefore")
            Write-Host "    Graph read a value already confirmed as it was before, and it is written again (the documented limit, #3220): $readAsBefore" -ForegroundColor DarkGray
            return $false
        }
        return $true
    })
    if ($queuedAgain.Count -gt 0) {
        $examples = ($queuedAgain | Select-Object -First 5 | ForEach-Object {
            "$($_.changeType) of $($_.PSObject.Properties['targetObjectIdentifier']?.Value) is $($statusByObject[(Get-PendingExportObjectKey -PendingExport $_)])"
        }) -join '; '
        throw "$Name queued $($queuedAgain.Count) export(s) again that the import before it left Exported and awaiting confirmation: $examples. A change held while Entra ID settles stays held through the synchronisation, or it is sent a second time (#3210)."
    }

    if (@($left | Where-Object { "$($_.status)" -ne 'Exported' }).Count -eq 0) { $script:OnlyAwaitingExportsLeft = $left.Count }
}

# After a round's export: where the round before left nothing but exports already sent and awaiting confirmation, this
# export had nothing to send, and fails if it wrote to anything.
function Assert-NothingSentForHeldExports {
    param([Parameter(Mandatory)][string]$ActivityId, [Parameter(Mandatory)][string]$Name)
    $awaiting = $script:OnlyAwaitingExportsLeft
    $script:OnlyAwaitingExportsLeft = 0
    if ($awaiting -eq 0) { return }
    $sent = Get-ExportedObjectCount -ActivityId $ActivityId
    if ($sent -ne 0) {
        throw "$Name wrote to $sent object(s), although the round before left only $awaiting Pending Export(s), each already exported and awaiting confirmation: a held change is not sent again inside the settling window (#3210). ActivityId: $ActivityId"
    }
    $script:ExportsThatSentNothing++
    Write-Host "    The export sent nothing: the $awaiting Pending Export(s) left by the round before are held, awaiting confirmation" -ForegroundColor DarkGray
}

# The Pending Exports JIM has still to send: every one that is not Exported, which is one sent and awaiting its
# confirming import. With -InitialPasswordsOutstanding a user's are left out, unless a reference in it is still owed: a
# new account's enable is held until its Initial Password is delivered, and a delivery can release it for the next
# Export at any moment. A group is owed no password and a password releases no reference, so nothing excuses a group's
# Pending Export, or a user's that still owes its manager.
function Get-UnsentPendingExport {
    param([object[]]$PendingExports, [switch]$InitialPasswordsOutstanding)
    $unsent = @(@($PendingExports) | Where-Object { "$($_.status)" -ne 'Exported' })
    if ($InitialPasswordsOutstanding) {
        $unsent = @($unsent | Where-Object {
            "$($_.PSObject.Properties['sourceMetaverseObjectTypePluralName']?.Value)" -ne $script:UserTypePluralName -or
            $_.PSObject.Properties['hasUnresolvedReferences']?.Value -eq $true
        })
    }
    return $unsent
}

# What a set of Pending Exports is, by object, for a message: the first five, and how many more there are.
function Get-PendingExportExample {
    param([object[]]$PendingExports)
    $all = @($PendingExports)
    $examples = ($all | Select-Object -First 5 | ForEach-Object {
        "$($_.changeType) $($_.status) of $($_.PSObject.Properties['sourceMetaverseObjectDisplayName']?.Value ?? $_.PSObject.Properties['targetObjectIdentifier']?.Value ?? $_.id)"
    }) -join '; '
    if ($all.Count -gt 5) { $examples += "; and $($all.Count - 5) more" }
    return $examples
}

# Exports to Entra ID, then reads it back, until no Pending Export is left. Graph's lists lag its writes, so before each
# confirming import the harness waits until Graph itself shows what the step expects ($Expected, returning what still
# differs), as an administrator's schedule would leave time for. An Export sends everything queued for it, each object
# after the objects it refers to (#3221), so a later round has nothing new to send: it confirms what an earlier import
# did not show yet, or sends an enable that an Initial Password's delivery released. Sets
# $script:ExportsAwaitingConfirmation to how many execution items of its imports said an
# export was awaiting confirmation, for the step's detail, and checks that what an import held stayed held through the
# synchronisation and the next export (see Assert-HeldExportsSurvivedSynchronisation). With
# -InitialPasswordsOutstanding the rounds are recorded but not judged: while the new accounts' Initial Passwords are
# still being delivered, a delivery can release an account's held enable between an import and its synchronisation,
# and that export changing is no fault.
# With -OneExportSendsEverything the first round's Export must leave nothing still to send, and neither may the
# synchronisation after it (Get-UnsentPendingExport): a group written without its member groups, the rest left for a
# second Export, fails the step there (#3221). Exports sent and awaiting confirmation are not that, and go round again.
function Invoke-EntraExportAndConfirm {
    param([string]$Label, [scriptblock]$Expected, [int]$MaximumRounds = 4, [switch]$InitialPasswordsOutstanding, [switch]$OneExportSendsEverything)

    Reset-HeldExportRecord
    for ($round = 1; $round -le $MaximumRounds; $round++) {
        $result = Start-JIMRunProfile -ConnectedSystemId $entraSystem.id -RunProfileName "Export" -Wait -PassThru
        Assert-ExportSuccess -ActivityId $result.activityId -Name "Entra ID Export ($Label, round $round)"
        Assert-NothingSentForHeldExports -ActivityId $result.activityId -Name "Entra ID Export ($Label, round $round)"

        # What the Export left unsent, Graph cannot show: waiting for it would spend the whole timeout on JIM, not on Graph.
        $unsent = @(Get-UnsentPendingExport -PendingExports @(Get-JIMPendingExport -ConnectedSystemId $entraSystem.id -All) `
            -InitialPasswordsOutstanding:$InitialPasswordsOutstanding)
        if ($unsent.Count -gt 0 -and $OneExportSendsEverything -and $round -eq 1) {
            throw "Entra ID Export ($Label, round $round) left $($unsent.Count) Pending Export(s) still to send: $(Get-PendingExportExample -PendingExports $unsent). One Export sends everything queued for it, each object after the objects it refers to, so a group is written with the groups the same Export creates (#3221). ActivityId: $($result.activityId)"
        }
        if ($unsent.Count -gt 0) {
            Write-Host "    Not waiting for Graph: the Export left $($unsent.Count) Pending Export(s) still to send ($(Get-PendingExportExample -PendingExports $unsent)), which Graph cannot show" -ForegroundColor DarkGray
        }
        elseif ($Expected) {
            # Not fatal here: JIM has sent everything, and Graph may not show all of it yet. The import's check is what fails.
            try { Wait-EntraState -Description "Graph to show the export ($Label, round $round)" -Check $Expected -TimeoutSeconds 120 }
            catch { Write-Host "    $($_.Exception.Message)" -ForegroundColor DarkGray }
        }

        $result = Start-JIMRunProfile -ConnectedSystemId $entraSystem.id -RunProfileName "Full Import" -Wait -PassThru
        # Graph's lists lag differently from one query to the next, so the import can still miss an object, or a value,
        # the wait above saw. The Connector declares a settling window of ten minutes (#3210), and a round's import begins
        # at most 120 seconds of waiting after that round's export, well inside it. So JIM holds what the import does not
        # show (a change, or an object it created that is not listed yet), sends nothing again and says so on an
        # execution item, which is counted here; a later round's import confirms it. No round may warn.
        # What is held is not sent again, so its window runs from the round that exported it. The waits before the third
        # round's import add up to 390 seconds at most, inside the window; only the last round's import can begin more
        # than ten minutes after a first-round export (525 seconds of waiting, and the runs between). A change still not
        # shown by then is reported, as it should be, and fails the step, which the last round always did.
        Assert-ActivitySuccess -ActivityId $result.activityId -Name "Entra ID Confirming Full Import ($Label, round $round)"
        $held = Get-ExportAwaitingConfirmationCount -ActivityId $result.activityId
        $script:ExportsAwaitingConfirmation += $held
        if (-not $InitialPasswordsOutstanding) { Save-ExportsAwaitingConfirmation -Held $held }
        $result = Start-JIMRunProfile -ConnectedSystemId $entraSystem.id -RunProfileName "Full Synchronisation" -Wait -PassThru
        Assert-ActivitySuccess -ActivityId $result.activityId -Name "Entra ID Full Synchronisation ($Label, round $round)"

        $pending = @(Get-JIMPendingExport -ConnectedSystemId $entraSystem.id -All)
        Assert-HeldExportsSurvivedSynchronisation -PendingExports $pending -Round $round -RecordOnly:$InitialPasswordsOutstanding `
            -Name "Entra ID Full Synchronisation ($Label, round $round)"
        if ($pending.Count -eq 0) { return }
        if ($OneExportSendsEverything -and $round -eq 1) {
            $unsent = @(Get-UnsentPendingExport -PendingExports $pending -InitialPasswordsOutstanding:$InitialPasswordsOutstanding)
            if ($unsent.Count -gt 0) {
                throw "Entra ID export ($Label) had $($unsent.Count) Pending Export(s) still to send after its first round: $(Get-PendingExportExample -PendingExports $unsent). The first Export sends everything, so a later round has only exports already sent to confirm (#3221)."
            }
        }
        $summary = ($pending | Select-Object -First 5 | ForEach-Object { "$($_.changeType) $($_.status)" }) -join "; "
        Write-Host "    $($pending.Count) Pending Export(s) left after round ${round}: $summary" -ForegroundColor DarkGray
        Start-Sleep -Seconds 15
    }

    $pending = @(Get-JIMPendingExport -ConnectedSystemId $entraSystem.id -All)
    $summary = ($pending | Select-Object -First 5 | ForEach-Object { "$($_.changeType) $($_.status)" }) -join "; "
    throw "Entra ID export ($Label) still had $($pending.Count) Pending Export(s) after $MaximumRounds rounds: $summary"
}

function Write-HrCsv { Write-Scenario036HrCsv -People $people -Groups $groups }

function Remove-FromGroups {
    param([Parameter(Mandatory)][string]$AccountName)
    foreach ($group in $groups) { $null = $group.Members.Remove($AccountName) }
}

# --- The run -----------------------------------------------------------------------------------------------------------

Write-TestSection "Scenario 036: Entra ID as a target"
Write-Host "Run prefix: $prefix" -ForegroundColor Gray
Write-Host "Domain:     $Domain" -ForegroundColor Gray
Write-Host ""

$script:HarnessToken = $null
$applicationObjectId = $null
$harnessKeyId = $null
$snapshotBefore = $null
$cleanupProblems = [System.Collections.Generic.List[string]]::new()

try {
    Write-TestStep "Tenant" "Registering the Connector and signing the harness in"

    $modulePath = "$PSScriptRoot/../../../src/JIM.PowerShell/JIM.psd1"
    Remove-Module JIM -Force -ErrorAction SilentlyContinue
    Import-Module $modulePath -Force -ErrorAction Stop
    Connect-JIM -Url $JIMUrl -ApiKey $ApiKey | Out-Null

    $ciToken = Get-EntraIdLabGraphToken -TenantId $tenantId -ClientId $ciClientId
    # A new certificate every run: JIM's database is new, so it holds none, and the previous run's is removed.
    $registration = Register-JIMEntraIdConnector -AccessToken $ciToken -Name $script:Scenario036ApplicationName `
        -ConnectedSystemName $script:Scenario036EntraSystemName -ResetCertificate -Confirm:$false
    if (-not $registration -or -not $registration.ConnectedSystemId) { throw "Register-JIMEntraIdConnector created no Connected System." }
    Write-Host "  OK '$($script:Scenario036ApplicationName)' set up: $(@($registration.Changes).Count) change(s), Connected System $($registration.ConnectedSystemId)" -ForegroundColor Green
    foreach ($change in @($registration.Changes)) { Write-Host "      $change" -ForegroundColor DarkGray }

    $application = @((Invoke-EntraIdConnectorLabGraph -Token $ciToken -Path "/applications?`$filter=appId eq '$($registration.ClientId)'&`$select=id").value) | Select-Object -First 1
    if (-not $application) { throw "The CI app cannot see the application $($registration.ClientId); is it still an owner?" }
    $applicationObjectId = $application.id

    $harnessCertificate = New-EntraIdConnectorLabCertificate
    $harnessKeyId = Add-EntraIdConnectorLabCredential -AccessToken $ciToken -ApplicationObjectId $applicationObjectId -Certificate $harnessCertificate
    $script:HarnessToken = Get-EntraIdConnectorLabToken -TenantId $tenantId -ClientId $registration.ClientId -Certificate $harnessCertificate
    Write-Host "  OK The harness signed in as the Connector app with its own certificate" -ForegroundColor Green

    $leftovers = Remove-EntraIdConnectorLabObject -OlderThanHours 24 -Token $script:HarnessToken
    if ($leftovers -gt 0) { Write-Host "  Deleted $leftovers object(s) earlier runs left behind" -ForegroundColor Yellow }
    $snapshotBefore = Get-EntraIdConnectorLabSnapshot -Token $script:HarnessToken
    Write-Host "  OK Snapshot of $($snapshotBefore.Count) user(s) and group(s) the run must not change" -ForegroundColor Green

    & "$PSScriptRoot/../Setup-Scenario-036.ps1" -JIMUrl $JIMUrl -ApiKey $ApiKey -ConnectedSystemId $registration.ConnectedSystemId `
        -Prefix $prefix -Domain $Domain

    $systems = @(Get-JIMConnectedSystem)
    $hrSystem = $systems | Where-Object { $_.name -eq $script:Scenario036HrSystemName }
    $entraSystem = $systems | Where-Object { $_.id -eq $registration.ConnectedSystemId }
    if (-not $hrSystem -or -not $entraSystem) { throw "The scenario's Connected Systems were not found after setup." }
    $exportRule = @(Get-JIMSyncRule) | Where-Object { $_.name -eq $script:Scenario036UserExportRuleName }
    # How a Pending Export says its source Metaverse Object is a user, the only kind of object owed an Initial Password.
    $script:UserTypePluralName = "$((Get-JIMMetaverseObjectType | Where-Object { $_.name -eq 'User' } | Select-Object -First 1).pluralName)"
    if (-not $script:UserTypePluralName) { throw "The Metaverse Object Type 'User' was not found, or has no plural name." }

    $people = @(New-Scenario036People -Prefix $prefix -Domain $Domain)
    $groups = @(New-Scenario036Groups -Prefix $prefix -People $people)
    $entraIds = @{}

    # --- 1: Provision ---
    Write-TestStep "Provision" "Provisioning $($people.Count) people and $($groups.Count) groups to Entra ID"

    Write-HrCsv
    Invoke-HrImportAndSync -Label "baseline"
    $provisioned = {
        foreach ($person in $people) { Get-PersonMismatch -Person $person -Key $person.Upn }
        foreach ($group in $groups) { Get-GroupMismatch -Group $group }
        # The confirming import lists every user and group, and a list lags a direct read.
        $listed = @(Get-EntraIdConnectorLabGraphCollection -Token $script:HarnessToken -Path "/groups?`$filter=startswith(displayName,'$prefix')&`$select=id")
        if ($listed.Count -ne $groups.Count) { "Graph lists $($listed.Count) of the run's $($groups.Count) groups" }
        $listed = @(Get-EntraIdConnectorLabGraphCollection -Token $script:HarnessToken -Path "/users?`$filter=startswith(displayName,'$prefix')&`$select=id")
        if ($listed.Count -ne $people.Count) { "Graph lists $($listed.Count) of the run's $($people.Count) users" }
    }
    Invoke-EntraExportAndConfirm -Label "provision" -Expected $provisioned -InitialPasswordsOutstanding -OneExportSendsEverything

    Wait-EntraState -Description "the people in Entra ID" -Check { foreach ($person in $people) { Get-PersonMismatch -Person $person -Key $person.Upn } }
    foreach ($person in $people) { $entraIds[$person.AccountName] = (Get-GraphObject -Path "/users/$($person.Upn)?`$select=id").id }
    Wait-EntraState -Description "the groups in Entra ID" -Check { foreach ($group in $groups) { Get-GroupMismatch -Group $group } }

    $staff = $groups | Where-Object { $_.Key -eq "Staff" }
    Add-StepResult -Name "Provision" -Passed $true -Detail "$($people.Count) users with attributes and managers; $($groups.Count) groups, Staff with $($staff.Members.Count) members, one nested, all sent by one Export; $(Get-AwaitingConfirmationDetail)"
    Write-Host "  OK Users, managers, groups and members read back from Graph" -ForegroundColor Green

    # --- 2: Initial Password ---
    Write-TestStep "InitialPassword" "Every new user's Initial Password is delivered"

    $null = Wait-EntraIdConnectorLabCondition -Description "the Initial Passwords to be delivered" -TimeoutSeconds 300 -IntervalSeconds 5 -Condition {
        @(Get-JIMPendingPasswordChange -ConnectedSystemId $entraSystem.id -Status Pending -All).Count -eq 0
    }
    $parked = @(Get-JIMPendingPasswordChange -ConnectedSystemId $entraSystem.id -Status Parked -All)
    $expired = @(Get-JIMPendingPasswordChange -ConnectedSystemId $entraSystem.id -Status Expired -All)
    Assert-Equal -Actual $parked.Count -Expected 0 -Message "Initial Passwords Entra ID refused (reasons: $(($parked | ForEach-Object { $_.targetMessage }) -join '; '))"
    Assert-Equal -Actual $expired.Count -Expected 0 -Message "Initial Passwords that expired undelivered"
    $initialPassword = Get-JIMSyncRuleInitialPassword -Id $exportRule.id
    Assert-Equal -Actual $initialPassword.parkedAccountCount -Expected 0 -Message "Accounts parked on the user export rule"
    # Graph shows no sign of which password a user holds (lastPasswordChangeDateTime is set by the create as well), so
    # the delivery is judged by JIM's queue: every Initial Password left it, none refused, none expired.

    Add-StepResult -Name "InitialPassword" -Passed $true -Detail "$($people.Count) delivered; none parked or expired"
    Write-Host "  OK Initial Passwords delivered through the password channel" -ForegroundColor Green

    # --- 3: Update ---
    Write-TestStep "Update" "A job title, a user principal name and a manager change"

    $retitled = $people[1]; $retitled.JobTitle = "Senior Analyst"
    $renamed = $people[2]; $renamed.Upn = "${prefix}renamed.03@$Domain"
    $moved = $people[3]; $moved.Manager = $people[[int]($people.Count / 2)].AccountName
    Write-HrCsv
    Invoke-HrImportAndSync -Label "update"
    $updated = { foreach ($person in @($retitled, $renamed, $moved)) { Get-PersonMismatch -Person $person -Key $entraIds[$person.AccountName] } }
    Invoke-EntraExportAndConfirm -Label "update" -Expected $updated
    Wait-EntraState -Description "the updates in Entra ID" -Check $updated

    Add-StepResult -Name "Update" -Passed $true -Detail "jobTitle, userPrincipalName and manager changed; $(Get-AwaitingConfirmationDetail)"
    Write-Host "  OK Attribute, user principal name and manager changes read back from Graph" -ForegroundColor Green

    # --- 4: Membership ---
    $engineering = $groups | Where-Object { $_.Key -eq "Engineering" }
    $leavingGroup = $people[4].AccountName
    $joiningGroup = $people[$people.Count - 1].AccountName
    Write-TestStep "Membership" "Removing $leavingGroup from, and adding $joiningGroup to, '$($engineering.DisplayName)'"

    $null = $engineering.Members.Remove($leavingGroup)
    $engineering.Members.Add($joiningGroup)
    Write-HrCsv
    Invoke-HrImportAndSync -Label "membership"
    Invoke-EntraExportAndConfirm -Label "membership" -Expected { Get-GroupMismatch -Group $engineering }
    Wait-EntraState -Description "the membership change in Entra ID" -Check { Get-GroupMismatch -Group $engineering }

    Add-StepResult -Name "Membership" -Passed $true -Detail "One member added and one removed; $(Get-AwaitingConfirmationDetail)"
    Write-Host "  OK Membership change read back from Graph" -ForegroundColor Green

    # --- 5: Leaver, Deprovisioning Action Disable ---
    $disabled = $people[5]
    Write-TestStep "LeaverDisable" "$($disabled.AccountName) leaves scope with the Deprovisioning Action Disable"

    $disabledFromDepartment = $disabled.Department
    $disabled.Department = $script:Scenario036LeaverDepartment
    Remove-FromGroups -AccountName $disabled.AccountName
    Write-HrCsv
    Invoke-HrImportAndSync -Label "leaver disable"
    $disabledCheck = {
        $user = Get-GraphObject -Path "/users/$($entraIds[$disabled.AccountName])?`$select=accountEnabled"
        if (-not $user) { "$($disabled.AccountName) was deleted, not disabled" }
        elseif ($user.accountEnabled -ne $false) { "$($disabled.AccountName) is still enabled" }
        foreach ($group in $groups) { Get-GroupMismatch -Group $group }
    }
    Invoke-EntraExportAndConfirm -Label "leaver disable" -Expected $disabledCheck
    Wait-EntraState -Description "$($disabled.AccountName) disabled" -Check $disabledCheck
    $disabledObject = @(Get-JIMConnectedSystemObject -ConnectedSystemId $entraSystem.id -All) | Where-Object { $_.externalIdValue -eq $entraIds[$disabled.AccountName] }
    Assert-Condition -Condition ($null -ne $disabledObject -and "$($disabledObject.joinType)" -eq 'NotJoined') `
        -Message "$($disabled.AccountName)'s account is kept in JIM, disconnected (join: $($disabledObject.joinType))"

    Add-StepResult -Name "LeaverDisable" -Passed $true -Detail "$($disabled.AccountName) disabled, kept and disconnected; $(Get-AwaitingConfirmationDetail)"
    Write-Host "  OK $($disabled.AccountName) disabled in Entra ID, not deleted" -ForegroundColor Green

    # --- 5b: the disabled person returns (#3356) ---
    Write-TestStep "ReturnerReEnabled" "$($disabled.AccountName) comes back, and JIM re-enables the account it disabled"

    # The scenario's rule flows accountEnabled, which would decide the enabled state and hide what is tested here, so that
    # flow is off for the return. A returning person is matched to the account they had by employee ID.
    $enabledFlow = @(Get-JIMSyncRuleMapping -SyncRuleId $exportRule.id | Where-Object { "$($_.targetConnectedSystemAttributeName)" -eq 'accountEnabled' })
    if ($enabledFlow.Count -ne 1) { throw "Expected one accountEnabled Attribute Flow on the export rule, found $($enabledFlow.Count)." }
    Set-JIMSyncRuleMapping -SyncRuleId $exportRule.id -MappingId $enabledFlow[0].id -Enabled $false | Out-Null
    $entraUserType = @(Get-JIMConnectedSystem -Id $entraSystem.id -ObjectTypes) | Where-Object { $_.name -eq 'user' }
    $returnerMatchingRule = New-JIMMatchingRule -ConnectedSystemId $entraSystem.id -ObjectTypeId $entraUserType.id -MetaverseObjectTypeId $exportRule.metaverseObjectTypeId `
        -SourceAttributeId ($entraUserType.attributes | Where-Object { $_.name -eq 'employeeId' }).id `
        -TargetMetaverseAttributeId (Get-JIMMetaverseAttribute | Where-Object { $_.name -eq 'Employee ID' }).id -PassThru

    $disabled.Department = $disabledFromDepartment
    Write-HrCsv
    Invoke-HrImportAndSync -Label "returner"
    $returnerCheck = {
        $user = Get-GraphObject -Path "/users/$($entraIds[$disabled.AccountName])?`$select=accountEnabled"
        if (-not $user) { "$($disabled.AccountName)'s account is gone" }
        elseif ($user.accountEnabled -ne $true) { "$($disabled.AccountName) is still disabled" }
    }
    Invoke-EntraExportAndConfirm -Label "returner" -Expected $returnerCheck
    Wait-EntraState -Description "$($disabled.AccountName) enabled again" -Check $returnerCheck
    $returnedObject = @(Get-JIMConnectedSystemObject -ConnectedSystemId $entraSystem.id -All) | Where-Object { $_.externalIdValue -eq $entraIds[$disabled.AccountName] }
    Assert-Condition -Condition ($null -ne $returnedObject -and "$($returnedObject.joinType)" -eq 'Joined') `
        -Message "$($disabled.AccountName) is rejoined to the account they had (join: $($returnedObject.joinType))"

    # They leave again, so the steps after this one find the people they expect, with the flow and matching as they were.
    Set-JIMSyncRuleMapping -SyncRuleId $exportRule.id -MappingId $enabledFlow[0].id -Enabled $true | Out-Null
    Remove-JIMMatchingRule -ConnectedSystemId $entraSystem.id -Id $returnerMatchingRule.id -Confirm:$false | Out-Null
    $disabled.Department = $script:Scenario036LeaverDepartment
    Write-HrCsv
    Invoke-HrImportAndSync -Label "returner leaves again"
    Invoke-EntraExportAndConfirm -Label "returner leaves again" -Expected $disabledCheck
    Wait-EntraState -Description "$($disabled.AccountName) disabled again" -Check $disabledCheck

    Add-StepResult -Name "ReturnerReEnabled" -Passed $true -Detail "$($disabled.AccountName) rejoined and re-enabled, then disabled again; $(Get-AwaitingConfirmationDetail)"
    Write-Host "  OK $($disabled.AccountName) re-enabled on return, with no flow setting accountEnabled" -ForegroundColor Green

    # --- 6: Leaver, Deprovisioning Action Delete ---
    $deleted = $people[6]
    Write-TestStep "LeaverDelete" "$($deleted.AccountName) leaves scope with the Deprovisioning Action Delete"

    Set-JIMSyncRule -Id $exportRule.id -OutboundDeprovisionAction Delete | Out-Null

    $deleted.Department = $script:Scenario036LeaverDepartment
    Remove-FromGroups -AccountName $deleted.AccountName
    Write-HrCsv
    Invoke-HrImportAndSync -Label "leaver delete"
    $deletedId = $entraIds[$deleted.AccountName]
    $deletedCheck = {
        if (Get-GraphObject -Path "/users/$deletedId`?`$select=id") { "$($deleted.AccountName) is still in Entra ID" }
        elseif (-not (Get-GraphObject -Path "/directory/deletedItems/$deletedId")) { "$($deleted.AccountName) is not in deleted items" }
        foreach ($group in $groups) { Get-GroupMismatch -Group $group }
    }
    Invoke-EntraExportAndConfirm -Label "leaver delete" -Expected $deletedCheck
    Wait-EntraState -Description "$($deleted.AccountName) deleted" -Check $deletedCheck

    Add-StepResult -Name "LeaverDelete" -Passed $true -Detail "$($deleted.AccountName) deleted, and in deleted items; $(Get-AwaitingConfirmationDetail)"
    Write-Host "  OK $($deleted.AccountName) deleted, and restorable from deleted items" -ForegroundColor Green

    # --- 7: Idempotence ---
    Write-TestStep "Idempotence" "Synchronising again with nothing changed"

    Invoke-HrImportAndSync -Label "idempotence"
    $result = Start-JIMRunProfile -ConnectedSystemId $entraSystem.id -RunProfileName "Full Import" -Wait -PassThru
    Assert-ActivitySuccess -ActivityId $result.activityId -Name "Entra ID Full Import (idempotence)"
    $result = Start-JIMRunProfile -ConnectedSystemId $entraSystem.id -RunProfileName "Full Synchronisation" -Wait -PassThru
    Assert-ActivitySuccess -ActivityId $result.activityId -Name "Entra ID Full Synchronisation (idempotence)"
    $pending = @(Get-JIMPendingExport -ConnectedSystemId $entraSystem.id -All)
    Assert-Equal -Actual $pending.Count -Expected 0 -Message "Pending Exports after synchronising with nothing changed ($(($pending | Select-Object -First 5 | ForEach-Object { "$($_.changeType) $($_.status)" }) -join '; '))"

    Add-StepResult -Name "Idempotence" -Passed $true -Detail "No Pending Exports"
    Write-Host "  OK Nothing to export when nothing changed" -ForegroundColor Green

    # --- 8: Deleted outside JIM, and restored before JIM's next run ---
    $undone = $people[[int]($people.Count / 2)]
    Write-TestStep "RestoredOutOfBand" "$($undone.AccountName) is deleted in Entra ID outside JIM, and restored before JIM's next run"

    # An administrator deletes an account JIM manages, then restores it from deleted items before JIM next imports.
    # Entra ID gives the user back under the id they had, with their group memberships, so JIM must take the account
    # back as the one it already manages: no Create, which would collide with the restored account's user principal
    # name, and nothing sent but what the restore did not bring back. The account is a department head's: a member of
    # two groups and the manager of the rest of the department.
    $undoneId = $entraIds[$undone.AccountName]
    $undoneReports = @($people | Where-Object { $_.Manager -eq $undone.AccountName -and $_.Department -ne $script:Scenario036LeaverDepartment })
    $undoneGroups = @($groups | Where-Object { $_.Members.Contains($undone.AccountName) })
    if ($undoneReports.Count -eq 0 -or $undoneGroups.Count -lt 2) { throw "$($undone.AccountName) is expected to manage someone and be a member of two groups." }

    $null = Invoke-EntraIdConnectorLabGraph -Token $script:HarnessToken -Method Delete -Path "/users/$undoneId"
    Wait-EntraState -Description "$($undone.AccountName) in deleted items" -Check {
        if (-not (Get-GraphObject -Path "/directory/deletedItems/$undoneId")) { "$($undone.AccountName) is not in deleted items yet" }
    }
    # Restoring needs User.DeleteRestore.All, which the CI app holds and the Connector app does not. The read above does
    # not promise the restore finds the deletion too, so the restore is tried again while Microsoft Graph answers 404.
    $restoreToken = Get-EntraIdLabGraphToken -TenantId $tenantId -ClientId $ciClientId
    Restore-EntraIdConnectorLabDeletedUser -Token $restoreToken -ReadToken $script:HarnessToken -Id $undoneId
    # JIM's Full Import lists every user, and a list lags a direct read: one that still left the user out would read
    # as a second deletion, so the harness waits until the list shows them too, as a schedule's interval would.
    Wait-EntraState -Description "$($undone.AccountName) restored, listed and in their groups" -Check {
        Get-PersonMismatch -Person $undone -Key $undoneId
        $listed = @(Get-EntraIdConnectorLabGraphCollection -Token $script:HarnessToken -Path "/users?`$filter=startswith(displayName,'$prefix')&`$select=id" |
            ForEach-Object { "$($_.id)" })
        if ($undoneId -notin $listed) { "Graph does not list $($undone.AccountName) yet" }
        foreach ($group in $undoneGroups) { Get-GroupMismatch -Group $group }
    }
    # Whether the restore gave the reports their manager back is Entra ID's business, recorded, not asserted: JIM puts
    # back whatever it did not.
    $managersKept = @($undoneReports | Where-Object {
        $manager = Get-GraphObject -Path "/users/$($entraIds[$_.AccountName])/manager?`$select=id"
        $manager -and "$($manager.id)" -eq $undoneId
    }).Count

    $result = Start-JIMRunProfile -ConnectedSystemId $entraSystem.id -RunProfileName "Full Import" -Wait -PassThru
    Assert-ActivitySuccess -ActivityId $result.activityId -Name "Entra ID Full Import (restored out of band)"
    $result = Start-JIMRunProfile -ConnectedSystemId $entraSystem.id -RunProfileName "Full Synchronisation" -Wait -PassThru
    Assert-ActivitySuccess -ActivityId $result.activityId -Name "Entra ID Full Synchronisation (restored out of band)"
    $staged = @(Get-JIMPendingExport -ConnectedSystemId $entraSystem.id -All)
    $creates = @($staged | Where-Object { "$($_.changeType)" -eq 'Create' })
    Assert-Equal -Actual $creates.Count -Expected 0 -Message "Creates staged after an account JIM manages was restored before its next run ($(Get-PendingExportExample -PendingExports $creates))"

    $restoredCheck = {
        Get-PersonMismatch -Person $undone -Key $undoneId
        foreach ($report in $undoneReports) { Get-PersonMismatch -Person $report -Key $entraIds[$report.AccountName] }
        foreach ($group in $undoneGroups) { Get-GroupMismatch -Group $group }
    }
    Invoke-EntraExportAndConfirm -Label "restored out of band" -Expected $restoredCheck
    Wait-EntraState -Description "$($undone.AccountName) and their reports in Entra ID" -Check $restoredCheck
    $current = Get-GraphObject -Path "/users/$($undone.Upn)?`$select=id"
    Assert-Equal -Actual "$($current.id)" -Expected "$undoneId" -Message "$($undone.AccountName)'s account is the restored one, not one JIM created"

    Add-StepResult -Name "RestoredOutOfBand" -Passed $true -Detail "Restored before JIM's next run, $($undone.AccountName) was taken back under the same id with no Create; $($staged.Count) Pending Export(s) staged; the restore gave $managersKept of $($undoneReports.Count) report(s) their manager back, JIM the rest; $(Get-AwaitingConfirmationDetail)"
    Write-Host "  OK $($undone.AccountName), restored outside JIM, is the account JIM manages, with their groups and reports" -ForegroundColor Green

    # --- 9: Deleted outside JIM ---
    $recreated = $people[0]
    Write-TestStep "DeletedOutOfBand" "$($recreated.AccountName) is deleted in Entra ID outside JIM, and JIM puts the account back"

    # The person is still in scope, so JIM puts back an account deleted outside it: the import obsoletes its Connected
    # System Object, the synchronisation stages a Create, and the export creates it again, with a new id. The person
    # heads the other department: Staff and their department's group hold them as a member, and the rest of the
    # department as manager, so JIM's Connector Space holds the old account on every one of those references, and must
    # point each of them at the new account (the kept identifier #3205 found with Entra ID as a source). The new account
    # is given an Initial Password, like any JIM creates.
    $oldId = $entraIds[$recreated.AccountName]
    $recreatedReports = @($people | Where-Object { $_.Manager -eq $recreated.AccountName -and $_.Department -ne $script:Scenario036LeaverDepartment })
    $recreatedGroups = @($groups | Where-Object { $_.Members.Contains($recreated.AccountName) })
    if ($recreatedReports.Count -eq 0 -or $recreatedGroups.Count -lt 2) { throw "$($recreated.AccountName) is expected to manage someone and be a member of two groups." }

    $null = Invoke-EntraIdConnectorLabGraph -Token $script:HarnessToken -Method Delete -Path "/users/$oldId"
    Wait-EntraState -Description "$($recreated.AccountName) gone from Entra ID's lists" -Check {
        if (Get-GraphObject -Path "/users/$oldId`?`$select=id") { "$($recreated.AccountName) is still readable" }
        $listed = @(Get-EntraIdConnectorLabGraphCollection -Token $script:HarnessToken -Path "/users?`$filter=startswith(displayName,'$prefix')&`$select=id" |
            ForEach-Object { "$($_.id)" })
        if ($oldId -in $listed) { "Graph still lists $($recreated.AccountName)" }
    }

    # The wait above reads Graph once with a query of its own, and JIM's import can still be given the account after it.
    # JIM then has nothing to put back until its next import, so it runs again until it reads the deletion.
    $deletionPasses = Wait-EntraIdConnectorLabRecreationStaged -Description $recreated.AccountName -Pass {
        param([int]$Number)
        $result = Start-JIMRunProfile -ConnectedSystemId $entraSystem.id -RunProfileName "Full Import" -Wait -PassThru
        $null = Assert-ActivitySuccess -ActivityId $result.activityId -Name "Entra ID Full Import (deleted out of band, pass $Number)"
        $deletionsRead = [int](Get-JIMActivityStats -ActivityId $result.activityId).totalCsoDeletes
        $result = Start-JIMRunProfile -ConnectedSystemId $entraSystem.id -RunProfileName "Full Synchronisation" -Wait -PassThru
        $null = Assert-ActivitySuccess -ActivityId $result.activityId -Name "Entra ID Full Synchronisation (deleted out of band, pass $Number)"
        [PSCustomObject]@{
            DeletionsRead = $deletionsRead
            Creates = @(Get-JIMPendingExport -ConnectedSystemId $entraSystem.id -All | Where-Object { "$($_.changeType)" -eq 'Create' } |
                ForEach-Object { Get-PendingExportExample -PendingExports @($_) })
        }
    }

    $recreatedCheck = {
        $user = Get-GraphObject -Path "/users/$($recreated.Upn)?`$select=id"
        if (-not $user) { "$($recreated.AccountName) is not in Entra ID" }
        elseif ("$($user.id)" -eq $oldId) { "$($recreated.AccountName)'s account is the deleted one" }
        else { Get-PersonMismatch -Person $recreated -Key $user.id }
        foreach ($report in $recreatedReports) { Get-PersonMismatch -Person $report -Key $entraIds[$report.AccountName] }
        foreach ($group in $recreatedGroups) { Get-GroupMismatch -Group $group }
    }
    # The new account's enable is held until its Initial Password is delivered, which may take a round or two; then a
    # last export sends whatever the delivery released, and must leave nothing.
    Invoke-EntraExportAndConfirm -Label "deleted out of band" -Expected $recreatedCheck -InitialPasswordsOutstanding
    $null = Wait-EntraIdConnectorLabCondition -Description "the new account's Initial Password to be delivered" -TimeoutSeconds 300 -IntervalSeconds 5 -Condition {
        @(Get-JIMPendingPasswordChange -ConnectedSystemId $entraSystem.id -Status Pending -All).Count -eq 0
    }
    $parked = @(Get-JIMPendingPasswordChange -ConnectedSystemId $entraSystem.id -Status Parked -All)
    Assert-Equal -Actual $parked.Count -Expected 0 -Message "Initial Passwords Entra ID refused (reasons: $(($parked | ForEach-Object { $_.targetMessage }) -join '; '))"
    Invoke-EntraExportAndConfirm -Label "deleted out of band, after the Initial Password" -Expected $recreatedCheck
    Wait-EntraState -Description "$($recreated.AccountName)'s new account, their reports and groups in Entra ID" -Check $recreatedCheck
    $entraIds[$recreated.AccountName] = (Get-GraphObject -Path "/users/$($recreated.Upn)?`$select=id").id

    Add-StepResult -Name "DeletedOutOfBand" -Passed $true -Detail "Deleted outside JIM, which read it in $deletionPasses Full Import(s), $($recreated.AccountName) was created again with a new id, its Initial Password delivered, back in $($recreatedGroups.Count) group(s) and manager of $($recreatedReports.Count) report(s) again; $(Get-AwaitingConfirmationDetail)"
    Write-Host "  OK $($recreated.AccountName)'s account, deleted outside JIM, was put back, and every group and report points at it" -ForegroundColor Green

    # --- 10: An export confirmed straight away by a Delta Import ---
    Write-TestStep "BackToBack" "An export confirmed by a Delta Import straight after it, as a Schedule runs them"

    # Every step above waits for Graph to show an export before the import that confirms it, and confirms with a Full
    # Import. A Schedule does neither: it runs the Export, a Delta Import and a Delta Synchronisation one after the
    # other. Entra ID is eventually consistent, and gives an application no way to read its own writes, so the Delta
    # Import can be answered from before the export, or not be told of it yet. JIM must settle by itself within a few
    # such rounds with no warning at all (#3210): the Connector declares a settling window, so a change an import does
    # not show this soon after its export is held, not reported as not confirmed and not sent again, and the object's
    # execution item says so with the outcome ExportAwaitingConfirmation. No round may warn, whether of an export not
    # confirmed or of a fall back to reading everything; the held changes are counted for the step's detail. What an
    # import held must also stay held through the Delta Synchronisation after it, and not be sent again by the next
    # round's export (see Assert-HeldExportsSurvivedSynchronisation).
    $promoted = $people[7]; $promoted.JobTitle = "Principal Analyst"
    $null = $engineering.Members.Remove($joiningGroup)
    $engineering.Members.Add($leavingGroup)
    Write-HrCsv
    Invoke-HrImportAndSync -Label "back to back"
    $backToBack = {
        Get-PersonMismatch -Person $promoted -Key $entraIds[$promoted.AccountName]
        Get-GroupMismatch -Group $engineering
    }

    $backToBackMaximum = 6
    $backToBackRounds = 0
    Reset-HeldExportRecord
    for ($round = 1; $round -le $backToBackMaximum; $round++) {
        $backToBackRounds = $round
        $result = Start-JIMRunProfile -ConnectedSystemId $entraSystem.id -RunProfileName "Export" -Wait -PassThru
        Assert-ExportSuccess -ActivityId $result.activityId -Name "Entra ID Export (back to back, round $round)"
        Assert-NothingSentForHeldExports -ActivityId $result.activityId -Name "Entra ID Export (back to back, round $round)"

        $result = Start-JIMRunProfile -ConnectedSystemId $entraSystem.id -RunProfileName "Delta Import" -Wait -PassThru
        Assert-ActivitySuccess -ActivityId $result.activityId -Name "Entra ID Confirming Delta Import (back to back, round $round)"
        $held = Get-ExportAwaitingConfirmationCount -ActivityId $result.activityId
        $script:ExportsAwaitingConfirmation += $held
        Save-ExportsAwaitingConfirmation -Held $held

        $result = Start-JIMRunProfile -ConnectedSystemId $entraSystem.id -RunProfileName "Delta Synchronisation" -Wait -PassThru
        Assert-ActivitySuccess -ActivityId $result.activityId -Name "Entra ID Delta Synchronisation (back to back, round $round)"

        $pending = @(Get-JIMPendingExport -ConnectedSystemId $entraSystem.id -All)
        Assert-HeldExportsSurvivedSynchronisation -PendingExports $pending -Round $round -Name "Entra ID Delta Synchronisation (back to back, round $round)"
        if ($pending.Count -eq 0) { break }
        $summary = ($pending | Select-Object -First 5 | ForEach-Object { "$($_.changeType) $($_.status)" }) -join "; "
        Write-Host "    $($pending.Count) Pending Export(s) left after round ${round}: $summary" -ForegroundColor DarkGray
        if ($round -eq $backToBackMaximum) {
            throw "Entra ID export (back to back) still had $($pending.Count) Pending Export(s) after $backToBackMaximum rounds with no wait: $summary"
        }
    }
    Wait-EntraState -Description "the back-to-back changes in Entra ID" -Check $backToBack

    Add-StepResult -Name "BackToBack" -Passed $true -Detail "Confirmed by Delta Imports with no wait and no warning in $backToBackRounds round(s); $(Get-AwaitingConfirmationDetail)"
    Write-Host "  OK Export, Delta Import and Delta Synchronisation run back to back settled in $backToBackRounds round(s) with no warning; $script:ExportsAwaitingConfirmation execution item(s) said an export was awaiting confirmation" -ForegroundColor Green

    # --- 11: Untouchable accounts ---
    Write-TestStep "Untouchable" "The tenant's own accounts are imported, and stay out of every rule"

    $ownIds = @($snapshotBefore.Keys | Where-Object { $_ -like 'user:*' } | ForEach-Object { $_.Substring(5) })
    $entraObjects = @(Get-JIMConnectedSystemObject -ConnectedSystemId $entraSystem.id -All)
    $ownObjects = @($entraObjects | Where-Object { $_.externalIdValue -in $ownIds })
    Assert-Condition -Condition ($ownObjects.Count -gt 0) -Message "The tenant's own users were imported ($($ownObjects.Count) of $($ownIds.Count))"
    $touched = @($ownObjects | Where-Object { "$($_.joinType)" -ne 'NotJoined' -or $_.hasPendingExport })
    Assert-Equal -Actual $touched.Count -Expected 0 -Message "The tenant's own users joined or with a Pending Export ($(($touched | ForEach-Object { $_.displayName }) -join ', '))"

    Add-StepResult -Name "Untouchable" -Passed $true -Detail "$($ownObjects.Count) of the tenant's own users imported, none joined"
    Write-Host "  OK The tenant's own accounts imported and left alone (the snapshot is compared after cleanup)" -ForegroundColor Green

    $testResults.Success = $true
}
catch {
    $testResults.Success = $false
    Write-Failure "Scenario 036 failed: $_"
}
finally {
    Write-TestStep "Cleanup" "Deleting what the run made, comparing the snapshot, removing the harness's certificate"

    if ($script:HarnessToken) {
        try {
            $removed = Remove-EntraIdConnectorLabObject -Prefix $prefix -Token $script:HarnessToken
            Write-Host "  Deleted $removed object(s) the run made" -ForegroundColor Gray
        }
        catch { $cleanupProblems.Add("Deleting the run's objects failed: $($_.Exception.Message)") }

        if ($snapshotBefore) {
            try {
                $differences = Compare-EntraIdConnectorLabSnapshot -Before $snapshotBefore -After (Get-EntraIdConnectorLabSnapshot -Token $script:HarnessToken)
                if ($differences.Count -gt 0) {
                    $cleanupProblems.Add("The run changed $($differences.Count) object(s) it did not make: $(($differences | Select-Object -First 5) -join ' | ')")
                }
                else {
                    Add-StepResult -Name "Snapshot" -Passed $true -Detail "$($snapshotBefore.Count) users and groups the run did not make are unchanged"
                    Write-Host "  OK The $($snapshotBefore.Count) users and groups the run did not make are unchanged" -ForegroundColor Green
                }
            }
            catch { $cleanupProblems.Add("Comparing the snapshot failed: $($_.Exception.Message)") }
        }
    }

    if ($applicationObjectId -and $harnessKeyId) {
        try {
            # A fresh token: the first may have expired during the run.
            $ciToken = Get-EntraIdLabGraphToken -TenantId $tenantId -ClientId $ciClientId
            Remove-EntraIdConnectorLabCredential -AccessToken $ciToken -ApplicationObjectId $applicationObjectId -KeyId $harnessKeyId
            Write-Host "  Removed the harness's certificate" -ForegroundColor Gray
        }
        catch {
            # It expires within two days, and the next run removes it; not a reason to fail the run.
            Write-Host "  Could not remove the harness's certificate (the next run will): $($_.Exception.Message)" -ForegroundColor Yellow
        }
    }

    if ($cleanupProblems.Count -gt 0) {
        $testResults.Success = $false
        foreach ($problem in $cleanupProblems) { Write-Failure $problem }
    }
    if (Get-Module JIM) { Disconnect-JIM -ErrorAction SilentlyContinue }
}

Write-TestSection "Scenario 036 $(if ($testResults.Success) { 'Complete' } else { 'Failed' })"
foreach ($stepResult in $testResults.Steps) {
    Write-Host "  [PASS] $($stepResult.Name): $($stepResult.Detail)" -ForegroundColor Green
}

return $testResults
