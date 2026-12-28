# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

@{
    # Script module or binary module file associated with this manifest.
    RootModule = 'JIM.psm1'

    # Version number of this module.
    ModuleVersion = '1.2.0'

    # Supported PSEditions
    CompatiblePSEditions = @('Core', 'Desktop')

    # ID used to uniquely identify this module
    GUID = 'f7e8d9c0-1234-5678-9abc-def012345678'

    # Author of this module
    Author = 'Tetron'

    # Company or vendor of this module
    CompanyName = 'Tetron'

    # Copyright statement for this module
    Copyright = 'Copyright (c) Tetron Limited. All rights reserved.'

    # Description of the functionality provided by this module
    Description = 'PowerShell module for administering JIM (Junctional Identity Manager). Provides cmdlets for managing Connected Systems, Synchronisation Rules, Run Profiles, Metaverse Objects, Activities, API Keys, Certificates, and more. Supports both interactive (SSO) and non-interactive (API Key) authentication.'

    # Minimum version of the PowerShell engine required by this module
    PowerShellVersion = '7.0'

    # Functions to export from this module, for best performance, do not use wildcards and do not delete the entry, use an empty array if there are no functions to export.
    FunctionsToExport = @(
        # Connection
        'Connect-JIM',
        'Disconnect-JIM',
        'Test-JIMConnection',

        # Connected Systems
        'Get-JIMConnectedSystem',
        'New-JIMConnectedSystem',
        'Set-JIMConnectedSystem',
        'Remove-JIMConnectedSystem',
        'Import-JIMConnectedSystemSchema',
        'Import-JIMConnectedSystemHierarchy',
        'Get-JIMConnectedSystemServerCertificate',
        'Approve-JIMConnectedSystemServerCertificate',
        'Get-JIMConnectorDefinition',
        'Set-JIMConnectedSystemObjectType',
        'Set-JIMConnectedSystemObjectPassword',
        'Set-JIMConnectedSystemAttribute',
        'Get-JIMConnectedSystemPartition',
        'Set-JIMConnectedSystemPartition',
        'Set-JIMConnectedSystemContainer',
        'Get-JIMConnectedSystemContainerScopeText',
        'Set-JIMConnectedSystemContainerScopeText',
        'Get-JIMConnectedSystemCatalogue',
        'Get-JIMConnectedSystemDirectoryServer',
        'Get-JIMConnectedSystemObject',
        'Get-JIMConnectedSystemObjectType',
        'Get-JIMConnectedSystemAuxiliaryClass',
        'Set-JIMConnectedSystemAuxiliaryClass',
        'Set-JIMConnectedSystemStructuralCarrierClass',
        'Start-JIMConnectedSystemAuxiliaryClassDiscovery',
        'Get-JIMConnectedSystemAuxiliaryClassDiscovery',
        'Get-JIMConnectedSystemObjectAttributeValue',
        'Get-JIMConnectedSystemObjectChangeHistory',
        'Get-JIMConnectedSystemObjectUnresolvedReference',
        'Get-JIMConnectedSystemDeletionPreview',
        'Get-JIMConnectedSystemUnresolvedReferenceCount',
        'Get-JIMConnectedSystemUnresolvedReferenceSummary',
        'Get-JIMConnectedSystemCapability',
        'Get-JIMConnectedSystemPasswordPolicy',
        'Get-JIMConnectedSystemPasswordSynchronisation',
        'Set-JIMConnectedSystemPasswordSynchronisation',
        'Get-JIMPendingExport',
        'Clear-JIMConnectedSystem',

        # Data Flow
        'Get-JIMDataFlow',

        # Synchronisation Rules
        'Get-JIMSyncRule',
        'New-JIMSyncRule',
        'Set-JIMSyncRule',
        'Remove-JIMSyncRule',
        'Get-JIMSyncRuleInitialPassword',
        'Set-JIMSyncRuleInitialPassword',

        # Configuration Change History
        'Get-JIMConfigurationChangeHistory',

        # Synchronisation Rule Mappings
        'Get-JIMSyncRuleMapping',
        'New-JIMSyncRuleMapping',
        'Remove-JIMSyncRuleMapping',
        'Set-JIMSyncRuleMapping',

        # Unique Value Generation (#242)
        'Get-JIMGeneratedValueSequence',
        'Restart-JIMGeneratedValues',
        'Get-JIMGeneratedValueDecision',
        'Approve-JIMGeneratedValueRename',
        'Reset-JIMGeneratedValueDecision',

        # Object Matching Rules
        'Get-JIMMatchingRule',
        'New-JIMMatchingRule',
        'Set-JIMMatchingRule',
        'Remove-JIMMatchingRule',
        'Get-JIMSyncRuleMatchingRule',
        'New-JIMSyncRuleMatchingRule',
        'Set-JIMSyncRuleMatchingRule',
        'Remove-JIMSyncRuleMatchingRule',
        'Test-JIMMatchingRule',
        'Switch-JIMMatchingMode',

        # Scoping Criteria
        'Get-JIMScopingCriteria',
        'New-JIMScopingCriteriaGroup',
        'Set-JIMScopingCriteriaGroup',
        'Remove-JIMScopingCriteriaGroup',
        'New-JIMScopingCriterion',
        'Set-JIMScopingCriterion',
        'Remove-JIMScopingCriterion',
        'Test-JIMScope',

        # Configuration test cases
        'Get-JIMConfigurationTestCase',
        'New-JIMConfigurationTestCase',
        'Set-JIMConfigurationTestCase',
        'Remove-JIMConfigurationTestCase',
        'Invoke-JIMConfigurationTest',

        # Run Profiles
        'Get-JIMRunProfile',
        'New-JIMRunProfile',
        'Set-JIMRunProfile',
        'Remove-JIMRunProfile',
        'Start-JIMRunProfile',

        # Schedules
        'Get-JIMSchedule',
        'New-JIMSchedule',
        'Set-JIMSchedule',
        'Remove-JIMSchedule',
        'Enable-JIMSchedule',
        'Disable-JIMSchedule',
        'Start-JIMSchedule',
        'Add-JIMScheduleStep',
        'Set-JIMScheduleStep',
        'Remove-JIMScheduleStep',

        # Pause Synchronisation
        'Get-JIMSynchronisationState',
        'Suspend-JIMSynchronisation',
        'Resume-JIMSynchronisation',

        # Schedule Executions
        'Get-JIMScheduleExecution',
        'Stop-JIMScheduleExecution',

        # Activities
        'Get-JIMActivity',
        'Get-JIMActivityChildren',
        'Get-JIMActivityExecutionItem',
        'Get-JIMCausalCohortMember',
        'Get-JIMActivityStats',

        # Predefined Searches
        'Get-JIMPredefinedSearch',
        'New-JIMPredefinedSearch',
        'Set-JIMPredefinedSearch',
        'Remove-JIMPredefinedSearch',
        'Get-JIMPredefinedSearchCriteriaGroup',
        'New-JIMPredefinedSearchCriteriaGroup',
        'Set-JIMPredefinedSearchCriteriaGroup',
        'Remove-JIMPredefinedSearchCriteriaGroup',
        'New-JIMPredefinedSearchCriterion',
        'Set-JIMPredefinedSearchCriterion',
        'Remove-JIMPredefinedSearchCriterion',

        # Password Synchronisation
        'Get-JIMPendingPasswordChange',
        'Resume-JIMPendingPasswordChange',
        'Stop-JIMPendingPasswordChange',

        # Exchange
        'Get-JIMPendingExchangeChange',
        'Resume-JIMPendingExchangeChange',

        # Metaverse
        'Get-JIMMetaverseObject',
        'Set-JIMMetaverseObjectPassword',
        'Get-JIMMetaverseObjectChangeHistory',
        'Get-JIMMetaverseObjectProvenance',
        'Get-JIMMetaverseObjectConnection',
        'Get-JIMGeneratedValue',
        'Get-JIMRetiredGeneratedValue',
        'Get-JIMPendingDeletion',
        'Search-JIMMetaverseObject',
        'Get-JIMMetaverseObjectType',
        'New-JIMMetaverseObjectType',
        'Set-JIMMetaverseObjectType',
        'Remove-JIMMetaverseObjectType',
        'Get-JIMMetaverseAttribute',
        'New-JIMMetaverseAttribute',
        'Set-JIMMetaverseAttribute',
        'Remove-JIMMetaverseAttribute',
        'Test-JIMMetaverseAttributeName',
        'Get-JIMMetaverseAttributeDeletionPreview',
        'Add-JIMMetaverseObjectTypeAttribute',
        'Remove-JIMMetaverseObjectTypeAttribute',
        'Remove-JIMMetaverseObjectAttributeValue',
        'Get-JIMMetaverseAttributePriority',
        'Set-JIMMetaverseAttributePriority',
        'Move-JIMMetaverseAttributePriority',

        # SCIM 2.0 Service Provider
        'Get-JIMScimKey',
        'New-JIMScimKey',
        'Set-JIMScimKey',
        'Remove-JIMScimKey',
        'Get-JIMScimStoreSummary',
        'Get-JIMScimResourceType',
        'Get-JIMScimSchema',
        'Get-JIMScimJournal',

        # API Keys
        'Get-JIMApiKey',
        'New-JIMApiKey',
        'Set-JIMApiKey',
        'Remove-JIMApiKey',

        # Certificates
        'Get-JIMCertificate',
        'Add-JIMCertificate',
        'Set-JIMCertificate',
        'Remove-JIMCertificate',
        'Test-JIMCertificate',
        'Export-JIMCertificate',
        'Get-JIMIdentityProviderTrust',
        'Register-JIMEntraIdConnector',
        'Register-JIMIdentityProvider',
        'Get-JIMSignInDiagnostic',
        'Test-JIMSsoConfiguration',

        # Security
        'Get-JIMRole',
        'Get-JIMRoleMember',
        'Get-JIMMetaverseObjectRole',
        'Add-JIMRoleMember',
        'Remove-JIMRoleMember',

        # Data Generation
        'Add-JIMExampleDataTemplateAttribute',
        'Copy-JIMExampleDataTemplate',
        'Get-JIMExampleDataSet',
        'Get-JIMExampleDataTemplate',
        'Invoke-JIMExampleDataTemplate',
        'Test-JIMExampleDataExpression',
        'New-JIMExampleDataSet',
        'New-JIMExampleDataTemplate',
        'Remove-JIMExampleDataSet',
        'Remove-JIMExampleDataTemplate',
        'Set-JIMExampleDataSet',
        'Set-JIMExampleDataTemplate',

        # Expressions
        'Get-JIMExpressionFunction',
        'Test-JIMExpression',

        # History
        'Get-JIMDeletedObject',
        'Get-JIMHistoryCount',
        'Search-JIMMetaverseObjectChange',
        'Get-JIMConnectedSystemObjectChangeValue',
        'Get-JIMMetaverseObjectChangeValue',
        'Invoke-JIMHistoryCleanup',

        # Configuration Change Previews
        'New-JIMConfigurationChangePreview',
        'Get-JIMConfigurationChangePreview',
        'Get-JIMConfigurationChangePreviewDelta',
        'Stop-JIMConfigurationChangePreview',

        # Sync Previews
        'Get-JIMConnectedSystemObjectSyncPreview',
        'Get-JIMMetaverseObjectSyncPreview',

        # Worker Tasks
        'Get-JIMWorkerTask',
        'Stop-JIMWorkerTask',

        # File System
        'Get-JIMFileSystemItem',
        'Test-JIMFileSystemPath',

        # Logs
        'Get-JIMLogEntry',
        'Get-JIMLogFile',
        'Watch-JIMLog',

        # Service Settings
        'Get-JIMServiceSetting',
        'Set-JIMServiceSetting',
        'Reset-JIMServiceSetting',

        # Feature Flags
        'Get-JIMFeature',
        'Enable-JIMFeature',
        'Disable-JIMFeature',

        # System
        'Get-JIMHealth',
        'Get-JIMCertificateExpiry',
        'Get-JIMServiceHealth',
        'Get-JIMVersion',
        'Get-JIMAuthConfig',
        'Get-JIMUserInfo',
        'Reset-JIMSystem'
    )

    # Cmdlets to export from this module, for best performance, do not use wildcards and do not delete the entry, use an empty array if there are no cmdlets to export.
    CmdletsToExport = @()

    # Variables to export from this module
    VariablesToExport = @()

    # Aliases to export from this module, for best performance, do not use wildcards and do not delete the entry, use an empty array if there are no aliases to export.
    AliasesToExport = @(
        'Get-JIMConnectedSystemDomainController'
    )

    # Private data to pass to the module specified in RootModule/ModuleToProcess. This may also contain a PSData hashtable with additional module metadata used by PowerShell.
    PrivateData = @{
        PSData = @{
            # Tags applied to this module. These help with module discovery in online galleries.
            Tags = @('Identity', 'IAM', 'IdentityManagement', 'JIM', 'Synchronisation', 'Administration', 'Automation', 'DevOps')

            # A URL to the license for this module.
            LicenseUri = 'https://github.com/TetronIO/JIM/blob/main/LICENSE'

            # A URL to the main website for this project.
            ProjectUri = 'https://github.com/TetronIO/JIM'

            # A URL to an icon representing this module.
            # IconUri = ''

            # ReleaseNotes of this module
            ReleaseNotes = @'
## 0.7.1

### Fixed
- Sidebar background colour in the Navy O6 theme now matches the page background

For full changelog, see: https://github.com/TetronIO/JIM/blob/main/CHANGELOG.md
'@

            # Prerelease string of this module
            # Prerelease = ''

            # Flag to indicate whether the module requires explicit user acceptance for install/update/save
            RequireLicenseAcceptance = $false
        }
    }

    # HelpInfo URI of this module
    HelpInfoURI = 'https://github.com/TetronIO/JIM/wiki'
}
