# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

<#
.SYNOPSIS
    Pester tests for System cmdlets.
#>

BeforeAll {
    $ModulePath = Join-Path $PSScriptRoot '..' 'JIM.psd1'
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
    Import-Module $ModulePath -Force
}

AfterAll {
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
}

Describe 'Get-JIMHealth' {

    Context 'Parameter Sets' {

        BeforeAll {
            $command = Get-Command Get-JIMHealth
        }

        It 'Should have a Health parameter set as default' {
            $command.DefaultParameterSet | Should -Be 'Health'
        }

        It 'Should have a Ready parameter set' {
            $command.ParameterSets.Name | Should -Contain 'Ready'
        }

        It 'Should have a Live parameter set' {
            $command.ParameterSets.Name | Should -Contain 'Live'
        }
    }

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Get-JIMHealth
        }

        It 'Should have an optional Url parameter' {
            $command.Parameters['Url'] | Should -Not -BeNullOrEmpty
        }

        It 'Url should not be mandatory' {
            $urlParam = $command.Parameters['Url']
            $mandatoryAttrs = $urlParam.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory }
            $mandatoryAttrs | Should -BeNullOrEmpty
        }

        It 'Should have a Ready switch parameter' {
            $command.Parameters['Ready'].SwitchParameter | Should -BeTrue
        }

        It 'Ready should be mandatory in Ready parameter set' {
            $readyParam = $command.Parameters['Ready']
            $readyParamSet = $readyParam.ParameterSets['Ready']
            $readyParamSet.IsMandatory | Should -BeTrue
        }

        It 'Should have a Live switch parameter' {
            $command.Parameters['Live'].SwitchParameter | Should -BeTrue
        }

        It 'Live should be mandatory in Live parameter set' {
            $liveParam = $command.Parameters['Live']
            $liveParamSet = $liveParam.ParameterSets['Live']
            $liveParamSet.IsMandatory | Should -BeTrue
        }
    }

    Context 'Does Not Require Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should not throw connection error when Url is provided' {
            # Should fail with a network error, not a connection error
            $err = $null
            Get-JIMHealth -Url "http://localhost:1" -ErrorAction SilentlyContinue -ErrorVariable err
            $err | Should -Not -BeNullOrEmpty
            $err[0].Exception.Message | Should -Not -BeLike '*Connect-JIM*'
        }
    }

    Context 'Help Documentation' {

        BeforeAll {
            $help = Get-Help Get-JIMHealth -Full
        }

        It 'Should have a synopsis' {
            $help.Synopsis | Should -Not -BeNullOrEmpty
        }

        It 'Should have examples' {
            $help.Examples.Example.Count | Should -BeGreaterThan 0
        }

        It 'Should document the Url parameter' {
            $help.Parameters.Parameter | Where-Object { $_.Name -eq 'Url' } | Should -Not -BeNullOrEmpty
        }
    }
}

Describe 'Get-JIMVersion' {

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Get-JIMVersion
        }

        It 'Should have an optional Url parameter' {
            $command.Parameters['Url'] | Should -Not -BeNullOrEmpty
        }

        It 'Url should not be mandatory' {
            $urlParam = $command.Parameters['Url']
            $mandatoryAttrs = $urlParam.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory }
            $mandatoryAttrs | Should -BeNullOrEmpty
        }

        It 'Should not have mandatory parameters' {
            $mandatoryParams = $command.Parameters.Values | Where-Object {
                $_.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory }
            }
            $mandatoryParams | Should -BeNullOrEmpty
        }
    }

    Context 'Does Not Require Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should not throw connection error when Url is provided' {
            $err = $null
            Get-JIMVersion -Url "http://localhost:1" -ErrorAction SilentlyContinue -ErrorVariable err
            $err | Should -Not -BeNullOrEmpty
            $err[0].Exception.Message | Should -Not -BeLike '*Connect-JIM*'
        }
    }

    Context 'Help Documentation' {

        BeforeAll {
            $help = Get-Help Get-JIMVersion -Full
        }

        It 'Should have a synopsis' {
            $help.Synopsis | Should -Not -BeNullOrEmpty
        }

        It 'Should have examples' {
            $help.Examples.Example.Count | Should -BeGreaterThan 0
        }

        It 'Should document the Url parameter' {
            $help.Parameters.Parameter | Where-Object { $_.Name -eq 'Url' } | Should -Not -BeNullOrEmpty
        }
    }
}

Describe 'Get-JIMAuthConfig' {

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Get-JIMAuthConfig
        }

        It 'Should have an optional Url parameter' {
            $command.Parameters['Url'] | Should -Not -BeNullOrEmpty
        }

        It 'Url should not be mandatory' {
            $urlParam = $command.Parameters['Url']
            $mandatoryAttrs = $urlParam.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory }
            $mandatoryAttrs | Should -BeNullOrEmpty
        }

        It 'Should not have mandatory parameters' {
            $mandatoryParams = $command.Parameters.Values | Where-Object {
                $_.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory }
            }
            $mandatoryParams | Should -BeNullOrEmpty
        }
    }

    Context 'Does Not Require Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should not throw connection error when Url is provided' {
            $err = $null
            Get-JIMAuthConfig -Url "http://localhost:1" -ErrorAction SilentlyContinue -ErrorVariable err
            $err | Should -Not -BeNullOrEmpty
            $err[0].Exception.Message | Should -Not -BeLike '*Connect-JIM*'
        }
    }

    Context 'Help Documentation' {

        BeforeAll {
            $help = Get-Help Get-JIMAuthConfig -Full
        }

        It 'Should have a synopsis' {
            $help.Synopsis | Should -Not -BeNullOrEmpty
        }

        It 'Should have examples' {
            $help.Examples.Example.Count | Should -BeGreaterThan 0
        }

        It 'Should document the Url parameter' {
            $help.Parameters.Parameter | Where-Object { $_.Name -eq 'Url' } | Should -Not -BeNullOrEmpty
        }
    }
}

Describe 'Get-JIMUserInfo' {

    Context 'Parameter Validation' {

        BeforeAll {
            $command = Get-Command Get-JIMUserInfo
        }

        It 'Should not have mandatory parameters' {
            $mandatoryParams = $command.Parameters.Values | Where-Object {
                $_.Attributes | Where-Object { $_ -is [System.Management.Automation.ParameterAttribute] -and $_.Mandatory }
            }
            $mandatoryParams | Should -BeNullOrEmpty
        }

        It 'Should not have a Url parameter' {
            $command.Parameters.Keys | Should -Not -Contain 'Url'
        }
    }

    Context 'Requires Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should throw when not connected' {
            { Get-JIMUserInfo -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Help Documentation' {

        BeforeAll {
            $help = Get-Help Get-JIMUserInfo -Full
        }

        It 'Should have a synopsis' {
            $help.Synopsis | Should -Not -BeNullOrEmpty
        }

        It 'Should have examples' {
            $help.Examples.Example.Count | Should -BeGreaterThan 0
        }
    }
}

Describe 'Get-JIMCertificateExpiry' {

    Context 'Module export' {

        It 'Is exported by the manifest' {
            (Get-Module JIM).ExportedFunctions.Keys | Should -Contain 'Get-JIMCertificateExpiry'
        }
    }

    Context 'Requires Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should throw when not connected' {
            { Get-JIMCertificateExpiry -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Output' {

        BeforeEach {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedEndpoint = $null
                # GET /api/v1/system/health as Invoke-JIMApi returns it: names already PascalCase.
                $script:healthResponse = [PSCustomObject]@{
                    Overall               = 'Healthy'
                    WebVersion            = '1.2.3'
                    GeneratedAt           = '2026-12-17T10:00:00Z'
                    Services              = @()
                    CertificatesCheckedAt = '2026-12-17T09:40:00Z'
                    Certificates          = @(
                        [PSCustomObject]@{
                            Certificate = 'WebServer'; Status = 'Within30Days'; Location = '/run/jim-tls/tls.crt'
                            Subject = 'CN=jim.example.org'; Issuer = 'CN=JIM certificate authority for jim.example.org, O=JIM'
                            NotAfter = '2027-01-10T00:00:00Z'; DaysRemaining = 23; Thumbprint = 'AB12'
                            IssuedByInstaller = $true; RenewalCommand = 'sudo /opt/jim/setup.sh --renew-certificate'
                            RenewalCommandAssumesDefaultLocation = $false; Reason = $null
                        },
                        [PSCustomObject]@{
                            Certificate = 'DatabaseServer'; Status = 'Unavailable'; Location = 'db.example.org:5432'
                            Subject = $null; Issuer = $null; NotAfter = $null; DaysRemaining = $null; Thumbprint = $null
                            IssuedByInstaller = $false; RenewalCommand = $null; RenewalCommandAssumesDefaultLocation = $false
                            Reason = 'Connection refused'
                        }
                    )
                }
            }
        }

        It 'Calls GET /api/v1/system/health' {
            InModuleScope JIM {
                Mock Invoke-JIMApi { $script:capturedEndpoint = $Endpoint; $script:healthResponse }

                Get-JIMCertificateExpiry | Out-Null

                $script:capturedEndpoint | Should -Be '/api/v1/system/health'
            }
        }

        It 'Emits one JIM.CertificateExpiry object per certificate, as the API returns it' {
            InModuleScope JIM {
                Mock Invoke-JIMApi { $script:healthResponse }

                $certificates = @(Get-JIMCertificateExpiry)

                $certificates.Count | Should -Be 2
                $certificates[0].PSObject.TypeNames[0] | Should -Be 'JIM.CertificateExpiry'
                $certificates.Certificate | Should -Be @('WebServer', 'DatabaseServer')
                $certificates[0].DaysRemaining | Should -Be 23
                $certificates[0].RenewalCommand | Should -Be 'sudo /opt/jim/setup.sh --renew-certificate'
                $certificates[1].Reason | Should -Be 'Connection refused'
            }
        }

        It 'Emits nothing when JIM has not yet read its certificates' {
            InModuleScope JIM {
                $script:healthResponse.Certificates = @()
                Mock Invoke-JIMApi { $script:healthResponse }

                @(Get-JIMCertificateExpiry).Count | Should -Be 0
            }
        }

        It 'Emits nothing when the API returns nothing' {
            InModuleScope JIM {
                Mock Invoke-JIMApi { }

                @(Get-JIMCertificateExpiry).Count | Should -Be 0
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll {
            $help = Get-Help Get-JIMCertificateExpiry -Full
        }

        It 'Should have a synopsis' {
            $help.Synopsis | Should -Not -BeNullOrEmpty
        }

        It 'Should have examples' {
            $help.Examples.Example.Count | Should -BeGreaterThan 0
        }
    }
}

Describe 'Get-JIMServiceHealth' {

    Context 'Module export' {

        It 'Is exported by the manifest' {
            (Get-Module JIM).ExportedFunctions.Keys | Should -Contain 'Get-JIMServiceHealth'
        }
    }

    Context 'Parameter Sets' {

        BeforeAll {
            $command = Get-Command Get-JIMServiceHealth
        }

        It 'Should default to the Services parameter set' {
            $command.DefaultParameterSet | Should -Be 'Services'
        }

        It 'Should have a Summary parameter set' {
            $command.ParameterSets.Name | Should -Contain 'Summary'
        }

        It 'Summary should be a switch, mandatory in its own set' {
            $command.Parameters['Summary'].SwitchParameter | Should -BeTrue
            $command.Parameters['Summary'].ParameterSets['Summary'].IsMandatory | Should -BeTrue
        }

        It 'Should not have a Url parameter, because the endpoint needs the Administrator role' {
            $command.Parameters.Keys | Should -Not -Contain 'Url'
        }

        It 'Should have no mandatory parameters in the default set' {
            $mandatory = $command.ParameterSets |
                Where-Object Name -eq 'Services' |
                ForEach-Object { $_.Parameters | Where-Object IsMandatory }
            $mandatory | Should -BeNullOrEmpty
        }
    }

    Context 'Requires Connection' {

        BeforeEach {
            Disconnect-JIM
        }

        It 'Should throw when not connected' {
            { Get-JIMServiceHealth -ErrorAction Stop } | Should -Throw '*Connect-JIM*'
        }
    }

    Context 'Output shape' {

        BeforeEach {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedEndpoint = $null
                # The wire shape of GET /api/v1/system/health: camelCase, enums as names, one entry per service in
                # report order. Invoke-JIMApi is mocked below the normaliser, so the cmdlet must not rely on it to
                # produce PascalCase names.
                $script:healthWire = [PSCustomObject]@{
                    overall      = 'Unhealthy'
                    webVersion   = '1.2.3'
                    webFipsMode  = $true
                    webFipsProviderVersion = '3.5.9'
                    webFipsModeMismatch = $true
                    generatedAt  = '2026-09-05T10:00:00Z'
                    certificatesCheckedAt = '2026-09-05T09:40:00Z'
                    certificates = @([PSCustomObject]@{ certificate = 'WebServer'; status = 'Valid' })
                    services     = @(
                        [PSCustomObject]@{
                            service = 'WorkerSync'; status = 'Healthy'; condition = 'Heartbeating'; reason = 'Heartbeat 2 seconds ago'
                            instanceId = 'host-a:1234'; hostName = 'host-a'; version = '1.2.3'
                            startedAt = '2026-09-05T09:00:00Z'; lastSeenAt = '2026-09-05T09:59:58Z'
                            currentWork = 'Full Import: Corporate Directory'; currentWorkStartedAt = '2026-09-05T09:50:00Z'
                            lastProgressAt = '2026-09-05T09:59:50Z'; detail = $null
                            processMemoryBytes = 41000000000; memoryTotalBytes = 62000000000; memoryAvailableBytes = 21000000000
                            fipsMode = $true; fipsProviderVersion = '3.5.9'
                        },
                        [PSCustomObject]@{
                            service = 'WorkerDelivery'; status = 'Healthy'; condition = 'Heartbeating'; reason = 'Heartbeat 2 seconds ago'
                            instanceId = 'host-a:1234'; hostName = 'host-a'; version = '1.2.3'
                            startedAt = '2026-09-05T09:00:00Z'; lastSeenAt = '2026-09-05T09:59:58Z'
                            currentWork = $null; currentWorkStartedAt = $null; lastProgressAt = $null; detail = 'queue: 0 due'
                        },
                        [PSCustomObject]@{
                            service = 'Scheduler'; status = 'Unhealthy'; condition = 'NeverStarted'; reason = 'Never started'
                            instanceId = $null; hostName = $null; version = $null
                            startedAt = $null; lastSeenAt = $null
                            currentWork = $null; currentWorkStartedAt = $null; lastProgressAt = $null; detail = $null
                        }
                    )
                }
            }
        }

        It 'Calls GET /api/v1/system/health' {
            InModuleScope JIM {
                Mock Invoke-JIMApi { $script:capturedEndpoint = $Endpoint; $script:healthWire }

                Get-JIMServiceHealth | Out-Null

                $script:capturedEndpoint | Should -Be '/api/v1/system/health'
            }
        }

        It 'Emits one JIM.ServiceHealth object per service, in report order' {
            InModuleScope JIM {
                Mock Invoke-JIMApi { $script:healthWire }

                $services = @(Get-JIMServiceHealth)

                $services.Count | Should -Be 3
                $services[0].PSObject.TypeNames[0] | Should -Be 'JIM.ServiceHealth'
                $services.Service | Should -Be @('WorkerSync', 'WorkerDelivery', 'Scheduler')
                $services.Status | Should -Be @('Healthy', 'Healthy', 'Unhealthy')
                $services.Condition | Should -Be @('Heartbeating', 'Heartbeating', 'NeverStarted')
            }
        }

        It 'Names every documented property, in the documented order' {
            InModuleScope JIM {
                Mock Invoke-JIMApi { $script:healthWire }

                $worker = @(Get-JIMServiceHealth)[0]

                $worker.PSObject.Properties.Name | Should -Be @(
                    'Service', 'Status', 'Condition', 'Reason', 'CurrentWork', 'CurrentWorkStartedAt', 'LastSeenAt',
                    'StartedAt', 'HostName', 'Version', 'InstanceId', 'LastProgressAt', 'Detail', 'ProcessMemoryBytes',
                    'MemoryTotalBytes', 'MemoryAvailableBytes', 'FipsMode', 'FipsProviderVersion')
                $worker.Reason | Should -Be 'Heartbeat 2 seconds ago'
                $worker.CurrentWork | Should -Be 'Full Import: Corporate Directory'
                $worker.HostName | Should -Be 'host-a'
                $worker.Version | Should -Be '1.2.3'
                $worker.InstanceId | Should -Be 'host-a:1234'
                $worker.Detail | Should -BeNullOrEmpty
                $worker.ProcessMemoryBytes | Should -Be 41000000000
                $worker.MemoryTotalBytes | Should -Be 62000000000
                $worker.MemoryAvailableBytes | Should -Be 21000000000
                $worker.FipsMode | Should -BeTrue
                $worker.FipsProviderVersion | Should -Be '3.5.9'
            }
        }

        It 'Keeps a never-seen service present with its fields null' {
            InModuleScope JIM {
                Mock Invoke-JIMApi { $script:healthWire }

                $scheduler = @(Get-JIMServiceHealth) | Where-Object Service -eq 'Scheduler'

                $scheduler | Should -Not -BeNullOrEmpty
                $scheduler.Status | Should -Be 'Unhealthy'
                $scheduler.Condition | Should -Be 'NeverStarted'
                $scheduler.Reason | Should -Be 'Never started'
                $scheduler.LastSeenAt | Should -BeNullOrEmpty
                $scheduler.HostName | Should -BeNullOrEmpty
                $scheduler.FipsMode | Should -BeNullOrEmpty
            }
        }

        It 'With -Summary returns one object carrying Overall, WebVersion, GeneratedAt and Services' {
            InModuleScope JIM {
                Mock Invoke-JIMApi { $script:healthWire }

                $summary = @(Get-JIMServiceHealth -Summary)

                $summary.Count | Should -Be 1
                $summary[0].PSObject.TypeNames[0] | Should -Be 'JIM.ServiceHealthSummary'
                $summary[0].PSObject.Properties.Name |
                    Should -Be @('Overall', 'WebVersion', 'WebFipsMode', 'WebFipsProviderVersion', 'WebFipsModeMismatch', 'GeneratedAt', 'Services', 'Certificates', 'CertificatesCheckedAt')
                $summary[0].WebFipsMode | Should -BeTrue
                $summary[0].WebFipsProviderVersion | Should -Be '3.5.9'
                $summary[0].WebFipsModeMismatch | Should -BeTrue
                $summary[0].CertificatesCheckedAt | Should -Be '2026-09-05T09:40:00Z'
                @($summary[0].Certificates).Certificate | Should -Be @('WebServer')
                $summary[0].Overall | Should -Be 'Unhealthy'
                $summary[0].WebVersion | Should -Be '1.2.3'
                @($summary[0].Services).Count | Should -Be 3
                @($summary[0].Services)[0].PSObject.TypeNames[0] | Should -Be 'JIM.ServiceHealth'
            }
        }

        It 'Emits nothing when the API returns nothing' {
            InModuleScope JIM {
                Mock Invoke-JIMApi { }

                @(Get-JIMServiceHealth).Count | Should -Be 0
                @(Get-JIMServiceHealth -Summary).Count | Should -Be 0
            }
        }
    }

    Context 'Help Documentation' {

        BeforeAll {
            $help = Get-Help Get-JIMServiceHealth -Full
        }

        It 'Should have a synopsis' {
            $help.Synopsis | Should -Not -BeNullOrEmpty
        }

        It 'Should have examples' {
            $help.Examples.Example.Count | Should -BeGreaterThan 0
        }

        It 'Should include a monitoring example that fails when Overall is not Healthy' {
            $codes = @($help.Examples.Example | ForEach-Object { $_.Code })
            ($codes -match "Overall -ne 'Healthy'") | Should -Not -BeNullOrEmpty
        }

        It 'Should document the Summary parameter' {
            $help.Parameters.Parameter | Where-Object { $_.Name -eq 'Summary' } | Should -Not -BeNullOrEmpty
        }
    }
}
