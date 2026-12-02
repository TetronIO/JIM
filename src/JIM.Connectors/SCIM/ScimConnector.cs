// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Net;
using System.Security.Cryptography.X509Certificates;
using JIM.Connectors.Http;
using JIM.Connectors.Resources;
using JIM.Models.Localisation;
using JIM.Models.Core;
using JIM.Models.Connectors;
using JIM.Models.Exceptions;
using JIM.Models.Interfaces;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Scim;
using JIM.Scim.Messages;
using JIM.Utilities;
using Serilog;
namespace JIM.Connectors.SCIM;

/// <summary>
/// SCIM 2.0 client connector (RFC 7643/7644). JIM acts as the SCIM client: it initiates connections to external
/// SCIM service providers to discover schemas, import resources, and export provisioning changes.
/// Implementation plan: engineering/plans/doing/SCIM_CLIENT_CONNECTOR_DESIGN.md (issue #545).
/// </summary>
public class ScimConnector : IConnector, IConnectorCapabilities, IConnectorImportWatermark, IConnectorSettings, IConnectorSchema, IConnectorImportUsingCalls, IConnectorExportUsingCalls, IConnectorCredentialAware, IConnectorCertificateAware, IConnectorSecureEndpoint, IConnectorPhases, IConnectorUniquenessProbe
{
    private ICredentialProtection? _credentialProtection;
    private ICertificateProvider? _certificateProvider;

    // Held for the length of an import run: JIM opens the connection once and then asks for pages.
    private ScimHttpClient? _importClient;
    private ScimDiscoveryResult? _importDiscovery;
    private ScimImportPlan? _importPlan;
    private ScimWatermarkTracker? _importWatermark;
    private System.Diagnostics.Stopwatch? _importStarted;

    // Held for the length of an export run, on the same basis as the import fields above. The settings are kept
    // because a refused certificate is diagnosed from them, and the export contract does not pass them to ExportAsync.
    private ScimHttpClient? _exportClient;
    private ScimDiscoveryResult? _exportDiscovery;
    private List<ConnectedSystemSettingValue>? _exportSettings;

    // Null unless the administrator has opted into bulk operations, which is what tells the export
    // whether to try the provider's Bulk endpoint at all.
    private ScimBulkEndpointState? _bulkEndpointState;
    private System.Diagnostics.Stopwatch? _exportStarted;

    /// <summary>
    /// How long a request already under way may run on once the export run is cancelled, before JIM stops waiting for it
    /// (#2083). Settable so a test can make it run out at once.
    /// </summary>
    internal TimeSpan ExportInFlightGracePeriod { get; init; } = ScimConnectorExport.DefaultInFlightGracePeriod;

    // Held for the length of a synchronisation run that probes this provider for generated values (#1941), apart
    // from the import and export clients so a probe session never disturbs either.
    private ScimHttpClient? _probeClient;
    private ScimConnectorUniquenessProbe? _uniquenessProbe;

    #region IConnector members
    public string Identifier => ConnectorConstants.ScimClientConnectorIdentifier;

    public string Name => ConnectorConstants.ScimClientConnectorName;

    public string? Description => "Enables bi-directional synchronisation with any system that exposes a SCIM 2.0 service provider interface. JIM acts as the SCIM client, connecting out to the service provider.";

    public string? Url => "https://github.com/TetronIO/JIM";
    #endregion

    #region IConnectorImportWatermark members
    /// <summary>
    /// The watermark is the instant the next Delta Import asks the service provider for resources last modified after.
    /// </summary>
    public ImportWatermarkDescription? DescribeImportWatermark(string? persistedConnectorData, ILogger logger)
    {
        var watermark = ScimImportState.Read(persistedConnectorData, logger)?.Watermark;
        return watermark == null
            ? null
            : new ImportWatermarkDescription { Kind = "last modified time", Points = [new ImportWatermarkPoint { Time = watermark.Value.UtcDateTime }] };
    }

    /// <summary>
    /// The watermark, and when it was captured, is all this Connector persists (<see cref="ScimImportState"/>), so nothing
    /// remains once it is removed.
    /// </summary>
    public string? RemoveImportWatermark(string persistedConnectorData, ILogger logger) => null;
    #endregion

    #region IConnectorCapabilities members
    public bool SupportsFullImport => true;
    public bool SupportsDeltaImport => true;
    public bool SupportsExport => true;
    public bool SupportsPartitions => false;
    public bool SupportsPartitionContainers => false;
    public bool SupportsSecondaryExternalId => false;
    public bool SupportsUserSelectedExternalId => false;
    public bool SupportsUserSelectedAttributeTypes => false;
    public bool SupportsUserSelectedAttributePlurality => false;
    public bool SupportsAutoConfirmExport => false;
    public bool SupportsParallelExport => true;
    public bool SupportsPaging => true;
    public bool SupportsFilePaths => false;

    /// <summary>
    /// SCIM defines a <c>password</c> attribute on User, but JIM's password channel is a separate contract
    /// (<see cref="IConnectorPasswordManagement"/>) that this Connector does not implement, and a provider's
    /// password policy is not discoverable over SCIM at all. Declaring either as supported would advertise a
    /// capability the rest of JIM would then call into and find missing.
    /// </summary>
    public bool SupportsPasswordSet => false;

    public bool SupportsPasswordPolicyDiscovery => false;

    /// <summary>
    /// A synchronisation that generates a value exported unchanged to this provider asks it, with a filtered search,
    /// whether the value is already in use (#1941). See <see cref="ScimConnectorUniquenessProbe"/>.
    /// </summary>
    public bool SupportsUniquenessProbe => true;

    public bool SupportsUniquenessRejectionClassification => true;

    /// <summary>
    /// The provider's schema is SCIM 2.0 by definition, which is what lets the advisory Standard Mappings
    /// offer Attribute Flow hints against a discovered schema rather than leaving an administrator to
    /// match every attribute by hand.
    /// </summary>
    public AttributeStandard SchemaStandard => AttributeStandard.Scim;
    #endregion

    #region IConnectorSettings members
    public List<ConnectorSetting> GetSettings()
    {
        return new List<ConnectorSetting>
        {
            new() { Name = "SCIM Service Provider", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.Heading },
            new() { Name = "SCIM Service Provider Info", Description = "Enter the details of the SCIM 2.0 service provider to connect to.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.Label },
            new() { Name = ScimConnectorConstants.SettingBaseUrl, Required = true, Description = "The base URL of the SCIM 2.0 service provider, i.e. https://example.com/scim/v2. HTTPS is required, except for loopback addresses when testing locally.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.String },

            new() { Name = "Authentication", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.Heading },
            new()
            {
                Name = ScimConnectorConstants.SettingAuthenticationMethod,
                Required = true,
                Description = "How to authenticate with the SCIM service provider. OAuth 2.0 Client Credentials is most common for cloud providers; Static Bearer Token suits providers that issue long-lived tokens; Custom Header suits providers with non-standard authentication headers.",
                Category = ConnectedSystemSettingCategory.Connectivity,
                Type = ConnectedSystemSettingType.DropDown,
                DropDownValues = new List<string> { ScimConnectorConstants.AuthMethodOAuthClientCredentials, ScimConnectorConstants.AuthMethodHttpBasic, ScimConnectorConstants.AuthMethodStaticBearerToken, ScimConnectorConstants.AuthMethodCustomHeader },
                DefaultStringValue = ScimConnectorConstants.AuthMethodOAuthClientCredentials
            },

            // OAuth 2.0 Client Credentials settings
            new() { Name = ScimConnectorConstants.SettingTokenEndpointUrl, RequiredWhenSetting = ScimConnectorConstants.SettingAuthenticationMethod, RequiredWhenValue = ScimConnectorConstants.AuthMethodOAuthClientCredentials, Description = "The OAuth 2.0 token endpoint URL used to acquire access tokens via the Client Credentials flow. HTTPS is required, except for loopback addresses when testing locally, because the Client Secret is sent to this address.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.String },
            new() { Name = ScimConnectorConstants.SettingClientId, RequiredWhenSetting = ScimConnectorConstants.SettingAuthenticationMethod, RequiredWhenValue = ScimConnectorConstants.AuthMethodOAuthClientCredentials, Description = "The OAuth 2.0 client identifier.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.String },
            new() { Name = ScimConnectorConstants.SettingClientSecret, RequiredWhenSetting = ScimConnectorConstants.SettingAuthenticationMethod, RequiredWhenValue = ScimConnectorConstants.AuthMethodOAuthClientCredentials, Description = "The OAuth 2.0 client secret.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.StringEncrypted },
            new() { Name = ScimConnectorConstants.SettingOAuthScope, Required = false, Description = "Optional OAuth 2.0 scope(s) to request, space-separated. Only used with the OAuth 2.0 Client Credentials authentication method.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.String },

            // HTTP Basic settings
            new() { Name = ScimConnectorConstants.SettingUsername, RequiredWhenSetting = ScimConnectorConstants.SettingAuthenticationMethod, RequiredWhenValue = ScimConnectorConstants.AuthMethodHttpBasic, Description = "The username to authenticate with when using HTTP Basic authentication.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.String },
            new() { Name = ScimConnectorConstants.SettingPassword, RequiredWhenSetting = ScimConnectorConstants.SettingAuthenticationMethod, RequiredWhenValue = ScimConnectorConstants.AuthMethodHttpBasic, Description = "The password to authenticate with when using HTTP Basic authentication.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.StringEncrypted },

            // Static Bearer Token settings
            new() { Name = ScimConnectorConstants.SettingBearerToken, RequiredWhenSetting = ScimConnectorConstants.SettingAuthenticationMethod, RequiredWhenValue = ScimConnectorConstants.AuthMethodStaticBearerToken, Description = "A pre-generated, long-lived bearer token issued by the SCIM service provider.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.StringEncrypted },

            // Custom Header settings
            new() { Name = ScimConnectorConstants.SettingAuthenticationHeaderName, RequiredWhenSetting = ScimConnectorConstants.SettingAuthenticationMethod, RequiredWhenValue = ScimConnectorConstants.AuthMethodCustomHeader, Description = "The name of the HTTP header the SCIM service provider uses for authentication, i.e. X-Api-Key.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.String },
            new() { Name = ScimConnectorConstants.SettingAuthenticationHeaderValue, RequiredWhenSetting = ScimConnectorConstants.SettingAuthenticationMethod, RequiredWhenValue = ScimConnectorConstants.AuthMethodCustomHeader, Description = "The value to send in the authentication header.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.StringEncrypted },

            new() { Name = "Transport Security", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.Heading },
            new() { Name = ScimConnectorConstants.SettingCertificateValidation, Required = false, DefaultStringValue = ScimConnectorConstants.CertValidationFull, Description = "How to validate the service provider's TLS certificate. Full Validation uses the system CA store plus any certificates added in Admin > Certificates. When a connection test fails on trust, JIM shows you the certificate the provider presented so you can add it there: that trusts one specific certificate, and stops trusting it if the provider ever presents a different one. Skip Validation trusts whatever is presented, now and in future, and should be a last resort.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.DropDown, DropDownValues = new List<string> { ScimConnectorConstants.CertValidationFull, ScimConnectorConstants.CertValidationSkip } },
            new() { Name = ScimConnectorConstants.SettingMinimumTlsVersion, Required = false, DefaultStringValue = ScimConnectorConstants.TlsVersion12, Description = "The minimum TLS protocol version to accept when connecting to the SCIM service provider.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.DropDown, DropDownValues = new List<string> { ScimConnectorConstants.TlsVersion12, ScimConnectorConstants.TlsVersion13 } },
            new() { Name = ScimConnectorConstants.SettingConnectionTimeout, Required = true, DefaultIntValue = ScimConnectorConstants.DefaultConnectionTimeoutSeconds, Description = "How long to wait, in seconds, for a response from the SCIM service provider before giving up.", Category = ConnectedSystemSettingCategory.Connectivity, Type = ConnectedSystemSettingType.Integer },

            new() { Name = "Import", Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.Heading },
            new()
            {
                Name = ScimConnectorConstants.SettingPaginationMode,
                Required = false,
                DefaultStringValue = ScimConnectorConstants.PaginationModeAuto,
                Description = "How to page through resources. Auto-detect starts with index-based paging (which every SCIM 2.0 service provider supports) and switches to cursors if the provider offers one. Choose Cursor-based for large or frequently-changing providers: index-based paging can miss or repeat objects when the data changes during an import.",
                Category = ConnectedSystemSettingCategory.General,
                Type = ConnectedSystemSettingType.DropDown,
                DropDownValues = new List<string> { ScimConnectorConstants.PaginationModeAuto, ScimConnectorConstants.PaginationModeIndex, ScimConnectorConstants.PaginationModeCursor }
            },
            new() { Name = ScimConnectorConstants.SettingExcludedAttributes, Required = false, Description = "Optional comma-separated list of SCIM attributes to ask the service provider not to return, i.e. photos, x509Certificates. Useful for large attributes JIM does not need. The id and meta attributes are always requested, because import cannot work without them.", Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.String },
            new()
            {
                Name = ScimConnectorConstants.SettingChangeDetection,
                Required = false,
                DefaultStringValue = ScimConnectorConstants.ChangeDetectionAuto,
                Description = "How a Delta Import finds what changed. SCIM 2.0 has no change feed, so JIM asks the service provider for the resources modified since the last completed import, which needs the provider to support filtering. Auto-detect uses filtering where the provider advertises it; choose Last Modified Filter to use it anyway (some providers support filtering without advertising it), or Full Scan to read every resource every time. Deletions are only detected by a Full Import.",
                Category = ConnectedSystemSettingCategory.General,
                Type = ConnectedSystemSettingType.DropDown,
                DropDownValues = new List<string> { ScimConnectorConstants.ChangeDetectionAuto, ScimConnectorConstants.ChangeDetectionLastModified, ScimConnectorConstants.ChangeDetectionFullScan }
            },

            new() { Name = "Retry Settings", Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.Heading },
            new() { Name = ScimConnectorConstants.SettingMaxRetries, Required = false, DefaultIntValue = ScimConnectorConstants.DefaultMaxRetries, Description = "Maximum number of retry attempts for transient failures (i.e. HTTP 429, 503, 504). Default is 3.", Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.Integer },
            new() { Name = ScimConnectorConstants.SettingRetryDelay, Required = false, DefaultIntValue = ScimConnectorConstants.DefaultRetryDelayMs, Description = "Initial delay between retries in milliseconds. Uses exponential backoff with jitter, and honours Retry-After response headers. Default is 1000ms.", Category = ConnectedSystemSettingCategory.General, Type = ConnectedSystemSettingType.Integer },

            new() { Name = "Export Settings", Category = ConnectedSystemSettingCategory.Export, Type = ConnectedSystemSettingType.Heading },
            new() { Name = ScimConnectorConstants.SettingUseBulkOperations, Required = false, DefaultCheckboxValue = false, Description = "Send exports in batches through the service provider's Bulk endpoint instead of one request per object, which is considerably faster over a high-latency connection. Only used where the service provider advertises bulk support, and only within the limits it states. Off by default: per-object exports are always correct, whereas a provider whose Bulk implementation reports outcomes inaccurately would have JIM record changes as applied that were not. Turn it on once you have seen an export succeed against your provider.", Category = ConnectedSystemSettingCategory.Export, Type = ConnectedSystemSettingType.CheckBox }
        };
    }

    /// <summary>
    /// Validates ScimConnector setting values using custom business logic.
    /// </summary>
    public List<ConnectorSettingValueValidationResult> ValidateSettingValues(List<ConnectedSystemSettingValue> settingValues, ILogger logger)
    {
        logger.Verbose($"ValidateSettingValues() called for {Name}");
        var response = new List<ConnectorSettingValueValidationResult>();

        // generic required, required-group and required-when validation is handled centrally by ConnectorSettingValidator
        // (invoked by the application layer before this method); only SCIM-specific rules live here.

        var baseUrlSetting = settingValues.SingleOrDefault(q => q.Setting.Name == ScimConnectorConstants.SettingBaseUrl);
        var baseUrl = baseUrlSetting?.StringValue;

        // Base URL is required, but the generic validator already reports a missing value; the shape checks below
        // cannot run without one.
        if (baseUrlSetting == null || string.IsNullOrEmpty(baseUrl))
            return response;

        // JIM is deployed in high-trust environments; neither identity data nor credentials may travel over
        // cleartext HTTP. Loopback is permitted to support local test service providers.
        if (!ScimTransportSecurity.TryValidateMessage(baseUrl, ScimConnectorConstants.SettingBaseUrl, ScimTransportSecurity.BaseUrlPayload, out _, out var baseUrlError, ScimTransportSecurity.BaseUrlExample))
            response.Add(ConnectorSettingValueValidationResult.Failure(baseUrlSetting, baseUrlError));

        // The Token Endpoint URL only matters for OAuth; a value left over from switching Authentication
        // Method is ignored, matching how RequiredWhenSetting treats it.
        var authenticationMethod = settingValues.SingleOrDefault(q => q.Setting.Name == ScimConnectorConstants.SettingAuthenticationMethod)?.StringValue;
        var tokenEndpointSetting = settingValues.SingleOrDefault(q => q.Setting.Name == ScimConnectorConstants.SettingTokenEndpointUrl);
        if (authenticationMethod == ScimConnectorConstants.AuthMethodOAuthClientCredentials
            && tokenEndpointSetting != null
            && !string.IsNullOrWhiteSpace(tokenEndpointSetting.StringValue)
            && !ScimTransportSecurity.TryValidateMessage(tokenEndpointSetting.StringValue, ScimConnectorConstants.SettingTokenEndpointUrl, ScimTransportSecurity.TokenEndpointPayload, out _, out var tokenEndpointError))
        {
            response.Add(ConnectorSettingValueValidationResult.Failure(tokenEndpointSetting, tokenEndpointError));
        }

        // The connectivity test acquires a token before its first request, so it must not run while either
        // address is refused: that would send the Client Secret before validation had rejected the configuration.
        if (response.Count > 0)
            return response;

        // Only worth attempting once the URL is well formed, and only then does a failure mean anything.
        var connectivityResult = TestServiceProviderConnectivity(settingValues, baseUrlSetting, logger);
        if (connectivityResult != null)
            response.Add(connectivityResult);

        return response;
    }
    #endregion

    #region IConnectorSchema members
    /// <summary>
    /// Retrieves the schema by querying the service provider's discovery endpoints, falling back to the
    /// core RFC 7643 schemas for anything it does not publish.
    /// </summary>
    public async Task<ConnectorSchema> GetSchemaAsync(List<ConnectedSystemSettingValue> settingValues, ILogger logger)
    {
        using var client = await CreateClientAsync(settingValues, logger);
        var discovery = new ScimConnectorSchema(client, logger);
        var result = await WithCertificateDiagnosisAsync(settingValues, logger, () => discovery.DiscoverAsync(CancellationToken.None));

        // Discovery shortfalls are never absorbed: an administrator has to be able to tell a provider
        // gap from a JIM one when an expected attribute is missing. They travel on the schema so the
        // import's Activity and refresh result can surface them, and are logged for the operator too.
        foreach (var warning in result.Warnings)
            logger.Warning("SCIM schema discovery: {Warning}", warning);

        result.Schema.Warnings.AddRange(result.Warnings);
        return result.Schema;
    }
    #endregion

    #region IConnectorImportUsingCalls members
    /// <summary>
    /// Opens the connection JIM will read every page of this run through. Discovery is deferred to the
    /// first page, so a run that imports nothing costs no requests.
    /// </summary>
    /// <param name="persistedConnectorData">
    /// Unused here: the watermark this connector persists travels on each import result rather than
    /// being needed to open the connection, and <see cref="ImportAsync"/> receives it directly.
    /// </param>
    public void OpenImportConnection(List<ConnectedSystemSettingValue> settingValues, string? persistedConnectorData, ILogger logger)
    {
        // Task.Run keeps the blocking wait off any caller's synchronisation context; the interface is
        // synchronous but building the client loads JIM's trusted certificates asynchronously.
        _importClient = Task.Run(async () => await CreateClientAsync(settingValues, logger)).GetAwaiter().GetResult();
        _importDiscovery = null;
        _importPlan = null;
        _importWatermark = null;
        _importStarted = System.Diagnostics.Stopwatch.StartNew();
    }

    #region IConnectorPhases members
    /// <summary>
    /// The steps this Connector performs, so an administrator watching an import can see where the time
    /// is going rather than one message at a time. A run asks the provider what it is before reading
    /// anything from it, and both are network round trips against a service that may be slow or far away.
    /// </summary>
    /// <remarks>
    /// A Delta Import declares the same journey as a Full Import: the delta is the same paged read with
    /// a filter on it rather than a separate query, so a step of its own would show work that never
    /// happens separately. Export declares nothing, because it acts per object and JIM already reports
    /// accurate per-batch counts around the call, which say more than a step would.
    /// </remarks>
    public IReadOnlyList<ConnectorPhase> GetPhases(ConnectedSystem connectedSystem, ConnectedSystemRunProfile runProfile)
    {
        return runProfile.RunType switch
        {
            ConnectedSystemRunType.FullImport or ConnectedSystemRunType.DeltaImport =>
            [
                new ConnectorPhase(ScimConnectorPhases.Discover, ScimConnectorPhases.DiscoverName),
                new ConnectorPhase(ScimConnectorPhases.Fetch, ScimConnectorPhases.FetchName)
            ],
            _ => []
        };
    }
    #endregion

    /// <summary>
    /// Reads one page of resources. JIM calls this repeatedly until no pagination tokens come back.
    /// </summary>
    public async Task<ConnectedSystemImportResult> ImportAsync(
        ConnectedSystem connectedSystem,
        ConnectedSystemRunProfile runProfile,
        List<ConnectedSystemPaginationToken> paginationTokens,
        string? persistedConnectorData,
        ILogger logger,
        CancellationToken cancellationToken,
        IConnectorProgress progress)
    {
        if (_importClient == null)
            throw new InvalidOperationException("OpenImportConnection must be called before ImportAsync.");

        // Discovery runs once per run, on the first page. Capabilities and endpoints are read fresh each
        // run rather than persisted, so a provider that gained or lost a feature is followed immediately.
        // This is the run's first request, so it is where a refused certificate surfaces.
        if (_importDiscovery == null)
        {
            await progress.EnterPhaseAsync(ScimConnectorPhases.Discover,
                JimMessage.Create(BuiltInConnectorCatalogues.ScimClient, nameof(ScimClientConnectorMessages.Import_AskingWhatItSupports)));
            _importDiscovery = await WithCertificateDiagnosisAsync(connectedSystem.SettingValues, logger,
                () => new ScimConnectorSchema(_importClient, logger).DiscoverAsync(cancellationToken));
        }

        // Likewise decided once and held for the run: every page must ask the same question, or the
        // pages would not add up to one consistent view of what changed.
        var firstPage = _importPlan == null;
        if (firstPage)
        {
            var watermark = ScimImportState.Read(persistedConnectorData, logger)?.Watermark;
            var baseUrl = connectedSystem.SettingValues?.SingleOrDefault(s => s.Setting.Name == ScimConnectorConstants.SettingBaseUrl)?.StringValue;
            var provider = ScimProviderRecognition.Recognise(baseUrl, _importDiscovery.ServiceProviderConfigLocation);
            _importPlan = ScimImportPlan.Create(runProfile.RunType, ReadDeltaStrategy(connectedSystem), _importDiscovery.Capabilities, watermark, provider);
            _importWatermark = new ScimWatermarkTracker();

            if (_importPlan.WarningMessage != null)
                logger.Warning("SCIM import: {Warning}", _importPlan.WarningMessage);
        }

        var position = ScimImportPosition.FromTokens(paginationTokens, ReadPaginationMode(connectedSystem));
        var import = new ScimConnectorImport(_importClient, _importDiscovery, connectedSystem, runProfile, _importWatermark!, logger, progress);

        ConnectedSystemImportResult result;
        try
        {
            result = await import.ImportPageAsync(position, _importPlan!.Filter, cancellationToken);
        }
        catch (ScimRequestException ex) when (firstPage && _importPlan!.Strategy == ScimDeltaStrategy.LastModifiedFilter && IsFilterRejected(ex))
        {
            // Retried without the filter rather than failing: the provider advertised filtering, so the
            // administrator has no reason to expect a failed run, and reading everything is still correct.
            logger.Warning(ex, "The SCIM service provider rejected the delta filter it advertises support for. Reading every resource instead.");
            _importPlan = ScimImportPlan.FilterRejected();
            result = await import.ImportPageAsync(position, filter: null, cancellationToken);
        }

        // Every page says whether the run reads every resource, the first included, so JIM can hold the run to one answer
        // and detect deletions by absence where it does (#2720). Read after the retry above, which can change the plan.
        result.CompleteRead = _importPlan.ReadsEveryResource;

        // Reported on the first page, since it describes the whole run. Where the page has one of its own, both are kept:
        // a fallback to a full scan and an attribute JIM could not hold are separate things an administrator needs to
        // know about.
        if (firstPage && _importPlan.WarningMessage != null)
        {
            result.WarningMessageDetail = result.WarningMessageDetail == null
                ? _importPlan.WarningMessage
                : JimMessage.Create(BuiltInConnectorCatalogues.ScimClient, nameof(ScimClientConnectorMessages.Joined), _importPlan.WarningMessage, result.WarningMessageDetail);
            result.WarningErrorType = _importPlan.WarningErrorType;
        }

        await ReportThrottlingAsync(_importClient, _importStarted, progress);
        return result;
    }

    /// <returns>
    /// Always null, meaning nothing to override: the delta watermark is carried on each import result as
    /// the pages complete, and this connector holds no close-time state of its own (unlike the LDAP
    /// Connector's domain controller pin, which is what this return channel exists for).
    /// </returns>
    public string? CloseImportConnection()
    {
        _importClient?.Dispose();
        _importClient = null;
        _importDiscovery = null;
        _importPlan = null;
        _importWatermark = null;
        _importStarted = null;
        return null;
    }

    private static ScimPaginationMode ReadPaginationMode(ConnectedSystem connectedSystem)
    {
        var setting = connectedSystem.SettingValues?
            .SingleOrDefault(s => s.Setting.Name == ScimConnectorConstants.SettingPaginationMode)?.StringValue;

        return setting switch
        {
            ScimConnectorConstants.PaginationModeIndex => ScimPaginationMode.Index,
            ScimConnectorConstants.PaginationModeCursor => ScimPaginationMode.Cursor,
            // Auto, unset, or a value from an older configuration: the safe, universally supported style.
            _ => ScimPaginationMode.Auto
        };
    }

    /// <summary>
    /// Whether a failed request is the provider refusing the filter, as opposed to refusing the request.
    /// A 400 naming another SCIM error type is a different problem, and <c>tooMany</c> in particular says
    /// the filter matched too much, which reading everything would only make worse.
    /// </summary>
    private static bool IsFilterRejected(ScimRequestException exception)
    {
        if (exception.StatusCode == HttpStatusCode.NotImplemented)
            return true;

        return exception.StatusCode == HttpStatusCode.BadRequest
               && (exception.ScimType == null || string.Equals(exception.ScimType, ScimErrorTypes.InvalidFilter, StringComparison.OrdinalIgnoreCase));
    }

    private static ScimDeltaStrategy ReadDeltaStrategy(ConnectedSystem connectedSystem)
    {
        var setting = connectedSystem.SettingValues?
            .SingleOrDefault(s => s.Setting.Name == ScimConnectorConstants.SettingChangeDetection)?.StringValue;

        return setting switch
        {
            ScimConnectorConstants.ChangeDetectionLastModified => ScimDeltaStrategy.LastModifiedFilter,
            ScimConnectorConstants.ChangeDetectionFullScan => ScimDeltaStrategy.FullScan,
            // Auto, unset, or a value from an older configuration: follow what the provider advertises.
            _ => ScimDeltaStrategy.Auto
        };
    }
    #endregion

    #region IConnectorExportUsingCalls members
    /// <summary>
    /// Opens the connection every Pending Export in this run is sent through. Discovery is deferred to
    /// the first batch, so a run with nothing to export costs no requests.
    /// </summary>
    /// <param name="persistedConnectorData">
    /// Unused here: exports need no cross-run connector state, and the import side owns the watermark.
    /// </param>
    public void OpenExportConnection(IList<ConnectedSystemSettingValue> settings, string? persistedConnectorData)
    {
        // Task.Run keeps the blocking wait off any caller's synchronisation context; the interface is
        // synchronous but building the client loads JIM's trusted certificates asynchronously.
        _exportSettings = settings.ToList();
        _exportClient = Task.Run(async () => await CreateClientAsync(_exportSettings, Log.Logger)).GetAwaiter().GetResult();
        _exportDiscovery = null;
        _exportStarted = System.Diagnostics.Stopwatch.StartNew();

        // Held for the run rather than per batch, so a provider that advertises bulk without serving it
        // is discovered once instead of by every batch in turn.
        _bulkEndpointState = _exportSettings
            .FirstOrDefault(s => s.Setting.Name == ScimConnectorConstants.SettingUseBulkOperations)?.CheckboxValue == true
            ? new ScimBulkEndpointState()
            : null;
    }

    /// <summary>
    /// Applies a batch of Pending Exports, returning one result per Pending Export in the same order.
    /// </summary>
    public async Task<List<ConnectedSystemExportResult>> ExportAsync(IList<PendingExport> pendingExports, CancellationToken cancellationToken, IConnectorProgress progress)
    {
        if (_exportClient == null)
            throw new InvalidOperationException("OpenExportConnection must be called before ExportAsync.");

        // The provider's schema decides how a value is written and its capabilities decide how a change
        // is sent, so both are read fresh each run rather than persisted; a provider that gained PATCH
        // support since the last run is followed immediately.
        _exportDiscovery ??= await WithCertificateDiagnosisAsync(_exportSettings ?? [], Log.Logger,
            () => new ScimConnectorSchema(_exportClient, Log.Logger).DiscoverAsync(cancellationToken));

        var results = await new ScimConnectorExport(_exportClient, _exportDiscovery, Log.Logger, _bulkEndpointState, ExportInFlightGracePeriod)
            .ExecuteAsync(pendingExports, cancellationToken);

        // Run-level conditions, reported under fixed keys after every batch: the latest report is the run's whole story,
        // whichever batch (they run in parallel) reports last (#1468).
        if (_bulkEndpointState?.IsUnavailable == true)
            await progress.ReportWarningAsync(
                JimMessage.Create(BuiltInConnectorCatalogues.ScimClient, nameof(ScimClientConnectorMessages.Export_BulkUnavailable)),
                BulkUnavailableWarningKey);

        await ReportThrottlingAsync(_exportClient, _exportStarted, progress);
        return results;
    }

    /// <summary>The key the Bulk-endpoint fallback is reported under, once per export run however many batches see it.</summary>
    internal const string BulkUnavailableWarningKey = "ScimBulkUnavailable";

    /// <summary>The key the run's throttling is reported under, so each report replaces the last with a running total.</summary>
    internal const string ThrottledWarningKey = "ScimThrottled";

    /// <summary>
    /// Raises a warning for the run's throttling once it has cost enough to matter (#1468): the tally lives in the HTTP
    /// client, where the waits happen, and is reported here, where the progress reporter already is. Reported under one
    /// key after every call, so the Activity ends up with the run's final total.
    /// </summary>
    private static Task ReportThrottlingAsync(ScimHttpClient client, System.Diagnostics.Stopwatch? started, IConnectorProgress progress)
    {
        var throttling = client.Throttling;
        if (!throttling.IsWorthReporting(started?.Elapsed ?? TimeSpan.Zero))
            return Task.CompletedTask;

        var seconds = (long)Math.Round(throttling.TotalWait.TotalSeconds, MidpointRounding.AwayFromZero);
        return progress.ReportWarningAsync(
            JimMessage.Counted(BuiltInConnectorCatalogues.ScimClient, nameof(ScimClientConnectorMessages.Run_ThrottledOne),
                throttling.Count, throttling.Count, seconds),
            ThrottledWarningKey);
    }

    /// <returns>Always null: this connector has no close-time state to persist.</returns>
    public string? CloseExportConnection()
    {
        _exportClient?.Dispose();
        _exportClient = null;
        _exportDiscovery = null;
        _exportSettings = null;
        _bulkEndpointState = null;
        _exportStarted = null;
        return null;
    }
    #endregion

    #region IConnectorUniquenessProbe members
    /// <inheritdoc />
    /// <remarks>
    /// Builds the client exactly as import and export do (credentials decrypted through the credential protection
    /// service, JIM's trusted certificates alongside the system store), then discovers the provider, because the probe
    /// needs each resource type's endpoint and the shape of its attributes. A provider that cannot be reached, refuses
    /// the credential or presents a certificate JIM does not trust fails here, once, rather than on every object.
    /// </remarks>
    public void OpenUniquenessProbeConnection(ConnectedSystem connectedSystem, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(connectedSystem);
        ArgumentNullException.ThrowIfNull(logger);

        CloseUniquenessProbeConnection();

        var settingValues = connectedSystem.SettingValues.ToList();

        // Task.Run keeps the blocking wait off any caller's synchronisation context; the interface is synchronous
        // but building the client and discovering the provider are not.
        var client = Task.Run(async () => await CreateClientAsync(settingValues, logger)).GetAwaiter().GetResult();
        var opened = false;
        try
        {
            var discovery = Task.Run(async () => await WithCertificateDiagnosisAsync(settingValues, logger,
                () => new ScimConnectorSchema(client, logger).DiscoverAsync(CancellationToken.None))).GetAwaiter().GetResult();

            _probeClient = client;
            _uniquenessProbe = new ScimConnectorUniquenessProbe(client, discovery, logger);
            opened = true;
        }
        finally
        {
            // Whatever discovery throws, the client it was given must not outlive the failed open; the exception
            // carries on to the caller unchanged.
            if (!opened)
                client.Dispose();
        }

        logger.Debug("OpenUniquenessProbeConnection: Probe connection to the SCIM service provider open.");
    }

    /// <inheritdoc />
    /// <remarks>
    /// Any attribute can be searched by value; which ones a given provider will filter on is only known by asking,
    /// and a provider that refuses is reported against that attribute when the probe runs.
    /// </remarks>
    public bool CanProbeAttribute(string attributeName) => !string.IsNullOrWhiteSpace(attributeName);

    /// <inheritdoc />
    public Task<UniquenessProbeResult> ProbeAsync(UniquenessProbeRequest request, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_uniquenessProbe == null)
            throw new InvalidOperationException("Must call OpenUniquenessProbeConnection() before ProbeAsync()!");

        return _uniquenessProbe.ProbeAsync(request, cancellationToken);
    }

    /// <inheritdoc />
    public void CloseUniquenessProbeConnection()
    {
        _uniquenessProbe = null;
        _probeClient?.Dispose();
        _probeClient = null;
    }
    #endregion

    #region IConnectorCredentialAware members
    /// <summary>
    /// Sets the service used to decrypt stored secrets (client secret, password, bearer token,
    /// authentication header value). Null is tolerated: the stored value is then used as-is, matching the
    /// LDAP connector so a value saved before credential protection existed still works.
    /// </summary>
    public void SetCredentialProtection(ICredentialProtection? credentialProtection)
    {
        _credentialProtection = credentialProtection;
    }
    #endregion

    #region IConnectorCertificateAware members
    /// <summary>
    /// Sets the provider of JIM's trusted certificates, which supplement the system CA store when
    /// validating a service provider's TLS certificate.
    /// </summary>
    public void SetCertificateProvider(ICertificateProvider? certificateProvider)
    {
        _certificateProvider = certificateProvider;
    }
    #endregion

    #region private methods
    /// <summary>
    /// Connects to the service provider and confirms it answers on at least one discovery endpoint,
    /// which proves the base URL, the TLS configuration and the credential all work together.
    /// </summary>
    /// <returns>A failed validation result, or null when the provider answered.</returns>
    private ConnectorSettingValueValidationResult? TestServiceProviderConnectivity(
        List<ConnectedSystemSettingValue> settingValues,
        ConnectedSystemSettingValue baseUrlSetting,
        ILogger logger)
    {
        try
        {
            // Task.Run keeps the blocking wait off the caller's synchronisation context. Setting
            // validation is invoked from Blazor Server circuits, which have one, and blocking on it
            // directly would deadlock the circuit rather than time out.
            var reachable = Task.Run(async () =>
            {
                using var client = await CreateClientAsync(settingValues, logger);
                return await new ScimConnectorSchema(client, logger).TestConnectivityAsync(CancellationToken.None);
            }).GetAwaiter().GetResult();

            if (reachable)
                return null;

            return Failure(baseUrlSetting, Message(nameof(ConnectorMessages.ScimNoDiscoveryAnswer), baseUrlSetting.StringValue,
                ScimEndpoints.ServiceProviderConfig, ScimEndpoints.ResourceTypes, ScimEndpoints.Schemas));
        }
        catch (HttpAuthenticationException ex)
        {
            logger.Warning(ex, "The SCIM connectivity test could not authenticate with the service provider.");
            return Failure(baseUrlSetting, Message(nameof(ConnectorMessages.ScimCouldNotAuthenticate),
                ex.Detail is { } detail ? detail : (MessageArgument)LogSanitiser.Sanitise(ex.Message)));
        }
        catch (ScimRequestException ex)
        {
            logger.Warning(ex, "The SCIM connectivity test failed.");
            if (DescribeCertificateRejection(settingValues, ex, logger) is { } rejection)
                return Failure(baseUrlSetting, rejection);

            return Failure(baseUrlSetting, Message(nameof(ConnectorMessages.ScimCouldNotConnect), LogSanitiser.Sanitise(ex.Message)));
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or TaskCanceledException or UriFormatException or InvalidOperationException)
        {
            logger.Warning(ex, "The SCIM connectivity test failed.");
            if (DescribeCertificateRejection(settingValues, ex, logger) is { } rejection)
                return Failure(baseUrlSetting, rejection);

            return Failure(baseUrlSetting, Message(nameof(ConnectorMessages.ScimCouldNotConnect), LogSanitiser.Sanitise(ex.Message)));
        }
    }

    /// <summary>
    /// Runs an operation and, where it fails because of the provider's certificate, replaces the transport's opaque
    /// failure with one carrying the certificate.
    /// </summary>
    /// <remarks>
    /// Wrapped around the first request each path makes rather than around opening the connection, because building
    /// a <see cref="ScimHttpClient"/> connects to nothing: the handshake happens on the first call. Every path that
    /// talks to a provider needs this, not just setting validation. Without it a Run Profile that failed on TLS
    /// reported an opaque transport error and the failed Activity carried no certificate, which is precisely where
    /// an administrator looks after a run fails.
    /// </remarks>
    private async Task<T> WithCertificateDiagnosisAsync<T>(List<ConnectedSystemSettingValue> settingValues, ILogger logger, Func<Task<T>> operation)
    {
        try
        {
            return await operation();
        }
        catch (Exception ex) when (ex is ScimRequestException or HttpRequestException)
        {
            if (DescribeCertificateRejection(settingValues, ex, logger) is { } rejection)
                throw rejection;

            throw;
        }
    }

    /// <summary>
    /// Describes the certificate the service provider presents, when that is what refused the connection.
    /// </summary>
    /// <remarks>
    /// The two steps that cannot be shared live here. Recognising the failure at all: <see cref="HttpClient"/>
    /// reports a refused certificate as "The SSL connection could not be established", with the handshake failure
    /// buried in the inner exceptions, so it has to be walked for. And the administrator's own opt-out: where they
    /// have told JIM not to validate, a failure is not about trust and there is nothing to explain. Everything after
    /// that is <see cref="ServerCertificateDiagnosis"/>, shared with every other TLS connector.
    /// </remarks>
    /// <returns>The rejection to report, or null when the certificate is not what refused the connection.</returns>
    private ServerCertificateRejectedException? DescribeCertificateRejection(List<ConnectedSystemSettingValue> settingValues, Exception exception, ILogger logger)
    {
        if (!TlsTrustFailure.IsTlsTrustFailure(exception))
            return null;

        // Nothing to explain when the administrator has already told JIM not to validate: a failure then
        // is not about trust.
        var validation = settingValues.SingleOrDefault(s => s.Setting.Name == ScimConnectorConstants.SettingCertificateValidation)?.StringValue;
        if (validation == ScimConnectorConstants.CertValidationSkip)
            return null;

        // ProbeCertificate is passed rather than left to the default so a test can supply a diagnostic without
        // standing up a TLS server.
        return ServerCertificateDiagnosis.Describe(this, settingValues, _certificateProvider, exception, logger,
            (endpoint, trusted) => ProbeCertificate(endpoint.Host, endpoint.Port, trusted, endpoint.Timeout, logger));
    }

    /// <summary>
    /// Looks at the certificate the provider presents. Virtual so a test can supply one without standing
    /// up a TLS server.
    /// </summary>
    internal virtual ServerCertificateDiagnostic? ProbeCertificate(
        string host,
        int port,
        IReadOnlyCollection<X509Certificate2> trustedCertificates,
        TimeSpan timeout,
        ILogger logger)
    {
        return ServerCertificateProbe.Probe(host, port, trustedCertificates, timeout, logger,
            ScimCertificateDiagnosis.ServerDescription, ScimCertificateDiagnosis.SecureTransportName, SecureHandshakeFraming.Https);
    }

    #region IConnectorSecureEndpoint members

    /// <summary>
    /// The service provider this system's settings connect to over HTTPS, so JIM can look at the certificate that
    /// provider presents without any caller naming a host of their own.
    /// </summary>
    public SecureEndpoint? ResolveSecureEndpoint(List<ConnectedSystemSettingValue> settingValues)
    {
        var baseUrl = settingValues.SingleOrDefault(s => s.Setting.Name == ScimConnectorConstants.SettingBaseUrl)?.StringValue;
        if (ScimCertificateDiagnosis.ResolveEndpoint(baseUrl) is not { } endpoint)
            return null;

        var timeoutSeconds = settingValues.SingleOrDefault(s => s.Setting.Name == ScimConnectorConstants.SettingConnectionTimeout)?.IntValue
            ?? ScimConnectorConstants.DefaultConnectionTimeoutSeconds;

        return new SecureEndpoint(
            endpoint.Host,
            endpoint.Port,
            TimeSpan.FromSeconds(timeoutSeconds),
            ScimCertificateDiagnosis.ServerDescription,
            ScimCertificateDiagnosis.SecureTransportName,
            SecureHandshakeFraming.Https);
    }

    #endregion

    private static JimMessage Message(string key, params MessageArgument[] arguments) =>
        JimMessage.Create(ConnectorMessageCatalogues.Connectors, key, arguments);

    private static ConnectorSettingValueValidationResult Failure(ConnectedSystemSettingValue settingValue, JimMessage message, Exception? exception = null) =>
        ConnectorSettingValueValidationResult.Failure(settingValue, message, exception);

    /// <summary>A refusal because of the provider's certificate: its message where it has one, so the portal can translate it.</summary>
    private static ConnectorSettingValueValidationResult Failure(ConnectedSystemSettingValue settingValue, ServerCertificateRejectedException rejection) =>
        rejection.Detail is { } detail
            ? ConnectorSettingValueValidationResult.Failure(settingValue, detail, rejection)
            : Failure(settingValue, rejection.Message, rejection);

    private static ConnectorSettingValueValidationResult Failure(ConnectedSystemSettingValue settingValue, string errorMessage, Exception? exception = null)
    {
        return new ConnectorSettingValueValidationResult
        {
            IsValid = false,
            ErrorMessage = errorMessage,
            SettingValue = settingValue,
            Exception = exception
        };
    }

    /// <summary>
    /// Builds a client for the given Connected System, loading JIM's trusted certificates when full
    /// certificate validation is in force.
    /// </summary>
    internal virtual async Task<ScimHttpClient> CreateClientAsync(List<ConnectedSystemSettingValue> settingValues, ILogger logger)
    {
        var trustedCertificates = _certificateProvider != null
            ? await _certificateProvider.GetTrustedCertificatesAsync()
            : [];

        return ScimHttpClientFactory.Create(settingValues, trustedCertificates, _credentialProtection, logger);
    }
    #endregion
}
