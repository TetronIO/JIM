# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for test/ci/fips/FipsCheckHelpers.ps1.

.DESCRIPTION
    The helpers the FIPS-mode check reads its evidence with: which OpenSSL providers a container has active, which
    log lines it must fail on, and the forms and cookies of the sign-in it drives without a browser. Each is fed the
    text the real thing produced when the check was first run against the development stack.
#>

BeforeAll {
    . (Join-Path $PSScriptRoot '..' 'FipsCheckHelpers.ps1')
}

Describe 'Get-OpenSslProvider' {
    It 'reads each provider''s id, name and status from openssl list -providers' {
        $listing = @(
            'Providers:'
            '  base'
            '    name: OpenSSL Base Provider'
            '    version: 3.5.5'
            '    status: active'
            '  fips'
            '    name: OpenSSL FIPS Provider'
            '    version: 3.1.2'
            '    status: active'
        ) -join "`n"

        $providers = @(Get-OpenSslProvider -Listing $listing)

        $providers.Count | Should -Be 2
        $providers[1].Id | Should -Be 'fips'
        $providers[1].Name | Should -Be 'OpenSSL FIPS Provider'
        $providers[1].Version | Should -Be '3.1.2'
        $providers[1].Status | Should -Be 'active'
    }

    It 'reads the default provider of a container that is not in FIPS mode' {
        $listing = "Providers:`n  default`n    name: OpenSSL Default Provider`n    version: 3.5.5`n    status: active"

        $providers = @(Get-OpenSslProvider -Listing $listing)

        $providers.Id | Should -Be @('default')
    }
}

Describe 'Test-FipsOnlyProvider' {
    It 'passes when the FIPS provider is active and only the base provider beside it' {
        $providers = @(
            [pscustomobject]@{ Id = 'base'; Name = 'OpenSSL Base Provider'; Status = 'active' }
            [pscustomobject]@{ Id = 'fips'; Name = 'OpenSSL FIPS Provider'; Status = 'active' }
        )

        (Test-FipsOnlyProvider -Provider $providers).Passed | Should -BeTrue
    }

    It 'fails when the default provider is active, since algorithms could then come from outside the module' {
        $providers = @(
            [pscustomobject]@{ Id = 'default'; Name = 'OpenSSL Default Provider'; Status = 'active' }
            [pscustomobject]@{ Id = 'fips'; Name = 'OpenSSL FIPS Provider'; Status = 'active' }
        )

        $result = Test-FipsOnlyProvider -Provider $providers

        $result.Passed | Should -BeFalse
        $result.Reason | Should -Match 'default'
    }

    It 'fails when no FIPS provider is active' {
        $providers = @([pscustomobject]@{ Id = 'default'; Name = 'OpenSSL Default Provider'; Status = 'active' })

        $result = Test-FipsOnlyProvider -Provider $providers

        $result.Passed | Should -BeFalse
        $result.Reason | Should -Match 'FIPS'
    }

    It 'fails when the FIPS provider is loaded but not active' {
        $providers = @(
            [pscustomobject]@{ Id = 'base'; Name = 'OpenSSL Base Provider'; Status = 'active' }
            [pscustomobject]@{ Id = 'fips'; Name = 'OpenSSL FIPS Provider'; Status = 'inactive' }
        )

        (Test-FipsOnlyProvider -Provider $providers).Passed | Should -BeFalse
    }
}

Describe 'Select-JimLogProblem' {
    It 'returns error and fatal lines from JIM''s log' {
        $lines = @(
            '[11:54:40 INF] The JIM Web has started'
            '[11:54:41 ERR] Failed to protect the value'
            '[11:54:42 FTL] Host terminated unexpectedly'
            '[11:54:43 WRN] Database connection is encrypted only if the database offers TLS'
        )

        Select-JimLogProblem -Line $lines | Should -Be @(
            '[11:54:41 ERR] Failed to protect the value'
            '[11:54:42 FTL] Host terminated unexpectedly'
        )
    }

    It 'returns the framework''s own fail and crit lines' {
        $lines = @(
            'info: Microsoft.Hosting.Lifetime[0]'
            'fail: Microsoft.AspNetCore.Server.Kestrel[13]'
            'crit: Microsoft.AspNetCore.Hosting.Diagnostics[6]'
        )

        Select-JimLogProblem -Line $lines | Should -Be @(
            'fail: Microsoft.AspNetCore.Server.Kestrel[13]'
            'crit: Microsoft.AspNetCore.Hosting.Diagnostics[6]'
        )
    }

    It 'returns nothing from a clean start' {
        $lines = @('[11:54:40 INF] Now listening on: http://0.0.0.0:8080', 'info: Microsoft.Hosting.Lifetime[0]')

        @(Select-JimLogProblem -Line $lines).Count | Should -Be 0
    }
}

Describe 'ConvertFrom-HtmlForm' {
    It 'reads the identity provider''s sign-in form by its id, decoding the action' {
        $html = @'
<html><body>
<form id="kc-register-form" action="http://localhost:8181/other" method="post"></form>
<form id="kc-form-login" onsubmit="login.disabled = true; return true;" action="http://localhost:8181/realms/jim/login-actions/authenticate?session_code=abc&amp;execution=e1&amp;client_id=jim-web&amp;tab_id=t1" method="post">
  <input tabindex="2" id="username" class="pf-c-form-control" name="username" value="" type="text" autofocus autocomplete="username" />
  <input tabindex="3" id="password" class="pf-c-form-control" name="password" type="password" autocomplete="current-password" />
  <input type="hidden" id="id-hidden-input" name="credentialId"/>
</form>
</body></html>
'@

        $form = ConvertFrom-HtmlForm -Html $html -Id 'kc-form-login'

        $form.Action | Should -Be 'http://localhost:8181/realms/jim/login-actions/authenticate?session_code=abc&execution=e1&client_id=jim-web&tab_id=t1'
        @($form.Fields.Keys) | Should -Be @('username', 'password', 'credentialId')
        $form.Fields['credentialId'] | Should -Be ''
    }

    It 'reads the first form and its hidden values when no id is given (the identity provider''s form_post response)' {
        $html = @'
<HTML><BODY onload="javascript:document.forms[0].submit()">
<FORM METHOD="POST" ACTION="http://localhost:5200/signin-oidc">
<INPUT TYPE="HIDDEN" NAME="code" VALUE="c0de.with-dots"/>
<INPUT TYPE="HIDDEN" NAME="state" VALUE="CfDJ8&#x2B;abc&#x3D;"/>
<INPUT TYPE="HIDDEN" NAME="iss" VALUE="http&#x3a;&#x2f;&#x2f;localhost&#x3a;8181&#x2f;realms&#x2f;jim"/>
<NOSCRIPT><INPUT name="continue" TYPE="SUBMIT" VALUE="CONTINUE" /></NOSCRIPT>
</FORM></BODY></HTML>
'@

        $form = ConvertFrom-HtmlForm -Html $html

        $form.Action | Should -Be 'http://localhost:5200/signin-oidc'
        $form.Fields['code'] | Should -Be 'c0de.with-dots'
        $form.Fields['state'] | Should -Be 'CfDJ8+abc='
        $form.Fields['iss'] | Should -Be 'http://localhost:8181/realms/jim'
    }

    It 'returns nothing when the page has no such form' {
        ConvertFrom-HtmlForm -Html '<html><body><p>We are sorry...</p></body></html>' -Id 'kc-form-login' | Should -BeNullOrEmpty
    }
}

Describe 'Update-CookieJar' {
    It 'keeps every cookie a response sets, the Secure ones included, since the check signs in over plain HTTP' {
        $jar = [ordered]@{}

        Update-CookieJar -Jar $jar -SetCookie @(
            'AUTH_SESSION_ID=abc.def; Version=1; Path=/realms/jim/; SameSite=None; Secure; HttpOnly'
            '.AspNetCore.Correlation.x=N; expires=Thu, 18 Dec 2026 12:15:00 GMT; path=/signin-oidc; samesite=none; httponly'
        )

        $jar['AUTH_SESSION_ID'] | Should -Be 'abc.def'
        $jar['.AspNetCore.Correlation.x'] | Should -Be 'N'
    }

    It 'replaces a cookie set again, and drops one the response expires' {
        $jar = [ordered]@{ 'a' = '1'; 'b' = '2'; 'c' = '3' }

        Update-CookieJar -Jar $jar -SetCookie @('a=10; path=/', 'b=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/', 'c=3; Max-Age=0')

        $jar['a'] | Should -Be '10'
        $jar.Contains('b') | Should -BeFalse
        $jar.Contains('c') | Should -BeFalse
    }

    It 'renders the jar as a Cookie header' {
        $jar = [ordered]@{ 'a' = '1'; 'b' = 'x=y' }

        Get-CookieHeader -Jar $jar | Should -Be 'a=1; b=x=y'
    }
}
