# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

<#
.SYNOPSIS
    Common test helper functions for integration testing

.DESCRIPTION
    Provides assertion functions, logging helpers, and common utilities
    used across integration test scenarios
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# Lane-aware names, ports and Compose arguments (#636). A serial run resolves every one of them to the
# names the harness has always used.
. (Join-Path $PSScriptRoot 'IntegrationLane.ps1')

function Assert-Condition {
    <#
    .SYNOPSIS
        Assert a condition is true, fail with message if false
    #>
    param(
        [Parameter(Mandatory=$true)]
        [bool]$Condition,

        [Parameter(Mandatory=$true)]
        [string]$Message
    )

    if (-not $Condition) {
        Write-Host "✗ FAILED: $Message" -ForegroundColor Red
        throw "Assertion failed: $Message"
    }

    Write-Host "✓ PASSED: $Message" -ForegroundColor Green
}

function Assert-Equal {
    <#
    .SYNOPSIS
        Assert two values are equal
    #>
    param(
        [Parameter(Mandatory=$true)]
        $Expected,

        [Parameter(Mandatory=$true)]
        $Actual,

        [Parameter(Mandatory=$true)]
        [string]$Message
    )

    if ($Expected -ne $Actual) {
        Write-Host "✗ FAILED: $Message" -ForegroundColor Red
        Write-Host "  Expected: $Expected" -ForegroundColor Yellow
        Write-Host "  Actual:   $Actual" -ForegroundColor Yellow
        throw "Assertion failed: $Message (Expected: $Expected, Actual: $Actual)"
    }

    Write-Host "✓ PASSED: $Message" -ForegroundColor Green
}

function Assert-NotNull {
    <#
    .SYNOPSIS
        Assert a value is not null
    #>
    param(
        [Parameter(Mandatory=$true)]
        [AllowNull()]
        $Value,

        [Parameter(Mandatory=$true)]
        [string]$Message
    )

    if ($null -eq $Value) {
        Write-Host "✗ FAILED: $Message (Value was null)" -ForegroundColor Red
        throw "Assertion failed: $Message (Value was null)"
    }

    Write-Host "✓ PASSED: $Message" -ForegroundColor Green
}

function Write-Failure {
    <#
    .SYNOPSIS
        Write a failure message in red
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$Message
    )
    Write-Host "✗ $Message" -ForegroundColor Red
}

function Write-TestSection {
    <#
    .SYNOPSIS
        Write a test section header
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$Title
    )

    Write-Host ""
    Write-Host "===========================================" -ForegroundColor Cyan
    Write-Host " $Title" -ForegroundColor Cyan
    Write-Host "===========================================" -ForegroundColor Cyan
    Write-Host ""
}

function Write-TestStep {
    <#
    .SYNOPSIS
        Write a test step header
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$Step,

        [Parameter(Mandatory=$true)]
        [string]$Description
    )

    Write-Host "`n[$Step] $Description" -ForegroundColor Yellow
}

function Wait-ForCondition {
    <#
    .SYNOPSIS
        Wait for a condition to become true with timeout
    #>
    param(
        [Parameter(Mandatory=$true)]
        [ScriptBlock]$Condition,

        [Parameter(Mandatory=$false)]
        [int]$TimeoutSeconds = 300,

        [Parameter(Mandatory=$false)]
        [int]$IntervalSeconds = 5,

        [Parameter(Mandatory=$true)]
        [string]$Description
    )

    $elapsed = 0
    Write-Host "Waiting for: $Description (timeout: ${TimeoutSeconds}s)" -ForegroundColor Gray

    while ($elapsed -lt $TimeoutSeconds) {
        try {
            $result = & $Condition
            if ($result) {
                Write-Host "✓ Condition met after ${elapsed}s" -ForegroundColor Green
                return $true
            }
        }
        catch {
            # Condition check failed, continue waiting
            Write-Verbose "Condition check error: $_"
        }

        Start-Sleep -Seconds $IntervalSeconds
        $elapsed += $IntervalSeconds

        if ($elapsed % 30 -eq 0) {
            Write-Host "  Still waiting... (${elapsed}s elapsed)" -ForegroundColor Gray
        }
    }

    Write-Host "✗ Timeout waiting for: $Description" -ForegroundColor Red
    return $false
}

function Get-TemplateScale {
    <#
    .SYNOPSIS
        Get the object counts for a template size
    #>
    param(
        [Parameter(Mandatory=$true)]
        [ValidateSet("Nano", "Micro", "Small", "Medium", "MediumLarge", "Large", "Scale100k50Groups", "Scale200k55Groups", "Scale500k65Groups", "Scale750k70Groups", "Scale1m80Groups", "Scale100k5kGroups", "Scale200k10kGroups", "Scale500k25kGroups", "Scale750k40kGroups", "Scale1m60kGroups")]
        [string]$Template
    )

    $scales = @{
        Nano = @{
            Users = 3
            Groups = 1
            AvgMemberships = 1
        }
        Micro = @{
            Users = 10
            Groups = 3
            AvgMemberships = 3
        }
        Small = @{
            Users = 100
            Groups = 20
            AvgMemberships = 5
        }
        Medium = @{
            Users = 1000
            Groups = 100
            AvgMemberships = 8
        }
        MediumLarge = @{
            Users = 5000
            Groups = 250
            AvgMemberships = 9
        }
        Large = @{
            Users = 10000
            Groups = 500
            AvgMemberships = 10
        }
        # Scale templates: Capped group counts to keep total memberships manageable.
        # samba-tool holds an LDB write lock per call, making millions of membership
        # writes impractical. Fewer groups with higher avg memberships gives better
        # coverage without the population time explosion.
        Scale100k50Groups = @{
            Users = 100000
            Groups = 50
            AvgMemberships = 12
        }
        Scale200k55Groups = @{
            Users = 200000
            Groups = 55
            AvgMemberships = 12
        }
        Scale500k65Groups = @{
            Users = 500000
            Groups = 65
            AvgMemberships = 13
        }
        Scale750k70Groups = @{
            Users = 750000
            Groups = 70
            AvgMemberships = 14
        }
        Scale1m80Groups = @{
            Users = 1000000
            Groups = 80
            AvgMemberships = 15
        }
        # Scale100k5kGroups: realistic long-tail group shape for Scenario 008 only.
        # Group counts and per-user membership average are driven by the per-category
        # logic in Test-GroupHelpers.ps1 (Get-Scenario8GroupScale). Values below are
        # informational and are used by Generate-TestCSV / CSV cache keying only;
        # the Samba populator must reject this template before it gets here.
        Scale100k5kGroups = @{
            Users = 100000
            Groups = 5027
            AvgMemberships = 9
        }
        # Higher-tier long-tail templates. Same Scenario 008 + OpenLDAP-only constraint
        # as Scale100k5kGroups: category counts grow sub-linearly for org-structure
        # categories (Divisions, Locations, Departments) and roughly linearly for the
        # ad-hoc tail (Projects, DistributionLists). The AvgMemberships values below
        # are informational; the populator emits the real distribution via
        # Get-LongTailGroupSize.
        Scale200k10kGroups = @{
            Users = 200000
            Groups = 9984
            AvgMemberships = 8
        }
        Scale500k25kGroups = @{
            Users = 500000
            Groups = 24997
            AvgMemberships = 10
        }
        Scale750k40kGroups = @{
            Users = 750000
            Groups = 40011
            AvgMemberships = 11
        }
        Scale1m60kGroups = @{
            Users = 1000000
            Groups = 60073
            AvgMemberships = 13
        }
    }

    return $scales[$Template]
}

function Get-ActiveDirectoryLabSetting {
    <#
    .SYNOPSIS
        Read one of the JIM_AD_LAB_* environment variables the Active Directory lab is configured by.

    .DESCRIPTION
        Returns the variable's value, or -Default when it is unset or blank. With no -Default the
        variable is required, and the error names it (and never its value: several of these are
        passwords). A function rather than an inline read so a test can set and clear the variable.

    .PARAMETER Name
        The full environment variable name, for example JIM_AD_LAB_PRIMARY_ADDRESS.

    .PARAMETER Default
        The value to use when the variable is not set. Leave it off to make the variable required.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory=$true)]
        [string]$Name,

        [Parameter(Mandatory=$false)]
        [AllowNull()]
        [AllowEmptyString()]
        [string]$Default
    )

    $value = [System.Environment]::GetEnvironmentVariable($Name)
    if (-not [string]::IsNullOrWhiteSpace($value)) {
        return $value
    }
    if ($PSBoundParameters.ContainsKey('Default')) {
        return $Default
    }

    throw "The Active Directory lab needs the environment variable $Name to be set, and it is not. See test/integration/ad-lab/README.md."
}

function Get-ActiveDirectoryLabFederationConfig {
    <#
    .SYNOPSIS
        The configuration of the lab's AD FS server, adfs-primary, which JIM signs in through in the AD FS scenarios.

    .DESCRIPTION
        adfs-primary is a member server of dc-primary's forest (test/integration/ad-lab/README.md, The AD FS server). It
        is reached by its service name, adfs.panoply.local, the name its HTTPS certificate carries and the one its
        endpoints are published on, so Host is that name and not the server's own (adfs1.panoply.local).

        DirectoryType is ActiveDirectoryFederation: it is not a directory, and no directory function accepts it.
        Save-ActiveDirectoryCertificate does, to read its certificate off the wire on 443.

        Read from JIM_AD_LAB_ADFS_PRIMARY_ADDRESS (required), JIM_AD_LAB_ADFS_PRIMARY_HOST (default
        adfs.panoply.local) and JIM_AD_LAB_ADFS_PRIMARY_VM (default adfs-primary; the monthly rebuild points it at the
        candidate). Authority is what JIM_SSO_AUTHORITY is set to. Issuer is the discovery document's issuer, which
        AD FS also puts in its ID tokens: the authority itself. AccessTokenIssuer is what it puts in access tokens
        instead (its access_token_issuer): the federation service identifier, plain HTTP whatever its endpoints are.

    .OUTPUTS
        A hashtable.
    #>
    [CmdletBinding()]
    [OutputType([hashtable])]
    param()

    $serviceName = Get-ActiveDirectoryLabSetting -Name 'JIM_AD_LAB_ADFS_PRIMARY_HOST' -Default 'adfs.panoply.local'
    return @{
        DirectoryType      = 'ActiveDirectoryFederation'
        Instance           = 'AdfsPrimary'
        ContainerName      = $null
        Host               = $serviceName
        Address            = Get-ActiveDirectoryLabSetting -Name 'JIM_AD_LAB_ADFS_PRIMARY_ADDRESS'
        VmName             = Get-ActiveDirectoryLabSetting -Name 'JIM_AD_LAB_ADFS_PRIMARY_VM' -Default 'adfs-primary'
        Port               = 443
        Authority          = "https://$serviceName/adfs"
        DiscoveryPath      = '/adfs/.well-known/openid-configuration'
        Issuer             = "https://$serviceName/adfs"
        AccessTokenIssuer  = "http://$serviceName/adfs/services/trust"
        CheckpointBaseline = 'baseline'
    }
}

function Get-ActiveDirectoryLabExchangeConfig {
    <#
    .SYNOPSIS
        The configuration of one of the lab's Exchange servers: exchange-primary in PANOPLY or exchange-source in
        RESURGAM, which the Exchange recipient scenarios provision through (#2021).

    .DESCRIPTION
        Each is an Exchange Server SE Mailbox server joined to its domain controller's forest, and a pair with it: the
        domain controller (DomainControllerInstance) is reverted first, each to its own baseline
        (test/integration/ad-lab/README.md, The Exchange servers). JIM reaches it by its own name over Kerberos HTTP, so
        Host is the server's name, which the Connected System's Exchange server setting takes as it is.

        The databases and the contacts OU are the ones the server's build makes, the same in every forest:
        DistributionDatabase (MDB01) is the one Exchange places new mailboxes in, and ExcludedDatabase (MDB02) is
        excluded from automatic distribution, so a mailbox only lands there when JIM names it.

        DirectoryType is ActiveDirectoryExchange: it is not a directory, and no directory function accepts it.

        Read from JIM_AD_LAB_EXCHANGE_<PRIMARY|SOURCE>_ADDRESS (required), _HOST (default ex1.<forest>.local) and _VM
        (default exchange-primary or exchange-source; the monthly rebuild points it at the candidate).

    .PARAMETER Instance
        ExchangePrimary or ExchangeSource.

    .OUTPUTS
        A hashtable.
    #>
    [CmdletBinding()]
    [OutputType([hashtable])]
    param(
        [Parameter(Mandatory=$true)]
        [ValidateSet('ExchangePrimary', 'ExchangeSource')]
        [string]$Instance
    )

    $key, $domain, $domainController = if ($Instance -eq 'ExchangePrimary') { 'PRIMARY', 'panoply', 'Primary' } else { 'SOURCE', 'resurgam', 'Source' }
    $domainDn = "DC=$domain,DC=local"
    return @{
        DirectoryType            = 'ActiveDirectoryExchange'
        Instance                 = $Instance
        ContainerName            = $null
        Host                     = Get-ActiveDirectoryLabSetting -Name "JIM_AD_LAB_EXCHANGE_${key}_HOST" -Default "ex1.$domain.local"
        Address                  = Get-ActiveDirectoryLabSetting -Name "JIM_AD_LAB_EXCHANGE_${key}_ADDRESS"
        VmName                   = Get-ActiveDirectoryLabVmName -Instance $Instance
        DomainControllerInstance = $domainController
        DistributionDatabase     = 'MDB01'
        ExcludedDatabase         = 'MDB02'
        ContactOuDn              = "OU=GALSync,OU=Corp,$domainDn"
        CheckpointBaseline       = 'baseline'
    }
}

function Get-ActiveDirectoryLabVmName {
    <#
    .SYNOPSIS
        The VM name of a lab machine, from JIM_AD_LAB_<INSTANCE>_VM or its default, needing nothing else.

    .DESCRIPTION
        A scenario's configs need each machine's address too. Stopping a machine a scenario does not use
        (Get-ActiveDirectoryLabPowerPlan) needs only its name, so it is read here on its own: a lab without an Exchange
        server's address configured can still have that server stopped.

    .PARAMETER Instance
        Primary, Source, Target, Hybrid, AdfsPrimary, ExchangePrimary or ExchangeSource.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory=$true)]
        [ValidateSet('Primary', 'Source', 'Target', 'Hybrid', 'AdfsPrimary', 'ExchangePrimary', 'ExchangeSource')]
        [string]$Instance
    )

    $key, $default = switch ($Instance) {
        'Primary' { 'PRIMARY', 'dc-primary' }
        'Source' { 'SOURCE', 'dc-source' }
        'Target' { 'TARGET', 'dc-target' }
        'Hybrid' { 'HYBRID', 'dc-hybrid' }
        'AdfsPrimary' { 'ADFS_PRIMARY', 'adfs-primary' }
        'ExchangePrimary' { 'EXCHANGE_PRIMARY', 'exchange-primary' }
        'ExchangeSource' { 'EXCHANGE_SOURCE', 'exchange-source' }
    }
    return Get-ActiveDirectoryLabSetting -Name "JIM_AD_LAB_${key}_VM" -Default $default
}

function Test-TemplateSpansSyncPages {
    <#
    .SYNOPSIS
        Whether a template's users span more than one synchronisation page.

    .DESCRIPTION
        The worker synchronises in pages (the Sync.PageSize service setting, 500 by default) and clears its
        change tracker between them. A template whose users all fit in one page never crosses a page boundary,
        so the code that runs between pages (tracker clear, cross-page reference fix-up, re-attaching
        bulk-created rows) goes unexercised. A pass at such a template is not a sign-off for synchronisation
        or worker write-path changes: Scenario 023 passed at Micro and failed at Pre-Release's Medium on
        exactly that path.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$Template,

        [int]$SyncPageSize = 500
    )

    return (Get-TemplateScale -Template $Template).Users -gt $SyncPageSize
}

function Get-DirectoryConfig {
    <#
    .SYNOPSIS
        Get directory-specific configuration for integration tests

    .DESCRIPTION
        Returns a hashtable with all directory-specific values needed by setup scripts,
        scenario scripts, and LDAP helper functions. This abstraction allows the same
        test scenarios to run against Samba AD, OpenLDAP, 389 Directory Server or a real Active
        Directory domain controller by varying only the directory-specific details. Every config carries a DirectoryType key naming the family
        it describes (the same value as the parameter), so a caller holding only the config can
        branch on it; Test-IsRfcDirectory is the usual question asked of it.

        Every returned config carries two identities: BindDN/BindPassword is the directory
        administrator (used to populate data and assert against the directory directly, e.g.
        ldapmodify/ldapsearch, snapshot verification, the compose healthcheck), and
        JimBindDN/JimBindPassword is the identity JIM's Connected System binds as. They differ on
        both directory types: JIM binds as a delegated service account, never the administrator.
        On OpenLDAP that is cn=svc-jim, granted access through membership of that suffix's
        cn=jim,ou=Services,<suffix> group (see test/integration/docker/openldap/acl/). On Samba AD
        it is CN=svc-jim,OU=Services,<domain DN>, granted access through membership of the
        CN=JIM Connectors,OU=Services,<domain DN> group; the access control entries live in
        test/integration/docker/samba-ad-prebuilt/delegation/jim-ad-delegation.acl.

        A third identity, MultiPartitionJimBindDN/MultiPartitionJimBindPassword, is what a
        Connected System that imports MORE THAN ONE partition from the same server binds as
        (Scenario 009 is the only current example: one Connected System scoped across both the
        Yellowstone and Glitterband suffixes). On OpenLDAP this is cn=svc-jim-partitions, a member
        of every suffix's cn=jim group rather than just one, so a single bind can read/write both
        partitions; a single-partition Connected System keeps using JimBindDN and is unaffected.
        On Samba AD these two fields equal JimBindDN/JimBindPassword (single partition per
        instance today), so callers can always read MultiPartitionJimBindDN/Password without
        branching on directory type.

        ActiveDirectory is the real thing: Windows Server domain controllers running as Hyper-V virtual
        machines (test/integration/ad-lab/), reached over LDAPS from the harness. It returns the SambaAD
        instance's config (same tree, same attributes, same Connected System names) with these
        differences: ContainerName is $null (there is no container, so the LDAP client tools run in the
        shared jim-ldap-toolbox container; see Invoke-LdapTool), Host is the domain controller's FQDN,
        Address its IP, VmName the Hyper-V virtual machine, Port and LdapSearchPort are 636 over
        ldaps (Windows Server enforces LDAP signing, so plain LDAP is refused), the two passwords come
        from the environment (JIM_AD_LAB_ADMIN_PASSWORD and JIM_AD_LAB_JIM_PASSWORD, the same in all
        three forests), the compose profile is ad-lab, and CheckpointBaseline names the Hyper-V
        checkpoint a run reverts to. Each instance's address is required
        (JIM_AD_LAB_<PRIMARY|SOURCE|TARGET>_ADDRESS); its host name and VM name default to the
        topology (dc1.panoply.local and dc-primary, and so on) and can be overridden
        (..._HOST, ..._VM). A missing required variable throws, naming it.

    .PARAMETER DirectoryType
        Which directory type to configure for (SambaAD, OpenLDAP, DirectoryServer389 or ActiveDirectory)

    .PARAMETER Instance
        Which instance to use: Primary, Source or Target. Samba AD runs one container per
        instance and Active Directory one virtual machine per instance (a forest each);
        OpenLDAP and 389 Directory Server run one container hosting two suffixes,
        with Source and Target naming the Yellowstone and Glitterband suffixes of it.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [ValidateSet("SambaAD", "OpenLDAP", "DirectoryServer389", "ActiveDirectory")]
        [string]$DirectoryType,

        [Parameter(Mandatory=$false)]
        [string]$Instance = "Primary"
    )

    switch ($DirectoryType) {
        "SambaAD" {
            $instanceConfigs = @{
                Primary = @{
                    ContainerName    = "samba-ad-primary"
                    Host             = "samba-ad-primary"
                    Port             = 636
                    UseSSL           = $true
                    BindDN           = "CN=Administrator,CN=Users,DC=panoply,DC=local"
                    BindPassword     = "Test@123!"
                    # JIM binds as the delegated service account, not the domain Administrator:
                    # everything the LDAP Connector needs is granted to the CN=JIM Connectors
                    # group it belongs to (delegation/jim-ad-delegation.acl in the image sources).
                    JimBindDN        = "CN=svc-jim,OU=Services,DC=panoply,DC=local"
                    JimBindPassword  = "Svc-Jim@123!"
                    # Single partition per instance today, so the multi-partition identity is
                    # just JimBindDN/Password; see Get-DirectoryConfig's comment help.
                    MultiPartitionJimBindDN       = "CN=svc-jim,OU=Services,DC=panoply,DC=local"
                    MultiPartitionJimBindPassword = "Svc-Jim@123!"
                    AuthType         = "Simple"
                    BaseDN           = "DC=panoply,DC=local"
                    UserContainer    = "OU=Users,OU=Corp,DC=panoply,DC=local"
                    GroupContainer   = "OU=Groups,OU=Corp,DC=panoply,DC=local"
                    UserObjectClass  = "user"
                    GroupObjectClass = "group"
                    UserRdnAttr      = "CN"
                    UserNameAttr     = "sAMAccountName"
                    ExternalIdAttr   = "objectGUID"
                    DepartmentAttr   = "department"
                    DnTemplate       = 'CN={displayName},OU=Users,OU=Corp,DC=panoply,DC=local'
                    Domain           = "panoply.local"
                    ShortDomain      = "PANOPLY"
                    LdapSearchPort   = 389
                    LdapSearchScheme = "ldap"
                    ComposeProfiles  = @()
                    PopulateScript   = "Populate-SambaAD.ps1"
                    ConnectedSystemName = "Panoply AD"
                }
                Source = @{
                    ContainerName    = "samba-ad-source"
                    Host             = "samba-ad-source"
                    Port             = 636
                    UseSSL           = $true
                    BindDN           = "CN=Administrator,CN=Users,DC=resurgam,DC=local"
                    BindPassword     = "Test@123!"
                    # JIM binds as the delegated service account, not the domain Administrator:
                    # everything the LDAP Connector needs is granted to the CN=JIM Connectors
                    # group it belongs to (delegation/jim-ad-delegation.acl in the image sources).
                    JimBindDN        = "CN=svc-jim,OU=Services,DC=resurgam,DC=local"
                    JimBindPassword  = "Svc-Jim@123!"
                    # Single partition per instance today, so the multi-partition identity is
                    # just JimBindDN/Password; see Get-DirectoryConfig's comment help.
                    MultiPartitionJimBindDN       = "CN=svc-jim,OU=Services,DC=resurgam,DC=local"
                    MultiPartitionJimBindPassword = "Svc-Jim@123!"
                    AuthType         = "Simple"
                    BaseDN           = "DC=resurgam,DC=local"
                    UserContainer    = "OU=Users,OU=Corp,DC=resurgam,DC=local"
                    GroupContainer   = "OU=Groups,OU=Corp,DC=resurgam,DC=local"
                    UserObjectClass  = "user"
                    GroupObjectClass = "group"
                    UserRdnAttr      = "CN"
                    UserNameAttr     = "sAMAccountName"
                    ExternalIdAttr   = "objectGUID"
                    DepartmentAttr   = "department"
                    DnTemplate       = 'CN={displayName},OU=Users,OU=Corp,DC=resurgam,DC=local'
                    Domain           = "resurgam.local"
                    ShortDomain      = "RESURGAM"
                    LdapSearchPort   = 389
                    LdapSearchScheme = "ldap"
                    ComposeProfiles  = @("scenario-002")
                    PopulateScript   = "Populate-SambaAD.ps1"
                    ConnectedSystemName = "Resurgam AD"
                }
                Target = @{
                    ContainerName    = "samba-ad-target"
                    Host             = "samba-ad-target"
                    Port             = 636
                    UseSSL           = $true
                    BindDN           = "CN=Administrator,CN=Users,DC=gentian,DC=local"
                    BindPassword     = "Test@123!"
                    # JIM binds as the delegated service account, not the domain Administrator:
                    # everything the LDAP Connector needs is granted to the CN=JIM Connectors
                    # group it belongs to (delegation/jim-ad-delegation.acl in the image sources).
                    JimBindDN        = "CN=svc-jim,OU=Services,DC=gentian,DC=local"
                    JimBindPassword  = "Svc-Jim@123!"
                    # Single partition per instance today, so the multi-partition identity is
                    # just JimBindDN/Password; see Get-DirectoryConfig's comment help.
                    MultiPartitionJimBindDN       = "CN=svc-jim,OU=Services,DC=gentian,DC=local"
                    MultiPartitionJimBindPassword = "Svc-Jim@123!"
                    AuthType         = "Simple"
                    BaseDN           = "DC=gentian,DC=local"
                    UserContainer    = "OU=Users,OU=CorpManaged,DC=gentian,DC=local"
                    GroupContainer   = "OU=Groups,OU=CorpManaged,DC=gentian,DC=local"
                    UserObjectClass  = "user"
                    GroupObjectClass = "group"
                    UserRdnAttr      = "CN"
                    UserNameAttr     = "sAMAccountName"
                    ExternalIdAttr   = "objectGUID"
                    DepartmentAttr   = "department"
                    DnTemplate       = 'CN={displayName},OU=Users,OU=CorpManaged,DC=gentian,DC=local'
                    Domain           = "gentian.local"
                    ShortDomain      = "GENTIAN"
                    LdapSearchPort   = 389
                    LdapSearchScheme = "ldap"
                    ComposeProfiles  = @("scenario-002")
                    PopulateScript   = "Populate-SambaAD.ps1"
                    ConnectedSystemName = "Gentian AD"
                }
            }

        }
        "OpenLDAP" {
            $instanceConfigs = @{
                Primary = @{
                    ContainerName    = "openldap-primary"
                    Host             = "openldap-primary"
                    Port             = 1389
                    UseSSL           = $false
                    BindDN           = "cn=admin,dc=yellowstone,dc=local"
                    BindPassword     = "Test@123!"
                    # JIM binds as a delegated service account, not the rootDN: an explicit,
                    # versioned access-control set (test/integration/docker/openldap/acl/) grants
                    # it exactly what the LDAP Connector needs. The administrator keeps
                    # populating data and asserting against the directory directly.
                    JimBindDN        = "cn=svc-jim,ou=Services,dc=yellowstone,dc=local"
                    JimBindPassword  = "Svc-Jim@123!"
                    # Identity for a Connected System that imports MORE THAN ONE partition from
                    # this server (Scenario 009: one Connected System scoped across both
                    # Yellowstone and Glitterband). cn=svc-jim-partitions is a member of every
                    # suffix's cn=jim group (see bootstrap/01-base-ous-yellowstone.ldif and
                    # scripts/01-add-second-suffix.sh), not just its own suffix's, so a single
                    # bind can read/write both partitions; a single-partition Connected System
                    # keeps using JimBindDN/Password above and is unaffected.
                    MultiPartitionJimBindDN       = "cn=svc-jim-partitions,ou=Services,dc=yellowstone,dc=local"
                    MultiPartitionJimBindPassword = "Svc-Jim-Partitions@123!"
                    AuthType         = "Simple"
                    BaseDN           = "dc=yellowstone,dc=local"
                    UserContainer    = "ou=People,dc=yellowstone,dc=local"
                    GroupContainer   = "ou=Groups,dc=yellowstone,dc=local"
                    UserObjectClass  = "inetOrgPerson"
                    GroupObjectClass = "groupOfNames"
                    UserRdnAttr      = "uid"
                    UserNameAttr     = "uid"
                    ExternalIdAttr   = "entryUUID"
                    DepartmentAttr   = "departmentNumber"
                    DnTemplate       = 'uid={uid},ou=People,dc=yellowstone,dc=local'
                    Domain           = "yellowstone.local"
                    ShortDomain      = $null
                    LdapSearchPort   = 1389
                    LdapSearchScheme = "ldap"
                    ComposeProfiles  = @("openldap")
                    PopulateScript   = "Populate-OpenLDAP.ps1"
                    ConnectedSystemName = "Yellowstone OpenLDAP"
                    # Second suffix for multi-partition testing
                    SecondSuffix     = "dc=glitterband,dc=local"
                    SecondBindDN     = "cn=admin,dc=glitterband,dc=local"
                    SecondJimBindDN  = "cn=svc-jim,ou=Services,dc=glitterband,dc=local"
                }
                # Source and Target use the same OpenLDAP container but different suffixes
                # for cross-domain sync testing (Scenario 002)
                Source = @{
                    ContainerName    = "openldap-primary"
                    Host             = "openldap-primary"
                    Port             = 1389
                    UseSSL           = $false
                    BindDN           = "cn=admin,dc=yellowstone,dc=local"
                    BindPassword     = "Test@123!"
                    # JIM binds as a delegated service account, not the rootDN; see the Primary
                    # instance's comment above.
                    JimBindDN        = "cn=svc-jim,ou=Services,dc=yellowstone,dc=local"
                    JimBindPassword  = "Svc-Jim@123!"
                    AuthType         = "Simple"
                    BaseDN           = "dc=yellowstone,dc=local"
                    UserContainer    = "ou=People,dc=yellowstone,dc=local"
                    GroupContainer   = "ou=Groups,dc=yellowstone,dc=local"
                    UserObjectClass  = "inetOrgPerson"
                    GroupObjectClass = "groupOfNames"
                    UserRdnAttr      = "uid"
                    UserNameAttr     = "uid"
                    ExternalIdAttr   = "entryUUID"
                    DepartmentAttr   = "departmentNumber"
                    DnTemplate       = 'uid={uid},ou=People,dc=yellowstone,dc=local'
                    Domain           = "yellowstone.local"
                    ShortDomain      = $null
                    LdapSearchPort   = 1389
                    LdapSearchScheme = "ldap"
                    ComposeProfiles  = @("openldap")
                    PopulateScript   = "Populate-OpenLDAP.ps1"
                    ConnectedSystemName = "Yellowstone APAC"
                }
                Target = @{
                    ContainerName    = "openldap-primary"
                    Host             = "openldap-primary"
                    Port             = 1389
                    UseSSL           = $false
                    BindDN           = "cn=admin,dc=glitterband,dc=local"
                    BindPassword     = "Test@123!"
                    # JIM binds as a delegated service account, not the rootDN; see the Primary
                    # instance's comment above.
                    JimBindDN        = "cn=svc-jim,ou=Services,dc=glitterband,dc=local"
                    JimBindPassword  = "Svc-Jim@123!"
                    AuthType         = "Simple"
                    BaseDN           = "dc=glitterband,dc=local"
                    UserContainer    = "ou=People,dc=glitterband,dc=local"
                    GroupContainer   = "ou=Groups,dc=glitterband,dc=local"
                    UserObjectClass  = "inetOrgPerson"
                    GroupObjectClass = "groupOfNames"
                    UserRdnAttr      = "uid"
                    UserNameAttr     = "uid"
                    ExternalIdAttr   = "entryUUID"
                    DepartmentAttr   = "departmentNumber"
                    DnTemplate       = 'uid={uid},ou=People,dc=glitterband,dc=local'
                    Domain           = "glitterband.local"
                    ShortDomain      = $null
                    LdapSearchPort   = 1389
                    LdapSearchScheme = "ldap"
                    ComposeProfiles  = @("openldap")
                    PopulateScript   = "Populate-OpenLDAP.ps1"
                    ConnectedSystemName = "Glitterband EMEA"
                }
            }

        }
        "DirectoryServer389" {
            # One container (dirsrv-primary) hosting the same two suffixes as the OpenLDAP lab, with
            # the same tree, service accounts and schema extensions (test/integration/docker/dirsrv/),
            # so the OpenLDAP populate scripts serve both. Key for key the same shape as the OpenLDAP
            # instances above; only the container, the ports, the administrator identity and the
            # compose profile differ. The administrator is cn=Directory Manager for every suffix
            # (389 has one, server-wide), so BindDN and SecondBindDN are the same value.
            #
            # The Connected System connects over LDAPS (port 3636, UseSSL): 389 accepts the RFC 3062
            # Password Modify operation only over a secure connection, and JIM validates the
            # directory's certificate for real, so the runner's Step 4a adds the image's lab CA
            # (/data/tls/ca/jim-dirsrv-lab-ca.crt in the container; the certificate names
            # dirsrv-primary) to JIM's certificate store before any scenario connects
            # (Add-DirsrvCertificateToJimStore below). LdapSearchPort stays 3389: the harness's
            # own docker exec ldapsearch checks run inside the container over plain LDAP.
            $instanceConfigs = @{
                Primary = @{
                    ContainerName    = "dirsrv-primary"
                    Host             = "dirsrv-primary"
                    Port             = 3636
                    UseSSL           = $true
                    BindDN           = "cn=Directory Manager"
                    BindPassword     = "Test@123!"
                    # JIM binds as a delegated service account, never the Directory Manager: the
                    # ACIs in test/integration/docker/dirsrv/aci/ grant its cn=jim group exactly
                    # what the LDAP Connector needs. The Directory Manager keeps populating data
                    # and asserting against the directory directly.
                    JimBindDN        = "cn=svc-jim,ou=Services,dc=yellowstone,dc=local"
                    JimBindPassword  = "Svc-Jim@123!"
                    # Member of both suffixes' cn=jim groups, for a Connected System scoped across
                    # both partitions (Scenario 009); see the OpenLDAP Primary comment above.
                    MultiPartitionJimBindDN       = "cn=svc-jim-partitions,ou=Services,dc=yellowstone,dc=local"
                    MultiPartitionJimBindPassword = "Svc-Jim-Partitions@123!"
                    AuthType         = "Simple"
                    BaseDN           = "dc=yellowstone,dc=local"
                    UserContainer    = "ou=People,dc=yellowstone,dc=local"
                    GroupContainer   = "ou=Groups,dc=yellowstone,dc=local"
                    UserObjectClass  = "inetOrgPerson"
                    GroupObjectClass = "groupOfNames"
                    UserRdnAttr      = "uid"
                    UserNameAttr     = "uid"
                    ExternalIdAttr   = "entryUUID"
                    DepartmentAttr   = "departmentNumber"
                    DnTemplate       = 'uid={uid},ou=People,dc=yellowstone,dc=local'
                    Domain           = "yellowstone.local"
                    ShortDomain      = $null
                    LdapSearchPort   = 3389
                    LdapSearchScheme = "ldap"
                    ComposeProfiles  = @("dirsrv")
                    PopulateScript   = "Populate-OpenLDAP.ps1"
                    ConnectedSystemName = "Yellowstone Directory Server"
                    # Second suffix for multi-partition testing
                    SecondSuffix     = "dc=glitterband,dc=local"
                    SecondBindDN     = "cn=Directory Manager"
                    SecondJimBindDN  = "cn=svc-jim,ou=Services,dc=glitterband,dc=local"
                }
                # Source and Target use the same container but different suffixes, exactly as the
                # OpenLDAP instances do; the Connected System names match OpenLDAP's so scenario
                # assertions on those names keep working.
                Source = @{
                    ContainerName    = "dirsrv-primary"
                    Host             = "dirsrv-primary"
                    Port             = 3636
                    UseSSL           = $true
                    BindDN           = "cn=Directory Manager"
                    BindPassword     = "Test@123!"
                    JimBindDN        = "cn=svc-jim,ou=Services,dc=yellowstone,dc=local"
                    JimBindPassword  = "Svc-Jim@123!"
                    AuthType         = "Simple"
                    BaseDN           = "dc=yellowstone,dc=local"
                    UserContainer    = "ou=People,dc=yellowstone,dc=local"
                    GroupContainer   = "ou=Groups,dc=yellowstone,dc=local"
                    UserObjectClass  = "inetOrgPerson"
                    GroupObjectClass = "groupOfNames"
                    UserRdnAttr      = "uid"
                    UserNameAttr     = "uid"
                    ExternalIdAttr   = "entryUUID"
                    DepartmentAttr   = "departmentNumber"
                    DnTemplate       = 'uid={uid},ou=People,dc=yellowstone,dc=local'
                    Domain           = "yellowstone.local"
                    ShortDomain      = $null
                    LdapSearchPort   = 3389
                    LdapSearchScheme = "ldap"
                    ComposeProfiles  = @("dirsrv")
                    PopulateScript   = "Populate-OpenLDAP.ps1"
                    ConnectedSystemName = "Yellowstone APAC"
                }
                Target = @{
                    ContainerName    = "dirsrv-primary"
                    Host             = "dirsrv-primary"
                    Port             = 3636
                    UseSSL           = $true
                    BindDN           = "cn=Directory Manager"
                    BindPassword     = "Test@123!"
                    JimBindDN        = "cn=svc-jim,ou=Services,dc=glitterband,dc=local"
                    JimBindPassword  = "Svc-Jim@123!"
                    AuthType         = "Simple"
                    BaseDN           = "dc=glitterband,dc=local"
                    UserContainer    = "ou=People,dc=glitterband,dc=local"
                    GroupContainer   = "ou=Groups,dc=glitterband,dc=local"
                    UserObjectClass  = "inetOrgPerson"
                    GroupObjectClass = "groupOfNames"
                    UserRdnAttr      = "uid"
                    UserNameAttr     = "uid"
                    ExternalIdAttr   = "entryUUID"
                    DepartmentAttr   = "departmentNumber"
                    DnTemplate       = 'uid={uid},ou=People,dc=glitterband,dc=local'
                    Domain           = "glitterband.local"
                    ShortDomain      = $null
                    LdapSearchPort   = 3389
                    LdapSearchScheme = "ldap"
                    ComposeProfiles  = @("dirsrv")
                    PopulateScript   = "Populate-OpenLDAP.ps1"
                    ConnectedSystemName = "Glitterband EMEA"
                }
            }
        }
        "ActiveDirectory" {
            # Validate the instance first, so an unknown one is reported as that and not as a missing
            # variable, and read only the variables of the instance asked for.
            if ($Instance -notin @('Primary', 'Source', 'Target', 'Hybrid')) {
                throw "Unknown $DirectoryType instance: $Instance. Valid values: Primary, Source, Target, Hybrid"
            }

            # The hybrid forest (Scenario 038, #3029) has no Samba counterpart and is not one of the
            # reverted three: Entra Cloud Sync's agent runs on its domain controller and synchronises
            # OU=CloudSync to the hybrid test tenant, and a revert would roll back what Cloud Sync has
            # already copied and the agent's own credentials with it. So it has no checkpoint; a run
            # creates its objects in an organisational unit of its own and deletes that unit at the end.
            # No Connected System binds to it, so its JIM identity is the administrator's.
            if ($Instance -eq 'Hybrid') {
                $domain = Get-ActiveDirectoryLabSetting -Name 'JIM_AD_LAB_HYBRID_DOMAIN' -Default 'meridian.local'
                $baseDn = (@($domain.Split('.') | ForEach-Object { "DC=$_" }) -join ',')
                $adminPassword = Get-ActiveDirectoryLabSetting -Name 'JIM_AD_LAB_ADMIN_PASSWORD'
                $adminDn = "CN=Administrator,CN=Users,$baseDn"
                $syncOuDn = "OU=CloudSync,$baseDn"
                $instanceConfigs = @{
                    Hybrid = @{
                        ContainerName    = $null
                        Host             = Get-ActiveDirectoryLabSetting -Name 'JIM_AD_LAB_HYBRID_HOST' -Default "dc1.$domain"
                        Address          = Get-ActiveDirectoryLabSetting -Name 'JIM_AD_LAB_HYBRID_ADDRESS'
                        VmName           = Get-ActiveDirectoryLabVmName -Instance Hybrid
                        Port             = 636
                        UseSSL           = $true
                        BindDN           = $adminDn
                        BindPassword     = $adminPassword
                        JimBindDN        = $adminDn
                        JimBindPassword  = $adminPassword
                        MultiPartitionJimBindDN       = $adminDn
                        MultiPartitionJimBindPassword = $adminPassword
                        AuthType         = "Simple"
                        BaseDN           = $baseDn
                        SyncOuDn         = $syncOuDn
                        UserContainer    = $syncOuDn
                        GroupContainer   = $syncOuDn
                        UserObjectClass  = "user"
                        GroupObjectClass = "group"
                        UserRdnAttr      = "CN"
                        UserNameAttr     = "sAMAccountName"
                        ExternalIdAttr   = "objectGUID"
                        DepartmentAttr   = "department"
                        DnTemplate       = "CN={displayName},$syncOuDn"
                        Domain           = $domain
                        ShortDomain      = $domain.Split('.')[0].ToUpperInvariant()
                        LdapSearchPort   = 636
                        LdapSearchScheme = "ldaps"
                        ComposeProfiles  = @("ad-lab")
                        PopulateScript   = $null
                        ConnectedSystemName = $null
                        CheckpointBaseline  = $null
                    }
                }
                break
            }

            # The tree, attributes, delegation and Connected System names are the SambaAD instance's
            # (the two labs run the same scenarios against the same shape of directory), so start from
            # that config and change only what differs for a real domain controller. A key added to the
            # SambaAD config therefore reaches this one without a second edit.
            $config = Get-DirectoryConfig -DirectoryType SambaAD -Instance $Instance
            $instanceKey = $Instance.ToUpperInvariant()
            $defaultHost = @{ Primary = 'dc1.panoply.local'; Source = 'dc1.resurgam.local'; Target = 'dc1.gentian.local' }[$Instance]
            $defaultVm = @{ Primary = 'dc-primary'; Source = 'dc-source'; Target = 'dc-target' }[$Instance]

            $adminPassword = Get-ActiveDirectoryLabSetting -Name 'JIM_AD_LAB_ADMIN_PASSWORD'
            $jimPassword = Get-ActiveDirectoryLabSetting -Name 'JIM_AD_LAB_JIM_PASSWORD'
            $jimBindDn = "CN=svc-jim,OU=Services,$($config.BaseDN)"

            $config.ContainerName = $null
            $config.Host = Get-ActiveDirectoryLabSetting -Name "JIM_AD_LAB_${instanceKey}_HOST" -Default $defaultHost
            $config.Address = Get-ActiveDirectoryLabSetting -Name "JIM_AD_LAB_${instanceKey}_ADDRESS"
            $config.VmName = Get-ActiveDirectoryLabSetting -Name "JIM_AD_LAB_${instanceKey}_VM" -Default $defaultVm
            $config.Port = 636
            $config.UseSSL = $true
            # Windows Server enforces LDAP signing, so plain LDAP is refused: the harness's own ldap
            # tools use LDAPS too, unlike the container labs where they use the in-container port.
            $config.LdapSearchPort = 636
            $config.LdapSearchScheme = "ldaps"
            $config.BindDN = "CN=Administrator,CN=Users,$($config.BaseDN)"
            $config.BindPassword = $adminPassword
            $config.JimBindDN = $jimBindDn
            $config.JimBindPassword = $jimPassword
            $config.MultiPartitionJimBindDN = $jimBindDn
            $config.MultiPartitionJimBindPassword = $jimPassword
            $config.ComposeProfiles = @("ad-lab")
            $config.PopulateScript = "Populate-SambaAD.ps1"
            $config.CheckpointBaseline = "baseline"

            $instanceConfigs = @{ $Instance = $config }
        }
    }

    if (-not $instanceConfigs.ContainsKey($Instance)) {
        throw "Unknown $DirectoryType instance: $Instance. Valid values: Primary, Source, Target"
    }

    $config = $instanceConfigs[$Instance]
    # Every config names the directory family it describes, so a caller holding only the
    # config (Test-IsRfcDirectory, a scenario's directory-specific branch) never needs the
    # parameter passed alongside it.
    $config.DirectoryType = $DirectoryType
    return $config
}

function Test-IsRfcDirectory {
    <#
    .SYNOPSIS
        Whether a directory config describes an RFC 4512 directory (OpenLDAP, 389 Directory Server)
        rather than an Active Directory-family one (Samba AD, or a real Active Directory).

    .DESCRIPTION
        The question scenarios actually ask when they branch on directory type: RFC directories share
        entryUUID identity, inetOrgPerson/groupOfNames classes, a flat ou=People and the two-suffix
        container model, while Samba AD has objectGUID, userAccountControl and one domain per
        container. Branching on this rather than on the type name keeps a scenario correct when a
        further RFC directory is added. Throws on a config with an unknown or missing DirectoryType,
        so a hand-built config that forgot the key fails loudly instead of being treated as AD.

    .PARAMETER DirectoryConfig
        A config returned by Get-DirectoryConfig (or shaped like one, with a DirectoryType key).

    .EXAMPLE
        if (Test-IsRfcDirectory $DirectoryConfig) { ... entryUUID path ... } else { ... objectGUID path ... }
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [hashtable]$DirectoryConfig
    )

    $directoryType = if ($DirectoryConfig.ContainsKey('DirectoryType')) { $DirectoryConfig['DirectoryType'] } else { $null }
    switch ($directoryType) {
        "OpenLDAP"           { return $true }
        "DirectoryServer389" { return $true }
        "SambaAD"            { return $false }
        "ActiveDirectory"    { return $false }
        default {
            throw "Test-IsRfcDirectory: the directory config carries an unknown DirectoryType '$directoryType' (expected SambaAD, OpenLDAP, DirectoryServer389 or ActiveDirectory). Build configs with Get-DirectoryConfig."
        }
    }
}

function Add-CertificateBytesToJimStore {
    <#
    .SYNOPSIS
        Upload a certificate file to JIM's certificate store, replacing a stale one of the same name.

    .DESCRIPTION
        The tail every directory's certificate-trust function shares (Add-SambaCertificateToJimStore,
        Add-DirsrvCertificateToJimStore, Add-ActiveDirectoryCertificateToJimStore): import the JIM
        PowerShell module, connect, remove any certificate already stored under the same name (left by
        a previous run, and possibly for a key the directory no longer holds), then upload the file's
        bytes and report the result. Bytes are uploaded rather than a path because -Path is read
        server-side by jim.web, and the host path the file was written to does not exist inside that
        container. Self-contained per call (mirrors Setup-Scenario-015.ps1's own Connect-JIM /
        Disconnect-JIM bracket), so it has no dependency on the caller's connection state.

    .PARAMETER JIMUrl
        The URL of the JIM instance to upload the certificate to.

    .PARAMETER ApiKey
        API key for authenticating to JIM.

    .PARAMETER CertificateName
        The name the certificate is stored under. An existing certificate of this name is removed first.

    .PARAMETER CertificatePath
        The local file whose bytes are uploaded.

    .PARAMETER Notes
        The note stored with the certificate.

    .PARAMETER CallerName
        The calling function's name, used in error messages.

    .PARAMETER TrustedDescription
        What was trusted, for the success message ("Trusted <description> (ID: ..., thumbprint: ...)").
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)]
        [string]$JIMUrl,

        [Parameter(Mandatory=$true)]
        [string]$ApiKey,

        [Parameter(Mandatory=$true)]
        [string]$CertificateName,

        [Parameter(Mandatory=$true)]
        [string]$CertificatePath,

        [Parameter(Mandatory=$true)]
        [string]$Notes,

        [Parameter(Mandatory=$true)]
        [string]$CallerName,

        [Parameter(Mandatory=$true)]
        [string]$TrustedDescription
    )

    $modulePath = Join-Path $PSScriptRoot "../../../src/JIM.PowerShell/JIM.psd1"
    if (-not (Test-Path $modulePath)) {
        throw "${CallerName}: JIM PowerShell module not found at: $modulePath"
    }

    Remove-Module JIM -Force -ErrorAction SilentlyContinue
    Import-Module $modulePath -Force -ErrorAction Stop
    try {
        Connect-JIM -Url $JIMUrl -ApiKey $ApiKey | Out-Null

        $existingCertificates = @(Get-JIMCertificate -ErrorAction SilentlyContinue) | Where-Object { $_.name -eq $CertificateName }
        foreach ($certificate in $existingCertificates) {
            Remove-JIMCertificate -Id $certificate.id -Force | Out-Null
            Write-Host "    Removed stale trusted certificate from a previous run" -ForegroundColor Gray
        }

        $certificateBytes = [System.IO.File]::ReadAllBytes($CertificatePath)
        $trusted = Add-JIMCertificate `
            -Name $CertificateName `
            -CertificateData $certificateBytes `
            -Notes $Notes `
            -PassThru

        if (-not $trusted) {
            throw "${CallerName}: Add-JIMCertificate returned nothing for '$CertificateName'; upload failed."
        }

        Write-Host "  OK Trusted $TrustedDescription (ID: $($trusted.id), thumbprint: $($trusted.thumbprint))" -ForegroundColor Green
    }
    finally {
        Disconnect-JIM -ErrorAction SilentlyContinue
        Remove-Module JIM -Force -ErrorAction SilentlyContinue
    }
}

function Add-SambaCertificateToJimStore {
    <#
    .SYNOPSIS
        Trust one Samba AD instance's CA certificate in JIM's certificate store.

    .DESCRIPTION
        Since LDAPTLS_REQCERT=never no longer disables LDAPS certificate validation for jim.web /
        jim.worker (#1141), every Samba AD scenario connection is validated for real: OS trust anchors
        plus whatever is in JIM's certificate store. Samba AD's self-signed certificate doubles as its
        own CA, so trusting it is what makes the scenario connections succeed.

        This follows the same pattern Setup-Scenario-015.ps1 uses for the SCIM test service provider's
        certificate: copy the certificate off the container, remove any stale certificate of the same
        name from a previous run, then upload the fresh bytes. Bytes are uploaded rather than a path
        because -Path is read server-side by jim.web, and the host path this script reads from does not
        exist inside that container.

        Before uploading, the certificate's SAN list is checked for the name the scenario will actually
        connect by (normally the Compose service name, e.g. samba-ad-primary). A prebuilt Samba image
        built before SAN-correct certificates shipped (SAMBA_CERT_EXTRA_NAMES; see
        test/integration/docker/samba-ad-prebuilt/post-provision.sh and Build-SambaImages.ps1) carries a
        certificate that can never pass that check, and this function fails hard rather than uploading a
        certificate that would leave JIM's validation failing downstream with a misleading "server
        unavailable" symptom, exactly what #1141 exists to stop happening silently.

    .PARAMETER ContainerName
        The Docker container name of the Samba AD instance to trust, e.g. samba-ad-primary,
        samba-ad-source, samba-ad-target.

    .PARAMETER ExpectedSanName
        The DNS name the certificate's Subject Alternative Name list must carry: the Host value the
        scenario's Connected System will actually connect by. Defaults to $ContainerName, which is
        correct for every current Samba AD instance (Get-DirectoryConfig's Host equals ContainerName
        for Primary, Source and Target alike).

    .PARAMETER JIMUrl
        The URL of the JIM instance to upload the certificate to.

    .PARAMETER ApiKey
        API key for authenticating to JIM.

    .EXAMPLE
        Add-SambaCertificateToJimStore -ContainerName "samba-ad-primary" -JIMUrl "http://localhost:5200" -ApiKey $apiKey
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$ContainerName,

        [Parameter(Mandatory=$false)]
        [string]$ExpectedSanName = $ContainerName,

        [Parameter(Mandatory=$true)]
        [string]$JIMUrl,

        [Parameter(Mandatory=$true)]
        [string]$ApiKey
    )

    Write-Host "  Trusting ${ContainerName}'s CA certificate in the JIM certificate store..." -ForegroundColor Gray

    # Guard: a clear message here beats a confusing docker cp failure a few lines down.
    $running = docker ps --filter "name=^/${ContainerName}$" --format '{{.Names}}' 2>$null
    if (-not $running) {
        throw "Add-SambaCertificateToJimStore: container '$ContainerName' is not running. Cannot trust its CA certificate."
    }

    # Verify the certificate actually carries the SAN the scenario connects by, before trusting it.
    # Validation would otherwise fail downstream with a misleading "server unavailable" symptom, which
    # is exactly the failure mode #1141 exists to turn into a fast, actionable error.
    $sanOutputLines = docker exec $ContainerName openssl x509 -in /usr/local/samba/private/tls/cert.pem -noout -ext subjectAltName 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Add-SambaCertificateToJimStore: could not read the TLS certificate's SAN list from '$ContainerName' (docker exec openssl failed): $sanOutputLines"
    }
    # docker exec's output is captured as one string per line, so join before matching: -notmatch against an
    # array applies element-wise and returns the *non-matching* lines, which is truthy whenever any single
    # line (e.g. the "X509v3 Subject Alternative Name:" header) fails to match, even though a later line
    # carries the name. That false positive would fail every real certificate.
    $sanOutput = $sanOutputLines -join "`n"
    if ($sanOutput -notmatch [regex]::Escape($ExpectedSanName)) {
        throw "Add-SambaCertificateToJimStore: ${ContainerName}'s TLS certificate does not carry the required SAN '$ExpectedSanName'. This image predates SAN-correct Samba AD certificates. Rebuild it: pwsh ./test/integration/docker/samba-ad-prebuilt/Build-SambaImages.ps1 -Images All. Certificate SANs found: $sanOutput"
    }

    # Copy the CA off the container. The certificate doubles as its own CA (see post-provision.sh).
    $tempDir = Join-Path ([System.IO.Path]::GetTempPath()) "jim-samba-ca"
    New-Item -ItemType Directory -Path $tempDir -Force | Out-Null
    $localCaPath = Join-Path $tempDir "$ContainerName-ca.pem"
    if (Test-Path $localCaPath) { Remove-Item $localCaPath -Force }

    docker cp "${ContainerName}:/usr/local/samba/private/tls/ca.pem" $localCaPath 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $localCaPath)) {
        throw "Add-SambaCertificateToJimStore: 'docker cp' failed to copy the CA certificate from '$ContainerName'. Has the container finished provisioning?"
    }

    # Import the JIM PowerShell module, replace any stale certificate of this name and upload the fresh
    # bytes (the shared tail, Add-CertificateBytesToJimStore). Samba AD generates a fresh certificate at
    # every first start (see post-provision.sh's "if [ ! -f cert.pem ]" guard), so a trusted certificate
    # left over from a previous run's image build is not merely stale, it is for a key the provider no
    # longer holds.
    Add-CertificateBytesToJimStore `
        -JIMUrl $JIMUrl `
        -ApiKey $ApiKey `
        -CertificateName "$ContainerName CA" `
        -CertificatePath $localCaPath `
        -Notes "Samba AD CA for $ContainerName, trusted automatically by the integration test runner (#1141)." `
        -CallerName "Add-SambaCertificateToJimStore" `
        -TrustedDescription "${ContainerName}'s CA"
}

function Add-DirsrvCertificateToJimStore {
    <#
    .SYNOPSIS
        Trust the 389 Directory Server lab CA in JIM's certificate store.

    .DESCRIPTION
        The 389 Directory Server Connected Systems connect over LDAPS (Get-DirectoryConfig
        -DirectoryType DirectoryServer389 sets Port 3636 and UseSSL), because 389 accepts the RFC 3062
        Password Modify operation only over a secure connection. JIM validates the directory's
        certificate against the operating system's trust anchors plus its own certificate store, so
        the lab CA that signed the image's server certificate (create_lab_tls in
        test/integration/docker/dirsrv/build/configure.sh) has to be in that store before the first
        scenario connects, or every connection fails with a validation error that reads exactly like
        "server unavailable".

        The same shape as Add-SambaCertificateToJimStore: copy the CA off the container, remove any
        certificate of the same name left by a previous run, then upload the fresh bytes. The lab CA
        is baked into the image and only changes on a rebuild, so re-uploading costs nothing and never
        leaves a CA for a key the image no longer holds. No SAN check is needed here: the build fails
        unless the server certificate names dirsrv-primary (run_checks in configure.sh).

    .PARAMETER ContainerName
        The Docker container name of the 389 Directory Server instance to trust (dirsrv-primary).

    .PARAMETER JIMUrl
        The URL of the JIM instance to upload the certificate to.

    .PARAMETER ApiKey
        API key for authenticating to JIM.

    .EXAMPLE
        Add-DirsrvCertificateToJimStore -ContainerName "dirsrv-primary" -JIMUrl "http://localhost:5200" -ApiKey $apiKey
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$ContainerName,

        [Parameter(Mandatory=$true)]
        [string]$JIMUrl,

        [Parameter(Mandatory=$true)]
        [string]$ApiKey
    )

    Write-Host "  Trusting the 389 Directory Server lab CA from ${ContainerName} in the JIM certificate store..." -ForegroundColor Gray

    # Guard: a clear message here beats a confusing docker cp failure a few lines down.
    $running = docker ps --filter "name=^/${ContainerName}$" --format '{{.Names}}' 2>$null
    if (-not $running) {
        throw "Add-DirsrvCertificateToJimStore: container '$ContainerName' is not running. Cannot trust its CA certificate."
    }

    # Copy the lab CA off the container. configure.sh leaves it at this path for exactly this purpose;
    # the CA's private key was discarded at build time, so the file is safe to hand around.
    $tempDir = Join-Path ([System.IO.Path]::GetTempPath()) "jim-dirsrv-ca"
    New-Item -ItemType Directory -Path $tempDir -Force | Out-Null
    $localCaPath = Join-Path $tempDir "$ContainerName-lab-ca.crt"
    if (Test-Path $localCaPath) { Remove-Item $localCaPath -Force }

    docker cp "${ContainerName}:/data/tls/ca/jim-dirsrv-lab-ca.crt" $localCaPath 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $localCaPath)) {
        throw "Add-DirsrvCertificateToJimStore: 'docker cp' failed to copy the lab CA from '$ContainerName'. Is the container built from the current image (pwsh ./test/integration/docker/dirsrv/Build-DirsrvImage.ps1)?"
    }

    # Import the JIM PowerShell module, replace any stale certificate of this name and upload the fresh
    # bytes (the shared tail, Add-CertificateBytesToJimStore). An image rebuild mints a new lab CA
    # (create_lab_tls discards the key), so a certificate left from a previous run may be for a CA the
    # image no longer uses.
    Add-CertificateBytesToJimStore `
        -JIMUrl $JIMUrl `
        -ApiKey $ApiKey `
        -CertificateName "$ContainerName lab CA" `
        -CertificatePath $localCaPath `
        -Notes "389 Directory Server lab CA for $ContainerName, trusted automatically by the integration test runner." `
        -CallerName "Add-DirsrvCertificateToJimStore" `
        -TrustedDescription "the 389 Directory Server lab CA"
}

# The shared container that runs LDAP client tools and openssl for directories that have no container
# of their own; see test/integration/docker/ldap-toolbox/. LDAP-Helpers.ps1 keeps the same name.
$script:AdLabToolboxContainerName = 'jim-ldap-toolbox'

function Get-FirstPemCertificate {
    <#
    .SYNOPSIS
        Extract the first PEM certificate block from text, as openssl s_client -showcerts prints it.

    .DESCRIPTION
        s_client lists the chain with the server's own certificate first, so the first block is the
        domain controller's certificate. Returns the block with LF line endings and a trailing newline,
        exactly as it should be written to a .pem file. Throws, showing the text, when there is none
        (the connection was refused, or nothing is listening on the port).

    .PARAMETER Text
        The s_client output, as one string or as the array of lines docker exec produces.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory=$true)]
        [AllowEmptyString()]
        [string[]]$Text
    )

    $joined = ($Text -join "`n") -replace "`r`n?", "`n"
    if ($joined -match '(?s)-----BEGIN CERTIFICATE-----\n.*?-----END CERTIFICATE-----') {
        return "$($matches[0])`n"
    }

    $shown = if ($joined.Length -gt 600) { $joined.Substring(0, 600) + '...' } else { $joined }
    throw "No certificate was found in the openssl s_client output. The domain controller may not be listening on LDAPS yet. Output was: $shown"
}

function Test-CertificateSanHasName {
    <#
    .SYNOPSIS
        Whether an X.509 Subject Alternative Name listing carries an exact DNS name.

    .DESCRIPTION
        Reads the text openssl x509 -noout -ext subjectAltName prints ("DNS:a, DNS:b, ...") and matches
        the whole name, case-insensitively: 'dc1' is not found in 'DNS:dc1.panoply.local', and a
        wildcard character in the name is literal.

    .PARAMETER SubjectAltNameText
        The listing, as one string or as the array of lines docker exec produces.

    .PARAMETER DnsName
        The name that must be present.
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory=$true)]
        [AllowEmptyString()]
        [string[]]$SubjectAltNameText,

        [Parameter(Mandatory=$true)]
        [string]$DnsName
    )

    $joined = $SubjectAltNameText -join "`n"
    return [bool]($joined -match ('(?im)DNS:\s*' + [regex]::Escape($DnsName) + '\s*(,|$)'))
}

function Build-ActiveDirectoryLabCaBundle {
    <#
    .SYNOPSIS
        Rebuild ad-lab-ca.pem as the concatenation of every domain controller certificate fetched.

    .DESCRIPTION
        The LDAP toolbox trusts the lab through one file (LDAPTLS_CACERT=/certs/ad-lab-ca.pem), so a run
        that uses two or three domain controllers needs all of their certificates in it. The bundle is
        rebuilt from every *.pem in the folder except itself, in name order, so it never carries a
        certificate whose file has gone. Written without a byte order mark.

    .PARAMETER CertificateDirectory
        The folder holding the per-domain-controller .pem files (test/integration/ad-lab-certs).

    .PARAMETER BundleFileName
        The bundle's file name. Defaults to ad-lab-ca.pem, which the toolbox's compose service names.

    .OUTPUTS
        The bundle's path.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory=$true)]
        [string]$CertificateDirectory,

        [Parameter(Mandatory=$false)]
        [string]$BundleFileName = 'ad-lab-ca.pem'
    )

    $bundlePath = Join-Path $CertificateDirectory $BundleFileName
    $certificateFiles = @(Get-ChildItem -Path $CertificateDirectory -Filter '*.pem' -File |
        Where-Object { $_.Name -ne $BundleFileName } |
        Sort-Object -Property Name)

    $bundle = [System.Text.StringBuilder]::new()
    foreach ($file in $certificateFiles) {
        $text = [System.IO.File]::ReadAllText($file.FullName)
        [void]$bundle.Append($text)
        if (-not $text.EndsWith("`n")) { [void]$bundle.Append("`n") }
    }

    [System.IO.File]::WriteAllText($bundlePath, $bundle.ToString(), [System.Text.UTF8Encoding]::new($false))
    return $bundlePath
}

function Save-ActiveDirectoryCertificate {
    <#
    .SYNOPSIS
        Fetch a domain controller's LDAPS certificate, check its names, and save it for the toolbox.

    .DESCRIPTION
        The domain controllers' certificates are self-signed and live in the guest, so the harness
        reads each one off the wire: openssl s_client, run in the toolbox container, connects to the
        controller's address on 636 asking for its host name (SNI), and the first certificate it prints
        is taken. Before anything is written, its Subject Alternative Name list is read in the toolbox
        and must carry the config's Host, the name the Connected System will connect by; a certificate
        that does not is refused rather than trusted, because JIM's validation would fail downstream
        with a misleading "server unavailable".

        The certificate is written to ./test/integration/ad-lab-certs/<VmName>.pem and ad-lab-ca.pem is
        rebuilt from every certificate in that folder (Build-ActiveDirectoryLabCaBundle), which is the
        file the toolbox trusts. Nothing here needs JIM, so the runner calls this as soon as the domain
        controller answers on 636, before anything (the readiness check, an ldapsearch) needs to verify
        that certificate.

        The certificate is trusted on first use, from whatever answers at the address. That is
        acceptable for a lab on an isolated Hyper-V network and is why the Subject Alternative Name
        check exists; it is not a way to trust a domain controller across an untrusted network.

        The lab's AD FS server is fetched the same way, on 443 by its service name
        (Get-ActiveDirectoryLabFederationConfig): the readiness check verifies discovery against it. JIM itself
        is not given it here; the AD FS scenarios trust it the way an administrator would.

    .PARAMETER DirectoryConfig
        An ActiveDirectory config from Get-DirectoryConfig (Host, Address, VmName, Port), or the AD FS server's
        from Get-ActiveDirectoryLabFederationConfig.

    .PARAMETER CertificateDirectory
        Where to write the certificates. Defaults to test/integration/ad-lab-certs, the folder the
        toolbox's compose service mounts at /certs.

    .OUTPUTS
        A hashtable with Path (the domain controller's certificate) and BundlePath (ad-lab-ca.pem).
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)]
        [hashtable]$DirectoryConfig,

        [Parameter(Mandatory=$false)]
        [string]$CertificateDirectory = (Join-Path $PSScriptRoot '../ad-lab-certs')
    )

    if (([string]$DirectoryConfig['DirectoryType']) -notin 'ActiveDirectory', 'ActiveDirectoryFederation') {
        throw "Save-ActiveDirectoryCertificate: the directory config is for '$($DirectoryConfig['DirectoryType'])', not ActiveDirectory or the lab's AD FS server (ActiveDirectoryFederation)."
    }
    $certificateKind = if ($DirectoryConfig['DirectoryType'] -eq 'ActiveDirectoryFederation') { 'HTTPS' } else { 'LDAPS' }

    # These reach a shell inside the toolbox (the </dev/null redirect needs one) and a file name, so
    # each must be a plain name before it is used.
    $address = [string]$DirectoryConfig['Address']
    $hostName = [string]$DirectoryConfig['Host']
    $vmName = [string]$DirectoryConfig['VmName']
    $port = if ($DirectoryConfig.ContainsKey('Port') -and $DirectoryConfig['Port']) { [int]$DirectoryConfig['Port'] } else { 636 }
    if ($address -notmatch '^[0-9A-Za-z.:-]+$') {
        throw "Save-ActiveDirectoryCertificate: the Address '$address' is not a plain IP address or name."
    }
    if ($hostName -notmatch '^[A-Za-z0-9.-]+$') {
        throw "Save-ActiveDirectoryCertificate: the Host '$hostName' is not a plain DNS name."
    }
    if ($vmName -notmatch '^[A-Za-z0-9._-]+$') {
        throw "Save-ActiveDirectoryCertificate: the VmName '$vmName' is not a plain name, and it becomes a file name."
    }

    $toolbox = $script:AdLabToolboxContainerName
    Write-Host "  Fetching ${vmName}'s $certificateKind certificate (${hostName} at ${address}:${port}) through the toolbox..." -ForegroundColor Gray

    $running = docker ps --filter "name=^/${toolbox}$" --format '{{.Names}}' 2>$null
    if (-not $running) {
        throw "Save-ActiveDirectoryCertificate: the LDAP toolbox container '$toolbox' is not running. Start it with the ad-lab compose profile. Cannot fetch ${vmName}'s certificate."
    }

    # s_client's diagnostics go to a file, printed after its output: docker exec carries stdout and stderr on
    # separate streams and 2>&1 merges them in no fixed order, so a stderr line could otherwise land inside
    # the PEM block and openssl x509 refuse it. The diagnostics still reach the error when no certificate comes.
    $errorFile = "/tmp/s_client-${vmName}.err"
    $fetchOutput = docker exec $toolbox sh -c "openssl s_client -connect ${address}:${port} -servername ${hostName} -showcerts </dev/null 2>${errorFile}; cat ${errorFile}" 2>&1
    $certificatePem = Get-FirstPemCertificate -Text @($fetchOutput | ForEach-Object { "$_" })

    $sanOutput = $certificatePem | docker exec -i $toolbox openssl x509 -noout -ext subjectAltName 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Save-ActiveDirectoryCertificate: could not read ${vmName}'s Subject Alternative Name list (docker exec openssl x509 failed): $sanOutput"
    }
    $sanText = @($sanOutput | ForEach-Object { "$_" }) -join "`n"
    if (-not (Test-CertificateSanHasName -SubjectAltNameText $sanText -DnsName $hostName)) {
        throw "Save-ActiveDirectoryCertificate: ${vmName}'s $certificateKind certificate does not carry '$hostName' in its Subject Alternative Name list, so JIM could not validate it. Was the machine built for this name (-ExtraCertificateNames for a domain controller, -ServiceName for the AD FS server)? Subject Alternative Names found: $sanText"
    }

    New-Item -ItemType Directory -Path $CertificateDirectory -Force | Out-Null
    $certificatePath = Join-Path $CertificateDirectory "$vmName.pem"
    [System.IO.File]::WriteAllText($certificatePath, $certificatePem, [System.Text.UTF8Encoding]::new($false))
    $bundlePath = Build-ActiveDirectoryLabCaBundle -CertificateDirectory $CertificateDirectory

    Write-Host "  OK Saved ${vmName}'s certificate and refreshed the toolbox CA bundle" -ForegroundColor Green
    return @{ Path = $certificatePath; BundlePath = $bundlePath }
}

function Add-ActiveDirectoryCertificateToJimStore {
    <#
    .SYNOPSIS
        Trust one Active Directory domain controller's LDAPS certificate in JIM's certificate store.

    .DESCRIPTION
        The Active Directory counterpart of Add-SambaCertificateToJimStore. JIM validates the
        directory's certificate against the operating system's trust anchors plus its own store, and a
        domain controller's self-signed certificate is in neither, so it has to be uploaded before the
        first scenario connects. Save-ActiveDirectoryCertificate fetches it (through the toolbox, by
        openssl s_client), checks that its Subject Alternative Names carry the config's Host and writes
        it beside the toolbox's CA bundle; this then uploads that file's bytes, exactly as the Samba
        function uploads its CA (Add-CertificateBytesToJimStore), replacing any earlier certificate of
        the same name. The certificate is stored under "<VmName> CA".

    .PARAMETER DirectoryConfig
        An ActiveDirectory config from Get-DirectoryConfig.

    .PARAMETER JIMUrl
        The URL of the JIM instance to upload the certificate to.

    .PARAMETER ApiKey
        API key for authenticating to JIM.

    .PARAMETER CertificateDirectory
        Where the certificate is written. Defaults to test/integration/ad-lab-certs.

    .EXAMPLE
        Add-ActiveDirectoryCertificateToJimStore -DirectoryConfig (Get-DirectoryConfig -DirectoryType ActiveDirectory) -JIMUrl "http://localhost:5200" -ApiKey $apiKey
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)]
        [hashtable]$DirectoryConfig,

        [Parameter(Mandatory=$true)]
        [string]$JIMUrl,

        [Parameter(Mandatory=$true)]
        [string]$ApiKey,

        [Parameter(Mandatory=$false)]
        [string]$CertificateDirectory
    )

    $save = @{ DirectoryConfig = $DirectoryConfig }
    if ($PSBoundParameters.ContainsKey('CertificateDirectory')) { $save.CertificateDirectory = $CertificateDirectory }
    $saved = Save-ActiveDirectoryCertificate @save

    $vmName = $DirectoryConfig.VmName
    Add-CertificateBytesToJimStore `
        -JIMUrl $JIMUrl `
        -ApiKey $ApiKey `
        -CertificateName "$vmName CA" `
        -CertificatePath $saved.Path `
        -Notes "Active Directory domain controller certificate for $vmName ($($DirectoryConfig.Host)), trusted automatically by the integration test runner." `
        -CallerName "Add-ActiveDirectoryCertificateToJimStore" `
        -TrustedDescription "${vmName}'s LDAPS certificate"
}

function Add-DirectoryCertificateToJimStore {
    <#
    .SYNOPSIS
        Trust a directory lab's CA in JIM's certificate store, whichever directory the config describes.

    .DESCRIPTION
        The function a scenario calls when it must re-trust its directory after a factory reset
        (Reset-JIMSystem truncates Trusted Certificates, and the runner only trusts the directory's CA
        once, in Step 4a). A scenario never has to know which directory it is on: this dispatches on
        DirectoryConfig.DirectoryType to Add-SambaCertificateToJimStore or
        Add-DirsrvCertificateToJimStore, each with the config's ContainerName, to
        Add-ActiveDirectoryCertificateToJimStore with the whole config (a real domain controller has
        no container; the certificate is fetched from its address), and does nothing for
        OpenLDAP, whose lab connects over plain LDAP and has no certificate to trust. Scenario 010 on
        the 389 lab failed exactly because it called the Samba function against dirsrv-primary.

        Callers still guard on DirectoryConfig.UseSSL, so a directory that connects unencrypted never
        reaches this function; the OpenLDAP branch is belt and braces for a caller that does not.

    .PARAMETER DirectoryConfig
        A directory config from Get-DirectoryConfig. DirectoryType chooses the function to call and
        ContainerName names the container whose CA is trusted (for ActiveDirectory, which has no
        container, the config's Address, Host and VmName say which domain controller).

    .PARAMETER JIMUrl
        The URL of the JIM instance to upload the certificate to.

    .PARAMETER ApiKey
        API key for authenticating to JIM.

    .EXAMPLE
        if ($DirectoryConfig.UseSSL) {
            Add-DirectoryCertificateToJimStore -DirectoryConfig $DirectoryConfig -JIMUrl $JIMUrl -ApiKey $ApiKey
        }
    #>
    param(
        [Parameter(Mandatory=$true)]
        [hashtable]$DirectoryConfig,

        [Parameter(Mandatory=$true)]
        [string]$JIMUrl,

        [Parameter(Mandatory=$true)]
        [string]$ApiKey
    )

    $directoryType = if ($DirectoryConfig.ContainsKey('DirectoryType')) { [string]$DirectoryConfig.DirectoryType } else { '' }

    switch ($directoryType) {
        "SambaAD" {
            Add-SambaCertificateToJimStore -ContainerName $DirectoryConfig.ContainerName -JIMUrl $JIMUrl -ApiKey $ApiKey
        }
        "DirectoryServer389" {
            Add-DirsrvCertificateToJimStore -ContainerName $DirectoryConfig.ContainerName -JIMUrl $JIMUrl -ApiKey $ApiKey
        }
        "ActiveDirectory" {
            Add-ActiveDirectoryCertificateToJimStore -DirectoryConfig $DirectoryConfig -JIMUrl $JIMUrl -ApiKey $ApiKey
        }
        "OpenLDAP" {
            Write-Host "  The OpenLDAP lab connects over plain LDAP; no certificate to trust." -ForegroundColor Gray
            return
        }
        default {
            throw "Add-DirectoryCertificateToJimStore: the directory config carries an unknown DirectoryType '$directoryType' (expected SambaAD, OpenLDAP, DirectoryServer389 or ActiveDirectory). Build configs with Get-DirectoryConfig."
        }
    }
}

function Grant-JimAdDelegation {
    <#
    .SYNOPSIS
        Delegate JIM's access over a container (an OU) on a Samba AD domain controller.

    .DESCRIPTION
        JIM's Connected Systems bind to the Samba AD lab as a delegated service account
        (CN=svc-jim,OU=Services,<domain DN>), never the domain Administrator, and the access
        that account has is granted per container through the CN=JIM Connectors,OU=Services
        group it belongs to. The images bake the delegation over the containers they create at
        build time (OU=Corp, OU=TestUsers, OU=TestGroups and the Deleted Objects container), so
        anything below one of those inherits it and needs nothing here.

        A container the lab creates at RUN time, directly under a domain root, carries no
        delegation at all. JIM then imports from it happily and fails at export with an access
        error, which reads like a JIM bug rather than a missing access control entry in the
        test lab; the diagnosis costs far more than the one call this function makes. So every
        run-time-created container JIM manages gets delegated the moment it is created.

        This runs the image's own /usr/local/sbin/jim-delegate.sh, the same idempotent script
        the image build uses, so calling it for a container that already carries the delegation
        is harmless. The access control entries it writes live in
        test/integration/docker/samba-ad-prebuilt/delegation/jim-ad-delegation.acl.

    .PARAMETER ContainerName
        The Docker container name of the Samba AD instance, e.g. samba-ad-primary,
        samba-ad-source, samba-ad-target.

    .PARAMETER DirectoryConfig
        A config from Get-DirectoryConfig, instead of -ContainerName. A config with a container takes
        the Samba AD path with that container. A config with none (a real Active Directory domain
        controller, a Hyper-V virtual machine) asks the lab host to apply the same delegation to its
        VmName: Invoke-LabControl runs ad-lab/host/Grant-LabDelegation.ps1, which applies the access
        control entries in jim-ad-delegation.acl unchanged, idempotently.

    .PARAMETER ContainerDn
        The Distinguished Name of the container (OU) to delegate over. The delegation applies to
        that container and everything below it.

    .EXAMPLE
        Grant-JimAdDelegation -ContainerName "samba-ad-primary" -ContainerDn "OU=Corp,DC=panoply,DC=local"

    .EXAMPLE
        Grant-JimAdDelegation -DirectoryConfig $SourceConfig -ContainerDn "OU=TestUsers,$($SourceConfig.BaseDN)"
    #>
    param(
        [Parameter(Mandatory=$true, ParameterSetName='Container')]
        [string]$ContainerName,

        [Parameter(Mandatory=$true, ParameterSetName='Config')]
        [hashtable]$DirectoryConfig,

        [Parameter(Mandatory=$true)]
        [string]$ContainerDn
    )

    if ($PSCmdlet.ParameterSetName -eq 'Config') {
        if ([string]::IsNullOrEmpty([string]$DirectoryConfig['ContainerName'])) {
            $vmName = [string]$DirectoryConfig['VmName']
            if ([string]::IsNullOrEmpty($vmName)) {
                throw "Grant-JimAdDelegation: the directory config has no container and no VmName, so there is nothing to delegate on. Build the config with Get-DirectoryConfig."
            }

            if (-not (Get-Command -Name Invoke-LabControl -ErrorAction SilentlyContinue)) {
                . "$PSScriptRoot/Invoke-LabControl.ps1"
            }

            try {
                Invoke-LabControl -Script 'Grant-LabDelegation.ps1' -Arguments @('-Name', $vmName, '-ContainerDn', $ContainerDn) | Out-Null
            }
            catch {
                throw "Grant-JimAdDelegation: could not delegate JIM's access over '$ContainerDn' on '$vmName'. JIM's Connected System will fail at export with an access error until this is granted. Grant-LabDelegation.ps1 said: $($_.Exception.Message)"
            }
            return
        }

        $ContainerName = [string]$DirectoryConfig['ContainerName']
    }

    $output = docker exec $ContainerName /usr/local/sbin/jim-delegate.sh "$ContainerDn" 2>&1
    $outputText = ($output -join [Environment]::NewLine).Trim()
    if ($LASTEXITCODE -ne 0) {
        throw "Grant-JimAdDelegation: could not delegate JIM's access over '$ContainerDn' on '$ContainerName'. JIM's Connected System will fail at export with an access error until this is granted. jim-delegate.sh output: $outputText"
    }
}

function Get-DatabaseConfig {
    <#
    .SYNOPSIS
        Get provider-specific configuration for the JIM SQL Connector integration tests

    .DESCRIPTION
        The Get-DirectoryConfig analogue for databases. Returns a hashtable carrying everything a
        Scenario 016 setup or scenario script needs to talk to one database server: how to reach it from
        inside the Docker network (which is what JIM uses), how to run SQL against it from the test host
        (which is what the seeder uses), and the dialect's spellings for the column types the matrix
        deliberately exercises.

        Parameterising by provider is what lets one scenario implementation run once per supported
        database server, which is the PRD's Testing Requirements contract: adding a provider extends the
        matrix rather than duplicating scenario code.

    .PARAMETER Provider
        Which database server to configure for (SqlServer, Oracle or Postgres). MySQL is staged in the
        compose file but not yet covered.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [ValidateSet("SqlServer", "Oracle", "Postgres")]
        [string]$Provider
    )

    # The password every integration test container shares. It contains '@' and '!' deliberately: a
    # credential that survives connect-string parsing and shell history expansion here is one that will
    # survive a customer's, and the old Oracle healthcheck's failure on exactly this password is why
    # those characters are worth keeping rather than quietly simplifying away.
    $password = "Test@123!"

    $configs = @{
        SqlServer = @{
            Provider            = "SqlServer"
            DisplayName         = "Microsoft SQL Server"
            ContainerName       = "sqlserver-hris-a"
            ComposeProfiles     = @("phase2")

            # The host JIM connects to, which is the container's name on jim-network. No port is
            # published to the test host; everything reaches these containers over that network.
            Host                = "sqlserver-hris-a"
            Port                = 1433

            # The Database Type drop-down value, matching SqlConnectorConstants.DatabaseTypeSqlServer.
            DatabaseTypeSetting = "Microsoft SQL Server"
            DatabaseName        = "JIMTEST"
            ServiceName         = $null
            Username            = "sa"
            Password            = $password
            Schema              = "hr"

            # How the seeder runs a script inside the container. The 2022 image ships mssql-tools18 only
            # (the unsuffixed path does not exist and sqlcmd is not on PATH), and tools18 encrypts by
            # default, so -C is required to accept the server's self-signed certificate. -b makes
            # sqlcmd exit non-zero on a SQL error, without which a failed seed looks like a success.
            SqlCommand          = @("/opt/mssql-tools18/bin/sqlcmd", "-C", "-b", "-S", "localhost", "-U", "sa", "-P", $password)
            # sqlcmd logs in to the server itself and every script names its database, so there is
            # nothing to switch to first; see ConvertTo-ContainerSqlScript.
            ScriptPreamble      = ""
            ScriptArgument      = "-i"

            # The two providers seed the same row numbers, so without a distinct natural key they would
            # describe the same people. The Object Matching Rule joins on EMPLOYEE_NUMBER, so identical
            # values had both Connected Systems joining to one set of Metaverse Objects: whichever
            # provider's Synchronisation Rule won Attribute Priority decided every shared attribute, and
            # a row asserting on what the other provider imported read back the wrong system's value.
            # Only the prefix differs, so every other seeded value stays identical across providers and
            # comparable between them.
            EmployeeNumberPrefix = "S"

            # Dialect spellings for the column types the matrix exercises. Kept here so the seeder's
            # table definitions differ in one place rather than throughout.
            Types = @{
                Anchor          = "int IDENTITY(1,1)"
                NaturalAnchor   = "nvarchar(32)"
                Text            = "nvarchar(100)"
                Integer         = "int"
                BigInteger      = "bigint"
                Decimal         = "decimal(9,4)"
                Boolean         = "bit"
                ZonelessDate    = "datetime2(3)"
                OffsetDate      = "datetimeoffset(3)"
                Guid            = "uniqueidentifier"
                Binary          = "varbinary(64)"
            }

            # SQL Server has no third date/time shape to test; Oracle does, and it is the one the matrix
            # cares most about. Null means "this provider has no such column".
            LocalZoneDateColumn = $null
            GeneratedKeyStyle   = "Identity"
            TrueLiteral         = "1"
            FalseLiteral        = "0"
        }

        Oracle = @{
            Provider            = "Oracle"
            DisplayName         = "Oracle Database"
            ContainerName       = "oracle-hris-b"
            ComposeProfiles     = @("phase2")

            Host                = "oracle-hris-b"
            Port                = 1521

            DatabaseTypeSetting = "Oracle Database"
            DatabaseName        = $null

            # Free 23ai names its pluggable database FREEPDB1; the container database is FREE. Connect
            # to the pluggable database: application schemas live there, and a container-database
            # connection cannot see them.
            ServiceName         = "FREEPDB1"
            Username            = "JIMTEST"
            Password            = $password
            Schema              = "JIMTEST"

            # Operating-system authentication as SYSDBA, which is how the healthcheck connects too. It
            # connects to the container database, so ConvertTo-ContainerSqlScript starts every script by
            # switching to the pluggable database. No password login is involved: the AD lab keeps the
            # oracle-data volume between runs, and its SYSTEM account was found locked (ORA-28000), which
            # stopped every seed and every probe before they started.
            SqlCommand          = @("sqlplus", "-s", "/ as sysdba")
            ScriptPreamble      = "WHENEVER SQLERROR EXIT FAILURE`nSET FEEDBACK OFF`nALTER SESSION SET CONTAINER = FREEPDB1;`n"
            ScriptArgument      = "@"

            # See the SQL Server config above for why the providers seed different natural keys.
            EmployeeNumberPrefix = "O"

            Types = @{
                Anchor          = "NUMBER(10)"
                NaturalAnchor   = "VARCHAR2(32)"
                Text            = "VARCHAR2(100)"
                Integer         = "NUMBER(10)"
                BigInteger      = "NUMBER(19)"

                # Precision and scale are stated deliberately. ODP.NET chooses the CLR type it returns
                # from a NUMBER's declared precision and scale, not from the value, so NUMBER(9,4) and
                # NUMBER(5,2) come back as genuinely different types.
                Decimal         = "NUMBER(9,4)"

                # Mapped to Boolean only when the Connected System opts in via "Treat NUMBER(1) Columns
                # as Boolean"; Decimal otherwise. The matrix sets that option.
                Boolean         = "NUMBER(1)"
                ZonelessDate    = "TIMESTAMP(3)"
                OffsetDate      = "TIMESTAMP(3) WITH TIME ZONE"

                # Mapped to Guid only when the Connected System opts in via "Treat RAW(16) Columns as
                # Guid"; Binary otherwise. The matrix sets that option.
                Guid            = "RAW(16)"
                Binary          = "RAW(64)"
            }

            # Oracle's third date/time shape, and the one the matrix exists to pin down. Its catalogue
            # name reads as though it carried an offset, but ODP.NET returns a zoneless DateTime for it,
            # already converted into the session's time zone. The connector therefore classifies it as
            # zoneless in both directions and pins the session to the Connected System's Database Time
            # Zone as each connection opens; those two together are what make a value written here read
            # back as the same instant, whichever host the Worker happens to run on.
            LocalZoneDateColumn = "TIMESTAMP(3) WITH LOCAL TIME ZONE"
            GeneratedKeyStyle   = "Sequence"
            TrueLiteral         = "1"
            FalseLiteral        = "0"
        }

        Postgres = @{
            Provider            = "Postgres"
            DisplayName         = "PostgreSQL"
            ContainerName       = "postgres-target"
            ComposeProfiles     = @("phase2")

            Host                = "postgres-target"
            Port                = 5432

            DatabaseTypeSetting = "PostgreSQL"
            DatabaseName        = "jimtest"
            ServiceName         = $null
            Username            = "jimtest"
            Password            = $password
            Schema              = "hr"

            # Over the container's own socket, which the image trusts. ON_ERROR_STOP makes psql exit
            # non-zero on a SQL error, without which a failed seed looks like a success.
            SqlCommand          = @("psql", "-v", "ON_ERROR_STOP=1", "-q", "-A", "-t", "-U", "jimtest", "-d", "jimtest")
            ScriptPreamble      = ""
            ScriptArgument      = "-f"

            # See the SQL Server config above for why the providers seed different natural keys.
            EmployeeNumberPrefix = "P"

            Types = @{
                Anchor          = "integer GENERATED BY DEFAULT AS IDENTITY"
                NaturalAnchor   = "varchar(32)"
                Text            = "varchar(100)"
                Integer         = "integer"
                BigInteger      = "bigint"
                Decimal         = "numeric(9,4)"
                Boolean         = "boolean"
                ZonelessDate    = "timestamp(3)"
                OffsetDate      = "timestamptz(3)"
                Guid            = "uuid"
                Binary          = "bytea"
            }

            LocalZoneDateColumn = $null
            GeneratedKeyStyle   = "Identity"
            TrueLiteral         = "true"
            FalseLiteral        = "false"
        }
    }

    if (-not $configs.ContainsKey($Provider)) {
        throw "Unknown database provider: $Provider. Valid values: SqlServer, Oracle, Postgres"
    }

    return $configs[$Provider]
}

function ConvertTo-ContainerSqlScript {
    <#
    .SYNOPSIS
        Return a SQL script ready to run inside a database container with Get-DatabaseConfig's SqlCommand.
    .DESCRIPTION
        Oracle's SqlCommand logs in to the container database, so the script must first switch to the
        pluggable database that holds the schemas; the config's ScriptPreamble does that, and stops the
        script if the switch fails. SQL Server and PostgreSQL need nothing, and their scripts come back unchanged.
    #>
    [OutputType([string])]
    param(
        [Parameter(Mandatory=$true)][hashtable]$Config,
        [Parameter(Mandatory=$true)][string]$ScriptText
    )

    return "$($Config.ScriptPreamble)$ScriptText"
}

# Script-level cache for name data (loaded once)
$script:TestNameData = $null

function Get-TestNameData {
    <#
    .SYNOPSIS
        Load and cache name data from reference CSV files
    #>
    if ($null -eq $script:TestNameData) {
        $testDataPath = Join-Path $PSScriptRoot "../../test-data"

        # Load first names from CSVs (skip header row)
        $femaleNames = @()
        $maleNames = @()
        $lastNames = @()

        $femaleFile = Join-Path $testDataPath "Firstnames-f.csv"
        $maleFile = Join-Path $testDataPath "Firstnames-m.csv"
        $lastNamesFile = Join-Path $testDataPath "Lastnames.csv"

        if (Test-Path $femaleFile) {
            $femaleNames = @(Import-Csv $femaleFile | ForEach-Object { $_.FirstName })
        }

        if (Test-Path $maleFile) {
            $maleNames = @(Import-Csv $maleFile | ForEach-Object { $_.FirstName })
        }

        if (Test-Path $lastNamesFile) {
            $lastNames = @(Import-Csv $lastNamesFile | ForEach-Object { $_.LastName })
        }

        # Fallback to small arrays if files not found
        if ($femaleNames.Count -eq 0) {
            $femaleNames = @("Alice", "Diana", "Fiona", "Hannah", "Julia", "Laura", "Nancy", "Patricia", "Rachel", "Tina")
        }
        if ($maleNames.Count -eq 0) {
            $maleNames = @("Bob", "Charlie", "Edward", "George", "Ian", "Kevin", "Michael", "Oliver", "Quentin", "Steven")
        }
        if ($lastNames.Count -eq 0) {
            $lastNames = @("Smith", "Johnson", "Williams", "Brown", "Jones", "Garcia", "Miller", "Davis", "Rodriguez", "Martinez")
        }

        # Combine first names (alternating male/female for variety)
        $allFirstNames = @()
        $maxCount = [Math]::Max($femaleNames.Count, $maleNames.Count)
        for ($i = 0; $i -lt $maxCount; $i++) {
            if ($i -lt $maleNames.Count) { $allFirstNames += $maleNames[$i] }
            if ($i -lt $femaleNames.Count) { $allFirstNames += $femaleNames[$i] }
        }

        $script:TestNameData = @{
            FirstNames = $allFirstNames
            LastNames = $lastNames
            TotalCombinations = $allFirstNames.Count * $lastNames.Count
        }

        Write-Verbose "Loaded $($allFirstNames.Count) first names and $($lastNames.Count) last names ($($script:TestNameData.TotalCombinations) combinations)"
    }

    return $script:TestNameData
}

function New-TestUser {
    <#
    .SYNOPSIS
        Generate a realistic test user object with unique display name

    .DESCRIPTION
        Uses reference CSV files with ~2000 first names and ~500 last names
        to generate ~1,000,000 unique name combinations. For datasets larger
        than available combinations, a numeric suffix is appended to ensure
        uniqueness.

        Also generates realistic employment data:
        - EmployeeType: ~20% Contractors, ~80% Employees
        - Company: Panoply for employees, one of five partner companies for contractors
        - AccountExpires: All contractors get expiry dates (1 week to 12 months)
                         ~15% of employees get expiry dates (resignations, 1 week to 3 months)
        - Pronouns: ~25% of users have pronouns populated (he/him, she/her, they/them, etc.)
    #>
    param(
        [Parameter(Mandatory=$true)]
        [int]$Index,

        [Parameter(Mandatory=$false)]
        [string]$Domain = "panoply.local"
    )

    $nameData = Get-TestNameData
    $firstNames = $nameData.FirstNames
    $lastNames = $nameData.LastNames

    # Match the departments from src/JIM.Application/Resources/Departments.en.txt
    $departments = @("Marketing", "Operations", "Finance", "Sales", "Human Resources", "Procurement",
                     "Information Technology", "Research & Development", "Executive", "Legal", "Facilities", "Catering")
    $titles = @("Manager", "Director", "Analyst", "Specialist", "Coordinator", "Administrator", "Engineer", "Developer", "Consultant", "Associate")

    # Pronouns: ~25% of users have pronouns populated (optional field)
    # Distribution reflects realistic workplace adoption rates
    $pronounOptions = @("he/him", "she/her", "they/them", "he/they", "she/they")

    # Companies: Panoply is the main company (employees), partner companies for contractors
    # These are used for company-specific entitlement groups in Scenario 004
    $mainCompany = "Panoply"
    $partnerCompanies = @(
        "Nexus Dynamics",      # Technology consulting partner
        "Akinya",     # Cloud infrastructure provider
        "Rockhopper",      # Integration services partner
        "Stellar Logistics",   # Supply chain partner
        "Vertex Solutions"     # Professional services firm
    )

    # Calculate unique first/last name combination based on index
    # Use a distribution that spreads names across both first and last name pools
    # to avoid all users having the same surname for small datasets.
    #
    # Strategy: Use prime-based stepping to distribute names more evenly.
    # This ensures that even for small datasets (e.g., 100 users), we get
    # a good mix of different first AND last names.
    $firstNameCount = $firstNames.Count
    $lastNameCount = $lastNames.Count

    # Use index directly for first name (cycling through all first names)
    $firstNameIndex = $Index % $firstNameCount

    # Use a prime multiplier for last name to spread across the last name pool
    # Prime 97 ensures good distribution and avoids patterns
    $lastNameIndex = ($Index * 97) % $lastNameCount

    $firstName = $firstNames[$firstNameIndex]
    $lastName = $lastNames[$lastNameIndex]
    $department = $departments[$Index % $departments.Length]
    $title = $titles[$Index % $titles.Length]

    # Always include index in samAccountName for guaranteed uniqueness
    $samAccountName = "$($firstName.ToLower()).$($lastName.ToLower())$Index"
    $email = "$samAccountName@$Domain"
    # HrId is a GUID - use deterministic generation based on index for reproducibility
    $hrId = [guid]::new("{0:D8}-0000-0000-0000-000000000000" -f $Index).ToString()
    $employeeId = "EMP{0:D6}" -f $Index

    # The effective unique name cycle is min(firstNameCount, lastNameCount * gcd factor),
    # which in practice equals firstNameCount (~2000) since first names cycle at that interval.
    # Beyond that, (firstName, lastName) pairs repeat. Always include the index for datasets
    # larger than the first name pool to guarantee unique DNs in AD.
    $displayName = if ($Index -ge $firstNameCount) {
        "$firstName $lastName ($Index)"
    } else {
        "$firstName $lastName"
    }

    # Determine employee type: ~20% contractors, ~80% employees
    # Use deterministic assignment based on index for reproducibility
    $isContractor = ($Index % 5) -eq 0
    $employeeType = if ($isContractor) { "Contractor" } else { "Employee" }

    # Assign company: Employees work for Panoply, contractors come from partner companies
    # Contractors are distributed across the 5 partner companies deterministically
    $company = if ($isContractor) {
        $partnerIndex = ($Index / 5) % $partnerCompanies.Count
        $partnerCompanies[$partnerIndex]
    } else {
        $mainCompany
    }

    # Calculate account expiry date
    # - All contractors: 1 week to 12 months in the future
    # - ~15% of employees (those with resignations): 1 week to 3 months in the future
    # - Other employees: no expiry (null)
    #
    # Base date is a fixed epoch (not Get-Date) so CSV generation is byte-deterministic across runs,
    # which is what makes the CSV cache (Get-OrGenerate-TestCSV.ps1) safe. Any call site that needs a
    # "from-now" offset should compute it against Get-Date itself.
    # Chosen well into the future so that expiry dates derived from (epoch + 7..365 days) remain
    # future-dated for the foreseeable life of this test suite.
    $accountExpires = $null
    $now = [DateTime]::new(2030, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)

    if ($isContractor) {
        # Contractors: expiry between 1 week and 12 months
        # Use index to distribute expiry dates across the range
        $minDays = 7
        $maxDays = 365
        $daysToAdd = $minDays + (($Index * 17) % ($maxDays - $minDays))
        $accountExpires = $now.AddDays($daysToAdd)
    }
    elseif (($Index % 7) -eq 3) {
        # ~15% of employees have resignations (those where index % 7 == 3)
        # Expiry between 1 week and 3 months
        $minDays = 7
        $maxDays = 90
        $daysToAdd = $minDays + (($Index * 13) % ($maxDays - $minDays))
        $accountExpires = $now.AddDays($daysToAdd)
    }

    # Assign pronouns to ~25% of users (deterministic based on index)
    # Use modulo 4 to get exactly 25% coverage
    $pronouns = if (($Index % 4) -eq 0) {
        $pronounOptions[$Index % $pronounOptions.Count]
    } else {
        $null
    }

    return @{
        FirstName = $firstName
        LastName = $lastName
        SamAccountName = $samAccountName
        Email = $email
        Department = $department
        Title = $title
        HrId = $hrId
        EmployeeId = $employeeId
        DisplayName = $displayName
        EmployeeType = $employeeType
        Company = $company
        AccountExpires = $accountExpires
        Pronouns = $pronouns
    }
}

function Limit-ActiveDirectorySamAccountName {
    <#
    .SYNOPSIS
        Shortens a New-TestUser account name to Active Directory's 20-character sAMAccountName limit.

    .DESCRIPTION
        Active Directory refuses a longer sAMAccountName (00000523); Samba AD and the RFC directories accept
        one. New-TestUser ends every name with its index, so the name is cut before the index and the index
        kept, which keeps it unique. A name already within the limit is returned unchanged.
    #>
    [OutputType([string])]
    param(
        [Parameter(Mandatory = $true)]
        [string]$SamAccountName,

        [Parameter(Mandatory = $true)]
        [int]$Index
    )

    $limit = 20
    if ($SamAccountName.Length -le $limit) {
        return $SamAccountName
    }

    $suffix = [string]$Index
    return $SamAccountName.Substring(0, $limit - $suffix.Length) + $suffix
}

function Limit-HrFeedAccountNames {
    <#
    .SYNOPSIS
        Shortens every samAccountName in an HR feed to Active Directory's 20-character limit, keeping each one's index.

    .DESCRIPTION
        For a scenario that flows the feed's samAccountName to sAMAccountName unchanged on Active Directory (Scenario
        034 composes Setup-Scenario-001.ps1 that way). New-TestUser ends every name with its index, so
        Limit-ActiveDirectorySamAccountName cuts the name before it and the names stay unique. A User Principal Name
        built from the old name is rebuilt from the new one. A long name with no index is refused, because cutting it
        could make it someone else's. Rewrites the file only when a name changed.

    .OUTPUTS
        The number of names shortened.
    #>
    [OutputType([int])]
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    $rows = @(Import-Csv -LiteralPath $Path)
    $shortened = 0
    foreach ($row in $rows | Where-Object { $_.samAccountName.Length -gt 20 }) {
        if ($row.samAccountName -notmatch '(\d+)$') {
            throw "The HR feed's samAccountName '$($row.samAccountName)' is longer than Active Directory's 20 characters and ends with no index to keep it unique."
        }

        $old = $row.samAccountName
        $row.samAccountName = Limit-ActiveDirectorySamAccountName -SamAccountName $old -Index ([int]$Matches[1])
        if ($row.PSObject.Properties['userPrincipalName'] -and $row.userPrincipalName -like "$old@*") {
            $row.userPrincipalName = $row.samAccountName + $row.userPrincipalName.Substring($old.Length)
        }
        $shortened++
    }

    if ($shortened -gt 0) {
        $rows | Export-Csv -LiteralPath $Path -NoTypeInformation -Encoding UTF8
    }
    return $shortened
}

function Get-DisplayNameExpression {
    <#
    .SYNOPSIS
        The import expression that builds the Metaverse Display Name from a source's first and last names.
    #>
    [OutputType([string])]
    param(
        [Parameter(Mandatory = $true)]
        [string]$FirstNameAttribute,

        [Parameter(Mandatory = $true)]
        [string]$LastNameAttribute
    )

    return "cs[""$FirstNameAttribute""] + "" "" + cs[""$LastNameAttribute""]"
}

function Add-DisplayNameExpressionMapping {
    <#
    .SYNOPSIS
        Gives an import Synchronisation Rule a Display Name built from the source's first and last names.

    .DESCRIPTION
        Display Name is derived, as identity systems commonly derive it, rather than taken from a source's
        displayName column. A missing first or last name fails the mapping (FailMapping): the object is
        reported in error and keeps its Display Name, rather than taking "Ada " or an empty value that the
        directories' CN expressions would turn into a malformed Distinguished Name. A rule that already flows
        into Display Name is left as it is, so setup stays repeatable.
    #>
    param(
        [Parameter(Mandatory = $true)]
        $SyncRuleId,

        [Parameter(Mandatory = $true)]
        $DisplayNameAttributeId,

        [Parameter(Mandatory = $true)]
        [string]$FirstNameAttribute,

        [Parameter(Mandatory = $true)]
        [string]$LastNameAttribute
    )

    $existing = @(Get-JIMSyncRuleMapping -SyncRuleId $SyncRuleId) |
        Where-Object { $_.targetMetaverseAttributeId -eq $DisplayNameAttributeId }
    if ($existing) {
        Write-Host "  Display Name mapping already exists; leaving it as configured" -ForegroundColor Gray
        return
    }

    $expression = Get-DisplayNameExpression -FirstNameAttribute $FirstNameAttribute -LastNameAttribute $LastNameAttribute
    New-JIMSyncRuleMapping -SyncRuleId $SyncRuleId `
        -TargetMetaverseAttributeId $DisplayNameAttributeId `
        -Expression $expression `
        -MissingInputBehaviour FailMapping | Out-Null
    Write-Host "  ✓ Display Name mapping created ($expression, FailMapping)" -ForegroundColor Green
}

function Split-TestDisplayName {
    <#
    .SYNOPSIS
        Splits a test user's display name into the first and last names that rebuild it.

    .DESCRIPTION
        Display Name is derived from first and last names (Get-DisplayNameExpression), so a test user given a
        display name must carry names that rejoin to exactly it. Everything before the last space is the first
        name, so "Test WLCD Recall" stays whole.
    #>
    [OutputType([hashtable])]
    param(
        [Parameter(Mandatory = $true)]
        [string]$DisplayName
    )

    $lastSpace = $DisplayName.LastIndexOf(' ')
    if ($lastSpace -lt 1) {
        throw "Split-TestDisplayName: '$DisplayName' has no space, so no first and last name rebuild it."
    }

    return @{
        FirstName = $DisplayName.Substring(0, $lastSpace)
        LastName  = $DisplayName.Substring($lastSpace + 1)
    }
}

function Set-TestUserDisplayName {
    <#
    .SYNOPSIS
        Gives a New-TestUser user a display name, with the first and last names that rebuild it.
    #>
    # Changes only the in-memory test user it is given; there is no system state to confirm.
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseShouldProcessForStateChangingFunctions', '')]
    param(
        [Parameter(Mandatory = $true)]
        [hashtable]$User,

        [Parameter(Mandatory = $true)]
        [string]$DisplayName
    )

    $names = Split-TestDisplayName -DisplayName $DisplayName
    $User.DisplayName = $DisplayName
    $User.FirstName = $names.FirstName
    $User.LastName = $names.LastName
}

function Get-RandomSubset {
    <#
    .SYNOPSIS
        Get a random subset of items from an array
    #>
    param(
        [Parameter(Mandatory=$true)]
        [array]$Items,

        [Parameter(Mandatory=$true)]
        [int]$Count
    )

    if ($Count -ge $Items.Length) {
        return $Items
    }

    $shuffled = $Items | Sort-Object { Get-Random }
    return $shuffled[0..($Count - 1)]
}

# Progress bar functions for visual feedback during long operations

$script:ConnectorVolumeHelperImage = 'busybox:1.37.0'
# The connector-volume audit sidecar's image (Start-ConnectorVolumeAuditor).
$script:VolumeAuditImage = 'alpine:3.20'

function Get-IntegrationHelperImages {
    <#
    .SYNOPSIS
        The pinned images the harness runs its throwaway helper containers from.

    .DESCRIPTION
        The lab workflows pull these once, with a retry, before a run starts. The prune between scenarios must keep
        them (Invoke-ImagePrunePreservingSnapshots): without them, the next scenario's first helper pulls them again
        from Docker Hub, and a refusal there (a 502 on 2026-12-19, #3340) fails a scenario that has tested nothing.
    #>
    param()

    @($script:ConnectorVolumeHelperImage, $script:VolumeAuditImage)
}

function Invoke-ImagePrunePreservingSnapshots {
    <#
    .SYNOPSIS
        Remove unused images, keeping the directory snapshot and build images and the harness's helper images.

    .DESCRIPTION
        `docker image prune --filter "label!=X"` with several filters is broken: it deletes labelled images despite
        the exclusion. So this collects the IDs of the images to keep, removes every other image, then prunes what is
        left dangling. An image a container is using cannot be removed and is left as it is.

        Kept: images carrying a snapshot or build-hash label (rebuilding them takes minutes), and the helper images
        from Get-IntegrationHelperImages (#3340).

    .OUTPUTS
        The output of the docker commands, which the caller searches for "Total reclaimed space".
    #>
    param()

    $labels = @("jim.samba.snapshot-hash", "jim.samba.build-hash", "jim.openldap.snapshot-hash", "jim.openldap.build-hash", "jim.dirsrv.snapshot-hash", "jim.dirsrv.build-hash")
    $preserveIds = @()
    foreach ($label in $labels) {
        $ids = docker images --filter "label=$label" -q 2>$null
        if ($ids) { $preserveIds += $ids }
    }
    foreach ($image in Get-IntegrationHelperImages) {
        $ids = docker images -q $image 2>$null
        if ($ids) { $preserveIds += $ids }
    }
    # Wrap with @(...) so that when nothing is kept the pipeline yields an empty array rather than $null; under
    # Set-StrictMode -Version Latest, $null.Count throws and would abort the clean-up on an otherwise green run.
    $preserveIds = @($preserveIds | Sort-Object -Unique | Where-Object { $_ -ne "" })

    if ($preserveIds.Count -eq 0) {
        $result = docker image prune -af 2>&1
        return $result
    }

    # Get all image IDs, subtract the ones to preserve, remove the rest
    $allIds = docker images -a -q 2>$null | Sort-Object -Unique
    $removeIds = @($allIds | Where-Object { $_ -and $_ -notin $preserveIds })

    $result = @()
    if ($removeIds.Count -gt 0) {
        $result += docker rmi -f $removeIds 2>&1
    }
    # Clean up any remaining dangling images
    $result += docker image prune -f 2>&1
    return $result
}

function Invoke-DockerProcess {
    <#
    .SYNOPSIS
        Run docker with the given arguments, keeping its stdout and stderr apart.

    .OUTPUTS
        An object with ExitCode, Stdout and Stderr.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments
    )

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = 'docker'
    foreach ($argument in $Arguments) {
        $psi.ArgumentList.Add($argument)
    }
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true

    $proc = [System.Diagnostics.Process]::Start($psi)
    try {
        # Read stderr asynchronously so a helper that fills one pipe cannot deadlock against the other.
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        $stdout = $proc.StandardOutput.ReadToEnd()
        $proc.WaitForExit()
        [pscustomobject]@{
            ExitCode = $proc.ExitCode
            Stdout   = $stdout
            Stderr   = $stderrTask.GetAwaiter().GetResult()
        }
    }
    finally {
        $proc.Dispose()
    }
}

function Invoke-DockerRunWithRefusalRetry {
    <#
    .SYNOPSIS
        Run a `docker run` helper, and run it once more if Docker itself refused to start it.

    .DESCRIPTION
        `docker run` exits 125 when Docker fails before the container runs: the daemon refused to create it, or the
        image was missing and the registry refused the pull (Docker Hub answered 502 on 2026-12-19, #3340). That is
        not the helper's command failing, and it is usually transient, so this says why on the console, waits, and
        tries once more. Any other exit code is the command's own result and is returned as it is. The helper must be
        safe to run twice.

    .PARAMETER Attempt
        Runs the helper once and returns an object with ExitCode, Stdout and Stderr (see Invoke-DockerProcess).

    .PARAMETER Description
        What the helper does, for the console line, e.g. "seeding 4 file(s) into jim-connector-files-volume".

    .PARAMETER RetryDelaySeconds
        How long to wait before the second attempt.

    .OUTPUTS
        The result of the last attempt.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [scriptblock]$Attempt,

        [Parameter(Mandatory = $true)]
        [string]$Description,

        [int]$RetryDelaySeconds = 15
    )

    $result = & $Attempt
    if ($result.ExitCode -eq 125) {
        $reason = "$($result.Stderr)".Trim() -replace '\s*\r?\n\s*', ' '
        Write-Host "  Docker refused to start the helper container for $Description (exit code 125): $reason. Trying once more in $RetryDelaySeconds s." -ForegroundColor Yellow
        Start-Sleep -Seconds $RetryDelaySeconds
        $result = & $Attempt
    }
    $result
}

function Clear-ConnectorFilesVolume {
    <#
    .SYNOPSIS
        Empty the contents of jim-connector-files-volume in place.

    .DESCRIPTION
        `docker compose down -v` cannot delete jim-connector-files-volume while
        samba-ad-primary / openldap-primary (started from test/integration/docker/docker-compose.integration-tests.yml
        and kept alive across scenarios in -Scenario All mode) hold it open. Without an
        in-place wipe the volume silently persists between runs and accumulates stale files.

        This helper launches a throwaway container from the jim.worker image (already pulled,
        no extra network fetch) with default (non-restricted) capabilities, mounts the volume,
        and rm -rf's its contents as root. This is safe to call whether jim.worker is running
        or not; falls back to the compose-project image name when the container isn't up.

        The same container then counts what is left, and the helper throws, naming the volume, when the
        wipe could not run or anything remains (#2056): a scenario that starts with the previous
        scenario's files is not a clean run, and the reset must not carry on as though it were.

        Called by Remove-ConnectorFilesVolume, from the reset in Step 1 of Run-IntegrationTests.ps1, when something
        still holds the volume.
    #>
    param()

    $lane = Get-IntegrationLane
    $workerImage = (docker inspect $lane.WorkerContainer --format '{{.Config.Image}}' 2>$null)
    if (-not $workerImage) {
        # Fall back to the compose-project image name if the container isn't up.
        $workerImage = 'jim-worker'
    }

    Write-Host "  Emptying $($lane.ConnectorFilesVolume) contents (via throwaway $workerImage container)..." -ForegroundColor Gray
    $output = @(docker run --rm --user 0 --entrypoint sh `
        -v "$($lane.ConnectorFilesVolume):/vol" $workerImage `
        -c 'rm -rf /vol/* /vol/.[!.]* 2>/dev/null; ls -A /vol | wc -l' 2>&1)
    if ($LASTEXITCODE -ne 0) {
        throw "Could not empty $($lane.ConnectorFilesVolume) (exit code $LASTEXITCODE): $($output -join ' ')"
    }

    $remaining = "$($output | Select-Object -Last 1)".Trim()
    if ($remaining -ne '0') {
        throw "$($lane.ConnectorFilesVolume) still holds $remaining entries after being emptied, so the next scenario would not start clean."
    }
}

function Remove-ConnectorFilesVolume {
    <#
    .SYNOPSIS
        Remove this lane's connector files volume, wiping it in place when something still holds it.

    .DESCRIPTION
        Run-IntegrationTests.ps1 Step 1 force-removes the stack's containers first, so the volume normally goes
        outright. When it cannot (a container from an unrelated Docker project still mounts it),
        Clear-ConnectorFilesVolume empties it in place so the next scenario does not inherit stale files, and stops
        the run if even that fails. A volume that does not exist yet, as on a fresh host, needs neither: there is
        nothing to wipe, and the worker image the wipe runs on is not built until Step 2 (#2056).
    #>
    param()

    $lane = Get-IntegrationLane
    docker volume inspect $lane.ConnectorFilesVolume 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) {
        return
    }

    $rmResult = docker volume rm $lane.ConnectorFilesVolume 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Host "  $($lane.ConnectorFilesVolume) could not be removed ($rmResult); wiping in place instead..." -ForegroundColor Gray
        Clear-ConnectorFilesVolume
    }
}

function Get-UnexpectedComposeResourcesInUse {
    <#
    .SYNOPSIS
        The "still in use" lines from a `docker compose down` naming anything other than the resources expected
        to stay in use (#2056).

    .DESCRIPTION
        The directory containers keep the lane's network and connector files volume in use across scenarios
        by design, so `docker compose down -v` reports both as "Resource is still in use" on every reset;
        Clear-ConnectorFilesVolume has already emptied the volume, and the network is reused as it is. Anything
        else still in use is held by something outside the integration stack, and is worth a warning. Names are
        matched exactly, so a lane never excuses another lane's resources; an in-use line with no readable name
        is returned too.

    .PARAMETER DownOutput
        The command's output, as `2>&1` captures it: strings, error records, or both.

    .PARAMETER ExpectedInUse
        The network and volume names expected to stay in use.
    #>
    param(
        [AllowEmptyCollection()][object[]]$DownOutput,
        [string[]]$ExpectedInUse
    )

    foreach ($line in @($DownOutput | ForEach-Object { "$_" } | Where-Object { $_ -match 'Resource is still in use' })) {
        $isExpected = $line -match '(?:Network|Volume)\s+(?<name>\S+)\s+Resource is still in use' -and $ExpectedInUse -ccontains $Matches['name']
        if (-not $isExpected) {
            $line.Trim()
        }
    }
}

function Write-FilesToConnectorVolume {
    <#
    .SYNOPSIS
        Copy one or more host files into the jim-connector-files-volume in a single rootless docker run.

    .DESCRIPTION
        Mounts the shared jim-connector-files-volume and the host source directory into a throwaway
        busybox container running as UID 1654, then copies the requested files in one shot. Files
        land owned by UID 1654 (the `app` user in jim.worker) because that is the UID doing the
        writes; no `chown` and no root is required in the pipeline.

        This replaces the per-file `docker exec -i -u app jim.worker tee ...` streaming pattern.
        For bulk seeding (e.g. the four CSVs in Step 5 of the integration harness) this cuts
        Scale100k50Groups Step 5 from ~15-25 s to ~1-3 s by eliminating the per-file docker exec round-
        trips and the PowerShell-pipe-over-stdin transfer.

        Correctness notes:
          - Each destination is removed via `rm -f` before the copy. Busybox `cp` overwrites
            contents in place rather than unlinking, so `rm -f` preserves the fresh-inode
            guarantee of the old implementation (defends against stale files owned by a
            different UID written e.g. via Samba/OpenLDAP).
          - Destination paths are passed through a generated shell script, not as `docker run`
            argv, so paths with spaces or special characters are safe provided they do not
            contain single quotes. CSV filenames never do.
          - The host source directory is bind-mounted read-only.

    .PARAMETER SourceDir
        Host directory containing all source files. Bind-mounted read-only into the helper
        container at /src.

    .PARAMETER Files
        Array of hashtables, each with:
          - SourceFile: filename (not path) inside $SourceDir
          - DestinationPath: absolute path inside the container volume, e.g.
            /connector-files/test-data/hr-users.csv

    .EXAMPLE
        Write-FilesToConnectorVolume -SourceDir $outputPath -Files @(
            @{ SourceFile = 'hr-users.csv';    DestinationPath = '/connector-files/test-data/hr-users.csv' }
            @{ SourceFile = 'departments.csv'; DestinationPath = '/connector-files/test-data/departments.csv' }
        )
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$SourceDir,

        [Parameter(Mandatory=$true)]
        [hashtable[]]$Files
    )

    if (-not (Test-Path -Path $SourceDir -PathType Container)) {
        throw "Source directory not found: $SourceDir"
    }

    if ($Files.Count -eq 0) {
        throw "Write-FilesToConnectorVolume called with no files."
    }

    $resolvedSourceDir = (Resolve-Path -Path $SourceDir).Path
    if ([System.IO.Path]::DirectorySeparatorChar -eq '\') {
        $resolvedSourceDir = $resolvedSourceDir.Replace('\','/')
    }

    # Caller provenance: captured once per call and used in three places —
    #   (a) the DarkGray breadcrumb line in the scenario transcript,
    #   (b) the .last-seed file inside the volume (for post-mortem forensics when
    #       a scenario transcript doesn't show the call, e.g. stray out-of-band writer),
    #   (c) failure messages so the throw points at the caller, not just the helper.
    $stack = Get-PSCallStack
    $callerScript = if ($stack.Count -ge 2 -and $stack[1].ScriptName) {
        Split-Path -Leaf $stack[1].ScriptName
    } else { '<unknown>' }
    $callerLine = if ($stack.Count -ge 2) { $stack[1].ScriptLineNumber } else { 0 }
    $callerCmd = if ($stack.Count -ge 2) { $stack[1].Command } else { '<unknown>' }
    $callerInfo = "${callerScript}:${callerLine} (${callerCmd})"

    # Capture expected per-file sizes on host now so we can verify post-copy that
    # what's in the volume matches what we asked busybox to copy. This catches two
    # failure modes: (1) a silent short-read / truncation in the cp path, and (2)
    # any out-of-band overwriter between this call's return and the caller's
    # first read. (1) is diagnosed immediately by the throw below; (2) requires
    # the caller to re-check later via Assert-ConnectorVolumeCsvParity.
    $expectedSizes = @{}
    $totalBytes = 0L

    # Collect destination metadata and build the copy script in one pass.
    $destDirs = [System.Collections.Generic.HashSet[string]]::new()
    $shellScript = [System.Text.StringBuilder]::new()
    $null = $shellScript.AppendLine('set -e')

    foreach ($entry in $Files) {
        $sourceFile = [string]$entry.SourceFile
        $destPath   = [string]$entry.DestinationPath

        if (-not $sourceFile) {
            throw "Write-FilesToConnectorVolume: entry is missing SourceFile. (caller: $callerInfo)"
        }
        if (-not $destPath) {
            throw "Write-FilesToConnectorVolume: entry is missing DestinationPath. (caller: $callerInfo)"
        }
        if (-not $destPath.StartsWith('/')) {
            throw "DestinationPath must be absolute (got '$destPath'). (caller: $callerInfo)"
        }
        if ($sourceFile -match '[\\/]') {
            throw "SourceFile must be a filename, not a path (got '$sourceFile'). Set SourceDir to the containing directory. (caller: $callerInfo)"
        }
        if ($sourceFile -match "'" -or $destPath -match "'") {
            throw "Write-FilesToConnectorVolume does not support paths containing single quotes. (caller: $callerInfo)"
        }

        $hostFile = Join-Path $resolvedSourceDir $sourceFile
        if (-not (Test-Path -Path $hostFile -PathType Leaf)) {
            throw "Source file not found: $hostFile (caller: $callerInfo)"
        }

        $sourceSize = (Get-Item -LiteralPath $hostFile).Length
        $expectedSizes[$destPath] = $sourceSize
        $totalBytes += $sourceSize

        $destDir = [System.IO.Path]::GetDirectoryName($destPath).Replace('\','/')
        if ($destDir -and $destDir -ne '/') {
            $null = $destDirs.Add($destDir)
        }

        # rm -f guarantees a fresh inode even if a stale file owned by a different
        # UID is already at the destination (e.g. from a previous run or a parallel
        # Samba/OpenLDAP write path). cp --remove-destination would be tidier but
        # busybox cp doesn't ship that flag; the explicit rm is portable.
        $null = $shellScript.AppendLine("rm -f '$destPath'")
        $null = $shellScript.AppendLine("cp '/src/$sourceFile' '$destPath'")
    }

    # Breadcrumb: prints to the transcript so a reader can see exactly which
    # script and line issued every seed, plus the payload shape. Intentionally
    # short so it doesn't clutter normal runs.
    Write-Host "  [seed] $callerInfo -> $($Files.Count) file(s), $totalBytes bytes from $resolvedSourceDir" -ForegroundColor DarkGray

    # .last-seed breadcrumb written INSIDE the container at the top of the shell
    # script. If the volume is ever found with unexpected contents, `docker exec
    # jim.worker cat /connector-files/.last-seed` reports the timestamp, the
    # PowerShell PID ($env:JIM_SEED_CALLER_PID), the caller location, and the
    # destination list. This catches out-of-band writers whose transcripts we
    # don't control — the .last-seed reflects whatever wrote the volume most
    # recently, regardless of which session ran it.
    $mkdirScript = [System.Text.StringBuilder]::new()
    foreach ($d in $destDirs) {
        $null = $mkdirScript.AppendLine("mkdir -p '$d'")
    }

    $destList = ($Files | ForEach-Object { $_.DestinationPath }) -join ' '
    $headerScript = [System.Text.StringBuilder]::new()
    # Use printf-with-literal-strings so no variable expansion happens on content
    # coming from PowerShell; caller_pid is injected via env, the rest are literals.
    $null = $headerScript.AppendLine('set -e')
    $null = $headerScript.AppendLine("printf '%s pid=%d ppid=%d caller_pid=%s caller=%s bytes=%d files=%s\n' `"`$(date -Iseconds)`" `$`$ `"`${PPID}`" `"`${JIM_SEED_CALLER_PID:-unset}`" '$callerInfo' '$totalBytes' '$destList' > /connector-files/.last-seed")

    # Prepend header + mkdirs so provenance is captured even if a later cp fails,
    # and directories exist before cp runs.
    $fullScript = $headerScript.ToString() + $mkdirScript.ToString() + $shellScript.ToString()

    $mountSpec = "${resolvedSourceDir}:/src:ro"
    $volumeName = (Get-IntegrationLane).ConnectorFilesVolume
    $volumeMount = "${volumeName}:/connector-files"

    # Expose the PowerShell PID to the shell so .last-seed records it — useful
    # when multiple pwsh sessions could contend for the same volume.
    $copyArguments = @(
        'run', '--rm',
        '-e', "JIM_SEED_CALLER_PID=$PID",
        '--user', '1654:1654',
        '-v', $volumeMount,
        '-v', $mountSpec,
        $script:ConnectorVolumeHelperImage,
        'sh', '-c', $fullScript
    )
    # Safe to run twice: the script removes each destination before copying it.
    $copy = Invoke-DockerRunWithRefusalRetry -Description "seeding $($Files.Count) file(s) into $volumeName" `
        -Attempt { Invoke-DockerProcess -Arguments $copyArguments }
    if ($copy.ExitCode -ne 0) {
        $fileList = ($Files | ForEach-Object { $_.DestinationPath }) -join ', '
        $hint = ''
        if ($copy.Stderr -match 'Permission denied') {
            $hint = " This usually means a destination file or its parent directory is owned by a UID other than 1654 (e.g. from a past 'docker cp' into the volume). Reset the volume with 'docker volume rm jim-connector-files-volume' after stopping jim.worker / jim.web, or chown the affected path from a root-privileged sidecar."
        }
        elseif ($copy.ExitCode -eq 125) {
            $hint = " Exit code 125 is Docker failing before the container ran (refused twice), not the copy; its reason is the stderr below."
        }
        throw "docker run helper (image $script:ConnectorVolumeHelperImage) failed with exit code $($copy.ExitCode) while seeding [$fileList] from $callerInfo.$hint stderr: $($copy.Stderr). stdout: $($copy.Stdout)"
    }

    # Post-seed size verification. Stat every destination inside the volume and
    # compare against the host source size captured above. A mismatch here would
    # mean the cp path did something weird (short read, silent partial write),
    # or — if sizes match now but diverge later — that a subsequent out-of-band
    # writer overwrote the file. Either way, fail fast and loudly so the hour-
    # long sync downstream doesn't proceed on corrupted input.
    $statPaths = ($Files | ForEach-Object { "'$($_.DestinationPath)'" }) -join ' '
    $statScript = "for f in $statPaths; do printf '%s %s\n' `"`$f`" `"`$(stat -c '%s' `"`$f`")`"; done"
    $statArguments = @(
        'run', '--rm',
        '--user', '1654:1654',
        '-v', $volumeMount,
        $script:ConnectorVolumeHelperImage,
        'sh', '-c', $statScript
    )
    $stat = Invoke-DockerRunWithRefusalRetry -Description "checking the seeded files' sizes in $volumeName" `
        -Attempt { Invoke-DockerProcess -Arguments $statArguments }
    if ($stat.ExitCode -ne 0) {
        throw "Post-seed verification failed: stat helper exited $($stat.ExitCode). stderr: $($stat.Stderr). stdout: $($stat.Stdout). Caller: $callerInfo"
    }

    $mismatches = @()
    foreach ($line in ($stat.Stdout -split "`n")) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $parts = $line.Trim() -split '\s+', 2
        if ($parts.Count -ne 2) { continue }
        $path = $parts[0]
        $actual = [int64]$parts[1]
        $expected = $expectedSizes[$path]
        if ($null -eq $expected) { continue }
        if ($actual -ne $expected) {
            $mismatches += "  ${path}: host=$expected bytes, volume=$actual bytes"
        }
    }

    if ($mismatches.Count -gt 0) {
        $details = $mismatches -join "`n"
        throw @"
Post-seed size verification detected corruption. Caller: $callerInfo
Source dir: $resolvedSourceDir
Mismatches:
$details
The File connector will read truncated data. Investigate the seed path (busybox cp
failure, bind-mount issue) or any out-of-band writer to jim-connector-files-volume
BEFORE re-running (root cause will recur on retry).
"@
    }
}

function Write-FileToConnectorVolume {
    <#
    .SYNOPSIS
        Copy a single host file into /connector-files inside the shared volume with correct ownership.

    .DESCRIPTION
        Thin wrapper around Write-FilesToConnectorVolume for call sites that only need to write
        one file. See Write-FilesToConnectorVolume for the full design rationale.

    .PARAMETER SourcePath
        Host path to the file to copy in.

    .PARAMETER DestinationPath
        Absolute path inside the container, e.g. /connector-files/test-data/hr-users.csv.
        The parent directory is created if missing.

    .EXAMPLE
        Write-FileToConnectorVolume -SourcePath $csvPath -DestinationPath /connector-files/test-data/hr-users.csv
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$SourcePath,

        [Parameter(Mandatory=$true)]
        [string]$DestinationPath
    )

    if (-not (Test-Path -Path $SourcePath -PathType Leaf)) {
        throw "Source file not found: $SourcePath"
    }

    $sourceDir  = [System.IO.Path]::GetDirectoryName($SourcePath)
    $sourceFile = [System.IO.Path]::GetFileName($SourcePath)

    Write-FilesToConnectorVolume -SourceDir $sourceDir -Files @(
        @{ SourceFile = $sourceFile; DestinationPath = $DestinationPath }
    )
}

function Copy-CsvToConnectorFiles {
    <#
    .SYNOPSIS
        Seed a CSV file into /connector-files/test-data/ with correct ownership.

    .DESCRIPTION
        Thin wrapper around Write-FileToConnectorVolume that defaults the destination
        to /connector-files/test-data/<SourceBasename>. Preserved for backwards
        compatibility with existing scenario scripts; new callers can use
        Write-FileToConnectorVolume directly when they need a non-standard destination.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$SourcePath,

        [Parameter(Mandatory=$false)]
        [string]$DestinationName
    )

    if (-not $DestinationName) {
        $DestinationName = [System.IO.Path]::GetFileName($SourcePath)
    }

    Write-FileToConnectorVolume -SourcePath $SourcePath -DestinationPath "/connector-files/test-data/$DestinationName"
}

function Assert-ConnectorVolumeCsvParity {
    <#
    .SYNOPSIS
        Verify volume CSV file sizes match host expectations; throw on divergence.

    .DESCRIPTION
        Defence-in-depth check meant to run immediately before a CSV-consuming run
        profile fires. Write-FilesToConnectorVolume already verifies sizes at seed
        time; this helper catches the narrower failure mode where the volume was
        seeded correctly but something truncated the file between seed and read
        (the 08:47:22 Scale100k50Groups incident we investigated).

        On mismatch, throws with the container path, expected (host) size, and
        actual (volume) size so the transcript captures exactly which file
        diverged. Also reads /connector-files/.last-seed from the volume and
        surfaces its contents — that file records the most recent seeder's PID,
        caller, and payload, so the failure message points at the out-of-band
        writer if one exists.

    .PARAMETER Pairs
        Array of hashtables each with HostPath (absolute host path to the file
        we SHOULD be reading) and ContainerPath (absolute /connector-files path
        inside the volume). All files listed are checked in a single docker exec.

    .EXAMPLE
        Assert-ConnectorVolumeCsvParity -Pairs @(
            @{ HostPath = "$testDataPath/hr-users.csv";         ContainerPath = '/connector-files/test-data/hr-users.csv' }
            @{ HostPath = "$testDataPath/training-records.csv"; ContainerPath = '/connector-files/test-data/training-records.csv' }
        )
    #>
    param(
        [Parameter(Mandatory=$true)]
        [hashtable[]]$Pairs
    )

    if ($Pairs.Count -eq 0) { return }

    foreach ($p in $Pairs) {
        if (-not $p.HostPath -or -not $p.ContainerPath) {
            throw "Assert-ConnectorVolumeCsvParity: each pair must have HostPath and ContainerPath."
        }
        if (-not (Test-Path -Path $p.HostPath -PathType Leaf)) {
            throw "Assert-ConnectorVolumeCsvParity: host file not found: $($p.HostPath)"
        }
    }

    # Build a single shell command that prints "<path> <size>" per container path.
    # Running one docker exec is meaningfully cheaper than one per file when this
    # helper is called before every CSV-consuming run profile.
    $containerPaths = ($Pairs | ForEach-Object { "'$($_.ContainerPath)'" }) -join ' '
    $statCmd = "for f in $containerPaths; do printf '%s %s\n' `"`$f`" `"`$(stat -c '%s' `"`$f`" 2>/dev/null || echo MISSING)`"; done"

    $workerContainer = (Get-IntegrationLane).WorkerContainer
    $statOutput = & docker exec $workerContainer sh -c $statCmd 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Assert-ConnectorVolumeCsvParity: docker exec $workerContainer failed: $statOutput"
    }

    $actualByPath = @{}
    foreach ($line in ($statOutput -split "`n")) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $parts = $line.Trim() -split '\s+', 2
        if ($parts.Count -ne 2) { continue }
        $actualByPath[$parts[0]] = $parts[1]
    }

    $mismatches = @()
    foreach ($p in $Pairs) {
        $expected = (Get-Item -LiteralPath $p.HostPath).Length
        $actualRaw = $actualByPath[$p.ContainerPath]
        if ($null -eq $actualRaw -or $actualRaw -eq 'MISSING') {
            $mismatches += "  $($p.ContainerPath): host=$expected bytes, volume=MISSING"
            continue
        }
        $actual = [int64]$actualRaw
        if ($actual -ne $expected) {
            $mismatches += "  $($p.ContainerPath): host=$expected bytes, volume=$actual bytes"
        }
    }

    if ($mismatches.Count -eq 0) { return }

    # Divergence detected — grab the .last-seed breadcrumb and fail loudly.
    $lastSeed = & docker exec $workerContainer sh -c 'cat /connector-files/.last-seed 2>/dev/null || echo "(.last-seed not present)"' 2>&1
    $details = $mismatches -join "`n"
    throw @"
Connector volume CSV parity check FAILED. One or more files have diverged from the
host source between the most recent seed and this read. Do not proceed with the
pending run profile — the File connector will read truncated or stale data.

Mismatches:
$details

Most recent seed provenance (from /connector-files/.last-seed):
  $lastSeed

Next steps:
  - Check for stray pwsh sessions / background jobs that might have issued another seed.
  - Grep the scenario transcript for '[seed]' lines between the last good read and now.
  - docker exec jim.worker ls -la /connector-files/test-data to see current file state.
"@
}

function Write-ProgressBar {
    <#
    .SYNOPSIS
        Write a progress bar to the console

    .DESCRIPTION
        Displays a visual progress bar with percentage, elapsed time, and optional ETA.
        Uses carriage return to update in place.

    .PARAMETER Activity
        The activity being performed (shown above the bar)

    .PARAMETER Status
        Current status message (shown on the bar line)

    .PARAMETER PercentComplete
        Percentage complete (0-100)

    .PARAMETER SecondsElapsed
        Seconds elapsed since operation started

    .PARAMETER ShowETA
        Whether to show estimated time remaining
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$Activity,

        [Parameter(Mandatory=$false)]
        [string]$Status = "",

        [Parameter(Mandatory=$true)]
        [int]$PercentComplete,

        [Parameter(Mandatory=$false)]
        [int]$SecondsElapsed = 0,

        [Parameter(Mandatory=$false)]
        [switch]$ShowETA
    )

    # Clamp percentage to 0-100
    $PercentComplete = [Math]::Max(0, [Math]::Min(100, $PercentComplete))

    # Calculate bar width (leave room for percentage and time)
    $barWidth = 30
    $filledWidth = [Math]::Floor($barWidth * $PercentComplete / 100)
    $emptyWidth = $barWidth - $filledWidth

    # Build the bar
    $filled = "█" * $filledWidth
    $empty = "░" * $emptyWidth
    $bar = "[$filled$empty]"

    # Format elapsed time
    $elapsed = ""
    if ($SecondsElapsed -gt 0) {
        $ts = [TimeSpan]::FromSeconds($SecondsElapsed)
        $elapsed = " {0:mm\:ss}" -f $ts
    }

    # Calculate ETA
    $eta = ""
    if ($ShowETA -and $PercentComplete -gt 0 -and $PercentComplete -lt 100 -and $SecondsElapsed -gt 0) {
        $estimatedTotal = $SecondsElapsed / ($PercentComplete / 100)
        $remaining = $estimatedTotal - $SecondsElapsed
        if ($remaining -gt 0) {
            $ts = [TimeSpan]::FromSeconds($remaining)
            $eta = " ETA: {0:mm\:ss}" -f $ts
        }
    }

    # Build status line
    $statusText = if ($Status) { " $Status" } else { "" }
    $line = "`r  $bar $PercentComplete%$elapsed$eta$statusText"

    # Pad to clear any previous longer text
    $line = $line.PadRight(100)

    Write-Host $line -NoNewline -ForegroundColor Cyan
}

function Complete-ProgressBar {
    <#
    .SYNOPSIS
        Complete a progress bar and move to next line

    .PARAMETER Success
        Whether the operation succeeded

    .PARAMETER Message
        Completion message to display
    #>
    param(
        [Parameter(Mandatory=$false)]
        [bool]$Success = $true,

        [Parameter(Mandatory=$false)]
        [string]$Message = ""
    )

    # Clear the progress bar line
    Write-Host "`r$(' ' * 100)`r" -NoNewline

    # Write completion message
    if ($Success) {
        $icon = "✓"
        $color = "Green"
    } else {
        $icon = "✗"
        $color = "Red"
    }

    if ($Message) {
        Write-Host "  $icon $Message" -ForegroundColor $color
    }
}

function Start-TimedOperation {
    <#
    .SYNOPSIS
        Start tracking a timed operation

    .DESCRIPTION
        Returns a hashtable with start time that can be passed to Write-OperationProgress

    .PARAMETER Name
        Name of the operation

    .PARAMETER TotalSteps
        Total number of steps (for percentage calculation)
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$Name,

        [Parameter(Mandatory=$false)]
        [int]$TotalSteps = 100
    )

    return @{
        Name = $Name
        StartTime = Get-Date
        TotalSteps = $TotalSteps
        CurrentStep = 0
    }
}

function Update-OperationProgress {
    <#
    .SYNOPSIS
        Update progress for a timed operation

    .PARAMETER Operation
        The operation hashtable from Start-TimedOperation

    .PARAMETER CurrentStep
        Current step number

    .PARAMETER Status
        Current status message
    #>
    param(
        [Parameter(Mandatory=$true)]
        [hashtable]$Operation,

        [Parameter(Mandatory=$false)]
        [int]$CurrentStep = -1,

        [Parameter(Mandatory=$false)]
        [string]$Status = ""
    )

    if ($CurrentStep -ge 0) {
        $Operation.CurrentStep = $CurrentStep
    }

    $elapsed = ((Get-Date) - $Operation.StartTime).TotalSeconds
    $percent = if ($Operation.TotalSteps -gt 0) {
        [Math]::Floor(($Operation.CurrentStep / $Operation.TotalSteps) * 100)
    } else {
        0
    }

    Write-ProgressBar -Activity $Operation.Name -Status $Status -PercentComplete $percent -SecondsElapsed $elapsed -ShowETA
}

function Complete-TimedOperation {
    <#
    .SYNOPSIS
        Complete a timed operation and show final time

    .PARAMETER Operation
        The operation hashtable from Start-TimedOperation

    .PARAMETER Success
        Whether the operation succeeded

    .PARAMETER Message
        Optional completion message (defaults to operation name + duration)
    #>
    param(
        [Parameter(Mandatory=$true)]
        [hashtable]$Operation,

        [Parameter(Mandatory=$false)]
        [bool]$Success = $true,

        [Parameter(Mandatory=$false)]
        [string]$Message = ""
    )

    $elapsed = ((Get-Date) - $Operation.StartTime).TotalSeconds
    $ts = [TimeSpan]::FromSeconds($elapsed)
    $duration = "{0:mm\:ss}" -f $ts

    if (-not $Message) {
        $Message = "$($Operation.Name) completed in $duration"
    } else {
        $Message = "$Message ($duration)"
    }

    Complete-ProgressBar -Success $Success -Message $Message
}

function Write-Spinner {
    <#
    .SYNOPSIS
        Write a spinner animation for indeterminate progress

    .PARAMETER Message
        Message to display next to spinner

    .PARAMETER Frame
        Current frame number (cycles through spinner characters)
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$Message,

        [Parameter(Mandatory=$true)]
        [int]$Frame
    )

    $spinChars = @("⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏")
    $spinner = $spinChars[$Frame % $spinChars.Length]

    Write-Host "`r  $spinner $Message".PadRight(80) -NoNewline -ForegroundColor Yellow
}

function Get-WorkerMemoryWarningPattern {
    <#
    .SYNOPSIS
        The regular expression for the line the Worker's memory guard adds to an Activity's warning when memory was
        low while it ran. Keep in step with WorkerMemoryOutcome.WarningText (src/JIM.Worker).
    #>
    return '^Memory was low while this ran: '
}

function Write-WorkerMemoryWarning {
    <#
    .SYNOPSIS
        Reports that memory was low while an Activity ran, and records it for the run summary.

    .DESCRIPTION
        The runner sets JIM_MEMORY_WARNINGS_PATH to a results file and repeats what is recorded there beside its pass
        or fail line, so a pass the host was barely able to give is not mistaken for a comfortable one. Without the
        variable (a scenario run on its own) the warning is only written to the console.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$Name,

        [Parameter(Mandatory=$true)]
        [string]$ActivityId,

        [Parameter(Mandatory=$true)]
        [string]$Warning
    )

    Write-Host "  ⚠ $Name ran short of memory (ActivityId: $ActivityId): $Warning" -ForegroundColor Yellow
    if ($env:JIM_MEMORY_WARNINGS_PATH) {
        Add-Content -Path $env:JIM_MEMORY_WARNINGS_PATH -Value "${Name}: $Warning" -Encoding UTF8
    }
}

function Get-UniquenessProbeWarningPattern {
    <#
    .SYNOPSIS
        The regular expression for one line of the warning a synchronisation Activity carries when JIM could not
        probe a Connected System for values already in use (Unique Value Generation, #242, release 3).

    .DESCRIPTION
        The worker appends one line per Connected System per run:
        "JIM couldn't probe <System> for values already in use. <reason>. JIM chose N value(s) using its own records
        only." The pattern is anchored at both ends, so a line carrying anything else does not match. Pass it to
        Assert-ActivitySuccess -AllowedWarningMessagePattern to accept exactly that warning and nothing more.

    .PARAMETER ConnectedSystemName
        The Connected System the line must name, matched literally. Omit to accept any Connected System.

    .EXAMPLE
        Assert-ActivitySuccess -ActivityId $sync.activityId -Name "HR Delta Sync" `
            -AllowedWarningMessagePattern (Get-UniquenessProbeWarningPattern -ConnectedSystemName "Panoply AD")
    #>
    param(
        [Parameter(Mandatory=$false)]
        [string]$ConnectedSystemName
    )

    $system = if ($ConnectedSystemName) { [regex]::Escape($ConnectedSystemName) } else { '.+' }
    return "^JIM couldn't probe $system for values already in use\. .+\. JIM chose [1-9][0-9]* values? using its own records only\.`$"
}

function Assert-ActivitySuccess {
    <#
    .SYNOPSIS
        Assert that an Activity completed successfully (status = 'Complete')

    .DESCRIPTION
        Validates that a JIM Activity completed without warnings or errors.
        This prevents integration tests from silently passing when Activities
        have warnings/errors that should be investigated.

    .PARAMETER ActivityId
        The Activity ID (GUID) to validate

    .PARAMETER Name
        A friendly name for the operation (used in error messages)

    .PARAMETER AllowWarnings
        If specified, allows 'CompleteWithWarning' status to pass.
        Use sparingly - warnings often indicate real issues.

    .EXAMPLE
        Assert-ActivitySuccess -ActivityId $importResult.activityId -Name "CSV Full Import"

        Validates that the CSV Full Import completed successfully.

    .EXAMPLE
        Assert-ActivitySuccess -ActivityId $syncResult.activityId -Name "Delta Sync" -AllowWarnings

        Validates that Delta Sync completed, allowing any warnings (but not errors).

    .PARAMETER AllowedWarningMessagePattern
        A regular expression the Activity's own warning message must satisfy for 'CompleteWithWarning' to pass:
        every non-blank line of it must match, and no execution item may carry an error. Implies -AllowWarnings for
        that one shape of warning only; a warning status with no message, a line that does not match, or an item
        error still fails. Get-UniquenessProbeWarningPattern builds the pattern for the probe warning.

    .EXAMPLE
        Assert-ActivitySuccess -ActivityId $importResult.activityId -Name "Delta Import" `
            -AllowWarnings -AllowedWarningTypes @('DeltaImportFallbackToFullImport')

        Validates that the Delta Import completed, allowing CompleteWithWarning ONLY if
        all warning RPEIs have the DeltaImportFallbackToFullImport error type.

    .EXAMPLE
        Assert-ActivitySuccess -ActivityId $syncResult.activityId -Name "HR Delta Sync" `
            -AllowedWarningMessagePattern (Get-UniquenessProbeWarningPattern -ConnectedSystemName "Panoply AD")

        Validates that the sync completed, allowing CompleteWithWarning ONLY if the Activity's warning is made of
        probe warning lines naming Panoply AD and no object failed.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$ActivityId,

        [Parameter(Mandatory=$true)]
        [string]$Name,

        [Parameter(Mandatory=$false)]
        [switch]$AllowWarnings,

        [Parameter(Mandatory=$false)]
        [string[]]$AllowedWarningTypes,

        [Parameter(Mandatory=$false)]
        [string]$AllowedWarningMessagePattern
    )

    # Fetch the Activity details
    $activity = Get-JIMActivity -Id $ActivityId

    if (-not $activity) {
        throw "Activity not found: $ActivityId for '$Name'"
    }

    $status = $activity.status

    # The Worker's memory guard warns when the host is short of memory while a run is in progress. That is a fact
    # about the host, not about whether the run was right, and at the Scale templates a host sits close enough to the
    # guard's line that a gigabyte of unrelated activity decides it. Report it (here and in the run summary) and judge
    # the Activity on everything else it says.
    if ($status -eq 'CompleteWithWarning' -and $activity.warningMessage) {
        $warningLines = @("$($activity.warningMessage)" -split "\r?\n" | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        $memoryLines = @($warningLines | Where-Object { $_.Trim() -match (Get-WorkerMemoryWarningPattern) })
        if ($memoryLines.Count -gt 0) {
            Write-WorkerMemoryWarning -Name $Name -ActivityId $ActivityId -Warning $memoryLines[0].Trim()
            $otherLines = @($warningLines | Where-Object { $_.Trim() -notmatch (Get-WorkerMemoryWarningPattern) })
            $activity.warningMessage = $otherLines -join "`n"

            if ($otherLines.Count -eq 0) {
                # An object error also makes an Activity Complete with warning, so only a run with none is complete.
                $stats = Get-JIMActivityStats -ActivityId $ActivityId -ErrorAction SilentlyContinue
                if ($stats -and $stats.totalObjectErrors -eq 0) {
                    $status = 'Complete'
                }
            }
        }
    }

    # A warning accepted only for the shape the caller names: every line of the Activity's own warning message
    # matches, and no object failed (an item error would also make the status CompleteWithWarning).
    if ($status -eq 'CompleteWithWarning' -and $AllowedWarningMessagePattern) {
        $warningMessage = "$($activity.warningMessage)"
        if ([string]::IsNullOrWhiteSpace($warningMessage)) {
            throw "Activity '$Name' completed with a warning but carries no warning message to check against the allowed pattern (ActivityId: $ActivityId)"
        }

        $unexpectedLines = @($warningMessage -split "\r?\n" | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
            Where-Object { $_.Trim() -notmatch $AllowedWarningMessagePattern })
        if ($unexpectedLines.Count -gt 0) {
            throw "Activity '$Name' completed with an unexpected warning: $($unexpectedLines -join ' | ') (ActivityId: $ActivityId)"
        }

        $erroredItems = @(Get-JIMActivity -Id $ActivityId -ExecutionItems |
            Where-Object { $_.errorType -and $_.errorType -ne 'NotSet' })
        if ($erroredItems.Count -gt 0) {
            $errorTypes = ($erroredItems | ForEach-Object { $_.errorType } | Select-Object -Unique) -join ', '
            throw "Activity '$Name' carries $($erroredItems.Count) execution item error(s) ($errorTypes) beside its allowed warning (ActivityId: $ActivityId)"
        }

        Write-Host "  ✓ $Name completed with the expected warning only (Status: $status)" -ForegroundColor Green
        return
    }

    # Define acceptable statuses
    $acceptableStatuses = @('Complete')
    if ($AllowWarnings) {
        $acceptableStatuses += 'CompleteWithWarning'
    }

    # Check if status is acceptable
    if ($status -in $acceptableStatuses) {
        # If CompleteWithWarning and AllowedWarningTypes specified, verify all warnings are of allowed types
        if ($status -eq 'CompleteWithWarning' -and $AllowedWarningTypes) {
            $errorItems = Get-JIMActivity -Id $ActivityId -ExecutionItems |
                Where-Object { $_.errorType -and $_.errorType -ne 'NotSet' }

            $unexpectedWarnings = $errorItems | Where-Object { $_.errorType -notin $AllowedWarningTypes }
            if ($unexpectedWarnings) {
                $unexpectedTypes = ($unexpectedWarnings | ForEach-Object { $_.errorType } | Select-Object -Unique) -join ', '
                throw "Activity '$Name' completed with unexpected warning types: $unexpectedTypes. " +
                    "Only these warning types are allowed: $($AllowedWarningTypes -join ', ') (ActivityId: $ActivityId)"
            }
            Write-Host "  ✓ $Name completed with expected warning (Status: $status, Warning: $($AllowedWarningTypes -join ', '))" -ForegroundColor Green
            return
        }

        Write-Host "  ✓ $Name completed successfully (Status: $status)" -ForegroundColor Green
        return  # Success - no output (callers don't use return value)
    }

    # Activity did not complete successfully - gather diagnostic information
    $errorDetails = @()
    $errorDetails += "Activity '$Name' ended with status: $status"
    $errorDetails += "Activity ID: $ActivityId"

    if ($activity.errorMessage) {
        $errorDetails += "Error Message: $($activity.errorMessage)"
    }

    if ($activity.message) {
        $errorDetails += "Status Message: $($activity.message)"
    }

    # Get execution statistics if available
    try {
        $stats = Get-JIMActivityStats -ActivityId $ActivityId -ErrorAction SilentlyContinue
        if ($stats) {
            $errorDetails += "Statistics:"
            $errorDetails += "  - Objects Processed: $($stats.totalObjectsProcessed)"
            $errorDetails += "  - Object Changes: $($stats.totalObjectChangeCount)"
            $errorDetails += "  - Unchanged: $($stats.totalUnchanged)"
            $errorDetails += "  - Errors: $($stats.totalObjectErrors)"
            # Import stats
            if ($stats.totalCsoAdds -gt 0) { $errorDetails += "  - CSO Adds: $($stats.totalCsoAdds)" }
            if ($stats.totalCsoUpdates -gt 0) { $errorDetails += "  - CSO Updates: $($stats.totalCsoUpdates)" }
            if ($stats.totalCsoDeletes -gt 0) { $errorDetails += "  - CSO Deletes: $($stats.totalCsoDeletes)" }
            # Sync stats
            if ($stats.totalProjections -gt 0) { $errorDetails += "  - Projections: $($stats.totalProjections)" }
            if ($stats.totalJoins -gt 0) { $errorDetails += "  - Joins: $($stats.totalJoins)" }
            if ($stats.totalAttributeFlows -gt 0) { $errorDetails += "  - Attribute Flows: $($stats.totalAttributeFlows)" }
            if ($stats.totalDisconnections -gt 0) { $errorDetails += "  - Disconnections: $($stats.totalDisconnections)" }
            if ($stats.totalDisconnectedOutOfScope -gt 0) { $errorDetails += "  - Disconnected (Out of Scope): $($stats.totalDisconnectedOutOfScope)" }
            if ($stats.totalOutOfScopeRetainJoin -gt 0) { $errorDetails += "  - Out of Scope (Retain Join): $($stats.totalOutOfScopeRetainJoin)" }
            if ($stats.totalDriftCorrections -gt 0) { $errorDetails += "  - Drift Corrections: $($stats.totalDriftCorrections)" }
            # Export stats
            if ($stats.totalExported -gt 0) { $errorDetails += "  - Exported: $($stats.totalExported)" }
            if ($stats.totalDeprovisioned -gt 0) { $errorDetails += "  - Deprovisioned: $($stats.totalDeprovisioned)" }
            # Direct creation stats
            if ($stats.totalCreated -gt 0) { $errorDetails += "  - Created: $($stats.totalCreated)" }

            # If there are errors, try to get the first few error items
            if ($stats.totalObjectErrors -gt 0) {
                $errorItems = Get-JIMActivity -Id $ActivityId -ExecutionItems |
                    Where-Object { $_.errorType -and $_.errorType -ne 'NotSet' } |
                    Select-Object -First 5

                if ($errorItems) {
                    $errorDetails += "First error items:"
                    foreach ($item in $errorItems) {
                        $errorDetails += "  - Error: $($item.errorType)"
                        # The list's headers do not carry the message, which is the part that says what went wrong;
                        # the item's detail does. Diagnostic output only, so a failed read leaves the line out.
                        $itemDetail = Get-JIMActivityExecutionItem -Id $item.id -ErrorAction SilentlyContinue
                        if ($itemDetail.errorMessage) {
                            $errorDetails += "    Message: $($itemDetail.errorMessage)"
                        }
                        if ($item.displayName) {
                            $errorDetails += "    Object: $($item.displayName)"
                        }
                        elseif ($item.externalIdValue) {
                            $errorDetails += "    ExtId: $($item.externalIdValue)"
                        }
                    }
                }
            }
        }
    }
    catch {
        # Statistics may not be available for all activity types
        Write-Verbose "Could not retrieve activity statistics: $_"
    }

    # Output error details
    Write-Host "  ✗ $Name FAILED" -ForegroundColor Red
    foreach ($detail in $errorDetails) {
        Write-Host "    $detail" -ForegroundColor Red
    }

    throw "Activity '$Name' did not complete successfully. Status: $status (ActivityId: $ActivityId)"
}

function Remove-SyncRuleAndWait {
    <#
    .SYNOPSIS
        Removes a Synchronisation Rule and waits until it has actually gone.

    .DESCRIPTION
        Remove-JIMSyncRule answers 202 Accepted with an ActivityId (the deletion's Activity) when the rule still contributes
        Metaverse attribute values: the rule is disabled immediately, and it is deleted as the final step
        of a queued Worker recall task that withdraws its values and re-elects the surviving contributors.
        A test that asserts the rule has gone the moment the cmdlet returns is racing that task, and loses;
        Scenario 014's ScopedExceptionAuthority failed exactly that way, sub-second, every run.

        Remove-JIMSyncRule -Wait does the waiting, and reports a recall that ends badly rather than leaving
        it to surface as a rule that never went away; this adds the name-based absence check the scenarios
        assert on. A rule contributing nothing deletes synchronously and is asserted absent immediately.

    .PARAMETER Id
        The id of the Synchronisation Rule to remove.

    .PARAMETER Name
        The rule's name, used to poll for its absence and to phrase failures.

    .PARAMETER TimeoutSeconds
        How long to wait for the recall to delete the rule. Defaults to 120.

    .EXAMPLE
        Remove-SyncRuleAndWait -Id $exceptionRule.id -Name $exceptionRuleName
    #>
    param(
        [Parameter(Mandatory=$true)]
        [int]$Id,

        [Parameter(Mandatory=$true)]
        [string]$Name,

        [Parameter(Mandatory=$false)]
        [int]$TimeoutSeconds = 120
    )

    # Remove-JIMSyncRule -Wait blocks until any queued contributed-values recall has finished, reports a
    # recall that ends badly, and confirms the rule itself is gone. This wraps it with the name-based
    # absence check the scenarios assert on.
    $removeParams = @{ Id = $Id; Force = $true; Wait = $true; Timeout = $TimeoutSeconds }
    Remove-JIMSyncRule @removeParams -ErrorAction Stop | Out-Null

    if (@(Get-JIMSyncRule) | Where-Object { $_.name -eq $Name }) {
        throw "'$Name' is still present after removal."
    }
}


function Assert-ImportedObjectCount {
    <#
    .SYNOPSIS
        Assert that an import Activity saw exactly the expected number of source objects.

    .DESCRIPTION
        Guards fixed-size scenarios against silent test-isolation failures. A scenario that populates a known,
        small number of directory objects but processes far more has imported stale data left behind by an earlier
        scenario (for example, the OpenLDAP directory is a long-lived container without a per-scenario data reset).
        That pollution was why the "six-user" Scenario-014-AttributePriority actually synchronised ~50,000 objects
        and hit a Metaverse Object update concurrency failure. Asserting the count makes the isolation break fail
        loudly at the point it happens, rather than surfacing hours later as an unrelated error.

    .PARAMETER ActivityId
        The Activity ID (GUID) of the import/sync run to check.

    .PARAMETER Expected
        The exact number of objects the activity is expected to have processed.

    .PARAMETER Name
        A friendly name for the operation (used in messages).

    .EXAMPLE
        Assert-ImportedObjectCount -ActivityId $importResult.activityId -Expected 6 -Name "Full Import (Primary)"
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$ActivityId,

        [Parameter(Mandatory=$true)]
        [int]$Expected,

        [Parameter(Mandatory=$true)]
        [string]$Name
    )

    $stats = Get-JIMActivityStats -ActivityId $ActivityId

    # An import records the objects it saw through the CSO change counters, NOT totalObjectsProcessed:
    # that counter belongs to the synchronisation phase and is always 0 for an import activity. Count
    # every source object the import presented: new (adds) + changed (updates) + unchanged. Deletes are
    # excluded because a deleted object is no longer in the source. This stays correct whether the CSOs
    # already existed (re-import) or not, and matches how Scenario 007/9 read import counts (totalCsoAdds).
    $processed = [int]$stats.totalCsoAdds + [int]$stats.totalCsoUpdates + [int]$stats.totalUnchanged

    if ($processed -ne $Expected) {
        throw "Test isolation check failed: '$Name' processed $processed object(s) but exactly $Expected were expected " +
            "(adds=$($stats.totalCsoAdds), updates=$($stats.totalCsoUpdates), unchanged=$($stats.totalUnchanged)). " +
            "This usually means the source directory was not reset between scenarios and still holds stale objects " +
            "from an earlier run. ActivityId: $ActivityId"
    }

    Write-Host "  ✓ $Name processed the expected $Expected object(s)" -ForegroundColor Green
}

function Assert-ExportSuccess {
    <#
    .SYNOPSIS
        Assert that an export Activity completed successfully with no export failures.

    .DESCRIPTION
        Validates both the activity status (must be 'Complete') AND the export outcome
        (no failures reported in the activity message). This catches cases where the
        activity status is 'Complete' but exports actually failed silently.

    .PARAMETER ActivityId
        The Activity ID (GUID) to validate

    .PARAMETER Name
        A friendly name for the operation (used in error messages)

    .EXAMPLE
        Assert-ExportSuccess -ActivityId $exportResult.activityId -Name "LDAP Export (Joiner)"
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$ActivityId,

        [Parameter(Mandatory=$true)]
        [string]$Name
    )

    # First validate activity status
    Assert-ActivitySuccess -ActivityId $ActivityId -Name $Name

    # Then validate no export failures in the activity message
    $activity = Get-JIMActivity -Id $ActivityId
    if ($activity.message -match '(\d+) failed' -and [int]$Matches[1] -gt 0) {
        Write-Host "  ✗ $Name had $($Matches[1]) export failure(s)" -ForegroundColor Red
        Write-Host "    Activity message: $($activity.message)" -ForegroundColor Red
        Write-Host "    Activity ID: $ActivityId" -ForegroundColor Red
        throw "Export '$Name' had $($Matches[1]) failure(s). Activity message: $($activity.message) (ActivityId: $ActivityId)"
    }
}

function Assert-ExportRpeisHaveCsoLink {
    <#
    .SYNOPSIS
        Assert that every Exported / Deprovisioned RPEI for a just-completed export Activity
        has its ConnectedSystemObjectId FK populated, and that the linked
        ConnectedSystemObjectChange row (when present) also has its ConnectedSystemObjectId populated.

    .DESCRIPTION
        Guards against a regression where the export pipeline writes RPEIs through the raw-SQL /
        COPY bulk-insert path with only the navigation property set. EF's automatic FK fix-up
        does not run on raw SQL, so the scalar FK ends up NULL and the audit trail loses its
        link from the Activity into the CSO detail page (issue #683).

        This check MUST be performed against a real Postgres instance; in-memory EF auto-tracks
        navigations and would silently mask the bug. The helper queries the database directly
        via psql in the jim.database container.

        Scope: only checks Exported (11) and Deprovisioned (12) RPEIs. Other ObjectChangeType
        values legitimately have NULL ConnectedSystemObjectId in some flows (e.g. an item recorded
        before #2669, whose id deleting its CSO cleared; items keep the id since).

    .PARAMETER ActivityId
        The Activity ID (GUID) of a just-completed export Activity.

    .PARAMETER Name
        A friendly name for the export Activity (used in output messages).

    .EXAMPLE
        Assert-ExportRpeisHaveCsoLink -ActivityId $exportResult.activityId -Name "Target Export"
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$ActivityId,

        [Parameter(Mandatory=$true)]
        [string]$Name
    )

    # Validate ActivityId is a well-formed GUID before substituting into SQL.
    # The query interpolates ActivityId directly because psql -c does not support bind parameters
    # over docker compose exec; restricting to a GUID closes the only realistic injection vector.
    $parsedId = [Guid]::Empty
    if (-not [Guid]::TryParse($ActivityId, [ref]$parsedId)) {
        throw "Assert-ExportRpeisHaveCsoLink: ActivityId '$ActivityId' is not a valid GUID."
    }
    $safeActivityId = $parsedId.ToString()

    # ObjectChangeType values: Exported = 11, Deprovisioned = 12
    $rpeiQuery = @"
SELECT COUNT(*) FROM "ActivityRunProfileExecutionItems"
WHERE "ActivityId" = '$safeActivityId'
  AND "ObjectChangeType" IN (11, 12)
  AND "ConnectedSystemObjectId" IS NULL
  AND "ErrorType" IS NULL;
"@

    $rpeiNullCount = docker exec -i (Get-IntegrationLane).DatabaseContainer psql -t -A -U jim -d jim -c $rpeiQuery 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Assert-ExportRpeisHaveCsoLink: psql query failed for '$Name' (ActivityId: $ActivityId). Output: $rpeiNullCount"
    }

    $rpeiNullCount = [int]($rpeiNullCount | Out-String).Trim()
    if ($rpeiNullCount -gt 0) {
        Write-Host "  ✗ $Name - $rpeiNullCount export RPEI(s) persisted with NULL ConnectedSystemObjectId" -ForegroundColor Red
        Write-Host "    This breaks audit-trail navigation from Operations into CSO detail (#683)" -ForegroundColor Red
        Write-Host "    ActivityId: $ActivityId" -ForegroundColor Red
        throw "Export '$Name' persisted $rpeiNullCount RPEI row(s) with NULL ConnectedSystemObjectId (ActivityId: $ActivityId)"
    }

    # Also check the linked ConnectedSystemObjectChange rows. These are written through the same
    # raw-SQL/COPY path and exhibit the same defect (the change row's FK was set on the navigation
    # only, not the scalar). Restrict to changes linked to the export Activity's RPEIs.
    $changeQuery = @"
SELECT COUNT(*) FROM "ConnectedSystemObjectChanges" c
JOIN "ActivityRunProfileExecutionItems" r ON c."ActivityRunProfileExecutionItemId" = r."Id"
WHERE r."ActivityId" = '$safeActivityId'
  AND r."ObjectChangeType" IN (11, 12)
  AND r."ErrorType" IS NULL
  AND c."ConnectedSystemObjectId" IS NULL;
"@

    $changeNullCount = docker exec -i (Get-IntegrationLane).DatabaseContainer psql -t -A -U jim -d jim -c $changeQuery 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Assert-ExportRpeisHaveCsoLink: psql query failed (change rows) for '$Name' (ActivityId: $ActivityId). Output: $changeNullCount"
    }

    $changeNullCount = [int]($changeNullCount | Out-String).Trim()
    if ($changeNullCount -gt 0) {
        Write-Host "  ✗ $Name - $changeNullCount ConnectedSystemObjectChange row(s) persisted with NULL ConnectedSystemObjectId" -ForegroundColor Red
        Write-Host "    Causality Tree will fail to render attribute-level export detail (#683)" -ForegroundColor Red
        Write-Host "    ActivityId: $ActivityId" -ForegroundColor Red
        throw "Export '$Name' persisted $changeNullCount ConnectedSystemObjectChange row(s) with NULL ConnectedSystemObjectId (ActivityId: $ActivityId)"
    }

    Write-Host "  ✓ $Name - all export RPEIs and change rows have populated ConnectedSystemObjectId FKs" -ForegroundColor Green
}

function Assert-ActivityHasChanges {
    <#
    .SYNOPSIS
        Assert that an Activity has the expected number and type of changes

    .DESCRIPTION
        Validates that a JIM Activity recorded specific change types with expected counts.
        This ensures that run profile executions actually processed the expected data,
        not just that they completed successfully.

    .PARAMETER ActivityId
        The Activity ID (GUID) to validate

    .PARAMETER Name
        A friendly name for the operation (used in messages)

    .PARAMETER ExpectedChangeType
        The ObjectChangeType to look for (e.g., 'Added', 'Deleted', 'Updated', 'Projected', 'Exported', 'Deprovisioned')

    .PARAMETER MinCount
        Minimum number of changes expected (default: 1)

    .PARAMETER MaxCount
        Maximum number of changes expected (optional, no limit if not specified)

    .PARAMETER ExactCount
        Exact number of changes expected (overrides MinCount/MaxCount)

    .EXAMPLE
        Assert-ActivityHasChanges -ActivityId $importResult.activityId -Name "CSV Import" -ExpectedChangeType "Added" -MinCount 5

        Validates that the import added at least 5 objects.

    .EXAMPLE
        Assert-ActivityHasChanges -ActivityId $syncResult.activityId -Name "Delta Sync" -ExpectedChangeType "Deleted" -ExactCount 1

        Validates that exactly 1 deletion was processed.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$ActivityId,

        [Parameter(Mandatory=$true)]
        [string]$Name,

        [Parameter(Mandatory=$true)]
        [ValidateSet('Added', 'Updated', 'Deleted', 'Projected', 'Joined', 'AttributeFlow', 'Disconnected',
                     'DisconnectedOutOfScope', 'OutOfScopeRetainJoin', 'DriftCorrection',
                     'Exported', 'Deprovisioned', 'NoChange', 'PendingExport', 'PendingExportConfirmed')]
        [string]$ExpectedChangeType,

        [Parameter(Mandatory=$false)]
        [int]$MinCount = 1,

        [Parameter(Mandatory=$false)]
        [int]$MaxCount = -1,

        [Parameter(Mandatory=$false)]
        [int]$ExactCount = -1
    )

    # Get activity stats to check change counts
    $stats = Get-JIMActivityStats -ActivityId $ActivityId

    if (-not $stats) {
        throw "Could not retrieve statistics for Activity '$Name' (ID: $ActivityId)"
    }

    # Map change type to stats property
    $actualCount = switch ($ExpectedChangeType) {
        'Added' { $stats.totalCsoAdds }
        'Updated' { $stats.totalCsoUpdates }
        'Deleted' { $stats.totalCsoDeletes }
        'Projected' { $stats.totalProjections }
        'Joined' { $stats.totalJoins }
        'AttributeFlow' { $stats.totalAttributeFlows }
        'Disconnected' { $stats.totalDisconnections }
        'DisconnectedOutOfScope' { $stats.totalDisconnectedOutOfScope }
        'OutOfScopeRetainJoin' { $stats.totalOutOfScopeRetainJoin }
        'DriftCorrection' { $stats.totalDriftCorrections }
        'Exported' { $stats.totalExported }
        'Deprovisioned' { $stats.totalDeprovisioned }
        'NoChange' { $stats.totalUnchanged }
        'PendingExport' { $stats.totalPendingExports }
        'PendingExportConfirmed' { $stats.totalPendingExportsConfirmed }
        default { throw "Unknown change type: $ExpectedChangeType" }
    }

    # Validate count
    if ($ExactCount -ge 0) {
        # Exact count validation
        if ($actualCount -ne $ExactCount) {
            Write-Host "  ✗ $Name - Expected exactly $ExactCount $ExpectedChangeType changes, but got $actualCount" -ForegroundColor Red
            throw "Activity '$Name' expected exactly $ExactCount $ExpectedChangeType changes, but got $actualCount (ActivityId: $ActivityId)"
        }
        Write-Host "  ✓ $Name - $actualCount $ExpectedChangeType changes (expected exactly $ExactCount)" -ForegroundColor Green
    }
    else {
        # Min/Max validation
        $failed = $false
        $message = ""

        if ($actualCount -lt $MinCount) {
            $failed = $true
            $message = "Expected at least $MinCount $ExpectedChangeType changes, but got $actualCount"
        }
        elseif ($MaxCount -ge 0 -and $actualCount -gt $MaxCount) {
            $failed = $true
            $message = "Expected at most $MaxCount $ExpectedChangeType changes, but got $actualCount"
        }

        if ($failed) {
            Write-Host "  ✗ $Name - $message" -ForegroundColor Red
            throw "Activity '$Name' $message (ActivityId: $ActivityId)"
        }

        $rangeMsg = if ($MaxCount -ge 0) { "$MinCount-$MaxCount" } else { "≥$MinCount" }
        Write-Host "  ✓ $Name - $actualCount $ExpectedChangeType changes (expected $rangeMsg)" -ForegroundColor Green
    }
}

function Get-ActivityChangeCount {
    <#
    .SYNOPSIS
        Get the count of a specific change type from an activity

    .DESCRIPTION
        Returns the count of changes for a specific ObjectChangeType.
        Useful when you need to check counts without asserting.

    .PARAMETER ActivityId
        The Activity ID (GUID) to query

    .PARAMETER ChangeType
        The ObjectChangeType to count

    .EXAMPLE
        $deletedCount = Get-ActivityChangeCount -ActivityId $importResult.activityId -ChangeType "Deleted"

    .OUTPUTS
        [int] The count of changes of the specified type
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$ActivityId,

        [Parameter(Mandatory=$true)]
        [ValidateSet('Added', 'Updated', 'Deleted', 'Projected', 'Joined', 'AttributeFlow', 'Disconnected',
                     'DisconnectedOutOfScope', 'OutOfScopeRetainJoin', 'DriftCorrection',
                     'Exported', 'Deprovisioned', 'NoChange', 'PendingExport', 'PendingExportConfirmed')]
        [string]$ChangeType
    )

    $stats = Get-JIMActivityStats -ActivityId $ActivityId

    if (-not $stats) {
        return 0
    }

    switch ($ChangeType) {
        'Added' { return $stats.totalCsoAdds }
        'Updated' { return $stats.totalCsoUpdates }
        'Deleted' { return $stats.totalCsoDeletes }
        'Projected' { return $stats.totalProjections }
        'Joined' { return $stats.totalJoins }
        'AttributeFlow' { return $stats.totalAttributeFlows }
        'Disconnected' { return $stats.totalDisconnections }
        'DisconnectedOutOfScope' { return $stats.totalDisconnectedOutOfScope }
        'OutOfScopeRetainJoin' { return $stats.totalOutOfScopeRetainJoin }
        'DriftCorrection' { return $stats.totalDriftCorrections }
        'Exported' { return $stats.totalExported }
        'Deprovisioned' { return $stats.totalDeprovisioned }
        'NoChange' { return $stats.totalUnchanged }
        'PendingExport' { return $stats.totalPendingExports }
        'PendingExportConfirmed' { return $stats.totalPendingExportsConfirmed }
        default { return 0 }
    }
}

function Get-ImportObjectCount {
    <#
    .SYNOPSIS
        What an import Activity reported for the objects it read: how many it added, updated, deleted and found
        unchanged.

    .DESCRIPTION
        An import that read only changes reports nothing unchanged, so Unchanged tells a Delta Import that read its
        changes apart from one that read every object instead. Throws when the Activity's statistics cannot be read,
        rather than reading as an import that saw nothing.

    .OUTPUTS
        A hashtable with Added, Updated, Deleted and Unchanged, each an int.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$ActivityId
    )

    $stats = Get-JIMActivityStats -ActivityId $ActivityId
    if (-not $stats) {
        throw "Could not read the statistics of import Activity $ActivityId"
    }

    return @{
        Added     = [int]$stats.totalCsoAdds
        Updated   = [int]$stats.totalCsoUpdates
        Deleted   = [int]$stats.totalCsoDeletes
        Unchanged = [int]$stats.totalUnchanged
    }
}

function Get-ActivityItemDisplayName {
    <#
    .SYNOPSIS
        The display names of an Activity's Run Profile Execution Items of one change type, sorted.

    .DESCRIPTION
        Says which objects an import added, updated or deleted, not only how many: a scenario that writes known
        values to known objects can then require exactly those objects and no others.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$ActivityId,

        [Parameter(Mandatory=$true)]
        [ValidateSet('Added', 'Updated', 'Deleted')]
        [string]$ObjectChangeType
    )

    $items = @(Get-JIMActivity -Id $ActivityId -ExecutionItems | Where-Object { "$($_.objectChangeType)" -eq $ObjectChangeType })
    return @($items | ForEach-Object { "$($_.displayName)" } | Sort-Object)
}

function Get-PartitionDeltaImportWatermark {
    <#
    .SYNOPSIS
        Where each partition of a Connected System's next Delta Import starts: the watermark JIM holds for it.

    .DESCRIPTION
        Read from Get-JIMConnectedSystemPartition, whose deltaImportWatermark is empty for a partition with no
        watermark (its next Delta Import reads every object in it) and for a Connector that keeps none per partition.

    .OUTPUTS
        A hashtable of partition id (int) to the watermark's value exactly as the Connector keeps it, or $null where
        JIM holds none. Every partition of the Connected System is present.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [int]$ConnectedSystemId
    )

    $watermarks = @{}
    foreach ($partition in @(Get-JIMConnectedSystemPartition -ConnectedSystemId $ConnectedSystemId)) {
        $watermark = $partition.PSObject.Properties['deltaImportWatermark']
        $watermarks[[int]$partition.id] = if ($watermark -and $null -ne $watermark.Value) { [string]$watermark.Value.value } else { $null }
    }
    return $watermarks
}

function Get-PartitionObjectCount {
    <#
    .SYNOPSIS
        How many Connected System Objects JIM records in each partition of a Connected System.

    .DESCRIPTION
        Read with Get-JIMConnectedSystemObject -Count -PartitionId, which counts an object under the partition JIM
        recorded for it. A partition-scoped import reads the Connector Space the same way, so an object counted under
        no partition is one that partition's runs cannot see. Obsolete objects are counted too. Throws when a count
        cannot be read, rather than reading as an empty partition.

    .OUTPUTS
        A hashtable of partition id (int) to count (int). Every partition of the Connected System is present.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [int]$ConnectedSystemId
    )

    $counts = @{}
    foreach ($partition in @(Get-JIMConnectedSystemPartition -ConnectedSystemId $ConnectedSystemId)) {
        $objectCount = Get-JIMConnectedSystemObject -ConnectedSystemId $ConnectedSystemId -Count -PartitionId ([int]$partition.id)
        if ($null -eq $objectCount) {
            throw "Could not count the Connected System Objects in partition $($partition.id) ('$($partition.name)') of Connected System $ConnectedSystemId"
        }
        $counts[[int]$partition.id] = [int]$objectCount
    }
    return $counts
}

function Get-ActivityPartitionWatermark {
    <#
    .SYNOPSIS
        The per-partition Delta Import watermarks an import Activity records: where each partition it read started
        (From), or what it recorded for each once it had staged everything it read (To).

    .OUTPUTS
        A hashtable of partition id (int) to value: $null for a partition that had no watermark (From) or whose
        watermark the run cleared (To). $null itself when the Activity recorded none on that side, which for To means
        the run kept every watermark it started with.
    #>
    param(
        [Parameter(Mandatory=$true)]
        $Activity,

        [Parameter(Mandatory=$true)]
        [ValidateSet('From', 'To')]
        [string]$Direction
    )

    $property = $Activity.PSObject.Properties["importPartitionWatermarks$Direction"]
    if (-not $property -or $null -eq $property.Value) {
        return $null
    }

    $watermarks = @{}
    foreach ($entry in @($property.Value)) {
        $watermarks[[int]$entry.partitionId] = if ($null -eq $entry.value) { $null } else { [string]$entry.value }
    }
    return $watermarks
}

function Get-ImportReadRangeScope {
    <#
    .SYNOPSIS
        The scope each point of an import Activity's read range names, on the side asked for, sorted.

    .DESCRIPTION
        importReadRange describes the watermarks an import started from (From) and recorded (To) as the Connector
        reads them. A Connector that keeps a watermark per partition gives one point per partition, scoped by the
        partition's name. Returns nothing when the Activity has no read range, or none on that side.
    #>
    param(
        [Parameter(Mandatory=$true)]
        $Activity,

        [Parameter(Mandatory=$true)]
        [ValidateSet('From', 'To')]
        [string]$Direction
    )

    $range = $Activity.PSObject.Properties['importReadRange']
    if (-not $range -or $null -eq $range.Value) {
        return @()
    }

    $side = $range.Value.PSObject.Properties[$Direction.ToLowerInvariant()]
    if (-not $side -or $null -eq $side.Value) {
        return @()
    }

    return @(@($side.Value.points) | ForEach-Object { "$($_.scope)" } | Sort-Object)
}

function Assert-NoUnresolvedReferences {
    <#
    .SYNOPSIS
        Assert that a Connected System has no unresolved reference attribute values.

    .DESCRIPTION
        Fails fast if any reference attribute values in the Connected System are unresolved.
        This catches container scope issues and cross-run reference resolution failures early.

    .PARAMETER ConnectedSystemId
        The Connected System ID to check.

    .PARAMETER Name
        A friendly name for the check (used in error messages).

    .PARAMETER Context
        Optional context string (e.g. "after Source Full Import").

    .EXAMPLE
        Assert-NoUnresolvedReferences -ConnectedSystemId $sourceSystem.id -Name "Source AD" -Context "after Full Import"
    #>
    param(
        [Parameter(Mandatory=$true)]
        [int]$ConnectedSystemId,

        [Parameter(Mandatory=$true)]
        [string]$Name,

        [string]$Context = ""
    )

    $contextMsg = if ($Context) { " $Context" } else { "" }

    # Retry on transient failures — the database may still be processing a large import
    $maxRetries = 3
    $unresolvedCount = $null
    for ($attempt = 1; $attempt -le $maxRetries; $attempt++) {
        try {
            $unresolvedCount = Get-JIMConnectedSystemUnresolvedReferenceCount -ConnectedSystemId $ConnectedSystemId
            break
        }
        catch {
            if ($attempt -eq $maxRetries) {
                throw "Failed to check unresolved references for $Name$contextMsg after $maxRetries attempts: $_"
            }
            Write-Host "    Transient failure checking unresolved references (attempt $attempt/$maxRetries), retrying..." -ForegroundColor Yellow
            Start-Sleep -Seconds 2
        }
    }

    if ($unresolvedCount -gt 0) {
        throw "$Name has $unresolvedCount unresolved reference attribute value(s)$contextMsg. " +
              "Reference values (e.g. group member DNs) could not be matched to CSOs. " +
              "Check container scope configuration - all referenced objects must be in scope."
    }
    Write-Host "  ✓ $Name - no unresolved references$contextMsg" -ForegroundColor Green
}

function Assert-ScheduleExecutionSuccess {
    <#
    .SYNOPSIS
        Assert that a Schedule Execution completed successfully and all step activities succeeded.

    .DESCRIPTION
        Validates that a JIM Schedule Execution completed without errors by checking:
        1. The overall execution status is 'Complete'
        2. Every step's activity status is acceptable (Complete, or CompleteWithWarning if allowed)

        Uses the execution detail endpoint which returns step-level activity status information.
        This prevents integration tests from silently passing when a schedule execution
        reports 'Complete' but individual step activities had warnings or errors.

    .PARAMETER ExecutionId
        The Schedule Execution ID (GUID) to validate.

    .PARAMETER Name
        A friendly name for the execution (used in error messages).

    .PARAMETER AllowWarnings
        If specified, allows 'CompleteWithWarning' activity status to pass.
        Use sparingly - warnings often indicate real issues.

    .EXAMPLE
        Assert-ScheduleExecutionSuccess -ExecutionId $execution.id -Name "Multi-Step Schedule"

    .EXAMPLE
        Assert-ScheduleExecutionSuccess -ExecutionId $execution.id -Name "Parallel Schedule" -AllowWarnings
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$ExecutionId,

        [Parameter(Mandatory=$true)]
        [string]$Name,

        [Parameter(Mandatory=$false)]
        [switch]$AllowWarnings
    )

    # Fetch the execution details (includes step info with activityId and activityStatus)
    $execution = Get-JIMScheduleExecution -Id $ExecutionId

    if (-not $execution) {
        throw "Schedule execution not found: $ExecutionId for '$Name'"
    }

    # Check overall execution status
    $status = $execution.status
    $executionFailed = ($status -ne "Complete" -and $status -ne 2)

    if ($executionFailed) {
        Write-Host "  ✗ $Name FAILED (execution status: $status)" -ForegroundColor Red
        if ($execution.errorMessage) {
            Write-Host "    Error: $($execution.errorMessage)" -ForegroundColor Red
        }
    }

    # Validate individual step activity statuses from the execution detail
    $steps = $execution.steps

    if (-not $steps -or $steps.Count -eq 0) {
        if ($executionFailed) {
            $errorMsg = "Schedule execution '$Name' ended with status: $status"
            if ($execution.errorMessage) {
                $errorMsg += " - Error: $($execution.errorMessage)"
            }
            throw $errorMsg
        }
        # No step detail available - fall back to execution status check only
        Write-Host "  ✓ $Name completed successfully (Status: Complete)" -ForegroundColor Green
        return
    }

    # Define acceptable activity statuses
    $acceptableStatuses = @('Complete')
    if ($AllowWarnings) {
        $acceptableStatuses += 'CompleteWithWarning'
    }

    $failedSteps = @()
    $validatedCount = 0

    foreach ($step in $steps) {
        $activityStatus = $step.activityStatus

        # Skip steps without activity status (not yet run, or no activity linked)
        if (-not $activityStatus) {
            continue
        }

        $validatedCount++

        if ($activityStatus -notin $acceptableStatuses) {
            $failedSteps += $step
        }
    }

    if ($failedSteps.Count -gt 0) {
        Write-Host "  ✗ $Name has $($failedSteps.Count) failed step activity/activities:" -ForegroundColor Red
        foreach ($failed in $failedSteps) {
            $stepName = $failed.name ?? "Step $($failed.stepIndex)"
            Write-Host "    - $stepName : ActivityStatus=$($failed.activityStatus)" -ForegroundColor Red
            if ($failed.errorMessage) {
                Write-Host "      Error: $($failed.errorMessage)" -ForegroundColor Red
            }

            # If the step has an activityId, use Assert-ActivitySuccess for detailed diagnostics
            if ($failed.activityId) {
                try {
                    Assert-ActivitySuccess -ActivityId $failed.activityId -Name $stepName
                }
                catch {
                    # Assert-ActivitySuccess already printed diagnostics, continue to next step
                }
            }
        }
        throw "Schedule execution '$Name' failed: $($failedSteps.Count) step activity/activities had non-success status (ExecutionId: $ExecutionId)"
    }

    if ($executionFailed) {
        # Execution failed but no step-level failures found (e.g. infrastructure error)
        $errorMsg = "Schedule execution '$Name' ended with status: $status"
        if ($execution.errorMessage) {
            $errorMsg += " - Error: $($execution.errorMessage)"
        }
        throw $errorMsg
    }

    Write-Host "  ✓ $Name completed successfully (Status: Complete, $validatedCount step activities OK)" -ForegroundColor Green
}

function ConvertTo-ScheduleStepTime {
    <#
    .SYNOPSIS
        Returns a schedule execution step's time as a DateTime, whatever the current culture.

    .DESCRIPTION
        PowerShell's JSON reader has usually turned the API's ISO 8601 string into a DateTime already, and
        that is returned as it is. Parsing it again would turn it back into text in the invariant culture's
        month-first form and read that in the current culture, which throws outside the US. A string is read
        invariantly, as UTC.
    #>
    [OutputType([datetime])]
    param(
        [Parameter(Mandatory = $true)]
        [object]$Value
    )

    if ($Value -is [datetime]) {
        return $Value
    }

    return [datetime]::Parse(
        [string]$Value,
        [System.Globalization.CultureInfo]::InvariantCulture,
        [System.Globalization.DateTimeStyles]::AdjustToUniversal -bor [System.Globalization.DateTimeStyles]::AssumeUniversal)
}

function Assert-ParallelExecutionTiming {
    <#
    .SYNOPSIS
        Assert that parallel step groups in a schedule execution actually ran concurrently.

    .DESCRIPTION
        Validates that steps sharing the same StepIndex (parallel groups) have overlapping
        execution time ranges, proving they ran concurrently rather than sequentially.

        For each parallel group (2+ steps at the same StepIndex):
        1. All steps must have StartedAt and CompletedAt timestamps
        2. At least one pair of steps must have overlapping time ranges
           (step B started before step A completed)

        This catches the case where parallel steps are incorrectly dispatched sequentially,
        which would otherwise go undetected since the schedule still completes successfully.

    .PARAMETER ExecutionId
        The Schedule Execution ID (GUID) to validate.

    .PARAMETER Name
        A friendly name for the execution (used in output messages).

    .EXAMPLE
        Assert-ParallelExecutionTiming -ExecutionId $execution.id -Name "Complex Parallel Execution"
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$ExecutionId,

        [Parameter(Mandatory=$true)]
        [string]$Name
    )

    $execution = Get-JIMScheduleExecution -Id $ExecutionId

    if (-not $execution) {
        throw "Schedule execution not found: $ExecutionId for '$Name'"
    }

    $steps = $execution.steps
    if (-not $steps -or $steps.Count -eq 0) {
        throw "No steps found in execution '$Name' (ExecutionId: $ExecutionId)"
    }

    # Group steps by stepIndex to find parallel groups
    $stepGroups = @{}
    foreach ($step in $steps) {
        $idx = $step.stepIndex
        if (-not $stepGroups.ContainsKey($idx)) {
            $stepGroups[$idx] = @()
        }
        $stepGroups[$idx] += $step
    }

    $parallelGroupCount = 0
    $validatedGroupCount = 0

    foreach ($idx in ($stepGroups.Keys | Sort-Object)) {
        $group = $stepGroups[$idx]

        # Only validate groups with 2+ steps (parallel groups)
        if ($group.Count -lt 2) {
            continue
        }

        $parallelGroupCount++
        Write-Host "  Validating parallel timing for step index $idx ($($group.Count) steps)..." -ForegroundColor DarkGray

        # Check all steps have timing data
        $stepsWithTiming = @()
        foreach ($s in $group) {
            $stepName = $s.name ?? "Step $idx"
            if (-not $s.startedAt -or -not $s.completedAt) {
                Write-Host "    WARNING: Step '$stepName' (CS=$($s.connectedSystemId)) missing timing data (startedAt=$($s.startedAt), completedAt=$($s.completedAt))" -ForegroundColor Yellow
                continue
            }
            $stepsWithTiming += @{
                Name = $stepName
                ConnectedSystemId = $s.connectedSystemId
                StartedAt = ConvertTo-ScheduleStepTime -Value $s.startedAt
                CompletedAt = ConvertTo-ScheduleStepTime -Value $s.completedAt
            }
        }

        if ($stepsWithTiming.Count -lt 2) {
            Write-Host "    WARNING: Fewer than 2 steps with timing data at index $idx, skipping overlap check" -ForegroundColor Yellow
            continue
        }

        # Log timing details
        foreach ($s in $stepsWithTiming) {
            $duration = ($s.CompletedAt - $s.StartedAt).TotalSeconds
            Write-Host "    $($s.Name) (CS=$($s.ConnectedSystemId)): $($s.StartedAt.ToString('HH:mm:ss.fff')) -> $($s.CompletedAt.ToString('HH:mm:ss.fff')) ($([math]::Round($duration, 1))s)" -ForegroundColor DarkGray
        }

        # Check for any overlapping pair — step B started before step A completed
        $hasOverlap = $false
        for ($i = 0; $i -lt $stepsWithTiming.Count; $i++) {
            for ($j = $i + 1; $j -lt $stepsWithTiming.Count; $j++) {
                $a = $stepsWithTiming[$i]
                $b = $stepsWithTiming[$j]

                # Two ranges overlap if A starts before or when B ends AND B starts before or when A ends.
                # Using -le (<=) handles zero-duration steps that start at the same instant.
                if ($a.StartedAt -le $b.CompletedAt -and $b.StartedAt -le $a.CompletedAt) {
                    $hasOverlap = $true
                    Write-Host "    Overlap confirmed: '$($a.Name)' and '$($b.Name)' ran concurrently" -ForegroundColor DarkGray
                    break
                }
            }
            if ($hasOverlap) { break }
        }

        if (-not $hasOverlap) {
            throw "Parallel step group at index $idx did NOT execute concurrently. Steps ran sequentially despite being in a parallel group. This indicates a bug in the task dispatch pipeline. (ExecutionId: $ExecutionId)"
        }

        $validatedGroupCount++
    }

    if ($parallelGroupCount -eq 0) {
        Write-Host "  No parallel step groups found in execution '$Name' - nothing to validate" -ForegroundColor Yellow
        return
    }

    Write-Host "  ✓ $Name parallel execution validated ($validatedGroupCount/$parallelGroupCount parallel groups confirmed concurrent)" -ForegroundColor Green
}

function Assert-RunRefusedWhilePaused {
    <#
    .SYNOPSIS
        Assert that a request to start a run is refused because synchronisation is paused.

    .DESCRIPTION
        Runs the supplied script block, which starts a Run Profile or a Schedule without asking to run while
        paused, and asserts that it fails with the paused refusal (HTTP 409, whose message reads "Synchronisation
        is paused by <who> since <when>: <reason>") rather than queueing anything. Returns the refusal's message.

    .PARAMETER Action
        The request that must be refused, for example { Start-JIMRunProfile -ConnectedSystemId 1 -RunProfileId 2 }.

    .PARAMETER Name
        A friendly name for the request, used in assertion messages.

    .PARAMETER ExpectedReason
        Text the refusal's message must contain, normally the reason the pause was given.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [scriptblock]$Action,

        [Parameter(Mandatory=$true)]
        [string]$Name,

        [Parameter(Mandatory=$false)]
        [string]$ExpectedReason
    )

    $refusal = $null
    try {
        & $Action | Out-Null
    }
    catch {
        $refusal = $_.Exception.Message
    }

    Assert-NotNull -Value $refusal -Message "$Name is refused while synchronisation is paused"
    Assert-Condition -Condition ($refusal -match '\(409\)' -and $refusal -match 'Synchronisation is paused') -Message "$Name is refused with the paused conflict (got: $refusal)"
    if ($ExpectedReason) {
        Assert-Condition -Condition ($refusal -like "*$ExpectedReason*") -Message "The refusal of $Name names the reason for the pause"
    }

    return $refusal
}

function Assert-ActivityStartedWhilePaused {
    <#
    .SYNOPSIS
        Assert that an Activity records it was started while synchronisation was paused.

    .PARAMETER ActivityId
        The Activity to check.

    .PARAMETER Name
        A friendly name for the Activity, used in assertion messages.

    .PARAMETER ExpectedReason
        The reason the pause was given; the Activity must record it.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$ActivityId,

        [Parameter(Mandatory=$true)]
        [string]$Name,

        [Parameter(Mandatory=$false)]
        [string]$ExpectedReason
    )

    $activity = Get-JIMActivity -Id $ActivityId
    Assert-NotNull -Value $activity -Message "$Name Activity is readable"
    Assert-Condition -Condition (-not [string]::IsNullOrWhiteSpace([string]$activity.startedWhilePausedBy)) -Message "$Name Activity records who paused synchronisation (startedWhilePausedBy)"
    Assert-NotNull -Value $activity.startedWhilePausedActivityId -Message "$Name Activity links the pause's Activity (startedWhilePausedActivityId)"
    if ($ExpectedReason) {
        Assert-Equal -Expected $ExpectedReason -Actual $activity.startedWhilePausedReason -Message "$Name Activity records the reason for the pause"
    }
}

function Resume-SynchronisationIfPaused {
    <#
    .SYNOPSIS
        Resume synchronisation if it is paused. For a scenario's cleanup, so a failed assertion cannot leave it off.

    .DESCRIPTION
        A pause is JIM-wide and never lifts itself. A scenario that pauses synchronisation calls this from a finally
        block so that a failure part-way through leaves it running for whatever runs next. It never throws: a
        failure to resume is reported as a warning, since it must not hide the failure that brought it here.
    #>
    try {
        $state = Get-JIMSynchronisationState
        if ($state -and $state.isPaused) {
            Write-Host "  Resuming synchronisation (the scenario left it paused)..." -ForegroundColor Yellow
            Resume-JIMSynchronisation -Note "Integration scenario cleanup" -Force | Out-Null
        }
    }
    catch {
        Write-Host "  WARNING: could not confirm synchronisation is running again: $($_.Exception.Message)" -ForegroundColor Yellow
    }
}

function Assert-ActivityOutcomeStats {
    <#
    .SYNOPSIS
        Assert that an activity's stats contain expected outcome-based counts.

    .DESCRIPTION
        Retrieves execution statistics for a Run Profile activity and validates
        that specific stat properties match expected values. Used to verify that
        the RPEI outcome graph is correctly recording and surfacing outcomes
        through the stats API endpoint.

    .PARAMETER ActivityId
        The Activity ID (GUID) to validate.

    .PARAMETER Name
        A friendly name for the activity (used in output messages).

    .PARAMETER ExpectedStats
        A hashtable of stat property names and their expected values.
        Only the specified properties are validated; others are ignored.
        Property names match the JSON response (e.g., totalProjections, totalCsoAdds).

    .EXAMPLE
        Assert-ActivityOutcomeStats -ActivityId $syncResult.activityId -Name "Full Sync (Joiner)" -ExpectedStats @{
            totalProjections = 10
            totalAttributeFlows = 10
            totalPendingExports = 10
        }
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$ActivityId,

        [Parameter(Mandatory=$true)]
        [string]$Name,

        [Parameter(Mandatory=$true)]
        [hashtable]$ExpectedStats
    )

    $stats = Get-JIMActivityStats -ActivityId $ActivityId

    if (-not $stats) {
        throw "Could not retrieve statistics for Activity '$Name' (ID: $ActivityId)"
    }

    $failures = @()
    foreach ($key in $ExpectedStats.Keys) {
        $expectedValue = $ExpectedStats[$key]
        $actualValue = $stats.$key

        if ($null -eq $actualValue) {
            $failures += "  Property '$key' not found in stats response"
            continue
        }

        if ($actualValue -ne $expectedValue) {
            $failures += "  $key`: expected $expectedValue, got $actualValue"
        }
    }

    if ($failures.Count -gt 0) {
        $failureDetails = $failures -join "`n"
        Write-Host "  ✗ $Name outcome stats validation failed:" -ForegroundColor Red
        foreach ($f in $failures) {
            Write-Host "    $f" -ForegroundColor Red
        }
        throw "Activity '$Name' outcome stats do not match expected values (ActivityId: $ActivityId):`n$failureDetails"
    }

    $checkedProps = ($ExpectedStats.Keys | Sort-Object) -join ", "
    Write-Host "  ✓ $Name outcome stats validated ($checkedProps)" -ForegroundColor Green
}

function Assert-ActivityItemsHaveOutcomeSummary {
    <#
    .SYNOPSIS
        Assert that execution items for an activity have OutcomeSummary values.

    .DESCRIPTION
        Retrieves execution items for a Run Profile activity and validates that
        at least some items have non-null OutcomeSummary fields. Optionally checks
        that items contain a specific outcome type in their summary string.

        This verifies that the RPEI outcome graph is populating the denormalised
        OutcomeSummary field used for stat chip rendering in the UI.

    .PARAMETER ActivityId
        The Activity ID (GUID) to validate.

    .PARAMETER Name
        A friendly name for the activity (used in output messages).

    .PARAMETER ExpectedOutcomeType
        Optional. If specified, validates that at least one item's OutcomeSummary
        contains this outcome type (e.g., "Projected", "CsoAdded", "Exported").

    .PARAMETER MinItemsWithSummary
        Minimum number of items that must have a non-null OutcomeSummary.
        Defaults to 1.

    .EXAMPLE
        Assert-ActivityItemsHaveOutcomeSummary -ActivityId $syncResult.activityId -Name "Full Sync" -ExpectedOutcomeType "Projected"

    .EXAMPLE
        Assert-ActivityItemsHaveOutcomeSummary -ActivityId $importResult.activityId -Name "CSV Import" -ExpectedOutcomeType "CsoAdded" -MinItemsWithSummary 5
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$ActivityId,

        [Parameter(Mandatory=$true)]
        [string]$Name,

        [Parameter(Mandatory=$false)]
        [string]$ExpectedOutcomeType,

        [Parameter(Mandatory=$false)]
        [int]$MinItemsWithSummary = 1
    )

    # Get first page of execution items
    $items = @(Get-JIMActivity -Id $ActivityId -ExecutionItems | Select-Object -First 100)

    if ($items.Count -eq 0) {
        throw "No execution items found for Activity '$Name' (ID: $ActivityId)"
    }

    # Check how many items have OutcomeSummary
    $itemsWithSummary = @($items | Where-Object { $_.outcomeSummary })
    $summaryCount = $itemsWithSummary.Count

    if ($summaryCount -lt $MinItemsWithSummary) {
        Write-Host "  ✗ $Name - Expected at least $MinItemsWithSummary items with OutcomeSummary, but found $summaryCount" -ForegroundColor Red
        throw "Activity '$Name' has only $summaryCount items with OutcomeSummary (expected at least $MinItemsWithSummary) (ActivityId: $ActivityId)"
    }

    # Check for specific outcome type if requested
    if ($ExpectedOutcomeType) {
        $matchingItems = @($itemsWithSummary | Where-Object { $_.outcomeSummary -match "$ExpectedOutcomeType`:" })
        if ($matchingItems.Count -eq 0) {
            Write-Host "  ✗ $Name - No items have OutcomeSummary containing '$ExpectedOutcomeType'" -ForegroundColor Red
            $sampleSummaries = ($itemsWithSummary | Select-Object -First 3 | ForEach-Object { $_.outcomeSummary }) -join "; "
            throw "Activity '$Name' has no items with OutcomeSummary containing '$ExpectedOutcomeType'. Sample summaries: $sampleSummaries (ActivityId: $ActivityId)"
        }
        Write-Host "  ✓ $Name has $summaryCount items with OutcomeSummary ($($matchingItems.Count) contain '$ExpectedOutcomeType')" -ForegroundColor Green
    }
    else {
        Write-Host "  ✓ $Name has $summaryCount items with OutcomeSummary" -ForegroundColor Green
    }
}

function Assert-MvoAttributeValue {
    <#
    .SYNOPSIS
        Assert a Metaverse Object's attribute value(s), and optionally the Synchronisation Rule
        that won Attribute Priority resolution (#91).

    .DESCRIPTION
        Reads the Metaverse Object via the REST API (Get-JIMMetaverseObject).
        MetaverseObjectAttributeValueDto exposes ContributedBySyncRuleId/Name and NullValue
        (issue #931), so Attribute Priority assertions run over the wire: NullValue distinguishes
        an asserted-null contribution from no contributor at all, and ContributedBySyncRuleId
        names the exact winning Synchronisation Rule when a Connected System could (in later
        scenarios) run more than one import rule into the same attribute. This helper previously
        read the "MetaverseObjectAttributeValues" table directly via psql (the
        Assert-ExportRpeisHaveCsoLink pattern from issue #683) because that data was not on the
        wire; asserting via the API now also proves the DTO exposure and the repository's
        provenance eager-loading on real PostgreSQL.

        Exactly one of -ExpectedValue, -ExpectedValues, -ExpectedReferenceMvoId, -ExpectNoValue or
        -ExpectAssertedNull must be supplied; each targets a different attribute shape (scalar,
        multi-valued set, reference, absence/no-contributor, or a deliberate "Null is a value"
        assertion).

    .PARAMETER MvoId
        The Metaverse Object ID (GUID) to inspect.

    .PARAMETER AttributeName
        The Metaverse Attribute name (e.g. "Job Title", "Manager").

    .PARAMETER ExpectedValue
        Expected scalar value (string-compared) for a single-valued, non-reference attribute.

    .PARAMETER ExpectedValues
        Expected full value set (order-independent) for a multi-valued attribute. Asserts both
        that every expected value is present and that no unexpected extra value is present, so a
        losing contributor's values being still-present (winner-takes-all-values violated) fails
        the assertion just as surely as a missing expected value.

    .PARAMETER ExpectedReferenceMvoId
        Expected target Metaverse Object ID for a Reference-typed attribute.

    .PARAMETER ExpectNoValue
        Asserts the attribute carries no usable value for this Metaverse Object: neither a real
        value row nor an asserted-null marker row (NullValue = true) is required to be absent by
        this switch alone, both collapse to "nothing to show the caller". Use -ExpectAssertedNull
        instead when the test needs to distinguish a deliberate "Null is a value" assertion (a row
        exists, with provenance) from this "nothing at all, no contributor" case.

    .PARAMETER ExpectAssertedNull
        Asserts the attribute carries a deliberate "Null is a value" assertion (#91) rather than
        either a real value or a plain absence: exactly one row exists for the attribute, that row
        has NullValue = true, and none of its real value columns (StringValue, IntValue, LongValue,
        DecimalValue, DateTimeValue, BoolValue, GuidValue, ReferenceValueId) are populated. This holds for
        multi-valued attributes too: an asserted-null MVA collapses to the same single marker row,
        not an empty set of per-value markers (see SyncEngine.AttributeFlow.ApplyNoValueOutcome).
        Combine with -ExpectedContributingSyncRuleName to also assert which Synchronisation Rule
        made the assertion, read directly from the marker row itself (not via the
        Test-MvoContributingSyncRuleName helper below, which deliberately filters NullValue rows
        out for the other modes' incumbent-value provenance checks).

    .PARAMETER ExpectedContributingSyncRuleName
        When supplied, asserts the contributing row's ContributedBySyncRuleId resolves to a
        Synchronisation Rule with this exact name. For every mode except -ExpectAssertedNull this
        checks the (non-null-marker) value row; for -ExpectAssertedNull it checks the marker row
        itself, since that IS the contributing row.

    .PARAMETER Name
        A friendly name for the assertion, used in diagnostics. Defaults to "<AttributeName> on <MvoId>".

    .EXAMPLE
        Assert-MvoAttributeValue -MvoId $aliceMvoId -AttributeName "Job Title" `
            -ExpectedValue "Engineer (Primary)" -ExpectedContributingSyncRuleName "Scenario 014 Primary Import Users"

    .EXAMPLE
        Assert-MvoAttributeValue -MvoId $aliceMvoId -AttributeName "Manager" -ExpectedReferenceMvoId $bobMvoId

    .EXAMPLE
        Assert-MvoAttributeValue -MvoId $aliceMvoId -AttributeName "Other Telephones" `
            -ExpectedValues @("+44 20 7946 1000", "+44 20 7946 1001")

    .EXAMPLE
        Assert-MvoAttributeValue -MvoId $frankMvoId -AttributeName "Job Title" `
            -ExpectAssertedNull -ExpectedContributingSyncRuleName "Scenario 014 Primary Import Users"
    #>
    param(
        [Parameter(Mandatory=$true)]
        [Guid]$MvoId,

        [Parameter(Mandatory=$true)]
        [string]$AttributeName,

        [Parameter(Mandatory=$false)]
        [string]$ExpectedValue,

        [Parameter(Mandatory=$false)]
        [string[]]$ExpectedValues,

        [Parameter(Mandatory=$false)]
        [Guid]$ExpectedReferenceMvoId,

        [Parameter(Mandatory=$false)]
        [switch]$ExpectNoValue,

        [Parameter(Mandatory=$false)]
        [switch]$ExpectAssertedNull,

        [Parameter(Mandatory=$false)]
        [string]$ExpectedContributingSyncRuleName,

        [Parameter(Mandatory=$false)]
        [string]$Name
    )

    $displayName = if ($Name) { $Name } else { "$AttributeName on $MvoId" }

    $modeCount = 0
    if ($PSBoundParameters.ContainsKey('ExpectedValue')) { $modeCount++ }
    if ($PSBoundParameters.ContainsKey('ExpectedValues')) { $modeCount++ }
    if ($PSBoundParameters.ContainsKey('ExpectedReferenceMvoId')) { $modeCount++ }
    if ($ExpectNoValue) { $modeCount++ }
    if ($ExpectAssertedNull) { $modeCount++ }
    if ($modeCount -ne 1) {
        throw "Assert-MvoAttributeValue ($displayName): exactly one of -ExpectedValue, -ExpectedValues, -ExpectedReferenceMvoId, -ExpectNoValue, -ExpectAssertedNull must be supplied."
    }

    $mvo = Get-JIMMetaverseObject -Id $MvoId -ErrorAction Stop
    if (-not $mvo) {
        throw "Assert-MvoAttributeValue ($displayName): Metaverse Object $MvoId was not returned by the API."
    }

    # Project the API's attribute value DTOs into the row shape the assertion branches below
    # consume. Attribute name matching is case-sensitive for parity with the previous direct-SQL
    # implementation (a."Name" = '...'). Null fields stay $null, which the truthiness checks in
    # the branches treat identically to the empty strings psql used to return.
    $rows = @($mvo.attributeValues | Where-Object { $_.attributeName -ceq $AttributeName } | ForEach-Object {
        [PSCustomObject]@{
            StringValue      = $_.stringValue
            IntValue         = $_.intValue
            LongValue        = $_.longValue
            DecimalValue     = $_.decimalValue
            DateTimeValue    = $_.dateTimeValue
            # Rendered as 'true'/'false'/'' text for parity with the previous psql CASE expression:
            # the asserted-null corruption check below must treat an explicit false as a populated
            # real value column, and a bare $false would be falsy and slip through.
            BoolValue        = if ($null -eq $_.boolValue) { '' } elseif ($_.boolValue) { 'true' } else { 'false' }
            GuidValue        = $_.guidValue
            ReferenceValueId = $_.referenceValueId
            NullValue        = [bool]$_.nullValue
            SyncRuleId       = $_.contributedBySyncRuleId
            SyncRuleName     = $_.contributedBySyncRuleName
            SystemId         = $_.contributedBySystemId
            SystemName       = $_.contributedBySystemName
        }
    })

    # Nested so the two call sites below (ExpectNoValue and every value-shape branch) share one
    # implementation without exporting a second public function for what is an internal step.
    function Test-MvoContributingSyncRuleName {
        param($Rows, [string]$ExpectedRuleName)

        $contributingNames = @($Rows | Where-Object { -not $_.NullValue -and $_.SyncRuleName } | Select-Object -ExpandProperty SyncRuleName -Unique)
        if ($contributingNames.Count -eq 0) {
            Write-Host "  ✗ $displayName - expected contributing Synchronisation Rule '$ExpectedRuleName' but no row carries ContributedBySyncRuleId" -ForegroundColor Red
            throw "Assertion failed: $displayName expected contributing Synchronisation Rule '$ExpectedRuleName' but no row carries ContributedBySyncRuleId."
        }
        if ($contributingNames.Count -gt 1 -or $contributingNames[0] -ne $ExpectedRuleName) {
            Write-Host "  ✗ $displayName - expected contributing Synchronisation Rule '$ExpectedRuleName', found: $($contributingNames -join ', ')" -ForegroundColor Red
            throw "Assertion failed: $displayName expected contributing Synchronisation Rule '$ExpectedRuleName', found '$($contributingNames -join ', ')'"
        }
        Write-Host "  ✓ $displayName - contributed by Synchronisation Rule '$ExpectedRuleName'" -ForegroundColor Green
    }

    if ($ExpectAssertedNull) {
        if ($rows.Count -ne 1) {
            Write-Host "  ✗ $displayName - expected exactly one asserted-null marker row, found $($rows.Count)" -ForegroundColor Red
            foreach ($r in $rows) {
                Write-Host "    NullValue=$($r.NullValue) StringValue='$($r.StringValue)' ReferenceValueId='$($r.ReferenceValueId)' ContributedBy='$($r.SyncRuleName)'" -ForegroundColor Red
            }
            throw "Assertion failed: $displayName expected exactly one asserted-null marker row, found $($rows.Count)."
        }

        $markerRow = $rows[0]
        if (-not $markerRow.NullValue) {
            Write-Host "  ✗ $displayName - the single row present is not an asserted-null marker (NullValue=false)" -ForegroundColor Red
            throw "Assertion failed: $displayName expected an asserted-null marker row (NullValue=true) but found NullValue=false."
        }

        # An asserted-null marker row must carry no real value in any column; a marker that also
        # carries a real value would mean the clear-then-mark logic in ApplyNoValueOutcome regressed.
        $populatedRealColumns = @()
        if ($markerRow.StringValue) { $populatedRealColumns += "StringValue='$($markerRow.StringValue)'" }
        if ($markerRow.IntValue) { $populatedRealColumns += "IntValue='$($markerRow.IntValue)'" }
        if ($markerRow.LongValue) { $populatedRealColumns += "LongValue='$($markerRow.LongValue)'" }
        if ($markerRow.DecimalValue) { $populatedRealColumns += "DecimalValue='$($markerRow.DecimalValue)'" }
        if ($markerRow.DateTimeValue) { $populatedRealColumns += "DateTimeValue='$($markerRow.DateTimeValue)'" }
        if ($markerRow.BoolValue) { $populatedRealColumns += "BoolValue='$($markerRow.BoolValue)'" }
        if ($markerRow.GuidValue) { $populatedRealColumns += "GuidValue='$($markerRow.GuidValue)'" }
        if ($markerRow.ReferenceValueId) { $populatedRealColumns += "ReferenceValueId='$($markerRow.ReferenceValueId)'" }
        if ($populatedRealColumns.Count -gt 0) {
            Write-Host "  ✗ $displayName - asserted-null marker row unexpectedly carries real value column(s): $($populatedRealColumns -join ', ')" -ForegroundColor Red
            throw "Assertion failed: $displayName asserted-null marker row carries real value column(s): $($populatedRealColumns -join ', ')"
        }
        Write-Host "  ✓ $displayName - exactly one asserted-null marker row present, no real value columns populated" -ForegroundColor Green

        if ($ExpectedContributingSyncRuleName) {
            if ($markerRow.SyncRuleName -ne $ExpectedContributingSyncRuleName) {
                Write-Host "  ✗ $displayName - expected asserted-null provenance '$ExpectedContributingSyncRuleName', found '$($markerRow.SyncRuleName)'" -ForegroundColor Red
                throw "Assertion failed: $displayName expected asserted-null provenance '$ExpectedContributingSyncRuleName', found '$($markerRow.SyncRuleName)'"
            }
            Write-Host "  ✓ $displayName - asserted-null marker contributed by Synchronisation Rule '$ExpectedContributingSyncRuleName'" -ForegroundColor Green
        }

        return
    }

    if ($ExpectNoValue) {
        $realRows = @($rows | Where-Object { -not $_.NullValue })
        if ($realRows.Count -gt 0) {
            Write-Host "  ✗ $displayName - expected no value, found $($realRows.Count) row(s)" -ForegroundColor Red
            foreach ($r in $realRows) {
                Write-Host "    StringValue='$($r.StringValue)' ReferenceValueId='$($r.ReferenceValueId)' ContributedBy='$($r.SyncRuleName)'" -ForegroundColor Red
            }
            throw "Assertion failed: $displayName expected no value but found $($realRows.Count) row(s)."
        }
        Write-Host "  ✓ $displayName - no value present (as expected)" -ForegroundColor Green

        if ($ExpectedContributingSyncRuleName) {
            Test-MvoContributingSyncRuleName -Rows $rows -ExpectedRuleName $ExpectedContributingSyncRuleName
        }
        return
    }

    if ($rows.Count -eq 0) {
        throw "Assertion failed: $displayName has no attribute value row(s) in the Metaverse (expected a contributor)."
    }

    if ($PSBoundParameters.ContainsKey('ExpectedReferenceMvoId')) {
        $expected = $ExpectedReferenceMvoId.ToString()
        $actual = @($rows | Where-Object { -not $_.NullValue } | Select-Object -ExpandProperty ReferenceValueId)
        if ($actual.Count -ne 1 -or $actual[0] -ne $expected) {
            Write-Host "  ✗ $displayName - expected reference to $expected, found: $($actual -join ', ')" -ForegroundColor Red
            throw "Assertion failed: $displayName expected reference MVO '$expected', found '$($actual -join ', ')'"
        }
        Write-Host "  ✓ $displayName - reference resolves to expected MVO ($expected)" -ForegroundColor Green
    }
    elseif ($PSBoundParameters.ContainsKey('ExpectedValue')) {
        $realRows = @($rows | Where-Object { -not $_.NullValue })
        if ($realRows.Count -ne 1) {
            throw "Assertion failed: $displayName expected exactly one value row for a single-valued attribute, found $($realRows.Count)."
        }
        $r = $realRows[0]
        $actual =
            if ($r.StringValue) { $r.StringValue }
            elseif ($r.IntValue) { $r.IntValue }
            elseif ($r.LongValue) { $r.LongValue }
            elseif ($r.DecimalValue) { $r.DecimalValue }
            elseif ($r.DateTimeValue) { $r.DateTimeValue }
            elseif ($r.BoolValue) { $r.BoolValue }
            elseif ($r.GuidValue) { $r.GuidValue }
            else { '' }
        if ($actual -ne $ExpectedValue) {
            Write-Host "  ✗ $displayName - expected '$ExpectedValue', got '$actual'" -ForegroundColor Red
            throw "Assertion failed: $displayName expected '$ExpectedValue', got '$actual'"
        }
        Write-Host "  ✓ $displayName - value is '$actual' (as expected)" -ForegroundColor Green
    }
    elseif ($PSBoundParameters.ContainsKey('ExpectedValues')) {
        $realRows = @($rows | Where-Object { -not $_.NullValue })
        # Wrapped whole in @(): a pipeline yielding one value unwraps to a scalar, and .Count on a scalar throws under
        # StrictMode, so an expected set of exactly one value would otherwise fail with "property 'Count' cannot be found".
        $actualValues = @(@($realRows | ForEach-Object {
            if ($_.StringValue) { $_.StringValue }
            elseif ($_.ReferenceValueId) { $_.ReferenceValueId }
            elseif ($_.IntValue) { $_.IntValue }
            elseif ($_.LongValue) { $_.LongValue }
            elseif ($_.DecimalValue) { $_.DecimalValue }
            elseif ($_.DateTimeValue) { $_.DateTimeValue }
            elseif ($_.GuidValue) { $_.GuidValue }
            else { $null }
        }) | Where-Object { $null -ne $_ })

        $expectedSet = [System.Collections.Generic.HashSet[string]]::new([string[]]$ExpectedValues, [System.StringComparer]::Ordinal)
        $actualSet = [System.Collections.Generic.HashSet[string]]::new([string[]]$actualValues, [System.StringComparer]::Ordinal)

        $missing = @($ExpectedValues | Where-Object { -not $actualSet.Contains($_) })
        $unexpected = @($actualValues | Where-Object { -not $expectedSet.Contains($_) })

        if ($missing.Count -gt 0 -or $unexpected.Count -gt 0) {
            Write-Host "  ✗ $displayName - value set mismatch" -ForegroundColor Red
            if ($missing.Count -gt 0) { Write-Host "    Missing: $($missing -join ', ')" -ForegroundColor Red }
            if ($unexpected.Count -gt 0) { Write-Host "    Unexpected (should have lost priority resolution): $($unexpected -join ', ')" -ForegroundColor Red }
            throw "Assertion failed: $displayName value set mismatch. Missing: $($missing -join ', '); Unexpected: $($unexpected -join ', ')"
        }
        Write-Host "  ✓ $displayName - value set matches expected ($($actualValues.Count) value(s))" -ForegroundColor Green
    }

    if ($ExpectedContributingSyncRuleName) {
        Test-MvoContributingSyncRuleName -Rows $rows -ExpectedRuleName $ExpectedContributingSyncRuleName
    }
}

function Get-MvoDeletionMarkers {
    <#
    .SYNOPSIS
        Reads a Metaverse Object's deletion-scheduling markers directly from the database.

    .DESCRIPTION
        The MVO detail REST API (MetaverseObjectDto) exposes LastConnectorDisconnectedDate and
        IsPendingDeletion, but does not expose the trigger-recording fields added for #119
        (DeletionTriggeredBySystemId/Name, DeletionPolicySnapshotJson) or the deletion-initiator
        audit fields (DeletionInitiatedByType/Id/Name), so tests that need to assert on those read
        the MetaverseObjects table via psql in the jim.database container instead (same pattern as
        Assert-ExportRpeisHaveCsoLink). Used by Scenario 004's deletion-rule trigger-mode tests and by
        Scenario 005's same-page rejoin cancellation probe (#1612).

    .PARAMETER MvoId
        The Metaverse Object ID (GUID) to inspect.

    .OUTPUTS
        A hashtable:
        - TriggeredBySystemId: [int] or $null (DeletionTriggeredBySystemId)
        - TriggeredBySystemName: [string] or $null (DeletionTriggeredBySystemName)
        - HasPolicySnapshot: [bool] - whether DeletionPolicySnapshotJson is set
        - IsMarkedForDeletion: [bool] - whether LastConnectorDisconnectedDate is set
        - InitiatedByType: [int] - DeletionInitiatedByType (the ActivityInitiatorType enum's numeric
          value; 0 = NotSet/unset)
        - InitiatedById: [string] or $null (DeletionInitiatedById)
        - InitiatedByName: [string] or $null (DeletionInitiatedByName)

    .EXAMPLE
        $markers = Get-MvoDeletionMarkers -MvoId $mvoId
        if ($markers.IsMarkedForDeletion) { ... }

    .EXAMPLE
        $markers = Get-MvoDeletionMarkers -MvoId $mvoId
        # every marker cleared (a cancelled/never-scheduled deletion):
        $cleared = -not $markers.IsMarkedForDeletion -and $null -eq $markers.TriggeredBySystemId `
            -and -not $markers.HasPolicySnapshot -and $markers.InitiatedByType -eq 0
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$MvoId
    )

    # Validate the id is a well-formed GUID before substituting into SQL. The query interpolates the
    # id directly because psql -c does not support bind parameters over docker compose exec;
    # restricting to a GUID closes the only realistic injection vector.
    $parsedId = [Guid]::Empty
    if (-not [Guid]::TryParse($MvoId, [ref]$parsedId)) {
        throw "Get-MvoDeletionMarkers: MvoId '$MvoId' is not a valid GUID."
    }
    $safeMvoId = $parsedId.ToString()

    $query = @"
SELECT COALESCE("DeletionTriggeredBySystemId"::text, ''),
       COALESCE("DeletionTriggeredBySystemName", ''),
       CASE WHEN "DeletionPolicySnapshotJson" IS NULL THEN 'f' ELSE 't' END,
       CASE WHEN "LastConnectorDisconnectedDate" IS NULL THEN 'f' ELSE 't' END,
       "DeletionInitiatedByType",
       COALESCE("DeletionInitiatedById"::text, ''),
       COALESCE("DeletionInitiatedByName", '')
FROM "MetaverseObjects"
WHERE "Id" = '$safeMvoId';
"@

    $row = docker exec -i (Get-IntegrationLane).DatabaseContainer psql -t -A -F '|' -U jim -d jim -c $query 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Get-MvoDeletionMarkers: psql query failed for MVO $MvoId. Output: $row"
    }

    $rowText = ($row | Out-String).Trim()
    if (-not $rowText) {
        throw "Get-MvoDeletionMarkers: no MetaverseObjects row found for MVO $MvoId."
    }

    $parts = $rowText.Split('|')
    if ($parts.Count -lt 7) {
        throw "Get-MvoDeletionMarkers: unexpected psql output for MVO ${MvoId}: '$rowText'"
    }
    return @{
        TriggeredBySystemId   = if ($parts[0]) { [int]$parts[0] } else { $null }
        TriggeredBySystemName = if ($parts[1]) { $parts[1] } else { $null }
        HasPolicySnapshot     = ($parts[2] -eq 't')
        IsMarkedForDeletion   = ($parts[3] -eq 't')
        InitiatedByType       = [int]$parts[4]
        InitiatedById         = if ($parts[5]) { $parts[5] } else { $null }
        InitiatedByName       = if ($parts[6]) { $parts[6] } else { $null }
    }
}

function Get-JimExpectedErrorsPath {
    <#
    .SYNOPSIS
        Resolves where expected error declarations are recorded: the given path, or JIM_EXPECTED_ERRORS_PATH.
    #>
    param([string]$Path)

    if (-not [string]::IsNullOrWhiteSpace($Path)) { return $Path }
    return $env:JIM_EXPECTED_ERRORS_PATH
}

function Add-JimExpectedError {
    <#
    .SYNOPSIS
        Declares an Error line a scenario step provokes on purpose, so the error watcher and the end-of-run log scan
        ignore it.

    .DESCRIPTION
        Some steps exist to make JIM log an Error: a target refusing a generated value with Collision Remediation
        switched off, an export JIM parks for a decision (Unique Value Generation, #242, release 4). Without a
        declaration the live watcher (Start-JimErrorWatcher) writes that line to its sentinel, which aborts every
        Start-JIMRunProfile -Wait that follows, and Assert-NoWorkerErrors fails the run at the end.

        A declaration is a regular expression scoped to a step: it excuses an Error line only when the line matches
        AND was logged between this call and Complete-JimExpectedError for the same step (plus its grace period).
        Every other Error line still fails the run, including the same text logged outside the step. Declare as
        narrowly as the line allows: name the error type and, where it appears, the object or system.

        Declarations are appended to a JSON-lines file, because the watcher's tailing jobs are separate processes
        and the end-of-run scan runs in the runner after the scenario has returned: both read the file. The runner
        sets JIM_EXPECTED_ERRORS_PATH for the scenario; with neither that nor -Path, this throws rather than leave
        the line undeclared and the run failing for a reason that would read as a product fault.

    .PARAMETER Step
        The scenario step the declaration belongs to; Complete-JimExpectedError closes it by this name.

    .PARAMETER Pattern
        Regular expression the Error line must match. Must be valid and non-empty.

    .PARAMETER Path
        The declarations file. Defaults to JIM_EXPECTED_ERRORS_PATH.

    .OUTPUTS
        The declaration recorded.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$Step,

        [Parameter(Mandatory = $true)]
        [string]$Pattern,

        [Parameter(Mandatory = $false)]
        [string]$Path
    )

    if ([string]::IsNullOrWhiteSpace($Pattern)) {
        throw "An expected error pattern must not be empty: it would excuse every Error line."
    }
    try {
        [void][regex]::new($Pattern)
    }
    catch {
        throw "The expected error pattern '$Pattern' is not a valid regular expression: $($_.Exception.Message)"
    }

    $resolved = Get-JimExpectedErrorsPath -Path $Path
    if ([string]::IsNullOrWhiteSpace($resolved)) {
        throw "Cannot declare an expected error for step '$Step': no -Path given and JIM_EXPECTED_ERRORS_PATH is not set (run the scenario through Run-IntegrationTests.ps1)."
    }

    $directory = Split-Path -Parent $resolved
    if ($directory -and -not (Test-Path $directory)) {
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
    }

    # One second earlier than now: docker's timestamps and this clock are the same host's, but a line logged in the
    # instant before the call must not fall outside the window.
    $declaration = [PSCustomObject]@{
        Step    = $Step
        Pattern = $Pattern
        From    = (Get-Date).ToUniversalTime().AddSeconds(-1).ToString('o')
        Until   = $null
    }
    [System.IO.File]::AppendAllText($resolved, ($declaration | ConvertTo-Json -Compress) + "`n")

    return (ConvertTo-JimExpectedErrorDeclaration -Record $declaration)
}

function Complete-JimExpectedError {
    <#
    .SYNOPSIS
        Closes a step's expected error declarations: lines logged after the grace period are errors again.

    .PARAMETER Step
        The step named in Add-JimExpectedError.

    .PARAMETER GraceSeconds
        How long after this call a matching line is still excused, for a line the worker writes just after the
        step's last Activity reports completion. Default 5.

    .PARAMETER Path
        The declarations file. Defaults to JIM_EXPECTED_ERRORS_PATH.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$Step,

        [Parameter(Mandatory = $false)]
        [int]$GraceSeconds = 5,

        [Parameter(Mandatory = $false)]
        [string]$Path
    )

    $resolved = Get-JimExpectedErrorsPath -Path $Path
    if ([string]::IsNullOrWhiteSpace($resolved) -or -not (Test-Path $resolved)) {
        return
    }

    $until = (Get-Date).ToUniversalTime().AddSeconds($GraceSeconds).ToString('o')
    $records = @(Get-Content -Path $resolved | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object {
        $record = $_ | ConvertFrom-Json
        if ($record.Step -eq $Step -and -not $record.Until) {
            $record.Until = $until
        }
        $record
    })

    # Rewrite whole; the tailing jobs only ever read this file, and a reader racing the rewrite at worst sees the
    # declaration still open for one line.
    $content = ($records | ForEach-Object { ($_ | ConvertTo-Json -Compress) }) -join "`n"
    [System.IO.File]::WriteAllText($resolved, $content + "`n")
}

function ConvertTo-JimExpectedErrorDeclaration {
    <#
    .SYNOPSIS
        Normalises a stored declaration: From and Until as UTC DateTime (Until null while the step is open).
    #>
    param([Parameter(Mandatory = $true)]$Record)

    $toUtc = {
        param($value)
        if ($null -eq $value -or ($value -is [string] -and [string]::IsNullOrWhiteSpace($value))) { return $null }
        if ($value -is [datetime]) { return $value.ToUniversalTime() }
        if ($value -is [datetimeoffset]) { return $value.UtcDateTime }
        return [datetime]::Parse([string]$value, [System.Globalization.CultureInfo]::InvariantCulture,
            [System.Globalization.DateTimeStyles]::AdjustToUniversal -bor [System.Globalization.DateTimeStyles]::AssumeUniversal)
    }

    return [PSCustomObject]@{
        Step    = [string]$Record.Step
        Pattern = [string]$Record.Pattern
        From    = & $toUtc $Record.From
        Until   = & $toUtc $Record.Until
    }
}

function Get-JimExpectedErrors {
    <#
    .SYNOPSIS
        Reads the expected error declarations; empty when there are none.

    .PARAMETER Path
        The declarations file. Defaults to JIM_EXPECTED_ERRORS_PATH.
    #>
    param([Parameter(Mandatory = $false)][string]$Path)

    $resolved = Get-JimExpectedErrorsPath -Path $Path
    if ([string]::IsNullOrWhiteSpace($resolved) -or -not (Test-Path $resolved)) {
        return @()
    }

    return @(Get-Content -Path $resolved -ErrorAction SilentlyContinue |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
        ForEach-Object { ConvertTo-JimExpectedErrorDeclaration -Record ($_ | ConvertFrom-Json) })
}

function Test-JimExpectedErrorLine {
    <#
    .SYNOPSIS
        Whether an Error line is excused by a declaration: it matches the pattern and was logged inside the step's
        window.

    .PARAMETER Line
        The log line (with or without docker's timestamp prefix).

    .PARAMETER Timestamp
        When docker says the line was logged (UTC). A line without one is never excused.

    .PARAMETER Declarations
        From Get-JimExpectedErrors.

    .OUTPUTS
        [bool]
    #>
    param(
        [Parameter(Mandatory = $true)]
        [AllowEmptyString()]
        [string]$Line,

        [Parameter(Mandatory = $false)]
        [Nullable[datetime]]$Timestamp,

        [Parameter(Mandatory = $false)]
        [AllowEmptyCollection()]
        [object[]]$Declarations = @()
    )

    if ($null -eq $Timestamp -or -not $Declarations) {
        return $false
    }

    $at = ([datetime]$Timestamp).ToUniversalTime()
    foreach ($declaration in $Declarations) {
        if ($null -eq $declaration -or -not $declaration.Pattern) { continue }
        if ($declaration.From -and $at -lt $declaration.From) { continue }
        if ($declaration.Until -and $at -gt $declaration.Until) { continue }
        if ($Line -match $declaration.Pattern) { return $true }
    }
    return $false
}

function Split-DockerLogTimestamp {
    <#
    .SYNOPSIS
        Splits the RFC 3339 timestamp `docker logs --timestamps` prefixes from a line.

    .OUTPUTS
        PSCustomObject with Timestamp (UTC DateTime, or null when the line carries none) and Text.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [AllowEmptyString()]
        [string]$Line
    )

    if ($Line -match '^(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2})(\.\d+)?Z (.*)$') {
        # Docker writes nanoseconds; DateTime holds ticks (100ns), so keep at most seven fractional digits.
        $fraction = if ($Matches[2]) { $Matches[2].Substring(0, [Math]::Min(8, $Matches[2].Length)) } else { '' }
        $timestamp = [datetime]::ParseExact("$($Matches[1])$($fraction)Z",
            [string[]]@("yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"),
            [System.Globalization.CultureInfo]::InvariantCulture,
            [System.Globalization.DateTimeStyles]::AdjustToUniversal -bor [System.Globalization.DateTimeStyles]::AssumeUniversal)
        return [PSCustomObject]@{ Timestamp = $timestamp; Text = $Matches[3] }
    }

    return [PSCustomObject]@{ Timestamp = $null; Text = $Line }
}

function Get-JimErrorLinePattern {
    <#
    .SYNOPSIS
        Returns the regex used to detect Error and Fatal level log lines.

    .DESCRIPTION
        Shared by Start-JimErrorWatcher and Assert-NoWorkerErrors so both layers
        of error detection agree on what constitutes an error line. Covers every
        format the JIM services emit:

          - Serilog console text template, which renders the level inside the
            same bracket pair as the timestamp: '[16:33:02 ERR]', '[16:33:02 FTL]'.
            Also matches a bare '[ERR]'/'[FTL]' should the template ever change.
          - CLEF/compact JSON (RenderedCompactJsonFormatter): '"@l":"Error"',
            '"@l":"Fatal"'. CLEF omits @l entirely for Information-level events,
            so anchoring on the @l property cannot false-positive on messages
            that merely contain the word 'Error'.

    .OUTPUTS
        [string] Regex pattern.
    #>
    return '\[(?:[^\]]*\s)?(?:ERR|FTL)\]|"@l"\s*:\s*"(?:Error|Fatal)"'
}

function Start-JimErrorWatcher {
    <#
    .SYNOPSIS
        Starts background jobs that tail JIM container logs for Error/Fatal lines.

    .DESCRIPTION
        Spawns one background job per target container (jim.web, jim.worker,
        jim.scheduler) that runs `docker logs --since <time> -f <container>` and
        appends any Error or Fatal level line (see Get-JimErrorLinePattern) to a
        shared sentinel file.

        Returns a handle object containing the jobs, the sentinel file path, the
        start time, and an optional regex of allowed patterns to ignore.

        The sentinel file is plain text; each line is prefixed with the container
        name and a UTC timestamp so callers can tell where the error came from.

        This is the live half of the two-layer error detection strategy; the
        post-scenario scan via Assert-NoWorkerErrors is the belt-and-braces layer.

    .PARAMETER SentinelPath
        Path to the sentinel file where detected error lines are written.
        The file is created empty at start time.

    .PARAMETER Since
        DateTime marking the start of the log window. Passed to `docker logs --since`.
        Use the scenario start time so we don't pick up lines from earlier phases.

    .PARAMETER AllowPattern
        Optional regex. Lines matching this pattern are NOT written to the sentinel
        file, even if they match the error pattern. Use sparingly and only for
        genuinely benign patterns confirmed to not indicate a real failure.

    .PARAMETER Containers
        Container names to tail. Defaults to jim.web, jim.worker, jim.scheduler.

    .PARAMETER DockerCommand
        The docker executable the watcher runs, by name or full path. Defaults to `docker` found on PATH. Exists so a
        test can run a stand-in by its path without changing PATH for the whole test session.

    .PARAMETER ExpectedErrorsPath
        The expected error declarations file (Add-JimExpectedError). Defaults to
        JIM_EXPECTED_ERRORS_PATH. An Error line a scenario step declared, logged
        inside that step's window, is not written to the sentinel, so it neither
        aborts a Run Profile wait nor fails the run.

    .OUTPUTS
        PSCustomObject with Jobs, SentinelPath, StartTime, AllowPattern.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$SentinelPath,

        [Parameter(Mandatory=$true)]
        [datetime]$Since,

        [Parameter(Mandatory=$false)]
        [string]$AllowPattern = '',

        [Parameter(Mandatory=$false)]
        [string[]]$Containers = (Get-JimServiceContainers),

        [Parameter(Mandatory=$false)]
        [string]$ExpectedErrorsPath = $env:JIM_EXPECTED_ERRORS_PATH,

        [Parameter(Mandatory=$false)]
        [string]$DockerCommand = 'docker'
    )

    # Ensure sentinel file exists and is empty
    $sentinelDir = Split-Path -Parent $SentinelPath
    if ($sentinelDir -and -not (Test-Path $sentinelDir)) {
        New-Item -ItemType Directory -Path $sentinelDir -Force | Out-Null
    }
    Set-Content -Path $SentinelPath -Value '' -NoNewline -Encoding UTF8

    # `docker logs --since` expects RFC3339 or a Go duration. Use RFC3339 with
    # a 1-second cushion so we don't miss any line racing the watcher start.
    $sinceString = $Since.AddSeconds(-1).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")

    $helperDefinitions = @{}
    foreach ($name in 'Get-JimExpectedErrorsPath', 'ConvertTo-JimExpectedErrorDeclaration', 'Get-JimExpectedErrors', 'Test-JimExpectedErrorLine', 'Split-DockerLogTimestamp') {
        $helperDefinitions[$name] = (Get-Command -Name $name -CommandType Function).Definition
    }

    $jobs = @()
    foreach ($container in $Containers) {
        $job = Start-Job -Name "jim-err-watcher-$container" -ScriptBlock {
            param($containerName, $since, $sentinel, $allowPattern, $errorPattern, $expectedErrorsPath, $helperDefinitions, $dockerCommand)

            # The job is a separate process: recreate the expected-error helpers it needs from their definitions.
            foreach ($name in $helperDefinitions.Keys) {
                Set-Item -Path "function:$name" -Value ([scriptblock]::Create($helperDefinitions[$name]))
            }

            # `docker logs -f ... 2>&1` merges stderr into stdout so the pipeline
            # sees every log line regardless of which stream the sink uses. The
            # pipeline is line-buffered, so each match is written to the sentinel
            # the moment it arrives. --timestamps gives each line docker's own
            # time, which places it inside or outside a step's expected-error
            # window (Add-JimExpectedError).
            & $dockerCommand logs --timestamps --since $since -f $containerName 2>&1 | ForEach-Object {
                $line = [string]$_
                if ($null -eq $_) { return }
                if ($line -match $errorPattern) {
                    if ($allowPattern -and ($line -match $allowPattern)) { return }
                    # Re-read per error line, not once: the scenario declares as it goes.
                    $declarations = @(Get-JimExpectedErrors -Path $expectedErrorsPath)
                    if ($declarations.Count -gt 0) {
                        $parsed = Split-DockerLogTimestamp -Line $line
                        if (Test-JimExpectedErrorLine -Line $parsed.Text -Timestamp $parsed.Timestamp -Declarations $declarations) { return }
                    }
                    $stamp = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
                    # Open/append/close per line so the sentinel is durable even
                    # if the watcher is killed mid-stream.
                    [System.IO.File]::AppendAllText($sentinel, "[$stamp] [$containerName] $line`n")
                }
            }
        } -ArgumentList $container, $sinceString, $SentinelPath, $AllowPattern, (Get-JimErrorLinePattern), $ExpectedErrorsPath, $helperDefinitions, $DockerCommand

        $jobs += $job
    }

    return [PSCustomObject]@{
        Jobs         = $jobs
        SentinelPath = $SentinelPath
        StartTime    = $Since
        AllowPattern = $AllowPattern
        Containers   = $Containers
    }
}

function Test-JimErrorWatcher {
    <#
    .SYNOPSIS
        Returns $true if the watcher sentinel file contains any entries.

    .DESCRIPTION
        Lightweight check callable from polling loops. Does not stop the watcher
        or drain jobs; safe to call as often as needed.

    .PARAMETER Handle
        The handle returned by Start-JimErrorWatcher.

    .OUTPUTS
        [bool] True if one or more error lines have been captured.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [PSCustomObject]$Handle
    )

    if (-not (Test-Path $Handle.SentinelPath)) {
        return $false
    }

    $info = Get-Item $Handle.SentinelPath
    return ($info.Length -gt 0)
}

function Clear-JimErrorWatcher {
    <#
    .SYNOPSIS
        Takes whatever the watcher has captured so far and empties the sentinel.

    .DESCRIPTION
        The sentinel accumulates for the whole run, and Start-JIMRunProfile -Wait aborts whenever it is
        non-empty. That is right for a scenario that stops at its first failure, and wrong for one that
        deliberately carries on: a single early error latches the sentinel, so every Run Profile wait
        afterwards aborts and every remaining step reports a failure it never actually had. Scenario 016
        lost nineteen Oracle rows and half of SQL Server that way, to four errors raised before any of
        them ran.

        Draining rather than merely truncating, so the caller can attribute the lines to the step that
        produced them instead of losing them. A caller that wants the whole run's errors accumulates
        what this returns.

    .PARAMETER Handle
        The handle returned by Start-JimErrorWatcher. Optional: a scenario script does not own the
        watcher, so when this is omitted the sentinel is taken from the JIM_RUNPROFILE_ABORT_SENTINEL
        environment variable the runner sets, which is the same file Start-JIMRunProfile aborts on.

    .OUTPUTS
        [string[]] The error lines captured since the last drain. Empty if there were none.
    #>
    param(
        [Parameter(Mandatory=$false)]
        [PSCustomObject]$Handle
    )

    $sentinelPath = if ($Handle) { $Handle.SentinelPath } else { $env:JIM_RUNPROFILE_ABORT_SENTINEL }

    if ([string]::IsNullOrWhiteSpace($sentinelPath) -or -not (Test-Path $sentinelPath)) {
        return @()
    }

    $lines = @(Get-Content -Path $sentinelPath -ErrorAction SilentlyContinue | Where-Object { $_ -ne '' })

    # The tailing jobs append to this file continuously, so a line arriving between the read above and
    # the truncation below is lost rather than double-counted. That is the right way round: a duplicate
    # would fail a step that had already been reported, which is the very cascade this exists to stop.
    Set-Content -Path $sentinelPath -Value '' -NoNewline -Encoding UTF8

    return $lines
}

function Stop-JimErrorWatcher {
    <#
    .SYNOPSIS
        Stops the watcher jobs and returns captured error lines.

    .DESCRIPTION
        Stops and removes the background docker-logs jobs, then reads the
        sentinel file and returns its lines. Call this from a `finally` block
        so the jobs are always cleaned up, even when the scenario throws.

    .PARAMETER Handle
        The handle returned by Start-JimErrorWatcher.

    .OUTPUTS
        [string[]] Array of captured error lines (empty if no errors were seen).
    #>
    param(
        [Parameter(Mandatory=$true)]
        [PSCustomObject]$Handle
    )

    foreach ($job in $Handle.Jobs) {
        try {
            Stop-Job -Job $job -ErrorAction SilentlyContinue
            Remove-Job -Job $job -Force -ErrorAction SilentlyContinue
        }
        catch {
            # Best-effort cleanup; swallow so we always attempt the next job.
        }
    }

    if (-not (Test-Path $Handle.SentinelPath)) {
        return @()
    }

    $lines = @(Get-Content -Path $Handle.SentinelPath -ErrorAction SilentlyContinue | Where-Object { $_ -ne '' })
    return $lines
}

function Clear-StaleIntegrationMonitors {
    <#
    .SYNOPSIS
        Reap monitor processes and sidecar containers leaked by a previous
        crashed or hard-killed runner (#918).

    .DESCRIPTION
        A healthy run stops its own monitors in the scenario finally block, so
        anything matched here is stale by definition. Concurrent runner
        invocations are impossible on one host (shared container names, ports
        and volumes), which makes a host-wide sweep safe.

        Reaps three monitor types:
        - docker-stats samplers (Capture-DockerStats.ps1): matched by command
          line, covering both the .NET global-tool shim and the dotnet child
          that survives it.
        - volume-audit sidecar containers: matched by the
          jim-integration-monitor label (with a name-prefix fallback for
          containers created before the label existed).
        - docker events capturers: matched by the runner's distinctive
          --format string.

        Also removes leftover *.stop signal files in the results directory.

    .PARAMETER ResultsPath
        The runner's results directory, used to clear leftover stop files.

    .OUTPUTS
        None. Logs one summary line, plus a line per reaped stray.
    #>
    param(
        [string]$ResultsPath
    )

    $reapedProcesses = 0
    $reapedContainers = 0

    $strayProcesses = @(Get-Process -ErrorAction SilentlyContinue | Where-Object {
        $_.Id -ne $PID -and $_.CommandLine -and (
            $_.CommandLine -match 'Capture-DockerStats\.ps1' -or
            $_.CommandLine -match 'docker events --format.*Actor\.Attributes\.image'
        )
    })
    foreach ($stray in $strayProcesses) {
        Write-Host "  Reaping stray monitor process (PID $($stray.Id)): $($stray.ProcessName)" -ForegroundColor DarkYellow
        Stop-Process -Id $stray.Id -Force -ErrorAction SilentlyContinue
        $reapedProcesses++
    }

    $strayContainers = @(
        (& docker ps -q --filter 'label=jim-integration-monitor' 2>$null)
        (& docker ps -q --filter 'name=jim-volume-audit-' 2>$null)
    ) | Where-Object { $_ } | Select-Object -Unique
    foreach ($containerId in $strayContainers) {
        Write-Host "  Reaping stray monitor container $containerId" -ForegroundColor DarkYellow
        & docker rm -f $containerId 2>&1 | Out-Null
        $reapedContainers++
    }

    if ($ResultsPath -and (Test-Path $ResultsPath)) {
        Get-ChildItem -Path $ResultsPath -Filter '*.stop' -ErrorAction SilentlyContinue |
            Remove-Item -Force -ErrorAction SilentlyContinue
    }

    if ($reapedProcesses -gt 0 -or $reapedContainers -gt 0) {
        Write-Host "  Reaped $reapedProcesses stray monitor process(es) and $reapedContainers stray container(s) from a previous run" -ForegroundColor Yellow
    }
}

function Start-ConnectorVolumeAuditor {
    <#
    .SYNOPSIS
        Start an inotifywait sidecar that logs every write/create/delete/rename
        to jim-connector-files-volume for the duration of a scenario.

    .DESCRIPTION
        Launches a detached alpine container that installs inotify-tools and
        monitors /connector-files recursively. Every filesystem event is written
        to a log on the host (via a bind-mounted results directory), giving us
        an authoritative timeline of who wrote what to the volume and when.

        This is the strongest probe for diagnosing out-of-band writers: unlike
        transcript-based breadcrumbs, it captures events regardless of which
        process (even non-JIM ones) performed the write. Paired with the
        .last-seed breadcrumb in Write-FilesToConnectorVolume, the two together
        can identify the caller for any unexpected mutation.

        Overhead is negligible on typical scenario runs: inotify is kernel-side
        and the sidecar only emits events when they occur. A Scale100k50Groups run with
        ~4 CSV writes produces a handful of log lines.

        Returns a handle for the companion Stop-ConnectorVolumeAuditor helper.
        Safe to call when docker isn't available — returns $null in that case.

    .PARAMETER LogPath
        Absolute host path to the audit log file to write. Parent directory is
        created if missing.

    .OUTPUTS
        PSCustomObject with ContainerName and LogPath, or $null if the sidecar
        could not be started (no docker, or docker run failed).
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$LogPath
    )

    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
        return $null
    }

    $logDir = Split-Path -Parent $LogPath
    if ($logDir -and -not (Test-Path $logDir)) {
        New-Item -ItemType Directory -Path $logDir -Force | Out-Null
    }
    # Pre-create the log file so the bind mount is a file (not a directory)
    # inside the sidecar and so the first `tail -f` from a debugging operator
    # doesn't trip on a missing path.
    if (-not (Test-Path $LogPath)) {
        New-Item -ItemType File -Path $LogPath -Force | Out-Null
    }

    $containerName = "jim-volume-audit-$([Guid]::NewGuid().ToString('N').Substring(0,8))"

    # alpine + inotify-tools is ~10 MB pull on first use, cached thereafter.
    # --init gives us a proper PID 1 so SIGTERM from `docker stop` reaches
    # inotifywait cleanly. We chain `apk add` and `inotifywait` in one shell
    # string and redirect output directly to the bind-mounted audit log —
    # inotifywait line-buffers its output by default, so `tail -f` on the host
    # updates live without needing stdbuf.
    $monitorCmd = "apk add -q inotify-tools >/dev/null 2>&1 && " +
                  "inotifywait -m -r -q " +
                  "--timefmt '%FT%T%z' " +
                  "--format '%T %e %w%f' " +
                  "/watch >> /audit.log"

    $runArgs = @(
        'run', '-d', '--rm', '--init',
        '--name', $containerName,
        # Label lets the runner's startup sweep reap strays from a crashed run (#918):
        # inotifywait -m never exits on its own, and --rm only removes the container
        # after exit, so a hard-killed runner otherwise leaks the sidecar forever.
        '--label', 'jim-integration-monitor=volume-audit',
        '-v', "$((Get-IntegrationLane).ConnectorFilesVolume):/watch:ro",
        '-v', "${LogPath}:/audit.log",
        $script:VolumeAuditImage,
        'sh', '-c', $monitorCmd
    )

    $startOutput = & docker @runArgs 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Host "  (connector-volume audit sidecar failed to start: $startOutput)" -ForegroundColor DarkYellow
        return $null
    }

    return [PSCustomObject]@{
        ContainerName = $containerName
        LogPath       = $LogPath
    }
}

function Stop-ConnectorVolumeAuditor {
    <#
    .SYNOPSIS
        Stop an inotifywait sidecar started by Start-ConnectorVolumeAuditor.

    .DESCRIPTION
        Best-effort cleanup: tries `docker stop` followed by `docker rm -f`.
        Safe to call with $null (no-op); safe to call multiple times. Always
        call from a `finally` block so the sidecar doesn't leak past the run.

    .PARAMETER Handle
        The handle returned by Start-ConnectorVolumeAuditor, or $null.

    .OUTPUTS
        Returns the number of audit log lines captured (0 if the log file is
        empty or missing).
    #>
    param(
        [Parameter(Mandatory=$false)]
        $Handle
    )

    if ($null -eq $Handle) { return 0 }

    # --time 2 caps the wait for graceful SIGTERM; force-kills if the process
    # doesn't exit. This limits worst-case cleanup cost to ~2s per scenario.
    docker stop --time 2 $Handle.ContainerName 2>&1 | Out-Null
    docker rm -f $Handle.ContainerName 2>&1 | Out-Null

    if (Test-Path $Handle.LogPath) {
        $lineCount = @(Get-Content -Path $Handle.LogPath -ErrorAction SilentlyContinue).Count
        return $lineCount
    }
    return 0
}

function Start-DockerEventsCapture {
    <#
    .SYNOPSIS
        Stream `docker events` to a log file for the duration of a scenario.

    .DESCRIPTION
        Spawns `docker events` as a background process that writes every
        container/image/volume lifecycle event to a host log. Essential for
        retroactive diagnosis of throwaway containers (e.g. our busybox seed
        helper, rogue `docker run` calls from other sessions) — `docker events`
        is a live stream with no retention by default, so capturing it to disk
        is the only way to see the history.

        The format includes Time, Type, Action, image, and container name, which
        is enough to identify the command that produced each event when
        correlated with the .last-seed breadcrumb and the inotify audit log.

    .PARAMETER LogPath
        Absolute host path to write the events log to.

    .OUTPUTS
        System.Diagnostics.Process for the docker events stream, or $null on
        failure.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [string]$LogPath
    )

    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
        return $null
    }

    $logDir = Split-Path -Parent $LogPath
    if ($logDir -and -not (Test-Path $logDir)) {
        New-Item -ItemType Directory -Path $logDir -Force | Out-Null
    }

    try {
        # ProcessStartInfo + ArgumentList preserves argv boundaries on Linux
        # pwsh; `Start-Process -ArgumentList` joins the array with spaces, which
        # then retokenises the format string (its internal spaces cause docker
        # to see the trailing words as positional args, not part of --format).
        # We also want stdout flushed line-by-line so a live `tail -f` sees
        # events as they happen — stdbuf -oL in front of docker forces that.
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = '/usr/bin/stdbuf'
        $psi.ArgumentList.Add('-oL')
        $psi.ArgumentList.Add('docker')
        $psi.ArgumentList.Add('events')
        $psi.ArgumentList.Add('--format')
        $psi.ArgumentList.Add('{{.Time}} {{.Type}} {{.Action}} image={{.Actor.Attributes.image}} name={{.Actor.Attributes.name}}')
        $psi.UseShellExecute = $false
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.CreateNoWindow = $true

        $process = [System.Diagnostics.Process]::Start($psi)

        # Pump stdout/stderr to the log files on background threads so we don't
        # block the parent and the pipe doesn't fill up.
        $outStream = [System.IO.StreamWriter]::new($LogPath, $true)
        $errStream = [System.IO.StreamWriter]::new("$LogPath.stderr", $true)
        $outStream.AutoFlush = $true
        $errStream.AutoFlush = $true

        # Register handlers BEFORE BeginOutputReadLine so we don't race early lines.
        $outStream | Add-Member -Name 'Proc' -MemberType NoteProperty -Value $process -Force
        Register-ObjectEvent -InputObject $process -EventName OutputDataReceived -MessageData $outStream -Action {
            if ($EventArgs.Data) { $Event.MessageData.WriteLine($EventArgs.Data) }
        } | Out-Null
        Register-ObjectEvent -InputObject $process -EventName ErrorDataReceived -MessageData $errStream -Action {
            if ($EventArgs.Data) { $Event.MessageData.WriteLine($EventArgs.Data) }
        } | Out-Null
        $process.BeginOutputReadLine()
        $process.BeginErrorReadLine()

        # Tag the process with the streams so Stop-DockerEventsCapture can close them.
        $process | Add-Member -Name 'OutStream' -MemberType NoteProperty -Value $outStream -Force
        $process | Add-Member -Name 'ErrStream' -MemberType NoteProperty -Value $errStream -Force
        return $process
    }
    catch {
        Write-Host "  (docker events capture failed to start: $_)" -ForegroundColor DarkYellow
        return $null
    }
}

function Stop-DockerEventsCapture {
    <#
    .SYNOPSIS
        Stop the docker events stream started by Start-DockerEventsCapture.

    .DESCRIPTION
        Kills the docker events process. Safe to call with $null or an already-
        exited process; safe to call multiple times. Always call from a
        `finally` block.

    .PARAMETER Process
        The process handle returned by Start-DockerEventsCapture, or $null.

    .OUTPUTS
        Returns the number of event lines captured (0 if missing).
    #>
    param(
        [Parameter(Mandatory=$false)]
        $Process,

        [Parameter(Mandatory=$false)]
        [string]$LogPath
    )

    if ($null -ne $Process -and -not $Process.HasExited) {
        try {
            Stop-Process -Id $Process.Id -Force -ErrorAction SilentlyContinue
        }
        catch {
            # Best effort; docker events sometimes exits on its own when the
            # daemon restarts, in which case HasExited lies briefly.
        }
    }

    # Close the stream writers so final buffered events flush to disk before
    # we count lines. Guarded because a $null Process skipped them entirely.
    if ($null -ne $Process) {
        try {
            $Process.WaitForExit(2000) | Out-Null
        }
        catch { }
        foreach ($propName in 'OutStream', 'ErrStream') {
            $s = $Process.PSObject.Properties[$propName]
            if ($s -and $s.Value) {
                try { $s.Value.Flush(); $s.Value.Dispose() } catch { }
            }
        }
    }

    if ($LogPath -and (Test-Path $LogPath)) {
        return @(Get-Content -Path $LogPath -ErrorAction SilentlyContinue).Count
    }
    return 0
}

function Assert-SyncStateInvariants {
    <#
    .SYNOPSIS
        Asserts that a finished scenario left no Connected System in a state JIM can never recover from.

    .DESCRIPTION
        Scenario assertions cover the Connected Systems a scenario cares about. This sweep covers ALL of
        them, because a defect is happiest in the system nobody is looking at: Scenario 004 left nine
        unremovable Connected System Objects in "Cross-Domain Export" on every run for months, a target it
        provisions to and never asserts on. The runner calls this after every scenario, whatever the
        scenario's own outcome.

        Each invariant is a state that is wrong whatever the scenario was testing, read directly from the
        database (same pattern as Get-MvoDeletionMarkers) so it needs no API surface and sees every system:

        1. No stranded Pending Provisioning object. A Connected System Object that is Pending Provisioning and
           not joined, with either no Pending Export at all or only an unsent Create, has nothing left that
           would ever resolve it: import deletion detection excludes Pending Provisioning objects, so it stays
           for ever. (An unsent Create on a disconnected object would also provision something nobody asked
           for.) A Delete still waiting to be exported for such an object is NOT a violation: that is
           deprovisioning in flight, for an object whose Create was exported.
        2. No unexecutable Delete. A Pending-status Delete Pending Export that carries no attribute changes,
           for a Connected System Object holding no attribute values, gives a Connector nothing to identify
           the object by; the export fails with "Delete export has no External ID value".

        Pending Exports that are merely waiting (a scenario that provisions to a target and never exports
        to it) are deliberately NOT a violation: that is a legitimate resting state, and a useful one for
        anyone wanting Pending Exports to look at.

    .OUTPUTS
        Nothing on success. Throws, naming every violation, when an invariant is broken.

    .EXAMPLE
        Assert-SyncStateInvariants
    #>
    [CmdletBinding()]
    param()

    # ConnectedSystemObjectStatus.PendingProvisioning = 2; ConnectedSystemObjectJoinType.NotJoined = 0;
    # PendingExportChangeType.Create = 0, Delete = 2; PendingExportStatus.Pending = 0.
    $invariants = @(
        @{
            Name  = "Stranded Pending Provisioning Connected System Object (not joined, no Create in flight)"
            Query = @"
SELECT cs."Name", cso."Id"::text
FROM "ConnectedSystemObjects" cso
JOIN "ConnectedSystems" cs ON cs."Id" = cso."ConnectedSystemId"
LEFT JOIN "PendingExports" pe ON pe."ConnectedSystemObjectId" = cso."Id"
WHERE cso."Status" = 2
  AND cso."JoinType" = 0
  AND (pe."Id" IS NULL
       OR (pe."ChangeType" = 0 AND pe."Status" = 0 AND pe."LastAttemptedAt" IS NULL))
ORDER BY cs."Name", cso."Id";
"@
        },
        @{
            Name  = "Unexecutable Delete Pending Export (no attribute changes, and its Connected System Object holds no values to identify it by)"
            Query = @"
SELECT cs."Name", pe."Id"::text
FROM "PendingExports" pe
JOIN "ConnectedSystems" cs ON cs."Id" = pe."ConnectedSystemId"
JOIN "ConnectedSystemObjects" cso ON cso."Id" = pe."ConnectedSystemObjectId"
WHERE pe."ChangeType" = 2
  AND pe."Status" = 0
  AND NOT EXISTS (SELECT 1 FROM "PendingExportAttributeValueChanges" c WHERE c."PendingExportId" = pe."Id")
  AND NOT EXISTS (SELECT 1 FROM "ConnectedSystemObjectAttributeValues" v WHERE v."ConnectedSystemObjectId" = cso."Id")
ORDER BY cs."Name", pe."Id";
"@
        }
    )

    $violations = @()
    foreach ($invariant in $invariants) {
        $rows = docker exec -i (Get-IntegrationLane).DatabaseContainer psql -t -A -F '|' -U jim -d jim -c $invariant.Query 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "Assert-SyncStateInvariants: psql query failed for invariant '$($invariant.Name)'. Output: $rows"
        }

        $offenders = @($rows | ForEach-Object { "$_".Trim() } | Where-Object { $_ })
        if ($offenders.Count -eq 0) {
            continue
        }

        $bySystem = $offenders | Group-Object { $_.Split('|')[0] } | ForEach-Object { "$($_.Name): $($_.Count)" }
        $sample = ($offenders | Select-Object -First 5 | ForEach-Object { $_.Split('|')[1] }) -join ', '
        $violations += "$($invariant.Name). $($offenders.Count) found ($($bySystem -join '; ')). First ids: $sample"
    }

    if ($violations.Count -gt 0) {
        throw "Synchronisation state invariant(s) broken:`n  - $($violations -join "`n  - ")"
    }
}

function Get-CSharpEnumMemberNames {
    <#
    .SYNOPSIS
        A JIM enum's member names keyed by value, read from its source file, so a value the database stores as an
        integer can be reported by name without a second copy of the enum to keep in step.
    .OUTPUTS
        A hashtable of int to name; empty when the file cannot be read.
    #>
    param([Parameter(Mandatory=$true)][string]$Path)

    $names = @{}
    if (-not (Test-Path -LiteralPath $Path)) { return $names }

    $next = 0
    foreach ($line in Get-Content -LiteralPath $Path) {
        if ($line -match '^\s*([A-Z][A-Za-z0-9]*)\s*(?:=\s*(-?\d+))?\s*,?\s*(//.*)?$') {
            if ($Matches[2]) { $next = [int]$Matches[2] }
            $names[$next] = $Matches[1]
            $next++
        }
    }
    return $names
}

function Export-FailedScenarioDiagnostics {
    <#
    .SYNOPSIS
        Writes what a failed scenario left in the JIM database (every Activity that did not complete cleanly, and
        every errored Run Profile Execution Item with its error message) to a JSON file in the results folder.

    .DESCRIPTION
        The runner resets the stack before every scenario, so a failed scenario's database is gone moments after it
        fails, and with it the item error messages, which are the part of a failure that says what went wrong. Called
        by the runner for a failed scenario, before anything resets; the file is uploaded with the rest of the results.

        It reads the database rather than Get-JIMActivityExecutionItem deliberately: one query covers hundreds of
        items, and it still answers when the failure being diagnosed is JIM's API itself.

        Error stack traces are cut to 4,000 characters, and at most 200 Activities and 500 items are written (the
        most recent), so a scale run that fails every object cannot produce an unwieldy file.

    .PARAMETER Path
        The JSON file to write.

    .OUTPUTS
        An object with the Activity and item counts written.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory=$true)][string]$Path)

    # ActivityStatus.Complete = 2; ActivityRunProfileExecutionItemErrorType.NotSet = 0.
    $query = @"
SELECT json_build_object(
  'activities', COALESCE((SELECT json_agg(a ORDER BY a.created) FROM (
      SELECT act."Id" AS id, act."Created" AS created, act."TargetName" AS "targetName", act."Status" AS status,
             cs."Name" AS "connectedSystem", act."Message" AS message, act."ErrorMessage" AS "errorMessage",
             act."WarningMessage" AS "warningMessage"
      FROM "Activities" act
      LEFT JOIN "ConnectedSystems" cs ON cs."Id" = act."ConnectedSystemId"
      WHERE act."Status" <> 2
      ORDER BY act."Created" DESC
      LIMIT 200) a), '[]'::json),
  'items', COALESCE((SELECT json_agg(i ORDER BY i."activityCreated") FROM (
      SELECT r."Id" AS id, r."ActivityId" AS "activityId", act."Created" AS "activityCreated",
             act."TargetName" AS "activityName", r."ErrorType" AS "errorType", r."DisplayNameSnapshot" AS "displayName",
             r."ExternalIdSnapshot" AS "externalId", r."ObjectTypeSnapshot" AS "objectType",
             r."ErrorMessage" AS "errorMessage", left(r."ErrorStackTrace", 4000) AS "errorStackTrace"
      FROM "ActivityRunProfileExecutionItems" r
      JOIN "Activities" act ON act."Id" = r."ActivityId"
      WHERE r."ErrorType" IS NOT NULL AND r."ErrorType" <> 0
      ORDER BY act."Created" DESC
      LIMIT 500) i), '[]'::json));
"@

    $raw = docker exec -i (Get-IntegrationLane).DatabaseContainer psql -t -A -U jim -d jim -c $query 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Export-FailedScenarioDiagnostics: psql query failed. Output: $raw"
    }
    $data = ("$raw" | ConvertFrom-Json)

    # Both are stored as integers; report them by name, keeping the number when the enum source cannot be read.
    $modelsRoot = Join-Path $PSScriptRoot '..' '..' '..' 'src' 'JIM.Models' 'Activities'
    $statusNames = Get-CSharpEnumMemberNames -Path (Join-Path $modelsRoot 'ActivityStatus.cs')
    $errorTypeNames = Get-CSharpEnumMemberNames -Path (Join-Path $modelsRoot 'ActivityRunProfileExecutionItemErrorType.cs')
    foreach ($activity in @($data.activities)) {
        if ($statusNames.ContainsKey([int]$activity.status)) { $activity.status = $statusNames[[int]$activity.status] }
    }
    foreach ($item in @($data.items)) {
        if ($errorTypeNames.ContainsKey([int]$item.errorType)) { $item.errorType = $errorTypeNames[[int]$item.errorType] }
    }

    $data | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $Path -Encoding utf8
    return [pscustomobject]@{ Activities = @($data.activities).Count; Items = @($data.items).Count }
}

function Assert-NoWorkerErrors {
    <#
    .SYNOPSIS
        Post-scenario scan of JIM container logs for Error/Fatal lines.

    .DESCRIPTION
        Belt-and-braces companion to the live watcher. Runs a one-shot
        `docker logs --since <time>` against each target container and fails the
        scenario if any Error or Fatal level line (see Get-JimErrorLinePattern)
        is found. Use this even if the live watcher reported nothing, to catch
        lines that raced the watcher's start-up or shutdown.

    .PARAMETER Since
        DateTime marking the start of the log window.

    .PARAMETER AllowPattern
        Optional regex; matching lines are ignored.

    .PARAMETER Containers
        Containers to scan. Defaults to jim.web, jim.worker, jim.scheduler.

    .PARAMETER ExpectedErrorsPath
        The expected error declarations file (Add-JimExpectedError). Defaults to
        JIM_EXPECTED_ERRORS_PATH. A line a step declared, logged inside that
        step's window, is ignored; the count of lines ignored is reported.

    .OUTPUTS
        Throws if any Error/Fatal line is found (outside the allowlist and the
        declared expected errors). Returns quietly on success.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [datetime]$Since,

        [Parameter(Mandatory=$false)]
        [string]$AllowPattern = '',

        [Parameter(Mandatory=$false)]
        [string[]]$Containers = (Get-JimServiceContainers),

        [Parameter(Mandatory=$false)]
        [string]$ExpectedErrorsPath = $env:JIM_EXPECTED_ERRORS_PATH
    )

    $sinceString = $Since.AddSeconds(-1).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
    $allErrors = @()
    $expectedCount = 0
    $errorPattern = Get-JimErrorLinePattern
    $declarations = @(Get-JimExpectedErrors -Path $ExpectedErrorsPath)

    foreach ($container in $Containers) {
        # 2>&1 merges stderr (where some log sinks write) into stdout so the
        # Select-String below sees every log line, not just stdout. --timestamps
        # places each line inside or outside a step's expected-error window.
        $output = docker logs --timestamps --since $sinceString $container 2>&1
        $errorLines = @($output | ForEach-Object { [string]$_ } | Where-Object { $_ -match $errorPattern })
        if ($AllowPattern) {
            $errorLines = @($errorLines | Where-Object { $_ -notmatch $AllowPattern })
        }
        foreach ($line in $errorLines) {
            if ($declarations.Count -gt 0) {
                $parsed = Split-DockerLogTimestamp -Line $line
                if (Test-JimExpectedErrorLine -Line $parsed.Text -Timestamp $parsed.Timestamp -Declarations $declarations) {
                    $expectedCount++
                    continue
                }
            }
            $allErrors += "[$container] $line"
        }
    }

    if ($expectedCount -gt 0) {
        Write-Host "  Ignored $expectedCount Error line(s) declared as expected by a scenario step" -ForegroundColor DarkGray
    }

    if ($allErrors.Count -gt 0) {
        Write-Host "✗ FAILED: Detected $($allErrors.Count) Error/Fatal line(s) in JIM container logs:" -ForegroundColor Red
        foreach ($line in $allErrors | Select-Object -First 20) {
            Write-Host "    $line" -ForegroundColor Red
        }
        if ($allErrors.Count -gt 20) {
            Write-Host "    ... ($($allErrors.Count - 20) more not shown)" -ForegroundColor Red
        }
        throw "JIM logged $($allErrors.Count) Error/Fatal line(s) during the scenario. See output above."
    }

    Write-Host "✓ PASSED: No Error/Fatal lines in $($Containers -join ', ') logs" -ForegroundColor Green
}

function Assert-JimServicesNotRestarted {
    <#
    .SYNOPSIS
        Fails the scenario when a JIM service container restarted while it ran.

    .DESCRIPTION
        A process the kernel kills for lack of memory, or one that crashes in native code, logs nothing on its way
        out, so the error-line scans cannot see it; the container's restart can. Compares each container's start time
        with the scenario's start, and when one restarted, quotes the kernel's out-of-memory record, or failing that
        its record of a .NET thread's segmentation fault, so the failure names its cause rather than leaving it to be
        dug out of dmesg.

    .PARAMETER Since
        When the scenario started (UTC).

    .PARAMETER Containers
        Containers to check. Defaults to jim.web, jim.worker, jim.scheduler.

    .PARAMETER KernelLog
        Returns the kernel log's lines. Defaults to dmesg, falling back to a non-interactive sudo when the kernel
        log is restricted; returns nothing when neither is permitted.

    .OUTPUTS
        Throws if any container restarted. Returns quietly otherwise.
    #>
    param(
        [Parameter(Mandatory=$true)]
        [datetime]$Since,

        [Parameter(Mandatory=$false)]
        [string[]]$Containers = (Get-JimServiceContainers),

        [Parameter(Mandatory=$false)]
        [scriptblock]$KernelLog = {
            $lines = @(dmesg -T 2>$null)
            if ($lines.Count -eq 0) { $lines = @(sudo -n dmesg -T 2>$null) }
            $lines
        }
    )

    $restarted = @()
    foreach ($container in $Containers) {
        $state = [string](docker inspect --format '{{.State.StartedAt}}|{{.RestartCount}}' $container 2>$null)
        if (-not $state) { continue }

        $startedAt = [datetime]::Parse($state.Split('|')[0], [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::AdjustToUniversal -bor [Globalization.DateTimeStyles]::AssumeUniversal)
        if ($startedAt -gt $Since.ToUniversalTime()) {
            $restarted += $container
        }
    }

    if ($restarted.Count -eq 0) {
        Write-Host "✓ PASSED: No JIM service restarted during the scenario" -ForegroundColor Green
        return
    }

    $message = "$($restarted -join ', ') restarted during the scenario"
    $kernelLines = @(& $KernelLog)
    $oomKills = @($kernelLines | Where-Object { $_ -match 'Out of memory: Killed process \d+ \(dotnet\)' })
    # A .NET process names its threads ".NET TP Worker", ".NET Long Running Task" and so on, and the kernel logs the
    # thread's name; the main thread is "dotnet" (#3339). The record names the library the fault was in.
    $segfaults = @($kernelLines | Where-Object { $_ -match '(\.NET [^\[]*|dotnet)\[\d+\]: segfault at ' })
    if ($oomKills.Count -gt 0) {
        $message += "; a JIM process was killed by the kernel for lack of memory: $($oomKills[-1])"
    }
    elseif ($segfaults.Count -gt 0) {
        $message += "; a JIM process crashed (the Worker's next start logs where, from its crash report in the log volume): $($segfaults[-1])"
    }
    else {
        $message += '; the kernel log holds no out-of-memory kill or segmentation fault of a JIM process, or could not be read'
    }

    Write-Host "✗ FAILED: $message" -ForegroundColor Red
    throw $message
}

function Remove-ContainerWithMissingNetwork {
    <#
    .SYNOPSIS
        Removes each named container whose network no longer exists, keeping its volumes, and returns their names.
    .DESCRIPTION
        Scenario 016's database containers are kept between runs, but jim-network is not: the stack's teardown removes
        it once nothing running is attached, and the next run creates it again under a new id. A kept container still
        names the old id, so Docker refuses to start it ("failed to set up container networking: network ... not
        found"), and docker compose up starts it rather than recreating it. Removed, Compose creates it afresh on the
        current network, over the same named volumes, so its database survives. A container that does not exist, or
        whose networks all exist, is left alone.
    .PARAMETER ContainerName
        The containers to check.
    #>
    [CmdletBinding(SupportsShouldProcess)]
    [OutputType([string])]
    param(
        [Parameter(Mandatory=$true)]
        [string[]]$ContainerName
    )

    foreach ($name in $ContainerName) {
        $networkIds = docker inspect --format '{{range .NetworkSettings.Networks}}{{.NetworkID}} {{end}}' $name 2>$null
        if ($LASTEXITCODE -ne 0) { continue }

        $missing = $false
        foreach ($networkId in @("$networkIds" -split '\s+' | Where-Object { $_ })) {
            docker network inspect $networkId 2>&1 | Out-Null
            if ($LASTEXITCODE -ne 0) { $missing = $true; break }
        }

        if ($missing -and $PSCmdlet.ShouldProcess($name, 'Remove the container, whose network no longer exists')) {
            docker rm -f $name 2>&1 | Out-Null
            $name
        }
    }
}

# Functions are automatically available when dot-sourced
# No need for Export-ModuleMember

# ─────────────────────────────────────────────────────────────────────────────
# Initial Password delivery (#2039, #2064). Shared by the scenarios that provision accounts with an Initial Password:
# on real Active Directory each is created disabled and enabled by the delivery, and until its password is delivered
# JIM holds its userAccountControl change, so a step that expects the accounts settled must wait for this first.
# ─────────────────────────────────────────────────────────────────────────────
function Wait-ForInitialPasswordDelivery {
    <#
    .SYNOPSIS
        Waits for the Password Delivery Service to deliver every password queued for a Connected System, and
        throws, naming what is left, when that does not happen.
    .DESCRIPTION
        A delivered password leaves the queue, so nothing Pending or Delivering is the signal. A Parked or Expired
        change will not deliver without a person, and a Held one waits for Password Synchronisation to be switched
        on for the Connected System, so any of those ends the wait at once rather than at the timeout. Otherwise the
        wait fails only when delivery stops making progress for StallSeconds, so it scales with the template: the
        Password Delivery Service works through one Connected System's queue an account at a time (about 1,000 in
        three minutes on Samba AD), so no fixed budget suits both Nano and the Scale templates. The default stall
        allows for one retry on JIM's default schedule, whose first backoff is five minutes: a directory that does
        not yet show an account it has just created answers the first attempt that way.
    #>
    param(
        [Parameter(Mandatory=$true)][int]$ConnectedSystemId,
        [Parameter(Mandatory=$true)][string]$ConnectedSystemName,
        [Parameter(Mandatory=$false)][int]$StallSeconds = 420
    )

    $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    # Progress is the queue's waiting count falling. The per-status reads below return their first page only, so the
    # count comes from the queue summary; this scenario queues passwords for one Connected System, so it is exact.
    $sinceProgress = [System.Diagnostics.Stopwatch]::StartNew()
    $lastWaiting = [int]::MaxValue
    while ($true) {
        $waiting = [int](Get-JIMPendingPasswordChange -Summary).WaitingCount
        if ($waiting -lt $lastWaiting) {
            $lastWaiting = $waiting
            $sinceProgress.Restart()
        }

        $outstanding = @(Get-JIMPendingPasswordChange -ConnectedSystemId $ConnectedSystemId -Status Pending) +
                       @(Get-JIMPendingPasswordChange -ConnectedSystemId $ConnectedSystemId -Status Delivering)
        $parked = @(Get-JIMPendingPasswordChange -ConnectedSystemId $ConnectedSystemId -Status Parked)
        $expired = @(Get-JIMPendingPasswordChange -ConnectedSystemId $ConnectedSystemId -Status Expired)
        $held = @($outstanding | Where-Object { $_.held })

        if ($outstanding.Count -eq 0 -and $parked.Count -eq 0 -and $expired.Count -eq 0) {
            Write-Host ("  OK Initial Passwords delivered to {0} {1:N1} s after the export" -f $ConnectedSystemName, $stopwatch.Elapsed.TotalSeconds) -ForegroundColor Green
            return
        }

        $cannotDeliver = $parked.Count -gt 0 -or $expired.Count -gt 0 -or $held.Count -gt 0
        if ($cannotDeliver -or $sinceProgress.Elapsed.TotalSeconds -ge $StallSeconds) {
            # A change's own status, held flag, attempts and target message say far more than "it timed out": a
            # Parked change carries the directory's refusal in its own words.
            $details = @(@($parked) + @($expired) + @($outstanding) | Select-Object -First 5 | ForEach-Object {
                "{0} (status {1}, held {2}, attempts {3}): {4}" -f $_.metaverseObjectDisplayName, $_.status, $_.held, $_.attemptCount, $_.targetMessage
            })
            $reason = if ($cannotDeliver) { "they cannot be delivered without a person" } else { "none was delivered for $StallSeconds seconds, $waiting still waiting" }
            throw ("The Initial Passwords queued for $ConnectedSystemName were not all delivered: $reason. " +
                "Pending or Delivering: $($outstanding.Count) ($($held.Count) held), Parked: $($parked.Count), Expired: $($expired.Count). " +
                "Until they are, the accounts stay disabled. First few: $($details -join '; ')")
        }

        Start-Sleep -Seconds 1
    }
}

function Format-TimingDuration {
    <#
    .SYNOPSIS
        Formats a duration for a timing chart: "0.2s", "1m 11s" or "3h 06m 33s".
    #>
    param(
        [Parameter(Mandatory = $true)]
        [double]$Seconds
    )

    if ($Seconds -lt 60) {
        return "{0}s" -f [math]::Round($Seconds, 1)
    }
    $whole = [math]::Round($Seconds)
    $hours = [math]::Floor($whole / 3600)
    $minutes = [math]::Floor(($whole % 3600) / 60)
    $remainder = $whole % 60
    if ($hours -gt 0) {
        return "{0}h {1:00}m {2:00}s" -f $hours, $minutes, $remainder
    }
    return "{0}m {1}s" -f $minutes, $remainder
}

function Get-TimingChartRow {
    <#
    .SYNOPSIS
        Builds the rows of a horizontal bar chart of durations, each bar in proportion to the longest.

    .DESCRIPTION
        Bars are drawn in eighths of a character, so a stage a fraction of the longest still shows its
        true length, and any stage that took time gets at least a sliver. Rows keep the order of
        -Timings. Each row carries Name, Seconds, Duration (formatted), Share (percent of the total) and
        Bar.

    .PARAMETER Timings
        An ordered dictionary of name to TimeSpan.

    .PARAMETER BarWidth
        The width, in characters, of the longest bar.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [System.Collections.IDictionary]$Timings,

        [int]$BarWidth = 40
    )

    $partials = @('', '▏', '▎', '▍', '▌', '▋', '▊', '▉')
    $entries = @($Timings.GetEnumerator())
    $maxSeconds = ($entries | ForEach-Object { $_.Value.TotalSeconds } | Measure-Object -Maximum).Maximum
    $totalSeconds = ($entries | ForEach-Object { $_.Value.TotalSeconds } | Measure-Object -Sum).Sum

    foreach ($entry in $entries) {
        $seconds = $entry.Value.TotalSeconds
        $bar = ''
        if ($seconds -gt 0 -and $maxSeconds -gt 0) {
            $eighths = [math]::Max(1, [int][math]::Round($seconds / $maxSeconds * $BarWidth * 8))
            $bar = ('█' * [math]::Floor($eighths / 8)) + $partials[$eighths % 8]
        }
        [PSCustomObject]@{
            Name     = [string]$entry.Key
            Seconds  = $seconds
            Duration = Format-TimingDuration -Seconds $seconds
            Share    = if ($totalSeconds -gt 0) { [math]::Round($seconds / $totalSeconds * 100) } else { 0 }
            Bar      = $bar
        }
    }
}

function Write-TimingChart {
    <#
    .SYNOPSIS
        Writes a horizontal bar chart of durations, with every column sized to fit its longest value.

    .PARAMETER Timings
        An ordered dictionary of name to TimeSpan, in the order to show them.

    .PARAMETER Indent
        Leading spaces for each row.

    .PARAMETER BarWidth
        The width, in characters, of the longest bar.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [System.Collections.IDictionary]$Timings,

        [string]$Indent = '  ',

        [int]$BarWidth = 40
    )

    $rows = @(Get-TimingChartRow -Timings $Timings -BarWidth $BarWidth)
    if ($rows.Count -eq 0) { return }

    $nameWidth = ($rows | ForEach-Object { $_.Name.Length } | Measure-Object -Maximum).Maximum
    $durationWidth = ($rows | ForEach-Object { $_.Duration.Length } | Measure-Object -Maximum).Maximum
    foreach ($row in $rows) {
        $colour = if ($row.Seconds -gt 60) { 'Yellow' } elseif ($row.Seconds -gt 30) { 'Cyan' } else { 'Green' }
        $line = "{0}{1}  {2}  {3,4}  {4}" -f $Indent, $row.Name.PadRight($nameWidth), $row.Duration.PadLeft($durationWidth), "$($row.Share)%", $row.Bar
        Write-Host $line -ForegroundColor $colour
    }
}

function ConvertTo-PostgresSettingArgument {
    <#
    .SYNOPSIS
        Turns PostgreSQL settings into the database container's extra command-line arguments.
    .DESCRIPTION
        For -DatabaseSetting on the runner (#2834). docker-compose.override.yml appends JIM_DB_EXTRA_ARGS to
        the database's command line, where a setting overrides both the defaults and ALTER SYSTEM. Names and
        values are checked strictly, because the result is split into words on a command line: anything that
        is not a plain setting name, or a value of letters, digits and . _ : -, is refused.
    .OUTPUTS
        '-c name=value' pairs separated by spaces, sorted by name; empty for no settings.
    #>
    param([hashtable]$Setting)

    if (-not $Setting -or $Setting.Count -eq 0) { return '' }
    $arguments = foreach ($name in ($Setting.Keys | Sort-Object)) {
        $value = [string]$Setting[$name]
        if ($name -cnotmatch '^[a-z_][a-z0-9_]*(\.[a-z_][a-z0-9_]*)?$') {
            throw "'$name' is not a PostgreSQL setting name."
        }
        if ($value -notmatch '^[A-Za-z0-9._:-]+$') {
            throw "The value '$value' for $name is not allowed: use letters, digits and . _ : - only."
        }
        "-c $name=$value"
    }
    $arguments -join ' '
}

function Get-PostgresSettingTag {
    <#
    .SYNOPSIS
        Names a run's PostgreSQL settings for its result file names, so tuned runs are never compared with
        the baseline (#2834).
    .OUTPUTS
        '-db-name_value-name_value', sorted by name; empty for no settings.
    #>
    param([hashtable]$Setting)

    if (-not $Setting -or $Setting.Count -eq 0) { return '' }
    '-db-' + (($Setting.Keys | Sort-Object | ForEach-Object { "${_}_$($Setting[$_])" }) -join '-')
}

function Get-JimDatabaseProfile {
    <#
    .SYNOPSIS
        The PostgreSQL settings the integration runner gives a template (the JIM_DB_* variables that
        docker-compose.override.yml reads). Every value is $null for templates that keep the dev defaults.
    .DESCRIPTION
        Shared by Run-IntegrationTests.ps1 and the PostgreSQL tuning replay (#2834), so a replay runs on
        exactly the settings a full run would. See the runner for why the Scale profiles look as they do.
    #>
    param([string]$Template)

    switch -Wildcard ($Template) {
        "Scale1m*"   { @{ SharedBuffers = "8GB"; EffectiveCache = "16GB"; ShmSize = "10gb"; MaxWal = "24GB"; MinWal = "2GB"; MaintenanceWorkMem = "1GB"; WorkMem = "64MB"; WalBuffers = "16MB"; CheckpointTimeout = "15min"; WalCompression = "lz4" }; break }
        "Scale750k*" { @{ SharedBuffers = "6GB"; EffectiveCache = "12GB"; ShmSize = "8gb";  MaxWal = "20GB"; MinWal = "2GB"; MaintenanceWorkMem = "1GB"; WorkMem = "64MB"; WalBuffers = "16MB"; CheckpointTimeout = "15min"; WalCompression = "lz4" }; break }
        "Scale500k*" { @{ SharedBuffers = "4GB"; EffectiveCache = "8GB";  ShmSize = "5gb";  MaxWal = "16GB"; MinWal = "1GB"; MaintenanceWorkMem = "1GB"; WorkMem = "64MB"; WalBuffers = "16MB"; CheckpointTimeout = "15min"; WalCompression = "lz4" }; break }
        "Scale200k*" { @{ SharedBuffers = "2GB"; EffectiveCache = "4GB";  ShmSize = "3gb";  MaxWal = "8GB";  MinWal = "1GB"; MaintenanceWorkMem = "512MB"; WorkMem = "32MB"; WalBuffers = "16MB"; CheckpointTimeout = "15min"; WalCompression = "lz4" }; break }
        "Scale100k*" { @{ SharedBuffers = "1GB"; EffectiveCache = "2GB";  ShmSize = "1536mb"; MaxWal = "6GB"; MinWal = "512MB"; MaintenanceWorkMem = "256MB"; WorkMem = "16MB"; WalBuffers = "16MB"; CheckpointTimeout = "15min"; WalCompression = "lz4" }; break }
        default      { @{ SharedBuffers = $null; EffectiveCache = $null; ShmSize = $null; MaxWal = $null; MinWal = $null; MaintenanceWorkMem = $null; WorkMem = $null; WalBuffers = $null; CheckpointTimeout = $null; WalCompression = $null } }
    }
}
