# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for the pure functions of test/ci/deployment/lab/DeploymentLab.psm1.

.DESCRIPTION
    The deployment lab itself needs an LXD host, so CI cannot run it; these cover what decides its results without
    one: which cells the matrix holds and whether it is valid, which cells a run selects, how many run at once in the
    host's memory, how a browser's sign-in is followed through the identity provider's pages, and the report.
#>

BeforeAll {
    Import-Module (Join-Path $PSScriptRoot '..' 'DeploymentLab.psm1') -Force

    function New-TestMatrix {
        @{
            Images = @{
                'u24-docker' = @{ Image = 'jimlab/u24-docker-ctrd'; Os = 'Ubuntu 24.04' }
                'alma9-podman' = @{ Image = 'jimlab/alma9-podman'; Os = 'AlmaLinux 9' }
            }
            Cells = @(
                @{ Name = 'u24-docker-ag'; Image = 'u24-docker'; Runtime = 'docker'; Network = 'airgap'; Scenario = 'Install'; MemoryGiB = 6; Tags = @('docker', 'install') }
                @{ Name = 'alma-podrl-ag'; Image = 'alma9-podman'; Runtime = 'podman'; Rootless = $true; Network = 'airgap'; Scenario = 'Install'; MemoryGiB = 6; Tags = @('podman', 'install', 'rhel') }
            )
        }
    }
}

Describe 'Test-LabMatrix' {
    It 'returns nothing for a valid matrix' {
        Test-LabMatrix -Matrix (New-TestMatrix) | Should -BeNullOrEmpty
    }

    It 'names a cell whose image the matrix does not define' {
        $matrix = New-TestMatrix
        $matrix.Cells[0].Image = 'u22-docker'

        Test-LabMatrix -Matrix $matrix | Should -Be @("u24-docker-ag: image 'u22-docker' is not one of the matrix's images (alma9-podman, u24-docker)")
    }

    It 'refuses two cells of the same name' {
        $matrix = New-TestMatrix
        $matrix.Cells[1].Name = 'u24-docker-ag'

        Test-LabMatrix -Matrix $matrix | Should -Contain "u24-docker-ag: more than one cell has this name"
    }

    It 'refuses a name LXD would not take as an instance name' {
        $matrix = New-TestMatrix
        $matrix.Cells[0].Name = 'U24_docker'

        Test-LabMatrix -Matrix $matrix | Should -Contain "U24_docker: a cell's name must be lower-case letters, digits and hyphens, starting with a letter, and at most 40 characters"
    }

    It 'refuses rootless on Docker' {
        $matrix = New-TestMatrix
        $matrix.Cells[0].Rootless = $true

        Test-LabMatrix -Matrix $matrix | Should -Be @('u24-docker-ag: rootless is for Podman only')
    }

    It 'refuses an unknown runtime, network and scenario' {
        $matrix = New-TestMatrix
        $matrix.Cells[0].Runtime = 'containerd'
        $matrix.Cells[0].Network = 'lan'
        $matrix.Cells[0].Scenario = 'Upgrade-ish'

        $errors = Test-LabMatrix -Matrix $matrix

        $errors | Should -Contain "u24-docker-ag: runtime 'containerd' is not docker or podman"
        $errors | Should -Contain "u24-docker-ag: network 'lan' is not airgap or online"
        $errors | Should -Contain "u24-docker-ag: scenario 'Upgrade-ish' is not one of Install, Upgrade, InstallerCases, ExternalDatabase, Soak, ReverseProxy, Ansible, FileConnector"
    }

    It 'refuses a cell given less memory than JIM needs' {
        $matrix = New-TestMatrix
        $matrix.Cells[0].MemoryGiB = 2

        Test-LabMatrix -Matrix $matrix | Should -Be @('u24-docker-ag: MemoryGiB must be at least 4')
    }
}

Describe 'Test-LabMatrix for upgrade cells' {
    It 'accepts an upgrade cell' {
        $matrix = New-TestMatrix
        $matrix.Cells[0].Scenario = 'Upgrade'
        $matrix.Cells[0].MemoryGiB = 12

        Test-LabMatrix -Matrix $matrix | Should -BeNullOrEmpty
    }
}

Describe 'Test-LabMatrix for upgrades from the oldest release' {
    BeforeAll {
        function New-OldestMatrix {
            $matrix = New-TestMatrix
            $matrix.OldestRelease = 'v0.16.0'
            $matrix.Cells[0].Scenario = 'Upgrade'
            $matrix.Cells[0].MemoryGiB = 12
            $matrix.Cells[0].FromOldest = $true
            $matrix
        }
    }

    It 'accepts an air-gapped upgrade cell from the matrix''s oldest release' {
        Test-LabMatrix -Matrix (New-OldestMatrix) | Should -BeNullOrEmpty
    }

    It 'names a cell from the oldest release in a matrix that does not say which release that is' {
        $matrix = New-OldestMatrix
        $matrix.Remove('OldestRelease')
        Test-LabMatrix -Matrix $matrix | Should -Be @('u24-docker-ag: FromOldest needs the matrix''s OldestRelease, as vX.Y.Z')
    }

    It 'names an oldest release that is not a release tag' {
        $matrix = New-OldestMatrix
        $matrix.OldestRelease = '0.16'
        Test-LabMatrix -Matrix $matrix | Should -Be @('u24-docker-ag: FromOldest needs the matrix''s OldestRelease, as vX.Y.Z')
    }

    It 'names FromOldest on a cell that does not upgrade' {
        $matrix = New-OldestMatrix
        $matrix.Cells[0].Scenario = 'Install'
        Test-LabMatrix -Matrix $matrix | Should -Be @('u24-docker-ag: FromOldest is for air-gapped Upgrade cells only')
    }

    It 'names FromOldest on an online cell, which upgrades from the release before the latest' {
        $matrix = New-OldestMatrix
        $matrix.Cells[0].Network = 'online'
        $matrix.Cells[0].Tags += 'online'
        Test-LabMatrix -Matrix $matrix | Should -Be @('u24-docker-ag: FromOldest is for air-gapped Upgrade cells only')
    }
}

Describe 'Test-LabMatrix for the installer''s cases and an external database' {
    It 'accepts an installer cases cell' {
        $matrix = New-TestMatrix
        $matrix.Cells[0].Scenario = 'InstallerCases'

        Test-LabMatrix -Matrix $matrix | Should -BeNullOrEmpty
    }

    It 'accepts an external database cell with memory for its database server' {
        $matrix = New-TestMatrix
        $matrix.Cells[0].Scenario = 'ExternalDatabase'
        $matrix.Cells[0].DatabaseMemoryGiB = 2

        Test-LabMatrix -Matrix $matrix | Should -BeNullOrEmpty
    }

    It 'refuses an external database cell with no memory for its database server' {
        $matrix = New-TestMatrix
        $matrix.Cells[0].Scenario = 'ExternalDatabase'

        Test-LabMatrix -Matrix $matrix | Should -Be @('u24-docker-ag: an ExternalDatabase cell needs DatabaseMemoryGiB, at least 1, for its database server')
    }

    It 'refuses memory for a database server in a cell that has none' {
        $matrix = New-TestMatrix
        $matrix.Cells[0].DatabaseMemoryGiB = 2

        Test-LabMatrix -Matrix $matrix | Should -Be @('u24-docker-ag: DatabaseMemoryGiB is for ExternalDatabase cells only')
    }
}

Describe 'Test-LabMatrix for reverse proxy cells' {
    BeforeAll {
        function New-ProxyMatrix {
            param([string]$Proxy = 'Remote')
            $matrix = New-TestMatrix
            $matrix.Cells[0].Scenario = 'ReverseProxy'
            $matrix.Cells[0].Proxy = $Proxy
            $matrix.Cells[0].ProxyMemoryGiB = 1
            $matrix
        }
    }

    It 'accepts a proxy on another machine, and one on the JIM host for Docker' {
        Test-LabMatrix -Matrix (New-ProxyMatrix 'Remote') | Should -BeNullOrEmpty
        Test-LabMatrix -Matrix (New-ProxyMatrix 'Local') | Should -BeNullOrEmpty
    }

    It 'accepts a proxy on another machine in front of a rootful Podman JIM' {
        $matrix = New-ProxyMatrix 'Remote'
        $matrix.Cells[0].Image = 'alma9-podman'
        $matrix.Cells[0].Runtime = 'podman'
        $matrix.Cells[0].Rootless = $false

        Test-LabMatrix -Matrix $matrix | Should -BeNullOrEmpty
    }

    It 'names a proxy cell that does not say where its proxy runs' {
        $matrix = New-ProxyMatrix
        $matrix.Cells[0].Remove('Proxy')
        Test-LabMatrix -Matrix $matrix | Should -Be @('u24-docker-ag: a ReverseProxy cell needs Proxy, Remote, Local or Apache')
        $matrix.Cells[0].Proxy = 'Elsewhere'
        Test-LabMatrix -Matrix $matrix | Should -Be @('u24-docker-ag: a ReverseProxy cell needs Proxy, Remote, Local or Apache')
    }

    It 'accepts Apache httpd on a server of its own in front of a rootful Podman JIM on RHEL' {
        $matrix = New-ProxyMatrix 'Apache'
        $matrix.Cells[0].Image = 'alma9-podman'
        $matrix.Cells[0].Runtime = 'podman'
        $matrix.Cells[0].Rootless = $false

        Test-LabMatrix -Matrix $matrix | Should -BeNullOrEmpty
    }

    It 'names an Apache httpd proxy off RHEL, where the guide gives it' {
        Test-LabMatrix -Matrix (New-ProxyMatrix 'Apache') |
            Should -Be @('u24-docker-ag: an Apache httpd proxy runs on RHEL, as TLS and Reverse Proxy gives it')
    }

    It 'names a proxy cell with no memory for the VM that brings nginx' {
        $matrix = New-ProxyMatrix
        $matrix.Cells[0].Remove('ProxyMemoryGiB')

        Test-LabMatrix -Matrix $matrix | Should -Be @('u24-docker-ag: a ReverseProxy cell needs ProxyMemoryGiB, at least 1, for the VM that brings nginx')
    }

    It 'names a proxy on the JIM host in front of Podman, which the guide gives for Docker only' {
        $matrix = New-ProxyMatrix 'Local'
        $matrix.Cells[0].Image = 'alma9-podman'
        $matrix.Cells[0].Runtime = 'podman'

        Test-LabMatrix -Matrix $matrix | Should -Be @('u24-docker-ag: a proxy on the JIM host is for Docker only, as TLS and Reverse Proxy gives it')
    }

    It 'names a rootless JIM behind a proxy, which the guide says not to run' {
        $matrix = New-ProxyMatrix
        $matrix.Cells[0].Image = 'alma9-podman'
        $matrix.Cells[0].Runtime = 'podman'
        $matrix.Cells[0].Rootless = $true

        Test-LabMatrix -Matrix $matrix | Should -Be @('u24-docker-ag: a rootless JIM is not run behind a proxy, as TLS and Reverse Proxy says')
    }

    It 'names a proxy setting in a cell that is not a ReverseProxy cell' {
        $matrix = New-TestMatrix
        $matrix.Cells[0].Proxy = 'Remote'
        $matrix.Cells[0].ProxyMemoryGiB = 1

        Test-LabMatrix -Matrix $matrix | Should -Be @('u24-docker-ag: Proxy and ProxyMemoryGiB are for ReverseProxy cells only')
    }
}

Describe 'ConvertTo-LabProxyConfig' {
    BeforeAll {
        $guide = (Get-Content -Raw (Join-Path $PSScriptRoot '..' '..' '..' '..' '..' 'docs' 'administration' 'tls-and-reverse-proxy.md'))
        $example = & (Join-Path $PSScriptRoot '..' '..' 'Get-DocumentedCommand.ps1') `
            -Path (Join-Path $PSScriptRoot '..' '..' '..' '..' '..' 'docs' 'administration' 'tls-and-reverse-proxy.md') -Heading 'nginx Example'
    }

    It 'gives the guide''s example the lab''s names, re-encrypting to JIM' {
        $config = ConvertTo-LabProxyConfig -Config $example -UserName 'jim.jimlab.test' -JimName 'jim-app.jimlab.test'

        $config | Should -Match '(?m)^\s*server_name jim\.jimlab\.test;'
        $config | Should -Match '(?m)^\s*proxy_pass https://jim-app\.jimlab\.test;'
        $config | Should -Match '(?m)^\s*proxy_ssl_verify on;'
        $config | Should -Not -Match 'example\.com'
    }

    It 'keeps everything else the guide sets: forwarded headers, buffers and WebSockets' {
        $config = ConvertTo-LabProxyConfig -Config $example -UserName 'jim.jimlab.test' -JimName 'jim-app.jimlab.test'

        foreach ($line in @('proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;', 'proxy_set_header X-Forwarded-Proto $scheme;',
                'proxy_buffer_size 16k;', 'proxy_set_header Upgrade $http_upgrade;', 'proxy_set_header Connection "upgrade";')) {
            $config | Should -Match ('(?m)^\s*' + [regex]::Escape($line))
        }
    }

    It 'forwards plain HTTP to the loopback interface instead, with no certificate check to make' {
        $config = ConvertTo-LabProxyConfig -Config $example -UserName 'jim.jimlab.test' -PlainHttp 'http://localhost:8080'

        $config | Should -Match '(?m)^\s*proxy_pass http://localhost:8080;'
        $config | Should -Not -Match 'proxy_ssl_'
        $config | Should -Match '(?m)^\s*proxy_set_header Upgrade \$http_upgrade;'
    }

    It 'stops when the example no longer re-encrypts to a name, so a changed guide is noticed' {
        { ConvertTo-LabProxyConfig -Config ($example -replace 'proxy_pass https://', 'proxy_pass http://') -UserName 'a' -JimName 'b' } |
            Should -Throw '*proxy_pass https://jim-app.example.com*'
        { ConvertTo-LabProxyConfig -Config ($example -replace 'server_name jim\.example\.com', 'server_name jim.example.org') -UserName 'a' -JimName 'b' } |
            Should -Throw '*server_name jim.example.com*'
    }

    It 'returns the paths of the proxy''s own certificate and key, and of the CA it trusts' {
        $config = ConvertTo-LabProxyConfig -Config $example -UserName 'jim.jimlab.test' -JimName 'jim-app.jimlab.test'

        $files = Get-LabProxyFile -Config $config
        $files.Certificate | Should -Be '/etc/nginx/ssl/jim.jimlab.test.crt'
        $files.Key | Should -Be '/etc/nginx/ssl/jim.jimlab.test.key'
        $files.TrustedCa | Should -Be '/etc/nginx/jim-ca.crt'
    }

    It 'returns no trusted CA for plain HTTP' {
        $config = ConvertTo-LabProxyConfig -Config $example -UserName 'jim.jimlab.test' -PlainHttp 'http://localhost:8080'

        (Get-LabProxyFile -Config $config).TrustedCa | Should -BeNullOrEmpty
    }
}

Describe 'ConvertTo-LabApacheConfig' {
    BeforeAll {
        $example = & (Join-Path $PSScriptRoot '..' '..' 'Get-DocumentedCommand.ps1') `
            -Path (Join-Path $PSScriptRoot '..' '..' '..' '..' '..' 'docs' 'administration' 'tls-and-reverse-proxy.md') -Heading 'Apache httpd Example'
    }

    It 'gives the guide''s example the lab''s names, re-encrypting to JIM and checking its certificate' {
        $config = ConvertTo-LabApacheConfig -Config $example -UserName 'jim.jimlab.test' -JimName 'jim-app.jimlab.test'

        $config | Should -Match '(?m)^\s*ServerName jim\.jimlab\.test$'
        $config | Should -Match '(?m)^\s*ProxyPass\s+/ https://jim-app\.jimlab\.test/$'
        $config | Should -Match '(?m)^\s*RewriteRule \^/\(\.\*\) wss://jim-app\.jimlab\.test/\$1 \[P,L\]$'
        $config | Should -Match '(?m)^\s*SSLProxyVerify require$'
        $config | Should -Match '(?m)^\s*ProxyPreserveHost On$'
        $config | Should -Not -Match 'example\.com'
    }

    It 'stops when the example no longer re-encrypts to a name, so a changed guide is noticed' {
        { ConvertTo-LabApacheConfig -Config ($example -replace 'ProxyPass(\s+)/ https://', 'ProxyPass$1/ http://') -UserName 'a' -JimName 'b' } |
            Should -Throw '*ProxyPass / https://jim-app.example.com/*'
        { ConvertTo-LabApacheConfig -Config ($example -replace 'ServerName jim\.example\.com', 'ServerName jim.example.org') -UserName 'a' -JimName 'b' } |
            Should -Throw '*ServerName jim.example.com*'
    }

    It 'returns the paths of the proxy''s own certificate and key, and of the CA it trusts' {
        $files = Get-LabApacheFile -Config (ConvertTo-LabApacheConfig -Config $example -UserName 'jim.jimlab.test' -JimName 'jim-app.jimlab.test')

        $files.Certificate | Should -Be '/etc/pki/tls/certs/jim.jimlab.test.crt'
        $files.Key | Should -Be '/etc/pki/tls/private/jim.jimlab.test.key'
        $files.TrustedCa | Should -Be '/etc/pki/tls/certs/jim-ca.crt'
    }
}

Describe 'Get-LabProxyFile for plain HTTP' {
    BeforeAll {
        $example = & (Join-Path $PSScriptRoot '..' '..' 'Get-DocumentedCommand.ps1') `
            -Path (Join-Path $PSScriptRoot '..' '..' '..' '..' '..' 'docs' 'administration' 'tls-and-reverse-proxy.md') -Heading 'nginx Example'
    }

    It 'still returns no trusted CA for plain HTTP' {
        $config = ConvertTo-LabProxyConfig -Config $example -UserName 'jim.jimlab.test' -PlainHttp 'http://localhost:8080'

        (Get-LabProxyFile -Config $config).TrustedCa | Should -BeNullOrEmpty
    }
}

Describe 'ConvertTo-LabLxcNameFilter' {
    It 'matches only the VM named, not another whose name it begins (lxc list takes a name as a prefix)' {
        $filter = ConvertTo-LabLxcNameFilter -Name 'jl-u24-docker-ctrd-proxy'

        'jl-u24-docker-ctrd-proxy' | Should -Match $filter
        'jl-u24-docker-ctrd-proxy-local' | Should -Not -Match $filter
        'jl-u24-docker-ctrd-proxy-proxy' | Should -Not -Match $filter
    }
}

Describe 'Get-LabCellMemory' {
    It 'is the cell''s VM memory' {
        Get-LabCellMemory -Cell @{ Name = 'a'; MemoryGiB = 6 } | Should -Be 6
    }

    It 'adds its database server''s memory' {
        Get-LabCellMemory -Cell @{ Name = 'a'; MemoryGiB = 6; DatabaseMemoryGiB = 2 } | Should -Be 8
    }

    It 'adds its proxy''s memory' {
        Get-LabCellMemory -Cell @{ Name = 'a'; MemoryGiB = 6; ProxyMemoryGiB = 1 } | Should -Be 7
    }

    It 'adds the memory of the VM that brings an Ansible cell its packages' {
        Get-LabCellMemory -Cell @{ Name = 'a'; Scenario = 'Ansible'; MemoryGiB = 6 } | Should -Be 8
    }

    It 'reads a cell read back from JSON' {
        Get-LabCellMemory -Cell ('{"Name":"a","MemoryGiB":6,"DatabaseMemoryGiB":2}' | ConvertFrom-Json) | Should -Be 8
    }
}

Describe 'Select-LabCell' {
    BeforeAll {
        $script:cells = (New-TestMatrix).Cells
    }

    It 'returns every cell when given no filter' {
        (Select-LabCell -Cell $cells).Name | Should -Be @('u24-docker-ag', 'alma-podrl-ag')
    }

    It 'selects by name, with wildcards' {
        (Select-LabCell -Cell $cells -Name 'alma-*').Name | Should -Be @('alma-podrl-ag')
    }

    It 'selects cells carrying every tag given' {
        (Select-LabCell -Cell $cells -Tag 'install', 'rhel').Name | Should -Be @('alma-podrl-ag')
        Select-LabCell -Cell $cells -Tag 'docker', 'rhel' | Should -BeNullOrEmpty
    }

    It 'applies a name and a tag together' {
        Select-LabCell -Cell $cells -Name 'u24-*' -Tag 'rhel' | Should -BeNullOrEmpty
    }
}

Describe 'Get-LabMemoryBudget' {
    It 'is the host''s memory less the reserve, in whole GiB' {
        $memInfo = @('MemTotal:       65756196 kB', 'MemFree:        12000000 kB')

        Get-LabMemoryBudget -MemInfo $memInfo -ReserveGiB 8 | Should -Be 54
    }

    It 'is never below zero' {
        Get-LabMemoryBudget -MemInfo @('MemTotal:        4000000 kB') -ReserveGiB 8 | Should -Be 0
    }

    It 'fails on text without MemTotal' {
        { Get-LabMemoryBudget -MemInfo @('MemFree: 1 kB') -ReserveGiB 8 } | Should -Throw '*MemTotal*'
    }
}

Describe 'Select-LabCellToStart' {
    BeforeAll {
        function New-Cell([string]$Name, [int]$MemoryGiB) { @{ Name = $Name; MemoryGiB = $MemoryGiB } }
    }

    It 'starts as many as the budget holds, largest first' {
        $pending = @((New-Cell 'a' 6), (New-Cell 'b' 12), (New-Cell 'c' 6), (New-Cell 'd' 6))

        (Select-LabCellToStart -Pending $pending -RunningGiB 0 -BudgetGiB 24).Name | Should -Be @('b', 'a', 'c')
    }

    It 'fills what is left beside the cells already running' {
        $pending = @((New-Cell 'a' 12), (New-Cell 'b' 6))

        (Select-LabCellToStart -Pending $pending -RunningGiB 12 -BudgetGiB 20).Name | Should -Be @('b')
    }

    It 'starts nothing when nothing fits beside the running cells' {
        Select-LabCellToStart -Pending @(New-Cell 'a' 12) -RunningGiB 12 -BudgetGiB 20 | Should -BeNullOrEmpty
    }

    It 'starts a cell larger than the whole budget on its own, rather than never' {
        (Select-LabCellToStart -Pending @((New-Cell 'big' 32), (New-Cell 'small' 6)) -RunningGiB 0 -BudgetGiB 24).Name |
            Should -Be @('big')
    }

    It 'honours a limit on how many run at once' {
        $pending = @((New-Cell 'a' 6), (New-Cell 'b' 6), (New-Cell 'c' 6))

        (Select-LabCellToStart -Pending $pending -RunningGiB 6 -RunningCount 1 -BudgetGiB 100 -MaxParallel 2).Name |
            Should -Be @('a')
    }

    It 'counts a cell''s database server with it' {
        $pending = @(@{ Name = 'ext'; MemoryGiB = 6; DatabaseMemoryGiB = 2 }, (New-Cell 'a' 7))

        (Select-LabCellToStart -Pending $pending -RunningGiB 0 -BudgetGiB 14).Name | Should -Be @('ext')
    }

    It 'keeps the matrix''s order among cells of the same size' {
        $pending = @((New-Cell 'x' 6), (New-Cell 'y' 6), (New-Cell 'z' 6))

        (Select-LabCellToStart -Pending $pending -RunningGiB 0 -BudgetGiB 100).Name | Should -Be @('x', 'y', 'z')
    }
}

Describe 'Get-LabLoginForm' {
    It 'returns the action of Keycloak''s login form, with its entities decoded' {
        $html = '<form id="kc-form-login" onsubmit="login.disabled = true; return true;" action="http://10.78.0.1:8180/realms/jim/login-actions/authenticate?session_code=abc&amp;execution=e1&amp;client_id=jim-web&amp;tab_id=t1" method="post">'

        Get-LabLoginForm -Html $html | Should -Be 'http://10.78.0.1:8180/realms/jim/login-actions/authenticate?session_code=abc&execution=e1&client_id=jim-web&tab_id=t1'
    }

    It 'returns nothing for a page without the login form' {
        Get-LabLoginForm -Html '<html><body>JIM</body></html>' | Should -BeNullOrEmpty
    }
}

Describe 'Test-LabRedirectRefused' {
    It 'recognises the identity provider refusing JIM''s callback address' {
        Test-LabRedirectRefused -Html '<html><body><p id="kc-error-message">Invalid parameter: redirect_uri</p></body></html>' | Should -BeTrue
        Test-LabRedirectRefused -Html '{"error":"invalid_redirect_uri"}' | Should -BeTrue
    }

    It 'does not mistake a login page for a refusal' {
        Test-LabRedirectRefused -Html '<form id="kc-form-login" action="https://idp/login"></form>' | Should -BeFalse
        Test-LabRedirectRefused -Html '' | Should -BeFalse
    }
}

Describe 'Get-LabFormPost' {
    It 'reads the form Keycloak posts back to JIM, whatever the case of its tags' {
        # Keycloak's form_post page writes its tags in upper case.
        $html = @'
<HTML><HEAD><TITLE>Submit This Form</TITLE></HEAD>
<BODY onload="javascript:document.forms[0].submit()">
<FORM METHOD="POST" ACTION="https://jim.jimlab.test/signin-oidc">
<INPUT TYPE="HIDDEN" NAME="code" VALUE="c0de.with.dots"/>
<INPUT TYPE="HIDDEN" NAME="state" VALUE="CfDJ8&#43;abc&#x3D;"/>
<INPUT TYPE="HIDDEN" NAME="session_state" VALUE="s1"/>
<INPUT TYPE="HIDDEN" NAME="iss" VALUE="http://10.78.0.1:8180/realms/jim"/>
</FORM></BODY></HTML>
'@

        $post = Get-LabFormPost -Html $html

        $post.Action | Should -Be 'https://jim.jimlab.test/signin-oidc'
        $post.Fields.Keys | Should -Be @('code', 'state', 'session_state', 'iss')
        $post.Fields['state'] | Should -Be 'CfDJ8+abc='
        $post.Fields['iss'] | Should -Be 'http://10.78.0.1:8180/realms/jim'
    }

    It 'returns nothing for a page that is not a post back to JIM' {
        Get-LabFormPost -Html '<form id="kc-form-login" action="x" method="post"><input name="username"></form>' |
            Should -BeNullOrEmpty
    }
}

Describe 'Format-LabReport' {
    BeforeAll {
        $script:results = @(
            [pscustomobject]@{
                Cell = @{ Name = 'u24-docker-ag'; Os = 'Ubuntu 24.04'; Runtime = 'docker'; Rootless = $false; Network = 'airgap'; Scenario = 'Install' }
                Checks = @(
                    [pscustomobject]@{ Name = 'no route out'; Passed = $true; Detail = '' }
                    [pscustomobject]@{ Name = 'signs in'; Passed = $true; Detail = '' }
                )
                Minutes = 14.2
            }
            [pscustomobject]@{
                Cell = @{ Name = 'alma-podrl-ag'; Os = 'AlmaLinux 9'; Runtime = 'podman'; Rootless = $true; Network = 'airgap'; Scenario = 'Install' }
                Checks = @(
                    [pscustomobject]@{ Name = 'no route out'; Passed = $true; Detail = '' }
                    [pscustomobject]@{ Name = 'reboot: ready over HTTPS'; Passed = $false; Detail = 'not within 300 s' }
                )
                Minutes = 18.6
            }
        )
    }

    It 'gives one row per cell, with its result and the checks it failed' {
        $report = Format-LabReport -Result $results -Title 'Bundle 0.17.0'

        $report | Should -Match '(?m)^# Bundle 0\.17\.0$'
        $report | Should -Match '(?m)^\| u24-docker-ag \| Ubuntu 24\.04 \| Docker \| air-gapped \| Install \| ✅ 2/2 \| 14 min \|  \|$'
        $report | Should -Match '(?m)^\| alma-podrl-ag \| AlmaLinux 9 \| Podman rootless \| air-gapped \| Install \| ❌ 1/2 \| 19 min \| reboot: ready over HTTPS \|$'
    }

    It 'leads with the overall outcome' {
        Format-LabReport -Result $results -Title 'x' | Should -Match '(?m)^1 of 2 cells passed\.$'
    }

    It 'lists each failed check with its detail' {
        Format-LabReport -Result $results -Title 'x' | Should -Match '(?m)^- \*\*alma-podrl-ag\*\*: reboot: ready over HTTPS: not within 300 s$'
    }

    It 'reads results as Invoke-LabCell.ps1 saves them, through JSON' {
        $saved = $results | ForEach-Object { $_ | ConvertTo-Json -Depth 6 | ConvertFrom-Json }

        $report = Format-LabReport -Result $saved -Title 'x'

        $report | Should -Match '(?m)^\| alma-podrl-ag \| AlmaLinux 9 \| Podman rootless \| air-gapped \| Install \| ❌ 1/2 \| 19 min \| reboot: ready over HTTPS \|$'
        $report | Should -Match '(?m)^1 of 2 cells passed\.$'
    }

    It 'reports a cell that recorded no checks as failed' {
        $broken = [pscustomobject]@{
            Cell = @{ Name = 'u24-podrf-ag'; Os = 'Ubuntu 24.04'; Runtime = 'podman'; Rootless = $false; Network = 'online'; Scenario = 'Install' }
            Checks = @()
            Minutes = 1
            Error = 'the VM never booted'
        }

        $report = Format-LabReport -Result @($broken) -Title 'x'

        $report | Should -Match '(?m)^\| u24-podrf-ag \| Ubuntu 24\.04 \| Podman rootful \| online \| Install \| ❌ 0/0 \| 1 min \| the VM never booted \|$'
        $report | Should -Match '(?m)^0 of 1 cells passed\.$'
    }
}

Describe 'The matrix in Cells.psd1' {
    It 'is valid' {
        $matrix = Import-PowerShellDataFile (Join-Path $PSScriptRoot '..' 'Cells.psd1')

        Test-LabMatrix -Matrix $matrix | Should -BeNullOrEmpty
    }

    It 'puts JIM behind a proxy each way TLS and Reverse Proxy supports, on each runtime it gives' {
        $matrix = Import-PowerShellDataFile (Join-Path $PSScriptRoot '..' 'Cells.psd1')
        $proxied = @($matrix.Cells | Where-Object { $_.Scenario -eq 'ReverseProxy' } |
            ForEach-Object { "$($_.Proxy) $($_.Runtime)" } | Sort-Object -Unique)

        $proxied | Should -Be @('Apache podman', 'Local docker', 'Remote docker', 'Remote podman')
    }

    It 'deploys with Deploying on RHEL with Ansible rootful and rootless, on RHEL 9 and RHEL 10 stand-ins' {
        $matrix = Import-PowerShellDataFile (Join-Path $PSScriptRoot '..' 'Cells.psd1')
        $deployed = @($matrix.Cells | Where-Object { $_.Scenario -eq 'Ansible' } |
            ForEach-Object { "$($matrix.Images[$_.Image].Os) $(if ($_.Rootless) { 'rootless' } else { 'rootful' })" } | Sort-Object)

        $deployed | Should -Be @('AlmaLinux 9 rootful', 'AlmaLinux 9 rootless', 'CentOS Stream 10 rootful', 'CentOS Stream 10 rootless')
    }

    It 'imports from a File Connector host folder under SELinux, rootful and rootless' {
        $matrix = Import-PowerShellDataFile (Join-Path $PSScriptRoot '..' 'Cells.psd1')
        $files = @($matrix.Cells | Where-Object { $_.Scenario -eq 'FileConnector' } |
            ForEach-Object { "$($matrix.Images[$_.Image].Os) $(if ($_.Rootless) { 'rootless' } else { 'rootful' })" } | Sort-Object)

        $files | Should -Be @('AlmaLinux 9 rootful', 'AlmaLinux 9 rootless')
    }

    It 'runs the installer cases, certificate renewal among them, rootful on the RHEL 9 and RHEL 10 stand-ins' {
        $matrix = Import-PowerShellDataFile (Join-Path $PSScriptRoot '..' 'Cells.psd1')
        $cases = @($matrix.Cells |
            Where-Object { $_.Scenario -eq 'InstallerCases' -and $_.Runtime -eq 'podman' -and -not $_.Rootless -and $matrix.Images[$_.Image].Os -match '^(AlmaLinux|CentOS Stream) ' } |
            ForEach-Object { $matrix.Images[$_.Image].Os } | Sort-Object)

        $cases | Should -Be @('AlmaLinux 9', 'CentOS Stream 10')
    }

    It 'installs air-gapped with setup.sh rootful and rootless on the RHEL 9 and RHEL 10 stand-ins, as the Podman PRD requires' {
        $matrix = Import-PowerShellDataFile (Join-Path $PSScriptRoot '..' 'Cells.psd1')
        $installed = @($matrix.Cells |
            Where-Object { $_.Scenario -eq 'Install' -and $_.Network -eq 'airgap' -and $matrix.Images[$_.Image].Os -match '^(AlmaLinux|CentOS Stream) ' } |
            ForEach-Object { "$($matrix.Images[$_.Image].Os) $(if ($_.Rootless) { 'rootless' } else { 'rootful' })" } | Sort-Object)

        $installed | Should -Be @('AlmaLinux 9 rootful', 'AlmaLinux 9 rootless', 'CentOS Stream 10 rootful', 'CentOS Stream 10 rootless')
    }

    It 'upgrades from its oldest release on Docker and both kinds of Podman' {
        $matrix = Import-PowerShellDataFile (Join-Path $PSScriptRoot '..' 'Cells.psd1')
        $oldest = @($matrix.Cells | Where-Object { $_.ContainsKey('FromOldest') -and $_.FromOldest })

        $oldest.Runtime | Should -Contain 'docker'
        @($oldest | Where-Object { $_.Runtime -eq 'podman' -and -not $_.Rootless }) | Should -Not -BeNullOrEmpty
        @($oldest | Where-Object { $_.Runtime -eq 'podman' -and $_.Rootless }) | Should -Not -BeNullOrEmpty
    }

    It 'has its oldest release named in both upgrade guides, as the oldest a customer can upgrade from' {
        $oldest = (Import-PowerShellDataFile (Join-Path $PSScriptRoot '..' 'Cells.psd1')).OldestRelease
        $docs = Join-Path $PSScriptRoot '..' '..' '..' '..' '..' 'docs' 'administration'

        foreach ($page in 'upgrading.md', 'upgrading-podman.md') {
            Get-Content -Raw (Join-Path $docs $page) | Should -Match "from $([regex]::Escape($oldest)) or any later release" -Because $page
        }
    }
}

Describe 'Get-LabPostgresMemory' {
    It 'sizes the bundled PostgreSQL as the installer does, matching the documentation''s 8 GB example' {
        $sized = Get-LabPostgresMemory -MemoryMB 8192

        $sized.JIM_DB_SHARED_BUFFERS | Should -Be '2048MB'
        $sized.JIM_DB_EFFECTIVE_CACHE_SIZE | Should -Be '4096MB'
        $sized.JIM_DB_MAINTENANCE_WORK_MEM | Should -Be '512MB'
        $sized.JIM_DB_WORK_MEM | Should -Be '10MB'
        $sized.JIM_DB_SHM_SIZE | Should -Be '2560mb'
    }

    It 'caps shared_buffers at 8 GB and maintenance_work_mem at 2 GB on a large host' {
        $sized = Get-LabPostgresMemory -MemoryMB 65536

        $sized.JIM_DB_SHARED_BUFFERS | Should -Be '8192MB'
        $sized.JIM_DB_MAINTENANCE_WORK_MEM | Should -Be '2048MB'
        $sized.JIM_DB_WORK_MEM | Should -Be '95MB'
    }

    It 'keeps work_mem at PostgreSQL''s own default of 4 MB at least, on a small host' {
        (Get-LabPostgresMemory -MemoryMB 2048).JIM_DB_WORK_MEM | Should -Be '4MB'
    }
}

Describe 'Test-LabVersionAtMost' {
    It 'compares release numbers numerically, not as text' {
        Test-LabVersionAtMost -Version '0.9.0' -Limit '0.16.0' | Should -BeTrue
        Test-LabVersionAtMost -Version '0.16.0' -Limit '0.16.0' | Should -BeTrue
        Test-LabVersionAtMost -Version '0.16.1' -Limit '0.16.0' | Should -BeFalse
        Test-LabVersionAtMost -Version '1.0.0' -Limit '0.16.0' | Should -BeFalse
    }

    It 'reads a lab build''s version by its release number, and a leading v' {
        Test-LabVersionAtMost -Version '0.16.1-lab.f9ad79b' -Limit '0.16.0' | Should -BeFalse
        Test-LabVersionAtMost -Version 'v0.16.0' -Limit '0.16.0' | Should -BeTrue
    }
}

Describe 'Get-LabNextVersion' {
    It 'is the next patch release' {
        Get-LabNextVersion -Version '0.16.0' | Should -Be '0.16.1'
        Get-LabNextVersion -Version 'v0.9.9' | Should -Be '0.9.10'
    }
}

Describe 'ConvertTo-LabRootlessCommand' {
    It 'runs systemctl and podman as the rootless helpers do, as Running on Podman says' {
        ConvertTo-LabRootlessCommand -Command 'systemctl stop jim.service' | Should -Be 'jim-systemctl stop jim.service'
        ConvertTo-LabRootlessCommand -Command "systemctl restart jim-database.service`nsystemctl start jim.service" |
            Should -Be "jim-systemctl restart jim-database.service`njim-systemctl start jim.service"
        ConvertTo-LabRootlessCommand -Command 'for f in docker-images/*.tar; do podman load < "$f"; done' |
            Should -Be 'for f in docker-images/*.tar; do jim-podman load < "$f"; done'
        ConvertTo-LabRootlessCommand -Command 'sudo podman exec jim-database-postgres pg_dump' |
            Should -Be 'jim-podman exec jim-database-postgres pg_dump'
    }

    It 'leaves alone a podman that is not a command, such as the bundle''s podman folder' {
        ConvertTo-LabRootlessCommand -Command 'cp podman/jim.yaml podman/jim-database.yaml setup.sh /opt/jim/' |
            Should -Be 'cp podman/jim.yaml podman/jim-database.yaml setup.sh /opt/jim/'
        ConvertTo-LabRootlessCommand -Command 'jim-systemctl start jim.service' | Should -Be 'jim-systemctl start jim.service'
    }
}

Describe 'ConvertTo-LabMegabytes' {
    It 'reads PostgreSQL''s sizes in any of its units, as SHOW prints them' {
        ConvertTo-LabMegabytes '2995MB' | Should -Be 2995
        ConvertTo-LabMegabytes '3GB' | Should -Be 3072
        ConvertTo-LabMegabytes '131072kB' | Should -Be 128
        ConvertTo-LabMegabytes '1TB' | Should -Be 1048576
    }

    It 'fails on a size it cannot read' {
        { ConvertTo-LabMegabytes '8gb' } | Should -Throw '*8gb*'
    }
}

Describe 'Get-LabImageNameToDrop' {
    It 'returns every name but the one the installer keeps for rolling back, as a tag takeover leaves the image' {
        Get-LabImageNameToDrop -Name @('postgres:18.6', 'postgres:jim-previous', 'postgres@sha256:' + ('a' * 64)) |
            Should -Be @('postgres:18.6', 'postgres@sha256:' + ('a' * 64))
    }

    It 'keeps the name however Docker spells its registry' {
        Get-LabImageNameToDrop -Name @('docker.io/library/postgres:18.6', 'docker.io/library/postgres:jim-previous') |
            Should -Be @('docker.io/library/postgres:18.6')
    }

    It 'returns nothing when the kept name is the only one' {
        @(Get-LabImageNameToDrop -Name @('postgres:jim-previous')).Count | Should -Be 0
    }

    It 'returns nothing when the image was not kept, rather than strip it of every name' {
        @(Get-LabImageNameToDrop -Name @('postgres:18.6')).Count | Should -Be 0
    }
}

Describe 'Get-LabSetupMessage' {
    BeforeAll {
        $script:output = @(
            "`e[0;34m`e[1m[INFO]`e[0m Checking prerequisites..."
            "`e[0;32m`e[1m[OK]`e[0m   All prerequisites met"
            "`e[1;33m`e[1m[WARN]`e[0m JIM_DB_SHARED_BUFFERS is 3000MB, more than half this host's 5.7 GB of memory"
            '  a continuation line'
            '[ERR]  JIM_DB_SHARED_BUFFERS is 64GB, which this host cannot give'
        )
    }

    It 'returns the installer''s messages at a level, without colour or label' {
        Get-LabSetupMessage -Line $output -Level WARN |
            Should -Be @("JIM_DB_SHARED_BUFFERS is 3000MB, more than half this host's 5.7 GB of memory")
    }

    It 'reads messages written without colour' {
        Get-LabSetupMessage -Line $output -Level ERR | Should -Be @('JIM_DB_SHARED_BUFFERS is 64GB, which this host cannot give')
    }

    It 'reads a message printed after a question, on the question''s line' {
        $line = "Overwrite configuration? [y/N]: `e[0;34m`e[1m[INFO]`e[0m Aborting. Existing installation left untouched."

        Get-LabSetupMessage -Line $line -Level INFO | Should -Be @('Aborting. Existing installation left untouched.')
    }

    It 'returns nothing when there is no message at the level' {
        Get-LabSetupMessage -Line @('[OK]   done') -Level ERR | Should -BeNullOrEmpty
    }
}

Describe 'Compare-LabFingerprint' {
    It 'returns nothing for two fingerprints that are the same' {
        Compare-LabFingerprint -Before @('a1 .env', 'jim.web image') -After @('a1 .env', 'jim.web image') | Should -BeNullOrEmpty
    }

    It 'returns what went and what came, in the order of the fingerprint' {
        $before = @('a1 .env', 'b2 docker-compose.yml', 'jim.web image:1')
        $after = @('a1 .env', 'c3 docker-compose.yml', 'jim.web image:1', '.before-setup')

        Compare-LabFingerprint -Before $before -After $after |
            Should -Be @('- b2 docker-compose.yml', '+ c3 docker-compose.yml', '+ .before-setup')
    }

    It 'counts an empty fingerprint as one' {
        Compare-LabFingerprint -Before @() -After @('x') | Should -Be @('+ x')
    }
}

Describe 'Online cells' {
    BeforeAll {
        function New-OnlineMatrix {
            $matrix = New-TestMatrix
            $matrix.Cells += @{ Name = 'u24-docker-on'; Image = 'u24-docker'; Runtime = 'docker'; Network = 'online'; Scenario = 'Install'; MemoryGiB = 6; Tags = @('docker', 'install', 'online') }
            $matrix
        }
    }

    It 'accepts an online install or upgrade cell tagged online' {
        $matrix = New-OnlineMatrix
        Test-LabMatrix -Matrix $matrix | Should -BeNullOrEmpty
        $matrix.Cells[2].Scenario = 'Upgrade'
        $matrix.Cells[2].MemoryGiB = 12
        Test-LabMatrix -Matrix $matrix | Should -BeNullOrEmpty
    }

    It 'names an online cell without the online tag, which no run would take' {
        $matrix = New-OnlineMatrix
        $matrix.Cells[2].Tags = @('docker', 'install')
        Test-LabMatrix -Matrix $matrix | Should -Match "^u24-docker-on: .*online"
    }

    It 'names an air-gapped cell with the online tag' {
        $matrix = New-TestMatrix
        $matrix.Cells[0].Tags += 'online'
        Test-LabMatrix -Matrix $matrix | Should -Match "^u24-docker-ag: .*online"
    }

    It 'names an online cell whose scenario is not Install or Upgrade' {
        $matrix = New-OnlineMatrix
        $matrix.Cells[2].Scenario = 'Soak'
        Test-LabMatrix -Matrix $matrix | Should -Match "^u24-docker-on: .*Install or Upgrade"
    }

    It 'leaves online cells out of a run that does not ask for them, by name or wildcard' {
        $cells = (New-OnlineMatrix).Cells
        (Select-LabCell -Cell $cells).Name | Should -Be @('u24-docker-ag', 'alma-podrl-ag')
        (Select-LabCell -Cell $cells -Name 'u24-*').Name | Should -Be @('u24-docker-ag')
        (Select-LabCell -Cell $cells -Tag 'docker').Name | Should -Be @('u24-docker-ag')
    }

    It 'takes online cells when the online tag is given' {
        $cells = (New-OnlineMatrix).Cells
        (Select-LabCell -Cell $cells -Tag 'online').Name | Should -Be @('u24-docker-on')
        (Select-LabCell -Cell $cells -Tag 'online', 'docker').Name | Should -Be @('u24-docker-on')
    }
}

Describe 'Select-LabReleaseTag' {
    BeforeAll {
        $script:releases = @(
            [pscustomobject]@{ tag_name = 'v0.18.0-rc.1'; draft = $false; prerelease = $true; published_at = '2026-11-02T00:00:00Z' }
            [pscustomobject]@{ tag_name = 'v0.16.0'; draft = $false; prerelease = $false; published_at = '2026-09-30T09:23:56Z' }
            [pscustomobject]@{ tag_name = 'v0.18.0'; draft = $true; prerelease = $false; published_at = $null }
            [pscustomobject]@{ tag_name = 'v0.17.0'; draft = $false; prerelease = $false; published_at = '2026-10-29T18:55:11Z' }
            [pscustomobject]@{ tag_name = 'v0.15.0'; draft = $false; prerelease = $false; published_at = '2026-09-23T10:58:16Z' }
        )
    }

    It 'returns the latest published release, ignoring drafts and pre-releases' {
        Select-LabReleaseTag -Release $releases | Should -Be 'v0.17.0'
    }

    It 'returns the release before it with -Skip 1' {
        Select-LabReleaseTag -Release $releases -Skip 1 | Should -Be 'v0.16.0'
    }

    It 'fails when there are not enough releases' {
        { Select-LabReleaseTag -Release $releases -Skip 3 } | Should -Throw '*3 published releases*'
    }
}

Describe 'ConvertTo-LabPinnedInstaller' {
    It 'points an installer that downloads the latest release at its own release instead' {
        $script = @(
            'GITHUB_REPO="TetronIO/JIM"'
            'GITHUB_API_URL="https://api.github.com/repos/${GITHUB_REPO}/releases/latest"'
            'RELEASE_DOWNLOAD_BASE="https://github.com/${GITHUB_REPO}/releases/latest/download"'
        ) -join "`n"
        $pinned = ConvertTo-LabPinnedInstaller -Script $script -Tag 'v0.16.0'
        $pinned | Should -Match ([regex]::Escape('GITHUB_API_URL="https://api.github.com/repos/${GITHUB_REPO}/releases/tags/v0.16.0"'))
        $pinned | Should -Match ([regex]::Escape('RELEASE_DOWNLOAD_BASE="https://github.com/${GITHUB_REPO}/releases/download/v0.16.0"'))
        $pinned | Should -Not -Match 'latest'
    }

    It 'fails on an installer it cannot pin, rather than installing the latest release unnoticed' {
        { ConvertTo-LabPinnedInstaller -Script 'echo nothing to pin' -Tag 'v0.16.0' } | Should -Throw '*GITHUB_API_URL*'
    }
}

Describe 'ConvertTo-LabPodWithHostFolder' {
    BeforeAll {
        $repo = Join-Path $PSScriptRoot '..' '..' '..' '..' '..'
        $pod = Get-Content -Raw (Join-Path $repo 'deploy' 'podman' 'jim.yaml')
        $snippet = & (Join-Path $PSScriptRoot '..' '..' 'Get-DocumentedCommand.ps1') `
            -Path (Join-Path $repo 'docs' 'connectors' 'jim-file-connector.md') -Heading 'On Podman' -Block 1
    }

    It 'reads the folder the File Connector guide mounts, and where' {
        $result = ConvertTo-LabPodWithHostFolder -Pod $pod -Snippet $snippet

        $result.HostPath | Should -Be '/mnt/hr-extracts'
        $result.MountPath | Should -Be '/connector-files/hr-input'
    }

    It 'mounts it in the worker and web containers, beside the connector files volume, and nowhere else' {
        $result = ConvertTo-LabPodWithHostFolder -Pod $pod -Snippet $snippet

        ([regex]::Matches($result.Pod, '(?m)^\s+- \{ name: hr-extracts, mountPath: /connector-files/hr-input \}$')).Count | Should -Be 2
        $result.Pod | Should -Match '(?ms)- name: web\b.*?mountPath: /connector-files \}\r?\n\s+- \{ name: hr-extracts, mountPath: /connector-files/hr-input \}'
        $result.Pod | Should -Match '(?ms)- name: worker\b.*?mountPath: /connector-files \}\r?\n\s+- \{ name: hr-extracts, mountPath: /connector-files/hr-input \}'
        $result.Pod | Should -Not -Match '(?ms)- name: scheduler\b.*hr-extracts, mountPath'
    }

    It 'adds the host folder to the pod''s volumes, as a hostPath' {
        $result = ConvertTo-LabPodWithHostFolder -Pod $pod -Snippet $snippet

        $result.Pod | Should -Match '(?m)^    - name: hr-extracts\r?\n      hostPath: \{ path: /mnt/hr-extracts, type: Directory \}$'
        ($result.Pod -split "`n").Count | Should -Be ((($pod -split "`n").Count) + 4)
    }

    It 'stops when the pod file no longer has the connector files volume to mount beside' {
        { ConvertTo-LabPodWithHostFolder -Pod ($pod -replace 'mountPath: /connector-files \}', 'mountPath: /files }') -Snippet $snippet } |
            Should -Throw '*jim-connector-files*'
    }

    It 'stops when the guide no longer gives a hostPath volume' {
        { ConvertTo-LabPodWithHostFolder -Pod $pod -Snippet ($snippet -replace 'hostPath:', 'emptyDir:') } | Should -Throw '*hostPath*'
    }
}

Describe 'Get-LabManagedVeth' {
    # nmcli -t -f DEVICE,TYPE,STATE device, as a rootful Podman host on RHEL prints it.
    It 'returns nothing when every veth is unmanaged' {
        $lines = @('eth0:ethernet:connected', 'podman1:bridge:unmanaged', 'veth0a1b2c3:ethernet:unmanaged', 'veth9f8e7d6:ethernet:unmanaged', 'lo:loopback:unmanaged')
        $result = Get-LabManagedVeth -Line $lines
        $result.Veths | Should -Be 2
        @($result.Managed).Count | Should -Be 0
    }

    It 'returns each veth NetworkManager manages, as #2009 did' {
        $lines = @('eth0:ethernet:connected', 'veth0a1b2c3:ethernet:connecting (getting IP configuration)', 'veth9f8e7d6:ethernet:unmanaged')
        $result = Get-LabManagedVeth -Line $lines
        $result.Veths | Should -Be 2
        $result.Managed | Should -Be @('veth0a1b2c3:ethernet:connecting (getting IP configuration)')
    }

    It 'counts no veth when the pods have none' {
        (Get-LabManagedVeth -Line @('eth0:ethernet:connected', 'lo:loopback:unmanaged')).Veths | Should -Be 0
    }
}

Describe 'Test-LabBootFinished' {
    It 'is finished once systemd is <System> and cloud-init is done' -ForEach @(@{ System = 'running' }, @{ System = 'degraded' }) {
        Test-LabBootFinished -SystemState $System -SystemExitCode 0 -CloudInit 'status: done' -CloudInitExitCode 0 | Should -BeTrue
    }

    It 'is not finished while systemd says <System>' -ForEach @(@{ System = 'starting' }, @{ System = 'initializing' }, @{ System = 'stopping' }) {
        Test-LabBootFinished -SystemState $System -SystemExitCode 1 -CloudInit 'status: done' -CloudInitExitCode 0 | Should -BeFalse
    }

    It 'is finished when cloud-init is done with recoverable errors (exit code 2)' {
        Test-LabBootFinished -SystemState 'running' -SystemExitCode 0 -CloudInit 'status: done' -CloudInitExitCode 2 | Should -BeTrue
    }

    It 'is not finished when the wait for cloud-init was cut off, as by the VM rebooting' {
        # AlmaLinux VMs reboot once on their first boot; a helper VM's agent answered in the first boot, the wait for
        # cloud-init ended with the reboot, and the lab started work on a VM that was about to go down.
        Test-LabBootFinished -SystemState 'running' -SystemExitCode 0 -CloudInit 'Error: LXD VM agent is not currently running' -CloudInitExitCode 255 |
            Should -BeFalse
    }

    It 'is not finished while cloud-init says <Status>' -ForEach @(@{ Status = 'status: running' }, @{ Status = 'status: not started' }, @{ Status = '' }) {
        Test-LabBootFinished -SystemState 'running' -SystemExitCode 0 -CloudInit $Status -CloudInitExitCode 0 | Should -BeFalse
    }

    It 'is not finished when the agent did not answer the systemd question' {
        Test-LabBootFinished -SystemState 'Error: LXD VM agent is not currently running (running)' -SystemExitCode 255 -CloudInit 'status: done' -CloudInitExitCode 0 |
            Should -BeFalse
    }
}

Describe 'Test-LabRhelFamily' {
    It 'is true for <Os>' -ForEach @(
        @{ Os = 'AlmaLinux 9' }, @{ Os = 'CentOS Stream 10' }, @{ Os = 'Rocky Linux 9' }, @{ Os = 'Red Hat Enterprise Linux 10' }
    ) {
        Test-LabRhelFamily -Os $Os | Should -BeTrue
    }

    It 'is false for <Os>' -ForEach @(@{ Os = 'Ubuntu 24.04' }, @{ Os = 'AlmaLinuxish' }, @{ Os = '' }) {
        Test-LabRhelFamily -Os $Os | Should -BeFalse
    }
}

Describe 'Test-LabMatrix for Ansible cells' {
    BeforeAll {
        function New-AnsibleMatrix {
            $matrix = New-TestMatrix
            $matrix.Cells[1].Scenario = 'Ansible'
            $matrix
        }
    }

    It 'accepts Podman on a RHEL-family host, rootful or rootless' {
        Test-LabMatrix -Matrix (New-AnsibleMatrix) | Should -BeNullOrEmpty
        $matrix = New-AnsibleMatrix
        $matrix.Cells[1].Rootless = $false
        Test-LabMatrix -Matrix $matrix | Should -BeNullOrEmpty
    }

    It 'names an Ansible cell on Docker, which the page does not cover' {
        $matrix = New-AnsibleMatrix
        $matrix.Cells[1].Runtime = 'docker'
        $matrix.Cells[1].Remove('Rootless')
        Test-LabMatrix -Matrix $matrix | Should -Be @('alma-podrl-ag: an Ansible cell is Podman on RHEL, as Deploying on RHEL with Ansible covers')
    }

    It 'names an Ansible cell on Ubuntu, which the page does not cover' {
        $matrix = New-AnsibleMatrix
        $matrix.Images['u24-podman'] = @{ Image = 'jimlab/u24-podman'; Os = 'Ubuntu 24.04' }
        $matrix.Cells[1].Image = 'u24-podman'
        Test-LabMatrix -Matrix $matrix | Should -Be @('alma-podrl-ag: an Ansible cell is Podman on RHEL, as Deploying on RHEL with Ansible covers')
    }
}

Describe 'Test-LabMatrix for FileConnector cells' {
    BeforeAll {
        function New-FileConnectorMatrix {
            $matrix = New-TestMatrix
            $matrix.Cells[1].Scenario = 'FileConnector'
            $matrix
        }
    }

    It 'accepts Podman on a RHEL-family host, rootful or rootless' {
        Test-LabMatrix -Matrix (New-FileConnectorMatrix) | Should -BeNullOrEmpty
        $matrix = New-FileConnectorMatrix
        $matrix.Cells[1].Rootless = $false
        Test-LabMatrix -Matrix $matrix | Should -BeNullOrEmpty
    }

    It 'names a FileConnector cell on Docker or Ubuntu, which it does not cover' {
        $matrix = New-FileConnectorMatrix
        $matrix.Cells[1].Runtime = 'docker'
        $matrix.Cells[1].Remove('Rootless')
        Test-LabMatrix -Matrix $matrix | Should -Be @('alma-podrl-ag: a FileConnector cell is Podman on RHEL, as the File Connector guide''s On Podman covers, with SELinux')
    }
}

Describe 'ConvertTo-LabAnsiblePlaybook' {
    BeforeAll {
        $page = Join-Path $PSScriptRoot '..' '..' '..' '..' '..' 'docs' 'administration' 'deploying-with-ansible.md'
        $getCommand = Join-Path $PSScriptRoot '..' '..' 'Get-DocumentedCommand.ps1'
        $playbook = & $getCommand -Path $page -Heading 'The Playbook'
        $rootless = & $getCommand -Path $page -Heading 'Rootless'
    }

    It 'returns the page''s playbook as it is, for a rootful JIM' {
        ConvertTo-LabAnsiblePlaybook -Playbook $playbook | Should -BeExactly $playbook
    }

    It 'adds the account to the play''s vars, for a rootless JIM' {
        $result = ConvertTo-LabAnsiblePlaybook -Playbook $playbook -Rootless $rootless

        $result | Should -Match '(?m)^  vars:\r?\n    podman_run_as_user: jim\r?\n    podman_run_as_group: jim\r?\n'
        ([regex]::Matches($result, '(?m)^  vars:')).Count | Should -Be 1
        $result | Should -Not -Match 'the rest as above'
    }

    It 'runs the rootless pre_tasks before the play''s own, in one pre_tasks list' {
        $result = ConvertTo-LabAnsiblePlaybook -Playbook $playbook -Rootless $rootless

        ([regex]::Matches($result, '(?m)^  pre_tasks:')).Count | Should -Be 1
        $account = $result.IndexOf('- name: Create the account that runs JIM')
        $threshold = $result.IndexOf('- name: Apply the port threshold')
        $networkManager = $result.IndexOf('- name: Keep NetworkManager off Podman''s interfaces')
        $account | Should -BeGreaterThan $result.IndexOf('  pre_tasks:')
        $threshold | Should -BeGreaterThan $account
        $networkManager | Should -BeGreaterThan $threshold
        $result | Should -Match '(?m)^      when: jim_sysctl\.changed$'
    }

    It 'keeps everything else the playbook sets' {
        $result = ConvertTo-LabAnsiblePlaybook -Playbook $playbook -Rootless $rootless

        foreach ($line in @('    podman_secrets:', '    podman_quadlet_specs:', '    podman_firewall:', '    - redhat.rhel_system_roles.podman', '  post_tasks:')) {
            $result | Should -Match ('(?m)^' + [regex]::Escape($line) + '$')
        }
    }

    It 'turns off pulling the images, for an air-gapped server, as the playbook''s own comment says' {
        $result = ConvertTo-LabAnsiblePlaybook -Playbook $playbook -AirGapped

        $result | Should -Match '(?m)^    podman_pull_image: false$'
        $result | Should -Not -Match '(?m)^\s*# podman_pull_image: false'
    }

    It 'stops when the playbook no longer offers to turn off pulling, so a changed page is noticed' {
        { ConvertTo-LabAnsiblePlaybook -Playbook ($playbook -replace '(?m)^\s*# podman_pull_image: false.*\r?\n', '') -AirGapped } |
            Should -Throw '*podman_pull_image*'
    }

    It 'stops when the page''s blocks no longer have the shape it merges, so a changed page is noticed' {
        { ConvertTo-LabAnsiblePlaybook -Playbook ($playbook -replace '(?m)^  pre_tasks:', '  tasks:') -Rootless $rootless } |
            Should -Throw '*pre_tasks*'
        { ConvertTo-LabAnsiblePlaybook -Playbook $playbook -Rootless ($rootless -replace '(?m)^  vars:', '  variables:') } |
            Should -Throw '*vars*'
    }
}

Describe 'ConvertTo-LabAnsibleCommand' {
    It 'runs the page''s command with the lab''s inventory and playbook, reading the vault password from a file' {
        ConvertTo-LabAnsibleCommand -Command 'ansible-playbook -i <inventory> <playbook>.yml --ask-vault-pass' `
            -Inventory 'inventory' -Playbook 'jim' -VaultPasswordFile 'vault-pass' |
            Should -BeExactly 'ansible-playbook -i inventory jim.yml --vault-password-file vault-pass'
    }

    It 'takes the command from the page' {
        $page = Join-Path $PSScriptRoot '..' '..' '..' '..' '..' 'docs' 'administration' 'deploying-with-ansible.md'
        $command = ((Get-Content -Raw $page) | Select-String '`(ansible-playbook [^`]+)`').Matches[0].Groups[1].Value

        ConvertTo-LabAnsibleCommand -Command $command -Inventory 'inventory' -Playbook 'jim' -VaultPasswordFile 'vault-pass' |
            Should -BeExactly 'ansible-playbook -i inventory jim.yml --vault-password-file vault-pass'
    }

    It 'stops when the command no longer asks for the vault password, or names its files differently' {
        { ConvertTo-LabAnsibleCommand -Command 'ansible-playbook -i <inventory> <playbook>.yml' -Inventory 'i' -Playbook 'p' -VaultPasswordFile 'v' } |
            Should -Throw '*--ask-vault-pass*'
        { ConvertTo-LabAnsibleCommand -Command 'ansible-playbook -i hosts site.yml --ask-vault-pass' -Inventory 'i' -Playbook 'p' -VaultPasswordFile 'v' } |
            Should -Throw '*<inventory>*'
    }
}

Describe 'ConvertTo-LabPodmanConfig' {
    BeforeAll {
        $config = @'
data:
  JIM_DB_HOSTNAME: jim-database
  JIM_SSO_AUTHORITY: ""
  JIM_SSO_CLIENT_ID: ""
  JIM_SSO_CLAIM_TYPE: sub
  JIM_SSO_INITIAL_ADMIN: ""
'@
    }

    It 'fills in the settings given, quoted' {
        $result = ConvertTo-LabPodmanConfig -Config $config -Setting @{
            JIM_SSO_AUTHORITY = 'http://10.78.0.1:8180/realms/jim'; JIM_SSO_CLIENT_ID = 'jim-web'; JIM_SSO_INITIAL_ADMIN = '0001'
        }

        $result | Should -Match '(?m)^  JIM_SSO_AUTHORITY: "http://10\.78\.0\.1:8180/realms/jim"$'
        $result | Should -Match '(?m)^  JIM_SSO_CLIENT_ID: "jim-web"$'
        $result | Should -Match '(?m)^  JIM_DB_HOSTNAME: jim-database$'
    }

    It 'replaces a setting the file already gives a value' {
        ConvertTo-LabPodmanConfig -Config $config -Setting @{ JIM_SSO_CLAIM_TYPE = 'oid'; JIM_SSO_AUTHORITY = 'a'; JIM_SSO_CLIENT_ID = 'b'; JIM_SSO_INITIAL_ADMIN = 'c' } |
            Should -Match '(?m)^  JIM_SSO_CLAIM_TYPE: "oid"$'
    }

    It 'stops when a setting is not in the file, or one the file leaves empty is not given' {
        { ConvertTo-LabPodmanConfig -Config $config -Setting @{ JIM_NOT_A_SETTING = 'x' } } | Should -Throw '*JIM_NOT_A_SETTING*'
        { ConvertTo-LabPodmanConfig -Config $config -Setting @{ JIM_SSO_AUTHORITY = 'a' } } | Should -Throw '*JIM_SSO_CLIENT_ID*'
    }
}

# A failed bundle build left no build log: the upload left out bundle/, where Build-LabBundle.ps1 writes it (#3359).
Describe 'The artefacts deploy-lab.yml uploads' {
    BeforeAll {
        $workflow = (Get-Content -LiteralPath (Join-Path $PSScriptRoot '..' '..' '..' '..' '..' '.github' 'workflows' 'deploy-lab.yml') -Raw) -replace "`r", ''
        $step = [regex]::Match($workflow, '(?ms)^      - name: Upload the run''s artefacts\s*$.*?(?=^      - name:|^      # |\z)').Value
        $script:uploadPaths = @([regex]::Match($step, '(?ms)^          path: \|\s*$\n(?<paths>(?:^            \S.*$\n?)+)').Groups['paths'].Value -split "`n" |
            ForEach-Object { $_.Trim() } | Where-Object { $_ })
    }

    It 'includes the bundle''s build log' {
        $uploadPaths | Should -Contain '${{ runner.temp }}/deployment-lab/'
        $uploadPaths | Where-Object { $_ -like '!*deployment-lab/bundle*' } | Should -BeNullOrEmpty
    }

    It 'leaves out the archives, the bundle among them' {
        $uploadPaths | Should -Contain '!${{ runner.temp }}/deployment-lab/**/*.tar.gz'
    }
}

# lxc stop can return while LXD is still finishing the stop, and a profile assign straight after it was refused (#3365).
Describe 'Invoke-LabLxcWhenFree' {
    BeforeEach {
        InModuleScope DeploymentLab {
            $script:lxcCalls = 0
            Mock Start-Sleep {}
        }
    }

    It 'tries again while LXD says the instance is busy, then returns lxc''s output' {
        InModuleScope DeploymentLab {
            Mock Invoke-LabLxc {
                $script:lxcCalls++
                if ($script:lxcCalls -le 2) {
                    throw 'lxc profile assign failed (exit 1): Error: Failed creating instance update operation: Instance is busy running a "stop" operation'
                }
                'assigned'
            }

            Invoke-LabLxcWhenFree -Arguments @('profile', 'assign', 'vm', 'default') | Should -Be 'assigned'
            $script:lxcCalls | Should -Be 3
            Should -Invoke Start-Sleep -Times 2 -Exactly
        }
    }

    It 'throws any other failure at once' {
        InModuleScope DeploymentLab {
            Mock Invoke-LabLxc { $script:lxcCalls++; throw 'lxc start vm failed (exit 1): Error: Instance not found' }

            { Invoke-LabLxcWhenFree -Arguments @('start', 'vm') } | Should -Throw '*Instance not found*'
            $script:lxcCalls | Should -Be 1
        }
    }

    It 'gives up after its attempts, with LXD''s answer' {
        InModuleScope DeploymentLab {
            Mock Invoke-LabLxc { $script:lxcCalls++; throw 'Error: Instance is busy running a "stop" operation' }

            { Invoke-LabLxcWhenFree -Arguments @('start', 'vm') -Attempts 4 } | Should -Throw '*Instance is busy*'
            $script:lxcCalls | Should -Be 4
        }
    }
}

# v1.1.1's bundle was published truncated, and the lab's cached copy would have failed every later run (#3384).
Describe 'Get-LabReleaseBundle' -Skip:(-not (Get-Command sha256sum -ErrorAction SilentlyContinue)) {
    BeforeEach {
        $script:cache = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        $script:folder = Join-Path $cache 'releases' 'v1.2.3'
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
        InModuleScope DeploymentLab {
            $script:published = 'the whole bundle'
            $script:downloads = [System.Collections.Generic.List[string]]::new()
            Mock Invoke-RestMethod {
                [pscustomobject]@{
                    tag_name = 'v1.2.3'
                    assets   = @('jim-release-1.2.3.tar.gz', 'jim-release-1.2.3.tar.gz.sha256' | ForEach-Object {
                            [pscustomobject]@{ name = $_; browser_download_url = "https://example.invalid/$_" }
                        })
                }
            }
            Mock Invoke-WebRequest {
                $script:downloads.Add(($Uri -split '/')[-1])
                $text = if ($Uri -like '*.sha256') {
                    $bytes = [Text.Encoding]::UTF8.GetBytes('the whole bundle')
                    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant() + "  jim-release-1.2.3.tar.gz`n"
                }
                else { $script:published }
                [IO.File]::WriteAllText($OutFile, $text)
            }
        }
    }

    It 'downloads the bundle again when the cached copy fails its checksum' {
        [IO.File]::WriteAllText((Join-Path $folder 'jim-release-1.2.3.tar.gz'), 'the whole')
        InModuleScope DeploymentLab -Parameters @{ Cache = $cache } {
            $path = Get-LabReleaseBundle -CachePath $Cache -Tag 'v1.2.3'
            [IO.File]::ReadAllText($path) | Should -Be 'the whole bundle'
            @($script:downloads | Where-Object { $_ -like '*.tar.gz' }).Count | Should -Be 1
        }
    }

    It 'uses a sound cached copy without downloading it again' {
        InModuleScope DeploymentLab -Parameters @{ Cache = $cache } {
            Get-LabReleaseBundle -CachePath $Cache -Tag 'v1.2.3' | Out-Null
            $script:downloads.Clear()
            Get-LabReleaseBundle -CachePath $Cache -Tag 'v1.2.3' | Should -Exist
            $script:downloads.Count | Should -Be 0
        }
    }

    It 'stops when the published bundle itself is broken, and keeps none of it' {
        InModuleScope DeploymentLab -Parameters @{ Cache = $cache } {
            $script:published = 'the whole'
            { Get-LabReleaseBundle -CachePath $Cache -Tag 'v1.2.3' } | Should -Throw '*does not match its published checksum*'
        }
        Join-Path $folder 'jim-release-1.2.3.tar.gz' | Should -Not -Exist
    }
}

Describe 'Set-LabVmProfile' {
    It 'assigns the profiles once a busy stop has finished, then starts the VM' {
        InModuleScope DeploymentLab {
            $script:lxcLog = [System.Collections.Generic.List[string]]::new()
            $script:assignTries = 0
            Mock Start-Sleep {}
            Mock Wait-LabVm {}
            Mock Invoke-LabLxc {
                if ($Arguments[0] -eq 'profile') {
                    $script:assignTries++
                    if ($script:assignTries -eq 1) { throw 'Error: Instance is busy running a "stop" operation' }
                }
                $script:lxcLog.Add($Arguments -join ' ')
            }

            Set-LabVmProfile -Name 'vm' -Profile 'default', 'jimlab-proxy'

            $script:lxcLog | Should -Be @('stop vm --timeout 180', 'profile assign vm default,jimlab-proxy', 'start vm')
            Should -Invoke Wait-LabVm -Times 1 -Exactly
        }
    }
}

# A run queued while the host was off starts as soon as it boots, before Keycloak answers (#3388).
Describe 'The lab host check deploy-lab.yml runs' {
    BeforeAll {
        $workflow = (Get-Content -LiteralPath (Join-Path $PSScriptRoot '..' '..' '..' '..' '..' '.github' 'workflows' 'deploy-lab.yml') -Raw) -replace "`r", ''
        $run = [regex]::Match($workflow, '(?ms)^      - name: Check the lab host\s*$\n        run: \|\n(?<script>(?:(?:          [^\n]*)?\n)+)').Groups['script'].Value
        $script:check = Join-Path $TestDrive 'check-lab-host.ps1'
        Set-Content -LiteralPath $check -Value ($run -replace '(?m)^          ', '')

        # The host's commands: a healthy LXD, and an identity provider that answers from its $AnswersFrom-th request.
        function Invoke-LabHostCheck([int]$AnswersFrom) {
            # A table, not $script: variables: in a stub, $script: means the script calling it.
            $idp = @{ Requests = 0; AnswersFrom = $AnswersFrom }
            function lxc {
                $global:LASTEXITCODE = 0
                if ($args[0] -eq 'image') { 1..6 | ForEach-Object { "jimlab/image$_" } }
            }
            function curl {
                $idp.Requests++
                if ($idp.Requests -ge $idp.AnswersFrom) { '{"realm":"jim"}' }
            }
            function Start-Sleep { }
            $global:LASTEXITCODE = 0
            $output = & $check 6>&1 | Out-String
            [pscustomobject]@{ ExitCode = $global:LASTEXITCODE; Output = $output }
        }
    }

    It 'waits for an identity provider that is still starting' {
        $result = Invoke-LabHostCheck -AnswersFrom 5

        $result.ExitCode | Should -Be 0
        $result.Output | Should -Not -Match '::error'
    }

    It 'gives up on an identity provider that never answers, naming both addresses' {
        $result = Invoke-LabHostCheck -AnswersFrom ([int]::MaxValue)

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match '10\.77\.0\.1:8180'
        $result.Output | Should -Match '10\.78\.0\.1:8180'
    }
}
