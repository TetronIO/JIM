# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for Get-DirectoryConfig, Test-IsRfcDirectory and Add-DirectoryCertificateToJimStore in
    Test-Helpers.ps1.

.DESCRIPTION
    Guards the directory-config contract the scenario scripts and the runner build on: every
    directory type and instance returns a hashtable stamped with its DirectoryType; the 389
    Directory Server configs mirror the OpenLDAP ones key for key (the two share populate scripts
    and scenarios); and Test-IsRfcDirectory answers the RFC-versus-AD question for every type and
    refuses an unknown one; Get-DirectoryConfig's ActiveDirectory type (the real-domain-controller lab
    on Hyper-V, configured from JIM_AD_LAB_* environment variables) and its certificate-trust helpers;
    and Add-DirectoryCertificateToJimStore re-trusts the right directory's CA
    (or none, for OpenLDAP) from a config's DirectoryType.
#>

BeforeAll {
    . "$PSScriptRoot/Test-Helpers.ps1"

    # Every variable the Active Directory config reads. Tests set what they need and always clear
    # them again, so a value never leaks into another test or into the runner's own environment.
    $script:adLabVariables = @(
        'JIM_AD_LAB_PRIMARY_ADDRESS', 'JIM_AD_LAB_SOURCE_ADDRESS', 'JIM_AD_LAB_TARGET_ADDRESS',
        'JIM_AD_LAB_PRIMARY_HOST', 'JIM_AD_LAB_SOURCE_HOST', 'JIM_AD_LAB_TARGET_HOST',
        'JIM_AD_LAB_PRIMARY_VM', 'JIM_AD_LAB_SOURCE_VM', 'JIM_AD_LAB_TARGET_VM',
        'JIM_AD_LAB_HYBRID_ADDRESS', 'JIM_AD_LAB_HYBRID_HOST', 'JIM_AD_LAB_HYBRID_VM', 'JIM_AD_LAB_HYBRID_DOMAIN',
        'JIM_AD_LAB_ADMIN_PASSWORD', 'JIM_AD_LAB_JIM_PASSWORD'
    )
    function Clear-AdLabEnvironment {
        foreach ($name in $script:adLabVariables) {
            [System.Environment]::SetEnvironmentVariable($name, $null)
        }
    }
    function Initialize-AdLabEnvironment {
        $env:JIM_AD_LAB_PRIMARY_ADDRESS = '192.0.2.10'
        $env:JIM_AD_LAB_SOURCE_ADDRESS = '192.0.2.11'
        $env:JIM_AD_LAB_TARGET_ADDRESS = '192.0.2.12'
        $env:JIM_AD_LAB_ADMIN_PASSWORD = 'admin-pw-for-test'
        $env:JIM_AD_LAB_JIM_PASSWORD = 'jim-pw-for-test'
    }

    $script:directoryTypes = @('SambaAD', 'OpenLDAP', 'DirectoryServer389')
    $script:instances = @('Primary', 'Source', 'Target')
    $script:allPairs = foreach ($type in $script:directoryTypes) {
        foreach ($instance in $script:instances) {
            @{ DirectoryType = $type; Instance = $instance }
        }
    }
}

Describe 'Get-DirectoryConfig' {
    Context 'every directory type and instance' {
        It 'returns a hashtable stamped with its DirectoryType for <DirectoryType>/<Instance>' -ForEach @(
            @{ DirectoryType = 'SambaAD';            Instance = 'Primary' }
            @{ DirectoryType = 'SambaAD';            Instance = 'Source' }
            @{ DirectoryType = 'SambaAD';            Instance = 'Target' }
            @{ DirectoryType = 'OpenLDAP';           Instance = 'Primary' }
            @{ DirectoryType = 'OpenLDAP';           Instance = 'Source' }
            @{ DirectoryType = 'OpenLDAP';           Instance = 'Target' }
            @{ DirectoryType = 'DirectoryServer389'; Instance = 'Primary' }
            @{ DirectoryType = 'DirectoryServer389'; Instance = 'Source' }
            @{ DirectoryType = 'DirectoryServer389'; Instance = 'Target' }
        ) {
            $config = Get-DirectoryConfig -DirectoryType $DirectoryType -Instance $Instance

            $config | Should -BeOfType [hashtable]
            $config.ContainsKey('DirectoryType') | Should -BeTrue
            $config.DirectoryType | Should -Be $DirectoryType
        }

        It 'carries both bind identities on every config' {
            foreach ($pair in $script:allPairs) {
                $config = Get-DirectoryConfig @pair
                foreach ($key in 'BindDN', 'BindPassword', 'JimBindDN', 'JimBindPassword', 'ContainerName', 'Host', 'Port', 'BaseDN', 'ComposeProfiles', 'PopulateScript', 'ConnectedSystemName') {
                    $config.ContainsKey($key) | Should -BeTrue -Because "$($pair.DirectoryType)/$($pair.Instance) must carry $key"
                }
            }
        }
        It 'carries the in-container LdapSearchPort and LdapSearchScheme on every config' {
            # Every config holds two port facts. Port/UseSSL is what JIM's Connected System connects
            # with, from the JIM container over the Docker network. LdapSearchPort/LdapSearchScheme is
            # what the harness's own docker exec ldapsearch/ldapmodify/ldapadd/ldapdelete calls must
            # use inside the directory container. Scenario, populate and helper scripts build their
            # in-container URIs from the latter pair, never from Port (see the 'in-container LDAP
            # URIs' Describe below).
            foreach ($pair in $script:allPairs) {
                $config = Get-DirectoryConfig @pair
                $label = "$($pair.DirectoryType)/$($pair.Instance)"
                $config.ContainsKey('LdapSearchPort')   | Should -BeTrue -Because "$label must say which in-container port the harness's ldap tools use"
                $config.ContainsKey('LdapSearchScheme') | Should -BeTrue -Because "$label must say which scheme the harness's ldap tools use"
                $config.LdapSearchPort   | Should -BeOfType [int]
                $config.LdapSearchPort   | Should -BeGreaterThan 0
                $config.LdapSearchScheme | Should -BeIn @('ldap', 'ldaps') -Because "$label must name a scheme the OpenLDAP client tools accept"
            }
        }

    }

    Context 'DirectoryServer389' {
        BeforeAll {
            $script:primary = Get-DirectoryConfig -DirectoryType DirectoryServer389 -Instance Primary
        }

        It 'Primary binds as Directory Manager over LDAPS 3636 under the dirsrv compose profile' {
            $script:primary.ContainerName   | Should -Be 'dirsrv-primary'
            $script:primary.Host            | Should -Be 'dirsrv-primary'
            $script:primary.Port            | Should -Be 3636
            $script:primary.UseSSL          | Should -BeTrue
            $script:primary.BindDN          | Should -Be 'cn=Directory Manager'
            $script:primary.BindPassword    | Should -Be 'Test@123!'
            $script:primary.SecondBindDN    | Should -Be 'cn=Directory Manager'
            $script:primary.ComposeProfiles | Should -Be @('dirsrv')
        }

        It 'Primary binds JIM as the delegated service accounts with the shared lab passwords' {
            $script:primary.JimBindDN                     | Should -Be 'cn=svc-jim,ou=Services,dc=yellowstone,dc=local'
            $script:primary.JimBindPassword               | Should -Be 'Svc-Jim@123!'
            $script:primary.MultiPartitionJimBindDN       | Should -Be 'cn=svc-jim-partitions,ou=Services,dc=yellowstone,dc=local'
            $script:primary.MultiPartitionJimBindPassword | Should -Be 'Svc-Jim-Partitions@123!'
            $script:primary.SecondJimBindDN               | Should -Be 'cn=svc-jim,ou=Services,dc=glitterband,dc=local'
        }

        It 'connects the <Instance> Connected System over LDAPS 3636 and keeps the in-container ldapsearch checks on plain LDAP 3389' -ForEach @(
            @{ Instance = 'Primary' }
            @{ Instance = 'Source' }
            @{ Instance = 'Target' }
        ) {
            # 389 accepts Password Modify only over a secure connection; the harness's own docker exec
            # ldapsearch checks stay on the container's plain LDAP port.
            $dirsrv = Get-DirectoryConfig -DirectoryType DirectoryServer389 -Instance $Instance
            $dirsrv.Port             | Should -Be 3636
            $dirsrv.UseSSL           | Should -BeTrue
            $dirsrv.LdapSearchPort   | Should -Be 3389
            $dirsrv.LdapSearchScheme | Should -Be 'ldap'
        }

        It 'listens for the <Instance> Connected System on a different port from the in-container ldap tools' -ForEach @(
            @{ Instance = 'Primary' }
            @{ Instance = 'Source' }
            @{ Instance = 'Target' }
        ) {
            # The two port facts are allowed to differ, and on 389 they do (LDAPS 3636 for JIM, plain
            # LDAP 3389 inside the container). Samba AD and OpenLDAP happen to reach the same
            # listener either way (389 with ldap, 1389 with ldap), which is how scripts that built an
            # in-container URI from Port went unnoticed: on 389 such a URI talks plain LDAP to the
            # LDAPS port and hangs forever.
            $dirsrv = Get-DirectoryConfig -DirectoryType DirectoryServer389 -Instance $Instance
            $dirsrv.Port | Should -Not -Be $dirsrv.LdapSearchPort
            "$($dirsrv.LdapSearchScheme)://localhost:$($dirsrv.LdapSearchPort)" | Should -Be 'ldap://localhost:3389'
        }

        It 'shares the OpenLDAP populate script and the two-suffix model' {
            $script:primary.PopulateScript | Should -Be 'Populate-OpenLDAP.ps1'
            $script:primary.BaseDN         | Should -Be 'dc=yellowstone,dc=local'
            $script:primary.SecondSuffix   | Should -Be 'dc=glitterband,dc=local'
        }

        It 'mirrors the OpenLDAP <Instance> instance key for key' -ForEach @(
            @{ Instance = 'Primary' }
            @{ Instance = 'Source' }
            @{ Instance = 'Target' }
        ) {
            $openLdap = Get-DirectoryConfig -DirectoryType OpenLDAP -Instance $Instance
            $dirsrv = Get-DirectoryConfig -DirectoryType DirectoryServer389 -Instance $Instance

            $dirsrvKeys = @($dirsrv.Keys | Sort-Object)
            $openLdapKeys = @($openLdap.Keys | Sort-Object)
            $dirsrvKeys | Should -Be $openLdapKeys

            # Everything that describes the tree rather than the server is identical, because the
            # populate scripts and scenario assertions are shared between the two.
            foreach ($key in 'BaseDN', 'UserContainer', 'GroupContainer', 'UserObjectClass', 'GroupObjectClass', 'UserRdnAttr', 'UserNameAttr', 'ExternalIdAttr', 'DepartmentAttr', 'DnTemplate', 'Domain', 'JimBindDN', 'JimBindPassword', 'PopulateScript') {
                $dirsrv[$key] | Should -Be $openLdap[$key] -Because "$key must match OpenLDAP's $Instance instance"
            }
        }

        It 'keeps the Source and Target Connected System names the scenarios assert on' {
            (Get-DirectoryConfig -DirectoryType DirectoryServer389 -Instance Source).ConnectedSystemName | Should -Be 'Yellowstone APAC'
            (Get-DirectoryConfig -DirectoryType DirectoryServer389 -Instance Target).ConnectedSystemName | Should -Be 'Glitterband EMEA'
            (Get-DirectoryConfig -DirectoryType DirectoryServer389 -Instance Primary).ConnectedSystemName | Should -Be 'Yellowstone Directory Server'
        }
    }

    Context 'unknown input' {
        It 'throws on an unknown <DirectoryType> instance' -ForEach @(
            @{ DirectoryType = 'SambaAD' }
            @{ DirectoryType = 'OpenLDAP' }
            @{ DirectoryType = 'DirectoryServer389' }
            @{ DirectoryType = 'ActiveDirectory' }
        ) {
            { Get-DirectoryConfig -DirectoryType $DirectoryType -Instance 'Nowhere' } | Should -Throw "*Unknown $DirectoryType instance: Nowhere*"
        }

        It 'rejects an unknown directory type at the parameter' {
            { Get-DirectoryConfig -DirectoryType 'eDirectory' -Instance 'Primary' } | Should -Throw
        }
    }
}

Describe 'Test-IsRfcDirectory' {
    It 'answers <Expected> for <DirectoryType>' -ForEach @(
        @{ DirectoryType = 'OpenLDAP';           Expected = $true }
        @{ DirectoryType = 'DirectoryServer389'; Expected = $true }
        @{ DirectoryType = 'SambaAD';            Expected = $false }
    ) {
        foreach ($instance in 'Primary', 'Source', 'Target') {
            $config = Get-DirectoryConfig -DirectoryType $DirectoryType -Instance $instance
            Test-IsRfcDirectory $config | Should -Be $Expected -Because "$DirectoryType/$instance"
        }
    }

    It 'answers false for ActiveDirectory' {
        Test-IsRfcDirectory @{ DirectoryType = 'ActiveDirectory' } | Should -BeFalse
    }

    It 'lists all four directory types in the error for an unknown one' {
        { Test-IsRfcDirectory @{ DirectoryType = 'eDirectory' } } | Should -Throw '*SambaAD, OpenLDAP, DirectoryServer389 or ActiveDirectory*'
    }

    It 'accepts the config positionally and by name' {
        $config = Get-DirectoryConfig -DirectoryType OpenLDAP
        Test-IsRfcDirectory $config | Should -BeTrue
        Test-IsRfcDirectory -DirectoryConfig $config | Should -BeTrue
    }

    It 'throws on an unknown DirectoryType' {
        { Test-IsRfcDirectory @{ DirectoryType = 'eDirectory' } } | Should -Throw '*unknown DirectoryType*'
    }

    It 'throws when the config carries no DirectoryType at all' {
        { Test-IsRfcDirectory @{ ContainerName = 'hand-built' } } | Should -Throw '*unknown DirectoryType*'
    }
}

Describe 'Add-DirectoryCertificateToJimStore' {
    <#
        The dispatcher a scenario calls to re-trust its directory after a factory reset. It must pick
        the right per-directory function from DirectoryType and hand it the config's ContainerName,
        so a scenario never runs the Samba function against dirsrv-primary again (the Scenario 010
        failure on the 389 lab). Both leaf functions are mocked: they docker cp and upload.
    #>
    BeforeAll {
        Mock Add-SambaCertificateToJimStore { }
        Mock Add-DirsrvCertificateToJimStore { }
        Mock Add-ActiveDirectoryCertificateToJimStore { }
        $script:jimUrl = 'http://localhost:5200'
        $script:apiKey = 'jim_test'
    }

    It 'returns without calling either leaf function for OpenLDAP' {
        $config = Get-DirectoryConfig -DirectoryType OpenLDAP -Instance Primary
        Add-DirectoryCertificateToJimStore -DirectoryConfig $config -JIMUrl $script:jimUrl -ApiKey $script:apiKey
        Should -Invoke Add-SambaCertificateToJimStore -Times 0 -Exactly
        Should -Invoke Add-DirsrvCertificateToJimStore -Times 0 -Exactly
    }

    It 'calls the Samba function with the config''s container for SambaAD' {
        $config = Get-DirectoryConfig -DirectoryType SambaAD -Instance Target
        Add-DirectoryCertificateToJimStore -DirectoryConfig $config -JIMUrl $script:jimUrl -ApiKey $script:apiKey
        Should -Invoke Add-SambaCertificateToJimStore -Times 1 -Exactly -ParameterFilter {
            $ContainerName -eq $config.ContainerName -and $JIMUrl -eq $script:jimUrl -and $ApiKey -eq $script:apiKey
        }
        Should -Invoke Add-DirsrvCertificateToJimStore -Times 0 -Exactly
    }

    It 'calls the dirsrv function with the config''s container for DirectoryServer389' {
        $config = Get-DirectoryConfig -DirectoryType DirectoryServer389 -Instance Primary
        Add-DirectoryCertificateToJimStore -DirectoryConfig $config -JIMUrl $script:jimUrl -ApiKey $script:apiKey
        Should -Invoke Add-DirsrvCertificateToJimStore -Times 1 -Exactly -ParameterFilter {
            $ContainerName -eq $config.ContainerName -and $JIMUrl -eq $script:jimUrl -and $ApiKey -eq $script:apiKey
        }
        Should -Invoke Add-SambaCertificateToJimStore -Times 0 -Exactly
    }

    It 'calls the Active Directory function with the whole config for ActiveDirectory, and neither container function' {
        Initialize-AdLabEnvironment
        try {
            $config = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Primary
            Add-DirectoryCertificateToJimStore -DirectoryConfig $config -JIMUrl $script:jimUrl -ApiKey $script:apiKey
        }
        finally {
            Clear-AdLabEnvironment
        }
        Should -Invoke Add-ActiveDirectoryCertificateToJimStore -Times 1 -Exactly -ParameterFilter {
            $DirectoryConfig.VmName -eq 'dc-primary' -and $JIMUrl -eq $script:jimUrl -and $ApiKey -eq $script:apiKey
        }
        Should -Invoke Add-SambaCertificateToJimStore -Times 0 -Exactly
        Should -Invoke Add-DirsrvCertificateToJimStore -Times 0 -Exactly
    }

    It 'throws on an unknown DirectoryType' {
        { Add-DirectoryCertificateToJimStore -DirectoryConfig @{ DirectoryType = 'eDirectory'; ContainerName = 'x' } -JIMUrl $script:jimUrl -ApiKey $script:apiKey } |
            Should -Throw '*unknown DirectoryType*eDirectory*'
        Should -Invoke Add-SambaCertificateToJimStore -Times 0 -Exactly
        Should -Invoke Add-DirsrvCertificateToJimStore -Times 0 -Exactly
    }

    It 'throws when the config carries no DirectoryType at all' {
        { Add-DirectoryCertificateToJimStore -DirectoryConfig @{ ContainerName = 'hand-built' } -JIMUrl $script:jimUrl -ApiKey $script:apiKey } |
            Should -Throw '*unknown DirectoryType*'
    }
}

Describe 'in-container LDAP URIs' {
    <#
        Static guard over the harness scripts themselves. An OpenLDAP client tool run through docker
        exec inside a directory container must be pointed at LdapSearchScheme://localhost:LdapSearchPort.
        Building that URI from Port (JIM's Connected System port) or leaving the port off entirely
        (the tool then defaults to 389) only works where the two ports coincide, and on 389 Directory
        Server they do not. Scenario 001's Set-DirectoryUserAttributes hung on exactly this.
    #>
    BeforeAll {
        $integrationRoot = Split-Path -Parent $PSScriptRoot
        $script:harnessScripts = @(
            Get-ChildItem -Path (Join-Path $integrationRoot 'scenarios') -Filter '*.ps1' -File
            Get-ChildItem -Path $integrationRoot -Filter 'Setup-*.ps1' -File
            Get-ChildItem -Path $integrationRoot -Filter 'Populate-*.ps1' -File
            Get-ChildItem -Path $PSScriptRoot -Filter '*.ps1' -File | Where-Object { $_.Name -notlike '*.Tests.ps1' }
        )
        $script:ldapClientTools = 'ldapsearch|ldapmodify|ldapadd|ldapdelete|ldappasswd|ldapmodrdn|ldapwhoami|ldapcompare|ldapexop'
    }

    It 'finds the scripts it guards' {
        $script:harnessScripts.Count | Should -BeGreaterThan 20
    }

    It 'never builds an in-container LDAP URI from a config''s Port' {
        # ldap://localhost:$($X.Port), ldaps://localhost:$($X.Port), or a -Port $X.Port handed to
        # Invoke-LDAPSearch; every one of these must read LdapSearchPort instead.
        $pattern = 'ldaps?://localhost:\$\(\$\w+\.Port\)|Invoke-LDAPSearch\b[^\r\n]*-Port\s+\$\w+\.Port\b'
        $offenders = foreach ($file in $script:harnessScripts) {
            $lineNumber = 0
            foreach ($line in [System.IO.File]::ReadAllLines($file.FullName)) {
                $lineNumber++
                if ($line -match $pattern) { "$($file.Name):${lineNumber}: $($line.Trim())" }
            }
        }
        $offenders | Should -BeNullOrEmpty
    }

    It 'never runs an OpenLDAP client tool against ldap://localhost with no port' {
        # Inside the lab containers nothing listens on the client tools' default port 389 except
        # Samba AD, so a portless URI is a Samba-only assumption that breaks on the other two labs.
        $pattern = "\b($script:ldapClientTools)\b[^\r\n|]*-H\s+['`"]?ldaps?://localhost['`"]?(\s|$)"
        $offenders = foreach ($file in $script:harnessScripts) {
            $lineNumber = 0
            foreach ($line in [System.IO.File]::ReadAllLines($file.FullName)) {
                $lineNumber++
                if ($line -match $pattern) { "$($file.Name):${lineNumber}: $($line.Trim())" }
            }
        }
        $offenders | Should -BeNullOrEmpty
    }
}

Describe 'Get-ActiveDirectoryLabSetting' {
    BeforeEach { Clear-AdLabEnvironment }
    AfterEach { Clear-AdLabEnvironment }

    It 'returns the environment variable''s value when it is set' {
        $env:JIM_AD_LAB_PRIMARY_HOST = 'dc9.example.test'

        Get-ActiveDirectoryLabSetting -Name 'JIM_AD_LAB_PRIMARY_HOST' -Default 'dc1.panoply.local' | Should -Be 'dc9.example.test'
    }

    It 'returns the default when the variable is unset' {
        Get-ActiveDirectoryLabSetting -Name 'JIM_AD_LAB_PRIMARY_HOST' -Default 'dc1.panoply.local' | Should -Be 'dc1.panoply.local'
    }

    It 'returns the default when the variable is set to whitespace' {
        $env:JIM_AD_LAB_PRIMARY_HOST = '   '

        Get-ActiveDirectoryLabSetting -Name 'JIM_AD_LAB_PRIMARY_HOST' -Default 'dc1.panoply.local' | Should -Be 'dc1.panoply.local'
    }

    It 'throws naming the variable when it is required and unset' {
        { Get-ActiveDirectoryLabSetting -Name 'JIM_AD_LAB_PRIMARY_ADDRESS' } | Should -Throw '*JIM_AD_LAB_PRIMARY_ADDRESS*'
    }

    It 'throws naming the variable when it is required and empty' {
        $env:JIM_AD_LAB_ADMIN_PASSWORD = ''

        { Get-ActiveDirectoryLabSetting -Name 'JIM_AD_LAB_ADMIN_PASSWORD' } | Should -Throw '*JIM_AD_LAB_ADMIN_PASSWORD*'
    }
}

Describe 'Get-DirectoryConfig -DirectoryType ActiveDirectory' {
    BeforeEach {
        Clear-AdLabEnvironment
        Initialize-AdLabEnvironment
    }
    AfterEach { Clear-AdLabEnvironment }

    It 'is stamped ActiveDirectory for <Instance>' -ForEach @(
        @{ Instance = 'Primary' }, @{ Instance = 'Source' }, @{ Instance = 'Target' }
    ) {
        $config = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance $Instance

        $config | Should -BeOfType [hashtable]
        $config.DirectoryType | Should -Be 'ActiveDirectory'
    }

    It 'carries every key SambaAD carries, plus Address, VmName and CheckpointBaseline, for <Instance>' -ForEach @(
        @{ Instance = 'Primary' }, @{ Instance = 'Source' }, @{ Instance = 'Target' }
    ) {
        $samba = Get-DirectoryConfig -DirectoryType SambaAD -Instance $Instance
        $ad = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance $Instance

        $expected = @(@($samba.Keys) + @('Address', 'VmName', 'CheckpointBaseline') | Sort-Object -Unique)
        @($ad.Keys | Sort-Object) | Should -Be $expected
    }

    It 'is a real directory over LDAPS with no container, for <Instance>' -ForEach @(
        @{ Instance = 'Primary' }, @{ Instance = 'Source' }, @{ Instance = 'Target' }
    ) {
        $config = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance $Instance

        $config.ContainsKey('ContainerName') | Should -BeTrue
        $config.ContainerName | Should -BeNullOrEmpty
        $config.Port | Should -Be 636
        $config.UseSSL | Should -BeTrue
        $config.LdapSearchPort | Should -Be 636
        $config.LdapSearchScheme | Should -Be 'ldaps'
        $config.ComposeProfiles | Should -Be @('ad-lab')
        $config.PopulateScript | Should -Be 'Populate-SambaAD.ps1'
        $config.CheckpointBaseline | Should -Be 'baseline'
    }

    It 'describes the tree exactly as the SambaAD <Instance> instance does' -ForEach @(
        @{ Instance = 'Primary' }, @{ Instance = 'Source' }, @{ Instance = 'Target' }
    ) {
        $samba = Get-DirectoryConfig -DirectoryType SambaAD -Instance $Instance
        $ad = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance $Instance

        foreach ($key in 'BaseDN', 'UserContainer', 'GroupContainer', 'UserObjectClass', 'GroupObjectClass', 'UserRdnAttr', 'UserNameAttr',
                'ExternalIdAttr', 'DepartmentAttr', 'DnTemplate', 'Domain', 'ShortDomain', 'AuthType',
                'BindDN', 'JimBindDN', 'MultiPartitionJimBindDN', 'ConnectedSystemName') {
            $ad[$key] | Should -Be $samba[$key] -Because "$key must match SambaAD's $Instance instance"
        }
    }

    It 'binds as the domain Administrator and the delegated service account' {
        $config = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Source

        $config.BindDN | Should -Be 'CN=Administrator,CN=Users,DC=resurgam,DC=local'
        $config.JimBindDN | Should -Be 'CN=svc-jim,OU=Services,DC=resurgam,DC=local'
        $config.MultiPartitionJimBindDN | Should -Be $config.JimBindDN
    }

    It 'names the Connected Systems Panoply AD, Resurgam AD and Gentian AD' {
        (Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Primary).ConnectedSystemName | Should -Be 'Panoply AD'
        (Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Source).ConnectedSystemName | Should -Be 'Resurgam AD'
        (Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Target).ConnectedSystemName | Should -Be 'Gentian AD'
    }

    It 'defaults the host and VM names from the topology' {
        $primary = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Primary
        $source = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Source
        $target = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Target

        $primary.Host | Should -Be 'dc1.panoply.local'
        $primary.VmName | Should -Be 'dc-primary'
        $source.Host | Should -Be 'dc1.resurgam.local'
        $source.VmName | Should -Be 'dc-source'
        $target.Host | Should -Be 'dc1.gentian.local'
        $target.VmName | Should -Be 'dc-target'
    }

    It 'takes the address, host and VM name from the environment' {
        $env:JIM_AD_LAB_SOURCE_ADDRESS = '198.51.100.7'
        $env:JIM_AD_LAB_SOURCE_HOST = 'dcx.resurgam.example'
        $env:JIM_AD_LAB_SOURCE_VM = 'lab-dc-2'

        $config = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Source

        $config.Address | Should -Be '198.51.100.7'
        $config.Host | Should -Be 'dcx.resurgam.example'
        $config.VmName | Should -Be 'lab-dc-2'
    }

    It 'takes both passwords from the environment, the same for every forest' {
        $primary = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Primary
        $target = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Target

        foreach ($config in $primary, $target) {
            $config.BindPassword | Should -Be 'admin-pw-for-test'
            $config.JimBindPassword | Should -Be 'jim-pw-for-test'
            $config.MultiPartitionJimBindPassword | Should -Be 'jim-pw-for-test'
        }
    }

    It 'never carries the Samba lab passwords' {
        $config = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Primary

        $config.BindPassword | Should -Not -Be 'Test@123!'
        $config.JimBindPassword | Should -Not -Be 'Svc-Jim@123!'
    }

    It 'throws naming the variable when the instance''s address is unset' {
        [System.Environment]::SetEnvironmentVariable('JIM_AD_LAB_TARGET_ADDRESS', $null)

        { Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Target } | Should -Throw '*JIM_AD_LAB_TARGET_ADDRESS*'
    }

    It 'does not need the address of an instance it is not asked for' {
        [System.Environment]::SetEnvironmentVariable('JIM_AD_LAB_TARGET_ADDRESS', $null)
        [System.Environment]::SetEnvironmentVariable('JIM_AD_LAB_SOURCE_ADDRESS', $null)

        { Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Primary } | Should -Not -Throw
    }

    It 'throws naming the variable when the Administrator password is unset' {
        [System.Environment]::SetEnvironmentVariable('JIM_AD_LAB_ADMIN_PASSWORD', $null)

        { Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Primary } | Should -Throw '*JIM_AD_LAB_ADMIN_PASSWORD*'
    }

    It 'throws naming the variable when the svc-jim password is unset' {
        [System.Environment]::SetEnvironmentVariable('JIM_AD_LAB_JIM_PASSWORD', $null)

        { Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Primary } | Should -Throw '*JIM_AD_LAB_JIM_PASSWORD*'
    }

    It 'throws for an unknown instance before it reads any variable' {
        Clear-AdLabEnvironment

        { Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance 'Nowhere' } | Should -Throw '*Unknown ActiveDirectory instance: Nowhere*'
    }

    It 'returns a fresh hashtable each call, so a caller mutating one cannot affect the next' {
        $first = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Primary
        $first.Host = 'mutated'

        (Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Primary).Host | Should -Be 'dc1.panoply.local'
    }

    Context 'the hybrid forest, which Entra Cloud Sync synchronises (Scenario 038)' {
        BeforeEach { $env:JIM_AD_LAB_HYBRID_ADDRESS = '192.0.2.14' }

        It 'describes dc-hybrid as dc1.meridian.local over LDAPS, with no container' {
            $config = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Hybrid

            $config.DirectoryType | Should -Be 'ActiveDirectory'
            $config.Host | Should -Be 'dc1.meridian.local'
            $config.Address | Should -Be '192.0.2.14'
            $config.VmName | Should -Be 'dc-hybrid'
            $config.ContainerName | Should -BeNullOrEmpty
            $config.Port | Should -Be 636
            $config.LdapSearchScheme | Should -Be 'ldaps'
            $config.BaseDN | Should -Be 'DC=meridian,DC=local'
            $config.Domain | Should -Be 'meridian.local'
            $config.BindDN | Should -Be 'CN=Administrator,CN=Users,DC=meridian,DC=local'
            $config.BindPassword | Should -Be 'admin-pw-for-test'
        }

        It 'names the unit Cloud Sync synchronises' {
            (Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Hybrid).SyncOuDn | Should -Be 'OU=CloudSync,DC=meridian,DC=local'
        }

        It 'has no checkpoint to revert to: Cloud Sync''s agent and its place in the directory must survive every run' {
            (Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Hybrid).CheckpointBaseline | Should -BeNullOrEmpty
        }

        It 'takes the forest''s domain, host and VM name from the environment' {
            $env:JIM_AD_LAB_HYBRID_DOMAIN = 'hybrid.example'
            $env:JIM_AD_LAB_HYBRID_HOST = 'dcx.hybrid.example'
            $env:JIM_AD_LAB_HYBRID_VM = 'lab-dc-4'

            $config = Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Hybrid

            $config.BaseDN | Should -Be 'DC=hybrid,DC=example'
            $config.Domain | Should -Be 'hybrid.example'
            $config.Host | Should -Be 'dcx.hybrid.example'
            $config.VmName | Should -Be 'lab-dc-4'
            $config.SyncOuDn | Should -Be 'OU=CloudSync,DC=hybrid,DC=example'
        }

        It 'throws naming the variable when its address is unset' {
            [System.Environment]::SetEnvironmentVariable('JIM_AD_LAB_HYBRID_ADDRESS', $null)

            { Get-DirectoryConfig -DirectoryType ActiveDirectory -Instance Hybrid } | Should -Throw '*JIM_AD_LAB_HYBRID_ADDRESS*'
        }
    }
}

Describe 'Get-ActiveDirectoryLabExchangeConfig' {
    BeforeEach {
        $script:ExchangeVariables = foreach ($key in 'PRIMARY', 'SOURCE') { foreach ($part in 'ADDRESS', 'HOST', 'VM') { "JIM_AD_LAB_EXCHANGE_${key}_$part" } }
        foreach ($name in $script:ExchangeVariables) { [System.Environment]::SetEnvironmentVariable($name, $null) }
        $env:JIM_AD_LAB_EXCHANGE_PRIMARY_ADDRESS = '192.0.2.31'
        $env:JIM_AD_LAB_EXCHANGE_SOURCE_ADDRESS = '192.0.2.32'
    }
    AfterEach {
        foreach ($name in $script:ExchangeVariables) { [System.Environment]::SetEnvironmentVariable($name, $null) }
    }

    It 'describes exchange-primary as ex1.panoply.local, paired with Primary, reverted to baseline' {
        $config = Get-ActiveDirectoryLabExchangeConfig -Instance ExchangePrimary

        $config | Should -BeOfType [hashtable]
        $config.DirectoryType | Should -Be 'ActiveDirectoryExchange'
        $config.Instance | Should -Be 'ExchangePrimary'
        $config.Host | Should -Be 'ex1.panoply.local'
        $config.Address | Should -Be '192.0.2.31'
        $config.VmName | Should -Be 'exchange-primary'
        $config.DomainControllerInstance | Should -Be 'Primary'
        $config.CheckpointBaseline | Should -Be 'baseline'
    }

    It 'gives the databases the lab builds: the one Exchange distributes to, and the one it is excluded from' {
        $config = Get-ActiveDirectoryLabExchangeConfig -Instance ExchangePrimary

        $config.DistributionDatabase | Should -Be 'MDB01'
        $config.ExcludedDatabase | Should -Be 'MDB02'
        $config.ContactOuDn | Should -Be 'OU=GALSync,OU=Corp,DC=panoply,DC=local'
    }

    It 'describes exchange-source as ex1.resurgam.local, paired with Source' {
        $config = Get-ActiveDirectoryLabExchangeConfig -Instance ExchangeSource

        $config.Host | Should -Be 'ex1.resurgam.local'
        $config.Address | Should -Be '192.0.2.32'
        $config.VmName | Should -Be 'exchange-source'
        $config.DomainControllerInstance | Should -Be 'Source'
        $config.ContactOuDn | Should -Be 'OU=GALSync,OU=Corp,DC=resurgam,DC=local'
    }

    It 'takes the host and VM name from the environment, so the monthly rebuild can point it at the candidate' {
        $env:JIM_AD_LAB_EXCHANGE_PRIMARY_HOST = 'mbx1.panoply.local'
        $env:JIM_AD_LAB_EXCHANGE_PRIMARY_VM = 'exchange-primary-candidate'

        $config = Get-ActiveDirectoryLabExchangeConfig -Instance ExchangePrimary

        $config.Host | Should -Be 'mbx1.panoply.local'
        $config.VmName | Should -Be 'exchange-primary-candidate'
    }

    It 'throws naming the variable when the address is unset' {
        [System.Environment]::SetEnvironmentVariable('JIM_AD_LAB_EXCHANGE_PRIMARY_ADDRESS', $null)

        { Get-ActiveDirectoryLabExchangeConfig -Instance ExchangePrimary } | Should -Throw '*JIM_AD_LAB_EXCHANGE_PRIMARY_ADDRESS*'
    }

    It 'refuses an instance that is not an Exchange server' {
        { Get-ActiveDirectoryLabExchangeConfig -Instance Primary } | Should -Throw
    }
}

Describe 'Get-ActiveDirectoryLabVmName' {
    BeforeEach {
        $script:VmVariables = 'JIM_AD_LAB_TARGET_VM', 'JIM_AD_LAB_ADFS_PRIMARY_VM', 'JIM_AD_LAB_EXCHANGE_PRIMARY_VM', 'JIM_AD_LAB_EXCHANGE_SOURCE_VM'
        foreach ($name in $script:VmVariables) { [System.Environment]::SetEnvironmentVariable($name, $null) }
    }
    AfterEach {
        foreach ($name in $script:VmVariables) { [System.Environment]::SetEnvironmentVariable($name, $null) }
    }

    It 'gives each machine''s default name, needing no address, so a machine can be stopped without being configured' {
        Get-ActiveDirectoryLabVmName -Instance Target | Should -Be 'dc-target'
        Get-ActiveDirectoryLabVmName -Instance AdfsPrimary | Should -Be 'adfs-primary'
        Get-ActiveDirectoryLabVmName -Instance ExchangePrimary | Should -Be 'exchange-primary'
        Get-ActiveDirectoryLabVmName -Instance ExchangeSource | Should -Be 'exchange-source'
    }

    It 'takes the name from the environment when it is set' {
        $env:JIM_AD_LAB_EXCHANGE_SOURCE_VM = 'exchange-source-candidate'

        Get-ActiveDirectoryLabVmName -Instance ExchangeSource | Should -Be 'exchange-source-candidate'
    }
}

Describe 'Get-ActiveDirectoryLabFederationConfig' {
    BeforeEach {
        foreach ($name in 'JIM_AD_LAB_ADFS_PRIMARY_ADDRESS', 'JIM_AD_LAB_ADFS_PRIMARY_HOST', 'JIM_AD_LAB_ADFS_PRIMARY_VM') {
            [System.Environment]::SetEnvironmentVariable($name, $null)
        }
        $env:JIM_AD_LAB_ADFS_PRIMARY_ADDRESS = '192.0.2.21'
    }
    AfterEach {
        foreach ($name in 'JIM_AD_LAB_ADFS_PRIMARY_ADDRESS', 'JIM_AD_LAB_ADFS_PRIMARY_HOST', 'JIM_AD_LAB_ADFS_PRIMARY_VM') {
            [System.Environment]::SetEnvironmentVariable($name, $null)
        }
    }

    It 'describes adfs-primary by its service name, over HTTPS, reverted to baseline' {
        $config = Get-ActiveDirectoryLabFederationConfig

        $config | Should -BeOfType [hashtable]
        $config.DirectoryType | Should -Be 'ActiveDirectoryFederation'
        $config.Instance | Should -Be 'AdfsPrimary'
        $config.Host | Should -Be 'adfs.panoply.local'
        $config.Address | Should -Be '192.0.2.21'
        $config.VmName | Should -Be 'adfs-primary'
        $config.Port | Should -Be 443
        $config.CheckpointBaseline | Should -Be 'baseline'
        $config.ContainsKey('ContainerName') | Should -BeTrue
        $config.ContainerName | Should -BeNullOrEmpty
    }

    It 'gives the authority JIM signs in through and the issuers AD FS names itself by' {
        $config = Get-ActiveDirectoryLabFederationConfig

        $config.Authority | Should -Be 'https://adfs.panoply.local/adfs'
        $config.DiscoveryPath | Should -Be '/adfs/.well-known/openid-configuration'
        # The discovery document's issuer (and the ID token's) is the authority; access tokens carry the federation
        # service identifier, which is plain HTTP whatever the endpoints are. As adfs-primary publishes them.
        $config.Issuer | Should -Be 'https://adfs.panoply.local/adfs'
        $config.AccessTokenIssuer | Should -Be 'http://adfs.panoply.local/adfs/services/trust'
    }

    It 'takes the host and VM name from the environment, and follows the host in the URLs' {
        $env:JIM_AD_LAB_ADFS_PRIMARY_HOST = 'sts.example.test'
        $env:JIM_AD_LAB_ADFS_PRIMARY_VM = 'adfs-primary-candidate'

        $config = Get-ActiveDirectoryLabFederationConfig

        $config.Host | Should -Be 'sts.example.test'
        $config.VmName | Should -Be 'adfs-primary-candidate'
        $config.Authority | Should -Be 'https://sts.example.test/adfs'
        $config.Issuer | Should -Be 'https://sts.example.test/adfs'
        $config.AccessTokenIssuer | Should -Be 'http://sts.example.test/adfs/services/trust'
    }

    It 'throws naming the variable when the address is unset' {
        [System.Environment]::SetEnvironmentVariable('JIM_AD_LAB_ADFS_PRIMARY_ADDRESS', $null)

        { Get-ActiveDirectoryLabFederationConfig } | Should -Throw '*JIM_AD_LAB_ADFS_PRIMARY_ADDRESS*'
    }
}

Describe 'Get-FirstPemCertificate' {
    It 'returns the first certificate block of s_client output, normalised to LF with a trailing newline' {
        $text = "CONNECTED(00000003)`r`n---`r`nCertificate chain`r`n 0 s:CN = dc1.panoply.local`r`n-----BEGIN CERTIFICATE-----`r`nAAAA`r`nBBBB`r`n-----END CERTIFICATE-----`r`n 1 s:CN = Issuing CA`r`n-----BEGIN CERTIFICATE-----`r`nCCCC`r`n-----END CERTIFICATE-----`r`n"

        Get-FirstPemCertificate -Text $text | Should -Be "-----BEGIN CERTIFICATE-----`nAAAA`nBBBB`n-----END CERTIFICATE-----`n"
    }

    It 'accepts the array of lines docker exec produces' {
        Get-FirstPemCertificate -Text @('CONNECTED(00000003)', '-----BEGIN CERTIFICATE-----', 'AAAA', '-----END CERTIFICATE-----') |
            Should -Be "-----BEGIN CERTIFICATE-----`nAAAA`n-----END CERTIFICATE-----`n"
    }

    It 'throws when the output holds no certificate, with the output in the message' {
        { Get-FirstPemCertificate -Text 'connect:errno=111' } | Should -Throw '*connect:errno=111*'
    }

    It 'ignores a private key block' {
        { Get-FirstPemCertificate -Text "-----BEGIN PRIVATE KEY-----`nAAAA`n-----END PRIVATE KEY-----" } | Should -Throw
    }
}

Describe 'Test-CertificateSanHasName' {
    BeforeAll {
        $script:san = "X509v3 Subject Alternative Name: `n    DNS:dc1.panoply.local, DNS:dc1, DNS:panoply.local`n"
    }

    It 'finds a name in the list' {
        Test-CertificateSanHasName -SubjectAltNameText $script:san -DnsName 'dc1.panoply.local' | Should -BeTrue
        Test-CertificateSanHasName -SubjectAltNameText $script:san -DnsName 'panoply.local' | Should -BeTrue
        Test-CertificateSanHasName -SubjectAltNameText $script:san -DnsName 'dc1' | Should -BeTrue
    }

    It 'matches whatever the case' {
        Test-CertificateSanHasName -SubjectAltNameText $script:san -DnsName 'DC1.PANOPLY.LOCAL' | Should -BeTrue
    }

    It 'does not match a name that is only a substring of an entry' {
        Test-CertificateSanHasName -SubjectAltNameText $script:san -DnsName 'local' | Should -BeFalse
        Test-CertificateSanHasName -SubjectAltNameText $script:san -DnsName 'dc1.panoply' | Should -BeFalse
    }

    It 'does not match a name that merely ends an entry' {
        Test-CertificateSanHasName -SubjectAltNameText 'DNS:xdc1.panoply.local' -DnsName 'dc1.panoply.local' | Should -BeFalse
    }

    It 'accepts the array of lines docker exec produces' {
        Test-CertificateSanHasName -SubjectAltNameText @('X509v3 Subject Alternative Name: ', '    DNS:dc1.panoply.local, DNS:dc1') -DnsName 'dc1.panoply.local' | Should -BeTrue
    }

    It 'does not treat a wildcard character in the name as a pattern' {
        Test-CertificateSanHasName -SubjectAltNameText $script:san -DnsName 'dc1.panoply.*' | Should -BeFalse
    }
}

Describe 'Build-ActiveDirectoryLabCaBundle' {
    It 'concatenates every certificate file except the bundle itself, in name order' {
        Set-Content -Path (Join-Path $TestDrive 'dc-target.pem') -Value "-----BEGIN CERTIFICATE-----`nTTTT`n-----END CERTIFICATE-----" -NoNewline
        Set-Content -Path (Join-Path $TestDrive 'dc-primary.pem') -Value "-----BEGIN CERTIFICATE-----`nPPPP`n-----END CERTIFICATE-----`n" -NoNewline
        Set-Content -Path (Join-Path $TestDrive 'ad-lab-ca.pem') -Value 'STALE' -NoNewline
        Set-Content -Path (Join-Path $TestDrive 'notes.txt') -Value 'not a certificate' -NoNewline

        $path = Build-ActiveDirectoryLabCaBundle -CertificateDirectory $TestDrive

        $path | Should -Be (Join-Path $TestDrive 'ad-lab-ca.pem')
        [System.IO.File]::ReadAllText($path) | Should -Be "-----BEGIN CERTIFICATE-----`nPPPP`n-----END CERTIFICATE-----`n-----BEGIN CERTIFICATE-----`nTTTT`n-----END CERTIFICATE-----`n"
    }

    It 'drops a certificate whose file has been removed on the next refresh' {
        $dir = Join-Path $TestDrive 'refresh'
        New-Item -ItemType Directory -Path $dir | Out-Null
        Set-Content -Path (Join-Path $dir 'dc-a.pem') -Value "AAAA`n" -NoNewline
        Set-Content -Path (Join-Path $dir 'dc-b.pem') -Value "BBBB`n" -NoNewline
        Build-ActiveDirectoryLabCaBundle -CertificateDirectory $dir | Out-Null
        Remove-Item (Join-Path $dir 'dc-a.pem')

        Build-ActiveDirectoryLabCaBundle -CertificateDirectory $dir | Out-Null

        [System.IO.File]::ReadAllText((Join-Path $dir 'ad-lab-ca.pem')) | Should -Be "BBBB`n"
    }

    It 'writes an empty bundle when there are no certificates' {
        $dir = Join-Path $TestDrive 'empty'
        New-Item -ItemType Directory -Path $dir | Out-Null

        $path = Build-ActiveDirectoryLabCaBundle -CertificateDirectory $dir

        [System.IO.File]::ReadAllText($path) | Should -Be ''
    }

    It 'writes without a byte order mark' {
        $dir = Join-Path $TestDrive 'bom'
        New-Item -ItemType Directory -Path $dir | Out-Null
        Set-Content -Path (Join-Path $dir 'dc-a.pem') -Value "AAAA`n" -NoNewline

        $bytes = [System.IO.File]::ReadAllBytes((Build-ActiveDirectoryLabCaBundle -CertificateDirectory $dir))

        $bytes[0] | Should -Be ([byte][char]'A')
    }
}

Describe 'Save-ActiveDirectoryCertificate' {
    BeforeAll {
        function docker { }
        $script:pem = "-----BEGIN CERTIFICATE-----`nAAAA`nBBBB`n-----END CERTIFICATE-----`n"
    }

    BeforeEach {
        $script:dockerCalls = [System.Collections.Generic.List[object]]::new()
        $script:sanText = "X509v3 Subject Alternative Name: `n    DNS:dc1.panoply.local, DNS:dc1, DNS:panoply.local"
        $script:sClientText = "CONNECTED(00000003)`n---`nCertificate chain`n$($script:pem)---`nServer certificate`n"
        $script:config = @{
            DirectoryType = 'ActiveDirectory'; ContainerName = $null; Host = 'dc1.panoply.local'
            Address = '192.0.2.10'; VmName = 'dc-primary'; Port = 636
        }
        $script:certDir = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        Mock docker {
            $script:dockerCalls.Add(@($args))
            $global:LASTEXITCODE = 0
            $joined = @($args) -join ' '
            if ($joined -like 'ps *') { return 'jim-ldap-toolbox' }
            if ($joined -like '*s_client*') { return ($script:sClientText -split "`n") }
            if ($joined -like '*x509*') { return ($script:sanText -split "`n") }
        }
    }

    It 'fetches the certificate through the toolbox with s_client against the address, by the host name' {
        Save-ActiveDirectoryCertificate -DirectoryConfig $script:config -CertificateDirectory $script:certDir | Out-Null

        $fetch = @($script:dockerCalls | Where-Object { (@($_) -join ' ') -like '*s_client*' })
        $fetch.Count | Should -Be 1
        $text = @($fetch[0]) -join ' '
        $text | Should -Match 'exec jim-ldap-toolbox'
        $text | Should -Match 'openssl s_client -connect 192\.0\.2\.10:636 -servername dc1\.panoply\.local -showcerts </dev/null'
    }

    It 'reads s_client''s diagnostics only after its output, so none can land inside the certificate' {
        # docker exec carries stdout and stderr on separate streams and 2>&1 merges them in no fixed order,
        # so a stderr line ("verify return:1", "DONE") could split the PEM block and openssl x509 refuse it.
        Save-ActiveDirectoryCertificate -DirectoryConfig $script:config -CertificateDirectory $script:certDir | Out-Null

        $fetch = @($script:dockerCalls | Where-Object { (@($_) -join ' ') -like '*s_client*' })
        (@($fetch[0]) -join ' ') | Should -Match '-showcerts </dev/null 2>/tmp/s_client-dc-primary\.err; cat /tmp/s_client-dc-primary\.err'
    }

    It 'writes the first certificate to the VM''s .pem file and returns its path' {
        $result = Save-ActiveDirectoryCertificate -DirectoryConfig $script:config -CertificateDirectory $script:certDir

        $result.Path | Should -Be (Join-Path $script:certDir 'dc-primary.pem')
        [System.IO.File]::ReadAllText($result.Path) | Should -Be $script:pem
    }

    It 'refreshes ad-lab-ca.pem with every fetched certificate' {
        New-Item -ItemType Directory -Path $script:certDir | Out-Null
        Set-Content -Path (Join-Path $script:certDir 'dc-source.pem') -Value "-----BEGIN CERTIFICATE-----`nSSSS`n-----END CERTIFICATE-----`n" -NoNewline

        $result = Save-ActiveDirectoryCertificate -DirectoryConfig $script:config -CertificateDirectory $script:certDir

        $result.BundlePath | Should -Be (Join-Path $script:certDir 'ad-lab-ca.pem')
        $bundle = [System.IO.File]::ReadAllText($result.BundlePath)
        $bundle | Should -Match 'AAAA'
        $bundle | Should -Match 'SSSS'
    }

    It 'checks the SAN list in the toolbox, feeding it the certificate on standard input' {
        Save-ActiveDirectoryCertificate -DirectoryConfig $script:config -CertificateDirectory $script:certDir | Out-Null

        $san = @($script:dockerCalls | Where-Object { (@($_) -join ' ') -like '*x509*' })
        $san.Count | Should -Be 1
        (@($san[0]) -join ' ') | Should -Be 'exec -i jim-ldap-toolbox openssl x509 -noout -ext subjectAltName'
    }

    It 'throws, and leaves no certificate behind, when the SAN list lacks the host' {
        $script:sanText = "X509v3 Subject Alternative Name: `n    DNS:some-other-host.local"

        { Save-ActiveDirectoryCertificate -DirectoryConfig $script:config -CertificateDirectory $script:certDir } |
            Should -Throw '*dc1.panoply.local*Subject Alternative Name*'
        Test-Path (Join-Path $script:certDir 'dc-primary.pem') | Should -BeFalse
    }

    It 'throws when the toolbox is not running' {
        Mock docker { $global:LASTEXITCODE = 0; if ((@($args) -join ' ') -like 'ps *') { return $null } }

        { Save-ActiveDirectoryCertificate -DirectoryConfig $script:config -CertificateDirectory $script:certDir } |
            Should -Throw '*jim-ldap-toolbox*not running*'
    }

    It 'throws with the s_client output when no certificate comes back' {
        $script:sClientText = 'connect:errno=111'

        { Save-ActiveDirectoryCertificate -DirectoryConfig $script:config -CertificateDirectory $script:certDir } |
            Should -Throw '*connect:errno=111*'
    }

    It 'refuses a <Key> that is not a plain name, since it reaches a shell in the toolbox' -ForEach @(
        @{ Key = 'Address'; Value = '1.2.3.4; id' }
        @{ Key = 'Host'; Value = 'dc1$(id).local' }
        @{ Key = 'VmName'; Value = '..\evil' }
    ) {
        $bad = $script:config.Clone()
        $bad[$Key] = $Value

        { Save-ActiveDirectoryCertificate -DirectoryConfig $bad -CertificateDirectory $script:certDir } | Should -Throw "*$Key*"
        Should -Invoke docker -Times 0 -Exactly
    }

    It 'refuses a config that is not an Active Directory one' {
        { Save-ActiveDirectoryCertificate -DirectoryConfig @{ DirectoryType = 'SambaAD'; ContainerName = 'samba-ad-primary' } -CertificateDirectory $script:certDir } |
            Should -Throw '*ActiveDirectory*'
    }

    It 'fetches the AD FS server''s HTTPS certificate on 443 by its service name, saved under its VM name' {
        $script:sanText = "X509v3 Subject Alternative Name: `n    DNS:adfs.panoply.local, DNS:adfs1.panoply.local"
        $federation = @{
            DirectoryType = 'ActiveDirectoryFederation'; ContainerName = $null; Host = 'adfs.panoply.local'
            Address = '192.0.2.21'; VmName = 'adfs-primary'; Port = 443
        }

        $result = Save-ActiveDirectoryCertificate -DirectoryConfig $federation -CertificateDirectory $script:certDir

        $fetch = @($script:dockerCalls | Where-Object { (@($_) -join ' ') -like '*s_client*' })
        (@($fetch[0]) -join ' ') | Should -Match 'openssl s_client -connect 192\.0\.2\.21:443 -servername adfs\.panoply\.local -showcerts'
        $result.Path | Should -Be (Join-Path $script:certDir 'adfs-primary.pem')
    }
}

Describe 'Add-ActiveDirectoryCertificateToJimStore' {
    BeforeEach {
        Mock Save-ActiveDirectoryCertificate { @{ Path = '/certs/dc-primary.pem'; BundlePath = '/certs/ad-lab-ca.pem' } }
        Mock Add-CertificateBytesToJimStore { }
        $script:config = @{
            DirectoryType = 'ActiveDirectory'; ContainerName = $null; Host = 'dc1.panoply.local'
            Address = '192.0.2.10'; VmName = 'dc-primary'
        }
    }

    It 'saves the certificate, then uploads that file''s bytes under the VM''s name' {
        Add-ActiveDirectoryCertificateToJimStore -DirectoryConfig $script:config -JIMUrl 'http://localhost:5200' -ApiKey 'k'

        Should -Invoke Save-ActiveDirectoryCertificate -Times 1 -Exactly
        Should -Invoke Add-CertificateBytesToJimStore -Times 1 -Exactly -ParameterFilter {
            $JIMUrl -eq 'http://localhost:5200' -and $ApiKey -eq 'k' -and $CertificateName -eq 'dc-primary CA' -and
            $CertificatePath -eq '/certs/dc-primary.pem' -and $CallerName -eq 'Add-ActiveDirectoryCertificateToJimStore' -and
            $Notes -match 'dc-primary' -and $Notes -match 'dc1\.panoply\.local'
        }
    }

    It 'does not upload anything when saving the certificate fails' {
        Mock Save-ActiveDirectoryCertificate { throw 'SAN check failed' }

        { Add-ActiveDirectoryCertificateToJimStore -DirectoryConfig $script:config -JIMUrl 'http://localhost:5200' -ApiKey 'k' } | Should -Throw '*SAN check failed*'
        Should -Invoke Add-CertificateBytesToJimStore -Times 0 -Exactly
    }
}

Describe 'Add-CertificateBytesToJimStore' {
    <#
        The upload tail shared by the Samba AD, 389 Directory Server and Active Directory functions:
        connect to JIM, remove a stale certificate of the same name, upload the fresh bytes, disconnect.
        The JIM module's cmdlets are stubbed, so this guards the behaviour all three depend on without a
        JIM instance.
    #>
    BeforeAll {
        function Connect-JIM { [CmdletBinding()] param($Url, $ApiKey) $null = $Url, $ApiKey }
        function Disconnect-JIM { [CmdletBinding()] param() }
        function Get-JIMCertificate { [CmdletBinding()] param() }
        function Remove-JIMCertificate { [CmdletBinding(SupportsShouldProcess)] param($Id, [switch]$Force) if ($PSCmdlet.ShouldProcess($Id)) { $null = $Force } }
        function Add-JIMCertificate { [CmdletBinding()] param($Name, $CertificateData, $Notes, [switch]$PassThru) $null = $Name, $CertificateData, $Notes, $PassThru }
    }

    BeforeEach {
        Mock Import-Module { }
        Mock Remove-Module { }
        Mock Connect-JIM { }
        Mock Disconnect-JIM { }
        Mock Get-JIMCertificate { @([pscustomobject]@{ id = 'old-1'; name = 'dc-primary CA' }, [pscustomobject]@{ id = 'other'; name = 'something else' }) }
        Mock Remove-JIMCertificate { }
        Mock Add-JIMCertificate { [pscustomobject]@{ id = 'new-1'; thumbprint = 'ABCD' } }
        $script:certFile = Join-Path $TestDrive 'dc-primary.pem'
        [System.IO.File]::WriteAllBytes($script:certFile, [byte[]](1, 2, 3, 4))
    }

    It 'removes only a stale certificate of the same name, then uploads the file''s exact bytes' {
        Add-CertificateBytesToJimStore -JIMUrl 'http://localhost:5200' -ApiKey 'k' -CertificateName 'dc-primary CA' `
            -CertificatePath $script:certFile -Notes 'notes' -CallerName 'Caller' -TrustedDescription "dc-primary's certificate"

        Should -Invoke Connect-JIM -Times 1 -Exactly -ParameterFilter { $Url -eq 'http://localhost:5200' -and $ApiKey -eq 'k' }
        Should -Invoke Remove-JIMCertificate -Times 1 -Exactly -ParameterFilter { $Id -eq 'old-1' -and $Force }
        Should -Invoke Add-JIMCertificate -Times 1 -Exactly -ParameterFilter {
            $Name -eq 'dc-primary CA' -and $Notes -eq 'notes' -and (($CertificateData -join ',') -eq '1,2,3,4') -and $PassThru
        }
    }

    It 'disconnects even when the upload fails' {
        Mock Add-JIMCertificate { throw 'boom' }

        { Add-CertificateBytesToJimStore -JIMUrl 'u' -ApiKey 'k' -CertificateName 'n' -CertificatePath $script:certFile -Notes 'x' -CallerName 'Caller' -TrustedDescription 'd' } |
            Should -Throw '*boom*'
        Should -Invoke Disconnect-JIM -Times 1 -Exactly
    }

    It 'throws, naming the caller and the certificate, when the upload returns nothing' {
        Mock Add-JIMCertificate { $null }

        { Add-CertificateBytesToJimStore -JIMUrl 'u' -ApiKey 'k' -CertificateName 'dc-primary CA' -CertificatePath $script:certFile -Notes 'x' -CallerName 'Add-XToJimStore' -TrustedDescription 'd' } |
            Should -Throw "*Add-XToJimStore*dc-primary CA*"
    }
}

Describe 'Grant-JimAdDelegation' {
    BeforeAll {
        . "$PSScriptRoot/Invoke-LabControl.ps1"

        # A stand-in for the docker executable, recording what it was asked to run.
        function docker {
            $script:grantDockerCalls.Add(@($args))
            $global:LASTEXITCODE = $script:grantDockerExitCode
            $script:grantDockerOutput
        }
    }

    BeforeEach {
        $script:grantDockerCalls = [System.Collections.Generic.List[object]]::new()
        $script:grantDockerExitCode = 0
        $script:grantDockerOutput = @('Delegation applied')
    }

    Context 'a container name (Samba AD)' {
        It 'runs the image''s own jim-delegate.sh in the container, as it always did' {
            Grant-JimAdDelegation -ContainerName 'samba-ad-source' -ContainerDn 'OU=TestUsers,DC=resurgam,DC=local'

            $script:grantDockerCalls.Count | Should -Be 1
            $script:grantDockerCalls[0] | Should -Be @('exec', 'samba-ad-source', '/usr/local/sbin/jim-delegate.sh', 'OU=TestUsers,DC=resurgam,DC=local')
        }

        It 'throws with the script output when jim-delegate.sh fails' {
            $script:grantDockerExitCode = 1
            $script:grantDockerOutput = @('access denied')

            { Grant-JimAdDelegation -ContainerName 'samba-ad-source' -ContainerDn 'OU=X,DC=resurgam,DC=local' } |
                Should -Throw '*access denied*'
        }
    }

    Context 'a directory config with a container' {
        It 'takes the Samba AD path with the config''s container' {
            $config = Get-DirectoryConfig -DirectoryType SambaAD -Instance Target

            Grant-JimAdDelegation -DirectoryConfig $config -ContainerDn 'OU=TestUsers,DC=gentian,DC=local'

            $script:grantDockerCalls[0] | Should -Be @('exec', 'samba-ad-target', '/usr/local/sbin/jim-delegate.sh', 'OU=TestUsers,DC=gentian,DC=local')
        }
    }

    Context 'a directory config with no container (Active Directory)' {
        BeforeAll {
            $script:adConfig = @{ DirectoryType = 'ActiveDirectory'; ContainerName = $null; VmName = 'dc-source'; Host = 'dc1.resurgam.local' }
        }

        It 'asks the lab host to apply it to the VM, and never touches docker' {
            Mock Invoke-LabControl { 'Delegation applied over OU=TestUsers,DC=resurgam,DC=local' }

            Grant-JimAdDelegation -DirectoryConfig $script:adConfig -ContainerDn 'OU=TestUsers,DC=resurgam,DC=local'

            Should -Invoke Invoke-LabControl -Times 1 -Exactly -ParameterFilter {
                $Script -eq 'Grant-LabDelegation.ps1' -and
                ($Arguments -join '|') -eq '-Name|dc-source|-ContainerDn|OU=TestUsers,DC=resurgam,DC=local'
            }
            $script:grantDockerCalls.Count | Should -Be 0
        }

        It 'throws a message naming the container and the consequence when the lab host refuses' {
            Mock Invoke-LabControl { throw 'exit 1: no such VM' }

            { Grant-JimAdDelegation -DirectoryConfig $script:adConfig -ContainerDn 'OU=Scenario,DC=resurgam,DC=local' } |
                Should -Throw "*could not delegate JIM's access over 'OU=Scenario,DC=resurgam,DC=local'*no such VM*"
        }

        It 'throws when the config has no VmName to address' {
            { Grant-JimAdDelegation -DirectoryConfig @{ DirectoryType = 'ActiveDirectory'; ContainerName = $null } -ContainerDn 'OU=X,DC=y' } |
                Should -Throw '*VmName*'
        }
    }
}

Describe 'Clear-ConnectorFilesVolume' {
    # The reset empties the shared File Connector volume in place, because the directory containers keep it mounted
    # across scenarios; a scenario that starts with the previous scenario's files is not a clean run (#2056).
    BeforeAll {
        function docker { }
        Mock Write-Host {}
    }

    BeforeEach {
        $script:dockerCalls = [System.Collections.Generic.List[string]]::new()
    }

    It 'passes when the volume is empty after the wipe' {
        Mock docker {
            $script:dockerCalls.Add((@($args) -join ' '))
            $global:LASTEXITCODE = 0
            if ($args[0] -eq 'inspect') { return 'jim-worker:latest' }
            return '0'
        }

        { Clear-ConnectorFilesVolume } | Should -Not -Throw
        @($script:dockerCalls | Where-Object { $_ -like 'run *' -and $_ -like '*jim-connector-files-volume:/vol*' }).Count | Should -Be 1
    }

    It 'stops the run, naming the volume, when files are left after the wipe' {
        Mock docker {
            $global:LASTEXITCODE = 0
            if ($args[0] -eq 'inspect') { return 'jim-worker:latest' }
            return '3'
        }

        { Clear-ConnectorFilesVolume } | Should -Throw '*jim-connector-files-volume*3*'
    }

    It 'stops the run, naming the volume, when the wipe cannot run at all' {
        Mock docker {
            if ($args[0] -eq 'inspect') { $global:LASTEXITCODE = 0; return 'jim-worker:latest' }
            $global:LASTEXITCODE = 125
            return 'Unable to find image'
        }

        { Clear-ConnectorFilesVolume } | Should -Throw '*jim-connector-files-volume*'
    }

    It 'wipes the lane''s own volume under -Parallel' {
        $env:JIM_INTEGRATION_LANE = 'OpenLDAP'
        try {
            Mock docker {
                $script:dockerCalls.Add((@($args) -join ' '))
                $global:LASTEXITCODE = 0
                if ($args[0] -eq 'inspect') { return 'jim-worker:latest' }
                return '0'
            }

            Clear-ConnectorFilesVolume
            $lane = Get-IntegrationLane
            @($script:dockerCalls | Where-Object { $_ -like "*$($lane.ConnectorFilesVolume):/vol*" }).Count | Should -Be 1
            $lane.ConnectorFilesVolume | Should -Not -Be 'jim-connector-files-volume'
        }
        finally {
            $env:JIM_INTEGRATION_LANE = $null
        }
    }
}

Describe 'Remove-ConnectorFilesVolume' {
    # The full reset removes the volume outright and wipes it in place only when something still holds it. A
    # volume that does not exist yet (a fresh host) has nothing to wipe, and the image the wipe runs on is not
    # built until later, so trying would stop the run for no reason (#2056).
    BeforeAll {
        function docker { }
        Mock Write-Host {}
    }

    BeforeEach {
        $script:dockerCalls = [System.Collections.Generic.List[string]]::new()
    }

    It 'does nothing when the volume does not exist' {
        Mock docker {
            $script:dockerCalls.Add((@($args) -join ' '))
            $global:LASTEXITCODE = 1
            return 'Error response from daemon: get jim-connector-files-volume: no such volume'
        }

        { Remove-ConnectorFilesVolume } | Should -Not -Throw
        @($script:dockerCalls | Where-Object { $_ -like 'volume rm *' -or $_ -like 'run *' }).Count | Should -Be 0
    }

    It 'removes the volume, without a wipe, when nothing holds it' {
        Mock docker {
            $script:dockerCalls.Add((@($args) -join ' '))
            $global:LASTEXITCODE = 0
        }

        Remove-ConnectorFilesVolume
        @($script:dockerCalls | Where-Object { $_ -eq 'volume rm jim-connector-files-volume' }).Count | Should -Be 1
        @($script:dockerCalls | Where-Object { $_ -like 'run *' }).Count | Should -Be 0
    }

    It 'wipes the volume in place when it cannot be removed' {
        Mock docker {
            $script:dockerCalls.Add((@($args) -join ' '))
            if ($args[0] -eq 'volume' -and $args[1] -eq 'rm') { $global:LASTEXITCODE = 1; return 'volume is in use' }
            $global:LASTEXITCODE = 0
            if ($args[0] -eq 'inspect') { return 'jim-worker:latest' }
            if ($args[0] -eq 'run') { return '0' }
        }

        Remove-ConnectorFilesVolume
        @($script:dockerCalls | Where-Object { $_ -like 'run *' -and $_ -like '*jim-connector-files-volume:/vol*' }).Count | Should -Be 1
    }
}

Describe 'Invoke-ImagePrunePreservingSnapshots' {
    # The prune between scenarios once removed busybox and alpine too, so every scenario pulled them again from Docker
    # Hub, and a 502 there failed Scenario 006 before it tested anything (#3340).
    BeforeAll {
        function docker { }
    }

    BeforeEach {
        $script:dockerCalls = [System.Collections.Generic.List[string]]::new()
        Mock docker {
            $call = @($args | ForEach-Object { $_ }) -join ' '
            $script:dockerCalls.Add($call)
            $global:LASTEXITCODE = 0
            switch -Wildcard ($call) {
                'images --filter label=jim.samba.snapshot-hash -q' { return 'snap1' }
                'images -q busybox:1.37.0' { return 'busy1' }
                'images -q alpine:3.20' { return 'alp1' }
                'images -a -q' { return @('snap1', 'busy1', 'alp1', 'old1', 'old2') }
                'image prune -f' { return 'Total reclaimed space: 1MB' }
            }
        }
    }

    It 'keeps the helper images and the snapshot images, and removes the rest' {
        Invoke-ImagePrunePreservingSnapshots | Out-Null

        $rmi = @($script:dockerCalls | Where-Object { $_ -like 'rmi -f *' })
        $rmi.Count | Should -Be 1
        $rmi[0] | Should -Be 'rmi -f old1 old2'
    }

    It 'names busybox and alpine as the helper images' {
        Get-IntegrationHelperImages | Should -Be @('busybox:1.37.0', 'alpine:3.20')
    }

    It 'keeps the helper images even when no snapshot image exists' {
        Mock docker {
            $call = @($args | ForEach-Object { $_ }) -join ' '
            $script:dockerCalls.Add($call)
            $global:LASTEXITCODE = 0
            switch -Wildcard ($call) {
                'images -q busybox:1.37.0' { return 'busy1' }
                'images -a -q' { return @('busy1', 'old1') }
            }
        }

        Invoke-ImagePrunePreservingSnapshots | Out-Null

        @($script:dockerCalls | Where-Object { $_ -eq 'image prune -af' }).Count | Should -Be 0
        @($script:dockerCalls | Where-Object { $_ -like 'rmi -f *' }) | Should -Be @('rmi -f old1')
    }
}

Describe 'Invoke-DockerRunWithRefusalRetry' {
    # Exit code 125 is Docker failing before the container ran (on 2026-12-19, Docker Hub answered 502 to the pull of a
    # helper image), not the helper's command. One retry rides out a transient refusal (#3340).
    BeforeAll {
        Mock Write-Host {}
        Mock Start-Sleep {}
    }

    BeforeEach {
        $script:attempts = 0
    }

    It 'runs the helper once when it succeeds' {
        $result = Invoke-DockerRunWithRefusalRetry -Description 'test' -Attempt {
            $script:attempts++
            [pscustomobject]@{ ExitCode = 0; Stdout = 'ok'; Stderr = '' }
        }

        $script:attempts | Should -Be 1
        $result.ExitCode | Should -Be 0
        Should -Invoke Start-Sleep -Times 0
    }

    It 'does not retry when the helper''s own command fails' {
        $result = Invoke-DockerRunWithRefusalRetry -Description 'test' -Attempt {
            $script:attempts++
            [pscustomobject]@{ ExitCode = 1; Stdout = ''; Stderr = 'cp: Permission denied' }
        }

        $script:attempts | Should -Be 1
        $result.ExitCode | Should -Be 1
    }

    It 'retries once when Docker refuses, says why, and returns the second result' {
        $result = Invoke-DockerRunWithRefusalRetry -Description 'seeding 4 file(s)' -RetryDelaySeconds 7 -Attempt {
            $script:attempts++
            if ($script:attempts -eq 1) {
                return [pscustomobject]@{ ExitCode = 125; Stdout = ''; Stderr = "docker: Error response from daemon:`n502 Bad Gateway" }
            }
            [pscustomobject]@{ ExitCode = 0; Stdout = 'ok'; Stderr = '' }
        }

        $script:attempts | Should -Be 2
        $result.ExitCode | Should -Be 0
        Should -Invoke Start-Sleep -Times 1 -ParameterFilter { $Seconds -eq 7 }
        Should -Invoke Write-Host -Times 1 -ParameterFilter { "$Object" -like '*seeding 4 file(s)*exit code 125*502 Bad Gateway*' }
    }

    It 'retries only once, returning the second refusal' {
        $result = Invoke-DockerRunWithRefusalRetry -Description 'test' -Attempt {
            $script:attempts++
            [pscustomobject]@{ ExitCode = 125; Stdout = ''; Stderr = 'refused' }
        }

        $script:attempts | Should -Be 2
        $result.ExitCode | Should -Be 125
    }
}

Describe 'Write-FilesToConnectorVolume' {
    # Seeding retries a Docker refusal once, and a failure names the files and carries Docker's reason (#3340).
    BeforeAll {
        Mock Write-Host {}
        Mock Start-Sleep {}
        $script:seedDir = Join-Path ([System.IO.Path]::GetTempPath()) "seed-test-$([guid]::NewGuid())"
        New-Item -ItemType Directory -Path $script:seedDir | Out-Null
        Set-Content -LiteralPath (Join-Path $script:seedDir 'hr-users.csv') -Value 'a,b' -NoNewline
        $script:seedFiles = @(@{ SourceFile = 'hr-users.csv'; DestinationPath = '/connector-files/test-data/hr-users.csv' })
    }

    AfterAll {
        Remove-Item -LiteralPath $script:seedDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    BeforeEach {
        $script:copyAttempts = 0
    }

    It 'seeds the files when Docker refuses the first attempt and accepts the second' {
        Mock Invoke-DockerProcess {
            if ($Arguments -contains '-e') {
                $script:copyAttempts++
                if ($script:copyAttempts -eq 1) {
                    return [pscustomobject]@{ ExitCode = 125; Stdout = ''; Stderr = '502 Bad Gateway' }
                }
                return [pscustomobject]@{ ExitCode = 0; Stdout = ''; Stderr = '' }
            }
            [pscustomobject]@{ ExitCode = 0; Stdout = "/connector-files/test-data/hr-users.csv 3`n"; Stderr = '' }
        }

        { Write-FilesToConnectorVolume -SourceDir $script:seedDir -Files $script:seedFiles } | Should -Not -Throw
        $script:copyAttempts | Should -Be 2
    }

    It 'names the files and gives Docker''s reason when Docker refuses twice' {
        Mock Invoke-DockerProcess {
            [pscustomobject]@{ ExitCode = 125; Stdout = ''; Stderr = 'unexpected status from HEAD request: 502 Bad Gateway' }
        }

        { Write-FilesToConnectorVolume -SourceDir $script:seedDir -Files $script:seedFiles } |
            Should -Throw -ExpectedMessage '*exit code 125*hr-users.csv*Docker failing before the container ran*502 Bad Gateway*'
    }
}

Describe 'Get-UnexpectedComposeResourcesInUse' {
    # `docker compose down -v` reports a network or volume it could not remove as "still in use". The directory
    # containers hold the lane's network and connector files volume by design, so only anything else is worth a
    # warning (#2056).
    It 'returns nothing when only the expected network and volume are still in use' {
        $output = @(
            ' Container jim.web  Removed',
            ' Volume jim-connector-files-volume  Resource is still in use',
            ' Network jim-network  Resource is still in use'
        )

        Get-UnexpectedComposeResourcesInUse -DownOutput $output -ExpectedInUse @('jim-network', 'jim-connector-files-volume') | Should -BeNullOrEmpty
    }

    It 'returns the line for anything else still in use' {
        $output = @(
            ' Network jim-network  Resource is still in use',
            ' Volume jim-keys-volume  Resource is still in use'
        )

        $unexpected = @(Get-UnexpectedComposeResourcesInUse -DownOutput $output -ExpectedInUse @('jim-network', 'jim-connector-files-volume'))

        $unexpected.Count | Should -Be 1
        $unexpected[0] | Should -BeLike '*jim-keys-volume*'
    }

    It 'matches the expected names exactly, so another lane''s resources still count' {
        $output = @(' Volume jim-connector-files-volume  Resource is still in use')

        @(Get-UnexpectedComposeResourcesInUse -DownOutput $output -ExpectedInUse @('jim-network-openldap', 'jim-connector-files-volume-openldap')).Count |
            Should -Be 1
    }

    It 'keeps an in-use line it cannot read a name from' {
        $output = @('Error response from daemon: Resource is still in use')

        @(Get-UnexpectedComposeResourcesInUse -DownOutput $output -ExpectedInUse @('jim-network')).Count | Should -Be 1
    }

    It 'reads error records as well as strings, as 2>&1 output arrives' {
        $output = @([System.Management.Automation.ErrorRecord]::new(
            [System.Exception]::new(' Volume jim-keys-volume  Resource is still in use'), 'compose', 'NotSpecified', $null))

        @(Get-UnexpectedComposeResourcesInUse -DownOutput $output -ExpectedInUse @('jim-network')).Count | Should -Be 1
    }
}

Describe 'Test-TemplateSpansSyncPages' {
    # A run whose users all fit in one synchronisation page never crosses a page boundary, so the code the
    # worker runs between pages (tracker clear, cross-page reference fix-up, re-attaching bulk-created rows)
    # goes unexercised; Scenario 023 passed at Micro and failed at Pre-Release's Medium for exactly that reason.
    It 'returns <Expected> for <Template> at the default page size of 500' -ForEach @(
        @{ Template = 'Nano';   Expected = $false }
        @{ Template = 'Micro';  Expected = $false }
        @{ Template = 'Small';  Expected = $false }
        @{ Template = 'Medium'; Expected = $true }
        @{ Template = 'Large';  Expected = $true }
    ) {
        Test-TemplateSpansSyncPages -Template $Template | Should -Be $Expected
    }

    It 'honours a non-default page size' {
        Test-TemplateSpansSyncPages -Template 'Small' -SyncPageSize 50 | Should -BeTrue
        Test-TemplateSpansSyncPages -Template 'Medium' -SyncPageSize 1000 | Should -BeFalse
    }
}

Describe 'Get-UniquenessProbeWarningPattern' {
    # The line the worker appends to a synchronisation Activity's warning, once per Connected System, when it could
    # not probe that system for values already in use (Unique Value Generation, #242, release 3).
    It 'matches the probe warning line for the named Connected System' {
        $line = "JIM couldn't probe Panoply AD for values already in use. Connecting to it failed: The LDAP server is unavailable. JIM chose 1 value using its own records only."

        $line | Should -Match (Get-UniquenessProbeWarningPattern -ConnectedSystemName 'Panoply AD')
    }

    It 'matches the plural form' {
        $line = "JIM couldn't probe Panoply AD for values already in use. The probe did not return a sAMAccountName value JIM knows is there, so the account JIM connects with may not be able to see the values already in use. JIM chose 12 values using its own records only."

        $line | Should -Match (Get-UniquenessProbeWarningPattern -ConnectedSystemName 'Panoply AD')
    }

    It 'does not match the line for a different Connected System' {
        $line = "JIM couldn't probe Yellowstone OpenLDAP for values already in use. Connecting to it failed: x. JIM chose 1 value using its own records only."

        $line | Should -Not -Match (Get-UniquenessProbeWarningPattern -ConnectedSystemName 'Panoply AD')
    }

    It 'treats the Connected System name literally, not as a regular expression' {
        $pattern = Get-UniquenessProbeWarningPattern -ConnectedSystemName 'Corp.AD (EU)'

        "JIM couldn't probe Corp.AD (EU) for values already in use. Reason. JIM chose 1 value using its own records only." | Should -Match $pattern
        "JIM couldn't probe CorpXAD (EU) for values already in use. Reason. JIM chose 1 value using its own records only." | Should -Not -Match $pattern
    }

    It 'matches any Connected System when no name is given' {
        "JIM couldn't probe Anything At All for values already in use. Reason. JIM chose 3 values using its own records only." |
            Should -Match (Get-UniquenessProbeWarningPattern)
    }

    It 'does not match a count of zero, a missing reason, or surrounding text' {
        $pattern = Get-UniquenessProbeWarningPattern -ConnectedSystemName 'Panoply AD'

        "JIM couldn't probe Panoply AD for values already in use. Reason. JIM chose 0 values using its own records only." | Should -Not -Match $pattern
        "JIM couldn't probe Panoply AD for values already in use. JIM chose 1 value using its own records only." | Should -Not -Match $pattern
        "Prefix. JIM couldn't probe Panoply AD for values already in use. Reason. JIM chose 1 value using its own records only." | Should -Not -Match $pattern
        "JIM couldn't probe Panoply AD for values already in use. Reason. JIM chose 1 value using its own records only. Suffix" | Should -Not -Match $pattern
    }
}

Describe 'Assert-ActivitySuccess -AllowedWarningMessagePattern' {
    BeforeAll {
        # Stand-ins for the JIM module's cmdlets, so they can be mocked without importing the module.
        function Get-JIMActivity { param([string]$Id, [switch]$ExecutionItems) }
        function Get-JIMActivityStats { param([string]$ActivityId) }

        $script:probeLine = "JIM couldn't probe Panoply AD for values already in use. Connecting to it failed: x. JIM chose 1 value using its own records only."
        $script:probePattern = Get-UniquenessProbeWarningPattern -ConnectedSystemName 'Panoply AD'
    }

    BeforeEach {
        $script:activityStatus = 'CompleteWithWarning'
        $script:activityWarning = $script:probeLine
        $script:executionItems = @()
        Mock Get-JIMActivity -ParameterFilter { -not $ExecutionItems } {
            [PSCustomObject]@{ id = $Id; status = $script:activityStatus; warningMessage = $script:activityWarning; errorMessage = $null; message = $null }
        }
        Mock Get-JIMActivity -ParameterFilter { $ExecutionItems } { $script:executionItems }
        Mock Write-Host {}
    }

    It 'passes a Complete Activity' {
        $script:activityStatus = 'Complete'
        $script:activityWarning = $null

        { Assert-ActivitySuccess -ActivityId 'a1' -Name 'HR sync' -AllowedWarningMessagePattern $script:probePattern } | Should -Not -Throw
    }

    It 'passes CompleteWithWarning when every warning line matches and no item carries an error' {
        $script:activityWarning = "$($script:probeLine)`n`n$($script:probeLine)`r`n"
        $script:executionItems = @([PSCustomObject]@{ errorType = 'NotSet' }, [PSCustomObject]@{ errorType = $null })

        { Assert-ActivitySuccess -ActivityId 'a1' -Name 'HR sync' -AllowedWarningMessagePattern $script:probePattern } | Should -Not -Throw
    }

    It 'throws, naming the line, when a warning line does not match' {
        $script:activityWarning = "$($script:probeLine)`nSomething else went wrong."

        { Assert-ActivitySuccess -ActivityId 'a1' -Name 'HR sync' -AllowedWarningMessagePattern $script:probePattern } |
            Should -Throw '*Something else went wrong.*'
    }

    It 'throws when an execution item carries an error, even though every warning line matches' {
        $script:executionItems = @([PSCustomObject]@{ errorType = 'GeneratedValueExhausted'; errorMessage = 'exhausted' })

        { Assert-ActivitySuccess -ActivityId 'a1' -Name 'HR sync' -AllowedWarningMessagePattern $script:probePattern } |
            Should -Throw '*GeneratedValueExhausted*'
    }

    It 'throws when the Activity warned but carries no warning message to check' {
        $script:activityWarning = '   '

        { Assert-ActivitySuccess -ActivityId 'a1' -Name 'HR sync' -AllowedWarningMessagePattern $script:probePattern } |
            Should -Throw '*no warning message*'
    }

    It 'still refuses CompleteWithWarning when no pattern is given' {
        { Assert-ActivitySuccess -ActivityId 'a1' -Name 'HR sync' } | Should -Throw '*did not complete successfully*'
    }

    It 'still refuses a failed Activity' {
        $script:activityStatus = 'FailedWithError'

        { Assert-ActivitySuccess -ActivityId 'a1' -Name 'HR sync' -AllowedWarningMessagePattern $script:probePattern } |
            Should -Throw '*did not complete successfully*'
    }
}

Describe 'Assert-ActivitySuccess with a Worker memory warning' {
    # The Worker's memory guard warns on an Activity when the host is short of memory while it runs. That says
    # nothing about whether the run was right, and at the Scale templates a host sits close enough to the line that
    # a gigabyte of unrelated activity decides it, so the harness reports the warning rather than failing on it.
    BeforeAll {
        function Get-JIMActivity { param([string]$Id, [switch]$ExecutionItems) }
        function Get-JIMActivityStats { param([string]$ActivityId) }

        $script:memoryLine = 'Memory was low while this ran: 55 GB of 64 GB in use, 35 GB of it by the Worker. At 92% the Worker stops its running work rather than be stopped part-way through; give JIM more memory, or run less at once.'
        $script:probeLine = "JIM couldn't probe Panoply AD for values already in use. Connecting to it failed: x. JIM chose 1 value using its own records only."
    }

    BeforeEach {
        $script:activityWarning = $script:memoryLine
        $script:objectErrors = 0
        $script:warningsPath = Join-Path $TestDrive "memory-warnings-$([guid]::NewGuid().ToString('N')).log"
        $env:JIM_MEMORY_WARNINGS_PATH = $script:warningsPath
        Mock Get-JIMActivity -ParameterFilter { -not $ExecutionItems } {
            [PSCustomObject]@{ id = $Id; status = 'CompleteWithWarning'; warningMessage = $script:activityWarning; errorMessage = $null; message = $null }
        }
        Mock Get-JIMActivity -ParameterFilter { $ExecutionItems } { @() }
        Mock Get-JIMActivityStats { [PSCustomObject]@{ totalObjectErrors = $script:objectErrors } }
        Mock Write-Host {}
    }

    AfterEach {
        Remove-Item Env:JIM_MEMORY_WARNINGS_PATH -ErrorAction SilentlyContinue
    }

    It 'passes when the memory warning is the only warning and no object failed, and records it for the summary' {
        { Assert-ActivitySuccess -ActivityId 'a1' -Name 'Target Export' } | Should -Not -Throw

        $recorded = Get-Content -Path $script:warningsPath -Raw
        $recorded | Should -Match 'Target Export'
        $recorded | Should -Match '55 GB of 64 GB'
    }

    It 'still throws when another warning sits beside the memory warning' {
        $script:activityWarning = "$($script:memoryLine)`n`nSomething else went wrong."

        { Assert-ActivitySuccess -ActivityId 'a1' -Name 'Target Export' } | Should -Throw '*did not complete successfully*'
    }

    It 'still throws when an object failed beside the memory warning' {
        $script:objectErrors = 3

        { Assert-ActivitySuccess -ActivityId 'a1' -Name 'Target Export' } | Should -Throw '*did not complete successfully*'
    }

    It 'checks only the remaining lines against an allowed warning pattern' {
        $script:activityWarning = "$($script:probeLine)`n`n$($script:memoryLine)"
        $pattern = Get-UniquenessProbeWarningPattern -ConnectedSystemName 'Panoply AD'

        { Assert-ActivitySuccess -ActivityId 'a1' -Name 'HR sync' -AllowedWarningMessagePattern $pattern } | Should -Not -Throw
    }

    It 'passes without a summary file when the runner has not asked for one' {
        Remove-Item Env:JIM_MEMORY_WARNINGS_PATH

        { Assert-ActivitySuccess -ActivityId 'a1' -Name 'Target Export' } | Should -Not -Throw
        Test-Path $script:warningsPath | Should -BeFalse
    }
}

Describe 'Expected error declarations' {
    # A scenario step that provokes an Error line on purpose (a target refusing a value, an export JIM parks for a
    # decision) declares it, by pattern, for the duration of the step; the live error watcher and the end-of-run log
    # scan then ignore that line and only that line (Unique Value Generation, #242, release 4).
    BeforeEach {
        $script:declarationsPath = Join-Path $TestDrive "expected-errors-$([guid]::NewGuid().ToString('N')).jsonl"
    }

    Context 'Add-JimExpectedError, Complete-JimExpectedError and Get-JimExpectedErrors' {
        It 'records an open declaration for the step' {
            $before = (Get-Date).ToUniversalTime()

            Add-JimExpectedError -Step 'NeedsDecision' -Pattern 'GeneratedValueCollisionUnresolved' -Path $script:declarationsPath | Out-Null
            $declarations = @(Get-JimExpectedErrors -Path $script:declarationsPath)

            $declarations.Count | Should -Be 1
            $declarations[0].Step | Should -Be 'NeedsDecision'
            $declarations[0].Pattern | Should -Be 'GeneratedValueCollisionUnresolved'
            $declarations[0].From | Should -BeLessOrEqual $before
            $declarations[0].Until | Should -BeNullOrEmpty
        }

        It 'closes only the named step''s declarations, with a grace period' {
            Add-JimExpectedError -Step 'One' -Pattern 'a' -Path $script:declarationsPath | Out-Null
            Add-JimExpectedError -Step 'Two' -Pattern 'b' -Path $script:declarationsPath | Out-Null
            $closedAt = (Get-Date).ToUniversalTime()

            Complete-JimExpectedError -Step 'One' -Path $script:declarationsPath -GraceSeconds 5
            $declarations = @(Get-JimExpectedErrors -Path $script:declarationsPath)

            ($declarations | Where-Object Step -eq 'One').Until | Should -BeGreaterOrEqual $closedAt.AddSeconds(4)
            ($declarations | Where-Object Step -eq 'Two').Until | Should -BeNullOrEmpty
        }

        It 'refuses a pattern that is not a valid regular expression' {
            { Add-JimExpectedError -Step 'Bad' -Pattern '(unclosed' -Path $script:declarationsPath } | Should -Throw '*regular expression*'
        }

        It 'refuses an empty pattern, which would excuse every error line' {
            { Add-JimExpectedError -Step 'Bad' -Pattern '' -Path $script:declarationsPath } | Should -Throw
        }

        It 'reads the path from JIM_EXPECTED_ERRORS_PATH when none is given' {
            $env:JIM_EXPECTED_ERRORS_PATH = $script:declarationsPath
            try {
                Add-JimExpectedError -Step 'FromEnvironment' -Pattern 'x' | Out-Null
                @(Get-JimExpectedErrors).Count | Should -Be 1
            }
            finally {
                Remove-Item Env:JIM_EXPECTED_ERRORS_PATH -ErrorAction SilentlyContinue
            }
        }

        It 'refuses to declare when there is nowhere to record it, rather than silently not excusing the line' {
            Remove-Item Env:JIM_EXPECTED_ERRORS_PATH -ErrorAction SilentlyContinue
            { Add-JimExpectedError -Step 'Nowhere' -Pattern 'x' } | Should -Throw '*JIM_EXPECTED_ERRORS_PATH*'
        }

        It 'returns nothing when no declaration file exists' {
            @(Get-JimExpectedErrors -Path (Join-Path $TestDrive 'missing.jsonl')).Count | Should -Be 0
        }
    }

    Context 'Test-JimExpectedErrorLine' {
        BeforeAll {
            $script:t0 = [datetime]::new(2026, 10, 6, 12, 0, 0, [DateTimeKind]::Utc)
            $script:closed = [PSCustomObject]@{ Step = 'Closed'; Pattern = 'GeneratedValueCollisionUnresolved'; From = $script:t0; Until = $script:t0.AddMinutes(1) }
            $script:open = [PSCustomObject]@{ Step = 'Open'; Pattern = 'value already in use'; From = $script:t0.AddMinutes(5); Until = $null }
            $script:line = '[12:00:30 ERR] Export of Joe Bloggs parked: GeneratedValueCollisionUnresolved'
        }

        It 'excuses a matching line inside the step''s window' {
            Test-JimExpectedErrorLine -Line $script:line -Timestamp $script:t0.AddSeconds(30) -Declarations @($script:closed) | Should -BeTrue
        }

        It 'does not excuse the same line before or after the window' {
            Test-JimExpectedErrorLine -Line $script:line -Timestamp $script:t0.AddSeconds(-30) -Declarations @($script:closed) | Should -BeFalse
            Test-JimExpectedErrorLine -Line $script:line -Timestamp $script:t0.AddMinutes(2) -Declarations @($script:closed) | Should -BeFalse
        }

        It 'does not excuse a line no declaration matches' {
            Test-JimExpectedErrorLine -Line '[12:00:30 ERR] Unhandled exception' -Timestamp $script:t0.AddSeconds(30) -Declarations @($script:closed) | Should -BeFalse
        }

        It 'keeps an open window open' {
            Test-JimExpectedErrorLine -Line '[ERR] the value already in use' -Timestamp $script:t0.AddHours(3) -Declarations @($script:closed, $script:open) | Should -BeTrue
        }

        It 'excuses nothing with no declarations' {
            Test-JimExpectedErrorLine -Line $script:line -Timestamp $script:t0 -Declarations @() | Should -BeFalse
        }

        It 'treats a line with no timestamp as outside every window' {
            Test-JimExpectedErrorLine -Line $script:line -Timestamp $null -Declarations @($script:closed, $script:open) | Should -BeFalse
        }
    }

    Context 'Split-DockerLogTimestamp' {
        It 'separates the RFC 3339 timestamp docker logs --timestamps prefixes' {
            $parsed = Split-DockerLogTimestamp -Line '2026-10-06T12:00:30.123456789Z [12:00:30 ERR] boom'

            $parsed.Timestamp | Should -Be ([datetime]::new(2026, 10, 6, 12, 0, 30, [DateTimeKind]::Utc).AddTicks(1234567))
            $parsed.Timestamp.Kind | Should -Be ([DateTimeKind]::Utc)
            $parsed.Text | Should -Be '[12:00:30 ERR] boom'
        }

        It 'returns the line unchanged with no timestamp when there is none' {
            $parsed = Split-DockerLogTimestamp -Line '[12:00:30 ERR] boom'

            $parsed.Timestamp | Should -BeNullOrEmpty
            $parsed.Text | Should -Be '[12:00:30 ERR] boom'
        }
    }

    Context 'Assert-NoWorkerErrors' {
        BeforeEach {
            Mock Write-Host {}
            $script:now = (Get-Date).ToUniversalTime()
            $stamp = $script:now.ToString('yyyy-MM-ddTHH:mm:ss.fffffffZ')
            $script:logLines = @(
                "$stamp [12:00:30 INF] fine",
                "$stamp [12:00:30 ERR] Export parked: GeneratedValueCollisionUnresolved for Joe Bloggs"
            )
            Mock docker { $script:logLines }
        }

        It 'fails on an undeclared Error line' {
            { Assert-NoWorkerErrors -Since $script:now.AddMinutes(-1) -Containers 'jim.worker' -ExpectedErrorsPath $script:declarationsPath } |
                Should -Throw '*1 Error/Fatal*'
        }

        It 'passes when the line is declared for a step covering it' {
            Add-JimExpectedError -Step 'NeedsDecision' -Pattern 'GeneratedValueCollisionUnresolved' -Path $script:declarationsPath | Out-Null

            { Assert-NoWorkerErrors -Since $script:now.AddMinutes(-1) -Containers 'jim.worker' -ExpectedErrorsPath $script:declarationsPath } |
                Should -Not -Throw
        }

        It 'still fails when the declaration''s step closed before the line was logged' {
            [System.IO.File]::WriteAllText($script:declarationsPath, (@{
                Step = 'Earlier'; Pattern = 'GeneratedValueCollisionUnresolved'
                From = $script:now.AddMinutes(-10).ToString('o'); Until = $script:now.AddMinutes(-5).ToString('o')
            } | ConvertTo-Json -Compress) + "`n")

            { Assert-NoWorkerErrors -Since $script:now.AddMinutes(-20) -Containers 'jim.worker' -ExpectedErrorsPath $script:declarationsPath } |
                Should -Throw '*1 Error/Fatal*'
        }

        It 'asks docker for timestamped lines' {
            Add-JimExpectedError -Step 'NeedsDecision' -Pattern 'GeneratedValueCollisionUnresolved' -Path $script:declarationsPath | Out-Null

            Assert-NoWorkerErrors -Since $script:now.AddMinutes(-1) -Containers 'jim.worker' -ExpectedErrorsPath $script:declarationsPath

            Should -Invoke docker -ParameterFilter { $args -contains '--timestamps' }
        }
    }

    Context 'Assert-JimServicesNotRestarted' {
        BeforeEach {
            Mock Write-Host {}
            $script:since = [datetime]::new(2026, 10, 25, 2, 0, 0, [DateTimeKind]::Utc)
            $script:oomLine = '[Sun Oct 25 02:45:37 2026] Out of memory: Killed process 2180341 (dotnet) total-vm:320971320kB, anon-rss:45479208kB, file-rss:8kB'
        }

        It 'passes when every service started before the scenario did' {
            Mock docker { '2026-10-24T22:00:00.000000000Z|0' }

            { Assert-JimServicesNotRestarted -Since $script:since -Containers 'jim.worker' -KernelLog { @() } } | Should -Not -Throw
        }

        It 'fails naming the service that restarted during the scenario' {
            Mock docker { '2026-10-25T02:45:42.472854661Z|1' }

            { Assert-JimServicesNotRestarted -Since $script:since -Containers 'jim.worker' -KernelLog { @() } } |
                Should -Throw '*jim.worker restarted during the scenario*'
        }

        It 'quotes the kernel''s out-of-memory record when it killed a JIM process' {
            Mock docker { '2026-10-25T02:45:42.472854661Z|1' }

            { Assert-JimServicesNotRestarted -Since $script:since -Containers 'jim.worker' -KernelLog { @('[Sun Oct 25 02:00:01 2026] usb 1-1: new device', $script:oomLine) } } |
                Should -Throw '*killed by the kernel for lack of memory*Killed process 2180341 (dotnet)*'
        }

        It 'quotes the kernel''s segmentation fault record when a .NET thread crashed' {
            # #3339: the Worker died in libgssapi_krb5 on a thread-pool thread, and the kernel logged the thread's name.
            Mock docker { '2026-12-20T05:43:34.812000000Z|1' }
            $segfault = '[Sun Dec 20 05:43:32 2026] .NET TP Worker[2523981]: segfault at 0 ip 00007ef3f42b0a24 sp 00007ef3bd5fd518 error 4 in libgssapi_krb5.so.2.2[14a24,7ef3f42a8000+3d000]'

            { Assert-JimServicesNotRestarted -Since $script:since -Containers 'jim.worker' -KernelLog { @('[Sun Dec 20 01:00:00 2026] usb 1-1: new device', $segfault) } } |
                Should -Throw '*a JIM process crashed*segfault at 0*libgssapi_krb5.so.2.2*'
        }

        It 'says when the kernel log holds neither record' {
            Mock docker { '2026-10-25T02:45:42.472854661Z|1' }

            { Assert-JimServicesNotRestarted -Since $script:since -Containers 'jim.worker' -KernelLog { @() } } |
                Should -Throw '*holds no out-of-memory kill or segmentation fault*'
        }
    }

    Context 'Start-JimErrorWatcher' {
        BeforeAll {
            # A stand-in docker, so the watcher's background jobs (separate processes, out of Mock's reach) read known
            # lines: one declared, one not. Passed by path through -DockerCommand. Written with LF line endings
            # whatever this file's checkout uses: .ps1 files check out as CRLF (.gitattributes), and a "#!/bin/sh`r"
            # first line names an interpreter that does not exist, so the script fails with "No such file or directory".
            $script:fakeBin = Join-Path $TestDrive 'fakebin'
            New-Item -ItemType Directory -Path $script:fakeBin -Force | Out-Null
            $fakeDocker = Join-Path $script:fakeBin 'docker'
            $stamp = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ss.fffffffZ')
            @"
#!/bin/sh
echo "$stamp [12:00:30 ERR] Export parked: GeneratedValueCollisionUnresolved for Joe Bloggs"
echo "$stamp [12:00:31 ERR] Unhandled exception in the export run"
"@ -replace "`r", '' | Set-Content -Path $fakeDocker -NoNewline
            chmod +x $fakeDocker
            $script:originalPath = $env:PATH
        }

        AfterAll {
            $env:PATH = $script:originalPath
        }

        It 'writes only the undeclared line to the sentinel' -Skip:($IsWindows) {
            $env:JIM_EXPECTED_ERRORS_PATH = $script:declarationsPath
            try {
                Add-JimExpectedError -Step 'NeedsDecision' -Pattern 'GeneratedValueCollisionUnresolved' | Out-Null
                $sentinel = Join-Path $TestDrive 'sentinel.log'

                $handle = Start-JimErrorWatcher -SentinelPath $sentinel -Since (Get-Date).AddMinutes(-1) -Containers 'jim.worker' `
                    -DockerCommand (Join-Path $script:fakeBin 'docker')
                $handle.Jobs | Wait-Job -Timeout 30 | Out-Null
                $jobOutput = @($handle.Jobs | Receive-Job -Keep 2>&1 | ForEach-Object { [string]$_ })
                $lines = @(Stop-JimErrorWatcher -Handle $handle)

                $lines.Count | Should -Be 1 -Because "the watcher job reported: $($jobOutput -join ' | ')"
                $lines[0] | Should -Match 'Unhandled exception'
            }
            finally {
                Remove-Item Env:JIM_EXPECTED_ERRORS_PATH -ErrorAction SilentlyContinue
            }
        }
    }
}

Describe 'ConvertTo-ScheduleStepTime' {
    # The schedule execution API's step times reach the harness as DateTime values, because PowerShell's JSON
    # reader converts ISO 8601 strings; Scenario 006 then parsed them again. On a runner outside the US that
    # threw "String '10/16/2026 16:57:20' was not recognized as a valid DateTime" (the Active Directory lab, 2026-10-16).
    BeforeEach {
        $script:originalCulture = [System.Globalization.CultureInfo]::CurrentCulture
        [System.Globalization.CultureInfo]::CurrentCulture = [System.Globalization.CultureInfo]::GetCultureInfo('en-GB')
    }
    AfterEach {
        [System.Globalization.CultureInfo]::CurrentCulture = $script:originalCulture
    }

    It 'returns a DateTime it is given unchanged, whatever the current culture' {
        $value = [datetime]::new(2026, 10, 16, 16, 57, 20, [System.DateTimeKind]::Utc)

        ConvertTo-ScheduleStepTime -Value $value | Should -Be $value
    }

    It 'reads an ISO 8601 string as UTC, whatever the current culture' {
        $result = ConvertTo-ScheduleStepTime -Value '2026-10-16T16:57:20.123Z'

        $result | Should -Be ([datetime]::new(2026, 10, 16, 16, 57, 20, 123, [System.DateTimeKind]::Utc))
        $result.Kind | Should -Be ([System.DateTimeKind]::Utc)
    }
}

Describe 'Limit-ActiveDirectorySamAccountName' {
    # New-TestUser's names are first.last plus the index; 18 of Scenario 008's first 1,000 run past Active
    # Directory's 20 characters, which it refuses (00000523, 2026-10-16).
    It 'leaves a name of 20 characters or fewer alone' {
        Limit-ActiveDirectorySamAccountName -SamAccountName 'hannah.jenkins109' -Index 109 | Should -Be 'hannah.jenkins109'
    }

    It 'shortens a longer name to 20 characters and keeps the index that makes it unique' {
        $result = Limit-ActiveDirectorySamAccountName -SamAccountName 'penelope.fitzgerald137' -Index 137

        $result | Should -Be 'penelope.fitzgera137'
        $result.Length | Should -Be 20
    }
}

Describe 'Limit-HrFeedAccountNames' {
    # Scenario 034 composes Setup-Scenario-001.ps1, which flows the HR feed's samAccountName to sAMAccountName as it
    # is; at Medium 18 people's names run past Active Directory's 20 characters, which it refuses (00000523).
    BeforeEach {
        $script:feed = Join-Path ([System.IO.Path]::GetTempPath()) "hr-users-$([guid]::NewGuid()).csv"
        @(
            [pscustomobject]@{ employeeId = 'E1'; samAccountName = 'hannah.jenkins109'; userPrincipalName = 'hannah.jenkins109@panoply.local' }
            [pscustomobject]@{ employeeId = 'E2'; samAccountName = 'penelope.fitzgerald137'; userPrincipalName = 'penelope.fitzgerald137@panoply.local' }
        ) | Export-Csv -Path $script:feed -NoTypeInformation -Encoding UTF8
    }

    AfterEach {
        Remove-Item -LiteralPath $script:feed -Force -ErrorAction SilentlyContinue
    }

    It 'shortens a name past 20 characters, keeping its index, and leaves the rest alone' {
        Limit-HrFeedAccountNames -Path $script:feed | Out-Null

        $rows = @(Import-Csv $script:feed)
        $rows[0].samAccountName | Should -Be 'hannah.jenkins109'
        $rows[1].samAccountName | Should -Be 'penelope.fitzgera137'
    }

    It 'keeps the User Principal Name in step with the shortened name' {
        Limit-HrFeedAccountNames -Path $script:feed | Out-Null

        (@(Import-Csv $script:feed))[1].userPrincipalName | Should -Be 'penelope.fitzgera137@panoply.local'
    }

    It 'says how many names it shortened' {
        Limit-HrFeedAccountNames -Path $script:feed | Should -Be 1
    }

    It 'refuses a long name with no index, rather than cutting it into a possible duplicate' {
        @([pscustomobject]@{ employeeId = 'E3'; samAccountName = 'penelope.fitzgerald.smith'; userPrincipalName = '' }) |
            Export-Csv -Path $script:feed -NoTypeInformation -Encoding UTF8

        { Limit-HrFeedAccountNames -Path $script:feed } | Should -Throw '*penelope.fitzgerald.smith*'
    }
}

Describe 'Display Name from first and last names' {
    BeforeAll {
        # Stand-ins for the JIM module's cmdlets, so they can be mocked without importing it.
        # Their parameters exist only for the mocks' parameter filters to bind to.
        if (-not (Get-Command Get-JIMSyncRuleMapping -ErrorAction SilentlyContinue)) {
            function script:Get-JIMSyncRuleMapping {
                [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', '')]
                param($SyncRuleId)
            }
        }
        if (-not (Get-Command New-JIMSyncRuleMapping -ErrorAction SilentlyContinue)) {
            function script:New-JIMSyncRuleMapping {
                [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', '')]
                param($SyncRuleId, $TargetMetaverseAttributeId, $Expression, $MissingInputBehaviour)
            }
        }
    }

    Context 'Get-DisplayNameExpression' {
        It 'joins the two Connected System attributes with a space' {
            Get-DisplayNameExpression -FirstNameAttribute 'firstName' -LastNameAttribute 'lastName' |
                Should -Be 'cs["firstName"] + " " + cs["lastName"]'
        }
    }

    Context 'Add-DisplayNameExpressionMapping' {
        It 'creates the expression mapping, failing the mapping when a name is missing' {
            Mock Get-JIMSyncRuleMapping { @() }
            Mock New-JIMSyncRuleMapping { @{ id = 9 } }

            Add-DisplayNameExpressionMapping -SyncRuleId 3 -DisplayNameAttributeId 7 -FirstNameAttribute 'givenName' -LastNameAttribute 'sn'

            Should -Invoke New-JIMSyncRuleMapping -Times 1 -Exactly -ParameterFilter {
                $SyncRuleId -eq 3 -and $TargetMetaverseAttributeId -eq 7 -and
                $Expression -eq 'cs["givenName"] + " " + cs["sn"]' -and $MissingInputBehaviour -eq 'FailMapping'
            }
        }

        It 'leaves a rule that already flows into Display Name alone' {
            Mock Get-JIMSyncRuleMapping { @(@{ id = 4; targetMetaverseAttributeId = 7 }) }
            Mock New-JIMSyncRuleMapping { }

            Add-DisplayNameExpressionMapping -SyncRuleId 3 -DisplayNameAttributeId 7 -FirstNameAttribute 'firstName' -LastNameAttribute 'lastName'

            Should -Invoke New-JIMSyncRuleMapping -Times 0
        }
    }

    Context 'Split-TestDisplayName' {
        It 'puts everything before the last space in the first name, so the two rejoin to the display name' -ForEach @(
            @{ DisplayName = 'Test WLCD Recall'; First = 'Test WLCD'; Last = 'Recall' }
            @{ DisplayName = 'Test Projection'; First = 'Test'; Last = 'Projection' }
        ) {
            $parts = Split-TestDisplayName -DisplayName $DisplayName

            $parts.FirstName | Should -Be $First
            $parts.LastName | Should -Be $Last
            "$($parts.FirstName) $($parts.LastName)" | Should -Be $DisplayName
        }

        It 'refuses a display name with no space, which no first and last name can produce' {
            { Split-TestDisplayName -DisplayName 'Mononym' } | Should -Throw
        }
    }

    Context 'Set-TestUserDisplayName' {
        It 'gives a New-TestUser user the display name and the first and last names that rebuild it' {
            $user = New-TestUser -Index 3

            Set-TestUserDisplayName -User $user -DisplayName 'Test Join Conflict One'

            $user.DisplayName | Should -Be 'Test Join Conflict One'
            $user.FirstName | Should -Be 'Test Join Conflict'
            $user.LastName | Should -Be 'One'
        }
    }
}

Describe 'Remove-ContainerWithMissingNetwork' {
    # Scenario 016's database containers are kept between runs, but jim-network is not: the stack's teardown removes
    # it once nothing running is attached, and the next run creates it again under a new id. Docker then refused to
    # start the kept containers: "failed to set up container networking: network a6ed... not found" (AD lab, 2026-10-16).
    BeforeAll {
        function docker { }
    }

    BeforeEach {
        $script:dockerCalls = [System.Collections.Generic.List[string]]::new()
        $script:containerNetworks = @{ 'sqlserver-hris-a' = 'live0001'; 'oracle-hris-b' = 'gone0002' }
        $script:liveNetworks = @('live0001')
        Mock docker {
            $joined = @($args) -join ' '
            $script:dockerCalls.Add($joined)
            $global:LASTEXITCODE = 0
            if ($joined -like 'inspect *') {
                $name = @($args)[-1]
                if (-not $script:containerNetworks.ContainsKey($name)) { $global:LASTEXITCODE = 1; return "Error: No such object: $name" }
                return "$($script:containerNetworks[$name]) "
            }
            if ($joined -like 'network inspect *') {
                if ($script:liveNetworks -notcontains @($args)[-1]) { $global:LASTEXITCODE = 1; return 'Error: No such network' }
                return '[]'
            }
        }
    }

    It 'removes a container whose network no longer exists, and returns its name' {
        $removed = Remove-ContainerWithMissingNetwork -ContainerName 'oracle-hris-b'

        $removed | Should -Be @('oracle-hris-b')
        $script:dockerCalls | Should -Contain 'rm -f oracle-hris-b'
    }

    It 'keeps a container whose network exists' {
        $removed = Remove-ContainerWithMissingNetwork -ContainerName 'sqlserver-hris-a'

        $removed | Should -BeNullOrEmpty
        @($script:dockerCalls | Where-Object { $_ -like 'rm *' }) | Should -BeNullOrEmpty
    }

    It 'leaves a container that does not exist yet to Compose' {
        $removed = Remove-ContainerWithMissingNetwork -ContainerName 'not-created'

        $removed | Should -BeNullOrEmpty
        @($script:dockerCalls | Where-Object { $_ -like 'rm *' }) | Should -BeNullOrEmpty
    }

    It 'never removes the container''s volumes, which hold the databases' {
        Remove-ContainerWithMissingNetwork -ContainerName 'oracle-hris-b' | Out-Null

        @($script:dockerCalls | Where-Object { $_ -like 'rm *' }) | Should -Be @('rm -f oracle-hris-b')
    }

    It 'checks each container of several' {
        $removed = Remove-ContainerWithMissingNetwork -ContainerName 'sqlserver-hris-a', 'oracle-hris-b'

        $removed | Should -Be @('oracle-hris-b')
    }
}

Describe 'Scenario 016 database logins' {
    It 'logs the Oracle seeder in through the container''s operating-system authentication, with no password' {
        $config = Get-DatabaseConfig -Provider Oracle

        $config.SqlCommand | Should -Be @('sqlplus', '-s', '/ as sysdba')
        ($config.SqlCommand -join ' ') | Should -Not -Match ([regex]::Escape($config.Password))
    }

    It 'switches an Oracle script to the pluggable database before anything else runs' {
        $config = Get-DatabaseConfig -Provider Oracle

        $script = ConvertTo-ContainerSqlScript -Config $config -ScriptText "SELECT 1 FROM DUAL;`nEXIT`n"

        # Feedback goes off before the switch, or its "Session altered." would land in every probe's output.
        $lines = $script -split "`n"
        $lines[1] | Should -Be 'SET FEEDBACK OFF'
        $lines[2] | Should -Be 'ALTER SESSION SET CONTAINER = FREEPDB1;'
        $script | Should -Match ([regex]::Escape("SELECT 1 FROM DUAL;`nEXIT`n") + '$')
    }

    It 'stops an Oracle script at once if the switch to the pluggable database fails' {
        $config = Get-DatabaseConfig -Provider Oracle

        $script = ConvertTo-ContainerSqlScript -Config $config -ScriptText "SELECT 1 FROM DUAL;"

        $switchAt = $script.IndexOf('ALTER SESSION SET CONTAINER')
        $script.IndexOf('WHENEVER SQLERROR EXIT FAILURE') | Should -BeGreaterOrEqual 0
        $script.IndexOf('WHENEVER SQLERROR EXIT FAILURE') | Should -BeLessThan $switchAt
    }

    It 'has psql stop, and fail, at the first statement PostgreSQL refuses' {
        $config = Get-DatabaseConfig -Provider Postgres

        $config.SqlCommand | Should -Contain 'ON_ERROR_STOP=1'
    }

    It 'leaves a SQL Server script as it is' {
        $config = Get-DatabaseConfig -Provider SqlServer

        ConvertTo-ContainerSqlScript -Config $config -ScriptText "SELECT 1;" | Should -Be "SELECT 1;"
    }
}

Describe 'Partition Delta Import watermark reads' {
    # Scenario 009 reads where each partition's next Delta Import starts, from the Connected System and from an
    # import's Activity, before and after nearly every run it makes; these helpers are the one place that reads them.
    BeforeAll {
        # Stand-ins for the JIM module's cmdlets, so they can be mocked without importing the module.
        function Get-JIMConnectedSystemPartition { param([int]$ConnectedSystemId) }
    }

    Context 'Get-PartitionDeltaImportWatermark' {
        It 'maps each partition to the watermark JIM holds for it, and to $null where it holds none' {
            Mock Get-JIMConnectedSystemPartition {
                @(
                    [PSCustomObject]@{ id = 3; name = 'dc=yellowstone,dc=local'; deltaImportWatermark = [PSCustomObject]@{ value = '{"Kind":"Accesslog"}'; recordedAt = '2026-11-03T20:54:20Z' } },
                    [PSCustomObject]@{ id = 4; name = 'dc=glitterband,dc=local'; deltaImportWatermark = $null }
                )
            }

            $watermarks = Get-PartitionDeltaImportWatermark -ConnectedSystemId 7

            $watermarks.Keys.Count | Should -Be 2
            $watermarks[3] | Should -Be '{"Kind":"Accesslog"}'
            $watermarks.ContainsKey(4) | Should -BeTrue
            $watermarks[4] | Should -BeNullOrEmpty
            Should -Invoke Get-JIMConnectedSystemPartition -Times 1 -ParameterFilter { $ConnectedSystemId -eq 7 }
        }

        It 'reads a partition the API returned without the watermark property as having none' {
            Mock Get-JIMConnectedSystemPartition { [PSCustomObject]@{ id = 5; name = 'dc=archive,dc=local' } }

            $watermarks = Get-PartitionDeltaImportWatermark -ConnectedSystemId 7

            $watermarks.ContainsKey(5) | Should -BeTrue
            $watermarks[5] | Should -BeNullOrEmpty
        }
    }

    Context 'Get-ActivityPartitionWatermark' {
        It 'maps each partition the Activity names to the value it recorded, keeping a cleared one as $null' {
            $activity = [PSCustomObject]@{
                importPartitionWatermarksFrom = @(
                    [PSCustomObject]@{ partitionId = 3; partitionName = 'dc=yellowstone,dc=local'; value = 'Y1' },
                    [PSCustomObject]@{ partitionId = 4; partitionName = 'dc=glitterband,dc=local'; value = $null }
                )
                importPartitionWatermarksTo = @([PSCustomObject]@{ partitionId = 3; partitionName = 'dc=yellowstone,dc=local'; value = 'Y2' })
            }

            $from = Get-ActivityPartitionWatermark -Activity $activity -Direction From
            $to = Get-ActivityPartitionWatermark -Activity $activity -Direction To

            $from.Keys.Count | Should -Be 2
            $from[3] | Should -Be 'Y1'
            $from.ContainsKey(4) | Should -BeTrue
            $from[4] | Should -BeNullOrEmpty
            $to.Keys.Count | Should -Be 1
            $to[3] | Should -Be 'Y2'
        }

        It 'returns $null when the Activity recorded no partition watermark, and for one that carries no such field' {
            $recordedNothing = [PSCustomObject]@{ importPartitionWatermarksFrom = @([PSCustomObject]@{ partitionId = 3; partitionName = 'Y'; value = 'Y1' }); importPartitionWatermarksTo = $null }
            $notAnImport = [PSCustomObject]@{ id = 'a1' }

            Get-ActivityPartitionWatermark -Activity $recordedNothing -Direction To | Should -BeNullOrEmpty
            Get-ActivityPartitionWatermark -Activity $notAnImport -Direction From | Should -BeNullOrEmpty
        }
    }

    Context 'Get-ImportReadRangeScope' {
        It 'names the scope of each point of the side asked for' {
            $activity = [PSCustomObject]@{
                importReadRange = [PSCustomObject]@{
                    from = [PSCustomObject]@{ kind = 'access log'; points = @([PSCustomObject]@{ scope = 'dc=yellowstone,dc=local' }, [PSCustomObject]@{ scope = 'dc=glitterband,dc=local' }) }
                    to   = [PSCustomObject]@{ kind = 'access log'; points = @([PSCustomObject]@{ scope = 'dc=glitterband,dc=local' }) }
                }
            }

            @(Get-ImportReadRangeScope -Activity $activity -Direction From) | Should -Be @('dc=glitterband,dc=local', 'dc=yellowstone,dc=local')
            @(Get-ImportReadRangeScope -Activity $activity -Direction To) | Should -Be @('dc=glitterband,dc=local')
        }

        It 'returns nothing when the Activity has no read range, or none on that side' {
            $noRange = [PSCustomObject]@{ importReadRange = $null }
            $noTo = [PSCustomObject]@{ importReadRange = [PSCustomObject]@{ from = [PSCustomObject]@{ points = @([PSCustomObject]@{ scope = 'Y' }) }; to = $null } }

            @(Get-ImportReadRangeScope -Activity $noRange -Direction From).Count | Should -Be 0
            @(Get-ImportReadRangeScope -Activity $noTo -Direction To).Count | Should -Be 0
        }
    }
}

Describe 'Get-PartitionObjectCount' {
    # Scenario 009 reads how many objects JIM records in each partition before and after an import, which is how an
    # object recorded in no partition (one no partition-scoped run can see) shows up.
    BeforeAll {
        # Stand-ins for the JIM module's cmdlets, so they can be mocked without importing the module.
        function Get-JIMConnectedSystemPartition { param([int]$ConnectedSystemId) }
        function Get-JIMConnectedSystemObject { param([int]$ConnectedSystemId, [switch]$Count, [int]$PartitionId) }
    }

    BeforeEach {
        Mock Get-JIMConnectedSystemPartition {
            @(
                [PSCustomObject]@{ id = 3; name = 'dc=yellowstone,dc=local' },
                [PSCustomObject]@{ id = 4; name = 'dc=glitterband,dc=local' }
            )
        }
    }

    It 'maps each partition to the number of objects JIM counts in it, zero included' {
        # One mock answering per partition, not one filtered mock per partition: with two filtered behaviours, Pester
        # evaluates the filters where the bound -Count switch shadows a variable of its own, and fails to compare.
        Mock Get-JIMConnectedSystemObject { switch ($PartitionId) { 3 { 12 } 4 { 0 } } }

        $counts = Get-PartitionObjectCount -ConnectedSystemId 7

        $counts.Keys.Count | Should -Be 2
        $counts[3] | Should -Be 12
        $counts[3] | Should -BeOfType [int]
        $counts.ContainsKey(4) | Should -BeTrue
        $counts[4] | Should -Be 0
        Should -Invoke Get-JIMConnectedSystemPartition -Times 1 -ParameterFilter { $ConnectedSystemId -eq 7 }
        Should -Invoke Get-JIMConnectedSystemObject -Times 2 -ParameterFilter { $ConnectedSystemId -eq 7 -and $Count }
    }

    It 'throws, naming the partition, when its count cannot be read' {
        Mock Get-JIMConnectedSystemObject { if ($PartitionId -eq 3) { 12 } }

        { Get-PartitionObjectCount -ConnectedSystemId 7 } | Should -Throw '*partition 4*glitterband*'
    }
}

Describe 'Import Activity reads' {
    BeforeAll {
        function Get-JIMActivity { param([string]$Id, [switch]$ExecutionItems) }
        function Get-JIMActivityStats { param([string]$ActivityId) }
    }

    Context 'Get-ImportObjectCount' {
        It 'returns what the import reported for the objects it read' {
            Mock Get-JIMActivityStats { [PSCustomObject]@{ totalCsoAdds = 1; totalCsoUpdates = 4; totalCsoDeletes = 2; totalUnchanged = 9; totalProjections = 7 } }

            $counts = Get-ImportObjectCount -ActivityId 'a1'

            $counts.Added | Should -Be 1
            $counts.Updated | Should -Be 4
            $counts.Deleted | Should -Be 2
            $counts.Unchanged | Should -Be 9
            Should -Invoke Get-JIMActivityStats -Times 1 -ParameterFilter { $ActivityId -eq 'a1' }
        }

        It 'throws, naming the Activity, when its statistics cannot be read' {
            Mock Get-JIMActivityStats { $null }

            { Get-ImportObjectCount -ActivityId 'a1' } | Should -Throw '*a1*'
        }
    }

    Context 'Get-ActivityItemDisplayName' {
        BeforeEach {
            Mock Get-JIMActivity -ParameterFilter { $ExecutionItems } {
                @(
                    [PSCustomObject]@{ objectChangeType = 'Updated'; displayName = 'S009 b' },
                    [PSCustomObject]@{ objectChangeType = 'Deleted'; displayName = 'S009 gone' },
                    [PSCustomObject]@{ objectChangeType = 'Updated'; displayName = 'S009 a' }
                )
            }
        }

        It 'returns the display names of the items of that change type only, sorted' {
            @(Get-ActivityItemDisplayName -ActivityId 'a1' -ObjectChangeType Updated) | Should -Be @('S009 a', 'S009 b')
            @(Get-ActivityItemDisplayName -ActivityId 'a1' -ObjectChangeType Deleted) | Should -Be @('S009 gone')
        }

        It 'returns nothing when no item has that change type' {
            @(Get-ActivityItemDisplayName -ActivityId 'a1' -ObjectChangeType Added).Count | Should -Be 0
        }
    }
}

Describe 'Get-TimingChartRow' {
    BeforeAll {
        # The figures from a Scale1m60kGroups run whose chart drew Start Services and Run Tests at the same
        # length and Build at a third of it: bars were seconds / 2 characters, capped at 50.
        $script:stages = [ordered]@{
            '1. Reset'          = [TimeSpan]::FromSeconds(0.2)
            '2. Build'          = [TimeSpan]::FromSeconds(71)
            '3. Start Services' = [TimeSpan]::FromSeconds(1759.9)
            '4. Wait'           = [TimeSpan]::FromSeconds(6.1)
            '5. Run Tests'      = [TimeSpan]::FromSeconds(11192.6)
            '6. Capture'        = [TimeSpan]::Zero
        }
        function Get-BarEighths([string]$Bar) {
            $partials = ' ▏▎▍▌▋▊▉'
            $eighths = 0
            foreach ($character in $Bar.ToCharArray()) {
                if ($character -eq '█') { $eighths += 8 } else { $eighths += $partials.IndexOf($character) }
            }
            $eighths
        }
    }

    It 'draws the longest stage at the full width' {
        $rows = Get-TimingChartRow -Timings $script:stages -BarWidth 40
        $longest = $rows | Where-Object Name -eq '5. Run Tests'
        $longest.Bar | Should -Be ('█' * 40)
    }

    It 'draws every other stage in proportion to the longest' {
        $rows = Get-TimingChartRow -Timings $script:stages -BarWidth 40
        foreach ($row in $rows | Where-Object Seconds -gt 0) {
            $expectedEighths = $row.Seconds / 11192.6 * 40 * 8
            [math]::Abs((Get-BarEighths $row.Bar) - $expectedEighths) | Should -BeLessOrEqual 1 -Because "$($row.Name) took $($row.Seconds)s"
        }
    }

    It 'gives a stage that took some time a visible bar, however short' {
        $rows = Get-TimingChartRow -Timings $script:stages -BarWidth 40
        ($rows | Where-Object Name -eq '1. Reset').Bar | Should -Not -BeNullOrEmpty
    }

    It 'draws no bar for a stage that took no time' {
        $rows = Get-TimingChartRow -Timings $script:stages -BarWidth 40
        ($rows | Where-Object Name -eq '6. Capture').Bar | Should -BeNullOrEmpty
    }

    It 'keeps the stages in the order given' {
        $rows = Get-TimingChartRow -Timings $script:stages -BarWidth 40
        $rows.Name | Should -Be @($script:stages.Keys)
    }

    It 'gives each stage its share of the total' {
        $rows = Get-TimingChartRow -Timings $script:stages -BarWidth 40
        $total = ($script:stages.Values | Measure-Object -Property TotalSeconds -Sum).Sum
        ($rows | Where-Object Name -eq '5. Run Tests').Share | Should -Be ([math]::Round(11192.6 / $total * 100))
    }

    It 'draws nothing when every stage took no time' {
        $rows = Get-TimingChartRow -Timings ([ordered]@{ 'a' = [TimeSpan]::Zero; 'b' = [TimeSpan]::Zero }) -BarWidth 40
        $rows.Bar | Where-Object { $_ } | Should -BeNullOrEmpty
    }
}

Describe 'Format-TimingDuration' {
    It 'shows <Seconds> seconds as <Expected>' -ForEach @(
        @{ Seconds = 0.2; Expected = '0.2s' }
        @{ Seconds = 59.94; Expected = '59.9s' }
        @{ Seconds = 71; Expected = '1m 11s' }
        @{ Seconds = 1759.9; Expected = '29m 20s' }
        @{ Seconds = 11192.6; Expected = '3h 06m 33s' }
    ) {
        Format-TimingDuration -Seconds $Seconds | Should -Be $Expected
    }
}

Describe 'ConvertTo-PostgresSettingArgument' {
    It 'returns nothing for no settings' {
        ConvertTo-PostgresSettingArgument -Setting @{} | Should -Be ''
        ConvertTo-PostgresSettingArgument -Setting $null | Should -Be ''
    }

    It 'turns each setting into a -c argument, sorted by name' {
        ConvertTo-PostgresSettingArgument -Setting @{ work_mem = '256MB'; jit = 'off' } | Should -Be '-c jit=off -c work_mem=256MB'
    }

    It 'accepts dotted names and values with units, decimals and colons' {
        ConvertTo-PostgresSettingArgument -Setting @{ 'pg_stat_statements.track' = 'top'; random_page_cost = '1.1'; checkpoint_timeout = '30min' } |
            Should -Be '-c checkpoint_timeout=30min -c pg_stat_statements.track=top -c random_page_cost=1.1'
    }

    It 'refuses a name that is not a PostgreSQL setting name' -TestCases @(
        @{ Name = 'work mem' }, @{ Name = 'jit;rm' }, @{ Name = '-c' }, @{ Name = 'Jit' }
    ) {
        { ConvertTo-PostgresSettingArgument -Setting @{ $Name = 'off' } } | Should -Throw "*$Name*"
    }

    It 'refuses a value that would break the command line' -TestCases @(
        @{ Value = '256 MB' }, @{ Value = "off'" }, @{ Value = 'off -c fsync=off' }, @{ Value = '$(id)' }, @{ Value = '' }
    ) {
        { ConvertTo-PostgresSettingArgument -Setting @{ work_mem = $Value } } | Should -Throw '*work_mem*'
    }
}

Describe 'Get-PostgresSettingTag' {
    It 'returns nothing for no settings' {
        Get-PostgresSettingTag -Setting @{} | Should -Be ''
    }

    It 'names the settings in a form safe for a file name, sorted by name' {
        Get-PostgresSettingTag -Setting @{ work_mem = '256MB'; jit = 'off'; random_page_cost = '1.1' } |
            Should -Be '-db-jit_off-random_page_cost_1.1-work_mem_256MB'
    }
}

Describe 'Get-JimDatabaseProfile' {
    It 'gives the Scale500k templates the 4 GB profile' {
        $profile = Get-JimDatabaseProfile -Template 'Scale500k25kGroups'
        $profile.SharedBuffers | Should -Be '4GB'
        $profile.MaxWal | Should -Be '16GB'
    }

    It 'leaves small templates on the dev defaults' {
        $profile = Get-JimDatabaseProfile -Template 'Nano'
        $profile.Values | Where-Object { $_ } | Should -BeNullOrEmpty
    }
}
