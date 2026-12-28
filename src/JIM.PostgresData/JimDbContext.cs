// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Data;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.ExampleData;
using JIM.Models.Logic;
using JIM.Models.Operations;
using JIM.Models.Preview;
using JIM.Models.Scheduling;
using JIM.Models.Scim;
using JIM.Models.Search;
using JIM.Models.Security;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using JIM.Models.Transactional;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
namespace JIM.PostgresData;

public class JimDbContext : DbContext
{
    public virtual DbSet<Activity> Activities { get; set; } = null!;
    public virtual DbSet<ActivityRunProfileExecutionItem> ActivityRunProfileExecutionItems { get; set; } = null!;
    public virtual DbSet<ActivityRunProfileExecutionItemSyncOutcome> ActivityRunProfileExecutionItemSyncOutcomes { get; set; } = null!;
    public virtual DbSet<CausalEdge> CausalEdges { get; set; } = null!;
    public virtual DbSet<ActivityRunProfileExecutionItemMatchCandidate> ActivityRunProfileExecutionItemMatchCandidates { get; set; } = null!;
    public virtual DbSet<ActivityStatCounter> ActivityStatCounters { get; set; } = null!;
    public virtual DbSet<ActivityPhase> ActivityPhases { get; set; } = null!;
    public virtual DbSet<ClearConnectedSystemObjectsWorkerTask> ClearConnectedSystemObjectsTasks { get; set; } = null!;
    public virtual DbSet<ConnectedSystem> ConnectedSystems { get; set; } = null!;
    public virtual DbSet<ConnectedSystemContainer> ConnectedSystemContainers { get; set; } = null!;
    public virtual DbSet<ConnectedSystemObject> ConnectedSystemObjects { get; set; } = null!;
    public virtual DbSet<ConnectedSystemObjectAttributeValue> ConnectedSystemObjectAttributeValues { get; set; } = null!;
    public virtual DbSet<ConnectedSystemObjectChange> ConnectedSystemObjectChanges { get; set; } = null!;
    public virtual DbSet<ConnectedSystemObjectChangeAttribute> ConnectedSystemObjectChangeAttributes { get; set; } = null!;
    public virtual DbSet<ConnectedSystemObjectChangeAttributeValue> ConnectedSystemObjectChangeAttributeValues { get; set; } = null!;
    public virtual DbSet<ConnectedSystemObjectType> ConnectedSystemObjectTypes { get; set; } = null!;
    public virtual DbSet<ConnectedSystemObjectTypeAttribute> ConnectedSystemAttributes { get; set; } = null!;
    public virtual DbSet<ConnectedSystemObjectTypeTag> ConnectedSystemObjectTypeTags { get; set; } = null!;
    public virtual DbSet<ConnectedSystemObjectTypeExtension> ConnectedSystemObjectTypeExtensions { get; set; } = null!;
    public virtual DbSet<AuxiliaryClassDiscoveryRun> AuxiliaryClassDiscoveryRuns { get; set; } = null!;
    public virtual DbSet<AuxiliaryClassDiscoveryResult> AuxiliaryClassDiscoveryResults { get; set; } = null!;
    public virtual DbSet<ConnectedSystemPartition> ConnectedSystemPartitions { get; set; } = null!;
    public virtual DbSet<ConnectedSystemPartitionWatermark> ConnectedSystemPartitionWatermarks { get; set; } = null!;
    public virtual DbSet<ConnectedSystemPasswordPolicy> ConnectedSystemPasswordPolicies { get; set; } = null!;
    public virtual DbSet<ConnectedSystemPasswordSynchronisation> ConnectedSystemPasswordSynchronisations { get; set; } = null!;
    public virtual DbSet<ConfigurationChangeSynchronisation> ConfigurationChangeSynchronisations { get; set; } = null!;
    public virtual DbSet<ConnectedSystemRunProfile> ConnectedSystemRunProfiles { get; set; } = null!;
    public virtual DbSet<ConnectedSystemSettingValue> ConnectedSystemSettingValues { get; set; } = null!;
    public virtual DbSet<ConnectorSpaceClearJoinRecord> ConnectorSpaceClearJoinRecords { get; set; } = null!;
    public virtual DbSet<ConnectorContainer> ConnectorContainers { get; set; } = null!;
    public virtual DbSet<ConnectorDefinition> ConnectorDefinitions { get; set; } = null!;
    public virtual DbSet<ConnectorDefinitionFile> ConnectorDefinitionFiles { get; set; } = null!;
    public virtual DbSet<ConnectorDefinitionSetting> ConnectorDefinitionSettings { get; set; } = null!;
    public virtual DbSet<ConnectorPartition> ConnectorPartitions { get; set; } = null!;
    public virtual DbSet<ConfigurationChangePreview> ConfigurationChangePreviews { get; set; } = null!;
    public virtual DbSet<ConfigurationChangePreviewDeltaMatchCandidate> ConfigurationChangePreviewDeltaMatchCandidates { get; set; } = null!;
    public virtual DbSet<ConfigurationChangePreviewGroup> ConfigurationChangePreviewGroups { get; set; } = null!;
    public virtual DbSet<ConfigurationChangePreviewDelta> ConfigurationChangePreviewDeltas { get; set; } = null!;
    public virtual DbSet<ExampleDataObjectType> ExampleDataObjectTypes { get; set; } = null!;
    public virtual DbSet<ExampleDataTemplate> ExampleDataTemplates { get; set; } = null!;
    public virtual DbSet<ExampleDataTemplateAttribute> ExampleDataTemplateAttributes { get; set; } = null!;
    public virtual DbSet<ExampleDataTemplateAttributeDependency> ExampleDataTemplateAttributeDependencies { get; set; } = null!;
    public virtual DbSet<ExampleDataTemplateAttributeWeightedValue> ExampleDataTemplateAttributeWeightedValues { get; set; } = null!;
    public virtual DbSet<ExampleDataTemplateWorkerTask> ExampleDataTemplateWorkerTasks { get; set; } = null!;
    public virtual DbSet<DeleteConnectedSystemWorkerTask> DeleteConnectedSystemWorkerTasks { get; set; } = null!;
    public virtual DbSet<ExampleDataSet> ExampleDataSets { get; set; } = null!;
    public virtual DbSet<ExampleDataSetInstance> ExampleDataSetInstances { get; set; } = null!;
    public virtual DbSet<ExampleDataSetValue> ExampleDataSetValues { get; set; } = null!;
    public virtual DbSet<MetaverseAttribute> MetaverseAttributes { get; set; } = null!;
    public virtual DbSet<MetaverseAttributeStandardMapping> MetaverseAttributeStandardMappings { get; set; } = null!;
    public virtual DbSet<MetaverseObject> MetaverseObjects { get; set; } = null!;
    public virtual DbSet<MetaverseObjectAttributeValue> MetaverseObjectAttributeValues { get; set; } = null!;
    public virtual DbSet<MetaverseObjectChange> MetaverseObjectChanges { get; set; } = null!;
    public virtual DbSet<MetaverseObjectChangeAttribute> MetaverseObjectChangeAttributes { get; set; } = null!;
    public virtual DbSet<MetaverseObjectChangeAttributeValue> MetaverseObjectChangeAttributeValues { get; set; } = null!;
    public virtual DbSet<MetaverseObjectType> MetaverseObjectTypes { get; set; } = null!;
    public virtual DbSet<DeferredReference> DeferredReferences { get; set; } = null!;
    public virtual DbSet<PendingExport> PendingExports { get; set; } = null!;
    public virtual DbSet<PendingPasswordChange> PendingPasswordChanges { get; set; } = null!;
    public virtual DbSet<PendingExchangeChange> PendingExchangeChanges { get; set; } = null!;
    public virtual DbSet<PendingExportAttributeValueChange> PendingExportAttributeValueChanges { get; set; } = null!;
    public virtual DbSet<PredefinedSearch> PredefinedSearches { get; set; } = null!;
    public virtual DbSet<PredefinedSearchAttribute> PredefinedSearchAttributes {  get; set; } = null!;
    public virtual DbSet<PredefinedSearchCriteria> PredefinedSearchCriteria { get; set; } = null!;
    public virtual DbSet<PredefinedSearchCriteriaGroup> PredefinedSearchCriteriaGroups { get; set; } = null!;
    public virtual DbSet<Role> Roles { get; set; } = null!;
    public virtual DbSet<Schedule> Schedules { get; set; } = null!;
    public virtual DbSet<ScheduleStep> ScheduleSteps { get; set; } = null!;
    public virtual DbSet<ScheduleExecution> ScheduleExecutions { get; set; } = null!;
    public virtual DbSet<ApiKey> ApiKeys { get; set; } = null!;
    public virtual DbSet<ServiceSettings> ServiceSettings { get; set; } = null!;
    public virtual DbSet<ServiceSetting> ServiceSettingItems { get; set; } = null!;
    public virtual DbSet<ServiceHeartbeat> ServiceHeartbeats { get; set; } = null!;
    public virtual DbSet<SynchronisationPause> SynchronisationPauses { get; set; } = null!;
    public virtual DbSet<ScimStoreResource> ScimStoreResources { get; set; } = null!;
    public virtual DbSet<ScimStoreResourceType> ScimStoreResourceTypes { get; set; } = null!;
    public virtual DbSet<ScimStoreSchema> ScimStoreSchemas { get; set; } = null!;
    public virtual DbSet<ScimStoreUniqueValue> ScimStoreUniqueValues { get; set; } = null!;
    public virtual DbSet<ScimStoreReference> ScimStoreReferences { get; set; } = null!;
    public virtual DbSet<ScimStoreState> ScimStoreStates { get; set; } = null!;
    public virtual DbSet<ScimStoreJournalEntry> ScimStoreJournalEntries { get; set; } = null!;
    public virtual DbSet<ObjectMatchingRule> ObjectMatchingRules { get; set; } = null!;
    public virtual DbSet<ObjectMatchingRuleSource> ObjectMatchingRuleSources { get; set; } = null!;
    public virtual DbSet<SyncRule> SyncRules { get; set; } = null!;
    public virtual DbSet<SyncRuleInitialPassword> SyncRuleInitialPasswords { get; set; } = null!;
    public virtual DbSet<SyncRuleMapping> SyncRuleMappings { get; set; } = null!;
    public virtual DbSet<SyncRuleMappingSource> SyncRuleMappingSources { get; set; } = null!;
    public virtual DbSet<SyncRuleMappingGeneration> SyncRuleMappingGenerations { get; set; } = null!;
    public virtual DbSet<SyncRuleMappingGenerationExclusion> SyncRuleMappingGenerationExclusions { get; set; } = null!;
    public virtual DbSet<GeneratedValueSequence> GeneratedValueSequences { get; set; } = null!;
    public virtual DbSet<ConfigurationTestCase> ConfigurationTestCases { get; set; } = null!;
    public virtual DbSet<GeneratedValueAssignment> GeneratedValueAssignments { get; set; } = null!;
    public virtual DbSet<ExportRuleCoverage> ExportRuleCoverages { get; set; } = null!;
    public virtual DbSet<RetiredGeneratedValue> RetiredGeneratedValues { get; set; } = null!;
    public virtual DbSet<GeneratedValueRevisionPending> GeneratedValueRevisionsPending { get; set; } = null!;
    public virtual DbSet<UnpublishedMetaverseObject> UnpublishedMetaverseObjects { get; set; } = null!;
    public virtual DbSet<SyncRuleScopingCriteria> SyncRuleScopingCriteria { get; set; } = null!;
    public virtual DbSet<SyncRuleScopingCriteriaGroup> SyncRuleScopingCriteriaGroups { get; set; } = null!;
    public virtual DbSet<DeleteSyncRuleWorkerTask> DeleteSyncRuleWorkerTasks { get; set; } = null!;
    public virtual DbSet<RecallExportMappingValuesWorkerTask> RecallExportMappingValuesWorkerTasks { get; set; } = null!;
    public virtual DbSet<SchemaRefreshRemovalWorkerTask> SchemaRefreshRemovalWorkerTasks { get; set; } = null!;
    public virtual DbSet<SynchronisationWorkerTask> SynchronisationWorkerTasks { get; set; } = null!;
    public virtual DbSet<TemporalScopeReconciliationWorkerTask> TemporalScopeReconciliationWorkerTasks { get; set; } = null!;
    public virtual DbSet<HistoryRetentionCleanupWorkerTask> HistoryRetentionCleanupWorkerTasks { get; set; } = null!;
    public virtual DbSet<TrustedCertificate> TrustedCertificates { get; set; } = null!;
    public virtual DbSet<ConfigurationChangePreviewWorkerTask> ConfigurationChangePreviewWorkerTasks { get; set; } = null!;
    public virtual DbSet<AuxiliaryClassDiscoveryWorkerTask> AuxiliaryClassDiscoveryWorkerTasks { get; set; } = null!;
    public virtual DbSet<WorkerTask> WorkerTasks { get; set; } = null!;

    // Connection pooling constants
    private const int MinimumPoolSize = 5;
    private const int MaximumPoolSize = 30;
    private const int ConnectionIdleLifetimeSeconds = 300;
    private const int ConnectionPruningIntervalSeconds = 30;

    private readonly string? _connectionString;

    /// <summary>
    /// Builds a standardised Npgsql connection string from environment variables.
    /// All JIM services should use this method to ensure uniform pool and timeout settings.
    /// </summary>
    /// <param name="commandTimeoutSeconds">Optional command timeout override (e.g. for bulk operations in the Worker).</param>
    public static string BuildConnectionString(int? commandTimeoutSeconds = null)
    {
        var dbHostName = Environment.GetEnvironmentVariable(Constants.Config.DatabaseHostname);
        var dbName = Environment.GetEnvironmentVariable(Constants.Config.DatabaseName);
        var dbUsername = Environment.GetEnvironmentVariable(Constants.Config.DatabaseUsername);
        var dbPassword = Environment.GetEnvironmentVariable(Constants.Config.DatabasePassword);
        var dbLogSensitiveInfo = Environment.GetEnvironmentVariable(Constants.Config.DatabaseLogSensitiveInformation);

        if (string.IsNullOrEmpty(dbHostName))
            throw new Exception($"{Constants.Config.DatabaseHostname} environment variable missing");
        if (string.IsNullOrEmpty(dbName))
            throw new Exception($"{Constants.Config.DatabaseName} environment variable missing");
        if (string.IsNullOrEmpty(dbUsername))
            throw new Exception($"{Constants.Config.DatabaseUsername} environment variable missing");
        if (string.IsNullOrEmpty(dbPassword))
            throw new Exception($"{Constants.Config.DatabasePassword} environment variable missing");

        // Connection pooling settings for optimal performance
        // - Minimum Pool Size: Keep connections warm to reduce latency for common operations
        // - Maximum Pool Size: Limit per-process connections (3 services × 30 = 90, leaving headroom within PostgreSQL's max_connections=200)
        // - Connection Idle Lifetime: Recycle idle connections after 5 minutes
        // - Connection Pruning Interval: Check for idle connections every 30 seconds
        var connectionString = $"Host={dbHostName};Database={dbName};Username={dbUsername};Password={dbPassword}" +
                               $";Minimum Pool Size={MinimumPoolSize};Maximum Pool Size={MaximumPoolSize}" +
                               $";Connection Idle Lifetime={ConnectionIdleLifetimeSeconds};Connection Pruning Interval={ConnectionPruningIntervalSeconds}";

        if (commandTimeoutSeconds.HasValue)
            connectionString += $";Command Timeout={commandTimeoutSeconds.Value}";

        _ = bool.TryParse(dbLogSensitiveInfo, out var logSensitiveInfo);
        if (logSensitiveInfo)
            connectionString += ";Include Error Detail=True";

        return ApplyTransportSecurity(connectionString);
    }

    /// <summary>
    /// Builds a connection string for a dedicated notification-listener connection (PostgreSQL LISTEN;
    /// issue #307). LISTEN requires a long-lived connection outside the pool, so pooling is disabled and
    /// TCP keepalives are enabled to detect dead connections promptly. At most one such connection exists
    /// per service, so this does not pressure the PostgreSQL connection limit.
    /// </summary>
    public static string BuildListenerConnectionString()
    {
        var dbHostName = Environment.GetEnvironmentVariable(Constants.Config.DatabaseHostname);
        var dbName = Environment.GetEnvironmentVariable(Constants.Config.DatabaseName);
        var dbUsername = Environment.GetEnvironmentVariable(Constants.Config.DatabaseUsername);
        var dbPassword = Environment.GetEnvironmentVariable(Constants.Config.DatabasePassword);

        if (string.IsNullOrEmpty(dbHostName))
            throw new Exception($"{Constants.Config.DatabaseHostname} environment variable missing");
        if (string.IsNullOrEmpty(dbName))
            throw new Exception($"{Constants.Config.DatabaseName} environment variable missing");
        if (string.IsNullOrEmpty(dbUsername))
            throw new Exception($"{Constants.Config.DatabaseUsername} environment variable missing");
        if (string.IsNullOrEmpty(dbPassword))
            throw new Exception($"{Constants.Config.DatabasePassword} environment variable missing");

        return ApplyTransportSecurity($"Host={dbHostName};Database={dbName};Username={dbUsername};Password={dbPassword}" +
               ";Pooling=false;Keepalive=30");
    }

    /// <summary>
    /// Applies JIM_DB_SSL_MODE and JIM_DB_SSL_ROOT_CERT (#3240) to a connection string. An invalid combination throws,
    /// which stops the service at startup, where every service first builds its connection string. Each service logs
    /// the outcome once its logging is configured (<see cref="DatabaseTransportSecurity.LogConfiguration"/>).
    /// </summary>
    private static string ApplyTransportSecurity(string connectionString) =>
        DatabaseTransportSecurity.AppendTo(connectionString, DatabaseTransportSecurity.FromEnvironment());

    // Parameterless constructor for migrations and manual instantiation
    public JimDbContext()
    {
        _connectionString = BuildConnectionString();
        WriteHistoryAttributeIdsOnInsert();
    }

    // Constructor for dependency injection with DbContextOptions
    public JimDbContext(DbContextOptions<JimDbContext> options) : base(options)
    {
        // When using DI, options are already configured, so we don't need to build connection string
        WriteHistoryAttributeIdsOnInsert();
    }

    /// <summary>
    /// A change record's attribute row names its attribute by a plain id, and its <c>Attribute</c> is an unmapped working
    /// reference (#2931), so EF Core writes only the id. The writers set it, but a row added through a graph EF walks (a
    /// change carried on an execution item, a change saved with its object) would otherwise be inserted without one, and
    /// nothing in the database would object. Any such row inserted with no id takes its working reference's.
    /// </summary>
    private void WriteHistoryAttributeIdsOnInsert()
    {
        // A mocked context (a test's proxy of this class) has no change tracker while it is being constructed.
        var changeTracker = ChangeTracker;
        if (changeTracker == null)
            return;

        // Return before reading e.Entry (a new EntityEntry on every read) for the entities that cannot be an insert: the
        // Worker's tracking context materialises hundreds of thousands per page.
        changeTracker.Tracked += (_, e) =>
        {
            if (!e.FromQuery)
                WriteHistoryAttributeId(e.Entry);
        };
        changeTracker.StateChanged += (_, e) =>
        {
            if (e.NewState == EntityState.Added)
                WriteHistoryAttributeId(e.Entry);
        };
    }

    private static void WriteHistoryAttributeId(EntityEntry entry)
    {
        if (entry.State != EntityState.Added)
            return;

        var (attributeId, attributeName) = entry.Entity switch
        {
            ConnectedSystemObjectChangeAttribute { AttributeId: null or <= 0 } attributeChange => (attributeChange.AttributeIdForWrite(), attributeChange.AttributeName),
            MetaverseObjectChangeAttribute { AttributeId: null or <= 0 } attributeChange => (attributeChange.AttributeIdForWrite(), attributeChange.AttributeName),
            _ => (0, null)
        };
        if (attributeId == 0)
            return;

        // No relationship remains to fix the id up at save, so a row naming an attribute that is not yet saved (or none
        // at all) would be written with no id and lose its link to the attribute for good. Refuse it here instead.
        if (attributeId == null)
            throw new InvalidOperationException(
                $"A change history row for attribute '{attributeName}' names no saved attribute. Save the attribute before " +
                "writing history that names it, and set the row's AttributeId or its Attribute.");

        entry.Property(nameof(MetaverseObjectChangeAttribute.AttributeId)).CurrentValue = attributeId;
    }

    /// <inheritdoc cref="DbContext.SaveChanges(bool)"/>
    /// <exception cref="JIM.Models.Exceptions.NameNotUniqueException">A name one of the <see cref="NameIndexes"/> keeps unique
    /// clashed with another's (#3271, #3272, #3298); see <see cref="RefuseNameClash"/>.</exception>
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        try
        {
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }
        catch (DbUpdateException ex) when (NameIndexes.DescribeClash(ex) is { } clash)
        {
            throw RefuseNameClash(clash, ex);
        }
    }

    /// <inheritdoc cref="DbContext.SaveChangesAsync(bool, CancellationToken)"/>
    /// <exception cref="JIM.Models.Exceptions.NameNotUniqueException">A name one of the <see cref="NameIndexes"/> keeps unique
    /// clashed with another's (#3271, #3272, #3298); see <see cref="RefuseNameClash"/>.</exception>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        try
        {
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
        catch (DbUpdateException ex) when (NameIndexes.DescribeClash(ex) is { } clash)
        {
            throw RefuseNameClash(clash, ex);
        }
    }

    /// <summary>
    /// A save one of the name indexes refused (#3271, #3272, #3298), which the servers' own check only lets happen when
    /// two saves race. Nothing in the save was written. The rows it would have inserted are let go, so the next save on
    /// this context does not try them again; edits to rows already stored stay pending, so a caller holding the edited
    /// entity (the portal's Synchronisation Rule editor, for one) keeps the administrator's changes and is refused again
    /// until the name is changed.
    /// </summary>
    private JIM.Models.Exceptions.NameNotUniqueException RefuseNameClash(string clash, DbUpdateException cause)
    {
        var detectChanges = ChangeTracker.AutoDetectChangesEnabled;
        ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            foreach (var refusedInsert in ChangeTracker.Entries().Where(e => e.State == EntityState.Added).ToList())
                refusedInsert.State = EntityState.Detached;
        }
        finally
        {
            ChangeTracker.AutoDetectChangesEnabled = detectChanges;
        }

        return new JIM.Models.Exceptions.NameNotUniqueException(clash, cause);
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        // Only configure if not already configured (i.e., when using parameterless constructor)
        if (!optionsBuilder.IsConfigured && _connectionString != null)
        {
            // Note: EnableRetryOnFailure is NOT configured here because the codebase has
            // manual transactions (BeginTransactionAsync) that are incompatible with
            // NpgsqlRetryingExecutionStrategy. Each transaction site must be wrapped in
            // CreateExecutionStrategy().ExecuteAsync() before retry can be enabled.
            // See issue #408 for the tracking item.
            // Transient failures are handled at the API level by GlobalExceptionHandler (HTTP 503).
            // Both suppressions below are load-bearing; neither is a leftover. Removing either
            // one has a specific, immediate consequence.
            //
            // PendingModelChangesWarning: JIM's runtime model permanently disagrees with its own
            // migrations, by exactly the 99 DateTime columns in the schema. PostgresDataRepository's
            // constructor sets the Npgsql.EnableLegacyTimestampBehavior AppContext switch, under
            // which DateTime maps to "timestamp without time zone". The EF tooling never constructs
            // that repository, so every migration and JimDbContextModelSnapshot.cs was scaffolded
            // with the switch off and declares "timestamp with time zone", which is also what the
            // database actually holds. Every service process therefore starts up carrying 99
            // AlterColumn differences, and MigrateAsync() throws on the first boot without this
            // line (verified by removing it: JIM.Worker fails InitialiseDatabaseAsync immediately).
            // The cost is that a genuine model change is invisible here too, so the checks that do
            // still bite are the design-time ones, which run with the switch off: the
            // 'dotnet ef migrations has-pending-model-changes' command, and
            // MigrationDesignerChainTests in JIM.Worker.Tests. Retiring this suppression means
            // retiring the legacy switch and normalising DateTime.Kind to Utc at every write; the
            // schema itself already needs no change.
            //
            // MultipleCollectionIncludeWarning: AsSplitQuery() was deliberately removed from the
            // sync paths because of the EF Core materialisation bug (dotnet/efcore#33826) that
            // silently drops navigation properties during concurrent writes. The remaining
            // single-query includes are intentional; the warning is the price of not reintroducing
            // a data integrity risk.
            optionsBuilder.UseNpgsql(_connectionString)
                .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
                .ConfigureWarnings(warnings => warnings.Ignore(
                    Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning,
                    Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.MultipleCollectionIncludeWarning));
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // PostgreSQL's lower(), so identity lookups fold a parameter in SQL as they fold the column (#2051).
        modelBuilder.HasDbFunction(typeof(SqlFunctions).GetMethod(nameof(SqlFunctions.Lower))!)
            .HasName("lower")
            .IsBuiltIn();

        modelBuilder.Entity<ConnectedSystemObject>()
            .HasMany(cso => cso.AttributeValues)
            .WithOne(av => av.ConnectedSystemObject)
            .OnDelete(DeleteBehavior.Cascade); // let the db delete all dependent ConnectedSystemAttributeValue objects when the CSO is deleted.

        // History names the object it is about by a plain id (#2669): no relationship, so no foreign key, and deleting the
        // object never rewrites the rows. Readers resolve the id (live object, then the object's deletion record, then
        // the row's own snapshot). The indexes are declared under the names the foreign keys' convention indexes had: an
        // object's history, its timeline and its deletion record are all found through them. AuditReferenceCatalogueTests
        // holds the schema to this. Change values' references declare no index, as nothing reads them by the object.
        modelBuilder.Entity<ActivityRunProfileExecutionItem>()
            .HasIndex(i => i.ConnectedSystemObjectId)
            .HasDatabaseName("IX_ActivityRunProfileExecutionItems_ConnectedSystemObjectId");
        modelBuilder.Entity<ConnectedSystemObjectChange>()
            .HasIndex(c => c.ConnectedSystemObjectId)
            .HasDatabaseName("IX_ConnectedSystemObjectChanges_ConnectedSystemObjectId");
        modelBuilder.Entity<MetaverseObjectChange>()
            .HasIndex(c => c.MetaverseObjectId)
            .HasDatabaseName("IX_MetaverseObjectChanges_MetaverseObjectId");

        // Activity stat counters (#1078): composite natural key so the incremental upsert has a
        // conflict target, cascading away with the owning Activity.
        modelBuilder.Entity<ActivityStatCounter>(entity =>
        {
            entity.HasKey(c => new { c.ActivityId, c.Dimension, c.Key });
            entity.HasOne<Activity>()
                .WithMany()
                .HasForeignKey(c => c.ActivityId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Activity phases (#454): the steps of a Run Profile execution, read in run order by the
        // portal, the API and PowerShell, and entered by key while the run progresses. Both access
        // patterns get an index, and the key is unique per Activity so entering a phase is
        // unambiguous. Cascades away with the owning Activity.
        modelBuilder.Entity<ActivityPhase>(entity =>
        {
            entity.HasKey(p => p.Id);
            entity.HasOne<Activity>()
                .WithMany()
                .HasForeignKey(p => p.ActivityId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(p => new { p.ActivityId, p.Order });
            entity.HasIndex(p => new { p.ActivityId, p.Key }).IsUnique();
        });

        // The causal walk's degraded timeline key (#1495): for items whose ConnectedSystemObjectId an earlier release
        // cleared when their object was deleted (deletion keeps it since #2669), the source-import hop is found by the
        // external ID snapshot within the Activity's Connected System instead, and that lookup must not
        // scan a table this large.
        modelBuilder.Entity<ActivityRunProfileExecutionItem>()
            .HasIndex(rpei => rpei.ExternalIdSnapshot);

        // The Causality Explorer's object timelines (#2100). Each column is null on almost every row and is read
        // only for one object at a time, so each index is filtered to the rows that carry a value: it costs nothing
        // on the synchronisation flush that writes the overwhelming majority of rows, and the one write that sets the
        // column (a deletion's re-key or record, an export scope review) pays for a small index.
        // An item that records a Metaverse Object directly (an export scope review, #1971).
        modelBuilder.Entity<ActivityRunProfileExecutionItem>()
            .HasIndex(rpei => rpei.MetaverseObjectId)
            .HasDatabaseName("IX_ActivityRunProfileExecutionItems_MetaverseObjectId")
            .HasFilter("\"MetaverseObjectId\" IS NOT NULL");

        // A deleted Metaverse Object's change records, which its deletion re-keys from its own id to this one.
        modelBuilder.Entity<MetaverseObjectChange>()
            .HasIndex(mvoc => mvoc.DeletedMetaverseObjectId)
            .HasDatabaseName("IX_MetaverseObjectChanges_DeletedMetaverseObjectId")
            .HasFilter("\"DeletedMetaverseObjectId\" IS NOT NULL");

        // The Object Changes search (#1901) orders every Metaverse Object change newest first and filters by time
        // range, across all objects; without this it sorts the whole change table for each window it reads.
        modelBuilder.Entity<MetaverseObjectChange>()
            .HasIndex(mvoc => mvoc.ChangeTime)
            .HasDatabaseName("IX_MetaverseObjectChanges_ChangeTime");

        // A deleted Connected System Object's deletion record, the only place its id survives.
        modelBuilder.Entity<ConnectedSystemObjectChange>()
            .HasIndex(csoc => csoc.DeletedConnectedSystemObjectId)
            .HasDatabaseName("IX_ConnectedSystemObjectChanges_DeletedConnectedSystemObjectId")
            .HasFilter("\"DeletedConnectedSystemObjectId\" IS NOT NULL");

        // ActivityRunProfileExecutionItemSyncOutcome: cascade delete when parent RPEI is deleted
        modelBuilder.Entity<ActivityRunProfileExecutionItem>()
            .HasMany(rpei => rpei.SyncOutcomes)
            .WithOne(o => o.ActivityRunProfileExecutionItem)
            .HasForeignKey(o => o.ActivityRunProfileExecutionItemId)
            .OnDelete(DeleteBehavior.Cascade)
            .HasConstraintName("FK_SyncOutcomes_ActivityRunProfileExecutionItems");

        // Self-referential tree: set parent to null when parent outcome is deleted
        modelBuilder.Entity<ActivityRunProfileExecutionItemSyncOutcome>()
            .HasOne(o => o.ParentSyncOutcome)
            .WithMany(o => o.Children)
            .HasForeignKey(o => o.ParentSyncOutcomeId)
            .OnDelete(DeleteBehavior.SetNull)
            .HasConstraintName("FK_SyncOutcomes_ParentSyncOutcome");

        // Optional FK to ConnectedSystemObjectChange for PendingExportCreated outcomes.
        // SetNull on delete: if the change record is cleaned up by retention, the outcome
        // node remains but loses its expandable attribute detail.
        modelBuilder.Entity<ActivityRunProfileExecutionItemSyncOutcome>()
            .HasOne(o => o.ConnectedSystemObjectChange)
            .WithMany()
            .HasForeignKey(o => o.ConnectedSystemObjectChangeId)
            .OnDelete(DeleteBehavior.SetNull)
            .HasConstraintName("FK_SyncOutcomes_ConnectedSystemObjectChange");

        // When an RPEI is deleted, set the FK to null on any change objects that reference it.
        // This preserves change history while allowing RPEI cleanup.
        modelBuilder.Entity<ConnectedSystemObjectChange>()
            .HasOne(c => c.ActivityRunProfileExecutionItem)
            .WithOne(r => r.ConnectedSystemObjectChange)
            .HasForeignKey<ConnectedSystemObjectChange>(c => c.ActivityRunProfileExecutionItemId)
            .OnDelete(DeleteBehavior.SetNull);

        // The Metaverse Object side of the same rule (#2460). Change history and Activities are trimmed on their own
        // clocks, so a change record can outlive the Activity it was made in. Left to convention (NO ACTION) the
        // database refused to delete any such Activity, failing the same oldest retention batch on every run.
        modelBuilder.Entity<MetaverseObjectChange>()
            .HasOne(c => c.ActivityRunProfileExecutionItem)
            .WithOne(r => r.MetaverseObjectChange)
            .HasForeignKey<MetaverseObjectChange>(c => c.ActivityRunProfileExecutionItemId)
            .OnDelete(DeleteBehavior.SetNull);

        // The Activity a change was made in (#2460), by the same rule: history outlives the Activity. No navigation, so
        // nothing loads or serialises an Activity graph through a change record; the foreign key's index keeps an
        // Activity delete from scanning the whole change table to clear it.
        modelBuilder.Entity<MetaverseObjectChange>()
            .HasOne<Activity>()
            .WithMany()
            .HasForeignKey(c => c.ActivityId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<ConnectedSystemObjectChange>()
            .HasMany(cso => cso.AttributeChanges)
            .WithOne(ac => ac.ConnectedSystemChange)
            .OnDelete(DeleteBehavior.Cascade); // let the db delete all dependent ConnectedSystemObjectChangeAttribute objects when the parent is deleted.

        modelBuilder.Entity<ConnectedSystemObjectChangeAttribute>()
            .HasMany(ca => ca.ValueChanges)
            .WithOne(av => av.ConnectedSystemObjectChangeAttribute)
            .OnDelete(DeleteBehavior.Cascade); // let the db delete all dependent ConnectedSystemObjectChangeAttributeValue objects when the parent is deleted.

        // A change record's attribute row names its attribute by a plain id (#2931), as a change record names its object
        // (#2669): no relationship, so no foreign key, and deleting the attribute never rewrites the rows. Readers show the
        // live attribute while it is there and otherwise the row's own copied AttributeName and AttributeType. The index
        // keeps the name the foreign key's convention index had. AuditReferenceCatalogueTests holds the schema to this.
        modelBuilder.Entity<ConnectedSystemObjectChangeAttribute>()
            .HasIndex(ca => ca.AttributeId)
            .HasDatabaseName("IX_ConnectedSystemObjectChangeAttributes_AttributeId");

        // The references the change record reference fix-up still has to resolve (#2690), which it reads after every
        // export and import. Partial, because a reference is marked only while its object's id is unwritten, so the
        // index holds a sliver of a table that grows by tens of millions of rows at customer scale, and the fix-up reads
        // that sliver instead of every string value of change history. Keyed on the parent attribute change, which the
        // fix-up joins on to reach the change record's Connected System. Named, so it is a second index beside the
        // foreign key's own rather than a filter applied to that one; the foreign key's index is declared explicitly
        // beside it because EF's convention treats any index leading with the foreign key column as covering it,
        // partial or not, and would otherwise drop the full index the cascade from a deleted attribute change relies on.
        modelBuilder.Entity<ConnectedSystemObjectChangeAttributeValue>()
            .HasIndex("ConnectedSystemObjectChangeAttributeId");
        modelBuilder.Entity<ConnectedSystemObjectChangeAttributeValue>()
            .HasIndex(["ConnectedSystemObjectChangeAttributeId"], "IX_ConnectedSystemObjectChangeAttributeValues_Unresolved")
            .HasDatabaseName("IX_ConnectedSystemObjectChangeAttributeValues_Unresolved")
            .HasFilter("\"IsUnresolvedReference\"");

        modelBuilder.Entity<ConnectedSystemObjectType>()
            .HasMany(csot => csot.Attributes)
            .WithOne(csa => csa.ConnectedSystemObjectType);

        // The Object Type a Reference attribute declares as its target (#1285). Distinct from the owning
        // relationship above, so it is configured explicitly. SetNull: removing an Object Type must not take
        // attributes of other Object Types with it; the reference simply loses its declared target and
        // resolution falls back to searching every Object Type.
        modelBuilder.Entity<ConnectedSystemObjectTypeAttribute>()
            .HasOne(csa => csa.ReferencedObjectType)
            .WithMany()
            .HasForeignKey(csa => csa.ReferencedObjectTypeId)
            .OnDelete(DeleteBehavior.SetNull);

        // Classification tags have no meaning without the object type they classify, so they go with it. The unique
        // index enforces the same rule schema import applies in memory: a type is classified a given way once.
        modelBuilder.Entity<ConnectedSystemObjectType>()
            .HasMany(csot => csot.Tags)
            .WithOne(tag => tag.ConnectedSystemObjectType)
            .HasForeignKey(tag => tag.ConnectedSystemObjectTypeId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ConnectedSystemObjectTypeTag>()
            .HasIndex(tag => new { tag.ConnectedSystemObjectTypeId, tag.Key, tag.Value })
            .IsUnique();

        modelBuilder.Entity<ConnectedSystemObjectTypeTag>()
            .Property(tag => tag.Key)
            .HasMaxLength(64);

        modelBuilder.Entity<ConnectedSystemObjectTypeTag>()
            .Property(tag => tag.Value)
            .HasMaxLength(256);

        // The post-clear reconciliation join record (#1605) carries no navigation properties by design: it
        // is written and read entirely via raw SQL, mirroring the Connected System Objects it derives from.
        // The composite key is what the clear's own DELETE-then-INSERT replaces on a re-clear; the index on
        // ConnectedSystemId is what the sweep and the deletion sequence's cleanup step key on. No foreign
        // key to MetaverseObjects (a deleted Metaverse Object must not block the record; the sweep simply
        // finds it absent), but a cascading foreign key to ConnectedSystems as belt and braces alongside the
        // explicit deletion step both the clear's re-run and Connected System deletion already perform.
        modelBuilder.Entity<ConnectorSpaceClearJoinRecord>()
            .HasKey(r => new { r.ConnectedSystemId, r.MetaverseObjectId });

        modelBuilder.Entity<ConnectorSpaceClearJoinRecord>()
            .HasIndex(r => r.ConnectedSystemId);

        modelBuilder.Entity<ConnectorSpaceClearJoinRecord>()
            .HasOne<ConnectedSystem>()
            .WithMany()
            .HasForeignKey(r => r.ConnectedSystemId)
            .OnDelete(DeleteBehavior.Cascade);

        // An administrator's auxiliary class selections. Both ends cascade: removing the structural type takes its
        // selections with it, and an auxiliary type that vanishes from the schema on a refresh takes with it every
        // selection pointing at it, which is the documented data-loss semantic of a refresh. Two cascade paths from
        // one table into one dependent are fine on PostgreSQL, which resolves them per row rather than refusing the
        // schema as SQL Server would.
        modelBuilder.Entity<ConnectedSystemObjectType>()
            .HasMany(csot => csot.Extensions)
            .WithOne(extension => extension.BaseObjectType)
            .HasForeignKey(extension => extension.BaseObjectTypeId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ConnectedSystemObjectTypeExtension>()
            .HasOne(extension => extension.ExtensionObjectType)
            .WithMany()
            .HasForeignKey(extension => extension.ExtensionObjectTypeId)
            .OnDelete(DeleteBehavior.Cascade);

        // One statement of "this type extends that one", not several.
        modelBuilder.Entity<ConnectedSystemObjectTypeExtension>()
            .HasIndex(extension => new { extension.BaseObjectTypeId, extension.ExtensionObjectTypeId })
            .IsUnique();

        // The carrier is a pointer to a sibling row in the same table. Restrict rather than cascade: deleting the
        // structural class something else is carried by must not silently delete that something else, and a schema
        // refresh that removes a carrier should surface as a refusal an administrator can see, not as a chain of
        // disappearing Object Types.
        modelBuilder.Entity<ConnectedSystemObjectType>()
            .HasOne(csot => csot.StructuralCarrierObjectType)
            .WithMany()
            .HasForeignKey(csot => csot.StructuralCarrierObjectTypeId)
            .OnDelete(DeleteBehavior.Restrict);

        // Discovery runs are evidence about a Connected System and have no meaning without it.
        modelBuilder.Entity<AuxiliaryClassDiscoveryRun>()
            .HasOne(run => run.ConnectedSystem)
            .WithMany()
            .HasForeignKey(run => run.ConnectedSystemId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<AuxiliaryClassDiscoveryRun>()
            .HasMany(run => run.Results)
            .WithOne(result => result.Run)
            .HasForeignKey(result => result.RunId)
            .OnDelete(DeleteBehavior.Cascade);

        // A result names the structural type whose entries were read. Cascade, because a count against a type that
        // no longer exists says nothing.
        modelBuilder.Entity<AuxiliaryClassDiscoveryResult>()
            .HasOne(result => result.StructuralObjectType)
            .WithMany()
            .HasForeignKey(result => result.StructuralObjectTypeId)
            .OnDelete(DeleteBehavior.Cascade);

        // One count per structural type and auxiliary class within a run.
        modelBuilder.Entity<AuxiliaryClassDiscoveryResult>()
            .HasIndex(result => new { result.RunId, result.StructuralObjectTypeId, result.AuxiliaryClassName })
            .IsUnique();

        modelBuilder.Entity<AuxiliaryClassDiscoveryResult>()
            .Property(result => result.AuxiliaryClassName)
            .HasMaxLength(256);

        // At most one run per Connected System may be in flight. A filtered unique index enforces it in the
        // database rather than leaving it to a check-then-act race between two administrators.
        modelBuilder.Entity<AuxiliaryClassDiscoveryRun>()
            .HasIndex(run => run.ConnectedSystemId)
            .IsUnique()
            .HasFilter($"\"Status\" = {(int)AuxiliaryClassDiscoveryStatus.InProgress}");

        // A Connected System has at most one discovered password policy. Every other child of a Connected System
        // is a collection, so this one-to-one has to be declared explicitly: EF cannot infer which end is the
        // dependent. Cascade, because a discovered policy has no meaning without the system it was read from.
        modelBuilder.Entity<ConnectedSystem>()
            .HasOne(cs => cs.PasswordPolicy)
            .WithOne(pp => pp.ConnectedSystem)
            .HasForeignKey<ConnectedSystemPasswordPolicy>(pp => pp.ConnectedSystemId)
            .OnDelete(DeleteBehavior.Cascade);

        // What a Connector's settings check learnt on the last save (#2021): a short list, read and written whole.
        modelBuilder.Entity<ConnectedSystem>()
            .Property(cs => cs.SettingsCheckFacts)
            .HasConversion(ConnectorCapabilityJson.Converter, ConnectorCapabilityJson.Comparer)
            .HasColumnType("text");

        // A Connected System has at most one Password Synchronisation configuration, declared explicitly for the
        // same reason as the policy above. Cascade: a system that no longer exists cannot receive passwords, and
        // the queued changes aimed at it cascade away with it.
        modelBuilder.Entity<ConnectedSystem>()
            .HasOne(cs => cs.PasswordSynchronisation)
            .WithOne()
            .HasForeignKey<ConnectedSystemPasswordSynchronisation>(ps => ps.ConnectedSystemId)
            .OnDelete(DeleteBehavior.Cascade);

        // Restrict rather than cascade: deleting the Object Type that receives passwords must not silently delete
        // the configuration naming it and leave the system quietly not synchronising. The delete fails, and the
        // administrator repoints or removes the configuration deliberately.
        // Declared without a navigation on either end: the Object Type is already reachable through the
        // Connected System, and a navigation here would close a cycle the OpenAPI schema generator cannot
        // collapse (see ConnectedSystemPasswordSynchronisation.TargetObjectTypeId).
        modelBuilder.Entity<ConnectedSystemPasswordSynchronisation>()
            .HasOne<ConnectedSystemObjectType>()
            .WithMany()
            .HasForeignKey(ps => ps.TargetObjectTypeId)
            .OnDelete(DeleteBehavior.Restrict);

        // Answers "which systems are enabled for Password Synchronisation?", which fan-out asks on every password
        // change, without loading the Connected Systems themselves.
        modelBuilder.Entity<ConnectedSystemPasswordSynchronisation>()
            .HasIndex(ps => ps.Enabled)
            .HasDatabaseName("IX_ConnectedSystemPasswordSynchronisations_Enabled");

        ConfigureConfigurationChangeSynchronisations(modelBuilder);

        modelBuilder.Entity<MetaverseObject>()
            .HasMany(mo => mo.Roles)
            .WithMany(r => r.StaticMembers);

        // One row per running service instance; the unique pair is what the heartbeat upsert conflicts on
        // (SystemRepository.UpsertServiceHeartbeatAsync), so it must exist for the upsert to be a single statement.
        modelBuilder.Entity<ServiceHeartbeat>()
            .HasIndex(h => new { h.Service, h.InstanceId })
            .IsUnique();

        // The row that exists only while synchronisation is paused (#1619). The key is fixed, never generated, and a
        // check constraint refuses any other value, so the table can never hold a second row whatever wrote to it.
        modelBuilder.Entity<SynchronisationPause>(entity =>
        {
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Id).ValueGeneratedNever();
            entity.Property(p => p.Reason).IsRequired().HasMaxLength(SynchronisationPause.ReasonMaxLength);
            entity.ToTable(t => t.HasCheckConstraint("CK_SynchronisationPauses_SingleRow", "\"Id\" = 1"));
        });

        // The reason a run recorded when it was started while synchronisation was paused (#1619) is the pause's own reason, so it
        // is bounded the same way. The name beside it is unbounded, like every other name column on an Activity.
        modelBuilder.Entity<Activity>()
            .Property(a => a.StartedWhilePausedReason)
            .HasMaxLength(SynchronisationPause.ReasonMaxLength);

        ConfigureScimStore(modelBuilder);

        ConfigurePartitionWatermarks(modelBuilder);

        // ApiKey to Role many-to-many relationship
        modelBuilder.Entity<ApiKey>()
            .HasMany(ak => ak.Roles)
            .WithMany();

        // A scoped key belongs to its Connected System (#124, D3): it is deleted with it, and the database refuses a
        // scope without its Connected System or a Connected System without a scope.
        modelBuilder.Entity<ApiKey>(entity =>
        {
            entity.HasOne<ConnectedSystem>().WithMany().HasForeignKey(k => k.ScopeConnectedSystemId).OnDelete(DeleteBehavior.Cascade);
            entity.ToTable(t => t.HasCheckConstraint("CK_ApiKeys_ScopeNamesItsConnectedSystem",
                $"(\"Scope\" = {(int)ApiKeyScope.None}) = (\"ScopeConnectedSystemId\" IS NULL)"));
        });

        // The Synchronisation Rule a change or an Activity names is history, not ownership (#1990). SetNull on rule
        // deletion so the history outlives the rule: the change keeps its SyncRuleName snapshot and the Activity its
        // TargetName, and the id reads null. Left to convention (an optional FK defaults to ClientSetNull, i.e. NO
        // ACTION) the database refused to delete any rule a synchronisation had ever attributed a change to.
        modelBuilder.Entity<MetaverseObjectChange>()
            .HasOne(mvoc => mvoc.SyncRule)
            .WithMany()
            .HasForeignKey(mvoc => mvoc.SyncRuleId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<Activity>()
            .HasOne<SyncRule>()
            .WithMany(sr => sr.Activities)
            .HasForeignKey(a => a.SyncRuleId)
            .OnDelete(DeleteBehavior.SetNull);

        // The Metaverse side of the same rule (#2931): the attribute by plain id, with no foreign key. The index is what the
        // Metaverse Object change search finds the changes to one attribute by.
        modelBuilder.Entity<MetaverseObjectChangeAttribute>()
            .HasIndex(ca => ca.AttributeId)
            .HasDatabaseName("IX_MetaverseObjectChangeAttributes_AttributeId");

        modelBuilder.Entity<MetaverseObjectAttributeValue>()
            .HasOne(moav => moav.MetaverseObject)
            .WithMany(mo => mo.AttributeValues);

        // Attribute priority provenance (#91): the Synchronisation Rule whose mapping won resolution and
        // contributed this value. SetNull on rule deletion so the denormalised ContributedBySystemId record
        // survives; ContributedBySyncRuleId then reads null (provenance no longer resolvable to a live rule).
        modelBuilder.Entity<MetaverseObjectAttributeValue>()
            .HasOne(moav => moav.ContributedBySyncRule)
            .WithMany()
            .HasForeignKey(moav => moav.ContributedBySyncRuleId)
            .OnDelete(DeleteBehavior.SetNull);

        // Change-history mirror of the provenance FK above (#1519): the attribute value change history row
        // is self-describing about which rule contributed the value, independent of the live attribute
        // value's current provenance. SetNull on rule deletion so the denormalised ContributedBySyncRuleName
        // record survives; ContributedBySyncRuleId then reads null.
        modelBuilder.Entity<MetaverseObjectChangeAttributeValue>()
            .HasOne(mocav => mocav.ContributedBySyncRule)
            .WithMany()
            .HasForeignKey(mocav => mocav.ContributedBySyncRuleId)
            .OnDelete(DeleteBehavior.SetNull);

        // Asserted-null marker (#91): false by default. The store-level default backfills existing rows so they
        // remain ordinary value rows, never asserted nulls.
        modelBuilder.Entity<MetaverseObjectAttributeValue>()
            .Property(moav => moav.NullValue)
            .HasDefaultValue(false);

        modelBuilder.Entity<MetaverseObjectAttributeValue>()
            .HasOne(moav => moav.ReferenceValue)
            .WithMany();
        
        modelBuilder.Entity<MetaverseObjectAttributeValue>()
            .HasOne(moav => moav.UnresolvedReferenceValue)
            .WithMany();

        modelBuilder.Entity<MetaverseObjectType>()
            .HasMany(mot => mot.Attributes);

        // Authoritative source trigger mode (#119). The store-level default backfills existing rows with
        // SpecificSourcesDisconnect (0), the behaviour they were configured with before trigger modes
        // existed (#115), so the migration is behaviour-preserving with no backfill. New entities read the
        // property initialiser instead and start at the safe default (AllSourcesDisconnect).
        modelBuilder.Entity<MetaverseObjectType>()
            .Property(mot => mot.DeletionTriggerMode)
            .HasDefaultValue(AuthoritativeSourceTriggerMode.SpecificSourcesDisconnect);

        // advisory Standard Mapping metadata (#1104). Mappings are owned by their attribute (cascade delete),
        // and each (attribute, standard, counterpart name) combination exists at most once so the built-in
        // schema synchronisation pass converges rather than duplicates.
        modelBuilder.Entity<MetaverseAttribute>()
            .HasMany(a => a.StandardMappings)
            .WithOne(m => m.MetaverseAttribute)
            .HasForeignKey(m => m.MetaverseAttributeId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<MetaverseAttributeStandardMapping>()
            .HasIndex(m => new { m.MetaverseAttributeId, m.Standard, m.CounterpartName })
            .IsUnique()
            .HasDatabaseName("IX_MetaverseAttributeStandardMappings_Attribute_Standard_Name");

        modelBuilder.Entity<SyncRule>()
            .HasMany(sr => sr.AttributeFlowRules)
            .WithOne(afr => afr.SyncRule);

        // Inbound value processing defaults to TreatWhitespaceAsNoValue (JIM's opinionated default).
        // The store-level default backfills existing rows on migration so the whitespace-as-no-value
        // behaviour applies to mappings created before this feature shipped (#843). The sentinel matches the default:
        // left at the CLR default (None), EF would omit the column on insert whenever an admin turned every option
        // off, and the store default would silently turn whitespace-as-no-value back on.
        modelBuilder.Entity<SyncRuleMapping>()
            .Property(srm => srm.InboundValueProcessing)
            .HasDefaultValue(InboundValueProcessing.TreatWhitespaceAsNoValue)
            .HasSentinel(InboundValueProcessing.TreatWhitespaceAsNoValue);

        // Attribute priority (#91). Priority defaults to int.MaxValue (the safe-addition sentinel) so existing
        // import mappings, and any newly added one, never win resolution until an admin explicitly orders the
        // attribute's priority list. NullIsValue defaults to false (fallback behaviour). The store-level defaults
        // backfill existing rows on migration. The sentinel matches the default so a priority of 0 is stored as given.
        modelBuilder.Entity<SyncRuleMapping>()
            .Property(srm => srm.Priority)
            .HasDefaultValue(int.MaxValue)
            .HasSentinel(int.MaxValue);

        modelBuilder.Entity<SyncRuleMapping>()
            .Property(srm => srm.NullIsValue)
            .HasDefaultValue(false);

        // Initial Export Only (#223). Defaults to false (the attribute is fully managed); the store-level
        // default backfills existing rows on migration.
        modelBuilder.Entity<SyncRuleMapping>()
            .Property(srm => srm.InitialExportOnly)
            .HasDefaultValue(false);

        // Per-mapping enable/disable (#1485). Defaults to true so every mapping persisted before this field
        // existed keeps flowing exactly as it always has; the store-level default backfills existing rows.
        modelBuilder.Entity<SyncRuleMapping>()
            .Property(srm => srm.Enabled)
            .HasDefaultValue(true);

        // Keep unique (Generated Value Forms, #2023 / #2014). Defaults to true so every value built from a generated
        // value before the switch existed keeps being corrected with it; the store-level default backfills existing rows.
        modelBuilder.Entity<SyncRuleMapping>()
            .Property(srm => srm.KeepUnique)
            .HasDefaultValue(true);

        // SPEC-1082 D10: Run Profile Verification Mode defaults to false (no behavioural change for
        // existing Run Profiles); the store-level default backfills existing rows on migration.
        modelBuilder.Entity<ConnectedSystemRunProfile>()
            .Property(rp => rp.VerifyImportContentHashes)
            .HasDefaultValue(false);

        // #2049: Allow Object Type Changes defaults to false, so an object that changes Object Type is refused
        // rather than retired and recreated; the store-level default backfills existing rows on migration.
        modelBuilder.Entity<ConnectedSystemRunProfile>()
            .Property(rp => rp.AllowObjectTypeChanges)
            .HasDefaultValue(false);

        // #2740: a Run Profile's enabled state. Defaults to true so every Run Profile that existed before the state did
        // keeps running; the store-level default backfills existing rows on migration. The sentinel matches the default:
        // left at the CLR default (false), EF would omit the column whenever a Run Profile was saved disabled, and the
        // store default would silently enable it.
        modelBuilder.Entity<ConnectedSystemRunProfile>()
            .Property(rp => rp.Enabled)
            .HasDefaultValue(true)
            .HasSentinel(true);

        // #3269: a Run Profile's name is unique within its Connected System, ignoring case and leading or trailing spaces,
        // so a script or Schedule step that names one always finds exactly one. That is an expression index on
        // ("ConnectedSystemId", lower(btrim("Name"))), "IX_ConnectedSystemRunProfiles_ConnectedSystemId_LowerTrimName",
        // which EF cannot model; the UniqueRunProfileNamesPerConnectedSystem migration creates it as raw SQL. The server
        // checks first (RunProfileNames), so the index only decides a race, which ConnectedSystemRepository reports as a
        // RunProfileNameNotUniqueException.

        // #3271: Connected System and Synchronisation Rule names are unique across JIM, ignoring case and leading or
        // trailing spaces, so a script that names one always finds exactly one. Expression indexes on
        // lower(btrim("Name")), NameIndexes.ConnectedSystems and NameIndexes.SyncRules, which EF cannot model; the
        // UniqueConnectedSystemSyncRuleAndScheduleNames migration creates them as raw SQL. The server checks first
        // (UniqueNames), so an index only decides a race, which SaveChanges reports as a NameNotUniqueException.

        // #3298: the same for Metaverse Attribute names, Metaverse Object Type names and plural names, and Data Generation
        // Template names: NameIndexes.MetaverseAttributes, MetaverseObjectTypes, MetaverseObjectTypePluralNames and
        // ExampleDataTemplates, created by the UniqueMetaverseAndTemplateNames migration. The plain "Name" indexes the
        // model declares on these tables stay; they serve exact-name lookups.

        // An ObjectMatchingRule belongs to either a SyncRule or a ConnectedSystemObjectType, never both, and which
        // one decides what the rule is: owned by an Object Type it matches every account of that type (Simple
        // mode), owned by a Synchronisation Rule it matches only what that rule brings in (Advanced mode). Either
        // way it is contained by its owner and means nothing without it, so both relationships cascade. Left to
        // convention they were ClientSetNull, and the rule survived its owner's deletion with a null owner:
        // configuration belonging to nothing, reachable from nowhere, and reported as a clean delete. Its Sources
        // already cascade from the rule, so they go too. See the "Configuration ownership (issue #1477)" block
        // below for why an optional foreign key gets this treatment by default.
        modelBuilder.Entity<SyncRule>()
            .HasMany(sr => sr.ObjectMatchingRules)
            .WithOne(omr => omr.SyncRule)
            .HasForeignKey(omr => omr.SyncRuleId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ConnectedSystemObjectType>()
            .HasMany(csot => csot.ObjectMatchingRules)
            .WithOne(omr => omr.ConnectedSystemObjectType)
            .HasForeignKey(omr => omr.ConnectedSystemObjectTypeId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ObjectMatchingRule>()
            .HasOne(omr => omr.MetaverseObjectType)
            .WithMany()
            .HasForeignKey(omr => omr.MetaverseObjectTypeId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<ObjectMatchingRule>()
            .HasMany(omr => omr.Sources)
            .WithOne(s => s.ObjectMatchingRule)
            .HasForeignKey(s => s.ObjectMatchingRuleId)
            .OnDelete(DeleteBehavior.Cascade);

        // reduce the chance of concurrency issues by using a system attribute to identify row versions
        // for our most heavily updated objects.
        // https://www.npgsql.org/efcore/modeling/concurrency.html?tabs=data-annotations
        // https://learn.microsoft.com/en-us/ef/core/saving/concurrency?tabs=data-annotations
        // Note: In Npgsql.EntityFrameworkCore.PostgreSQL 7.0+, UseXminAsConcurrencyToken() is obsolete.
        // Use the standard EF Core approach with a uint xmin property and IsRowVersion() instead.
        modelBuilder.Entity<MetaverseObject>()
            .Property(e => e.xmin)
            .IsRowVersion();

        // Connected System Objects expose the xmin row version for reading only (#1750): the derived-input mark's
        // clear is guarded by the xmin each synchronisation page load read, so a mark set concurrently after that
        // read survives. Store-generated and never saved, and not a concurrency token: CSO rows are written by raw
        // SQL in bulk, so an EF concurrency check would guard nothing and would fail every tracked save after one.
        var csoXmin = modelBuilder.Entity<ConnectedSystemObject>()
            .Property(e => e.xmin)
            .HasColumnName("xmin")
            .HasColumnType("xid")
            .ValueGeneratedOnAddOrUpdate();
        csoXmin.Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        csoXmin.Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

        // The two Connected System Object marks are written only by their dedicated statements: set by the writers
        // that announce a change (#2092) or by another system's synchronisation (#1750), cleared by the synchronisation
        // that processed the object under an xmin guard. A whole-entity save (UpdateDetachedSafe marks every column
        // Modified) must never write either: an instance loaded before a concurrent mark would write the stale false
        // back over it. Ignored on update only; an EF insert still writes the value the creating code chose.
        modelBuilder.Entity<ConnectedSystemObject>()
            .Property(e => e.SynchronisationPending)
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        modelBuilder.Entity<ConnectedSystemObject>()
            .Property(e => e.DerivedInputChangePending)
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

        // The shared-match record (#3334) is written only by its dedicated statement, after the page's guarded mark
        // clears: a whole-entity save must neither write a stale value nor move a row version a clear compares against.
        modelBuilder.Entity<ConnectedSystemObject>()
            .Property(e => e.SharedMatchMetaverseObjectId)
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

        // When JIM disabled the account (#3356): written only by its dedicated statement, for the same reason.
        modelBuilder.Entity<ConnectedSystemObject>()
            .Property(e => e.DisabledByJimAt)
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

        // PendingExport: the runs that staged it (#2100). Defaults to an empty list so the column can be added beside
        // exports already queued, which name only their latest stager and fall back to it.
        modelBuilder.Entity<PendingExport>()
            .PrimitiveCollection(pe => pe.StagedByRunProfileExecutionItemIds)
            .HasDefaultValueSql("'{}'::uuid[]");

        // PendingExport: relationship to source MVO (Q1 decision)
        modelBuilder.Entity<PendingExport>()
            .HasOne(pe => pe.SourceMetaverseObject)
            .WithMany()
            .HasForeignKey(pe => pe.SourceMetaverseObjectId)
            .OnDelete(DeleteBehavior.SetNull);

        // PendingExport: relationship to Connected System Object
        // Explicit FK configuration ensures the property is used instead of a shadow property
        modelBuilder.Entity<PendingExport>()
            .HasOne(pe => pe.ConnectedSystemObject)
            .WithMany()
            .HasForeignKey(pe => pe.ConnectedSystemObjectId)
            .OnDelete(DeleteBehavior.SetNull);

        // PendingExport: relationship to its attribute value changes. Cascade, because a change row has no
        // meaning without the Pending Export it belongs to. Left to convention (an optional FK defaults to
        // ClientSetNull, i.e. NO ACTION) this relationship let ConnectedSystemRepository.DeletePendingExportAsync
        // delete the parent while leaving every child row behind as a permanent orphan, since EF's client-side
        // cascade only nulls tracked children's PendingExportId rather than deleting them (#1818).
        // PendingExportId itself stays nullable, unchanged by this fix: no write path ever persists a null
        // value deliberately (every INSERT, raw SQL or EF, sets it from the parent it is created under), and
        // narrowing it to non-nullable is a separate, larger change this fix does not need to make.
        modelBuilder.Entity<PendingExport>()
            .HasMany(pe => pe.AttributeValueChanges)
            .WithOne()
            .HasForeignKey(avc => avc.PendingExportId)
            .OnDelete(DeleteBehavior.Cascade);

        // PendingExport: the Synchronisation Rule whose provisioning decision produced a Create.
        // SetNull rather than Cascade: deleting a rule must not delete exports already staged for accounts it
        // provisioned. Losing the link simply means the account does not get an initial password, which is the
        // right outcome once the rule that asked for one is gone.
        modelBuilder.Entity<PendingExport>()
            .HasOne(pe => pe.ProvisioningSyncRule)
            .WithMany()
            .HasForeignKey(pe => pe.ProvisioningSyncRuleId)
            .OnDelete(DeleteBehavior.SetNull);

        // Partial, because the column is set only on a provisioning Create and null on every update and delete,
        // which at customer scale is the overwhelming majority of a table that is written in bulk on every
        // export evaluation. The index exists to keep deleting a Synchronisation Rule from scanning the whole
        // table to null the column out, and rows that are already null are not rows that delete has to visit.
        modelBuilder.Entity<PendingExport>()
            .HasIndex(pe => pe.ProvisioningSyncRuleId)
            .HasDatabaseName("IX_PendingExports_ProvisioningSyncRuleId")
            .HasFilter("\"ProvisioningSyncRuleId\" IS NOT NULL");

        // A Synchronisation Rule has at most one initial-password configuration. Cascade, because the
        // configuration has no meaning without the rule that provisions with it. The generator settings live in
        // the same table as owned columns: they have no identity of their own and are never queried apart from
        // the configuration that holds them.
        modelBuilder.Entity<SyncRule>()
            .HasOne(sr => sr.InitialPassword)
            .WithOne(ip => ip.SyncRule)
            .HasForeignKey<SyncRuleInitialPassword>(ip => ip.SyncRuleId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<SyncRuleInitialPassword>()
            .OwnsOne(ip => ip.CustomPolicy);

        // DeferredReference: relationships for reference resolution
        modelBuilder.Entity<DeferredReference>()
            .HasOne(dr => dr.SourceCso)
            .WithMany()
            .HasForeignKey(dr => dr.SourceCsoId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<DeferredReference>()
            .HasOne(dr => dr.TargetMvo)
            .WithMany()
            .HasForeignKey(dr => dr.TargetMvoId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<DeferredReference>()
            .HasOne(dr => dr.TargetSystem)
            .WithMany()
            .HasForeignKey(dr => dr.TargetSystemId)
            .OnDelete(DeleteBehavior.Cascade);

        // Index for efficient deferred reference lookup
        modelBuilder.Entity<DeferredReference>()
            .HasIndex(dr => new { dr.TargetMvoId, dr.TargetSystemId });

        // TrustedCertificate: unique index on Thumbprint to prevent duplicates
        modelBuilder.Entity<TrustedCertificate>()
            .HasIndex(tc => tc.Thumbprint)
            .IsUnique();

        // TrustedCertificate: the SHA-256 fingerprint is unique too (#3289), and indexed for lookup by it. Null where
        // it is not yet known, which a unique index allows any number of.
        modelBuilder.Entity<TrustedCertificate>()
            .HasIndex(tc => tc.FingerprintSha256)
            .IsUnique();

        // Performance indexes for frequently queried tables
        // ConnectedSystemObject: composite index for lookups by system and type. Id is the trailing key so that a
        // synchronisation paging one Object Type at a time (#2492) walks its keyset cursor within the type on the
        // index, keeping every page O(pageSize); the (system, type) prefix still serves the plain lookups.
        modelBuilder.Entity<ConnectedSystemObject>()
            .HasIndex(cso => new { cso.ConnectedSystemId, cso.TypeId, cso.Id })
            .HasDatabaseName("IX_ConnectedSystemObjects_ConnectedSystemId_TypeId_Id");

        // A Pending Export still being written across the parallel connections (PendingExportStatus.Incomplete, #2919) is
        // not yet a Pending Export, so no query through the model sees it: not the export queue, not a count, not a list.
        // Raw SQL readers do not pass through this filter; each keys on the Connected System Object (which an Incomplete
        // row does not carry yet) or on a status Incomplete is not, and the ones that did neither (change withdrawal,
        // #2915, and the causality panel's outstanding consequences) exclude it themselves.
        modelBuilder.Entity<PendingExport>()
            .HasQueryFilter(pe => pe.Status != PendingExportStatus.Incomplete);

        // PendingExport: composite index for export queries by system and status
        modelBuilder.Entity<PendingExport>()
            .HasIndex(pe => new { pe.ConnectedSystemId, pe.Status })
            .HasDatabaseName("IX_PendingExports_ConnectedSystemId_Status");

        // PendingExport: partial index for the deferred-reference second pass (#1102).
        // Rows with unresolved references are rare (usually zero), so the partial index
        // keeps the common no-deferred-exports probe near-free at any scale.
        modelBuilder.Entity<PendingExport>()
            .HasIndex(pe => pe.ConnectedSystemId)
            .HasDatabaseName("IX_PendingExports_ConnectedSystemId_HasUnresolvedReferences")
            .HasFilter("\"HasUnresolvedReferences\"");

        // PendingExport: composite index supporting keyset pagination in export batch collection
        // (ORDER BY CreatedAt, Id with a (CreatedAt, Id) > (cursor) predicate; issue #985).
        modelBuilder.Entity<PendingExport>()
            .HasIndex(pe => new { pe.ConnectedSystemId, pe.CreatedAt, pe.Id })
            .HasDatabaseName("IX_PendingExports_ConnectedSystemId_CreatedAt_Id");

        // The changes held until an Initial Password is delivered (#2039), found by Drift Detection's per-page skip
        // (ISyncRepository.GetConnectedSystemObjectIdsAwaitingInitialPasswordAsync) and by every import's sweep of the
        // holds it did not reconcile (ISyncRepository.GetInitialPasswordHoldSummariesAsync). Partial, because a held change
        // exists only between an Active Directory Create and its password's delivery, so the index is all but empty and
        // the per-page lookup costs nothing, while every other directory and every other change, which never carry the
        // flag, add nothing to it. Named, so it is a second index beside the foreign key's own on PendingExportId
        // rather than a filter applied to that one. The foreign key's index is declared explicitly beside it because
        // EF's convention treats any index leading with the foreign key column as covering it, partial or not, and
        // would otherwise drop the full index every load and cascade by Pending Export relies on.
        modelBuilder.Entity<PendingExportAttributeValueChange>()
            .HasIndex(avc => avc.PendingExportId)
            .HasDatabaseName("IX_PendingExportAttributeValueChanges_PendingExportId");
        modelBuilder.Entity<PendingExportAttributeValueChange>()
            .HasIndex(avc => avc.PendingExportId, "IX_PendingExportAttributeValueChanges_PendingExportId_AwaitsInitialPassword")
            .HasFilter("\"AwaitsInitialPassword\"");

        // The connector-defined changes Exchange may still owe (#2021), found by the confirming import's per-page lookup
        // and by its sweep of the holds it did not reconcile. Partial for the same reason as the index above: a change
        // carries the flag only between its export and its confirmation, on a Connected System that manages Exchange,
        // so every other change adds nothing to it.
        modelBuilder.Entity<PendingExportAttributeValueChange>()
            .HasIndex(avc => avc.PendingExportId, "IX_PendingExportAttributeValueChanges_PendingExportId_AwaitsExchange")
            .HasFilter("\"AwaitsExchange\"");

        // The exported changes an import found not confirmed, which every import of their Connected System judges again
        // and reports again whether or not it returns the object (#3247; ISyncRepository.GetExportAwaitingConfirmationSummariesAsync).
        // Partial for the same reason as the two indexes above: a change is in that status only between the import that
        // found it not shown and the next export, so the index is all but empty and an import of a Connected System with
        // nothing outstanding pays one probe of it, whatever the number of Pending Exports.
        modelBuilder.Entity<PendingExportAttributeValueChange>()
            .HasIndex(avc => avc.PendingExportId, "IX_PendingExportAttributeValueChanges_PendingExportId_ExportedNotConfirmed")
            .HasFilter($"\"Status\" = {(int)PendingExportAttributeChangeStatus.ExportedNotConfirmed}");

        // The Password Synchronisation queue (#1119). Foreign keys with no navigations on either end, following
        // ConnectedSystemPasswordSynchronisation: nothing needs to walk from a queue row back to the identity or
        // the system, and a navigation would close a schema cycle the OpenAPI document build cannot collapse.
        modelBuilder.Entity<PendingPasswordChange>()
            .HasOne<MetaverseObject>()
            .WithMany()
            .HasForeignKey(ppc => ppc.MetaverseObjectId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<PendingPasswordChange>()
            .HasOne<ConnectedSystem>()
            .WithMany()
            .HasForeignKey(ppc => ppc.ConnectedSystemId)
            .OnDelete(DeleteBehavior.Cascade);

        // Set null rather than cascade: an account being deleted and recreated must not take the password change
        // with it. The change re-resolves its account on the next attempt, which is the same path a change queued
        // before the account existed takes.
        modelBuilder.Entity<PendingPasswordChange>()
            .HasOne<ConnectedSystemObject>()
            .WithMany()
            .HasForeignKey(ppc => ppc.ConnectedSystemObjectId)
            .OnDelete(DeleteBehavior.SetNull);

        // The Synchronisation Rule whose initial-password settings a Provisioned row generates from (#1635). Set
        // null rather than cascade: deleting a rule must not erase the record that an account is still owed a
        // password, which is a fact about the account rather than about the rule. The lane withdraws the row
        // itself once it finds there is nothing left to generate from; the database's job here is only to stop
        // the delete failing on a dangling reference.
        modelBuilder.Entity<PendingPasswordChange>()
            .HasOne<SyncRule>()
            .WithMany()
            .HasForeignKey(ppc => ppc.SyncRuleId)
            .OnDelete(DeleteBehavior.SetNull);

        // The account a row owes its first password (#2160): a Provisioned row's own account, or the account a waiting
        // password change delivers its first password to in place of the Initial Password. Set null rather than cascade,
        // like the row's own account: deleting the account ends the obligation, and the password change it was carrying
        // stays to be delivered or to expire as any other would.
        modelBuilder.Entity<PendingPasswordChange>()
            .HasOne<ConnectedSystemObject>()
            .WithMany()
            .HasForeignKey(ppc => ppc.ProvisionedConnectedSystemObjectId)
            .OnDelete(DeleteBehavior.SetNull);

        // What an export that writes an account's flags asks for: any first password still owed to the account, so the
        // delivery leaves the flags to the Attribute Flow (#2064, #2160). Filtered because most rows owe none.
        modelBuilder.Entity<PendingPasswordChange>()
            .HasIndex(ppc => ppc.ProvisionedConnectedSystemObjectId)
            .HasFilter("\"ProvisionedConnectedSystemObjectId\" IS NOT NULL")
            .HasDatabaseName("IX_PendingPasswordChanges_ProvisionedConnectedSystemObjectId");

        // What a provisioned row's delivery attempt asks for: the rule whose settings it generates from. Filtered
        // because most rows carry no rule at all, and an unfiltered index over a mostly-null column indexes
        // nothing useful.
        modelBuilder.Entity<PendingPasswordChange>()
            .HasIndex(ppc => ppc.SyncRuleId)
            .HasFilter("\"SyncRuleId\" IS NOT NULL")
            .HasDatabaseName("IX_PendingPasswordChanges_SyncRuleId");

        // Requirement 8's coalescing, enforced by the database rather than by the code that writes it. The
        // fan-out UPSERTs on this key, so two near-simultaneous password changes for one identity cannot both
        // insert: the second updates the first in place, and last-write-wins is atomic. Application-side
        // read-modify-write would leave that race open.
        modelBuilder.Entity<PendingPasswordChange>()
            .HasIndex(ppc => new { ppc.MetaverseObjectId, ppc.ConnectedSystemId })
            .IsUnique()
            .HasDatabaseName("IX_PendingPasswordChanges_MetaverseObjectId_ConnectedSystemId_Unique");

        // Where a password change stands, read by the Activity that recorded it: the Set Password dialog's wait, an
        // export item's Initial Password follow-up, and a run's follow-up summary (#2021, Phase 6). Not unique: a
        // propagated change has a row per Connected System.
        modelBuilder.Entity<PendingPasswordChange>()
            .HasIndex(ppc => ppc.ActivityId)
            .HasDatabaseName("IX_PendingPasswordChanges_ActivityId");

        // What the delivery pass asks for: the changes owed to this system, in this state, that have come due.
        modelBuilder.Entity<PendingPasswordChange>()
            .HasIndex(ppc => new { ppc.ConnectedSystemId, ppc.Status, ppc.NextRetryAt })
            .HasDatabaseName("IX_PendingPasswordChanges_ConnectedSystemId_Status_NextRetryAt");

        // What the Metaverse Object's password panel asks for: everything outstanding for this identity.
        modelBuilder.Entity<PendingPasswordChange>()
            .HasIndex(ppc => ppc.MetaverseObjectId)
            .HasDatabaseName("IX_PendingPasswordChanges_MetaverseObjectId");

        // The Exchange queue (#2021), kept apart from the password queue so the latter's secrecy invariants stay its
        // own. Foreign keys with no navigations, as above. Only the Connected System cascades: every other reference is
        // set null, so a change whose account, identity or rule has gone stays on the queue for the delivery lane to
        // withdraw under its own Activity, rather than vanishing with nothing to say it stopped being owed.
        modelBuilder.Entity<PendingExchangeChange>()
            .HasOne<ConnectedSystem>()
            .WithMany()
            .HasForeignKey(pec => pec.ConnectedSystemId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<PendingExchangeChange>()
            .HasOne<ConnectedSystemObject>()
            .WithMany()
            .HasForeignKey(pec => pec.ConnectedSystemObjectId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<PendingExchangeChange>()
            .HasOne<MetaverseObject>()
            .WithMany()
            .HasForeignKey(pec => pec.MetaverseObjectId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<PendingExchangeChange>()
            .HasOne<SyncRule>()
            .WithMany()
            .HasForeignKey(pec => pec.SyncRuleId)
            .OnDelete(DeleteBehavior.SetNull);

        // One change per account, enforced by the database: staging UPSERTs on this key, so a newer declared state
        // supersedes the row in place and two exports of one account cannot both insert. Filtered because a row whose
        // account has been deleted keeps its place on the queue with the reference cleared, and any number of those
        // may wait to be withdrawn.
        modelBuilder.Entity<PendingExchangeChange>()
            .HasIndex(pec => pec.ConnectedSystemObjectId)
            .IsUnique()
            .HasFilter("\"ConnectedSystemObjectId\" IS NOT NULL")
            .HasDatabaseName("IX_PendingExchangeChanges_ConnectedSystemObjectId_Unique");

        // What the delivery pass asks for: the changes owed on this system, in this state, that have come due.
        modelBuilder.Entity<PendingExchangeChange>()
            .HasIndex(pec => new { pec.ConnectedSystemId, pec.Status, pec.NextRetryAt })
            .HasDatabaseName("IX_PendingExchangeChanges_ConnectedSystemId_Status_NextRetryAt");

        // What a follow-up asks for: where the change its Activity recorded stands now (#2021, Phase 6). Unique, because
        // every staged change gets an Activity of its own and supersession re-points the row at the newer one: two rows
        // naming one Activity would be a fault in staging, which should fail its batch loudly rather than leave a
        // follow-up describing whichever row it happened to read.
        modelBuilder.Entity<PendingExchangeChange>()
            .HasIndex(pec => pec.ActivityId)
            .IsUnique()
            .HasDatabaseName("IX_PendingExchangeChanges_ActivityId_Unique");

        // Only one Pending Export should exist per CSO at any time. The filter excludes rows where
        // ConnectedSystemObjectId is NULL (e.g., PEs for unresolved references not yet matched to a CSO).
        modelBuilder.Entity<PendingExport>()
            .HasIndex(pe => pe.ConnectedSystemObjectId)
            .IsUnique()
            .HasFilter(@"""ConnectedSystemObjectId"" IS NOT NULL")
            .HasDatabaseName("IX_PendingExports_ConnectedSystemObjectId_Unique");

        // MetaverseObjectAttributeValue: index for attribute lookups by value. Since #2864 it also serves every text lookup
        // (the sign-in identifier, Object Matching on text), there being no single-column StringValue index. Unlike its
        // Connected System Object twin it is NOT partial on StringValue IS NOT NULL, and must stay whole (#2868): it is
        // the only index led by AttributeId that holds every value row, and readers find values by the attribute alone.
        // The impact checks before a Metaverse Attribute is deleted, unassigned or retyped count the objects holding a
        // value of it of any type (WHERE AttributeId = @id), and so does the foreign-key cascade when one is deleted. A
        // partial index cannot serve those, and each would read the whole table. Plan coverage:
        // MetaverseObjectAttributeValuePartialIndexDatabaseTests.
        modelBuilder.Entity<MetaverseObjectAttributeValue>()
            .HasIndex(moav => new { moav.AttributeId, moav.StringValue })
            .HasDatabaseName("IX_MetaverseObjectAttributeValues_AttributeId_StringValue");

        // MetaverseObjectAttributeValue: composite index for MVO attribute lookups
        // Mirrors IX_ConnectedSystemObjectAttributeValues_CsoId_AttributeId for CSOs.
        // Accelerates: sort-by-attribute subqueries, criteria filter EXISTS subqueries,
        // and attribute value bulk fetches in GetMetaverseObjectHeadersPagedAsync.
        modelBuilder.Entity<MetaverseObjectAttributeValue>()
            .HasIndex("MetaverseObjectId", "AttributeId")
            .HasDatabaseName("IX_MetaverseObjectAttributeValues_MvoId_AttributeId");

        // Single-column indexes on the typed value columns and the two reference foreign keys (#2864). A value row holds
        // one typed value, so a full index on each column held a NULL entry for nearly every row, and every Metaverse
        // Object written paid to maintain entries nobody can look up. Six are partial (value IS NOT NULL): every reader
        // compares the column with = or = ANY (Object Matching, the generated value gates, the Guid sign-in lookup, a
        // Predefined Search criterion's comparison, the reference clean-up on deletion) or is the foreign-key check run
        // when a referenced Metaverse Object or Connected System Object is deleted (WHERE col = $1); each implies IS NOT
        // NULL, so the planner still proves the partial index applies, and no reader seeks a NULL through them.
        // StringValue and DateTimeValue have no single-column index at all: every reader of theirs also names the
        // attribute, so IX_MetaverseObjectAttributeValues_AttributeId_StringValue and _AttributeId_DateTimeValue (above
        // and below) serve them. Plan coverage: MetaverseObjectAttributeValuePartialIndexDatabaseTests.
        foreach (var column in new[]
                 {
                     nameof(MetaverseObjectAttributeValue.IntValue),
                     nameof(MetaverseObjectAttributeValue.LongValue),
                     nameof(MetaverseObjectAttributeValue.DecimalValue),
                     nameof(MetaverseObjectAttributeValue.GuidValue),
                     nameof(MetaverseObjectAttributeValue.ReferenceValueId),
                     nameof(MetaverseObjectAttributeValue.UnresolvedReferenceValueId)
                 })
        {
            modelBuilder.Entity<MetaverseObjectAttributeValue>()
                .HasIndex(column)
                .HasFilter($"\"{column}\" IS NOT NULL");
        }

        // ConnectedSystemObjectAttributeValue: composite index for CSO attribute lookups
        // Uses shadow property "ConnectedSystemObjectId" created by EF convention
        modelBuilder.Entity<ConnectedSystemObjectAttributeValue>()
            .HasIndex("ConnectedSystemObjectId", "AttributeId")
            .HasDatabaseName("IX_ConnectedSystemObjectAttributeValues_CsoId_AttributeId");

        // The referenced object's foreign key, partial (ReferenceValueId IS NOT NULL) (#2868). Only a reference value has
        // an id, so a whole index held a NULL entry for every other value row, which every import COPY and optimistic
        // export apply paid to maintain. Every reader compares the column with = or = ANY, or joins on it: reference
        // recall's and reconciliation's probes by id, synchronisation's question of which candidates name an object on
        // the page, the clean-up when a referenced object is deleted, and PostgreSQL's foreign-key check on that delete
        // (WHERE $1 = col), run once per object deleted. Each implies IS NOT NULL, so the planner still proves the partial
        // index applies; the readers asking for ReferenceValueId IS NULL ask for outstanding references, which the two
        // partial indexes on outstanding values below serve. Plan coverage:
        // ConnectedSystemObjectAttributeValueReferenceIndexDatabaseTests.
        modelBuilder.Entity<ConnectedSystemObjectAttributeValue>()
            .HasIndex(av => av.ReferenceValueId)
            .HasDatabaseName("IX_ConnectedSystemObjectAttributeValues_ReferenceValueId")
            .HasFilter("\"ReferenceValueId\" IS NOT NULL");

        // No index on the reference text by itself (#2871). A value keeps the text it was imported as once it resolves, so
        // IX_ConnectedSystemObjectAttributeValues_UnresolvedReferenceValue, partial only on the text being present, held a
        // DN per group membership ever imported (about 10 million at 500,000 objects), maintained by every import COPY and
        // every optimistic export apply, for one reader: reconciliation's probe finding a resolved member by its exact DN
        // (ReconciliationProbeValuesSql, the arm asked for case-exact reference attributes), which a change naming no
        // object needs (SyncEngine.ReferenceRowMatches). The planner now loads such a change's pair in full, as it already
        // did on case-insensitive attributes, so every reader of the text wants outstanding values only
        // (ReferenceValueId IS NULL), and two partial indexes hold exactly those: IX_..._CsoId_Unresolved below, by
        // object, and the raw-SQL IX_CsoAttrVal_Lower_UnresolvedRef (migration 20260322150822), by lowered text, which
        // both string arms of the probe seek (the exact arm then compares exactly). Narrowed to outstanding values instead,
        // it would have held the same rows as those two a third time. Dropping it, measured by
        // ConnectedSystemObjectAttributeValueCopyBenchmarkDatabaseTests (about a million values, 400,000 of them resolved
        // memberships): an import COPY about 10% faster (median 26.9 s to 24.2 s), its write-ahead log about 11% smaller,
        // and 16.8 MB less index. Plan coverage: ConnectedSystemObjectAttributeValueReferenceIndexDatabaseTests.

        // Partial index on the values still unresolved, by object (#959). A value that resolves keeps its imported text,
        // so on a large directory most reference values hold text; this holds only the values whose reference is still
        // missing, so the Connected System page's signpost, the Connector Space's filter and its per-row count read a
        // handful of rows rather than every membership. Its cost is one entry per value an import leaves unresolved,
        // removed again when the value resolves.
        modelBuilder.Entity<ConnectedSystemObjectAttributeValue>()
            .HasIndex(["ConnectedSystemObjectId"], "IX_ConnectedSystemObjectAttributeValues_CsoId_Unresolved")
            .HasFilter("\"UnresolvedReferenceValue\" IS NOT NULL AND \"ReferenceValueId\" IS NULL");

        // Composite index on (AttributeId, StringValue) — speeds up the target-side join in the
        // fixup query where UnresolvedReferenceValue is matched against the secondary external ID
        // attribute value (StringValue) for a known AttributeId.
        modelBuilder.Entity<ConnectedSystemObjectAttributeValue>()
            .HasIndex(av => new { av.AttributeId, av.StringValue })
            .HasDatabaseName("IX_ConnectedSystemObjectAttributeValues_AttributeId_StringValue")
            .HasFilter("\"StringValue\" IS NOT NULL");

        // Composite indexes on (AttributeId, <typed value>) for the External ID data types other than text (#2705). A Delta
        // Import looks up only the External IDs each page returns, one statement per page, and must find each through an
        // index keyed on the value sought; without these a GUID anchor (a directory's objectGUID or entryUUID) or a numeric
        // one reads every attribute value of the Connected System, which costs what loading every External ID did. Partial
        // (value IS NOT NULL), like the text and date indexes, so each holds only the values of its own type.
        modelBuilder.Entity<ConnectedSystemObjectAttributeValue>()
            .HasIndex(av => new { av.AttributeId, av.GuidValue })
            .HasDatabaseName("IX_ConnectedSystemObjectAttributeValues_AttributeId_GuidValue")
            .HasFilter("\"GuidValue\" IS NOT NULL");

        modelBuilder.Entity<ConnectedSystemObjectAttributeValue>()
            .HasIndex(av => new { av.AttributeId, av.IntValue })
            .HasDatabaseName("IX_ConnectedSystemObjectAttributeValues_AttributeId_IntValue")
            .HasFilter("\"IntValue\" IS NOT NULL");

        modelBuilder.Entity<ConnectedSystemObjectAttributeValue>()
            .HasIndex(av => new { av.AttributeId, av.LongValue })
            .HasDatabaseName("IX_ConnectedSystemObjectAttributeValues_AttributeId_LongValue")
            .HasFilter("\"LongValue\" IS NOT NULL");

        modelBuilder.Entity<ConnectedSystemObjectAttributeValue>()
            .HasIndex(av => new { av.AttributeId, av.DecimalValue })
            .HasDatabaseName("IX_ConnectedSystemObjectAttributeValues_AttributeId_DecimalValue")
            .HasFilter("\"DecimalValue\" IS NOT NULL");

        // Composite index on (AttributeId, DateTimeValue) — the Temporal Scope Reconciler's candidate
        // pre-filter (issue #892) selects CSOs whose date attribute value falls in a boundary-crossing
        // range for a known AttributeId, e.g. WHERE AttributeId = @dateAttr AND DateTimeValue >= @lo
        // AND DateTimeValue < @hi. Partial (DateTimeValue IS NOT NULL) to keep it small.
        modelBuilder.Entity<ConnectedSystemObjectAttributeValue>()
            .HasIndex(av => new { av.AttributeId, av.DateTimeValue })
            .HasDatabaseName("IX_ConnectedSystemObjectAttributeValues_AttributeId_DateTimeValue")
            .HasFilter("\"DateTimeValue\" IS NOT NULL");

        // Composite index on (AttributeId, DateTimeValue) for the outbound (MVO export) lane of the
        // Temporal Scope Reconciler (issue #892); mirrors the CSO index above. Supersedes the bare
        // [Index(DateTimeValue)] on the entity for this equality-then-range access pattern.
        modelBuilder.Entity<MetaverseObjectAttributeValue>()
            .HasIndex(mav => new { mav.AttributeId, mav.DateTimeValue })
            .HasDatabaseName("IX_MetaverseObjectAttributeValues_AttributeId_DateTimeValue")
            .HasFilter("\"DateTimeValue\" IS NOT NULL");

        // Partial index on the Temporal Scope Reconciler flag (issue #892). The sync engine drains flagged
        // Metaverse Objects into export re-evaluation each run (WHERE "ScopeReviewPending" = true); flags are
        // rare (O(transitions)), so a partial index keeps that scan O(flagged) rather than O(all MVOs).
        modelBuilder.Entity<MetaverseObject>()
            .HasIndex(mvo => mvo.ScopeReviewPending)
            .HasDatabaseName("IX_MetaverseObjects_ScopeReviewPending")
            .HasFilter("\"ScopeReviewPending\"");

        // What a write outside synchronisation changed on the object (#2615), a document the review reads and the guarded
        // clear nulls; nothing queries into it, so it is a plain string column of jsonb type, as the SCIM store's are.
        modelBuilder.Entity<MetaverseObject>()
            .Property(mvo => mvo.UnsynchronisedChangesJson)
            .HasColumnType("jsonb");

        // Partial index on the Metaverse-Derived Attribute Flow mark (#1750). Delta synchronisation selects a Connected
        // System's objects that are new, changed, OR marked (WHERE "ConnectedSystemId" = @cs AND ... OR
        // "DerivedInputChangePending"); marks are rare and cleared once processed, so keying the partial index on
        // ConnectedSystemId keeps the marked arm of that OR an O(marked) index scan rather than O(all CSOs). Mirrors
        // IX_MetaverseObjects_ScopeReviewPending above.
        modelBuilder.Entity<ConnectedSystemObject>()
            .HasIndex(cso => cso.ConnectedSystemId)
            .HasDatabaseName("IX_ConnectedSystemObjects_ConnectedSystemId_DerivedInputChangePending")
            .HasFilter("\"DerivedInputChangePending\"");

        // Partial index on the synchronisation-pending mark (#2092). Delta synchronisation selects a Connected System's
        // objects that are marked OR new OR changed since the watermark; the mark is cleared once processed, so at rest
        // it is set only on what the next synchronisation still has to process, and keying the partial index on
        // ConnectedSystemId keeps that arm of the OR an O(marked) index scan.
        modelBuilder.Entity<ConnectedSystemObject>()
            .HasIndex(cso => cso.ConnectedSystemId, "IX_ConnectedSystemObjects_ConnectedSystemId_SynchronisationPending")
            .HasFilter("\"SynchronisationPending\"");

        // Partial index on the shared-match record (#3334): a Delta Synchronisation looks up the objects of its Connected
        // System that share a record with an object it selects. Set only on objects an ambiguous match left unjoined.
        modelBuilder.Entity<ConnectedSystemObject>()
            .HasIndex(cso => new { cso.ConnectedSystemId, cso.SharedMatchMetaverseObjectId },
                "IX_ConnectedSystemObjects_ConnectedSystemId_SharedMatchMetaverseObjectId")
            .HasFilter("\"SharedMatchMetaverseObjectId\" IS NOT NULL");

        // Partial index on the Temporal Scope Reconciler's flag (#892), the third marked arm of Delta Synchronisation's
        // OR. The reconciler flags only objects whose scope the clock has moved, and the synchronisation that
        // re-evaluates one clears it, so keying on ConnectedSystemId keeps the arm an O(flagged) index scan.
        modelBuilder.Entity<ConnectedSystemObject>()
            .HasIndex(cso => cso.ConnectedSystemId, "IX_ConnectedSystemObjects_ConnectedSystemId_ScopeReviewPending")
            .HasFilter("\"ScopeReviewPending\"");

        // Delta sync performance: composite index for timestamp-based queries
        // These enable efficient filtering by ConnectedSystemId + LastUpdated/Created
        // which is used in GetConnectedSystemObjectsModifiedSinceAsync
        modelBuilder.Entity<ConnectedSystemObject>()
            .HasIndex(cso => new { cso.ConnectedSystemId, cso.LastUpdated })
            .HasDatabaseName("IX_ConnectedSystemObjects_ConnectedSystemId_LastUpdated");

        modelBuilder.Entity<ConnectedSystemObject>()
            .HasIndex(cso => new { cso.ConnectedSystemId, cso.Created })
            .HasDatabaseName("IX_ConnectedSystemObjects_ConnectedSystemId_Created");

        // ConnectedSystemObject: filtered unique index backing the "at most one CSO per (Connected System,
        // Metaverse Object)" join invariant. The sync engine's EstablishJoinAsync already enforces this at the
        // application layer; this index backs the same invariant at the database level so no non-engine write
        // path (raw SQL, a future connector, manual data fixes) can join a second CSO in the same Connected
        // System to the same Metaverse Object. The filter excludes unjoined CSOs (MetaverseObjectId IS NULL),
        // which must not collide with each other.
        modelBuilder.Entity<ConnectedSystemObject>()
            .HasIndex(cso => new { cso.ConnectedSystemId, cso.MetaverseObjectId })
            .IsUnique()
            .HasFilter("\"MetaverseObjectId\" IS NOT NULL")
            .HasDatabaseName("IX_ConnectedSystemObjects_ConnectedSystemId_MetaverseObjectId_Unique");

        // Export rule coverage (#2826): which export rules cover an object they do not manage. Live data, so it goes with
        // the object and with the rule; the composite key is the lookup a page makes by object, and the rule index serves
        // a rule's deletion.
        modelBuilder.Entity<ExportRuleCoverage>()
            .HasKey(coverage => new { coverage.ConnectedSystemObjectId, coverage.SyncRuleId });
        modelBuilder.Entity<ExportRuleCoverage>()
            .HasOne<ConnectedSystemObject>()
            .WithMany()
            .HasForeignKey(coverage => coverage.ConnectedSystemObjectId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ExportRuleCoverage>()
            .HasOne<SyncRule>()
            .WithMany()
            .HasForeignKey(coverage => coverage.SyncRuleId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ExportRuleCoverage>()
            .HasIndex(coverage => coverage.SyncRuleId)
            .HasDatabaseName("IX_ExportRuleCoverages_SyncRuleId");

        // Durable join record (#348): the Synchronisation Rule that projected, provisioned or joined the object.
        // SetNull on rule deletion so the object survives and JoinSyncRuleName still names the rule. No navigation:
        // nothing loads the rule through the object, and the object graph stays as light as it was.
        modelBuilder.Entity<ConnectedSystemObject>()
            .HasOne<SyncRule>()
            .WithMany()
            .HasForeignKey(cso => cso.JoinSyncRuleId)
            .OnDelete(DeleteBehavior.SetNull);

        // Partial for the same reason as IX_PendingExports_ProvisioningSyncRuleId: the index exists so deleting a
        // Synchronisation Rule does not scan every Connected System Object to null the column, and unjoined objects
        // (most of a large Connector Space) are never rows that delete has to visit.
        modelBuilder.Entity<ConnectedSystemObject>()
            .HasIndex(cso => cso.JoinSyncRuleId)
            .HasDatabaseName("IX_ConnectedSystemObjects_JoinSyncRuleId")
            .HasFilter("\"JoinSyncRuleId\" IS NOT NULL");

        // Join provenance (#2052): the Object Matching Rule that found the object's Metaverse Object. SetNull on rule
        // deletion for the JoinSyncRuleId reason (the object survives, and JoinMatchValue still says what it matched
        // on), and partially indexed for the same reason: deleting a rule must not scan the whole Connector Space.
        modelBuilder.Entity<ConnectedSystemObject>()
            .HasOne<ObjectMatchingRule>()
            .WithMany()
            .HasForeignKey(cso => cso.JoinObjectMatchingRuleId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<ConnectedSystemObject>()
            .HasIndex(cso => cso.JoinObjectMatchingRuleId)
            .HasDatabaseName("IX_ConnectedSystemObjects_JoinObjectMatchingRuleId")
            .HasFilter("\"JoinObjectMatchingRuleId\" IS NOT NULL");

        // The Partition an object is in. SetNull because a hierarchy refresh removes a Partition the directory no
        // longer holds, and that must neither fail (NO ACTION refused the delete with 23503 while any object still
        // named the Partition, failing the whole refresh) nor delete the objects: whether an object has gone from the
        // directory is deletion detection's decision, not the refresh's (#2723).
        modelBuilder.Entity<ConnectedSystemObject>()
            .HasOne(cso => cso.Partition)
            .WithMany()
            .HasForeignKey(cso => cso.PartitionId)
            .OnDelete(DeleteBehavior.SetNull);

        // Additional performance indexes for worker task queue processing
        // Optimises GetNextWorkerTaskAsync and GetNextWorkerTasksToProcessAsync queries
        modelBuilder.Entity<WorkerTask>()
            .HasIndex(wt => new { wt.Status, wt.Timestamp })
            .HasDatabaseName("IX_WorkerTasks_Status_Timestamp");

        // Performance index for activity audit trail queries
        // Optimises timestamp-based activity lookups
        modelBuilder.Entity<Activity>()
            .HasIndex(a => a.Created)
            .HasDatabaseName("IX_Activities_Created")
            .IsDescending(true);

        // Performance index for Metaverse Object deletion (issue #993): every MVO delete nulls
        // Activities.MetaverseObjectId to preserve audit history, and without this index that
        // UPDATE sequentially scans the Activities table once per deletion batch.
        modelBuilder.Entity<Activity>()
            .HasIndex(a => a.MetaverseObjectId)
            .HasDatabaseName("IX_Activities_MetaverseObjectId");

        // Security audit events (issue #500): aggregated failed-authentication rows are upserted by matching on
        // (TargetType, ApiKeyPrefix, ClientIpAddress, SecurityEventReason, AggregationWindowStart). The partial
        // unique index (scoped to rows that actually carry a window, via HasFilter) makes the increment-or-insert
        // upsert in SecurityAuditServer race-safe: a concurrent insert for the same window bucket hits this
        // constraint instead of creating a duplicate row. ApiKeyPrefix/ClientIpAddress are normalised to "" rather
        // than left null for aggregated rows specifically because Postgres unique indexes treat NULLs as distinct
        // from one another, which would defeat deduplication for every failure with no key prefix (SSO access
        // token and interactive sign-in failures); see Activity.ApiKeyPrefix and Activity.ClientIpAddress for the normalisation contract.
        modelBuilder.Entity<Activity>()
            .HasIndex(a => new { a.TargetType, a.ApiKeyPrefix, a.ClientIpAddress, a.SecurityEventReason, a.AggregationWindowStart })
            .IsUnique()
            .HasFilter("\"AggregationWindowStart\" IS NOT NULL")
            .HasDatabaseName("IX_Activities_SecurityAggregation_Unique");

        // SCIM summary Activities (#124, D17): one row per (Connected System, key, 15-minute window), added to by every
        // flush of the web tier's request tallies. The partial unique index makes the add-or-create race-safe across
        // concurrent flushes, exactly as the index above does for failed authentication. Scoped by target type, since
        // the key column (InitiatedById) means something else on every other Activity. A SCIM row leaves ApiKeyPrefix
        // null, so the index above, which treats NULLs as distinct, never matches it. The key leads, not the Connected
        // System: EF treats an index led by a foreign key as covering that key, filter or not, and would drop
        // IX_Activities_ConnectedSystemId, which every other Activity's lookups need.
        modelBuilder.Entity<Activity>()
            .HasIndex(a => new { a.InitiatedById, a.ConnectedSystemId, a.AggregationWindowStart })
            .IsUnique()
            .HasFilter("\"TargetType\" = 26 AND \"AggregationWindowStart\" IS NOT NULL")
            .HasDatabaseName("IX_Activities_ScimRequestAggregation_Unique");

        // Supports the security-event retention cleanup (TargetType == Authentication && Created < cutoff) and the
        // Activities list/API filter by target type over a time range.
        modelBuilder.Entity<Activity>()
            .HasIndex(a => new { a.TargetType, a.Created })
            .HasDatabaseName("IX_Activities_TargetType_Created");

        // Schedule attribution on Activities (issue #1196). The Operations History Schedule filter narrows on the
        // denormalised ScheduledByScheduleId, and the Schedule Execution drill-downs select on ScheduleExecutionId,
        // which carried no index at all; without both, either query sequential-scans the whole Activities table.
        modelBuilder.Entity<Activity>()
            .HasIndex(a => a.ScheduledByScheduleId)
            .HasDatabaseName("IX_Activities_ScheduledByScheduleId");

        modelBuilder.Entity<Activity>()
            .HasIndex(a => a.ScheduleExecutionId)
            .HasDatabaseName("IX_Activities_ScheduleExecutionId");

        // Follow-ups of a Run Profile Execution Item (#2668): the item page and the causality views read an item's
        // follow-up Activities by this column. Partial, because almost every Activity has no such parent.
        modelBuilder.Entity<Activity>()
            .HasIndex(a => a.ParentRunProfileExecutionItemId)
            .HasFilter("\"ParentRunProfileExecutionItemId\" IS NOT NULL")
            .HasDatabaseName("IX_Activities_ParentRunProfileExecutionItemId");

        // Children of an Activity: an Activity page's child list and counts, a password change's delivery outcomes, and
        // what became of a queued Exchange change (#2021, Phase 6) all read by this column. Partial, because most
        // Activities are top level.
        modelBuilder.Entity<Activity>()
            .HasIndex(a => a.ParentActivityId)
            .HasFilter("\"ParentActivityId\" IS NOT NULL")
            .HasDatabaseName("IX_Activities_ParentActivityId");

        // Sync outcome indexes for RPEI detail loading and aggregate stats queries
        modelBuilder.Entity<ActivityRunProfileExecutionItemSyncOutcome>()
            .HasIndex(o => o.ActivityRunProfileExecutionItemId)
            .HasDatabaseName("IX_ActivityRunProfileExecutionItemSyncOutcomes_ActivityRunProfileExecutionItemId");

        modelBuilder.Entity<ActivityRunProfileExecutionItemSyncOutcome>()
            .HasIndex(o => new { o.ActivityRunProfileExecutionItemId, o.OutcomeType })
            .HasDatabaseName("IX_ActivityRunProfileExecutionItemSyncOutcomes_RpeiId_OutcomeType");

        // Causal provenance (#1223). The effect side cascades from the Run Profile Execution Item, so purging an
        // Activity takes its edges with it; the cause side is deliberately unconstrained scalars so purging a cause
        // leaves intact the edge that records it was once the cause. See the CausalEdge type remarks.
        modelBuilder.Entity<CausalEdge>()
            .HasOne(e => e.EffectRunProfileExecutionItem)
            .WithMany()
            .HasForeignKey(e => e.EffectRunProfileExecutionItemId)
            .OnDelete(DeleteBehavior.Cascade)
            .HasConstraintName("FK_CausalEdges_ActivityRunProfileExecutionItems");

        // Traversal runs in both directions (upward in Phase 1, downward in Phase 2), so both ends are indexed;
        // an index that serves one direction and table-scans the other fails half of what this feature is for.
        modelBuilder.Entity<CausalEdge>()
            .HasIndex(e => e.EffectRunProfileExecutionItemId)
            .HasDatabaseName("IX_CausalEdges_EffectRunProfileExecutionItemId");

        modelBuilder.Entity<CausalEdge>()
            .HasIndex(e => e.CauseRunProfileExecutionItemId)
            .HasDatabaseName("IX_CausalEdges_CauseRunProfileExecutionItemId");

        modelBuilder.Entity<CausalEdge>()
            .HasIndex(e => e.CauseMetaverseObjectId)
            .HasDatabaseName("IX_CausalEdges_CauseMetaverseObjectId");

        // The export cycle a confirmation names (#1811): the downward walk reaches a confirming import through it, and
        // Phase 1's upward walk reaches an export through it. Filtered because most edges name no Pending Export.
        modelBuilder.Entity<CausalEdge>()
            .HasIndex(e => e.CausePendingExportId)
            .HasDatabaseName("IX_CausalEdges_CausePendingExportId")
            .HasFilter(@"""CausePendingExportId"" IS NOT NULL");

        // Ambiguous match candidates (#2052): cascade with the Activity item that reports them, as a causal edge's
        // effect side does; the candidate itself is snapshot scalars with no foreign key, so a candidate deleted to
        // resolve the ambiguity still reads. Read by item, so indexed by item.
        modelBuilder.Entity<ActivityRunProfileExecutionItemMatchCandidate>()
            .HasOne(c => c.ActivityRunProfileExecutionItem)
            .WithMany()
            .HasForeignKey(c => c.ActivityRunProfileExecutionItemId)
            .OnDelete(DeleteBehavior.Cascade)
            .HasConstraintName("FK_MatchCandidates_ActivityRunProfileExecutionItems");

        modelBuilder.Entity<ActivityRunProfileExecutionItemMatchCandidate>()
            .HasIndex(c => c.ActivityRunProfileExecutionItemId)
            .HasDatabaseName("IX_ActivityRunProfileExecutionItemMatchCandidates_RpeiId");

        // Configuration change preview (#827). All three tables hang off the preview's Activity and cascade from it,
        // so the existing history-retention housekeeping removes preview results with the Activity that owns them;
        // no separate cleanup, and no way for preview data (which holds attribute values) to outlive its retention.
        modelBuilder.Entity<ConfigurationChangePreview>(preview =>
        {
            // The Activity id IS the preview's key: a preview and its Activity are one thing, and sharing the key
            // makes the 1:1 unenforceable-by-accident rather than merely conventional.
            preview.HasKey(p => p.ActivityId);

            preview.HasOne(p => p.Activity)
                .WithOne()
                .HasForeignKey<ConfigurationChangePreview>(p => p.ActivityId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ConfigurationChangePreviewGroup>(group =>
        {
            group.HasOne(g => g.Preview)
                .WithMany(p => p.Groups)
                .HasForeignKey(g => g.ActivityId)
                .OnDelete(DeleteBehavior.Cascade);

            // The summary landing view reads every group for one preview, ordered by size.
            group.HasIndex(g => g.ActivityId)
                .HasDatabaseName("IX_ConfigurationChangePreviewGroups_ActivityId");
        });

        modelBuilder.Entity<ConfigurationChangePreviewDelta>(delta =>
        {
            delta.HasOne(d => d.Preview)
                .WithMany(p => p.Deltas)
                .HasForeignKey(d => d.ActivityId)
                .OnDelete(DeleteBehavior.Cascade);

            delta.HasOne(d => d.Group)
                .WithMany(g => g.Deltas)
                .HasForeignKey(d => d.GroupId)
                .OnDelete(DeleteBehavior.Cascade);

            // Drill-down is always "the rows of one group of one preview", server-side paginated.
            delta.HasIndex(d => new { d.ActivityId, d.GroupId })
                .HasDatabaseName("IX_ConfigurationChangePreviewDeltas_ActivityId_GroupId");

            // Filtering a preview by transition type without picking a group ("show me everything that would be
            // disconnected") is the other access path, and it must not degrade into a scan of every delta row.
            delta.HasIndex(d => new { d.ActivityId, d.TransitionType })
                .HasDatabaseName("IX_ConfigurationChangePreviewDeltas_ActivityId_TransitionType");
        });

        // The objects an ambiguous row predicts it would find (#2052): owned by the row and cascading from it, so they
        // leave with the preview like everything else here.
        modelBuilder.Entity<ConfigurationChangePreviewDeltaMatchCandidate>(candidate =>
        {
            candidate.HasOne(c => c.ConfigurationChangePreviewDelta)
                .WithMany(d => d.MatchCandidates)
                .HasForeignKey(c => c.ConfigurationChangePreviewDeltaId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("FK_PreviewDeltaMatchCandidates_ConfigurationChangePreviewDeltas");

            candidate.HasIndex(c => c.ConfigurationChangePreviewDeltaId)
                .HasDatabaseName("IX_PreviewDeltaMatchCandidates_ConfigurationChangePreviewDeltaId");
        });

        // Performance index for Metaverse Object deletion automation
        // Optimises GetMetaverseObjectsEligibleForDeletionAsync queries
        // Uses string-based column name to reference the shadow foreign key property "TypeId"
        modelBuilder.Entity<MetaverseObject>()
            .HasIndex(new[] { nameof(MetaverseObject.Origin), "TypeId", nameof(MetaverseObject.LastConnectorDisconnectedDate) })
            .HasDatabaseName("IX_MetaverseObjects_Origin_Type_LastDisconnected");

        // Performance index for Metaverse Object Type lookups
        // Optimises name-based type lookups with deletion rule filtering
        modelBuilder.Entity<MetaverseObjectType>()
            .HasIndex(mot => new { mot.Name, mot.DeletionRule })
            .HasDatabaseName("IX_MetaverseObjectTypes_Name_DeletionRule");

        // Note: Indexes on foreign key columns (ConnectedSystemId, SourceCsoId) are automatically created by Npgsql,
        // so we don't need explicit HasIndex() definitions for those.

        // ---------------------------------------------------------------------------------------------------------
        // Scheduling entities
        // ---------------------------------------------------------------------------------------------------------

        // Schedule -> ScheduleStep relationship (cascade delete steps when schedule is deleted)
        modelBuilder.Entity<Schedule>()
            .HasMany(s => s.Steps)
            .WithOne(st => st.Schedule)
            .HasForeignKey(st => st.ScheduleId)
            .OnDelete(DeleteBehavior.Cascade);

        // Schedule -> ScheduleExecution relationship (cascade delete executions when schedule is deleted)
        modelBuilder.Entity<Schedule>()
            .HasMany(s => s.Executions)
            .WithOne(e => e.Schedule)
            .HasForeignKey(e => e.ScheduleId)
            .OnDelete(DeleteBehavior.Cascade);

        // WorkerTask -> ScheduleExecution relationship (set null when execution is deleted)
        modelBuilder.Entity<WorkerTask>()
            .HasOne(wt => wt.ScheduleExecution)
            .WithMany()
            .HasForeignKey(wt => wt.ScheduleExecutionId)
            .OnDelete(DeleteBehavior.SetNull);

        // #3272: a Schedule's name is unique, ignoring case and leading or trailing spaces, so a script that names one
        // always finds exactly one. An expression index on lower(btrim("Name")), NameIndexes.Schedules, which EF cannot
        // model; the UniqueConnectedSystemSyncRuleAndScheduleNames migration creates it as raw SQL, in place of the
        // exact-match IX_Schedules_Name this model used to declare. The server checks first (UniqueNames), so the index
        // only decides a race, which SaveChanges reports as a NameNotUniqueException.

        // Index for finding due schedules efficiently
        modelBuilder.Entity<Schedule>()
            .HasIndex(s => new { s.IsEnabled, s.NextRunTime })
            .HasDatabaseName("IX_Schedules_IsEnabled_NextRunTime");

        // Index for schedule step ordering
        modelBuilder.Entity<ScheduleStep>()
            .HasIndex(st => new { st.ScheduleId, st.StepIndex })
            .HasDatabaseName("IX_ScheduleSteps_ScheduleId_StepIndex");

        // Index for active executions lookup
        modelBuilder.Entity<ScheduleExecution>()
            .HasIndex(se => new { se.Status, se.QueuedAt })
            .HasDatabaseName("IX_ScheduleExecutions_Status_QueuedAt");

        // Index for a Schedule's most recent execution. The Schedules list projects each Schedule's last execution
        // via a correlated "order by QueuedAt descending, take one" subquery; this composite index makes each of
        // those an index-backed LIMIT 1 rather than a sort over every execution the Schedule has ever had.
        modelBuilder.Entity<ScheduleExecution>()
            .HasIndex(se => new { se.ScheduleId, se.QueuedAt })
            .HasDatabaseName("IX_ScheduleExecutions_ScheduleId_QueuedAt");

        // The two task types naming a Synchronisation Rule share one column for it (#2826).
        modelBuilder.Entity<DeleteSyncRuleWorkerTask>().Property(t => t.SyncRuleId).HasColumnName("SyncRuleId");
        modelBuilder.Entity<RecallExportMappingValuesWorkerTask>().Property(t => t.SyncRuleId).HasColumnName("SyncRuleId");

        // Index for worker tasks by schedule execution
        modelBuilder.Entity<WorkerTask>()
            .HasIndex(wt => wt.ScheduleExecutionId)
            .HasDatabaseName("IX_WorkerTasks_ScheduleExecutionId");

        // ---------------------------------------------------------------------------------------------------------
        // Configuration ownership (issue #1477)
        // ---------------------------------------------------------------------------------------------------------
        // Each relationship below is containment: the child has no meaning once its owner is gone. They were all
        // left to convention, and because every one of these foreign keys is optional, the convention is
        // ClientSetNull, which becomes NO ACTION in the database. That is wrong twice over. It orphans child rows
        // whenever the owner is deleted outside a change-tracked graph, and it makes the factory reset's
        // "DELETE ... WHERE ""BuiltIn"" = false" statements fail with 23503 for any custom object holding the child
        // rows it ordinarily holds; since the whole wipe is one transaction, the reset then rolls back entirely.
        // DeletePathForeignKeyCoverageTests asserts this property across the whole schema, so a child table added
        // later cannot silently reintroduce the fault.

        // A Predefined Search owns its top-level criteria groups; a group is how the search filters.
        modelBuilder.Entity<PredefinedSearch>()
            .HasMany(ps => ps.CriteriaGroups)
            .WithOne()
            .HasForeignKey(g => g.PredefinedSearchId)
            .OnDelete(DeleteBehavior.Cascade);

        // A Metaverse Object Type has at most one default search (#3401). The second index is the foreign key's own,
        // which EF Core would otherwise drop in favour of the filtered one, although that covers only the defaults.
        modelBuilder.Entity<PredefinedSearch>()
            .HasIndex(["MetaverseObjectTypeId"], NameIndexes.PredefinedSearchDefault)
            .IsUnique()
            .HasFilter("\"IsDefaultForMetaverseObjectType\"");
        modelBuilder.Entity<PredefinedSearch>()
            .HasIndex("MetaverseObjectTypeId");

        // Everything that deletes a Metaverse Attribute clears the default sort by it first, direction included; a path
        // that forgets is refused rather than leaving half a sort behind.
        modelBuilder.Entity<PredefinedSearch>()
            .HasOne(ps => ps.DefaultSortAttribute)
            .WithMany()
            .HasForeignKey(ps => ps.DefaultSortAttributeId)
            .OnDelete(DeleteBehavior.Restrict);

        // A criterion names a Metaverse Attribute or a date of the Metaverse Object, never both and never neither
        // (CK_PredefinedSearchCriteria_OneAttributeOrDate). The attribute foreign key is optional for that reason, so the
        // cascade is spelled out: deleting an attribute still deletes the criteria that filter on it.
        modelBuilder.Entity<PredefinedSearchCriteria>()
            .HasOne(c => c.MetaverseAttribute)
            .WithMany()
            .HasForeignKey(c => c.MetaverseAttributeId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<PredefinedSearchCriteria>()
            .ToTable(t => t.HasCheckConstraint(
                "CK_PredefinedSearchCriteria_OneAttributeOrDate",
                "(\"MetaverseAttributeId\" IS NOT NULL)::int + (\"ObjectProperty\" IS NOT NULL)::int = 1"));

        // A criteria group owns its nested groups. Without this the cascade above stops at the top level and a
        // nested group holds the whole delete up.
        modelBuilder.Entity<PredefinedSearchCriteriaGroup>()
            .HasMany(g => g.ChildGroups)
            .WithOne(g => g.ParentGroup)
            .HasForeignKey(g => g.ParentGroupId)
            .OnDelete(DeleteBehavior.Cascade);

        // A criteria group owns its criteria.
        modelBuilder.Entity<PredefinedSearchCriteriaGroup>()
            .HasMany(g => g.Criteria)
            .WithOne()
            .HasForeignKey(c => c.PredefinedSearchCriteriaGroupId)
            .OnDelete(DeleteBehavior.Cascade);

        // A Container owns the Containers discovered beneath it. Exactly the nested-group case above, and it bit
        // the same way: deleting a Connected System removes its Containers with one statement keyed on PartitionId,
        // but a Container discovered below another carries no PartitionId of its own, so that statement deleted
        // the top of each branch and left every descendant pointing at a row that had just gone. PostgreSQL
        // refused on this foreign key and the whole delete rolled back, so a Connected System that had ever
        // imported a nested hierarchy could not be deleted at all.
        modelBuilder.Entity<ConnectedSystemContainer>()
            .HasMany(c => c.ChildContainers)
            .WithOne(c => c.ParentContainer)
            .HasForeignKey(c => c.ParentContainerId)
            .OnDelete(DeleteBehavior.Cascade);

        // A Partition owns the Containers discovered in it (#2744). Only a top-level Container carries PartitionId; the
        // ones beneath it carry only their parent, so the cascade above is what takes the rest of each branch. Left to
        // convention this was NO ACTION: a Partition deleted by a single statement was refused with 23503, and one
        // deleted through EF Core with its Containers loaded had their Partition cleared instead, leaving them behind
        // belonging to nothing. The hierarchy refresh deletes the Containers it removes explicitly (#2753), so it does
        // not depend on this; this is what makes every other delete of a Partition complete. Nothing else references a
        // Container, and PostgreSQL has no objection to a nested Container being reachable by two cascade paths.
        modelBuilder.Entity<ConnectedSystemPartition>()
            .HasMany(p => p.Containers)
            .WithOne(c => c.Partition)
            .HasForeignKey(c => c.PartitionId)
            .OnDelete(DeleteBehavior.Cascade);

        // A Synchronisation Rule owns its Attribute Flow mappings, and a mapping owns the sources it reads from.
        // Exactly the Predefined Search chain above, and it was wrong the same way: deleting a rule nulled these
        // rather than removing them, so every mapping and source of every deleted rule stayed behind belonging to
        // nothing. Nothing failed and nothing said so, because nulling the reference is what the convention asks
        // for. The collection-removal half of the same defect (#1550) is closed by the foreign key being
        // required (SyncRuleMapping.SyncRuleId is non-nullable), so severing a mapping from its rule deletes the
        // row rather than orphaning it.
        modelBuilder.Entity<SyncRule>()
            .HasMany(sr => sr.AttributeFlowRules)
            .WithOne(m => m.SyncRule!)
            .HasForeignKey(m => m.SyncRuleId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<SyncRuleMapping>()
            .HasMany(m => m.Sources)
            .WithOne()
            .HasForeignKey("SyncRuleMappingId")
            .OnDelete(DeleteBehavior.Cascade);

        // A Synchronisation Rule owns its top-level Scoping Criteria groups, a group owns the groups nested
        // inside it, and a group owns its criteria. All three levels have to cascade: a nested group hangs off its
        // parent rather than off the rule, so stopping at the top level would leave the delete blocked one level
        // deeper instead of at the top, which is precisely how the Container hierarchy above behaved.
        modelBuilder.Entity<SyncRule>()
            .HasMany(sr => sr.ObjectScopingCriteriaGroups)
            .WithOne()
            .HasForeignKey("SyncRuleId")
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<SyncRuleScopingCriteriaGroup>()
            .HasMany(g => g.ChildGroups)
            .WithOne(g => g.ParentGroup!)
            .HasForeignKey("ParentGroupId")
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<SyncRuleScopingCriteriaGroup>()
            .HasMany(g => g.Criteria)
            .WithOne()
            .HasForeignKey("SyncRuleScopingCriteriaGroupId")
            .OnDelete(DeleteBehavior.Cascade);

        // A connection criterion (#2021) names an Object Type of any Connected System, usually another system's than its
        // rule's own. Restrict, not cascade: silently dropping the criterion when that system is deleted would widen or
        // narrow the rule's scope with no review, so the deletion is refused while a criterion names one of its types.
        modelBuilder.Entity<SyncRuleScopingCriteria>()
            .HasOne(c => c.ConnectedObjectType)
            .WithMany()
            .HasForeignKey(c => c.ConnectedObjectTypeId)
            .OnDelete(DeleteBehavior.Restrict);

        // A Connector Definition owns the settings it declares.
        modelBuilder.Entity<ConnectorDefinition>()
            .HasMany(cd => cd.Settings)
            .WithOne()
            .OnDelete(DeleteBehavior.Cascade);

        // A Connector's identifier names its message catalogue, so two definitions may not claim the same one. Definitions
        // no Connector has declared an identifier for hold none, and any number of them may.
        modelBuilder.Entity<ConnectorDefinition>()
            .HasIndex(cd => cd.Identifier)
            .IsUnique()
            .HasFilter("\"Identifier\" IS NOT NULL");

        // An Example Data Set owns its values; the set is nothing but its values.
        modelBuilder.Entity<ExampleDataSet>()
            .HasMany(ds => ds.Values)
            .WithOne()
            .OnDelete(DeleteBehavior.Cascade);

        // An Example Data Template owns the Object Types it covers, each of which owns the attributes it
        // generates, each of which owns its weighted values. The whole chain has to cascade: stopping part way
        // down leaves the delete blocked one level deeper instead of at the top.
        modelBuilder.Entity<ExampleDataTemplate>()
            .HasMany(t => t.ObjectTypes)
            .WithOne()
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ExampleDataObjectType>()
            .HasMany(ot => ot.TemplateAttributes)
            .WithOne()
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ExampleDataTemplateAttribute>()
            .HasMany(ta => ta.WeightedStringValues)
            .WithOne()
            .OnDelete(DeleteBehavior.Cascade);

        // Unique Value Generation (#242, Phase 1).

        // SyncRuleMappingGeneration is a 1:0..1 extension of SyncRuleMapping; its presence is the discriminator
        // that makes a mapping a generated mapping (SyncRuleMapping.GetSourceType()). The unique index on the FK
        // is what makes it genuinely one-to-one rather than one-to-many; cascade delete removes the settings row
        // (and, through it, every value it generated) the moment the mapping goes, or the moment the mapping's
        // source type is changed away from generated and the row is removed by the application.
        modelBuilder.Entity<SyncRuleMappingGeneration>()
            .HasOne(g => g.SyncRuleMapping)
            .WithOne(m => m.Generation)
            .HasForeignKey<SyncRuleMappingGeneration>(g => g.SyncRuleMappingId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<SyncRuleMappingGeneration>()
            .HasIndex(g => g.SyncRuleMappingId)
            .IsUnique()
            .HasDatabaseName("IX_SyncRuleMappingGenerations_SyncRuleMappingId_Unique");

        // Deliberately no store-level defaults on the generation row. The table is new, so there are no existing
        // rows to backfill, and the CLR initialisers on SyncRuleMappingGeneration own the defaults. HasDefaultValue
        // would also be a trap here: EF Core sends the database default whenever a property holds its CLR default on
        // insert, so a flow created with "Never reuse a value" or Collision Remediation turned off, or a sequence
        // starting at 0, would silently be stored with the default instead.

        // SyncRuleMappingGenerationExclusion: composite key on (generation, excluded system), so a system can be
        // excluded at most once per flow (also enforced by SyncRuleMappingGenerationValidator). Both foreign keys
        // cascade: the exclusion means nothing once either side is gone, and a Connected System hangs off nothing
        // else that would block its own deletion here (ConnectedSystemRepository.DeleteConnectedSystemAsync
        // still deletes this table's rows by a statement of its own, ahead of the system row, in the style of
        // every other table that "hangs off a Connected System").
        modelBuilder.Entity<SyncRuleMappingGenerationExclusion>()
            .HasKey(e => new { e.SyncRuleMappingGenerationId, e.ConnectedSystemId });

        modelBuilder.Entity<SyncRuleMappingGenerationExclusion>()
            .HasOne(e => e.Generation)
            .WithMany(g => g.Exclusions)
            .HasForeignKey(e => e.SyncRuleMappingGenerationId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<SyncRuleMappingGenerationExclusion>()
            .HasOne(e => e.ConnectedSystem)
            .WithMany()
            .HasForeignKey(e => e.ConnectedSystemId)
            .OnDelete(DeleteBehavior.Cascade);

        // GeneratedValueSequence: exactly one of the two attribute FKs is populated (CK_GeneratedValueSequences_OneAttribute
        // below), so each gets its own filtered unique index rather than one composite index across both nullable
        // columns. Both FKs cascade: the counter belongs to the attribute and has no meaning once it is gone
        // (plan decision 3: "deleted only with the attribute", never with a mapping or rule). LastMovedBySyncRuleMappingId
        // is SetNull: it is advisory provenance ("which flow's start value last moved this counter"), and the
        // counter must survive the mapping being deleted just as it survives every other configuration change.
        modelBuilder.Entity<GeneratedValueSequence>()
            .HasOne(s => s.MetaverseAttribute)
            .WithMany()
            .HasForeignKey(s => s.MetaverseAttributeId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<GeneratedValueSequence>()
            .HasOne(s => s.ConnectedSystemObjectTypeAttribute)
            .WithMany()
            .HasForeignKey(s => s.ConnectedSystemObjectTypeAttributeId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<GeneratedValueSequence>()
            .HasOne(s => s.LastMovedBySyncRuleMapping)
            .WithMany()
            .HasForeignKey(s => s.LastMovedBySyncRuleMappingId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<GeneratedValueSequence>()
            .HasIndex(s => s.MetaverseAttributeId)
            .IsUnique()
            .HasFilter("\"MetaverseAttributeId\" IS NOT NULL")
            .HasDatabaseName("IX_GeneratedValueSequences_MetaverseAttributeId_Unique");

        modelBuilder.Entity<GeneratedValueSequence>()
            .HasIndex(s => s.ConnectedSystemObjectTypeAttributeId)
            .IsUnique()
            .HasFilter("\"ConnectedSystemObjectTypeAttributeId\" IS NOT NULL")
            .HasDatabaseName("IX_GeneratedValueSequences_ConnectedSystemObjectTypeAttributeId_Unique");

        // Exactly one of the two attribute references must be populated: a counter with neither means nothing,
        // and one with both would be ambiguous about which attribute it counts for.
        modelBuilder.Entity<GeneratedValueSequence>()
            .ToTable(t => t.HasCheckConstraint(
                "CK_GeneratedValueSequences_OneAttribute",
                "(\"MetaverseAttributeId\" IS NOT NULL)::int + (\"ConnectedSystemObjectTypeAttributeId\" IS NOT NULL)::int = 1"));

        // ConfigurationTestCase (#2055 Phase 4): a saved test case is configuration of what it covers, so each of its
        // three references cascades, and the case is deleted with its Attribute Flow, Synchronisation Rule or Object
        // Matching Rule. Exactly the reference its Kind covers is set (AttributeFlow and GeneratedValue an Attribute
        // Flow, Scope a Synchronisation Rule, ObjectMatchingRule an Object Matching Rule), so the runner can never meet
        // a case naming the wrong thing, or two things, whatever wrote the row.
        modelBuilder.Entity<ConfigurationTestCase>()
            .HasOne(c => c.SyncRuleMapping)
            .WithMany()
            .HasForeignKey(c => c.SyncRuleMappingId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ConfigurationTestCase>()
            .HasOne(c => c.SyncRule)
            .WithMany()
            .HasForeignKey(c => c.SyncRuleId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ConfigurationTestCase>()
            .HasOne(c => c.ObjectMatchingRule)
            .WithMany()
            .HasForeignKey(c => c.ObjectMatchingRuleId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ConfigurationTestCase>()
            .Property(c => c.Name)
            .HasMaxLength(ConfigurationTestCase.MaxNameLength);

        modelBuilder.Entity<ConfigurationTestCase>()
            .Property(c => c.Description)
            .HasMaxLength(ConfigurationTestCase.MaxDescriptionLength);

        // A case saved before connections were recorded (#2787) records none.
        modelBuilder.Entity<ConfigurationTestCase>()
            .Property(c => c.ConnectedObjectTypeIds)
            .HasDefaultValueSql("'{}'");

        modelBuilder.Entity<ConfigurationTestCase>()
            .ToTable(t => t.HasCheckConstraint(
                "CK_ConfigurationTestCases_CoversWhatItsKindTests",
                "(\"Kind\" IN (0, 1) AND \"SyncRuleMappingId\" IS NOT NULL AND \"SyncRuleId\" IS NULL AND \"ObjectMatchingRuleId\" IS NULL) OR " +
                "(\"Kind\" = 2 AND \"SyncRuleMappingId\" IS NULL AND \"SyncRuleId\" IS NOT NULL AND \"ObjectMatchingRuleId\" IS NULL) OR " +
                "(\"Kind\" = 3 AND \"SyncRuleMappingId\" IS NULL AND \"SyncRuleId\" IS NULL AND \"ObjectMatchingRuleId\" IS NOT NULL)"));

        // GeneratedValueAssignment: exactly one of the two (object, attribute) pairs must be populated, matching
        // whether the owning flow is an import or export mapping. All four owning-side FKs cascade: the
        // assignment is state, not history (plan decision 17), so it is removed the instant the object or the
        // generation row that produced it is removed.
        modelBuilder.Entity<GeneratedValueAssignment>()
            .HasOne(a => a.MetaverseObject)
            .WithMany()
            .HasForeignKey(a => a.MetaverseObjectId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<GeneratedValueAssignment>()
            .HasOne(a => a.MetaverseAttribute)
            .WithMany()
            .HasForeignKey(a => a.MetaverseAttributeId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<GeneratedValueAssignment>()
            .HasOne(a => a.ConnectedSystemObject)
            .WithMany()
            .HasForeignKey(a => a.ConnectedSystemObjectId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<GeneratedValueAssignment>()
            .HasOne(a => a.ConnectedSystemObjectTypeAttribute)
            .WithMany()
            .HasForeignKey(a => a.ConnectedSystemObjectTypeAttributeId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<GeneratedValueAssignment>()
            .HasOne(a => a.SyncRuleMappingGeneration)
            .WithMany()
            .HasForeignKey(a => a.SyncRuleMappingGenerationId)
            .OnDelete(DeleteBehavior.Cascade);

        // At most one live assignment per (object, attribute): the object either has JIM's current generated
        // value for that attribute, or it does not.
        modelBuilder.Entity<GeneratedValueAssignment>()
            .HasIndex(a => new { a.MetaverseObjectId, a.MetaverseAttributeId })
            .IsUnique()
            .HasFilter("\"MetaverseObjectId\" IS NOT NULL")
            .HasDatabaseName("IX_GeneratedValueAssignments_MvoId_AttributeId_Unique");

        modelBuilder.Entity<GeneratedValueAssignment>()
            .HasIndex(a => new { a.ConnectedSystemObjectId, a.ConnectedSystemObjectTypeAttributeId })
            .IsUnique()
            .HasFilter("\"ConnectedSystemObjectId\" IS NOT NULL")
            .HasDatabaseName("IX_GeneratedValueAssignments_CsoId_AttributeId_Unique");

        // Uniqueness across every live assignment for the attribute (plan decision 13): the losing side of a
        // concurrent run's INSERT draws the next candidate instead. Case-insensitive because generated values are
        // compared the way the directories JIM writes to compare them (FR 31); NormalisedValue is what carries
        // the lower-cased form. Two filtered indexes, mirroring the filtered pair above, because exactly one
        // attribute FK is ever populated per row.
        modelBuilder.Entity<GeneratedValueAssignment>()
            .HasIndex(a => new { a.MetaverseAttributeId, a.NormalisedValue })
            .IsUnique()
            .HasFilter("\"MetaverseAttributeId\" IS NOT NULL")
            .HasDatabaseName("IX_GeneratedValueAssignments_MvAttributeId_NormalisedValue_Unique");

        modelBuilder.Entity<GeneratedValueAssignment>()
            .HasIndex(a => new { a.ConnectedSystemObjectTypeAttributeId, a.NormalisedValue })
            .IsUnique()
            .HasFilter("\"ConnectedSystemObjectTypeAttributeId\" IS NOT NULL")
            .HasDatabaseName("IX_GeneratedValueAssignments_CsAttributeId_NormalisedValue_Unique");

        // What the worker's per-page resolution and the NeedsDecision list (release 4) ask for.
        modelBuilder.Entity<GeneratedValueAssignment>()
            .HasIndex(a => a.State)
            .HasDatabaseName("IX_GeneratedValueAssignments_State");

        modelBuilder.Entity<GeneratedValueAssignment>()
            .HasIndex(a => a.SyncRuleMappingGenerationId)
            .HasDatabaseName("IX_GeneratedValueAssignments_SyncRuleMappingGenerationId");
        // The generated value decision reads (release 4, Phase 9) select held values (the State index above), allowed
        // renames and recent corrections; each is a sliver of the table, so each gets a partial index of its own.
        modelBuilder.Entity<GeneratedValueAssignment>()
            .HasIndex(a => a.RenameAuthorised)
            .HasFilter("\"RenameAuthorised\"")
            .HasDatabaseName("IX_GeneratedValueAssignments_RenameAuthorised");
        modelBuilder.Entity<GeneratedValueAssignment>()
            .HasIndex(a => a.RemediatedAt)
            .HasFilter("\"RemediatedAt\" IS NOT NULL")
            .HasDatabaseName("IX_GeneratedValueAssignments_RemediatedAt");

        // Exactly one mode: the import pair (MetaverseObjectId, MetaverseAttributeId) or the export pair
        // (ConnectedSystemObjectId, ConnectedSystemObjectTypeAttributeId), never a mix of the two and never
        // neither.
        modelBuilder.Entity<GeneratedValueAssignment>()
            .ToTable(t => t.HasCheckConstraint(
                "CK_GeneratedValueAssignments_OneMode",
                "(\"MetaverseObjectId\" IS NOT NULL AND \"MetaverseAttributeId\" IS NOT NULL AND " +
                "\"ConnectedSystemObjectId\" IS NULL AND \"ConnectedSystemObjectTypeAttributeId\" IS NULL) OR " +
                "(\"ConnectedSystemObjectId\" IS NOT NULL AND \"ConnectedSystemObjectTypeAttributeId\" IS NOT NULL AND " +
                "\"MetaverseObjectId\" IS NULL AND \"MetaverseAttributeId\" IS NULL)"));

        // RetiredGeneratedValue (Unique Value Generation, #242, plan decision 4): the retired values register. Kept
        // per attribute, so both attribute FKs cascade and the register goes with its attribute, exactly as the
        // counter does (plan "deleted only with the attribute"). Nothing else references it and it references no
        // object: FromObjectId and ActivityId are deliberately plain columns, because the register must outlive the
        // object that held the value and the Activity that retired it.
        //
        // Its uniqueness is case-insensitive per attribute, a LOWER("NormalisedValue") expression index per
        // attribute column, which EF cannot express; the migration that creates this table creates both as raw SQL
        // (IX_RetiredGeneratedValues_MvAttributeId_LowerNormalisedValue_Unique and its Connected System sibling),
        // along with the trigger that retires a flow's values when its SyncRuleMappingGenerations row is deleted.
        // Every writer therefore says ON CONFLICT DO NOTHING: retiring a value already retired is a no-op.
        modelBuilder.Entity<RetiredGeneratedValue>()
            .HasOne(r => r.MetaverseAttribute)
            .WithMany()
            .HasForeignKey(r => r.MetaverseAttributeId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<RetiredGeneratedValue>()
            .HasOne(r => r.ConnectedSystemObjectTypeAttribute)
            .WithMany()
            .HasForeignKey(r => r.ConnectedSystemObjectTypeAttributeId)
            .OnDelete(DeleteBehavior.Cascade);

        // The change history of one object reads its retirements by the object they came from.
        modelBuilder.Entity<RetiredGeneratedValue>()
            .HasIndex(r => r.FromObjectId)
            .HasDatabaseName("IX_RetiredGeneratedValues_FromObjectId");

        modelBuilder.Entity<RetiredGeneratedValue>()
            .ToTable(t => t.HasCheckConstraint(
                "CK_RetiredGeneratedValues_OneAttribute",
                "(\"MetaverseAttributeId\" IS NOT NULL)::int + (\"ConnectedSystemObjectTypeAttributeId\" IS NOT NULL)::int = 1"));

        // GeneratedValueRevisionPending (Unique Value Generation, #242, release 4): a Collision Remediation revision
        // waiting for the next synchronisation to carry it to the queued exports. Both FKs cascade: a revision of an
        // object or attribute that no longer exists has nothing left to carry. The drain reads them oldest first.
        modelBuilder.Entity<GeneratedValueRevisionPending>()
            .ToTable("GeneratedValueRevisionsPending");

        modelBuilder.Entity<GeneratedValueRevisionPending>()
            .HasOne(r => r.MetaverseObject)
            .WithMany()
            .HasForeignKey(r => r.MetaverseObjectId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<GeneratedValueRevisionPending>()
            .HasOne(r => r.MetaverseAttribute)
            .WithMany()
            .HasForeignKey(r => r.MetaverseAttributeId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<GeneratedValueRevisionPending>()
            .HasIndex(r => new { r.MetaverseObjectId, r.MetaverseAttributeId })
            .HasDatabaseName("IX_GeneratedValueRevisionsPending_MvoId_AttributeId");

        modelBuilder.Entity<GeneratedValueRevisionPending>()
            .HasIndex(r => r.Created)
            .HasDatabaseName("IX_GeneratedValueRevisionsPending_Created");

        // UnpublishedMetaverseObject (#2848): a Metaverse Object a synchronisation page projected, written with the object
        // before the page's transaction opens and deleted by that transaction once the object's join is written. Keyed by
        // the object, one record each; cascades with it, since an object that is gone has nothing left to publish.
        modelBuilder.Entity<UnpublishedMetaverseObject>()
            .HasKey(u => u.MetaverseObjectId);

        modelBuilder.Entity<UnpublishedMetaverseObject>()
            .HasOne(u => u.MetaverseObject)
            .WithMany()
            .HasForeignKey(u => u.MetaverseObjectId)
            .OnDelete(DeleteBehavior.Cascade);
    }

    /// <summary>
    /// Configuration changes awaiting synchronisation (#2615): one row per saved change per Connected System Object
    /// Type that the Connected System's next synchronisation must apply by processing every object of the type.
    /// <para>
    /// Both ownership foreign keys cascade, so the rows go with their Connected System and with the type they are
    /// about (removed from the schema); a type with no objects has nothing left to process. The three references to
    /// history (the saving Activity, the claiming Activity and the Synchronisation Rule) are SetNull: the row records
    /// that a change was applied, and outlives what it names, with <c>Reason</c> carrying the snapshot (#1990). Left to
    /// convention an optional foreign key is NO ACTION, which would refuse deleting any rule or Activity a change had
    /// ever named.
    /// </para>
    /// <para>
    /// Declared without navigations: see <see cref="ConfigurationChangeSynchronisation"/>.
    /// </para>
    /// </summary>
    private static void ConfigureConfigurationChangeSynchronisations(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ConfigurationChangeSynchronisation>(change =>
        {
            change.HasOne<ConnectedSystem>().WithMany().HasForeignKey(c => c.ConnectedSystemId).OnDelete(DeleteBehavior.Cascade);
            change.HasOne<ConnectedSystemObjectType>().WithMany().HasForeignKey(c => c.ConnectedSystemObjectTypeId).OnDelete(DeleteBehavior.Cascade);
            change.HasOne<Activity>().WithMany().HasForeignKey(c => c.ConfigurationChangeActivityId).OnDelete(DeleteBehavior.SetNull);
            change.HasOne<Activity>().WithMany().HasForeignKey(c => c.ClaimedByActivityId).OnDelete(DeleteBehavior.SetNull);
            change.HasOne<SyncRule>().WithMany().HasForeignKey(c => c.SyncRuleId).OnDelete(DeleteBehavior.SetNull);

            // Every synchronisation claims and counts its system's changes awaiting synchronisation first thing, and a
            // Delta Synchronisation with nothing else to do must find that there are none cheaply. The rows are
            // few and short-lived; the applied ones are history and are never read by the run.
            change.HasIndex(c => c.ConnectedSystemId)
                .HasFilter("\"AppliedAt\" IS NULL")
                .HasDatabaseName("IX_ConfigurationChangeSynchronisations_ConnectedSystemId_Awaiting");

            // The history of a type's changes, and the cascade from the Connected System, which the filtered index above
            // cannot serve (it holds no applied row).
            change.HasIndex(c => new { c.ConnectedSystemId, c.ConnectedSystemObjectTypeId })
                .HasDatabaseName("IX_ConfigurationChangeSynchronisations_ConnectedSystemId_ObjectTypeId");
        });
    }

    /// <summary>
    /// Per-Partition Delta Import watermarks (#2715): one row per Partition, holding the Connector's own value. Both
    /// foreign keys cascade, in the spirit of the "Configuration ownership" block: a watermark means nothing once its
    /// Partition or Connected System is gone, so a hierarchy refresh that removes a Partition, deleting a Connected
    /// System, and the factory reset's truncate all take the rows with them. PostgreSQL accepts the two cascade paths
    /// (Connected System to Partition to row, and Connected System to row). Declared without navigations, so the rows
    /// stay out of configuration snapshots and out of the graph a Connected System save marks for update.
    /// <para>
    /// An import Activity's record of the values it read and recorded is JSON on the Activity rather than rows here:
    /// Activities are audit records, kept after their Connected System is deleted.
    /// </para>
    /// </summary>
    private static void ConfigurePartitionWatermarks(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ConnectedSystemPartitionWatermark>(watermark =>
        {
            watermark.HasKey(w => w.PartitionId);
            watermark.Property(w => w.PartitionId).ValueGeneratedNever();
            watermark.HasOne<ConnectedSystemPartition>().WithOne().HasForeignKey<ConnectedSystemPartitionWatermark>(w => w.PartitionId)
                .OnDelete(DeleteBehavior.Cascade);
            // Redundant with the Partition's own, and kept for the per-Connected System read and the deselected-Partition
            // sweep, both of which key on it.
            watermark.HasOne<ConnectedSystem>().WithMany().HasForeignKey(w => w.ConnectedSystemId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Activity>()
            .Property(a => a.ImportPartitionWatermarksFrom)
            .HasConversion(ImportPartitionWatermarkJson.Converter, ImportPartitionWatermarkJson.Comparer)
            .HasColumnType("text");

        modelBuilder.Entity<Activity>()
            .Property(a => a.ImportPartitionWatermarksTo)
            .HasConversion(ImportPartitionWatermarkJson.Converter, ImportPartitionWatermarkJson.Comparer)
            .HasColumnType("text");
    }

    /// <summary>
    /// The SCIM store (#124): each Connected System's resource type and schema definitions, its resources, the values
    /// that must be unique, references between resources, its counters, and the journal of accepted writes. Nothing here
    /// names a resource type: User and Group are rows, so a custom type or extension needs no change to this shape (D18).
    /// Everything cascades from the Connected System, so deleting one (or the factory reset's truncate) removes its
    /// store with it; the journal keeps its entries when the API key that made them is deleted.
    /// </summary>
    private static void ConfigureScimStore(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ScimStoreResourceType>(type =>
        {
            type.Property(t => t.Definition).HasColumnType("jsonb");
            type.HasOne<ConnectedSystem>().WithMany().HasForeignKey(t => t.ConnectedSystemId).OnDelete(DeleteBehavior.Cascade);
            type.HasIndex(t => new { t.ConnectedSystemId, t.Name }).IsUnique();
            type.HasIndex(t => new { t.ConnectedSystemId, t.Endpoint }).IsUnique();
            // The key resources refer to their type by, so a resource can never be given another Connected System's type.
            type.HasAlternateKey(t => new { t.ConnectedSystemId, t.Id });
        });

        modelBuilder.Entity<ScimStoreSchema>(schema =>
        {
            schema.Property(s => s.Definition).HasColumnType("jsonb");
            schema.HasOne<ConnectedSystem>().WithMany().HasForeignKey(s => s.ConnectedSystemId).OnDelete(DeleteBehavior.Cascade);
            schema.HasIndex(s => new { s.ConnectedSystemId, s.Urn }).IsUnique();
        });

        modelBuilder.Entity<ScimStoreResource>(resource =>
        {
            resource.HasKey(r => r.Id);
            resource.Property(r => r.Id).ValueGeneratedNever();
            resource.Property(r => r.Payload).HasColumnType("jsonb");
            resource.HasOne<ConnectedSystem>().WithMany().HasForeignKey(r => r.ConnectedSystemId)
                .OnDelete(DeleteBehavior.Cascade);
            // NO ACTION, checked at the end of the statement: deleting the Connected System cascades to its types and its
            // resources in one statement, while removing a type that still has resources is refused.
            resource.HasOne<ScimStoreResourceType>().WithMany()
                .HasForeignKey(r => new { r.ConnectedSystemId, r.ResourceTypeId })
                .HasPrincipalKey(t => new { t.ConnectedSystemId, t.Id })
                .OnDelete(DeleteBehavior.NoAction);

            // Delta Import reads a Connected System's resources by change sequence; listing walks live ones by id.
            resource.HasIndex(r => new { r.ConnectedSystemId, r.ResourceTypeId, r.ChangeSequence })
                .HasDatabaseName("IX_ScimStoreResources_ChangeSequence");
            resource.HasIndex(r => new { r.ConnectedSystemId, r.ResourceTypeId, r.Id })
                .HasFilter("\"DeletedAt\" IS NULL")
                .HasDatabaseName("IX_ScimStoreResources_Live");
        });

        modelBuilder.Entity<ScimStoreUniqueValue>(unique =>
        {
            // The key is the rule: one live resource per value, per attribute, per type, per Connected System.
            unique.HasKey(u => new { u.ConnectedSystemId, u.ResourceTypeId, u.Attribute, u.ValueHash });
            unique.HasOne<ScimStoreResource>().WithMany().HasForeignKey(u => u.ResourceId).OnDelete(DeleteBehavior.Cascade);
            unique.HasIndex(u => u.ResourceId);
        });

        modelBuilder.Entity<ScimStoreReference>(reference =>
        {
            reference.HasKey(r => new { r.SourceId, r.Attribute, r.TargetId });
            reference.HasOne<ScimStoreResource>().WithMany().HasForeignKey(r => r.SourceId).OnDelete(DeleteBehavior.Cascade);
            reference.HasOne<ScimStoreResource>().WithMany().HasForeignKey(r => r.TargetId).OnDelete(DeleteBehavior.Cascade);
            // Deleting a resource finds everything that referred to it.
            reference.HasIndex(r => r.TargetId);
        });

        modelBuilder.Entity<ScimStoreState>(state =>
        {
            state.HasKey(s => s.ConnectedSystemId);
            state.Property(s => s.ConnectedSystemId).ValueGeneratedNever();
            state.HasOne<ConnectedSystem>().WithOne().HasForeignKey<ScimStoreState>(s => s.ConnectedSystemId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ScimStoreJournalEntry>(entry =>
        {
            entry.HasOne<ConnectedSystem>().WithMany().HasForeignKey(e => e.ConnectedSystemId)
                .OnDelete(DeleteBehavior.Cascade);
            entry.HasOne<ApiKey>().WithMany().HasForeignKey(e => e.ApiKeyId).OnDelete(DeleteBehavior.SetNull);
            // Entries journalled before ignored attributes were recorded ignored none that anyone can now name.
            entry.Property(e => e.IgnoredAttributes).HasDefaultValueSql("'{}'::text[]");
            entry.HasIndex(e => new { e.ConnectedSystemId, e.ResourceId, e.ChangeSequence });
            // The history retention cleanup deletes by age.
            entry.HasIndex(e => e.Occurred);
        });
    }
}