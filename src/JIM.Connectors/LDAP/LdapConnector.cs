// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Connectors;
using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Exchange;
using JIM.Connectors.Resources;
using JIM.Models.Interfaces;
using JIM.Models.Localisation;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Utilities;
using Serilog;
using System.DirectoryServices.Protocols;
using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
namespace JIM.Connectors.LDAP;

public class LdapConnector : IConnector, IConnectorCapabilities, IConnectorDetectedCapabilities, IConnectorPartitionWatermarks, IConnectorObjectTypeReadOrder, IConnectorSettings, IConnectorObjectTypeSelectionValidation, IConnectorDisableMethod, IConnectorSchema, IConnectorPartitions, IConnectorDirectoryServers, IConnectorImportUsingCalls, IConnectorExportUsingCalls, IConnectorPasswordManagement, IConnectorPasswordPolicyDiscovery, IConnectorCertificateAware, IConnectorCredentialAware, IConnectorContainerCreation, IConnectorManagedScope, IConnectorContainment, IConnectorPartitionPlacement, IConnectorContainerObjectCounts, IConnectorRecommendedExportParallelism, IConnectorPhases, IConnectorSecureEndpoint, IConnectorObjectClassUsage, IConnectorUniquenessProbe, IConnectorSettingsCheck, IConnectorExchangeRecipients, IDisposable
{
    private LdapConnection? _connection;
    private Func<LdapConnection>? _connectionFactory;
    private LdapDirectoryType _directoryType = LdapDirectoryType.Generic;

    // Whether the directory behind the open export connection advertised the Permissive Modify control in its rootDSE.
    // Read once per export connection, never assumed: a directory that does not understand the (critical) control
    // refuses every modify carrying it.
    private bool _exportDirectoryAdvertisesPermissiveModify;

    /// <summary>
    /// The RootDSE <c>dnsHostName</c> of the server the export connection is bound to, read by
    /// <see cref="OpenExportConnection"/> and named on every result written over it (#2021, decision D3). Null before
    /// the connection opens, after it closes, and for a directory whose RootDSE does not say.
    /// </summary>
    private string? _exportDirectoryServer;

    private bool _disposed;
    private ICertificateProvider? _certificateProvider;
    private ICredentialProtection? _credentialProtection;
    private LdapTrustedCertificateDirectory? _trustDirectory;
    private LdapConnectorExport? _currentExport;

    /// <summary>
    /// The containers JIM manages, supplied via <see cref="IConnectorManagedScope"/>. Empty until JIM states a
    /// scope, which it does not do when the Connected System has no container selections, so an unset scope
    /// permits every write. Each container carries its own Container Scope, so a One Level container permits
    /// writes directly within it and not into anything beneath it.
    /// </summary>
    private IReadOnlyList<ConnectedSystemContainer> _managedScope = [];

    /// <inheritdoc />
    public void SetManagedScope(IReadOnlyList<ConnectedSystemContainer> selectedContainers)
    {
        _managedScope = selectedContainers;

        // Applies immediately when an export is already under way, and is otherwise handed to the exporter when
        // one is created.
        _currentExport?.SetManagedScope(selectedContainers);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The same rule the import builds its search scope from and the export guard enforces, so a preview of a
    /// container deselection counts exactly the objects an import would stop returning and an export would refuse
    /// to write to. Deliberately free of connection state: a preview asks this without ever opening a connection to
    /// the directory.
    /// </remarks>
    public bool IsWithinContainer(string? objectIdentifier, ConnectedSystemContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);

        return LdapConnectorUtilities.IsDnWithinContainerScope(objectIdentifier, container);
    }

    /// <inheritdoc />
    public IConnectorPartitionPlacer PreparePartitionPlacement(IReadOnlyCollection<ConnectedSystemPartition> partitions)
    {
        ArgumentNullException.ThrowIfNull(partitions);

        return new LdapPartitionPlacer(partitions);
    }

    /// <summary>
    /// The persisted connector state replayed by JIM at connection open (issue #230), including any
    /// pinned domain controller. Read by <see cref="OpenImportConnection"/> to resolve the effective
    /// server, and re-read by <see cref="CloseImportConnection"/>/<see cref="CloseExportConnection"/> as
    /// the base to merge a pin update into, so any other persisted field (the directory's type, its
    /// invocationId) survives untouched. It holds no Delta Import position: each Partition's is
    /// <see cref="_partitionWatermarks"/>.
    /// </summary>
    private string? _persistedConnectorData;

    /// <summary>
    /// The Delta Import watermark JIM holds for each Partition the run targets, handed over once before the import
    /// connection opens (#2715), and passed to every page's import unchanged. Null until JIM hands it, which the import
    /// reads as no watermark for any Partition.
    /// </summary>
    private IReadOnlyDictionary<int, string?>? _partitionWatermarks;

    /// <summary>
    /// The order JIM asked for the selected Object Types to be read in (#2492), handed over once before the import
    /// connection opens. Null until JIM hands one, which reads every type together, in the order the schema lists them.
    /// </summary>
    private IReadOnlyList<IReadOnlyList<int>>? _objectTypeReadOrder;

    /// <summary>
    /// Where a Full Import of a directory whose paging cookies are scoped to the connection stands between calls (#2521):
    /// the searches still reading, and the objects they have read that JIM has not yet been handed. Made by the first
    /// <see cref="ImportAsync"/> of a session, kept for every later call of the same run, since JIM keeps one Connector
    /// instance for the whole run, and closed with the import connection, which stops its searches and closes their
    /// connections.
    /// </summary>
    private LdapFullReadCursor? _fullReadCursor;

    /// <summary>
    /// Where the server used by the most recent <see cref="OpenImportConnection"/> call came from (issue
    /// #230 Phase 2). Only a connection resolved via <see cref="LdapServerResolutionSource.Pinned"/> can
    /// have its pin invalidated on failure; the other two sources are administrator-supplied or unpinned.
    /// </summary>
    private LdapServerResolutionSource? _lastResolutionSource;

    /// <summary>
    /// The plan the current import or export session was opened with, retained so a domain controller
    /// discovered from the rootDSE can be probed with the same credentials, port, timeout and TLS settings
    /// before it is pinned (issue #230 Phase 2).
    /// </summary>
    private ConnectionPlan? _openConnectionPlan;

    /// <summary>
    /// Set when a connection opened via a pinned domain controller fails after retries are exhausted.
    /// Read (and cleared) by <see cref="CloseImportConnection"/>, which returns persisted connector data
    /// with the pin removed so the next run re-discovers and re-pins via Host.
    /// </summary>
    private bool _pinInvalidatedByConnectionFailure;

    /// <summary>
    /// A newly discovered domain controller to pin, captured by <see cref="OpenExportConnection"/> when an
    /// AD-family directory has no Preferred Domain Controller configured and no pin yet exists. Read (and
    /// cleared) by <see cref="CloseExportConnection"/>. Import establishes/self-heals its own pin through
    /// the ordinary import-result persistence channel, so this field is export-only.
    /// </summary>
    private string? _exportDiscoveredPinnedServer;

    /// <summary>
    /// The directory type detected alongside <see cref="_exportDiscoveredPinnedServer"/>, used as the
    /// fallback directory type if no previous persisted connector data exists to merge the new pin into.
    /// </summary>
    private LdapDirectoryType? _exportDiscoveredDirectoryTypeForPin;

    #region IConnector members
    public string Identifier => ConnectorConstants.LdapConnectorIdentifier;

    public string Name => ConnectorConstants.LdapConnectorName;

    public string? Description => "Enables bi-directional synchronisation with LDAP compliant directories, including Microsoft Active Directory, OpenLDAP, and Samba AD.";

    public string? Url => "https://github.com/TetronIO/JIM";
    #endregion

    #region IConnectorCapability members
    public bool SupportsFullImport => true;
    public bool SupportsDeltaImport => true;
    public bool SupportsExport => true;
    public bool SupportsPartitions => true;
    public bool SupportsPartitionContainers => true;
    public bool SupportsSecondaryExternalId => true;
    public bool SupportsUserSelectedExternalId => false;
    public bool SupportsUserSelectedAttributeTypes => false;
    public bool SupportsUserSelectedAttributePlurality => false;
    public bool SupportsAutoConfirmExport => false;
    public bool SupportsParallelExport => true;
    public bool SupportsPaging => true;
    public bool SupportsFilePaths => false;

    public bool SupportsPasswordSet => true;

    public bool SupportsPasswordPolicyDiscovery => true;

    public bool SupportsUniquenessProbe => true;

    public bool SupportsUniquenessRejectionClassification => true;

    /// <summary>Disables an account the way its directory does: userAccountControl on Active Directory, nsAccountLock on 389 Directory Server, pwdAccountLockedTime on OpenLDAP.</summary>
    public bool SupportsDisable => true;

    // objectGUID, entryUUID and nsUniqueId are each unique within a directory whatever class an entry has, so an
    // entry arriving under a different Object Type is the same object having changed type (#2049).
    public bool ExternalIdsUniqueAcrossObjectTypes => true;

    // Attribute names in an LDAP directory come from the LDAP/AD vocabulary, so the Attribute Flow editor
    // can show the LDAP counterpart of each Metaverse Attribute. Advisory only; never read at sync time.
    public AttributeStandard SchemaStandard => AttributeStandard.Ldap;
    #endregion

    #region IConnectorSettings members
    // variablising the names to reduce repetition later on, i.e. when we go to consume setting values JIM passes in, or when validating administrator-supplied settings
    private readonly string _settingDirectoryServer = "Host";
    private readonly string _settingPreferredDomainController = LdapConnectorConstants.SETTING_PREFERRED_DOMAIN_CONTROLLER;
    private readonly string _settingGlobalCatalogServer = "Global Catalog Server";
    private readonly string _settingDirectoryServerPort = "Port";
    private readonly string _settingUseSecureConnection = "Use Secure Connection (LDAPS)?";
    private readonly string _settingConnectionTimeout = "Connection Timeout";
    private readonly string _settingUsername = LdapConnectorConstants.SETTING_USERNAME;
    private readonly string _settingPassword = "Password";
    private readonly string _settingAuthType = "Authentication Type";
    private readonly string _settingSearchTimeout = "Search Timeout";
    private readonly string _settingCreateContainersAsNeeded = "Create containers as needed?";
    private readonly string _settingMaxRetries = "Maximum Retries";
    private readonly string _settingRetryDelay = "Retry Delay (ms)";

    // Schema settings
    private readonly string _settingIncludeAuxiliaryClasses = "Include Auxiliary Classes";

    // Hierarchy settings
    private readonly string _settingSkipHiddenPartitions = "Skip Hidden Partitions";

    // Import settings
    private readonly string _settingImportConcurrency = "Import Concurrency";

    // Export settings
    private readonly string _settingExportConcurrency = "Export Concurrency";
    private readonly string _settingModifyBatchSize = "Modify Batch Size";
    private readonly string _settingGroupPlaceholderMemberDn = LdapConnectorConstants.SETTING_GROUP_PLACEHOLDER_MEMBER_DN;

    public List<ConnectorSetting> GetSettings()
    {
        return new List<ConnectorSetting>
        {
            new() { Name = "Directory Server", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.Heading },
            new() { Name = "Directory Server Info", Description = "Enter Active Directory domain controller, or LDAP server details below.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.Label },
            new() { Name = _settingDirectoryServer, Required = true, Description = "Supply a directory server/domain controller hostname or IP address. IP address is fastest.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.String },
            new() { Name = _settingPreferredDomainController, Required = false, Description = "Applies to Active Directory and Samba AD. A specific domain controller FQDN to always connect to. When left blank, JIM automatically discovers and pins the domain controller it reaches via the Host value. For LDAPS, use a name present in the domain controller's certificate.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.String },
            new() { Name = _settingDirectoryServerPort, Required = true, Description = "The port to connect to the directory service on. Use 389 for LDAP or 636 for LDAPS.", DefaultIntValue = LdapConnectorConstants.DEFAULT_LDAP_PORT, Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.Integer },
            new() { Name = _settingUseSecureConnection, Description = "Enable LDAPS (SSL/TLS) for encrypted communication. Requires appropriate port (typically 636).", DefaultCheckboxValue = false, Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.CheckBox },
            new() { Name = _settingConnectionTimeout, Required = true, Description = "How long to wait, in seconds, before giving up on trying to connect", DefaultIntValue = LdapConnectorConstants.DEFAULT_CONNECTION_TIMEOUT_SECONDS, Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.Integer },
            new() { Name = _settingGlobalCatalogServer, Required = false, Description = "Applies to Active Directory. The Global Catalog server JIM searches when it probes for a value already in use that must be unique across the whole forest (userPrincipalName, servicePrincipalName, mail and proxyAddresses), so a value held in another domain is found. JIM connects on port 3268, or 3269 with LDAPS, with the credentials below. When left blank, JIM uses the domain controller it connects to, if that is a Global Catalog and the forest has more than one domain. For LDAPS, use a name present in the server's certificate.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.String },

            new() { Name = "Credentials", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.Heading },
            new() { Name = _settingUsername, Required = true, Description = "What's the username for the service account you want to use to connect to the directory service using? i.e. corp\\svc-jim-adc", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.String  },
            new() { Name = _settingPassword, Required = true, Description = "What's the password for the service account you want to use to connect to the directory service with?", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.StringEncrypted },
            new() { Name = _settingAuthType, Required = true, Description = "How JIM signs in to the directory with this credential. Use Simple, over LDAPS. NTLM does not work in JIM, is deprecated and will be removed in JIM 2.0.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.DropDown, DropDownValues = new() { LdapConnectorConstants.SETTING_AUTH_TYPE_SIMPLE, LdapConnectorConstants.SETTING_AUTH_TYPE_NTLM }},

            new() { Name = "Import Settings", Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.Heading },
            new() { Name = _settingSearchTimeout, Required = false, Description = "Maximum time in seconds to wait for LDAP search results. Default is 300 (5 minutes).", DefaultIntValue = 300, Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.Integer },
            new() { Name = _settingImportConcurrency, Required = false, Description = "Maximum number of parallel LDAP connections used during full imports from OpenLDAP, 389 Directory Server and Generic directories. Each connection handles one container and object type combination independently, avoiding RFC 2696 paging cookie limitations. Not used for Active Directory. Default is 4. Recommended range: 2-8.", DefaultIntValue = LdapConnectorConstants.DEFAULT_IMPORT_CONCURRENCY, Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.Integer },

            new() { Name = "Retry Settings", Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.Heading },
            new() { Name = _settingMaxRetries, Required = false, Description = "Maximum number of retry attempts for transient failures. Default is 3.", DefaultIntValue = LdapConnectorConstants.DEFAULT_MAX_RETRIES, Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.Integer },
            new() { Name = _settingRetryDelay, Required = false, Description = "Initial delay between retries in milliseconds. Uses exponential backoff. Default is 1000ms.", DefaultIntValue = LdapConnectorConstants.DEFAULT_RETRY_DELAY_MS, Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.Integer },

            new() { Name = "Schema Discovery", Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.Heading },
            new() { Name = _settingIncludeAuxiliaryClasses, Description = "Applies to Active Directory only. When enabled, auxiliary object classes are included in schema discovery alongside structural classes. Enable this if you need to import or export objects whose primary class is declared as auxiliary in the directory schema. RFC 4512 directories (OpenLDAP, 389 Directory Server) always discover auxiliary classes, because JIM merges the ones an administrator selects into the structural Object Type they extend.", DefaultCheckboxValue = false, Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.CheckBox },

            new() { Name = "Container Provisioning", Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.Heading },
            new() { Name = _settingCreateContainersAsNeeded, Description = "i.e. create OUs as needed when provisioning new objects.", DefaultCheckboxValue = false, Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.CheckBox },

            new() { Name = "Hierarchy Settings", Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.Heading },
            new() { Name = _settingSkipHiddenPartitions, Description = "Skip hidden partitions (Configuration, Schema, DNS zones) when refreshing hierarchy. Improves performance significantly.", DefaultCheckboxValue = true, Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.CheckBox },

            // Export settings
            new() { Name = "Export Settings", Category = ConnectedSystemSettingCategory.Export, Type = ConnectedSystemSettingType.Heading },
            new() { Name = _settingExportConcurrency, Required = false, Description = "Maximum number of concurrent LDAP operations during export. Higher values improve throughput but increase load on the target directory. Left at the default of 4, JIM raises it on schema import: to 16 for Active Directory and 389 Directory Server, and to 8 for OpenLDAP, which then sends 4 batches at once rather than 2. Samba AD and other directories stay at 4.", DefaultIntValue = LdapConnectorConstants.DEFAULT_EXPORT_CONCURRENCY, Category = ConnectedSystemSettingCategory.Export, Type = ConnectedSystemSettingType.Integer },
            new() { Name = _settingModifyBatchSize, Required = false, Description = "Maximum number of values per multi-valued attribute modification in a single LDAP request. When adding or removing many values from a multi-valued attribute (e.g., group members), changes are split into batches of this size. Lower values improve compatibility with constrained LDAP servers; higher values improve throughput, especially for very large groups. Default is 1000. Recommended range: 100-2000.", DefaultIntValue = LdapConnectorConstants.DEFAULT_MODIFY_BATCH_SIZE, Category = ConnectedSystemSettingCategory.Export, Type = ConnectedSystemSettingType.Integer },

            // Exchange (#2021)
            new() { Name = "Exchange", Category = ConnectedSystemSettingCategory.Export, Type = ConnectedSystemSettingType.Heading },
            new() { Name = LdapConnectorConstants.SETTING_MANAGE_EXCHANGE_RECIPIENTS, Description = "Active Directory only. Makes the objects this Connected System provisions Exchange recipients (mailboxes, mail users, mail contacts and mail-enabled groups), as declared by the Exchange attributes their Synchronisation Rules flow.", DefaultCheckboxValue = false, Category = ConnectedSystemSettingCategory.Export, Type = ConnectedSystemSettingType.CheckBox },
            new() { Name = LdapConnectorConstants.SETTING_EXCHANGE_SERVER, RequiredWhenSetting = LdapConnectorConstants.SETTING_MANAGE_EXCHANGE_RECIPIENTS, RequiredWhenValue = "true", Description = "The Exchange server JIM signs in to, as the account above, to create and update recipients: its host name, such as ex1.panoply.local, or its full remote PowerShell address. A host name uses http, where Kerberos encrypts the session; for an https:// address, add the certificate authority that issued the server's certificate in Certificates. JIM works out the Kerberos sign-in from the directory settings.", Category = ConnectedSystemSettingCategory.Export, Type = ConnectedSystemSettingType.String },

            // Disabling accounts (#3355): how, never whether; whether is the export rule's Deprovisioning Action
            new() { Name = "Disabling Accounts", Category = ConnectedSystemSettingCategory.Export, Type = ConnectedSystemSettingType.Heading },
            new() { Name = "Disabling Accounts Info", Description = "How this Connected System disables an account when an export Synchronisation Rule's Deprovisioning Action is Disable. With both fields empty, JIM uses the directory's built-in method: the disable bit of userAccountControl on Active Directory and Samba AD, nsAccountLock TRUE on 389 Directory Server, and pwdAccountLockedTime on OpenLDAP. A generic LDAP directory has no built-in method, so it needs both fields. Where the rule re-enables returning people, JIM undoes the same method: it clears that bit, removes that attribute, or writes Enable Value.", Category = ConnectedSystemSettingCategory.Export, Type = ConnectedSystemSettingType.Label },
            new() { Name = LdapConnectorConstants.SETTING_DISABLE_ATTRIBUTE, Required = false, Description = "The attribute JIM sets to disable an account, such as loginDisabled. Leave empty to use the directory's built-in method.", Category = ConnectedSystemSettingCategory.Export, Type = ConnectedSystemSettingType.String },
            new() { Name = LdapConnectorConstants.SETTING_DISABLE_VALUE, Required = false, Description = "The value that marks an account disabled, such as TRUE. Needed when Disable Attribute is set.", Category = ConnectedSystemSettingCategory.Export, Type = ConnectedSystemSettingType.String },
            new() { Name = LdapConnectorConstants.SETTING_ENABLE_VALUE, Required = false, Description = "The value JIM writes to Disable Attribute to re-enable a returning person's account, such as FALSE. Leave empty to remove the attribute instead.", Category = ConnectedSystemSettingCategory.Export, Type = ConnectedSystemSettingType.String },

            new() { Name = "Group Membership", Category = ConnectedSystemSettingCategory.Export, Type = ConnectedSystemSettingType.Heading },
            new() { Name = _settingGroupPlaceholderMemberDn, Required = false, Description = "Placeholder member DN used for group object classes that require at least one member (e.g. groupOfNames). When a group has no real members, this value is added to satisfy the schema constraint. It is automatically filtered out during import. Only applies to non-AD directories. Default: cn=placeholder. If your directory has referential integrity enabled, set this to an existing entry's DN.", DefaultStringValue = LdapConnectorConstants.DEFAULT_GROUP_PLACEHOLDER_MEMBER_DN, Category = ConnectedSystemSettingCategory.Export, Type = ConnectedSystemSettingType.String }
        };
    }

    /// <summary>
    /// Validates LdapConnector setting values using custom business logic.
    /// </summary>
    public List<ConnectorSettingValueValidationResult> ValidateSettingValues(List<ConnectedSystemSettingValue> settingValues, ILogger logger)
    {
        logger.Verbose($"ValidateSettingValues() called for {Name}");
        var response = new List<ConnectorSettingValueValidationResult>();

        // generic required, required-group and required-when validation is handled centrally by ConnectorSettingValidator
        // (invoked by the application layer before this method); only LDAP-specific rules live here.

        // the Disable Attribute override (#3355) is judged on the values alone, so it is reported even when the directory
        // cannot be reached
        response.AddRange(LdapDisableMethod.ValidatePairing(settingValues));

        // NTLM (deprecated, #3299) fails inside the LDAP client library whatever the directory is, so the setting at fault
        // is named rather than the connection tested. No save with it could pass before either: the test always failed.
        var authenticationType = settingValues.SingleOrDefault(sv => sv.Setting.Name == _settingAuthType);
        if (authenticationType?.StringValue == LdapConnectorConstants.SETTING_AUTH_TYPE_NTLM)
        {
            response.Add(ConnectorSettingValueValidationResult.Failure(authenticationType, LdapBindRefusal.NtlmDeprecated));
            return response;
        }

        // validate that we can connect to the directory service with the supplied setting credentials, learning what
        // kind of directory it is on the way
        var connectivityTestResult = TestDirectoryConnectivity(settingValues, logger, out var directoryType);
        if (!connectivityTestResult.IsValid)
        {
            response.Add(connectivityTestResult);
            return response;
        }

        var manageExchange = settingValues.SingleOrDefault(sv => sv.Setting.Name == LdapConnectorConstants.SETTING_MANAGE_EXCHANGE_RECIPIENTS);
        if (LdapExchangeSettings.DirectoryTypeRefusalMessage(manageExchange?.CheckboxValue == true, directoryType) is { } refusal)
            response.Add(ConnectorSettingValueValidationResult.Failure(manageExchange, refusal));

        return response;
    }
    #endregion

    #region IConnectorObjectTypeSelectionValidation members
    /// <summary>
    /// Refuses a Disable Attribute (#3355) that no Object Type in the schema JIM last read from the directory has, so a
    /// misspelt attribute is caught when it is saved rather than by the first leaver's disable.
    /// </summary>
    public List<ConnectorSettingValueValidationResult> ValidateObjectTypeSelection(List<ConnectedSystemSettingValue> settingValues, IReadOnlyCollection<ConnectedSystemObjectType> objectTypes, ILogger logger)
    {
        logger.Verbose($"ValidateObjectTypeSelection() called for {Name}");
        return LdapDisableMethod.ValidateAgainstSchema(settingValues, objectTypes);
    }
    #endregion

    #region IConnectorSettingsCheck members
    /// <summary>
    /// The Exchange check behind <see cref="CheckSettingsAsync"/>. Replaceable so tests can stand a fake Exchange in.
    /// </summary>
    internal LdapExchangeSettingsCheck ExchangeSettingsCheck { get; set; } = LdapExchangeSettingsCheck.ForThisProcess();

    /// <summary>
    /// When Exchange recipients are managed (#2021, PRD requirements 2 and 3), signs in to Exchange as the directory
    /// account, with the Kerberos sign-in worked out from the directory: a sign-in that fails refuses the save, and an
    /// account that may not run some of the commands JIM needs is a warning. Learns the Exchange version and the sign-in
    /// it used. With Exchange not managed, there is nothing to check, and nothing learnt.
    /// </summary>
    public async Task<ConnectorSettingsCheckResult> CheckSettingsAsync(List<ConnectedSystemSettingValue> settingValues, ILogger logger, CancellationToken cancellationToken)
    {
        if (!ManagesExchangeRecipients(settingValues))
            return new ConnectorSettingsCheckResult();

        var signIn = ResolveExchangeSignIn(settingValues, logger);
        if (signIn.Refusal != null)
            return ExchangeCheckRefused(signIn.RefusedSetting, signIn.Refusal);

        var trustedCertificates = ServerCertificateDiagnosis.LoadTrustedCertificates(_certificateProvider);
        try
        {
            return await ExchangeSettingsCheck.CheckAsync(signIn.SignIn!, signIn.Endpoint!, signIn.Password!, [.. trustedCertificates], signIn.ServerSetting, logger, cancellationToken);
        }
        finally
        {
            foreach (var certificate in trustedCertificates)
                certificate.Dispose();
        }
    }

    private static bool ManagesExchangeRecipients(IEnumerable<ConnectedSystemSettingValue> settingValues) =>
        settingValues.SingleOrDefault(sv => sv.Setting.Name == LdapConnectorConstants.SETTING_MANAGE_EXCHANGE_RECIPIENTS)?.CheckboxValue == true;

    /// <summary>
    /// The Kerberos sign-in to Exchange, worked out from the directory settings (#2021, D8): the endpoint from the Exchange
    /// server setting, and the principal, realm and KDC from the directory account, read over a connection of its own.
    /// Or why it cannot be, naming the setting at fault.
    /// </summary>
    private ExchangeSignIn ResolveExchangeSignIn(List<ConnectedSystemSettingValue> settingValues, ILogger logger)
    {
        var serverSetting = settingValues.SingleOrDefault(sv => sv.Setting.Name == LdapConnectorConstants.SETTING_EXCHANGE_SERVER);
        var endpoint = LdapExchangeSignIn.ParseExchangeServer(serverSetting?.StringValue);
        if (endpoint.Endpoint == null)
            return ExchangeSignIn.Refused(serverSetting, endpoint.Refusal!);

        var usernameSetting = settingValues.SingleOrDefault(sv => sv.Setting.Name == _settingUsername);
        var passwordSetting = settingValues.SingleOrDefault(sv => sv.Setting.Name == _settingPassword);
        if (usernameSetting?.StringValue is not { Length: > 0 } username || passwordSetting?.StringEncryptedValue is not { Length: > 0 } storedPassword)
            return ExchangeSignIn.Refused(usernameSetting, "JIM signs in to Exchange as the directory account, so it needs the Username and Password above.");

        LdapExchangeSignInResolution resolution;
        try
        {
            // No persisted state, so it reaches the Preferred Domain Controller or the Host, and the domain controller it
            // reaches is the KDC the sign-in asks.
            OpenImportConnection(settingValues, null, logger);
            resolution = LdapExchangeDirectoryLookup.Resolve(_connection!, username, logger);
        }
        catch (Exception ex) when (ex is LdapException or DirectoryOperationException or InvalidSettingValuesException)
        {
            // A directory that refuses the credentials refuses Exchange's sign-in too; one that cannot be reached may
            // answer later.
            var kind = ex is LdapException ldap
                ? ldap.ErrorCode == InvalidCredentialsErrorCode ? ExchangeChangeFailureKind.AuthenticationFailed : ExchangeChangeFailureKind.Unreachable
                : ExchangeChangeFailureKind.Refused;
            return ExchangeSignIn.Refused(usernameSetting, $"JIM could not read the directory account to sign in to Exchange as: {ex.Message}", kind);
        }
        finally
        {
            CloseImportConnection();
        }

        if (resolution.SignIn == null)
            return ExchangeSignIn.Refused(usernameSetting, resolution.Refusal!);

        var password = _credentialProtection?.Unprotect(storedPassword) ?? storedPassword;
        return new ExchangeSignIn(resolution.SignIn, endpoint.Endpoint, password, serverSetting, null, null, ExchangeChangeFailureKind.Refused);
    }

    /// <summary>LDAP's result code for credentials the directory refuses (RFC 4511, invalidCredentials).</summary>
    private const int InvalidCredentialsErrorCode = 49;

    /// <summary>
    /// A resolved Exchange sign-in, or the reason there is none and, for the delivery lane, what kind of failure that is: a
    /// setting a person must correct is Refused, so its changes park; a directory that cannot be reached retries.
    /// </summary>
    private sealed record ExchangeSignIn(LdapExchangeKerberosSignIn? SignIn, Uri? Endpoint, string? Password, ConnectedSystemSettingValue? ServerSetting,
        ConnectedSystemSettingValue? RefusedSetting, string? Refusal, ExchangeChangeFailureKind RefusalKind)
    {
        internal static ExchangeSignIn Refused(ConnectedSystemSettingValue? setting, string reason,
            ExchangeChangeFailureKind kind = ExchangeChangeFailureKind.Refused) =>
            new(null, null, null, null, setting, reason, kind);
    }

    // ---- Exchange recipients (IConnectorExchangeRecipients, #2021) ---------------------------------------------------

    /// <summary>
    /// The Exchange delivery the lane's changes are converged through. Replaced in tests to stand a session in for Exchange.
    /// </summary>
    internal LdapExchangeRecipientDelivery ExchangeRecipientDelivery { get; set; } = LdapExchangeRecipientDelivery.ForThisProcess();

    public bool IsManagingExchangeRecipients(IList<ConnectedSystemSettingValue> settings) => ManagesExchangeRecipients(settings);

    /// <summary>
    /// Signs in to Exchange as the directory account, with the same Kerberos sign-in the settings check uses. A sign-in
    /// that cannot be worked out from the settings is refused, so its changes park for a person; a directory that cannot
    /// be reached, or an Exchange that cannot, is retried.
    /// </summary>
    public async Task OpenExchangeSessionAsync(IList<ConnectedSystemSettingValue> settings, CancellationToken cancellationToken)
    {
        var signIn = ResolveExchangeSignIn([.. settings], Log.Logger);
        if (signIn.Refusal != null)
            throw new ExchangeSessionException(signIn.RefusalKind, signIn.Refusal);

        var trustedCertificates = ServerCertificateDiagnosis.LoadTrustedCertificates(_certificateProvider);
        try
        {
            await ExchangeRecipientDelivery.OpenAsync(signIn.SignIn!, signIn.Endpoint!, signIn.Password!, [.. trustedCertificates], cancellationToken);
        }
        finally
        {
            foreach (var certificate in trustedCertificates)
                certificate.Dispose();
        }
    }

    public Task<ExchangeConvergeResult> ConvergeAsync(ExchangeRecipientTarget target, ExchangeDeclaredState declared, CancellationToken cancellationToken) =>
        ExchangeRecipientDelivery.ConvergeAsync(target, declared, cancellationToken);

    public ExchangeSessionStatistics GetSessionStatistics() => ExchangeRecipientDelivery.Statistics;

    public void CloseExchangeSession() => ExchangeRecipientDelivery.Close();

    private static ConnectorSettingsCheckResult ExchangeCheckRefused(ConnectedSystemSettingValue? settingValue, string message) => new()
    {
        Results = [new ConnectorSettingValueValidationResult { SettingValue = settingValue, IsValid = false, ErrorMessage = message }]
    };
    #endregion

    #region IConnectorSchema members
    public async Task<ConnectorSchema> GetSchemaAsync(List<ConnectedSystemSettingValue> settingValues, ILogger logger)
    {
        // No persisted connector state applies to a schema-only connection.
        OpenImportConnection(settingValues, null, logger);

        try
        {
            if (_connection == null)
                throw new InvalidOperationException("No connection available to get schema with");

            var includeAuxiliaryClasses = settingValues.SingleOrDefault(q => q.Setting.Name == _settingIncludeAuxiliaryClasses)?.CheckboxValue ?? false;

            var rootDse = LdapConnectorUtilities.GetBasicRootDseInformation(_connection, logger);

            // Auto-tune settings based on the detected directory type.
            // This modifies setting values in-place; the application layer persists
            // the Connected System after schema import, saving any changes.
            AutoTuneExportConcurrency(settingValues, rootDse, logger);

            var manageExchangeRecipients = settingValues.SingleOrDefault(q => q.Setting.Name == LdapConnectorConstants.SETTING_MANAGE_EXCHANGE_RECIPIENTS)?.CheckboxValue ?? false;
            var ldapConnectorSchema = new LdapConnectorSchema(new LdapOperationExecutor(_connection), logger, rootDse, includeAuxiliaryClasses,
                manageExchangeRecipients);
            return await ldapConnectorSchema.GetSchemaAsync();
        }
        finally
        {
            CloseImportConnection();
        }
    }
    #endregion

    #region IConnectorObjectClassUsage members
    public async Task<ObjectClassUsageResult> ReadObjectClassUsageAsync(
        ConnectedSystem connectedSystem,
        ObjectClassUsageRequest request,
        ILogger logger,
        CancellationToken cancellationToken,
        IConnectorProgress progress)
    {
        // Its own connection, as schema discovery takes: this runs as a worker task of its own rather than as part
        // of a synchronisation run, so there is no import connection already open to borrow.
        OpenImportConnection(connectedSystem.SettingValues, null, logger);

        try
        {
            if (_connection == null)
                throw new InvalidOperationException("No connection available to read object class usage with");

            var rootDse = LdapConnectorUtilities.GetBasicRootDseInformation(_connection, logger);
            var usage = new LdapConnectorObjectClassUsage(_connection, logger, rootDse);
            return await usage.ReadAsync(connectedSystem, request, cancellationToken, progress);
        }
        finally
        {
            CloseImportConnection();
        }
    }
    #endregion

    #region Auto-tuning
    /// <summary>
    /// Auto-tunes export concurrency based on the detected directory type, but only if the
    /// administrator has not manually changed the value from the default. This respects
    /// intentional admin overrides while optimising performance for the specific directory.
    /// </summary>
    internal static void AutoTuneExportConcurrency(
        List<ConnectedSystemSettingValue> settingValues,
        LdapConnectorRootDse rootDse,
        ILogger logger)
    {
        var exportConcurrencySetting = settingValues
            .FirstOrDefault(s => s.Setting.Name == "Export Concurrency");

        if (exportConcurrencySetting == null)
            return;

        var currentValue = exportConcurrencySetting.IntValue
            ?? LdapConnectorConstants.DEFAULT_EXPORT_CONCURRENCY;

        // Only auto-tune if the current value matches the default.
        // If an admin has manually changed it, respect their choice.
        if (currentValue != LdapConnectorConstants.DEFAULT_EXPORT_CONCURRENCY)
        {
            logger.Debug(
                "Export Concurrency is {CurrentValue} (manually configured), skipping auto-tune",
                currentValue);
            return;
        }

        var recommended = rootDse.RecommendedExportConcurrency;
        if (recommended == currentValue)
            return;

        logger.Information(
            "Auto-tuning Export Concurrency from {OldValue} to {NewValue} for directory type {DirectoryType}",
            currentValue, recommended, rootDse.DirectoryType);

        exportConcurrencySetting.IntValue = recommended;
    }
    #endregion

    #region IConnectorPartitions members
    public async Task<List<ConnectorPartition>> GetPartitionsAsync(List<ConnectedSystemSettingValue> settingValues, ILogger logger)
    {
        // No persisted connector state applies to a partition-discovery-only connection.
        OpenImportConnection(settingValues, null, logger);

        try
        {
            if (_connection == null)
                throw new InvalidOperationException("No connection available to get partitions with");

            var skipHiddenPartitions = settingValues.SingleOrDefault(q => q.Setting.Name == _settingSkipHiddenPartitions)?.CheckboxValue ?? true;

            // Detect directory type so partition discovery can use the appropriate mechanism
            var rootDse = LdapConnectorUtilities.GetBasicRootDseInformation(_connection, logger);

            var ldapConnectorPartitions = new LdapConnectorPartitions(new LdapOperationExecutor(_connection), logger, rootDse.DirectoryType);
            return await ldapConnectorPartitions.GetPartitionsAsync(skipHiddenPartitions);
        }
        finally
        {
            CloseImportConnection();
        }
    }
    #endregion

    #region IConnectorContainerObjectCounts members
    /// <summary>
    /// Counts the objects each Container in a partition holds, using one attribute-free paged subtree search.
    /// </summary>
    /// <remarks>
    /// Opens its own connection, exactly as partition discovery does, because it runs from the portal rather than
    /// inside a Run Profile execution and has no session to borrow.
    /// </remarks>
    public async Task<ConnectorContainerObjectCountResult> GetContainerObjectCountsAsync(
        List<ConnectedSystemSettingValue> settingValues,
        ConnectorPartition connectorPartition,
        IReadOnlyList<string> objectTypeNames,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connectorPartition);
        ArgumentNullException.ThrowIfNull(objectTypeNames);

        OpenImportConnection(settingValues, null, logger);

        try
        {
            if (_connection == null)
                throw new InvalidOperationException("No connection available to count Container objects with");

            var rootDse = LdapConnectorUtilities.GetBasicRootDseInformation(_connection, logger);
            var containerCounts = new LdapConnectorContainerCounts(
                new LdapOperationExecutor(_connection), logger, rootDse.SupportsPaging);

            return await containerCounts.CountAsync(connectorPartition, objectTypeNames, cancellationToken);
        }
        finally
        {
            CloseImportConnection();
        }
    }
    #endregion

    #region IConnectorDetectedCapabilities members
    /// <summary>
    /// Maps the rootDSE facts JIM already persists between synchronisation runs (issue #230's
    /// <see cref="LdapConnectorRootDse"/>) to human-readable capability facts for display on the Connected
    /// System details page. Tolerates null/empty/corrupt persisted data (returns an empty list) and old
    /// baselines missing newer properties (those simply deserialise to their defaults and, where the
    /// property is optional, are omitted below rather than shown blank).
    /// </summary>
    public List<ConnectorCapability> GetDetectedCapabilities(string? persistedConnectorData, ILogger logger)
    {
        if (string.IsNullOrEmpty(persistedConnectorData))
            return [];

        LdapConnectorRootDse? rootDse;
        try
        {
            rootDse = JsonSerializer.Deserialize<LdapConnectorRootDse>(persistedConnectorData);
        }
        catch (JsonException ex)
        {
            logger.Warning(ex, "GetDetectedCapabilities: Failed to deserialise persisted connector data. Returning no detected capabilities.");
            return [];
        }

        if (rootDse == null)
            return [];

        var capabilities = new List<ConnectorCapability>
        {
            new() { Name = "Directory Type", Value = DescribeDirectoryTypeForCapabilities(rootDse.DirectoryType) }
        };

        if (!string.IsNullOrEmpty(rootDse.VendorName))
            capabilities.Add(new ConnectorCapability { Name = "Vendor", Value = rootDse.VendorName });

        if (!string.IsNullOrEmpty(rootDse.DnsHostName))
            capabilities.Add(new ConnectorCapability { Name = "DNS Host Name", Value = rootDse.DnsHostName });

        // Boolean fact: always shown, unlike the optional string facts above, because "Not Supported" is
        // itself useful information and there is no "not yet known" state distinct from it here.
        capabilities.Add(new ConnectorCapability { Name = "Paging", Value = rootDse.SupportsPaging ? "Supported" : "Not Supported" });

        if (!string.IsNullOrEmpty(rootDse.PinnedDirectoryServer))
            capabilities.Add(new ConnectorCapability { Name = "Pinned Directory Server", Value = rootDse.PinnedDirectoryServer });

        if (rootDse.InvocationId.HasValue)
            capabilities.Add(new ConnectorCapability { Name = "Invocation Id", Value = rootDse.InvocationId.Value.ToString() });

        return capabilities;
    }

    /// <summary>
    /// How this Connected System disables an account (#3355): its Disable Attribute and Disable Value where both are
    /// set, otherwise the built-in method of the directory type learnt on the last connection. Null before any connection
    /// has said what kind of directory it is, unless the settings already answer.
    /// </summary>
    public ConnectorDisableMethod? DescribeDisableMethod(IReadOnlyCollection<ConnectedSystemSettingValue> settingValues, string? persistedConnectorData)
    {
        var (attribute, value) = LdapDisableMethod.Override(settingValues);
        if (attribute != null && value != null)
            return new ConnectorDisableMethod(attribute, value, FromSettings: true);

        LdapConnectorRootDse? rootDse = null;
        if (!string.IsNullOrEmpty(persistedConnectorData))
        {
            try
            {
                rootDse = JsonSerializer.Deserialize<LdapConnectorRootDse>(persistedConnectorData);
            }
            catch (JsonException)
            {
                // unreadable persisted data says nothing about the directory, as no connection yet would not
            }
        }

        if (rootDse == null)
            return null;

        return LdapDisableMethod.Resolve(rootDse.DirectoryType, settingValues) is { } mechanism
            ? new ConnectorDisableMethod(mechanism.Attribute, mechanism.Value, mechanism.FromSettings)
            : new ConnectorDisableMethod(null, null, false);
    }

    /// <summary>
    /// Whether a value of the method's attribute marks the account disabled (#3356): the disable bit where the attribute is
    /// Active Directory's flag word, otherwise the value the method writes.
    /// </summary>
    public bool MarksAccountDisabled(ConnectorDisableMethod method, ConnectedSystemObjectAttributeValue value)
    {
        if (method.Value != null)
            return string.Equals(value.BoolValue?.ToString() ?? value.StringValue, method.Value, StringComparison.OrdinalIgnoreCase);

        var flags = value.LongValue ?? value.IntValue ?? (long.TryParse(value.StringValue, out var parsed) ? parsed : null as long?);
        return flags is { } word && (word & LdapConnectorConstants.UAC_ACCOUNTDISABLE) != 0;
    }

    private static string DescribeDirectoryTypeForCapabilities(LdapDirectoryType directoryType) => directoryType switch
    {
        LdapDirectoryType.ActiveDirectory => "Active Directory",
        LdapDirectoryType.SambaAD => "Samba AD",
        LdapDirectoryType.OpenLDAP => "OpenLDAP",
        LdapDirectoryType.Generic => "Generic",
        LdapDirectoryType.DirectoryServer389 => "389 Directory Server",
        _ => "Generic"

    };
    #endregion

    #region IConnectorObjectTypeReadOrder members
    /// <inheritdoc />
    /// <remarks>
    /// Governs only the full read of a directory whose paging cookies are scoped to the connection (OpenLDAP, 389
    /// Directory Server, a generic directory), which reads each Container and Object Type with a search of its own:
    /// a group's searches start once every earlier group's have been read. Active Directory reads every search on one
    /// connection, a page of each per call, so it has no order to follow.
    /// </remarks>
    public void SetObjectTypeReadOrder(IReadOnlyList<IReadOnlyList<int>> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        _objectTypeReadOrder = groups;
    }
    #endregion

    #region IConnectorPartitionWatermarks members
    /// <inheritdoc />
    public void SetPartitionWatermarks(IReadOnlyDictionary<int, string?> watermarks)
    {
        ArgumentNullException.ThrowIfNull(watermarks);
        _partitionWatermarks = watermarks;
    }

    /// <summary>
    /// Reads one Partition's Delta Import watermark as its change source holds it: the highest committed Update
    /// Sequence Number (Active Directory, Samba AD), the access log time (OpenLDAP), or the last change log entry (389
    /// Directory Server and generic directories). The domain controller a USN was issued by, and whether an access log
    /// time names a logged entry, are what JIM checks the watermark against, not where it is, so they are not described.
    /// One point, unscoped: JIM scopes it by the Partition's name. Never throws.
    /// </summary>
    public ImportWatermarkDescription? DescribePartitionWatermark(string? value, ILogger logger)
    {
        var watermark = LdapPartitionWatermark.Parse(value, logger);
        if (watermark == null)
            return null;

        return watermark.Kind switch
        {
            LdapDeltaSourceKind.Usn when watermark.Usn.HasValue =>
                Watermark("Update Sequence Number", new ImportWatermarkPoint { Number = watermark.Usn }),
            LdapDeltaSourceKind.Changelog when watermark.ChangeNumber.HasValue =>
                Watermark("change log entry", new ImportWatermarkPoint { Number = watermark.ChangeNumber }),
            LdapDeltaSourceKind.Accesslog when TryParseAccesslogTimestamp(watermark.AccesslogTimestamp, out var time) =>
                Watermark("access log", new ImportWatermarkPoint { Time = time }),
            _ => null
        };

        static ImportWatermarkDescription Watermark(string kind, ImportWatermarkPoint point) => new() { Kind = kind, Points = [point] };
    }

    /// <summary>
    /// The access log's reqStart values are GeneralizedTime in UTC, with or without a fraction of a second.
    /// </summary>
    private static bool TryParseAccesslogTimestamp(string? value, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrEmpty(value))
            return false;

        if (!DateTime.TryParseExact(value, ["yyyyMMddHHmmss.FFFFFF'Z'", "yyyyMMddHHmmss'Z'"], CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
            return false;

        utc = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
        return true;
    }
    #endregion

    #region IConnectorDirectoryServers members
    /// <summary>
    /// Domain controllers for the Preferred Domain Controller setting, and Exchange servers for the Exchange server
    /// setting (#2021). Both are read from the forest's configuration partition, so discovery only succeeds against
    /// Active Directory and Samba AD (see <see cref="GetDirectoryServersAsync"/>).
    /// </summary>
    public IReadOnlyList<ConnectorDirectoryServerDiscovery> DirectoryServerDiscoveries { get; } =
    [
        new(LdapConnectorConstants.SETTING_PREFERRED_DOMAIN_CONTROLLER, "domain controllers"),
        new(LdapConnectorConstants.SETTING_EXCHANGE_SERVER, "Exchange servers")
    ];

    /// <summary>
    /// Lists the servers in the connected AD-family directory's forest for one setting: its domain controllers, with
    /// the Active Directory Site each belongs to, for Preferred Domain Controller (issue #1167); or its Exchange
    /// servers, with Site and version, for Exchange server (#2021). Purely informational: this never writes to any
    /// setting, and only Active Directory / Samba AD are supported, since discovery relies on the configuration
    /// partition that other LDAP directories do not have.
    /// </summary>
    /// <exception cref="NotSupportedException">No discovery fills that setting, or the connected directory is not AD-family.</exception>
    public async Task<ConnectorDirectoryServerDiscoveryResult> GetDirectoryServersAsync(List<ConnectedSystemSettingValue> settingValues, string targetSettingName, ILogger logger)
    {
        var discovery = DirectoryServerDiscoveries.FirstOrDefault(d => d.TargetSettingName == targetSettingName)
            ?? throw new NotSupportedException($"The LDAP Connector cannot discover servers for the setting '{targetSettingName}'.");

        // No persisted connector state applies to a discovery-only connection.
        OpenImportConnection(settingValues, null, logger);

        try
        {
            if (_connection == null)
                throw new InvalidOperationException("No connection available to discover directory servers with");

            var rootDse = LdapConnectorUtilities.GetBasicRootDseInformation(_connection, logger);
            if (!rootDse.IsActiveDirectoryFamily)
                throw new NotSupportedException(DirectoryServerDiscoveryUnsupportedMessage(rootDse.DirectoryType, discovery.ServerTerm));

            var ldapConnectorDirectoryServers = new LdapConnectorDirectoryServers(new LdapOperationExecutor(_connection), logger, rootDse.SupportsPaging);
            return targetSettingName == LdapConnectorConstants.SETTING_EXCHANGE_SERVER
                ? await ldapConnectorDirectoryServers.GetExchangeServersAsync()
                : await ldapConnectorDirectoryServers.GetDirectoryServersAsync();
        }
        finally
        {
            CloseImportConnection();
        }
    }
    #endregion

    #region IConnectorImportUsingCalls members
    public void OpenImportConnection(List<ConnectedSystemSettingValue> settingValues, string? persistedConnectorData, ILogger logger)
    {
        // Replayed by CloseImportConnection/CloseExportConnection as the base to merge a pin update into
        // (issue #230), and consulted below to resolve the effective server for this connection.
        _persistedConnectorData = persistedConnectorData;

        logger.Verbose("OpenImportConnection() called");
        var plan = BuildConnectionPlan(settingValues, logger);
        _connectionFactory = plan.Factory;
        // Retained for the duration of the session so a domain controller discovered from the rootDSE can be
        // probed with the same credentials and TLS settings before it is pinned (issue #230 Phase 2).
        _openConnectionPlan = plan;
        _connection = OpenConnection(plan, logger);
    }

    /// <summary>
    /// How to open a bound connection to the directory, derived from the Connected System's settings.
    /// <para>
    /// Separated from opening one so that a caller needing its own connection (the password channel, which is
    /// bound separately because it has stricter requirements than import and export do) can build one without
    /// replacing the connection an import or export session is already using.
    /// </para>
    /// </summary>
    /// <param name="FactoryFor">
    /// Opens a bound connection to an arbitrary server using this plan's credentials, port, timeout and TLS
    /// settings. <see cref="Factory"/> is this applied to <see cref="EffectiveServer"/>; the open form exists so
    /// a discovered domain controller can be proven reachable before it is pinned (issue #230 Phase 2).
    /// </param>
    /// <param name="FactoryForEndpoint">
    /// Opens a bound connection to an arbitrary server and port with this plan's credentials and TLS settings,
    /// waiting no longer than the given time. Exists for the uniqueness probe's Global Catalog connection, on a port
    /// of its own (#1940).
    /// </param>
    /// <param name="ConnectionTimeout">The Connection Timeout setting.</param>
    /// <param name="UseSecureConnection">Whether this plan connects over LDAPS.</param>
    private sealed record ConnectionPlan(
        Func<string, LdapConnection> FactoryFor,
        Func<LdapConnection> Factory,
        Func<string, int, TimeSpan, LdapConnection> FactoryForEndpoint,
        int MaxRetries,
        int RetryDelayMs,
        List<ConnectedSystemSettingValue> SettingValues,
        string EffectiveServer,
        LdapServerResolutionSource ResolutionSource,
        TimeSpan ConnectionTimeout,
        bool UseSecureConnection);

    private ConnectionPlan BuildConnectionPlan(List<ConnectedSystemSettingValue> settingValues, ILogger logger)
    {
        var directoryServer = settingValues.SingleOrDefault(q => q.Setting.Name == _settingDirectoryServer);
        var preferredDomainControllerSetting = settingValues.SingleOrDefault(q => q.Setting.Name == _settingPreferredDomainController);
        var directoryServerPort = settingValues.SingleOrDefault(q => q.Setting.Name == _settingDirectoryServerPort);
        var timeoutSeconds = settingValues.SingleOrDefault(q => q.Setting.Name == _settingConnectionTimeout);
        var username = settingValues.SingleOrDefault(q => q.Setting.Name == _settingUsername);
        var password = settingValues.SingleOrDefault(q => q.Setting.Name == _settingPassword);
        var authTypeSettingValue = settingValues.SingleOrDefault(q => q.Setting.Name == _settingAuthType);
        var useSecureConnection = settingValues.SingleOrDefault(q => q.Setting.Name == _settingUseSecureConnection);
        var maxRetriesSetting = settingValues.SingleOrDefault(q => q.Setting.Name == _settingMaxRetries);
        var retryDelaySetting = settingValues.SingleOrDefault(q => q.Setting.Name == _settingRetryDelay);

        if (username == null || string.IsNullOrEmpty(username.StringValue) ||
            password == null || string.IsNullOrEmpty(password.StringEncryptedValue) ||
            authTypeSettingValue == null || string.IsNullOrEmpty(authTypeSettingValue.StringValue) ||
            directoryServer == null || string.IsNullOrEmpty(directoryServer.StringValue) ||
            directoryServerPort is not { IntValue: not null } ||
            timeoutSeconds is not { IntValue: not null })
            throw new InvalidSettingValuesException($"Missing setting values for {_settingDirectoryServer}, {_settingDirectoryServerPort}, {_settingConnectionTimeout}, {_settingUsername},{_settingPassword}, or {_settingAuthType}.");

        var useSsl = useSecureConnection?.CheckboxValue ?? false;
        var maxRetries = maxRetriesSetting?.IntValue ?? LdapConnectorConstants.DEFAULT_MAX_RETRIES;
        var retryDelayMs = retryDelaySetting?.IntValue ?? LdapConnectorConstants.DEFAULT_RETRY_DELAY_MS;

        // Hoisted once for the log line and the identifier below; the guard above has already thrown when
        // this setting has no value, and the null-forgiving operator says so to the analyser, which does
        // not carry null-state out of a pattern guard (same rationale as connectionTimeout further down).
        var directoryServerPortValue = directoryServerPort.IntValue!.Value;

        // Resolve which server this plan actually opens against (issue #230 Phase 2): the Preferred
        // Domain Controller setting when configured, else a domain controller pinned in the persisted
        // connector state most recently replayed to this connector instance, else the configured Host.
        // Living here rather than in OpenImportConnection means every plan consumer (import, export, the
        // password channel and the preflight) resolves to the same server, and the factory below hands
        // that same server to every parallel connection built from this plan.
        var (effectiveServer, resolutionSource) = LdapConnectorUtilities.ResolveEffectiveServer(
            preferredDomainControllerSetting?.StringValue, _persistedConnectorData, directoryServer.StringValue, logger);
        _lastResolutionSource = resolutionSource;

        logger.Debug("BuildConnectionPlan() Preparing to connect to '{Server}' on port '{Port}' with username '{Username}' via auth type {AuthType}. SSL: {UseSsl}",
            LogSanitiser.Sanitise(effectiveServer), directoryServerPortValue,
            LogSanitiser.Sanitise(username.StringValue), LogSanitiser.Sanitise(authTypeSettingValue.StringValue), useSsl);

        // Supply the certificates from the JIM certificate store as additional trust anchors for LDAPS. The platform
        // LDAP client still performs the validation itself, so the chain, the validity period and the certificate's
        // name are all checked against the Directory Server value above.
        if (useSsl && _certificateProvider != null)
            PrepareTrustedCertificateDirectory(logger);


        // Decrypt the password if credential protection is available
        var decryptedPassword = _credentialProtection?.Unprotect(password.StringEncryptedValue) ?? password.StringEncryptedValue;
        var credential = new NetworkCredential(username.StringValue, decryptedPassword);

        // allow the user to specify what type of authentication to perform against the supplied credential.
        var authTypeSettingValueString = authTypeSettingValue.StringValue;
        var authTypeEnumValue = AuthType.Anonymous;
        if (authTypeSettingValueString == LdapConnectorConstants.SETTING_AUTH_TYPE_SIMPLE)
            authTypeEnumValue = AuthType.Basic;
        else if (authTypeSettingValueString == LdapConnectorConstants.SETTING_AUTH_TYPE_NTLM)
            authTypeEnumValue = AuthType.Ntlm;

        // Resolved once, and reused by the connection factory below and the failure path further down. The guard
        // above has already thrown if this setting has no value; the null-forgiving operator says so to the
        // analyser, which does not carry null-state out of a pattern guard. A second check here would be a
        // redundant condition, which is its own code-quality finding.
        var connectionTimeout = TimeSpan.FromSeconds(timeoutSeconds.IntValue!.Value);

        // Build a reusable connection factory so LdapConnectorImport can create additional
        // connections for parallel imports (one connection per container+objectType combo).
        // Captured values are immutable for the duration of the import session.
        LdapConnection ConnectToEndpoint(string server, int port, TimeSpan timeout) => CreateConnection(
            server, port, credential, authTypeEnumValue, timeout, useSsl, logger);

        LdapConnection ConnectTo(string server) => ConnectToEndpoint(server, directoryServerPortValue, connectionTimeout);

        return new ConnectionPlan(
            ConnectTo,
            () => ConnectTo(effectiveServer),
            ConnectToEndpoint,
            maxRetries,
            retryDelayMs,
            settingValues,
            effectiveServer,
            resolutionSource,
            connectionTimeout,
            useSsl);
    }

    /// <summary>
    /// Opens a bound connection from a plan, retrying transient failures.
    /// <para>
    /// Shared by every caller that needs a connection (import, the password channel, the preflight) so that all
    /// of them clean up after a failure and all of them get the same account of why it failed. A failure leaves
    /// nothing behind: the trust directory is only of use to a connection that was established, so without this
    /// every refused LDAPS attempt would leave one on disk.
    /// </para>
    /// </summary>
    private LdapConnection OpenConnection(ConnectionPlan plan, ILogger logger)
    {
        LdapConnection? connection = null;
        try
        {
            ExecuteWithRetry(() => { connection = plan.Factory(); }, plan.MaxRetries, plan.RetryDelayMs, logger);
            return connection!;
        }
        catch (LdapException ex)
        {
            _trustDirectory?.Dispose();
            _trustDirectory = null;
            InvalidatePinOnConnectionFailure(plan.ResolutionSource, plan.EffectiveServer, logger);

            // "The LDAP server is unavailable" is what a refused certificate looks like, so before reporting a
            // connectivity failure, go and look at what the server actually presented. No LDAPS check is needed
            // here: ResolveSecureEndpoint returns nothing unless the system is configured for it.
            if (ServerCertificateDiagnosis.Describe(this, plan.SettingValues, _certificateProvider, ex, logger) is { } rejection)
                throw rejection;

            throw;
        }
        catch
        {
            _trustDirectory?.Dispose();
            _trustDirectory = null;
            InvalidatePinOnConnectionFailure(plan.ResolutionSource, plan.EffectiveServer, logger);
            throw;
        }
    }

    /// <summary>
    /// Records that the pin must be invalidated, when the connection just attempted (and about to fail
    /// past retries) was resolved via a pinned domain controller (issue #230 Phase 2). The exception this
    /// wraps is always rethrown unchanged by the caller: there is no mid-run failover, by design (the run
    /// must fail), so this only leaves a note for <see cref="CloseImportConnection"/> to act on. The other
    /// two resolution sources are administrator-supplied or unpinned, so their failures leave no pin state
    /// to touch.
    /// </summary>
    private void InvalidatePinOnConnectionFailure(LdapServerResolutionSource resolutionSource, string effectiveServer, ILogger logger)
    {
        if (resolutionSource != LdapServerResolutionSource.Pinned)
            return;

        logger.Warning("OpenConnection: The connection to the pinned domain controller {Server} failed after exhausting retries. Invalidating the pin; the next run will re-discover and re-pin a domain controller via Host.",
            LogSanitiser.Sanitise(effectiveServer));
        _pinInvalidatedByConnectionFailure = true;
    }

    #region IConnectorSecureEndpoint members

    /// <summary>
    /// The directory server this system's settings connect to over LDAPS, so JIM can look at the certificate that
    /// server presents without any caller naming a host of their own. Resolves the same effective server a
    /// connection would use (Preferred Domain Controller setting, else a pinned domain controller from persisted
    /// connector state replayed to this instance, else Host), so a certificate diagnosis probes the server that
    /// actually refused the connection rather than whatever Host resolves to (issue #230 Phase 2).
    /// </summary>
    public SecureEndpoint? ResolveSecureEndpoint(List<ConnectedSystemSettingValue> settingValues)
    {
        // Nothing encrypted is being attempted, so there is no certificate to look at.
        if (settingValues.SingleOrDefault(q => q.Setting.Name == _settingUseSecureConnection)?.CheckboxValue != true)
            return null;

        var hostSetting = settingValues.SingleOrDefault(q => q.Setting.Name == _settingDirectoryServer)?.StringValue;
        var port = settingValues.SingleOrDefault(q => q.Setting.Name == _settingDirectoryServerPort)?.IntValue;
        if (string.IsNullOrWhiteSpace(hostSetting) || !port.HasValue)
            return null;

        var preferredDomainController = settingValues.SingleOrDefault(q => q.Setting.Name == _settingPreferredDomainController)?.StringValue;
        var (host, _) = LdapConnectorUtilities.ResolveEffectiveServer(preferredDomainController, _persistedConnectorData, hostSetting, Log.Logger);

        var timeoutSeconds = settingValues.SingleOrDefault(q => q.Setting.Name == _settingConnectionTimeout)?.IntValue
            ?? LdapConnectorConstants.DEFAULT_CONNECTION_TIMEOUT_SECONDS;

        return new SecureEndpoint(host, port.Value, TimeSpan.FromSeconds(timeoutSeconds), "directory server", "LDAPS");
    }

    #endregion

    /// <summary>
    /// Creates a new bound LdapConnection with the specified parameters.
    /// Used both for the primary import connection and for parallel import connections
    /// in OpenLDAP/Generic directories where each paged search needs its own connection.
    /// </summary>
    private LdapConnection CreateConnection(
        string server,
        int port,
        NetworkCredential credential,
        AuthType authType,
        TimeSpan timeout,
        bool useSsl,
        ILogger logger)
    {
        // The platform LDAP client on Linux does not bound its TCP connect by the timeout, so a server behind a
        // firewall that drops packets would hold this bind for the operating system's SYN retries, over two minutes,
        // whatever the Connection Timeout says (#2003). Every connection is built here, so asking first makes the
        // setting mean what it says for imports, exports, discovery, settings validation and domain controller pinning.
        LdapConnectorUtilities.EnsureAcceptsConnections(server, port, timeout, logger);

        var connection = new LdapConnection(new LdapDirectoryIdentifier(server, port), credential, authType);
        connection.SessionOptions.ProtocolVersion = 3;
        connection.Timeout = timeout;

        // Every connection JIM opens, not just the primary one: a referral can be returned to any search, and a
        // parallel import connection chasing one anonymously fails exactly as the primary would.
        LdapConnectorUtilities.DisableReferralChasing(connection, logger);

        // Configure LDAPS if enabled
        if (useSsl)
        {
            connection.SessionOptions.SecureSocketLayer = true;

            // The platform guard is a compile-time requirement, not a behavioural choice: both members below are
            // unsupported on Windows. PrepareTrustedCertificateDirectory warns when that costs an administrator
            // anything, so there is nothing further to say here.
            if (_trustDirectory != null && !OperatingSystem.IsWindows())
            {
                // Adds the certificates from the JIM certificate store, alongside the operating system's own bundle,
                // to what this connection will trust. A new TLS session context is mandatory: without it the platform
                // LDAP client accepts the directory silently and carries on using the trust anchors it already had.
                connection.SessionOptions.TrustedCertificatesDirectory = _trustDirectory.DirectoryPath;
                connection.SessionOptions.StartNewTlsSessionContext();
                logger.Debug("LDAPS: supplied the JIM certificate store as additional trust anchors for this connection");
            }
        }

        try
        {
            connection.Bind();
        }
        catch (DirectoryException ex) when (LdapBindRefusal.Describe(ex, useSsl) is { } actionable)
        {
            // A domain controller enforcing LDAP signing refuses a simple bind over plain LDAP with bare protocol text
            // (#2042). This is the only bind JIM makes, so every caller gets the remedy instead.
            connection.Dispose();
            throw actionable;
        }
        catch (LdapException ex) when (LdapBindRefusal.DescribeNtlm(ex, authType) is { } actionable)
        {
            // A Connected System already set to NTLM learns why at its next run; its settings are not checked again (#3299).
            connection.Dispose();
            throw actionable;
        }

        return connection;
    }

    /// <summary>
    /// Whether JIM can open a bound connection to <paramref name="server"/> with this session's credentials,
    /// port, timeout and TLS settings (issue #230 Phase 2).
    /// <para>
    /// Deliberately single-attempt and non-retrying: this answers "should this domain controller be pinned",
    /// and a name that needs retries to reach is not one to bind a Connected System to for every future run.
    /// Any failure is an answer rather than an error, so nothing propagates; the caller falls back to Host
    /// and warns.
    /// </para>
    /// </summary>
    private bool CanConnectTo(string server, ILogger logger)
    {
        if (_openConnectionPlan == null)
        {
            logger.Warning("CanConnectTo: No connection plan is open, so {Server} cannot be validated; treating it as unreachable.",
                LogSanitiser.Sanitise(server));
            return false;
        }

        try
        {
            using var probe = _openConnectionPlan.FactoryFor(server);
            return true;
        }
        catch (LdapException ex)
        {
            logger.Warning(ex, "CanConnectTo: Could not open a connection to {Server}.", LogSanitiser.Sanitise(server));
            return false;
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException)
        {
            // Name resolution and malformed-identifier failures reach here rather than as LdapException, and
            // mean exactly the same thing for this question: JIM cannot use this name.
            logger.Warning(ex, "CanConnectTo: Could not resolve or address {Server}.", LogSanitiser.Sanitise(server));
            return false;
        }
    }

    /// <summary>
    /// Executes an action with retry logic for transient failures.
    /// Uses exponential backoff between retries.
    /// </summary>
    private static void ExecuteWithRetry(Action action, int maxRetries, int baseDelayMs, ILogger logger)
    {
        var attempt = 0;
        while (true)
        {
            try
            {
                action();
                return;
            }
            catch (LdapException ex) when (IsTransientError(ex) && attempt < maxRetries)
            {
                attempt++;
                var delay = baseDelayMs * (int)Math.Pow(2, attempt - 1);
                logger.Warning(ex, "Transient LDAP error on attempt {Attempt}/{MaxRetries}. Retrying in {Delay}ms",
                    attempt, maxRetries, delay);
                Thread.Sleep(delay);
            }
        }
    }

    /// <summary>
    /// Determines if an LDAP exception represents a transient error that may succeed on retry.
    /// </summary>
    private static bool IsTransientError(LdapException ex)
    {
        // Common transient error codes
        return ex.ErrorCode switch
        {
            51 => true,  // Busy
            52 => true,  // Unavailable
            53 => true,  // Unwilling to perform (server overloaded)
            80 => true,  // Other (generic, often transient)
            81 => true,  // Server down
            -1 => true,  // Network/connection error
            _ => false
        };
    }

    public Task<ConnectedSystemImportResult> ImportAsync(ConnectedSystem connectedSystem, ConnectedSystemRunProfile runProfile, List<ConnectedSystemPaginationToken> paginationTokens, string? persistedConnectorData, ILogger logger, CancellationToken cancellationToken, IConnectorProgress progress)
    {
        logger.Verbose("ImportAsync() called");

        if (_connection == null)
            throw new InvalidOperationException("Must call OpenImportConnection() before ImportAsync()!");

        // needs to filter by partitions
        // needs to filter by object types
        // needs to filter by attributes
        // needs to be able to stop processing at convenient points if cancellation has been requested

        var importConcurrency = connectedSystem.SettingValues
            .SingleOrDefault(s => s.Setting.Name == _settingImportConcurrency)?.IntValue
            ?? LdapConnectorConstants.DEFAULT_IMPORT_CONCURRENCY;

        // Needed so GetRootDseInformation can decide whether to (re-)pin the domain controller it just
        // connected to, or clear a pin left over from a previous configuration (issue #230 Phase 2).
        var preferredDomainController = connectedSystem.SettingValues
            .SingleOrDefault(s => s.Setting.Name == _settingPreferredDomainController)?.StringValue;

        // The server this session actually connected through, and a probe for any other, so the import can
        // prove a discovered domain controller reachable before pinning it (issue #230 Phase 2).
        var connectedServer = _openConnectionPlan?.EffectiveServer ?? string.Empty;
        var connectionFactory = _connectionFactory;
        Func<ILdapDedicatedConnection>? dedicatedConnectionFactory = connectionFactory == null
            ? null
            : () => new LdapDedicatedConnection(connectionFactory());
        _fullReadCursor ??= new LdapFullReadCursor();
        var import = new LdapConnectorImport(connectedSystem, runProfile, _connection, dedicatedConnectionFactory, importConcurrency, paginationTokens, persistedConnectorData, _partitionWatermarks,
            preferredDomainController, connectedServer, server => CanConnectTo(server, logger), logger, cancellationToken, progress, _fullReadCursor, _objectTypeReadOrder);

        switch (runProfile.RunType)
        {
            case ConnectedSystemRunType.FullImport:
                logger.Debug("ImportAsync: Full Import requested");
                return FinaliseImportResultAsync(import, import.GetFullImportObjectsAsync());
            case ConnectedSystemRunType.DeltaImport:
                logger.Debug("ImportAsync: Delta Import requested");
                return FinaliseImportResultAsync(import, import.GetDeltaImportObjectsAsync());
            case ConnectedSystemRunType.FullSynchronisation:
            case ConnectedSystemRunType.DeltaSynchronisation:
            case ConnectedSystemRunType.Export:
            default:
                throw new InvalidDataException($"Unsupported import run-type: {runProfile.RunType}");
        }
    }

    /// <summary>
    /// Everything an import session has to say once its work is done, applied to the result it is about to hand
    /// back: the entries excluded Containers caused it to discard, any deletion detection it could not vouch for,
    /// and any rejected-domain-controller warning.
    /// </summary>
    /// <remarks>
    /// The result carries one warning, so the first of these to speak wins, in this order: a warning the import
    /// raised about itself, which describes how the import was performed; then the deletion detection warning
    /// (#1723), which describes what the import may have missed and so what may now be wrong in JIM; then the
    /// domain controller pinning note (issue #230 Phase 2), which is about plumbing and changes nothing the
    /// administrator holds. Each is logged in full where it arises, so nothing is lost by the ranking.
    /// </remarks>
    private static async Task<ConnectedSystemImportResult> FinaliseImportResultAsync(
        LdapConnectorImport import,
        Task<ConnectedSystemImportResult> resultTask)
    {
        var result = await resultTask;

        import.ReportEntriesDiscardedByExclusion(result);

        if (result.WarningMessage == null && (import.DeltaSourceWarning ?? import.PinValidationWarning) is { } carried)
            result.WarningMessageDetail = carried;

        return result;
    }

    public string? CloseImportConnection()
    {
        // The full read's searches first: they stop, and close their own connections, before the import's goes.
        _fullReadCursor?.Dispose();
        _fullReadCursor = null;

        _connection?.Dispose();

        // The trust directory is only read while a TLS session is being established, so it is safe to remove as soon
        // as the connection is closed. A later Open call prepares a fresh one.
        _trustDirectory?.Dispose();
        _trustDirectory = null;

        // Pin invalidation (issue #230 Phase 2): a connection through a pinned domain controller failed
        // past retries in OpenImportConnection. Return the replayed persisted data with the pin removed so
        // the next run resolves via Host, re-discovers a domain controller, and re-pins. Import sessions
        // that reached ImportAsync already carried any pin change through the import result's own
        // PersistedConnectorData, so this only returns non-null for the invalidation case.
        if (!_pinInvalidatedByConnectionFailure)
            return null;

        _pinInvalidatedByConnectionFailure = false;
        return LdapConnectorUtilities.MergePinnedDirectoryServerIntoPersistedData(
            _persistedConnectorData, null, LdapDirectoryType.Generic, Log.Logger);
    }
    #endregion

    #region IConnectorExportUsingCalls members
    private IList<ConnectedSystemSettingValue>? _exportSettings;

    public void OpenExportConnection(IList<ConnectedSystemSettingValue> settings, string? persistedConnectorData)
    {
        _exportSettings = settings;
        _exportDirectoryAdvertisesPermissiveModify = false;
        _exportDirectoryServer = null;

        // Reuse the same connection logic as import
        OpenImportConnection(settings.ToList(), persistedConnectorData, Log.Logger);

        // Detect directory type for export operations (external ID fetching, etc.)
        if (_connection != null)
        {
            var rootDse = LdapConnectorUtilities.GetBasicRootDseInformation(_connection, Log.Logger);
            _directoryType = rootDse.DirectoryType;
            _exportDirectoryAdvertisesPermissiveModify = rootDse.AdvertisesPermissiveModify;

            // The server this connection is actually bound to, whatever name it was reached by (#2021, decision D3):
            // every result written over it says so, so the Exchange step can name the same domain controller.
            _exportDirectoryServer = string.IsNullOrWhiteSpace(rootDse.DnsHostName) ? null : rootDse.DnsHostName;
            Log.Logger.Information("OpenExportConnection: Directory type {DirectoryType}; Permissive Modify control advertised: {AdvertisesPermissiveModify}. " +
                "Without it, a modify the directory refuses because a value is already present or already absent is applied again in parts.",
                rootDse.DirectoryType, rootDse.AdvertisesPermissiveModify);

            // Pin creation (issue #230 Phase 2): export does not re-query rootDSE and re-pin on every run
            // the way import self-heals via LdapConnectorImport.GetRootDseInformation; it only needs to
            // establish a pin the first time an AD-family directory has none. _lastResolutionSource is
            // Pinned only when a usable pin already existed, so this only fires when one genuinely does
            // not: no Preferred Domain Controller configured, and either no persisted data, malformed
            // persisted data, or persisted data whose pin is null (for example, a baseline recorded while
            // a Preferred Domain Controller was configured, since cleared).
            var preferredDomainController = settings
                .FirstOrDefault(s => s.Setting.Name == _settingPreferredDomainController)?.StringValue;

            if (rootDse.IsActiveDirectoryFamily &&
                string.IsNullOrWhiteSpace(preferredDomainController) &&
                _lastResolutionSource != LdapServerResolutionSource.Pinned &&
                !string.IsNullOrEmpty(rootDse.DnsHostName))
            {
                // Validated exactly as the import path validates it: a domain controller JIM cannot reach must
                // not be pinned, or every later run fails on it and re-pins the same unreachable name. Export
                // has no Activity-level warning channel (its results are per object), so the administrator's
                // warning comes from the next import, which rediscovers, re-validates and reports.
                var decision = LdapConnectorUtilities.ResolvePinnedDirectoryServerForImport(
                    rootDse.IsActiveDirectoryFamily, preferredDomainController, rootDse.DnsHostName,
                    _openConnectionPlan?.EffectiveServer ?? string.Empty,
                    server => CanConnectTo(server, Log.Logger), Log.Logger);

                if (decision.PinnedServer != null)
                {
                    Log.Logger.Information("OpenExportConnection: No pinned domain controller exists for this AD-family directory. Establishing one at {Server}.",
                        LogSanitiser.Sanitise(decision.PinnedServer));
                    _exportDiscoveredPinnedServer = decision.PinnedServer;
                    _exportDiscoveredDirectoryTypeForPin = rootDse.DirectoryType;
                }
            }
        }
    }

    public Task<List<ConnectedSystemExportResult>> ExportAsync(IList<PendingExport> pendingExports, CancellationToken cancellationToken, IConnectorProgress progress)
    {
        if (_connection == null)
            throw new InvalidOperationException("Must call OpenExportConnection() before ExportAsync()!");

        if (_exportSettings == null)
            throw new InvalidOperationException("Export settings not available. Call OpenExportConnection() first.");

        var concurrency = _exportSettings
            .FirstOrDefault(s => s.Setting.Name == _settingExportConcurrency)?.IntValue
            ?? LdapConnectorConstants.DEFAULT_EXPORT_CONCURRENCY;

        var modifyBatchSize = _exportSettings
            .FirstOrDefault(s => s.Setting.Name == _settingModifyBatchSize)?.IntValue
            ?? LdapConnectorConstants.DEFAULT_MODIFY_BATCH_SIZE;

        var placeholderMemberDn = _exportSettings
            .FirstOrDefault(s => s.Setting.Name == _settingGroupPlaceholderMemberDn)?.StringValue
            ?? LdapConnectorConstants.DEFAULT_GROUP_PLACEHOLDER_MEMBER_DN;

        // progress is deliberately not used for export: LDAP export iterates per item, and JIM already
        // reports accurate per-batch counts around this call. The connector's only internal phase
        // (parent container creation) happens per object rather than as a pre-flight step, so emitting
        // from it would replace a moving "N of M" with a message that says less. See
        // engineering/notes/CONNECTOR_SUB_PHASE_PROGRESS.md.
        var executor = new LdapOperationExecutor(_connection);
        _currentExport = new LdapConnectorExport(executor, _exportSettings, Log.Logger, concurrency, modifyBatchSize, _directoryType, placeholderMemberDn,
            _exportDirectoryAdvertisesPermissiveModify);
        _currentExport.SetManagedScope(_managedScope);
        return StampDirectoryServerAsync(_currentExport.ExecuteAsync(pendingExports, cancellationToken), _exportDirectoryServer);
    }

    private static async Task<List<ConnectedSystemExportResult>> StampDirectoryServerAsync(Task<List<ConnectedSystemExportResult>> export, string? directoryServer)
    {
        var results = await export;
        StampDirectoryServer(results, directoryServer);
        return results;
    }

    /// <summary>
    /// Names <paramref name="directoryServer"/> on every result that was written (#2021, decision D3): the domain
    /// controller the export connection is bound to, which the Exchange step then points Exchange at. A result that
    /// failed or was never attempted wrote nothing, so it names nothing.
    /// </summary>
    internal static void StampDirectoryServer(IList<ConnectedSystemExportResult> results, string? directoryServer)
    {
        if (string.IsNullOrEmpty(directoryServer))
            return;

        foreach (var result in results.Where(r => r.Success))
            result.DirectoryServer = directoryServer;
    }

    public string? CloseExportConnection()
    {
        _exportSettings = null;
        _exportDirectoryServer = null;
        _currentExport = null;

        // Pin invalidation takes priority: if the connection never succeeded, OpenExportConnection never
        // reached the pin-creation check below either, so the two cases cannot both apply.
        var closeImportResult = CloseImportConnection();
        if (closeImportResult != null)
            return closeImportResult;

        if (_exportDiscoveredPinnedServer == null)
            return null;

        var updated = LdapConnectorUtilities.MergePinnedDirectoryServerIntoPersistedData(
            _persistedConnectorData, _exportDiscoveredPinnedServer,
            _exportDiscoveredDirectoryTypeForPin ?? LdapDirectoryType.Generic, Log.Logger);

        _exportDiscoveredPinnedServer = null;
        _exportDiscoveredDirectoryTypeForPin = null;
        return updated;
    }
    #endregion

    #region IConnectorPasswordPolicyDiscovery members
    /// <summary>
    /// Reads the directory's password policy. Called during schema import, so it opens and closes its own
    /// connection the same way schema discovery does.
    /// </summary>
    public async Task<ConnectedSystemPasswordPolicy?> GetPasswordPolicyAsync(List<ConnectedSystemSettingValue> settings, ILogger logger)
    {
        // No persisted connector state applies to a policy-discovery-only connection.
        OpenImportConnection(settings, null, logger);
        if (_connection == null)
            throw new InvalidOperationException("No connection available to read the password policy with.");

        try
        {
            var rootDse = LdapConnectorUtilities.GetBasicRootDseInformation(_connection, logger);

            var policyReader = new LdapConnectorPasswordPolicy(new LdapOperationExecutor(_connection), logger, rootDse.DirectoryType);
            return await policyReader.GetPasswordPolicyAsync(LdapPasswordPolicyScope.From(rootDse));
        }
        finally
        {
            CloseImportConnection();
        }
    }
    #endregion


    #region IConnectorPasswordManagement members
    private LdapConnectorPassword? _passwordChannel;

    /// <summary>
    /// Whether the open password channel is encrypted, recorded when it opens so JIM can apply the Connected
    /// System's "Require Secure Transport" setting to it.
    /// </summary>
    private bool _passwordChannelSecure;

    /// <summary>
    /// The password channel binds its own connection rather than sharing the import and export one.
    /// <para>
    /// Delivering an initial password happens partway through an export session, so borrowing that session's
    /// connection would leave the export using a connection it did not open.
    /// </para>
    /// </summary>
    private LdapConnection? _passwordConnection;

    /// <summary>
    /// All three states are declared because the LDAP Connector serves Active Directory as well as directories
    /// that have no per-entry expiry control. Which of them a given Connected System can actually honour is not
    /// knowable without connecting to it, so a target that cannot honour the chosen state reports a downgrade on
    /// the result rather than the state being withheld here.
    /// </summary>
    public IReadOnlyCollection<PasswordExpiryBehaviour> SupportedExpiryBehaviours { get; } =
    [
        PasswordExpiryBehaviour.RequireChangeAtNextSignIn,
        PasswordExpiryBehaviour.ExpiresAccordingToTargetPolicy,
        PasswordExpiryBehaviour.NeverExpires
    ];

    /// <summary>
    /// Opens the password channel.
    /// <para>
    /// LDAPS is strongly recommended and not required. A password set puts the password on the wire in the clear
    /// at the LDAP layer, so an unencrypted connection exposes it to anyone on the network path, and JIM warns
    /// prominently when the channel opens that way. It is not refused outright because some deployments genuinely
    /// cannot offer TLS on the directory (an isolated or air-gapped network with a directory that does not serve
    /// it), and locking those sites out of password management entirely helps nobody. The choice belongs to the
    /// administrator, who is told plainly what it costs.
    /// </para>
    /// <para>
    /// Active Directory makes its own decision regardless: it refuses a password write unless the connection is
    /// encrypted or the bind is signed and sealed. That refusal surfaces as a classified failure naming
    /// encryption as the fix, rather than being pre-empted here, because a signed and sealed bind is a legitimate
    /// alternative that JIM cannot detect from the settings alone.
    /// </para>
    /// </summary>
    public bool IsPasswordChannelSecure => _passwordChannelSecure;

    public void OpenPasswordConnection(IList<ConnectedSystemSettingValue> settings)
    {
        var useSecureConnection = settings.SingleOrDefault(q => q.Setting.Name == _settingUseSecureConnection);
        var isConnectionEncrypted = useSecureConnection?.CheckboxValue == true;

        if (!isConnectionEncrypted)
            Log.Warning("OpenPasswordConnection: Passwords will be sent to this Connected System over an UNENCRYPTED connection, " +
                        "where anyone on the network path can read them. Enable the '{Setting}' setting on the Connected System " +
                        "(and set '{PortSetting}' to {LdapsPort} unless the directory listens elsewhere) to protect them.",
                _settingUseSecureConnection, _settingDirectoryServerPort, LdapConnectorConstants.DEFAULT_LDAPS_PORT);

        var plan = BuildConnectionPlan(settings.ToList(), Log.Logger);
        var connection = OpenConnection(plan, Log.Logger);
        _passwordConnection = connection;

        var rootDse = LdapConnectorUtilities.GetBasicRootDseInformation(connection, Log.Logger);
        var directoryType = rootDse.DirectoryType;
        var supportsPasswordModifyExtension = DirectorySupportsPasswordModifyExtension(connection);

        _passwordChannel = new LdapConnectorPassword(new LdapOperationExecutor(connection), Log.Logger, directoryType, supportsPasswordModifyExtension, isConnectionEncrypted);
        _passwordChannelSecure = isConnectionEncrypted;

        Log.Debug("OpenPasswordConnection: Password channel open. DirectoryType={DirectoryType}, PasswordModifyExtensionSupported={Supported}, Encrypted={Encrypted}",
            directoryType, supportsPasswordModifyExtension, isConnectionEncrypted);
    }

    public Task<PasswordSetResult> SetPasswordAsync(ConnectedSystemObject target, string password, PasswordSetOptions options, CancellationToken cancellationToken)
    {
        if (_passwordChannel == null)
            throw new InvalidOperationException("Must call OpenPasswordConnection() before SetPasswordAsync()!");

        ArgumentNullException.ThrowIfNull(target);

        // LDAP addresses an entry by its Distinguished Name, which JIM holds as the secondary external id.
        var distinguishedName = target.SecondaryExternalIdAttributeValue?.ToStringNoName();
        if (string.IsNullOrEmpty(distinguishedName))
            return Task.FromResult(PasswordSetResult.Failed(PasswordSetFailureReason.TargetObjectNotFound,
                "The Connected System Object has no Distinguished Name, so JIM cannot locate it in the directory to set a password on it."));

        return _passwordChannel.SetPasswordAsync(distinguishedName, password, options, cancellationToken);
    }

    public void ClosePasswordConnection()
    {
        _passwordChannel = null;
        _passwordChannelSecure = false;
        _passwordConnection?.Dispose();
        _passwordConnection = null;
    }

    /// <summary>
    /// Runs the non-destructive password channel checks, opening and closing its own connection.
    /// <para>
    /// Nothing here throws for a target that cannot be reached or refuses a read. An administrator running this is
    /// asking what is wrong, so a failure to connect is the answer rather than an error to raise; the checks that
    /// depend on a connection are reported as undetermined rather than quietly dropped, so it stays visible what
    /// JIM would have looked at.
    /// </para>
    /// </summary>
    public async Task<PasswordPreflightResult> RunPasswordPreflightAsync(List<ConnectedSystemSettingValue> settings, IReadOnlyList<string> containerExternalIds, ILogger logger, CancellationToken cancellationToken)
    {
        var useSecureConnection = settings.SingleOrDefault(q => q.Setting.Name == _settingUseSecureConnection);
        var isConnectionEncrypted = useSecureConnection?.CheckboxValue == true;

        LdapConnection connection;
        try
        {
            connection = OpenConnection(BuildConnectionPlan(settings, logger), logger);
        }
        catch (InvalidSettingValuesException ex)
        {
            return CouldNotConnect("This Connected System is missing settings JIM needs in order to connect: " + ex.Message);
        }
        catch (LdapException ex)
        {
            logger.Warning("RunPasswordPreflightAsync: Could not connect to the Connected System: {Message}", LogSanitiser.Sanitise(ex.Message));
            return CouldNotConnect($"JIM could not connect to this Connected System: {ex.Message}");
        }
        catch (DirectoryOperationException ex)
        {
            logger.Warning("RunPasswordPreflightAsync: The directory refused the connection: {Message}", LogSanitiser.Sanitise(ex.Message));
            return CouldNotConnect($"The directory refused JIM's connection: {ex.Message}");
        }

        using (connection)
        {
            // A successful bind does not mean the directory will answer questions about itself. Reading the rootDSE
            // can still be refused or fail, and when it does, every remaining check depends on what it would have
            // said, so there is nothing left to establish. That is a finding to report, not an exception to raise:
            // this method is called by an administrator asking what is wrong.
            LdapConnectorRootDse rootDse;
            bool supportsPasswordModifyExtension;
            try
            {
                rootDse = LdapConnectorUtilities.GetBasicRootDseInformation(connection, logger);
                supportsPasswordModifyExtension = DirectorySupportsPasswordModifyExtension(connection);
            }

            catch (DirectoryOperationException ex)
            {
                logger.Warning("RunPasswordPreflightAsync: The directory refused to describe itself: {Message}", LogSanitiser.Sanitise(ex.Message));
                return CouldNotReadTheDirectory($"The directory refused to describe itself: {ex.Message}");
            }
            catch (LdapException ex)
            {
                logger.Warning("RunPasswordPreflightAsync: Could not read the directory's rootDSE: {Message}", LogSanitiser.Sanitise(ex.Message));
                return CouldNotReadTheDirectory($"JIM connected, but could not read the directory's basic information: {ex.Message}");
            }

            var preflight = new LdapConnectorPreflight(new LdapOperationExecutor(connection), logger,
                rootDse.DirectoryType, supportsPasswordModifyExtension, isConnectionEncrypted);

            var checks = new List<PasswordPreflightCheckResult>
            {
                PasswordPreflightCheckResult.Passed(PasswordPreflightCheck.Connection,
                    "JIM connected to this Connected System and authenticated successfully.")
            };
            checks.AddRange(await preflight.RunAsync(containerExternalIds, LdapPasswordPolicyScope.From(rootDse), cancellationToken));


            return new PasswordPreflightResult
            {
                TargetDescription = DescribeDirectory(rootDse.DirectoryType),
                Checks = checks
            };
        }
    }

    /// <summary>
    /// Builds the result for a preflight that could not get far enough to check anything. The checks that were
    /// never reached are reported as undetermined rather than omitted, so it stays visible what JIM would have
    /// looked at, and so the outcome cannot read as a pass on the strength of an empty list.
    /// </summary>
    private static PasswordPreflightResult UnfinishedPreflight(PasswordPreflightCheckResult connectionCheck, string notCheckedReason) =>
        new()
        {
            Checks =
            [
                connectionCheck,
                PasswordPreflightCheckResult.CouldNotDetermine(PasswordPreflightCheck.Encryption, notCheckedReason),
                PasswordPreflightCheckResult.CouldNotDetermine(PasswordPreflightCheck.PasswordMechanism, notCheckedReason),
                PasswordPreflightCheckResult.CouldNotDetermine(PasswordPreflightCheck.ResetRights, notCheckedReason),
                PasswordPreflightCheckResult.CouldNotDetermine(PasswordPreflightCheck.PolicyDiscovery, notCheckedReason)
            ]
        };

    private static PasswordPreflightResult CouldNotConnect(string message) =>
        UnfinishedPreflight(PasswordPreflightCheckResult.Failed(PasswordPreflightCheck.Connection, message),
            "Not checked, because JIM could not connect to the Connected System.");

    /// <summary>
    /// The bind succeeded but the directory would not describe itself, so the connection check passes and
    /// everything downstream of it is unknown.
    /// </summary>
    private static PasswordPreflightResult CouldNotReadTheDirectory(string message) =>
        UnfinishedPreflight(PasswordPreflightCheckResult.Passed(PasswordPreflightCheck.Connection,
                $"JIM connected and authenticated successfully. {message}"),
            "Not checked, because JIM could not read the directory's basic information.");

    /// <summary>
    /// The refusal an administrator reads in the Discover Domain Controllers dialog. Names the directory the way
    /// the rest of the portal does (<see cref="DescribeDirectory"/>), not by the enum's identifier.
    /// </summary>
    internal static string DirectoryServerDiscoveryUnsupportedMessage(LdapDirectoryType directoryType, string serverTerm = "domain controllers") =>
        $"Discovering {serverTerm} is only supported for Active Directory and Samba AD. This Connected System's directory was detected as {DescribeDirectory(directoryType)}.";

    private static string DescribeDirectory(LdapDirectoryType directoryType) => directoryType switch
    {
        LdapDirectoryType.ActiveDirectory => "Active Directory",
        LdapDirectoryType.SambaAD => "Samba Active Directory",
        LdapDirectoryType.OpenLDAP => "OpenLDAP",
        LdapDirectoryType.DirectoryServer389 => "389 Directory Server",
        _ => "an LDAP directory"

    };

    /// <summary>
    /// Whether the directory advertises the RFC 3062 Password Modify extended operation on its rootDSE.
    /// Active Directory never does; it uses its own unicodePwd attribute instead.
    /// </summary>
    private static bool DirectorySupportsPasswordModifyExtension(LdapConnection connection)
    {
        var request = new SearchRequest { Scope = SearchScope.Base };
        request.Attributes.Add("supportedExtension");

        var response = (SearchResponse)connection.SendRequest(request);
        if (response.Entries.Count == 0)
            return false;

        var supportedExtensions = response.Entries[0].Attributes["supportedExtension"];
        if (supportedExtensions == null)
            return false;

        return supportedExtensions.GetValues(typeof(string))
            .OfType<string>()
            .Any(oid => oid == LdapConnectorPassword.PasswordModifyExtensionOid);
    }
    #endregion

    #region IConnectorRecommendedExportParallelism members
    /// <summary>
    /// The Export Concurrency value at or above which the target is treated as a capable
    /// directory for batch-parallelism purposes. The auto-tune sets 16 for Active Directory and
    /// 389 Directory Server and 8 for OpenLDAP; Samba AD and Generic directories stay at the
    /// default of 4, below it.
    /// </summary>
    internal const int CAPABLE_DIRECTORY_CONCURRENCY_THRESHOLD = 8;

    /// <summary>
    /// The total number of LDAP operations the recommendation aims to keep in flight across every
    /// parallel batch (parallelism x Export Concurrency). Export-only replays of the 500k initial
    /// load against OpenLDAP (#2897; results in the #2669 replay comment) ran 2 workers x 16 and
    /// 4 workers x 8, both 32 in flight: 4 x 8 exported 19.5% faster with OpenLDAP far from
    /// saturated, because a batch's database work overlaps other batches' directory writes.
    /// Holding the total at 32 lets a lower Export Concurrency buy more batches in progress
    /// without adding load on the directory.
    /// </summary>
    internal const int TARGET_EXPORT_OPERATIONS_IN_FLIGHT = 32;

    /// <summary>
    /// The fewest batch pipelines recommended for a capable directory.
    /// </summary>
    internal const int MIN_RECOMMENDED_EXPORT_PARALLELISM = 2;

    /// <summary>
    /// The most batch pipelines recommended for a capable directory: 4 is the highest the replay
    /// evidence covers.
    /// </summary>
    internal const int MAX_RECOMMENDED_EXPORT_PARALLELISM = 4;

    /// <summary>
    /// Recommends export batch parallelism for this Connected System (issues #985d and #2897).
    ///
    /// The two knobs MULTIPLY: each parallel batch pipeline gets its own connector instance,
    /// and each instance runs its own Export Concurrency concurrent LDAP operations (see
    /// <see cref="ExportAsync"/>), so total in-flight operations = parallelism x per-instance
    /// concurrency. Recommending anything near Export Concurrency itself would square the load
    /// (16 x 16 = 256 in-flight operations), so the recommendation instead holds the total at
    /// <see cref="TARGET_EXPORT_OPERATIONS_IN_FLIGHT"/>: parallelism = 32 / Export Concurrency
    /// (integer division), clamped to between <see cref="MIN_RECOMMENDED_EXPORT_PARALLELISM"/>
    /// and <see cref="MAX_RECOMMENDED_EXPORT_PARALLELISM"/>. The auto-tuned values give 2 x 16
    /// for Active Directory and 389 Directory Server, and 4 x 8 for OpenLDAP.
    ///
    /// The directory type is not persisted anywhere readable without opening a connection
    /// (which this method must not do), so the recommendation is derived from Export
    /// Concurrency alone, whether the auto-tune or an administrator set it. Below
    /// <see cref="CAPABLE_DIRECTORY_CONCURRENCY_THRESHOLD"/> (Samba AD and Generic directories,
    /// which the auto-tune leaves at 4) no recommendation is made and the resolver falls back
    /// to sequential. Issue #845 (connector-agnostic classification storage) is the future
    /// enabler of a genuinely per-directory-type recommendation.
    /// </summary>
    public int? GetRecommendedExportParallelism(List<ConnectedSystemSettingValue> settingValues)
    {
        var exportConcurrency = settingValues
            .FirstOrDefault(s => s.Setting.Name == _settingExportConcurrency)?.IntValue;

        if (exportConcurrency is not { } concurrency || concurrency < CAPABLE_DIRECTORY_CONCURRENCY_THRESHOLD)
            return null;

        return Math.Clamp(
            TARGET_EXPORT_OPERATIONS_IN_FLIGHT / concurrency,
            MIN_RECOMMENDED_EXPORT_PARALLELISM,
            MAX_RECOMMENDED_EXPORT_PARALLELISM);
    }
    #endregion

    #region IConnectorPhases members
    /// <summary>
    /// The steps this Connector performs, so an administrator watching a directory import can see
    /// where the time is going rather than one message at a time. A Delta Import asks the directory
    /// what has changed before fetching anything, and against Active Directory asks separately for
    /// deleted objects, so it has a longer journey than a Full Import.
    /// </summary>
    /// <remarks>
    /// Export declares nothing: it iterates per object, and JIM already reports accurate per-batch
    /// counts around the call, so a step would say less than the counts already do.
    /// </remarks>
    public IReadOnlyList<ConnectorPhase> GetPhases(ConnectedSystem connectedSystem, ConnectedSystemRunProfile runProfile)
    {
        return runProfile.RunType switch
        {
            ConnectedSystemRunType.FullImport =>
            [
                new ConnectorPhase(LdapConnectorPhases.RootDse, LdapConnectorPhases.RootDseName),
                new ConnectorPhase(LdapConnectorPhases.Fetch, LdapConnectorPhases.FetchName)
            ],
            ConnectedSystemRunType.DeltaImport =>
            [
                new ConnectorPhase(LdapConnectorPhases.RootDse, LdapConnectorPhases.RootDseName),
                new ConnectorPhase(LdapConnectorPhases.QueryChanges, LdapConnectorPhases.QueryChangesName),
                new ConnectorPhase(LdapConnectorPhases.Fetch, LdapConnectorPhases.FetchName),
                new ConnectorPhase(LdapConnectorPhases.QueryDeletions, LdapConnectorPhases.QueryDeletionsName)
            ],
            _ => []
        };
    }
    #endregion

    #region IConnectorContainerCreation members
    /// <summary>
    /// Gets the list of container external IDs (DNs) that were created during the current export session.
    /// </summary>
    public IReadOnlyList<string> CreatedContainerExternalIds =>
        _currentExport?.CreatedContainerExternalIds ?? Array.Empty<string>();

    /// <summary>
    /// Verifies that a container exists in LDAP using a lightweight base-scope search.
    /// </summary>
    /// <param name="containerExternalId">The container DN to verify.</param>
    /// <returns>True if the container exists, false otherwise.</returns>
    public async Task<bool> VerifyContainerExistsAsync(string containerExternalId)
    {
        if (_connection == null)
            throw new InvalidOperationException("No connection available. Call OpenExportConnection() first.");

        return await Task.Run(() =>
        {
            try
            {
                // Simple base-scope search to check if the DN exists
                var request = new SearchRequest(
                    containerExternalId,
                    "(objectClass=*)",
                    SearchScope.Base);
                request.Attributes.Add("objectClass"); // Request minimal attribute

                var response = (SearchResponse)_connection.SendRequest(request);
                return response.Entries.Count > 0;
            }
            catch (DirectoryOperationException ex) when (ex.Response?.ResultCode == ResultCode.NoSuchObject)
            {
                // Container doesn't exist
                return false;
            }
            catch (LdapException ex) when (ex.ErrorCode == 32) // LDAP_NO_SUCH_OBJECT
            {
                return false;
            }
        });
    }

    /// <summary>
    /// Gets the parent container's DN from a child container's DN.
    /// </summary>
    /// <param name="containerExternalId">The child container's DN.</param>
    /// <returns>The parent container's DN, or null if at root level.</returns>
    public string? GetParentContainerExternalId(string containerExternalId)
    {
        if (string.IsNullOrEmpty(containerExternalId))
            return null;

        // Split off the leaf RDN (honouring escaped/quoted separators) to get the parent DN; null at the root.
        return LdapConnectorUtilities.ParseDistinguishedName(containerExternalId).ParentDn;
    }

    /// <summary>
    /// Extracts a human-readable display name from a container's DN.
    /// </summary>
    /// <param name="containerExternalId">The container's DN.</param>
    /// <returns>The container name (e.g., "Sales" from "OU=Sales,DC=example,DC=com").</returns>
    public string GetContainerDisplayName(string containerExternalId) =>
        LdapConnectorUtilities.GetContainerDisplayNameFromDn(containerExternalId);
    #endregion

    #region IConnectorUniquenessProbe members
    /// <summary>
    /// The probe's own bound connection (Unique Value Generation, #242, release 3), kept apart from the import,
    /// export and password connections so a probe session never disturbs one of them.
    /// </summary>
    private LdapConnection? _probeConnection;

    /// <summary>
    /// The probe's Global Catalog connection (#1940), opened by the probe on its first forest-wide search that needs
    /// one, and closed with <see cref="_probeConnection"/>.
    /// </summary>
    private LdapConnection? _probeGlobalCatalogConnection;

    /// <summary>
    /// The searcher over <see cref="_probeConnection"/>; null until <see cref="OpenUniquenessProbeConnection"/> succeeds.
    /// </summary>
    private LdapConnectorUniquenessProbe? _uniquenessProbe;

    /// <summary>
    /// The selected partitions' roots, searched from the root down (see <see cref="LdapConnectorUniquenessProbe"/>
    /// for why the partition root rather than the selected containers).
    /// </summary>
    private IReadOnlyList<string> _probeSearchBases = [];

    /// <inheritdoc />
    /// <remarks>
    /// Opens exactly as the import path does (the same connection plan: credentials decrypted through the credential
    /// protection service, the JIM certificate store as additional LDAPS trust anchors, the effective server resolved
    /// from the Preferred Domain Controller setting or the persisted pin), so a probe reaches the same directory server
    /// with the same identity an import would. Nothing is opened to a Global Catalog here: the probe does that itself,
    /// once, on the first forest-wide search that needs one (#1940), so a session that never probes such an attribute
    /// pays nothing for it, and one that cannot reach a Global Catalog still probes everything else.
    /// </remarks>
    public void OpenUniquenessProbeConnection(ConnectedSystem connectedSystem, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(connectedSystem);
        ArgumentNullException.ThrowIfNull(logger);

        CloseUniquenessProbeConnection();

        // Consulted by the connection plan to resolve a pinned domain controller, as on import.
        _persistedConnectorData = connectedSystem.PersistedConnectorData;

        var plan = BuildConnectionPlan(connectedSystem.SettingValues, logger);
        var connection = OpenConnection(plan, logger);

        _probeConnection = connection;
        _probeSearchBases = connectedSystem.Partitions?
            .Where(p => p.Selected && !string.IsNullOrWhiteSpace(p.ExternalId))
            .Select(p => p.ExternalId)
            .ToList() ?? [];

        var globalCatalogServer = connectedSystem.SettingValues.SingleOrDefault(q => q.Setting.Name == _settingGlobalCatalogServer)?.StringValue?.Trim();
        var globalCatalogPort = LdapConnectorUniquenessProbe.GlobalCatalogPort(plan.UseSecureConnection);
        _uniquenessProbe = new LdapConnectorUniquenessProbe(new LdapOperationExecutor(connection), logger, new LdapGlobalCatalogProbeOptions(
            string.IsNullOrEmpty(globalCatalogServer) ? null : globalCatalogServer,
            plan.EffectiveServer,
            globalCatalogPort,
            (server, timeout) =>
            {
                // A single attempt, unlike the import connection: the probe falls back to the domain at once rather
                // than spend the batch's time on retries, and does not ask again this run. Every connection already
                // checks that its server accepts one within the timeout (#2003), but on each address in turn, so an
                // ordinary connection still reaches a domain controller that answers after one that does not. The
                // Global Catalog has a fixed share of the probe's budget, and the LDAP client would wait minutes on a
                // silent address before trying the next, so here the check gives up at the first that does not answer.
                var connectionTimeout = timeout < plan.ConnectionTimeout ? timeout : plan.ConnectionTimeout;
                LdapConnectorUtilities.EnsureAcceptsConnections(server, globalCatalogPort, connectionTimeout, logger, failOnUnansweredAddress: true);
                _probeGlobalCatalogConnection = plan.FactoryForEndpoint(server, globalCatalogPort, connectionTimeout);
                return new LdapOperationExecutor(_probeGlobalCatalogConnection);
            }));

        logger.Debug("OpenUniquenessProbeConnection: Probe connection open; {PartitionCount} partition root(s) to search.", _probeSearchBases.Count);
    }

    /// <inheritdoc />
    public bool CanProbeAttribute(string attributeName) => LdapConnectorUniquenessProbe.CanProbeAttribute(attributeName);

    /// <inheritdoc />
    public Task<UniquenessProbeResult> ProbeAsync(UniquenessProbeRequest request, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_uniquenessProbe == null)
            throw new InvalidOperationException("Must call OpenUniquenessProbeConnection() before ProbeAsync()!");

        return _uniquenessProbe.ProbeAsync(request, _probeSearchBases, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<UniquenessProbeResult>> ProbeAttributesAsync(IReadOnlyList<UniquenessProbeRequest> requests, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requests);

        if (_uniquenessProbe == null)
            throw new InvalidOperationException("Must call OpenUniquenessProbeConnection() before ProbeAttributesAsync()!");

        return _uniquenessProbe.ProbeAttributesAsync(requests, _probeSearchBases, cancellationToken);
    }

    /// <inheritdoc />
    public void CloseUniquenessProbeConnection()
    {
        _uniquenessProbe = null;
        _probeSearchBases = [];
        _probeGlobalCatalogConnection?.Dispose();
        _probeGlobalCatalogConnection = null;
        _probeConnection?.Dispose();
        _probeConnection = null;
    }
    #endregion

    #region IConnectorCertificateAware members
    /// <summary>
    /// Sets the certificate provider for JIM Store certificate validation.
    /// </summary>
    public void SetCertificateProvider(ICertificateProvider? certificateProvider)
    {
        _certificateProvider = certificateProvider;
    }
    #endregion

    #region IConnectorCredentialAware members
    /// <summary>
    /// Sets the credential protection service for decrypting stored passwords.
    /// </summary>
    public void SetCredentialProtection(ICredentialProtection? credentialProtection)
    {
        _credentialProtection = credentialProtection;
    }
    #endregion

    #region private methods
    /// <summary>
    /// Materialises the certificates held in the JIM certificate store into a temporary trust directory that LDAPS
    /// connections from this connector instance will consult, on top of the operating system's own trust anchors.
    /// </summary>
    /// <remarks>
    /// A failure here is deliberately not fatal: the connection still proceeds under the operating system's trust
    /// anchors alone, which is stricter than proceeding without them, and the administrator gets a warning naming the
    /// cause rather than a connection that silently trusts less than they configured.
    /// </remarks>
    private void PrepareTrustedCertificateDirectory(ILogger logger)
    {
        if (_certificateProvider == null)
            return;

        if (OperatingSystem.IsWindows())
        {
            // JIM ships as Linux containers; the platform LDAP client on Windows offers no supported way to add trust
            // anchors to a connection. Running JIM directly on Windows is a UI development loop only, so warn and
            // leave the operating system's own trust anchors in charge rather than pretending the store was applied.
            logger.Warning("LDAPS: certificates from the JIM certificate store cannot be applied when JIM runs directly on Windows. The connection will use the operating system trust anchors only");
            return;
        }

        var trustedCertificates = ServerCertificateDiagnosis.LoadTrustedCertificates(_certificateProvider);

        try
        {
            if (trustedCertificates.Count == 0)
            {
                logger.Debug("No certificates in the JIM certificate store; LDAPS validation will use the operating system trust anchors only");
                return;
            }

            _trustDirectory?.Dispose();
            _trustDirectory = LdapTrustedCertificateDirectory.Create(trustedCertificates, logger);
            logger.Debug("Loaded {Count} trusted certificate(s) from the JIM certificate store for LDAPS validation", trustedCertificates.Count);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            _trustDirectory = null;
            logger.Warning(ex, "Could not prepare the trusted certificate directory for LDAPS. Certificates from the JIM certificate store will not be used for this connection");
        }
        finally
        {
            foreach (var certificate in trustedCertificates)
                certificate.Dispose();
        }
    }

    private ConnectorSettingValueValidationResult TestDirectoryConnectivity(List<ConnectedSystemSettingValue> settingValues, ILogger logger,
        out LdapDirectoryType directoryType)
    {
        directoryType = LdapDirectoryType.Generic;
        try
        {
            try
            {
                // This is a connectivity test only; no persisted connector state applies.
                OpenImportConnection(settingValues, null, logger);
                directoryType = LdapConnectorUtilities.GetBasicRootDseInformation(_connection!, logger).DirectoryType;
            }
            finally
            {
                CloseImportConnection();
            }

            return new ConnectorSettingValueValidationResult
            {
                IsValid = true
            };
        }
        catch (InvalidSettingValuesException)
        {
            return ConnectorSettingValueValidationResult.Failure(null,
                JimMessage.Create(ConnectorMessageCatalogues.Connectors, nameof(ConnectorMessages.LdapConnectivityMissingValues)));
        }
        catch (Exception ex)
        {
            logger.Error(ex, $"TestDirectoryConnectivity failed");
            return ConnectorSettingValueValidationResult.Failure(null,
                JimMessage.Create(ConnectorMessageCatalogues.Connectors, nameof(ConnectorMessages.LdapConnectivityFailed), ex.Message), ex);
        }
    }
    #endregion

    #region IDisposable members
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;

        if (disposing)
        {
            _fullReadCursor?.Dispose();
            _fullReadCursor = null;

            _connection?.Dispose();
            _connection = null;

            _passwordConnection?.Dispose();
            _passwordConnection = null;
            _passwordChannel = null;

            CloseUniquenessProbeConnection();
            ExchangeRecipientDelivery.Close();

            _trustDirectory?.Dispose();
            _trustDirectory = null;
        }

        _disposed = true;
    }
    #endregion
}