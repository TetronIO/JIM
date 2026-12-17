// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Data.Repositories;
using JIM.Models.Operations;
namespace JIM.Data;

public interface IRepository : IDisposable
{
    public IActivityRepository Activity { get; }
    public IApiKeyRepository ApiKeys { get; }
    public IChangeHistoryRepository ChangeHistory { get; }
    public IConfigurationChangePreviewRepository ConfigurationChangePreviews { get; }
    public IConfigurationTestRepository ConfigurationTests { get; }
    public IConnectedSystemRepository ConnectedSystems { get; }
    public IExampleDataRepository ExampleData { get; }
    public IMetaverseRepository Metaverse { get; }
    public ISchedulingRepository Scheduling { get; }
    public IScimStoreRepository ScimStore { get; }
    public ISearchRepository Search { get; }
    public ISecurityRepository Security { get; }
    public ISeedingRepository Seeding { get; }
    public IServiceSettingsRepository ServiceSettings { get; }
    public ISystemRepository System { get; }
    public ITaskingRepository Tasking { get; }
    public ITrustedCertificateRepository TrustedCertificates { get; }

    /// <summary>
    /// The synchronisation engine's raw-SQL hot-path repository, sharing this repository's database session.
    /// Exists so sync processing can obtain it without casting to a concrete provider type; see the guidance on
    /// <see cref="JIM.Data.Repositories.ISyncRepository"/> and the worker hot-path rules for when it may be used.
    /// </summary>
    public ISyncRepository Sync { get; }

    /// <summary>
    /// Makes one attempt to reach the database server with the configured connection settings. A server that is
    /// down, starting up or not yet resolvable is a failed result, to be retried; a failure retrying cannot fix
    /// (rejected credentials, a refused TLS handshake) is thrown. A server that accepts the credentials but has no
    /// JIM database yet counts as connected: JIM.Worker's migration creates the database, and the other services
    /// wait for that migration anyway.
    /// </summary>
    public Task<DatabaseConnectionResult> TryConnectAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reads the certificate the database server presents, with a TLS handshake on a connection of its own that sends no
    /// credentials. Reports that the connection does not use TLS when JIM_DB_SSL_MODE turns it off (Disable, Allow) or
    /// the server does not offer it, and why when the server cannot be reached. Never throws for those.
    /// </summary>
    public Task<DatabaseServerCertificateReading> ReadDatabaseServerCertificateAsync(CancellationToken cancellationToken);

    public Task InitialiseDatabaseAsync();
    public Task InitialisationCompleteAsync();

    /// <summary>
    /// Checks whether there are any EF Core migrations that have not yet been applied to the database.
    /// Used by secondary application instances (e.g. JIM.Web) to block startup until the primary
    /// instance (JIM.Worker) has applied all migrations.
    /// </summary>
    public Task<bool> HasPendingMigrationsAsync();

    /// <summary>
    /// Clears all tracked entities from the change tracker.
    /// Use after long-running operations where accumulated tracked entities cause performance degradation.
    /// All tracked entities will become detached — any subsequent updates must re-attach them.
    /// </summary>
    public void ClearChangeTracker();

    /// <summary>
    /// Controls whether SaveChangesAsync automatically calls DetectChanges before saving.
    /// When disabled, the change tracker will NOT scan navigation properties to discover new/modified
    /// entities — only explicitly tracked entities (via Entry().State or Add/Update) will be saved.
    ///
    /// Use this when manually managing entity states with Entry().State to prevent DetectChanges from
    /// traversing navigation properties and discovering conflicting entity instances (e.g. shared
    /// MetaverseAttribute/MetaverseObjectType entities after ClearChangeTracker).
    ///
    /// IMPORTANT: Always restore to true after use, ideally in a try/finally block.
    /// </summary>
    public void SetAutoDetectChangesEnabled(bool enabled);
}