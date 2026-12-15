# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    The names and seed data Scenario 038 (hybrid and Source of Authority, #3029) shares between its Setup and scenario
    scripts.

.DESCRIPTION
    The harness creates every user and group in the lab's hybrid forest, through LDAP, in an organisational unit of the
    run's own under the one Entra Cloud Sync synchronises. Cloud Sync copies them into the hybrid test tenant, and JIM
    reads them from there through the Microsoft Entra ID Connector. Nothing is written to Entra ID directly except the
    Source of Authority switches, which Entra ID alone holds.

    Every object carries the run's prefix (jimit-<run id>-, Get-EntraIdConnectorLabRunPrefix) in its display name, so
    the inbound Synchronisation Rules can scope on it and the snapshot tells what a run made from everything else.
    Active Directory caps sAMAccountName at 20 characters, which a GitHub run prefix alone nearly fills, so account names
    are built from a shorter tag of the run id (Get-Scenario038AccountTag).

    The seed is small and shaped by what it proves:

      p01        stays synchronised from Active Directory throughout. An export rule naming it writes its job title,
                 which Entra ID refuses.
      p02        has its Source of Authority switched to Entra ID, and back, each while the Connected System is not
                 tracking switches, as it is not by default: what JIM reads for it then is recorded. While Entra ID
                 manages it, the export rule scoped to cloud-managed users writes its department.
      p03        a member of both groups.
      p04        has its Source of Authority switched to Entra ID while the Connected System is tracking switches,
                 and stays there: the Delta Import that follows must read every object, and say why.
      Staff      a security group of p01, p02 and p03, synchronised throughout.
      Switched   a security group of p03, whose Source of Authority is switched to Entra ID, and back, with p02. While
                 Entra ID manages it, the export rule scoped to cloud-managed groups writes its description.

    Dot-source after utils/EntraIdConnectorLab-Helpers.ps1.
#>

$script:Scenario038EntraSystemName = "Entra ID (Scenario 038)"
# The permanent app registration in the hybrid test tenant, made once by its administrator with
# Register-JIMEntraIdConnector -TrackSourceOfAuthority (test/integration/ad-lab/README.md, The hybrid forest).
$script:Scenario038ApplicationName = "JIM Entra ID Connector (CI)"

$script:Scenario038UserImportRuleName = "Entra ID Users Import (Entra ID -> MV)"
$script:Scenario038GroupImportRuleName = "Entra ID Groups Import (Entra ID -> MV)"
$script:Scenario038UserExportRuleName = "Entra ID Users Export (MV -> Entra ID)"
$script:Scenario038CloudUserExportRuleName = "Entra ID Cloud-Managed Users Export (MV -> Entra ID)"
$script:Scenario038CloudGroupExportRuleName = "Entra ID Cloud-Managed Groups Export (MV -> Entra ID)"

# The job title the export rule writes to p01, which Entra ID must refuse because Active Directory owns it.
$script:Scenario038ExportedJobTitle = "Written by JIM integration Scenario 038"

# The Metaverse Attribute the inbound rules flow sourceOfAuthority into, and the value the cloud-managed export rules
# scope on, as docs/connectors/jim-graph-connector.md tells an administrator to configure it.
$script:Scenario038AuthorityAttributeName = "Source of Authority"
$script:Scenario038CloudAuthority = "cloud"
# What those rules write to a user and to a group Entra ID manages.
$script:Scenario038CloudDepartment = "Managed by JIM integration Scenario 038"
$script:Scenario038CloudDescription = "Managed by JIM integration Scenario 038"

# The Connected System setting that has the Connector ask Microsoft Graph which objects are switched.
$script:Scenario038TrackingSettingName = "Track Source of Authority Changes"

# The tenant's directory synchronisation settings, which hold the block below. Microsoft documents the feature on the
# beta endpoint only.
$script:Scenario038SynchronisationPath = 'https://graph.microsoft.com/beta/directory/onPremisesSynchronization'
# It stops a synchronisation client taking over an object Entra ID manages, and Microsoft's procedure for a switch back
# is to turn it off, switch, and turn it on again once the client has the object:
# https://learn.microsoft.com/entra/identity/hybrid/how-to-user-source-of-authority-configure#roll-back-soa-update
# That page says it blocks a switch back by default. The lab's tenant, new and never changed, was found with it off on
# every run (2026-12-13 onwards), and switched back without it being touched. So a run changes it only where it finds
# it on, and records what Graph returned for it (Get-Scenario038TakeoverBlockReading).
$script:Scenario038TakeoverBlockFeature = 'blockCloudObjectTakeoverThroughHardMatchEnabled'

function Test-Scenario038TakeoverBlocked {
    <#
    .SYNOPSIS
        Whether the tenant blocks a synchronisation client taking over a cloud-managed object, from its directory
        synchronisation settings as Graph returns them. False when the feature is off, left out, or nothing was read:
        the scenario turns the block off, and on again, only where it found it on.
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [AllowNull()][object]$Synchronisation
    )

    $features = Get-EntraIdConnectorLabValue -Object $Synchronisation -Name 'features'
    return [bool](Get-EntraIdConnectorLabValue -Object $features -Name $script:Scenario038TakeoverBlockFeature)
}

function Get-Scenario038TakeoverBlockReading {
    <#
    .SYNOPSIS
        What Graph returned for the tenant's takeover block: 'true', 'false', or 'not returned' when the feature, the
        features or the settings themselves were left out. Test-Scenario038TakeoverBlocked reads all but 'true' as off;
        this tells them apart for the run's record.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [AllowNull()][object]$Synchronisation
    )

    $features = Get-EntraIdConnectorLabValue -Object $Synchronisation -Name 'features'
    $value = Get-EntraIdConnectorLabValue -Object $features -Name $script:Scenario038TakeoverBlockFeature
    if ($null -eq $value) { return 'not returned' }
    return "$([bool]$value)".ToLowerInvariant()
}

function Get-Scenario038TakeoverBlockBody {
    <#
    .SYNOPSIS
        The body that turns the tenant's takeover block on or off, and changes no other synchronisation feature.
    #>
    [CmdletBinding()]
    [OutputType([hashtable])]
    param(
        [Parameter(Mandatory)][bool]$Enabled
    )

    return @{ features = @{ $script:Scenario038TakeoverBlockFeature = $Enabled } }
}

function Get-Scenario038AccountTag {
    <#
    .SYNOPSIS
        A short tag of the run, for names Active Directory limits: "j" and the last ten characters of the run id.

    .DESCRIPTION
        sAMAccountName holds at most 20 characters. The tag is at most 11, leaving room for a hyphen and a name of up
        to eight (p01, staff, switched). The run id's last characters vary most between runs (GitHub's run ids rise by
        one, and the attempt is last), so two runs' tags differ.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][string]$Prefix
    )

    Assert-EntraIdConnectorLabRunPrefix -Prefix $Prefix
    $runId = $Prefix.Substring($script:EntraIdConnectorLabPrefixRoot.Length).TrimEnd('-')
    $tail = if ($runId.Length -gt 10) { $runId.Substring($runId.Length - 10) } else { $runId }
    return "j$tail"
}

function Get-Scenario038SamAccountName {
    <#
    .SYNOPSIS
        An object's sAMAccountName: the run's tag, a hyphen, and the object's short name. At most 20 characters.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][string]$Prefix,
        [Parameter(Mandatory)][ValidatePattern('^[a-z0-9]{1,8}$')][string]$Name
    )

    $samAccountName = "$(Get-Scenario038AccountTag -Prefix $Prefix)-$Name"
    if ($samAccountName.Length -gt 20) { throw "'$samAccountName' is longer than the 20 characters Active Directory allows." }
    return $samAccountName
}

function Get-Scenario038RunOuDn {
    <#
    .SYNOPSIS
        The run's own organisational unit, under the one Cloud Sync synchronises: OU=<prefix without its hyphen>.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][string]$Prefix,
        [Parameter(Mandatory)][string]$SyncOuDn
    )

    Assert-EntraIdConnectorLabRunPrefix -Prefix $Prefix
    return "OU=$($Prefix.TrimEnd('-')),$SyncOuDn"
}

function New-Scenario038People {
    <#
    .SYNOPSIS
        The scenario's four people, as the harness creates them in Active Directory and JIM is expected to project them.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Prefix,
        [Parameter(Mandatory)][string]$RunOuDn
    )

    $roles = @('Stays synchronised', 'Switched and back', 'Member of both', 'Switched while tracked')
    $people = @()
    for ($number = 1; $number -le $roles.Count; $number++) {
        $displayName = "{0}Person {1:D2}" -f $Prefix, $number
        $people += [PSCustomObject]@{
            Key            = "p{0:D2}" -f $number
            DisplayName    = $displayName
            SamAccountName = Get-Scenario038SamAccountName -Prefix $Prefix -Name ("p{0:D2}" -f $number)
            GivenName      = "Person"
            Surname        = "Hybrid{0:D2}" -f $number
            Dn             = "CN=$displayName,$RunOuDn"
            Role           = $roles[$number - 1]
        }
    }
    return $people
}

function New-Scenario038Groups {
    <#
    .SYNOPSIS
        The scenario's two groups, each listing its members by person key.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Prefix,
        [Parameter(Mandatory)][string]$RunOuDn
    )

    return @(
        foreach ($group in @(@{ Key = 'staff'; Name = 'Staff'; Members = @('p01', 'p02', 'p03') },
                             @{ Key = 'switched'; Name = 'Switched'; Members = @('p03') })) {
            $displayName = "$Prefix$($group.Name)"
            [PSCustomObject]@{
                Key            = $group.Key
                DisplayName    = $displayName
                SamAccountName = Get-Scenario038SamAccountName -Prefix $Prefix -Name $group.Key
                Dn             = "CN=$displayName,$RunOuDn"
                Members        = $group.Members
            }
        })
}

function Get-Scenario038ChangeLdif {
    <#
    .SYNOPSIS
        The LDIF that changes one attribute, description, on each object in Active Directory.

    .DESCRIPTION
        Cloud Sync reads changes. An object switched back to Active Directory has not changed there, so the scenario
        changes it, to give Cloud Sync a reason to visit it and take it over again.

        The names and the description are the harness's own and plain ASCII, which LDIF carries as written; anything
        else is refused rather than encoded.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][string[]]$Dn,
        [Parameter(Mandatory)][string]$Description
    )

    $plain = '^[\x21-\x39\x3B\x3D-\x7E]([\x20-\x7E]*[\x21-\x7E])?$'
    foreach ($value in @($Dn) + $Description) {
        if ($value -notmatch $plain) { throw "'$value' is not plain ASCII that LDIF carries as written." }
    }

    $lines = foreach ($name in $Dn) {
        "dn: $name"
        'changetype: modify'
        'replace: description'
        "description: $Description"
        '-'
        ''
    }
    return $lines -join "`n"
}
