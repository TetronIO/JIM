# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

#Requires -Modules Pester

BeforeAll {
    $ModulePath = Join-Path $PSScriptRoot '..' 'JIM.psd1'
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
    Import-Module $ModulePath -Force
}

AfterAll {
    Get-Module JIM -ErrorAction SilentlyContinue | Remove-Module -Force
}

Describe 'New-JIMConfigurationChangePreview' {
    Context 'Request construction' {
        It 'Omits every deletion setting the caller did not supply, so the preview describes the stored values' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                $script:capturedEndpoint = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    $script:capturedEndpoint = $Endpoint
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -MetaverseObjectTypeId 1 | Out-Null

                # An empty body is the correct request for "what would the settings already in force do?".
                # Sending nulls instead would ask the server to preview clearing every setting.
                $script:capturedEndpoint | Should -Be '/api/v1/metaverse/object-types/1/deletion-settings/preview'
                $script:capturedBody.Keys.Count | Should -Be 0
            }
        }

        It 'Sends the deletion rule as its enum name (the API rejects numeric enum values)' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -MetaverseObjectTypeId 1 -DeletionRule WhenLastConnectorDisconnected | Out-Null

                $script:capturedBody.deletionRule | Should -BeExactly 'WhenLastConnectorDisconnected'
            }
        }

        It 'Sends a zero grace period rather than dropping it, because zero is a real proposal' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -MetaverseObjectTypeId 1 -DeletionGracePeriod ([TimeSpan]::Zero) | Out-Null

                # Dropping it would silently preview the stored grace period, so the caller would be told
                # what a change they are not making would do.
                $script:capturedBody.ContainsKey('deletionGracePeriod') | Should -BeTrue
                $script:capturedBody.deletionGracePeriod | Should -Be '00:00:00'
            }
        }

        It 'Sends the proposed exclusions, so a carve-out can be previewed before it is made' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -ConnectedSystemId 2 -SelectedContainerIds 21 -ExcludedContainerIds 23 | Out-Null

                $script:capturedBody.excludedContainerIds | Should -Be @(23)
            }
        }

        It 'Sends a single excluded id as a JSON array rather than a bare number' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -ConnectedSystemId 2 -ExcludedContainerIds 23 | Out-Null

                $script:capturedBody.excludedContainerIds -is [array] | Should -BeTrue
            }
        }

        It 'Omits the exclusions the caller did not supply, so the stored carve-outs stay in force' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -ConnectedSystemId 2 -SelectedContainerIds 21 | Out-Null

                # Sending an empty list instead would preview lifting every exclusion, which is a change the
                # caller did not ask for and reads as objects flooding back into scope.
                $script:capturedBody.ContainsKey('excludedContainerIds') | Should -BeFalse
            }
        }

        It 'Sends an explicitly empty exclusion list, because lifting every carve-out is a real proposal' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -ConnectedSystemId 2 -ExcludedContainerIds @() | Out-Null

                $script:capturedBody.ContainsKey('excludedContainerIds') | Should -BeTrue
                $script:capturedBody.excludedContainerIds.Count | Should -Be 0
            }
        }

        It 'Asks for the full data set only when -FullDataSet is supplied' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -MetaverseObjectTypeId 1 -FullDataSet | Out-Null
                $script:capturedBody.deltaPersistence | Should -BeExactly 'Full'

                $script:capturedBody = $null
                New-JIMConfigurationChangePreview -MetaverseObjectTypeId 1 | Out-Null
                $script:capturedBody.ContainsKey('deltaPersistence') | Should -BeFalse
            }
        }
    }

    Context 'Synchronisation Rule destructive toggles (#1115)' {
        It 'Targets the Synchronisation Rule endpoint and omits the toggles the caller did not supply' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                $script:capturedEndpoint = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    $script:capturedEndpoint = $Endpoint
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -SyncRuleId 42 | Out-Null

                # An empty body previews the stored toggles; sending defaults instead would ask about a
                # change the caller did not propose.
                $script:capturedEndpoint | Should -Be '/api/v1/synchronisation/sync-rules/42/destructive-toggles/preview'
                $script:capturedBody.Keys.Count | Should -Be 0
            }
        }

        It 'Sends the proposed toggles as their enum names (the API rejects numeric enum values)' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -SyncRuleId 42 `
                    -OutboundDeprovisionAction Delete -InboundOutOfScopeAction Disconnect | Out-Null

                $script:capturedBody.outboundDeprovisionAction | Should -BeExactly 'Delete'
                $script:capturedBody.inboundOutOfScopeAction | Should -BeExactly 'Disconnect'
            }
        }

        It 'Restricts the toggles to the actions the model defines' {
            $command = Get-Command New-JIMConfigurationChangePreview
            $outbound = $command.Parameters['OutboundDeprovisionAction'].Attributes |
                Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
            $outbound.ValidValues | Should -Be @('Disconnect', 'Disable', 'Delete')
            $inbound = $command.Parameters['InboundOutOfScopeAction'].Attributes |
                Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
            $inbound.ValidValues | Should -Be @('RemainJoined', 'Disconnect')
        }

        It 'Accepts SyncRuleId from the pipeline by property name' {
            $parameter = (Get-Command New-JIMConfigurationChangePreview).Parameters['SyncRuleId']
            ($parameter.Attributes | Where-Object {
                $_ -is [System.Management.Automation.ParameterAttribute] -and $_.ValueFromPipelineByPropertyName
            }) | Should -Not -BeNullOrEmpty
        }
    }

    Context 'Synchronisation Rule Scoping Criteria' {
        It 'Posts the proposed criteria to the scoping-criteria preview endpoint' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                $script:capturedEndpoint = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    $script:capturedEndpoint = $Endpoint
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                $group = @{
                    Type = 'All'
                    Criteria = @(
                        @{ ConnectedSystemAttributeId = 101; ComparisonType = 'Equals'; StringValue = 'Sales' }
                    )
                }
                New-JIMConfigurationChangePreview -SyncRuleId 42 -ScopingCriteriaGroup $group | Out-Null

                $script:capturedEndpoint | Should -Be '/api/v1/synchronisation/sync-rules/42/scoping-criteria/preview'
                $script:capturedBody.criteriaGroups.Count | Should -Be 1
                $script:capturedBody.criteriaGroups[0].Criteria[0].StringValue | Should -BeExactly 'Sales'
            }
        }

        It 'Sends an empty array as an empty array, because that proposes removing every criterion' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -SyncRuleId 42 -ScopingCriteriaGroup @() | Out-Null

                # Omitting the field would preview the stored criteria; an empty array is the opposite question,
                # and dropping it would silently turn the widest proposal available into no proposal at all.
                $script:capturedBody.ContainsKey('criteriaGroups') | Should -BeTrue
                @($script:capturedBody.criteriaGroups).Count | Should -Be 0
            }
        }

        It 'Keeps a nested group intact on the way to the API' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                $group = @{
                    Type = 'All'
                    Criteria = @(@{ ConnectedSystemAttributeId = 101; ComparisonType = 'Equals'; StringValue = 'Sales' })
                    ChildGroups = @(
                        @{
                            Type = 'Any'
                            Criteria = @(
                                @{ ConnectedSystemAttributeId = 102; ComparisonType = 'Equals'; StringValue = 'UK' },
                                @{ ConnectedSystemAttributeId = 102; ComparisonType = 'Equals'; StringValue = 'IE' }
                            )
                        }
                    )
                }
                New-JIMConfigurationChangePreview -SyncRuleId 42 -ScopingCriteriaGroup $group | Out-Null

                $script:capturedBody.criteriaGroups[0].ChildGroups[0].Type | Should -BeExactly 'Any'
                $script:capturedBody.criteriaGroups[0].ChildGroups[0].Criteria.Count | Should -Be 2
            }
        }

        It 'Requires the criteria to be stated rather than inferred from silence' {
            $parameter = (Get-Command New-JIMConfigurationChangePreview).Parameters['ScopingCriteriaGroup']
            $mandatory = $parameter.Attributes | Where-Object {
                $_ -is [System.Management.Automation.ParameterAttribute] -and
                $_.ParameterSetName -eq 'SyncRuleScopingCriteria'
            }
            $mandatory.Mandatory | Should -BeTrue
        }

        It 'Allows the empty collection its mandatory parameter would otherwise reject' {
            $parameter = (Get-Command New-JIMConfigurationChangePreview).Parameters['ScopingCriteriaGroup']
            ($parameter.Attributes | Where-Object {
                $_ -is [System.Management.Automation.AllowEmptyCollectionAttribute]
            }) | Should -Not -BeNullOrEmpty
        }
    }

    Context 'Synchronisation Rule Attribute Flow' {
        It 'Posts the proposed mappings to the Attribute Flow preview endpoint' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                $script:capturedEndpoint = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    $script:capturedEndpoint = $Endpoint
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                $mapping = @{
                    TargetMetaverseAttributeId = 201
                    Priority = 1
                    Sources = @(
                        @{ Order = 1; ConnectedSystemAttributeId = 101 }
                    )
                }
                New-JIMConfigurationChangePreview -SyncRuleId 42 -AttributeFlowMapping $mapping | Out-Null

                $script:capturedEndpoint | Should -Be '/api/v1/synchronisation/sync-rules/42/mappings/preview'
                $script:capturedBody.mappings.Count | Should -Be 1
                $script:capturedBody.mappings[0].TargetMetaverseAttributeId | Should -Be 201
                $script:capturedBody.mappings[0].Priority | Should -Be 1
            }
        }

        It 'Sends an empty array as an empty array, because that proposes a rule that flows nothing' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -SyncRuleId 42 -AttributeFlowMapping @() | Out-Null

                # Omitting the field would preview the stored mappings; an empty array is the opposite question.
                $script:capturedBody.ContainsKey('mappings') | Should -BeTrue
                @($script:capturedBody.mappings).Count | Should -Be 0
            }
        }

        It 'Keeps an Expression source and its Missing Input Behaviour intact on the way to the API' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                $mapping = @{
                    TargetMetaverseAttributeId = 201
                    Sources = @(
                        @{ Order = 1; Expression = 'cs["givenName"] + "." + cs["sn"] + "@corp.local"'; MissingInputBehaviour = 'FailMapping' }
                    )
                }
                New-JIMConfigurationChangePreview -SyncRuleId 42 -AttributeFlowMapping $mapping | Out-Null

                # Missing Input Behaviour decides whether the Expression runs at all for an object with a value
                # missing, which is exactly the population this preview exists to find.
                $script:capturedBody.mappings[0].Sources[0].MissingInputBehaviour | Should -BeExactly 'FailMapping'
                $script:capturedBody.mappings[0].Sources[0].Expression | Should -Match 'givenName'
            }
        }

        It 'Requires the mappings to be stated rather than inferred from silence' {
            $parameter = (Get-Command New-JIMConfigurationChangePreview).Parameters['AttributeFlowMapping']
            $mandatory = $parameter.Attributes | Where-Object {
                $_ -is [System.Management.Automation.ParameterAttribute] -and
                $_.ParameterSetName -eq 'SyncRuleAttributeFlow'
            }
            $mandatory.Mandatory | Should -BeTrue
        }

        It 'Allows the empty collection its mandatory parameter would otherwise reject' {
            $parameter = (Get-Command New-JIMConfigurationChangePreview).Parameters['AttributeFlowMapping']
            ($parameter.Attributes | Where-Object {
                $_ -is [System.Management.Automation.AllowEmptyCollectionAttribute]
            }) | Should -Not -BeNullOrEmpty
        }
    }

    Context 'Object Matching previews' {
        It 'Posts the proposed rules to the Object Matching preview endpoint' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                $script:capturedEndpoint = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    $script:capturedEndpoint = $Endpoint
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                $rule = @{
                    Order = 2
                    ConnectedSystemObjectTypeId = 9
                    MetaverseObjectTypeId = 3
                    TargetMetaverseAttributeId = 201
                    CaseSensitive = $true
                    Sources = @(
                        @{ Order = 0; ConnectedSystemAttributeId = 101 }
                    )
                }
                New-JIMConfigurationChangePreview -ConnectedSystemId 5 -MatchingRule $rule | Out-Null

                $script:capturedEndpoint | Should -Be '/api/v1/synchronisation/connected-systems/5/matching-rules/preview'
                $script:capturedBody.rules.Count | Should -Be 1
                # Order and case sensitivity each decide which identity an account joins to, so both have to
                # reach the API rather than being dropped as decoration.
                $script:capturedBody.rules[0].Order | Should -Be 2
                $script:capturedBody.rules[0].CaseSensitive | Should -BeTrue
                $script:capturedBody.rules[0].Sources[0].ConnectedSystemAttributeId | Should -Be 101
            }
        }

        It 'Sends an expression source as written, so the preview judges the expression the save would' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                $rule = @{
                    Order = 0
                    ConnectedSystemObjectTypeId = 9
                    MetaverseObjectTypeId = 3
                    TargetMetaverseAttributeId = 201
                    Sources = @(
                        @{ Order = 0; Expression = '"E" + Trim(cs["employeeId"])' }
                    )
                }
                New-JIMConfigurationChangePreview -ConnectedSystemId 5 -MatchingRule $rule | Out-Null

                $script:capturedBody.rules[0].Sources[0].Expression | Should -BeExactly '"E" + Trim(cs["employeeId"])'
            }
        }

        It 'Sends an empty array as an empty array, because that proposes a system that joins nothing' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -ConnectedSystemId 5 -MatchingRule @() | Out-Null

                # Omitting the field would preview the stored rules; an empty array is the opposite question.
                $script:capturedBody.ContainsKey('rules') | Should -BeTrue
                @($script:capturedBody.rules).Count | Should -Be 0
            }
        }

        It 'Sends the mode only when the caller is changing it' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -ConnectedSystemId 5 -MatchingRule @() | Out-Null
                $script:capturedBody.ContainsKey('mode') | Should -BeFalse

                New-JIMConfigurationChangePreview -ConnectedSystemId 5 -MatchingRule @() -ObjectMatchingRuleMode SyncRule | Out-Null
                $script:capturedBody.mode | Should -BeExactly 'SyncRule'
            }
        }

        It 'Requires the rules to be stated rather than inferred from silence' {
            $parameter = (Get-Command New-JIMConfigurationChangePreview).Parameters['MatchingRule']
            $mandatory = $parameter.Attributes | Where-Object {
                $_ -is [System.Management.Automation.ParameterAttribute] -and
                $_.ParameterSetName -eq 'ObjectMatching'
            }
            $mandatory.Mandatory | Should -BeTrue
        }

        It 'Allows the empty collection its mandatory parameter would otherwise reject' {
            $parameter = (Get-Command New-JIMConfigurationChangePreview).Parameters['MatchingRule']
            ($parameter.Attributes | Where-Object {
                $_ -is [System.Management.Automation.AllowEmptyCollectionAttribute]
            }) | Should -Not -BeNullOrEmpty
        }
    }

    Context 'Synchronisation Rule behaviour previews' {
        It 'Posts the proposed toggles to the behaviour preview endpoint' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                $script:capturedEndpoint = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    $script:capturedEndpoint = $Endpoint
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -SyncRuleId 42 -RuleState Disabled | Out-Null

                $script:capturedEndpoint | Should -Be '/api/v1/synchronisation/sync-rules/42/behaviour/preview'
                $script:capturedBody.enabled | Should -BeFalse
            }
        }

        It 'Sends only the toggles the caller stated, so silence never proposes switching one off' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -SyncRuleId 42 -RuleState Enabled -EnforceState $false | Out-Null

                # The boolean trap: an unstated toggle must be absent from the body so the API merges it with the
                # stored rule, rather than present as $false and read as a proposal to turn it off.
                $script:capturedBody.enabled | Should -BeTrue
                $script:capturedBody.enforceState | Should -BeFalse
                $script:capturedBody.ContainsKey('projectToMetaverse') | Should -BeFalse
                $script:capturedBody.ContainsKey('provisionToConnectedSystem') | Should -BeFalse
            }
        }

        It 'Requires the rule state to be stated rather than inferred from silence' {
            $parameter = (Get-Command New-JIMConfigurationChangePreview).Parameters['RuleState']
            $mandatory = $parameter.Attributes | Where-Object {
                $_ -is [System.Management.Automation.ParameterAttribute] -and
                $_.ParameterSetName -eq 'SyncRuleBehaviour'
            }
            $mandatory.Mandatory | Should -BeTrue
        }
    }

    Context 'Connected System schema selection previews' {
        It 'Posts the proposed Object Types to the schema selection preview endpoint' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                $script:capturedEndpoint = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    $script:capturedEndpoint = $Endpoint
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                $types = @(@{ objectTypeId = 9; selected = $false })
                New-JIMConfigurationChangePreview -ConnectedSystemId 5 -SchemaObjectType $types | Out-Null

                $script:capturedEndpoint | Should -Be '/api/v1/synchronisation/connected-systems/5/schema-selection/preview'
                $script:capturedBody.objectTypes.Count | Should -Be 1
                $script:capturedBody.objectTypes[0].objectTypeId | Should -Be 9
                $script:capturedBody.objectTypes[0].selected | Should -BeFalse
            }
        }

        It 'Sends only the keys the caller set, so silence never proposes deselecting a whole Object Type' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                $types = @(@{ objectTypeId = 9; removeContributedAttributesOnObsoletion = $false })
                New-JIMConfigurationChangePreview -ConnectedSystemId 5 -SchemaObjectType $types | Out-Null

                # Every type default on this surface is the destructive answer, so an unstated key has to be
                # ABSENT from the body for the API to merge it with the stored Object Type. Present as $false,
                # 'selected' proposes taking the whole Type out of management.
                $script:capturedBody.objectTypes[0].removeContributedAttributesOnObsoletion | Should -BeFalse
                $script:capturedBody.objectTypes[0].ContainsKey('selected') | Should -BeFalse
                $script:capturedBody.objectTypes[0].ContainsKey('selectedAttributeIds') | Should -BeFalse
            }
        }

        It 'Writes a Warning finding as a warning, so a script is told objects would change Object Type (#2049)' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi {
                    [PSCustomObject]@{
                        ActivityId         = [guid]::NewGuid()
                        IsBlocked          = $false
                        Failed             = $false
                        ValidationFindings = @(
                            [PSCustomObject]@{ Severity = 'Information'; Message = 'Selecting Computer brings its objects into scope for import.' }
                            [PSCustomObject]@{ Severity = 'Warning'; Message = 'Selecting Computer changes the Object Type of User objects that also carry Computer.' }
                        )
                    }
                }

                $types = @(@{ objectTypeId = 13; selected = $true })
                New-JIMConfigurationChangePreview -ConnectedSystemId 5 -SchemaObjectType $types -WarningVariable previewWarnings -WarningAction SilentlyContinue | Out-Null

                # A Warning finding is a consequence the caller did not ask for, such as objects JIM already holds
                # being refused at the next import; on the Verbose stream a script would never see it. Information
                # stays off the warning stream so it does not bury the findings that matter.
                $previewWarnings | Should -HaveCount 1
                $previewWarnings[0].Message | Should -Match 'changes the Object Type of User objects'
            }
        }

        It 'Requires the Object Types to be stated rather than inferred from silence' {
            $parameter = (Get-Command New-JIMConfigurationChangePreview).Parameters['SchemaObjectType']
            $mandatory = $parameter.Attributes | Where-Object {
                $_ -is [System.Management.Automation.ParameterAttribute] -and
                $_.ParameterSetName -eq 'ConnectedSystemSchema'
            }
            $mandatory.Mandatory | Should -BeTrue
        }
    }

    Context 'Connected System deletion previews (#134)' {
        It 'Posts a deletion preview of that Connected System, with no proposal to state' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                $script:capturedEndpoint = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    $script:capturedEndpoint = $Endpoint
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -ConnectedSystemId 5 -Deletion | Out-Null

                # Deleting a system has no settings to choose between, so the request is the system and nothing else.
                $script:capturedEndpoint | Should -Be '/api/v1/synchronisation/connected-systems/5/deletion/preview'
                $script:capturedBody.Keys.Count | Should -Be 0
            }
        }

        It 'Asks for the full data set only when -FullDataSet is supplied' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -ConnectedSystemId 5 -Deletion -FullDataSet | Out-Null

                $script:capturedBody.deltaPersistence | Should -Be 'Full'
            }
        }

        It 'Accepts ConnectedSystemId from the pipeline by property name' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedEndpoint = $null
                Mock Invoke-JIMApi {
                    $script:capturedEndpoint = $Endpoint
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                [PSCustomObject]@{ ConnectedSystemId = 8 } | New-JIMConfigurationChangePreview -Deletion | Out-Null

                $script:capturedEndpoint | Should -Be '/api/v1/synchronisation/connected-systems/8/deletion/preview'
            }
        }

        It 'Leaves -ConnectedSystemId on its own previewing the scope selection, so a deletion is only previewed when asked for' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedEndpoint = $null
                Mock Invoke-JIMApi {
                    $script:capturedEndpoint = $Endpoint
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -ConnectedSystemId 5 | Out-Null

                $script:capturedEndpoint | Should -Be '/api/v1/synchronisation/connected-systems/5/scope-selection/preview'
            }
        }

        It 'Cannot be combined with another surface''s proposal' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { }

                # A deletion with a schema proposal attached would be asking two questions at once.
                { New-JIMConfigurationChangePreview -ConnectedSystemId 5 -Deletion -SchemaObjectType @(@{ objectTypeId = 9 }) -ErrorAction Stop } |
                    Should -Throw -ErrorId 'AmbiguousParameterSet,New-JIMConfigurationChangePreview'
                Should -Invoke Invoke-JIMApi -Times 0 -Exactly
            }
        }
    }

    Context 'Synchronisation Rule deletion previews' {
        It 'Posts a deletion preview of that rule, stating the Recall option explicitly' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                $script:capturedEndpoint = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    $script:capturedEndpoint = $Endpoint
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -SyncRuleId 42 -Deletion | Out-Null

                $script:capturedEndpoint | Should -Be '/api/v1/synchronisation/sync-rules/42/deletion/preview'
                $script:capturedBody.keepContributedValues | Should -BeFalse
                $script:capturedBody.ContainsKey('deltaPersistence') | Should -BeFalse
            }
        }

        It 'Previews keeping the contributed values when -KeepContributedValues is supplied' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -SyncRuleId 42 -Deletion -KeepContributedValues | Out-Null

                $script:capturedBody.keepContributedValues | Should -BeTrue
            }
        }

        It 'Asks for the full data set only when -FullDataSet is supplied' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -SyncRuleId 42 -Deletion -FullDataSet | Out-Null

                $script:capturedBody.deltaPersistence | Should -Be 'Full'
            }
        }

        It 'Accepts SyncRuleId from the pipeline by property name' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedEndpoint = $null
                Mock Invoke-JIMApi {
                    $script:capturedEndpoint = $Endpoint
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                [PSCustomObject]@{ SyncRuleId = 9 } | New-JIMConfigurationChangePreview -Deletion | Out-Null

                $script:capturedEndpoint | Should -Be '/api/v1/synchronisation/sync-rules/9/deletion/preview'
            }
        }

        It 'Leaves -SyncRuleId on its own previewing the destructive toggles, so a deletion is only previewed when asked for' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedEndpoint = $null
                Mock Invoke-JIMApi {
                    $script:capturedEndpoint = $Endpoint
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -SyncRuleId 42 | Out-Null

                $script:capturedEndpoint | Should -Be '/api/v1/synchronisation/sync-rules/42/destructive-toggles/preview'
            }
        }

        It 'Cannot be combined with another surface''s proposal' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { }

                { New-JIMConfigurationChangePreview -SyncRuleId 42 -Deletion -RuleState Disabled -ErrorAction Stop } |
                    Should -Throw -ErrorId 'AmbiguousParameterSet,New-JIMConfigurationChangePreview'
                { New-JIMConfigurationChangePreview -SyncRuleId 42 -Deletion -InboundOutOfScopeAction Disconnect -ErrorAction Stop } |
                    Should -Throw -ErrorId 'AmbiguousParameterSet,New-JIMConfigurationChangePreview'
                Should -Invoke Invoke-JIMApi -Times 0 -Exactly
            }
        }

        It 'Offers -KeepContributedValues only for a Synchronisation Rule deletion' {
            { New-JIMConfigurationChangePreview -ConnectedSystemId 5 -Deletion -KeepContributedValues -ErrorAction Stop } |
                Should -Throw -ErrorId 'AmbiguousParameterSet,New-JIMConfigurationChangePreview'
        }
    }

    Context 'Connected System Full Synchronisation previews (#1530)' {
        It 'Posts a Full Synchronisation preview of that Connected System, evaluating every object unless capped' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                $script:capturedEndpoint = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    $script:capturedEndpoint = $Endpoint
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -ConnectedSystemId 5 -FullSynchronisation | Out-Null

                $script:capturedEndpoint | Should -Be '/api/v1/synchronisation/connected-systems/5/full-synchronisation/preview'
                # No cap is sent when none is asked for: an absent cap is what makes the counts describe the whole system.
                $script:capturedBody.Keys.Count | Should -Be 0
            }
        }

        It 'Sends -MaxObjects as the cap on the objects evaluated' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -ConnectedSystemId 5 -FullSynchronisation -MaxObjects 500 | Out-Null

                $script:capturedBody.maxObjects | Should -Be 500
            }
        }

        It 'Asks for the full data set only when -FullDataSet is supplied' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedBody = $null
                Mock Invoke-JIMApi {
                    $script:capturedBody = $Body
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                New-JIMConfigurationChangePreview -ConnectedSystemId 5 -FullSynchronisation -FullDataSet | Out-Null

                $script:capturedBody.deltaPersistence | Should -Be 'Full'
            }
        }

        It 'Accepts ConnectedSystemId from the pipeline by property name' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:capturedEndpoint = $null
                Mock Invoke-JIMApi {
                    $script:capturedEndpoint = $Endpoint
                    [PSCustomObject]@{ ActivityId = [guid]::NewGuid(); IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                }

                [PSCustomObject]@{ ConnectedSystemId = 8 } | New-JIMConfigurationChangePreview -FullSynchronisation | Out-Null

                $script:capturedEndpoint | Should -Be '/api/v1/synchronisation/connected-systems/8/full-synchronisation/preview'
            }
        }

        It 'Refuses a cap below one before sending anything' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { }

                { New-JIMConfigurationChangePreview -ConnectedSystemId 5 -FullSynchronisation -MaxObjects 0 -ErrorAction Stop } |
                    Should -Throw -ErrorId 'ParameterArgumentValidationError,New-JIMConfigurationChangePreview'
                Should -Invoke Invoke-JIMApi -Times 0 -Exactly
            }
        }

        It 'Cannot be combined with a deletion preview' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                Mock Invoke-JIMApi { }

                { New-JIMConfigurationChangePreview -ConnectedSystemId 5 -FullSynchronisation -Deletion -ErrorAction Stop } |
                    Should -Throw -ErrorId 'AmbiguousParameterSet,New-JIMConfigurationChangePreview'
                Should -Invoke Invoke-JIMApi -Times 0 -Exactly
            }
        }
    }

    Context 'Waiting' {
        It 'Waits as long as the preview''s own estimate suggests when no timeout is given' {
            InModuleScope JIM {
                # A Full Synchronisation preview of a large system takes far longer than the default five minutes,
                # and the start response says roughly how long. Giving up at five minutes would abandon a preview
                # that is working exactly as expected.
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $activityId = [guid]::NewGuid()
                $script:reads = 0
                Mock Invoke-JIMApi {
                    if ($Method -eq 'POST') {
                        return [PSCustomObject]@{ ActivityId = $activityId; IsBlocked = $false; Failed = $false; ValidationFindings = @(); EstimatedDuration = '00:20:00' }
                    }

                    $script:reads++
                    [PSCustomObject]@{
                        ActivityId     = $activityId
                        IsComplete     = ($script:reads -ge 2)
                        HasFailed      = $false
                        ActivityStatus = if ($script:reads -ge 2) { 'Complete' } else { 'InProgress' }
                    }
                }
                Mock Start-Sleep { }

                # The clock reads the start, then ten minutes on: past the default timeout, well inside the estimate.
                $script:start = [datetime]'2026-10-07T12:00:00'
                $script:clockReads = 0
                Mock Get-Date { $script:clockReads++; if ($script:clockReads -eq 1) { $script:start } else { $script:start.AddMinutes(10) } }

                $result = New-JIMConfigurationChangePreview -ConnectedSystemId 5 -FullSynchronisation -Wait -ErrorVariable waitErrors -ErrorAction SilentlyContinue

                $waitErrors | Should -BeNullOrEmpty
                $result.IsComplete | Should -BeTrue
                $script:reads | Should -Be 2
            }
        }

        It 'Honours an explicit -TimeoutSeconds over the estimate' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $activityId = [guid]::NewGuid()
                Mock Invoke-JIMApi {
                    if ($Method -eq 'POST') {
                        return [PSCustomObject]@{ ActivityId = $activityId; IsBlocked = $false; Failed = $false; ValidationFindings = @(); EstimatedDuration = '00:20:00' }
                    }
                    [PSCustomObject]@{ ActivityId = $activityId; IsComplete = $false; HasFailed = $false; ActivityStatus = 'InProgress' }
                }
                Mock Start-Sleep { }

                $script:start = [datetime]'2026-10-07T12:00:00'
                $script:clockReads = 0
                Mock Get-Date { $script:clockReads++; if ($script:clockReads -eq 1) { $script:start } else { $script:start.AddMinutes(10) } }

                $result = New-JIMConfigurationChangePreview -ConnectedSystemId 5 -FullSynchronisation -Wait -TimeoutSeconds 60 -ErrorVariable waitErrors -ErrorAction SilentlyContinue

                ($waitErrors | Out-String) | Should -Match 'did not finish within 60 seconds'
                $result.IsComplete | Should -BeFalse
            }
        }

        It 'Returns the start result without polling when the proposal is blocked' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $script:calls = 0
                Mock Invoke-JIMApi {
                    $script:calls++
                    [PSCustomObject]@{
                        ActivityId         = [guid]::NewGuid()
                        IsBlocked          = $true
                        Failed             = $false
                        ValidationFindings = @([PSCustomObject]@{ Severity = 'Blocking'; Message = 'needs at least one authoritative source' })
                    }
                }

                $result = New-JIMConfigurationChangePreview -MetaverseObjectTypeId 1 -Wait -WarningAction SilentlyContinue

                # A blocked proposal is never evaluated, so polling for results would wait for something
                # that is never going to arrive.
                $result.IsBlocked | Should -BeTrue
                $script:calls | Should -Be 1
            }
        }

        It 'Polls until the preview reaches a terminal state and returns the finished preview' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $activityId = [guid]::NewGuid()
                $script:reads = 0
                Mock Invoke-JIMApi {
                    if ($Method -eq 'POST') {
                        return [PSCustomObject]@{ ActivityId = $activityId; IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                    }

                    $script:reads++
                    [PSCustomObject]@{
                        ActivityId     = $activityId
                        IsComplete     = ($script:reads -ge 2)
                        HasFailed      = $false
                        ActivityStatus = if ($script:reads -ge 2) { 'Complete' } else { 'InProgress' }
                    }
                }
                Mock Start-Sleep { }

                $result = New-JIMConfigurationChangePreview -MetaverseObjectTypeId 1 -Wait

                $result.IsComplete | Should -BeTrue
                $script:reads | Should -Be 2
            }
        }

        It 'Stops waiting on a failed preview rather than polling to the timeout' {
            InModuleScope JIM {
                $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
                $activityId = [guid]::NewGuid()
                Mock Invoke-JIMApi {
                    if ($Method -eq 'POST') {
                        return [PSCustomObject]@{ ActivityId = $activityId; IsBlocked = $false; Failed = $false; ValidationFindings = @() }
                    }
                    [PSCustomObject]@{ ActivityId = $activityId; IsComplete = $false; HasFailed = $true; ActivityStatus = 'FailedWithError' }
                }
                Mock Start-Sleep { }

                $result = New-JIMConfigurationChangePreview -MetaverseObjectTypeId 1 -Wait

                $result.HasFailed | Should -BeTrue
            }
        }
    }

    Context 'Parameter validation' {
        BeforeAll {
            $command = Get-Command New-JIMConfigurationChangePreview
        }

        It 'Restricts the deletion rule to the rules the model defines' {
            $validateSet = $command.Parameters['DeletionRule'].Attributes |
                Where-Object { $_ -is [System.Management.Automation.ValidateSetAttribute] }
            $validateSet.ValidValues | Should -Contain 'Manual'
            $validateSet.ValidValues | Should -Contain 'WhenLastConnectorDisconnected'
            $validateSet.ValidValues | Should -Contain 'WhenAuthoritativeSourceDisconnected'
        }

        It 'Accepts MetaverseObjectTypeId from the pipeline by property name' {
            $parameter = $command.Parameters['MetaverseObjectTypeId']
            ($parameter.Attributes | Where-Object {
                $_ -is [System.Management.Automation.ParameterAttribute] -and $_.ValueFromPipelineByPropertyName
            }) | Should -Not -BeNullOrEmpty
        }
    }
}

Describe 'Get-JIMConfigurationChangePreview' {
    It 'Reads the preview by its Activity id' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            $activityId = [guid]::NewGuid()
            $script:capturedEndpoint = $null
            Mock Invoke-JIMApi {
                $script:capturedEndpoint = $Endpoint
                [PSCustomObject]@{ ActivityId = $activityId }
            }

            Get-JIMConfigurationChangePreview -ActivityId $activityId | Out-Null

            $script:capturedEndpoint | Should -Be "/api/v1/previews/$activityId"
        }
    }

    It 'Surfaces the pattern a group was recognised as' {
        # The detected pattern is what makes a scripted preview reviewable without opening the portal:
        # "4,812 objects, EmailDomainChanged" is actionable where a bare count is not.
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi {
                [PSCustomObject]@{
                    ActivityId = [guid]::NewGuid()
                    Groups     = @(
                        [PSCustomObject]@{ AttributeName = 'Email'; PatternKey = 'EmailDomainChanged'; ObjectCount = 4812 }
                        [PSCustomObject]@{ AttributeName = 'Department'; PatternKey = $null; ObjectCount = 12 }
                    )
                }
            }

            $preview = Get-JIMConfigurationChangePreview -ActivityId ([guid]::NewGuid())

            $preview.Groups[0].PatternKey | Should -Be 'EmailDomainChanged'
            $preview.Groups[1].PatternKey | Should -BeNullOrEmpty
        }
    }
}

Describe 'Get-JIMConfigurationChangePreviewDelta' {
    It 'Restricts the rows to one summary group when -GroupId is supplied' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            $activityId = [guid]::NewGuid()
            $groupId = [guid]::NewGuid()
            $script:capturedEndpoint = $null
            Mock Invoke-JIMApi {
                $script:capturedEndpoint = $Endpoint
                [PSCustomObject]@{ items = @(); totalCount = 0 }
            }

            Get-JIMConfigurationChangePreviewDelta -ActivityId $activityId -GroupId $groupId | Out-Null

            $script:capturedEndpoint | Should -BeLike "*/previews/$activityId/deltas?*"
            $script:capturedEndpoint | Should -BeLike "*groupId=$groupId*"
        }
    }

    It 'Returns an empty page without error rather than treating it as a failure' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            Mock Invoke-JIMApi { [PSCustomObject]@{ items = @(); totalCount = 0 } }

            $rows = @(Get-JIMConfigurationChangePreviewDelta -ActivityId ([guid]::NewGuid()) -ErrorAction Stop)

            $rows.Count | Should -Be 0
        }
    }

    It 'Exposes the Page and All parameter sets' {
        $command = Get-Command Get-JIMConfigurationChangePreviewDelta
        $command.DefaultParameterSet | Should -Be 'Page'
        $command.ParameterSets.Name | Should -Contain 'All'
    }
}

Describe 'Stop-JIMConfigurationChangePreview' {
    It 'Sends a DELETE for the preview' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            $activityId = [guid]::NewGuid()
            $script:capturedEndpoint = $null
            $script:capturedMethod = $null
            Mock Invoke-JIMApi {
                $script:capturedEndpoint = $Endpoint
                $script:capturedMethod = $Method
            }

            Stop-JIMConfigurationChangePreview -ActivityId $activityId -Confirm:$false

            $script:capturedEndpoint | Should -Be "/api/v1/previews/$activityId"
            $script:capturedMethod | Should -Be 'DELETE'
        }
    }

    It 'Supports ShouldProcess so a preview is not stopped by a dry run' {
        (Get-Command Stop-JIMConfigurationChangePreview).Parameters.ContainsKey('WhatIf') | Should -BeTrue
    }
}

Describe 'Set-JIMSyncRule preview linkage' {
    It 'Sends previewActivityId so the change records the preview that informed it' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            $previewActivityId = [guid]::NewGuid()
            $script:capturedBody = $null
            Mock Invoke-JIMApi {
                $script:capturedBody = $Body
                [PSCustomObject]@{ id = 42 }
            }

            Set-JIMSyncRule -Id 42 -OutboundDeprovisionAction Delete `
                -PreviewActivityId $previewActivityId -Confirm:$false | Out-Null

            $script:capturedBody.previewActivityId | Should -Be $previewActivityId
        }
    }

    It 'Omits previewActivityId when no preview was run' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            $script:capturedBody = $null
            Mock Invoke-JIMApi {
                $script:capturedBody = $Body
                [PSCustomObject]@{ id = 42 }
            }

            Set-JIMSyncRule -Id 42 -OutboundDeprovisionAction Delete -Confirm:$false | Out-Null

            $script:capturedBody.ContainsKey('previewActivityId') | Should -BeFalse
        }
    }
}

Describe 'Set-JIMMetaverseObjectType preview linkage' {
    It 'Sends previewActivityId so the change records the preview that informed it' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            $previewActivityId = [guid]::NewGuid()
            $script:capturedBody = $null
            Mock Invoke-JIMApi {
                $script:capturedBody = $Body
                [PSCustomObject]@{ id = 1 }
            }

            Set-JIMMetaverseObjectType -Id 1 -DeletionRule WhenLastConnectorDisconnected `
                -PreviewActivityId $previewActivityId -Confirm:$false

            $script:capturedBody.previewActivityId | Should -Be $previewActivityId
        }
    }

    It 'Omits previewActivityId when no preview was run' {
        InModuleScope JIM {
            $script:JIMConnection = [PSCustomObject]@{ Url = 'https://jim.example.com'; AuthMethod = 'ApiKey' }
            $script:capturedBody = $null
            Mock Invoke-JIMApi {
                $script:capturedBody = $Body
                [PSCustomObject]@{ id = 1 }
            }

            Set-JIMMetaverseObjectType -Id 1 -DeletionRule WhenLastConnectorDisconnected -Confirm:$false

            $script:capturedBody.ContainsKey('previewActivityId') | Should -BeFalse
        }
    }
}
