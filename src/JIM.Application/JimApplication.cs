// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Interfaces;
using JIM.Application.Servers;
using JIM.Application.Servers.Preview;
using JIM.Application.Services;
using JIM.Application.UniqueValues;
using JIM.Connectors;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Core;
using JIM.Models.Interfaces;
using Serilog;
namespace JIM.Application;

public class JimApplication : IDisposable
{
    // The built-in Connectors' message catalogues (#3103) are part of JIM, so every host that runs JIM (the portal, the
    // Worker and the Scheduler) and every test that builds one serves them, with nothing for a host to remember.
    static JimApplication() => BuiltInConnectorCatalogues.EnsureRegistered();

    /// <summary>
    /// The data access layer. Internal by design: JIM's N-tier rule says presentation (JIM.Web) and the service
    /// hosts (JIM.Worker, JIM.Scheduler) must only call the application-layer servers on this facade, never
    /// repositories directly, so that business rules and audit capture cannot be bypassed. Keeping this internal
    /// makes a bypass a compile error rather than a review catch. If a caller needs data the facade does not
    /// expose, add a method to the owning server; do not widen this accessor.
    /// </summary>
    internal IRepository Repository { get; }

    /// <summary>
    /// The synchronisation engine's raw-SQL hot-path repository, sharing this instance's database session.
    /// This is the single sanctioned exception to the internal <see cref="Repository"/> accessor: the sync
    /// engine's bulk operations are deliberately repository-direct for performance (see the worker hot-path
    /// rules in src/CLAUDE.md). Use it only from sync task processing; every other caller goes through the
    /// application servers on this facade.
    /// </summary>
    public JIM.Data.Repositories.ISyncRepository SyncRepository => Repository.Sync;

    /// <summary>
    /// The credential protection service for encrypting/decrypting connector passwords.
    /// Set by the hosting application (JIM.Web) after construction.
    /// </summary>
    public ICredentialProtectionService? CredentialProtection { get; set; }

    /// <summary>
    /// The sync repository used by ExportEvaluationServer and ExportExecutionServer.
    /// All apps pass <c>PostgresData.SyncRepository</c> in production.
    /// Tests use <c>InMemoryData.SyncRepository</c> for deterministic behaviour.
    /// </summary>
    public ISyncRepository SyncRepo { get; }

    internal SeedingServer Seeding { get; }
    public ActivityServer Activities { get; }
    public AuthServer Auth { get; }
    public CertificateServer Certificates { get; }
    public ChangeHistoryServer ChangeHistory { get; }
    public ConfigurationChangeCaptureService ConfigurationChangeCapture { get; }
    public ConfigurationChangePreflightService ConfigurationChangePreflight { get; }
    public ConfigurationChangePreviewServer ConfigurationChangePreviews { get; }
    public ConfigurationTestServer ConfigurationTests { get; }
    public ConfigurationDiffService ConfigurationDiffs { get; }
    public ConfigurationDriftService ConfigurationDrift { get; }
    public ConfigurationSnapshotService ConfigurationSnapshots { get; }
    public ConnectedSystemServer ConnectedSystems { get; }
    public ExampleDataServer ExampleData { get; }
    public DriftDetectionService DriftDetection { get; }
    public ExportEvaluationServer ExportEvaluation { get; }
    public ExportExecutionServer ExportExecution { get; }

    /// <summary>
    /// JIM's homegrown feature-flag mechanism (#1781), built on the Service Settings store.
    /// </summary>
    public FeatureFlagServer FeatureFlags { get; }
    public IdentityProviderTrustServer IdentityProviderTrust { get; }
    public InitialPasswordServer InitialPasswords { get; }

    /// <summary>
    /// Fan-out and the queue behind Password Synchronisation (#1119).
    /// </summary>
    public PasswordSynchronisationServer PasswordSynchronisation { get; }

    /// <summary>
    /// Delivers the Exchange queue (#2021): the background lane that has Exchange apply the recipient state an export left
    /// for an account.
    /// </summary>
    public ExchangeDeliveryServer ExchangeDelivery { get; }

    /// <summary>
    /// Generates initial passwords, and tells an administrator in advance what a configuration would produce.
    /// Exposed on the facade because the Synchronisation Rule editor assesses a configuration as it is typed,
    /// and the administrator's set-password dialog generates on demand.
    /// </summary>
    public IPasswordGeneratorService PasswordGenerator { get; }
    public ScopingEvaluationServer ScopingEvaluation { get; }
    public ScopeReconciliationServer ScopeReconciliation { get; }
    public FileSystemServer FileSystem { get; }
    public MetaverseServer Metaverse { get; }
    public ObjectMatchingServer ObjectMatching { get; }
    public SchedulerServer Scheduler { get; }
    public ScimServer Scim { get; }
    public SearchServer Search { get; }
    public SecurityServer Security { get; }
    public SecurityAuditServer SecurityAudit { get; }
    public SynchronisationStateServer SynchronisationState { get; }
    public ServiceSettingsServer ServiceSettings { get; }
    public SyncPreviewServer SyncPreview { get; }
    public SystemServer System { get; }
    public SystemHealthServer SystemHealth { get; }
    public TaskingServer Tasking { get; }

    /// <summary>
    /// The caller-agnostic unique value service (Unique Value Generation, #242, FR 21). Constructed over
    /// <see cref="SyncRepo"/>, the same repository the sync engine and Sync Preview use, so the sync engine,
    /// the worker's review-flag pickup, and any future caller share one instance and one set of gates.
    /// </summary>
    public UniqueValueGenerationServer UniqueValues { get; }

    /// <summary>
    /// The generated values held for an administrator's decision (Unique Value Generation, #242, release 4, Phase 9):
    /// the reads behind the Generated Values tab, its indicators and the Metaverse Object banner, and the audited
    /// "Allow the rename" and "Try again" actions, shared by the portal, the REST API and PowerShell.
    /// </summary>
    public GeneratedValueDecisionServer GeneratedValueDecisions { get; }

    /// <param name="previewAdapters">
    /// Overrides the configuration change preview adapter list below. Null in every host: the list is deliberately
    /// one readable, compile-time set rather than something that varies by process. It exists so a test can drive
    /// the preview framework through this facade with a test double, which is otherwise impossible without either
    /// reflection-based discovery or a real adapter.
    /// </param>
    /// <param name="connectorFactory">
    /// How Connectors are instantiated. Null takes the real one, which loads the Connector assembly named by the
    /// Connected System's Connector Definition. Supplied by tests that need to drive a server method which talks
    /// to a Connected System (setting a password, for example) without one in front of it.
    /// </param>
    public JimApplication(IRepository dataRepository, ISyncRepository? syncRepository = null,
        ConfigurationChangePreviewAdapterRegistry? previewAdapters = null, IConnectorFactory? connectorFactory = null)
    {
        Activities = new ActivityServer(this);
        Auth = new AuthServer(this);
        Certificates = new CertificateServer(this);
        IdentityProviderTrust = new IdentityProviderTrustServer(this);
        ChangeHistory = new ChangeHistoryServer(this);
        ConfigurationChangeCapture = new ConfigurationChangeCaptureService(this);
        ConfigurationChangePreflight = new ConfigurationChangePreflightService(this);

        // Preview adapters are listed here rather than discovered by reflection, so what can be previewed is one
        // readable list that cannot vary with assembly load order. A surface absent from it keeps its save-time
        // acknowledgement, which is the intended behaviour for a surface with no adapter and not a gap. Adapters
        // hold this facade and read through it at call time, so listing one before the servers it uses are
        // constructed is safe.
        ConfigurationChangePreviews = new ConfigurationChangePreviewServer(this,
            previewAdapters ?? new ConfigurationChangePreviewAdapterRegistry(
            [
                new MetaverseObjectTypeDeletionSettingsPreviewAdapter(this),
                new ConnectedSystemScopeSelectionPreviewAdapter(this, new SyncEngine()),
                new SyncRuleDestructiveTogglePreviewAdapter(this, new SyncEngine()),
                new SyncRuleScopingPreviewAdapter(this, new SyncEngine()),
                new SyncRuleAttributeFlowPreviewAdapter(this, new SyncEngine()),
                new ObjectMatchingPreviewAdapter(this),
                new SyncRuleBehaviourTogglePreviewAdapter(this, new SyncEngine()),
                new ConnectedSystemSchemaPreviewAdapter(this, new SyncEngine()),
                new ConnectedSystemDeletionPreviewAdapter(this),
                new SyncRuleDeletionPreviewAdapter(this),
                new ConnectedSystemFullSynchronisationPreviewAdapter(this)
            ]));
        ConfigurationDiffs = new ConfigurationDiffService();
        ConfigurationDrift = new ConfigurationDriftService(this);
        ConfigurationSnapshots = new ConfigurationSnapshotService(this);
        ConnectedSystems = new ConnectedSystemServer(this, connectorFactory);
        Scim = new ScimServer(this);
        ExampleData = new ExampleDataServer(this);
        DriftDetection = new DriftDetectionService(this);
        SyncRepo = syncRepository!; // All DI registrations pass PostgresData.SyncRepository explicitly.
                                     // Bootstrap calls (SSO init, auth) don't use SyncRepo.
        ExportEvaluation = new ExportEvaluationServer(this, SyncRepo);
        ExportExecution = new ExportExecutionServer(this, SyncRepo);
        SyncPreview = new SyncPreviewServer(this, SyncRepo);
        UniqueValues = new UniqueValueGenerationServer(SyncRepo);
        GeneratedValueDecisions = new GeneratedValueDecisionServer(this);
        PasswordGenerator = new PasswordGeneratorService();
        // Credential protection is reached through a delegate because the hosts assign CredentialProtection after
        // constructing this facade, so a value read here would always be the null that precedes it. The fallback
        // is the same one ExportExecutionServer uses, and reads the same shared key directory, so a caller that
        // never had one set still decrypts what the portal encrypted.
        InitialPasswords = new InitialPasswordServer(SyncRepo, PasswordGenerator,
            () => CredentialProtection ?? new CredentialProtectionService(DataProtectionHelper.CreateProvider()));

        // Password protection resolves the same way and for the same reason as credential protection above: the
        // hosts assign CredentialProtection after this constructor runs, and the concrete service implements
        // both interfaces. The Activity callbacks are passed rather than the facade so the server can be
        // constructed with test doubles for what it actually uses.
        PasswordSynchronisation = new PasswordSynchronisationServer(
            SyncRepo,
            // Null-forgiving because the compiler analyses this lambda as though it ran here, inside the
            // constructor, where Repository is not yet definitely assigned. It never does: the delegate exists
            // precisely so the repository is resolved when a password change is queued.
            () => Repository!.ConnectedSystems,
            () => Repository!.Activity,
            () => (CredentialProtection as IPasswordProtectionService)
                  ?? new CredentialProtectionService(DataProtectionHelper.CreateProvider()),
            // Connector resolution goes through the Connected System server so a Connector reached this way is
            // configured exactly as one reached any other way: same factory, same credential protection, same
            // certificate validation.
            connectedSystem => ConnectedSystems.CreateConnector(connectedSystem),
            // Exactly one initiator is set; the Activity server has an overload per principal kind and refuses
            // an Activity attributed to neither.
            (activity, initiatedBy, initiatedByApiKey) => initiatedByApiKey != null
                ? Activities.CreateActivityAsync(activity, initiatedByApiKey)
                : Activities.CreateActivityAsync(activity, initiatedBy),
            // Delivery outcomes are recorded by an unattended worker pass, so they are attributed to JIM itself.
            activity => Activities.CreateSystemActivityAsync(activity),
            activity => Activities.CompleteActivityAsync(activity),
            (activity, errorMessage) => Activities.CompleteActivityWithErrorAsync(activity, errorMessage),
            activity => Activities.CompleteActivityWithWarningAsync(activity),
            // Resolves a Provisioned row's first password (#1697): the same generator instance and the
            // same credential protection fallback InitialPasswordServer above is built with.
            PasswordGenerator,
            () => CredentialProtection ?? new CredentialProtectionService(DataProtectionHelper.CreateProvider()));
        ExchangeDelivery = new ExchangeDeliveryServer(
            SyncRepo,
            // Resolved when a lane runs, for the reason PasswordSynchronisation's is: Repository is not yet assigned here.
            () => Repository!.ConnectedSystems,
            () => Repository!.Activity,
            connectedSystem => ConnectedSystems.CreateConnector(connectedSystem),
            // An administrator's retry is attributed to them, as PasswordSynchronisation's queue actions are.
            (activity, initiatedBy, initiatedByApiKey) => initiatedByApiKey != null
                ? Activities.CreateActivityAsync(activity, initiatedByApiKey)
                : Activities.CreateActivityAsync(activity, initiatedBy),
            // Delivery outcomes are recorded by an unattended worker pass, so they are attributed to JIM itself.
            activity => Activities.CreateSystemActivityAsync(activity),
            activity => Activities.CompleteActivityAsync(activity),
            (activity, errorMessage) => Activities.CompleteActivityWithErrorAsync(activity, errorMessage));
        ScopingEvaluation = new ScopingEvaluationServer();
        ScopeReconciliation = new ScopeReconciliationServer(this);
        FileSystem = new FileSystemServer(this);
        Metaverse = new MetaverseServer(this);
        ObjectMatching = new ObjectMatchingServer(this);
        ConfigurationTests = new ConfigurationTestServer(this);
        Repository = dataRepository;
        Scheduler = new SchedulerServer(this);
        Search = new SearchServer(this);
        Security = new SecurityServer(this);
        SecurityAudit = new SecurityAuditServer(this);
        SynchronisationState = new SynchronisationStateServer(this);
        Seeding = new SeedingServer(this);
        ServiceSettings = new ServiceSettingsServer(this);
        FeatureFlags = new FeatureFlagServer(this);
        System = new SystemServer(this);
        SystemHealth = new SystemHealthServer(this);
        Tasking = new TaskingServer(this);
        Log.Verbose("The JIM Application has started.");
    }

    /// <summary>
    /// How long a service waits at start-up for the database server before giving up: long enough for a bundled
    /// PostgreSQL to initialise a new data directory, or for a routine restart of an external server.
    /// </summary>
    public static readonly TimeSpan DefaultDatabaseWaitBudget = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Holds the caller until the database server accepts a connection, retrying with an increasing delay and
    /// logging each attempt. Every service calls this before its first database work, so none of them relies on
    /// PostgreSQL having been started first. Throws <see cref="Models.Exceptions.DatabaseUnavailableException"/>
    /// when <paramref name="budget"/> is spent, and lets a failure that waiting cannot fix (such as rejected
    /// credentials) through at once. See <see cref="DatabaseStartupWait"/>.
    /// </summary>
    /// <param name="budget">How long to keep trying; <see cref="DefaultDatabaseWaitBudget"/> unless a host has reason to differ.</param>
    /// <param name="whileWaiting">Called before each pause between attempts, so a host can keep its container
    /// health heartbeat fresh while it waits; null for none.</param>
    /// <param name="cancellationToken">Stops the wait when the service is shutting down.</param>
    public Task WaitForDatabaseAsync(TimeSpan budget, Func<CancellationToken, Task>? whileWaiting, CancellationToken cancellationToken) =>
        new DatabaseStartupWait(Repository).WaitAsync(budget, whileWaiting, cancellationToken);

    /// <summary>
    /// Whether the database server accepts a connection right now, checked once, without waiting or logging. For a
    /// secondary loop in a process whose main loop runs <see cref="WaitForDatabaseAsync"/> and reports the wait:
    /// checking this first keeps the data layer from logging an error for every call made while the server is down.
    /// </summary>
    public async Task<bool> IsDatabaseReachableAsync(CancellationToken cancellationToken) =>
        (await Repository.TryConnectAsync(cancellationToken)).IsConnected;

    /// <summary>
    /// Ensures that JIM is fully deployed and seeded, i.e. database migrations have been performed
    /// and data needed to run the service has been created.
    /// Only the primary JIM application instance should run this task on startup. Secondary app instances
    /// must not run it, or conflicts are likely to occur.
    /// </summary>
    public async Task InitialiseDatabaseAsync()
    {
        await Repository.InitialiseDatabaseAsync();
        // Encrypts any Connected System credential stored in clear (#2680) before anything can read one: credential
        // decryption refuses an unencrypted value, so this has to run ahead of every Connector that might.
        await ConnectedSystems.ProtectStoredCredentialsAsync();
        // Gives certificates added before JIM recorded SHA-256 fingerprints (#3289) theirs, so every certificate in
        // the store can be checked against the fingerprint its certificate authority publishes.
        await Certificates.RecordMissingFingerprintsAsync();
        // Converges the database towards the built-in configuration this release ships, creating whatever is
        // absent and leaving everything else alone. Runs on every start, not just the first, so a built-in
        // introduced in a later release reaches deployments that already exist. The pass ordering, and the
        // Activity boundary that groups what it creates, belong to the pipeline rather than to this caller
        // (SystemServer.ResetSystemAsync runs the same one).
        await Seeding.ApplyBuiltInConfigurationAsync();
        await Repository.InitialisationCompleteAsync();
    }

    /// <summary>
    /// Copies SSO information provided by Docker configuration to the database so the user can view it in the interface.
    /// </summary>
    public async Task InitialiseSsoAsync(
        string ssoAuthority,
        string ssoClientId,
        string uniqueIdentifierClaimType,
        string uniqueIdentifierMetaverseAttributeName)
    {
        Log.Debug($"InitialiseSSOAsync: uniqueIdentifierClaimType: {uniqueIdentifierClaimType}");

        var uniqueIdentifierMetaverseAttribute = await Repository.Metaverse.GetMetaverseAttributeAsync(uniqueIdentifierMetaverseAttributeName) ??
                                                 throw new Exception("Unsupported SSO unique identifier Metaverse Attribute Name. Please specify one that exists.");

        // Refuse to start with an identifier sign-in could never match, naming the setting to change (#2438).
        var identifierProblem = AuthServer.DescribeSsoIdentifierProblem(uniqueIdentifierMetaverseAttribute,
            Environment.GetEnvironmentVariable(Constants.Config.SsoInitialAdmin));
        if (identifierProblem != null)
            throw new InvalidOperationException(identifierProblem);

        var serviceSettings = await ServiceSettings.GetServiceSettingsAsync() ??
                              throw new Exception("ServiceSettings do not exist. Application is not properly initialised. Are you sure the application is ready?");

        // SSO AUTHENTICATION PROPERTIES
        // The variables that enable authentication via SSO with our Identity Provider are mastered in the docker-compose configuration file.
        // We want to mirror these into the database via the ServiceSettings object to make life easy for administrators, so they don't have to access the hosting environment
        // to check the values and can do so through JIM Web.
        // We will need to update the database if the configuration file values change.
        if (string.IsNullOrEmpty(serviceSettings.SSOAuthority) || serviceSettings.SSOAuthority != ssoAuthority)
        {
            serviceSettings.SSOAuthority = ssoAuthority;
            await ServiceSettings.UpdateServiceSettingsAsync(serviceSettings);
            Log.Information($"InitialiseSSOAsync: Updated ServiceSettings.SSOAuthority to: {ssoAuthority}");
        }

        if (string.IsNullOrEmpty(serviceSettings.SSOClientId) || serviceSettings.SSOClientId != ssoClientId)
        {
            serviceSettings.SSOClientId = ssoClientId;
            await ServiceSettings.UpdateServiceSettingsAsync(serviceSettings);
            Log.Information($"InitialiseSSOAsync: Updated ServiceSettings.SSOClientId to: {ssoClientId}");
        }

        // The client secret is deliberately not mirrored here: it is held encrypted as the SSO.Secret service setting
        // (seeded by SeedingServer), and a copy on this row was stored in clear (#2684).

        // INBOUND CLAIM MAPPING:
        // We want to make it easy for IDP and JIM admin teams to enable SSO. We don't want them to have to add JIM-specific claims to the OIDC ID token if possible.
        // We want to allow an IDP admin team to set up the client for JIM using their standard integration approach, where possible.
        // This will provide the slickest integration experience.
        if (string.IsNullOrEmpty(serviceSettings.SSOUniqueIdentifierClaimType) || serviceSettings.SSOUniqueIdentifierClaimType != uniqueIdentifierClaimType)
        {
            serviceSettings.SSOUniqueIdentifierClaimType = uniqueIdentifierClaimType;
            Log.Information($"InitialiseSSOAsync: Updating ServiceSettings.SSOUniqueIdentifierClaimType to: {uniqueIdentifierClaimType}");
            await ServiceSettings.UpdateServiceSettingsAsync(serviceSettings);
        }

        if (serviceSettings.SSOUniqueIdentifierMetaverseAttribute == null || serviceSettings.SSOUniqueIdentifierMetaverseAttribute.Id != uniqueIdentifierMetaverseAttribute.Id)
        {
            serviceSettings.SSOUniqueIdentifierMetaverseAttribute = uniqueIdentifierMetaverseAttribute;
            Log.Information($"InitialiseSSOAsync: Updating ServiceSettings.SSOUniqueIdentifierMetaverseAttribute to: {uniqueIdentifierMetaverseAttribute.Name}");
            await ServiceSettings.UpdateServiceSettingsAsync(serviceSettings);
        }
    }

    /// <summary>
    /// Indicates to secondary JimApplication clients (i.e. not the master) if the application is ready to be used.
    /// Do not progress with client initialisation if JimApplication is not ready.
    /// </summary>
    public async Task<bool> IsApplicationReadyAsync()
    {
        Log.Verbose("JIM.Application: IsApplicationReadyAsync()");

        if (await Repository.HasPendingMigrationsAsync())
        {
            Log.Information("JIM.Application: Database has pending migrations. Not ready.");
            return false;
        }

        var serviceSettings = await ServiceSettings.GetServiceSettingsAsync();
        return serviceSettings is { IsServiceInMaintenanceMode: false };
    }

    #region IDisposable

    private bool _disposed;

    // The DI scope this instance was resolved from, when JimApplicationFactory created it. Disposing the instance
    // disposes the scope, which is what releases the container's own reference to it (see JimApplicationFactory).
    private IDisposable? _ownedScope;

    /// <summary>
    /// Hands this instance the DI scope it was resolved from, to be disposed along with it.
    /// </summary>
    internal void OwnScope(IDisposable scope) => _ownedScope = scope;

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
            return;

        // Set before disposing anything: disposing the owned scope disposes the transients it tracked, this
        // instance among them, and that re-entrant call must return here rather than dispose everything twice.
        _disposed = true;

        if (disposing)
        {
            // Dispose the repository to release database connections
            Repository.Dispose();
            _ownedScope?.Dispose();
        }
    }

    #endregion
}