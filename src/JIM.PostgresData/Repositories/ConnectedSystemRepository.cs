// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using System.Linq.Expressions;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Enums;
using JIM.Models.Exceptions;
using JIM.Models.Logic;
using JIM.Models.Logic.DTOs;
using JIM.Models.Preview;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using JIM.Models.Tasking;
using JIM.Models.Transactional;
using JIM.Models.Transactional.DTOs;
using JIM.Models.Utility;
using JIM.Utilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Serilog;
using System.Diagnostics;
namespace JIM.PostgresData.Repositories;

public partial class ConnectedSystemRepository : IConnectedSystemRepository
{
    // Picked up by the JIM diagnostic listener via the "JIM." prefix; named distinctly
    // from the Application-layer "JIM.Database" source to keep tooling traces unambiguous.
    private static readonly ActivitySource ActivitySource = new("JIM.PostgresData.ConnectedSystem");

    private PostgresDataRepository Repository { get; }

    internal ConnectedSystemRepository(PostgresDataRepository dataRepository)
    {
        Repository = dataRepository;
    }

    #region Connector Definitions
    public async Task<IList<ConnectorDefinitionHeader>> GetConnectorDefinitionHeadersAsync()
    {
        return await Repository.Database.ConnectorDefinitions
            .AsSplitQuery()
            .OrderBy(x => x.Name)
            .Select(cd => new ConnectorDefinitionHeader
        {
            Id = cd.Id,
            Name = cd.Name,
            Identifier = cd.Identifier,
            Created = cd.Created,
            LastUpdated = cd.LastUpdated,
            Description = cd.Description,
            BuiltIn = cd.BuiltIn,
            Files = cd.Files.Count,
            InUse = cd.ConnectedSystems != null && cd.ConnectedSystems.Count > 0,
            Versions = string.Join(", ", cd.Files.Select(q => q.Version).Distinct())
        }).ToListAsync();
    }

    public async Task<ConnectorDefinition?> GetConnectorDefinitionAsync(int id, bool withChangeTracking = false)
    {
        IQueryable<ConnectorDefinition> query = Repository.Database.ConnectorDefinitions
            .AsSplitQuery()
            .Include(cd => cd.Files)
            .Include(cd => cd.Settings);

        if (withChangeTracking)
            query = query.AsTracking();

        return await query.SingleOrDefaultAsync(cd => cd.Id == id);
    }

    public async Task<AttributeStandard> GetConnectedSystemSchemaStandardAsync(int connectedSystemId)
    {
        // A scalar projection: the caller wants one enum for a display hint, not a Connected System graph.
        return await Repository.Database.ConnectedSystems
            .Where(cs => cs.Id == connectedSystemId)
            .Select(cs => cs.ConnectorDefinition.SchemaStandard)
            .SingleOrDefaultAsync();
    }

    public async Task<ConnectorDefinition?> GetConnectorDefinitionAsync(string name, bool withChangeTracking = false)
    {
        IQueryable<ConnectorDefinition> query = Repository.Database.ConnectorDefinitions
            .AsSplitQuery()
            .Include(x => x.Files)
            .Include(x => x.Settings);

        if (withChangeTracking)
            query = query.AsTracking();

        // Configuration names ignore case (#2051); an exact name wins over one differing only in case.
        var nameLower = name.ToLowerInvariant();
        var candidateNames = await Repository.Database.ConnectorDefinitions
            .Where(cd => cd.Name.ToLower() == nameLower)
            .Select(cd => cd.Name)
            .ToListAsync();
        var resolvedName = ConfigurationName.Resolve(candidateNames, name);
        if (resolvedName == null)
            return null;

        return await query.SingleOrDefaultAsync(cd => cd.Name == resolvedName);
    }

    public async Task CreateConnectorDefinitionAsync(ConnectorDefinition connectorDefinition)
    {
        Repository.Database.ConnectorDefinitions.Add(connectorDefinition);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task UpdateConnectorDefinitionAsync(ConnectorDefinition connectorDefinition)
    {
        await Repository.Database.SaveChangesAsync();
    }

    public async Task DeleteConnectorDefinitionAsync(ConnectorDefinition connectorDefinition)
    {
        Repository.Database.ConnectorDefinitions.Remove(connectorDefinition);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task DeleteConnectorDefinitionSettingsAsync(IList<ConnectorDefinitionSetting> connectorDefinitionSettings)
    {
        Repository.Database.ConnectorDefinitionSettings.RemoveRange(connectorDefinitionSettings);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task CreateConnectorDefinitionFileAsync(ConnectorDefinitionFile connectorDefinitionFile)
    {
        Repository.Database.ConnectorDefinitionFiles.Add(connectorDefinitionFile);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task DeleteConnectorDefinitionFileAsync(ConnectorDefinitionFile connectorDefinitionFile)
    {
        Repository.Database.ConnectorDefinitionFiles.Remove(connectorDefinitionFile);
        await Repository.Database.SaveChangesAsync();
    }
    #endregion

    #region Connected Systems
    public async Task<List<ConnectedSystem>> GetConnectedSystemsAsync()
    {
        return await Repository.Database.ConnectedSystems.OrderBy(x => x.Name).ToListAsync();
    }

    public int GetConnectedSystemCount()
    {
        return Repository.Database.ConnectedSystems.Count();
    }
        
    public async Task<List<ConnectedSystemHeader>> GetConnectedSystemHeadersAsync()
    {
        var headers = await SelectConnectedSystemHeaders(Repository.Database.ConnectedSystems.OrderBy(a => a.Name)).ToListAsync();
        await PopulateConnectedSystemHeaderCountsAsync(headers);
        return headers;
    }

    public Task<Dictionary<int, string>> GetConnectedSystemNamesAsync()
        // EF projection is fine here: a tiny table read once per operation that needs name snapshots,
        // not a per-object hot-path query.
        => Repository.Database.ConnectedSystems
            .AsNoTracking()
            .Select(cs => new { cs.Id, cs.Name })
            .ToDictionaryAsync(cs => cs.Id, cs => cs.Name);

    public async Task<IEnumerable<NamedItem<int>>> GetConnectedSystemIdsAndNamesAsync()
    {
        // A projection: an entity query on a tracking context would hand back the instance a rename has already edited,
        // and the Connected System would clash with its own new name (#3271).
        return await Repository.Database.ConnectedSystems
            .AsNoTracking()
            .Select(cs => new NamedItem<int>(cs.Id, cs.Name))
            .ToListAsync();
    }

    public async Task<IEnumerable<NamedItem<int>>> GetSyncRuleIdsAndNamesAsync()
    {
        // A projection, for the same reason as the Connected System names above (#3271).
        return await Repository.Database.SyncRules
            .AsNoTracking()
            .Select(sr => new NamedItem<int>(sr.Id, sr.Name))
            .ToListAsync();
    }

    public Task<List<ConnectedSystem>> GetConnectedSystemsWithConnectorDefinitionsAsync()
        // EF is fine here: a configuration-sized table, read once per participants request or save.
        => Repository.Database.ConnectedSystems
            .AsNoTracking()
            .Include(cs => cs.ConnectorDefinition)
            .OrderBy(cs => cs.Id)
            .ToListAsync();

    public async Task<ConnectedSystemHeader?> GetConnectedSystemHeaderAsync(int id)
    {
        var header = await SelectConnectedSystemHeaders(Repository.Database.ConnectedSystems.Where(cs => cs.Id == id)).SingleOrDefaultAsync();
        if (header != null)
            await PopulateConnectedSystemHeaderCountsAsync([header]);
        return header;
    }

    /// <summary>
    /// Projects Connected Systems onto headers without their counts, which
    /// <see cref="PopulateConnectedSystemHeaderCountsAsync"/> fills in afterwards.
    /// </summary>
    private static IQueryable<ConnectedSystemHeader> SelectConnectedSystemHeaders(IQueryable<ConnectedSystem> connectedSystems) =>
        connectedSystems.Select(cs => new ConnectedSystemHeader
        {
            Id = cs.Id,
            Name = cs.Name,
            Description = cs.Description,
            Created = cs.Created,
            ConnectorName = cs.ConnectorDefinition.Name,
            ConnectorId = cs.ConnectorDefinition.Id,
            ConnectorIdentifier = cs.ConnectorDefinition.Identifier,
            ImportIncompleteSince = cs.ImportIncompleteSince
        });

    /// <summary>
    /// Fills in each header's object, joined-object and Pending Export counts with one grouped aggregate per table.
    /// Counting inside the header projection instead makes PostgreSQL run a correlated count per system per figure,
    /// which reads every Connected System Object twice: at 1.5 million objects that took the best part of a second
    /// against well under a tenth for the grouped pass.
    /// </summary>
    private async Task PopulateConnectedSystemHeaderCountsAsync(List<ConnectedSystemHeader> headers)
    {
        if (headers.Count == 0)
            return;

        var ids = headers.Select(h => h.Id).ToList();

        var objectCounts = await Repository.Database.ConnectedSystemObjects
            .Where(cso => ids.Contains(cso.ConnectedSystemId))
            .GroupBy(cso => cso.ConnectedSystemId)
            .Select(g => new
            {
                ConnectedSystemId = g.Key,
                ObjectCount = g.Count(),
                JoinedCount = g.Count(cso => cso.MetaverseObjectId != null)
            })
            .ToDictionaryAsync(c => c.ConnectedSystemId);

        var pendingExportCounts = await Repository.Database.PendingExports
            .Where(pe => ids.Contains(pe.ConnectedSystemId))
            .GroupBy(pe => pe.ConnectedSystemId)
            .Select(g => new { ConnectedSystemId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(c => c.ConnectedSystemId, c => c.Count);

        foreach (var header in headers)
        {
            if (objectCounts.TryGetValue(header.Id, out var counts))
            {
                header.ObjectCount = counts.ObjectCount;
                header.ConnectorsCount = counts.JoinedCount;
            }

            header.PendingExportObjectsCount = pendingExportCounts.GetValueOrDefault(header.Id);
        }
    }

    /// <summary>
    /// Loads a lightweight Connected System containing only <c>ConnectorDefinition</c>, <c>SettingValues</c>,
    /// and shallow <c>RunProfiles</c>. Does not load <c>ObjectTypes</c>, <c>ObjectMatchingRules</c>, or the
    /// partition/container tree.
    /// <para>
    /// See the entity retrieval naming taxonomy in <c>src/CLAUDE.md</c> for guidance on when to use Core vs.
    /// the full <see cref="GetConnectedSystemAsync"/> variant.
    /// </para>
    /// </summary>
    public async Task<ConnectedSystem?> GetConnectedSystemCoreAsync(int id, bool withChangeTracking = false)
    {
        IQueryable<ConnectedSystem> csQuery = Repository.Database.ConnectedSystems
            .Include(cs => cs.ConnectorDefinition)
            .Include(cs => cs.SettingValues)
                .ThenInclude(sv => sv.Setting);

        if (withChangeTracking)
            csQuery = csQuery.AsTracking();

        var connectedSystem = await csQuery.SingleOrDefaultAsync(x => x.Id == id);
        if (connectedSystem == null)
            return null;

        // Load Run Profiles shallowly (with their partition reference, but without the container tree).
        IQueryable<ConnectedSystemRunProfile> rpQuery = Repository.Database.ConnectedSystemRunProfiles
            .Include(q => q.Partition)
            .Where(q => q.ConnectedSystemId == id);

        if (withChangeTracking)
            rpQuery = rpQuery.AsTracking();

        connectedSystem.RunProfiles = await rpQuery.ToListAsync();
        return connectedSystem;
    }

    public async Task<ConnectedSystem?> GetConnectedSystemAsync(int id, bool withChangeTracking = false)
    {
        // Retrieve a full Connected System graph. The previous implementation issued a heavy
        // partition+container query with an 11-level hard-coded Include chain; that query is now
        // replaced by a shallow partition query plus a single flat container query that is
        // rebuilt into a tree in memory. This handles arbitrary hierarchy depth, avoids the
        // cartesian explosion of deep joins, and removes a duplicate round-trip that used to
        // load partitions twice (once via the run-profile Include, once via the expensive
        // partition+containers query). See issue #494.

        IQueryable<ConnectedSystem> csQuery = Repository.Database.ConnectedSystems
            .Include(cs => cs.ConnectorDefinition)
            .Include(cs => cs.PasswordPolicy)
            .Include(cs => cs.PasswordSynchronisation)
            .Include(cs => cs.SettingValues)
                .ThenInclude(sv => sv.Setting);

        if (withChangeTracking)
            csQuery = csQuery.AsTracking();

        var connectedSystem = await csQuery.SingleOrDefaultAsync(x => x.Id == id);

        if (connectedSystem == null)
            return null;

        // Run Profiles. We Include Partition shallowly so EF populates the navigation (plus its
        // shadow FK column). These transient partition instances are replaced below via an
        // in-memory fixup pass with the instances owned by the partition query, so consumers
        // see the full container tree through either access path.
        IQueryable<ConnectedSystemRunProfile> rpQuery = Repository.Database.ConnectedSystemRunProfiles
            .Include(q => q.Partition)
            .Where(q => q.ConnectedSystemId == id);

        if (withChangeTracking)
            rpQuery = rpQuery.AsTracking();

        var runProfiles = await rpQuery.ToListAsync();

        // Object types with their attributes. Attributes are NOT sorted here (the previous OrderBy
        // inside Include did not translate to SQL and sorted in memory after loading everything);
        // callers that care about presentation order sort in the UI/API layer where it matters.
        IQueryable<ConnectedSystemObjectType> otQuery = Repository.Database.ConnectedSystemObjectTypes
            .Include(ot => ot.Attributes)
            .Include(ot => ot.Tags)
            // An administrator's auxiliary class selections. The schema refresh merges their attributes onto the
            // structural type from this graph, so a selection that is not fetched is one the merge cannot see, and
            // the refresh would succeed while quietly dropping every attribute those classes contribute.
            .Include(ot => ot.Extensions)
            .Where(q => q.ConnectedSystemId == id);

        if (withChangeTracking)
            otQuery = otQuery.AsTracking();

        var types = await otQuery.ToListAsync();

        // Object Matching Rules, loaded in a single keyed query and wired onto their owning object
        // types in memory.
        //
        // Why not Include them as part of the query above? Before #494 we used repeated
        // .Include(ot => ot.ObjectMatchingRules).ThenInclude(...) branches inside AsSplitQuery —
        // one per path into the rule graph (Sources.ConnectedSystemAttribute, TargetMetaverseAttribute,
        // MetaverseObjectType). EF Core does not support chaining multiple
        // ThenIncludes off the same collection navigation in one expression, so each branch has to be
        // re-rooted on the collection, and under AsSplitQuery each branch is emitted as a separate
        // SQL query (multiple round-trips for a single graph walk).
        //
        // Loading the rules directly from DbSet<ObjectMatchingRule> with one combined Include chain
        // reduces the fan-out to one. We then bind rules back onto their owning
        // object types via ConnectedSystemObjectTypeId in memory.
        var typesById = types.ToDictionary(t => t.Id);
        if (types.Count > 0)
        {
            var typeIds = typesById.Keys.ToList();
            IQueryable<ObjectMatchingRule> omrQuery = Repository.Database.ObjectMatchingRules
                .Include(omr => omr.Sources)
                    .ThenInclude(s => s.ConnectedSystemAttribute)
                .Include(omr => omr.TargetMetaverseAttribute)
                .Include(omr => omr.MetaverseObjectType)
                .Where(omr => omr.ConnectedSystemObjectTypeId != null
                              && typeIds.Contains(omr.ConnectedSystemObjectTypeId.Value));

            if (withChangeTracking)
                omrQuery = omrQuery.AsTracking();

            var matchingRules = await omrQuery.ToListAsync();

            // Reset each type's matching-rule collection and re-bind from the query result so the
            // wire-up is deterministic regardless of any stale navigation state.
            foreach (var type in types)
                type.ObjectMatchingRules.Clear();

            foreach (var rule in matchingRules)
            {
                if (rule.ConnectedSystemObjectTypeId.HasValue &&
                    typesById.TryGetValue(rule.ConnectedSystemObjectTypeId.Value, out var ot))
                {
                    ot.ObjectMatchingRules.Add(rule);
                }
            }
        }

        // Partitions for this system, loaded once (shallow — containers are loaded in a separate
        // flat query and attached below). This replaces the previous 11-level deep partition+
        // container Include chain, which also left a residual "duplicate partition load" via the
        // Run Profile Include above.
        IQueryable<ConnectedSystemPartition> partQuery = Repository.Database.ConnectedSystemPartitions
            .Where(p => p.ConnectedSystem.Id == id);

        if (withChangeTracking)
            partQuery = partQuery.AsTracking();

        var partitions = await partQuery.ToListAsync();

        // Load every container reachable from these partitions and attach the stitched hierarchy.
        // Walks roots first, then descendants layer by layer — see AttachFullContainerTreesAsync and
        // issue #586.
        await AttachFullContainerTreesAsync(partitions, withChangeTracking);

        // Collect and merge data onto the Connected System.
        connectedSystem.RunProfiles = runProfiles;
        connectedSystem.ObjectTypes = types;
        connectedSystem.Partitions = partitions;

        // With AsNoTracking, Run Profile Partition instances are separate from the partition
        // instances loaded above. Wire them up so callers see Containers via the Run Profile.
        var partitionsById = partitions.ToDictionary(p => p.Id);
        foreach (var rp in runProfiles.Where(rp => rp.Partition != null))
        {
            if (partitionsById.TryGetValue(rp.Partition!.Id, out var fullPartition))
                rp.Partition = fullPartition;
        }

        return connectedSystem;
    }

    /// <summary>
    /// Rebuilds a container hierarchy from a flat list, wiring each container into its parent's
    /// <see cref="ConnectedSystemContainer.ChildContainers"/> collection and returning the roots.
    /// <para>
    /// This overload relies on <see cref="ConnectedSystemContainer.ParentContainer"/> being set on
    /// each input container (e.g. after EF Core navigation fixup with change tracking enabled).
    /// Use <see cref="BuildContainerTree(List{ConnectedSystemContainer}, IDictionary{int, int?})"/>
    /// when the input was loaded without tracking or the nav property is not populated.
    /// </para>
    /// </summary>
    internal static List<ConnectedSystemContainer> BuildContainerTree(List<ConnectedSystemContainer> flatContainers)
    {
        var roots = new List<ConnectedSystemContainer>();
        if (flatContainers.Count == 0)
            return roots;

        // Reset ChildContainers so that re-building is idempotent, then populate based on parent refs.
        foreach (var container in flatContainers)
            container.ChildContainers.Clear();

        foreach (var container in flatContainers)
        {
            var parent = container.ParentContainer;
            if (parent != null)
                parent.ChildContainers.Add(container);
            else
                roots.Add(container);
        }

        return roots;
    }

    /// <summary>
    /// Rebuilds a container hierarchy from a flat list using an explicit parent-id lookup.
    /// <para>
    /// Use this overload when the input was materialised from EF Core via a shadow-property
    /// projection and the <see cref="ConnectedSystemContainer.ParentContainer"/> navigation may
    /// not be populated. The dictionary maps container id → parent container id (null for roots).
    /// </para>
    /// </summary>
    internal static List<ConnectedSystemContainer> BuildContainerTree(
        List<ConnectedSystemContainer> flatContainers,
        IDictionary<int, int?> parentIdByChildId)
    {
        var roots = new List<ConnectedSystemContainer>();
        if (flatContainers.Count == 0)
            return roots;

        var byId = flatContainers.ToDictionary(c => c.Id);

        // Reset child collections (and parent references for children we will re-wire) so the build
        // is idempotent even if called multiple times on the same inputs.
        foreach (var container in flatContainers)
            container.ChildContainers.Clear();

        foreach (var container in flatContainers)
        {
            if (!parentIdByChildId.TryGetValue(container.Id, out var parentId) || parentId == null)
            {
                container.ParentContainer = null;
                roots.Add(container);
                continue;
            }

            if (byId.TryGetValue(parentId.Value, out var parent))
            {
                container.ParentContainer = parent;
                parent.ChildContainers.Add(container);
            }
            else
            {
                // Parent is missing from the input — treat as a root so the container is not lost.
                container.ParentContainer = null;
                roots.Add(container);
            }
        }

        return roots;
    }

    public async Task CreateConnectedSystemAsync(ConnectedSystem connectedSystem)
    {
        Repository.Database.ConnectedSystems.Add(connectedSystem);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task UpdateConnectedSystemAsync(ConnectedSystem connectedSystem)
    {
        MarkConnectedSystemGraphForUpdate(connectedSystem);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task UpdateConnectedSystemHierarchyAsync(ConnectedSystem connectedSystem,
        IReadOnlyCollection<ConnectedSystemPartition> removedPartitions,
        IReadOnlyCollection<ConnectedSystemContainer> removedContainers)
    {
        Repository.Database.RequireTracked(connectedSystem, nameof(UpdateConnectedSystemHierarchyAsync),
            "Load it with GetConnectedSystemAsync(id, withChangeTracking: true) on the context that saves it, as " +
            "ConnectedSystemServer.ImportConnectedSystemHierarchyAsync does from the Connected System's id.");

        // Each removal is stated outright. Left to itself, EF Core deletes a removed Partition, which cannot exist
        // without its Connected System, but only clears a removed Container's link to its Partition or parent, since
        // either link is optional: the row stays behind, belonging to nothing (#2743).
        //
        // A removed Partition's own Containers would also go with it by cascade (#2744); they are stated here too, so
        // that what this method deletes never depends on what the tracker happens to have loaded. No Run Profile still
        // targets a removed Partition by now: the refresh has disabled each one and cleared its Partition, or saved
        // nothing at all (#2740), so the tracker never quietly widens one.
        foreach (var container in removedContainers)
            Repository.Database.Entry(container).State = EntityState.Deleted;

        foreach (var partition in removedPartitions)
            Repository.Database.Entry(partition).State = EntityState.Deleted;

        MarkConnectedSystemGraphForUpdate(connectedSystem);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task<List<ConnectedSystemSettingValue>> GetEncryptedSettingValuesAsync()
    {
        return await Repository.Database.ConnectedSystemSettingValues
            .AsNoTracking()
            .Include(sv => sv.Setting)
            .Where(sv => sv.Setting.Type == ConnectedSystemSettingType.StringEncrypted && sv.StringEncryptedValue != null && sv.StringEncryptedValue != "")
            .ToListAsync();
    }

    /// <summary>
    /// One set-based UPDATE of the change type, so the queue's attribute changes and everything tracked stay as they
    /// are. The in-memory test provider does not support ExecuteUpdateAsync, so it falls back to a tracked load.
    /// </summary>
    public async Task<int> ConvertQueuedDeletesToDisablesAsync(int connectedSystemId)
    {
        if (Repository.Database.Database.IsRelational())
        {
            return await Repository.Database.PendingExports
                .Where(pe => pe.ConnectedSystemId == connectedSystemId && pe.ChangeType == PendingExportChangeType.Delete)
                .ExecuteUpdateAsync(setters => setters.SetProperty(pe => pe.ChangeType, PendingExportChangeType.Disable));
        }

        var queuedDeletes = await Repository.Database.PendingExports
            .AsTracking()
            .Where(pe => pe.ConnectedSystemId == connectedSystemId && pe.ChangeType == PendingExportChangeType.Delete)
            .ToListAsync();
        foreach (var queuedDelete in queuedDeletes)
            queuedDelete.ChangeType = PendingExportChangeType.Disable;
        await Repository.Database.SaveChangesAsync();
        return queuedDeletes.Count;
    }

    /// <summary>
    /// A single-column write, for the same reason as <see cref="UpdateConnectedSystemPersistedConnectorDataAsync"/>:
    /// the startup credential convergence must change the stored form of one credential and nothing else. The
    /// in-memory test provider does not support ExecuteUpdateAsync, so it falls back to a narrow tracked load.
    /// </summary>
    public async Task UpdateSettingValueEncryptedValueAsync(int settingValueId, string encryptedValue)
    {
        if (Repository.Database.Database.IsRelational())
        {
            await Repository.Database.ConnectedSystemSettingValues
                .Where(sv => sv.Id == settingValueId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(sv => sv.StringEncryptedValue, encryptedValue));
            return;
        }

        var settingValue = await Repository.Database.ConnectedSystemSettingValues
            .AsTracking()
            .SingleAsync(sv => sv.Id == settingValueId);
        settingValue.StringEncryptedValue = encryptedValue;
        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Targeted single-column write of the persisted connector data (see the interface doc for why this must
    /// not go through the graph-marking update path). On relational providers this is a single SQL UPDATE via
    /// ExecuteUpdateAsync that touches no tracked state; the in-memory test provider does not support
    /// ExecuteUpdateAsync (same pattern as the failed-authentication counter in ActivitiesRepository), so it
    /// falls back to a narrow tracked load of the root entity only.
    /// <para>
    /// The fallback saves through a short-lived context over the same in-memory store, not the shared one, so
    /// that, like the relational path, it writes this one column and nothing else. An import records its
    /// watermark at the very end of the run (#1868), when the shared context in a workflow test still tracks the
    /// run's Activity and its Run Profile Execution Item graph; a save on it would flush that graph too.
    /// </para>
    /// </summary>
    public async Task UpdateConnectedSystemPersistedConnectorDataAsync(int connectedSystemId, string? persistedConnectorData)
    {
        if (Repository.Database.Database.IsRelational())
        {
            await Repository.Database.ConnectedSystems
                .Where(cs => cs.Id == connectedSystemId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(cs => cs.PersistedConnectorData, persistedConnectorData));
            return;
        }

        if (Repository.Database.GetService<IDbContextOptions>() is not DbContextOptions<JimDbContext> options)
            throw new InvalidOperationException("UpdateConnectedSystemPersistedConnectorDataAsync: the non-relational fallback needs the context's own options to open a context over the same store.");

        await using var isolatedContext = new JimDbContext(options);
        var connectedSystem = await isolatedContext.ConnectedSystems
            .AsTracking()
            .SingleAsync(cs => cs.Id == connectedSystemId);
        connectedSystem.PersistedConnectorData = persistedConnectorData;
        await isolatedContext.SaveChangesAsync();
    }

    /// <summary>
    /// The one statement that removes the watermarks of a Connected System's deselected Partitions (#2715), shared by
    /// the server's deselection hook (<see cref="DeleteWatermarksOfDeselectedPartitionsAsync"/>) and the import's
    /// end-of-run write (<see cref="RecordImportWatermarksAsync"/>), so the two can never disagree about what
    /// "deselected" means. {0} is the Connected System id.
    /// </summary>
    private const string DeleteWatermarksOfDeselectedPartitionsSql = """
        DELETE FROM "ConnectedSystemPartitionWatermarks" AS w
        USING "ConnectedSystemPartitions" AS p
        WHERE w."PartitionId" = p."Id"
          AND w."ConnectedSystemId" = {0}
          AND NOT p."Selected"
        """;

    /// <inheritdoc />
    public async Task<List<ConnectedSystemPartitionWatermark>> GetPartitionWatermarksAsync(int connectedSystemId)
    {
        return await Repository.Database.ConnectedSystemPartitionWatermarks
            .AsNoTracking()
            .Where(w => w.ConnectedSystemId == connectedSystemId)
            .OrderBy(w => w.PartitionId)
            .ToListAsync();
    }

    /// <summary>
    /// Records what a completed import reached (see the interface doc). On relational providers it is raw SQL and
    /// <c>ExecuteUpdateAsync</c> in one transaction, touching no tracked state: the persisted connector data first,
    /// then the guarded upsert, the clears and the deselected-Partition sweep. The upsert joins the Partitions table,
    /// which both skips a Partition removed while the run was going (a foreign key violation here, after the run has
    /// staged everything, would be the worst possible moment) and keeps another Connected System's Partitions out of
    /// reach. <c>ON CONFLICT</c> rather than read-then-write, because two imports of one Connected System can record at
    /// once. The in-memory test provider runs none of this SQL, so it falls back to an isolated context over the same
    /// store with the same observable result, as <see cref="UpdateConnectedSystemPersistedConnectorDataAsync"/> does.
    /// </summary>
    public async Task<ImportWatermarkRecordingResult> RecordImportWatermarksAsync(int connectedSystemId, string? persistedConnectorData,
        IReadOnlyDictionary<int, string> partitionWatermarks, IReadOnlyCollection<int> partitionWatermarksToClear, DateTime recordedAt)
    {
        ArgumentNullException.ThrowIfNull(partitionWatermarks);
        ArgumentNullException.ThrowIfNull(partitionWatermarksToClear);

        if (!Repository.Database.Database.IsRelational())
            return await RecordImportWatermarksViaIsolatedContextAsync(connectedSystemId, persistedConnectorData, partitionWatermarks, partitionWatermarksToClear, recordedAt);

        var database = Repository.Database.Database;

        // Enrol in the caller's transaction where there is one; Npgsql does not support nested transactions.
        var ownsTransaction = database.CurrentTransaction == null;
        await using var transaction = ownsTransaction ? await database.BeginTransactionAsync() : null;

        if (persistedConnectorData != null)
        {
            await Repository.Database.ConnectedSystems
                .Where(cs => cs.Id == connectedSystemId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(cs => cs.PersistedConnectorData, persistedConnectorData));
        }

        var recorded = 0;
        if (partitionWatermarks.Count > 0)
        {
            var assignments = string.Join(", ", PartitionWatermarkBulkColumns.ConnectedSystemPartitionWatermarksUpdate
                .Select(column => $"\"{column}\" = EXCLUDED.\"{column}\""));

            // The SELECT list below MUST match PartitionWatermarkBulkColumns.ConnectedSystemPartitionWatermarks in order.
            // The Connected System comes from the Partition row, never from the caller, so a row can only ever be filed
            // under the Connected System that owns its Partition.
            var upsertSql = $"""
                INSERT INTO "ConnectedSystemPartitionWatermarks" ({BulkSqlHelpers.ToQuotedList(PartitionWatermarkBulkColumns.ConnectedSystemPartitionWatermarks)})
                SELECT v."PartitionId", p."ConnectedSystemId", v."Value", @recordedAt
                FROM unnest(@partitionIds, @values) AS v("PartitionId", "Value")
                INNER JOIN "ConnectedSystemPartitions" AS p ON p."Id" = v."PartitionId"
                WHERE p."ConnectedSystemId" = @connectedSystemId
                ON CONFLICT ("PartitionId") DO UPDATE SET {assignments}
                """;

            var ordered = partitionWatermarks.OrderBy(watermark => watermark.Key).ToList();
            recorded = await database.ExecuteSqlRawAsync(upsertSql,
                new NpgsqlParameter("partitionIds", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Integer)
                    { Value = ordered.Select(watermark => watermark.Key).ToArray() },
                new NpgsqlParameter("values", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text)
                    { Value = ordered.Select(watermark => watermark.Value).ToArray() },
                new NpgsqlParameter("recordedAt", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = recordedAt },
                new NpgsqlParameter("connectedSystemId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = connectedSystemId });
        }

        var cleared = 0;
        if (partitionWatermarksToClear.Count > 0)
        {
            cleared = await database.ExecuteSqlRawAsync(
                """
                DELETE FROM "ConnectedSystemPartitionWatermarks"
                WHERE "ConnectedSystemId" = @connectedSystemId AND "PartitionId" = ANY(@partitionIds)
                """,
                new NpgsqlParameter("connectedSystemId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = connectedSystemId },
                new NpgsqlParameter("partitionIds", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Integer)
                    { Value = partitionWatermarksToClear.ToArray() });
        }

        var swept = await database.ExecuteSqlRawAsync(DeleteWatermarksOfDeselectedPartitionsSql, connectedSystemId);

        if (ownsTransaction)
            await transaction!.CommitAsync();

        return new ImportWatermarkRecordingResult
        {
            PartitionWatermarksRecorded = recorded,
            PartitionWatermarksCleared = cleared,
            DeselectedPartitionWatermarksRemoved = swept
        };
    }

    /// <summary>
    /// The in-memory test provider's form of <see cref="RecordImportWatermarksAsync"/>: the same observable result,
    /// saved through an isolated context so the shared one's tracked graph is never flushed. Never taken by a
    /// relational provider.
    /// </summary>
    private async Task<ImportWatermarkRecordingResult> RecordImportWatermarksViaIsolatedContextAsync(int connectedSystemId, string? persistedConnectorData,
        IReadOnlyDictionary<int, string> partitionWatermarks, IReadOnlyCollection<int> partitionWatermarksToClear, DateTime recordedAt)
    {
        await using var isolatedContext = CreateIsolatedContext(nameof(RecordImportWatermarksAsync));

        if (persistedConnectorData != null)
        {
            var connectedSystem = await isolatedContext.ConnectedSystems.AsTracking().SingleAsync(cs => cs.Id == connectedSystemId);
            connectedSystem.PersistedConnectorData = persistedConnectorData;
        }

        var partitions = await isolatedContext.ConnectedSystemPartitions
            .Where(p => p.ConnectedSystem.Id == connectedSystemId)
            .Select(p => new { p.Id, p.Selected })
            .ToListAsync();
        var partitionIds = partitions.Select(p => p.Id).ToHashSet();
        var deselectedIds = partitions.Where(p => !p.Selected).Select(p => p.Id).ToHashSet();
        var existing = (await isolatedContext.ConnectedSystemPartitionWatermarks
                .AsTracking()
                .Where(w => w.ConnectedSystemId == connectedSystemId)
                .ToListAsync())
            .ToDictionary(w => w.PartitionId);

        var recorded = 0;
        foreach (var (partitionId, value) in partitionWatermarks.Where(watermark => partitionIds.Contains(watermark.Key)))
        {
            if (existing.TryGetValue(partitionId, out var row))
            {
                row.Value = value;
                row.RecordedAt = recordedAt;
            }
            else
            {
                row = new ConnectedSystemPartitionWatermark { PartitionId = partitionId, ConnectedSystemId = connectedSystemId, Value = value, RecordedAt = recordedAt };
                isolatedContext.ConnectedSystemPartitionWatermarks.Add(row);
                existing[partitionId] = row;
            }

            recorded++;
        }

        var toClear = partitionWatermarksToClear.Where(existing.ContainsKey).Select(id => existing[id]).ToList();
        isolatedContext.ConnectedSystemPartitionWatermarks.RemoveRange(toClear);

        var toSweep = existing.Values.Where(row => deselectedIds.Contains(row.PartitionId) && !toClear.Contains(row)).ToList();
        isolatedContext.ConnectedSystemPartitionWatermarks.RemoveRange(toSweep);

        await isolatedContext.SaveChangesAsync();

        return new ImportWatermarkRecordingResult
        {
            PartitionWatermarksRecorded = recorded,
            PartitionWatermarksCleared = toClear.Count,
            DeselectedPartitionWatermarksRemoved = toSweep.Count
        };
    }

    /// <summary>
    /// Removes the watermarks of the Connected System's deselected Partitions (see the interface doc), with the
    /// statement the import's end-of-run write shares. The in-memory test provider runs no SQL, so it removes them
    /// through an isolated context instead.
    /// </summary>
    public async Task<int> DeleteWatermarksOfDeselectedPartitionsAsync(int connectedSystemId)
    {
        if (Repository.Database.Database.IsRelational())
            return await Repository.Database.Database.ExecuteSqlRawAsync(DeleteWatermarksOfDeselectedPartitionsSql, connectedSystemId);

        await using var isolatedContext = CreateIsolatedContext(nameof(DeleteWatermarksOfDeselectedPartitionsAsync));
        var deselectedIds = await isolatedContext.ConnectedSystemPartitions
            .Where(p => p.ConnectedSystem.Id == connectedSystemId && !p.Selected)
            .Select(p => p.Id)
            .ToListAsync();
        var rows = await isolatedContext.ConnectedSystemPartitionWatermarks
            .AsTracking()
            .Where(w => w.ConnectedSystemId == connectedSystemId && deselectedIds.Contains(w.PartitionId))
            .ToListAsync();
        isolatedContext.ConnectedSystemPartitionWatermarks.RemoveRange(rows);
        await isolatedContext.SaveChangesAsync();
        return rows.Count;
    }

    /// <summary>
    /// A short-lived context over the same in-memory store as the shared one, for the non-relational fallbacks that
    /// must write only what they are asked to, never the shared context's tracked graph.
    /// </summary>
    private JimDbContext CreateIsolatedContext(string caller)
    {
        if (Repository.Database.GetService<IDbContextOptions>() is not DbContextOptions<JimDbContext> options)
            throw new InvalidOperationException($"{caller}: the non-relational fallback needs the context's own options to open a context over the same store.");

        return new JimDbContext(options);
    }

    /// <summary>
    /// The Connected System's runtime state columns (<see cref="RuntimeStateAttribute"/>, #2950): the values the Worker maintains as it
    /// runs, each written only by its own narrow statement.
    /// </summary>
    private static readonly string[] RuntimeStateProperties = typeof(ConnectedSystem).GetProperties()
        .Where(p => Attribute.IsDefined(p, typeof(RuntimeStateAttribute)))
        .Select(p => p.Name)
        .ToArray();

    /// <summary>
    /// A save of the whole Connected System (a settings change in the portal or over the API) writes back whatever the caller
    /// loaded. For runtime state that is wrong whichever way the value moved since: a Delta Import watermark put back after a
    /// Connector Space clear means the next Delta Import never re-reads the cleared objects (#2950), and an import-incomplete
    /// marker loaded before an import set it would let a synchronisation read the half-saved import (#2521). So the graph
    /// update leaves every runtime state column out; each has its own statement.
    /// </summary>
    private void KeepRuntimeStateOutOfGraphUpdate(ConnectedSystem connectedSystem)
    {
        EntityEntry<ConnectedSystem>? entry;
        try
        {
            entry = Repository.Database.Entry(connectedSystem);
        }
        catch (InvalidOperationException)
        {
            // Another instance with the same key is tracked, and UpdateDetachedSafe copied the values onto that one.
            entry = null;
        }

        if (entry is not { State: EntityState.Modified })
        {
            var previousAutoDetect = Repository.Database.ChangeTracker.AutoDetectChangesEnabled;
            Repository.Database.ChangeTracker.AutoDetectChangesEnabled = false;
            try
            {
                entry = Repository.Database.ChangeTracker.Entries<ConnectedSystem>()
                    .FirstOrDefault(e => e.Entity.Id == connectedSystem.Id && e.State == EntityState.Modified);
            }
            finally
            {
                Repository.Database.ChangeTracker.AutoDetectChangesEnabled = previousAutoDetect;
            }
        }

        if (entry == null)
            return;

        foreach (var property in RuntimeStateProperties)
            entry.Property(property).IsModified = false;
    }

    public async Task UpdateConnectedSystemSchemaAsync(ConnectedSystem connectedSystem)
    {
        // Reconcile the object types/attributes against tracked current state first (adds + updates),
        // then mark the rest of the graph, and persist everything in a single SaveChanges. This exists
        // because UpdateConnectedSystemAsync (like the partition and setting-value handling it already
        // performs) cannot pick up new/changed object types on a detached ConnectedSystem: UpdateDetachedSafe
        // marks only the root entity and does not traverse the graph. See issue #782.
        await ReconcileObjectTypesAsync(connectedSystem);
        MarkConnectedSystemGraphForUpdate(connectedSystem);
        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Marks a (typically detached) Connected System and its partitions, containers and setting values for
    /// update without traversing into the Objects graph. Does not call SaveChanges; the caller persists.
    /// </summary>
    private void MarkConnectedSystemGraphForUpdate(ConnectedSystem connectedSystem)
    {
        // Track the Connected System FIRST, and keep it first. Adding a new partition or container below uses
        // DbSet.Add, which walks the graph and marks every entity it can reach for insertion; a new partition's
        // navigation leads straight back here, and on to the Connector Definition and its settings. When those are
        // detached (the portal loads the Connected System in one scope and saves it in another), the save then fails
        // on a duplicate Connector Definition key and no hierarchy can be retrieved at all. EF Core stops walking at
        // an entity that is already tracked, so tracking this one first confines each Add to what is genuinely new.
        //
        // UpdateDetachedSafe is used rather than Update() because Update() does the same graph walk from here:
        // after ClearChangeTracker() it would traverse Objects → MVO → Type → Attributes, causing PK violations on
        // the MetaverseObjectType ↔ MetaverseAttribute join table.
        Repository.UpdateDetachedSafe(connectedSystem);
        KeepRuntimeStateOutOfGraphUpdate(connectedSystem);

        // Handle new partitions and containers explicitly - EF Core doesn't automatically detect new items
        // in collections that were loaded from a separate query and then modified.
        // Also handle existing partitions/containers that are detached (e.g. when the entity was loaded
        // by a different DbContext instance, as happens with Blazor component decomposition where parent
        // and child components inject separate transient JimApplication instances).
        if (connectedSystem.Partitions != null)
        {
            foreach (var partition in connectedSystem.Partitions)
            {
                if (partition.Id == 0)
                {
                    // New partition - add it, along with any containers discovered under it.
                    Repository.Database.ConnectedSystemPartitions.Add(partition);
                }
                else
                {
                    // Existing partition - ensure it's tracked and marked as modified. Tracked before its
                    // containers for the same reason the Connected System is tracked before its partitions.
                    Repository.UpdateDetachedSafe(partition);

                    if (partition.Containers != null)
                    {
                        // Check for new containers and update existing ones
                        UpdateContainersRecursively(partition.Containers);
                    }
                }
            }
        }

        // Explicitly mark setting values as modified since UpdateDetachedSafe only marks the
        // parent entity without traversing the object graph. Without this, setting value changes
        // are silently discarded on save.
        // A value with no Id is new: a setting the Connector gained after this Connected System was created, added on
        // startup (ConnectedSystemServer.ReconcileSettingValues). It is inserted rather than marked Modified, which
        // would issue an UPDATE of row 0. Only the value itself is marked Added, not the graph behind it, so its
        // setting (and the Connector Definition beyond) is never re-inserted; the setting is attached as it stands if
        // the caller loaded it in another context.
        if (connectedSystem.SettingValues != null)
        {
            foreach (var settingValue in connectedSystem.SettingValues)
            {
                if (settingValue.Id == 0)
                {
                    if (Repository.Database.Entry(settingValue.Setting).State == EntityState.Detached)
                        Repository.Database.Entry(settingValue.Setting).State = EntityState.Unchanged;
                    Repository.Database.Entry(settingValue).State = EntityState.Added;
                }
                else
                {
                    Repository.UpdateDetachedSafe(settingValue);
                }
            }
        }

        // Same again for a discovered password policy. UpdateDetachedSafe does not traverse the graph, so without
        // this a policy read during schema import is silently discarded on save. Placed after the Connected System
        // itself is tracked, above: Add walks the graph, and a new policy's navigation leads straight back here.
        if (connectedSystem.PasswordPolicy != null)
        {
            if (connectedSystem.PasswordPolicy.Id == 0)
                Repository.Database.ConnectedSystemPasswordPolicies.Add(connectedSystem.PasswordPolicy);
            else
                Repository.UpdateDetachedSafe(connectedSystem.PasswordPolicy);
        }

        // And again for the Password Synchronisation configuration, for the same reasons: the graph is not
        // traversed, and a new configuration's navigation leads back to the Connected System, which must already
        // be tracked above so that Add does not try to insert it a second time.
        if (connectedSystem.PasswordSynchronisation != null)
        {
            if (connectedSystem.PasswordSynchronisation.Id == 0)
                Repository.Database.ConnectedSystemPasswordSynchronisations.Add(connectedSystem.PasswordSynchronisation);
            else
                Repository.UpdateDetachedSafe(connectedSystem.PasswordSynchronisation);
        }
    }

    /// <summary>
    /// Reconciles the supplied Connected System's ObjectTypes (and their Attributes) against the current
    /// tracked database state: existing entities (matched by Id) have their scalar values updated; new
    /// entities (Id == 0, or an Id no longer present) are inserted. Removal of object types/attributes that
    /// are absent from the supplied collection is intentionally NOT performed here, because deleting schema
    /// entries that may be referenced by Synchronisation Rules requires reference-aware handling (see issue #782).
    /// Does not call SaveChanges; the caller persists.
    /// </summary>
    private async Task ReconcileObjectTypesAsync(ConnectedSystem connectedSystem)
    {
        if (connectedSystem.ObjectTypes == null || connectedSystem.ObjectTypes.Count == 0)
            return;

        // Load the current schema tracked so EF computes the correct INSERT/UPDATE operations against it.
        var current = await Repository.Database.ConnectedSystemObjectTypes
            .AsTracking()
            .Include(ot => ot.Attributes)
            .Include(ot => ot.Tags)
            .Where(ot => ot.ConnectedSystemId == connectedSystem.Id)
            .ToListAsync();
        var currentById = current.ToDictionary(ot => ot.Id);

        foreach (var incomingType in connectedSystem.ObjectTypes)
        {
            if (incomingType.Id != 0 && currentById.TryGetValue(incomingType.Id, out var trackedType))
            {
                // Existing object type: copy scalar values onto the tracked instance, then reconcile attributes and tags.
                Repository.Database.Entry(trackedType).CurrentValues.SetValues(incomingType);
                ReconcileAttributes(trackedType, incomingType);
                ReconcileObjectTypeTags(trackedType, incomingType);
            }
            else
            {
                // New object type: insert it (and its attributes) under this Connected System. Null the parent
                // navigation and set the scalar FK so Add() does not pull the detached ConnectedSystem into the graph.
                incomingType.Id = 0;
                incomingType.ConnectedSystem = null!;
                incomingType.ConnectedSystemId = connectedSystem.Id;
                Repository.Database.ConnectedSystemObjectTypes.Add(incomingType);
            }
        }
    }

    /// <summary>
    /// Reconciles the attributes of a tracked object type against the supplied (detached) object type:
    /// existing attributes (matched by Name) have their scalar values updated; new attributes (no matching Name)
    /// are inserted. Removals are not performed (see <see cref="ReconcileObjectTypesAsync"/>).
    /// </summary>
    /// <remarks>
    /// Matches by Name rather than Id, mirroring <c>ConnectedSystemServer.MergeSchemaIntoConnectedSystem</c>, which
    /// already treats Name as an attribute's stable identity during a schema refresh; new attributes only ever
    /// carry Id == 0 until <see cref="Microsoft.EntityFrameworkCore.DbContext.SaveChangesAsync(System.Threading.CancellationToken)"/>
    /// assigns one. Matching on Id let two new attributes on the same tracked object type collide: EF Core's
    /// navigation fixup adds each newly <c>Add()</c>-ed attribute into <c>trackedType.Attributes</c> immediately
    /// (before the object type's own reconciliation loop has advanced), so if the same tracked object type is
    /// reconciled more than once in a pass (see #1171: <c>ConnectedSystem.ObjectTypes</c> containing two entries
    /// that resolve to the same existing object type), a later call's <c>ToDictionary(a => a.Id)</c> found two
    /// attributes still sitting at Id == 0 and threw "An item with the same key has already been added. Key: 0".
    /// Name has no such collision: it is unique per object type by construction of the incoming schema, and
    /// re-reconciling an already-pending new attribute now updates it in place instead of colliding or duplicating.
    /// </remarks>
    private void ReconcileAttributes(ConnectedSystemObjectType trackedType, ConnectedSystemObjectType incomingType)
    {
        var trackedByName = trackedType.Attributes.ToDictionary(a => a.Name);

        foreach (var incomingAttribute in incomingType.Attributes)
        {
            if (trackedByName.TryGetValue(incomingAttribute.Name, out var trackedAttribute))
            {
                // A name-matched attribute still carrying Id == 0 is a pending insert, not a persisted row.
                // This happens because the incoming graph can BE the tracked graph: the schema import mutates
                // a change-tracked Connected System in place, and the auxiliary class merge adds its
                // contributed attributes (Id == 0) directly to the tracked type's collection, so they arrive
                // here through trackedByName rather than through the else branch below. Entry() on a detached
                // instance does not track it, and SetValues would file each such instance in the identity map
                // at key 0, throwing an identity conflict from the second new attribute onwards (found live
                // by Scenario 019's Merge step, #492). Register it for insertion instead.
                if (trackedAttribute.Id == 0 &&
                    Repository.Database.Entry(trackedAttribute).State == EntityState.Detached)
                {
                    trackedAttribute.ConnectedSystemObjectType = trackedType;
                    Repository.Database.ConnectedSystemAttributes.Add(trackedAttribute);
                }

                // Same instance reached through both graphs: it is already reconciled by definition, and
                // "copying it onto itself" via SetValues is what re-keyed entries at Id 0 above.
                if (ReferenceEquals(trackedAttribute, incomingAttribute))
                    continue;

                if (trackedAttribute.Id != 0)
                {
                    // SetValues copies every scalar including the key, and EF throws if a tracked entity's key
                    // would change. A name-matched incoming attribute is not guaranteed to carry the tracked
                    // attribute's Id (a caller may legitimately supply a freshly built incoming graph with
                    // Id == 0), so align the key first; when they already match this is a no-op.
                    incomingAttribute.Id = trackedAttribute.Id;
                    Repository.Database.Entry(trackedAttribute).CurrentValues.SetValues(incomingAttribute);
                }
                else
                {
                    // The pending insert's entry carries a temporary key (see the Add above and the else branch
                    // below). SetValues would overwrite it with the incoming Id and stop it being
                    // store-generated, so mirror the temporary value into the copy and restore the temporary
                    // marking afterwards; the row still gets its real key on save.
                    var trackedEntry = Repository.Database.Entry(trackedAttribute);
                    var keyProperty = trackedEntry.Property(a => a.Id);
                    incomingAttribute.Id = (int)keyProperty.CurrentValue!;
                    trackedEntry.CurrentValues.SetValues(incomingAttribute);
                    keyProperty.IsTemporary = true;
                }
            }
            else
            {
                // New attribute on an existing object type: link it to the tracked object type (whose FK is a
                // shadow property) so EF inserts it against that type. trackedType is already tracked, so Add
                // does not drag a detached graph in.
                incomingAttribute.Id = 0;
                incomingAttribute.ConnectedSystemObjectType = trackedType;
                Repository.Database.ConnectedSystemAttributes.Add(incomingAttribute);

                // Keep the lookup consistent with trackedType.Attributes for the rest of THIS call: EF's
                // navigation fixup already added incomingAttribute into that collection (see remarks above), so
                // mirroring it here means a later duplicate Name within the same incoming list updates the
                // pending attribute instead of being added twice.
                trackedByName[incomingAttribute.Name] = incomingAttribute;
            }
        }
    }

    /// <summary>
    /// Reconciles the classification tags of a tracked object type against the supplied (detached) object type:
    /// tags the Connector no longer reports are deleted, and newly reported ones inserted.
    /// </summary>
    /// <remarks>
    /// Unlike attributes (see <see cref="ReconcileAttributes"/>), removals ARE performed here. Tags are
    /// connector-owned classification carrying no configuration an administrator can invest in and nothing else
    /// references, so a stale tag is simply wrong rather than something to preserve; leaving one behind would let a
    /// type keep claiming a classification the Connected System no longer gives it. Matched on key and value
    /// together, which is the unique index's shape: an unchanged classification is left alone rather than being
    /// deleted and re-inserted with a new Id on every refresh.
    /// </remarks>
    private void ReconcileObjectTypeTags(ConnectedSystemObjectType trackedType, ConnectedSystemObjectType incomingType)
    {
        var incomingClassifications = incomingType.Tags.Select(t => (t.Key, t.Value)).ToHashSet();
        var trackedClassifications = trackedType.Tags.Select(t => (t.Key, t.Value)).ToHashSet();

        // ToList first: removing from the DbSet triggers navigation fixup on trackedType.Tags, which would
        // otherwise be modified while being enumerated.
        var staleTags = trackedType.Tags.Where(t => !incomingClassifications.Contains((t.Key, t.Value))).ToList();
        Repository.Database.ConnectedSystemObjectTypeTags.RemoveRange(staleTags);

        foreach (var newTag in incomingType.Tags.Where(t => !trackedClassifications.Contains((t.Key, t.Value))))
        {
            // Link to the tracked object type rather than setting the FK scalar, so EF inserts against that type.
            // trackedType is already tracked, so Add does not drag a detached graph in.
            newTag.Id = 0;
            newTag.ConnectedSystemObjectType = trackedType;
            Repository.Database.ConnectedSystemObjectTypeTags.Add(newTag);
        }
    }

    /// <summary>
    /// Recursively processes containers: adds new ones (Id=0) and updates existing ones
    /// that may be detached from the current DbContext.
    /// </summary>
    private void UpdateContainersRecursively(IEnumerable<ConnectedSystemContainer>? containers)
    {
        if (containers == null) return;

        foreach (var container in containers)
        {
            if (container.Id == 0)
            {
                Repository.Database.ConnectedSystemContainers.Add(container);
            }
            else
            {
                Repository.UpdateDetachedSafe(container);
            }
            UpdateContainersRecursively(container.ChildContainers);
        }
    }
    #endregion

    #region Object Types and Attributes
    /// <summary>
    /// Gets a Connected System Object Type by ID.
    /// </summary>
    public async Task<ConnectedSystemObjectType?> GetObjectTypeAsync(int id)
    {
        return await Repository.Database.ConnectedSystemObjectTypes
            .AsSplitQuery()
            .Include(ot => ot.Attributes)
            .Include(ot => ot.Tags)
            // The administrator's auxiliary class selections. Both the REST representation of an Object Type and
            // the validation that changes the set read them, and a selection that is not fetched reads as one that
            // was never made.
            .Include(ot => ot.Extensions)
            .Include(ot => ot.ConnectedSystem)
            .SingleOrDefaultAsync(ot => ot.Id == id);
    }

    /// <summary>
    /// Updates a Connected System Object Type.
    /// </summary>
    public async Task UpdateObjectTypeAsync(ConnectedSystemObjectType objectType)
    {
        Repository.Database.Update(objectType);
        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Gets a Connected System Attribute by ID.
    /// </summary>
    public async Task<ConnectedSystemObjectTypeAttribute?> GetAttributeAsync(int id)
    {
        return await Repository.Database.ConnectedSystemAttributes
            .AsTracking() // Use tracking to return existing tracked instances and prevent duplicate tracking conflicts
            .Include(a => a.ConnectedSystemObjectType)
                .ThenInclude(ot => ot.ConnectedSystem)
            .SingleOrDefaultAsync(a => a.Id == id);
    }

    /// <summary>
    /// Batch loads Connected System Attributes by multiple IDs in a single query.
    /// </summary>
    public async Task<Dictionary<int, ConnectedSystemObjectTypeAttribute>> GetAttributesByIdsAsync(IEnumerable<int> ids)
    {
        var idList = ids.ToList();
        if (idList.Count == 0)
            return new Dictionary<int, ConnectedSystemObjectTypeAttribute>();

        var attributes = await Repository.Database.ConnectedSystemAttributes
            .AsTracking() // Use tracking to return existing tracked instances and prevent duplicate tracking conflicts
            .Include(a => a.ConnectedSystemObjectType)
                .ThenInclude(ot => ot.ConnectedSystem)
            .Where(a => idList.Contains(a.Id))
            .ToListAsync();

        return attributes.ToDictionary(a => a.Id);
    }

    /// <summary>
    /// Updates a Connected System Attribute.
    /// </summary>
    public async Task UpdateAttributeAsync(ConnectedSystemObjectTypeAttribute attribute)
    {
        Repository.Database.Update(attribute);
        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Batch updates multiple Connected System Attributes in a single transaction.
    /// </summary>
    public async Task UpdateAttributesAsync(IEnumerable<ConnectedSystemObjectTypeAttribute> attributes)
    {
        foreach (var attribute in attributes)
        {
            Repository.Database.Update(attribute);
        }
        await Repository.Database.SaveChangesAsync();
    }
    #endregion

    #region Object Matching Rules
    /// <summary>
    /// Creates a new Object Matching Rule for a Connected System Object Type.
    /// </summary>
    public async Task CreateObjectMatchingRuleAsync(ObjectMatchingRule rule)
    {
        // Use Entry().State instead of Add() to avoid graph traversal.
        // Add() traverses navigation properties and marks detached entities
        // (e.g. ConnectorDefinition via ConnectedSystemObjectType) as Added,
        // causing duplicate key violations.
        var entry = Repository.Database.Entry(rule);
        entry.State = EntityState.Added;

        foreach (var source in rule.Sources)
        {
            Repository.Database.Entry(source).State = EntityState.Added;
        }

        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Updates an existing Object Matching Rule.
    /// </summary>
    /// <remarks>
    /// A rule's sources are saved as a set: a source with no id is added, a persisted source the rule no longer holds
    /// is deleted, and the ones it keeps are saved as they now stand, since a caller may have edited one in place.
    /// The rule usually arrives untracked (JIM.Web loads NoTracking), so marking only the rule modified would save
    /// none of a change to its sources while reporting success, which is how a REST or PowerShell change of a rule's
    /// source was silently lost.
    /// <para>
    /// The context may already track another instance of the rule: loading its Synchronisation Rule does, since that
    /// load tracks the rules it includes. The values are then applied to the tracked instance, as attaching the copy
    /// would collide with it.
    /// </para>
    /// </remarks>
    public async Task UpdateObjectMatchingRuleAsync(ObjectMatchingRule rule)
    {
        await StageObjectMatchingRuleUpdateAsync(rule);
        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Marks an existing Object Matching Rule, and its sources as a set, for update, without saving. Shared by the
    /// single-rule update and the rule set save so the two cannot drift on how sources are reconciled.
    /// </summary>
    private async Task StageObjectMatchingRuleUpdateAsync(ObjectMatchingRule rule)
    {
        var keptIds = rule.Sources.Where(source => source.Id != 0).Select(source => source.Id).ToList();
        var removedIds = await Repository.Database.ObjectMatchingRuleSources
            .Where(source => source.ObjectMatchingRuleId == rule.Id && !keptIds.Contains(source.Id))
            .Select(source => source.Id)
            .ToListAsync();

        // Find tracked instances without DetectChanges, which would attach whatever untracked graph hangs off the
        // rule's navigations.
        var previousAutoDetect = Repository.Database.ChangeTracker.AutoDetectChangesEnabled;
        Repository.Database.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            var tracked = Repository.Database.ObjectMatchingRules.Local.FirstOrDefault(candidate => candidate.Id == rule.Id);
            if (tracked != null && !ReferenceEquals(tracked, rule))
                Repository.Database.Entry(tracked).CurrentValues.SetValues(rule);
            else
                Repository.Database.Entry(rule).State = EntityState.Modified; // Entry() rather than Update(): no graph traversal

            foreach (var removed in removedIds.Select(id =>
                         Repository.Database.ObjectMatchingRuleSources.Local.FirstOrDefault(source => source.Id == id)
                         ?? new ObjectMatchingRuleSource { Id = id }))
                Repository.Database.Entry(removed).State = EntityState.Deleted;

            // A kept source may have been edited in place, so it is saved too rather than assumed unchanged.
            foreach (var kept in rule.Sources.Where(source => source.Id != 0))
            {
                kept.ObjectMatchingRuleId = rule.Id;
                var trackedSource = Repository.Database.ObjectMatchingRuleSources.Local.FirstOrDefault(source => source.Id == kept.Id);
                if (trackedSource != null && !ReferenceEquals(trackedSource, kept))
                    Repository.Database.Entry(trackedSource).CurrentValues.SetValues(kept);
                else
                    Repository.Database.Entry(kept).State = EntityState.Modified;
            }

            foreach (var added in rule.Sources.Where(source => source.Id == 0))
            {
                added.ObjectMatchingRuleId = rule.Id;
                Repository.Database.Entry(added).State = EntityState.Added;
            }
        }
        finally
        {
            Repository.Database.ChangeTracker.AutoDetectChangesEnabled = previousAutoDetect;
        }
    }

    /// <summary>
    /// Makes the stored Simple mode Object Matching Rules of each Object Type the rules of its set, in one transaction.
    /// </summary>
    /// <remarks>
    /// Nothing is unique on <c>ObjectMatchingRules.Order</c> (see the model snapshot), so one save can reorder, add and
    /// remove in any statement order. Removed rules are deleted by their id, and their sources, and any configuration
    /// test case that covers them, go with them by the database's cascades, exactly as a single rule's deletion does; a
    /// Connected System Object's join provenance pointing at one is set null.
    /// <para>
    /// The rules arrive detached (JIM.Web runs NoTracking), so every entity is attached with an explicit state and the
    /// change tracker's DetectChanges is switched off for the whole method, including the save: the states are all
    /// explicit, and it would otherwise walk the navigations hanging off the rules (Object Type, Metaverse attribute,
    /// source attributes) and attach those already-stored rows, which a save may then write again. One transaction is
    /// opened unless the caller holds one, which the work joins.
    /// </para>
    /// </remarks>
    public async Task SaveObjectMatchingRuleSetsAsync(IReadOnlyCollection<ObjectMatchingRuleSet> ruleSets)
    {
        ArgumentNullException.ThrowIfNull(ruleSets);
        if (ruleSets.Count == 0)
            return;

        var database = Repository.Database;
        var relational = database.Database.IsRelational();
        await using var transaction = relational && database.Database.CurrentTransaction == null
            ? await database.Database.BeginTransactionAsync()
            : null;

        // Everything is checked before anything is staged, against what is stored inside the transaction.
        var storedIdsByObjectType = new Dictionary<int, List<int>>();
        foreach (var ruleSet in ruleSets)
        {
            if (storedIdsByObjectType.ContainsKey(ruleSet.ConnectedSystemObjectTypeId))
                throw new InvalidDataException($"Connected System Object Type {ruleSet.ConnectedSystemObjectTypeId} appears in more than one rule set.");

            var objectTypeId = ruleSet.ConnectedSystemObjectTypeId;
            var storedIds = await database.ObjectMatchingRules
                .Where(rule => rule.ConnectedSystemObjectTypeId == objectTypeId)
                .Select(rule => rule.Id)
                .ToListAsync();
            storedIdsByObjectType[objectTypeId] = storedIds;

            var seen = new HashSet<int>();
            foreach (var rule in ruleSet.Rules)
            {
                if (rule.SyncRuleId.HasValue || rule.SyncRule != null)
                    throw new InvalidDataException("Only Simple mode Object Matching Rules, which belong to a Connected System Object Type, can be saved as a rule set.");
                if (rule.ConnectedSystemObjectTypeId.HasValue && rule.ConnectedSystemObjectTypeId.Value != objectTypeId)
                    throw new InvalidDataException($"An Object Matching Rule names Connected System Object Type {rule.ConnectedSystemObjectTypeId} but is in the rule set of {objectTypeId}.");
                if (rule.Id != 0 && !storedIds.Contains(rule.Id))
                    throw new InvalidDataException($"Object Matching Rule {rule.Id} is not stored on Connected System Object Type {objectTypeId}; it may have been deleted since it was read.");
                if (rule.Id != 0 && !seen.Add(rule.Id))
                    throw new InvalidDataException($"Object Matching Rule {rule.Id} appears more than once in the rule set of Connected System Object Type {objectTypeId}.");
            }
        }

        var previousAutoDetect = database.ChangeTracker.AutoDetectChangesEnabled;
        database.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            foreach (var ruleSet in ruleSets)
            {
                var keptIds = ruleSet.Rules.Where(rule => rule.Id != 0).Select(rule => rule.Id).ToHashSet();
                foreach (var removedId in storedIdsByObjectType[ruleSet.ConnectedSystemObjectTypeId].Where(id => !keptIds.Contains(id)))
                {
                    var removed = database.ObjectMatchingRules.Local.FirstOrDefault(candidate => candidate.Id == removedId)
                                  ?? new ObjectMatchingRule { Id = removedId };
                    database.Entry(removed).State = EntityState.Deleted;
                }

                foreach (var rule in ruleSet.Rules)
                {
                    rule.ConnectedSystemObjectTypeId = ruleSet.ConnectedSystemObjectTypeId;
                    if (rule.Id != 0)
                    {
                        await StageObjectMatchingRuleUpdateAsync(rule);
                        continue;
                    }

                    // Entry() rather than Add(): no graph traversal, as in CreateObjectMatchingRuleAsync.
                    database.Entry(rule).State = EntityState.Added;
                    foreach (var source in rule.Sources)
                        database.Entry(source).State = EntityState.Added;
                }
            }

            await database.SaveChangesAsync();
        }
        finally
        {
            database.ChangeTracker.AutoDetectChangesEnabled = previousAutoDetect;
        }

        if (transaction != null)
            await transaction.CommitAsync();
    }

    /// <summary>
    /// Deletes an Object Matching Rule and its sources.
    /// </summary>
    public async Task DeleteObjectMatchingRuleAsync(ObjectMatchingRule rule)
    {
        // Remove all sources first
        Repository.Database.ObjectMatchingRuleSources.RemoveRange(rule.Sources);
        Repository.Database.ObjectMatchingRules.Remove(rule);
        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Gets an Object Matching Rule by ID with all related entities loaded.
    /// </summary>
    public async Task<ObjectMatchingRule?> GetObjectMatchingRuleAsync(int id)
    {
        return await Repository.Database.ObjectMatchingRules
            .AsSplitQuery()
            .Include(omr => omr.Sources)
                .ThenInclude(s => s.ConnectedSystemAttribute)
            .Include(omr => omr.TargetMetaverseAttribute)
            .Include(omr => omr.ConnectedSystemObjectType)
            .Include(omr => omr.MetaverseObjectType)
            .SingleOrDefaultAsync(omr => omr.Id == id);
    }

    public async Task<ObjectMatchingRule?> GetObjectMatchingRuleUntrackedAsync(int id)
    {
        return await Repository.Database.ObjectMatchingRules
            .AsNoTrackingWithIdentityResolution()
            .AsSplitQuery()
            .Include(omr => omr.Sources)
                .ThenInclude(s => s.ConnectedSystemAttribute)
            .Include(omr => omr.TargetMetaverseAttribute)
            .Include(omr => omr.ConnectedSystemObjectType)
            .Include(omr => omr.MetaverseObjectType)
            .SingleOrDefaultAsync(omr => omr.Id == id);
    }

    public async Task<List<ObjectMatchingRule>> GetObjectMatchingRulesAsync(IReadOnlyCollection<int> ids)
    {
        if (ids.Count == 0)
            return [];

        return await Repository.Database.ObjectMatchingRules
            .AsSplitQuery()
            .Include(omr => omr.Sources)
                .ThenInclude(s => s.ConnectedSystemAttribute)
            .Include(omr => omr.TargetMetaverseAttribute)
            .Where(omr => ids.Contains(omr.Id))
            .ToListAsync();
    }
    #endregion

    #region Connected System Objects
    /// <summary>
    /// Deletes the objects by id with raw SQL and brings the change tracker into line with the database's cascades
    /// (<see cref="ConnectedSystemObjectDeletionSql"/>, shared with the Synchronisation repository's delete by id). The
    /// objects need not be tracked, and nothing they refer to is attached.
    /// </summary>
    public async Task DeleteConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects)
    {
        await ConnectedSystemObjectDeletionSql.DeleteAsync(Repository.Database, connectedSystemObjects.Select(cso => cso.Id).ToHashSet());
    }

    /// <summary>
    /// Begins a transaction on the shared context when none is open, so writes made by separate statements land
    /// together; returns null when the caller already holds one, which the work then joins.
    /// </summary>
    private async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> BeginTransactionIfNoneAsync()
    {
        return Repository.Database.Database.CurrentTransaction == null
            ? await Repository.Database.Database.BeginTransactionAsync()
            : null;
    }

    /// <summary>
    /// Resolves a Connected System's name-candidate attribute ids, one list per tier of
    /// <see cref="ObjectNaming.ConnectedSystemNameAttributes"/> and in the same order. Each object type
    /// in the system may define its own copy of a candidate attribute (its own "cn", say), so each tier
    /// holds every attribute id whose name matches that candidate. Matching is case-insensitive because
    /// connector schemas belong to the customer's system, not to JIM.
    /// <para>
    /// Resolving ids once per query lets the sort and projection clauses filter on integer ids rather
    /// than repeating ILike comparisons against attribute names for every row.
    /// </para>
    /// </summary>
    private async Task<List<List<int>>> GetNameAttributeIdTiersAsync(int connectedSystemId, CancellationToken cancellationToken = default)
    {
        var candidateNames = ObjectNaming.ConnectedSystemNameAttributes.Select(n => n.ToLower()).ToList();
        var candidates = await Repository.Database.ConnectedSystemAttributes
            .Where(a => a.ConnectedSystemObjectType.ConnectedSystem.Id == connectedSystemId &&
                        candidateNames.Contains(a.Name.ToLower()))
            .Select(a => new { a.Id, a.Name })
            .ToListAsync(cancellationToken);

        return ObjectNaming.ConnectedSystemNameAttributes
            .Select(candidate => candidates
                .Where(a => string.Equals(a.Name, candidate, StringComparison.OrdinalIgnoreCase))
                .Select(a => a.Id)
                .ToList())
            .ToList();
    }

    /// <summary>
    /// Retrieves a page's worth of Connected System Object Headers for a specific system, with sort and range properties.
    /// This has a max page size of 100 objects.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the system to return CSOs for.</param>
    /// <param name="page">Which page to return results for, i.e. 1-n.</param>
    /// <param name="pageSize">How many Connected System Objects to return in this page of result.</param>
    /// <param name="querySortBy">What attribute to sort the results by.</param>
    /// <param name="queryRange">What time-range of results to restrict the query to. Tightly scoping the amount improves response times.</param>
    /// <exception cref="ArgumentOutOfRangeException"></exception>
    public async Task<PagedResultSet<ConnectedSystemObjectHeader>> GetConnectedSystemObjectHeadersAsync(
        int connectedSystemId,
        int page,
        int pageSize,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        IEnumerable<ConnectedSystemObjectStatus>? statusFilter = null,
        IEnumerable<int>? objectTypeFilter = null,
        IEnumerable<ConnectedSystemObjectJoinType>? joinTypeFilter = null,
        bool? hasUnresolvedReferences = null)
    {
        if (pageSize < 1)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be a positive number");

        if (page < 1)
            page = 1;

        // limit page size to avoid increasing latency unnecessarily
        if (pageSize > 100)
            pageSize = 100;

        var offset = (page - 1) * pageSize;
        var (results, grossCount) = await QueryConnectedSystemObjectHeadersByRangeAsync(
            connectedSystemId, offset, pageSize, searchQuery, sortBy, sortDescending,
            statusFilter, objectTypeFilter, joinTypeFilter, hasUnresolvedReferences, includeTotalCount: true);

        // Build paged result set
        var pagedResultSet = new PagedResultSet<ConnectedSystemObjectHeader>
        {
            PageSize = pageSize,
            // The count was requested above, so it is always present here; paging derives TotalPages from it and
            // cannot work without it. Stated as an invariant rather than dereferenced, so the compiler and CodeQL
            // both see a non-nullable value.
            TotalResults = grossCount ?? throw new InvalidOperationException(
                "The paged header read asked for the total match count and did not receive one."),
            CurrentPage = page,
            Results = results
        };

        if (page == 1 && pagedResultSet.TotalPages == 0)
            return pagedResultSet;

        // don't let users try and request a page that doesn't exist
        if (page <= pagedResultSet.TotalPages)
            return pagedResultSet;

        pagedResultSet.TotalResults = 0;
        pagedResultSet.Results.Clear();
        return pagedResultSet;
    }

    /// <summary>
    /// The largest window the range header reads in this repository will return, bounding the latency of a single
    /// read. It is deliberately five times the paged readers' page-size cap, because the two caps protect against
    /// different things: a page size is a number a person picked from a fixed list and never approaches 100, whereas
    /// a virtualiser asks for however many rows the viewport needs, and a cap it can actually reach truncates the
    /// window silently, rendering the shortfall as blank rows rather than raising anything.
    ///
    /// 500 puts it out of reach: the virtualised list grids are 100vh minus 320px at 36px per dense row plus the
    /// virtualiser's overscan, which peaks at roughly 474 rows at Chrome's minimum 25% zoom on a 4320px-tall
    /// display (the arithmetic lives with MetaverseRepository.MaxHeaderWindowSize, whose value this mirrors). If
    /// either the grid's height expression or its row height changes, redo that arithmetic rather than assuming
    /// this still holds.
    /// </summary>
    private const int MaxHeaderWindowSize = 500;

    /// <inheritdoc/>
    public async Task<RangeResultSet<ConnectedSystemObjectHeader>> GetConnectedSystemObjectHeadersRangeAsync(
        int connectedSystemId,
        int offset,
        int count,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        IEnumerable<ConnectedSystemObjectStatus>? statusFilter = null,
        IEnumerable<int>? objectTypeFilter = null,
        IEnumerable<ConnectedSystemObjectJoinType>? joinTypeFilter = null,
        bool includeTotalCount = true,
        bool? hasUnresolvedReferences = null,
        CancellationToken cancellationToken = default)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count), "count must be a positive number");

        if (offset < 0)
            offset = 0;

        if (count > MaxHeaderWindowSize)
            count = MaxHeaderWindowSize;

        var (results, grossCount) = await QueryConnectedSystemObjectHeadersByRangeAsync(
            connectedSystemId, offset, count, searchQuery, sortBy, sortDescending,
            statusFilter, objectTypeFilter, joinTypeFilter, hasUnresolvedReferences, includeTotalCount, cancellationToken);

        return new RangeResultSet<ConnectedSystemObjectHeader>
        {
            Results = results,
            TotalResults = grossCount
        };
    }

    /// <summary>
    /// Shared core for the paged and range Connected System Object header reads: builds the projected, filtered
    /// and sorted header window for an absolute <paramref name="offset"/>/<paramref name="count"/> and returns it
    /// alongside the total match count, or null for that total when <paramref name="includeTotalCount"/> is false.
    /// Callers own input validation and clamping; this method assumes sane values.
    /// </summary>
    private async Task<(List<ConnectedSystemObjectHeader> Results, int? TotalResults)> QueryConnectedSystemObjectHeadersByRangeAsync(
        int connectedSystemId,
        int offset,
        int count,
        string? searchQuery,
        string? sortBy,
        bool sortDescending,
        IEnumerable<ConnectedSystemObjectStatus>? statusFilter,
        IEnumerable<int>? objectTypeFilter,
        IEnumerable<ConnectedSystemObjectJoinType>? joinTypeFilter,
        bool? hasUnresolvedReferences,
        bool includeTotalCount,
        CancellationToken cancellationToken = default)
    {
        // Pre-resolve the name-candidate attribute IDs for this Connected System, one list per tier of
        // ObjectNaming.ConnectedSystemNameAttributes, to avoid repeated ILike string comparisons in the
        // sort and projection clauses. Each object type in the Connected System may define its own copy
        // of a candidate attribute, so a tier holds every matching attribute id.
        List<List<int>> nameAttributeIdTiers;
        using (ActivitySource.StartActivity("Cso.Headers.LoadNameAttrIds"))
        {
            nameAttributeIdTiers = await GetNameAttributeIdTiersAsync(connectedSystemId, cancellationToken);
        }

        // The sort and projection clauses below coalesce the tiers explicitly, so they must be extended
        // if the naming policy gains a tier. ConnectedSystemNameAttributeTierCountTests fails loudly if
        // they fall out of step.
        var nameTier1 = nameAttributeIdTiers[0];
        var nameTier2 = nameAttributeIdTiers[1];
        var nameTier3 = nameAttributeIdTiers[2];

        // Search matches any tier: a user typing a name should find the object whichever candidate
        // attribute happens to carry it.
        var allNameAttributeIds = nameAttributeIdTiers.SelectMany(tier => tier).ToList();


        var query = Repository.Database.ConnectedSystemObjects
            .Where(cso => cso.ConnectedSystem.Id == connectedSystemId);

        // Apply status filter if specified
        if (statusFilter != null)
        {
            var statuses = statusFilter.ToList();
            if (statuses.Count > 0)
            {
                query = query.Where(cso => statuses.Contains(cso.Status));
            }
        }

        // Apply object type filter if specified
        if (objectTypeFilter != null)
        {
            var typeIds = objectTypeFilter.ToList();
            if (typeIds.Count > 0)
            {
                query = query.Where(cso => typeIds.Contains(cso.Type.Id));
            }
        }

        // Apply join type filter if specified
        if (joinTypeFilter != null)
        {
            var joinTypes = joinTypeFilter.ToList();
            if (joinTypes.Count > 0)
            {
                query = query.Where(cso => joinTypes.Contains(cso.JoinType));
            }
        }

        // Apply the unresolved references filter if specified (#959). The predicate is the partial index's own, so the
        // planner can answer it from IX_ConnectedSystemObjectAttributeValues_CsoId_Unresolved.
        if (hasUnresolvedReferences is { } wantsUnresolved)
        {
            query = wantsUnresolved
                ? query.Where(cso => cso.AttributeValues.Any(av => av.UnresolvedReferenceValue != null && av.ReferenceValueId == null))
                : query.Where(cso => !cso.AttributeValues.Any(av => av.UnresolvedReferenceValue != null && av.ReferenceValueId == null));
        }

        // Apply search filter - search on display name, external ID, or secondary external ID
        // Search is case-insensitive for user convenience.
        // The external ID clauses match against ExternalIdValueText, the same rendering the sort clauses
        // and the projection below use, so typing an anchor exactly as the External Id column shows it
        // finds the row whichever typed column that anchor is stored in (#1286). Matching StringValue
        // alone silently returned nothing for every Active Directory and Samba AD object, whose objectGUID
        // anchor lives in GuidValue.
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var searchPattern = LikePattern.Contains(searchQuery);
            query = query.Where(cso =>
                // Search the name candidates (using pre-resolved attribute IDs instead of ILike on name)
                cso.AttributeValues.Any(av =>
                    allNameAttributeIds.Contains(av.AttributeId) &&
                    av.StringValue != null &&
                    EF.Functions.ILike(av.StringValue, searchPattern)) ||
                // Search external ID (primary)
                cso.AttributeValues
                    .Where(av => av.AttributeId == cso.ExternalIdAttributeId)
                    .AsQueryable()
                    .Select(ExternalIdValueText.FromAttributeValue)
                    .Any(externalIdText => EF.Functions.ILike(externalIdText!, searchPattern)) ||
                // Search secondary external ID
                (cso.SecondaryExternalIdAttributeId != null &&
                 cso.AttributeValues
                    .Where(av => av.AttributeId == cso.SecondaryExternalIdAttributeId)
                    .AsQueryable()
                    .Select(ExternalIdValueText.FromAttributeValue)
                    .Any(externalIdText => EF.Functions.ILike(externalIdText!, searchPattern))));
        }

        // Apply sorting
        query = sortBy?.ToLower() switch
        {
            // Sorts on the rendered external ID, so the ordering matches what the External Id column
            // shows rather than treating every non-Text anchor as null (#1286).
            "externalid" => sortDescending
                ? query.OrderByDescending(cso => cso.AttributeValues
                    .Where(av => av.AttributeId == cso.ExternalIdAttributeId)
                    .AsQueryable()
                    .Select(ExternalIdValueText.FromAttributeValue)
                    .FirstOrDefault())
                : query.OrderBy(cso => cso.AttributeValues
                    .Where(av => av.AttributeId == cso.ExternalIdAttributeId)
                    .AsQueryable()
                    .Select(ExternalIdValueText.FromAttributeValue)
                    .FirstOrDefault()),
            "secondaryexternalid" => sortDescending
                ? query.OrderByDescending(cso => cso.AttributeValues
                    .Where(av => av.AttributeId == cso.SecondaryExternalIdAttributeId)
                    .AsQueryable()
                    .Select(ExternalIdValueText.FromAttributeValue)
                    .FirstOrDefault())
                : query.OrderBy(cso => cso.AttributeValues
                    .Where(av => av.AttributeId == cso.SecondaryExternalIdAttributeId)
                    .AsQueryable()
                    .Select(ExternalIdValueText.FromAttributeValue)
                    .FirstOrDefault()),
            // Sorts on the resolved name, coalescing the naming tiers in preference order so the sort
            // key matches what the Display Name column actually renders.
            "displayname" => sortDescending
                ? query.OrderByDescending(cso =>
                    cso.AttributeValues.Where(av => nameTier1.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault()
                    ?? cso.AttributeValues.Where(av => nameTier2.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault()
                    ?? cso.AttributeValues.Where(av => nameTier3.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault())
                : query.OrderBy(cso =>
                    cso.AttributeValues.Where(av => nameTier1.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault()
                    ?? cso.AttributeValues.Where(av => nameTier2.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault()
                    ?? cso.AttributeValues.Where(av => nameTier3.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault()),
            "type" => sortDescending
                ? query.OrderByDescending(cso => cso.Type.Name)
                : query.OrderBy(cso => cso.Type.Name),
            "datejoined" => sortDescending
                ? query.OrderByDescending(cso => cso.DateJoined)
                : query.OrderBy(cso => cso.DateJoined),
            "status" => sortDescending
                ? query.OrderByDescending(cso => cso.Status)
                : query.OrderBy(cso => cso.Status),
            "jointype" => sortDescending
                ? query.OrderByDescending(cso => cso.JoinType)
                : query.OrderBy(cso => cso.JoinType),
            _ => sortDescending
                ? query.OrderByDescending(cso => cso.Created)
                : query.OrderBy(cso => cso.Created)
        };

        // Count query. It scans every matching object rather than a window of them, so it is the expensive half
        // of this method at scale and is skipped entirely when the caller already holds the total. Sorting cannot
        // change how many objects match, so a caller only has to re-count when the filters change.
        int? totalCount = null;
        if (includeTotalCount)
        {
            using var countSpan = ActivitySource.StartActivity("Cso.Headers.Count");
            totalCount = await query.CountAsync(cancellationToken);
            countSpan?.SetTag("totalCount", totalCount);
        }

        // Apply the window
        var pagedObjects = query.Skip(offset).Take(count);

        // Project to header DTO using scalar correlated subqueries throughout. The previous shape
        // used a from-from-Include left join over PendingExports plus two SingleOrDefault calls
        // returning full ConnectedSystemObjectAttributeValue entities; that materialised tens of
        // entities per row and dominated the query at ~3 s for a 10-row page. The shape below
        // returns only the scalar strings the page actually renders.
        var selectedObjects = pagedObjects
            .Select(cso => new ConnectedSystemObjectHeader
            {
                Id = cso.Id,
                ConnectedSystemId = cso.ConnectedSystemId,
                Created = cso.Created,
                DateJoined = cso.DateJoined,
                JoinType = cso.JoinType,
                LastUpdated = cso.LastUpdated,
                Status = cso.Status,
                TypeId = cso.Type.Id,
                TypeName = cso.Type.Name,
                DisplayName =
                    cso.AttributeValues.Where(av => nameTier1.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault()
                    ?? cso.AttributeValues.Where(av => nameTier2.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault()
                    ?? cso.AttributeValues.Where(av => nameTier3.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault(),
                // Rendered from whichever typed column the anchor occupies, via the same expression the
                // search and sort clauses above use (#1286).
                ExternalIdValue = cso.AttributeValues
                    .Where(av => av.AttributeId == cso.ExternalIdAttributeId)
                    .AsQueryable()
                    .Select(ExternalIdValueText.FromAttributeValue)
                    .FirstOrDefault(),
                ExternalIdAttributeName = cso.AttributeValues
                    .Where(av => av.AttributeId == cso.ExternalIdAttributeId)
                    .Select(av => av.Attribute.Name)
                    .FirstOrDefault(),
                SecondaryExternalIdValue = cso.SecondaryExternalIdAttributeId == null
                    ? null
                    : cso.AttributeValues
                        .Where(av => av.AttributeId == cso.SecondaryExternalIdAttributeId)
                        .AsQueryable()
                        .Select(ExternalIdValueText.FromAttributeValue)
                        .FirstOrDefault(),
                SecondaryExternalIdAttributeName = cso.SecondaryExternalIdAttributeId == null
                    ? null
                    : cso.AttributeValues
                        .Where(av => av.AttributeId == cso.SecondaryExternalIdAttributeId)
                        .Select(av => av.Attribute.Name)
                        .FirstOrDefault(),
                // Pending Export fields: scalar correlated subqueries; no Includes, no left join.
                HasPendingExport = Repository.Database.PendingExports.Any(pe => pe.ConnectedSystemObjectId == cso.Id),
                PendingExportId = Repository.Database.PendingExports
                    .Where(pe => pe.ConnectedSystemObjectId == cso.Id)
                    .Select(pe => (Guid?)pe.Id)
                    .FirstOrDefault(),
                PendingExportStatus = Repository.Database.PendingExports
                    .Where(pe => pe.ConnectedSystemObjectId == cso.Id)
                    .Select(pe => (PendingExportStatus?)pe.Status)
                    .FirstOrDefault(),
                PendingExportChangeType = Repository.Database.PendingExports
                    .Where(pe => pe.ConnectedSystemObjectId == cso.Id)
                    .Select(pe => (PendingExportChangeType?)pe.ChangeType)
                    .FirstOrDefault(),
                PendingExportFailingSince = Repository.Database.PendingExports
                    .Where(pe => pe.ConnectedSystemObjectId == cso.Id)
                    .Select(pe => pe.FailingSince)
                    .FirstOrDefault(),
                // Only surfaced when the object has no name yet; the naming tiers already cover cn, so
                // no ad-hoc attribute-name match is needed here.
                PendingDisplayName = cso.AttributeValues.Any(av => allNameAttributeIds.Contains(av.AttributeId))
                    ? null
                    : Repository.Database.PendingExports
                        .Where(pe => pe.ConnectedSystemObjectId == cso.Id)
                        .SelectMany(pe => pe.AttributeValueChanges)
                        .Where(avc => allNameAttributeIds.Contains(avc.AttributeId))
                        .Select(avc => avc.StringValue)
                        .FirstOrDefault(),
                // A Pending Export carries the same typed value columns as a Connected System Object
                // Attribute Value, so it needs the same rendering (#1286).
                PendingExternalId = Repository.Database.PendingExports
                    .Where(pe => pe.ConnectedSystemObjectId == cso.Id)
                    .SelectMany(pe => pe.AttributeValueChanges)
                    .Where(avc => avc.AttributeId == cso.ExternalIdAttributeId)
                    .Select(ExternalIdValueText.FromPendingExportAttributeValueChange)
                    .FirstOrDefault(),
                // Read through the same partial index as the filter above, so counting a large group's members
                // reads only those still unresolved.
                UnresolvedReferenceCount = cso.AttributeValues.Count(av => av.UnresolvedReferenceValue != null && av.ReferenceValueId == null),
                PendingSecondaryExternalId = cso.SecondaryExternalIdAttributeId == null ||
                                              cso.AttributeValues.Any(av => av.AttributeId == cso.SecondaryExternalIdAttributeId)
                    ? null
                    : Repository.Database.PendingExports
                        .Where(pe => pe.ConnectedSystemObjectId == cso.Id)
                        .SelectMany(pe => pe.AttributeValueChanges)
                        .Where(avc => avc.Attribute.IsSecondaryExternalId)
                        .Select(ExternalIdValueText.FromPendingExportAttributeValueChange)
                        .FirstOrDefault()
            });
        List<ConnectedSystemObjectHeader> results;
        using (var pageSpan = ActivitySource.StartActivity("Cso.Headers.LoadPage"))
        {
            results = await selectedObjects.ToListAsync(cancellationToken);
            pageSpan?.SetTag("returned", results.Count);
        }

        return (results, totalCount);
    }

    /// <summary>
    /// Retrieves a page's worth of Connected System Objects for a specific system.
    /// This has a max page size of 500 objects.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the system to return CSOs for.</param>
    /// <param name="page">Which page to return results for, i.e. 1-n.</param>
    /// <param name="pageSize">How many Connected System Objects to return in this page of result.</param>
    /// <exception cref="ArgumentOutOfRangeException"></exception>
    public async Task<PagedResultSet<ConnectedSystemObject>> GetConnectedSystemObjectsAsync(
        int connectedSystemId,
        int page,
        int pageSize,
        int? knownTotalCount = null,
        Guid? afterId = null,
        int? objectTypeId = null,
        DateTime? createdOnOrAfter = null,
        IReadOnlyCollection<Guid>? onlyIds = null)
    {
        if (pageSize < 1)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be a positive number");

        if (page < 1)
            page = 1;

        // limit page size to avoid increasing latency unnecessarily
        if (pageSize > MaxSyncPageSize)
            pageSize = MaxSyncPageSize;

        // Use caller-provided count when available (e.g. full sync already counted at start),
        // otherwise query the database. Eliminates redundant COUNT(*) at scale.
        var grossCount = knownTotalCount
            ?? await Repository.Database.ConnectedSystemObjects.CountAsync(q => q.ConnectedSystemId == connectedSystemId);
        var offset = (page - 1) * pageSize;

        // Keyset pagination for sequential callers (full sync): filtering on Id > cursor keeps
        // every page O(pageSize), where OFFSET re-scans and discards all prior rows so per-page
        // cost grows with page number (measured at Scale500k25kGroups: 977s across 1,050 page
        // loads, ~200ms early pages degrading to ~1.5s late ones). The cursor must be the last
        // row of the previous page exactly as the database returned it: PostgreSQL orders uuids
        // bytewise, which differs from .NET's Guid.CompareTo, so a client-side "max" would skip
        // rows. Guid.CompareTo below translates to the native uuid comparison in SQL; the
        // in-memory provider orders and compares with the same .NET semantics, so each engine
        // is self-consistent.
        var afterIdValue = afterId ?? Guid.Empty;

        // Full Include chain for every object on the page: a Full Synchronisation evaluates every object (#891).
        var csoQuery = ApplySyncPageFilters(Repository.Database.ConnectedSystemObjects
            .Include(cso => cso.Type)
            .Include(cso => cso.AttributeValues)
                .ThenInclude(av => av.Attribute)
            .Where(q => q.ConnectedSystemId == connectedSystemId), objectTypeId, createdOnOrAfter, onlyIds)
            .OrderBy(cso => cso.Id)
            .AsQueryable();

        csoQuery = afterId.HasValue
            ? csoQuery.Where(cso => cso.Id.CompareTo(afterIdValue) > 0)
            : csoQuery.Skip(offset);
        List<ConnectedSystemObject> results;
        using (var loadSpan = ActivitySource.StartActivity("Cso.Page.LoadWithAttributeValues"))
        {
            results = await csoQuery.Take(pageSize).ToListAsync();
            loadSpan?.SetTag("attributeValueCount", results.Sum(cso => cso.AttributeValues.Count));
        }

        // Populate ReferenceValue navigations via direct SQL — bypasses EF Include materialisation.
        await PopulateReferenceValuesAsync(results);

        // Load MVOs separately — EF relationship fixup populates cso.MetaverseObject automatically.
        await LoadMetaverseObjectsForCsosAsync(results);

        // now with all the ids we know how many total results there are and so can populate paging info
        var pagedResultSet = new PagedResultSet<ConnectedSystemObject>
        {
            PageSize = pageSize,
            TotalResults = grossCount,
            CurrentPage = page,
            Results = results
        };

        // A keyset caller pages until a page comes back empty (#2092): the count it passed was taken when the run
        // started, and rows can enter the set after it, so a page beyond it is not "a page that doesn't exist".
        if (afterId.HasValue)
            return pagedResultSet;

        if (page == 1 && pagedResultSet.TotalPages == 0)
            return pagedResultSet;

        // don't let callers try and request a page that doesn't exist
        if (page <= pagedResultSet.TotalPages)
            return pagedResultSet;

        pagedResultSet.TotalResults = 0;
        pagedResultSet.Results.Clear();
        return pagedResultSet;

    }

    /// <summary>
    /// The closing sweep's id page for a Full Synchronisation (#2861): the selection <see cref="GetConnectedSystemObjectsAsync"/>
    /// makes for the sweep, ids only. See <see cref="ISyncRepository.GetConnectedSystemObjectIdsAsync"/>.
    /// </summary>
    public Task<List<Guid>> GetConnectedSystemObjectIdsAsync(int connectedSystemId, int pageSize, Guid afterId, DateTime createdOnOrAfter)
        => LoadSweepIdPageAsync(ApplySyncPageFilters(
            Repository.Database.ConnectedSystemObjects.Where(q => q.ConnectedSystemId == connectedSystemId), null, createdOnOrAfter), pageSize, afterId);

    /// <summary>
    /// One keyset page of a closing sweep's selection, ids only (#2861): ordered, cursored and capped exactly as the page
    /// loaders are, so the ids are the objects the matching page load would have returned, without loading their values,
    /// reference targets or Metaverse Objects, and without tracking anything. A projection onto the key, in EF so the
    /// selection is the very expression the page loader filters with rather than a second copy of it in SQL.
    /// </summary>
    private static async Task<List<Guid>> LoadSweepIdPageAsync(IQueryable<ConnectedSystemObject> selection, int pageSize, Guid afterId)
    {
        if (pageSize < 1)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be a positive number");

        // The page load that follows must be able to return every id this page holds.
        if (pageSize > MaxSyncPageSize)
            pageSize = MaxSyncPageSize;

        using var span = ActivitySource.StartActivity("Cso.Page.LoadSweepIds");
        var ids = await selection
            .OrderBy(cso => cso.Id)
            .Where(cso => cso.Id.CompareTo(afterId) > 0)
            .Take(pageSize)
            .Select(cso => cso.Id)
            .ToListAsync();
        span?.SetTag("idCount", ids.Count);
        return ids;
    }

    /// <summary>
    /// Returns all the CSOs for a Connected System that are marked as Obsolete.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the system to return CSOs for.</param>
    /// <param name="returnAttributes">Controls whether ConnectedSystemObject.AttributeValues[n].Attribute is populated. By default, it isn't for performance reasons.</param>
    public async Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsObsoleteAsync(int connectedSystemId, bool returnAttributes)
    {
        // start building the query for all the obsolete CSOs for a particular system.
        var query = Repository.Database.ConnectedSystemObjects.Include(cso => cso.AttributeValues);
        
        // for optimum performance, do not include attributes
        // if you need details from the attribute, get the schema upfront and then lookup the Attribute in the schema whilst in memory
        // using the cso.AttributeValues[n].AttributeId accessor to look up against the schema.
        if (returnAttributes)
            query.ThenInclude(av => av.Attribute);

        // add the Connected System filter
        var objects = from cso in query.Where(q => 
                q.ConnectedSystem.Id == connectedSystemId &&
                q.Status == ConnectedSystemObjectStatus.Obsolete)
            select cso;

        return await objects.ToListAsync();
    }
    
    /// <summary>
    /// Returns all the CSOs for a Connected System that are not joined to Metaverse Objects.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the system to return CSOs for.</param>
    /// <param name="returnAttributes">Controls whether ConnectedSystemObject.AttributeValues[n].Attribute is populated. By default, it isn't for performance reasons.</param>
    public async Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsUnJoinedAsync(int connectedSystemId, bool returnAttributes)
    {
        // start building the query for all the obsolete CSOs for a particular system.
        var query = Repository.Database.ConnectedSystemObjects.Include(cso => cso.AttributeValues);

        // for optimum performance, do not include attributes
        // if you need details from the attribute, get the schema upfront and then lookup the Attribute in the schema whilst in memory
        // using the cso.AttributeValues[n].AttributeId accessor to look up against the schema.
        if (returnAttributes)
            query.ThenInclude(av => av.Attribute);

        // add the Connected System filter
        var objects = from cso in query.Where(q =>
                q.ConnectedSystem.Id == connectedSystemId &&
                q.MetaverseObject == null)
            select cso;

        return await objects.ToListAsync();
    }

    /// <summary>
    /// Retrieves a page's worth of Connected System Objects for a specific system that have been modified since a given timestamp.
    /// Used for delta synchronisation to process only changed objects.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the system to return CSOs for.</param>
    /// <param name="modifiedSince">Only return CSOs where LastUpdated is greater than this timestamp.</param>
    /// <param name="page">Which page to return results for, i.e. 1-n.</param>
    /// <param name="pageSize">How many Connected System Objects to return in this page of result.</param>
    /// <exception cref="ArgumentOutOfRangeException"></exception>
    public Task<PagedResultSet<ConnectedSystemObject>> GetConnectedSystemObjectsModifiedSinceAsync(
        int connectedSystemId,
        DateTime modifiedSince,
        int page,
        int pageSize,
        int? knownTotalCount = null,
        Guid? afterId = null,
        int? objectTypeId = null,
        DateTime? createdOnOrAfter = null)
        => GetConnectedSystemObjectsModifiedSinceAsync(connectedSystemId, modifiedSince, page, pageSize, knownTotalCount, afterId, objectTypeId,
            createdOnOrAfter, valueLoadPlan: null);

    /// <summary>
    /// As <see cref="GetConnectedSystemObjectsModifiedSinceAsync(int, DateTime, int, int, int?, Guid?, int?, DateTime?)"/>,
    /// leaving out of each object the attributes <paramref name="valueLoadPlan"/> allows (#2818; see
    /// <see cref="LoadModifiedPageLeavingAttributesOutAsync"/>). Null loads every object whole, exactly as before.
    /// </summary>
    public async Task<PagedResultSet<ConnectedSystemObject>> GetConnectedSystemObjectsModifiedSinceAsync(
        int connectedSystemId,
        DateTime modifiedSince,
        int page,
        int pageSize,
        int? knownTotalCount,
        Guid? afterId,
        int? objectTypeId,
        DateTime? createdOnOrAfter,
        SynchronisationValueLoadPlan? valueLoadPlan,
        IReadOnlyCollection<Guid>? onlyIds = null)
    {
        if (pageSize < 1)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be a positive number");

        if (page < 1)
            page = 1;

        // limit page size to avoid increasing latency unnecessarily
        if (pageSize > MaxSyncPageSize)
            pageSize = MaxSyncPageSize;

        // Shallow Include chain — same approach as GetConnectedSystemObjectsAsync.
        // ReferenceValue navigations populated via direct SQL (PopulateReferenceValuesAsync).
        //
        // WhereModifiedSince checks the three marks AND Created/LastUpdated because:
        // - SynchronisationPending (#2092): set by every writer with the change it announces and cleared only by the
        //   synchronisation that processed the object, under the row version its load read. This is what makes the
        //   selection commit-order safe: a change committed while a run was in flight carries a timestamp below the
        //   watermark that run then wrote, but keeps its mark. Served by the partial index
        //   IX_ConnectedSystemObjects_ConnectedSystemId_SynchronisationPending.
        // - DerivedInputChangePending (#1750): an unchanged CSO whose Metaverse-Derived Attribute Flow input was
        //   changed by another system's synchronisation; without it a delta would never re-derive the value.
        //   Served by the partial index IX_ConnectedSystemObjects_ConnectedSystemId_DerivedInputChangePending.
        // - ScopeReviewPending (#892): an unchanged CSO the Temporal Scope Reconciler flagged because the clock carried
        //   it into or out of a relative-date scope; without it only a Full Synchronisation would ever apply the change.
        //   Served by the partial index IX_ConnectedSystemObjects_ConnectedSystemId_ScopeReviewPending.
        // - Created/LastUpdated > watermark: belt and braces for any writer that misses the mark, and for objects
        //   written before the mark existed.
        // Order by Id for consistent pagination.
        // AsTracking: CSOs are modified during sync processing, and the included Attribute entities
        // must identity-fix with already-tracked instances from the Connected System/Synchronisation Rule queries.
        // The selection is built with and without the values (#2818): a page that leaves attributes out reads its objects
        // first, then their values.
        IQueryable<ConnectedSystemObject> Selection(bool withValues)
        {
            IQueryable<ConnectedSystemObject> query = Repository.Database.ConnectedSystemObjects
                .AsTracking()
                .Include(cso => cso.Type);
            if (withValues)
                query = query.Include(cso => cso.AttributeValues).ThenInclude(av => av.Attribute);

            return ApplySyncPageFilters(WhereModifiedSince(query, connectedSystemId, modifiedSince), objectTypeId, createdOnOrAfter, onlyIds)
                .OrderBy(cso => cso.Id);
        }

        // Get count with lightweight query (no includes)
        // Use caller-provided count when available, otherwise query the database.
        var grossCount = knownTotalCount
            ?? await Repository.Database.ConnectedSystemObjects
                .CountAsync(cso => cso.ConnectedSystemId == connectedSystemId &&
                                  (cso.SynchronisationPending ||
                                   cso.DerivedInputChangePending ||
                                   cso.ScopeReviewPending ||
                                   cso.Created > modifiedSince ||
                                   (cso.LastUpdated.HasValue && cso.LastUpdated.Value > modifiedSince)));

        // Keyset cursor (see ISyncRepository.GetConnectedSystemObjectsModifiedSinceAsync): delta sync deletes each
        // page's obsolete CSOs at the page boundary, so an OFFSET into the shrinking modified set skips rows. The
        // cursor must be the last row of the previous page exactly as returned; Guid.CompareTo translates to the
        // native uuid comparison, matching the ORDER BY above.
        var offset = (page - 1) * pageSize;
        var afterIdValue = afterId ?? Guid.Empty;
        IQueryable<ConnectedSystemObject> Paged(bool withValues) => afterId.HasValue
            ? Selection(withValues).Where(cso => cso.Id.CompareTo(afterIdValue) > 0).Take(pageSize)
            : Selection(withValues).Skip(offset).Take(pageSize);

        // The Delta Synchronisation's counterpart of the Full Synchronisation's Cso.Page.LoadWithAttributeValues: a
        // modified group brings its whole membership with it (#2669).
        List<ConnectedSystemObject> results;
        using (var loadSpan = ActivitySource.StartActivity("Cso.Page.LoadModifiedWithAttributeValues"))
        {
            // #2818: a type the plan leaves attributes out of is loaded in steps; every other page exactly as before.
            var leavesAttributesOut = valueLoadPlan is { LeavesNothingOut: false } &&
                                      (!objectTypeId.HasValue || valueLoadPlan.AttributesByObjectTypeId.ContainsKey(objectTypeId.Value)) &&
                                      Repository.Database.Database.IsRelational();
            results = leavesAttributesOut
                ? await LoadModifiedPageLeavingAttributesOutAsync(Paged(withValues: false), valueLoadPlan!, loadSpan)
                : await Paged(withValues: true).ToListAsync();
            loadSpan?.SetTag("csoCount", results.Count);
            loadSpan?.SetTag("attributeValueCount", results.Sum(cso => cso.AttributeValues.Count));
        }

        await PopulateReferenceValuesAsync(results);
        await LoadMetaverseObjectsForCsosAsync(results);

        // Build the paged result set
        var pagedResultSet = new PagedResultSet<ConnectedSystemObject>
        {
            PageSize = pageSize,
            TotalResults = grossCount,
            CurrentPage = page,
            Results = results
        };

        // A keyset caller pages until a page comes back empty (#2092): the count it passed was taken when the run
        // started, and rows can enter the set after it, so a page beyond it is not "a page that doesn't exist".
        if (afterId.HasValue)
            return pagedResultSet;

        if (page == 1 && pagedResultSet.TotalPages == 0)
            return pagedResultSet;

        // don't let callers try and request a page that doesn't exist
        if (page <= pagedResultSet.TotalPages)
            return pagedResultSet;

        pagedResultSet.TotalResults = 0;
        pagedResultSet.Results.Clear();
        return pagedResultSet;
    }

    /// <summary>
    /// The closing sweep's id page for a Delta Synchronisation (#2861): the selection
    /// <see cref="GetConnectedSystemObjectsModifiedSinceAsync(int, DateTime, int, int, int?, Guid?, int?, DateTime?, SynchronisationValueLoadPlan?, IReadOnlyCollection{Guid}?)"/>
    /// makes for the sweep, ids only. See <see cref="ISyncRepository.GetConnectedSystemObjectIdsModifiedSinceAsync"/>.
    /// </summary>
    public Task<List<Guid>> GetConnectedSystemObjectIdsModifiedSinceAsync(int connectedSystemId, DateTime modifiedSince, int pageSize, Guid afterId,
        DateTime createdOnOrAfter)
        => LoadSweepIdPageAsync(ApplySyncPageFilters(
            WhereModifiedSince(Repository.Database.ConnectedSystemObjects, connectedSystemId, modifiedSince), null, createdOnOrAfter), pageSize, afterId);

    /// <summary>
    /// The objects a Full Synchronisation page would load, ids with their value counts (#2934). See
    /// <see cref="ISyncRepository.GetConnectedSystemObjectValueCountsAsync"/>.
    /// </summary>
    public Task<List<(Guid Id, int ValueCount)>> GetConnectedSystemObjectValueCountsAsync(int connectedSystemId, int pageSize, Guid afterId,
        int? objectTypeId, DateTime? createdOnOrAfter, IReadOnlyCollection<Guid>? onlyIds, int valueCountCap)
        => LoadValueCountPageAsync(ApplySyncPageFilters(
            Repository.Database.ConnectedSystemObjects.Where(q => q.ConnectedSystemId == connectedSystemId), objectTypeId, createdOnOrAfter, onlyIds),
            pageSize, afterId, valueCountCap);

    /// <summary>
    /// The objects a Delta Synchronisation page would load, ids with their value counts (#2934). See
    /// <see cref="ISyncRepository.GetConnectedSystemObjectValueCountsModifiedSinceAsync"/>.
    /// </summary>
    public Task<List<(Guid Id, int ValueCount)>> GetConnectedSystemObjectValueCountsModifiedSinceAsync(int connectedSystemId, DateTime modifiedSince,
        int pageSize, Guid afterId, int? objectTypeId, DateTime? createdOnOrAfter, IReadOnlyCollection<Guid>? onlyIds, int valueCountCap,
        SynchronisationValueLoadPlan? valueLoadPlan = null, IReadOnlyCollection<Guid>? earlierCandidateIds = null)
    {
        var selection = ApplySyncPageFilters(
            WhereModifiedSince(Repository.Database.ConnectedSystemObjects, connectedSystemId, modifiedSince), objectTypeId, createdOnOrAfter, onlyIds);

        // The same test the page load makes (#2818): a page that may leave attributes out is counted as it would load.
        var leavesAttributesOut = valueLoadPlan is { LeavesNothingOut: false } &&
                                  (!objectTypeId.HasValue || valueLoadPlan.AttributesByObjectTypeId.ContainsKey(objectTypeId.Value)) &&
                                  Repository.Database.Database.IsRelational();
        return leavesAttributesOut
            ? LoadValueCountPageLeavingAttributesOutAsync(selection, pageSize, afterId, valueCountCap, valueLoadPlan!, earlierCandidateIds ?? [])
            : LoadValueCountPageAsync(selection, pageSize, afterId, valueCountCap);
    }

    /// <summary>
    /// One keyset page of a page loader's selection, ids with their value counts (#2934): ordered, cursored and capped as
    /// the page loaders are, so the ids are the objects the matching page load would return, in its order. In EF, as the
    /// sweep's id page is, so the selection is the very expression the page loader filters with.
    /// </summary>
    /// <remarks>
    /// Each object's values are counted by a correlated subquery that stops at <paramref name="valueCountCap"/>, read
    /// through <c>IX_ConnectedSystemObjectAttributeValues_CsoId_AttributeId</c> (ordered by the index's second column, so
    /// the limit ends the scan): a page of people reads about 6,000 index entries, which the page load then reads again
    /// from a warm cache, and a 500,000-member group no more than the cap. Over a whole run this is one more read of each
    /// value's index entry, a page at a time; no table is scanned.
    /// </remarks>
    private static async Task<List<(Guid Id, int ValueCount)>> LoadValueCountPageAsync(IQueryable<ConnectedSystemObject> selection, int pageSize,
        Guid afterId, int valueCountCap)
    {
        if (pageSize < 1)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be a positive number");
        if (valueCountCap < 1)
            throw new ArgumentOutOfRangeException(nameof(valueCountCap), "valueCountCap must be a positive number");

        // The page load that follows must be able to return every object this page counts.
        if (pageSize > MaxSyncPageSize)
            pageSize = MaxSyncPageSize;

        using var span = ActivitySource.StartActivity("Cso.Page.CountValues");
        var rows = await selection
            .OrderBy(cso => cso.Id)
            .Where(cso => cso.Id.CompareTo(afterId) > 0)
            .Take(pageSize)
            .Select(cso => new
            {
                cso.Id,
                ValueCount = cso.AttributeValues.OrderBy(av => av.AttributeId).Take(valueCountCap).Count()
            })
            .AsNoTracking()
            .ToListAsync();
        span?.SetTag("objectCount", rows.Count);
        span?.SetTag("valueCount", rows.Sum(r => (long)r.ValueCount));
        return rows.Select(r => (r.Id, r.ValueCount)).ToList();
    }

    /// <summary>
    /// The Delta Synchronisation's selection: this Connected System's objects carrying any of the three marks, or created
    /// or updated after <paramref name="modifiedSince"/>. Shared by its page load and its closing sweep's id page (#2861),
    /// so the two cannot select differently.
    /// </summary>
    private static IQueryable<ConnectedSystemObject> WhereModifiedSince(IQueryable<ConnectedSystemObject> query, int connectedSystemId,
        DateTime modifiedSince)
        => query.Where(cso => cso.ConnectedSystemId == connectedSystemId &&
                              (cso.SynchronisationPending ||
                               cso.DerivedInputChangePending ||
                               cso.ScopeReviewPending ||
                               cso.Created > modifiedSince ||
                               (cso.LastUpdated.HasValue && cso.LastUpdated.Value > modifiedSince)));

    /// <summary>
    /// The page loaders cap a page at this many objects, to avoid increasing latency unnecessarily; a closing sweep's id
    /// page is capped the same, so the load that follows it can return every id it holds (#2861).
    /// </summary>
    private const int MaxSyncPageSize = Constants.SynchronisationLimits.MaxPageSize;

    /// <summary>
    /// The optional filters both synchronisation page loaders share (#2492): one Object Type, so a run can page through
    /// types in dependency order (served by <c>IX_ConnectedSystemObjects_ConnectedSystemId_TypeId_Id</c>, which keeps
    /// the keyset cursor O(pageSize) within the type); a creation floor, for the closing sweep that picks up objects
    /// created while the run was in flight; and a set of ids, so the sweep loads only those of an id page the type walks
    /// did not hand out (#2861).
    /// </summary>
    private static IQueryable<ConnectedSystemObject> ApplySyncPageFilters(
        IQueryable<ConnectedSystemObject> query, int? objectTypeId, DateTime? createdOnOrAfter, IReadOnlyCollection<Guid>? onlyIds = null)
    {
        if (objectTypeId.HasValue)
        {
            var typeId = objectTypeId.Value;
            query = query.Where(cso => cso.TypeId == typeId);
        }

        if (createdOnOrAfter.HasValue)
        {
            var createdFloor = createdOnOrAfter.Value;
            query = query.Where(cso => cso.Created >= createdFloor);
        }

        if (onlyIds != null)
        {
            var ids = onlyIds.ToArray();
            query = query.Where(cso => ids.Contains(cso.Id));
        }

        return query;
    }

    /// <summary>
    /// Batch loads Connected System Objects by their IDs with the full Include chain needed for
    /// sync reference attribute processing. Used for cross-page reference resolution after all
    /// pages have been processed and all MVOs exist in the database.
    ///
    /// CSOs are loaded with AsNoTracking to prevent entity tracking conflicts during batched
    /// cross-page resolution. Between batches, CSOs from export reconciliation or EF relationship
    /// fixup can accumulate in the change tracker — loading new batch CSOs as tracked entities
    /// would conflict with those already-tracked instances. Since CSOs are read-only during
    /// cross-page resolution (only MVOs are modified and persisted), tracking is not needed.
    ///
    /// Because CSOs are untracked, EF Core relationship fixup cannot automatically populate
    /// cso.MetaverseObject. Instead, LoadMetaverseObjectsForCsosAsync manually stitches the
    /// MetaverseObject navigation after loading MVOs (which remain tracked for persistence).
    /// </summary>
    public async Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsForReferenceResolutionAsync(IList<Guid> csoIds)
    {
        if (csoIds.Count == 0)
            return [];

        var csoQuery = Repository.Database.ConnectedSystemObjects
            .Include(cso => cso.Type)
            .Include(cso => cso.AttributeValues)
                .ThenInclude(av => av.Attribute)
            .Where(cso => csoIds.Contains(cso.Id));

        var results = await csoQuery.ToListAsync();
        await PopulateReferenceValuesAsync(results);
        await LoadMetaverseObjectsForCsosAsync(results);

        return results;
    }

    /// <summary>
    /// DTO for the reference value lookup SQL query.
    /// </summary>
    private record ReferencedCsoRow(Guid CsoId, Guid? MetaverseObjectId, int TypeId, DateTime Created);

    /// <summary>
    /// Populates ReferenceValue navigations on CSO attribute values using direct SQL.
    ///
    /// This replaces the deep EF Include chain (AttributeValues → ReferenceValue → MetaverseObject)
    /// which at scale (5000+ CSOs, 80K+ member references) produces a cartesian explosion that
    /// causes EF Core to intermittently fail to materialise some ReferenceValue navigations.
    ///
    /// The direct SQL query returns (CsoId, MetaverseObjectId) for every referenced CSO. We then
    /// create minimal ConnectedSystemObject shells with just Id and MetaverseObjectId set, and
    /// assign them to the attribute values. The sync engine and drift detection only need these
    /// two values from referenced CSOs.
    /// </summary>
    private async Task PopulateReferenceValuesAsync(List<ConnectedSystemObject> csos)
    {
        using var span = ActivitySource.StartActivity("Cso.PopulateReferenceValues");
        var allAttributeValues = csos.SelectMany(cso => cso.AttributeValues).ToList();
        var referencedCsoIds = allAttributeValues
            .Where(av => av.ReferenceValueId.HasValue)
            .Select(av => av.ReferenceValueId!.Value)
            .Distinct()
            .ToList();

        span?.SetTag("referencedCsoCount", referencedCsoIds.Count);
        if (referencedCsoIds.Count == 0)
            return;

        // Direct SQL: get Id, MetaverseObjectId, TypeId and Created for every referenced CSO.
        // This bypasses the deep EF Include chain entirely — no navigation properties, no
        // change tracker conflicts, no cartesian explosions.
        List<ReferencedCsoRow> rows;
        using (ActivitySource.StartActivity("Cso.PopulateReferenceValues.Query"))
        {
            rows = await Repository.Database.Database
                .SqlQueryRaw<ReferencedCsoRow>(
                    """
                    SELECT "Id" AS "CsoId", "MetaverseObjectId", "TypeId", "Created"
                    FROM "ConnectedSystemObjects"
                    WHERE "Id" = ANY({0})
                    """,
                    referencedCsoIds.ToArray())
                .ToListAsync();
        }

        var rowLookup = rows.ToDictionary(r => r.CsoId);

        // Populate ResolvedReferenceMetaverseObjectId on each attribute value.
        // This [NotMapped] property provides the same data that consumers previously got
        // from av.ReferenceValue.MetaverseObjectId, without touching EF navigations. The referenced object's type and
        // creation time tell a synchronisation whether an unjoined reference could still be joined later in the run.
        var resolvedValues = allAttributeValues
            .Select(av => (Value: av, Row: av.ReferenceValueId is { } id && rowLookup.TryGetValue(id, out var r) ? r : null))
            .Where(x => x.Row != null);
        foreach (var (av, row) in resolvedValues)
        {
            av.ResolvedReferenceMetaverseObjectId = row!.MetaverseObjectId;
            av.ResolvedReferenceTypeId = row!.TypeId;
            av.ResolvedReferenceCreated = row!.Created;
        }
    }

    /// <summary>
    /// Loads Metaverse Objects and their attribute values for a set of CSOs in a separate query,
    /// then manually stitches cso.MetaverseObject navigations.
    ///
    /// MVOs are loaded as tracked entities (required for UpdateMetaverseObjectsAsync persistence).
    /// CSOs may be tracked or untracked depending on the caller:
    /// - Per-page sync: CSOs are tracked → EF relationship fixup auto-populates cso.MetaverseObject
    /// - Cross-page resolution: CSOs are untracked (AsNoTracking) → manual stitching required
    ///
    /// Manual stitching handles both cases correctly — for tracked CSOs it's redundant but harmless.
    ///
    /// The MVO query includes:
    /// - Type: Required for deletion rule evaluation and export rule filtering
    /// - AttributeValues.Attribute: Required for attribute name/type lookup during sync and expression evaluation
    ///
    /// IMPORTANT: AttributeValues.ReferenceValue is intentionally NOT included.
    /// The sync engine uses the scalar FK (ReferenceValueId) to detect existing MVO reference
    /// values — the navigation property is only a fallback for newly-created, unflushed MVOs.
    /// Including ReferenceValue would load ConnectedSystemObject entities into the change tracker
    /// via the MVO→AttributeValue→ReferenceValue path, causing entity tracking conflicts when
    /// the same CSO is referenced by multiple batches during cross-page reference resolution.
    /// </summary>
    private async Task LoadMetaverseObjectsForCsosAsync(List<ConnectedSystemObject> csos)
    {
        using var span = ActivitySource.StartActivity("Cso.LoadMetaverseObjects");
        var mvoIds = csos
            .Where(cso => cso.MetaverseObjectId != null)
            .Select(cso => cso.MetaverseObjectId!.Value)
            .Distinct()
            .ToArray();

        if (mvoIds.Length == 0)
        {
            span?.SetTag("valueCount", 0);
            return;
        }

        // Raw SQL into untracked objects (#2598): see MetaverseObjectRawReader for why.
        var mvosById = await MetaverseObjectRawReader.ReadAsync(Repository.Database, mvoIds);

        // The values the read brought, so a run's log gives the reader's cost per value (#2669).
        span?.SetTag("valueCount", mvosById.Values.Sum(m => m.AttributeValues.Count));

        // Join each page Connected System Object to its object, both ways. EF's relationship fix-up did this when the
        // objects were tracked; the reverse collection is what the engine reads for an object's loaded connectors.
        foreach (var cso in csos.Where(c => c.MetaverseObjectId.HasValue && mvosById.ContainsKey(c.MetaverseObjectId.Value)))
        {
            var mvo = mvosById[cso.MetaverseObjectId!.Value];
            cso.MetaverseObject = mvo;
            mvo.ConnectedSystemObjects.Add(cso);
        }
    }

    /// <summary>
    /// DTO for the reference external ID lookup SQL query.
    /// </summary>
    private record ReferenceExternalIdRow(Guid ReferenceValueId, string? ExternalId);

    /// <inheritdoc/>
    public async Task<Dictionary<Guid, string>> GetReferenceExternalIdsAsync(Guid csoId)
    {
        // Use a direct SQL query to get the external ID string (preferring secondary, falling
        // back to primary) for every CSO referenced by the given CSO's attribute values.
        // This is the primary source for resolved-reference matching during import diffing:
        // hydration deliberately does not materialise ReferenceValue navigations (#917), so
        // ImportRefMatchesCsoValue matches persisted references through this dictionary. It also
        // sidesteps EF's AsSplitQuery() materialisation, which can silently drop navigations
        // (see dotnet/efcore#33826).
        var rows = await Repository.Database.Database
            .SqlQueryRaw<ReferenceExternalIdRow>(
                """
                SELECT av."ReferenceValueId",
                       COALESCE(sec_av."StringValue", pri_av."StringValue") AS "ExternalId"
                FROM "ConnectedSystemObjectAttributeValues" av
                JOIN "ConnectedSystemObjects" ref_cso ON av."ReferenceValueId" = ref_cso."Id"
                LEFT JOIN "ConnectedSystemObjectAttributeValues" sec_av
                    ON sec_av."ConnectedSystemObjectId" = ref_cso."Id"
                   AND sec_av."AttributeId" = ref_cso."SecondaryExternalIdAttributeId"
                LEFT JOIN "ConnectedSystemObjectAttributeValues" pri_av
                    ON pri_av."ConnectedSystemObjectId" = ref_cso."Id"
                   AND pri_av."AttributeId" = ref_cso."ExternalIdAttributeId"
                WHERE av."ConnectedSystemObjectId" = {0}
                  AND av."ReferenceValueId" IS NOT NULL
                """,
                csoId)
            .ToListAsync();

        var result = new Dictionary<Guid, string>();
        foreach (var row in rows)
        {
            if (row.ExternalId != null)
                result.TryAdd(row.ReferenceValueId, row.ExternalId);
        }
        return result;
    }

    /// <summary>
    /// The statement behind <see cref="GetReferenceExternalIdsForCsosAsync"/>, exposed so its plan can be checked
    /// (<c>DeltaImportPartialLoadSaveDatabaseTests</c>, <c>LargeGroupDeltaImportTimingDatabaseTests</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each object's values are read by attribute id range, every id but those it leaves out, as
    /// <see cref="AttributeValuesByRangesSql"/> reads them and for the same reason (#2836): a filter leaving an attribute
    /// out (<c>NOT (AttributeId = ANY(...))</c>) cannot bound the index scan on (object, attribute), so PostgreSQL read
    /// every member of a group whose member attribute a Delta Import's answer had settled, only to discard it. At 500,000
    /// users that cost the confirming Delta Import 4.7 s for groups in which nothing was left undecided.
    /// </para>
    /// <para>
    /// #2521: the External ID of each object referenced is read once, however many of the objects asked about reference
    /// it, and sent once. The statement returns two kinds of row: one per distinct referenced object holding an External
    /// ID (no owner; the referenced object and its External ID), then one per reference (the owner and the referenced
    /// object; no External ID). Reading the External ID once per reference instead probed the referenced object's row and
    /// both its External ID values once per reference: the confirming Full Import's first page, the 100 largest groups at
    /// 500,000 users, holds 3,030,928 references to 495,000 users, and took 13 s of CPU over 9.2 million probes (11.0 s
    /// warm; 42.4 million buffers). Joining the two kinds in the database instead of here measured 3.7 s, but spilled a
    /// 495,000-entry hash to disk and sent each External ID once per reference.
    /// </para>
    /// <para>
    /// <c>refs</c> is <c>MATERIALIZED</c> so that both arms read the references once; inlined, the planner folds the
    /// External ID lookup back into one probe per reference (12.2 s in the lab).
    /// </para>
    /// </remarks>
    internal const string ReferenceExternalIdsForCsosSql =
        """
        WITH refs AS MATERIALIZED (
            SELECT av."ConnectedSystemObjectId", av."ReferenceValueId"
            FROM unnest(@rangeObjectIds, @rangeLows, @rangeHighs) AS r(object_id, low, high)
            JOIN "ConnectedSystemObjectAttributeValues" av
                ON av."ConnectedSystemObjectId" = r.object_id
               AND av."AttributeId" BETWEEN r.low AND r.high
            WHERE av."ReferenceValueId" IS NOT NULL
        )
        SELECT NULL::uuid AS "ConnectedSystemObjectId",
               referenced."Id" AS "ReferenceValueId",
               referenced."ExternalId"
        FROM (
            SELECT ref_cso."Id", COALESCE(sec_av."StringValue", pri_av."StringValue") AS "ExternalId"
            FROM (SELECT DISTINCT "ReferenceValueId" AS "Id" FROM refs) distinct_refs
            JOIN "ConnectedSystemObjects" ref_cso ON ref_cso."Id" = distinct_refs."Id"
            LEFT JOIN "ConnectedSystemObjectAttributeValues" sec_av
                ON sec_av."ConnectedSystemObjectId" = ref_cso."Id"
               AND sec_av."AttributeId" = ref_cso."SecondaryExternalIdAttributeId"
            LEFT JOIN "ConnectedSystemObjectAttributeValues" pri_av
                ON pri_av."ConnectedSystemObjectId" = ref_cso."Id"
               AND pri_av."AttributeId" = ref_cso."ExternalIdAttributeId"
        ) referenced
        WHERE referenced."ExternalId" IS NOT NULL
        UNION ALL
        SELECT refs."ConnectedSystemObjectId", refs."ReferenceValueId", NULL
        FROM refs
        """;

    /// <summary>
    /// The parameters of <see cref="ReferenceExternalIdsForCsosSql"/>: each object with the ranges of attribute id covering
    /// every id but <paramref name="excludedAttributeIds"/>.
    /// </summary>
    internal static NpgsqlParameter[] ReferenceExternalIdsForCsosParameters(IReadOnlyCollection<Guid> csoIds, IReadOnlyCollection<int> excludedAttributeIds)
    {
        var ranges = AttributeIdRangesExcluding(excludedAttributeIds.Distinct().Order().ToList()).ToList();
        var objects = csoIds.Distinct().ToList();
        return
        [
            new NpgsqlParameter("rangeObjectIds", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid)
                { Value = objects.SelectMany(id => ranges.Select(_ => id)).ToArray() },
            new NpgsqlParameter("rangeLows", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Integer)
                { Value = objects.SelectMany(_ => ranges.Select(range => range.Low)).ToArray() },
            new NpgsqlParameter("rangeHighs", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Integer)
                { Value = objects.SelectMany(_ => ranges.Select(range => range.High)).ToArray() }
        ];
    }

    /// <inheritdoc/>
    /// <remarks>
    /// #2521: every reference to the same object shares one External ID string. Raw Npgsql and streamed, since the
    /// confirming Full Import's first page at 500,000 users reads 3 million references here; the statement's rows are read
    /// as they arrive rather than materialised first.
    /// </remarks>
    public async Task<Dictionary<Guid, Dictionary<Guid, string>>> GetReferenceExternalIdsForCsosAsync(IReadOnlyCollection<Guid> csoIds,
        IReadOnlyCollection<int>? excludedAttributeIds = null)
    {
        var result = new Dictionary<Guid, Dictionary<Guid, string>>();
        if (csoIds.Count == 0)
            return result;

        // Every requested ID gets an entry (empty when the CSO has no resolved references) so
        // callers never need a per-CSO fallback query to distinguish "no references" from
        // "not fetched".
        foreach (var csoId in csoIds)
            result.TryAdd(csoId, new Dictionary<Guid, string>());

        // Same External ID as GetReferenceExternalIdsAsync reads, widened to a page of owning CSOs so import processing
        // pays one round trip per hydration page instead of one per CSO (535K single-CSO round trips measured at
        // Scale500k25kGroups, 2026-07-20). An excluded attribute's references are left out (#2817): a Delta Import that
        // loaded a group's members only in part has their External IDs from the answer it loaded them by, and reading
        // every member's here is the cost it exists to avoid.
        var npgsqlConn = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(npgsqlConn);
        var npgsqlTx = (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction();

        await using var command = new NpgsqlCommand(ReferenceExternalIdsForCsosSql, npgsqlConn) { Transaction = npgsqlTx };
        command.Parameters.AddRange(ReferenceExternalIdsForCsosParameters(csoIds, excludedAttributeIds ?? []));
        if (Repository.Database.Database.GetCommandTimeout() is { } timeoutSeconds)
            command.CommandTimeout = timeoutSeconds;

        // Each referenced object's External ID, read once and shared by every reference to it.
        var externalIdsByReferencedId = new Dictionary<Guid, string>();

        // References read before their object's External ID. The statement sends every External ID first, so this holds
        // only references to objects with none; it is here so the result never depends on the order rows arrive in.
        List<(Guid OwnerId, Guid ReferencedId)>? referencesReadEarly = null;

        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                // Column order is ReferenceExternalIdsForCsosSql's: owner (null on an External ID row), referenced object,
                // External ID (null on a reference row).
                var referencedId = reader.GetGuid(1);
                if (reader.IsDBNull(0))
                {
                    // An object with more than one value for its External ID attribute keeps the first, as before.
                    if (!externalIdsByReferencedId.ContainsKey(referencedId))
                        externalIdsByReferencedId[referencedId] = reader.GetString(2);
                    continue;
                }

                var ownerId = reader.GetGuid(0);
                if (externalIdsByReferencedId.TryGetValue(referencedId, out var externalId))
                    result[ownerId].TryAdd(referencedId, externalId);
                else
                    (referencesReadEarly ??= []).Add((ownerId, referencedId));
            }
        }

        foreach (var (ownerId, referencedId) in (referencesReadEarly ?? []).Where(early => externalIdsByReferencedId.ContainsKey(early.ReferencedId)))
            result[ownerId].TryAdd(referencedId, externalIdsByReferencedId[referencedId]);

        return result;
    }

    /// <summary>
    /// Returns the count of Connected System Objects for a particular Connected System that have been created or modified since a given timestamp.
    /// Used for delta synchronisation statistics.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    /// <param name="modifiedSince">Only count CSOs where Created or LastUpdated is greater than this timestamp.</param>
    public async Task<int> GetConnectedSystemObjectModifiedSinceCountAsync(int connectedSystemId, DateTime modifiedSince)
    {
        // Count CSOs that are marked pending synchronisation (#2092), marked for re-evaluation because a
        // Metaverse-Derived Attribute Flow input changed elsewhere (#1750), flagged by the Temporal Scope Reconciler
        // (#892), or created or modified since the watermark.
        // Must match the page query exactly. The count is the run's progress estimate only: the run pages until a page
        // comes back empty, so objects entering the selection mid-run are not cut off by it.
        return await Repository.Database.ConnectedSystemObjects.CountAsync(cso =>
            cso.ConnectedSystemId == connectedSystemId &&
            (cso.SynchronisationPending ||
             cso.DerivedInputChangePending ||
             cso.ScopeReviewPending ||
             cso.Created > modifiedSince ||
             (cso.LastUpdated.HasValue && cso.LastUpdated.Value > modifiedSince)));
    }

    public async Task<Guid?> GetConnectedSystemObjectIdByAttributeValueAsync(int connectedSystemId, int connectedSystemAttributeId, string attributeValue)
    {
        // External ID matching is case-sensitive to respect Connected System identity
        return await Repository.Database.ConnectedSystemObjects.Where(cso =>
            cso.ConnectedSystem.Id == connectedSystemId &&
            cso.AttributeValues.Any(av => av.Attribute.Id == connectedSystemAttributeId && av.StringValue != null && av.StringValue == attributeValue)).Select(cso => cso.Id).SingleOrDefaultAsync();
    }

    public async Task MarkConnectedSystemObjectsScopeEvaluatedAsync(IReadOnlyCollection<Guid> evaluatedIds, IReadOnlyCollection<Guid> flaggedIds, DateTime nowUtc)
    {
        if (evaluatedIds.Count == 0)
            return;

        // Single bulk UPDATE over O(transitions) rows on the reconciler schedule (#892). ScopeReviewPending is set
        // for flagged ids and an existing flag is kept: another import rule on the same Connected System may have
        // raised it earlier in the sweep, and this rule finding the object in agreement with its own scope says
        // nothing about the other's. The synchronisation that re-evaluates the object clears it.
        // LastScopeEvaluatedAt advances for every evaluated object.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"UPDATE ""ConnectedSystemObjects""
              SET ""LastScopeEvaluatedAt"" = {2},
                  ""ScopeReviewPending"" = ""ScopeReviewPending"" OR (""Id"" = ANY({1}))
              WHERE ""Id"" = ANY({0})",
            evaluatedIds.ToArray(), flaggedIds.ToArray(), nowUtc);
    }

    public async Task ClearConnectedSystemObjectScopeReviewPendingAsync(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0)
            return;

        // Clear the reconciler flag once the sync engine has re-evaluated these objects (#892). A single bulk UPDATE
        // over the O(flagged) rows processed in the page keeps this off the per-object write path.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"UPDATE ""ConnectedSystemObjects"" SET ""ScopeReviewPending"" = false WHERE ""Id"" = ANY({0})",
            ids.ToArray());
    }

    public async Task<ConnectedSystemObject?> GetConnectedSystemObjectAsync(int connectedSystemId, Guid id)
    {
        // AsTracking required: Include path CSO -> AttributeValues -> ReferenceValue(CSO) creates a
        // self-referencing cycle that EF Core forbids in no-tracking queries.
        return await Repository.Database.ConnectedSystemObjects
            .AsTracking()
            .AsSplitQuery() // Use split query to avoid cartesian explosion from multiple collection includes
            .Include(cso => cso.Type)
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.Attribute)
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.ReferenceValue)
            .ThenInclude(cso => cso!.Type)
            // Note: ReferenceValue.AttributeValues intentionally NOT included (shallow refs).
            // For 10K+ member groups, deep-including every referenced CSO's attribute values
            // caused 100K+ tracked entities. Consumers needing ref external IDs should use
            // GetReferenceExternalIdsAsync() instead. See #320.
            // Include MetaverseObject for the detail view link
            .Include(cso => cso.MetaverseObject)
            .ThenInclude(mvo => mvo!.Type)
            .Include(cso => cso.MetaverseObject)
            .ThenInclude(mvo => mvo!.AttributeValues)
            .ThenInclude(av => av.Attribute)
            .SingleOrDefaultAsync(x => x.ConnectedSystem.Id == connectedSystemId && x.Id == id);
    }

    private const int CappedMvaLimit = 10;

    public async Task<CsoDetailResult?> GetConnectedSystemObjectDetailAsync(
        int connectedSystemId,
        Guid id,
        CsoAttributeLoadStrategy loadStrategy)
    {
        if (loadStrategy == CsoAttributeLoadStrategy.All)
        {
            var cso = await GetConnectedSystemObjectAsync(connectedSystemId, id);
            return cso == null ? null : new CsoDetailResult { ConnectedSystemObject = cso };
        }

        // CappedMva strategy: load the CSO with capped MVA values
        // Step 1: Load the CSO shell with metadata (no attribute values yet)
        ConnectedSystemObject? entity;
        using (ActivitySource.StartActivity("Cso.LoadShell"))
        {
            entity = await Repository.Database.ConnectedSystemObjects
                .AsSplitQuery()
                .Include(cso => cso.Type)
                // The joined Metaverse Object is named from its cached display name (#2498): its attribute values, for
                // a group every member, are never read just to name it.
                .Include(cso => cso.MetaverseObject)
                .ThenInclude(mvo => mvo!.Type)
                .SingleOrDefaultAsync(x => x.ConnectedSystem.Id == connectedSystemId && x.Id == id);
        }

        if (entity == null)
            return null;

        // Step 2: Get per-attribute value counts and pluralities for this CSO, in one pass over its values
        Dictionary<string, int> totalCounts;
        List<int> singleValuedAttributeIds;
        List<int> multiValuedAttributeIds;
        using (ActivitySource.StartActivity("Cso.LoadAttributeCounts"))
        {
            var attributeValueCounts = await Repository.Database.Set<ConnectedSystemObjectAttributeValue>()
                .Where(av => EF.Property<Guid>(av, "ConnectedSystemObjectId") == id)
                .GroupBy(av => new { av.AttributeId, av.Attribute.Name, av.Attribute.AttributePlurality })
                .Select(g => new { g.Key.AttributeId, g.Key.Name, g.Key.AttributePlurality, Count = g.Count() })
                .ToListAsync();

            totalCounts = attributeValueCounts
                .GroupBy(x => x.Name)
                .ToDictionary(g => g.Key, g => g.Sum(x => x.Count));
            singleValuedAttributeIds = attributeValueCounts
                .Where(a => a.AttributePlurality != Models.Core.AttributePlurality.MultiValued)
                .Select(a => a.AttributeId)
                .ToList();
            multiValuedAttributeIds = attributeValueCounts
                .Where(a => a.AttributePlurality == Models.Core.AttributePlurality.MultiValued)
                .Select(a => a.AttributeId)
                .ToList();
        }

        // Step 3: Load SVA values (all of them) and MVA values (capped). Named by attribute id rather than by excluding
        // the multi-valued ones, so the (object, attribute) index serves the read without visiting a large group's members.
        List<ConnectedSystemObjectAttributeValue> svaValues;
        using (var svaSpan = ActivitySource.StartActivity("Cso.LoadSvaValues"))
        {
            svaValues = await Repository.Database.Set<ConnectedSystemObjectAttributeValue>()
                .AsNoTracking()
                .Where(av => EF.Property<Guid>(av, "ConnectedSystemObjectId") == id && singleValuedAttributeIds.Contains(av.AttributeId))
                .Include(av => av.Attribute)
                .ToListAsync();
            svaSpan?.SetTag("count", svaValues.Count);
        }

        var cappedMvaValues = new List<ConnectedSystemObjectAttributeValue>();
        using (var mvaSpan = ActivitySource.StartActivity("Cso.LoadCappedMvaValues"))
        {
            mvaSpan?.SetTag("attributeCount", multiValuedAttributeIds.Count);
            mvaSpan?.SetTag("cap", CappedMvaLimit);
            foreach (var attrId in multiValuedAttributeIds)
            {
                using var iterSpan = ActivitySource.StartActivity("Cso.LoadCappedMvaValues.Attribute");
                iterSpan?.SetTag("attributeId", attrId);
                var values = await Repository.Database.Set<ConnectedSystemObjectAttributeValue>()
                    .AsNoTracking()
                    .Where(av => EF.Property<Guid>(av, "ConnectedSystemObjectId") == id && av.AttributeId == attrId)
                    .OrderBy(av => av.Id)
                    .Take(CappedMvaLimit)
                    .Include(av => av.Attribute)
                    .ToListAsync();
                iterSpan?.SetTag("returned", values.Count);

                cappedMvaValues.AddRange(values);
            }
        }

        // Combine and attach to entity
        entity.AttributeValues = new(svaValues.Concat(cappedMvaValues));
        using (ActivitySource.StartActivity("Cso.LoadReferencedObjects"))
            await AttachReferencedConnectedSystemObjectsAsync(entity.AttributeValues);

        // Total change-history count, surfaced on the result so the UI can render a badge
        // without eager-loading the change rows themselves.
        int changeCount;
        using (ActivitySource.StartActivity("Cso.LoadChangeCount"))
        {
            changeCount = await Repository.Database.ConnectedSystemObjectChanges
                .AsNoTracking()
                .Where(c => c.ConnectedSystemObjectId == id)
                .CountAsync();
        }

        return new CsoDetailResult
        {
            ConnectedSystemObject = entity,
            ChangeCount = changeCount,
            AttributeValueTotalCounts = totalCounts
        };
    }

    public async Task<PagedResultSet<ConnectedSystemObjectAttributeValue>> GetAttributeValuesPagedAsync(
        Guid connectedSystemObjectId,
        string attributeName,
        int page,
        int pageSize,
        string? searchText = null)
    {
        var (values, totalCount) = await QueryAttributeValuesByRangeAsync(
            connectedSystemObjectId, attributeName, (page - 1) * pageSize, pageSize, searchText, includeTotalCount: true);

        return new PagedResultSet<ConnectedSystemObjectAttributeValue>
        {
            Results = values,
            // The count was requested above, so it is always present here; paging cannot work without it.
            TotalResults = totalCount ?? throw new InvalidOperationException(
                "The paged attribute value read asked for the total match count and did not receive one."),
            CurrentPage = page,
            PageSize = pageSize
        };
    }

    /// <inheritdoc />
    public async Task<RangeResultSet<ConnectedSystemObjectAttributeValue>> GetAttributeValuesRangeAsync(
        Guid connectedSystemObjectId,
        string attributeName,
        int offset,
        int count,
        string? searchText = null,
        bool includeTotalCount = true)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count), "count must be a positive number");

        if (offset < 0)
            offset = 0;

        // The same window cap as the header range reads in this repository; see the constant's own comment.
        if (count > MaxHeaderWindowSize)
            count = MaxHeaderWindowSize;

        var (values, totalCount) = await QueryAttributeValuesByRangeAsync(
            connectedSystemObjectId, attributeName, offset, count, searchText, includeTotalCount);

        return new RangeResultSet<ConnectedSystemObjectAttributeValue>
        {
            Results = values,
            TotalResults = totalCount
        };
    }

    /// <summary>
    /// Shared core for the paged and range Connected System Object attribute value reads: one object's values
    /// for one attribute, optionally narrowed by a case-insensitive search over the stored value, the
    /// unresolved reference and the referenced object's own values, ordered by id and windowed by absolute
    /// <paramref name="offset"/> and <paramref name="count"/>, alongside the total match count (or null for
    /// that total when <paramref name="includeTotalCount"/> is false). Shared so the two reads can never
    /// disagree on which values match; callers own input validation and clamping.
    /// </summary>
    private async Task<(List<ConnectedSystemObjectAttributeValue> Results, int? TotalResults)> QueryAttributeValuesByRangeAsync(
        Guid connectedSystemObjectId,
        string attributeName,
        int offset,
        int count,
        string? searchText,
        bool includeTotalCount)
    {
        // Attribute names ignore case (#2051): resolved against the object's own Object Type, where an exact name
        // wins over one differing only in case.
        var attributeNameLower = attributeName.ToLowerInvariant();
        var candidateNames = await Repository.Database.ConnectedSystemObjects
            .Where(cso => cso.Id == connectedSystemObjectId)
            .SelectMany(cso => cso.Type.Attributes)
            .Where(a => a.Name.ToLower() == attributeNameLower)
            .Select(a => a.Name)
            .ToListAsync();
        attributeName = ConfigurationName.Resolve(candidateNames, attributeName) ?? attributeName;

        var query = Repository.Database.Set<ConnectedSystemObjectAttributeValue>()
            .Where(av => av.ConnectedSystemObject.Id == connectedSystemObjectId
                         && av.Attribute.Name == attributeName);

        if (!string.IsNullOrWhiteSpace(searchText))
        {
            var search = searchText.ToLowerInvariant();
            query = query.Where(av =>
                (av.StringValue != null && av.StringValue.ToLower().Contains(search))
                || (av.UnresolvedReferenceValue != null && av.UnresolvedReferenceValue.ToLower().Contains(search))
                || (av.ReferenceValue != null && av.ReferenceValue.AttributeValues
                    .Any(rav => rav.StringValue != null && rav.StringValue.ToLower().Contains(search)))
            );
        }

        // Counting scans every matching value rather than a window of them, so it is skipped entirely when the
        // caller already holds the total. Ordering cannot change how many values match.
        int? totalCount = null;
        if (includeTotalCount)
            totalCount = await query.CountAsync();

        var values = await query
            .AsNoTracking()
            // The id is the whole sort key, so it is already the total order Skip/Take windows need; there is no
            // second key that could tie.
            .OrderBy(av => av.Id)
            .Skip(offset)
            .Take(count)
            .Include(av => av.Attribute)
            .ToListAsync();
        await AttachReferencedConnectedSystemObjectsAsync(values);

        return (values, totalCount);
    }

    /// <summary>
    /// Sets the referenced object on every value that references one, read by id: the objects with their Object Type,
    /// and of their values only those <see cref="ConnectedSystemObject.NameOrId"/> and the secondary external id shown
    /// beside a reference read. Never an Include from the values themselves: the planner cannot tell that a large
    /// group's few non-member values reference few objects, so it drove that read from the whole attribute value table
    /// and a group of 594,000 members took 12 seconds to open. Every read here is keyed by an explicit id list instead.
    /// </summary>
    private async Task AttachReferencedConnectedSystemObjectsAsync(IReadOnlyCollection<ConnectedSystemObjectAttributeValue> values)
    {
        var referencedIds = values
            .Where(v => v.ReferenceValueId.HasValue)
            .Select(v => v.ReferenceValueId!.Value)
            .Distinct()
            .ToList();
        if (referencedIds.Count == 0)
            return;

        var referencedObjects = await Repository.Database.ConnectedSystemObjects
            .AsNoTracking()
            .Include(cso => cso.Type)
            .Where(cso => referencedIds.Contains(cso.Id))
            .ToDictionaryAsync(cso => cso.Id);

        // Kept in step with ObjectNaming.ConnectedSystemNameAttributes rather than hand-copied (#1606).
        var nameAttributesLower = ObjectNaming.ConnectedSystemNameAttributes
            .Select(name => name.ToLower())
            .ToList();
        var typeIds = referencedObjects.Values.Select(cso => cso.TypeId).Distinct().ToList();
        var namingAttributeIds = await Repository.Database.ConnectedSystemAttributes
            .Where(a => typeIds.Contains(a.ConnectedSystemObjectType.Id) && nameAttributesLower.Contains(a.Name.ToLower()))
            .Select(a => a.Id)
            .ToListAsync();
        var attributeIds = namingAttributeIds
            .Concat(referencedObjects.Values.Select(cso => cso.ExternalIdAttributeId))
            .Concat(referencedObjects.Values
                .Where(cso => cso.SecondaryExternalIdAttributeId.HasValue)
                .Select(cso => cso.SecondaryExternalIdAttributeId!.Value))
            .Distinct()
            .ToList();

        var namingValues = await Repository.Database.Set<ConnectedSystemObjectAttributeValue>()
            .AsNoTracking()
            .Where(av => referencedIds.Contains(EF.Property<Guid>(av, "ConnectedSystemObjectId")) && attributeIds.Contains(av.AttributeId))
            .Select(av => new { OwnerId = EF.Property<Guid>(av, "ConnectedSystemObjectId"), Value = av, av.Attribute })
            .ToListAsync();
        foreach (var naming in namingValues)
        {
            naming.Value.Attribute = naming.Attribute;
            referencedObjects[naming.OwnerId].AttributeValues.Add(naming.Value);
        }

        foreach (var value in values.Where(v => v.ReferenceValueId.HasValue))
            value.ReferenceValue = referencedObjects.GetValueOrDefault(value.ReferenceValueId!.Value);
    }

    public async Task<ConnectedSystemObject?> GetConnectedSystemObjectByAttributeAsync(int connectedSystemId, int connectedSystemAttributeId, string attributeValue)
    {
        // Whether two values name the same object follows the attribute's case-exact declaration (#2051): exact for a
        // case-exact attribute, else ignoring case (directory names, DNs), the database folding both sides.
        var caseExact = await Repository.Database.ConnectedSystemAttributes
            .Where(a => a.Id == connectedSystemAttributeId)
            .Select(a => a.CaseExact)
            .FirstOrDefaultAsync();
        var allMatches = await Repository.Database.ConnectedSystemObjects
            .AsSplitQuery()
            .Include(cso => cso.Type)
            .ThenInclude(t => t.Attributes)
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.Attribute)
            // Include resolved reference values with shallow refs (Type only, no AttributeValues).
            // Ref external IDs for delta import comparison are loaded via GetReferenceExternalIdsAsync(). See #320.
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.ReferenceValue)
            .ThenInclude(refCso => refCso!.Type)
            .Where(x => x.ConnectedSystem.Id == connectedSystemId)
            .Where(caseExact
                ? x => x.AttributeValues.Any(av => av.Attribute.Id == connectedSystemAttributeId && av.StringValue == attributeValue)
                : x => x.AttributeValues.Any(av => av.Attribute.Id == connectedSystemAttributeId && av.StringValue != null && av.StringValue.ToLower() == SqlFunctions.Lower(attributeValue)))
            .OrderBy(x => x.Id)
            .ToListAsync();

        if (allMatches.Count > 1)
        {
            var csoIds = string.Join(", ", allMatches.Select(x => x.Id));
            Log.Warning("GetConnectedSystemObjectByAttributeAsync: Found {Count} Connected System Objects with same external ID '{ExternalId}' in Connected System {ConnectedSystemId}. CSO IDs: {CsoIds}. Returning first match. This indicates duplicate CSOs that should be investigated.",
                allMatches.Count, attributeValue, connectedSystemId, csoIds);
        }

        return allMatches.FirstOrDefault();
    }

    public async Task<ConnectedSystemObject?> GetConnectedSystemObjectByAttributeAsync(int connectedSystemId, int connectedSystemAttributeId, int attributeValue)
    {
        var allMatches = await Repository.Database.ConnectedSystemObjects
            .AsSplitQuery()
            .Include(cso => cso.Type)
            .ThenInclude(t => t.Attributes)
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.Attribute)
            // Include resolved reference values with shallow refs (Type only, no AttributeValues). See #320.
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.ReferenceValue)
            .ThenInclude(refCso => refCso!.Type)
            .Where(cso =>
                cso.ConnectedSystem.Id == connectedSystemId &&
                cso.AttributeValues.Any(av => av.Attribute.Id == connectedSystemAttributeId && av.IntValue == attributeValue))
            .OrderBy(cso => cso.Id)
            .ToListAsync();

        if (allMatches.Count > 1)
        {
            var csoIds = string.Join(", ", allMatches.Select(x => x.Id));
            Log.Warning("GetConnectedSystemObjectByAttributeAsync: Found {Count} Connected System Objects with same external ID {ExternalId} in Connected System {ConnectedSystemId}. CSO IDs: {CsoIds}. Returning first match. This indicates duplicate CSOs that should be investigated.",
                allMatches.Count, attributeValue, connectedSystemId, csoIds);
        }

        return allMatches.FirstOrDefault();
    }

    public async Task<ConnectedSystemObject?> GetConnectedSystemObjectByAttributeAsync(int connectedSystemId, int connectedSystemAttributeId, long attributeValue)
    {
        var allMatches = await Repository.Database.ConnectedSystemObjects
            .AsSplitQuery()
            .Include(cso => cso.Type)
            .ThenInclude(t => t.Attributes)
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.Attribute)
            // Include resolved reference values with shallow refs (Type only, no AttributeValues). See #320.
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.ReferenceValue)
            .ThenInclude(refCso => refCso!.Type)
            .Where(cso =>
                cso.ConnectedSystem.Id == connectedSystemId &&
                cso.AttributeValues.Any(av => av.Attribute.Id == connectedSystemAttributeId && av.LongValue == attributeValue))
            .OrderBy(cso => cso.Id)
            .ToListAsync();

        if (allMatches.Count > 1)
        {
            var csoIds = string.Join(", ", allMatches.Select(x => x.Id));
            Log.Warning("GetConnectedSystemObjectByAttributeAsync: Found {Count} Connected System Objects with same external ID {ExternalId} in Connected System {ConnectedSystemId}. CSO IDs: {CsoIds}. Returning first match. This indicates duplicate CSOs that should be investigated.",
                allMatches.Count, attributeValue, connectedSystemId, csoIds);
        }

        return allMatches.FirstOrDefault();
    }

    /// <inheritdoc />
    public async Task<ConnectedSystemObject?> GetConnectedSystemObjectByAttributeAsync(int connectedSystemId, int connectedSystemAttributeId, decimal attributeValue)
    {
        var allMatches = await Repository.Database.ConnectedSystemObjects
            .AsSplitQuery()
            .Include(cso => cso.Type)
            .ThenInclude(t => t.Attributes)
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.Attribute)
            // Include resolved reference values with shallow refs (Type only, no AttributeValues). See #320.
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.ReferenceValue)
            .ThenInclude(refCso => refCso!.Type)
            .Where(cso =>
                cso.ConnectedSystem.Id == connectedSystemId &&
                // Numeric equality in the database, so a stored 4200.00 matches a supplied 4200.
                cso.AttributeValues.Any(av => av.Attribute.Id == connectedSystemAttributeId && av.DecimalValue == attributeValue))
            .OrderBy(cso => cso.Id)
            .ToListAsync();

        if (allMatches.Count > 1)
        {
            var csoIds = string.Join(", ", allMatches.Select(x => x.Id));
            Log.Warning("GetConnectedSystemObjectByAttributeAsync: Found {Count} Connected System Objects with same external ID {ExternalId} in Connected System {ConnectedSystemId}. CSO IDs: {CsoIds}. Returning first match. This indicates duplicate CSOs that should be investigated.",
                allMatches.Count, attributeValue, connectedSystemId, csoIds);
        }

        return allMatches.FirstOrDefault();
    }

    public async Task<ConnectedSystemObject?> GetConnectedSystemObjectByAttributeAsync(int connectedSystemId, int connectedSystemAttributeId, Guid attributeValue)
    {
        var allMatches = await Repository.Database.ConnectedSystemObjects
            .AsSplitQuery()
            .Include(cso => cso.Type)
            .ThenInclude(t => t.Attributes)
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.Attribute)
            // Include resolved reference values with shallow refs (Type only, no AttributeValues). See #320.
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.ReferenceValue)
            .ThenInclude(refCso => refCso!.Type)
            .Where(x =>
                x.ConnectedSystem.Id == connectedSystemId &&
                x.AttributeValues.Any(av => av.Attribute.Id == connectedSystemAttributeId && av.GuidValue == attributeValue))
            .OrderBy(x => x.Id)
            .ToListAsync();

        if (allMatches.Count > 1)
        {
            var csoIds = string.Join(", ", allMatches.Select(x => x.Id));
            Log.Warning("GetConnectedSystemObjectByAttributeAsync: Found {Count} Connected System Objects with same external ID {ExternalId} in Connected System {ConnectedSystemId}. CSO IDs: {CsoIds}. Returning first match. This indicates duplicate CSOs that should be investigated.",
                allMatches.Count, attributeValue, connectedSystemId, csoIds);
        }

        return allMatches.FirstOrDefault();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Raw Npgsql over a typed <c>unnest(@values) WITH ORDINALITY</c> array, so each value keeps its position and a value
    /// asked for twice is answered twice. The predicate is the attribute and the value (text exactly for a case-exact
    /// attribute, else <c>lower()</c> on both sides, #2051), scoped as <see cref="BuildDeletionDetectionQuery"/> scopes the
    /// values deletion detection compared (#2948): the Object Type, the Partition when one is given, not Pending
    /// Provisioning. The first object by id. DISTINCT counts an object holding the value twice once. Each value probes <c>IX_ConnectedSystemObjectAttributeValues_AttributeId_*</c>, or
    /// <c>IX_CsoAttrVal_Lower_StringValue</c> for text ignoring case.
    /// </remarks>
    public async Task<List<ConnectedSystemObjectExternalIdMatch?>> GetConnectedSystemObjectExternalIdMatchesAsync<T>(int connectedSystemId, int objectTypeId, int? partitionId,
        int attributeId, IReadOnlyList<T> attributeValues) where T : notnull
    {
        var matches = new List<ConnectedSystemObjectExternalIdMatch?>(attributeValues.Count);
        matches.AddRange(Enumerable.Repeat<ConnectedSystemObjectExternalIdMatch?>(null, attributeValues.Count));
        if (attributeValues.Count == 0)
            return matches;

        string valuePredicate;
        NpgsqlTypes.NpgsqlDbType elementType;
        if (typeof(T) == typeof(string))
        {
            var caseExact = await Repository.Database.ConnectedSystemAttributes
                .Where(a => a.Id == attributeId)
                .Select(a => a.CaseExact)
                .FirstOrDefaultAsync();
            valuePredicate = caseExact ? "av.\"StringValue\" = v.input" : "lower(av.\"StringValue\") = lower(v.input)";
            elementType = NpgsqlTypes.NpgsqlDbType.Text;
        }
        else if (typeof(T) == typeof(int))
            (valuePredicate, elementType) = ("av.\"IntValue\" = v.input", NpgsqlTypes.NpgsqlDbType.Integer);
        else if (typeof(T) == typeof(long))
            (valuePredicate, elementType) = ("av.\"LongValue\" = v.input", NpgsqlTypes.NpgsqlDbType.Bigint);
        else if (typeof(T) == typeof(decimal))
            // Numeric equality in the database, so a stored 4200.00 matches a supplied 4200 (#1283).
            (valuePredicate, elementType) = ("av.\"DecimalValue\" = v.input", NpgsqlTypes.NpgsqlDbType.Numeric);
        else if (typeof(T) == typeof(Guid))
            (valuePredicate, elementType) = ("av.\"GuidValue\" = v.input", NpgsqlTypes.NpgsqlDbType.Uuid);
        else
            throw new ArgumentOutOfRangeException(nameof(attributeValues), typeof(T).Name,
                $"Connected System Objects cannot be looked up by an External ID of type {typeof(T).Name}.");

        var sql = $"""
            SELECT m.ord, m."Id", m."Status", m."TypeId", m.matches
            FROM (
                SELECT x.ord, x."Id", x."Status", x."TypeId",
                       count(*) OVER (PARTITION BY x.ord) AS matches,
                       row_number() OVER (PARTITION BY x.ord ORDER BY x."Id") AS rn
                FROM (
                    SELECT DISTINCT v.ord, cso."Id", cso."Status", cso."TypeId"
                    FROM unnest(@values) WITH ORDINALITY AS v(input, ord)
                    JOIN "ConnectedSystemObjectAttributeValues" av
                        ON av."AttributeId" = @attributeId
                       AND {valuePredicate}
                    JOIN "ConnectedSystemObjects" cso ON cso."Id" = av."ConnectedSystemObjectId"
                    WHERE cso."ConnectedSystemId" = @connectedSystemId
                      AND cso."TypeId" = @objectTypeId
                      AND cso."Status" <> @pendingProvisioning
                      AND (@partitionId IS NULL OR cso."PartitionId" = @partitionId)
                ) x
            ) m
            WHERE m.rn = 1
            """;

        var connection = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        var transaction = (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction();

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter("values", NpgsqlTypes.NpgsqlDbType.Array | elementType) { Value = attributeValues.ToArray() });
        command.Parameters.Add(new NpgsqlParameter("attributeId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = attributeId });
        command.Parameters.Add(new NpgsqlParameter("connectedSystemId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = connectedSystemId });
        command.Parameters.Add(new NpgsqlParameter("objectTypeId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = objectTypeId });
        command.Parameters.Add(new NpgsqlParameter("pendingProvisioning", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (int)ConnectedSystemObjectStatus.PendingProvisioning });
        command.Parameters.Add(new NpgsqlParameter("partitionId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (object?)partitionId ?? DBNull.Value });

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var position = (int)reader.GetInt64(0) - 1;
            var match = new ConnectedSystemObjectExternalIdMatch(reader.GetGuid(1), (ConnectedSystemObjectStatus)reader.GetInt32(2), reader.GetInt32(3),
                (int)reader.GetInt64(4));
            matches[position] = match;
            if (match.MatchCount > 1)
                Log.Warning("GetConnectedSystemObjectExternalIdMatchesAsync: Found {Count} Connected System Objects with the same external ID '{ExternalId}' in Connected System {ConnectedSystemId}. Returning the first, {CsoId}. This indicates duplicate CSOs that should be investigated.",
                    match.MatchCount, LogSanitiser.Sanitise(attributeValues[position].ToString()), connectedSystemId, match.Id);
        }

        return matches;
    }

    /// <inheritdoc />
    public async Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsForDeletionDetectionAsync(int connectedSystemId, IReadOnlyCollection<Guid> csoIds)
    {
        if (csoIds.Count == 0)
            return [];

        var ids = csoIds.ToList();
        return await Repository.Database.ConnectedSystemObjects
            .AsSplitQuery()
            .Include(cso => cso.Type)
            .ThenInclude(t => t.Attributes)
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.Attribute)
            // Include resolved reference values with shallow refs (Type only, no AttributeValues), as the single-value
            // lookup by attribute does. See #320.
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.ReferenceValue)
            .ThenInclude(refCso => refCso!.Type)
            .Where(cso => cso.ConnectedSystem.Id == connectedSystemId && ids.Contains(cso.Id))
            .OrderBy(cso => cso.Id)
            .ToListAsync();
    }

    /// <summary>
    /// SPEC-1082 D8: bulk-loads all CSO import state for a Connected System into a lightweight
    /// dictionary, keyed by <see cref="CsoLookupKey"/>. Each entry carries the CSO ID with the stored
    /// content hash, schema fingerprint, status, and partition, so a Full Import can evaluate the skip
    /// predicate for every matched object without any additional database round trip. Handles all
    /// external ID data types. Uses AsNoTracking; results are read-only index data.
    /// </summary>
    public async Task<Dictionary<string, CsoImportStateLookupEntry>> GetAllCsoImportStateLookupAsync(int connectedSystemId)
    {
        // Load all CSOs for this Connected System with their external ID attribute values.
        // Each CSO gets ONE cache entry, keyed by whichever external ID is available:
        // - Primary external ID (for Normal CSOs that have been imported)
        // - Secondary external ID (for PendingProvisioning CSOs awaiting confirming import)
        // Using AsNoTracking since this is read-only data for the cache index.
        var csos = await Repository.Database.ConnectedSystemObjects
            .Include(cso => cso.AttributeValues)
            .Where(cso => cso.ConnectedSystemId == connectedSystemId)
            .Select(cso => new
            {
                cso.Id,
                cso.ExternalIdAttributeId,
                cso.SecondaryExternalIdAttributeId,
                cso.ImportStateHash,
                cso.ImportStateFingerprint,
                cso.Status,
                cso.PartitionId,
                // Load attribute values for both primary and secondary external ID attributes
                AttributeValues = cso.AttributeValues
                    .Where(av => av.AttributeId == cso.ExternalIdAttributeId ||
                                 (cso.SecondaryExternalIdAttributeId != null && av.AttributeId == cso.SecondaryExternalIdAttributeId))
                    .Select(av => new
                    {
                        av.AttributeId,
                        av.StringValue,
                        av.IntValue,
                        av.LongValue,
                        av.GuidValue,
                        av.DecimalValue,
                        av.Attribute.CaseExact
                    })
                    .ToList()
            })
            .ToListAsync();

        // Keys carry the value in its comparable form (CsoLookupKey: ignoring case unless the anchor is case-exact).
        var result = new Dictionary<string, CsoImportStateLookupEntry>(CsoLookupKey.Comparer);
        foreach (var cso in csos)
        {
            var entry = new CsoImportStateLookupEntry(cso.Id, cso.ImportStateHash, cso.ImportStateFingerprint, cso.Status, cso.PartitionId);

            // Try primary external ID first
            var primaryAv = cso.AttributeValues.FirstOrDefault(av => av.AttributeId == cso.ExternalIdAttributeId);
            var primaryValue = CsoLookupKey.ValueKey(primaryAv?.StringValue, primaryAv?.IntValue, primaryAv?.LongValue, primaryAv?.GuidValue, primaryAv?.DecimalValue, primaryAv?.CaseExact ?? false);

            if (primaryValue != null)
            {
                var cacheKey = CsoLookupKey.For(connectedSystemId, cso.ExternalIdAttributeId, primaryValue);
                result.TryAdd(cacheKey, entry);
                continue; // Primary found — no need for secondary
            }

            // No primary external ID value — try secondary (PendingProvisioning CSOs)
            if (cso.SecondaryExternalIdAttributeId.HasValue)
            {
                var secondaryAv = cso.AttributeValues.FirstOrDefault(av => av.AttributeId == cso.SecondaryExternalIdAttributeId);
                var secondaryValue = CsoLookupKey.ValueKey(secondaryAv?.StringValue, secondaryAv?.IntValue, secondaryAv?.LongValue, secondaryAv?.GuidValue, secondaryAv?.DecimalValue, secondaryAv?.CaseExact ?? false);

                if (secondaryValue != null)
                {
                    var cacheKey = CsoLookupKey.For(connectedSystemId, cso.SecondaryExternalIdAttributeId.Value, secondaryValue);
                    result.TryAdd(cacheKey, entry);
                }
            }
        }

        return result;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// #2705: one set-based statement per call, raw Npgsql since it runs once per page of a Delta Import. Each value is
    /// looked up in every column that could hold a value keyed the same way, because the whole lookup keys a value from
    /// whichever column holds it (<see cref="CsoLookupKey.ValueKey"/>): text in <c>StringValue</c> always, exactly for a
    /// case-exact attribute and through <c>lower()</c> otherwise, and also in the typed column of each data type the key
    /// reads back as (a GUID, a number, a long number, a decimal), so a value kept under an attribute's earlier data type
    /// (#2128) is still found. Each arm is an index lookup on what is sought: <c>(AttributeId, StringValue)</c>,
    /// <c>(AttributeId, lower(StringValue))</c>, and the typed <c>(AttributeId, ...Value)</c> indexes.
    /// </para>
    /// <para>
    /// The database only finds candidates. Each row is then keyed in .NET exactly as
    /// <see cref="GetAllCsoImportStateLookupAsync"/> keys it and kept only if that key was asked for, so the database's
    /// folding can add nothing the whole lookup would not hold. It can only miss something where it folds less than JIM,
    /// which <see cref="CsoLookupKey.EnsureCanBeLookedUpInDatabase"/> rules out for the keys allowed here, given the
    /// caller's check of the database's folding.
    /// </para>
    /// <para>
    /// As in the whole lookup, an object is keyed by its External ID, or by its Secondary External ID only while it holds
    /// no External ID value. Two objects keyed alike is corrupt data the whole lookup also meets: as there, one is kept,
    /// and here it is logged.
    /// </para>
    /// </remarks>
    public async Task<Dictionary<string, CsoImportStateLookupEntry>> GetCsoImportStateLookupByExternalIdsAsync(int connectedSystemId, IReadOnlyCollection<CsoExternalIdProbe> probes)
    {
        var result = new Dictionary<string, CsoImportStateLookupEntry>(CsoLookupKey.Comparer);
        if (probes.Count == 0)
            return result;

        CsoLookupKey.EnsureCanBeLookedUpInDatabase(probes);
        var asked = probes.Select(probe => CsoLookupKey.For(connectedSystemId, probe.AttributeId, probe.ValueKey)).ToHashSet(CsoLookupKey.Comparer);

        var npgsqlConn = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(npgsqlConn);
        var npgsqlTx = (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction();

        await using var command = new NpgsqlCommand { Connection = npgsqlConn, Transaction = npgsqlTx };
        PrepareCsoImportStateLookupByExternalIdsCommand(command, connectedSystemId, probes);

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            // Column order is CsoImportStateLookupByExternalIdsSelect's.
            var csoId = reader.GetGuid(0);
            var valueKey = CsoLookupKey.ValueKey(
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetInt32(7),
                reader.IsDBNull(8) ? null : reader.GetInt64(8),
                reader.IsDBNull(9) ? null : reader.GetGuid(9),
                reader.IsDBNull(10) ? null : reader.GetDecimal(10),
                reader.GetBoolean(11));
            if (valueKey == null)
                continue;

            // A row the database matched where JIM's own folding would not is not the object the key names.
            var key = CsoLookupKey.For(connectedSystemId, reader.GetInt32(5), valueKey);
            if (!asked.Contains(key))
                continue;

            if (result.TryGetValue(key, out var kept))
            {
                if (kept.CsoId != csoId)
                {
                    Log.Warning("GetCsoImportStateLookupByExternalIdsAsync: Connected System Objects {KeptCsoId} and {OtherCsoId} in Connected System {ConnectedSystemId} have the same External ID. Matching imports to {KeptCsoId}. This indicates duplicate objects that should be investigated.",
                        kept.CsoId, csoId, connectedSystemId, kept.CsoId);
                }
                continue;
            }

            result[key] = new CsoImportStateLookupEntry(
                csoId,
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                (ConnectedSystemObjectStatus)reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4));
        }

        return result;
    }

    /// <summary>
    /// The outer statement of <see cref="GetCsoImportStateLookupByExternalIdsAsync"/>; <c>{0}</c> is the arms, joined by
    /// <c>UNION ALL</c>. An object matched under its External ID attribute is kept; one matched under its Secondary External
    /// ID attribute only while it holds no External ID value, as the whole lookup keys it.
    /// </summary>
    private const string CsoImportStateLookupByExternalIdsSelect = """
        SELECT cso."Id", cso."ImportStateHash", cso."ImportStateFingerprint", cso."Status", cso."PartitionId",
               m."AttributeId", m."StringValue", m."IntValue", m."LongValue", m."GuidValue", m."DecimalValue", a."CaseExact"
        FROM ({0}) AS m
        JOIN "ConnectedSystemObjects" cso ON cso."Id" = m."ConnectedSystemObjectId"
        JOIN "ConnectedSystemAttributes" a ON a."Id" = m."AttributeId"
        WHERE cso."ConnectedSystemId" = @connectedSystemId
          AND (m."AttributeId" = cso."ExternalIdAttributeId"
               OR (m."AttributeId" = cso."SecondaryExternalIdAttributeId"
                   AND NOT EXISTS (
                       SELECT 1 FROM "ConnectedSystemObjectAttributeValues" external_id
                       WHERE external_id."ConnectedSystemObjectId" = cso."Id"
                         AND external_id."AttributeId" = cso."ExternalIdAttributeId"
                         AND (external_id."StringValue" IS NOT NULL OR external_id."IntValue" IS NOT NULL OR external_id."LongValue" IS NOT NULL
                              OR external_id."GuidValue" IS NOT NULL OR external_id."DecimalValue" IS NOT NULL))))
        """;

    /// <summary>
    /// One arm of <see cref="CsoImportStateLookupByExternalIdsSelect"/>: the attribute values matching a pair of parallel
    /// arrays (attribute id, value). <c>{0}</c> is the arm's parameter name stem; <c>{1}</c> its value predicate, led by the
    /// column its index serves.
    /// </summary>
    /// <remarks>
    /// Each value is looked up on its own, through the index, by a LATERAL subquery the planner may not flatten
    /// (<c>OFFSET 0</c>). Left as a join, it costs the array against the whole index and can choose a merge join that walks
    /// the index from one end: measured at 500,000 objects, a text arm did exactly that, and only finished early because no
    /// attribute sorted before the one sought. A per-value probe costs the same whatever else the table holds.
    /// </remarks>
    private const string CsoImportStateLookupByExternalIdsArm = """
        SELECT av."ConnectedSystemObjectId", av."AttributeId", av."StringValue", av."IntValue", av."LongValue", av."GuidValue", av."DecimalValue"
        FROM unnest(@{0}AttributeIds, @{0}Values) AS p("AttributeId", "Value")
        CROSS JOIN LATERAL (
            SELECT av."ConnectedSystemObjectId", av."AttributeId", av."StringValue", av."IntValue", av."LongValue", av."GuidValue", av."DecimalValue"
            FROM "ConnectedSystemObjectAttributeValues" av
            WHERE av."AttributeId" = p."AttributeId" AND {1}
            OFFSET 0) AS av
        """;

    /// <summary>
    /// Builds <see cref="GetCsoImportStateLookupByExternalIdsAsync"/>'s statement and parameters on <paramref name="command"/>,
    /// with an arm only for the kinds of value asked about. Exposed so the plan can be checked
    /// (<c>CsoImportStateLookupByExternalIdsDatabaseTests</c>).
    /// </summary>
    internal static void PrepareCsoImportStateLookupByExternalIdsCommand(NpgsqlCommand command, int connectedSystemId, IReadOnlyCollection<CsoExternalIdProbe> probes)
    {
        var exactText = new List<(int AttributeId, string Value)>();
        var lowerText = new List<(int AttributeId, string Value)>();
        var guids = new List<(int AttributeId, Guid Value)>();
        var ints = new List<(int AttributeId, int Value)>();
        var longs = new List<(int AttributeId, long Value)>();
        var decimals = new List<(int AttributeId, decimal Value)>();

        foreach (var probe in probes.Distinct())
        {
            var key = probe.ValueKey;
            (probe.CaseExact ? exactText : lowerText).Add((probe.AttributeId, key));

            // Each typed column only where the key reads back as that type and keys back to itself, which is when a value
            // in that column would key the same (CsoLookupKey.ValueKey: ToString() for numbers, canonical for decimals,
            // lower case for GUIDs).
            if (Guid.TryParseExact(key, "D", out var guid) && guid.ToString().ToLowerInvariant() == key)
                guids.Add((probe.AttributeId, guid));
            if (int.TryParse(key, NumberStyles.AllowLeadingSign, CultureInfo.CurrentCulture, out var intValue) && intValue.ToString() == key)
                ints.Add((probe.AttributeId, intValue));
            if (long.TryParse(key, NumberStyles.AllowLeadingSign, CultureInfo.CurrentCulture, out var longValue) && longValue.ToString() == key)
                longs.Add((probe.AttributeId, longValue));
            if (decimal.TryParse(key, NumberStyles.Float, CultureInfo.InvariantCulture, out var decimalValue) && ExternalIdValue.ToCanonicalString(decimalValue) == key)
                decimals.Add((probe.AttributeId, decimalValue));
        }

        var arms = new List<string>();
        void AddArm<T>(string stem, string predicate, List<(int AttributeId, T Value)> values, NpgsqlTypes.NpgsqlDbType valueType)
        {
            if (values.Count == 0)
                return;

            arms.Add(string.Format(CultureInfo.InvariantCulture, CsoImportStateLookupByExternalIdsArm, stem, predicate));
            command.Parameters.Add(new NpgsqlParameter($"{stem}AttributeIds", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Integer)
                { Value = values.Select(v => v.AttributeId).ToArray() });
            command.Parameters.Add(new NpgsqlParameter($"{stem}Values", NpgsqlTypes.NpgsqlDbType.Array | valueType) { Value = values.Select(v => v.Value).ToArray() });
        }

        // The key ignoring case is already folded to lower-case ASCII, so lower() of the stored value is compared with it as it is.
        AddArm("exactText", "av.\"StringValue\" = p.\"Value\"", exactText, NpgsqlTypes.NpgsqlDbType.Text);
        AddArm("lowerText", "lower(av.\"StringValue\") = p.\"Value\" AND av.\"StringValue\" IS NOT NULL", lowerText, NpgsqlTypes.NpgsqlDbType.Text);
        AddArm("guid", "av.\"GuidValue\" = p.\"Value\"", guids, NpgsqlTypes.NpgsqlDbType.Uuid);
        AddArm("int", "av.\"IntValue\" = p.\"Value\"", ints, NpgsqlTypes.NpgsqlDbType.Integer);
        AddArm("long", "av.\"LongValue\" = p.\"Value\"", longs, NpgsqlTypes.NpgsqlDbType.Bigint);
        AddArm("decimal", "av.\"DecimalValue\" = p.\"Value\"", decimals, NpgsqlTypes.NpgsqlDbType.Numeric);

        command.CommandText = string.Format(CultureInfo.InvariantCulture, CsoImportStateLookupByExternalIdsSelect, string.Join("\nUNION ALL\n", arms));
        command.Parameters.Add(new NpgsqlParameter("connectedSystemId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = connectedSystemId });
    }

    /// <summary>
    /// SPEC-1082 D6: the only code path permitted to write <see cref="ConnectedSystemObject.ImportStateHash"/>
    /// and <see cref="ConnectedSystemObject.ImportStateFingerprint"/>. Callers MUST invoke this
    /// strictly after the batch's attribute-value writes for the given CSOs have committed.
    /// Single set-based UPDATE ... FROM (VALUES ...) statement per batch (chunked to stay within
    /// the parameter limit), mirroring <c>BulkUpdateConnectedSystemObjectsRawAsync</c>'s pattern.
    /// Deliberately does NOT touch LastUpdated (the #891 Full Synchronisation watermark) - stamping
    /// must be invisible to that watermark.
    /// </summary>
    public async Task StampImportStateAsync(IReadOnlyCollection<(Guid CsoId, Guid? Hash, Guid? Fingerprint)> stamps)
    {
        if (stamps.Count == 0)
            return;

        const int columnsPerRow = 3; // Id, Hash, Fingerprint
        var chunkSize = BulkSqlHelpers.MaxParametersPerStatement / columnsPerRow;

        var sql = new System.Text.StringBuilder();
        var parameters = new List<object>();
        foreach (var chunk in BulkSqlHelpers.ChunkList(stamps.ToList(), chunkSize))
        {
            sql.Clear();
            parameters.Clear();
            sql.Append(@"UPDATE ""ConnectedSystemObjects"" AS t SET ""ImportStateHash"" = v.""ImportStateHash"", ""ImportStateFingerprint"" = v.""ImportStateFingerprint"" FROM (VALUES ");

            for (var i = 0; i < chunk.Count; i++)
            {
                if (i > 0) sql.Append(", ");
                var offset = i * columnsPerRow;
                sql.Append($"({{{offset}}}::uuid, {{{offset + 1}}}::uuid, {{{offset + 2}}}::uuid)");

                var (csoId, hash, fingerprint) = chunk[i];
                parameters.Add(csoId);
                parameters.Add(BulkSqlHelpers.NullableParam(hash, NpgsqlTypes.NpgsqlDbType.Uuid));
                parameters.Add(BulkSqlHelpers.NullableParam(fingerprint, NpgsqlTypes.NpgsqlDbType.Uuid));
            }

            sql.Append(@") AS v(""Id"", ""ImportStateHash"", ""ImportStateFingerprint"") WHERE t.""Id"" = v.""Id""");

            await Repository.Database.Database.ExecuteSqlRawAsync(sql.ToString(), parameters.ToArray());
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// #2817: the left-out values are never read: a Delta Import loads, of a group of 450,000 members that lost a few, only
    /// the few. The other attributes are read by attribute-id ranges and the wanted values by id
    /// (<see cref="GetAttributeValuesExcludingAsync"/>, shared with export's partial load, #2816); a filtered include read
    /// every member row to discard it. Everything else is <see cref="GetConnectedSystemObjectsByIdsAsync(int, IEnumerable{Guid})"/>.
    /// </remarks>
    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsAsync(int connectedSystemId, IEnumerable<Guid> csoIds,
        IReadOnlyCollection<int> excludedAttributeIds, IReadOnlyCollection<Guid> includedValueIds)
        => GetConnectedSystemObjectsByIdsCoreAsync(connectedSystemId, csoIds, excludedAttributeIds, includedValueIds);

    /// <inheritdoc />
    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsAsync(int connectedSystemId, IEnumerable<Guid> csoIds)
        => GetConnectedSystemObjectsByIdsCoreAsync(connectedSystemId, csoIds, excludedAttributeIds: null, includedValueIds: null);

    private async Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsCoreAsync(int connectedSystemId, IEnumerable<Guid> csoIds,
        IReadOnlyCollection<int>? excludedAttributeIds, IReadOnlyCollection<Guid>? includedValueIds)
    {
        var idList = csoIds.ToList();
        if (idList.Count == 0)
            return new List<ConnectedSystemObject>();

        // Load CSOs with their AttributeValues, without tracking, to prevent change tracker
        // bloat. The worker's context default is TrackAll (identity fixup for overlapping
        // graphs), so this bulk read path must opt out per query. The save phase uses raw SQL
        // for parent CSO rows and explicit add/remove for attribute values, so change tracking
        // is not required during import processing.
        //
        // ReferenceValue navigations are deliberately NOT included (#917): at ~5k groups x ~200
        // members that include materialises ~1M referenced CSO entities (plus their Types) that
        // the import diff never needs. Resolved references carry their FK in ReferenceValueId,
        // and ImportRefMatchesCsoValue matches them via the GetReferenceExternalIdsAsync SQL
        // dictionary, which prefers the same secondary-then-primary external id the navigation
        // path used.
        //
        // Schema (Type, Type.Attributes, AttributeValue.Attribute) is deliberately NOT loaded
        // here via Include. Schema entities are shared across every CSO of the same type, so an
        // Include-based split query joins the Attributes table back through the Object Type to
        // ConnectedSystemObjects to preserve row ordering/identity, and returns one copy of the
        // type's attributes per matching CSO row rather than once overall: at 100,000 CSOs that
        // was about 5.4 million redundant attribute rows. Instead, the schema for the distinct
        // types referenced by this page is loaded once below and wired onto the CSOs by hand, so
        // the returned graph is unchanged in shape: every CSO's Type carries its full Attributes
        // collection, CSOs of the same type share ONE Type instance, and every attribute value's
        // Attribute is the SAME instance as the matching element of its CSO's Type.Attributes
        // (the invariants EF's own Include-based fixup gave us before).
        //
        // The values are read by object id in a query of their own (AttachAttributeValuesAsync, #3440), never
        // through an Include. As a single query, every CSO's columns would repeat once per attribute value row,
        // the costly shape for a large group; as EF's split query, the values are joined back to
        // ConnectedSystemObjects, a table PostgreSQL could then choose to read in full for every page.
        //
        // #2817: leaving attributes out (a Delta Import's large group, loaded with only the members the database left
        // undecided) loads the objects without values, then their values by attribute-id ranges that skip the left-out
        // attributes, plus the left-out values wanted by id (GetAttributeValuesExcludingAsync, shared with export's
        // partial load, #2816). A filtered include read every member row of the group to throw it away.
        var csos = await Repository.Database.ConnectedSystemObjects
            .AsNoTracking()
            .Where(cso => cso.ConnectedSystemId == connectedSystemId && idList.Contains(cso.Id))
            .ToListAsync();

        if (csos.Count == 0)
            return csos;

        if (excludedAttributeIds is not { Count: > 0 })
        {
            await AttachAttributeValuesAsync(csos, Repository.Database.ConnectedSystemObjectAttributeValues.AsNoTracking());
        }
        else
        {
            var csosById = csos.ToDictionary(cso => cso.Id);
            var rows = await GetAttributeValuesExcludingAsync(csos.Select(cso => (cso.Id, excludedAttributeIds)), includedValueIds ?? []);
            foreach (var (value, cso) in rows.Select(row => (row.Value, csosById[row.ObjectId])))
            {
                value.ConnectedSystemObject = cso;
                cso.AttributeValues.Add(value);
            }
        }

        var typeIds = csos.Select(cso => cso.TypeId).Distinct().ToList();
        var types = await Repository.Database.ConnectedSystemObjectTypes
            .AsNoTracking()
            .Include(t => t.Attributes)
            .Where(t => typeIds.Contains(t.Id))
            .ToListAsync();

        var typesById = types.ToDictionary(t => t.Id);
        var attributesById = types.SelectMany(t => t.Attributes).ToDictionary(a => a.Id);

        List<int>? missingAttributeIds = null;
        foreach (var cso in csos)
        {
            cso.Type = typesById[cso.TypeId];

            foreach (var av in cso.AttributeValues)
            {
                if (attributesById.TryGetValue(av.AttributeId, out var attribute))
                    av.Attribute = attribute;
                else
                    (missingAttributeIds ??= []).Add(av.AttributeId);
            }
        }

        // Should not happen: an attribute value referencing an AttributeId absent from its own
        // CSO's Object Type Attributes collection. Fall back to loading those attributes
        // individually so behaviour is never worse than before this change, and log it so the
        // underlying data mismatch can be investigated.
        if (missingAttributeIds != null)
        {
            Log.Warning("GetConnectedSystemObjectsByIdsAsync: {Count} attribute value(s) in Connected System {ConnectedSystemId} referenced an AttributeId not present in their Connected System Object Type's Attributes collection ({AttributeIds}). Falling back to loading them individually.",
                missingAttributeIds.Count, connectedSystemId, missingAttributeIds);

            var fallbackAttributes = await Repository.Database.ConnectedSystemAttributes
                .AsNoTracking()
                .Where(a => missingAttributeIds.Contains(a.Id))
                .ToDictionaryAsync(a => a.Id);

            foreach (var cso in csos)
            {
                foreach (var av in cso.AttributeValues.Where(av => av.Attribute == null && fallbackAttributes.ContainsKey(av.AttributeId)))
                    av.Attribute = fallbackAttributes[av.AttributeId];
            }
        }

        return csos;
    }

    /// <summary>
    /// Reads the objects' attribute values with <paramref name="values"/> and adds each to its object (#3440).
    /// </summary>
    /// <remarks>
    /// The values are selected by object id alone. An Include's split query joins them to <c>ConnectedSystemObjects</c>,
    /// and a few very large groups make PostgreSQL overestimate the values each object holds, so at a million users it
    /// could read that whole table for each page: 34 ms against 0.4 ms. The objects are already loaded and already
    /// limited to their Connected System, so the join adds nothing.
    /// </remarks>
    private static async Task AttachAttributeValuesAsync(List<ConnectedSystemObject> csos, IQueryable<ConnectedSystemObjectAttributeValue> values)
    {
        var csosById = csos.ToDictionary(cso => cso.Id);
        var objectIds = csosById.Keys.ToList();
        var rows = await values
            .Where(value => objectIds.Contains(EF.Property<Guid>(value, "ConnectedSystemObjectId")))
            .Select(value => new { ObjectId = EF.Property<Guid>(value, "ConnectedSystemObjectId"), Value = value })
            .ToListAsync();

        foreach (var row in rows)
        {
            var cso = csosById[row.ObjectId];
            row.Value.ConnectedSystemObject = cso;
            cso.AttributeValues.Add(row.Value);
        }
    }

    /// <summary>
    /// Core-weight load for Pending Export reconciliation (#2669): untracked, with attribute values and each value's
    /// attribute definition, and nothing a reference value points at.
    /// </summary>
    /// <remarks>
    /// Reconciliation compares a reference by <c>ReferenceValueId</c> and <c>UnresolvedReferenceValue</c>, both columns
    /// of the value row itself, so the <c>ReferenceValue</c> include that <see cref="GetConnectedSystemObjectsByIdsNoTrackingAsync"/>
    /// carries would only read one whole Connected System Object row per group member for nothing: 26 s of a Target
    /// Delta Import after 5,000 leavers at Scale500k25kGroups. EF Core rather than raw SQL, because reconciliation
    /// compares through each value's attribute definition (its type, plurality and case rules), and materialising that
    /// shared definition by hand would duplicate the entity mapping for a load that is now one row per value. Identity
    /// resolution has every value of an attribute share one definition instance.
    /// <para>
    /// <paramref name="excludedAttributeIds"/> leaves out the values reconciliation probes instead of loading (#2669), so a
    /// large group's member values are never loaded here: on a 500,000-user, 25,000-group run two pages loaded 761,000 and
    /// 1.73 million of them. They are left out by attribute-id ranges (<see cref="GetAttributeValuesExcludingAsync"/>), so
    /// they are not read either: the filtered include this replaced read every member row to discard it. The caller
    /// excludes an attribute only for objects whose every change on it the probe answers.
    /// </para>
    /// </remarks>
    public async Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsCoreByIdsNoTrackingAsync(int connectedSystemId, IEnumerable<Guid> csoIds,
        IReadOnlyCollection<int>? excludedAttributeIds = null)
    {
        var idList = csoIds.ToList();
        if (idList.Count == 0)
            return new List<ConnectedSystemObject>();

        var csos = await Repository.Database.ConnectedSystemObjects
            .AsNoTracking()
            .Where(cso => cso.ConnectedSystemId == connectedSystemId && idList.Contains(cso.Id))
            .ToListAsync();
        if (csos.Count == 0)
            return csos;

        if (excludedAttributeIds is not { Count: > 0 })
        {
            await AttachAttributeValuesAsync(csos, Repository.Database.ConnectedSystemObjectAttributeValues
                .AsNoTrackingWithIdentityResolution()
                .Include(value => value.Attribute));
            return csos;
        }

        // The probed attributes left out by attribute-id ranges rather than a filter (GetAttributeValuesExcludingAsync, shared
        // with the export and Delta Import partial loads, #2816, #2817): a filtered include read every member row of the
        // group to discard it. The values join their objects and one instance of each attribute definition, as the
        // full load above joins them.
        var csosById = csos.ToDictionary(cso => cso.Id);
        var rows = await GetAttributeValuesExcludingAsync(csos.Select(cso => (cso.Id, excludedAttributeIds)), []);
        var attributes = new Dictionary<int, ConnectedSystemObjectTypeAttribute>();
        foreach (var (value, attribute, cso) in rows.Select(row => (row.Value, row.Attribute, csosById[row.ObjectId])))
        {
            value.Attribute = attributes.TryGetValue(attribute.Id, out var shared) ? shared : attributes[attribute.Id] = attribute;
            value.ConnectedSystemObject = cso;
            cso.AttributeValues.Add(value);
        }

        return csos;
    }

    /// <summary>
    /// Loads CSOs by ID, untracked, with their attribute values, each value's attribute definition and, for a reference
    /// value, the referenced Connected System Object (<c>ReferenceValue</c>). Not Type. The referenced objects cost one
    /// row per member of a group; Pending Export reconciliation, which compares references by id and string only, reads
    /// <see cref="GetConnectedSystemObjectsCoreByIdsNoTrackingAsync"/> instead.
    /// </summary>
    public async Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsNoTrackingAsync(int connectedSystemId, IEnumerable<Guid> csoIds)
    {
        var idList = csoIds.ToList();
        if (idList.Count == 0)
            return new List<ConnectedSystemObject>();

        return await Repository.Database.ConnectedSystemObjects
            .AsNoTrackingWithIdentityResolution()
            .AsSplitQuery()
            .Include(cso => cso.AttributeValues)
                .ThenInclude(av => av.Attribute)
            .Include(cso => cso.AttributeValues)
                .ThenInclude(av => av.ReferenceValue)
            .Where(cso => cso.ConnectedSystemId == connectedSystemId && idList.Contains(cso.Id))
            .ToListAsync();
    }

    /// <summary>
    /// Gets a Connected System Object by its secondary external ID attribute value.
    /// Used to find PendingProvisioning CSOs during import reconciliation when the
    /// primary external ID (e.g., objectGUID) is system-assigned and not yet known.
    /// </summary>
    public async Task<ConnectedSystemObject?> GetConnectedSystemObjectBySecondaryExternalIdAsync(int connectedSystemId, int objectTypeId, string secondaryExternalIdValue)
    {
        // Same thing? Ignoring case unless the secondary external id attribute is case-exact (#2051), the database
        // folding both sides.
        return await Repository.Database.ConnectedSystemObjects
            .AsSplitQuery()
            .Include(cso => cso.Type)
            .ThenInclude(t => t.Attributes)
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.Attribute)
            .Include(cso => cso.MetaverseObject)
            .SingleOrDefaultAsync(cso =>
                cso.ConnectedSystemId == connectedSystemId &&
                cso.TypeId == objectTypeId &&
                cso.SecondaryExternalIdAttributeId != null &&
                cso.AttributeValues.Any(av =>
                    av.AttributeId == cso.SecondaryExternalIdAttributeId &&
                    av.StringValue != null &&
                    (av.Attribute.CaseExact
                        ? av.StringValue == secondaryExternalIdValue
                        : av.StringValue.ToLower() == SqlFunctions.Lower(secondaryExternalIdValue))));
    }

    /// <summary>
    /// Batch equivalent of <see cref="GetConnectedSystemObjectBySecondaryExternalIdAsync"/>: for many
    /// secondary external ID values at once, returns every (value, Connected System Object id, status)
    /// row matching the same predicate the single-object method uses. Raw Npgsql with a typed
    /// <c>unnest(@values)</c> array, following the shape of <see cref="GetExportMatchCandidateIdsAsync"/>:
    /// this is a per-page worker hot-path query, so it stays off EF projection.
    /// </summary>
    public async Task<IReadOnlyList<(string Value, Guid ConnectedSystemObjectId, ConnectedSystemObjectStatus Status)>> GetConnectedSystemObjectsBySecondaryExternalIdValuesAsync(
        int connectedSystemId, int objectTypeId, int secondaryExternalIdAttributeId, IReadOnlyCollection<string> secondaryExternalIdValues)
    {
        if (secondaryExternalIdValues.Count == 0)
            return [];

        // Same thing? Ignoring case unless the secondary external id attribute is case-exact (#2051), as in the
        // single-object method. Each variant is its own statement so each uses its index:
        // IX_ConnectedSystemObjectAttributeValues_AttributeId_StringValue for the exact one and
        // IX_ConnectedSystemObjectAttributeValues_AttributeId_LowerStringValue for the other. Both sides are folded by
        // SQL's lower(), so .NET's folding does not enter into it.
        //
        // The av."AttributeId" = @secondaryExternalIdAttributeId predicate is there for index use,
        // not correctness on its own: without a known constant to filter on, the planner cannot use
        // IX_ConnectedSystemObjectAttributeValues_AttributeId_StringValue against the join from
        // unnest(), because the only attribute-id filter available (cso."SecondaryExternalIdAttributeId")
        // is per-row and only known after joining to "ConnectedSystemObjects". Measured on a live
        // 100k-CSO database (500 values, one object type): 1,011 ms without this predicate (a
        // sequential-ish scan of every CSO of the type merge-joined against its secondary values) vs
        // 45 ms with it (a nested loop, one index probe per unnested value).
        //
        // The existing av."AttributeId" = cso."SecondaryExternalIdAttributeId" predicate stays
        // alongside it, unchanged: together the two mean only a CSO whose OWN configured secondary
        // external id attribute equals the type's CURRENT one can match. That is coherent because
        // the import value being looked up was itself read from that same current attribute
        // (CollectSecondaryLookupCandidate); a CSO still carrying an older secondary attribute after
        // an administrator retargeted it is correctly left unmatched by the batch, exactly as the
        // single-object method (which has no "current" concept to compare against) would also fail
        // to match it once the schema has moved on.
        //
        // DISTINCT guards against a CSO carrying more than one attribute-value row for that
        // attribute id (should not happen, but would otherwise look like two different CSOs matching).
        var caseExact = await Repository.Database.ConnectedSystemAttributes
            .Where(a => a.Id == secondaryExternalIdAttributeId)
            .Select(a => a.CaseExact)
            .FirstOrDefaultAsync();
        var valuePredicate = caseExact
            ? "av.\"StringValue\" = v.input"
            : "lower(av.\"StringValue\") = lower(v.input)";
        var sql = $"""
            SELECT DISTINCT v.input AS "Value", cso."Id" AS "ConnectedSystemObjectId", cso."Status" AS "Status"
            FROM unnest(@values) AS v(input)
            JOIN "ConnectedSystemObjectAttributeValues" av
                ON av."AttributeId" = @secondaryExternalIdAttributeId
               AND {valuePredicate}
            JOIN "ConnectedSystemObjects" cso ON cso."Id" = av."ConnectedSystemObjectId"
            WHERE cso."ConnectedSystemId" = @connectedSystemId
              AND cso."TypeId" = @objectTypeId
              AND cso."SecondaryExternalIdAttributeId" IS NOT NULL
              AND av."AttributeId" = cso."SecondaryExternalIdAttributeId"
            ORDER BY v.input, cso."Id"
            """;

        var npgsqlConn = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(npgsqlConn);
        var npgsqlTx = (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction();

        await using var command = new NpgsqlCommand(sql, npgsqlConn, npgsqlTx);
        command.Parameters.Add(new NpgsqlParameter("values", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text) { Value = secondaryExternalIdValues.ToArray() });
        command.Parameters.Add(new NpgsqlParameter("connectedSystemId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = connectedSystemId });
        command.Parameters.Add(new NpgsqlParameter("objectTypeId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = objectTypeId });
        command.Parameters.Add(new NpgsqlParameter("secondaryExternalIdAttributeId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = secondaryExternalIdAttributeId });

        var results = new List<(string Value, Guid ConnectedSystemObjectId, ConnectedSystemObjectStatus Status)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            results.Add((reader.GetString(0), reader.GetGuid(1), (ConnectedSystemObjectStatus)reader.GetInt32(2)));

        return results;
    }

    /// <summary>
    /// Gets a Connected System Object by its secondary external ID attribute value across ALL object types.
    /// This is used for reference resolution where the referenced object can be of any type
    /// (e.g., a group's member reference can point to a user, another group, or other object types).
    /// Uses case-insensitive comparison for LDAP DN compatibility.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System to search within.</param>
    /// <param name="secondaryExternalIdValue">The secondary external ID value to search for (e.g., a DN).</param>
    /// <returns>The matching CSO, or null if not found.</returns>
    public async Task<ConnectedSystemObject?> GetConnectedSystemObjectBySecondaryExternalIdAnyTypeAsync(int connectedSystemId, string secondaryExternalIdValue)
    {
        // Same thing? Ignoring case unless the secondary external id attribute is case-exact (#2051), the database
        // folding both sides.
        return await Repository.Database.ConnectedSystemObjects
            .AsSplitQuery()
            .Include(cso => cso.Type)
            .ThenInclude(t => t.Attributes)
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.Attribute)
            // Include resolved reference values for delta import comparison
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.ReferenceValue)
            .ThenInclude(refCso => refCso!.AttributeValues)
            .ThenInclude(refAv => refAv.Attribute)
            .SingleOrDefaultAsync(cso =>
                cso.ConnectedSystemId == connectedSystemId &&
                cso.SecondaryExternalIdAttributeId != null &&
                cso.AttributeValues.Any(av =>
                    av.AttributeId == cso.SecondaryExternalIdAttributeId &&
                    av.StringValue != null &&
                    (av.Attribute.CaseExact
                        ? av.StringValue == secondaryExternalIdValue
                        : av.StringValue.ToLower() == SqlFunctions.Lower(secondaryExternalIdValue))));
    }

    /// <summary>
    /// Finds Connected System Objects holding any of the supplied values in the given attribute, for import
    /// reference resolution's database fallback. Reference values arrive as strings whatever the anchor's
    /// data type, so each value is read through the attribute's own type and matched against the
    /// correspondingly typed column (#1285); before this, only StringValue was compared, so a reference to a
    /// Guid- or int-anchored object could never resolve through the fallback. Results are keyed so the caller
    /// can probe with the value string it asked for (case-insensitively).
    /// </summary>
    public async Task<Dictionary<string, ConnectedSystemObject>> GetConnectedSystemObjectsByAttributeValuesAsync(int connectedSystemId, int attributeId, IEnumerable<string> attributeValues)
    {
        var values = attributeValues.ToList();
        if (values.Count == 0)
            return new Dictionary<string, ConnectedSystemObject>(StringComparer.OrdinalIgnoreCase);

        var attribute = await Repository.Database.ConnectedSystemAttributes
            .Where(a => a.Id == attributeId)
            .Select(a => new { a.Type, a.CaseExact })
            .FirstOrDefaultAsync();

        // Keyed by the value the caller asked for, compared as the anchor compares its values: ignoring case unless it is
        // case-exact (#2051), so a caller probing with a value in another case finds it only where that is the same object.
        var result = new Dictionary<string, ConnectedSystemObject>(IdentifierKey.Comparer(attribute?.CaseExact ?? false));
        if (attribute == null)
            return result;
        var attributeType = (AttributeDataType?)attribute.Type;

        // Lightweight query: only include AttributeValues with Attribute for key extraction.
        // No Type/Attributes or deep ReferenceValue chains needed; the CSO entity itself is
        // sufficient for reference resolution (EF Core sets ReferenceValueId FK automatically).
        switch (attributeType.Value)
        {
            case AttributeDataType.Text:
            {
                // Same thing? Exact for a case-exact anchor, else ignoring case with the database folding both sides (#2051).
                // The database also says which value asked for each object answers, so .NET never re-folds a match: one
                // the two folds would disagree on (a database whose character type folds differently) is still filed.
                var valuePredicate = attribute.CaseExact
                    ? "av.\"StringValue\" = v.input"
                    : "lower(av.\"StringValue\") = lower(v.input)";
                var matches = await QueryRequestedValueMatchesAsync($"""
                    SELECT DISTINCT v.input, av."ConnectedSystemObjectId"
                    FROM unnest(@values) AS v(input)
                    JOIN "ConnectedSystemObjectAttributeValues" av
                        ON av."AttributeId" = @attributeId
                       AND {valuePredicate}
                    JOIN "ConnectedSystemObjects" cso ON cso."Id" = av."ConnectedSystemObjectId"
                    WHERE cso."ConnectedSystemId" = @connectedSystemId
                    """, connectedSystemId, values, attributeId);
                var matchedIds = matches.Select(match => match.CsoId).Distinct().ToList();
                var csosById = await Repository.Database.ConnectedSystemObjects
                    .Include(cso => cso.AttributeValues)
                    .ThenInclude(av => av.Attribute)
                    .Where(cso => matchedIds.Contains(cso.Id))
                    .ToDictionaryAsync(cso => cso.Id);

                foreach (var (requestedValue, csoId) in matches.Where(match => csosById.ContainsKey(match.CsoId)))
                {
                    if (!result.TryAdd(requestedValue, csosById[csoId]))
                        LogDuplicateReferenceFallbackMatch(requestedValue, connectedSystemId);
                }

                break;
            }
            case AttributeDataType.Guid:
            {
                var requestedByParsedValue = ParseRequestedReferenceValues(values, v => (Guid.TryParse(v, out var parsed), parsed));
                if (requestedByParsedValue.Count == 0)
                    break;

                var parsedValues = requestedByParsedValue.Keys.ToList();
                var csos = await Repository.Database.ConnectedSystemObjects
                    .Include(cso => cso.AttributeValues)
                    .ThenInclude(av => av.Attribute)
                    .Where(cso =>
                        cso.ConnectedSystem.Id == connectedSystemId &&
                        cso.AttributeValues.Any(av => av.Attribute.Id == attributeId && av.GuidValue != null && parsedValues.Contains(av.GuidValue.Value)))
                    .ToListAsync();

                foreach (var cso in csos)
                {
                    var matchingAttrValue = cso.AttributeValues.FirstOrDefault(av => av.Attribute?.Id == attributeId && av.GuidValue.HasValue && requestedByParsedValue.ContainsKey(av.GuidValue.Value));
                    if (matchingAttrValue?.GuidValue != null && !result.TryAdd(requestedByParsedValue[matchingAttrValue.GuidValue.Value], cso))
                        LogDuplicateReferenceFallbackMatch(requestedByParsedValue[matchingAttrValue.GuidValue.Value], connectedSystemId);
                }

                break;
            }
            case AttributeDataType.Number:
            {
                var requestedByParsedValue = ParseRequestedReferenceValues(values, v => (int.TryParse(v, out var parsed), parsed));
                if (requestedByParsedValue.Count == 0)
                    break;

                var parsedValues = requestedByParsedValue.Keys.ToList();
                var csos = await Repository.Database.ConnectedSystemObjects
                    .Include(cso => cso.AttributeValues)
                    .ThenInclude(av => av.Attribute)
                    .Where(cso =>
                        cso.ConnectedSystem.Id == connectedSystemId &&
                        cso.AttributeValues.Any(av => av.Attribute.Id == attributeId && av.IntValue != null && parsedValues.Contains(av.IntValue.Value)))
                    .ToListAsync();

                foreach (var cso in csos)
                {
                    var matchingAttrValue = cso.AttributeValues.FirstOrDefault(av => av.Attribute?.Id == attributeId && av.IntValue.HasValue && requestedByParsedValue.ContainsKey(av.IntValue.Value));
                    if (matchingAttrValue?.IntValue != null && !result.TryAdd(requestedByParsedValue[matchingAttrValue.IntValue.Value], cso))
                        LogDuplicateReferenceFallbackMatch(requestedByParsedValue[matchingAttrValue.IntValue.Value], connectedSystemId);
                }

                break;
            }
            case AttributeDataType.LongNumber:
            {
                var requestedByParsedValue = ParseRequestedReferenceValues(values, v => (long.TryParse(v, out var parsed), parsed));
                if (requestedByParsedValue.Count == 0)
                    break;

                var parsedValues = requestedByParsedValue.Keys.ToList();
                var csos = await Repository.Database.ConnectedSystemObjects
                    .Include(cso => cso.AttributeValues)
                    .ThenInclude(av => av.Attribute)
                    .Where(cso =>
                        cso.ConnectedSystem.Id == connectedSystemId &&
                        cso.AttributeValues.Any(av => av.Attribute.Id == attributeId && av.LongValue != null && parsedValues.Contains(av.LongValue.Value)))
                    .ToListAsync();

                foreach (var cso in csos)
                {
                    var matchingAttrValue = cso.AttributeValues.FirstOrDefault(av => av.Attribute?.Id == attributeId && av.LongValue.HasValue && requestedByParsedValue.ContainsKey(av.LongValue.Value));
                    if (matchingAttrValue?.LongValue != null && !result.TryAdd(requestedByParsedValue[matchingAttrValue.LongValue.Value], cso))
                        LogDuplicateReferenceFallbackMatch(requestedByParsedValue[matchingAttrValue.LongValue.Value], connectedSystemId);
                }

                break;
            }
            case AttributeDataType.Decimal:
            {
                // Invariant culture: reference values are written invariant by the import path (#1283).
                var requestedByParsedValue = ParseRequestedReferenceValues(values, v => (decimal.TryParse(v, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var parsed), parsed));
                if (requestedByParsedValue.Count == 0)
                    break;

                var parsedValues = requestedByParsedValue.Keys.ToList();
                var csos = await Repository.Database.ConnectedSystemObjects
                    .Include(cso => cso.AttributeValues)
                    .ThenInclude(av => av.Attribute)
                    .Where(cso =>
                        cso.ConnectedSystem.Id == connectedSystemId &&
                        cso.AttributeValues.Any(av => av.Attribute.Id == attributeId && av.DecimalValue != null && parsedValues.Contains(av.DecimalValue.Value)))
                    .ToListAsync();

                foreach (var cso in csos)
                {
                    var matchingAttrValue = cso.AttributeValues.FirstOrDefault(av => av.Attribute?.Id == attributeId && av.DecimalValue.HasValue && requestedByParsedValue.ContainsKey(av.DecimalValue.Value));
                    if (matchingAttrValue?.DecimalValue != null && !result.TryAdd(requestedByParsedValue[matchingAttrValue.DecimalValue.Value], cso))
                        LogDuplicateReferenceFallbackMatch(requestedByParsedValue[matchingAttrValue.DecimalValue.Value], connectedSystemId);
                }

                break;
            }
            default:
                Log.Warning("GetConnectedSystemObjectsByAttributeValuesAsync: Attribute {AttributeId} has type {AttributeType}, which cannot be used for external ids; no references can be resolved against it.",
                    attributeId, attributeType.Value);
                break;
        }

        return result;
    }

    /// <summary>
    /// Parses reference value strings into an anchor's data type, keyed by parsed value with the original
    /// request string retained, so fallback results can be keyed by exactly what the caller asked for.
    /// Values that cannot be read as the type are dropped: with several candidate Object Types a value
    /// legitimately parses for some anchors and not others (#1285).
    /// </summary>
    private static Dictionary<TParsed, string> ParseRequestedReferenceValues<TParsed>(IEnumerable<string> values, Func<string, (bool Ok, TParsed Parsed)> parser) where TParsed : notnull =>
        values
            .Select(value => (Result: parser(value), Value: value))
            .Where(pair => pair.Result.Ok)
            .GroupBy(pair => pair.Result.Parsed)
            .ToDictionary(group => group.Key, group => group.First().Value);

    /// <summary>
    /// Duplicates here mean two objects of one type carry the same anchor value in the database; first match
    /// wins, matching the single-value method's semantics.
    /// </summary>
    private static void LogDuplicateReferenceFallbackMatch(string value, int connectedSystemId) =>
        Log.Warning("GetConnectedSystemObjectsByAttributeValuesAsync: Found duplicate Connected System Objects for external ID '{ExternalId}' in Connected System {ConnectedSystemId}. Returning first match.",
            value, connectedSystemId);

    /// <summary>
    /// Runs an identity lookup that answers, per value asked for (<c>@values</c>, unnested as <c>v(input)</c>), which
    /// Connected System Objects hold it: rows of (value asked for, object id). The statement may also use
    /// <c>@connectedSystemId</c> and, when given, <c>@attributeId</c>.
    /// </summary>
    private async Task<List<(string Value, Guid CsoId)>> QueryRequestedValueMatchesAsync(
        string sql, int connectedSystemId, IReadOnlyCollection<string> values, int? attributeId = null)
    {
        var connection = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        var transaction = (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction();

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter("values", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text) { Value = values.ToArray() });
        command.Parameters.Add(new NpgsqlParameter("connectedSystemId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = connectedSystemId });
        if (attributeId.HasValue)
            command.Parameters.Add(new NpgsqlParameter("attributeId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = attributeId.Value });

        var matches = new List<(string Value, Guid CsoId)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            matches.Add((reader.GetString(0), reader.GetGuid(1)));
        return matches;
    }

    public async Task<Dictionary<string, ConnectedSystemObject>> GetConnectedSystemObjectsBySecondaryExternalIdAnyTypeValuesAsync(int connectedSystemId, IEnumerable<string> secondaryExternalIdValues)
    {
        // Keyed by the value the caller asked for (ordinal, since that is the value it probes with). Whether a stored value
        // answers it follows each object's own secondary external id attribute: ignoring case unless that attribute is
        // case-exact (#2051), the database folding both sides. The database also says which value asked for each object
        // answers, so .NET never re-folds a match.
        var values = secondaryExternalIdValues.Distinct(StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, ConnectedSystemObject>(StringComparer.Ordinal);
        if (values.Count == 0)
            return result;

        var matches = await QueryRequestedValueMatchesAsync("""
            SELECT DISTINCT v.input, cso."Id"
            FROM unnest(@values) AS v(input)
            JOIN "ConnectedSystemObjectAttributeValues" av ON lower(av."StringValue") = lower(v.input)
            JOIN "ConnectedSystemObjects" cso
                ON cso."Id" = av."ConnectedSystemObjectId"
               AND av."AttributeId" = cso."SecondaryExternalIdAttributeId"
            JOIN "ConnectedSystemAttributes" attr ON attr."Id" = av."AttributeId"
            WHERE cso."ConnectedSystemId" = @connectedSystemId
              AND (NOT attr."CaseExact" OR av."StringValue" = v.input)
            """, connectedSystemId, values);

        // Lightweight load: only AttributeValues. No Attribute navigation, Type/Attributes or deep ReferenceValue chains
        // are needed; the CSO entity itself is sufficient for reference resolution (EF Core sets ReferenceValueId).
        var matchedIds = matches.Select(match => match.CsoId).Distinct().ToList();
        var csosById = await Repository.Database.ConnectedSystemObjects
            .Include(cso => cso.AttributeValues)
            .Where(cso => matchedIds.Contains(cso.Id))
            .ToDictionaryAsync(cso => cso.Id);

        foreach (var (requestedValue, csoId) in matches.Where(match => csosById.ContainsKey(match.CsoId)))
        {
            if (!result.TryAdd(requestedValue, csosById[csoId]))
            {
                Log.Warning("GetConnectedSystemObjectsBySecondaryExternalIdAnyTypeValuesAsync: Found duplicate Connected System Objects for secondary external ID '{SecondaryExternalId}' in Connected System {ConnectedSystemId}. Returning first match.",
                    LogSanitiser.Sanitise(requestedValue), connectedSystemId);
            }
        }

        return result;
    }

    public async Task<int> GetConnectedSystemObjectCountAsync()
    {
        return await Repository.Database.ConnectedSystemObjects.CountAsync();
    }

    /// <summary>
    /// Returns the count of Connected System Objects for a particular Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System to find the object count for.</param>s
    public async Task<int> GetConnectedSystemObjectCountAsync(int connectedSystemId, int? partitionId = null)
    {
        var query = Repository.Database.ConnectedSystemObjects
            .Where(cso => cso.ConnectedSystemId == connectedSystemId);
        if (partitionId != null)
            query = query.Where(cso => cso.PartitionId == partitionId);
        return await query.CountAsync();
    }

    /// <inheritdoc />
    public IAsyncEnumerable<ConnectedSystemObjectScopeCandidate> StreamConnectedSystemObjectScopeCandidates(int connectedSystemId) =>
        Repository.Database.ConnectedSystemObjects
            .Where(cso => cso.ConnectedSystemId == connectedSystemId)
            .OrderBy(cso => cso.Id)
            .Select(cso => new ConnectedSystemObjectScopeCandidate(
                cso.Id,
                cso.Type.Name,
                cso.PartitionId,
                // The secondary external ID is what a directory Connector derives containment from (the
                // Distinguished Name); systems without one identify the object by its primary external ID, so fall
                // back to that rather than reporting the object as unlocatable.
                cso.AttributeValues
                    .Where(av => av.AttributeId == cso.SecondaryExternalIdAttributeId)
                    .Select(av => av.StringValue)
                    .FirstOrDefault()
                ?? cso.AttributeValues
                    .Where(av => av.AttributeId == cso.ExternalIdAttributeId)
                    .Select(av => av.StringValue)
                    .FirstOrDefault(),
                cso.MetaverseObjectId))
            .AsAsyncEnumerable();

    /// <inheritdoc />
    /// <remarks>
    /// Read a page at a time and never as one open result set, because the previews that walk this run further statements on
    /// the same connection as they go: see <see cref="PagedByIdStream"/>.
    /// </remarks>
    public IAsyncEnumerable<ConnectedSystemObject> StreamJoinedConnectedSystemObjects(int connectedSystemId, int connectedSystemObjectTypeId) =>
        PagedByIdStream.ReadAsync(
            Repository.Database.ConnectedSystemObjects
                .AsNoTracking()
                .Include(cso => cso.Type)
                .Include(cso => cso.AttributeValues)
                .Where(cso => cso.ConnectedSystemId == connectedSystemId &&
                              cso.TypeId == connectedSystemObjectTypeId &&
                              cso.MetaverseObjectId != null),
            cso => cso.Id,
            (query, last) => query.Where(cso => cso.Id > last));

    /// <inheritdoc />
    /// <remarks>
    /// Read a page at a time and never as one open result set, because the previews that walk this run further statements on
    /// the same connection as they go: see <see cref="PagedByIdStream"/>.
    /// </remarks>
    public IAsyncEnumerable<ConnectedSystemObject> StreamConnectedSystemObjectsOfType(int connectedSystemId, int connectedSystemObjectTypeId) =>
        PagedByIdStream.ReadAsync(
            Repository.Database.ConnectedSystemObjects
                .AsNoTracking()
                .Include(cso => cso.Type)
                // The attribute ENTITY behind each value, not just the value (#1450). ConnectedSystemObject.Name ranks
                // candidate naming attributes by the attribute's own name, so without this every candidate is null and
                // the object falls through to its External ID: for a directory that is a GUID, so a Configuration
                // Change Preview's drill-down rendered a column of them for the objects an administrator opened it to
                // recognise. The sibling delta query above already includes it; this one was written without.
                .Include(cso => cso.AttributeValues)
                    .ThenInclude(av => av.Attribute)
                .Where(cso => cso.ConnectedSystemId == connectedSystemId &&
                              cso.TypeId == connectedSystemObjectTypeId),
            cso => cso.Id,
            (query, last) => query.Where(cso => cso.Id > last));

    /// <inheritdoc />
    public async Task<int> GetConnectedSystemObjectCountOfTypeAsync(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return await Repository.Database.ConnectedSystemObjects
            .Where(cso => cso.ConnectedSystemId == connectedSystemId &&
                          cso.TypeId == connectedSystemObjectTypeId)
            .CountAsync();
    }

    /// <inheritdoc />
    public async Task<List<Guid>> GetUnjoinedConnectedSystemObjectIdsOfTypeAsync(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return await UnjoinedOfType(connectedSystemId, connectedSystemObjectTypeId)
            .OrderBy(cso => cso.Id)
            .Select(cso => cso.Id)
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<int> GetUnjoinedConnectedSystemObjectCountOfTypeAsync(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return await UnjoinedOfType(connectedSystemId, connectedSystemObjectTypeId).CountAsync();
    }

    /// <inheritdoc />
    public async Task<List<Guid>> GetLiveConnectedSystemObjectIdsOfTypeAsync(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return await LiveOfType(connectedSystemId, connectedSystemObjectTypeId)
            .OrderBy(cso => cso.Id)
            .Select(cso => cso.Id)
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<List<Guid>> GetLiveConnectedSystemObjectIdsHoldingAttributeAsync(int connectedSystemId,
        int connectedSystemObjectTypeId, int attributeId)
    {
        return await LiveOfType(connectedSystemId, connectedSystemObjectTypeId)
            .Where(cso => cso.AttributeValues.Any(av => av.AttributeId == attributeId))
            .OrderBy(cso => cso.Id)
            .Select(cso => cso.Id)
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<int> GetLiveConnectedSystemObjectCountOfTypeAsync(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return await LiveOfType(connectedSystemId, connectedSystemObjectTypeId).CountAsync();
    }

    /// <inheritdoc />
    public async Task<int> GetConnectedSystemAttributeValueCountAsync(int connectedSystemId, int attributeId)
    {
        return await Repository.Database.ConnectedSystemObjectAttributeValues
            .AsNoTracking()
            .Where(av => av.AttributeId == attributeId &&
                         av.ConnectedSystemObject != null &&
                         av.ConnectedSystemObject.ConnectedSystemId == connectedSystemId)
            .CountAsync();
    }

    /// <inheritdoc />
    public async Task<int> ObsoleteConnectedSystemObjectsByIdsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        if (connectedSystemObjectIds.Count == 0)
            return 0;

        var ids = connectedSystemObjectIds.ToArray();

        // A narrow status-mark update (exempt from the bulk column-list rule): only Normal-status rows flip, so
        // re-running an interrupted removal never touches objects the sync pipeline is already draining. The obsoletion
        // is a change synchronisation must process, so it sets the synchronisation-pending mark in the same statement
        // (#2092).
        var updated = await Repository.Database.Database.ExecuteSqlRawAsync(
            @"UPDATE ""ConnectedSystemObjects""
              SET ""Status"" = {0}, ""LastUpdated"" = {1}, ""SynchronisationPending"" = true
              WHERE ""Id"" = ANY({2}) AND ""Status"" = {3}",
            (int)ConnectedSystemObjectStatus.Obsolete,
            DateTime.UtcNow,
            ids,
            (int)ConnectedSystemObjectStatus.Normal);

        // Fix up any tracked instances so a later SaveChangesAsync cannot write the stale status back. The mark first,
        // while the instances still show which rows the statement's status filter let through.
        var idSet = ids.ToHashSet();
        ConnectedSystemObjectMarkFixUp.Apply(Repository.Database,
            cso => idSet.Contains(cso.Id) && cso.Status == ConnectedSystemObjectStatus.Normal, cso => cso.SynchronisationPending, value: true);
        var previousAutoDetect = Repository.Database.ChangeTracker.AutoDetectChangesEnabled;
        Repository.Database.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            foreach (var entry in Repository.Database.ChangeTracker.Entries<ConnectedSystemObject>()
                         .Where(e => idSet.Contains(e.Entity.Id)))
            {
                entry.Entity.Status = ConnectedSystemObjectStatus.Obsolete;
            }
        }
        finally
        {
            Repository.Database.ChangeTracker.AutoDetectChangesEnabled = previousAutoDetect;
        }

        return updated;
    }

    /// <inheritdoc />
    public async Task SetStrandedValueSweepArmedAtAsync(int connectedSystemId, DateTime? armedAt)
    {
        // A narrow status-mark update (exempt from the bulk column-list rule): a single scope timestamp,
        // set by every clear and cleared (set null) by the sweep on completion. Deliberately no
        // tracked-instance fix-up: the clear and sweep callers set the property on their own in-memory
        // instance where they need it observed.
        if (Repository.Database.Database.IsRelational())
        {
            await Repository.Database.Database.ExecuteSqlRawAsync(
                @"UPDATE ""ConnectedSystems""
                  SET ""StrandedValueSweepArmedAt"" = {0}
                  WHERE ""Id"" = {1}",
                BulkSqlHelpers.NullableParam(armedAt, NpgsqlTypes.NpgsqlDbType.TimestampTz),
                connectedSystemId);
            return;
        }

        // The in-memory test provider does not support raw SQL; narrow tracked fallback with the same semantics.
        var connectedSystem = await Repository.Database.ConnectedSystems
            .AsTracking()
            .SingleAsync(cs => cs.Id == connectedSystemId);
        connectedSystem.StrandedValueSweepArmedAt = armedAt;
        await Repository.Database.SaveChangesAsync();
    }

    /// <inheritdoc />
    public async Task SetLastSuccessfulFullImportCompletedAtAsync(int connectedSystemId, DateTime completedAt)
    {
        // A narrow status-mark update (exempt from the bulk column-list rule): a single scope timestamp,
        // stamped by the worker whenever a Full Import run's Activity completes successfully. Deliberately
        // no tracked-instance fix-up: the caller sets the property on its own in-memory instance too.
        if (Repository.Database.Database.IsRelational())
        {
            await Repository.Database.Database.ExecuteSqlRawAsync(
                @"UPDATE ""ConnectedSystems""
                  SET ""LastSuccessfulFullImportCompletedAt"" = {0}
                  WHERE ""Id"" = {1}",
                completedAt,
                connectedSystemId);
            return;
        }

        // The in-memory test provider does not support raw SQL; narrow tracked fallback with the same semantics.
        var connectedSystem = await Repository.Database.ConnectedSystems
            .AsTracking()
            .SingleAsync(cs => cs.Id == connectedSystemId);
        connectedSystem.LastSuccessfulFullImportCompletedAt = completedAt;
        await Repository.Database.SaveChangesAsync();
    }

    /// <inheritdoc />
    public async Task<int> DeletePendingExportsForConnectedSystemObjectsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        if (connectedSystemObjectIds.Count == 0)
            return 0;

        var ids = connectedSystemObjectIds.ToArray();

        // Children first: the attribute value changes do not cascade from their Pending Export.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""PendingExportAttributeValueChanges""
              WHERE ""PendingExportId"" IN (
                  SELECT pe.""Id"" FROM ""PendingExports"" pe
                  WHERE pe.""ConnectedSystemObjectId"" = ANY({0})
              )",
            ids);

        return await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""PendingExports"" WHERE ""ConnectedSystemObjectId"" = ANY({0})",
            ids);
    }

    /// <inheritdoc />
    public async Task<int> DeleteConnectedSystemAttributeValuesByAttributeIdsAsync(int connectedSystemId, IReadOnlyCollection<int> attributeIds)
    {
        if (attributeIds.Count == 0)
            return 0;

        var ids = attributeIds.ToArray();

        return await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ConnectedSystemObjectAttributeValues"" av
              USING ""ConnectedSystemObjects"" cso
              WHERE cso.""Id"" = av.""ConnectedSystemObjectId""
                AND av.""AttributeId"" = ANY({0})
                AND cso.""ConnectedSystemId"" = {1}",
            ids,
            connectedSystemId);
    }

    /// <inheritdoc />
    public async Task<List<Guid>> GetObsoleteJoinedConnectedSystemObjectIdsOfTypeAsync(int connectedSystemId,
        int connectedSystemObjectTypeId)
    {
        return await Repository.Database.ConnectedSystemObjects
            .AsNoTracking()
            .Where(cso => cso.ConnectedSystemId == connectedSystemId &&
                          cso.TypeId == connectedSystemObjectTypeId &&
                          cso.MetaverseObjectId != null &&
                          cso.Status == ConnectedSystemObjectStatus.Obsolete)
            .OrderBy(cso => cso.Id)
            .Select(cso => cso.Id)
            .ToListAsync();
    }

    /// <summary>
    /// The live objects of one type, joined or not. What an import would refresh, and so what stops being
    /// refreshed when the type or one of its attributes is deselected.
    /// </summary>
    private IQueryable<ConnectedSystemObject> LiveOfType(int connectedSystemId, int connectedSystemObjectTypeId) =>
        Repository.Database.ConnectedSystemObjects
            .AsNoTracking()
            .Where(cso => cso.ConnectedSystemId == connectedSystemId &&
                          cso.TypeId == connectedSystemObjectTypeId &&
                          cso.Status == ConnectedSystemObjectStatus.Normal);

    /// <summary>
    /// The live, unjoined objects of one type: what a synchronisation would put to Object Matching. Obsolete
    /// objects are excluded because a synchronisation never reaches the join step for them.
    /// </summary>
    private IQueryable<ConnectedSystemObject> UnjoinedOfType(int connectedSystemId, int connectedSystemObjectTypeId) =>
        Repository.Database.ConnectedSystemObjects
            .AsNoTracking()
            .Where(cso => cso.ConnectedSystemId == connectedSystemId &&
                          cso.TypeId == connectedSystemObjectTypeId &&
                          cso.MetaverseObjectId == null &&
                          cso.Status == ConnectedSystemObjectStatus.Normal);

    /// <inheritdoc />
    public async Task<int> GetJoinedConnectedSystemObjectCountAsync(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return await Repository.Database.ConnectedSystemObjects
            .Where(cso => cso.ConnectedSystemId == connectedSystemId &&
                          cso.TypeId == connectedSystemObjectTypeId &&
                          cso.MetaverseObjectId != null)
            .CountAsync();
    }

    /// <inheritdoc />
    public async Task<int> GetConnectedSystemObjectCountAsync(int connectedSystemId, int? objectTypeId, int? partitionId)
    {
        var query = Repository.Database.ConnectedSystemObjects
            .Where(cso => cso.ConnectedSystemId == connectedSystemId);

        if (objectTypeId.HasValue)
        {
            var typeId = objectTypeId.Value;
            query = query.Where(cso => cso.TypeId == typeId);
        }

        if (partitionId.HasValue)
        {
            var partition = partitionId.Value;
            query = query.Where(cso => cso.PartitionId == partition);
        }

        return await query.CountAsync();
    }

    /// <summary>
    /// Returns the count of Connected System Objects for a particular Connected System, where the status is Obsolete.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System to find the Obsolete object count for.</param>
    public async Task<int> GetConnectedSystemObjectObsoleteCountAsync(int connectedSystemId)
    {
        return await Repository.Database.ConnectedSystemObjects.CountAsync(cso => 
            cso.ConnectedSystemId == connectedSystemId &&
            cso.Status == ConnectedSystemObjectStatus.Obsolete);
    }

    /// <summary>
    /// Returns the count of Connected System Objects for a particular Connected System, that are not joined to a Metaverse Object.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System to find the unjoined object count for.</param>
    public async Task<int> GetConnectedSystemObjectUnJoinedCountAsync(int connectedSystemId)
    {
        return await Repository.Database.ConnectedSystemObjects.CountAsync(cso =>
            cso.ConnectedSystemId == connectedSystemId &&
            cso.MetaverseObject == null);
    }

    /// <summary>
    /// Returns the count of CSOs in a Connected System that are joined to a specific MVO.
    /// Used during sync to check if an MVO already has a join in this Connected System (1:1 constraint).
    /// </summary>
    public async Task<int> GetConnectedSystemObjectCountByMvoAsync(int connectedSystemId, Guid metaverseObjectId)
    {
        return await Repository.Database.ConnectedSystemObjects.CountAsync(cso =>
            cso.ConnectedSystemId == connectedSystemId &&
            cso.MetaverseObjectId == metaverseObjectId);
    }

    /// <summary>
    /// Returns the count of attribute values across all CSOs in a Connected System that have an
    /// unresolved reference (UnresolvedReferenceValue is not null and ReferenceValueId is null).
    /// </summary>

    public async Task<int> GetUnresolvedReferenceCountAsync(int connectedSystemId)
    {
        // Use raw SQL with a JOIN for performance — the EF subquery approach times out on large datasets
        // because IN (SELECT ...) on 100k+ rows is not efficiently optimised by PostgreSQL in all plans.
        // A JOIN on the indexed ConnectedSystemObjectId/ConnectedSystemId columns is consistently fast.
        var result = await Repository.Database.Database
            .SqlQueryRaw<int>(
                """
                SELECT COUNT(*)::int AS "Value"
                FROM "ConnectedSystemObjectAttributeValues" av
                JOIN "ConnectedSystemObjects" cso ON cso."Id" = av."ConnectedSystemObjectId"
                WHERE cso."ConnectedSystemId" = {0}
                  AND av."UnresolvedReferenceValue" IS NOT NULL
                  AND av."ReferenceValueId" IS NULL
                """,
                connectedSystemId)
            .SingleAsync();
        return result;
    }

    /// <inheritdoc />
    public async Task<int?> GetConnectedSystemObjectTypeIdAsync(int connectedSystemId, Guid connectedSystemObjectId)
    {
        return await Repository.Database.ConnectedSystemObjects
            .Where(cso => cso.Id == connectedSystemObjectId && cso.ConnectedSystemId == connectedSystemId)
            .Select(cso => (int?)cso.TypeId)
            .SingleOrDefaultAsync();
    }

    /// <inheritdoc />
    public async Task<RangeResultSet<ConnectedSystemObjectUnresolvedReferenceValue>> GetUnresolvedReferenceValuesRangeAsync(
        Guid connectedSystemObjectId,
        int offset,
        int count,
        string? searchText = null,
        bool includeTotalCount = true)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count), "count must be a positive number");

        if (offset < 0)
            offset = 0;

        // The same window cap as the header range reads in this repository; see the constant's own comment.
        if (count > MaxHeaderWindowSize)
            count = MaxHeaderWindowSize;

        var query = UnresolvedReferenceValuesOf(connectedSystemObjectId);
        if (!string.IsNullOrWhiteSpace(searchText))
        {
            var search = searchText.ToLowerInvariant();
            query = query.Where(av => av.UnresolvedReferenceValue!.ToLower().Contains(search) || av.Attribute.Name.ToLower().Contains(search));
        }

        // Counting scans every matching value rather than a window of them, so it is skipped when the caller already
        // holds the total. Ordering cannot change how many values match.
        int? totalCount = null;
        if (includeTotalCount)
            totalCount = await query.CountAsync();

        var values = await query
            // Attribute and value read naturally; the id breaks ties between duplicate values, so the windows Skip/Take
            // cut are stable.
            .OrderBy(av => av.Attribute.Name)
            .ThenBy(av => av.UnresolvedReferenceValue)
            .ThenBy(av => av.Id)
            .Skip(offset)
            .Take(count)
            .Select(av => new ConnectedSystemObjectUnresolvedReferenceValue
            {
                AttributeId = av.AttributeId,
                AttributeName = av.Attribute.Name,
                Value = av.UnresolvedReferenceValue!
            })
            .ToListAsync();

        return new RangeResultSet<ConnectedSystemObjectUnresolvedReferenceValue>
        {
            Results = values,
            TotalResults = totalCount
        };
    }

    /// <inheritdoc />
    public async Task<int> GetUnresolvedReferenceValueCountAsync(Guid connectedSystemObjectId)
    {
        return await UnresolvedReferenceValuesOf(connectedSystemObjectId).CountAsync();
    }

    /// <inheritdoc />
    public async Task<List<ConnectedSystemObjectUnresolvedReferenceValue>> GetUnresolvedReferenceValuesAsync(
        Guid connectedSystemObjectId,
        IReadOnlyCollection<int> attributeIds)
    {
        if (attributeIds.Count == 0)
            return [];

        return await UnresolvedReferenceValuesOf(connectedSystemObjectId)
            .Where(av => attributeIds.Contains(av.AttributeId))
            .OrderBy(av => av.Id)
            .Select(av => new ConnectedSystemObjectUnresolvedReferenceValue
            {
                AttributeId = av.AttributeId,
                AttributeName = av.Attribute.Name,
                Value = av.UnresolvedReferenceValue!
            })
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<List<ConnectedSystemObjectUnresolvedReferenceValueGroup>> GetUnresolvedReferenceValueGroupsAsync(Guid connectedSystemObjectId)
    {
        // Grouped by parent (see UnresolvedReferenceParentKeySql) in the database, so that an object with tens of
        // thousands of unresolved members comes back as the handful of parents they sit under.
        return await Repository.Database.Database
            .SqlQueryRaw<ConnectedSystemObjectUnresolvedReferenceValueGroup>(
                $$"""
                SELECT MIN(av."UnresolvedReferenceValue") AS "SampleValue", COUNT(*)::int AS "Count"
                FROM "ConnectedSystemObjectAttributeValues" av
                WHERE av."ConnectedSystemObjectId" = {0}
                  AND av."UnresolvedReferenceValue" IS NOT NULL
                  AND av."ReferenceValueId" IS NULL
                GROUP BY {{UnresolvedReferenceParentKeySql}}
                ORDER BY COUNT(*) DESC, MIN(av."UnresolvedReferenceValue")
                """,
                connectedSystemObjectId)
            .ToListAsync();
    }

    /// <summary>
    /// The parent of an unresolved reference value as the database compares it (#959): everything after the first comma
    /// not escaped by a backslash, lower-cased. The pattern consumes the first component, skipping escaped characters
    /// (\, or \2C), and the comma that ends it; a value with no such comma is its own parent. Shared by every read that
    /// groups values by parent, so the per-object and Connected System-wide groupings cannot disagree.
    /// </summary>
    private const string UnresolvedReferenceParentKeySql = """lower(regexp_replace(av."UnresolvedReferenceValue", '^(?:[^,\\]|\\.)*,', ''))""";

    /// <summary>
    /// The FROM and WHERE that select a Connected System's unresolved reference values, its id in parameter {0}. The
    /// predicate matches IX_ConnectedSystemObjectAttributeValues_CsoId_Unresolved's filter exactly, so the reads built
    /// on it walk that small index rather than every reference value ever imported.
    /// </summary>
    private const string ConnectedSystemUnresolvedReferenceValuesSql = """
        FROM "ConnectedSystemObjectAttributeValues" av
        JOIN "ConnectedSystemObjects" cso ON cso."Id" = av."ConnectedSystemObjectId"
        WHERE cso."ConnectedSystemId" = {0}
          AND av."UnresolvedReferenceValue" IS NOT NULL
          AND av."ReferenceValueId" IS NULL
        """;

    /// <inheritdoc />
    public async Task<ConnectedSystemUnresolvedReferenceTotals> GetUnresolvedReferenceTotalsAsync(int connectedSystemId)
    {
        return await Repository.Database.Database
            .SqlQueryRaw<ConnectedSystemUnresolvedReferenceTotals>(
                $$"""
                SELECT COUNT(*)::int AS "ReferenceCount", COUNT(DISTINCT av."ConnectedSystemObjectId")::int AS "ObjectCount"
                {{ConnectedSystemUnresolvedReferenceValuesSql}}
                """,
                connectedSystemId)
            .SingleAsync();
    }

    /// <inheritdoc />
    public async Task<List<ConnectedSystemUnresolvedReferenceValueGroup>> GetConnectedSystemUnresolvedReferenceValueGroupsAsync(int connectedSystemId)
    {
        // Grouped in the database, as the per-object grouping is: a Connected System with a hundred thousand values out
        // of scope comes back as the few dozen parents they sit under.
        return await Repository.Database.Database
            .SqlQueryRaw<ConnectedSystemUnresolvedReferenceValueGroup>(
                $$"""
                SELECT {{UnresolvedReferenceParentKeySql}} AS "ParentKey",
                       MIN(av."UnresolvedReferenceValue") AS "SampleValue",
                       COUNT(*)::int AS "Count",
                       COUNT(DISTINCT av."ConnectedSystemObjectId")::int AS "ObjectCount"
                {{ConnectedSystemUnresolvedReferenceValuesSql}}
                GROUP BY 1
                ORDER BY COUNT(*) DESC, MIN(av."UnresolvedReferenceValue")
                """,
                connectedSystemId)
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<int> GetUnresolvedReferenceObjectCountAsync(int connectedSystemId, IReadOnlyCollection<string> parentKeys)
    {
        if (parentKeys.Count == 0)
            return 0;

        return await Repository.Database.Database
            .SqlQueryRaw<int>(
                $$"""
                SELECT COUNT(DISTINCT av."ConnectedSystemObjectId")::int AS "Value"
                {{ConnectedSystemUnresolvedReferenceValuesSql}}
                  AND {{UnresolvedReferenceParentKeySql}} = ANY({1})
                """,
                connectedSystemId,
                parentKeys.ToArray())
            .SingleAsync();
    }

    /// <inheritdoc />
    public async Task<List<string>> GetDistinctUnresolvedReferenceValuesAsync(int connectedSystemId, IReadOnlyCollection<int> attributeIds)
    {
        if (attributeIds.Count == 0)
            return [];

        return await Repository.Database.Database
            .SqlQueryRaw<string>(
                $$"""
                SELECT DISTINCT av."UnresolvedReferenceValue" AS "Value"
                {{ConnectedSystemUnresolvedReferenceValuesSql}}
                  AND av."AttributeId" = ANY({1})
                ORDER BY 1
                """,
                connectedSystemId,
                attributeIds.ToArray())
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<UnresolvedReferenceValueSplit> GetUnresolvedReferenceValueSplitAsync(
        int connectedSystemId,
        IReadOnlyCollection<int> attributeIds,
        IReadOnlyCollection<string> values)
    {
        return await Repository.Database.Database
            .SqlQueryRaw<UnresolvedReferenceValueSplit>(
                $$"""
                SELECT COUNT(*) FILTER (WHERE singled.matches)::int AS "MatchingReferenceCount",
                       COUNT(DISTINCT singled."ConnectedSystemObjectId") FILTER (WHERE singled.matches)::int AS "MatchingObjectCount",
                       COUNT(*) FILTER (WHERE NOT singled.matches)::int AS "OtherReferenceCount",
                       COUNT(DISTINCT singled."ConnectedSystemObjectId") FILTER (WHERE NOT singled.matches)::int AS "OtherObjectCount"
                FROM (
                    SELECT av."ConnectedSystemObjectId",
                           (av."AttributeId" = ANY({1}) AND av."UnresolvedReferenceValue" = ANY({2})) AS matches
                    {{ConnectedSystemUnresolvedReferenceValuesSql}}
                ) singled
                """,
                connectedSystemId,
                attributeIds.ToArray(),
                values.ToArray())
            .SingleAsync();
    }

    /// <summary>
    /// One object's unresolved reference values: imported as a reference and not resolved to an object. A value that
    /// has since resolved keeps its imported text beside the resolved reference, so the resolved reference is what
    /// rules it out.
    /// </summary>
    private IQueryable<ConnectedSystemObjectAttributeValue> UnresolvedReferenceValuesOf(Guid connectedSystemObjectId) =>
        Repository.Database.Set<ConnectedSystemObjectAttributeValue>()
            .Where(av => av.ConnectedSystemObject.Id == connectedSystemObjectId
                         && av.UnresolvedReferenceValue != null
                         && av.ReferenceValueId == null);

    public async Task CreateConnectedSystemObjectAsync(ConnectedSystemObject connectedSystemObject)
    {
        ConnectedSystemObject.EnsureWhollyLoaded([connectedSystemObject], nameof(CreateConnectedSystemObjectAsync));
        // A created object is pending synchronisation (#2092), written with the row in the same INSERT.
        connectedSystemObject.SynchronisationPending = true;
        Repository.Database.ConnectedSystemObjects.Add(connectedSystemObject);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task CreateConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects)
    {
        await CreateConnectedSystemObjectsAsync(connectedSystemObjects, onBatchPersisted: null);
    }

    public async Task CreateConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects, Func<int, Task>? onBatchPersisted)
    {
        ConnectedSystemObject.EnsureWhollyLoaded(connectedSystemObjects, nameof(CreateConnectedSystemObjectsAsync));
        if (connectedSystemObjects.Count == 0)
            return;

        // Pre-generate IDs for all CSOs and their attribute values (bypasses EF ValueGeneratedOnAdd); time-ordered, so
        // the rows land on the growing end of each index keyed on them (#2929).
        foreach (var cso in connectedSystemObjects)
            TimeOrderedIds.AssignMissing(cso);

        // Fixup ReferenceValueId FKs from navigation properties. ResolveReferencesAsync sets
        // ReferenceValue (navigation) but not ReferenceValueId (FK). EF change tracking would
        // normally sync these, but raw SQL bulk insert bypasses change tracking entirely,
        // so we must explicitly copy the ID from the navigation property to the FK column.
        //
        // IMPORTANT: Only set the FK when the referenced CSO is in THIS batch. Cross-batch
        // references (where the referenced CSO is in a later batch) cannot have their FK set
        // here because the referenced CSO row doesn't exist in the database yet — the FK
        // constraint would reject the INSERT. Cross-batch FKs are resolved after all batches
        // complete via FixupCrossBatchReferenceIdsAsync.
        var batchCsoIds = new HashSet<Guid>(connectedSystemObjects.Select(c => c.Id));
        foreach (var cso in connectedSystemObjects)
        {
            foreach (var av in cso.AttributeValues)
            {
                if (av.ReferenceValue != null && av.ReferenceValue.Id != Guid.Empty && !av.ReferenceValueId.HasValue
                    && batchCsoIds.Contains(av.ReferenceValue.Id))
                    av.ReferenceValueId = av.ReferenceValue.Id;
            }
        }

        // Increase command timeout for large bulk inserts. At 100K+ objects with 20 attributes each,
        // individual SQL statements can take 30+ seconds under memory pressure or slower I/O.
        var previousTimeout = Repository.Database.Database.GetCommandTimeout();
        Repository.Database.Database.SetCommandTimeout(PostgresDataRepository.BulkOperationCommandTimeoutSeconds); // 5 minutes

        await using var transaction = await Repository.Database.Database.BeginTransactionAsync();

        // Step 1: INSERT parent CSO rows
        await BulkInsertConnectedSystemObjectsRawAsync(connectedSystemObjects, onBatchPersisted);

        // Step 2: INSERT child attribute value rows
        var allAttributeValues = connectedSystemObjects
            .SelectMany(cso => cso.AttributeValues.Select(av => (CsoId: cso.Id, Value: av)))
            .ToList();

        if (allAttributeValues.Count > 0)
            await BulkInsertCsoAttributeValuesRawAsync(allAttributeValues);

        await transaction.CommitAsync();

        // Restore previous timeout
        Repository.Database.Database.SetCommandTimeout(previousTimeout);
    }

    public async Task UpdateConnectedSystemObjectAsync(ConnectedSystemObject connectedSystemObject)
    {
        ConnectedSystemObject.EnsureWhollyLoaded([connectedSystemObject], nameof(UpdateConnectedSystemObjectAsync));
        // Use UpdateDetachedSafe to avoid graph traversal. DbSet.Update() traverses the entire
        // entity graph, which can discover and re-mark entities that were already deleted by
        // preceding batch operations (e.g., obsolete CSOs deleted by FlushObsoleteCsoOperationsAsync).
        // This causes DbUpdateConcurrencyException ("expected 1 row, affected 0") when
        // SaveChangesAsync tries to UPDATE the deleted row.
        Repository.UpdateDetachedSafe(connectedSystemObject);
        await Repository.Database.SaveChangesAsync();
    }

    /// <inheritdoc />
    public async Task<bool> TryClaimConnectedSystemObjectForJoinAsync(Guid connectedSystemObjectId, Guid metaverseObjectId, DateTime dateJoined, int joinSyncRuleId, string joinSyncRuleName,
        int? joinObjectMatchingRuleId, string? joinMatchValue)
    {
        // A single conditional UPDATE guards the join-before-provision race (#1051): two Metaverse
        // Objects can both pass the point-in-time eligibility check in export matching before either
        // writes, so the claim itself must re-check MetaverseObjectId IS NULL at write time. Raw SQL
        // bypasses the change tracker; the caller owns fixing up any tracked instance on success.
        var affectedRows = await Repository.Database.Database.ExecuteSqlRawAsync(
            @"UPDATE ""ConnectedSystemObjects""
              SET ""MetaverseObjectId"" = {0}, ""JoinType"" = {1}, ""DateJoined"" = {2}, ""Status"" = {3},
                  ""JoinMethod"" = {7}, ""JoinSyncRuleId"" = {5}, ""JoinSyncRuleName"" = {6},
                  ""JoinObjectMatchingRuleId"" = {8}, ""JoinMatchValue"" = {9}
              WHERE ""Id"" = {4} AND ""MetaverseObjectId"" IS NULL",
            metaverseObjectId, (int)ConnectedSystemObjectJoinType.Joined, dateJoined, (int)ConnectedSystemObjectStatus.Normal, connectedSystemObjectId,
            joinSyncRuleId, joinSyncRuleName, (int)ConnectedSystemObjectJoinMethod.ExportMatching,
            BulkSqlHelpers.NullableParam(joinObjectMatchingRuleId, NpgsqlTypes.NpgsqlDbType.Integer),
            BulkSqlHelpers.NullableParam(joinMatchValue, NpgsqlTypes.NpgsqlDbType.Text));

        return affectedRows == 1;
    }

    public async Task UpdateConnectedSystemObjectsAsync(
        List<ConnectedSystemObject> connectedSystemObjects,
        List<(Guid CsoId, ConnectedSystemObjectAttributeValue Value)>? pendingAdditions = null,
        List<Guid>? pendingRemovalIds = null)
    {
        // No EnsureWhollyLoaded (#2816, #2817): this writes the objects' own rows and the values and removals it is handed by id,
        // never the value sets the objects were loaded with, so an object loaded in part (a Delta Import's group) is saved here.
        if (connectedSystemObjects.Count == 0)
            return;

        // #2092: the row update sets the synchronisation-pending mark, and the attribute value changes below are what it
        // announces. They commit together: were the mark visible before the values, a synchronisation could load the
        // object, process its old values and clear the mark, and the attribute value writes, which do not touch the
        // object's row (so do not move its xmin), would leave the change unmarked and never processed. A caller that
        // already holds a transaction commits them together anyway.
        var relational = Repository.Database.Database.IsRelational();
        await using var transaction = relational && Repository.Database.Database.CurrentTransaction == null
            ? await Repository.Database.Database.BeginTransactionAsync()
            : null;

        // Use raw SQL for parent CSO row updates (bypasses change tracker entirely).
        await BulkUpdateConnectedSystemObjectsRawAsync(connectedSystemObjects);

        // Handle attribute value additions and removals using pre-captured pending changes.
        // The caller snapshots these before LinkUpdateChangeRecords clears the CSO's pending lists.
        Log.Information("UpdateConnectedSystemObjectsAsync: {CsoCount} CSOs, {Additions} pending additions, {Removals} pending removals",
            connectedSystemObjects.Count, pendingAdditions?.Count ?? 0, pendingRemovalIds?.Count ?? 0);

        if (pendingRemovalIds is { Count: > 0 })
        {
            if (Repository.Database.Database.IsRelational())
            {
                await Repository.Database.ConnectedSystemObjectAttributeValues
                    .Where(av => pendingRemovalIds.Contains(av.Id))
                    .ExecuteDeleteAsync();
            }
            else
            {
                var entities = await Repository.Database.ConnectedSystemObjectAttributeValues
                    .Where(av => pendingRemovalIds.Contains(av.Id))
                    .ToListAsync();
                Repository.Database.ConnectedSystemObjectAttributeValues.RemoveRange(entities);
                await Repository.Database.SaveChangesAsync();
            }
        }

        if (pendingAdditions is { Count: > 0 })
        {
            if (Repository.Database.Database.IsRelational())
            {
                await BulkInsertCsoAttributeValuesRawAsync(pendingAdditions);
            }
            else
            {
                foreach (var (csoId, av) in pendingAdditions)
                {
                    Repository.Database.ConnectedSystemObjectAttributeValues.Add(av);
                    Repository.Database.Entry(av).Property("ConnectedSystemObjectId").CurrentValue = csoId;
                }
                await Repository.Database.SaveChangesAsync();
            }
        }

        if (transaction != null)
            await transaction.CommitAsync();

        foreach (var cso in connectedSystemObjects)
            cso.SynchronisationPending = true;
        var updatedIds = connectedSystemObjects.Select(cso => cso.Id).ToHashSet();
        ConnectedSystemObjectMarkFixUp.Apply(Repository.Database, cso => updatedIds.Contains(cso.Id), cso => cso.SynchronisationPending, value: true);
    }

    /// <inheritdoc />
    public async Task<int> UpdateConnectedSystemObjectJoinStatesAsync(List<ConnectedSystemObject> connectedSystemObjects,
        IReadOnlyDictionary<Guid, uint>? synchronisationPendingSeenRowVersions = null)
    {
        if (connectedSystemObjects.Count == 0)
            return 0;

        return await BulkUpdateConnectedSystemObjectJoinStatesRawAsync(connectedSystemObjects, synchronisationPendingSeenRowVersions);
    }

    /// <summary>
    /// Updates a Connected System Object and explicitly adds new attribute values to the DbContext.
    /// This is needed when adding attribute values to a CSO that was loaded without any (e.g., PendingProvisioning).
    /// EF Core's change tracking may not automatically detect new items added to a loaded empty collection.
    /// </summary>
    public async Task UpdateConnectedSystemObjectWithNewAttributeValuesAsync(ConnectedSystemObject connectedSystemObject, List<ConnectedSystemObjectAttributeValue> newAttributeValues)
    {
        // Saves the object itself through EF, unlike the batch overload below, which only inserts the values it is given.
        ConnectedSystemObject.EnsureWhollyLoaded([connectedSystemObject], nameof(UpdateConnectedSystemObjectWithNewAttributeValuesAsync));
        // Explicitly mark new attribute values as Added so they are persisted.
        // Use Entry().State instead of DbSet.Add() to avoid graph traversal that causes
        // identity conflicts after ClearChangeTracker().
        foreach (var attrValue in newAttributeValues)
        {
            Log.Verbose("UpdateConnectedSystemObjectWithNewAttributeValuesAsync: Adding new attribute value for CSO {CsoId}, AttributeId={AttrId}, GuidValue={GuidValue}, StringValue='{StringValue}'",
                connectedSystemObject.Id, attrValue.AttributeId, attrValue.GuidValue, attrValue.StringValue);
            var avEntry = Repository.Database.Entry(attrValue);
            if (avEntry.State == EntityState.Detached)
                avEntry.State = EntityState.Added;
        }

        // SPEC-1082 D9: this writes attribute values outside the Full Import stamp path (D6/D7),
        // e.g. backfilling a secondary external ID during PendingProvisioning confirmation. Null the
        // stored hash/fingerprint in the SAME SaveChanges so a subsequent Full Import never trusts a
        // hash describing content that has since changed.
        connectedSystemObject.ImportStateHash = null;
        connectedSystemObject.ImportStateFingerprint = null;

        // Use Entry().State instead of DbSet.Update() to avoid graph traversal.
        Repository.UpdateDetachedSafe(connectedSystemObject);  // Already has NullReferenceException fallback
        await Repository.Database.SaveChangesAsync();

        Log.Verbose("UpdateConnectedSystemObjectWithNewAttributeValuesAsync: Saved {Count} new attribute values for CSO {CsoId}",
            newAttributeValues.Count, connectedSystemObject.Id);
    }

    /// <summary>
    /// Batch records the attribute values a successful export gave Connected System Objects: inserts the new values and
    /// deletes the stored rows they supersede, in one transaction (the caller's, when it holds one, otherwise this
    /// method's own), so an object is never left holding both its old and new name, or neither.
    /// </summary>
    /// <remarks>
    /// A superseded row is replaced rather than updated in place, as an import and optimistic export apply replace a
    /// changed value, so the insert writer and its column list are the only ones writing these rows. Tracked instances
    /// of the superseded rows are detached once the statements have run (the raw-SQL rule in <c>src/CLAUDE.md</c>): the
    /// worker's long-lived context would otherwise update a row that no longer exists at its next save.
    /// </remarks>
    public async Task UpdateConnectedSystemObjectsWithNewAttributeValuesAsync(List<(ConnectedSystemObject cso, List<ConnectedSystemObjectAttributeValue> newAttributeValues)> updates,
        IReadOnlyCollection<Guid>? supersededValueIds = null)
    {
        if (updates.Count == 0)
            return;

        // Pre-generate IDs for all new attribute values (bypasses EF ValueGeneratedOnAdd).
        // Without this, raw SQL inserts Guid.Empty for all rows, causing PK violations.
        // Mirrors the pattern in CreateConnectedSystemObjectsAsync.
        foreach (var (_, newAttributeValues) in updates)
        {
            foreach (var av in newAttributeValues)
            {
                if (av.Id == Guid.Empty)
                    av.Id = TimeOrderedIds.New();

                // Fixup ReferenceValueId FK from navigation property (same reason as
                // CreateConnectedSystemObjectsAsync — raw SQL bypasses EF change tracking).
                if (av.ReferenceValue != null && av.ReferenceValue.Id != Guid.Empty && !av.ReferenceValueId.HasValue)
                    av.ReferenceValueId = av.ReferenceValue.Id;
            }
        }

        var allNewValues = updates
            .SelectMany(u => u.newAttributeValues.Select(av => (u.cso.Id, av)))
            .ToList();
        var supersededIds = supersededValueIds is { Count: > 0 } ? supersededValueIds.ToArray() : [];
        if (allNewValues.Count == 0 && supersededIds.Length == 0)
            return;

        await using (var ownTransaction = Repository.Database.Database.CurrentTransaction == null
            ? await Repository.Database.Database.BeginTransactionAsync()
            : null)
        {
            if (supersededIds.Length > 0)
            {
                await Repository.Database.ConnectedSystemObjectAttributeValues
                    .Where(av => supersededIds.Contains(av.Id))
                    .ExecuteDeleteAsync();
            }

            // Insert new attribute values via raw SQL (works with untracked entities from AsNoTracking)
            if (allNewValues.Count > 0)
            {
                await BulkInsertCsoAttributeValuesRawAsync(allNewValues);

                // SPEC-1082 D9: same rationale as the singular overload above - this writes attribute
                // values outside the Full Import stamp path, so null the stored hash/fingerprint for
                // every affected CSO, set-based, in the same operation. Only rows with a stamp to clear (#2895): import stamping
                // is the only writer that sets either column, so a provisioned object, whose external ID this records, has
                // none, and rewriting its row would leave a dead row version for nothing.
                var affectedCsoIds = updates.Where(u => u.newAttributeValues.Count > 0).Select(u => u.cso.Id).Distinct().ToArray();
                if (affectedCsoIds.Length > 0)
                {
                    await Repository.Database.Database.ExecuteSqlRawAsync(
                        @"UPDATE ""ConnectedSystemObjects"" SET ""ImportStateHash"" = NULL, ""ImportStateFingerprint"" = NULL
                          WHERE ""Id"" = ANY({0}) AND (""ImportStateHash"" IS NOT NULL OR ""ImportStateFingerprint"" IS NOT NULL)",
                        affectedCsoIds);
                }
            }

            if (ownTransaction != null)
                await ownTransaction.CommitAsync();
        }

        // Only now that the deletes are written (committed, or in the caller's transaction): a failure above leaves the
        // rows, and so their tracked instances, as they were.
        if (supersededIds.Length > 0)
            DetachTrackedAttributeValues(supersededIds.ToHashSet());

        Log.Verbose("UpdateConnectedSystemObjectsWithNewAttributeValuesAsync: Inserted {AttrCount} new attribute values, replacing {SupersededCount}, " +
            "for {CsoCount} CSOs via raw SQL", allNewValues.Count, supersededIds.Length, updates.Count);
    }

    /// <summary>
    /// Detaches the tracked instances of the given Connected System Object attribute values, in one pass over the change
    /// tracker with change detection suspended ("Tracker surgery must not trigger DetectChanges" in <c>src/CLAUDE.md</c>),
    /// as <c>DetachTrackedEntities</c> in SyncRepository.CsOperations.cs does.
    /// </summary>
    private void DetachTrackedAttributeValues(IReadOnlySet<Guid> attributeValueIds)
    {
        var db = Repository.Database;
        var autoDetectChanges = db.ChangeTracker.AutoDetectChangesEnabled;
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            foreach (var entry in db.ChangeTracker.Entries<ConnectedSystemObjectAttributeValue>()
                         .Where(e => attributeValueIds.Contains(e.Entity.Id))
                         .ToList())
            {
                entry.State = EntityState.Detached;
            }
        }
        finally
        {
            db.ChangeTracker.AutoDetectChangesEnabled = autoDetectChanges;
        }
    }

    /// <summary>
    /// Builds the base CSO query for deletion detection, filtering by Connected System, object type,
    /// and optionally by partition. Excludes PendingProvisioning CSOs as they don't have external IDs
    /// yet and would be incorrectly marked as obsolete.
    /// </summary>
    private IQueryable<ConnectedSystemObject> BuildDeletionDetectionQuery(int connectedSystemId, int objectTypeId, int? partitionId)
    {
        var query = Repository.Database.ConnectedSystemObjects.Where(cso =>
            cso.ConnectedSystemId == connectedSystemId &&
            cso.Type.Id == objectTypeId &&
            cso.Status != ConnectedSystemObjectStatus.PendingProvisioning);
        if (partitionId != null)
            query = query.Where(cso => cso.PartitionId == partitionId);
        return query;
    }

    public async Task<List<string>> GetAllExternalIdAttributeValuesOfTypeStringAsync(int connectedSystemId, int connectedSystemObjectTypeId, int? partitionId = null)
    {
        return (await BuildDeletionDetectionQuery(connectedSystemId, connectedSystemObjectTypeId, partitionId)
            .SelectMany(q =>
                q.AttributeValues.Where(av =>
                        av.Attribute.Type == AttributeDataType.Text &&
                        av.Attribute.IsExternalId &&
                        av.StringValue != null)
                    .Select(av => av.StringValue)).ToListAsync())!;
    }

    public async Task<List<int>> GetAllExternalIdAttributeValuesOfTypeIntAsync(int connectedSystemId, int connectedSystemObjectTypeId, int? partitionId = null)
    {
        return await BuildDeletionDetectionQuery(connectedSystemId, connectedSystemObjectTypeId, partitionId)
            .SelectMany(q =>
                q.AttributeValues.Where(av =>
                        av.Attribute.Type == AttributeDataType.Number &&
                        av.Attribute.IsExternalId &&
                        av.IntValue.HasValue)
                    .Select(av => av.IntValue!.Value)).ToListAsync();
    }

    public async Task<List<long>> GetAllExternalIdAttributeValuesOfTypeLongAsync(int connectedSystemId, int connectedSystemObjectTypeId, int? partitionId = null)
    {
        return await BuildDeletionDetectionQuery(connectedSystemId, connectedSystemObjectTypeId, partitionId)
            .SelectMany(q =>
                q.AttributeValues.Where(av =>
                        av.Attribute.Type == AttributeDataType.LongNumber &&
                        av.Attribute.IsExternalId &&
                        av.LongValue.HasValue)
                    .Select(av => av.LongValue!.Value)).ToListAsync();
    }

    /// <inheritdoc />
    public async Task<List<decimal>> GetAllExternalIdAttributeValuesOfTypeDecimalAsync(int connectedSystemId, int connectedSystemObjectTypeId, int? partitionId = null)
    {
        return await BuildDeletionDetectionQuery(connectedSystemId, connectedSystemObjectTypeId, partitionId)
            .SelectMany(q =>
                q.AttributeValues.Where(av =>
                        av.Attribute.Type == AttributeDataType.Decimal &&
                        av.Attribute.IsExternalId &&
                        av.DecimalValue.HasValue)
                    .Select(av => av.DecimalValue!.Value)).ToListAsync();
    }

    public async Task<List<Guid>> GetAllExternalIdAttributeValuesOfTypeGuidAsync(int connectedSystemId, int connectedSystemObjectTypeId, int? partitionId = null)
    {
        return await BuildDeletionDetectionQuery(connectedSystemId, connectedSystemObjectTypeId, partitionId)
            .SelectMany(q =>
                q.AttributeValues.Where(av =>
                        av.Attribute.Type == AttributeDataType.Guid &&
                        av.Attribute.IsExternalId &&
                        av.GuidValue.HasValue)
                    .Select(av => av.GuidValue!.Value)).ToListAsync();
    }

    /// <summary>
    /// Returns every Pending Export for the given Connected System Object Type (and optionally
    /// partition) that is a Create, Status Exported or ExportNotConfirmed (an earlier complete read already found it unlisted, #3247), targeting a Connected System Object still Status
    /// PendingProvisioning. Deliberately the inverse scope of <see cref="BuildDeletionDetectionQuery"/>
    /// (which excludes PendingProvisioning outright, since those CSOs have no External ID yet to
    /// compare): a Full Import cannot prove absence for an object deletion detection never looks at, so
    /// this is a second, narrow query used only to find exported Creates a Full Import never confirmed.
    /// Loads what the caller needs to both compare the External Id (<c>ConnectedSystemObject.Type</c>
    /// and <c>AttributeValues</c>) and mutate the retry statuses (<c>AttributeValueChanges</c>).
    /// <para>
    /// The full graph is expensive at scale (measured 25 seconds for 100,000 already-confirmed
    /// candidates), so the caller narrows to <paramref name="pendingExportIds"/> once the lean
    /// <see cref="GetExportedCreatePendingExportRetryCandidateSummariesAsync"/> projection has decided
    /// which candidates are genuinely unseen, rather than loading every candidate's full graph.
    /// </para>
    /// </summary>
    public async Task<List<PendingExport>> GetExportedCreatePendingExportsForPendingProvisioningCsosAsync(
        int connectedSystemId, int objectTypeId, int? partitionId = null, IReadOnlyCollection<Guid>? pendingExportIds = null)
    {
        var query = Repository.Database.PendingExports
            .AsNoTracking()
            .AsSplitQuery()
            .Include(pe => pe.AttributeValueChanges)
                .ThenInclude(avc => avc.Attribute)
            .Include(pe => pe.ConnectedSystemObject)
                .ThenInclude(cso => cso!.AttributeValues)
                    .ThenInclude(av => av.Attribute)
            .Include(pe => pe.ConnectedSystemObject)
                .ThenInclude(cso => cso!.Type)
            .Where(pe =>
                pe.ConnectedSystemId == connectedSystemId &&
                pe.ChangeType == PendingExportChangeType.Create &&
                (pe.Status == PendingExportStatus.Exported || pe.Status == PendingExportStatus.ExportNotConfirmed) &&
                pe.ConnectedSystemObject != null &&
                pe.ConnectedSystemObject.Status == ConnectedSystemObjectStatus.PendingProvisioning &&
                pe.ConnectedSystemObject.Type.Id == objectTypeId);

        if (partitionId != null)
            query = query.Where(pe => pe.ConnectedSystemObject!.PartitionId == partitionId);

        if (pendingExportIds != null)
            query = query.Where(pe => pendingExportIds.Contains(pe.Id));

        return await query.ToListAsync();
    }

    /// <summary>
    /// Lean, Summary-tier equivalent of <see cref="GetExportedCreatePendingExportsForPendingProvisioningCsosAsync"/>:
    /// identical eligibility, but projects only the Pending Export id, the Connected System Object id,
    /// and the Connected System Object's primary External Id value as typed nullable columns, without
    /// materialising the Pending Export / attribute-change / Connected System Object / attribute-value
    /// graph the full query loads. The unseen exported-Create retry step of an import that read every object
    /// (<c>SyncImportTaskProcessor.RetryUnconfirmedExportedCreatesAsync</c>) uses this to decide "was
    /// this candidate seen this run?" for every candidate, then loads the full graph only for the
    /// (usually far smaller, often empty) subset genuinely unseen.
    /// <para>
    /// The LEFT JOIN to <c>ConnectedSystemObjectAttributeValues</c> mirrors exactly how
    /// <see cref="ConnectedSystemObject.ExternalIdAttributeValue"/> picks the value: the attribute value
    /// row whose AttributeId matches the Connected System Object's own ExternalIdAttributeId. It is a
    /// LEFT JOIN, not an INNER JOIN, because a Pending Provisioning object legitimately has no such row
    /// yet if the export that created it has not (re-)confirmed an External Id value; every typed column
    /// is null in that case rather than the candidate being dropped. As with the computed property, this
    /// assumes the External Id attribute is single-valued (JIM's own invariant for an External Id
    /// attribute), so at most one attribute value row is expected to match per Connected System Object.
    /// </para>
    /// </summary>
    /// <remarks>
    /// Raw Npgsql per the Worker Hot Path rule in <c>src/CLAUDE.md</c>: a read-side SELECT projection into
    /// a Summary-tier DTO, exempt from the raw-SQL BulkColumns rule.
    /// </remarks>
    public async Task<List<PendingExportRetryCandidateSummary>> GetExportedCreatePendingExportRetryCandidateSummariesAsync(
        int connectedSystemId, int objectTypeId, int? partitionId = null)
    {
        var partitionFilter = partitionId.HasValue ? """AND cso."PartitionId" = @partitionId""" : string.Empty;
        var sql = $"""
            SELECT pe."Id", cso."Id", av."StringValue", av."IntValue", av."LongValue", av."DecimalValue", av."GuidValue"
            FROM "PendingExports" pe
            JOIN "ConnectedSystemObjects" cso ON cso."Id" = pe."ConnectedSystemObjectId"
            LEFT JOIN "ConnectedSystemObjectAttributeValues" av
                ON av."ConnectedSystemObjectId" = cso."Id" AND av."AttributeId" = cso."ExternalIdAttributeId"
            WHERE pe."ConnectedSystemId" = @connectedSystemId
              AND pe."ChangeType" = @createChangeType
              AND pe."Status" IN (@exportedStatus, @exportNotConfirmedStatus)
              AND cso."TypeId" = @objectTypeId
              AND cso."Status" = @pendingProvisioningStatus
              {partitionFilter}
            """;

        var npgsqlConn = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(npgsqlConn);
        var npgsqlTx = (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction();

        await using var command = new NpgsqlCommand(sql, npgsqlConn, npgsqlTx);
        command.Parameters.Add(new NpgsqlParameter("connectedSystemId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = connectedSystemId });
        command.Parameters.Add(new NpgsqlParameter("createChangeType", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (int)PendingExportChangeType.Create });
        command.Parameters.Add(new NpgsqlParameter("exportedStatus", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (int)PendingExportStatus.Exported });
        command.Parameters.Add(new NpgsqlParameter("exportNotConfirmedStatus", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (int)PendingExportStatus.ExportNotConfirmed });
        command.Parameters.Add(new NpgsqlParameter("objectTypeId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = objectTypeId });
        command.Parameters.Add(new NpgsqlParameter("pendingProvisioningStatus", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (int)ConnectedSystemObjectStatus.PendingProvisioning });
        if (partitionId.HasValue)
            command.Parameters.Add(new NpgsqlParameter("partitionId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = partitionId.Value });

        var results = new List<PendingExportRetryCandidateSummary>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            results.Add(new PendingExportRetryCandidateSummary
            {
                PendingExportId = reader.GetGuid(0),
                ConnectedSystemObjectId = reader.GetGuid(1),
                ExternalIdStringValue = reader.IsDBNull(2) ? null : reader.GetString(2),
                ExternalIdIntValue = reader.IsDBNull(3) ? null : reader.GetInt32(3),
                ExternalIdLongValue = reader.IsDBNull(4) ? null : reader.GetInt64(4),
                ExternalIdDecimalValue = reader.IsDBNull(5) ? null : reader.GetDecimal(5),
                ExternalIdGuidValue = reader.IsDBNull(6) ? null : reader.GetGuid(6)
            });
        }

        return results;
    }
    #endregion

    #region Connected System Object Types
    /// <summary>
    /// Retrieves all the Connected System Object Types for a given Connected System.
    /// Includes Attributes and classification Tags.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System to return the types for.</param>
    public async Task<List<ConnectedSystemObjectType>> GetObjectTypesAsync(int connectedSystemId)
    {
        return await Repository.Database.ConnectedSystemObjectTypes
            .AsSplitQuery()
            .Include(q => q.Attributes)
            .Include(q => q.Tags)
            .Include(q => q.Extensions)
            .Include(q => q.ObjectMatchingRules).ThenInclude(omr => omr.MetaverseObjectType)
            .Include(q => q.ObjectMatchingRules).ThenInclude(omr => omr.Sources).ThenInclude(s => s.ConnectedSystemAttribute)
            .Include(q => q.ObjectMatchingRules).ThenInclude(omr => omr.TargetMetaverseAttribute)
            .Where(x => x.ConnectedSystemId == connectedSystemId).OrderBy(x => x.Name)
            .ToListAsync();
    }

    #region Object Type extensions (auxiliary classes)

    public async Task<List<ConnectedSystemObjectTypeExtension>> GetObjectTypeExtensionsAsync(int connectedSystemId)
    {
        return await Repository.Database.ConnectedSystemObjectTypeExtensions
            .Include(extension => extension.BaseObjectType)
            .Include(extension => extension.ExtensionObjectType)
            .Where(extension => extension.BaseObjectType.ConnectedSystemId == connectedSystemId)
            .OrderBy(extension => extension.BaseObjectType.Name)
            .ThenBy(extension => extension.ExtensionObjectType.Name)
            .ToListAsync();
    }

    public async Task<bool> AddObjectTypeExtensionAsync(int baseObjectTypeId, int extensionObjectTypeId)
    {
        if (baseObjectTypeId == extensionObjectTypeId)
            throw new ArgumentException("An Object Type cannot extend itself.", nameof(extensionObjectTypeId));

        var baseObjectType = await Repository.Database.ConnectedSystemObjectTypes.AsNoTracking()
            .SingleOrDefaultAsync(objectType => objectType.Id == baseObjectTypeId)
            ?? throw new ArgumentException($"Object Type {baseObjectTypeId} does not exist.", nameof(baseObjectTypeId));

        var extensionObjectType = await Repository.Database.ConnectedSystemObjectTypes.AsNoTracking()
            .SingleOrDefaultAsync(objectType => objectType.Id == extensionObjectTypeId)
            ?? throw new ArgumentException($"Object Type {extensionObjectTypeId} does not exist.", nameof(extensionObjectTypeId));

        // Both ends must belong to the same Connected System. A pairing across two systems would merge one
        // directory's schema into another's, which is meaningless and would corrupt the merged type.
        if (baseObjectType.ConnectedSystemId != extensionObjectType.ConnectedSystemId)
            throw new ArgumentException(
                $"Object Type {extensionObjectTypeId} belongs to Connected System {extensionObjectType.ConnectedSystemId}, not {baseObjectType.ConnectedSystemId}.",
                nameof(extensionObjectTypeId));

        if (await Repository.Database.ConnectedSystemObjectTypeExtensions.AnyAsync(extension =>
                extension.BaseObjectTypeId == baseObjectTypeId && extension.ExtensionObjectTypeId == extensionObjectTypeId))
            return false;

        // Scalar FKs are set rather than the navigations, so Add does not traverse into the (detached, already
        // persisted) Object Types and try to insert them. See the DbSet.Add graph-traversal rules in src/CLAUDE.md.
        Repository.Database.ConnectedSystemObjectTypeExtensions.Add(new ConnectedSystemObjectTypeExtension
        {
            BaseObjectTypeId = baseObjectTypeId,
            ExtensionObjectTypeId = extensionObjectTypeId
        });
        await Repository.Database.SaveChangesAsync();
        return true;
    }

    public async Task<bool> RemoveObjectTypeExtensionAsync(int baseObjectTypeId, int extensionObjectTypeId)
    {
        var extension = await Repository.Database.ConnectedSystemObjectTypeExtensions.AsTracking()
            .SingleOrDefaultAsync(e => e.BaseObjectTypeId == baseObjectTypeId && e.ExtensionObjectTypeId == extensionObjectTypeId);

        if (extension == null)
            return false;

        Repository.Database.ConnectedSystemObjectTypeExtensions.Remove(extension);
        await Repository.Database.SaveChangesAsync();
        return true;
    }

    public async Task SetStructuralCarrierObjectTypeAsync(int objectTypeId, int? carrierObjectTypeId)
    {
        if (objectTypeId == carrierObjectTypeId)
            throw new ArgumentException("An Object Type cannot be its own structural carrier.", nameof(carrierObjectTypeId));

        // AsTracking is explicit: JIM.Web and JIM.Scheduler run the context NoTracking, so a query result here
        // would be detached and SaveChangesAsync would write nothing while reporting success.
        var objectType = await Repository.Database.ConnectedSystemObjectTypes.AsTracking()
            .SingleOrDefaultAsync(type => type.Id == objectTypeId)
            ?? throw new ArgumentException($"Object Type {objectTypeId} does not exist.", nameof(objectTypeId));

        if (carrierObjectTypeId.HasValue)
        {
            var carrierId = carrierObjectTypeId.Value;
            var carrier = await Repository.Database.ConnectedSystemObjectTypes.AsNoTracking()
                .SingleOrDefaultAsync(type => type.Id == carrierId)
                ?? throw new ArgumentException($"Object Type {carrierId} does not exist.", nameof(carrierObjectTypeId));

            if (carrier.ConnectedSystemId != objectType.ConnectedSystemId)
                throw new ArgumentException(
                    $"Object Type {carrierId} belongs to Connected System {carrier.ConnectedSystemId}, not {objectType.ConnectedSystemId}.",
                    nameof(carrierObjectTypeId));
        }

        Repository.Database.RequireTracked(objectType, nameof(SetStructuralCarrierObjectTypeAsync),
            "This method loads the Object Type with AsTracking itself; if this fires, that query has lost its AsTracking.");

        objectType.StructuralCarrierObjectTypeId = carrierObjectTypeId;
        await Repository.Database.SaveChangesAsync();
    }

    #endregion

    #region Auxiliary class discovery

    public async Task<AuxiliaryClassDiscoveryRun> CreateAuxiliaryClassDiscoveryRunAsync(AuxiliaryClassDiscoveryRun run)
    {
        Repository.Database.AuxiliaryClassDiscoveryRuns.Add(run);
        await Repository.Database.SaveChangesAsync();
        return run;
    }

    public async Task<AuxiliaryClassDiscoveryRun?> GetLatestAuxiliaryClassDiscoveryRunAsync(int connectedSystemId)
    {
        return await Repository.Database.AuxiliaryClassDiscoveryRuns
            .Include(run => run.Results).ThenInclude(result => result.StructuralObjectType)
            .Where(run => run.ConnectedSystemId == connectedSystemId)
            .OrderByDescending(run => run.Started)
            .ThenByDescending(run => run.Id)
            .FirstOrDefaultAsync();
    }

    public async Task<AuxiliaryClassDiscoveryRun?> GetInProgressAuxiliaryClassDiscoveryRunAsync(int connectedSystemId)
    {
        return await Repository.Database.AuxiliaryClassDiscoveryRuns
            .Include(run => run.Results).ThenInclude(result => result.StructuralObjectType)
            .SingleOrDefaultAsync(run =>
                run.ConnectedSystemId == connectedSystemId &&
                run.Status == AuxiliaryClassDiscoveryStatus.InProgress);
    }

    public async Task UpdateAuxiliaryClassDiscoveryRunAsync(AuxiliaryClassDiscoveryRun run)
    {
        Repository.Database.RequireTracked(run, nameof(UpdateAuxiliaryClassDiscoveryRunAsync),
            "Load the run via GetInProgressAuxiliaryClassDiscoveryRunAsync on the same JimApplication instance used to save it.");

        await Repository.Database.SaveChangesAsync();
    }

    #endregion

    /// <summary>
    /// The names of a Connected System's Object Types, keyed by id: a Summary-tier projection for
    /// resolving a Reference attribute's declared target name (#1285) without loading the
    /// ReferencedObjectType navigation. That navigation is deliberately never eager-loaded here: under
    /// the web host's no-tracking queries a self-referencing Object Type materialises twice, and the
    /// update path's graph attach then fails on the duplicate key.
    /// </summary>
    public async Task<Dictionary<int, string>> GetObjectTypeNamesAsync(int connectedSystemId)
    {
        return await Repository.Database.ConnectedSystemObjectTypes
            .Where(ot => ot.ConnectedSystemId == connectedSystemId)
            .Select(ot => new { ot.Id, ot.Name })
            .ToDictionaryAsync(ot => ot.Id, ot => ot.Name);
    }

    /// <summary>
    /// Determines if a Connected System Object Type attribute is being referenced by any Synchronisation Rule Attribute Flow, or any attribute values.
    /// This is to enable checks to see if things like attribute types can be edited.
    /// </summary>
    public async Task<bool> IsObjectTypeAttributeBeingReferencedAsync(ConnectedSystemObjectTypeAttribute connectedSystemObjectTypeAttribute)
    {
        if (connectedSystemObjectTypeAttribute.Id == 0)
            return false;

        // check for Synchronisation Rule references (Attribute Flow or object matching)
        if (await Repository.Database.SyncRuleMappingSources.AnyAsync(q =>
                q.ConnectedSystemAttribute != null &&
                q.ConnectedSystemAttribute.Id == connectedSystemObjectTypeAttribute.Id))
            return true;
        
        // check for attribute values
        if (await Repository.Database.ConnectedSystemObjectAttributeValues.AnyAsync(q =>
                q.Attribute.Id == connectedSystemObjectTypeAttribute.Id))
            return true;

        return false;
    }
    #endregion

    #region Connected System Partitions
    public async Task CreateConnectedSystemPartitionAsync(ConnectedSystemPartition connectedSystemPartition)
    {
        Repository.Database.ConnectedSystemPartitions.Add(connectedSystemPartition);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task<IList<ConnectedSystemPartition>> GetConnectedSystemPartitionsAsync(ConnectedSystem connectedSystem)
    {
        var partitions = await Repository.Database.ConnectedSystemPartitions
            .Where(q => q.ConnectedSystem.Id == connectedSystem.Id)
            .ToListAsync();

        await AttachFullContainerTreesAsync(partitions, withChangeTracking: false);
        return partitions;
    }

    public async Task<ConnectedSystemPartition?> GetConnectedSystemPartitionAsync(int id, bool withChangeTracking = false)
    {
        IQueryable<ConnectedSystemPartition> query = Repository.Database.ConnectedSystemPartitions
            .Include(csp => csp.ConnectedSystem)
            .Where(csp => csp.Id == id);

        if (withChangeTracking)
            query = query.AsTracking();

        var partition = await query.FirstOrDefaultAsync();
        if (partition == null)
            return null;

        await AttachFullContainerTreesAsync(new[] { partition }, withChangeTracking);
        return partition;
    }

    /// <summary>
    /// Loads every container reachable from the supplied partitions and attaches the stitched hierarchy
    /// to each partition's <see cref="ConnectedSystemPartition.Containers"/> collection. Walks the tree in
    /// layers (roots first, then descendants by <see cref="ConnectedSystemContainer.ParentContainerId"/>)
    /// so nested containers (whose <see cref="ConnectedSystemContainer.PartitionId"/> is null by schema
    /// design) are loaded too. See issue #586.
    /// </summary>
    private async Task AttachFullContainerTreesAsync(
        IReadOnlyCollection<ConnectedSystemPartition> partitions,
        bool withChangeTracking)
    {
        if (partitions.Count == 0)
            return;

        var partitionsById = partitions.ToDictionary(p => p.Id);
        var partitionIds = partitionsById.Keys.ToList();

        IQueryable<ConnectedSystemContainer> rootQuery = Repository.Database.ConnectedSystemContainers
            .Where(c => c.PartitionId != null && partitionIds.Contains(c.PartitionId.Value));
        if (withChangeTracking)
            rootQuery = rootQuery.AsTracking();

        var rootContainers = await rootQuery.ToListAsync();

        var allContainers = new List<ConnectedSystemContainer>(rootContainers);
        var layerIds = rootContainers.Select(c => c.Id).ToList();

        while (layerIds.Count > 0)
        {
            var layer = layerIds;
            IQueryable<ConnectedSystemContainer> descendantsQuery = Repository.Database.ConnectedSystemContainers
                .Where(c => c.ParentContainerId != null && layer.Contains(c.ParentContainerId.Value));
            if (withChangeTracking)
                descendantsQuery = descendantsQuery.AsTracking();

            var descendants = await descendantsQuery.ToListAsync();
            if (descendants.Count == 0)
                break;

            allContainers.AddRange(descendants);
            layerIds = descendants.Select(c => c.Id).ToList();
        }

        var parentIdByChildId = allContainers.ToDictionary(c => c.Id, c => c.ParentContainerId);
        var roots = BuildContainerTree(allContainers, parentIdByChildId);

        var rootPartitionPairs = roots
            .Where(r => r.PartitionId != null)
            .Select(r => (Root: r, Partition: partitionsById.TryGetValue(r.PartitionId!.Value, out var p) ? p : null))
            .Where(pair => pair.Partition != null);

        foreach (var (root, partition) in rootPartitionPairs)
        {
            partition!.Containers ??= new HashSet<ConnectedSystemContainer>();
            partition.Containers.Add(root);
        }
    }

    public async Task UpdateConnectedSystemPartitionAsync(ConnectedSystemPartition partition)
    {
        Repository.Database.ConnectedSystemPartitions.Update(partition);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task DeleteConnectedSystemPartitionAsync(ConnectedSystemPartition connectedSystemPartition)
    {
        Repository.Database.ConnectedSystemPartitions.Remove(connectedSystemPartition);
        await Repository.Database.SaveChangesAsync();
    }
    #endregion

    #region Connected System Containers
    /// <summary>
    /// Used to create a top-level container (optionally with children), when the connector does not implement Partitions.
    /// If the connector implements Partitions, then use CreateConnectedSystemPartitionAsync and add the container to that.
    /// </summary>
    public async Task CreateConnectedSystemContainerAsync(ConnectedSystemContainer connectedSystemContainer)
    {
        Repository.Database.ConnectedSystemContainers.Add(connectedSystemContainer);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task<IList<ConnectedSystemContainer>> GetConnectedSystemContainersAsync(ConnectedSystem connectedSystem)
    {
        return await Repository.Database.ConnectedSystemContainers
            .Where(q => q.ConnectedSystem != null && q.ConnectedSystem.Id == connectedSystem.Id)
            .ToListAsync();
    }

    public async Task<List<ConnectedSystemContainerSummary>> GetConnectedSystemContainerSummariesAsync(IReadOnlyCollection<int> containerIds)
    {
        ArgumentNullException.ThrowIfNull(containerIds);

        if (containerIds.Count == 0)
            return [];

        // A projection, not a load: GetConnectedSystemContainerAsync pulls the partition, the Connected System
        // and the children, all of which a caller that only wants to name a Container would throw away.
        return await Repository.Database.ConnectedSystemContainers
            .AsNoTracking()
            .Where(c => containerIds.Contains(c.Id))
            .Select(c => new ConnectedSystemContainerSummary(c.Id, c.Name, c.ExternalId))
            .ToListAsync();
    }

    public async Task<ConnectedSystemContainer?> GetConnectedSystemContainerAsync(int id)
    {
        var container = await Repository.Database.ConnectedSystemContainers
            .AsSplitQuery()
            .Include(c => c.Partition)
            .ThenInclude(p => p!.ConnectedSystem)
            .Include(c => c.ConnectedSystem)
            .Include(c => c.ChildContainers)
            .FirstOrDefaultAsync(c => c.Id == id);

        if (container == null)
            return null;

        // Walk up the parent chain so callers (e.g. container-update validation) can reach the owning
        // Connected System for nested containers whose Partition and ConnectedSystem navs are null.
        // Bounded by hierarchy depth, not container count. See issue #586.
        var current = container;
        while (current.ParentContainerId != null && current.ParentContainer == null)
        {
            var parent = await Repository.Database.ConnectedSystemContainers
                .Include(c => c.Partition)
                .ThenInclude(p => p!.ConnectedSystem)
                .Include(c => c.ConnectedSystem)
                .FirstOrDefaultAsync(c => c.Id == current.ParentContainerId);

            if (parent == null)
                break;

            current.ParentContainer = parent;
            current = parent;
        }

        return container;
    }

    public async Task UpdateConnectedSystemContainerAsync(ConnectedSystemContainer container)
    {
        Repository.Database.ConnectedSystemContainers.Update(container);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task DeleteConnectedSystemContainerAsync(ConnectedSystemContainer connectedSystemContainer)
    {
        Repository.Database.ConnectedSystemContainers.Remove(connectedSystemContainer);
        await Repository.Database.SaveChangesAsync();
    }
    #endregion

    #region Connected System Run Profiles
    public async Task CreateConnectedSystemRunProfileAsync(ConnectedSystemRunProfile runProfile)
    {
        // Use Entry().State instead of Add() to avoid EF Core graph traversal.
        // The Partition navigation property may reference an entity already tracked
        // by a different DbContext instance (from the Blazor page load), causing
        // identity conflicts when Add() traverses the object graph.
        var partitionId = runProfile.Partition?.Id;
        runProfile.Partition = null;

        var entry = Repository.Database.Entry(runProfile);
        entry.State = EntityState.Added;

        if (partitionId.HasValue)
            entry.Property("PartitionId").CurrentValue = partitionId.Value;

        try
        {
            await Repository.Database.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (IsRunProfileNameClash(ex))
        {
            // Left tracked, the refused insert would be retried by the next SaveChanges on this context.
            entry.State = EntityState.Detached;
            throw new RunProfileNameNotUniqueException(
                $"Connected System {runProfile.ConnectedSystemId} already has a Run Profile named '{runProfile.Name}'.", ex);
        }
    }

    /// <summary>
    /// The name of the unique expression index on <c>("ConnectedSystemId", lower(btrim("Name")))</c> that keeps Run
    /// Profile names unique within a Connected System (#3269). EF Core cannot model an expression index, so it is
    /// created by raw SQL in the <c>UniqueRunProfileNamesPerConnectedSystem</c> migration.
    /// </summary>
    public const string RunProfileNameUniqueIndexName = "IX_ConnectedSystemRunProfiles_ConnectedSystemId_LowerTrimName";

    private static bool IsRunProfileNameClash(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: RunProfileNameUniqueIndexName };

    public async Task DeleteConnectedSystemRunProfileAsync(ConnectedSystemRunProfile runProfile)
    {
        // Null out the FK reference in Activities to preserve audit history
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"UPDATE ""Activities"" SET ""ConnectedSystemRunProfileId"" = NULL WHERE ""ConnectedSystemRunProfileId"" = {0}",
            runProfile.Id);

        // Find the tracked instance if one exists (e.g. loaded by GetConnectedSystemAsync
        // in the application layer), otherwise use the passed-in entity.
        // This avoids identity conflicts when the caller's entity came from a different context.
        var tracked = await Repository.Database.ConnectedSystemRunProfiles
            .AsTracking()
            .FirstOrDefaultAsync(q => q.Id == runProfile.Id);

        if (tracked == null)
            return;

        Repository.Database.Entry(tracked).State = EntityState.Deleted;
        await Repository.Database.SaveChangesAsync();
    }

    public async Task UpdateConnectedSystemRunProfileAsync(ConnectedSystemRunProfile runProfile)
    {
        // Re-fetch the tracked entity to handle callers that use a different DbContext
        // (e.g. Blazor pages that create a fresh JimApplication per action).
        var tracked = await Repository.Database.ConnectedSystemRunProfiles
            .AsTracking()
            .FirstOrDefaultAsync(q => q.Id == runProfile.Id);

        if (tracked == null)
            return;

        tracked.Name = runProfile.Name;
        tracked.PageSize = runProfile.PageSize;
        tracked.FilePath = runProfile.FilePath;
        tracked.Partition = runProfile.Partition;
        tracked.VerifyImportContentHashes = runProfile.VerifyImportContentHashes;
        // #2049: copied by hand like every other property here; one left out is accepted and never written.
        tracked.AllowObjectTypeChanges = runProfile.AllowObjectTypeChanges;
        // Run Profile Safeguards (#1618). Every property the entity carries has to be copied here by
        // hand; one left out is accepted by the API, reported as saved, and never written, which is
        // exactly how the first Scenario 021 run found these three missing.
        tracked.MaxCreates = runProfile.MaxCreates;
        tracked.MaxUpdates = runProfile.MaxUpdates;
        tracked.MaxDeletes = runProfile.MaxDeletes;
        // Run Profile Safeguards (#1618, Layer 2): the same by-hand copy requirement as the three
        // export limits above; Layer 1's first Scenario 021 run found those missing from exactly here.
        tracked.MaxDetectedDeletions = runProfile.MaxDetectedDeletions;
        tracked.MaxDetectedDeletionsPercent = runProfile.MaxDetectedDeletionsPercent;
        // #2740: the enabled state, copied by hand like everything above.
        tracked.Enabled = runProfile.Enabled;
        tracked.DisabledReason = runProfile.DisabledReason;
        tracked.DisabledPartitionName = runProfile.DisabledPartitionName;
        tracked.LastUpdated = runProfile.LastUpdated;
        tracked.LastUpdatedByType = runProfile.LastUpdatedByType;
        tracked.LastUpdatedById = runProfile.LastUpdatedById;
        tracked.LastUpdatedByName = runProfile.LastUpdatedByName;

        try
        {
            await Repository.Database.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (IsRunProfileNameClash(ex))
        {
            // Left tracked with the refused edits, the next SaveChanges on this context would try them again.
            Repository.Database.Entry(tracked).State = EntityState.Detached;
            throw new RunProfileNameNotUniqueException(
                $"Connected System {tracked.ConnectedSystemId} already has a Run Profile named '{runProfile.Name}'.", ex);
        }
    }

    public async Task<List<ConnectedSystemRunProfile>> GetConnectedSystemRunProfilesAsync(ConnectedSystem connectedSystem)
    {
        return await GetConnectedSystemRunProfilesAsync(connectedSystem.Id);
    }

    public async Task<List<ConnectedSystemRunProfile>> GetConnectedSystemRunProfilesAsync(int connectedSystemId)
    {
        return await Repository.Database.ConnectedSystemRunProfiles.
            Include(q => q.Partition).
            Where(q => q.ConnectedSystemId == connectedSystemId).ToListAsync();
    }

    public async Task<IEnumerable<ConnectedSystemRunProfileName>> GetConnectedSystemRunProfileNamesAsync(int connectedSystemId)
    {
        // A projection, for the same reason as the enabled state below: an entity query on a tracking context would hand
        // back the instance a rename has already edited, and the Run Profile would clash with its own new name.
        return await Repository.Database.ConnectedSystemRunProfiles
            .AsNoTracking()
            .Where(rp => rp.ConnectedSystemId == connectedSystemId)
            .Select(rp => new ConnectedSystemRunProfileName(rp.Id, rp.Name))
            .ToListAsync();
    }

    public async Task<ConnectedSystemRunProfileEnabledState?> GetConnectedSystemRunProfileEnabledStateAsync(int connectedSystemRunProfileId)
    {
        // A projection, never an entity: on a tracking context (the Worker's) an entity query hands back the instance
        // already in the identity map, edits and all, and the update would be judged against itself.
        return await Repository.Database.ConnectedSystemRunProfiles
            .AsNoTracking()
            .Where(rp => rp.Id == connectedSystemRunProfileId)
            .Select(rp => new ConnectedSystemRunProfileEnabledState(rp.Enabled, rp.DisabledReason, rp.DisabledPartitionName))
            .SingleOrDefaultAsync();
    }

    public async Task<ConnectedSystemRunProfileHeader?> GetConnectedSystemRunProfileHeaderAsync(int connectedSystemRunProfileId)
    {
        return await Repository.Database.ConnectedSystemRunProfiles.Select(rph => new ConnectedSystemRunProfileHeader
        {
            Id = rph.Id,
            ConnectedSystemName = Repository.Database.ConnectedSystems.Single(cs => cs.Id == rph.ConnectedSystemId).Name,
            ConnectedSystemRunProfileName = rph.Name
        }).SingleOrDefaultAsync(q => q.Id == connectedSystemRunProfileId);
    }
    #endregion
    
    #region Pending Exports
    /// <summary>
    /// Retrieves all the Pending Exports for a given Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System the Pending Exports relate to.</param>
    public async Task<List<PendingExport>> GetPendingExportsAsync(int connectedSystemId)
    {
        // Includes AttributeValueChanges and their Attribute definitions so connectors
        // can access attribute names when processing exports.
        //
        // Note: We also include CSO.AttributeValues because connectors need access to
        // the current attribute values (e.g., current DN for LDAP rename operations).
        //
        // AsNoTracking: Pending Exports loaded here are used for read-only lookups (export
        // execution, retry/failed listings). Mutations are persisted through separate batch
        // methods (DeletePendingExportsAsync, UpdatePendingExportsAsync), not EF change tracking.
        return await Repository.Database.PendingExports
            .AsSplitQuery()
            .Include(pe => pe.AttributeValueChanges)
                .ThenInclude(avc => avc.Attribute)
            .Include(pe => pe.ConnectedSystemObject)
                .ThenInclude(cso => cso!.AttributeValues)
            .Where(pe => pe.ConnectedSystemId == connectedSystemId).ToListAsync();
    }

    /// <summary>
    /// Retrieves the Pending Exports for a Connected System that are awaiting deferred
    /// reference resolution: Pending status with unresolved reference attribute values.
    /// The predicate is evaluated in SQL (backed by a partial index on
    /// HasUnresolvedReferences) so the common zero-deferred case costs a single
    /// index probe rather than hydrating every Pending Export for the system (#1102).
    /// </summary>
    public async Task<List<PendingExport>> GetPendingExportsWithUnresolvedReferencesAsync(int connectedSystemId)
    {
        // AttributeValueChanges and their Attribute definitions are needed by
        // TryResolveReferencesFromLookup (UnresolvedReferenceValue, StringValue,
        // ResolvedReferenceCsoId stamping) and its logging (Attribute.Name).
        // The CSO graph is deliberately NOT included: the deferred pass reads only the
        // ConnectedSystemObjectId scalar, and what the referenced objects are written as is
        // bulk-fetched separately via GetReferenceAnchorsByMetaverseObjectIdsAsync.
        // AsNoTracking: mutations are persisted via PersistResolvedReferencesAsync (raw bulk
        // SQL + tracker detach), not EF change tracking.
        return await Repository.Database.PendingExports
            .AsNoTracking()
            .AsSplitQuery()
            .Include(pe => pe.AttributeValueChanges)
                .ThenInclude(avc => avc.Attribute)
            .Where(pe => pe.ConnectedSystemId == connectedSystemId
                      && pe.HasUnresolvedReferences
                      && pe.Status == PendingExportStatus.Pending)
            .ToListAsync();
    }

    /// <summary>
    /// Retrieves Pending Exports that are ready for execution, filtering at the database level.
    /// An export whose earlier attempts failed is included, however many have failed (#2119).
    /// Results are ordered by CreatedAt (oldest first).
    /// </summary>
    public async Task<List<PendingExport>> GetExecutableExportsAsync(int connectedSystemId)
    {
        // CSO.Type is intentionally not included here: the file connector (the only consumer
        // of this query) never reads it. The calls path loads its batches with GetPendingExportsByIdsAsync,
        // which does include Type because LdapConnectorExport requires it.
        return await Repository.Database.PendingExports
            .AsNoTracking()
            .AsSplitQuery()
            .Include(pe => pe.AttributeValueChanges)
                .ThenInclude(avc => avc.Attribute)
            .Include(pe => pe.ConnectedSystemObject)
                .ThenInclude(cso => cso!.AttributeValues)
                    .ThenInclude(av => av.Attribute)
            .Where(pe => pe.ConnectedSystemId == connectedSystemId)
            // Filter by eligible statuses
            .Where(pe => pe.Status == PendingExportStatus.Pending
                      || pe.Status == PendingExportStatus.Exported
                      || pe.Status == PendingExportStatus.ExportNotConfirmed)
            // No count or age of failed attempts takes an export out of the queue (#2119)
            .OrderBy(pe => pe.CreatedAt)
            .ToListAsync();
    }

    public async Task<int> GetExecutableExportCountAsync(int connectedSystemId)
    {
        return await ExecutableExportsQuery(connectedSystemId).CountAsync();
    }

    /// <inheritdoc />
    public async Task<Dictionary<PendingExportChangeType, int>> GetExecutableExportCountsByChangeTypeAsync(int connectedSystemId)
    {
        return await ExecutableExportsQuery(connectedSystemId)
            .GroupBy(pe => pe.ChangeType)
            .Select(g => new { ChangeType = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.ChangeType, x => x.Count);
    }

    /// <summary>
    /// Selects the next batch of executable exports as summaries (#2813). Choosing a batch needs only each export's id,
    /// change type, status, deferral flag and cursor, so nothing else is read: loading every selected export's object with
    /// every one of its attribute values here, for the parallel path to throw away and each worker to load again, took
    /// 11 s of a 500k-user leaver run's export, serially, under the caller's context gate.
    /// </summary>
    /// <remarks>
    /// The statement is the SQL EF Core generates for <see cref="ExecutableExportBatchSummaryQuery"/>, read with a data
    /// reader rather than EF's materialiser (src/CLAUDE.md, "Worker Hot Path"): the selection then shares its eligibility
    /// predicate and keyset cursor with the counts, the deferred collection and the probe beside it, rather than
    /// restating them in a second dialect that could drift from them.
    /// </remarks>
    public async Task<List<ExecutableExportSummary>> GetExecutableExportBatchSummaryAsync(int connectedSystemId, int take, DateTime? afterCreatedAt, Guid? afterId,
        IReadOnlyCollection<PendingExportChangeType>? excludedChangeTypes = null)
    {
        var query = ExecutableExportBatchSummaryQuery(connectedSystemId, take, afterCreatedAt, afterId, excludedChangeTypes);
        if (!Repository.Database.Database.IsRelational())
            return await query.ToListAsync();

        await using var command = query.CreateDbCommand();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(command.Connection!);
        command.Transaction = Repository.Database.Database.CurrentTransaction?.GetDbTransaction();

        var summaries = new List<ExecutableExportSummary>(take);
        await using var reader = await command.ExecuteReaderAsync();
        var idOrdinal = reader.GetOrdinal(nameof(ExecutableExportSummary.Id));
        var changeTypeOrdinal = reader.GetOrdinal(nameof(ExecutableExportSummary.ChangeType));
        var statusOrdinal = reader.GetOrdinal(nameof(ExecutableExportSummary.Status));
        var hasUnresolvedReferencesOrdinal = reader.GetOrdinal(nameof(ExecutableExportSummary.HasUnresolvedReferences));
        var createdAtOrdinal = reader.GetOrdinal(nameof(ExecutableExportSummary.CreatedAt));
        while (await reader.ReadAsync())
        {
            summaries.Add(new ExecutableExportSummary(
                reader.GetGuid(idOrdinal),
                (PendingExportChangeType)reader.GetInt32(changeTypeOrdinal),
                (PendingExportStatus)reader.GetInt32(statusOrdinal),
                reader.GetBoolean(hasUnresolvedReferencesOrdinal),
                // As EF Core reads it, so the cursor handed back for the next batch compares equal to the row's value.
                reader.GetFieldValue<DateTime>(createdAtOrdinal)));
        }

        return summaries;
    }

    /// <summary>
    /// The statement <see cref="GetExecutableExportBatchSummaryAsync"/> runs: <see cref="ExecutableExportBatchQuery"/>
    /// projected to its summary columns. Separate so the plan PostgreSQL chooses for it can be tested (#2496, #2813).
    /// </summary>
    internal IQueryable<ExecutableExportSummary> ExecutableExportBatchSummaryQuery(int connectedSystemId, int take, DateTime? afterCreatedAt,
        Guid? afterId, IReadOnlyCollection<PendingExportChangeType>? excludedChangeTypes = null)
    {
        return ExecutableExportBatchQuery(connectedSystemId, take, afterCreatedAt, afterId, excludedChangeTypes)
            .Select(pe => new ExecutableExportSummary(pe.Id, pe.ChangeType, pe.Status, pe.HasUnresolvedReferences, pe.CreatedAt));
    }

    /// <summary>
    /// The batch of executable exports <see cref="GetExecutableExportBatchSummaryAsync"/> selects: eligibility, the Run
    /// Profile Safeguards exclusions, the keyset cursor, ordering and page size.
    /// </summary>
    internal IQueryable<PendingExport> ExecutableExportBatchQuery(int connectedSystemId, int take, DateTime? afterCreatedAt, Guid? afterId,
        IReadOnlyCollection<PendingExportChangeType>? excludedChangeTypes = null)
    {
        var query = ExecutableExportsQuery(connectedSystemId);

        // Run Profile Safeguards (#1618): a withheld change type is excluded at the database level,
        // never read into the batch at all, so paging never has to skip past rows this run will not
        // attempt.
        if (excludedChangeTypes is { Count: > 0 })
            query = query.Where(pe => !excludedChangeTypes.Contains(pe.ChangeType));

        return AfterExportCursor(query, afterCreatedAt, afterId)
            .OrderBy(pe => pe.CreatedAt)
            .ThenBy(pe => pe.Id)
            .Take(take);
    }

    /// <summary>
    /// Keyset pagination on (CreatedAt, Id): the exports strictly after the last row of the previous
    /// batch, or all of them when there is no cursor yet. Unlike OFFSET paging, the cursor stays valid
    /// as executed rows drop out of the query mid-run, so the export loop can make a single forward
    /// sweep instead of rescanning from the start for every batch (issue #985). Backed by
    /// IX_PendingExports_ConnectedSystemId_CreatedAt_Id. Guid ordering only needs to be
    /// self-consistent between this predicate and the callers' ORDER BY; both use the store's uuid
    /// ordering.
    /// </summary>
    /// <remarks>
    /// The leading <c>CreatedAt &gt;= cursor</c> is redundant logically and is what makes the cursor
    /// cheap (#2496). PostgreSQL cannot bound an index scan with the OR alone, so without it each
    /// batch either walked every row already exported or fetched and sorted every row still to
    /// export: O(n) per batch, about 137 ms per 100-object batch at 790k Pending Exports, against
    /// about 5 ms with the bound.
    /// </remarks>
    private static IQueryable<PendingExport> AfterExportCursor(IQueryable<PendingExport> query, DateTime? afterCreatedAt, Guid? afterId)
    {
        if (!afterCreatedAt.HasValue || !afterId.HasValue)
            return query;

        var cursorCreatedAt = afterCreatedAt.Value;
        var cursorId = afterId.Value;
        return query.Where(pe => pe.CreatedAt >= cursorCreatedAt
            && (pe.CreatedAt > cursorCreatedAt
                || (pe.CreatedAt == cursorCreatedAt && pe.Id.CompareTo(cursorId) > 0)));
    }

    /// <summary>
    /// Collects the ids of all remaining executable exports with unresolved references (deferred)
    /// strictly after the given keyset cursor, in a single query. Used to fast-path the export
    /// batch-collection loop once a batch is discovered to be made up entirely of deferred exports:
    /// paging through the remainder 100 rows at a time would only ever build the same deferred list
    /// one page slower (issue #985). Same keyset predicate as <see cref="GetExecutableExportBatchSummaryAsync"/>,
    /// restricted to HasUnresolvedReferences exports, with no page size limit. Ids only: loading the
    /// exports themselves here, with every member value of every deferred group, took 190 seconds and
    /// most of the worker's memory for 39,907 exports at 790k objects; the deferred pass now loads
    /// them a chunk at a time (<see cref="GetPendingExportsByIdsAsync"/>).
    /// </summary>
    public async Task<List<Guid>> GetRemainingDeferredExportIdsAsync(int connectedSystemId, DateTime? afterCreatedAt, Guid? afterId)
    {
        var query = ExecutableExportsQuery(connectedSystemId)
            .Where(pe => pe.HasUnresolvedReferences);

        return await AfterExportCursor(query, afterCreatedAt, afterId)
            .OrderBy(pe => pe.CreatedAt)
            .ThenBy(pe => pe.Id)
            .Select(pe => pe.Id)
            .ToListAsync();
    }

    /// <summary>
    /// What the deferred pass orders the given exports by (#2905): each export's attribute value change count, and each
    /// export holding an unresolved reference to the object of another export among them whose anchor that export
    /// supplies, with the Metaverse Objects whose anchor those exports supply (#2605). Raw SQL into a Summary DTO, in up
    /// to three statements: the counts, an index-only count per export; the
    /// exports whose objects are waiting on them for an anchor, few or none (an LDAP directory's objects hold the DN
    /// they were provisioned with, so none wait); and only when there are any, the references to those objects.
    /// </summary>
    /// <remarks>
    /// An export supplies its object's anchor when the object holds none yet (the target system generates it, so it
    /// arrives with the export's own write), or when the export, not being a Create, changes an external ID attribute (a
    /// rename). The anchor test is the one <see cref="GetReferenceAnchorsByMetaverseObjectIdsAsync"/> resolves by: the
    /// secondary external ID's value where the object holds one, otherwise the primary's. A reference is matched as the
    /// resolution parses it, as a Metaverse Object id; a value that is not one is never resolved, so it orders nothing.
    /// </remarks>
    public async Task<DeferredExportOrderingSummary> GetDeferredExportOrderingSummaryAsync(int connectedSystemId, IReadOnlyCollection<Guid> pendingExportIds)
    {
        if (pendingExportIds.Count == 0)
            return new DeferredExportOrderingSummary();

        const string changeCountsSql = """
            SELECT avc."PendingExportId", COUNT(*)::int
            FROM "PendingExportAttributeValueChanges" avc
            WHERE avc."PendingExportId" = ANY(@pendingExportIds)
            GROUP BY avc."PendingExportId"
            """;

        const string anchorSuppliersSql = """
            SELECT pe."Id", cso."MetaverseObjectId"
            FROM "PendingExports" pe
            JOIN "ConnectedSystemObjects" cso ON cso."Id" = pe."ConnectedSystemObjectId"
            LEFT JOIN LATERAL (
                SELECT av."StringValue", av."GuidValue", av."IntValue", av."LongValue", av."DecimalValue"
                FROM "ConnectedSystemObjectAttributeValues" av
                JOIN "ConnectedSystemAttributes" attr ON attr."Id" = av."AttributeId"
                WHERE av."ConnectedSystemObjectId" = cso."Id"
                  AND (attr."IsSecondaryExternalId" OR attr."IsExternalId")
                ORDER BY attr."IsSecondaryExternalId" DESC, av."Id"
                LIMIT 1
            ) anchor ON true
            WHERE pe."Id" = ANY(@pendingExportIds)
              AND pe."ConnectedSystemId" = @connectedSystemId
              AND cso."MetaverseObjectId" IS NOT NULL
              AND (
                  (anchor."StringValue" IS NULL AND anchor."GuidValue" IS NULL AND anchor."IntValue" IS NULL
                      AND anchor."LongValue" IS NULL AND anchor."DecimalValue" IS NULL)
                  OR (pe."ChangeType" <> @createChangeType AND EXISTS (
                      SELECT 1
                      FROM "PendingExportAttributeValueChanges" change
                      JOIN "ConnectedSystemAttributes" changeAttr ON changeAttr."Id" = change."AttributeId"
                      WHERE change."PendingExportId" = pe."Id"
                        AND (changeAttr."IsExternalId" OR changeAttr."IsSecondaryExternalId"))))
            """;

        // Parsed as resolution parses it (Guid.TryParse); the pattern keeps a value that is not a Metaverse Object id from
        // failing the cast.
        const string referencesSql = """
            SELECT DISTINCT reference."PendingExportId", reference."MetaverseObjectId"
            FROM (
                SELECT avc."PendingExportId",
                       CASE WHEN avc."UnresolvedReferenceValue" ~* '^\{?[0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12}\}?$'
                            THEN avc."UnresolvedReferenceValue"::uuid END AS "MetaverseObjectId"
                FROM "PendingExportAttributeValueChanges" avc
                WHERE avc."PendingExportId" = ANY(@pendingExportIds)
                  AND avc."UnresolvedReferenceValue" IS NOT NULL
            ) reference
            WHERE reference."MetaverseObjectId" = ANY(@metaverseObjectIds)
            """;

        var npgsqlConn = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(npgsqlConn);
        var npgsqlTx = (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction();
        var idArray = pendingExportIds.ToArray();

        NpgsqlParameter IdsParameter() => new("pendingExportIds", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = idArray };

        var changeCounts = new Dictionary<Guid, int>();
        await using (var command = new NpgsqlCommand(changeCountsSql, npgsqlConn, npgsqlTx))
        {
            command.Parameters.Add(IdsParameter());
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                changeCounts[reader.GetGuid(0)] = reader.GetInt32(1);
        }

        // The exports of the pass whose object's anchor they supply, by the Metaverse Object a reference names.
        var suppliersByMetaverseObject = new Dictionary<Guid, List<Guid>>();
        await using (var command = new NpgsqlCommand(anchorSuppliersSql, npgsqlConn, npgsqlTx))
        {
            command.Parameters.Add(IdsParameter());
            command.Parameters.Add(new NpgsqlParameter("connectedSystemId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = connectedSystemId });
            command.Parameters.Add(new NpgsqlParameter("createChangeType", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (int)PendingExportChangeType.Create });
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var metaverseObjectId = reader.GetGuid(1);
                if (!suppliersByMetaverseObject.TryGetValue(metaverseObjectId, out var suppliers))
                    suppliersByMetaverseObject[metaverseObjectId] = suppliers = [];
                suppliers.Add(reader.GetGuid(0));
            }
        }

        var dependencies = new List<DeferredExportDependency>();
        if (suppliersByMetaverseObject.Count > 0)
        {
            await using var command = new NpgsqlCommand(referencesSql, npgsqlConn, npgsqlTx);
            command.Parameters.Add(IdsParameter());
            command.Parameters.Add(new NpgsqlParameter("metaverseObjectIds", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid)
                { Value = suppliersByMetaverseObject.Keys.ToArray() });
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var referrerId = reader.GetGuid(0);
                dependencies.AddRange(suppliersByMetaverseObject[reader.GetGuid(1)]
                    .Where(targetId => targetId != referrerId)
                    .Select(targetId => new DeferredExportDependency(referrerId, targetId)));
            }
        }

        return new DeferredExportOrderingSummary
        {
            ChangeCounts = changeCounts,
            Dependencies = dependencies,
            AnchorSupplierMetaverseObjectIds = suppliersByMetaverseObject.Keys.ToHashSet()
        };
    }

    /// <summary>
    /// Returns whether any executable exports WITHOUT unresolved references exist strictly after
    /// the given keyset cursor. Guards the deferred-collection fast path (issue #985): deferred
    /// and executable exports interleave in (CreatedAt, Id) order, so a wholly-deferred batch
    /// does not prove the rest of the queue is deferred too; collecting the deferred remainder
    /// and breaking out of the scan without this probe would silently drop any executable
    /// exports created after the deferred run. A cheap indexed existence check (backed by
    /// IX_PendingExports_ConnectedSystemId_CreatedAt_Id): no Includes, no ordering, no entity
    /// materialisation.
    /// </summary>
    public async Task<bool> AnyExecutableNonDeferredExportsAfterAsync(int connectedSystemId, DateTime? afterCreatedAt, Guid? afterId)
    {
        var query = ExecutableExportsQuery(connectedSystemId)
            .Where(pe => !pe.HasUnresolvedReferences);

        return await AfterExportCursor(query, afterCreatedAt, afterId).AnyAsync();
    }

    /// <summary>
    /// Shared query builder for executable exports. Applies all database-level eligibility filters
    /// including the checks previously done in-memory by IsReadyForExecution:
    /// - Exclude Update exports with no exportable attribute changes
    /// - Exclude Delete exports that are already Exported
    /// </summary>
    private IQueryable<PendingExport> ExecutableExportsQuery(int connectedSystemId)
    {
        return Repository.Database.PendingExports
            .Where(pe => pe.ConnectedSystemId == connectedSystemId)
            // Filter by eligible statuses
            .Where(pe => pe.Status == PendingExportStatus.Pending
                      || pe.Status == PendingExportStatus.Exported
                      || pe.Status == PendingExportStatus.ExportNotConfirmed)
            // No count or age of failed attempts takes an export out of the queue (#2119)
            // Exclude Update exports with no exportable attribute changes (was IsReadyForExecution in-memory check)
            // A re-enable (#3356) is something to send whether or not an attribute change goes with it
            .Where(pe => pe.ChangeType != PendingExportChangeType.Update
                      || pe.ReEnablesAccount
                      || pe.AttributeValueChanges.Any(ac =>
                            ac.Status == PendingExportAttributeChangeStatus.Pending
                         || ac.Status == PendingExportAttributeChangeStatus.ExportedNotConfirmed))
            // Exclude Create and Delete exports that have already been exported — they were sent to the
            // target system and only need confirming import, not re-execution. Without this exclusion,
            // batch loading degrades to O(n²) at scale as each batch rescans all previously exported
            // Create PEs (which re-enter with Status=Exported after success).
            // Update exports with Status=Exported are already excluded by the attribute change filter
            // above (all changes transition to ExportedPendingConfirmation after export).
            .Where(pe => !(pe.ChangeType == PendingExportChangeType.Delete
                        && pe.Status == PendingExportStatus.Exported))
            .Where(pe => !(pe.ChangeType == PendingExportChangeType.Create
                        && pe.Status == PendingExportStatus.Exported));
    }

    /// <summary>
    /// Returns which of the supplied Pending Export ids still exist. Summary-tier: an id projection,
    /// with no entity materialised, because the caller only needs to know whether a row is still there.
    /// </summary>
    public async Task<List<Guid>> GetExistingPendingExportIdsAsync(IList<Guid> pendingExportIds)
    {
        if (pendingExportIds.Count == 0)
            return [];

        return await Repository.Database.PendingExports
            .Where(pe => pendingExportIds.Contains(pe.Id))
            .Select(pe => pe.Id)
            .ToListAsync();
    }

    /// <summary>
    /// Retrieves the count of how many Pending Export objects there are for a particular Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System the Pending Exports relate to.</param>
    public async Task<int> GetPendingExportsCountAsync(int connectedSystemId)
    {
        return await Repository.Database.PendingExports.CountAsync(pe => pe.ConnectedSystemId == connectedSystemId);
    }

    /// <inheritdoc />
    public async Task<int> GetPendingExportsFilteredCountAsync(
        int connectedSystemId,
        PendingExportChangeType? changeType = null,
        PendingExportStatus? status = null,
        bool failingOnly = false)
    {
        var query = Repository.Database.PendingExports
            .Where(pe => pe.ConnectedSystemId == connectedSystemId);

        if (failingOnly)
            query = query.Where(pe => pe.FailingSince != null);

        if (changeType.HasValue)
        {
            var type = changeType.Value;
            query = query.Where(pe => pe.ChangeType == type);
        }

        if (status.HasValue)
        {
            var statusValue = status.Value;
            query = query.Where(pe => pe.Status == statusValue);
        }

        return await query.CountAsync();
    }

    /// <inheritdoc />
    public async Task<PendingExportFailureSummary> GetPendingExportFailureSummaryAsync(int connectedSystemId)
    {
        var failing = Repository.Database.PendingExports
            .AsNoTracking()
            .Where(pe => pe.ConnectedSystemId == connectedSystemId && pe.FailingSince != null);

        var count = await failing.CountAsync();
        var oldest = count == 0 ? null : await failing.MinAsync(pe => pe.FailingSince);
        return new PendingExportFailureSummary(count, oldest);
    }

    /// <summary>
    /// Deletes a single Pending Export. Delegates to <see cref="DeletePendingExportsAsync"/> (raw SQL delete
    /// of child attribute value changes, then the parent, then tracked-instance detach) rather than an EF
    /// <c>Remove()</c> + <c>SaveChangesAsync()</c>: the <see cref="PendingExportAttributeValueChange"/>
    /// relationship's foreign key is nullable, so EF's default client-side cascade (<c>ClientSetNull</c>)
    /// would only null out tracked children's <c>PendingExportId</c>, leaving the rows themselves as
    /// permanent orphans (#1818).
    /// </summary>
    public Task DeletePendingExportAsync(PendingExport pendingExport)
        => DeletePendingExportsAsync(new[] { pendingExport });

    public async Task UpdatePendingExportAsync(PendingExport pendingExport)
    {
        await BulkUpdatePendingExportsRawAsync(new List<PendingExport> { pendingExport });
    }

    public async Task DeletePendingExportsAsync(IEnumerable<PendingExport> pendingExports)
    {
        var exportList = pendingExports.ToList();
        if (exportList.Count == 0)
            return;

        var ids = exportList.Select(pe => pe.Id).ToArray();

        // Delete child records first (FK constraint)
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""PendingExportAttributeValueChanges"" WHERE ""PendingExportId"" = ANY({0})",
            ids);

        // Delete parent records
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""PendingExports"" WHERE ""Id"" = ANY({0})",
            ids);

        // Detach the deleted entities so no later SaveChangesAsync on the long-lived context can
        // act on the raw-deleted rows.
        DetachPendingExportGraphs(exportList);
    }


    public async Task UpdatePendingExportsAsync(IEnumerable<PendingExport> pendingExports)
    {
        var exportList = pendingExports.ToList();
        if (exportList.Count == 0)
            return;

        // The Pending Exports and their attribute changes are written by separate statements, and land together or not
        // at all (#2083): an export recorded as Exported with its changes left unsent would read as recorded to the
        // guarded release, and the confirming import could never reconcile it.
        await using (var ownTransaction = await BeginTransactionIfNoneAsync())
        {
            await BulkUpdatePendingExportsRawAsync(exportList);
            if (ownTransaction != null)
                await ownTransaction.CommitAsync();
        }

        // Detach updated entities and their children from the change tracker (no-op if loaded with
        // AsNoTracking) so no later SaveChangesAsync re-persists what the raw SQL already wrote.
        DetachPendingExportGraphs(exportList);
    }

    /// <summary>
    /// Records an export batch's results, writing only what they change (#2851). <see cref="UpdatePendingExportsAsync"/>
    /// writes every column of every change back through a VALUES list, ten parameters a row: 10 s for the 200,003 changes of
    /// one 200,000-member group's Create, 181 worker-seconds over a 500,000-person initial export. Export changes none of a
    /// change's values once a batch is loaded except by sending it (the sent mark), by a Connector replacing a value as it
    /// writes, and by the batch's holds; so the sent mark is one set-based statement over the sent changes' ids, and only
    /// the few changes revised besides are written as they stand. The Pending Export rows are written in full, as before.
    /// </summary>
    /// <remarks>
    /// The changes are written before the Pending Exports, in one transaction, for the reasons
    /// <see cref="BulkUpdatePendingExportsRawAsync"/> gives. The sent mark counts attempts on from what is stored, which
    /// equals the batch's own count because the batch was loaded from the stored rows; every sent change must already hold
    /// the mark in memory, so that what is stored and what the batch holds agree. A sent change whose row has gone is
    /// logged and the rest recorded, as <see cref="UpdatePendingExportsAsync"/> records them: failing the write would record
    /// changes already written to the Connected System as a failed attempt, and send them again.
    /// </remarks>
    public async Task UpdatePendingExportResultsAsync(PendingExportResultWrite results)
    {
        var exports = results.PendingExports.ToList();
        if (exports.Count == 0)
            return;

        var sentIds = results.SentChanges.Select(c => c.Id).Distinct().ToArray();
        var notMarked = results.SentChanges
            .Where(c => c.Status != PendingExportAttributeChangeStatus.ExportedPendingConfirmation || c.LastExportedAt != results.SentAt)
            .Select(c => c.Id)
            .ToList();
        if (notMarked.Count > 0)
            throw new InvalidOperationException($"UpdatePendingExportResultsAsync: {notMarked.Count} change(s) handed over as sent do not hold the sent mark " +
                $"(awaiting confirmation, sent at {results.SentAt:O}), so the database would not hold what the batch does: {string.Join(", ", notMarked.Take(10))}");
        var revised = results.RevisedChanges.ToList();

        // The sent mark's SET, from its named column list; a column added to the list without an assignment here fails.
        var sentAssignments = new Dictionary<string, string>
        {
            ["Status"] = "@status",
            ["ExportAttemptCount"] = @"t.""ExportAttemptCount"" + 1",
            ["LastExportedAt"] = "@sentAt"
        };
        var sentSql = $"""
            UPDATE "PendingExportAttributeValueChanges" AS t
            SET {string.Join(", ", PendingExportBulkColumns.PendingExportAttributeValueChangesExportResultSentUpdate.Select(c => $@"""{c}"" = {sentAssignments[c]}"))}
            WHERE t."PendingExportId" = ANY(@exportIds) AND t."Id" = ANY(@ids)
            """;
        var revisionColumns = PendingExportBulkColumns.PendingExportAttributeValueChangesExportResultRevisionUpdate;
        var revisionSql = $"""
            UPDATE "PendingExportAttributeValueChanges" AS t
            SET {string.Join(", ", revisionColumns.Select(c => $@"""{c}"" = v.""{c}"""))}
            FROM unnest(@ids, @values0, @values1, @values2) AS v("Id", {BulkSqlHelpers.ToQuotedList(revisionColumns)})
            WHERE t."Id" = v."Id"
            """;

        await using (var ownTransaction = await BeginTransactionIfNoneAsync())
        {
            var npgsqlConn = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
            await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(npgsqlConn);
            var npgsqlTx = (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction();

            if (sentIds.Length > 0)
            {
                await using var command = new NpgsqlCommand(sentSql, npgsqlConn, npgsqlTx);
                command.Parameters.Add(new NpgsqlParameter("status", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (int)PendingExportAttributeChangeStatus.ExportedPendingConfirmation });
                command.Parameters.Add(new NpgsqlParameter("sentAt", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = results.SentAt });
                command.Parameters.Add(new NpgsqlParameter("exportIds", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid)
                    { Value = exports.Select(pe => pe.Id).ToArray() });
                command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = sentIds });
                var marked = await command.ExecuteNonQueryAsync();
                if (marked != sentIds.Length)
                {
                    Log.Error("UpdatePendingExportResultsAsync: Marked {Marked} of the {Sent} changes the batch sent to {ExportCount} Pending Export(s); " +
                        "the rest no longer exist, so their result cannot be recorded. Pending Exports: {PendingExportIds}",
                        marked, sentIds.Length, exports.Count, string.Join(", ", exports.Take(10).Select(pe => pe.Id)));
                }
            }

            if (revised.Count > 0)
            {
                await using var command = new NpgsqlCommand(revisionSql, npgsqlConn, npgsqlTx);
                command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid)
                    { Value = revised.Select(c => c.Id).ToArray() });
                // Array order below MUST match PendingExportBulkColumns.PendingExportAttributeValueChangesExportResultRevisionUpdate.
                command.Parameters.Add(new NpgsqlParameter("values0", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text)
                    { Value = revised.Select(c => c.StringValue).ToArray() });
                command.Parameters.Add(new NpgsqlParameter("values1", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Boolean)
                    { Value = revised.Select(c => c.AwaitsInitialPassword).ToArray() });
                command.Parameters.Add(new NpgsqlParameter("values2", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Boolean)
                    { Value = revised.Select(c => c.AwaitsExchange).ToArray() });
                await command.ExecuteNonQueryAsync();
            }

            await BulkUpdatePendingExportRowsRawAsync(exports);

            if (ownTransaction != null)
                await ownTransaction.CommitAsync();
        }

        // The instances handed over already hold what was written; any tracked copy of these rows is detached, so no later
        // save on the Worker's long-lived context writes the old values back.
        DetachPendingExportGraphs(exports);
    }

    /// <summary>
    /// Writes what reference resolution changed and nothing else, so the deferred export pass can save a
    /// chunk's resolutions before its batches re-load them on their own contexts. Rewriting every
    /// column of every change through <see cref="UpdatePendingExportsAsync"/> took 112 seconds for
    /// 40,007 deferred exports at 790k objects. Typed arrays through <c>unnest</c> rather than VALUES
    /// lists, the changes before the exports (as <see cref="BulkUpdatePendingExportsRawAsync"/> orders
    /// them), in one transaction; tracked copies of the rows written are detached, so no later save on
    /// a long-lived context writes the old values back.
    /// </summary>
    public async Task PersistResolvedReferencesAsync(IReadOnlyCollection<PendingExport> pendingExports,
        IReadOnlyCollection<PendingExportAttributeValueChange> resolvedChanges)
    {
        if (pendingExports.Count == 0 && resolvedChanges.Count == 0)
            return;

        var columns = PendingExportBulkColumns.PendingExportAttributeValueChangesReferenceResolutionUpdate;
        var changeSql = $"""
            UPDATE "PendingExportAttributeValueChanges" AS t
            SET {string.Join(", ", columns.Select(c => $@"""{c}"" = v.""{c}"""))}
            FROM unnest(@ids, @values0, @values1, @values2) AS v("Id", {BulkSqlHelpers.ToQuotedList(columns)})
            WHERE t."Id" = v."Id"
            """;
        const string exportSql = """
            UPDATE "PendingExports" AS t
            SET "HasUnresolvedReferences" = v."HasUnresolvedReferences"
            FROM unnest(@ids, @flags) AS v("Id", "HasUnresolvedReferences")
            WHERE t."Id" = v."Id"
            """;

        await using (var ownTransaction = await BeginTransactionIfNoneAsync())
        {
            var npgsqlConn = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
            await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(npgsqlConn);
            var npgsqlTx = (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction();

            if (resolvedChanges.Count > 0)
            {
                await using var command = new NpgsqlCommand(changeSql, npgsqlConn, npgsqlTx);
                command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid)
                    { Value = resolvedChanges.Select(c => c.Id).ToArray() });
                // Array order below MUST match PendingExportBulkColumns.PendingExportAttributeValueChangesReferenceResolutionUpdate.
                command.Parameters.Add(new NpgsqlParameter("values0", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text)
                    { Value = resolvedChanges.Select(c => c.StringValue).ToArray() });
                command.Parameters.Add(new NpgsqlParameter("values1", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text)
                    { Value = resolvedChanges.Select(c => c.UnresolvedReferenceValue).ToArray() });
                command.Parameters.Add(new NpgsqlParameter("values2", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid)
                    { Value = resolvedChanges.Select(c => c.ResolvedReferenceCsoId).ToArray() });
                await command.ExecuteNonQueryAsync();
            }

            if (pendingExports.Count > 0)
            {
                await using var command = new NpgsqlCommand(exportSql, npgsqlConn, npgsqlTx);
                command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid)
                    { Value = pendingExports.Select(pe => pe.Id).ToArray() });
                command.Parameters.Add(new NpgsqlParameter("flags", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Boolean)
                    { Value = pendingExports.Select(pe => pe.HasUnresolvedReferences).ToArray() });
                await command.ExecuteNonQueryAsync();
            }

            if (ownTransaction != null)
                await ownTransaction.CommitAsync();
        }

        DetachPendingExportGraphs(pendingExports.ToList());
    }

    /// <summary>
    /// Detaches the given Pending Exports and every tracked attribute value change belonging to
    /// them, in one pass over the change tracker with change detection suspended (#1004).
    /// The legacy implementation called <c>DbContext.Entry()</c> once per attribute value change;
    /// every call ran change detection over the whole tracker, which is quadratic in change count
    /// (a 100,000-member group's post-export bookkeeping took over ten minutes of CPU per batch,
    /// the dominant cost of the tail of large exports) and, when the tracker held undetected
    /// duplicate-key graphs (routine mid-sync after cross-page reference resolution), attached
    /// them and threw "another instance with the same key value is already being tracked".
    /// Suspending detection while enumerating <c>ChangeTracker.Entries()</c> is the established
    /// pattern; see DetachTrackedEntities in SyncRepository.CsOperations.cs and the rationale in
    /// src/CLAUDE.md ("Tracker surgery must not trigger DetectChanges").
    /// </summary>
    private void DetachPendingExportGraphs(List<PendingExport> exports)
    {
        var db = Repository.Database;
        var autoDetectChanges = db.ChangeTracker.AutoDetectChangesEnabled;
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            var exportIds = exports.Select(pe => pe.Id).ToHashSet();
            // Instance identity catches tracked children whose FK scalar has not been fixed up yet
            // (for example a change added to a tracked collection and detected, but not yet saved).
            var childInstances = exports.SelectMany(pe => pe.AttributeValueChanges).ToHashSet();

            foreach (var avcEntry in db.ChangeTracker.Entries<PendingExportAttributeValueChange>()
                .Where(e => (e.Entity.PendingExportId is { } pendingExportId && exportIds.Contains(pendingExportId)) ||
                            childInstances.Contains(e.Entity))
                .ToList())
            {
                avcEntry.State = EntityState.Detached;
            }

            foreach (var peEntry in db.ChangeTracker.Entries<PendingExport>()
                .Where(e => exportIds.Contains(e.Entity.Id))
                .ToList())
            {
                peEntry.State = EntityState.Detached;
            }
        }
        finally
        {
            db.ChangeTracker.AutoDetectChangesEnabled = autoDetectChanges;
        }
    }

    public async Task<DateTime> MarkPendingExportsAsExecutingAsync(IList<PendingExport> pendingExports)
    {
        // To the microsecond, as the column holds it, so the mark compares equal to what was written (#2197).
        var now = DateTime.UtcNow;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        if (pendingExports.Count == 0)
            return now;

        var ids = pendingExports.Select(pe => pe.Id).ToArray();
        var statusValue = (int)PendingExportStatus.Executing;

        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"UPDATE ""PendingExports"" SET ""Status"" = {0}, ""LastAttemptedAt"" = {1} WHERE ""Id"" = ANY({2})",
            statusValue, now, ids);

        // Always update the in-memory entities to keep them consistent
        foreach (var export in pendingExports)
        {
            export.Status = PendingExportStatus.Executing;
            export.LastAttemptedAt = now;
        }

        return now;
    }

    /// <summary>
    /// Writes each retry state onto its Pending Export while that row is still Executing under this batch's mark (see
    /// interface doc for the full rationale), in one statement over the unnested states. The Status guard is what keeps a
    /// result already recorded from being overwritten: a batch that failed after part of it was persisted has those rows
    /// out of Executing. The mark guard keeps a later run's mark from being overwritten (#2197).
    /// Tracked copies of the rows written are detached, so no later save on a long-lived context writes Executing back.
    /// </summary>
    public async Task<IReadOnlySet<Guid>> ReleaseExecutingPendingExportsAsync(IReadOnlyCollection<PendingExportRetryState> states, DateTime markedAt)
    {
        if (states.Count == 0)
            return new HashSet<Guid>();

        const string sql = """
            UPDATE "PendingExports" AS t
            SET "Status" = v."Status",
                "ErrorCount" = v."ErrorCount",
                "FailingSince" = v."FailingSince",
                "LastAttemptedAt" = v."LastAttemptedAt",
                "LastErrorMessage" = v."LastErrorMessage",
                "LastErrorStackTrace" = v."LastErrorStackTrace",
                "LastErrorMessageDetailJson" = v."LastErrorMessageDetailJson"
            FROM unnest(@ids, @statuses, @errorCounts, @failingSinces, @lastAttemptedAts, @lastErrorMessages, @lastErrorStackTraces, @lastErrorMessageDetails)
                AS v("Id", "Status", "ErrorCount", "FailingSince", "LastAttemptedAt", "LastErrorMessage", "LastErrorStackTrace", "LastErrorMessageDetailJson")
            WHERE t."Id" = v."Id"
              AND t."Status" = @executing
              AND t."LastAttemptedAt" = @markedAt
            RETURNING t."Id"
            """;

        var npgsqlConn = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(npgsqlConn);
        var npgsqlTx = (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction();

        await using var command = new NpgsqlCommand(sql, npgsqlConn, npgsqlTx);
        command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid)
            { Value = states.Select(s => s.PendingExportId).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("statuses", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Integer)
            { Value = states.Select(s => (int)s.Status).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("errorCounts", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Integer)
            { Value = states.Select(s => s.ErrorCount).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("failingSinces", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.TimestampTz)
            { Value = states.Select(s => s.FailingSince).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("lastAttemptedAts", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.TimestampTz)
            { Value = states.Select(s => s.LastAttemptedAt).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("lastErrorMessages", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text)
            { Value = states.Select(s => s.LastErrorMessage).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("lastErrorStackTraces", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text)
            { Value = states.Select(s => s.LastErrorStackTrace).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("lastErrorMessageDetails", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text)
            { Value = states.Select(s => s.LastErrorMessageDetailJson).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("executing", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (int)PendingExportStatus.Executing });
        command.Parameters.Add(new NpgsqlParameter("markedAt", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = markedAt });

        var released = new HashSet<Guid>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                released.Add(reader.GetGuid(0));
        }

        if (released.Count > 0)
        {
            // Change detection suspended while enumerating, as src/CLAUDE.md requires of tracker surgery: the batch's tracked
            // graphs can hold duplicate-key instances, and attaching them would throw after the write has committed.
            var tracker = Repository.Database.ChangeTracker;
            var autoDetectChanges = tracker.AutoDetectChangesEnabled;
            tracker.AutoDetectChangesEnabled = false;
            List<PendingExport> trackedReleased;
            try
            {
                trackedReleased = tracker.Entries<PendingExport>()
                    .Where(e => released.Contains(e.Entity.Id))
                    .Select(e => e.Entity)
                    .ToList();
            }
            finally
            {
                tracker.AutoDetectChangesEnabled = autoDetectChanges;
            }

            if (trackedReleased.Count > 0)
                DetachPendingExportGraphs(trackedReleased);
        }

        return released;
    }

    /// <summary>
    /// Recovers Pending Exports stranded in Status Executing (see interface doc for the full rationale).
    /// One set-based UPDATE, so no entities are loaded and nothing needs tracker fix-up: the caller runs
    /// this once at Worker startup, before any Pending Export could be tracked by anything.
    /// </summary>
    public async Task<int> RecoverStrandedExecutingPendingExportsAsync()
    {
        var sentStatuses = new[]
        {
            (int)PendingExportAttributeChangeStatus.ExportedPendingConfirmation,
            (int)PendingExportAttributeChangeStatus.ExportedNotConfirmed
        };

        return await Repository.Database.Database.ExecuteSqlRawAsync(
            @"UPDATE ""PendingExports"" AS pe
              SET ""Status"" = CASE
                  WHEN EXISTS (
                      SELECT 1 FROM ""PendingExportAttributeValueChanges"" avc
                      WHERE avc.""PendingExportId"" = pe.""Id""
                        AND avc.""Status"" = ANY({0})
                  ) THEN {1}
                  ELSE {2}
              END
              WHERE pe.""Status"" = {3}",
            sentStatuses,
            (int)PendingExportStatus.Exported,
            (int)PendingExportStatus.Pending,
            (int)PendingExportStatus.Executing);
    }

    public async Task CreatePendingExportAsync(PendingExport pendingExport)
    {
        await Repository.Database.PendingExports.AddAsync(pendingExport);
        await Repository.Database.SaveChangesAsync();
    }

    /// <inheritdoc/>
    public async Task AppendAttributeChangesToPendingExportAsync(
        Guid pendingExportId,
        IReadOnlyList<PendingExportAttributeValueChange> changesToAdd,
        IReadOnlyList<Guid> changeIdsToRemove)
    {
        // A plain EF query for the rows to remove finds them via the identity map when a tracked instance
        // already exists on this context - typically the very Pending Export this call is appending to,
        // loaded moments earlier by GetPendingExportLightweightByConnectedSystemObjectIdAsync - so RemoveRange
        // marks them through the ordinary change tracker rather than raw SQL, avoiding the "fix up or detach
        // tracked instances" hazard documented in src/CLAUDE.md entirely (there is nothing to fix up: the same
        // SaveChangesAsync below both deletes and inserts).
        if (changeIdsToRemove.Count > 0)
        {
            var toRemove = await Repository.Database.PendingExportAttributeValueChanges
                .Where(avc => changeIdsToRemove.Contains(avc.Id))
                .ToListAsync();
            Repository.Database.PendingExportAttributeValueChanges.RemoveRange(toRemove);
        }

        if (changesToAdd.Count > 0)
        {
            // Track each change on its own, never through AddRange: AddRange walks the graph, and a change's Attribute
            // navigation is export evaluation's cached instance, which on the worker's long-lived context is routinely a
            // different instance of an attribute already tracked, so the walk throws "another instance with the same
            // key value is already being tracked" (src/CLAUDE.md, "DbSet.Add Walks the Graph; Entry() Does Not"). The
            // foreign keys are set as scalars, so nothing else needs attaching.
            foreach (var change in changesToAdd)
            {
                change.PendingExportId = pendingExportId;
                change.AttributeId = change.Attribute?.Id ?? change.AttributeId;
                Repository.Database.Entry(change).State = EntityState.Added;
            }
        }

        if (changeIdsToRemove.Count > 0 || changesToAdd.Count > 0)
            await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// A queued Update Pending Export, and whether its Connected System Object is no longer joined (false where it has
    /// none).
    /// </summary>
    private sealed record QueuedUpdateRow(Guid Id, bool Unjoined);

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Written so that no plan can read the changes once per Pending Export, whatever the statistics say (#2915). It used to
    /// be one EF query: the Update Pending Exports <c>WHERE EXISTS</c> a change matching the authority test, with
    /// <c>OR</c> branches. On a 500,000-user leaver step the tables had last been analysed empty, the planner expected one
    /// Pending Export, and its semi join read the whole <c>PendingExportId</c> index with no index condition on each of
    /// 5,421 loops: 223,784,301 rows removed by the join filter, 30.4 s, for no candidate. Statistics are stale on exactly
    /// this path (the confirming import empties both tables, the synchronisation refills them, and the Export runs before
    /// autoanalyze), so the fix cannot be to refresh them; it is to leave the planner no join to the changes to order.
    /// </para>
    /// <para>
    /// Three statements, each reading one table by its own key, with no join between the Pending Exports and their changes
    /// (the pattern of <see cref="GetPendingExportChangesAsync"/>, #2884):
    /// </para>
    /// <list type="number">
    /// <item>The queued Update Pending Exports, from <c>PendingExports</c> alone, each with whether its object is no longer
    /// joined. That is a scalar subquery on the object's primary key, which the planner cannot turn into a join.</item>
    /// <item>Which of them hold a change matching the authority test, from the changes alone with
    /// <c>"PendingExportId" = ANY(...)</c>: an index condition on the table's own key, and one pass over the changes
    /// whatever plan reads them. The unjoined branch is a test against the second id array, which PostgreSQL hashes. The
    /// rule and Attribute Flow tests are subqueries on the configuration tables, a handful of rows each.</item>
    /// <item>The candidates, usually none, loaded by primary key with their object, and their changes read by
    /// <see cref="GetPendingExportChangesAsync"/>.</item>
    /// </list>
    /// <para>
    /// The queue's ids make two round trips (16 bytes each per queued Update Pending Export), which is the price of leaving
    /// the planner nothing to get wrong: a single statement must join the changes to the queue somewhere, and a join is
    /// what the stale statistics mis-plan.
    /// </para>
    /// </remarks>
    public async Task<List<PendingExport>> GetUpdatePendingExportsWithQueuedChangesPossiblyWithoutAuthorityAsync(int connectedSystemId, IReadOnlyCollection<int> classMembershipAttributeIds)
    {
        var database = Repository.Database;

        var queued = await database.Database
            .SqlQueryRaw<QueuedUpdateRow>(
                """
                SELECT pe."Id",
                       COALESCE((SELECT cso."MetaverseObjectId" IS NULL
                                 FROM "ConnectedSystemObjects" cso
                                 WHERE cso."Id" = pe."ConnectedSystemObjectId"), false) AS "Unjoined"
                FROM "PendingExports" pe
                WHERE pe."ConnectedSystemId" = {0}
                  AND pe."ChangeType" = {1}
                  AND pe."Status" NOT IN ({2}, {3})
                """,
                connectedSystemId, (int)PendingExportChangeType.Update, (int)PendingExportStatus.Executing,
                (int)PendingExportStatus.Incomplete)
            .ToListAsync();
        if (queued.Count == 0)
            return [];

        var candidateIds = await database.Database
            .SqlQueryRaw<Guid>(
                """
                SELECT DISTINCT c."PendingExportId" AS "Value"
                FROM "PendingExportAttributeValueChanges" c
                WHERE c."PendingExportId" = ANY({0})
                  AND c."Status" IN ({1}, {2})
                  AND c."SyncRuleId" IS NOT NULL
                  AND (c."PendingExportId" = ANY({3})
                       OR NOT EXISTS (SELECT 1 FROM "SyncRules" r WHERE r."Id" = c."SyncRuleId" AND r."Enabled")
                       OR (NOT (c."AttributeId" = ANY({4}))
                           AND NOT EXISTS (SELECT 1 FROM "SyncRuleMappings" m
                                           WHERE m."SyncRuleId" = c."SyncRuleId"
                                             AND m."Enabled"
                                             AND m."TargetConnectedSystemAttributeId" = c."AttributeId")))
                """,
                queued.Select(row => row.Id).ToArray(),
                (int)PendingExportAttributeChangeStatus.Pending,
                (int)PendingExportAttributeChangeStatus.ExportedNotConfirmed,
                queued.Where(row => row.Unjoined).Select(row => row.Id).ToArray(),
                classMembershipAttributeIds.ToArray())
            .ToListAsync();
        if (candidateIds.Count == 0)
            return [];

        var ids = candidateIds.ToArray();
        var candidates = await database.PendingExports
            .AsNoTracking()
            .Include(pe => pe.ConnectedSystemObject)
            .Where(pe => ids.Contains(pe.Id))
            .OrderBy(pe => pe.Id)
            .ToListAsync();
        var (changes, _) = await GetPendingExportChangesAsync(database, ids, QueryTrackingBehavior.NoTracking);
        AttachPendingExportChanges(candidates, changes);
        return candidates;
    }

    /// <inheritdoc />
    public async Task<(int ChangesWithdrawn, int PendingExportsDeleted)> WithdrawPendingExportAttributeChangesAsync(IReadOnlyCollection<Guid> attributeChangeIds)
    {
        if (attributeChangeIds.Count == 0)
            return (0, 0);

        var ids = attributeChangeIds.ToArray();
        var pendingExportIds = await Repository.Database.PendingExportAttributeValueChanges
            .Where(c => ids.Contains(c.Id) && c.PendingExportId != null)
            .Select(c => c.PendingExportId!.Value)
            .Distinct()
            .ToArrayAsync();

        var changesWithdrawn = await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""PendingExportAttributeValueChanges"" WHERE ""Id"" = ANY({0})", ids);

        var pendingExportsDeleted = pendingExportIds.Length == 0 ? 0 : await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""PendingExports"" pe
              WHERE pe.""Id"" = ANY({0})
                AND pe.""ChangeType"" = {1}
                AND NOT pe.""ReEnablesAccount""
                AND pe.""Status"" NOT IN ({2}, {3})
                AND NOT EXISTS (SELECT 1 FROM ""PendingExportAttributeValueChanges"" c WHERE c.""PendingExportId"" = pe.""Id"")",
            pendingExportIds, (int)PendingExportChangeType.Update, (int)PendingExportStatus.Executing, (int)PendingExportStatus.Incomplete);

        return (changesWithdrawn, pendingExportsDeleted);
    }


    /// <summary>
    /// Retrieves a page of Pending Export headers for a Connected System.
    /// </summary>
    public async Task<PagedResultSet<PendingExportHeader>> GetPendingExportHeadersAsync(
        int connectedSystemId,
        int page,
        int pageSize,
        IEnumerable<PendingExportStatus>? statusFilters = null,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        bool failingOnly = false,
        IEnumerable<PendingExportChangeType>? changeTypeFilters = null)
    {
        if (pageSize < 1)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be a positive number");

        if (page < 1)
            page = 1;

        // Limit page size to avoid increasing latency unnecessarily
        if (pageSize > 100)
            pageSize = 100;

        var offset = (page - 1) * pageSize;
        var (headers, grossCount) = await QueryPendingExportHeadersByRangeAsync(
            connectedSystemId, offset, pageSize, statusFilters, searchQuery, sortBy, sortDescending, includeTotalCount: true, failingOnly, changeTypeFilters);

        return new PagedResultSet<PendingExportHeader>
        {
            PageSize = pageSize,
            // The count was requested above, so it is always present here; paging derives TotalPages from it and
            // cannot work without it. Stated as an invariant rather than dereferenced, so the compiler and CodeQL
            // both see a non-nullable value.
            TotalResults = grossCount ?? throw new InvalidOperationException(
                "The paged header read asked for the total match count and did not receive one."),
            CurrentPage = page,
            Results = headers
        };
    }

    /// <inheritdoc/>
    public async Task<RangeResultSet<PendingExportHeader>> GetPendingExportHeadersRangeAsync(
        int connectedSystemId,
        int offset,
        int count,
        IEnumerable<PendingExportStatus>? statusFilters = null,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        bool includeTotalCount = true,
        bool failingOnly = false,
        IEnumerable<PendingExportChangeType>? changeTypeFilters = null)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count), "count must be a positive number");

        if (offset < 0)
            offset = 0;

        // The same window cap as the Connected System Object header range read; see the constant's own comment
        // for how 500 was derived.
        if (count > MaxHeaderWindowSize)
            count = MaxHeaderWindowSize;

        var (headers, grossCount) = await QueryPendingExportHeadersByRangeAsync(
            connectedSystemId, offset, count, statusFilters, searchQuery, sortBy, sortDescending, includeTotalCount, failingOnly, changeTypeFilters);

        return new RangeResultSet<PendingExportHeader>
        {
            Results = headers,
            TotalResults = grossCount
        };
    }

    /// <summary>
    /// Shared core for the paged and range Pending Export header reads: builds the filtered and sorted header
    /// window for an absolute <paramref name="offset"/>/<paramref name="count"/> and returns it alongside the total
    /// match count, or null for that total when <paramref name="includeTotalCount"/> is false.
    /// Callers own input validation and clamping; this method assumes sane values.
    /// </summary>
    private async Task<(List<PendingExportHeader> Results, int? TotalResults)> QueryPendingExportHeadersByRangeAsync(
        int connectedSystemId,
        int offset,
        int count,
        IEnumerable<PendingExportStatus>? statusFilters,
        string? searchQuery,
        string? sortBy,
        bool sortDescending,
        bool includeTotalCount,
        bool failingOnly,
        IEnumerable<PendingExportChangeType>? changeTypeFilters)
    {
        var query = Repository.Database.PendingExports
            .AsSplitQuery()
            .Include(pe => pe.AttributeValueChanges)
            .Include(pe => pe.ConnectedSystemObject)
                .ThenInclude(cso => cso!.AttributeValues)
                    .ThenInclude(av => av.Attribute)
            .Include(pe => pe.SourceMetaverseObject)
                .ThenInclude(mvo => mvo!.AttributeValues)
                    .ThenInclude(av => av.Attribute)
            .Include(pe => pe.SourceMetaverseObject)
                .ThenInclude(mvo => mvo!.Type)
            .Where(pe => pe.ConnectedSystemId == connectedSystemId);

        // Apply status filter (supports multiple statuses)
        var statusList = statusFilters?.ToList();
        if (statusList != null && statusList.Count > 0)
            query = query.Where(pe => statusList.Contains(pe.Status));

        var changeTypeList = changeTypeFilters?.ToList();
        if (changeTypeList != null && changeTypeList.Count > 0)
            query = query.Where(pe => changeTypeList.Contains(pe.ChangeType));

        // A failing Pending Export is one whose last attempt failed (#2119); it is attempted again at every export run.
        if (failingOnly)
            query = query.Where(pe => pe.FailingSince != null);

        // Apply search filter - search on target identifier, source Metaverse Object name, or error
        // message. Search is case-insensitive for user convenience.
        // The Metaverse side reads the denormalised CachedDisplayName column (the object's resolved
        // name, per ObjectNaming). It previously matched an attribute named "displayname", but the
        // Metaverse attribute is "Display Name", so that predicate matched no rows at all and searching
        // by a source object's name silently returned nothing.
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var searchPattern = LikePattern.Contains(searchQuery);
            query = query.Where(pe =>
                (pe.LastErrorMessage != null && EF.Functions.ILike(pe.LastErrorMessage, searchPattern)) ||
                (pe.ConnectedSystemObject != null && pe.ConnectedSystemObject.AttributeValues
                    .Any(av => av.AttributeId == pe.ConnectedSystemObject.ExternalIdAttributeId &&
                         av.StringValue != null && EF.Functions.ILike(av.StringValue, searchPattern))) ||
                (pe.SourceMetaverseObject != null && pe.SourceMetaverseObject.CachedDisplayName != null &&
                    EF.Functions.ILike(pe.SourceMetaverseObject.CachedDisplayName, searchPattern)));
        }

        // Apply sorting
        query = sortBy?.ToLower() switch
        {
            "changetype" => sortDescending
                ? query.OrderByDescending(pe => pe.ChangeType)
                : query.OrderBy(pe => pe.ChangeType),
            "status" => sortDescending
                ? query.OrderByDescending(pe => pe.Status)
                : query.OrderBy(pe => pe.Status),
            "targetobject" => sortDescending
                ? query.OrderByDescending(pe => pe.ConnectedSystemObject != null
                    ? pe.ConnectedSystemObject.AttributeValues
                        .Where(av => av.AttributeId == pe.ConnectedSystemObject.ExternalIdAttributeId)
                        .Select(av => av.StringValue)
                        .FirstOrDefault()
                    : null)
                : query.OrderBy(pe => pe.ConnectedSystemObject != null
                    ? pe.ConnectedSystemObject.AttributeValues
                        .Where(av => av.AttributeId == pe.ConnectedSystemObject.ExternalIdAttributeId)
                        .Select(av => av.StringValue)
                        .FirstOrDefault()
                    : null),
            // Sorts on the denormalised resolved-name column (covered by
            // IX_MetaverseObjects_TypeId_CachedDisplayName), replacing an attribute-name match on
            // "displayname" that never matched the actual "Display Name" attribute, so this sort did
            // nothing at all.
            "sourcemvo" => sortDescending
                ? query.OrderByDescending(pe => pe.SourceMetaverseObject != null
                    ? pe.SourceMetaverseObject.CachedDisplayName
                    : null)
                : query.OrderBy(pe => pe.SourceMetaverseObject != null
                    ? pe.SourceMetaverseObject.CachedDisplayName
                    : null),
            "changes" => sortDescending
                ? query.OrderByDescending(pe => pe.AttributeValueChanges.Count)
                : query.OrderBy(pe => pe.AttributeValueChanges.Count),
            "errors" => sortDescending
                ? query.OrderByDescending(pe => pe.ErrorCount)
                : query.OrderBy(pe => pe.ErrorCount),
            "references" => sortDescending
                ? query.OrderByDescending(pe => pe.AttributeValueChanges.Count(ac => ac.UnresolvedReferenceValue != null && ac.UnresolvedReferenceValue != ""))
                : query.OrderBy(pe => pe.AttributeValueChanges.Count(ac => ac.UnresolvedReferenceValue != null && ac.UnresolvedReferenceValue != "")),
            "failingsince" => sortDescending
                ? query.OrderByDescending(pe => pe.FailingSince ?? DateTime.MinValue)
                : query.OrderBy(pe => pe.FailingSince ?? DateTime.MaxValue),
            _ => sortDescending
                ? query.OrderByDescending(pe => pe.CreatedAt)
                : query.OrderBy(pe => pe.CreatedAt) // Default: sort by Created
        };

        // Count query. It scans every matching Pending Export rather than a window of them, so it is the expensive
        // half of this method at scale and is skipped entirely when the caller already holds the total. Sorting
        // cannot change how many objects match, so a caller only has to re-count when the filters change.
        int? totalCount = null;
        if (includeTotalCount)
            totalCount = await query.CountAsync();

        var pagedItems = await query.Skip(offset).Take(count).ToListAsync();

        // Convert to headers
        var headers = pagedItems.Select(pe =>
        {
            // Get target object display name from CSO if available (priority: display name > external ID > secondary external ID)
            var targetIdentifier = pe.ConnectedSystemObject?.NameOrId;

            // Get source MVO display name if available
            var sourceMvoDisplayName = pe.SourceMetaverseObject?.NameOrId;

            return PendingExportHeader.FromEntity(pe, targetIdentifier, sourceMvoDisplayName);
        }).ToList();

        return (headers, totalCount);
    }

    /// <summary>
    /// Retrieves a single Pending Export by ID with all related data.
    /// </summary>
    public async Task<PendingExport?> GetPendingExportAsync(Guid id)
    {
        return await Repository.Database.PendingExports
            .AsSplitQuery() // Use split query to avoid cartesian explosion from multiple collection includes
            .Include(pe => pe.ConnectedSystem)
            .Include(pe => pe.ConnectedSystemObject)
                .ThenInclude(cso => cso!.Type)
            .Include(pe => pe.ConnectedSystemObject)
                .ThenInclude(cso => cso!.AttributeValues)
                    .ThenInclude(av => av.Attribute)
            .Include(pe => pe.AttributeValueChanges)
                .ThenInclude(avc => avc.Attribute)
            .Include(pe => pe.SourceMetaverseObject)
                .ThenInclude(mvo => mvo!.Type)
            .Include(pe => pe.SourceMetaverseObject)
                .ThenInclude(mvo => mvo!.AttributeValues)
                    .ThenInclude(av => av.Attribute)
            .FirstOrDefaultAsync(pe => pe.Id == id);
    }

    /// <inheritdoc />
    public async Task<PendingExport?> GetPendingExportCoreAsync(Guid id)
    {
        return await Repository.Database.PendingExports
            .AsNoTracking()
            .SingleOrDefaultAsync(pe => pe.Id == id);
    }

    private const int PendingExportCappedMvaLimit = 10;

    /// <inheritdoc />
    public async Task<PendingExportDetailResult?> GetPendingExportDetailAsync(Guid id)
    {
        // Step 1: Load the Pending Export shell without attribute value changes
        var entity = await Repository.Database.PendingExports
            .AsSplitQuery()
            .Include(pe => pe.ConnectedSystem)
            .Include(pe => pe.ConnectedSystemObject)
                .ThenInclude(cso => cso!.Type)
            .Include(pe => pe.ConnectedSystemObject)
                .ThenInclude(cso => cso!.AttributeValues)
                    .ThenInclude(av => av.Attribute)
            .Include(pe => pe.SourceMetaverseObject)
                .ThenInclude(mvo => mvo!.Type)
            .Include(pe => pe.SourceMetaverseObject)
                .ThenInclude(mvo => mvo!.AttributeValues)
                    .ThenInclude(av => av.Attribute)
            .FirstOrDefaultAsync(pe => pe.Id == id);

        if (entity == null)
            return null;

        // Step 2: Get per-attribute total counts
        var attributeChangeCounts = await Repository.Database.Set<PendingExportAttributeValueChange>()
            .Where(avc => avc.PendingExportId == id)
            .GroupBy(avc => avc.Attribute.Name)
            .Select(g => new { AttributeName = g.Key, Count = g.Count() })
            .ToListAsync();

        var totalCounts = attributeChangeCounts.ToDictionary(x => x.AttributeName, x => x.Count);

        // Step 3: Identify which attributes have more changes than the cap
        var mvaAttributeIds = attributeChangeCounts
            .Where(x => x.Count > 1)
            .Select(x => x.AttributeName)
            .ToHashSet();

        // Load all SVA changes (single change per attribute)
        var svaChanges = await Repository.Database.Set<PendingExportAttributeValueChange>()
            .Where(avc => avc.PendingExportId == id && !mvaAttributeIds.Contains(avc.Attribute.Name))
            .Include(avc => avc.Attribute)
            .ToListAsync();

        // Load capped MVA changes per attribute
        var cappedMvaChanges = new List<PendingExportAttributeValueChange>();
        foreach (var attrName in mvaAttributeIds)
        {
            var values = await Repository.Database.Set<PendingExportAttributeValueChange>()
                .Where(avc => avc.PendingExportId == id && avc.Attribute.Name == attrName)
                .OrderBy(avc => avc.Id)
                .Take(PendingExportCappedMvaLimit)
                .Include(avc => avc.Attribute)
                .ToListAsync();

            cappedMvaChanges.AddRange(values);
        }

        entity.AttributeValueChanges = new(svaChanges.Concat(cappedMvaChanges));

        return new PendingExportDetailResult
        {
            PendingExport = entity,
            AttributeChangeTotalCounts = totalCounts
        };
    }

    /// <inheritdoc />
    public async Task<PagedResultSet<PendingExportAttributeValueChange>> GetPendingExportAttributeChangesPagedAsync(
        Guid pendingExportId,
        string attributeName,
        int page,
        int pageSize,
        string? searchText = null)
    {
        if (page < 1) page = 1;
        if (pageSize > 100) pageSize = 100;

        var offset = (page - 1) * pageSize;
        var (items, totalCount) = await QueryPendingExportAttributeChangesByRangeAsync(
            pendingExportId, attributeName, offset, pageSize, searchText, includeTotalCount: true);

        return new PagedResultSet<PendingExportAttributeValueChange>
        {
            PageSize = pageSize,
            // The count was requested above, so it is always present here; paging cannot work without it.
            TotalResults = totalCount ?? throw new InvalidOperationException(
                "The paged Pending Export attribute change read asked for the total match count and did not receive one."),
            CurrentPage = page,
            Results = items
        };
    }

    /// <inheritdoc />
    public async Task<RangeResultSet<PendingExportAttributeValueChange>> GetPendingExportAttributeChangesRangeAsync(
        Guid pendingExportId,
        string attributeName,
        int offset,
        int count,
        string? searchText = null,
        bool includeTotalCount = true)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count), "count must be a positive number");

        if (offset < 0)
            offset = 0;

        // The same window cap as the header range reads in this repository; see the constant's own comment.
        if (count > MaxHeaderWindowSize)
            count = MaxHeaderWindowSize;

        var (items, totalCount) = await QueryPendingExportAttributeChangesByRangeAsync(
            pendingExportId, attributeName, offset, count, searchText, includeTotalCount);

        return new RangeResultSet<PendingExportAttributeValueChange>
        {
            Results = items,
            TotalResults = totalCount
        };
    }

    /// <summary>
    /// Shared core for the paged and range single-attribute Pending Export change reads: one Pending Export's
    /// changes to one attribute, optionally narrowed by a case-insensitive search over the stored value and the
    /// unresolved reference, ordered by id and windowed by absolute <paramref name="offset"/> and
    /// <paramref name="count"/>, alongside the total match count (or null for that total when
    /// <paramref name="includeTotalCount"/> is false). Shared so the two reads can never disagree on which
    /// changes match; callers own input validation and clamping.
    /// </summary>
    private async Task<(List<PendingExportAttributeValueChange> Results, int? TotalResults)> QueryPendingExportAttributeChangesByRangeAsync(
        Guid pendingExportId,
        string attributeName,
        int offset,
        int count,
        string? searchText,
        bool includeTotalCount)
    {
        // Attribute names ignore case (#2051): resolved against the attributes this Pending Export changes, where an
        // exact name wins over one differing only in case.
        var attributeNameLower = attributeName.ToLowerInvariant();
        var candidateNames = await Repository.Database.Set<PendingExportAttributeValueChange>()
            .Where(avc => avc.PendingExportId == pendingExportId && avc.Attribute.Name.ToLower() == attributeNameLower)
            .Select(avc => avc.Attribute.Name)
            .Distinct()
            .ToListAsync();
        attributeName = ConfigurationName.Resolve(candidateNames, attributeName) ?? attributeName;

        var query = Repository.Database.Set<PendingExportAttributeValueChange>()
            .Where(avc => avc.PendingExportId == pendingExportId
                          && avc.Attribute.Name == attributeName);

        if (!string.IsNullOrWhiteSpace(searchText))
        {
            var searchPattern = LikePattern.Contains(searchText);
            query = query.Where(avc =>
                (avc.StringValue != null && EF.Functions.ILike(avc.StringValue, searchPattern))
                || (avc.UnresolvedReferenceValue != null && EF.Functions.ILike(avc.UnresolvedReferenceValue, searchPattern)));
        }

        // Counting scans every matching change rather than a window of them, so it is skipped entirely when the
        // caller already holds the total. Ordering cannot change how many changes match.
        int? totalCount = null;
        if (includeTotalCount)
            totalCount = await query.CountAsync();

        var items = await query
            // The id is the whole sort key, so it is already the total order Skip/Take windows need; there is no
            // second key that could tie.
            .OrderBy(avc => avc.Id)
            .Skip(offset)
            .Take(count)
            .Include(avc => avc.Attribute)
            .ToListAsync();

        return (items, totalCount);
    }

    /// <inheritdoc />
    public async Task<PagedResultSet<PendingExportAttributeValueChange>> GetAllPendingExportChangesPagedAsync(
        Guid pendingExportId,
        int page,
        int pageSize,
        string? searchText = null)
    {
        if (page < 1) page = 1;
        if (pageSize > 100) pageSize = 100;

        var offset = (page - 1) * pageSize;
        var (items, totalCount) = await QueryAllPendingExportChangesByRangeAsync(
            pendingExportId, offset, pageSize, searchText, includeTotalCount: true);

        return new PagedResultSet<PendingExportAttributeValueChange>
        {
            PageSize = pageSize,
            // The count was requested above, so it is always present here; paging cannot work without it.
            TotalResults = totalCount ?? throw new InvalidOperationException(
                "The paged Pending Export change read asked for the total match count and did not receive one."),
            CurrentPage = page,
            Results = items
        };
    }

    /// <inheritdoc />
    public async Task<RangeResultSet<PendingExportAttributeValueChange>> GetAllPendingExportChangesRangeAsync(
        Guid pendingExportId,
        int offset,
        int count,
        string? searchText = null,
        bool includeTotalCount = true)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count), "count must be a positive number");

        if (offset < 0)
            offset = 0;

        // The same window cap as the header range reads in this repository; see the constant's own comment.
        if (count > MaxHeaderWindowSize)
            count = MaxHeaderWindowSize;

        var (items, totalCount) = await QueryAllPendingExportChangesByRangeAsync(
            pendingExportId, offset, count, searchText, includeTotalCount);

        return new RangeResultSet<PendingExportAttributeValueChange>
        {
            Results = items,
            TotalResults = totalCount
        };
    }

    /// <summary>
    /// Shared core for the paged and range Pending Export attribute-change reads: one Pending Export's changes,
    /// optionally narrowed by a case-insensitive search over the attribute name and the change's value, ordered
    /// by attribute name and windowed by absolute <paramref name="offset"/> and <paramref name="count"/>,
    /// alongside the total match count (or null for that total when <paramref name="includeTotalCount"/> is
    /// false). Shared so the two reads can never disagree on which changes match; callers own input validation
    /// and clamping.
    /// </summary>
    private async Task<(List<PendingExportAttributeValueChange> Results, int? TotalResults)> QueryAllPendingExportChangesByRangeAsync(
        Guid pendingExportId,
        int offset,
        int count,
        string? searchText,
        bool includeTotalCount)
    {
        var query = Repository.Database.Set<PendingExportAttributeValueChange>()
            .Where(avc => avc.PendingExportId == pendingExportId);

        if (!string.IsNullOrWhiteSpace(searchText))
        {
            var searchPattern = LikePattern.Contains(searchText);
            query = query.Where(avc =>
                (avc.Attribute.Name != null && EF.Functions.ILike(avc.Attribute.Name, searchPattern))
                || (avc.StringValue != null && EF.Functions.ILike(avc.StringValue, searchPattern))
                || (avc.UnresolvedReferenceValue != null && EF.Functions.ILike(avc.UnresolvedReferenceValue, searchPattern)));
        }

        // Counting scans every matching change rather than a window of them, so it is skipped entirely when the
        // caller already holds the total. Ordering cannot change how many changes match.
        int? totalCount = null;
        if (includeTotalCount)
            totalCount = await query.CountAsync();

        var items = await query
            .OrderBy(avc => avc.Attribute.Name)
            // Deterministic tie-break: Skip/Take windows are only stable under a total order, and a
            // multi-valued attribute contributes several changes under one name.
            .ThenBy(avc => avc.Id)
            .Skip(offset)
            .Take(count)
            .Include(avc => avc.Attribute)
            .ToListAsync();

        return (items, totalCount);
    }

    /// <inheritdoc />
    public async Task<(PendingExport PendingExport, int ChangeCount)?> GetPendingExportHeaderByConnectedSystemObjectIdAsync(
        Guid connectedSystemObjectId)
    {
        var pendingExport = await Repository.Database.PendingExports
            .Include(pe => pe.ConnectedSystem)
            .Include(pe => pe.ConnectedSystemObject)
            .FirstOrDefaultAsync(pe => pe.ConnectedSystemObject != null && pe.ConnectedSystemObject.Id == connectedSystemObjectId);

        if (pendingExport == null)
            return null;

        var changeCount = await Repository.Database.Set<PendingExportAttributeValueChange>()
            .CountAsync(avc => avc.PendingExportId == pendingExport.Id);

        return (pendingExport, changeCount);
    }

    public async Task<ConnectedSystemObjectExportRuleSource?> GetConnectedSystemObjectExportRuleSourceAsync(Guid connectedSystemObjectId)
    {
        var source = await Repository.Database.ConnectedSystemObjects
            .AsNoTracking()
            .Where(cso => cso.Id == connectedSystemObjectId)
            .Select(cso => new ConnectedSystemObjectExportRuleSource
            {
                ConnectedSystemId = cso.ConnectedSystemId,
                ConnectedSystemObjectTypeId = cso.TypeId,
                MetaverseObjectTypeId = cso.MetaverseObject == null ? null : cso.MetaverseObject.Type.Id,
                JoinType = cso.JoinType,
                JoinMethod = cso.JoinMethod,
                JoinSyncRuleId = cso.JoinSyncRuleId,
                DateJoined = cso.DateJoined
            })
            .SingleOrDefaultAsync();

        if (source == null)
            return null;

        source.Coverage = await Repository.Database.ExportRuleCoverages
            .AsNoTracking()
            .Where(coverage => coverage.ConnectedSystemObjectId == connectedSystemObjectId)
            .Select(coverage => new ExportRuleCoverageEntry(coverage.SyncRuleId, coverage.Recorded))
            .ToListAsync();

        source.QueuedChangeType = await Repository.Database.PendingExports
            .AsNoTracking()
            .Where(pe => pe.ConnectedSystemObjectId == connectedSystemObjectId)
            .Select(pe => (PendingExportChangeType?)pe.ChangeType)
            .FirstOrDefaultAsync();

        return source;
    }

    public async Task<PendingExport?> GetPendingExportByConnectedSystemObjectIdAsync(Guid connectedSystemObjectId)
    {
        return await Repository.Database.PendingExports
            .AsSplitQuery()
            .Include(pe => pe.ConnectedSystem)
            .Include(pe => pe.ConnectedSystemObject)
                .ThenInclude(cso => cso!.AttributeValues)
                    .ThenInclude(av => av.Attribute)
            .Include(pe => pe.AttributeValueChanges)
                .ThenInclude(avc => avc.Attribute)
            .Include(pe => pe.SourceMetaverseObject)
                .ThenInclude(mvo => mvo!.AttributeValues)
                    .ThenInclude(av => av.Attribute)
            .FirstOrDefaultAsync(pe => pe.ConnectedSystemObject != null && pe.ConnectedSystemObject.Id == connectedSystemObjectId);
    }

    /// <inheritdoc />
    public async Task<PendingExport?> GetPendingExportLightweightByConnectedSystemObjectIdAsync(Guid connectedSystemObjectId)
    {
        // Lean Include shape for the merge-and-replace path (issue #986): only AttributeValueChanges
        // (with Attribute, needed by GetAttributeChangeMergeKey for single-vs-multi-valued dedup) are
        // loaded. Deliberately no ConnectedSystemObject.AttributeValues or SourceMetaverseObject.AttributeValues -
        // the merge logic in ExportEvaluationServer only reads Id and AttributeValueChanges off the
        // fetched PendingExport, but for a large group's CSO/MVO those value collections can run into
        // the hundreds of thousands of rows (see the heavy GetPendingExportByConnectedSystemObjectIdAsync
        // above, which this call site used before this fix).
        // The changes and their attributes are read on their own (GetPendingExportChangesAsync, #2884): Included, the
        // changes are reached through a join the planner answers by reading every change in the table once its statistics
        // say the table is empty, as they do after every Export; asked per object on the synchronisation path wherever
        // the batch prefetch has not answered first.
        var pendingExport = await WithChangesForTestDoubles(Repository.Database, Repository.Database.PendingExports)
            .FirstOrDefaultAsync(pe => pe.ConnectedSystemObjectId == connectedSystemObjectId);
        if (pendingExport == null)
            return null;

        var (changes, _) = await GetPendingExportChangesAsync(Repository.Database, [pendingExport.Id], tracking: null);
        AttachPendingExportChanges([pendingExport], changes);
        return pendingExport;
    }

    public async Task<Dictionary<Guid, PendingExport>> GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(IEnumerable<Guid> connectedSystemObjectIds)
    {
        var csoIdList = connectedSystemObjectIds.ToList();
        if (csoIdList.Count == 0)
            return new Dictionary<Guid, PendingExport>();

        // Lightweight query: only load AttributeValueChanges with Attribute (needed for reconciliation comparison).
        // Skip ConnectedSystemObject (caller already has CSOs in memory), ConnectedSystem, and SourceMetaverseObject.
        // AsNoTracking: every caller treats these as read-only snapshots (the deferred-export
        // reconciliation assumes it), and tracked Pending Exports on the worker's long-lived context
        // become a hazard once raw SQL deletes their rows (see DeletePendingExportsByConnectedSystemObjectIdsAsync).
        // This method only reads: previews call it, and a preview must change nothing.
        // The changes and their attributes are read on their own (GetPendingExportChangesAsync, #2884) rather than
        // Included through a join the planner answers by reading every change in the table once its statistics say the
        // table is empty, as they do after every Export. Asked once per synchronisation page, so that whole-table read was
        // paid page after page. One instance of each attribute, as the reconciliation pre-load below shares them.
        var pendingExports = await WithChangesForTestDoubles(Repository.Database, Repository.Database.PendingExports.AsNoTracking())
            .Where(pe => pe.ConnectedSystemObjectId != null && csoIdList.Contains(pe.ConnectedSystemObjectId.Value))
            .ToListAsync();
        if (pendingExports.Count > 0)
        {
            var (changes, _) = await GetPendingExportChangesAsync(Repository.Database, pendingExports.Select(pe => pe.Id),
                QueryTrackingBehavior.NoTracking);
            AttachPendingExportChanges(pendingExports, changes);
        }

        // Keyed by the FK property (no navigation needed); throws if two Pending Exports share a CSO.
        var result = BuildPendingExportsByCsoId(pendingExports, nameof(GetPendingExportsLightweightByConnectedSystemObjectIdsAsync));

        return result;
    }


    /// <summary>
    /// Pending Exports loaded per statement by <see cref="GetPendingExportsLightweightByConnectedSystemIdAsync"/>
    /// when the caller does not specify a chunk size. Sized so each statement completes comfortably
    /// inside the database's statement timeout: the Scale500k25kGroups confirming import (2026-07-19)
    /// showed a single statement loading 525K Pending Exports joined to 9.8M attribute value changes
    /// exceeds the 5 minute server-side statement_timeout.
    /// </summary>
    private const int PendingExportPreloadChunkSize = 50_000;

    public async Task<Dictionary<Guid, PendingExport>> GetPendingExportsLightweightByConnectedSystemIdAsync(int connectedSystemId, int? chunkSize = null)
    {
        // Loads ALL Pending Exports for this Connected System for whole-system reconciliation, in
        // bounded keyset-paginated chunks rather than one statement: a single collection-Include
        // query at Scale500k25kGroups joins 525K Pending Exports to 9.8M attribute value changes
        // and is killed by the server-side statement_timeout. Each chunk issues small statements:
        // a page of Pending Export headers (no Includes), then their value changes by
        // PendingExportId, with Attribute navigations stitched from a shared lookup rather than a
        // per-row Include (which under AsNoTracking would materialise a duplicate attribute
        // instance per value change).
        //
        // AsNoTracking throughout: callers only read the results (the reconciliation pre-load runs
        // on a background context that is disposed immediately, which already detached these
        // entities), and this method only reads (it never deletes, so nothing here needs detaching).
        var effectiveChunkSize = chunkSize ?? PendingExportPreloadChunkSize;
        if (effectiveChunkSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(chunkSize), chunkSize, "Chunk size must be positive.");

        var pendingExports = new List<PendingExport>();
        var attributesById = new Dictionary<int, ConnectedSystemObjectTypeAttribute>();
        var lastPendingExportId = Guid.Empty;

        while (true)
        {
            var page = await Repository.Database.PendingExports
                .AsNoTracking()
                .Where(pe => pe.ConnectedSystemId == connectedSystemId && pe.ConnectedSystemObjectId != null &&
                             pe.Id.CompareTo(lastPendingExportId) > 0)
                .OrderBy(pe => pe.Id)
                .Take(effectiveChunkSize)
                .ToListAsync();

            if (page.Count == 0)
                break;
            lastPendingExportId = page[^1].Id;

            var pageIds = page.Select(pe => (Guid?)pe.Id).ToArray();
            var valueChanges = await Repository.Database.PendingExportAttributeValueChanges
                .AsNoTracking()
                .Where(avc => pageIds.Contains(avc.PendingExportId))
                .ToListAsync();

            // Stitch Attribute navigations from a shared lookup, fetching only attributes not seen
            // in earlier chunks (the same few attributes repeat across millions of value changes).
            var missingAttributeIds = valueChanges
                .Select(avc => avc.AttributeId)
                .Distinct()
                .Where(id => !attributesById.ContainsKey(id))
                .ToList();
            if (missingAttributeIds.Count > 0)
            {
                var fetchedAttributes = await Repository.Database.ConnectedSystemAttributes
                    .AsNoTracking()
                    .Where(a => missingAttributeIds.Contains(a.Id))
                    .ToListAsync();
                foreach (var attribute in fetchedAttributes)
                    attributesById[attribute.Id] = attribute;
            }

            foreach (var valueChange in valueChanges.Where(avc => attributesById.ContainsKey(avc.AttributeId)))
                valueChange.Attribute = attributesById[valueChange.AttributeId];

            var valueChangesByPendingExportId = valueChanges
                .Where(avc => avc.PendingExportId.HasValue)
                .GroupBy(avc => avc.PendingExportId!.Value)
                .ToDictionary(g => g.Key, g => new ReferenceIndexedList<PendingExportAttributeValueChange>(g));

            foreach (var pe in page.Where(pe => valueChangesByPendingExportId.ContainsKey(pe.Id)))
                pe.AttributeValueChanges = valueChangesByPendingExportId[pe.Id];

            pendingExports.AddRange(page);
        }

        // Checked across the whole accumulated result, not per chunk: a duplicate may span two chunks.
        var result = BuildPendingExportsByCsoId(pendingExports, nameof(GetPendingExportsLightweightByConnectedSystemIdAsync));

        return result;
    }

    /// <summary>
    /// Keys Pending Exports by their Connected System Object. The unique index on ConnectedSystemObjectId means two
    /// Pending Exports for one object cannot exist in a healthy database; if they do, the data integrity is already
    /// broken and choosing one silently would hide it, so this logs an error and throws, leaving the rows for an
    /// administrator to inspect (#3196). Never writes: the callers are reads, which previews use.
    /// </summary>
    /// <param name="pendingExports">Every Pending Export fetched, across all chunks.</param>
    /// <param name="callerName">The calling method, named in the log and the exception message.</param>
    /// <exception cref="DuplicatePendingExportException">Two Pending Exports share a Connected System Object.</exception>
    private static Dictionary<Guid, PendingExport> BuildPendingExportsByCsoId(IEnumerable<PendingExport> pendingExports, string callerName)
    {
        var result = new Dictionary<Guid, PendingExport>();

        foreach (var pe in pendingExports.Where(pe => pe.ConnectedSystemObjectId != null))
        {
            var csoId = pe.ConnectedSystemObjectId!.Value;
            if (result.TryGetValue(csoId, out var existing))
            {
                Log.Error("{Method}: duplicate Pending Exports for Connected System Object {CsoId}: {FirstId} and {SecondId}",
                    callerName, csoId, existing.Id, pe.Id);
                throw new DuplicatePendingExportException(
                    $"{callerName}: more than one Pending Export exists for Connected System Object {csoId} (Pending Exports {existing.Id} and {pe.Id}). " +
                    "At most one is allowed; the database has been left unchanged.");
            }

            result[csoId] = pe;
        }

        return result;
    }

    public async Task<HashSet<Guid>> GetCsoIdsWithPendingExportsByConnectedSystemAsync(int connectedSystemId)
    {
        var csoIdsWithExports = await Repository.Database.PendingExports
            .Where(pe => pe.ConnectedSystemId == connectedSystemId && pe.ConnectedSystemObjectId != null)
            .Select(pe => pe.ConnectedSystemObjectId!.Value)
            .Distinct()
            .ToListAsync();

        return csoIdsWithExports.ToHashSet();
    }

    public async Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByMetaverseObjectIdAsync(Guid metaverseObjectId)
    {
        return await Repository.Database.ConnectedSystemObjects
            // The password channel hands each account to its Connector, which may decide by its Object Type (the Entra
            // ID Connector sets a password only on a user).
            .Include(cso => cso.Type)
            .Include(cso => cso.AttributeValues)
                .ThenInclude(av => av.Attribute)
            .Where(cso => cso.MetaverseObjectId == metaverseObjectId)
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsCoreByMetaverseObjectIdAsync(Guid metaverseObjectId)
    {
        return await Repository.Database.ConnectedSystemObjects
            .AsNoTracking()
            .Include(cso => cso.Type)
            .Include(cso => cso.ConnectedSystem)
            // Only the identifying values: a group object can carry thousands of member values, and the
            // Connections tab shows the external id and nothing else from the attribute graph. Filtering on
            // the value's own Attribute navigation translates; filtering on the parent CSO's columns does
            // not (see GetConnectedSystemObjectsForMvoDeletionAsync), which is why the flags are used.
            .Include(cso => cso.AttributeValues.Where(av => av.Attribute.IsExternalId || av.Attribute.IsSecondaryExternalId))
                .ThenInclude(av => av.Attribute)
            .Where(cso => cso.MetaverseObjectId == metaverseObjectId)
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsCoreByMetaverseObjectIdsAsync(IReadOnlyCollection<Guid> metaverseObjectIds)
    {
        if (metaverseObjectIds.Count == 0)
            return [];

        // As the single-object read above, only the values that identify an object, plus the ones that name it, so each
        // joined object reads as the rest of the portal names it (ConnectedSystemObject.Name) rather than by its id alone.
        var nameAttributes = ObjectNaming.ConnectedSystemNameAttributes.Select(n => n.ToLowerInvariant()).ToList();
        return await Repository.Database.ConnectedSystemObjects
            .AsNoTracking()
            .Include(cso => cso.Type)
            .Include(cso => cso.ConnectedSystem)
            .Include(cso => cso.AttributeValues.Where(av =>
                    av.Attribute.IsExternalId || av.Attribute.IsSecondaryExternalId || nameAttributes.Contains(av.Attribute.Name.ToLower())))
                .ThenInclude(av => av.Attribute)
            .Where(cso => cso.MetaverseObjectId != null && metaverseObjectIds.Contains(cso.MetaverseObjectId.Value))
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<HashSet<Guid>> GetExistingConnectedSystemObjectIdsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        if (connectedSystemObjectIds.Count == 0)
            return [];

        return (await Repository.Database.ConnectedSystemObjects
            .AsNoTracking()
            .Where(cso => connectedSystemObjectIds.Contains(cso.Id))
            .Select(cso => cso.Id)
            .ToListAsync()).ToHashSet();
    }

    /// <inheritdoc />
    public async Task<List<SyncRule>> GetSyncRulesForScopingExplanationAsync(int metaverseObjectTypeId)
    {
        // A projection rather than includes: the page needs a few columns of the rule, its Connected System and its
        // object type, not their graphs (a Connected System carries its settings and Connector).
        var rules = await Repository.Database.SyncRules
            .AsNoTracking()
            .Where(sr => sr.MetaverseObjectTypeId == metaverseObjectTypeId && sr.Enabled)
            .OrderBy(sr => sr.Name)
            .Select(sr => new SyncRule
            {
                Id = sr.Id,
                Name = sr.Name,
                Direction = sr.Direction,
                Enabled = sr.Enabled,
                ConnectedSystemId = sr.ConnectedSystemId,
                ConnectedSystem = new ConnectedSystem { Id = sr.ConnectedSystem.Id, Name = sr.ConnectedSystem.Name, Status = sr.ConnectedSystem.Status },
                ConnectedSystemObjectTypeId = sr.ConnectedSystemObjectTypeId,
                ConnectedSystemObjectType = new ConnectedSystemObjectType { Id = sr.ConnectedSystemObjectType.Id, Name = sr.ConnectedSystemObjectType.Name },
                MetaverseObjectTypeId = sr.MetaverseObjectTypeId,
                ProvisionToConnectedSystem = sr.ProvisionToConnectedSystem
            })
            .ToListAsync();

        await SyncRuleScopingTreeLoader.LoadAsync(Repository.Database, rules, asTrackingRequested: false);
        return rules;
    }

    /// <inheritdoc />
    public async Task<List<ConnectedSystemObjectAttributeValue>> GetConnectedSystemObjectAttributeValuesAsync(
        IReadOnlyCollection<Guid> connectedSystemObjectIds, IReadOnlyCollection<int>? attributeIds)
    {
        if (connectedSystemObjectIds.Count == 0 || attributeIds is { Count: 0 })
            return [];

        var csoIds = connectedSystemObjectIds.ToList();
        var allAttributes = attributeIds == null;
        var attributeIdList = attributeIds?.ToList() ?? [];

        // Unordered, as synchronisation's own loads are: scoping compares an attribute's first value as the database
        // returns it (#1923).
        var rows = await Repository.Database.ConnectedSystemObjectAttributeValues
            .AsNoTracking()
            .Where(av => csoIds.Contains(av.ConnectedSystemObject.Id) && (allAttributes || attributeIdList.Contains(av.AttributeId)))
            .Select(av => new
            {
                av.Id,
                ConnectedSystemObjectId = av.ConnectedSystemObject.Id,
                av.AttributeId,
                av.StringValue,
                av.IntValue,
                av.LongValue,
                av.DecimalValue,
                av.DateTimeValue,
                av.BoolValue,
                av.GuidValue
            })
            .ToListAsync();

        return rows.Select(r => new ConnectedSystemObjectAttributeValue
        {
            Id = r.Id,
            ConnectedSystemObject = new ConnectedSystemObject { Id = r.ConnectedSystemObjectId },
            AttributeId = r.AttributeId,
            StringValue = r.StringValue,
            IntValue = r.IntValue,
            LongValue = r.LongValue,
            DecimalValue = r.DecimalValue,
            DateTimeValue = BulkSqlHelpers.CanonicalDate(r.DateTimeValue),
            BoolValue = r.BoolValue,
            GuidValue = r.GuidValue
        }).ToList();
    }

    /// <inheritdoc />
    public async Task<List<JoinHistoryEntry>> GetJoinHistoryAsync(
        IReadOnlyCollection<Guid> connectedSystemObjectIds, IReadOnlyDictionary<Guid, Guid> pendingProvisioningQueuedBy)
    {
        var history = new List<JoinHistoryEntry>();
        if (connectedSystemObjectIds.Count == 0)
            return history;

        var csoIds = connectedSystemObjectIds.ToList();
        var db = Repository.Database;

        // Projections and inbound joins are recorded against the object itself (the item's indexed object id). A
        // projection's root outcome names the projecting rule; an inbound join's names none.
        var joinItems = await db.ActivityRunProfileExecutionItems
            .AsNoTracking()
            .Where(rpei => rpei.ConnectedSystemObjectId != null && csoIds.Contains(rpei.ConnectedSystemObjectId.Value)
                && (rpei.ObjectChangeType == ObjectChangeType.Projected || rpei.ObjectChangeType == ObjectChangeType.Joined))
            .Select(rpei => new
            {
                rpei.Id,
                ConnectedSystemObjectId = rpei.ConnectedSystemObjectId!.Value,
                rpei.ObjectChangeType,
                rpei.ActivityId,
                rpei.Activity.Created,
                rpei.Activity.TotalActivityTime,
                ProjectingRule = rpei.SyncOutcomes
                    .Where(o => o.ParentSyncOutcomeId == null && o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.Projected)
                    .Select(o => new { o.SyncRuleId, o.SyncRuleName })
                    .FirstOrDefault()
            })
            .ToListAsync();

        history.AddRange(joinItems.Select(item => new JoinHistoryEntry
        {
            ConnectedSystemObjectId = item.ConnectedSystemObjectId,
            JoinType = item.ObjectChangeType == ObjectChangeType.Projected
                ? ConnectedSystemObjectJoinType.Projected
                : ConnectedSystemObjectJoinType.Joined,
            ActivityId = item.ActivityId,
            ActivityCreated = item.Created,
            ActivityDuration = item.TotalActivityTime,
            RunProfileExecutionItemId = item.Id,
            SyncRuleId = item.ProjectingRule?.SyncRuleId,
            SyncRuleName = item.ProjectingRule?.SyncRuleName
        }));

        // A provisioned object's join was made by the synchronisation that staged its creation. Once exported, the
        // export's item carries a causal edge back to that synchronisation's item, naming the provisioning rule.
        var provisioningEdges = await (
                from export in db.ActivityRunProfileExecutionItems.AsNoTracking()
                join edge in db.CausalEdges.AsNoTracking() on export.Id equals edge.EffectRunProfileExecutionItemId
                join cause in db.ActivityRunProfileExecutionItems.AsNoTracking() on edge.CauseRunProfileExecutionItemId equals cause.Id
                where export.ConnectedSystemObjectId != null && csoIds.Contains(export.ConnectedSystemObjectId.Value)
                    && edge.ReasonCode == CausalReasonCode.ExportCreateStaged
                select new
                {
                    ConnectedSystemObjectId = export.ConnectedSystemObjectId!.Value,
                    cause.Id,
                    cause.ActivityId,
                    cause.Activity.Created,
                    cause.Activity.TotalActivityTime,
                    edge.SyncRuleId,
                    edge.SyncRuleName
                })
            .ToListAsync();

        history.AddRange(provisioningEdges.Select(edge => new JoinHistoryEntry
        {
            ConnectedSystemObjectId = edge.ConnectedSystemObjectId,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            ActivityId = edge.ActivityId,
            ActivityCreated = edge.Created,
            ActivityDuration = edge.TotalActivityTime,
            RunProfileExecutionItemId = edge.Id,
            SyncRuleId = edge.SyncRuleId,
            SyncRuleName = edge.SyncRuleName
        }));

        // Before the export, the Pending Export's queueing item is the synchronisation that staged the creation; the
        // caller already holds the Pending Export and so the rule, and needs only the item's Activity.
        if (pendingProvisioningQueuedBy.Count > 0)
        {
            var queueingItemIds = pendingProvisioningQueuedBy.Values.Distinct().ToList();
            var queueingItems = await db.ActivityRunProfileExecutionItems
                .AsNoTracking()
                .Where(rpei => queueingItemIds.Contains(rpei.Id))
                .Select(rpei => new { rpei.Id, rpei.ActivityId, rpei.Activity.Created, rpei.Activity.TotalActivityTime })
                .ToDictionaryAsync(rpei => rpei.Id);

            history.AddRange(pendingProvisioningQueuedBy
                .Where(p => queueingItems.ContainsKey(p.Value))
                .Select(p => (CsoId: p.Key, Item: queueingItems[p.Value]))
                .Select(p => new JoinHistoryEntry
                {
                    ConnectedSystemObjectId = p.CsoId,
                    JoinType = ConnectedSystemObjectJoinType.Provisioned,
                    ActivityId = p.Item.ActivityId,
                    ActivityCreated = p.Item.Created,
                    ActivityDuration = p.Item.TotalActivityTime,
                    RunProfileExecutionItemId = p.Item.Id
                }));
        }

        return history;
    }

    public async Task<ConnectedSystemObject?> GetConnectedSystemObjectByMetaverseObjectIdAsync(Guid metaverseObjectId, int connectedSystemId)
    {
        return await Repository.Database.ConnectedSystemObjects
            .Include(cso => cso.AttributeValues)
                .ThenInclude(av => av.Attribute)
            .FirstOrDefaultAsync(cso => cso.MetaverseObjectId == metaverseObjectId && cso.ConnectedSystemId == connectedSystemId);
    }

    /// <summary>
    /// Per Metaverse Object joined to an object in the Connected System, that object's id and the anchor
    /// a reference to it is written as: the value of its secondary external ID where it holds one (the
    /// DN for LDAP), otherwise its primary external ID's; the same preference
    /// <see cref="ReferenceAnchorSummary.Of"/> applies to an object in hand. Raw SQL into a Summary
    /// DTO: the export's deferred pass resolves every member of every deferred group against this, and
    /// loading the full objects for it (every attribute value, into the change tracker) took 57 seconds
    /// and most of the worker's memory for 750,000 referenced objects.
    /// </summary>
    public async Task<Dictionary<Guid, ReferenceAnchorSummary>> GetReferenceAnchorsByMetaverseObjectIdsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds, int connectedSystemId)
    {
        var result = new Dictionary<Guid, ReferenceAnchorSummary>();
        if (metaverseObjectIds.Count == 0)
            return result;

        // One object per Metaverse Object and Connected System (IX_ConnectedSystemObjects_ConnectedSystemId_MetaverseObjectId_U),
        // and its anchor value row: the secondary external ID's first, then the primary's.
        const string sql = """
            SELECT cso."MetaverseObjectId", cso."Id",
                   anchor."StringValue", anchor."GuidValue", anchor."IntValue", anchor."LongValue", anchor."DecimalValue",
                   COALESCE(anchor."IsSecondaryExternalId", false)
            FROM "ConnectedSystemObjects" cso
            LEFT JOIN LATERAL (
                SELECT av."StringValue", av."GuidValue", av."IntValue", av."LongValue", av."DecimalValue", attr."IsSecondaryExternalId"
                FROM "ConnectedSystemObjectAttributeValues" av
                JOIN "ConnectedSystemAttributes" attr ON attr."Id" = av."AttributeId"
                WHERE av."ConnectedSystemObjectId" = cso."Id"
                  AND (attr."IsSecondaryExternalId" OR attr."IsExternalId")
                ORDER BY attr."IsSecondaryExternalId" DESC, av."Id"
                LIMIT 1
            ) anchor ON true
            WHERE cso."ConnectedSystemId" = @connectedSystemId
              AND cso."MetaverseObjectId" = ANY(@metaverseObjectIds)
            """;

        var npgsqlConn = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(npgsqlConn);
        var npgsqlTx = (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction();

        await using var command = new NpgsqlCommand(sql, npgsqlConn, npgsqlTx);
        command.Parameters.Add(new NpgsqlParameter("connectedSystemId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = connectedSystemId });
        command.Parameters.Add(new NpgsqlParameter("metaverseObjectIds", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid)
            { Value = metaverseObjectIds.ToArray() });

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            // Rendered through the one rule every anchor is written by (typed slots, canonical decimals).
            var anchorValue = new ConnectedSystemObjectAttributeValue
            {
                StringValue = reader.IsDBNull(2) ? null : reader.GetString(2),
                GuidValue = reader.IsDBNull(3) ? null : reader.GetGuid(3),
                IntValue = reader.IsDBNull(4) ? null : reader.GetInt32(4),
                LongValue = reader.IsDBNull(5) ? null : reader.GetInt64(5),
                DecimalValue = reader.IsDBNull(6) ? null : reader.GetDecimal(6)
            };
            result[reader.GetGuid(0)] = new ReferenceAnchorSummary(reader.GetGuid(1), anchorValue.ToReferenceValueString(), reader.GetBoolean(7));
        }

        return result;
    }

    /// <summary>
    /// Batch loads all Connected System Objects that are joined to Metaverse Objects, grouped by target Connected System.
    /// Uses a single database query to load all CSOs for the target systems, then builds a lookup dictionary.
    /// </summary>
    public async Task<Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>> GetConnectedSystemObjectsByTargetSystemsAsync(IEnumerable<int> targetConnectedSystemIds)
    {
        var systemIds = targetConnectedSystemIds.ToList();
        if (systemIds.Count == 0)
            return new Dictionary<(Guid, int), ConnectedSystemObject>();

        // AsNoTracking: these entities are used for read-only cache lookups during export evaluation.
        // They are never modified via SaveChanges — any CSO mutations go through separate batch methods.
        var csos = await Repository.Database.ConnectedSystemObjects
            .Where(cso => cso.MetaverseObjectId.HasValue && systemIds.Contains(cso.ConnectedSystemId))
            .ToListAsync();

        return csos
            .Where(cso => cso.MetaverseObjectId.HasValue)
            .ToDictionary(
                cso => (cso.MetaverseObjectId!.Value, cso.ConnectedSystemId),
                cso => cso);
    }

    /// <summary>
    /// Gets CSOs joined to specific MVOs within the specified target Connected Systems.
    /// Used for per-page export evaluation cache refresh — loads only CSOs relevant to the current page.
    /// </summary>
    public async Task<Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>> GetConnectedSystemObjectsByMvoIdsAndTargetSystemsAsync(
        IEnumerable<Guid> mvoIds, IEnumerable<int> targetConnectedSystemIds)
    {
        var mvoIdList = mvoIds.ToList();
        var systemIds = targetConnectedSystemIds.ToList();
        if (mvoIdList.Count == 0 || systemIds.Count == 0)
            return new Dictionary<(Guid, int), ConnectedSystemObject>();

        var csos = await Repository.Database.ConnectedSystemObjects
            .Where(cso => cso.MetaverseObjectId.HasValue
                && mvoIdList.Contains(cso.MetaverseObjectId.Value)
                && systemIds.Contains(cso.ConnectedSystemId))
            .ToListAsync();

        return csos
            .Where(cso => cso.MetaverseObjectId.HasValue)
            .ToDictionary(
                cso => (cso.MetaverseObjectId!.Value, cso.ConnectedSystemId),
                cso => cso);
    }

    /// <summary>
    /// Batch loads CSO attribute values for the specified CSO IDs.
    /// Used for per-page caching during export evaluation to enable no-net-change detection.
    /// </summary>
    public async Task<List<ConnectedSystemObjectAttributeValue>> GetCsoAttributeValuesByCsoIdsAsync(IEnumerable<Guid> csoIds)
    {
        var ids = csoIds.ToList();
        if (ids.Count == 0)
            return [];

        // AsNoTracking: these entities are used for read-only no-net-change detection during export evaluation.
        // They are never modified via SaveChanges.
        return await Repository.Database.ConnectedSystemObjectAttributeValues
            .Include(av => av.ConnectedSystemObject)
            .Include(av => av.Attribute)
            .Include(av => av.ReferenceValue) // Include referenced CSO for no-net-change detection on reference attributes
            .Where(av => ids.Contains(av.ConnectedSystemObject.Id))
            .ToListAsync();
    }

    /// <summary>
    /// Export matching's lookup (#2052) for a single Object Matching Rule: finds every unjoined,
    /// Normal-status Connected System Object of the given type whose named attribute equals one of the
    /// given values, in one query, for one Metaverse Object's values or a whole page's.
    /// </summary>
    /// <remarks>
    /// Raw Npgsql per the Worker Hot Path rule in <c>src/CLAUDE.md</c>: a read-side SELECT projection,
    /// so exempt from the raw-SQL BulkColumns rule. <c>unnest(@values)</c> turns the typed array
    /// parameter into a row set so a single query can look up every value at once.
    /// </remarks>
    public async Task<IReadOnlyList<(object Value, Guid ConnectedSystemObjectId)>> GetExportMatchCandidateIdsAsync(
        int connectedSystemId,
        int connectedSystemObjectTypeId,
        string connectedSystemAttributeName,
        AttributeDataType dataType,
        bool caseSensitive,
        IReadOnlyCollection<object> values)
    {
        var rows = await QueryExportMatchesAsync(connectedSystemId, connectedSystemObjectTypeId, connectedSystemAttributeName, dataType, caseSensitive, values, joined: false);
        return rows.ConvertAll(row => (row.Value, row.ConnectedSystemObjectId));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(object Value, Guid ConnectedSystemObjectId, int MetaverseObjectTypeId)>> GetExportMatchJoinedObjectsAsync(
        int connectedSystemId,
        int connectedSystemObjectTypeId,
        string connectedSystemAttributeName,
        AttributeDataType dataType,
        bool caseSensitive,
        IReadOnlyCollection<object> values)
    {
        var rows = await QueryExportMatchesAsync(connectedSystemId, connectedSystemObjectTypeId, connectedSystemAttributeName, dataType, caseSensitive, values, joined: true);
        return rows.ConvertAll(row => (row.Value, row.ConnectedSystemObjectId, row.MetaverseObjectTypeId!.Value));
    }

    /// <summary>
    /// The one query behind <see cref="GetExportMatchCandidateIdsAsync"/> and <see cref="GetExportMatchJoinedObjectsAsync"/>,
    /// so the two cannot compare a value differently.
    /// </summary>
    private async Task<List<(object Value, Guid ConnectedSystemObjectId, int? MetaverseObjectTypeId)>> QueryExportMatchesAsync(
        int connectedSystemId,
        int connectedSystemObjectTypeId,
        string connectedSystemAttributeName,
        AttributeDataType dataType,
        bool caseSensitive,
        IReadOnlyCollection<object> values,
        bool joined)
    {
        if (values.Count == 0)
            return [];

        object valuesArray;
        NpgsqlTypes.NpgsqlDbType elementType;
        string comparisonPredicate;

        switch (dataType)
        {
            case AttributeDataType.Text:
                valuesArray = values.Cast<string>().ToArray();
                elementType = NpgsqlTypes.NpgsqlDbType.Text;
                // Exact equality either way: case-insensitive uses lower() on both sides rather than
                // ILIKE, so %, _ and \ in a value never act as wildcards (matches the per-object fix).
                comparisonPredicate = caseSensitive
                    ? """av."StringValue" = v.input"""
                    : """lower(av."StringValue") = lower(v.input)""";
                break;
            case AttributeDataType.Number:
                valuesArray = values.Cast<int>().ToArray();
                elementType = NpgsqlTypes.NpgsqlDbType.Integer;
                comparisonPredicate = """av."IntValue" = v.input""";
                break;
            case AttributeDataType.LongNumber:
                valuesArray = values.Cast<long>().ToArray();
                elementType = NpgsqlTypes.NpgsqlDbType.Bigint;
                comparisonPredicate = """av."LongValue" = v.input""";
                break;
            case AttributeDataType.Decimal:
                valuesArray = values.Cast<decimal>().ToArray();
                elementType = NpgsqlTypes.NpgsqlDbType.Numeric;
                comparisonPredicate = """av."DecimalValue" = v.input""";
                break;
            case AttributeDataType.Guid:
                valuesArray = values.Cast<Guid>().ToArray();
                elementType = NpgsqlTypes.NpgsqlDbType.Uuid;
                comparisonPredicate = """av."GuidValue" = v.input""";
                break;
            default:
                throw new ArgumentException($"Attribute type {dataType} is not supported for export match candidate lookup.", nameof(dataType));
        }

        var typeColumn = joined ? """, mvo."TypeId" AS "MetaverseObjectTypeId" """ : string.Empty;
        var joinPredicate = joined
            ? """JOIN "MetaverseObjects" mvo ON mvo."Id" = cso."MetaverseObjectId" """
            : string.Empty;
        var unjoinedPredicate = joined ? string.Empty : """AND cso."MetaverseObjectId" IS NULL""";
        var sql = $"""
            SELECT DISTINCT v.input AS "Value", cso."Id" AS "ConnectedSystemObjectId"{typeColumn}
            FROM unnest(@values) AS v(input)
            JOIN "ConnectedSystemObjectAttributeValues" av ON {comparisonPredicate}
            JOIN "ConnectedSystemAttributes" attr ON attr."Id" = av."AttributeId" AND attr."Name" = @attributeName
            JOIN "ConnectedSystemObjects" cso ON cso."Id" = av."ConnectedSystemObjectId"
            {joinPredicate}
            WHERE cso."ConnectedSystemId" = @connectedSystemId
              AND cso."TypeId" = @connectedSystemObjectTypeId
              {unjoinedPredicate}
              AND cso."Status" = @status
            ORDER BY v.input, cso."Id"
            """;

        var npgsqlConn = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(npgsqlConn);
        var npgsqlTx = (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction();

        await using var command = new NpgsqlCommand(sql, npgsqlConn, npgsqlTx);
        command.Parameters.Add(new NpgsqlParameter("values", NpgsqlTypes.NpgsqlDbType.Array | elementType) { Value = valuesArray });
        command.Parameters.Add(new NpgsqlParameter("attributeName", NpgsqlTypes.NpgsqlDbType.Text) { Value = connectedSystemAttributeName });
        command.Parameters.Add(new NpgsqlParameter("connectedSystemId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = connectedSystemId });
        command.Parameters.Add(new NpgsqlParameter("connectedSystemObjectTypeId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = connectedSystemObjectTypeId });
        command.Parameters.Add(new NpgsqlParameter("status", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (int)ConnectedSystemObjectStatus.Normal });

        var results = new List<(object Value, Guid ConnectedSystemObjectId, int? MetaverseObjectTypeId)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            object value = dataType switch
            {
                AttributeDataType.Text => reader.GetString(0),
                AttributeDataType.Number => reader.GetInt32(0),
                AttributeDataType.LongNumber => reader.GetInt64(0),
                AttributeDataType.Decimal => reader.GetDecimal(0),
                AttributeDataType.Guid => reader.GetGuid(0),
                _ => throw new ArgumentException($"Attribute type {dataType} is not supported for export match candidate lookup.", nameof(dataType))
            };
            results.Add((value, reader.GetGuid(1), joined ? reader.GetInt32(2) : null));
        }

        return results;
    }

    /// <inheritdoc />
    public IAsyncEnumerable<(Guid ConnectedSystemObjectId, IReadOnlyList<ConnectedSystemObjectAttributeValue> Values)> StreamUnjoinedConnectedSystemObjectValues(
        int connectedSystemId, int connectedSystemObjectTypeId, IReadOnlyCollection<int> attributeIds) =>
        StreamExportMatchValuesAsync(connectedSystemId, connectedSystemObjectTypeId, attributeIds, joinedToOtherThanTypeId: null);

    /// <inheritdoc />
    public IAsyncEnumerable<(Guid ConnectedSystemObjectId, IReadOnlyList<ConnectedSystemObjectAttributeValue> Values)> StreamConnectedSystemObjectValuesJoinedToOtherTypes(
        int connectedSystemId, int connectedSystemObjectTypeId, IReadOnlyCollection<int> attributeIds, int metaverseObjectTypeId) =>
        StreamExportMatchValuesAsync(connectedSystemId, connectedSystemObjectTypeId, attributeIds, metaverseObjectTypeId);

    /// <summary>
    /// The stream behind <see cref="StreamUnjoinedConnectedSystemObjectValues"/> (a null type) and
    /// <see cref="StreamConnectedSystemObjectValuesJoinedToOtherTypes"/>.
    /// </summary>
    /// <remarks>
    /// Raw Npgsql per the Worker Hot Path rule in <c>src/CLAUDE.md</c>: a read-side projection streamed from one query,
    /// so exempt from the raw-SQL BulkColumns rule. The left join keeps objects holding none of the attributes; values
    /// are ordered within an object by id so a multi-valued attribute reads the same way every run.
    /// </remarks>
    private async IAsyncEnumerable<(Guid ConnectedSystemObjectId, IReadOnlyList<ConnectedSystemObjectAttributeValue> Values)> StreamExportMatchValuesAsync(
        int connectedSystemId, int connectedSystemObjectTypeId, IReadOnlyCollection<int> attributeIds, int? joinedToOtherThanTypeId)
    {
        var joinPredicate = joinedToOtherThanTypeId.HasValue
            ? """EXISTS (SELECT 1 FROM "MetaverseObjects" mvo WHERE mvo."Id" = cso."MetaverseObjectId" AND mvo."TypeId" <> @metaverseObjectTypeId)"""
            : """cso."MetaverseObjectId" IS NULL""";
        var sql = $"""
            SELECT cso."Id", av."Id", av."AttributeId", av."StringValue", av."IntValue", av."LongValue", av."DecimalValue",
                   av."DateTimeValue", av."BoolValue", av."GuidValue", av."ByteValue", av."ReferenceValueId",
                   av."UnresolvedReferenceValue"
            FROM "ConnectedSystemObjects" cso
            LEFT JOIN "ConnectedSystemObjectAttributeValues" av
                ON av."ConnectedSystemObjectId" = cso."Id" AND av."AttributeId" = ANY(@attributeIds)
            WHERE cso."ConnectedSystemId" = @connectedSystemId
              AND cso."TypeId" = @connectedSystemObjectTypeId
              AND {joinPredicate}
              AND cso."Status" = @status
            ORDER BY cso."Id", av."Id"
            """;

        var npgsqlConn = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(npgsqlConn);
        var npgsqlTx = (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction();

        await using var command = new NpgsqlCommand(sql, npgsqlConn, npgsqlTx);
        command.Parameters.Add(new NpgsqlParameter("attributeIds", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Integer) { Value = attributeIds.ToArray() });
        command.Parameters.Add(new NpgsqlParameter("connectedSystemId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = connectedSystemId });
        command.Parameters.Add(new NpgsqlParameter("connectedSystemObjectTypeId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = connectedSystemObjectTypeId });
        command.Parameters.Add(new NpgsqlParameter("status", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (int)ConnectedSystemObjectStatus.Normal });
        if (joinedToOtherThanTypeId.HasValue)
            command.Parameters.Add(new NpgsqlParameter("metaverseObjectTypeId", NpgsqlTypes.NpgsqlDbType.Integer) { Value = joinedToOtherThanTypeId.Value });

        await using var reader = await command.ExecuteReaderAsync();
        Guid? currentId = null;
        var values = new List<ConnectedSystemObjectAttributeValue>();
        while (await reader.ReadAsync())
        {
            var id = reader.GetGuid(0);
            if (currentId != id)
            {
                if (currentId.HasValue)
                    yield return (currentId.Value, values);
                currentId = id;
                values = [];
            }

            if (reader.IsDBNull(1))
                continue;

            values.Add(new ConnectedSystemObjectAttributeValue
            {
                Id = reader.GetGuid(1),
                AttributeId = reader.GetInt32(2),
                StringValue = reader.IsDBNull(3) ? null : reader.GetString(3),
                IntValue = reader.IsDBNull(4) ? null : reader.GetInt32(4),
                LongValue = reader.IsDBNull(5) ? null : reader.GetInt64(5),
                DecimalValue = reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                DateTimeValue = reader.IsDBNull(7) ? null : DateTimeAttributeValue.ToCanonical(reader.GetDateTime(7)),
                BoolValue = reader.IsDBNull(8) ? null : reader.GetBoolean(8),
                GuidValue = reader.IsDBNull(9) ? null : reader.GetGuid(9),
                ByteValue = reader.IsDBNull(10) ? null : reader.GetFieldValue<byte[]>(10),
                ReferenceValueId = reader.IsDBNull(11) ? null : reader.GetGuid(11),
                ReferenceValue = reader.IsDBNull(11) ? null : new ConnectedSystemObject { Id = reader.GetGuid(11) },
                UnresolvedReferenceValue = reader.IsDBNull(12) ? null : reader.GetString(12)
            });
        }

        if (currentId.HasValue)
            yield return (currentId.Value, values);
    }

    /// <summary>
    /// Hydrates a single export-matching candidate found by <see cref="GetExportMatchCandidateIdsAsync"/>.
    /// Tracked (not <c>AsNoTracking</c>), so a caller can fix up the tracked instance after an atomic claim.
    /// </summary>
    public async Task<ConnectedSystemObject?> GetConnectedSystemObjectForExportMatchAsync(Guid connectedSystemObjectId)
    {
        return await Repository.Database.ConnectedSystemObjects
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.Attribute)
            .Where(cso => cso.Id == connectedSystemObjectId &&
                          cso.MetaverseObjectId == null &&
                          cso.Status == ConnectedSystemObjectStatus.Normal)
            .SingleOrDefaultAsync();
    }
    #endregion

    #region Synchronisation Rules
    public async Task<List<AttributeReaderCandidate>> GetAttributeReaderCandidatesAsync()
    {
        var db = Repository.Database;
        var rules = await db.SyncRules.AsNoTracking()
            .Select(r => new { r.Id, r.Name, r.ConnectedSystemObjectTypeId, r.MetaverseObjectTypeId })
            .ToDictionaryAsync(r => r.Id);

        // A criterion hangs off a group, and a nested group off its parent rather than off the rule, so each group is
        // walked up to the root group that names the rule. Scoping configuration is small; one read of each table.
        var groups = await db.SyncRuleScopingCriteriaGroups.AsNoTracking()
            .Select(g => new { g.Id, ParentGroupId = EF.Property<int?>(g, "ParentGroupId"), SyncRuleId = EF.Property<int?>(g, "SyncRuleId") })
            .ToDictionaryAsync(g => g.Id);
        var criteria = await db.SyncRuleScopingCriteria.AsNoTracking()
            .Select(c => new
            {
                c.Id,
                GroupId = EF.Property<int?>(c, "SyncRuleScopingCriteriaGroupId"),
                c.MetaverseAttributeId,
                c.ConnectedSystemAttributeId,
                AttributeName = c.MetaverseAttribute != null ? c.MetaverseAttribute.Name : c.ConnectedSystemAttribute != null ? c.ConnectedSystemAttribute.Name : null,
                c.Expression
            })
            .ToListAsync();

        int? RuleOfGroup(int? groupId)
        {
            // Bounded by the group count, so a malformed cycle cannot loop forever.
            for (var hops = 0; groupId is { } id && groups.TryGetValue(id, out var group) && hops <= groups.Count; hops++)
            {
                if (group.SyncRuleId.HasValue)
                    return group.SyncRuleId;
                groupId = group.ParentGroupId;
            }
            return null;
        }

        var candidates = new List<AttributeReaderCandidate>();
        foreach (var criterion in criteria)
        {
            if (RuleOfGroup(criterion.GroupId) is not { } ruleId || !rules.TryGetValue(ruleId, out var rule))
                continue;

            candidates.Add(new AttributeReaderCandidate
            {
                Kind = AttributeReaderKind.ScopingCriterion,
                ItemId = criterion.Id,
                SyncRuleId = rule.Id,
                SyncRuleName = rule.Name,
                ConnectedSystemObjectTypeId = rule.ConnectedSystemObjectTypeId,
                MetaverseObjectTypeId = rule.MetaverseObjectTypeId,
                MetaverseAttributeId = criterion.MetaverseAttributeId,
                ConnectedSystemAttributeId = criterion.ConnectedSystemAttributeId,
                AttributeName = criterion.AttributeName,
                Expression = criterion.Expression
            });
        }

        var flowSources = await db.SyncRules.AsNoTracking()
            .SelectMany(r => r.AttributeFlowRules.SelectMany(m => m.Sources
                .Where(s => s.Expression != null)
                .Select(s => new
                {
                    s.Id,
                    SyncRuleId = r.Id,
                    s.Expression,
                    TargetName = m.TargetMetaverseAttribute != null ? m.TargetMetaverseAttribute.Name : m.TargetConnectedSystemAttribute != null ? m.TargetConnectedSystemAttribute.Name : null
                })))
            .ToListAsync();
        candidates.AddRange(flowSources.Select(source => new AttributeReaderCandidate
        {
            Kind = AttributeReaderKind.AttributeFlowExpression,
            ItemId = source.Id,
            SyncRuleId = source.SyncRuleId,
            SyncRuleName = rules[source.SyncRuleId].Name,
            ConnectedSystemObjectTypeId = rules[source.SyncRuleId].ConnectedSystemObjectTypeId,
            MetaverseObjectTypeId = rules[source.SyncRuleId].MetaverseObjectTypeId,
            Expression = source.Expression,
            TargetName = source.TargetName
        }));

        // An Object Matching Rule belongs to a Synchronisation Rule or, in advanced matching mode, to a Connected
        // System Object Type; the latter carries its own Object Types.
        var matchingSources = await db.ObjectMatchingRules.AsNoTracking()
            .SelectMany(omr => omr.Sources
                .Where(s => s.Expression != null)
                .Select(s => new
                {
                    omr.Id,
                    omr.SyncRuleId,
                    omr.ConnectedSystemObjectTypeId,
                    ConnectedSystemObjectTypeName = omr.ConnectedSystemObjectType != null ? omr.ConnectedSystemObjectType.Name : null,
                    omr.MetaverseObjectTypeId,
                    s.Expression
                }))
            .ToListAsync();
        foreach (var source in matchingSources)
        {
            var rule = source.SyncRuleId is { } ruleId && rules.TryGetValue(ruleId, out var owner) ? owner : null;
            candidates.Add(new AttributeReaderCandidate
            {
                Kind = AttributeReaderKind.ObjectMatchingRuleExpression,
                ItemId = source.Id,
                SyncRuleId = rule?.Id,
                SyncRuleName = rule?.Name,
                ConnectedSystemObjectTypeId = rule?.ConnectedSystemObjectTypeId ?? source.ConnectedSystemObjectTypeId,
                ConnectedSystemObjectTypeName = source.ConnectedSystemObjectTypeName,
                MetaverseObjectTypeId = rule?.MetaverseObjectTypeId ?? source.MetaverseObjectTypeId,
                Expression = source.Expression
            });
        }

        return candidates;
    }

    public async Task<List<SyncRule>> GetSyncRulesAsync(bool withChangeTracking = false)
    {
        IQueryable<SyncRule> allQuery = Repository.Database.SyncRules
            .AsSplitQuery() // Use split query to avoid cartesian explosion from multiple collection includes
            .Include(sr => sr.AttributeFlowRules)
            .ThenInclude(afr => afr.TargetConnectedSystemAttribute)
            .Include(sr => sr.AttributeFlowRules)
            .ThenInclude(afr => afr.TargetMetaverseAttribute)
            .Include(sr => sr.AttributeFlowRules)
            .ThenInclude(afr => afr.Sources)
            .ThenInclude(s => s.ConnectedSystemAttribute)
            .Include(sr => sr.AttributeFlowRules)
            .ThenInclude(afr => afr.Sources)
            .ThenInclude(s => s.MetaverseAttribute)
            // A generated mapping's settings (Unique Value Generation, #242) travel with it wherever its
            // sources do, so the engine and every surface reading a loaded mapping's Sources can also read
            // whether it is generated and what it excludes.
            .Include(sr => sr.AttributeFlowRules)
            .ThenInclude(afr => afr.Generation)
            .ThenInclude(g => g!.Exclusions)
            .Include(sr => sr.ConnectedSystem)
            .Include(sr => sr.ConnectedSystemObjectType)
            .ThenInclude(csot => csot.Attributes.OrderBy(a => a.Name))
            // The graph an export evaluation needs to work out an object's class membership: the tag saying the
            // Connected System has the concept at all, the auxiliary classes an administrator merged in, and the
            // structural class that carries an auxiliary-typed object. This overload is the one the worker's
            // export evaluation cache loads every rule through (GetAllSyncRulesAsync), so anything not fetched
            // here is class membership silently not computed: exports went out carrying a merged class's
            // attributes with no class add, and the directory refused them (#492, found by Scenario 019).
            .Include(sr => sr.ConnectedSystemObjectType)
            .ThenInclude(csot => csot.Tags)
            .Include(sr => sr.ConnectedSystemObjectType)
            .ThenInclude(csot => csot.Extensions)
            .ThenInclude(extension => extension.ExtensionObjectType)
            .Include(sr => sr.ConnectedSystemObjectType)
            .ThenInclude(csot => csot.StructuralCarrierObjectType)
            .Include(sr => sr.ConnectedSystemObjectType)
            .ThenInclude(csot => csot.ObjectMatchingRules)
            .ThenInclude(omr => omr.Sources)
            .ThenInclude(s => s.ConnectedSystemAttribute)
            .Include(sr => sr.ConnectedSystemObjectType)
            .ThenInclude(csot => csot.ObjectMatchingRules)
            .ThenInclude(omr => omr.TargetMetaverseAttribute)
            .Include(sr => sr.ConnectedSystemObjectType)
            .ThenInclude(csot => csot.ObjectMatchingRules)
            .ThenInclude(omr => omr.MetaverseObjectType)
            .Include(sr => sr.MetaverseObjectType)
            .ThenInclude(mvot => mvot.Attributes.OrderBy(a => a.Name))
            .Include(sr => sr.ObjectMatchingRules.OrderBy(q => q.Order))
            .ThenInclude(omr => omr.Sources)
            .ThenInclude(s => s.ConnectedSystemAttribute)
            .Include(sr => sr.ObjectMatchingRules)
            .ThenInclude(omr => omr.TargetMetaverseAttribute)
            .Include(sr => sr.ObjectMatchingRules)
            .ThenInclude(omr => omr.MetaverseObjectType)
            .OrderBy(x => x.Name);

        if (withChangeTracking)
            allQuery = allQuery.AsTracking();

        var rules = await allQuery.ToListAsync();

        // Scoping criteria trees can nest to any depth, which no Include chain can express; see SyncRuleScopingTreeLoader.
        await SyncRuleScopingTreeLoader.LoadAsync(Repository.Database, rules, withChangeTracking);
        return rules;
    }

    /// <summary>
    /// Retrieves all the Synchronisation Rules for a given Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    /// <param name="includeDisabledSyncRules">Controls whether to return Synchronisation Rules that are disabled</param>
    /// <param name="withChangeTracking">When true, enables EF Core change tracking for write operations.</param>
    public async Task<List<SyncRule>> GetSyncRulesAsync(int connectedSystemId, bool includeDisabledSyncRules, bool withChangeTracking = false)
    {
        IQueryable<SyncRule> query = Repository.Database.SyncRules
            .AsSplitQuery() // Use split query to avoid cartesian explosion from multiple collection includes
            .Include(sr => sr.AttributeFlowRules)
            .ThenInclude(afr => afr.TargetConnectedSystemAttribute)
            .Include(sr => sr.AttributeFlowRules)
            .ThenInclude(afr => afr.TargetMetaverseAttribute)
            .Include(sr => sr.AttributeFlowRules)
            .ThenInclude(afr => afr.Sources)
            .ThenInclude(s => s.ConnectedSystemAttribute)
            .Include(sr => sr.AttributeFlowRules)
            .ThenInclude(afr => afr.Sources)
            .ThenInclude(s => s.MetaverseAttribute)
            // A generated mapping's settings (Unique Value Generation, #242) travel with it wherever its
            // sources do, so the engine and every surface reading a loaded mapping's Sources can also read
            // whether it is generated and what it excludes.
            .Include(sr => sr.AttributeFlowRules)
            .ThenInclude(afr => afr.Generation)
            .ThenInclude(g => g!.Exclusions)
            .Include(sr => sr.ConnectedSystem)
            .Include(sr => sr.ConnectedSystemObjectType)
            .ThenInclude(csot => csot.Attributes.OrderBy(a => a.Name))
            // The graph an export evaluation needs to work out an object's class membership: the tag saying the
            // Connected System has the concept at all, the auxiliary classes an administrator merged in, and the
            // structural class that carries an auxiliary-typed object. None of it fetched is class membership
            // silently not computed, and exports going out without the classes their attributes require.
            .Include(sr => sr.ConnectedSystemObjectType)
            .ThenInclude(csot => csot.Tags)
            .Include(sr => sr.ConnectedSystemObjectType)
            .ThenInclude(csot => csot.Extensions)
            .ThenInclude(extension => extension.ExtensionObjectType)
            .Include(sr => sr.ConnectedSystemObjectType)
            .ThenInclude(csot => csot.StructuralCarrierObjectType)
            .Include(sr => sr.MetaverseObjectType)
            .ThenInclude(mvot => mvot.Attributes.OrderBy(a => a.Name))
            .Include(sr => sr.ObjectMatchingRules.OrderBy(q => q.Order))
            .ThenInclude(omr => omr.Sources)
            .ThenInclude(s => s.ConnectedSystemAttribute)
            .Include(sr => sr.ObjectMatchingRules)
            .ThenInclude(omr => omr.TargetMetaverseAttribute)
            .Include(sr => sr.ObjectMatchingRules)
            .ThenInclude(omr => omr.MetaverseObjectType)
            .Where(sr => sr.ConnectedSystemId == connectedSystemId)
            // A fixed order, as the all-rules overload has (#2823). Synchronisation does not rely on it (every decision that
            // names a rule orders them itself), but anything listing these rules then reads the same way every time.
            .OrderBy(sr => sr.Name)
            .ThenBy(sr => sr.Id);

        if (!includeDisabledSyncRules)
            query = query.Where(sr => sr.Enabled);

        if (withChangeTracking)
            query = query.AsTracking();

        var rules = await query.ToListAsync();

        // Synchronisation evaluates these rules' scoping criteria. They used to arrive only because a tracked
        // all-rules load later in the same context fixed the navigations up; load them here, at full depth, so the
        // rules are complete on their own.
        await SyncRuleScopingTreeLoader.LoadAsync(Repository.Database, rules, withChangeTracking);
        return rules;
    }

    public async Task<IList<SyncRuleHeader>> GetSyncRuleHeadersAsync(int? metaverseObjectTypeId = null, SyncRuleDirection? direction = null)
    {
        var query = Repository.Database.SyncRules.AsQueryable();

        if (metaverseObjectTypeId.HasValue)
        {
            var metaverseObjectTypeIdValue = metaverseObjectTypeId.Value;
            query = query.Where(sr => sr.MetaverseObjectTypeId == metaverseObjectTypeIdValue);
        }

        if (direction.HasValue)
        {
            var directionValue = direction.Value;
            query = query.Where(sr => sr.Direction == directionValue);
        }

        return await query.OrderBy(a => a.Name).Select(sr => new SyncRuleHeader
        {
            Id = sr.Id,
            Name = sr.Name,
            Description = sr.Description,
            ConnectedSystemId = sr.ConnectedSystemId,
            ConnectedSystemName = sr.ConnectedSystem.Name,
            ConnectedSystemObjectTypeId = sr.ConnectedSystemObjectTypeId,
            ConnectedSystemObjectTypeName = sr.ConnectedSystemObjectType.Name,
            Created = sr.Created,
            Direction = sr.Direction,
            MetaverseObjectTypeId = sr.MetaverseObjectTypeId,
            MetaverseObjectTypeName = sr.MetaverseObjectType.Name,
            ProjectToMetaverse = sr.ProjectToMetaverse,
            ProvisionToConnectedSystem = sr.ProvisionToConnectedSystem,
            Enabled = sr.Enabled,
            EnforceState = sr.EnforceState,
            OutboundDeprovisionAction = sr.OutboundDeprovisionAction,
            ConnectorSupportsDisable = sr.ConnectedSystem.ConnectorDefinition.SupportsDisable,
            InboundOutOfScopeAction = sr.InboundOutOfScopeAction,
            OutboundOutOfScopeAction = sr.OutboundOutOfScopeAction,
            ReEnableOnReturn = sr.ReEnableOnReturn
        }).ToListAsync();
    }

    /// <inheritdoc />
    public async Task<IList<DataFlowHeader>> GetDataFlowHeadersAsync(DataFlowQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        // A flow is a mapping, so the query starts from mappings and reaches up to the owning rule for the direction
        // and the systems either end. EF projection rather than raw SQL: this is a UI read of a small, configuration-
        // sized set, not a worker hot path.
        var mappings = Repository.Database.SyncRuleMappings
            .AsNoTracking()
            .Where(m => m.SyncRule != null);

        if (query.Direction.HasValue)
        {
            var direction = query.Direction.Value;
            mappings = mappings.Where(m => m.SyncRule!.Direction == direction);
        }

        if (query.ConnectedSystemId.HasValue)
        {
            var connectedSystemId = query.ConnectedSystemId.Value;
            mappings = mappings.Where(m => m.SyncRule!.ConnectedSystemId == connectedSystemId);
        }

        if (query.ConnectedSystemObjectTypeId.HasValue)
        {
            var connectedSystemObjectTypeId = query.ConnectedSystemObjectTypeId.Value;
            mappings = mappings.Where(m => m.SyncRule!.ConnectedSystemObjectTypeId == connectedSystemObjectTypeId);
        }

        if (query.MetaverseObjectTypeId.HasValue)
        {
            var metaverseObjectTypeId = query.MetaverseObjectTypeId.Value;
            mappings = mappings.Where(m => m.SyncRule!.MetaverseObjectTypeId == metaverseObjectTypeId);
        }

        // An attribute filter matches whichever side the attribute sits on for the flow's direction: the target on
        // one side, a source on the other. A flow whose relevant side is an expression cannot match, because an
        // expression's attribute references live in its text and are not modelled.
        if (query.ConnectedSystemAttributeId.HasValue)
        {
            var connectedSystemAttributeId = query.ConnectedSystemAttributeId.Value;
            mappings = mappings.Where(m =>
                m.TargetConnectedSystemAttributeId == connectedSystemAttributeId ||
                m.Sources.Any(s => s.ConnectedSystemAttributeId == connectedSystemAttributeId));
        }

        if (query.MetaverseAttributeId.HasValue)
        {
            var metaverseAttributeId = query.MetaverseAttributeId.Value;
            mappings = mappings.Where(m =>
                m.TargetMetaverseAttributeId == metaverseAttributeId ||
                m.Sources.Any(s => s.MetaverseAttributeId == metaverseAttributeId));
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            // Lowered on both sides so the comparison translates to a plain lower(...) LIKE ... in SQL rather than
            // pulling the rows back to compare in memory.
            var search = query.Search.Trim().ToLower();
            mappings = mappings.Where(m =>
                m.SyncRule!.Name.ToLower().Contains(search) ||
                m.SyncRule.ConnectedSystem.Name.ToLower().Contains(search) ||
                m.SyncRule.ConnectedSystemObjectType.Name.ToLower().Contains(search) ||
                m.SyncRule.MetaverseObjectType.Name.ToLower().Contains(search) ||
                (m.TargetMetaverseAttribute != null && m.TargetMetaverseAttribute.Name.ToLower().Contains(search)) ||
                (m.TargetConnectedSystemAttribute != null && m.TargetConnectedSystemAttribute.Name.ToLower().Contains(search)) ||
                m.Sources.Any(s =>
                    (s.MetaverseAttribute != null && s.MetaverseAttribute.Name.ToLower().Contains(search)) ||
                    (s.ConnectedSystemAttribute != null && s.ConnectedSystemAttribute.Name.ToLower().Contains(search)) ||
                    (s.Expression != null && s.Expression.ToLower().Contains(search))));
        }

        return await mappings
            .OrderBy(m => m.SyncRule!.MetaverseObjectType.Name)
            .ThenBy(m => m.TargetMetaverseAttribute != null ? m.TargetMetaverseAttribute.Name : m.TargetConnectedSystemAttribute!.Name)
            .ThenBy(m => m.SyncRule!.Direction)
            .ThenBy(m => m.Priority)
            .ThenBy(m => m.Id)
            .Select(m => new DataFlowHeader
            {
                SyncRuleMappingId = m.Id,
                SyncRuleId = m.SyncRuleId,
                SyncRuleName = m.SyncRule!.Name,
                SyncRuleEnabled = m.SyncRule.Enabled,
                Direction = m.SyncRule.Direction,
                ConnectedSystemId = m.SyncRule.ConnectedSystemId,
                ConnectedSystemName = m.SyncRule.ConnectedSystem.Name,
                ConnectedSystemObjectTypeId = m.SyncRule.ConnectedSystemObjectTypeId,
                ConnectedSystemObjectTypeName = m.SyncRule.ConnectedSystemObjectType.Name,
                MetaverseObjectTypeId = m.SyncRule.MetaverseObjectTypeId,
                MetaverseObjectTypeName = m.SyncRule.MetaverseObjectType.Name,
                TargetMetaverseAttributeId = m.TargetMetaverseAttributeId,
                TargetMetaverseAttributeName = m.TargetMetaverseAttribute != null ? m.TargetMetaverseAttribute.Name : null,
                TargetMetaverseAttributeContributionMode = m.SyncRule.Direction == SyncRuleDirection.Import && m.TargetMetaverseAttribute != null
                    ? m.TargetMetaverseAttribute.ContributionMode
                    : null,
                TargetConnectedSystemAttributeId = m.TargetConnectedSystemAttributeId,
                TargetConnectedSystemAttributeName = m.TargetConnectedSystemAttribute != null ? m.TargetConnectedSystemAttribute.Name : null,
                Sources = m.Sources.OrderBy(s => s.Order).Select(s => new DataFlowSource
                {
                    Order = s.Order,
                    MetaverseAttributeId = s.MetaverseAttributeId,
                    MetaverseAttributeName = s.MetaverseAttribute != null ? s.MetaverseAttribute.Name : null,
                    ConnectedSystemAttributeId = s.ConnectedSystemAttributeId,
                    ConnectedSystemAttributeName = s.ConnectedSystemAttribute != null ? s.ConnectedSystemAttribute.Name : null,
                    Expression = s.Expression
                }).ToList(),
                // Priority and "Null is a value" are import concerns; leaving them null on an export flow is what
                // lets the portal and the API render direction-appropriate columns without re-deriving the direction.
                Priority = m.SyncRule.Direction == SyncRuleDirection.Import ? m.Priority : null,
                NullIsValue = m.SyncRule.Direction == SyncRuleDirection.Import ? m.NullIsValue : null,
                EnforceState = m.SyncRule.Direction == SyncRuleDirection.Export ? m.SyncRule.EnforceState : null
            })
            .ToListAsync();
    }

    // Reference values can belong to any Connected System, so their name candidates are matched by attribute name
    // rather than by pre-resolved ids. Lowered here so the comparison translates to a plain lower(...) = ... in SQL.
    // Coalesced in tier order in the projection below; extend alongside ObjectNaming.ConnectedSystemNameAttributes
    // (guarded by ConnectedSystemNameAttributeTierCountTests).
    private static readonly string CsoChangeReferenceNameCandidate1 = ObjectNaming.ConnectedSystemNameAttributes[0].ToLower();
    private static readonly string CsoChangeReferenceNameCandidate2 = ObjectNaming.ConnectedSystemNameAttributes[1].ToLower();
    private static readonly string CsoChangeReferenceNameCandidate3 = ObjectNaming.ConnectedSystemNameAttributes[2].ToLower();

    /// <summary>
    /// The one projection from a Connected System Object change row to the change-history shape, shared by object
    /// change history and an Activity item's changes (#2033) so the two can never describe a change differently. Flat:
    /// no Includes; EF generates the joins from the Select. Reference target display labels come from a small set of
    /// known attributes via correlated subqueries rather than materialising the reference target's attribute graph
    /// (the source of a ~3 s eager-load cost).
    /// </summary>
    private Expression<Func<ConnectedSystemObjectChange, CsoChangeHistoryDto>> CsoChangeHistoryProjection => BuildCsoChangeHistoryProjection(Repository.Database);

    private static Expression<Func<ConnectedSystemObjectChange, CsoChangeHistoryDto>> BuildCsoChangeHistoryProjection(JimDbContext database) =>
        c => new CsoChangeHistoryDto
        {
            Id = c.Id,
            ChangeType = c.ChangeType,
            ChangeTime = c.ChangeTime,
            InitiatedByType = c.InitiatedByType,
            InitiatedById = c.InitiatedById,
            InitiatedByName = c.InitiatedByName,
            ActivityRunProfileExecutionItemId = c.ActivityRunProfileExecutionItemId,
            RunProfileName = c.ActivityRunProfileExecutionItem != null && c.ActivityRunProfileExecutionItem.Activity != null
                ? c.ActivityRunProfileExecutionItem.Activity.TargetName
                : null,
            ConnectedSystemRunType = c.ActivityRunProfileExecutionItem != null && c.ActivityRunProfileExecutionItem.Activity != null
                ? c.ActivityRunProfileExecutionItem.Activity.ConnectedSystemRunType
                : null,
            AttributeChanges = c.AttributeChanges
                .OrderBy(ac => ac.AttributeName)
                .Select(ac => new CsoAttributeChangeDto
                {
                    AttributeName = ac.AttributeName,
                    AttributeType = ac.AttributeType,
                    // The row's own copies (#2936), so a deleted attribute's history reads as it did while it was there.
                    AttributePlurality = ac.AttributePlurality,
                    // Capped as the detail loads cap an object's values (#2498): a large group's change carries one
                    // value change per member, and the rest are read a window at a time.
                    ValueChangeTotal = ac.ValueChanges.Count(),
                    ValueChanges = ac.ValueChanges
                        .OrderBy(vc => vc.Id)
                        .Take(CappedMvaLimit)
                        .Select(vc => new CsoValueChangeDto
                        {
                            ValueChangeType = vc.ValueChangeType,
                            StringValue = vc.StringValue,
                            DateTimeValue = vc.DateTimeValue,
                            IntValue = vc.IntValue,
                            LongValue = vc.LongValue,
                            DecimalValue = vc.DecimalValue,
                            ByteValueLength = vc.ByteValueLength,
                            GuidValue = vc.GuidValue,
                            BoolValue = vc.BoolValue,
                            // Looked up by the id the value holds, not through a navigation: the id is kept after the
                            // object goes (#2669), and a reference to an object that is not there reads as none here.
                            ReferenceValue = database.ConnectedSystemObjects
                                .Where(referenced => referenced.Id == vc.ReferenceValueId)
                                .Select(referenced => new CsoChangeReferenceDto
                                {
                                    Id = referenced.Id,
                                    ConnectedSystemId = referenced.ConnectedSystemId,
                                    TypeName = referenced.Type.Name,
                                    // Best-effort label, mirroring ConnectedSystemObject.NameOrId: the
                                    // ordered name candidates, then external id, then secondary external id.
                                    DisplayName =
                                        referenced.AttributeValues
                                            .Where(av => av.Attribute.Name.ToLower() == CsoChangeReferenceNameCandidate1 && av.StringValue != null)
                                            .Select(av => av.StringValue)
                                            .FirstOrDefault()
                                        ?? referenced.AttributeValues
                                            .Where(av => av.Attribute.Name.ToLower() == CsoChangeReferenceNameCandidate2 && av.StringValue != null)
                                            .Select(av => av.StringValue)
                                            .FirstOrDefault()
                                        ?? referenced.AttributeValues
                                            .Where(av => av.Attribute.Name.ToLower() == CsoChangeReferenceNameCandidate3 && av.StringValue != null)
                                            .Select(av => av.StringValue)
                                            .FirstOrDefault()
                                        ?? referenced.AttributeValues
                                            .Where(av => av.AttributeId == referenced.ExternalIdAttributeId && av.StringValue != null)
                                            .Select(av => av.StringValue)
                                            .FirstOrDefault()
                                        ?? (referenced.SecondaryExternalIdAttributeId.HasValue
                                            ? referenced.AttributeValues
                                                .Where(av => av.AttributeId == referenced.SecondaryExternalIdAttributeId && av.StringValue != null)
                                                .Select(av => av.StringValue)
                                                .FirstOrDefault()
                                            : null),
                                    SecondaryId = referenced.SecondaryExternalIdAttributeId.HasValue
                                        ? referenced.AttributeValues
                                            .Where(av => av.AttributeId == referenced.SecondaryExternalIdAttributeId && av.StringValue != null)
                                            .Select(av => av.StringValue)
                                            .FirstOrDefault()
                                        : null
                                })
                                .FirstOrDefault(),
                            IsPendingExportStub = vc.IsPendingExportStub,
                            SyncRuleId = vc.SyncRuleId,
                            SyncRuleName = vc.SyncRuleName
                        })
                        .ToList()
                })
                .ToList()
        };

    /// <inheritdoc />
    public async Task<(List<CsoChangeHistoryDto> Items, int TotalCount)> GetCsoChangeHistoryAsync(Guid connectedSystemObjectId, int page, int pageSize)
    {
        if (page < 1)
            page = 1;
        if (pageSize < 1)
            pageSize = 1;

        using var span = ActivitySource.StartActivity("Cso.LoadChangeHistoryPage");
        span?.SetTag("page", page);
        span?.SetTag("pageSize", pageSize);

        var baseQuery = Repository.Database.ConnectedSystemObjectChanges
            .AsNoTracking()
            .Where(c => c.ConnectedSystemObjectId == connectedSystemObjectId);

        var totalCount = await baseQuery.CountAsync();
        if (totalCount == 0)
            return (new List<CsoChangeHistoryDto>(), 0);

        var items = await baseQuery
            .OrderByDescending(c => c.ChangeTime)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(CsoChangeHistoryProjection)
            .ToListAsync();

        span?.SetTag("returned", items.Count);
        span?.SetTag("totalCount", totalCount);
        return (items, totalCount);
    }

    /// <inheritdoc />
    public async Task<CsoChangeHistoryDto?> GetCsoChangeForExecutionItemAsync(Guid runProfileExecutionItemId)
    {
        // At most one: the change's Run Profile Execution Item foreign key is unique.
        return await Repository.Database.ConnectedSystemObjectChanges
            .AsNoTracking()
            .Where(c => c.ActivityRunProfileExecutionItemId == runProfileExecutionItemId)
            .Select(CsoChangeHistoryProjection)
            .SingleOrDefaultAsync();
    }

    /// <inheritdoc />
    public async Task<List<CsoChangeHistoryDto>> GetCsoChangesAsync(IReadOnlyCollection<Guid> changeIds)
    {
        if (changeIds.Count == 0)
            return [];

        var ids = changeIds.ToList();
        return await Repository.Database.ConnectedSystemObjectChanges
            .AsNoTracking()
            .Where(c => ids.Contains(c.Id))
            .Select(CsoChangeHistoryProjection)
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<(List<ConnectedSystemObjectChange> Items, int TotalCount)> GetDeletedCsoChangesAsync(
        int? connectedSystemId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? externalIdSearch = null,
        int page = 1,
        int pageSize = 50)
    {
        if (page < 1)
            page = 1;

        var offset = (page - 1) * pageSize;
        var (items, totalCount) = await QueryDeletedCsoChangesByRangeAsync(
            connectedSystemId, fromDate, toDate, externalIdSearch, offset, pageSize, includeTotalCount: true);

        // The count was requested above, so it is always present here; paging cannot work without it. Stated as
        // an invariant rather than dereferenced, so the compiler and CodeQL both see a non-nullable value.
        return (items, totalCount ?? throw new InvalidOperationException(
            "The paged deleted Connected System Object change read asked for the total match count and did not receive one."));
    }

    /// <inheritdoc />
    public async Task<RangeResultSet<ConnectedSystemObjectChange>> GetDeletedCsoChangesRangeAsync(
        int offset,
        int count,
        int? connectedSystemId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? externalIdSearch = null,
        bool includeTotalCount = true)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count), "count must be a positive number");

        if (offset < 0)
            offset = 0;

        // The same window cap as the header range reads in this repository; see the constant's own comment for
        // how 500 was derived.
        if (count > MaxHeaderWindowSize)
            count = MaxHeaderWindowSize;

        var (items, totalCount) = await QueryDeletedCsoChangesByRangeAsync(
            connectedSystemId, fromDate, toDate, externalIdSearch, offset, count, includeTotalCount);

        return new RangeResultSet<ConnectedSystemObjectChange>
        {
            Results = items,
            TotalResults = totalCount
        };
    }

    /// <summary>
    /// Shared core for the paged and range deleted Connected System Object change reads: builds the filtered
    /// window of deletion records for an absolute <paramref name="offset"/>/<paramref name="count"/>, ordered by
    /// deletion time newest first, and returns it alongside the total match count, or null for that total when
    /// <paramref name="includeTotalCount"/> is false. Callers own input validation and clamping; this method
    /// assumes sane values.
    /// </summary>
    private async Task<(List<ConnectedSystemObjectChange> Items, int? TotalCount)> QueryDeletedCsoChangesByRangeAsync(
        int? connectedSystemId,
        DateTime? fromDate,
        DateTime? toDate,
        string? externalIdSearch,
        int offset,
        int count,
        bool includeTotalCount)
    {
        // A deletion record whose object no longer exists. "No longer exists" is asked of the object table, never of the
        // record's id, which stays set once deletions stop clearing it (#2669); a Deleted change whose object still
        // exists is an export's deprovisioning, awaiting its confirming import.
        var query = Repository.Database.ConnectedSystemObjectChanges
            .Where(c => c.ChangeType == ObjectChangeType.Deleted &&
                        !Repository.Database.ConnectedSystemObjects.Any(o => o.Id == c.ConnectedSystemObjectId));

        // Apply filters
        if (connectedSystemId.HasValue)
        {
            var connectedSystemIdValue = connectedSystemId.Value;
            query = query.Where(c => c.ConnectedSystemId == connectedSystemIdValue);
        }

        if (fromDate.HasValue)
        {
            var fromDateValue = fromDate.Value;
            query = query.Where(c => c.ChangeTime >= fromDateValue);
        }

        if (toDate.HasValue)
        {
            var toDateValue = toDate.Value;
            query = query.Where(c => c.ChangeTime <= toDateValue);
        }

        // Search the preserved DeletedObjectExternalId string, which is what the Deleted Objects page renders: the
        // External ID value itself is deleted with its object. Case-insensitive for user convenience, matching the
        // other list searches.
        if (!string.IsNullOrWhiteSpace(externalIdSearch))
        {
            var searchPattern = LikePattern.Contains(externalIdSearch);
            query = query.Where(c =>
                c.DeletedObjectExternalId != null &&
                EF.Functions.ILike(c.DeletedObjectExternalId, searchPattern));
        }

        // Count query. It scans every matching record rather than a window of them, so it is the expensive half
        // of this method at scale and is skipped entirely when the caller already holds the total.
        int? totalCount = null;
        if (includeTotalCount)
            totalCount = await query.CountAsync();

        // Apply the fixed newest-first ordering and the window
        var items = await query
            .OrderByDescending(c => c.ChangeTime)
            .Skip(offset)
            .Take(count)
            .Include(c => c.DeletedObjectType)
            .ToListAsync();

        return (items, totalCount);
    }

    /// <inheritdoc />
    public async Task<ConnectedSystemObjectChange?> GetDeletedCsoChangeAsync(Guid deletedConnectedSystemObjectId)
    {
        // Ordered rather than a bare FirstOrDefault: an object has one Deleted record in practice, but a
        // deterministic pick beats an arbitrary one if that ever stops holding, and the deep link must not
        // open a different record on refresh. DeletedObjectType is included because the dialog names it.
        // Matched on the subject id or the deleted-object id until the second is retired (#2669).
        return await Repository.Database.ConnectedSystemObjectChanges
            .Where(c => c.ChangeType == ObjectChangeType.Deleted
                        && (c.DeletedConnectedSystemObjectId == deletedConnectedSystemObjectId
                            || c.ConnectedSystemObjectId == deletedConnectedSystemObjectId)
                        && !Repository.Database.ConnectedSystemObjects.Any(o => o.Id == deletedConnectedSystemObjectId))
            .OrderByDescending(c => c.ChangeTime)
            .ThenByDescending(c => c.Id)
            .Include(c => c.DeletedObjectType)
            .FirstOrDefaultAsync();
    }

    /// <inheritdoc />
    public async Task<List<CsoChangeHistoryDto>> GetDeletedCsoChangeHistoryAsync(Guid changeId)
    {
        var targetChange = await Repository.Database.ConnectedSystemObjectChanges
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == changeId);

        if (targetChange == null)
            return [];

        // The deleted object's history is read by its id (#2669): the deletion record's subject id, or the deleted-object
        // id, which carries it until that column is retired. Two objects that held one external ID at different times
        // are therefore never merged.
        var changeIds = new HashSet<Guid> { changeId };
        if ((targetChange.ConnectedSystemObjectId ?? targetChange.DeletedConnectedSystemObjectId) is { } objectId)
        {
            changeIds.UnionWith(await Repository.Database.ConnectedSystemObjectChanges
                .AsNoTracking()
                .Where(c => c.ConnectedSystemObjectId == objectId || c.DeletedConnectedSystemObjectId == objectId)
                .Select(c => c.Id)
                .ToListAsync());
        }

        // Changes recorded before ids were kept lost theirs when the object was deleted, and only the external ID kept on
        // them links them to it. That is the only reader they have, so it stays, for rows holding no id at all: a row
        // that names an object by id is that object's, whatever external ID it kept.
        var externalId = targetChange.DeletedObjectExternalId;
        if (!string.IsNullOrEmpty(externalId))
        {
            var connectedSystemId = targetChange.ConnectedSystemId;
            changeIds.UnionWith(await Repository.Database.ConnectedSystemObjectChanges
                .AsNoTracking()
                .Where(c => c.ConnectedSystemId == connectedSystemId &&
                            c.DeletedObjectExternalId == externalId &&
                            c.ConnectedSystemObjectId == null &&
                            c.DeletedConnectedSystemObjectId == null)
                .Select(c => c.Id)
                .ToListAsync());
        }

        // Projected as change history projects a live object's changes, so each attribute brings its first values and
        // its total rather than every value of a large group (#2498).
        var ids = changeIds.ToList();
        return await Repository.Database.ConnectedSystemObjectChanges
            .AsNoTracking()
            .Where(c => ids.Contains(c.Id))
            .OrderByDescending(c => c.ChangeTime)
            .Select(CsoChangeHistoryProjection)
            .ToListAsync();
    }

    public async Task<ConnectedSystemPasswordPolicy?> GetPasswordPolicyAsync(int connectedSystemId)
    {
        return await Repository.Database.ConnectedSystemPasswordPolicies
            .AsNoTracking()
            .SingleOrDefaultAsync(pp => pp.ConnectedSystemId == connectedSystemId);
    }

    public async Task<ConnectedSystemPasswordSynchronisation?> GetPasswordSynchronisationAsync(int connectedSystemId)
    {
        // The target Object Type is named from the Connected System's own Object Types by the caller
        // (ResolveTargetObjectType), so there is nothing to include here.
        return await Repository.Database.ConnectedSystemPasswordSynchronisations
            .AsNoTracking()
            .SingleOrDefaultAsync(ps => ps.ConnectedSystemId == connectedSystemId);
    }

    public async Task<List<PasswordSynchronisationTarget>> GetPasswordSynchronisationTargetsAsync()
    {
        // Every configured system, enabled or not. Filtering to the enabled ones here would discard a password
        // change for a system that is merely switched off, which is the one thing requirement 2 forbids: it
        // accumulates while it is off, and requirement 3's drain on enable has nothing to drain otherwise. The
        // Enabled flag travels with the target instead, and delivery holds those changes back.
        //
        // Joined and projected in the database rather than loading the Connected Systems: fan-out asks this on
        // every password change, and it needs four fields per system.
        var targets = await Repository.Database.ConnectedSystemPasswordSynchronisations
            .AsNoTracking()
            .Join(Repository.Database.ConnectedSystems.AsNoTracking(),
                ps => ps.ConnectedSystemId,
                cs => cs.Id,
                (ps, cs) => new
                {
                    ps.ConnectedSystemId,
                    cs.Name,
                    ps.TargetObjectTypeId,
                    ps.Enabled,
                    cs.InitialPasswordTimeToLive
                })
            .ToListAsync();

        // The effective time to live is resolved here rather than in the query, because the fallback lives on the
        // entity (EffectiveInitialPasswordTimeToLive) and must not be restated in SQL where the two could drift.
        return targets
            .Select(t => new PasswordSynchronisationTarget
            {
                ConnectedSystemId = t.ConnectedSystemId,
                ConnectedSystemName = t.Name,
                TargetObjectTypeId = t.TargetObjectTypeId,
                Enabled = t.Enabled,
                TimeToLive = new ConnectedSystem { InitialPasswordTimeToLive = t.InitialPasswordTimeToLive }
                    .EffectiveInitialPasswordTimeToLive
            })
            .ToList();
    }

    public async Task<Dictionary<int, PasswordSynchronisationState>> GetPasswordSynchronisationStatesAsync(IReadOnlyCollection<int> connectedSystemIds)
    {
        ArgumentNullException.ThrowIfNull(connectedSystemIds);

        if (connectedSystemIds.Count == 0)
            return [];

        // One projection over the systems and a left join to their configuration, rather than a read per row: the
        // caller is a list page that already batches its other two indicators the same way.
        var rows = await Repository.Database.ConnectedSystems
            .AsNoTracking()
            .Where(cs => connectedSystemIds.Contains(cs.Id))
            .Select(cs => new
            {
                cs.Id,
                SupportsPasswordSet = cs.ConnectorDefinition != null && cs.ConnectorDefinition.SupportsPasswordSet,
                Configuration = Repository.Database.ConnectedSystemPasswordSynchronisations
                    .Where(ps => ps.ConnectedSystemId == cs.Id)
                    .Select(ps => (bool?)ps.Enabled)
                    .FirstOrDefault()
            })
            .ToListAsync();

        // NotSupported wins over everything else. A configuration can outlive the capability that justified it
        // (a Connector Definition losing SupportsPasswordSet on upgrade), and reporting such a system as Enabled
        // would promise delivery that cannot happen.
        return rows.ToDictionary(
            r => r.Id,
            r => !r.SupportsPasswordSet
                ? PasswordSynchronisationState.NotSupported
                : r.Configuration switch
                {
                    null => PasswordSynchronisationState.NotConfigured,
                    true => PasswordSynchronisationState.Enabled,
                    false => PasswordSynchronisationState.Disabled
                });
    }

    public async Task<ConnectedSystem?> GetConnectedSystemForPasswordDeliveryAsync(int connectedSystemId)
    {
        // No tracking: the pass reads the configuration and the settings, and writes only to the queue, which it
        // does through raw SQL of its own. Tracking the graph here would put a second instance of every setting
        // value in the identity map for the length of the pass and buy nothing.
        return await Repository.Database.ConnectedSystems
            .AsNoTracking()
            .Include(cs => cs.ConnectorDefinition)
            .Include(cs => cs.PasswordSynchronisation)
            .Include(cs => cs.SettingValues)
                .ThenInclude(sv => sv.Setting)
            .SingleOrDefaultAsync(cs => cs.Id == connectedSystemId);
    }

    public async Task<ConnectedSystem?> GetConnectedSystemForExchangeDeliveryAsync(int connectedSystemId)
    {
        return await Repository.Database.ConnectedSystems
            .AsNoTracking()
            .Include(cs => cs.ConnectorDefinition)
            .Include(cs => cs.SettingValues)
                .ThenInclude(sv => sv.Setting)
            .SingleOrDefaultAsync(cs => cs.Id == connectedSystemId);
    }

    public async Task<Dictionary<int, string>> GetSyncRuleNamesByIdsAsync(IReadOnlyCollection<int> syncRuleIds)
    {
        if (syncRuleIds.Count == 0)
            return new Dictionary<int, string>();

        var distinctIds = syncRuleIds.Distinct().ToList();

        // Name-only projection, no tracking, no Includes: this backs a change-history attribution lookup
        // for ids that were not already known in memory, and must stay cheap however many distinct rules
        // a batch touches.
        var rows = await Repository.Database.SyncRules
            .AsNoTracking()
            .Where(sr => distinctIds.Contains(sr.Id))
            .Select(sr => new { sr.Id, sr.Name })
            .ToListAsync();

        return rows.ToDictionary(row => row.Id, row => row.Name);
    }

    public async Task<SyncRuleInitialPassword?> GetSyncRuleInitialPasswordAsync(int syncRuleId)
    {
        // Read-only comparison input, so no tracking: attaching it would put a second instance of this row in
        // the identity map alongside the one hanging off the rule the caller is about to save.
        return await Repository.Database.SyncRuleInitialPasswords
            .AsNoTracking()
            .SingleOrDefaultAsync(ip => ip.SyncRuleId == syncRuleId);
    }

    public async Task<Dictionary<int, SyncRuleMappingGeneration>> GetSyncRuleMappingGenerationsAsync(IReadOnlyCollection<int> generationIds)
    {
        if (generationIds.Count == 0)
            return [];

        // Read-only comparison input, so no tracking, for the same reason as GetSyncRuleInitialPasswordAsync.
        var ids = generationIds.ToList();
        return await Repository.Database.SyncRuleMappingGenerations
            .AsNoTracking()
            .Include(g => g.Exclusions)
            .Where(g => ids.Contains(g.Id))
            .ToDictionaryAsync(g => g.Id);
    }

    public async Task<Dictionary<int, bool>> GetSyncRuleMappingKeepUniqueAsync(IReadOnlyCollection<int> mappingIds)
    {
        if (mappingIds.Count == 0)
            return [];

        // Read-only comparison input, so no tracking: a caller holding the mapping tracked has already changed it.
        var ids = mappingIds.ToList();
        return await Repository.Database.SyncRuleMappings
            .AsNoTracking()
            .Where(m => ids.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, m => m.KeepUnique);
    }

    public async Task<Dictionary<int, SyncRuleMappingExpressionState>> GetSyncRuleMappingExpressionStatesAsync(IReadOnlyCollection<int> mappingIds)
    {
        if (mappingIds.Count == 0)
            return [];

        // Read-only comparison input, so no tracking: a caller holding the mapping tracked has already changed it, and a
        // tracked query would hand back those changed instances rather than what is stored.
        var ids = mappingIds.ToList();
        var stored = await Repository.Database.SyncRuleMappings
            .AsNoTracking()
            .Where(m => ids.Contains(m.Id))
            .Select(m => new
            {
                m.Id,
                m.TargetMetaverseAttributeId,
                m.TargetConnectedSystemAttributeId,
                Expressions = m.Sources.OrderBy(s => s.Order).Select(s => s.Expression).ToList()
            })
            .ToListAsync();

        return stored.ToDictionary(m => m.Id,
            m => new SyncRuleMappingExpressionState(m.TargetMetaverseAttributeId, m.TargetConnectedSystemAttributeId, m.Expressions));
    }

    public async Task<Dictionary<int, SyncRuleScopingCriterionState>> GetSyncRuleScopingCriterionStatesAsync(IReadOnlyCollection<int> criterionIds)
    {
        if (criterionIds.Count == 0)
            return [];

        // Read-only comparison input, so no tracking: a caller holding the criterion tracked has already changed it, and
        // a tracked query would hand back that changed instance rather than what is stored.
        var ids = criterionIds.ToList();
        return await Repository.Database.SyncRuleScopingCriteria
            .AsNoTracking()
            .Where(c => ids.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => new SyncRuleScopingCriterionState(
                c.MetaverseAttributeId, c.ConnectedSystemAttributeId, c.Expression, c.CompareAs, c.ComparisonType, c.CaseSensitive,
                c.ValueMode, c.RelativeCount, c.RelativeUnit, c.RelativeDirection, c.StringValue, c.IntValue, c.LongValue,
                c.DecimalValue, c.DateTimeValue, c.BoolValue, c.GuidValue, c.ConnectedObjectTypeId));
    }

    public async Task<Dictionary<int, bool>> GetAttributeSelectionStatesAsync(int connectedSystemId)
    {
        return await Repository.Database.ConnectedSystemAttributes
            .AsNoTracking()
            .Where(a => a.ConnectedSystemObjectType.ConnectedSystemId == connectedSystemId)
            .ToDictionaryAsync(a => a.Id, a => a.Selected);
    }

    public async Task<(int ConnectedSystemObjectTypeId, int MetaverseObjectTypeId)?> GetSyncRuleObjectTypeIdsAsync(int syncRuleId)
    {
        var row = await Repository.Database.SyncRules
            .AsNoTracking()
            .Where(sr => sr.Id == syncRuleId)
            .Select(sr => new { sr.ConnectedSystemObjectTypeId, sr.MetaverseObjectTypeId })
            .SingleOrDefaultAsync();
        return row == null ? null : (row.ConnectedSystemObjectTypeId, row.MetaverseObjectTypeId);
    }

    public async Task<SyncRuleScopeState?> GetSyncRuleScopeStateAsync(int syncRuleId)
    {
        var row = await Repository.Database.SyncRules
            .AsNoTracking()
            .Where(sr => sr.Id == syncRuleId)
            .Select(sr => new { sr.Enabled, sr.ProvisionToConnectedSystem, sr.OutboundDeprovisionAction })
            .SingleOrDefaultAsync();
        if (row == null)
            return null;

        // A stand-in rule to hang the tree on, loaded untracked whatever the context's default: a tracked load would
        // resolve to the caller's edited instances and re-parent them onto the stand-in.
        var storedRule = new SyncRule { Id = syncRuleId };
        await SyncRuleScopingTreeLoader.LoadUntrackedAsync(Repository.Database, [storedRule]);

        return new SyncRuleScopeState(row.Enabled, row.ProvisionToConnectedSystem == true, SyncRuleScopingProposal.FromCurrentScope(storedRule),
            row.OutboundDeprovisionAction);
    }

    public async Task<SyncRule?> GetSyncRuleAsync(int id)
    {
        // AsTracking() is essential here even though the DbContext default is NoTracking:
        //   - It gives identity resolution across the Includes below, so the same
        //     ConnectedSystemObjectTypeAttribute reached via ObjectType.Attributes AND via
        //     AttributeFlowRules.Sources.ConnectedSystemAttribute materialises as a single
        //     instance (AsSplitQuery + NoTracking would materialise it twice).
        //   - Every write-path controller follows the load -> mutate -> save pattern and
        //     relies on EF's change tracker to detect property modifications, collection
        //     adds (e.g. new ObjectScopingCriteriaGroup) and collection removals on
        //     SaveChanges. With NoTracking, those mutations are invisible to EF.
        // Deletion does NOT depend on any of the Includes below. Everything a Synchronisation
        // Rule owns (its Attribute Flow mappings and their sources, its Object Matching
        // Rules, its Scoping Criteria groups, the groups nested inside them and their
        // criteria) now cascades in the database, so DeleteSyncRuleAsync is correct whatever
        // the caller happened to load. Before that it relied on this graph being tracked, and
        // relied on it wrongly: EF applied ClientSetNull to every one of those optional
        // references, which nulled the child rows rather than removing them, and each delete
        // silently left the rule's whole configuration behind belonging to nothing. Adding or
        // removing an Include here is now a read-path decision only.
        var syncRule = await WithFullGraph(Repository.Database.SyncRules
            .AsTracking()
            .AsSplitQuery()) // Use split query to avoid cartesian explosion from multiple collection includes
            .SingleOrDefaultAsync(x => x.Id == id);

        // Tracked, like the rest of this graph, so an edit anywhere in the scoping tree persists on save. The tree
        // can nest to any depth, which no Include chain can express; see SyncRuleScopingTreeLoader.
        if (syncRule != null)
            await SyncRuleScopingTreeLoader.LoadAsync(Repository.Database, [syncRule], asTrackingRequested: true);
        return syncRule;
    }

    public async Task<SyncRule?> GetSyncRuleUntrackedAsync(int id)
    {
        // Identity resolution without tracking: one instance per attribute across the graph, as GetSyncRuleAsync gives,
        // and none of them the instances an editing caller holds on this context.
        var syncRule = await WithFullGraph(Repository.Database.SyncRules
            .AsNoTrackingWithIdentityResolution()
            .AsSplitQuery())
            .SingleOrDefaultAsync(x => x.Id == id);

        if (syncRule != null)
            await SyncRuleScopingTreeLoader.LoadUntrackedAsync(Repository.Database, [syncRule]);
        return syncRule;
    }

    /// <summary>
    /// The graph <see cref="GetSyncRuleAsync"/> and <see cref="GetSyncRuleUntrackedAsync"/> load, apart from the scoping
    /// tree, which no Include chain can express.
    /// </summary>
    private static IQueryable<SyncRule> WithFullGraph(IQueryable<SyncRule> syncRules) => syncRules
        .Include(sr => sr.AttributeFlowRules)
        .ThenInclude(afr => afr.TargetConnectedSystemAttribute)
        .Include(sr => sr.AttributeFlowRules)
        .ThenInclude(afr => afr.TargetMetaverseAttribute)
        .Include(sr => sr.AttributeFlowRules)
        .ThenInclude(afr => afr.Sources)
        .ThenInclude(s => s.ConnectedSystemAttribute)
        .Include(sr => sr.AttributeFlowRules)
        .ThenInclude(afr => afr.Sources)
        .ThenInclude(s => s.MetaverseAttribute)
        // A generated mapping's settings (Unique Value Generation, #242) travel with it wherever its
        // sources do, so the editor, the API and the engine can all read whether a loaded mapping is
        // generated and what it excludes.
        .Include(sr => sr.AttributeFlowRules)
        .ThenInclude(afr => afr.Generation)
        .ThenInclude(g => g!.Exclusions)
        .Include(sr => sr.ConnectedSystem)
        // Required, not optional: the configuration snapshot reads this navigation, and an unloaded
        // navigation is indistinguishable from an unconfigured one. Without the Include, every change
        // history entry would record the initial password as switched off, however it was really set.
        .Include(sr => sr.InitialPassword)
        .Include(sr => sr.ConnectedSystemObjectType)
        .ThenInclude(csot => csot.Attributes.OrderBy(a => a.Name))
        // CreatedByName is now a string property on SyncRule (IAuditable) - no Include needed
        .Include(sr => sr.MetaverseObjectType)
        .ThenInclude(mvot => mvot.Attributes.OrderBy(a => a.Name))
        .Include(sr => sr.ObjectMatchingRules.OrderBy(q => q.Order))
        .ThenInclude(omr => omr.Sources)
        .ThenInclude(s => s.ConnectedSystemAttribute)
        .Include(sr => sr.ObjectMatchingRules)
        .ThenInclude(omr => omr.TargetMetaverseAttribute)
        .Include(sr => sr.ObjectMatchingRules)
        .ThenInclude(omr => omr.MetaverseObjectType);

    public async Task CreateSyncRuleAsync(SyncRule syncRule)
    {
        // The caller (ConnectedSystemServer.CreateOrUpdateSyncRuleAsync) has already detached every reference to an
        // existing entity (Connected System, object types and the attributes used by matching rules, Attribute Flow
        // and scoping criteria), leaving only FK scalars set. The graph reaching Add() therefore contains only the
        // new rows to insert, so EF does not attempt to re-insert existing entities or trip over the duplicate
        // entity instances the editor's loaded graph can contain.
        Repository.Database.SyncRules.Add(syncRule);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task UpdateSyncRuleAsync(SyncRule syncRule)
    {
        // Callers MUST load the rule via GetSyncRuleAsync (which tracks it) and mutate it on the SAME
        // JimApplication/DbContext before calling here, so EF Core's change detection persists property
        // mutations, collection adds (e.g. a new ObjectScopingCriteriaGroup) and collection removals
        // (e.g. cleared ObjectMatchingRules) without us walking the graph ourselves.
        //
        // If the rule is detached (loaded in a different, now-disposed context, as the web editor used to do
        // by creating a fresh context per handler), SaveChanges would silently persist nothing and report
        // success. Toggling Enabled on an existing rule was lost exactly this way. Synchronisation integrity
        // demands a fast, loud failure over silent data loss, so reject a detached entity outright.
        Repository.Database.RequireTracked(syncRule, nameof(UpdateSyncRuleAsync),
            "Load the rule via GetSyncRuleAsync and mutate it on the same JimApplication instance used to save it.");

        // Database.Update(syncRule) is deliberately NOT used: it traverses the full navigation graph and
        // re-attaches every reachable entity as Modified. The SyncRule graph reaches the same
        // ConnectedSystemAttribute via two paths (ObjectType.Attributes and
        // AttributeFlowRules.Sources.ConnectedSystemAttribute), and re-attaching either of those collided with
        // the existing tracker entries ("another instance with the same key value is already being tracked").
        DeleteScopingCriteriaRemovedFromTheRule();
        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Deletes the Scoping Criteria groups and criteria the caller took out of the rule. The portal and the API remove
    /// one by taking it out of its owner's collection, and each of those links is optional (a nested group hangs off its
    /// parent, not the rule), so EF Core's own answer is to null the link and keep the row: a group or criterion
    /// belonging to nothing, still referencing the Connected System attribute it compared, which then refused that
    /// system's deletion with 23503 for good. A group left with neither a rule nor a parent, or a criterion left with no
    /// group, can only be one the caller removed; deleting a group takes its criteria and nested groups with it.
    /// </summary>
    private void DeleteScopingCriteriaRemovedFromTheRule()
    {
        var changeTracker = Repository.Database.ChangeTracker;
        changeTracker.DetectChanges();

        var removedGroups = changeTracker.Entries<SyncRuleScopingCriteriaGroup>()
            .Where(entry => entry.State == EntityState.Modified &&
                            entry.Property("SyncRuleId").CurrentValue == null &&
                            entry.Property("ParentGroupId").CurrentValue == null)
            .ToList();
        var removedCriteria = changeTracker.Entries<SyncRuleScopingCriteria>()
            .Where(entry => entry.State == EntityState.Modified && entry.Property("SyncRuleScopingCriteriaGroupId").CurrentValue == null)
            .ToList();

        foreach (var entry in removedGroups)
            entry.State = EntityState.Deleted;
        foreach (var entry in removedCriteria)
            entry.State = EntityState.Deleted;
    }
        
    public async Task DeleteSyncRuleAsync(SyncRule syncRule)
    {
        // History that names the rule (its Activities and the Metaverse Object changes it caused) outlives it. The
        // database clears those references itself (ON DELETE SET NULL) in the same statement that removes the rule, so
        // a refused delete can no longer leave the history detached from a rule that still exists (#1990). The
        // in-memory test provider enforces no foreign keys and so clears nothing; emulate the database there.
        if (!Repository.Database.Database.IsRelational())
        {
            var activities = await Repository.Database.Activities.AsTracking()
                .Where(a => a.SyncRuleId == syncRule.Id).ToListAsync();
            foreach (var activity in activities)
                activity.SyncRuleId = null;

            var changes = await Repository.Database.MetaverseObjectChanges.AsTracking()
                .Where(c => c.SyncRuleId == syncRule.Id).ToListAsync();
            foreach (var change in changes)
                change.SyncRuleId = null;
        }

        Repository.Database.Remove(syncRule);
        await Repository.Database.SaveChangesAsync();
    }
    #endregion

    #region Synchronisation Rule Mappings
    /// <summary>
    /// Gets all mappings for a Synchronisation Rule.
    /// </summary>
    public async Task<List<SyncRuleMapping>> GetSyncRuleMappingsAsync(int syncRuleId)
    {
        return await Repository.Database.SyncRuleMappings
            .AsSplitQuery()
            .Include(m => m.Sources)
                .ThenInclude(s => s.ConnectedSystemAttribute)
            .Include(m => m.Sources)
                .ThenInclude(s => s.MetaverseAttribute)
            // A generated mapping's settings (Unique Value Generation, #242) travel with it wherever its
            // sources do.
            .Include(m => m.Generation)
                .ThenInclude(g => g!.Exclusions)
            .Include(m => m.TargetMetaverseAttribute)
            .Include(m => m.TargetConnectedSystemAttribute)
            .Where(m => m.SyncRule!.Id == syncRuleId)
            .OrderBy(m => m.Id)
            .ToListAsync();
    }

    /// <summary>
    /// Gets a specific Synchronisation Rule mapping by ID.
    /// </summary>
    public async Task<SyncRuleMapping?> GetSyncRuleMappingAsync(int id)
    {
        return await Repository.Database.SyncRuleMappings
            .AsSplitQuery()
            .Include(m => m.SyncRule)
            .Include(m => m.Sources)
                .ThenInclude(s => s.ConnectedSystemAttribute)
            .Include(m => m.Sources)
                .ThenInclude(s => s.MetaverseAttribute)
            // A generated mapping's settings (Unique Value Generation, #242) travel with it wherever its
            // sources do.
            .Include(m => m.Generation)
                .ThenInclude(g => g!.Exclusions)
            .Include(m => m.TargetMetaverseAttribute)
            .Include(m => m.TargetConnectedSystemAttribute)
            .SingleOrDefaultAsync(m => m.Id == id);
    }

    /// <summary>
    /// Gets a Synchronisation Rule mapping for modification: tracked, with the sources and the names needed to
    /// validate and report the change.
    /// </summary>
    /// <remarks>
    /// JIM.Web runs the context NoTracking, so a mapping loaded by <see cref="GetSyncRuleMappingAsync"/> and then
    /// mutated would save nothing at all while reporting success (see "Mutating Repository Methods Must Assert
    /// They Got a Tracked Entity" in src/CLAUDE.md). The explicit AsTracking here is what makes the settings
    /// update actually persist, and identity resolution returns instances already tracked where the caller
    /// loaded the Synchronisation Rule first, as the API's handler does to answer 404.
    /// </remarks>
    public async Task<SyncRuleMapping?> GetSyncRuleMappingForUpdateAsync(int id)
    {
        return await Repository.Database.SyncRuleMappings
            .AsTracking()
            .AsSplitQuery()
            .Include(m => m.SyncRule)
            .Include(m => m.Sources)
                .ThenInclude(s => s.ConnectedSystemAttribute)
            .Include(m => m.Sources)
                .ThenInclude(s => s.MetaverseAttribute)
            // A generated mapping's settings (Unique Value Generation, #242) travel with it wherever its
            // sources do, so a settings update that touches Generation loads it tracked too.
            .Include(m => m.Generation)
                .ThenInclude(g => g!.Exclusions)
            .Include(m => m.TargetMetaverseAttribute)
            .Include(m => m.TargetConnectedSystemAttribute)
            .SingleOrDefaultAsync(m => m.Id == id);
    }

    /// <summary>
    /// Creates a new Synchronisation Rule mapping.
    /// </summary>
    public async Task CreateSyncRuleMappingAsync(SyncRuleMapping mapping)
    {
        Repository.Database.SyncRuleMappings.Add(mapping);
        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Updates an existing Synchronisation Rule mapping.
    /// </summary>
    public async Task UpdateSyncRuleMappingAsync(SyncRuleMapping mapping)
    {
        Repository.Database.Update(mapping);
        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Deletes a Synchronisation Rule mapping and the sources beneath it.
    /// </summary>
    /// <remarks>
    /// The mapping is re-loaded here rather than removed as handed over, because a caller cannot know what else
    /// is already in this context's change tracker. The API's delete handler loads the Synchronisation Rule to
    /// return a 404 for an unknown one, and <see cref="GetSyncRuleAsync(int)"/> deliberately tracks, pulling
    /// every one of the rule's mapping sources into the identity map; <see cref="GetSyncRuleMappingAsync"/> then
    /// runs under the context default of NoTracking and materialises a second, detached copy of the same rows.
    /// Removing that copy attached duplicate keys and EF threw, so the delete failed for every caller of the
    /// endpoint and of Remove-JIMSyncRuleMapping.
    ///
    /// Re-loading with AsTracking() fixes it at the point that owns the problem: identity resolution returns the
    /// instances already being tracked where there are any, and materialises them where there are not, so the
    /// method is correct whatever the caller loaded first. Fixing it by dropping the handler's rule load would
    /// work today and leave the same trap for the next caller.
    /// </remarks>
    public async Task DeleteSyncRuleMappingAsync(SyncRuleMapping mapping)
    {
        var tracked = await Repository.Database.SyncRuleMappings
            .AsTracking()
            .Include(m => m.Sources)
            .SingleOrDefaultAsync(m => m.Id == mapping.Id);

        // Already gone. Deleting the same mapping twice is not an error worth raising: the caller's intent holds.
        if (tracked == null)
            return;

        // Deleting a mapping is a change to its Synchronisation Rule, and the deleted row can no longer carry the
        // evidence, so stamp the parent rule's LastUpdated. The deletion's initiator and audit trail live on its own
        // Activity, so the rule's LastUpdatedBy* fields are left to rule-level edits.
        var parentRuleId = tracked.SyncRuleId;
        var parentRule = await Repository.Database.SyncRules
            .AsTracking()
            .SingleOrDefaultAsync(r => r.Id == parentRuleId);
        if (parentRule != null)
            parentRule.LastUpdated = DateTime.UtcNow;

        // Remove all sources first
        Repository.Database.RemoveRange(tracked.Sources);
        Repository.Database.SyncRuleMappings.Remove(tracked);
        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Gets the import mappings contributing to a given Metaverse attribute for a given Metaverse Object Type,
    /// ordered by attribute priority (#91). Disabled Synchronisation Rules are included so they hold position.
    /// Includes each mapping's <see cref="SyncRuleMapping.Sources"/> (and their Connected System attribute
    /// definitions), so <see cref="SyncRuleMapping.GetSourceType"/> and value provenance (#399) can distinguish
    /// an Attribute, Expression, Advanced or Generated mapping without a further round trip.
    /// </summary>
    public async Task<List<SyncRuleMapping>> GetImportSyncRuleMappingsForMetaverseAttributeAsync(int metaverseObjectTypeId, int metaverseAttributeId)
    {
        return await Repository.Database.SyncRuleMappings
            .AsSplitQuery()
            .Include(m => m.SyncRule)
                .ThenInclude(sr => sr!.ConnectedSystem)
            .Include(m => m.TargetMetaverseAttribute)
            .Include(m => m.Sources)
                .ThenInclude(s => s.ConnectedSystemAttribute)
            .Include(m => m.Generation)
            .Where(m =>
                m.TargetMetaverseAttributeId == metaverseAttributeId &&
                m.SyncRule!.Direction == SyncRuleDirection.Import &&
                m.SyncRule.MetaverseObjectTypeId == metaverseObjectTypeId)
            .OrderBy(m => m.Priority)
            .ThenBy(m => m.Id)
            .ToListAsync();
    }

    /// <summary>
    /// Gets every import mapping targeting a Metaverse attribute for a given Metaverse Object Type, across all of
    /// the type's attributes (#91). Backs the Surface 2 multi-contributor badge and the Data Flow discovery page.
    /// Disabled Synchronisation Rules are included so they are counted as contributors (they hold position). The
    /// owning Synchronisation Rule, its Connected System, and the target Metaverse attribute are eagerly loaded.
    /// </summary>
    public async Task<List<SyncRuleMapping>> GetImportSyncRuleMappingsForMetaverseObjectTypeAsync(int metaverseObjectTypeId)
    {
        return await Repository.Database.SyncRuleMappings
            .AsSplitQuery()
            .Include(m => m.SyncRule)
                .ThenInclude(sr => sr!.ConnectedSystem)
            .Include(m => m.TargetMetaverseAttribute)
            .Where(m =>
                m.TargetMetaverseAttributeId != null &&
                m.SyncRule!.Direction == SyncRuleDirection.Import &&
                m.SyncRule.MetaverseObjectTypeId == metaverseObjectTypeId)
            .OrderBy(m => m.Priority)
            .ThenBy(m => m.Id)
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<List<SyncRuleMapping>> GetExportSyncRuleMappingsForTargetsAsync(
        IReadOnlyCollection<int> syncRuleIds, IReadOnlyCollection<int> connectedSystemAttributeIds)
    {
        if (syncRuleIds.Count == 0 || connectedSystemAttributeIds.Count == 0)
            return new List<SyncRuleMapping>();

        return await Repository.Database.SyncRuleMappings
            .AsNoTracking()
            .AsSplitQuery()
            .Include(m => m.Sources)
                .ThenInclude(s => s.MetaverseAttribute)
            .Include(m => m.Generation)
            .Where(m =>
                syncRuleIds.Contains(m.SyncRuleId) &&
                m.TargetConnectedSystemAttributeId.HasValue &&
                connectedSystemAttributeIds.Contains(m.TargetConnectedSystemAttributeId.Value))
            .ToListAsync();
    }

    /// <summary>
    /// Gets every import Synchronisation Rule flowing to a Metaverse Object Type, disabled rules included, with the
    /// mappings, sources, generation settings and target attributes the Metaverse-Derived Attribute Flow graph reads
    /// (#1750). AsNoTracking is load-bearing, not an optimisation: the save path calling this may be holding a tracked,
    /// already-mutated mapping (the settings update loads it tracked), and the validation must compare against what
    /// the database holds, not what the graph has been changed to.
    /// </summary>
    public async Task<List<SyncRule>> GetImportSyncRulesForMetaverseObjectTypeAsync(int metaverseObjectTypeId)
    {
        return await Repository.Database.SyncRules
            .AsNoTracking()
            .AsSplitQuery()
            .Include(sr => sr.AttributeFlowRules)
                .ThenInclude(m => m.Sources)
            .Include(sr => sr.AttributeFlowRules)
                .ThenInclude(m => m.TargetMetaverseAttribute)
            .Include(sr => sr.AttributeFlowRules)
                .ThenInclude(m => m.Generation)
            .Where(sr => sr.Direction == SyncRuleDirection.Import && sr.MetaverseObjectTypeId == metaverseObjectTypeId)
            .OrderBy(sr => sr.Id)
            .ToListAsync();
    }

    /// <summary>
    /// Every export Synchronisation Rule with the Attribute Flow graph the generated-value participants read model and
    /// exclusion validation read (Unique Value Generation, #242, release 3). AsNoTracking for the same reason as
    /// <see cref="GetImportSyncRulesForMetaverseObjectTypeAsync"/>: a save path calling this may hold a tracked,
    /// already-mutated mapping, and must compare against what the database holds.
    /// </summary>
    public async Task<List<SyncRule>> GetExportSyncRulesWithAttributeFlowsAsync()
    {
        return await Repository.Database.SyncRules
            .AsNoTracking()
            .AsSplitQuery()
            .Include(sr => sr.AttributeFlowRules)
                .ThenInclude(m => m.Sources)
                    .ThenInclude(s => s.MetaverseAttribute)
            .Include(sr => sr.AttributeFlowRules)
                .ThenInclude(m => m.TargetConnectedSystemAttribute)
            .Include(sr => sr.AttributeFlowRules)
                .ThenInclude(m => m.Generation)
            .Where(sr => sr.Direction == SyncRuleDirection.Export)
            .OrderBy(sr => sr.Id)
            .ToListAsync();
    }

    /// <summary>
    /// Gets the Metaverse attribute each of a Synchronisation Rule's import mappings currently targets in the
    /// database, keyed by mapping id (#1199). AsNoTracking with a scalar projection is load-bearing, not an
    /// optimisation: the caller is mid-save on a tracked, already-mutated rule graph, and this must report what
    /// the database holds, not what the graph has been changed to.
    /// </summary>
    public async Task<Dictionary<int, int>> GetImportMappingTargetMetaverseAttributesAsync(int syncRuleId)
    {
        return await Repository.Database.SyncRuleMappings
            .AsNoTracking()
            .Where(m => m.SyncRuleId == syncRuleId && m.TargetMetaverseAttributeId != null)
            .Select(m => new { m.Id, TargetMetaverseAttributeId = m.TargetMetaverseAttributeId!.Value })
            .ToDictionaryAsync(m => m.Id, m => m.TargetMetaverseAttributeId);
    }

    /// <summary>
    /// Persists priority/null-handling changes across a set of mappings in a single transaction (#91).
    /// Updates the scalar columns via a tracked reload rather than UpdateRange: contributor lists are
    /// materialised with the context's default no-tracking behaviour, so sibling mappings carry separate
    /// TargetMetaverseAttribute instances with the same key, and attaching the second instance's graph
    /// throws an EF identity conflict.
    /// </summary>
    public async Task UpdateSyncRuleMappingsAsync(IReadOnlyCollection<SyncRuleMapping> mappings)
    {
        var changesById = mappings.ToDictionary(m => m.Id);
        var ids = changesById.Keys.ToList();
        var tracked = await Repository.Database.SyncRuleMappings
            .AsTracking()
            .Where(m => ids.Contains(m.Id))
            .ToListAsync();

        foreach (var mapping in tracked)
        {
            var source = changesById[mapping.Id];
            mapping.Priority = source.Priority;
            mapping.NullIsValue = source.NullIsValue;
            // Enabled and its reason ride the same bulk path (#1485): the schema refresh decision disables a
            // set of mappings in one pass, and a scalar omitted here is silently lost for every caller.
            mapping.Enabled = source.Enabled;
            mapping.DisabledReason = source.DisabledReason;
            // The caller stamps AuditHelper.SetUpdated on the detached source before persisting; the stamp is
            // the mapping's configuration change trail, so it must be copied across too.
            mapping.LastUpdated = source.LastUpdated;
            mapping.LastUpdatedByType = source.LastUpdatedByType;
            mapping.LastUpdatedById = source.LastUpdatedById;
            mapping.LastUpdatedByName = source.LastUpdatedByName;
        }

        await Repository.Database.SaveChangesAsync();
    }
    #endregion

    #region Connected System Deletion
    /// <summary>
    /// Shared method for deleting CSOs and their immediate dependencies.
    /// Used by both ClearConnectedSystemObjects and DeleteConnectedSystem.
    /// </summary>
    public async Task<ClearConnectedSystemResult> DeleteAllConnectedSystemObjectsAndDependenciesAsync(int connectedSystemId, bool deleteChangeHistory, bool recordJoinsForReconciliation)
    {
        Log.Information("DeleteAllConnectedSystemObjectsAndDependenciesAsync: Starting for Connected System {Id}, deleteChangeHistory={DeleteHistory}, recordJoinsForReconciliation={RecordJoins}",
            connectedSystemId, deleteChangeHistory, recordJoinsForReconciliation);

        // Count Pending Exports and CSOs before deletion so we can report stats
        var pendingExportCount = await Repository.Database.PendingExports
            .CountAsync(pe => pe.ConnectedSystemId == connectedSystemId);
        var csoCount = await Repository.Database.ConnectedSystemObjects
            .CountAsync(cso => cso.ConnectedSystemId == connectedSystemId);

        // Wrap the multi-statement deletion in a transaction so a failure rolls back cleanly rather than leaving
        // a half-deleted system (fast/hard failure over corrupted state). When called from DeleteConnectedSystemAsync
        // the ambient transaction is reused; when called standalone (clearing Connected System Objects) this method
        // owns and commits its own transaction. Npgsql does not support nested transactions, hence the ownership check.
        var ownsTransaction = Repository.Database.Database.CurrentTransaction == null;
        await using var transaction = ownsTransaction ? await Repository.Database.Database.BeginTransactionAsync() : null;

        // 0a. Retire the export-mode generated values these Connected System Objects hold (Unique Value Generation,
        // #242, Phase 6), first: their assignments go with the objects in step 8, and the holder names the register
        // records are read from the attribute values step 6 deletes. When the whole Connected System is being
        // deleted, its attributes, and so these register entries, go too, later in the same transaction.
        await RetiredGeneratedValueSql.RetireForConnectedSystemAsync(Repository.Database, connectedSystemId);

        // 0. Post-clear reconciliation (#1605): record which Metaverse Objects are joined to this system
        // RIGHT NOW, before anything below removes the evidence. A re-clear before the sweep has consumed
        // the previous set replaces it outright (delete then insert) rather than accumulating stale rows.
        // Deliberately skipped for Connected System deletion (recordJoinsForReconciliation=false): the
        // system is ceasing to exist, so there is nothing for a later sweep to reconcile against.
        var joinRecordsWritten = 0;
        if (recordJoinsForReconciliation)
        {
            await Repository.Database.Database.ExecuteSqlRawAsync(
                @"DELETE FROM ""ConnectorSpaceClearJoinRecords"" WHERE ""ConnectedSystemId"" = {0}",
                connectedSystemId);

            // bulk-sql-column-exemption: narrow reconciliation marker capturing joins before a Connector Space clear.
            joinRecordsWritten = await Repository.Database.Database.ExecuteSqlRawAsync(
                @"INSERT INTO ""ConnectorSpaceClearJoinRecords"" (""ConnectedSystemId"", ""MetaverseObjectId"", ""ClearedAt"")
                  SELECT DISTINCT ""ConnectedSystemId"", ""MetaverseObjectId"", {1}
                  FROM ""ConnectedSystemObjects""
                  WHERE ""ConnectedSystemId"" = {0} AND ""MetaverseObjectId"" IS NOT NULL",
                connectedSystemId, DateTime.UtcNow);
        }

        // 1. Delete PendingExportAttributeValueChanges (child of PendingExport)
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""PendingExportAttributeValueChanges""
              WHERE ""PendingExportId"" IN (SELECT ""Id"" FROM ""PendingExports"" WHERE ""ConnectedSystemId"" = {0})",
            connectedSystemId);

        // 2. Delete PendingExports
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""PendingExports"" WHERE ""ConnectedSystemId"" = {0}",
            connectedSystemId);

        // 3. Delete DeferredReferences for this system
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""DeferredReferences"" WHERE ""TargetSystemId"" = {0}",
            connectedSystemId);

        // 4. Disconnect CSOs from MVOs (clear MetaverseObjectId FK)
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"UPDATE ""ConnectedSystemObjects"" SET ""MetaverseObjectId"" = NULL WHERE ""ConnectedSystemId"" = {0}",
            connectedSystemId);

        // 5. On the delete-history path, remove the ConnectedSystemObjectChanges. On the preserve-history path they are
        //    kept as they are: they name their objects by plain id, with no foreign key, so the delete below leaves them
        //    naming objects that are gone, as history should (#2669).
        if (deleteChangeHistory)
        {
            // Delete change attribute values first (child records)
            await Repository.Database.Database.ExecuteSqlRawAsync(
                @"DELETE FROM ""ConnectedSystemObjectChangeAttributeValues""
                  WHERE ""ConnectedSystemObjectChangeAttributeId"" IN (
                    SELECT ca.""Id"" FROM ""ConnectedSystemObjectChangeAttributes"" ca
                    INNER JOIN ""ConnectedSystemObjectChanges"" c ON ca.""ConnectedSystemChangeId"" = c.""Id""
                    WHERE c.""ConnectedSystemId"" = {0}
                  )",
                connectedSystemId);

            // Delete change attributes
            await Repository.Database.Database.ExecuteSqlRawAsync(
                @"DELETE FROM ""ConnectedSystemObjectChangeAttributes""
                  WHERE ""ConnectedSystemChangeId"" IN (
                    SELECT ""Id"" FROM ""ConnectedSystemObjectChanges"" WHERE ""ConnectedSystemId"" = {0}
                  )",
                connectedSystemId);

            // Delete the changes themselves
            await Repository.Database.Database.ExecuteSqlRawAsync(
                @"DELETE FROM ""ConnectedSystemObjectChanges"" WHERE ""ConnectedSystemId"" = {0}",
                connectedSystemId);
        }

        // 6. Delete CSO attribute values
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ConnectedSystemObjectAttributeValues""
              WHERE ""ConnectedSystemObjectId"" IN (SELECT ""Id"" FROM ""ConnectedSystemObjects"" WHERE ""ConnectedSystemId"" = {0})",
            connectedSystemId);

        // 7. (Run Profile Execution Items keep the ids of the CSOs deleted below as history; nothing to clear, #2669.)

        // 7b. Null the staged unresolved reference held by metaverse attribute values that point at a CSO in this
        //     system. This FK does not cascade, so it would otherwise block the CSO delete below. The metaverse
        //     object and its attribute values are retained; only the now-unresolvable reference is cleared.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"UPDATE ""MetaverseObjectAttributeValues"" SET ""UnresolvedReferenceValueId"" = NULL
              WHERE ""UnresolvedReferenceValueId"" IN (SELECT ""Id"" FROM ""ConnectedSystemObjects"" WHERE ""ConnectedSystemId"" = {0})",
            connectedSystemId);

        // 8. Delete CSOs
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ConnectedSystemObjects"" WHERE ""ConnectedSystemId"" = {0}",
            connectedSystemId);

        // 9. Delete the Partitions' Delta Import watermarks (#2715, Decision 4): an empty Connector Space has no
        //    baseline, so each Partition's next Delta Import must read every object in it rather than only the changes
        //    after a point the cleared objects were read from. On Connected System deletion the rows would go by cascade
        //    anyway; removing them here keeps the clear and the delete saying the same thing.
        var partitionWatermarksRemoved = await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ConnectedSystemPartitionWatermarks"" WHERE ""ConnectedSystemId"" = {0}",
            connectedSystemId);

        if (ownsTransaction)
            await transaction!.CommitAsync();

        Log.Information("DeleteAllConnectedSystemObjectsAndDependenciesAsync: Completed for Connected System {Id}. Removed {PendingExports} Pending Exports, {Csos} CSOs, {PartitionWatermarks} Partition watermark(s), wrote {JoinRecords} reconciliation join record(s)",
            connectedSystemId, pendingExportCount, csoCount, partitionWatermarksRemoved, joinRecordsWritten);

        return new ClearConnectedSystemResult
        {
            PendingExportsRemoved = pendingExportCount,
            ConnectedSystemObjectsRemoved = csoCount,
            JoinRecordsWritten = joinRecordsWritten,
            PartitionWatermarksRemoved = partitionWatermarksRemoved
        };
    }

    /// <inheritdoc />
    public async Task<ClearConnectedSystemResult> ClearConnectorSpaceAsync(int connectedSystemId, bool deleteChangeHistory, string? persistedConnectorDataAfterClear)
    {
        // One transaction for the objects and every Delta Import starting point (#2724): a clear that removed the objects
        // but left the watermark would have the next Delta Import read only the changes after it, and never bring the
        // rest back. The deletion helper enrols in this transaction rather than starting its own.
        var ownsTransaction = Repository.Database.Database.CurrentTransaction == null;
        await using var transaction = ownsTransaction ? await Repository.Database.Database.BeginTransactionAsync() : null;

        var result = await DeleteAllConnectedSystemObjectsAndDependenciesAsync(connectedSystemId, deleteChangeHistory, recordJoinsForReconciliation: true);

        // A single-column write that touches no tracked state; the caller keeps any tracked instance in step.
        await Repository.Database.ConnectedSystems
            .Where(cs => cs.Id == connectedSystemId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(cs => cs.PersistedConnectorData, persistedConnectorDataAfterClear)
                // Nothing is left of an import that stopped part-way, so nothing is left for a synchronisation to misread (#2521).
                .SetProperty(cs => cs.ImportIncompleteSince, (DateTime?)null));

        if (ownsTransaction)
            await transaction!.CommitAsync();

        return result;
    }

    /// <inheritdoc />
    public async Task<List<Guid>> GetConnectorSpaceClearJoinRecordedMetaverseObjectIdsAsync(int connectedSystemId)
    {
        return await Repository.Database.ConnectorSpaceClearJoinRecords
            .AsNoTracking()
            .Where(r => r.ConnectedSystemId == connectedSystemId)
            .Select(r => r.MetaverseObjectId)
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<List<Guid>> GetConnectorSpaceClearJoinRecordedMetaverseObjectIdsWithoutRejoinAsync(int connectedSystemId)
    {
        // A single correlated NOT EXISTS query (EF translates the nested .Any() this way on PostgreSQL),
        // so the #1605 shortfall check costs one round trip regardless of how many objects were recorded.
        // Plain EF LINQ rather than raw SQL specifically so it also runs, unmodified, against the EF
        // in-memory provider the workflow test harness uses.
        return await Repository.Database.ConnectorSpaceClearJoinRecords
            .AsNoTracking()
            .Where(r => r.ConnectedSystemId == connectedSystemId)
            .Where(r => !Repository.Database.ConnectedSystemObjects.Any(cso =>
                cso.MetaverseObjectId == r.MetaverseObjectId && cso.ConnectedSystemId == connectedSystemId))
            .Select(r => r.MetaverseObjectId)
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task DeleteConnectorSpaceClearJoinRecordsAsync(int connectedSystemId)
    {
        // Reached from the end of every completed sweep (ExecuteStrandedValueSweepAsync), so the in-memory
        // test provider's raw-SQL limitation applies here too; the established pattern (see
        // SetStrandedValueSweepArmedAtAsync) is a narrow tracked fallback with the same semantics.
        if (Repository.Database.Database.IsRelational())
        {
            await Repository.Database.Database.ExecuteSqlRawAsync(
                @"DELETE FROM ""ConnectorSpaceClearJoinRecords"" WHERE ""ConnectedSystemId"" = {0}",
                connectedSystemId);
            return;
        }

        var records = await Repository.Database.ConnectorSpaceClearJoinRecords
            .AsTracking()
            .Where(r => r.ConnectedSystemId == connectedSystemId)
            .ToListAsync();
        if (records.Count == 0)
            return;
        Repository.Database.ConnectorSpaceClearJoinRecords.RemoveRange(records);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task DeleteConnectedSystemAsync(int connectedSystemId, bool deleteChangeHistory = false)
    {
        // The in-memory test provider does not support raw SQL; tracked fallback with the same semantics
        // (the established pattern; see DeleteSyncRuleAsync). Production always takes the relational path.
        if (!Repository.Database.Database.IsRelational())
        {
            await DeleteConnectedSystemViaTrackedFallbackAsync(connectedSystemId);
            return;
        }

        // Use raw SQL for bulk deletion - much faster than EF Core tracking. The whole operation runs in one
        // transaction so a mid-sequence failure rolls back rather than leaving a half-deleted system (fast/hard
        // failure over corrupted state). Delete order follows the dependency graph; foreign keys from retained
        // audit/history rows are nulled before their targets are removed.
        Log.Information("DeleteConnectedSystemAsync: Starting bulk deletion for Connected System {Id}, deleteChangeHistory={DeleteHistory}",
            connectedSystemId, deleteChangeHistory);

        // Large systems delete many rows under one transaction; raise the command timeout to match the bulk-insert
        // paths, restoring it after a successful commit.
        var previousTimeout = Repository.Database.Database.GetCommandTimeout();
        Repository.Database.Database.SetCommandTimeout(PostgresDataRepository.BulkOperationCommandTimeoutSeconds);

        // This method owns the transaction; the CSO-deletion helper below detects the ambient transaction and
        // enrols in it rather than starting its own (Npgsql does not support nested transactions).
        var ownsTransaction = Repository.Database.Database.CurrentTransaction == null;
        await using var transaction = ownsTransaction ? await Repository.Database.Database.BeginTransactionAsync() : null;

        // Capture the id sets the audit severing keys on BEFORE their rows are deleted, so any TRACKED Activity
        // instances can be fixed up to match the database once the deletion commits (raw SQL, and the ON DELETE
        // SET NULL it sets off, bypass the change tracker; see the tracker fix-up after the commit below).
        var severedSyncRuleIds = await Repository.Database.SyncRules
            .Where(sr => sr.ConnectedSystemId == connectedSystemId)
            .Select(sr => sr.Id)
            .ToListAsync();
        var severedRunProfileIds = await Repository.Database.ConnectedSystemRunProfiles
            .Where(rp => rp.ConnectedSystemId == connectedSystemId)
            .Select(rp => rp.Id)
            .ToListAsync();

        // 1. Delete all CSOs and their dependencies (also nulls the unresolved-reference; on the preserve-history path the
        //    change records and execution items keep the deleted CSOs' ids as history, #2669).
        await DeleteAllConnectedSystemObjectsAndDependenciesAsync(connectedSystemId, deleteChangeHistory, recordJoinsForReconciliation: false);

        // 2. Sever audit and history foreign keys that reference rows deleted below. These rows are retained for
        //    audit; only the now-dead foreign key is nulled. They must be nulled before their targets are deleted.
        //    History naming this system's Synchronisation Rules (Activities.SyncRuleId and
        //    MetaverseObjectChanges.SyncRuleId) needs no statement here: the database clears it, ON DELETE SET NULL,
        //    as step 11 deletes the rules (#1990).

        // 2a. Activities referencing this system or its Run Profiles.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"UPDATE ""Activities"" SET ""ConnectedSystemRunProfileId"" = NULL
              WHERE ""ConnectedSystemRunProfileId"" IN (SELECT ""Id"" FROM ""ConnectedSystemRunProfiles"" WHERE ""ConnectedSystemId"" = {0})",
            connectedSystemId);
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"UPDATE ""Activities"" SET ""ConnectedSystemId"" = NULL WHERE ""ConnectedSystemId"" = {0}",
            connectedSystemId);

        // 2b. Metaverse attribute values contributed by this system: keep the value, null the contributor.
        //     Attribute recall (removing the values and re-evaluating precedence) is deliberately out of scope here;
        //     it is a sync-engine concern handled on CSO obsoletion, not bulk system deletion.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"UPDATE ""MetaverseObjectAttributeValues"" SET ""ContributedBySystemId"" = NULL WHERE ""ContributedBySystemId"" = {0}",
            connectedSystemId);

        // 2d. On the preserve-history path, retained ConnectedSystemObjectChanges reference the object types deleted
        //     in step 13; null that FK first. (On the delete-history path those change rows have already been removed.)
        //     Only deletion records carry it, so only they are written: the rest of the system's history is left alone.
        if (!deleteChangeHistory)
            await Repository.Database.Database.ExecuteSqlRawAsync(
                @"UPDATE ""ConnectedSystemObjectChanges"" SET ""DeletedObjectTypeId"" = NULL
                  WHERE ""ConnectedSystemId"" = {0} AND ""DeletedObjectTypeId"" IS NOT NULL",
                connectedSystemId);

        // 3. Delete Containers. Both ownership paths are covered: a Container belongs to this system either through
        //    its Partition or directly, and deleting only the Partition-owned ones stranded the rest. Descendants
        //    need no statement of their own; ParentContainerId cascades (see JimDbContext, "A Container owns the
        //    Containers discovered beneath it"), which is what lets a nested hierarchy go in one delete. Keyed on
        //    the top of each branch rather than walked recursively, because the database does the walking.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ConnectedSystemContainers""
              WHERE ""PartitionId"" IN (SELECT ""Id"" FROM ""ConnectedSystemPartitions"" WHERE ""ConnectedSystemId"" = {0})
                 OR ""ConnectedSystemId"" = {0}",
            connectedSystemId);

        // 4. Delete Run Profiles. Must be before Partitions: ConnectedSystemRunProfiles.PartitionId is a
        //    non-cascading FK to ConnectedSystemPartitions, so partitions cannot be deleted while Run Profiles
        //    still reference them.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ConnectedSystemRunProfiles"" WHERE ""ConnectedSystemId"" = {0}",
            connectedSystemId);

        // 5. Delete Partitions
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ConnectedSystemPartitions"" WHERE ""ConnectedSystemId"" = {0}",
            connectedSystemId);

        // 6. Delete SyncRuleMappingSources (child of SyncRuleMapping)
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""SyncRuleMappingSources""
              WHERE ""SyncRuleMappingId"" IN (
                SELECT srm.""Id"" FROM ""SyncRuleMappings"" srm
                INNER JOIN ""SyncRules"" sr ON srm.""SyncRuleId"" = sr.""Id""
                WHERE sr.""ConnectedSystemId"" = {0}
              )",
            connectedSystemId);

        // 7. Delete SyncRuleMappings (Attribute Flow Rules)
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""SyncRuleMappings""
              WHERE ""SyncRuleId"" IN (SELECT ""Id"" FROM ""SyncRules"" WHERE ""ConnectedSystemId"" = {0})",
            connectedSystemId);

        // 8. Delete SyncRuleScopingCriteria (child of SyncRuleScopingCriteriaGroup)
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""SyncRuleScopingCriteria""
              WHERE ""SyncRuleScopingCriteriaGroupId"" IN (
                SELECT scg.""Id"" FROM ""SyncRuleScopingCriteriaGroups"" scg
                INNER JOIN ""SyncRules"" sr ON scg.""SyncRuleId"" = sr.""Id""
                WHERE sr.""ConnectedSystemId"" = {0}
              )",
            connectedSystemId);

        // 9. Delete SyncRuleScopingCriteriaGroups
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""SyncRuleScopingCriteriaGroups""
              WHERE ""SyncRuleId"" IN (SELECT ""Id"" FROM ""SyncRules"" WHERE ""ConnectedSystemId"" = {0})",
            connectedSystemId);

        // 9b. Sweep Scoping Criteria orphaned from their rule that still compare one of this system's attributes. Removing
        //     a group or a criterion used to sever it rather than delete it (the same failure as #1589's matching rules),
        //     leaving rows steps 8 and 9 cannot reach through the system's rules; they then refuse the attribute delete
        //     at step 12 and the whole deletion rolls back. The save path now deletes properly, but existing
        //     deployments may already hold orphans. Any criterion still naming one of this system's attributes after
        //     step 9 compares an attribute that is about to stop existing, so it goes whatever group it hangs off.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""SyncRuleScopingCriteria""
              WHERE ""ConnectedSystemAttributeId"" IN (
                SELECT a.""Id"" FROM ""ConnectedSystemAttributes"" a
                INNER JOIN ""ConnectedSystemObjectTypes"" ot ON a.""ConnectedSystemObjectTypeId"" = ot.""Id""
                WHERE ot.""ConnectedSystemId"" = {0}
              )",
            connectedSystemId);

        // 10. Delete Object Matching Rules for this system. Both ownership foreign keys now cascade
        //     (CascadeOwnedConfigurationDeletes), so this statement is no longer what stops the deletes below
        //     failing; it is kept because the sequence deletes rows explicitly and in a stated order rather than
        //     relying on cascades it cannot see, and because it removes the rules in one statement instead of
        //     twice over from two later ones. Their Sources are removed automatically via ON DELETE CASCADE.
        //     An OMR belongs to this system when it is scoped to one of its object types or one of its Synchronisation Rules.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ObjectMatchingRules""
              WHERE ""ConnectedSystemObjectTypeId"" IN (SELECT ""Id"" FROM ""ConnectedSystemObjectTypes"" WHERE ""ConnectedSystemId"" = {0})
                 OR ""SyncRuleId"" IN (SELECT ""Id"" FROM ""SyncRules"" WHERE ""ConnectedSystemId"" = {0})",
            connectedSystemId);

        // 10b. Sweep Object Matching Rules orphaned of both parents whose sources still reference this system's
        //      attributes. The save path used to sever rules from their owner rather than delete them (#1589),
        //      leaving parentless rows the scoped statement above cannot match; their sources then refuse the
        //      attribute delete at step 12 and the whole deletion rolls back. The save path now deletes properly,
        //      but existing deployments may already hold orphans, so the sequence has to clean them or the system
        //      can never be deleted. Their Sources are removed automatically via ON DELETE CASCADE.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ObjectMatchingRules"" omr
              WHERE omr.""ConnectedSystemObjectTypeId"" IS NULL
                AND omr.""SyncRuleId"" IS NULL
                AND EXISTS (
                    SELECT 1 FROM ""ObjectMatchingRuleSources"" s
                    INNER JOIN ""ConnectedSystemAttributes"" a ON s.""ConnectedSystemAttributeId"" = a.""Id""
                    INNER JOIN ""ConnectedSystemObjectTypes"" ot ON a.""ConnectedSystemObjectTypeId"" = ot.""Id""
                    WHERE s.""ObjectMatchingRuleId"" = omr.""Id"" AND ot.""ConnectedSystemId"" = {0}
                )",
            connectedSystemId);

        // 11. Delete Synchronisation Rules
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""SyncRules"" WHERE ""ConnectedSystemId"" = {0}",
            connectedSystemId);

        // 12. Delete Object Type Attributes. On the preserve-history path the change records' attribute rows keep naming
        //     them by plain id (#2931): no foreign key, so nothing in the history is written.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ConnectedSystemAttributes""
              WHERE ""ConnectedSystemObjectTypeId"" IN (SELECT ""Id"" FROM ""ConnectedSystemObjectTypes"" WHERE ""ConnectedSystemId"" = {0})",
            connectedSystemId);

        // 12b. Delete the Password Synchronisation configuration. It must go before the Object Types below:
        //      ConnectedSystemPasswordSynchronisations.TargetObjectTypeId is RESTRICT on purpose, so that deleting
        //      the Object Type holding a system's accounts cannot leave the configuration aimed at nothing. Deleting
        //      the whole Connected System is the case that RESTRICT is not meant to stop, and the configuration
        //      cascades from ConnectedSystems, but the cascade only fires at step 16; without this statement the
        //      Object Type delete below is refused and the entire deletion rolls back.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ConnectedSystemPasswordSynchronisations"" WHERE ""ConnectedSystemId"" = {0}",
            connectedSystemId);

        // 12c. Delete the configuration changes awaiting synchronisation (#2615), applied ones included. Both of their
        //      ownership foreign keys cascade (from the Connected System and from the Object Types deleted next), so
        //      this statement is not what stops the deletes below failing; it is kept because the sequence removes rows
        //      explicitly and in a stated order rather than relying on cascades it cannot see. Their references to the
        //      Synchronisation Rules (deleted at step 11) and to Activities are SET NULL and need no statement.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ConfigurationChangeSynchronisations"" WHERE ""ConnectedSystemId"" = {0}",
            connectedSystemId);

        // 13. Delete Object Types
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ConnectedSystemObjectTypes"" WHERE ""ConnectedSystemId"" = {0}",
            connectedSystemId);

        // 14. Delete Setting Values
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ConnectedSystemSettingValues"" WHERE ""ConnectedSystemId"" = {0}",
            connectedSystemId);

        // 15. Delete the discovered Password Policy. The EF model cascades this, but deletion here is raw SQL
        // against the parent row, which bypasses the cascade and would hit a foreign key violation instead.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ConnectedSystemPasswordPolicies"" WHERE ""ConnectedSystemId"" = {0}",
            connectedSystemId);

        // 15b. Delete post-clear reconciliation join records (#1605). Step 1 above skips writing new ones
        // for a deletion (recordJoinsForReconciliation=false), but a system deleted after an earlier clear
        // may still hold rows from that clear; the foreign key to ConnectedSystems would cascade this
        // anyway, but the sequence removes it explicitly like everything else, ahead of the system row.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ConnectorSpaceClearJoinRecords"" WHERE ""ConnectedSystemId"" = {0}",
            connectedSystemId);

        // 15c. Delete Sync Rule Mapping Generation Exclusions naming this system as excluded (Unique Value
        // Generation, #242). This covers exclusions on OTHER Connected Systems' generated mappings that name
        // this system; exclusions on this system's own generated mappings are already gone by step 7, cascading
        // through the mapping's SyncRuleMappingGeneration row. The foreign key to ConnectedSystems would cascade
        // this anyway, but the sequence removes it explicitly like everything else, ahead of the system row.
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""SyncRuleMappingGenerationExclusions"" WHERE ""ConnectedSystemId"" = {0}",
            connectedSystemId);

        // 16. Finally, delete the Connected System itself
        await Repository.Database.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""ConnectedSystems"" WHERE ""Id"" = {0}",
            connectedSystemId);

        if (ownsTransaction)
            await transaction!.CommitAsync();

        Repository.Database.Database.SetCommandTimeout(previousTimeout);

        // Mirror the audit severing (the raw SQL, and ON DELETE SET NULL as the rules go) onto any TRACKED
        // Activity instances. The worker's long-lived context holds the task's Activity tracked, and the
        // completion write that follows this deletion marks the whole entity Modified (UpdateDetachedSafe), so
        // without this fix-up it re-asserts the deleted system id and PostgreSQL refuses with 23503, poisoning
        // every later SaveChangesAsync on the context (the first #809 Synchronised Deprovisioning run died
        // exactly this way, after "system deleted"). Raw SQL writes must fix up tracked instances; the code
        // issuing the SQL owns it.
        FixUpTrackedActivitiesAfterConnectedSystemDelete(connectedSystemId, severedSyncRuleIds, severedRunProfileIds);

        Log.Information("DeleteConnectedSystemAsync: Completed bulk deletion for Connected System {Id}", connectedSystemId);
    }

    /// <summary>
    /// Re-synchronises tracked <see cref="JIM.Models.Activities.Activity"/> instances with the audit severing the
    /// Connected System deletion performed in the database (raw SQL UPDATEs, and ON DELETE SET NULL as the
    /// Synchronisation Rules go): any tracked Activity referencing the deleted system,
    /// one of its Synchronisation Rules, or one of its Run Profiles has that foreign key nulled in memory,
    /// exactly as the database now holds it. Enumeration runs with change detection suspended, because
    /// <c>ChangeTracker.Entries()</c> otherwise triggers <c>DetectChanges()</c>, which can attach untracked
    /// graphs hanging off tracked navigations mid-operation (see the tracker-surgery rule in src/CLAUDE.md).
    /// </summary>
    private void FixUpTrackedActivitiesAfterConnectedSystemDelete(
        int connectedSystemId,
        IReadOnlyCollection<int> severedSyncRuleIds,
        IReadOnlyCollection<int> severedRunProfileIds)
    {
        var changeTracker = Repository.Database.ChangeTracker;
        var autoDetectChangesWasEnabled = changeTracker.AutoDetectChangesEnabled;
        changeTracker.AutoDetectChangesEnabled = false;
        try
        {
            foreach (var trackedActivity in changeTracker.Entries<JIM.Models.Activities.Activity>().Select(entry => entry.Entity))
            {
                if (trackedActivity.ConnectedSystemId == connectedSystemId)
                    trackedActivity.ConnectedSystemId = null;
                if (trackedActivity.SyncRuleId.HasValue && severedSyncRuleIds.Contains(trackedActivity.SyncRuleId.Value))
                    trackedActivity.SyncRuleId = null;
                if (trackedActivity.ConnectedSystemRunProfileId.HasValue && severedRunProfileIds.Contains(trackedActivity.ConnectedSystemRunProfileId.Value))
                    trackedActivity.ConnectedSystemRunProfileId = null;
            }
        }
        finally
        {
            changeTracker.AutoDetectChangesEnabled = autoDetectChangesWasEnabled;
        }
    }

    /// <summary>
    /// The in-memory (non-relational) test-provider fallback for <see cref="DeleteConnectedSystemAsync"/>:
    /// tracked EF removals with the same observable semantics as the raw SQL sequence for the state the
    /// workflow test harness holds in the DbContext. Audit rows are retained with their now-dead foreign
    /// keys nulled (including attribute-value provenance, which the relational schema nulls via ON DELETE
    /// SET NULL); configuration and data rows are removed. Never taken by a relational provider.
    /// </summary>
    private async Task DeleteConnectedSystemViaTrackedFallbackAsync(int connectedSystemId)
    {
        var db = Repository.Database;

        // Retained audit/history rows: null the foreign keys that reference rows removed below.
        var systemRuleIds = await db.SyncRules.Where(sr => sr.ConnectedSystemId == connectedSystemId).Select(sr => sr.Id).ToListAsync();
        foreach (var activity in await db.Activities.AsTracking()
                     .Where(a => a.ConnectedSystemId == connectedSystemId
                                 || (a.SyncRuleId.HasValue && systemRuleIds.Contains(a.SyncRuleId.Value)))
                     .ToListAsync())
        {
            activity.ConnectedSystemId = null;
            activity.ConnectedSystemRunProfileId = null;
            if (activity.SyncRuleId.HasValue && systemRuleIds.Contains(activity.SyncRuleId.Value))
                activity.SyncRuleId = null;
        }
        foreach (var change in await db.MetaverseObjectChanges.AsTracking()
                     .Where(c => c.SyncRuleId.HasValue && systemRuleIds.Contains(c.SyncRuleId.Value)).ToListAsync())
            change.SyncRuleId = null;
        foreach (var attributeValue in await db.MetaverseObjectAttributeValues.AsTracking()
                     .Where(av => av.ContributedBySystemId == connectedSystemId
                                  || (av.ContributedBySyncRuleId.HasValue && systemRuleIds.Contains(av.ContributedBySyncRuleId.Value)))
                     .ToListAsync())
        {
            if (attributeValue.ContributedBySystemId == connectedSystemId)
                attributeValue.ContributedBySystemId = null;
            if (attributeValue.ContributedBySyncRuleId.HasValue && systemRuleIds.Contains(attributeValue.ContributedBySyncRuleId.Value))
                attributeValue.ContributedBySyncRuleId = null;
        }

        // Data and configuration rows, in dependency order. The in-memory provider applies configured
        // client-side cascades to tracked dependents, so children loaded by these tracked queries go with
        // their parents.
        db.PendingExports.RemoveRange(await db.PendingExports.AsTracking().Where(pe => pe.ConnectedSystemId == connectedSystemId).ToListAsync());
        db.ConnectedSystemObjects.RemoveRange(await db.ConnectedSystemObjects.AsTracking().Where(cso => cso.ConnectedSystemId == connectedSystemId).ToListAsync());
        db.ObjectMatchingRules.RemoveRange(await db.ObjectMatchingRules.AsTracking()
            .Where(omr => (omr.SyncRuleId.HasValue && systemRuleIds.Contains(omr.SyncRuleId.Value))
                          || (omr.ConnectedSystemObjectTypeId.HasValue && omr.ConnectedSystemObjectType!.ConnectedSystemId == connectedSystemId))
            .ToListAsync());
        db.SyncRules.RemoveRange(await db.SyncRules.AsTracking().Where(sr => sr.ConnectedSystemId == connectedSystemId).ToListAsync());
        db.ConnectedSystemRunProfiles.RemoveRange(await db.ConnectedSystemRunProfiles.AsTracking().Where(rp => rp.ConnectedSystemId == connectedSystemId).ToListAsync());
        db.ConnectedSystemContainers.RemoveRange(await db.ConnectedSystemContainers.AsTracking()
            .Where(c => (c.ConnectedSystem != null && c.ConnectedSystem.Id == connectedSystemId)
                        || (c.Partition != null && c.Partition.ConnectedSystem.Id == connectedSystemId)).ToListAsync());
        // The relational schema cascades these from the Partition and the Connected System; the in-memory provider
        // cascades only to tracked dependents, and nothing tracks a watermark, so they are removed explicitly.
        db.ConnectedSystemPartitionWatermarks.RemoveRange(await db.ConnectedSystemPartitionWatermarks.AsTracking()
            .Where(w => w.ConnectedSystemId == connectedSystemId).ToListAsync());
        db.ConnectedSystemPartitions.RemoveRange(await db.ConnectedSystemPartitions.AsTracking().Where(p => p.ConnectedSystem.Id == connectedSystemId).ToListAsync());
        db.ConnectedSystemAttributes.RemoveRange(await db.ConnectedSystemAttributes.AsTracking()
            .Where(a => a.ConnectedSystemObjectType != null && a.ConnectedSystemObjectType.ConnectedSystemId == connectedSystemId).ToListAsync());
        db.ConnectedSystemObjectTypes.RemoveRange(await db.ConnectedSystemObjectTypes.AsTracking().Where(t => t.ConnectedSystemId == connectedSystemId).ToListAsync());
        db.ConnectedSystemSettingValues.RemoveRange(await db.ConnectedSystemSettingValues.AsTracking().Where(sv => sv.ConnectedSystem.Id == connectedSystemId).ToListAsync());

        var connectedSystem = await db.ConnectedSystems.AsTracking().SingleOrDefaultAsync(cs => cs.Id == connectedSystemId);
        if (connectedSystem != null)
            db.ConnectedSystems.Remove(connectedSystem);

        await db.SaveChangesAsync();
        Log.Information("DeleteConnectedSystemAsync: Completed tracked-fallback deletion for Connected System {Id}", connectedSystemId);
    }

    public async Task<int> GetSyncRuleCountAsync(int connectedSystemId)
    {
        return await Repository.Database.SyncRules.CountAsync(sr => sr.ConnectedSystemId == connectedSystemId);
    }

    public async Task<IReadOnlyList<string>> GetSyncRuleNamesWithConnectionCriteriaToAsync(int connectedSystemId)
    {
        var db = Repository.Database;
        // Configuration-sized: every other system's export rule, since only an export rule can hold the criterion.
        var otherRules = await db.SyncRules
            .AsNoTracking()
            .Where(sr => sr.ConnectedSystemId != connectedSystemId && sr.Direction == SyncRuleDirection.Export)
            .Select(sr => new { sr.Id, sr.Name })
            .ToListAsync();

        var holding = await SyncRuleScopingTreeLoader.GetRuleIdsWithConnectionCriteriaToAsync(db, otherRules.Select(r => r.Id).ToList(), connectedSystemId);
        return otherRules.Where(r => holding.Contains(r.Id)).Select(r => r.Name).OrderBy(name => name, StringComparer.Ordinal).ToList();
    }

    public async Task<int> GetRunProfileCountAsync(int connectedSystemId)
    {
        return await Repository.Database.ConnectedSystemRunProfiles.CountAsync(rp => rp.ConnectedSystemId == connectedSystemId);
    }

    public async Task<int> GetPartitionCountAsync(int connectedSystemId)
    {
        return await Repository.Database.ConnectedSystemPartitions.CountAsync(p => p.ConnectedSystem.Id == connectedSystemId);
    }

    public async Task<int> GetContainerCountAsync(int connectedSystemId)
    {
        // Count containers that belong to this Connected System either:
        // 1. Directly via ConnectedSystem reference (top-level containers without partitions)
        // 2. Via Partition reference (containers within a partition)
        return await Repository.Database.ConnectedSystemContainers
            .CountAsync(c =>
                (c.ConnectedSystem != null && c.ConnectedSystem.Id == connectedSystemId) ||
                (c.Partition != null && c.Partition.ConnectedSystem.Id == connectedSystemId));
    }

    public async Task<int> GetActivityCountAsync(int connectedSystemId)
    {
        return await Repository.Database.Activities.CountAsync(a => a.ConnectedSystemId == connectedSystemId);
    }

    public async Task<int> GetJoinedMvoCountAsync(int connectedSystemId)
    {
        return await Repository.Database.ConnectedSystemObjects
            .Where(cso => cso.ConnectedSystemId == connectedSystemId && cso.MetaverseObjectId != null)
            .Select(cso => cso.MetaverseObjectId)
            .Distinct()
            .CountAsync();
    }

    public async Task<SynchronisationWorkerTask?> GetRunningSyncTaskAsync(int connectedSystemId)
    {
        // Get Run Profile IDs for this system
        var runProfileIds = await Repository.Database.ConnectedSystemRunProfiles
            .Where(rp => rp.ConnectedSystemId == connectedSystemId)
            .Select(rp => rp.Id)
            .ToListAsync();

        if (runProfileIds.Count == 0)
            return null;

        // Check for running sync tasks
        return await Repository.Database.SynchronisationWorkerTasks
            .Where(t => runProfileIds.Contains(t.ConnectedSystemRunProfileId) &&
                       (t.Status == WorkerTaskStatus.Queued || t.Status == WorkerTaskStatus.Processing))
            .OrderBy(t => t.Id)
            .FirstOrDefaultAsync();
    }
    #endregion

    #region Bulk SQL Helpers

    /// <summary>
    /// Bulk inserts ConnectedSystemObject rows using parameterised multi-row INSERT.
    /// Chunks automatically to stay within the PostgreSQL parameter limit.
    /// </summary>
    private async Task BulkInsertConnectedSystemObjectsRawAsync(List<ConnectedSystemObject> objects, Func<int, Task>? onBatchPersisted = null)
    {
        // Parameter order below MUST match CsoBulkColumns.ConnectedSystemObjects exactly.
        var columnsPerRow = CsoBulkColumns.ConnectedSystemObjects.Length;
        var chunkSize = BulkSqlHelpers.MaxParametersPerStatement / columnsPerRow;
        var totalPersisted = 0;

        foreach (var chunk in BulkSqlHelpers.ChunkList(objects, chunkSize))
        {
            var sql = new System.Text.StringBuilder();
            sql.Append($@"INSERT INTO ""ConnectedSystemObjects"" ({BulkSqlHelpers.ToQuotedList(CsoBulkColumns.ConnectedSystemObjects)}) VALUES ");

            var parameters = new List<object>();
            for (var i = 0; i < chunk.Count; i++)
            {
                if (i > 0) sql.Append(", ");
                var offset = i * columnsPerRow;
                sql.Append('(').Append(string.Join(", ", Enumerable.Range(offset, columnsPerRow).Select(p => $"{{{p}}}"))).Append(')');

                var cso = chunk[i];
                parameters.Add(cso.Id);
                parameters.Add(cso.ConnectedSystemId);
                parameters.Add(cso.Created);
                parameters.Add(BulkSqlHelpers.NullableParam(cso.LastUpdated, NpgsqlTypes.NpgsqlDbType.TimestampTz));
                parameters.Add(cso.TypeId);
                parameters.Add(cso.ExternalIdAttributeId);
                parameters.Add(BulkSqlHelpers.NullableParam(cso.SecondaryExternalIdAttributeId, NpgsqlTypes.NpgsqlDbType.Integer));
                parameters.Add((int)cso.Status);
                parameters.Add(BulkSqlHelpers.NullableParam(cso.MetaverseObjectId, NpgsqlTypes.NpgsqlDbType.Uuid));
                parameters.Add((int)cso.JoinType);
                parameters.Add(BulkSqlHelpers.NullableParam(cso.DateJoined, NpgsqlTypes.NpgsqlDbType.TimestampTz));
                parameters.Add(BulkSqlHelpers.NullableParam(cso.PartitionId, NpgsqlTypes.NpgsqlDbType.Integer));
                parameters.Add(cso.ScopeReviewPending);
                parameters.Add(BulkSqlHelpers.NullableParam(cso.LastScopeEvaluatedAt, NpgsqlTypes.NpgsqlDbType.TimestampTz));
                // SPEC-1082 D6: create writers ALWAYS write NULL for ImportStateHash/ImportStateFingerprint.
                // Two-phase create commits parent CSO rows before attribute values; a non-null hash
                // here could survive a subsequent value-write failure as a permanently believable lie.
                // The only legitimate stamp is StampImportStateAsync, run after values commit.
                parameters.Add(BulkSqlHelpers.NullableParam((Guid?)null, NpgsqlTypes.NpgsqlDbType.Uuid));
                parameters.Add(BulkSqlHelpers.NullableParam((Guid?)null, NpgsqlTypes.NpgsqlDbType.Uuid));
                parameters.Add(cso.DerivedInputChangePending);
                parameters.Add(BulkSqlHelpers.NullableParam((int?)cso.JoinMethod, NpgsqlTypes.NpgsqlDbType.Integer));
                parameters.Add(BulkSqlHelpers.NullableParam(cso.JoinSyncRuleId, NpgsqlTypes.NpgsqlDbType.Integer));
                parameters.Add(BulkSqlHelpers.NullableParam(cso.JoinSyncRuleName, NpgsqlTypes.NpgsqlDbType.Text));
                parameters.Add(BulkSqlHelpers.NullableParam(cso.JoinObjectMatchingRuleId, NpgsqlTypes.NpgsqlDbType.Integer));
                parameters.Add(BulkSqlHelpers.NullableParam(cso.JoinMatchValue, NpgsqlTypes.NpgsqlDbType.Text));
                // #2092: a created object is pending synchronisation. Always true, whatever the entity holds; the
                // caller's transaction commits the row, its attribute values and the mark together.
                parameters.Add(true);
                cso.SynchronisationPending = true;
                // #3334: a created object has shared no match yet.
                parameters.Add(BulkSqlHelpers.NullableParam((Guid?)null, NpgsqlTypes.NpgsqlDbType.Uuid));
                // #3356: nor has JIM disabled it.
                parameters.Add(BulkSqlHelpers.NullableParam((DateTime?)null, NpgsqlTypes.NpgsqlDbType.TimestampTz));
            }

            await Repository.Database.Database.ExecuteSqlRawAsync(sql.ToString(), parameters.ToArray());

            if (onBatchPersisted != null)
            {
                totalPersisted += chunk.Count;
                await onBatchPersisted(totalPersisted);
            }
        }
    }

    /// <summary>
    /// Bulk inserts ConnectedSystemObjectAttributeValue rows using Npgsql binary COPY (#988).
    /// Uses the parent CSO ID (shadow FK) passed explicitly since it's not a C# property.
    /// </summary>
    /// <remarks>
    /// Replaces the previous parameterised multi-row INSERT, which measured ~10k rows/sec effective
    /// at scale (3.88M rows = ~246s on a 209,984-object confirming import). Binary COPY is typically
    /// 5-10x faster for bulk row volumes like this. Mirrors
    /// <see cref="SyncRepository.PersistRpeiCsoChangesAsync"/>'s COPY helpers
    /// (<c>BulkInsertCsoChangeAttributeValuesRawAsync</c> in
    /// <c>SyncRepository.RpeiOperations.cs</c>) exactly: same connection handling (COPY on the
    /// underlying <see cref="NpgsqlConnection"/> participates in any ambient EF transaction
    /// automatically, so callers that wrap this in a transaction need no changes), same column
    /// ordering, same per-column <see cref="NpgsqlTypes.NpgsqlDbType"/> mapping and null handling.
    /// The non-relational (EF InMemory provider) fallback path in
    /// <see cref="UpdateConnectedSystemObjectsAsync"/> does not call this method and is untouched.
    /// </remarks>
    private async Task BulkInsertCsoAttributeValuesRawAsync(List<(Guid CsoId, ConnectedSystemObjectAttributeValue Value)> attributeValues)
    {
        if (attributeValues.Count == 0)
            return;

        var npgsqlConn = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(npgsqlConn);

        // Writer order below MUST match CsoBulkColumns.ConnectedSystemObjectAttributeValues exactly.
        await using var writer = await npgsqlConn.BeginBinaryImportAsync(
            $"""
            COPY "ConnectedSystemObjectAttributeValues" (
                {BulkSqlHelpers.ToQuotedList(CsoBulkColumns.ConnectedSystemObjectAttributeValues)}
            ) FROM STDIN (FORMAT binary)
            """);

        foreach (var (csoId, av) in attributeValues)
        {
            await writer.StartRowAsync();
            await writer.WriteAsync(av.Id, NpgsqlTypes.NpgsqlDbType.Uuid);
            await writer.WriteAsync(csoId, NpgsqlTypes.NpgsqlDbType.Uuid);
            await writer.WriteAsync(av.AttributeId, NpgsqlTypes.NpgsqlDbType.Integer);
            if (av.StringValue is not null)
                await writer.WriteAsync(av.StringValue, NpgsqlTypes.NpgsqlDbType.Text);
            else
                await writer.WriteNullAsync();
            if (av.DateTimeValue.HasValue)
                await writer.WriteAsync(DateTimeAttributeValue.ToCanonical(av.DateTimeValue.Value), NpgsqlTypes.NpgsqlDbType.TimestampTz);
            else
                await writer.WriteNullAsync();
            if (av.IntValue.HasValue)
                await writer.WriteAsync(av.IntValue.Value, NpgsqlTypes.NpgsqlDbType.Integer);
            else
                await writer.WriteNullAsync();
            if (av.LongValue.HasValue)
                await writer.WriteAsync(av.LongValue.Value, NpgsqlTypes.NpgsqlDbType.Bigint);
            else
                await writer.WriteNullAsync();
            if (av.DecimalValue.HasValue)
                await writer.WriteAsync(av.DecimalValue.Value, NpgsqlTypes.NpgsqlDbType.Numeric);
            else
                await writer.WriteNullAsync();
            if (av.ByteValue is not null)
                await writer.WriteAsync(av.ByteValue, NpgsqlTypes.NpgsqlDbType.Bytea);
            else
                await writer.WriteNullAsync();
            if (av.GuidValue.HasValue)
                await writer.WriteAsync(av.GuidValue.Value, NpgsqlTypes.NpgsqlDbType.Uuid);
            else
                await writer.WriteNullAsync();
            if (av.BoolValue.HasValue)
                await writer.WriteAsync(av.BoolValue.Value, NpgsqlTypes.NpgsqlDbType.Boolean);
            else
                await writer.WriteNullAsync();
            if (av.ReferenceValueId.HasValue)
                await writer.WriteAsync(av.ReferenceValueId.Value, NpgsqlTypes.NpgsqlDbType.Uuid);
            else
                await writer.WriteNullAsync();
            if (av.UnresolvedReferenceValue is not null)
                await writer.WriteAsync(av.UnresolvedReferenceValue, NpgsqlTypes.NpgsqlDbType.Text);
            else
                await writer.WriteNullAsync();
        }

        await writer.CompleteAsync();
    }

    /// <summary>
    /// Bulk inserts PendingExport rows using parameterised multi-row INSERT.
    /// </summary>

    /// <summary>
    /// Batch updates ConnectedSystemObject rows using UPDATE ... FROM (VALUES ...) pattern.
    /// Only the mutable columns in <see cref="CsoBulkColumns.ConnectedSystemObjectsUpdate"/> are
    /// written; the SET and alias lists are generated from that list, so a column added to it
    /// without extending the cast/parameter writers below fails loudly at runtime (column count
    /// mismatch) instead of being silently dropped.
    /// </summary>
    private async Task BulkUpdateConnectedSystemObjectsRawAsync(List<ConnectedSystemObject> objects)
    {
        // Id plus the mutable columns; cast/parameter order below MUST match
        // CsoBulkColumns.ConnectedSystemObjectsUpdate exactly.
        var columnsPerRow = 1 + CsoBulkColumns.ConnectedSystemObjectsUpdate.Length;
        var chunkSize = (BulkSqlHelpers.MaxParametersPerStatement - 1) / columnsPerRow;

        // Rows are locked in the database's uuid order, across the chunks and within each (the locked CTE), as the
        // synchronisation's join-state write locks them: this update runs in one transaction with the attribute value
        // changes it announces (#2092), so a different order could deadlock with a synchronisation writing the same rows.
        foreach (var chunk in BulkSqlHelpers.ChunkList(BulkSqlHelpers.OrderByDatabaseUuid(objects, cso => cso.Id), chunkSize))
        {
            var sql = new System.Text.StringBuilder();
            var lockParameterIndex = chunk.Count * columnsPerRow;
            sql.Append($@"WITH locked AS (SELECT ""Id"" FROM ""ConnectedSystemObjects"" WHERE ""Id"" = ANY({{{lockParameterIndex}}}) ORDER BY ""Id"" FOR NO KEY UPDATE) ");
            sql.Append(@"UPDATE ""ConnectedSystemObjects"" AS t SET ");
            sql.Append(string.Join(", ", CsoBulkColumns.ConnectedSystemObjectsUpdate.Select(c => $@"""{c}"" = v.""{c}""")));
            // #2092: an update is a change synchronisation must process. A constant, never the entity's value, so an
            // import holding an object loaded before a synchronisation cleared it still announces what it commits.
            sql.Append(@", ""SynchronisationPending"" = true");
            sql.Append(" FROM (VALUES ");

            var parameters = new List<object>();
            for (var i = 0; i < chunk.Count; i++)
            {
                if (i > 0) sql.Append(", ");
                var offset = i * columnsPerRow;
                sql.Append($"({{{offset}}}::uuid, {{{offset + 1}}}::timestamp with time zone, {{{offset + 2}}}::integer, {{{offset + 3}}}::uuid, {{{offset + 4}}}::integer, {{{offset + 5}}}::timestamp with time zone, {{{offset + 6}}}::integer, {{{offset + 7}}}::integer, {{{offset + 8}}}::integer, {{{offset + 9}}}::integer, {{{offset + 10}}}::integer, {{{offset + 11}}}::text, {{{offset + 12}}}::integer, {{{offset + 13}}}::text)");

                var cso = chunk[i];
                parameters.Add(cso.Id);
                parameters.Add(BulkSqlHelpers.NullableParam(cso.LastUpdated, NpgsqlTypes.NpgsqlDbType.TimestampTz));
                parameters.Add((int)cso.Status);
                parameters.Add(BulkSqlHelpers.NullableParam(cso.MetaverseObjectId, NpgsqlTypes.NpgsqlDbType.Uuid));
                parameters.Add((int)cso.JoinType);
                parameters.Add(BulkSqlHelpers.NullableParam(cso.DateJoined, NpgsqlTypes.NpgsqlDbType.TimestampTz));
                parameters.Add(cso.ExternalIdAttributeId);
                parameters.Add(BulkSqlHelpers.NullableParam(cso.SecondaryExternalIdAttributeId, NpgsqlTypes.NpgsqlDbType.Integer));
                parameters.Add(BulkSqlHelpers.NullableParam(cso.PartitionId, NpgsqlTypes.NpgsqlDbType.Integer));
                parameters.Add(BulkSqlHelpers.NullableParam((int?)cso.JoinMethod, NpgsqlTypes.NpgsqlDbType.Integer));
                parameters.Add(BulkSqlHelpers.NullableParam(cso.JoinSyncRuleId, NpgsqlTypes.NpgsqlDbType.Integer));
                parameters.Add(BulkSqlHelpers.NullableParam(cso.JoinSyncRuleName, NpgsqlTypes.NpgsqlDbType.Text));
                parameters.Add(BulkSqlHelpers.NullableParam(cso.JoinObjectMatchingRuleId, NpgsqlTypes.NpgsqlDbType.Integer));
                parameters.Add(BulkSqlHelpers.NullableParam(cso.JoinMatchValue, NpgsqlTypes.NpgsqlDbType.Text));
            }

            sql.Append(@") AS v(""Id"", ");
            sql.Append(BulkSqlHelpers.ToQuotedList(CsoBulkColumns.ConnectedSystemObjectsUpdate));
            sql.Append(@") WHERE t.""Id"" = v.""Id"" AND t.""Id"" IN (SELECT ""Id"" FROM locked)");
            parameters.Add(chunk.Select(cso => cso.Id).ToArray());

            await Repository.Database.Database.ExecuteSqlRawAsync(sql.ToString(), parameters.ToArray());
        }
    }

    /// <summary>
    /// Batch updates only the join state (<see cref="CsoBulkColumns.ConnectedSystemObjectsJoinStateUpdate"/>) on
    /// ConnectedSystemObject rows using UPDATE ... FROM (VALUES ...) pattern.
    /// Used during sync page flush where only join state has changed and a full column update is unnecessary.
    /// </summary>
    private async Task<int> BulkUpdateConnectedSystemObjectJoinStatesRawAsync(List<ConnectedSystemObject> objects,
        IReadOnlyDictionary<Guid, uint>? synchronisationPendingSeenRowVersions)
    {
        // Id plus the join state plus the row version the synchronisation's page load read; cast/parameter order below
        // MUST match CsoBulkColumns.ConnectedSystemObjectsJoinStateUpdate exactly.
        var columnsPerRow = 2 + CsoBulkColumns.ConnectedSystemObjectsJoinStateUpdate.Length;
        var chunkSize = (BulkSqlHelpers.MaxParametersPerStatement - 1) / columnsPerRow;
        var clearedIds = new HashSet<Guid>();

        var connection = (NpgsqlConnection)Repository.Database.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        var transaction = (NpgsqlTransaction?)Repository.Database.Database.CurrentTransaction?.GetDbTransaction();

        // Rows are locked in the database's uuid order (the locked CTE), as the import's update locks them, so the two
        // cannot deadlock over the same rows (#2092).
        foreach (var chunk in BulkSqlHelpers.ChunkList(BulkSqlHelpers.OrderByDatabaseUuid(objects, cso => cso.Id), chunkSize))
        {
            // The synchronisation-pending mark (#2092) is cleared in the same statement as the join it led to, and only
            // where the row is unchanged since the page load (the SET expressions read the row as it was before this
            // write): this write moves the row's xmin, so a guarded clear issued after it could never apply, and every
            // newly joined object would be processed again by the next run. A row written after the load (an import's
            // further change) keeps its mark. Positional parameters ($n), since the statement returns the cleared rows.
            var sql = new System.Text.StringBuilder();
            sql.Append($@"WITH locked AS (SELECT ""Id"" FROM ""ConnectedSystemObjects"" WHERE ""Id"" = ANY(${chunk.Count * columnsPerRow + 1}::uuid[]) ORDER BY ""Id"" FOR NO KEY UPDATE) ");
            sql.Append(@"UPDATE ""ConnectedSystemObjects"" AS t SET ");
            sql.Append(string.Join(", ", CsoBulkColumns.ConnectedSystemObjectsJoinStateUpdate.Select(c => $@"""{c}"" = v.""{c}""")));
            sql.Append(@", ""SynchronisationPending"" = CASE WHEN v.""SeenRowVersion"" IS NOT NULL AND t.xmin = v.""SeenRowVersion"" THEN false ELSE t.""SynchronisationPending"" END");
            sql.Append(" FROM (VALUES ");

            await using var command = new NpgsqlCommand { Connection = connection, Transaction = transaction };
            for (var i = 0; i < chunk.Count; i++)
            {
                if (i > 0) sql.Append(", ");
                var p = i * columnsPerRow;
                sql.Append($"(${p + 1}::uuid, ${p + 2}::uuid, ${p + 3}::integer, ${p + 4}::timestamp with time zone, ${p + 5}::integer, ${p + 6}::integer, ${p + 7}::text, ${p + 8}::integer, ${p + 9}::text, ${p + 10}::xid)");

                var cso = chunk[i];
                uint? seenRowVersion = synchronisationPendingSeenRowVersions != null &&
                                       synchronisationPendingSeenRowVersions.TryGetValue(cso.Id, out var seen) ? seen : null;
                command.Parameters.Add(new NpgsqlParameter { Value = cso.Id, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
                command.Parameters.Add(BulkSqlHelpers.NullableParam(cso.MetaverseObjectId, NpgsqlTypes.NpgsqlDbType.Uuid));
                command.Parameters.Add(new NpgsqlParameter { Value = (int)cso.JoinType, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Integer });
                command.Parameters.Add(BulkSqlHelpers.NullableParam(cso.DateJoined, NpgsqlTypes.NpgsqlDbType.TimestampTz));
                command.Parameters.Add(BulkSqlHelpers.NullableParam((int?)cso.JoinMethod, NpgsqlTypes.NpgsqlDbType.Integer));
                command.Parameters.Add(BulkSqlHelpers.NullableParam(cso.JoinSyncRuleId, NpgsqlTypes.NpgsqlDbType.Integer));
                command.Parameters.Add(BulkSqlHelpers.NullableParam(cso.JoinSyncRuleName, NpgsqlTypes.NpgsqlDbType.Text));
                command.Parameters.Add(BulkSqlHelpers.NullableParam(cso.JoinObjectMatchingRuleId, NpgsqlTypes.NpgsqlDbType.Integer));
                command.Parameters.Add(BulkSqlHelpers.NullableParam(cso.JoinMatchValue, NpgsqlTypes.NpgsqlDbType.Text));
                command.Parameters.Add(BulkSqlHelpers.NullableParam(seenRowVersion, NpgsqlTypes.NpgsqlDbType.Xid));
            }

            sql.Append(@") AS v(""Id"", ");
            sql.Append(BulkSqlHelpers.ToQuotedList(CsoBulkColumns.ConnectedSystemObjectsJoinStateUpdate));
            sql.Append(@", ""SeenRowVersion"") WHERE t.""Id"" = v.""Id"" AND t.""Id"" IN (SELECT ""Id"" FROM locked)");
            command.Parameters.Add(new NpgsqlParameter { Value = chunk.Select(cso => cso.Id).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid });
            sql.Append(@" RETURNING t.""Id"", v.""SeenRowVersion"" IS NOT NULL AND NOT t.""SynchronisationPending""");
            command.CommandText = sql.ToString();

            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                if (reader.GetBoolean(1))
                    clearedIds.Add(reader.GetGuid(0));
            }
        }

        ConnectedSystemObjectMarkFixUp.Apply(Repository.Database, cso => clearedIds.Contains(cso.Id), cso => cso.SynchronisationPending, value: false);
        return clearedIds.Count;
    }

    /// <summary>
    /// Batch updates PendingExport rows using UPDATE ... FROM (VALUES ...) pattern.
    /// Updates: Status, ChangeType, ErrorCount, FailingSince, LastAttemptedAt,
    /// LastErrorMessage, LastErrorStackTrace, HasUnresolvedReferences, ConnectedSystemObjectId, LastErrorMessageDetailJson.
    /// </summary>
    private async Task BulkUpdatePendingExportsRawAsync(List<PendingExport> exports)
    {
        // The attribute value changes are written first, while each Pending Export still holds the status it had, and
        // the Pending Exports second. The order applies to every caller, and matters wherever the two statements do not
        // commit together (UpdatePendingExportAsync runs them without a transaction; UpdatePendingExportsAsync commits
        // them as one, #2083):
        //  - A delivery waits while an export to the account is Executing, and completes an enable the export held back
        //    for want of a password once it reads the hold (AwaitsInitialPassword, #2173, #2158). Written in this order,
        //    the hold is readable before the export stops being in flight, so no delivery can find neither.
        //  - A crash between the two leaves sent changes under a Pending Export still Executing, which
        //    RecoverStrandedExecutingPendingExportsAsync resolves to Exported at the next start. The opposite order
        //    would leave a Pending Export recorded as Exported over changes never marked as sent.
        // Reconciliation and the unreconciled-hold sweep both skip Executing Pending Exports, so nothing misreads the
        // moment in between.
        //
        // Persists the attribute value change statuses (Status, ExportAttemptCount, LastExportedAt, LastImportedValue,
        // AwaitsInitialPassword). Without this, reconciliation during confirming import cannot find
        // ExportedPendingConfirmation changes and the PE is never confirmed/deleted, causing stale Create exports on
        // re-evaluation.
        await BulkUpdatePendingExportAttributeValueChangesRawAsync(exports);
        await BulkUpdatePendingExportRowsRawAsync(exports);
    }

    /// <summary>
    /// Writes the Pending Export rows themselves, every export-result column (the changes are written by the caller, first).
    /// </summary>
    private async Task BulkUpdatePendingExportRowsRawAsync(List<PendingExport> exports)
    {
        const int columnsPerRow = 12; // Id + 11 mutable columns
        var chunkSize = BulkSqlHelpers.MaxParametersPerStatement / columnsPerRow;

        foreach (var chunk in BulkSqlHelpers.ChunkList(exports, chunkSize))
        {
            var sql = new System.Text.StringBuilder();
            // Cast/parameter order below MUST match PendingExportBulkColumns.PendingExportsExportResultUpdate exactly.
            sql.Append(@"UPDATE ""PendingExports"" AS t SET ");
            sql.Append(string.Join(", ", PendingExportBulkColumns.PendingExportsExportResultUpdate.Select(c => $@"""{c}"" = v.""{c}""")));
            sql.Append(" FROM (VALUES ");

            var parameters = new List<object>();
            for (var i = 0; i < chunk.Count; i++)
            {
                if (i > 0) sql.Append(", ");
                var offset = i * columnsPerRow;
                sql.Append($"({{{offset}}}::uuid, {{{offset + 1}}}::integer, {{{offset + 2}}}::integer, {{{offset + 3}}}::integer, {{{offset + 4}}}::timestamp with time zone, {{{offset + 5}}}::timestamp with time zone, {{{offset + 6}}}::text, {{{offset + 7}}}::text, {{{offset + 8}}}::boolean, {{{offset + 9}}}::uuid, {{{offset + 10}}}::text, {{{offset + 11}}}::boolean)");

                var pe = chunk[i];
                parameters.Add(pe.Id);
                parameters.Add((int)pe.Status);
                parameters.Add((int)pe.ChangeType);
                parameters.Add(pe.ErrorCount);
                parameters.Add(BulkSqlHelpers.NullableParam(pe.FailingSince, NpgsqlTypes.NpgsqlDbType.TimestampTz));
                parameters.Add(BulkSqlHelpers.NullableParam(pe.LastAttemptedAt, NpgsqlTypes.NpgsqlDbType.TimestampTz));
                parameters.Add(BulkSqlHelpers.NullableParam(pe.LastErrorMessage, NpgsqlTypes.NpgsqlDbType.Text));
                parameters.Add(BulkSqlHelpers.NullableParam(pe.LastErrorStackTrace, NpgsqlTypes.NpgsqlDbType.Text));
                parameters.Add(pe.HasUnresolvedReferences);
                parameters.Add(BulkSqlHelpers.NullableParam(pe.ConnectedSystemObjectId, NpgsqlTypes.NpgsqlDbType.Uuid));
                parameters.Add(BulkSqlHelpers.NullableParam(pe.LastErrorMessageDetailJson, NpgsqlTypes.NpgsqlDbType.Text));
                parameters.Add(pe.ReEnablesAccount);
            }

            sql.Append(@") AS v(""Id"", ");
            sql.Append(BulkSqlHelpers.ToQuotedList(PendingExportBulkColumns.PendingExportsExportResultUpdate));
            sql.Append(@") WHERE t.""Id"" = v.""Id""");

            await Repository.Database.Database.ExecuteSqlRawAsync(sql.ToString(), parameters.ToArray());
        }
    }

    /// <summary>
    /// Bulk updates PendingExportAttributeValueChange confirmation tracking columns via raw SQL.
    /// Called after export to persist the ExportedPendingConfirmation status set by UpdateAttributeChangeStatusesAfterExport,
    /// to persist reference resolution (StringValue, UnresolvedReferenceValue, ResolvedReferenceCsoId
    /// - issue #1079) stamped by ExportExecutionServer.TryResolveReferencesFromLookup, and the
    /// AwaitsInitialPassword mark the export run sets from the Connector's report (#2039), and the
    /// AwaitsExchange mark export staging sets on the connector-defined changes it hands to the Exchange queue (#2021).
    /// </summary>
    private async Task BulkUpdatePendingExportAttributeValueChangesRawAsync(List<PendingExport> exports)
    {
        var allChanges = exports
            .SelectMany(pe => pe.AttributeValueChanges)
            .ToList();

        if (allChanges.Count == 0)
            return;

        const int columnsPerRow = 10; // Id + 9 mutable columns
        var chunkSize = BulkSqlHelpers.MaxParametersPerStatement / columnsPerRow;

        foreach (var chunk in BulkSqlHelpers.ChunkList(allChanges, chunkSize))
        {
            var sql = new System.Text.StringBuilder();
            // Cast/parameter order below MUST match PendingExportBulkColumns.PendingExportAttributeValueChangesExportResultUpdate exactly.
            sql.Append(@"UPDATE ""PendingExportAttributeValueChanges"" AS t SET ");
            sql.Append(string.Join(", ", PendingExportBulkColumns.PendingExportAttributeValueChangesExportResultUpdate.Select(c => $@"""{c}"" = v.""{c}""")));
            sql.Append(" FROM (VALUES ");

            var parameters = new List<object>();
            for (var i = 0; i < chunk.Count; i++)
            {
                if (i > 0) sql.Append(", ");
                var offset = i * columnsPerRow;
                sql.Append($"({{{offset}}}::uuid, {{{offset + 1}}}::integer, {{{offset + 2}}}::integer, {{{offset + 3}}}::timestamp with time zone, {{{offset + 4}}}::text, {{{offset + 5}}}::text, {{{offset + 6}}}::text, {{{offset + 7}}}::uuid, {{{offset + 8}}}::boolean, {{{offset + 9}}}::boolean)");

                var avc = chunk[i];
                parameters.Add(avc.Id);
                parameters.Add((int)avc.Status);
                parameters.Add(avc.ExportAttemptCount);
                parameters.Add(BulkSqlHelpers.NullableParam(avc.LastExportedAt, NpgsqlTypes.NpgsqlDbType.TimestampTz));
                parameters.Add(BulkSqlHelpers.NullableParam(avc.StringValue, NpgsqlTypes.NpgsqlDbType.Text));
                parameters.Add(BulkSqlHelpers.NullableParam(avc.UnresolvedReferenceValue, NpgsqlTypes.NpgsqlDbType.Text));
                parameters.Add(BulkSqlHelpers.NullableParam(avc.LastImportedValue, NpgsqlTypes.NpgsqlDbType.Text));
                parameters.Add(BulkSqlHelpers.NullableParam(avc.ResolvedReferenceCsoId, NpgsqlTypes.NpgsqlDbType.Uuid));
                parameters.Add(avc.AwaitsInitialPassword);
                parameters.Add(avc.AwaitsExchange);
            }

            sql.Append(@") AS v(""Id"", ");
            sql.Append(BulkSqlHelpers.ToQuotedList(PendingExportBulkColumns.PendingExportAttributeValueChangesExportResultUpdate));
            sql.Append(@") WHERE t.""Id"" = v.""Id""");

            await Repository.Database.Database.ExecuteSqlRawAsync(sql.ToString(), parameters.ToArray());
        }
    }

    public async Task<List<Guid>> GetConnectedSystemObjectIdsByDateAttributeRangeAsync(int attributeId, DateTime? afterUtc, DateTime throughUtc)
    {
        // Superset candidate selection for the Temporal Scope Reconciler (#892). The composite
        // (AttributeId, DateTimeValue) partial index serves this equality-then-range predicate.
        // "DateTimeValue" IS NOT NULL also excludes any asserted-null marker rows. Correctness of the
        // final in/out-of-scope decision is the reconciler's in-memory full evaluation, so a generous
        // window here is safe; this query only narrows the set the evaluator has to consider.
        var sql = @"SELECT DISTINCT av.""ConnectedSystemObjectId"" AS ""Value""
                    FROM ""ConnectedSystemObjectAttributeValues"" av
                    WHERE av.""AttributeId"" = {0}
                      AND av.""DateTimeValue"" IS NOT NULL
                      AND av.""DateTimeValue"" <= {1}";
        var parameters = new List<object> { attributeId, throughUtc };
        if (afterUtc.HasValue)
        {
            sql += @"
                      AND av.""DateTimeValue"" > {2}";
            parameters.Add(afterUtc.Value);
        }

        return await Repository.Database.Database
            .SqlQueryRaw<Guid>(sql, parameters.ToArray())
            .ToListAsync();
    }

    public async Task<List<ConnectedSystemConfigurationScope>> GetConfigurationScopesAsync(IList<int> connectedSystemIds)
    {
        if (connectedSystemIds.Count == 0)
            return [];

        // Attribute Flow and matching references are projected in one pass over the rules, scoping criteria in a second
        // (below), then everything is grouped in memory. The result set is bounded by configuration size (rules and
        // their mappings), not by object counts, so it stays small.
        var references = await Repository.Database.SyncRules
            .Where(sr => connectedSystemIds.Contains(sr.ConnectedSystemId))
            .Select(sr => new
            {
                sr.ConnectedSystemId,
                SyncRuleId = sr.Id,
                sr.MetaverseObjectTypeId,
                FlowTargetAttributeIds = sr.AttributeFlowRules
                    .Where(m => m.TargetMetaverseAttributeId != null)
                    .Select(m => m.TargetMetaverseAttributeId!.Value),
                FlowSourceAttributeIds = sr.AttributeFlowRules
                    .SelectMany(m => m.Sources)
                    .Where(s => s.MetaverseAttributeId != null)
                    .Select(s => s.MetaverseAttributeId!.Value),
                MatchingAttributeIds = sr.ObjectMatchingRules
                    .Where(o => o.TargetMetaverseAttributeId != null)
                    .Select(o => o.TargetMetaverseAttributeId!.Value)
            })
            .ToListAsync();

        // Scoping criteria can sit at any depth of a rule's group tree, which a projection over navigations cannot
        // reach, so they are resolved separately; see SyncRuleScopingTreeLoader.
        var scopingAttributeIdsByRule = (await SyncRuleScopingTreeLoader.GetCriterionOwnershipAsync(
                Repository.Database, references.Select(r => r.SyncRuleId).ToList()))
            .Where(c => c.MetaverseAttributeId.HasValue)
            .GroupBy(c => c.SyncRuleId)
            .ToDictionary(g => g.Key, g => g.Select(c => c.MetaverseAttributeId!.Value).ToList());

        var bySystem = references.GroupBy(r => r.ConnectedSystemId)
            .ToDictionary(g => g.Key, g => new ConnectedSystemConfigurationScope
            {
                ConnectedSystemId = g.Key,
                SyncRuleIds = g.Select(r => r.SyncRuleId).ToHashSet(),
                MetaverseObjectTypeIds = g.Select(r => r.MetaverseObjectTypeId).ToHashSet(),
                MetaverseAttributeIds = g.SelectMany(r => r.FlowTargetAttributeIds
                        .Concat(r.FlowSourceAttributeIds)
                        .Concat(scopingAttributeIdsByRule.TryGetValue(r.SyncRuleId, out var scoping) ? scoping : [])
                        .Concat(r.MatchingAttributeIds))
                    .ToHashSet()
            });

        // Every requested system gets an entry, so a system with no Synchronisation Rules reports an empty scope
        // rather than being silently absent (which a caller could mistake for "not evaluated").
        return connectedSystemIds
            .Select(id => bySystem.TryGetValue(id, out var scope)
                ? scope
                : new ConnectedSystemConfigurationScope { ConnectedSystemId = id })
            .ToList();
    }

    #endregion
}
