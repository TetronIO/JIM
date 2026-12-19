// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Servers;
using JIM.Connectors.Mock;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Interfaces;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using JIM.Models.Transactional;
using JIM.PostgresData;
using JIM.Worker.Processors;
using Microsoft.EntityFrameworkCore;
using Serilog;

namespace JIM.Workflow.Tests.Harness;

/// <summary>
/// Orchestrates multi-step workflow tests with state snapshots between steps.
/// Provides a high-level API for testing complete sync cycles (import → sync → export → confirming import).
/// </summary>
public class WorkflowTestHarness : IDisposable
{
    private readonly JimDbContext _dbContext;
    private readonly IRepository _repository;
    private readonly JimApplication _jim;
    private readonly JIM.InMemoryData.SyncRepository _syncRepo;
    private readonly SyncServer _syncServer;
    private readonly Dictionary<string, ConnectedSystem> _connectedSystems = new();
    private readonly Dictionary<string, MockCallConnector> _connectors = new();

    /// <summary>Connectors that are not mock Connectors, by Connected System name: a product Connector on a test transport.</summary>
    private readonly Dictionary<string, IConnector> _productConnectors = new();
    private readonly HarnessConnectorFactory _connectorFactory = new();
    private readonly Dictionary<string, ConnectedSystemObjectType> _objectTypes = new();
    private readonly List<WorkflowStateSnapshot> _snapshots = new();

    public JimDbContext DbContext => _dbContext;
    public IRepository Repository => _repository;
    public JimApplication Jim => _jim;
    public JIM.InMemoryData.SyncRepository SyncRepo => _syncRepo;

    /// <summary>
    /// All snapshots taken during this test.
    /// </summary>
    public IReadOnlyList<WorkflowStateSnapshot> Snapshots => _snapshots;

    /// <summary>
    /// The most recent snapshot.
    /// </summary>
    public WorkflowStateSnapshot? LatestSnapshot => _snapshots.Count > 0 ? _snapshots[^1] : null;

    public WorkflowTestHarness()
    {
        // Set environment variables needed by JIM
        Environment.SetEnvironmentVariable("JIM_DB_HOSTNAME", "localhost");
        Environment.SetEnvironmentVariable("JIM_DB_NAME", "jim_test");
        Environment.SetEnvironmentVariable("JIM_DB_USERNAME", "test");
        Environment.SetEnvironmentVariable("JIM_DB_PASSWORD", "test");

        // Create in-memory database for fast, isolated tests
        // Note: InMemory provider does not support QueryTrackingBehavior.NoTracking correctly —
        // it always tracks internally and produces identity conflicts when entities are re-attached.
        // Production uses NoTracking by default (configured in Program.cs / JimDbContext).
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseInMemoryDatabase(databaseName: $"WorkflowTest_{Guid.NewGuid()}")
            .EnableSensitiveDataLogging()
            .Options;

        _dbContext = new JimDbContext(options);
        _repository = new PostgresDataRepository(_dbContext);
        _syncRepo = new JIM.InMemoryData.SyncRepository();
        _jim = new JimApplication(_repository, syncRepository: _syncRepo, connectorFactory: _connectorFactory);
        _syncServer = new SyncServer(_jim);
    }

    #region Setup Methods

    /// <summary>
    /// Creates a Connected System with a mock connector.
    /// </summary>
    /// <param name="connector">The Connector to give it, for a test that needs one declaring more than
    /// <see cref="MockCallConnector"/> does; a plain one when omitted. A Connector given here gets a Connector
    /// Definition of its own, which the application's Connector factory resolves to it, so what the application asks
    /// of a Connector by its definition is answered by this one.</param>
    public async Task<ConnectedSystem> CreateConnectedSystemAsync(
        string name,
        Action<MockCallConnector>? configureConnector = null,
        MockCallConnector? connector = null)
    {
        var connectorDefinitionName = connector == null ? "JIM Test Connector" : $"JIM Test Connector ({name})";
        if (connector != null)
            _connectorFactory.Register(connectorDefinitionName, connector);

        connector ??= new MockCallConnector();
        configureConnector?.Invoke(connector);

        // Stub ConnectorDefinition so processors that tag diagnostic spans with
        // connectedSystem.ConnectorDefinition.Name don't NullReferenceException
        // under EF in-memory (the Worker production path populates this via
        // Include; the harness loads ConnectedSystem from the in-memory store
        // and would otherwise leave the navigation property null).
        var connectorDefinition = new ConnectorDefinition
        {
            Name = connectorDefinitionName,
            BuiltIn = true
        };

        var connectedSystem = new ConnectedSystem
        {
            Name = name,
            ObjectMatchingRuleMode = ObjectMatchingRuleMode.SyncRule,
            ConnectorDefinition = connectorDefinition
        };

        _dbContext.ConnectorDefinitions.Add(connectorDefinition);
        _dbContext.ConnectedSystems.Add(connectedSystem);
        await _dbContext.SaveChangesAsync();

        _syncRepo.SeedConnectedSystem(connectedSystem);
        _connectedSystems[name] = connectedSystem;
        _connectors[name] = connector;

        return connectedSystem;
    }

    /// <summary>
    /// Creates a Connected System run by a Connector of the product's own, on whatever transport the test gave it, so
    /// the processors import from and export to the Connector that ships rather than a mock of one.
    /// </summary>
    /// <param name="connector">The Connector. It gets a Connector Definition of its own, carrying the capabilities it
    /// declares as the product stores them, which the application's Connector factory resolves to it.</param>
    /// <param name="settingValues">The Connected System's setting values, as the Connector reads them. They are held on
    /// the Connected System the processors are handed, and are not saved.</param>
    public async Task<ConnectedSystem> CreateConnectedSystemAsync(
        string name,
        IConnector connector,
        List<ConnectedSystemSettingValue> settingValues)
    {
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(settingValues);

        var connectorDefinition = new ConnectorDefinition
        {
            Name = $"JIM Test Connector ({name})",
            BuiltIn = true
        };
        if (connector is IConnectorCapabilities capabilities)
            ConnectorCapabilityMirror.CopyTo(capabilities, connectorDefinition);
        _connectorFactory.Register(connectorDefinition.Name, connector);

        var connectedSystem = new ConnectedSystem
        {
            Name = name,
            ObjectMatchingRuleMode = ObjectMatchingRuleMode.SyncRule,
            ConnectorDefinition = connectorDefinition
        };

        _dbContext.ConnectorDefinitions.Add(connectorDefinition);
        _dbContext.ConnectedSystems.Add(connectedSystem);
        await _dbContext.SaveChangesAsync();
        connectedSystem.SettingValues = settingValues;

        _syncRepo.SeedConnectedSystem(connectedSystem);
        _connectedSystems[name] = connectedSystem;
        _productConnectors[name] = connector;

        return connectedSystem;
    }

    /// <summary>
    /// Gets the mock connector for a Connected System.
    /// </summary>
    public MockCallConnector GetConnector(string systemName)
    {
        if (!_connectors.TryGetValue(systemName, out var connector))
            throw new InvalidOperationException($"No connector found for system '{systemName}'");
        return connector;
    }

    /// <summary>The Connector that runs a Connected System: its mock Connector, or the product Connector it was created with.</summary>
    private IConnector ConnectorOf(string systemName) =>
        _productConnectors.TryGetValue(systemName, out var connector) ? connector : GetConnector(systemName);

    /// <summary>
    /// Gets a Connected System by name.
    /// </summary>
    public ConnectedSystem GetConnectedSystem(string systemName)
    {
        if (!_connectedSystems.TryGetValue(systemName, out var system))
            throw new InvalidOperationException($"No Connected System found with name '{systemName}'");
        return system;
    }

    /// <summary>
    /// Creates an object type (schema) for a Connected System.
    /// </summary>
    public async Task<ConnectedSystemObjectType> CreateObjectTypeAsync(
        string systemName,
        string typeName,
        Action<ObjectTypeBuilder>? configure = null)
    {
        var system = GetConnectedSystem(systemName);

        var builder = new ObjectTypeBuilder(typeName);
        configure?.Invoke(builder);

        var objectType = builder.Build();
        objectType.ConnectedSystemId = system.Id;

        _dbContext.ConnectedSystemObjectTypes.Add(objectType);
        await _dbContext.SaveChangesAsync();

        _syncRepo.SeedObjectType(objectType);
        var key = $"{systemName}:{typeName}";
        _objectTypes[key] = objectType;

        return objectType;
    }

    /// <summary>
    /// Puts a Connected System in simple mode (<see cref="ObjectMatchingRuleMode.ConnectedSystem"/>, the product's
    /// default; the harness creates systems in advanced mode) and gives one of its Object Types an Object Matching Rule:
    /// an object whose attribute holds the Metaverse attribute's value is the object's match. In simple mode the Object
    /// Type's rules serve both the import join and export matching, whether or not an import rule applies.
    /// </summary>
    public async Task AddSimpleModeObjectMatchingRuleAsync(string systemName, string typeName, MetaverseObjectType mvType,
        ConnectedSystemObjectTypeAttribute csAttr, MetaverseAttribute mvAttr)
    {
        var system = GetConnectedSystem(systemName);
        var objectType = GetObjectType(systemName, typeName);
        system.ObjectMatchingRuleMode = ObjectMatchingRuleMode.ConnectedSystem;
        objectType.ObjectMatchingRules.Add(new ObjectMatchingRule
        {
            Order = objectType.ObjectMatchingRules.Count,
            ConnectedSystemObjectType = objectType,
            ConnectedSystemObjectTypeId = objectType.Id,
            MetaverseObjectType = mvType,
            MetaverseObjectTypeId = mvType.Id,
            TargetMetaverseAttribute = mvAttr,
            TargetMetaverseAttributeId = mvAttr.Id,
            Sources = [new ObjectMatchingRuleSource { Order = 0, ConnectedSystemAttribute = csAttr, ConnectedSystemAttributeId = csAttr.Id }]
        });
        await _dbContext.SaveChangesAsync();
    }

    /// <summary>
    /// Gets an object type by system and type name.
    /// </summary>
    public ConnectedSystemObjectType GetObjectType(string systemName, string typeName)
    {
        var key = $"{systemName}:{typeName}";
        if (!_objectTypes.TryGetValue(key, out var objectType))
            throw new InvalidOperationException($"No object type found: {key}");
        return objectType;
    }

    /// <summary>
    /// Creates a Metaverse Object Type.
    /// </summary>
    public async Task<MetaverseObjectType> CreateMetaverseObjectTypeAsync(
        string name,
        Action<MetaverseObjectTypeBuilder>? configure = null)
    {
        var builder = new MetaverseObjectTypeBuilder(name);
        configure?.Invoke(builder);

        var mvType = builder.Build();

        _dbContext.MetaverseObjectTypes.Add(mvType);
        await _dbContext.SaveChangesAsync();

        // Add attributes separately
        foreach (var attr in builder.GetAttributes())
        {
            attr.MetaverseObjectTypes = new List<MetaverseObjectType> { mvType };
            _dbContext.MetaverseAttributes.Add(attr);
        }
        await _dbContext.SaveChangesAsync();

        return mvType;
    }

    /// <summary>
    /// Creates a Synchronisation Rule.
    /// </summary>
    public async Task<SyncRule> CreateSyncRuleAsync(
        string name,
        string systemName,
        string csoTypeName,
        MetaverseObjectType mvType,
        SyncRuleDirection direction,
        Action<SyncRuleBuilder>? configure = null)
    {
        var system = GetConnectedSystem(systemName);
        var csoType = GetObjectType(systemName, csoTypeName);

        var builder = new SyncRuleBuilder(name, direction);
        configure?.Invoke(builder);

        var syncRule = builder.Build();
        syncRule.ConnectedSystemId = system.Id;
        syncRule.ConnectedSystem = system;
        syncRule.ConnectedSystemObjectTypeId = csoType.Id;
        syncRule.ConnectedSystemObjectType = csoType;
        syncRule.MetaverseObjectTypeId = mvType.Id;
        syncRule.MetaverseObjectType = mvType;
        foreach (var matchingRule in syncRule.ObjectMatchingRules)
        {
            matchingRule.ConnectedSystemObjectTypeId = csoType.Id;
            matchingRule.ConnectedSystemObjectType = csoType;
        }

        _dbContext.SyncRules.Add(syncRule);
        await _dbContext.SaveChangesAsync();

        _syncRepo.SeedSyncRule(syncRule);

        return syncRule;
    }

    /// <summary>
    /// Creates a Run Profile for a Connected System.
    /// </summary>
    public async Task<ConnectedSystemRunProfile> CreateRunProfileAsync(
        string systemName,
        string profileName,
        ConnectedSystemRunType runType)
    {
        var system = GetConnectedSystem(systemName);

        var runProfile = new ConnectedSystemRunProfile
        {
            ConnectedSystemId = system.Id,
            Name = profileName,
            RunType = runType
        };

        _dbContext.ConnectedSystemRunProfiles.Add(runProfile);
        await _dbContext.SaveChangesAsync();

        return runProfile;
    }

    #endregion

    #region Workflow Step Methods

    /// <summary>
    /// Executes a full import from a Connected System.
    /// </summary>
    public Task<Activity> ExecuteFullImportAsync(string systemName) =>
        ExecuteImportAsync(systemName, "Full Import", ConnectedSystemRunType.FullImport);

    /// <summary>
    /// Executes a Delta Import from a Connected System: the Connector is handed the data the import before it left
    /// (its watermark), and returns what changed since.
    /// </summary>
    public Task<Activity> ExecuteDeltaImportAsync(string systemName) =>
        ExecuteImportAsync(systemName, "Delta Import", ConnectedSystemRunType.DeltaImport);

    private async Task<Activity> ExecuteImportAsync(string systemName, string profileName, ConnectedSystemRunType runType)
    {
        var system = GetConnectedSystem(systemName);
        var connector = ConnectorOf(systemName);

        var runProfile = await CreateRunProfileAsync(systemName, profileName, runType);
        var activity = await CreateActivityAsync(system.Id, runProfile, runType);
        var workerTask = CreateWorkerTask(activity);

        var cts = new CancellationTokenSource();
        var syncEngine = new JIM.Application.Servers.SyncEngine();
        var processor = new SyncImportTaskProcessor(
            _jim,
            _syncRepo,
            _syncServer,
            syncEngine,
            connector,
            system,
            runProfile,
            workerTask,
            cts);

        await processor.PerformImportAsync();

        // Clear DbContext change tracker to prevent stale entity conflicts
        // Processors write to InMemoryData.SyncRepository, but DbContext still
        // tracks the original activity entity. Clear to avoid SaveChanges conflicts.
        _dbContext.ChangeTracker.Clear();

        return await ReloadEntityAsync(activity);
    }

    /// <summary>
    /// Executes a full sync for a Connected System.
    /// </summary>
    public async Task<Activity> ExecuteFullSyncAsync(string systemName)
    {
        var system = GetConnectedSystem(systemName);

        var runProfile = await CreateRunProfileAsync(systemName, "Full Sync", ConnectedSystemRunType.FullSynchronisation);
        var activity = await CreateActivityAsync(system.Id, runProfile, ConnectedSystemRunType.FullSynchronisation);

        var cts = new CancellationTokenSource();
        var processor = new SyncFullSyncTaskProcessor(
            new SyncEngine(),
            new SyncServer(_jim),
            _syncRepo,
            system,
            runProfile,
            activity,
            cts);

        await processor.PerformFullSyncAsync();
        _dbContext.ChangeTracker.Clear();

        return await ReloadEntityAsync(activity);
    }

    /// <summary>
    /// Executes export evaluation for all MVOs that need exporting.
    /// This creates PendingExports based on export Synchronisation Rules.
    /// </summary>
    public async Task ExecuteExportEvaluationAsync(string sourceSystemName)
    {
        // The source system no longer bears on evaluation: rules targeting it are evaluated like any
        // other (#1284). The parameter is retained so workflow tests keep reading naturally.
        _ = GetConnectedSystem(sourceSystemName);

        // Get all MVOs from InMemoryData (where processors write)
        var mvos = _syncRepo.MetaverseObjects.Values.ToList();

        // Build export evaluation cache (uses ISyncRepository internally via JimApplication)
        var cache = await _jim.ExportEvaluation.BuildExportEvaluationCacheAsync();

        foreach (var mvo in mvos)
        {
            // For initial export evaluation, treat all attributes as "changed"
            var allAttributes = mvo.AttributeValues.ToList();
            await _jim.ExportEvaluation.EvaluateExportRulesAsync(mvo, allAttributes, cache);
        }
    }

    /// <summary>
    /// Executes Pending Exports to a target system.
    /// </summary>
    public async Task<Activity> ExecuteExportAsync(string targetSystemName)
    {
        var system = GetConnectedSystem(targetSystemName);
        var connector = ConnectorOf(targetSystemName);

        var runProfile = await CreateRunProfileAsync(targetSystemName, "Export", ConnectedSystemRunType.Export);
        var activity = await CreateActivityAsync(system.Id, runProfile, ConnectedSystemRunType.Export);

        await _jim.ExportExecution.ExecuteExportsAsync(system, connector, SyncRunMode.PreviewAndSync);
        _dbContext.ChangeTracker.Clear();

        return await ReloadEntityAsync(activity);
    }

    /// <summary>
    /// Executes a confirming import from the target system.
    /// This verifies that exports were successfully applied.
    /// </summary>
    public async Task<Activity> ExecuteConfirmingImportAsync(string systemName)
    {
        // For confirming import, we run a full import which will:
        // 1. Find PendingProvisioning CSOs by secondary external ID
        // 2. Transition them to Normal status
        // 3. Reconcile Pending Exports
        return await ExecuteFullImportAsync(systemName);
    }

    /// <summary>
    /// Executes a delta sync for a Connected System.
    /// Used for incremental sync operations including drift detection.
    /// </summary>
    public async Task<Activity> ExecuteDeltaSyncAsync(string systemName)
    {
        var system = GetConnectedSystem(systemName);

        var runProfile = await CreateRunProfileAsync(systemName, "Delta Sync", ConnectedSystemRunType.DeltaSynchronisation);
        var activity = await CreateActivityAsync(system.Id, runProfile, ConnectedSystemRunType.DeltaSynchronisation);

        var cts = new CancellationTokenSource();
        var processor = new SyncDeltaSyncTaskProcessor(
            new SyncEngine(),
            new SyncServer(_jim),
            _syncRepo,
            system,
            runProfile,
            activity,
            cts);

        await processor.PerformDeltaSyncAsync();
        _dbContext.ChangeTracker.Clear();

        return await ReloadEntityAsync(activity);
    }

    #endregion

    #region Snapshot Methods

    /// <summary>
    /// Takes a snapshot of the current database state.
    /// </summary>
    public Task<WorkflowStateSnapshot> TakeSnapshotAsync(string stepName)
    {
        var snapshot = WorkflowStateSnapshot.CaptureFrom(_syncRepo, stepName);
        _snapshots.Add(snapshot);
        return Task.FromResult(snapshot);
    }

    /// <summary>
    /// Gets a snapshot by index.
    /// </summary>
    public WorkflowStateSnapshot GetSnapshot(int index)
    {
        if (index < 0 || index >= _snapshots.Count)
            throw new ArgumentOutOfRangeException(nameof(index));
        return _snapshots[index];
    }

    /// <summary>
    /// Gets a snapshot by step name.
    /// </summary>
    public WorkflowStateSnapshot? GetSnapshot(string stepName)
    {
        return _snapshots.FirstOrDefault(s => s.StepName == stepName);
    }

    /// <summary>
    /// Prints all snapshot summaries to the console.
    /// Useful for debugging test failures.
    /// </summary>
    public void PrintSnapshotSummaries()
    {
        foreach (var snapshot in _snapshots)
        {
            Console.WriteLine(snapshot.ToSummary());
            Console.WriteLine();
        }
    }

    #endregion

    #region Helper Methods

    private async Task<Activity> CreateActivityAsync(
        int connectedSystemId,
        ConnectedSystemRunProfile runProfile,
        ConnectedSystemRunType runType)
    {
        var activity = new Activity
        {
            TargetName = $"{runProfile.Name} Execution",
            Status = ActivityStatus.InProgress,
            ConnectedSystemId = connectedSystemId,
            ConnectedSystemRunProfileId = runProfile.Id,
            ConnectedSystemRunType = runType
        };

        _dbContext.Activities.Add(activity);
        await _dbContext.SaveChangesAsync();

        _syncRepo.SeedActivity(activity);

        return activity;
    }

    private Task<T> ReloadEntityAsync<T>(T entity) where T : class
    {
        // With InMemoryData.SyncRepository, entities are plain C# objects — same references
        // are used throughout the test. No need to reload from DbContext.
        return Task.FromResult(entity);
    }

    private SynchronisationWorkerTask CreateWorkerTask(Activity activity)
    {
        return new SynchronisationWorkerTask
        {
            Id = Guid.NewGuid(),
            Activity = activity,
            InitiatedByType = ActivityInitiatorType.NotSet,
            InitiatedByName = "Workflow Test"
        };
    }

    public void Dispose()
    {
        _jim?.Dispose();
        (_repository as IDisposable)?.Dispose();
        _dbContext?.Dispose();
    }

    #endregion
}

#region Builder Classes

/// <summary>
/// Builder for creating ConnectedSystemObjectType with attributes.
/// </summary>
public class ObjectTypeBuilder
{
    private readonly string _name;
    private readonly List<ConnectedSystemObjectTypeAttribute> _attributes = new();

    public ObjectTypeBuilder(string name)
    {
        _name = name;
    }

    public ObjectTypeBuilder WithAttribute(string name, AttributeDataType type, bool isExternalId = false, bool isSecondaryExternalId = false)
    {
        _attributes.Add(new ConnectedSystemObjectTypeAttribute
        {
            Name = name,
            Type = type,
            IsExternalId = isExternalId,
            IsSecondaryExternalId = isSecondaryExternalId,
            Selected = true
        });
        return this;
    }

    public ObjectTypeBuilder WithGuidExternalId(string name = "objectGUID")
    {
        return WithAttribute(name, AttributeDataType.Guid, isExternalId: true);
    }

    public ObjectTypeBuilder WithStringExternalId(string name)
    {
        return WithAttribute(name, AttributeDataType.Text, isExternalId: true);
    }

    public ObjectTypeBuilder WithStringSecondaryExternalId(string name = "distinguishedName")
    {
        return WithAttribute(name, AttributeDataType.Text, isSecondaryExternalId: true);
    }

    public ObjectTypeBuilder WithStringAttribute(string name)
    {
        return WithAttribute(name, AttributeDataType.Text);
    }

    public ObjectTypeBuilder WithMultiValuedStringAttribute(string name)
    {
        _attributes.Add(new ConnectedSystemObjectTypeAttribute
        {
            Name = name,
            Type = AttributeDataType.Text,
            Selected = true,
            AttributePlurality = AttributePlurality.MultiValued
        });
        return this;
    }

    public ObjectTypeBuilder WithIntAttribute(string name)
    {
        return WithAttribute(name, AttributeDataType.Number);
    }

    public ObjectTypeBuilder WithLongAttribute(string name)
    {
        return WithAttribute(name, AttributeDataType.LongNumber);
    }

    public ObjectTypeBuilder WithDecimalAttribute(string name)
    {
        return WithAttribute(name, AttributeDataType.Decimal);
    }

    public ObjectTypeBuilder WithBoolAttribute(string name)
    {
        return WithAttribute(name, AttributeDataType.Boolean);
    }

    public ObjectTypeBuilder WithDateTimeAttribute(string name)
    {
        return WithAttribute(name, AttributeDataType.DateTime);
    }

    public ObjectTypeBuilder WithBinaryAttribute(string name)
    {
        return WithAttribute(name, AttributeDataType.Binary);
    }

    public ObjectTypeBuilder WithGuidAttribute(string name)
    {
        return WithAttribute(name, AttributeDataType.Guid);
    }

    public ObjectTypeBuilder WithReferenceAttribute(string name, bool isMultiValued = false)
    {
        _attributes.Add(new ConnectedSystemObjectTypeAttribute
        {
            Name = name,
            Type = AttributeDataType.Reference,
            IsExternalId = false,
            IsSecondaryExternalId = false,
            Selected = true,
            AttributePlurality = isMultiValued ? AttributePlurality.MultiValued : AttributePlurality.SingleValued
        });
        return this;
    }

    public ConnectedSystemObjectType Build()
    {
        return new ConnectedSystemObjectType
        {
            Name = _name,
            Selected = true,
            Attributes = _attributes
        };
    }
}

/// <summary>
/// Builder for creating MetaverseObjectType with attributes.
/// </summary>
public class MetaverseObjectTypeBuilder
{
    private readonly string _name;
    private readonly List<MetaverseAttribute> _attributes = new();

    public MetaverseObjectTypeBuilder(string name)
    {
        _name = name;
    }

    public MetaverseObjectTypeBuilder WithAttribute(string name, AttributeDataType type, AttributePlurality plurality = AttributePlurality.SingleValued)
    {
        _attributes.Add(new MetaverseAttribute
        {
            Name = name,
            Type = type,
            AttributePlurality = plurality,
            PredefinedSearchAttributes = new List<JIM.Models.Search.PredefinedSearchAttribute>()
        });
        return this;
    }

    public MetaverseObjectTypeBuilder WithStringAttribute(string name)
    {
        return WithAttribute(name, AttributeDataType.Text);
    }

    public MetaverseObjectTypeBuilder WithIntAttribute(string name)
    {
        return WithAttribute(name, AttributeDataType.Number);
    }

    public MetaverseObjectTypeBuilder WithLongAttribute(string name)
    {
        return WithAttribute(name, AttributeDataType.LongNumber);
    }

    public MetaverseObjectTypeBuilder WithDecimalAttribute(string name)
    {
        return WithAttribute(name, AttributeDataType.Decimal);
    }

    public MetaverseObjectTypeBuilder WithGuidAttribute(string name)
    {
        return WithAttribute(name, AttributeDataType.Guid);
    }

    public MetaverseObjectTypeBuilder WithBoolAttribute(string name)
    {
        return WithAttribute(name, AttributeDataType.Boolean);
    }

    public MetaverseObjectTypeBuilder WithDateTimeAttribute(string name)
    {
        return WithAttribute(name, AttributeDataType.DateTime);
    }

    public MetaverseObjectTypeBuilder WithBinaryAttribute(string name)
    {
        return WithAttribute(name, AttributeDataType.Binary);
    }

    public MetaverseObjectTypeBuilder WithReferenceAttribute(string name, bool isMultiValued = false)
    {
        return WithAttribute(name, AttributeDataType.Reference, isMultiValued ? AttributePlurality.MultiValued : AttributePlurality.SingleValued);
    }

    public List<MetaverseAttribute> GetAttributes() => _attributes;

    public MetaverseObjectType Build()
    {
        return new MetaverseObjectType
        {
            Name = _name,
            PluralName = _name + "s",
            BuiltIn = false,
            DeletionRule = MetaverseObjectDeletionRule.WhenLastConnectorDisconnected,
            Attributes = new List<MetaverseAttribute>(),
            ExampleDataTemplateAttributes = new List<JIM.Models.ExampleData.ExampleDataTemplateAttribute>(),
            PredefinedSearches = new List<JIM.Models.Search.PredefinedSearch>(),
            DeletionTriggerConnectedSystemIds = new List<int>()
        };
    }
}

/// <summary>
/// Builder for creating SyncRules.
/// </summary>
public class SyncRuleBuilder
{
    private readonly string _name;
    private readonly SyncRuleDirection _direction;
    private bool _enabled = true;
    private bool _projectToMetaverse = true;
    private bool _provisionToConnectedSystem = false;
    private bool _enforceState = true;
    private readonly List<SyncRuleMapping> _attributeFlows = new();
    private readonly List<SyncRuleScopingCriteriaGroup> _scopingConditions = new();
    private readonly List<ObjectMatchingRule> _matchingRules = new();

    public SyncRuleBuilder(string name, SyncRuleDirection direction)
    {
        _name = name;
        _direction = direction;
    }

    public SyncRuleBuilder Enabled(bool enabled = true)
    {
        _enabled = enabled;
        return this;
    }

    public SyncRuleBuilder WithProjection(bool project = true)
    {
        _projectToMetaverse = project;
        return this;
    }

    public SyncRuleBuilder WithProvisioning(bool provision = true)
    {
        _provisionToConnectedSystem = provision;
        return this;
    }

    public SyncRuleBuilder WithEnforceState(bool enforceState = true)
    {
        _enforceState = enforceState;
        return this;
    }

    public SyncRuleBuilder WithAttributeFlow(MetaverseAttribute mvAttr, ConnectedSystemObjectTypeAttribute csAttr)
    {
        var flow = new SyncRuleMapping();

        var source = new SyncRuleMappingSource
        {
            MetaverseAttribute = _direction == SyncRuleDirection.Import ? null : mvAttr,
            MetaverseAttributeId = _direction == SyncRuleDirection.Import ? null : mvAttr.Id,
            ConnectedSystemAttribute = _direction == SyncRuleDirection.Import ? csAttr : null,
            ConnectedSystemAttributeId = _direction == SyncRuleDirection.Import ? csAttr.Id : null
        };
        flow.Sources.Add(source);

        if (_direction == SyncRuleDirection.Import)
        {
            flow.TargetMetaverseAttribute = mvAttr;
            flow.TargetMetaverseAttributeId = mvAttr.Id;
        }
        else
        {
            flow.TargetConnectedSystemAttribute = csAttr;
            flow.TargetConnectedSystemAttributeId = csAttr.Id;
        }

        _attributeFlows.Add(flow);
        return this;
    }

    /// <summary>
    /// Adds an Object Matching Rule: a Connected System Object whose attribute holds the Metaverse attribute's value is
    /// the object's match. On an import rule it joins an object imported; on an export rule it is looked for before
    /// provisioning, so an object already in the system is joined rather than created again.
    /// </summary>
    public SyncRuleBuilder WithObjectMatchingRule(ConnectedSystemObjectTypeAttribute csAttr, MetaverseAttribute mvAttr)
    {
        _matchingRules.Add(new ObjectMatchingRule
        {
            Order = _matchingRules.Count,
            TargetMetaverseAttribute = mvAttr,
            TargetMetaverseAttributeId = mvAttr.Id,
            Sources = [new ObjectMatchingRuleSource { Order = 0, ConnectedSystemAttribute = csAttr, ConnectedSystemAttributeId = csAttr.Id }]
        });
        return this;
    }

    public SyncRuleBuilder WithExpressionFlow(string expression, ConnectedSystemObjectTypeAttribute targetCsAttr)
    {
        var flow = new SyncRuleMapping();

        var source = new SyncRuleMappingSource
        {
            Expression = expression
        };
        flow.Sources.Add(source);

        flow.TargetConnectedSystemAttribute = targetCsAttr;
        flow.TargetConnectedSystemAttributeId = targetCsAttr.Id;

        _attributeFlows.Add(flow);
        return this;
    }

    public SyncRuleBuilder WithExpressionFlow(string expression, MetaverseAttribute targetMvAttr)
    {
        var flow = new SyncRuleMapping();

        var source = new SyncRuleMappingSource
        {
            Expression = expression
        };
        flow.Sources.Add(source);

        flow.TargetMetaverseAttribute = targetMvAttr;
        flow.TargetMetaverseAttributeId = targetMvAttr.Id;

        _attributeFlows.Add(flow);
        return this;
    }

    public SyncRule Build()
    {
        return new SyncRule
        {
            Name = _name,
            Direction = _direction,
            Enabled = _enabled,
            EnforceState = _enforceState,
            // As the product saves it: an export rule never projects (ConnectedSystemServer clears the flag).
            ProjectToMetaverse = _direction == SyncRuleDirection.Import ? _projectToMetaverse : null,
            ProvisionToConnectedSystem = _provisionToConnectedSystem,
            AttributeFlowRules = _attributeFlows,
            ObjectScopingCriteriaGroups = _scopingConditions,
            ObjectMatchingRules = _matchingRules
        };
    }
}

#endregion
