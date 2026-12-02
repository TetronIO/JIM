# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Populate OpenLDAP with test data for Scenario 032: Intra-type References

.DESCRIPTION
    Creates users and groups in the Source suffix (Yellowstone) whose references point at objects of their own Object
    Type, which no ordering of types can resolve within the Full Synchronisation's page loop (#2492):

    - Every user but the first has a manager, another user. User i reports to user (i - 1) / 5, so the managers form
      a tree five wide.
    - Every group has user members and up to two nested groups: group g contains groups 2g + 1 and 2g + 2, a binary
      tree.

    Every reference points at an object the directory holds later than the one referring to it: users are created
    reports first and groups parents first, and the managers and nested memberships are added once all are created.
    JIM imports in the directory's order and gives each Connected System Object a time-ordered id (#2929), and the
    Full Synchronisation pages each Object Type in id order, so every referring object is processed before the object
    it refers to and is deferred to the cross-page reference step, whatever the page size. (While ids were random,
    about half were, by chance.)

    The Target suffix (Glitterband) is left as the base image creates it, with empty ou=People and ou=Groups: JIM
    provisions everything there, so the managers and nested memberships it exports are what the scenario asserts on.

    Deterministic: the same template always produces the same directory, so a run can be timed against another.

.PARAMETER Template
    Data scale template. Nano, Micro, Small, Medium and Large are supported.

.PARAMETER Container
    The Docker container name running OpenLDAP (default: openldap-primary).

.EXAMPLE
    ./Populate-OpenLDAP-Scenario-032.ps1 -Template Medium
#>

param(
    [Parameter(Mandatory=$false)]
    [ValidateSet("Nano", "Micro", "Small", "Medium", "Large")]
    [string]$Template = "Nano",

    [Parameter(Mandatory=$false)]
    [string]$Container = "openldap-primary"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

. "$PSScriptRoot/utils/Test-Helpers.ps1"
. "$PSScriptRoot/utils/Scenario32-Helpers.ps1"

$scale = Get-Scenario32Scale -Template $Template
$directoryConfig = Get-DirectoryConfig -DirectoryType OpenLDAP -Instance Source
$ldapUri = "$($directoryConfig.LdapSearchScheme)://localhost:$($directoryConfig.LdapSearchPort)"
$peopleOU = "ou=People,dc=yellowstone,dc=local"
$groupsOU = "ou=Groups,dc=yellowstone,dc=local"

Write-TestSection "Scenario 032: Populating OpenLDAP (Source) with $Template template"
Write-Host "Users:  $($scale.Users) (each but the first with a manager)" -ForegroundColor Gray
Write-Host "Groups: $($scale.Groups) (nested two to a parent)" -ForegroundColor Gray

function Import-Ldif {
    param([string]$Content, [string]$What, [switch]$Modify)

    $ldifPath = [System.IO.Path]::GetTempFileName()
    Set-Content -Path $ldifPath -Value $Content -NoNewline
    try {
        $tool = if ($Modify) { "ldapmodify" } else { "ldapadd" }
        $result = bash -c "cat '$ldifPath' | docker exec -i $Container $tool -x -H $ldapUri -D '$($directoryConfig.BindDN)' -w '$($directoryConfig.BindPassword)' -c" 2>&1
        if ($LASTEXITCODE -ne 0 -and "$result" -notmatch "already exists|Type or value exists") {
            throw "Failed to import $What (exit code $LASTEXITCODE): $result"
        }
    }
    finally {
        Remove-Item -Path $ldifPath -Force -ErrorAction SilentlyContinue
    }
}

# Users. Created reports first (reverse index order), so every manager is created after its reports; the managers are
# added below, once every user exists.
Write-TestStep "Step 1" "Creating $($scale.Users) users"
$builder = [System.Text.StringBuilder]::new()
for ($i = $scale.Users - 1; $i -ge 0; $i--) {
    $uid = Get-Scenario32UserUid -Index $i
    $displayName = "Scenario 32 User $i"
    [void]$builder.AppendLine("dn: uid=$uid,$peopleOU")
    # jimPerson carries jimEmployeeEndDate, which Setup-Scenario-008.ps1's user import rule is scoped on.
    [void]$builder.AppendLine("objectClass: jimPerson")
    [void]$builder.AppendLine("uid: $uid")
    [void]$builder.AppendLine("cn: $displayName")
    [void]$builder.AppendLine("sn: User$i")
    [void]$builder.AppendLine("givenName: Scenario32")
    [void]$builder.AppendLine("displayName: $displayName")
    [void]$builder.AppendLine("mail: $uid@yellowstone.local")
    [void]$builder.AppendLine("title: Engineer")
    [void]$builder.AppendLine("departmentNumber: Engineering")
    [void]$builder.AppendLine("o: Panoply")
    [void]$builder.AppendLine("employeeNumber: S32-$i")
    [void]$builder.AppendLine("employeeType: Active")
    [void]$builder.AppendLine("jimEmployeeEndDate: 20991231235959Z")
    [void]$builder.AppendLine("userPassword: Test@123!")
    [void]$builder.AppendLine("")
}
Import-Ldif -Content $builder.ToString() -What "users"
Write-Host "  Created $($scale.Users) users" -ForegroundColor Green

Write-TestStep "Step 2" "Giving every user but the first a manager"
[void]$builder.Clear()
for ($i = 1; $i -lt $scale.Users; $i++) {
    $managerUid = Get-Scenario32UserUid -Index (Get-Scenario32ManagerIndex -Index $i)
    [void]$builder.AppendLine("dn: uid=$(Get-Scenario32UserUid -Index $i),$peopleOU")
    [void]$builder.AppendLine("changetype: modify")
    [void]$builder.AppendLine("add: manager")
    [void]$builder.AppendLine("manager: uid=$managerUid,$peopleOU")
    [void]$builder.AppendLine("")
}
Import-Ldif -Content $builder.ToString() -What "managers" -Modify
Write-Host "  Gave $($scale.Users - 1) users a manager" -ForegroundColor Green

# Groups. Created parents first (index order), so every nested group is created after the group containing it; the
# nested memberships are added below, once every group exists.
Write-TestStep "Step 3" "Creating $($scale.Groups) groups"
[void]$builder.Clear()
for ($g = 0; $g -lt $scale.Groups; $g++) {
    $name = Get-Scenario32GroupName -Index $g
    [void]$builder.AppendLine("dn: cn=$name,$groupsOU")
    [void]$builder.AppendLine("objectClass: jimGroup")
    [void]$builder.AppendLine("cn: $name")
    [void]$builder.AppendLine("description: Scenario 032 group $g")
    [void]$builder.AppendLine("mail: $($name.ToLower())@yellowstone.local")
    [void]$builder.AppendLine("jimGroupType: Security")
    [void]$builder.AppendLine("jimGroupManagementType: Managed")
    [void]$builder.AppendLine("jimGroupStatus: Active")
    foreach ($userIndex in Get-Scenario32GroupUserMemberIndexes -Index $g -UserCount $scale.Users -MembersPerGroup $scale.UsersPerGroup) {
        [void]$builder.AppendLine("member: uid=$(Get-Scenario32UserUid -Index $userIndex),$peopleOU")
    }
    [void]$builder.AppendLine("")
}
Import-Ldif -Content $builder.ToString() -What "groups"
Write-Host "  Created $($scale.Groups) groups" -ForegroundColor Green

Write-TestStep "Step 4" "Nesting the groups"
[void]$builder.Clear()
$nestedCount = 0
for ($g = 0; $g -lt $scale.Groups; $g++) {
    $children = @(Get-Scenario32NestedGroupIndexes -Index $g -GroupCount $scale.Groups)
    if ($children.Count -eq 0) { continue }
    [void]$builder.AppendLine("dn: cn=$(Get-Scenario32GroupName -Index $g),$groupsOU")
    [void]$builder.AppendLine("changetype: modify")
    [void]$builder.AppendLine("add: member")
    foreach ($childIndex in $children) {
        [void]$builder.AppendLine("member: cn=$(Get-Scenario32GroupName -Index $childIndex),$groupsOU")
        $nestedCount++
    }
    [void]$builder.AppendLine("")
}
Import-Ldif -Content $builder.ToString() -What "nested groups" -Modify
Write-Host "  Added $nestedCount nested group memberships" -ForegroundColor Green

Write-TestSection "Scenario 032 OpenLDAP Population Complete"
