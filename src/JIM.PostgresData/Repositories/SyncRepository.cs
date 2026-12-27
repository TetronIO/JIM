// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Localisation;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Models.Transactional.DTOs;
using JIM.Models.Utility;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using Serilog;

namespace JIM.PostgresData.Repositories;

/// <summary>
/// Production implementation of <see cref="ISyncRepository"/> for the Worker.
/// <para>
/// Delegates reads and simple writes to the shared EF Core repositories
/// (<see cref="PostgresDataRepository"/>). Hot-path bulk operations use direct SQL
/// via the raw SQL methods already in <c>ConnectedSystemRepository</c> and
/// <c>ActivitiesRepository</c>.
/// </para>
/// <para>
/// In a future phase, the hot-path methods will be migrated from the shared repositories
/// into this class with Worker-optimised direct SQL (COPY binary, batch UPDATE FROM VALUES).
/// </para>
/// </summary>
public partial class SyncRepository : ISyncRepository
{
    private readonly PostgresDataRepository _repo;
    private readonly JimDbContext _context;

    /// <summary>
    /// The connection string parallel writes open their own <see cref="NpgsqlConnection"/>s with. Built from the
    /// environment rather than from the EF DbContext, because <c>GetConnectionString()</c> can return null when the
    /// context is created via <c>DbContextFactory</c> with <c>DbContextOptions</c>; null when the environment cannot
    /// supply one, which keeps every write on the context's own connection. A test or benchmark points it at its own
    /// database, whose port the environment cannot carry.
    /// </summary>
    internal string? ConnectionStringForParallelWrites { get; set; }

    /// <summary>
    /// The most connections a parallel write uses; <see cref="ParallelBatchWriter.GetWriteParallelism"/> unless a test
    /// or benchmark sets it. A write uses fewer when its rows are few (<see cref="ConnectionsForWrite"/>).
    /// </summary>
    internal int? WriteParallelismOverride { get; set; }

    /// <summary>
    /// The rows a call must write before it goes parallel (#2872); <see cref="ParallelBatchWriter.MinimumRowsForParallelWrite"/>
    /// unless a test or benchmark sets it.
    /// </summary>
    internal int ParallelWriteRowThreshold { get; set; } = ParallelBatchWriter.MinimumRowsForParallelWrite;

    /// <summary>
    /// The rows each connection of a parallel write is given (#2669); <see cref="ParallelBatchWriter.RowsPerParallelConnection"/>
    /// unless a test or benchmark sets it. A test that forces the parallel path on a few rows sets it to 1, so the write
    /// uses every connection <see cref="WriteParallelismOverride"/> allows.
    /// </summary>
    internal int ParallelWriteRowsPerConnection { get; set; } = ParallelBatchWriter.RowsPerParallelConnection;

    private int WriteParallelism => WriteParallelismOverride ?? ParallelBatchWriter.GetWriteParallelism();

    /// <summary>
    /// The connections a bulk write of <paramref name="rowCount"/> rows uses: 1 on the context's own connection,
    /// otherwise the parallel connections it is spread across, scaled to its rows (#2669); see
    /// <see cref="ParallelBatchWriter.ConnectionsForWrite"/>. Every parallel writer takes its connection count from this,
    /// never from the write parallelism directly.
    /// </summary>
    internal int ConnectionsForWrite(int rowCount)
        => ParallelBatchWriter.ConnectionsForWrite(rowCount, WriteParallelism, ConnectionStringForParallelWrites,
            callerHoldsTransaction: _context.Database.CurrentTransaction != null, ParallelWriteRowThreshold, ParallelWriteRowsPerConnection);

    /// <summary>
    /// The connections a Pending Export create of <paramref name="rowCount"/> rows stages across while the caller holds a
    /// transaction (#2848): what <see cref="ConnectionsForWrite"/> would give it with no transaction open. Only that writer
    /// may ask: it stages rows no reader sees and nothing else holds, and makes them live in the caller's transaction (see
    /// <see cref="CreatePendingExportsAsync"/>), which no other writer does.
    /// </summary>
    private int ConnectionsForStagingBesideCallerTransaction(int rowCount)
        => ParallelBatchWriter.ConnectionsForWrite(rowCount, WriteParallelism, ConnectionStringForParallelWrites,
            callerHoldsTransaction: false, ParallelWriteRowThreshold, ParallelWriteRowsPerConnection);

    /// <summary>
    /// Whether a bulk write of <paramref name="rowCount"/> rows goes across parallel connections (#2872): whether
    /// <see cref="ConnectionsForWrite"/> gives it more than one.
    /// </summary>
    internal bool ShouldWriteInParallel(int rowCount) => ConnectionsForWrite(rowCount) > 1;

    /// <summary>
    /// Rows of one table that a failed parallel write committed and must remove (#2872), found by the given key column:
    /// the table's own <c>Id</c>, or the column naming the object a value row belongs to.
    /// </summary>
    /// <param name="Table">The table, always a name fixed in code, never anything a caller supplies.</param>
    /// <param name="KeyColumn">The column matched against <paramref name="Ids"/>, likewise fixed in code.</param>
    /// <param name="Ids">The keys of the rows the failed write committed.</param>
    /// <param name="Condition">A further condition a row must meet to be removed, likewise fixed in code; null for none.
    /// The Pending Export create (#2919) removes by every id it tried to write, and this keeps it to the rows still in the
    /// state it wrote them in.</param>
    private sealed record ParallelWriteRemoval(string Table, string KeyColumn, Guid[] Ids, string? Condition = null);

    /// <summary>
    /// Removes what a failed parallel write committed before it failed, so that the caller, which is about to receive
    /// the failure, finds nothing of the write: what the single-connection path's rollback leaves (#2872). A parallel
    /// write commits on each of its connections separately, and in phases, because rows on one connection must be
    /// committed before another connection's rows can reference them; a failure part-way is otherwise left behind as
    /// objects without their values. Runs on a connection of its own, in one transaction, the removals in the order
    /// given. Callers remove an object's attribute values before the object, rather than leaving them to the cascade:
    /// a value referencing another object of the same write (a group's member on the same page) holds a foreign key
    /// that PostgreSQL checks before the cascade has removed the value, so deleting both objects in one statement
    /// fails. Never throws: a removal that fails is logged as an error
    /// naming what remains, and the write's own failure is what propagates. What it cannot cover is the process
    /// itself dying between a commit and this removal; that leaves the same kind of remnant a crash between a
    /// synchronisation page's separately committed flush steps already can.
    /// </summary>
    private static async Task RemoveRowsOfFailedParallelWriteAsync(
        string connectionString,
        string writer,
        IReadOnlyList<ParallelWriteRemoval> removals)
    {
        var total = removals.Sum(r => r.Ids.Length);
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            foreach (var removal in removals.Where(r => r.Ids.Length > 0))
            {
                await using var command = new NpgsqlCommand(
                    $"""DELETE FROM "{removal.Table}" WHERE "{removal.KeyColumn}" = ANY(@ids){(removal.Condition == null ? "" : $" AND ({removal.Condition})")}""",
                    connection, transaction);
                command.CommandTimeout = PostgresDataRepository.BulkOperationCommandTimeoutSeconds;
                command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = removal.Ids });
                await command.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
            Log.Warning("{Writer}: the parallel write failed; removed the {Count} row(s) it had committed ({Tables}) so nothing of it remains",
                writer, total, string.Join(", ", removals.Select(r => $"{r.Ids.Length} from {r.Table}")));
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            Log.Error(ex, "{Writer}: the parallel write failed, and the {Count} row(s) it had committed could not be removed ({Tables}). " +
                "They remain without the rest of the write; first ids: {Ids}",
                writer, total, string.Join(", ", removals.Select(r => $"{r.Ids.Length} in {r.Table}")),
                string.Join(", ", removals.SelectMany(r => r.Ids).Take(20)));
        }
    }

    public SyncRepository(PostgresDataRepository repo)
    {
        _repo = repo;
        _context = repo.Database;

        // Build connection string for parallel writes. This may fail if environment variables
        // are not set (e.g., in unit tests), which is fine — parallel writes fall back to
        // single-connection mode when the connection string is null.
        try
        {
            ConnectionStringForParallelWrites = JimDbContext.BuildConnectionString();
        }
        catch
        {
            ConnectionStringForParallelWrites = null;
        }
    }

    #region Connected System Object — Reads

    public Task<int> GetConnectedSystemObjectCountAsync(int connectedSystemId, int? partitionId = null)
        => _repo.ConnectedSystems.GetConnectedSystemObjectCountAsync(connectedSystemId, partitionId);

    public Task<int> GetNonObsoleteConnectedSystemObjectCountAsync(int connectedSystemId, int? partitionId = null)
    {
        var query = _context.ConnectedSystemObjects
            .Where(cso => cso.ConnectedSystemId == connectedSystemId && cso.Status != ConnectedSystemObjectStatus.Obsolete);
        if (partitionId != null)
            query = query.Where(cso => cso.PartitionId == partitionId);
        return query.CountAsync();
    }

    public Task<int> GetConnectedSystemObjectModifiedSinceCountAsync(int connectedSystemId, DateTime modifiedSince)
        => _repo.ConnectedSystems.GetConnectedSystemObjectModifiedSinceCountAsync(connectedSystemId, modifiedSince);

    public Task<PagedResultSet<ConnectedSystemObject>> GetConnectedSystemObjectsAsync(int connectedSystemId, int page, int pageSize, int? knownTotalCount = null, Guid? afterId = null, int? objectTypeId = null, DateTime? createdOnOrAfter = null, IReadOnlyCollection<Guid>? onlyIds = null)
        => _repo.ConnectedSystems.GetConnectedSystemObjectsAsync(connectedSystemId, page, pageSize, knownTotalCount, afterId, objectTypeId, createdOnOrAfter, onlyIds);

    public Task<List<Guid>> GetConnectedSystemObjectIdsAsync(int connectedSystemId, int pageSize, Guid afterId, DateTime createdOnOrAfter)
        => _repo.ConnectedSystems.GetConnectedSystemObjectIdsAsync(connectedSystemId, pageSize, afterId, createdOnOrAfter);

    public Task<PagedResultSet<ConnectedSystemObject>> GetConnectedSystemObjectsModifiedSinceAsync(
        int connectedSystemId, DateTime modifiedSince, int page, int pageSize, int? knownTotalCount = null, Guid? afterId = null, int? objectTypeId = null, DateTime? createdOnOrAfter = null,
        SynchronisationValueLoadPlan? valueLoadPlan = null, IReadOnlyCollection<Guid>? onlyIds = null)
        => _repo.ConnectedSystems.GetConnectedSystemObjectsModifiedSinceAsync(connectedSystemId, modifiedSince, page, pageSize, knownTotalCount, afterId, objectTypeId, createdOnOrAfter, valueLoadPlan, onlyIds);

    public Task<List<Guid>> GetConnectedSystemObjectIdsModifiedSinceAsync(int connectedSystemId, DateTime modifiedSince, int pageSize, Guid afterId, DateTime createdOnOrAfter)
        => _repo.ConnectedSystems.GetConnectedSystemObjectIdsModifiedSinceAsync(connectedSystemId, modifiedSince, pageSize, afterId, createdOnOrAfter);

    public Task<List<(Guid Id, int ValueCount)>> GetConnectedSystemObjectValueCountsAsync(int connectedSystemId, int pageSize, Guid afterId, int? objectTypeId,
        DateTime? createdOnOrAfter, IReadOnlyCollection<Guid>? onlyIds, int valueCountCap)
        => _repo.ConnectedSystems.GetConnectedSystemObjectValueCountsAsync(connectedSystemId, pageSize, afterId, objectTypeId, createdOnOrAfter, onlyIds,
            valueCountCap);

    public Task<List<(Guid Id, int ValueCount)>> GetConnectedSystemObjectValueCountsModifiedSinceAsync(int connectedSystemId, DateTime modifiedSince,
        int pageSize, Guid afterId, int? objectTypeId, DateTime? createdOnOrAfter, IReadOnlyCollection<Guid>? onlyIds, int valueCountCap,
        SynchronisationValueLoadPlan? valueLoadPlan = null, IReadOnlyCollection<Guid>? earlierCandidateIds = null)
        => _repo.ConnectedSystems.GetConnectedSystemObjectValueCountsModifiedSinceAsync(connectedSystemId, modifiedSince, pageSize, afterId, objectTypeId,
            createdOnOrAfter, onlyIds, valueCountCap, valueLoadPlan, earlierCandidateIds);

    public Task<IReadOnlyDictionary<Guid, int>> GetConnectedSystemObjectValueCountsLoadedWholeOnPageAsync(IReadOnlyCollection<Guid> pageObjectIds,
        SynchronisationValueLoadPlan valueLoadPlan, int valueCountCap)
        => _repo.ConnectedSystems.GetConnectedSystemObjectValueCountsLoadedWholeOnPageAsync(pageObjectIds, valueLoadPlan, valueCountCap);

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectAsync(int connectedSystemId, Guid csoId)
        => _repo.ConnectedSystems.GetConnectedSystemObjectAsync(connectedSystemId, csoId);

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectWithAttributeValuesAsync(int connectedSystemId, Guid csoId)
    {
        // AsTracking required: the Include path CSO -> AttributeValues -> ReferenceValue(CSO) is a self-referencing
        // cycle EF Core forbids in a no-tracking query. The Metaverse Object is deliberately not included (#2598): a
        // tracked copy of a page's untracked Metaverse Object would let EF's fix-up repoint the page's Connected
        // System Objects at it.
        return _context.ConnectedSystemObjects
            .AsTracking()
            .AsSplitQuery()
            .Include(cso => cso.Type)
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.Attribute)
            .Include(cso => cso.AttributeValues)
            .ThenInclude(av => av.ReferenceValue)
            .ThenInclude(cso => cso!.Type)
            .SingleOrDefaultAsync(x => x.ConnectedSystemId == connectedSystemId && x.Id == csoId);
    }

    public Task<List<ConnectedSystemObjectExternalIdMatch?>> GetConnectedSystemObjectExternalIdMatchesAsync<T>(int connectedSystemId, int objectTypeId, int? partitionId,
        int attributeId, IReadOnlyList<T> attributeValues) where T : notnull
        => _repo.ConnectedSystems.GetConnectedSystemObjectExternalIdMatchesAsync(connectedSystemId, objectTypeId, partitionId, attributeId, attributeValues);

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsForDeletionDetectionAsync(int connectedSystemId, IReadOnlyCollection<Guid> csoIds)
        => _repo.ConnectedSystems.GetConnectedSystemObjectsForDeletionDetectionAsync(connectedSystemId, csoIds);

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectBySecondaryExternalIdAsync(
        int connectedSystemId, int objectTypeId, string secondaryExternalIdValue)
        => _repo.ConnectedSystems.GetConnectedSystemObjectBySecondaryExternalIdAsync(connectedSystemId, objectTypeId, secondaryExternalIdValue);

    public Task<IReadOnlyList<(string Value, Guid ConnectedSystemObjectId, ConnectedSystemObjectStatus Status)>> GetConnectedSystemObjectsBySecondaryExternalIdValuesAsync(
        int connectedSystemId, int objectTypeId, int secondaryExternalIdAttributeId, IReadOnlyCollection<string> secondaryExternalIdValues)
        => _repo.ConnectedSystems.GetConnectedSystemObjectsBySecondaryExternalIdValuesAsync(connectedSystemId, objectTypeId, secondaryExternalIdAttributeId, secondaryExternalIdValues);

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectBySecondaryExternalIdAnyTypeAsync(
        int connectedSystemId, string secondaryExternalIdValue)
        => _repo.ConnectedSystems.GetConnectedSystemObjectBySecondaryExternalIdAnyTypeAsync(connectedSystemId, secondaryExternalIdValue);

    public Task<Dictionary<string, CsoImportStateLookupEntry>> GetAllCsoImportStateLookupAsync(int connectedSystemId)
        => _repo.ConnectedSystems.GetAllCsoImportStateLookupAsync(connectedSystemId);

    public Task<Dictionary<string, CsoImportStateLookupEntry>> GetCsoImportStateLookupByExternalIdsAsync(int connectedSystemId, IReadOnlyCollection<CsoExternalIdProbe> probes)
        => _repo.ConnectedSystems.GetCsoImportStateLookupByExternalIdsAsync(connectedSystemId, probes);

    public Task StampImportStateAsync(IReadOnlyCollection<(Guid CsoId, Guid? Hash, Guid? Fingerprint)> stamps)
        => _repo.ConnectedSystems.StampImportStateAsync(stamps);

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsAsync(int connectedSystemId, IEnumerable<Guid> csoIds)
        => _repo.ConnectedSystems.GetConnectedSystemObjectsByIdsAsync(connectedSystemId, csoIds);

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsAsync(int connectedSystemId, IEnumerable<Guid> csoIds,
        IReadOnlyCollection<int> excludedAttributeIds, IReadOnlyCollection<Guid> includedValueIds)
        => _repo.ConnectedSystems.GetConnectedSystemObjectsByIdsAsync(connectedSystemId, csoIds, excludedAttributeIds, includedValueIds);

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsNoTrackingAsync(int connectedSystemId, IEnumerable<Guid> csoIds)
        => _repo.ConnectedSystems.GetConnectedSystemObjectsByIdsNoTrackingAsync(connectedSystemId, csoIds);

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsCoreByIdsNoTrackingAsync(int connectedSystemId, IEnumerable<Guid> csoIds,
        IReadOnlyCollection<int>? excludedAttributeIds = null)
        => _repo.ConnectedSystems.GetConnectedSystemObjectsCoreByIdsNoTrackingAsync(connectedSystemId, csoIds, excludedAttributeIds);

    public Task<Dictionary<string, ConnectedSystemObject>> GetConnectedSystemObjectsByAttributeValuesAsync(
        int connectedSystemId, int attributeId, IEnumerable<string> attributeValues)
        => _repo.ConnectedSystems.GetConnectedSystemObjectsByAttributeValuesAsync(connectedSystemId, attributeId, attributeValues);

    public Task<Dictionary<string, ConnectedSystemObject>> GetConnectedSystemObjectsBySecondaryExternalIdAnyTypeValuesAsync(
        int connectedSystemId, IEnumerable<string> secondaryExternalIdValues)
        => _repo.ConnectedSystems.GetConnectedSystemObjectsBySecondaryExternalIdAnyTypeValuesAsync(connectedSystemId, secondaryExternalIdValues);

    public Task<List<int>> GetAllExternalIdAttributeValuesOfTypeIntAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
        => _repo.ConnectedSystems.GetAllExternalIdAttributeValuesOfTypeIntAsync(connectedSystemId, objectTypeId, partitionId);

    public Task<List<string>> GetAllExternalIdAttributeValuesOfTypeStringAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
        => _repo.ConnectedSystems.GetAllExternalIdAttributeValuesOfTypeStringAsync(connectedSystemId, objectTypeId, partitionId);

    public Task<List<Guid>> GetAllExternalIdAttributeValuesOfTypeGuidAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
        => _repo.ConnectedSystems.GetAllExternalIdAttributeValuesOfTypeGuidAsync(connectedSystemId, objectTypeId, partitionId);

    public Task<List<long>> GetAllExternalIdAttributeValuesOfTypeLongAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
        => _repo.ConnectedSystems.GetAllExternalIdAttributeValuesOfTypeLongAsync(connectedSystemId, objectTypeId, partitionId);

    public Task<List<decimal>> GetAllExternalIdAttributeValuesOfTypeDecimalAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
        => _repo.ConnectedSystems.GetAllExternalIdAttributeValuesOfTypeDecimalAsync(connectedSystemId, objectTypeId, partitionId);

    public async Task<List<PendingExport>> GetExportedCreatePendingExportsForPendingProvisioningCsosAsync(int connectedSystemId, int objectTypeId, int? partitionId = null, IReadOnlyCollection<Guid>? pendingExportIds = null)
        => HideQueued(await _repo.ConnectedSystems.GetExportedCreatePendingExportsForPendingProvisioningCsosAsync(connectedSystemId, objectTypeId, partitionId, pendingExportIds));

    public Task<List<PendingExportRetryCandidateSummary>> GetExportedCreatePendingExportRetryCandidateSummariesAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
        => _repo.ConnectedSystems.GetExportedCreatePendingExportRetryCandidateSummariesAsync(connectedSystemId, objectTypeId, partitionId);

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsForReferenceResolutionAsync(IList<Guid> csoIds)
        => _repo.ConnectedSystems.GetConnectedSystemObjectsForReferenceResolutionAsync(csoIds);

    public Task<Dictionary<Guid, string>> GetReferenceExternalIdsAsync(Guid csoId)
        => _repo.ConnectedSystems.GetReferenceExternalIdsAsync(csoId);

    public Task<Dictionary<Guid, Dictionary<Guid, string>>> GetReferenceExternalIdsForCsosAsync(IReadOnlyCollection<Guid> csoIds,
        IReadOnlyCollection<int>? excludedAttributeIds = null)
        => _repo.ConnectedSystems.GetReferenceExternalIdsForCsosAsync(csoIds, excludedAttributeIds);

    // GetJoinedConnectedSystemIdsByMetaverseObjectIdAsync is an owned raw SQL implementation in
    // SyncRepository.CsOperations.cs (worker hot path, #119).

    public Task<int> GetConnectedSystemObjectCountByMvoAsync(int connectedSystemId, Guid metaverseObjectId)
        => _repo.ConnectedSystems.GetConnectedSystemObjectCountByMvoAsync(connectedSystemId, metaverseObjectId);

    public async Task<IReadOnlyDictionary<Guid, int>> GetConnectedSystemObjectCountsByMvoAsync(int connectedSystemId, IReadOnlyCollection<Guid> metaverseObjectIds)
    {
        var counts = new Dictionary<Guid, int>();
        if (metaverseObjectIds.Count == 0)
            return counts;

        // Raw SQL, once per page on the synchronisation join hot path (#2020): the count the per-object
        // GetConnectedSystemObjectCountByMvoAsync reads, for every Metaverse Object the page's joins settled on.
        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var command = new NpgsqlCommand(
            """
            SELECT "MetaverseObjectId", COUNT(*)
            FROM "ConnectedSystemObjects"
            WHERE "ConnectedSystemId" = @connectedSystemId AND "MetaverseObjectId" = ANY(@ids)
            GROUP BY "MetaverseObjectId"
            """,
            connection, (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction());
        command.Parameters.Add(new NpgsqlParameter("connectedSystemId", NpgsqlDbType.Integer) { Value = connectedSystemId });
        command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = metaverseObjectIds.Distinct().ToArray() });

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            counts[reader.GetGuid(0)] = checked((int)reader.GetInt64(1));
        return counts;
    }

    #endregion

    #region Connected System Object — Writes

    // CreateConnectedSystemObjectsAsync is an owned implementation in
    // SyncRepository.CsOperations.cs — uses parallel multi-connection writes.

    public async Task UpdateConnectedSystemObjectsAsync(
        List<ConnectedSystemObject> connectedSystemObjects,
        List<(Guid CsoId, ConnectedSystemObjectAttributeValue Value)>? pendingAdditions = null,
        List<Guid>? pendingRemovalIds = null)
    {
        await _repo.ConnectedSystems.UpdateConnectedSystemObjectsAsync(connectedSystemObjects, pendingAdditions, pendingRemovalIds);
        await ClearCoverageOfUnjoinedAsync(connectedSystemObjects);
    }

    public async Task<int> UpdateConnectedSystemObjectJoinStatesAsync(List<ConnectedSystemObject> connectedSystemObjects,
        IReadOnlyDictionary<Guid, uint>? synchronisationPendingSeenRowVersions = null)
    {
        var updated = await _repo.ConnectedSystems.UpdateConnectedSystemObjectJoinStatesAsync(connectedSystemObjects, synchronisationPendingSeenRowVersions);
        await ClearCoverageOfUnjoinedAsync(connectedSystemObjects);
        return updated;
    }

    /// <summary>
    /// Deletes the coverage rows of every one of <paramref name="connectedSystemObjects"/> that is no longer joined (#3170): a
    /// coverage row never outlives the join it was recorded under, or a rule that covered an account in an earlier life would
    /// deprovision it in a later one. Asks the row, not the in-memory object, so it follows whatever the write left in the
    /// database. Raw SQL, parameterised; the rows are never tracked on this context, so no tracker fix-up is needed.
    /// </summary>
    private async Task ClearCoverageOfUnjoinedAsync(IEnumerable<ConnectedSystemObject> connectedSystemObjects)
    {
        var unjoinedIds = connectedSystemObjects.Where(cso => cso.MetaverseObjectId == null).Select(cso => cso.Id).Distinct().ToArray();
        if (unjoinedIds.Length == 0 || !_context.Database.IsRelational())
            return;

        await ClearCoverageOfUnjoinedByIdAsync(unjoinedIds);
    }

    private async Task ClearCoverageOfUnjoinedByIdAsync(Guid[] connectedSystemObjectIds)
    {
        const string sql = """
            DELETE FROM "ExportRuleCoverages" c
            WHERE c."ConnectedSystemObjectId" = ANY(@csoIds)
              AND NOT EXISTS (SELECT 1 FROM "ConnectedSystemObjects" o WHERE o."Id" = c."ConnectedSystemObjectId" AND o."MetaverseObjectId" IS NOT NULL)
            """;

        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction());
        command.Parameters.Add(new NpgsqlParameter("csoIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = connectedSystemObjectIds });
        await command.ExecuteNonQueryAsync();
    }

    public Task ClearConnectedSystemObjectScopeReviewPendingAsync(IReadOnlyCollection<Guid> ids)
        => _repo.ConnectedSystems.ClearConnectedSystemObjectScopeReviewPendingAsync(ids);

    public Task UpdateConnectedSystemObjectsWithNewAttributeValuesAsync(
        List<(ConnectedSystemObject cso, List<ConnectedSystemObjectAttributeValue> newAttributeValues)> updates,
        IReadOnlyCollection<Guid>? supersededValueIds = null)
        => _repo.ConnectedSystems.UpdateConnectedSystemObjectsWithNewAttributeValuesAsync(updates, supersededValueIds);

    public Task DeleteConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects)
        => _repo.ConnectedSystems.DeleteConnectedSystemObjectsAsync(connectedSystemObjects);

    // FixupCrossBatchReferenceIdsAsync, FixupCrossBatchChangeRecordReferenceIdsAsync,
    // CreatePendingExportsAsync, DeletePendingExportsByConnectedSystemObjectIdsAsync,
    // DeleteUntrackedPendingExportsAsync, DeleteUntrackedPendingExportAttributeValueChangesAsync,
    // UpdateUntrackedPendingExportsAsync are owned implementations in
    // SyncRepository.CsOperations.cs — not delegates.

    #endregion

    #region Object Matching — Data Access

    public Task<IReadOnlyList<Guid>> FindMetaverseObjectIdsByMatchValuesAsync(
        int metaverseObjectTypeId, int metaverseAttributeId, AttributeDataType valueType, IReadOnlyList<object> values, bool caseSensitive, int take)
        => _repo.Metaverse.FindMetaverseObjectIdsByMatchValuesAsync(metaverseObjectTypeId, metaverseAttributeId, valueType, values, caseSensitive, take);

    public Task<int> CountMetaverseObjectsByMatchValuesAsync(
        int metaverseObjectTypeId, int metaverseAttributeId, AttributeDataType valueType, IReadOnlyList<object> values, bool caseSensitive)
        => _repo.Metaverse.CountMetaverseObjectsByMatchValuesAsync(metaverseObjectTypeId, metaverseAttributeId, valueType, values, caseSensitive);

    public async Task<MetaverseObject?> GetMetaverseObjectForJoinMatchAsync(Guid metaverseObjectId)
    {
        // Untracked, through the page load's own reader (#2598): a tracked load would create second instances of any
        // page Metaverse Object the match references, and EF's fix-up could repoint the page's Connected System
        // Objects at those partial copies.
        var loaded = await MetaverseObjectRawReader.ReadAsync(_context, [metaverseObjectId]);
        return loaded.GetValueOrDefault(metaverseObjectId);
    }

    public Task<IReadOnlyList<(object Value, Guid MetaverseObjectId)>> FindMetaverseObjectIdsByEachMatchValueAsync(
        int metaverseObjectTypeId, int metaverseAttributeId, AttributeDataType valueType, IReadOnlyList<object> values, bool caseSensitive, int takePerValue)
        => _repo.Metaverse.FindMetaverseObjectIdsByEachMatchValueAsync(metaverseObjectTypeId, metaverseAttributeId, valueType, values, caseSensitive, takePerValue);

    public async Task<IReadOnlyDictionary<Guid, MetaverseObject>> GetMetaverseObjectsForJoinMatchAsync(IReadOnlyCollection<Guid> metaverseObjectIds)
    {
        // The same untracked raw read as the per-object load (#2598), for the page's matches at once (#2020).
        return metaverseObjectIds.Count == 0
            ? new Dictionary<Guid, MetaverseObject>()
            : await MetaverseObjectRawReader.ReadAsync(_context, [.. metaverseObjectIds.Distinct()]);
    }

    public Task<IReadOnlyList<(object Value, Guid ConnectedSystemObjectId, int MetaverseObjectTypeId)>> GetExportMatchJoinedObjectsAsync(int connectedSystemId, int connectedSystemObjectTypeId, string connectedSystemAttributeName, AttributeDataType dataType, bool caseSensitive, IReadOnlyCollection<object> values)
        => _repo.ConnectedSystems.GetExportMatchJoinedObjectsAsync(connectedSystemId, connectedSystemObjectTypeId, connectedSystemAttributeName, dataType, caseSensitive, values);

    public IAsyncEnumerable<(Guid ConnectedSystemObjectId, IReadOnlyList<ConnectedSystemObjectAttributeValue> Values)> StreamConnectedSystemObjectValuesJoinedToOtherTypes(
        int connectedSystemId, int connectedSystemObjectTypeId, IReadOnlyCollection<int> attributeIds, int metaverseObjectTypeId)
        => _repo.ConnectedSystems.StreamConnectedSystemObjectValuesJoinedToOtherTypes(connectedSystemId, connectedSystemObjectTypeId, attributeIds, metaverseObjectTypeId);

    public IAsyncEnumerable<(Guid ConnectedSystemObjectId, IReadOnlyList<ConnectedSystemObjectAttributeValue> Values)> StreamUnjoinedConnectedSystemObjectValues(
        int connectedSystemId, int connectedSystemObjectTypeId, IReadOnlyCollection<int> attributeIds)
        => _repo.ConnectedSystems.StreamUnjoinedConnectedSystemObjectValues(connectedSystemId, connectedSystemObjectTypeId, attributeIds);

    public Task<IReadOnlyList<(object Value, Guid ConnectedSystemObjectId)>> GetExportMatchCandidateIdsAsync(
        int connectedSystemId, int connectedSystemObjectTypeId, string connectedSystemAttributeName,
        AttributeDataType dataType, bool caseSensitive, IReadOnlyCollection<object> values)
        => _repo.ConnectedSystems.GetExportMatchCandidateIdsAsync(connectedSystemId, connectedSystemObjectTypeId, connectedSystemAttributeName, dataType, caseSensitive, values);

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectForExportMatchAsync(Guid connectedSystemObjectId)
        => _repo.ConnectedSystems.GetConnectedSystemObjectForExportMatchAsync(connectedSystemObjectId);

    #endregion

    #region Metaverse Object — Writes

    public Task<List<Guid>> GetMetaverseObjectIdsWithScopeReviewPendingAsync(int maxResults)
        => _repo.Metaverse.GetMetaverseObjectIdsWithScopeReviewPendingAsync(maxResults);

    public Task<List<MetaverseObject>> GetMetaverseObjectsByIdsNoTrackingAsync(IEnumerable<Guid> ids)
        => _repo.Metaverse.GetMetaverseObjectsByIdsNoTrackingAsync(ids);

    public Task<List<MetaverseObject>> GetMetaverseObjectsByIdsForUpdateAsync(IEnumerable<Guid> ids)
        => _repo.Metaverse.GetMetaverseObjectsByIdsForUpdateAsync(ids);

    public Task<List<Guid>> GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync(int syncRuleId)
        => _repo.Metaverse.GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync(syncRuleId);

    public Task<List<Guid>> GetMetaverseObjectIdsWithStrandedValuesContributedBySyncRuleAsync(int syncRuleId, int connectedSystemId)
        => _repo.Metaverse.GetMetaverseObjectIdsWithStrandedValuesContributedBySyncRuleAsync(syncRuleId, connectedSystemId);

    public Task<Dictionary<Guid, string?>> GetMetaverseObjectDisplayNamesAsync(IReadOnlyCollection<Guid> ids)
        => _repo.Metaverse.GetMetaverseObjectDisplayNamesAsync(ids);

    public Task<bool> ClearMetaverseObjectScopeReviewPendingAsync(IReadOnlyDictionary<Guid, uint> seenRowVersions, DateTime? exportRulesReadWatermark)
        => _repo.Metaverse.ClearMetaverseObjectScopeReviewPendingAsync(seenRowVersions, exportRulesReadWatermark);

    public Task<int> ClearMetaverseObjectScopeReviewPendingForUncoveredTypesAsync(IReadOnlyCollection<int> coveredMetaverseObjectTypeIds, DateTime? exportRulesReadWatermark)
        => _repo.Metaverse.ClearMetaverseObjectScopeReviewPendingForUncoveredTypesAsync(coveredMetaverseObjectTypeIds, exportRulesReadWatermark);

    public Task<int> FlagMetaverseObjectsOfTypeForScopeReviewAsync(int metaverseObjectTypeId)
        => _repo.Metaverse.FlagMetaverseObjectsOfTypeForScopeReviewAsync(metaverseObjectTypeId);

    public Task<int> FlagMetaverseObjectsForScopeReviewAsync(IReadOnlyCollection<Guid> ids)
        => _repo.Metaverse.FlagMetaverseObjectsForScopeReviewAsync(ids);

    public Task<List<MvoReferenceRecallCandidate>> GetMetaverseObjectReferenceRecallCandidatesAsync(
        IReadOnlyCollection<Guid> referencedMetaverseObjectIds)
        => _repo.Metaverse.GetMetaverseObjectReferenceRecallCandidatesAsync(referencedMetaverseObjectIds);

    public Task<List<MetaverseObjectRecallSummary>> GetMetaverseObjectRecallSummariesAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds,
        IReadOnlyCollection<int> scopingAttributeIds)
        => _repo.Metaverse.GetMetaverseObjectRecallSummariesAsync(metaverseObjectIds, scopingAttributeIds);

    public Task CreateMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects)
        => CreateMetaverseObjectsBulkAsync(metaverseObjects as List<MetaverseObject> ?? metaverseObjects.ToList());

    public Task CreateUnpublishedMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects, Guid activityId)
        => CreateMetaverseObjectsBulkAsync(metaverseObjects as List<MetaverseObject> ?? metaverseObjects.ToList(), activityId);

    public async Task PublishMetaverseObjectsAsync(IReadOnlyCollection<Guid> metaverseObjectIds)
    {
        if (metaverseObjectIds.Count == 0)
            return;

        // On the context's connection, so inside the page's transaction: the records go when the joins commit.
        await _context.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""UnpublishedMetaverseObjects"" WHERE ""MetaverseObjectId"" = ANY({0})", metaverseObjectIds.ToArray());
    }

    public async Task<UnpublishedMetaverseObjectRemoval> RemoveUnpublishedMetaverseObjectsAsync(IReadOnlyCollection<Guid>? metaverseObjectIds = null)
    {
        if (_context.Database.CurrentTransaction != null)
            throw new InvalidOperationException(
                "RemoveUnpublishedMetaverseObjectsAsync runs in a transaction of its own; it must be called once the page's transaction has rolled back.");
        if (metaverseObjectIds is { Count: 0 })
            return UnpublishedMetaverseObjectRemoval.None;

        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var transaction = await connection.BeginTransactionAsync();

        // The records to settle, locked so two removals never settle the same one. All of them at the Worker's start; a
        // failed page's otherwise.
        var unpublished = new List<Guid>();
        await using (var select = new NpgsqlCommand(
            metaverseObjectIds == null
                ? @"SELECT ""MetaverseObjectId"" FROM ""UnpublishedMetaverseObjects"" FOR UPDATE"
                : @"SELECT ""MetaverseObjectId"" FROM ""UnpublishedMetaverseObjects"" WHERE ""MetaverseObjectId"" = ANY(@ids) FOR UPDATE",
            connection, transaction))
        {
            if (metaverseObjectIds != null)
                select.Parameters.Add(new NpgsqlParameter("ids", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = metaverseObjectIds.ToArray() });
            await using var reader = await select.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                unpublished.Add(reader.GetGuid(0));
        }

        if (unpublished.Count == 0)
        {
            await transaction.CommitAsync();
            return UnpublishedMetaverseObjectRemoval.None;
        }

        // Of those, the objects nothing is joined to, locked against a join being written to them meanwhile (a join's
        // foreign key check takes a key-share lock on the object, which waits for this one).
        var orphaned = new List<Guid>();
        await using (var select = new NpgsqlCommand(
            @"SELECT m.""Id"" FROM ""MetaverseObjects"" m
              WHERE m.""Id"" = ANY(@ids)
                AND NOT EXISTS (SELECT 1 FROM ""ConnectedSystemObjects"" c WHERE c.""MetaverseObjectId"" = m.""Id"")
              FOR UPDATE OF m",
            connection, transaction))
        {
            select.Parameters.Add(new NpgsqlParameter("ids", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = unpublished.ToArray() });
            await using var reader = await select.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                orphaned.Add(reader.GetGuid(0));
        }

        if (orphaned.Count > 0)
        {
            // Their values first, and any value that refers to one of them (a group created on the same page naming a
            // member), whose foreign key would otherwise refuse the delete. Then the objects; their records and anything
            // else that hangs off them go by cascade.
            await using var deleteValues = new NpgsqlCommand(
                @"DELETE FROM ""MetaverseObjectAttributeValues"" WHERE ""MetaverseObjectId"" = ANY(@ids) OR ""ReferenceValueId"" = ANY(@ids)",
                connection, transaction);
            deleteValues.Parameters.Add(new NpgsqlParameter("ids", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = orphaned.ToArray() });
            await deleteValues.ExecuteNonQueryAsync();

            await using var deleteObjects = new NpgsqlCommand(
                @"DELETE FROM ""MetaverseObjects"" WHERE ""Id"" = ANY(@ids)", connection, transaction);
            deleteObjects.Parameters.Add(new NpgsqlParameter("ids", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = orphaned.ToArray() });
            await deleteObjects.ExecuteNonQueryAsync();
        }

        // The objects something joined meanwhile are kept, as ordinary Metaverse Objects from now on.
        var orphanedSet = orphaned.ToHashSet();
        var kept = unpublished.Where(id => !orphanedSet.Contains(id)).ToList();
        if (kept.Count > 0)
        {
            await using var deleteRecords = new NpgsqlCommand(
                @"DELETE FROM ""UnpublishedMetaverseObjects"" WHERE ""MetaverseObjectId"" = ANY(@ids)", connection, transaction);
            deleteRecords.Parameters.Add(new NpgsqlParameter("ids", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = kept.ToArray() });
            await deleteRecords.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        return new UnpublishedMetaverseObjectRemoval(orphaned, kept);
    }

    public Task UpdateMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects)
        => UpdateMetaverseObjectsBulkAsync(metaverseObjects as List<MetaverseObject> ?? metaverseObjects.ToList());

    public async Task SetMetaverseObjectLastConnectorDisconnectedDateAsync(Guid metaverseObjectId, DateTime lastConnectorDisconnectedDate)
    {
        await _context.Database.ExecuteSqlRawAsync(
            @"UPDATE ""MetaverseObjects"" SET ""LastConnectorDisconnectedDate"" = {0} WHERE ""Id"" = {1}",
            lastConnectorDisconnectedDate, metaverseObjectId);
    }

    // The set-based path with one object: its semantics per object are identical (issue #993), and it is the path
    // that retires the object's generated values in the same transaction and reports them back (#242, Phase 6).
    public Task<IReadOnlyList<GeneratedValueRetirement>> DeleteMetaverseObjectAsync(MetaverseObject metaverseObject)
        => DeleteMetaverseObjectsAsync([metaverseObject]);

    public async Task DeleteMetaverseObjectAttributeValuesByIdsAsync(IReadOnlyList<Guid> attributeValueIds)
    {
        if (attributeValueIds.Count == 0)
            return;

        await _context.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""MetaverseObjectAttributeValues"" WHERE ""Id"" = ANY({0})",
            attributeValueIds.ToArray());
    }

    #endregion

    #region Pending Exports

    // The reads and writes below route through the Pending Export batch scope (SyncRepository.PendingExportBatch.cs,
    // #2492): reads hide a Pending Export queued for deletion, and writes land in the order the deletes would have.
    public async Task<List<PendingExport>> GetPendingExportsAsync(int connectedSystemId)
        => HideQueued(await _repo.ConnectedSystems.GetPendingExportsAsync(connectedSystemId));

    /// <summary>
    /// Retrieves the Pending Exports for a Connected System that are awaiting deferred
    /// reference resolution: Pending status with unresolved reference attribute values.
    /// The predicate is evaluated in SQL (backed by a partial index on
    /// HasUnresolvedReferences) so the common zero-deferred case costs a single
    /// index probe rather than hydrating every Pending Export for the system (#1102).
    /// </summary>
    public async Task<List<PendingExport>> GetPendingExportsWithUnresolvedReferencesAsync(int connectedSystemId)
        => HideQueued(await _repo.ConnectedSystems.GetPendingExportsWithUnresolvedReferencesAsync(connectedSystemId));

    public async Task<List<PendingExport>> GetPendingExportsWithUnresolvedReferencesToAsync(int connectedSystemId,
        IReadOnlyCollection<Guid> metaverseObjectIds)
    {
        if (metaverseObjectIds.Count == 0)
            return [];

        // An unresolved reference holds the Metaverse Object's id as staged (Guid.ToString()).
        var references = metaverseObjectIds.Select(id => id.ToString()).ToList();
        return HideQueued(await _context.PendingExports
            .AsNoTracking()
            .AsSplitQuery()
            .Include(pe => pe.AttributeValueChanges)
                .ThenInclude(avc => avc.Attribute)
            .Where(pe => pe.ConnectedSystemId == connectedSystemId
                      && pe.HasUnresolvedReferences
                      && pe.AttributeValueChanges.Any(avc => avc.UnresolvedReferenceValue != null && references.Contains(avc.UnresolvedReferenceValue)))
            .ToListAsync());
    }

    public async Task<List<PendingExport>> GetPendingExportsAwaitingRemovalOfReferencesToAsync(int connectedSystemId,
        IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        if (connectedSystemObjectIds.Count == 0)
            return [];

        var ids = connectedSystemObjectIds.ToList();
        return HideQueued(await _context.PendingExports
            .AsNoTracking()
            .AsSplitQuery()
            .Include(pe => pe.AttributeValueChanges)
                .ThenInclude(avc => avc.Attribute)
            .Where(pe => pe.ConnectedSystemId == connectedSystemId
                      && pe.AttributeValueChanges.Any(avc => avc.ChangeType == PendingExportAttributeChangeType.Remove
                          && (avc.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation
                              || avc.Status == PendingExportAttributeChangeStatus.ExportedNotConfirmed)
                          && avc.ResolvedReferenceCsoId != null
                          && ids.Contains(avc.ResolvedReferenceCsoId.Value)))
            .ToListAsync());
    }

    public Task<int> GetPendingExportsCountAsync(int connectedSystemId)
        => _repo.ConnectedSystems.GetPendingExportsCountAsync(connectedSystemId);

    public Task DeletePendingExportsAsync(IEnumerable<PendingExport> pendingExports)
    {
        var exportList = pendingExports.ToList();
        ForgetQueued(exportList);
        return _repo.ConnectedSystems.DeletePendingExportsAsync(exportList);
    }

    public Task UpdatePendingExportsAsync(IEnumerable<PendingExport> pendingExports)
    {
        var exportList = pendingExports.ToList();
        ThrowIfAnyQueued(exportList.Select(pe => pe.Id), nameof(UpdatePendingExportsAsync));
        return _repo.ConnectedSystems.UpdatePendingExportsAsync(exportList);
    }

    public Task UpdatePendingExportResultsAsync(PendingExportResultWrite results)
    {
        ThrowIfAnyQueued(results.PendingExports.Select(pe => pe.Id), nameof(UpdatePendingExportResultsAsync));
        return _repo.ConnectedSystems.UpdatePendingExportResultsAsync(results);
    }

    public Task PersistResolvedReferencesAsync(IReadOnlyCollection<PendingExport> pendingExports,
        IReadOnlyCollection<PendingExportAttributeValueChange> resolvedChanges)
    {
        ThrowIfAnyQueued(pendingExports.Select(pe => pe.Id), nameof(PersistResolvedReferencesAsync));
        return _repo.ConnectedSystems.PersistResolvedReferencesAsync(pendingExports, resolvedChanges);
    }

    public async Task<PendingExport?> GetPendingExportByConnectedSystemObjectIdAsync(Guid connectedSystemObjectId)
        => IsQueuedForDeleteByCsoId(connectedSystemObjectId)
            ? null
            : HideQueued(await _repo.ConnectedSystems.GetPendingExportByConnectedSystemObjectIdAsync(connectedSystemObjectId));

    public async Task<PendingExport?> GetPendingExportLightweightByConnectedSystemObjectIdAsync(Guid connectedSystemObjectId)
    {
        if (IsQueuedForDeleteByCsoId(connectedSystemObjectId))
            return null;
        if (TryGetPrefetched(connectedSystemObjectId, out var prefetched))
            return prefetched;
        return HideQueued(await _repo.ConnectedSystems.GetPendingExportLightweightByConnectedSystemObjectIdAsync(connectedSystemObjectId));
    }

    public async Task<Dictionary<Guid, PendingExport>> GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(IEnumerable<Guid> connectedSystemObjectIds)
        => HideQueued(await _repo.ConnectedSystems.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(connectedSystemObjectIds));

    public async Task<HashSet<Guid>> GetCsoIdsWithPendingExportsByConnectedSystemAsync(int connectedSystemId)
        => HideQueued(await _repo.ConnectedSystems.GetCsoIdsWithPendingExportsByConnectedSystemAsync(connectedSystemId));

    public async Task<HashSet<Guid>> GetConnectedSystemObjectIdsWithPendingExportsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        if (connectedSystemObjectIds.Count == 0)
            return [];

        var ids = connectedSystemObjectIds.ToArray();
        var found = await _context.PendingExports
            .AsNoTracking()
            .Where(pe => pe.ConnectedSystemObjectId != null && ids.Contains(pe.ConnectedSystemObjectId.Value))
            .Select(pe => pe.ConnectedSystemObjectId!.Value)
            .Distinct()
            .ToListAsync();
        return HideQueued(found.ToHashSet());
    }

    public async Task<MetaverseObjectConnections> GetMetaverseObjectConnectionsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds,
        IReadOnlyCollection<int> connectedSystemObjectTypeIds)
    {
        if (metaverseObjectIds.Count == 0 || connectedSystemObjectTypeIds.Count == 0)
            return new MetaverseObjectConnections([], [], connectedSystemObjectTypeIds);

        // Per page on the synchronisation hot path, so raw SQL over the MetaverseObjectId index: one row per joined
        // (object, type) pair, never the objects themselves. Status 1 is Obsolete, which is not a connection.
        const string sql = """
            SELECT DISTINCT "MetaverseObjectId", "TypeId"
            FROM "ConnectedSystemObjects"
            WHERE "MetaverseObjectId" = ANY(@metaverseObjectIds)
              AND "TypeId" = ANY(@typeIds)
              AND "Status" <> @obsolete
            """;

        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction());
        command.Parameters.Add(new NpgsqlParameter("metaverseObjectIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = metaverseObjectIds.ToArray() });
        command.Parameters.Add(new NpgsqlParameter("typeIds", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = connectedSystemObjectTypeIds.ToArray() });
        command.Parameters.Add(new NpgsqlParameter("obsolete", NpgsqlDbType.Integer) { Value = (int)ConnectedSystemObjectStatus.Obsolete });

        var joined = new List<(Guid, int)>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                joined.Add((reader.GetGuid(0), reader.GetInt32(1)));
        }

        return new MetaverseObjectConnections(metaverseObjectIds, joined, connectedSystemObjectTypeIds);
    }

    public async Task<Dictionary<Guid, HashSet<int>>> GetExportRuleCoveragesAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        var result = new Dictionary<Guid, HashSet<int>>();
        if (connectedSystemObjectIds.Count == 0)
            return result;

        // Per page on the synchronisation hot path, so raw SQL over the composite key's leading column (#2826).
        const string sql = """
            SELECT "ConnectedSystemObjectId", "SyncRuleId"
            FROM "ExportRuleCoverages"
            WHERE "ConnectedSystemObjectId" = ANY(@ids)
            """;

        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction());
        command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = connectedSystemObjectIds.ToArray() });

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var csoId = reader.GetGuid(0);
            if (!result.TryGetValue(csoId, out var ruleIds))
                result[csoId] = ruleIds = [];
            ruleIds.Add(reader.GetInt32(1));
        }

        return result;
    }

    public async Task<DateTime?> GetExportRuleCoverageRecordedAsync(Guid connectedSystemObjectId, int syncRuleId)
    {
        // One row by the composite key, read only for an account a rule is about to deprovision in a preview (#3170).
        var recorded = await _context.ExportRuleCoverages.AsNoTracking()
            .Where(coverage => coverage.ConnectedSystemObjectId == connectedSystemObjectId && coverage.SyncRuleId == syncRuleId)
            .Select(coverage => (DateTime?)coverage.Recorded)
            .SingleOrDefaultAsync();
        return recorded.HasValue ? DateTime.SpecifyKind(recorded.Value, DateTimeKind.Utc) : null;
    }

    public async Task<JIM.Models.Logic.DTOs.ExportRuleCoveredValueCounts> GetExportRuleCoveredValueCountsAsync(int syncRuleId, IReadOnlyCollection<int> attributeIds)
    {
        var counts = new JIM.Models.Logic.DTOs.ExportRuleCoveredValueCounts();
        if (attributeIds.Count == 0)
            return counts;

        // Count queries over the coverage record's rule index and the values' (object, attribute) index; no rows are
        // materialised, so stating the impact stays responsive on a large estate.
        const string sql = """
            SELECT av."AttributeId", COUNT(*), COUNT(DISTINCT av."ConnectedSystemObjectId")
            FROM "ExportRuleCoverages" c
            JOIN "ConnectedSystemObjectAttributeValues" av ON av."ConnectedSystemObjectId" = c."ConnectedSystemObjectId"
            WHERE c."SyncRuleId" = @ruleId AND av."AttributeId" = ANY(@attributeIds)
            GROUP BY av."AttributeId";
            SELECT COUNT(DISTINCT av."ConnectedSystemObjectId")
            FROM "ExportRuleCoverages" c
            JOIN "ConnectedSystemObjectAttributeValues" av ON av."ConnectedSystemObjectId" = c."ConnectedSystemObjectId"
            WHERE c."SyncRuleId" = @ruleId AND av."AttributeId" = ANY(@attributeIds);
            """;

        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction());
        command.Parameters.Add(new NpgsqlParameter("ruleId", NpgsqlDbType.Integer) { Value = syncRuleId });
        command.Parameters.Add(new NpgsqlParameter("attributeIds", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = attributeIds.ToArray() });

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            counts.Attributes.Add((reader.GetInt32(0), (int)reader.GetInt64(1), (int)reader.GetInt64(2)));
        if (await reader.NextResultAsync() && await reader.ReadAsync())
            counts.AccountCount = (int)reader.GetInt64(0);

        return counts;
    }

    public async Task<int> GetExportRuleManagedObjectCountAsync(int syncRuleId) =>
        await _context.ConnectedSystemObjects.AsNoTracking()
            .Where(cso => cso.JoinSyncRuleId == syncRuleId && cso.Status == ConnectedSystemObjectStatus.Normal &&
                          (cso.JoinType == ConnectedSystemObjectJoinType.Provisioned ||
                           cso.JoinMethod == ConnectedSystemObjectJoinMethod.Provisioning ||
                           cso.JoinMethod == ConnectedSystemObjectJoinMethod.ExportMatching))
            .CountAsync();

    public async Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId)>> GetExportRuleCoveredAccountPageAsync(int syncRuleId, Guid afterId, int take)
    {
        // Keyset paging over the coverage record's key, so each page costs the same however far the recall has got.
        const string sql = """
            SELECT c."ConnectedSystemObjectId", cso."MetaverseObjectId"
            FROM "ExportRuleCoverages" c
            JOIN "ConnectedSystemObjects" cso ON cso."Id" = c."ConnectedSystemObjectId"
            WHERE c."SyncRuleId" = @ruleId AND cso."MetaverseObjectId" IS NOT NULL AND c."ConnectedSystemObjectId" > @afterId
            ORDER BY c."ConnectedSystemObjectId"
            LIMIT @take
            """;

        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction());
        command.Parameters.Add(new NpgsqlParameter("ruleId", NpgsqlDbType.Integer) { Value = syncRuleId });
        command.Parameters.Add(new NpgsqlParameter("afterId", NpgsqlDbType.Uuid) { Value = afterId });
        command.Parameters.Add(new NpgsqlParameter("take", NpgsqlDbType.Integer) { Value = take });

        var page = new List<(Guid, Guid)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            page.Add((reader.GetGuid(0), reader.GetGuid(1)));
        return page;
    }

    // The Connected System Objects an export rule manages (#3293): live, joined to a Metaverse Object, and joined by the rule
    // provisioning the object or matching it on export. The same set as GetExportRuleManagedObjectCountAsync, for raw SQL.
    // Statuses and join values are the enum's integers, passed as @normal, @provisioned, @provisioning and @exportMatching.
    private const string ManagedObjectPredicate = """
        cso."JoinSyncRuleId" = @ruleId AND cso."Status" = @normal AND cso."MetaverseObjectId" IS NOT NULL
        AND (cso."JoinType" = @provisioned OR cso."JoinMethod" IN (@provisioning, @exportMatching))
        """;

    // The managed objects another rule would take over (#3293): joined by provisioning or export matching (the join methods
    // an export rule's hand-over requires), and covered, in the coverage record, by one of the candidates. One fragment shared by
    // the count, the preview's page and the write, so the three cannot disagree. @ruleId is the departing rule.
    private const string HandOverFromAndWhere = """
        FROM "ConnectedSystemObjects" cso
        JOIN "ExportRuleCoverages" c ON c."ConnectedSystemObjectId" = cso."Id" AND c."SyncRuleId" = ANY(@candidateIds)
        WHERE cso."JoinSyncRuleId" = @ruleId AND cso."Status" = @normal AND cso."MetaverseObjectId" IS NOT NULL
          AND cso."JoinMethod" IN (@provisioning, @exportMatching)
        """;

    private static void AddManagedObjectParameters(NpgsqlCommand command, int syncRuleId)
    {
        command.Parameters.Add(new NpgsqlParameter("ruleId", NpgsqlDbType.Integer) { Value = syncRuleId });
        command.Parameters.Add(new NpgsqlParameter("normal", NpgsqlDbType.Integer) { Value = (int)ConnectedSystemObjectStatus.Normal });
        command.Parameters.Add(new NpgsqlParameter("provisioned", NpgsqlDbType.Integer) { Value = (int)ConnectedSystemObjectJoinType.Provisioned });
        command.Parameters.Add(new NpgsqlParameter("provisioning", NpgsqlDbType.Integer) { Value = (int)ConnectedSystemObjectJoinMethod.Provisioning });
        command.Parameters.Add(new NpgsqlParameter("exportMatching", NpgsqlDbType.Integer) { Value = (int)ConnectedSystemObjectJoinMethod.ExportMatching });
    }

    public async Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId)>> GetExportRuleManagedAccountPageAsync(int syncRuleId, Guid afterId, int take)
    {
        // Keyset paging over the object's primary key, so each page costs the same however far the recall has got.
        const string sql = $"""
            SELECT cso."Id", cso."MetaverseObjectId"
            FROM "ConnectedSystemObjects" cso
            WHERE {ManagedObjectPredicate} AND cso."Id" > @afterId
            ORDER BY cso."Id"
            LIMIT @take
            """;

        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction());
        AddManagedObjectParameters(command, syncRuleId);
        command.Parameters.Add(new NpgsqlParameter("afterId", NpgsqlDbType.Uuid) { Value = afterId });
        command.Parameters.Add(new NpgsqlParameter("take", NpgsqlDbType.Integer) { Value = take });

        var page = new List<(Guid, Guid)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            page.Add((reader.GetGuid(0), reader.GetGuid(1)));
        return page;
    }

    public async Task<JIM.Models.Logic.DTOs.ExportRuleCoveredValueCounts> GetExportRuleManagedValueCountsAsync(int syncRuleId, IReadOnlyCollection<int> attributeIds)
    {
        var counts = new JIM.Models.Logic.DTOs.ExportRuleCoveredValueCounts();
        if (attributeIds.Count == 0)
            return counts;

        // The managed set's twin of GetExportRuleCoveredValueCountsAsync: count queries only, so stating the impact stays responsive.
        const string sql = $"""
            SELECT av."AttributeId", COUNT(*), COUNT(DISTINCT av."ConnectedSystemObjectId")
            FROM "ConnectedSystemObjects" cso
            JOIN "ConnectedSystemObjectAttributeValues" av ON av."ConnectedSystemObjectId" = cso."Id"
            WHERE {ManagedObjectPredicate} AND av."AttributeId" = ANY(@attributeIds)
            GROUP BY av."AttributeId";
            SELECT COUNT(DISTINCT av."ConnectedSystemObjectId")
            FROM "ConnectedSystemObjects" cso
            JOIN "ConnectedSystemObjectAttributeValues" av ON av."ConnectedSystemObjectId" = cso."Id"
            WHERE {ManagedObjectPredicate} AND av."AttributeId" = ANY(@attributeIds);
            """;

        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction());
        AddManagedObjectParameters(command, syncRuleId);
        command.Parameters.Add(new NpgsqlParameter("attributeIds", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = attributeIds.ToArray() });

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            counts.Attributes.Add((reader.GetInt32(0), (int)reader.GetInt64(1), (int)reader.GetInt64(2)));
        if (await reader.NextResultAsync() && await reader.ReadAsync())
            counts.AccountCount = (int)reader.GetInt64(0);

        return counts;
    }

    public async Task<int> CountExportRuleHandOversAsync(int departingSyncRuleId, IReadOnlyCollection<int> candidateSyncRuleIds)
    {
        if (candidateSyncRuleIds.Count == 0)
            return 0;

        const string sql = $"""
            SELECT COUNT(DISTINCT cso."Id")
            {HandOverFromAndWhere}
            """;

        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction());
        AddManagedObjectParameters(command, departingSyncRuleId);
        command.Parameters.Add(new NpgsqlParameter("candidateIds", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = candidateSyncRuleIds.ToArray() });
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId, int SyncRuleId)>> GetExportRuleHandOverPageAsync(
        int departingSyncRuleId, IReadOnlyCollection<int> candidateSyncRuleIds, Guid afterId, int take)
    {
        var page = new List<(Guid, Guid, int)>();
        if (candidateSyncRuleIds.Count == 0)
            return page;

        const string sql = $"""
            SELECT cso."Id", cso."MetaverseObjectId", MIN(c."SyncRuleId")
            {HandOverFromAndWhere} AND cso."Id" > @afterId
            GROUP BY cso."Id", cso."MetaverseObjectId"
            ORDER BY cso."Id"
            LIMIT @take
            """;

        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction());
        AddManagedObjectParameters(command, departingSyncRuleId);
        command.Parameters.Add(new NpgsqlParameter("candidateIds", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = candidateSyncRuleIds.ToArray() });
        command.Parameters.Add(new NpgsqlParameter("afterId", NpgsqlDbType.Uuid) { Value = afterId });
        command.Parameters.Add(new NpgsqlParameter("take", NpgsqlDbType.Integer) { Value = take });

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            page.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2)));
        return page;
    }

    public async Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId, int SyncRuleId)>> HandOverExportRuleManagedObjectsAsync(
        int departingSyncRuleId, IReadOnlyList<SyncRule> candidates)
    {
        var handedOver = new List<(Guid, Guid, int)>();
        if (candidates.Count == 0)
            return handedOver;

        // One statement, so atomic by itself: pick each object's lowest-id covering candidate, re-point the join at it, and
        // drop that candidate's coverage row (it manages the object now, rather than covering it). Narrow, call-site-computed
        // single-purpose update (the join's rule id and name), so no *BulkColumns list applies.
        const string sql = $"""
            WITH chosen AS (
                SELECT cso."Id" AS cso_id, MIN(c."SyncRuleId") AS rule_id
                {HandOverFromAndWhere}
                GROUP BY cso."Id"
            ),
            updated AS (
                UPDATE "ConnectedSystemObjects" target
                SET "JoinSyncRuleId" = chosen.rule_id, "JoinSyncRuleName" = rules."Name"
                FROM chosen
                JOIN "SyncRules" rules ON rules."Id" = chosen.rule_id
                WHERE target."Id" = chosen.cso_id
                RETURNING target."Id" AS cso_id, target."MetaverseObjectId" AS mvo_id, chosen.rule_id AS rule_id
            ),
            removed AS (
                DELETE FROM "ExportRuleCoverages" coverage
                USING updated
                WHERE coverage."ConnectedSystemObjectId" = updated.cso_id AND coverage."SyncRuleId" = updated.rule_id
                RETURNING 1
            )
            SELECT cso_id, mvo_id, rule_id FROM updated ORDER BY cso_id
            """;

        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using (var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection))
        {
            await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction());
            AddManagedObjectParameters(command, departingSyncRuleId);
            command.Parameters.Add(new NpgsqlParameter("candidateIds", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = candidates.Select(rule => rule.Id).ToArray() });

            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                handedOver.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2)));
        }

        // The write bypassed the change tracker. Bring tracked objects into line, or the rule's deletion afterwards would apply EF's
        // SetNull fix-up to a stale object still pointing at the departed rule and overwrite the hand-over; and detach the removed
        // coverage rows, which EF would otherwise try to update or delete again. Change detection is suppressed, so the
        // enumeration attaches nothing (see DetachTrackedEntities).
        if (handedOver.Count > 0)
        {
            var ruleByCso = handedOver.ToDictionary(entry => entry.Item1, entry => entry.Item3);
            var nameByRule = candidates.ToDictionary(rule => rule.Id, rule => rule.Name);
            var autoDetectChanges = _context.ChangeTracker.AutoDetectChangesEnabled;
            _context.ChangeTracker.AutoDetectChangesEnabled = false;
            try
            {
                foreach (var tracked in _context.ChangeTracker.Entries<ConnectedSystemObject>().Where(e => ruleByCso.ContainsKey(e.Entity.Id)).ToList())
                {
                    // Current and original both, so the object reads as persisted rather than as a change to write again.
                    var ruleId = ruleByCso[tracked.Entity.Id];
                    var ruleIdProperty = tracked.Property(cso => cso.JoinSyncRuleId);
                    ruleIdProperty.CurrentValue = ruleId;
                    ruleIdProperty.OriginalValue = ruleId;
                    var ruleNameProperty = tracked.Property(cso => cso.JoinSyncRuleName);
                    ruleNameProperty.CurrentValue = nameByRule[ruleId];
                    ruleNameProperty.OriginalValue = nameByRule[ruleId];
                }

                foreach (var coverage in _context.ChangeTracker.Entries<ExportRuleCoverage>()
                             .Where(e => ruleByCso.TryGetValue(e.Entity.ConnectedSystemObjectId, out var ruleId) && ruleId == e.Entity.SyncRuleId).ToList())
                    coverage.State = EntityState.Detached;
            }
            finally
            {
                _context.ChangeTracker.AutoDetectChangesEnabled = autoDetectChanges;
            }
        }

        return handedOver;
    }

    public async Task AddExportRuleCoveragesAsync(IReadOnlyCollection<ExportRuleCoverage> coverages)
    {
        if (coverages.Count == 0)
            return;

        // One statement per page; a row already held (another run recorded it first) is left as it is. The SELECT list
        // below MUST match ExportRuleCoverageBulkColumns.ExportRuleCoverages, in order.
        var sql = $"""
            INSERT INTO "ExportRuleCoverages" ({BulkSqlHelpers.ToQuotedList(ExportRuleCoverageBulkColumns.ExportRuleCoverages)})
            SELECT cso_id, rule_id, recorded FROM unnest(@csoIds, @ruleIds, @recorded) AS rows(cso_id, rule_id, recorded)
            ON CONFLICT DO NOTHING
            """;

        var rows = coverages.ToList();
        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction());
        command.Parameters.Add(new NpgsqlParameter("csoIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = rows.Select(r => r.ConnectedSystemObjectId).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("ruleIds", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = rows.Select(r => r.SyncRuleId).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("recorded", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = rows.Select(r => r.Recorded).ToArray() });
        await command.ExecuteNonQueryAsync();
    }

    public async Task DeleteExportRuleCoveragesAsync(IReadOnlyCollection<(Guid ConnectedSystemObjectId, int SyncRuleId)> coverages)
    {
        if (coverages.Count == 0)
            return;

        const string sql = """
            DELETE FROM "ExportRuleCoverages" c
            USING unnest(@csoIds, @ruleIds) AS gone(cso_id, rule_id)
            WHERE c."ConnectedSystemObjectId" = gone.cso_id AND c."SyncRuleId" = gone.rule_id
            """;

        var rows = coverages.ToList();
        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction());
        command.Parameters.Add(new NpgsqlParameter("csoIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = rows.Select(r => r.ConnectedSystemObjectId).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("ruleIds", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = rows.Select(r => r.SyncRuleId).ToArray() });
        await command.ExecuteNonQueryAsync();
    }

    public async Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId)>> GetJoinedConnectedSystemObjectPageAsync(
        int connectedSystemId, int connectedSystemObjectTypeId, Guid afterId, int take)
    {
        // Keyset paging over the primary key, so each page costs the same however far the baseline has got.
        const string sql = """
            SELECT "Id", "MetaverseObjectId"
            FROM "ConnectedSystemObjects"
            WHERE "ConnectedSystemId" = @systemId AND "TypeId" = @typeId AND "MetaverseObjectId" IS NOT NULL AND "Id" > @afterId
            ORDER BY "Id"
            LIMIT @take
            """;

        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction());
        command.Parameters.Add(new NpgsqlParameter("systemId", NpgsqlDbType.Integer) { Value = connectedSystemId });
        command.Parameters.Add(new NpgsqlParameter("typeId", NpgsqlDbType.Integer) { Value = connectedSystemObjectTypeId });
        command.Parameters.Add(new NpgsqlParameter("afterId", NpgsqlDbType.Uuid) { Value = afterId });
        command.Parameters.Add(new NpgsqlParameter("take", NpgsqlDbType.Integer) { Value = take });

        var page = new List<(Guid, Guid)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            page.Add((reader.GetGuid(0), reader.GetGuid(1)));
        return page;
    }

    public async Task<int> CountExportRulesAwaitingCoverageAsync()
        => await _context.SyncRules.AsNoTracking()
            .CountAsync(rule => rule.Enabled && rule.Direction == SyncRuleDirection.Export && rule.CoverageRecordedAt == null);

    public async Task MarkSyncRuleCoverageRecordedAsync(int syncRuleId, DateTime recordedAt)
    {
        // A targeted mark, not the rule's write path: no Activity, no change history, and LastUpdated is left alone, since
        // nothing an administrator configured has changed.
        await _context.SyncRules
            .Where(rule => rule.Id == syncRuleId && rule.CoverageRecordedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(rule => rule.CoverageRecordedAt, recordedAt));

        // Bring a tracked copy into line with the row, so a later save on this context does not write the null back.
        var detectChanges = _context.ChangeTracker.AutoDetectChangesEnabled;
        _context.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            foreach (var entry in _context.ChangeTracker.Entries<SyncRule>().Where(entry => entry.Entity.Id == syncRuleId && entry.Entity.CoverageRecordedAt == null))
            {
                var property = entry.Property(rule => rule.CoverageRecordedAt);
                property.CurrentValue = recordedAt;
                property.OriginalValue = recordedAt;
            }
        }
        finally
        {
            _context.ChangeTracker.AutoDetectChangesEnabled = detectChanges;
        }
    }

    public async Task<Dictionary<Guid, PendingExport>> GetPendingExportsLightweightByConnectedSystemIdAsync(int connectedSystemId, int? chunkSize = null)
        => HideQueued(await _repo.ConnectedSystems.GetPendingExportsLightweightByConnectedSystemIdAsync(connectedSystemId, chunkSize));

    #endregion

    #region Activity — Delegates (non-bulk operations remain on shared ActivityRepository)

    public Task UpdateActivityAsync(Activity activity)
        => _repo.Activity.UpdateActivityAsync(activity);

    public async Task UpdateActivityMessageAsync(Activity activity, string message)
    {
        activity.Message = message;
        activity.MessageDetailJson = null;
        await WriteActivityMessageAsync(activity);
    }

    public async Task UpdateActivityMessageAsync(Activity activity, JimMessage message)
    {
        activity.MessageDetail = message;
        await WriteActivityMessageAsync(activity);
    }

    private async Task WriteActivityMessageAsync(Activity activity)
    {
        // Use raw SQL to bypass the change tracker entirely. This avoids the overhead of
        // UpdateDetachedSafe + SaveChangesAsync after ClearChangeTracker at page boundaries,
        // which would re-attach the Activity and run DetectChanges on all tracked entities.
        var objectsProcessedParam = BulkSqlHelpers.NullableParam(
            activity.ObjectsProcessed, NpgsqlTypes.NpgsqlDbType.Integer);
        var objectsToProcessParam = BulkSqlHelpers.NullableParam(
            activity.ObjectsToProcess, NpgsqlTypes.NpgsqlDbType.Integer);
        var messageParam = BulkSqlHelpers.NullableParam(activity.Message, NpgsqlTypes.NpgsqlDbType.Text);
        var messageDetailParam = BulkSqlHelpers.NullableParam(activity.MessageDetailJson, NpgsqlTypes.NpgsqlDbType.Text);
        await _context.Database.ExecuteSqlRawAsync(
            @"UPDATE ""Activities"" SET ""Message"" = {0}, ""MessageDetailJson"" = {1}, ""ObjectsProcessed"" = {2}, ""ObjectsToProcess"" = {3} WHERE ""Id"" = {4}",
            messageParam, messageDetailParam, objectsProcessedParam, objectsToProcessParam, activity.Id);
    }

    public async Task SaveActivityPhasesAsync(IReadOnlyList<ActivityPhase> phases)
    {
        if (phases.Count == 0)
            return;

        // Raw SQL for the same reason as UpdateActivityMessageAsync above: the worker's DbContext
        // carries the run's tracked entities, and a SaveChangesAsync here would run DetectChanges
        // across all of them just to record a step transition.
        // The values written below MUST match the order of ActivityPhaseBulkColumns.ActivityPhases.
        var parameters = new List<object>(phases.Count * ActivityPhaseBulkColumns.ActivityPhases.Length);
        var rows = new List<string>(phases.Count);

        foreach (var phase in phases)
        {
            var offset = parameters.Count;
            parameters.Add(phase.Id);
            parameters.Add(phase.ActivityId);
            parameters.Add(phase.Order);
            parameters.Add(phase.Key);
            parameters.Add(phase.Name);
            parameters.Add(BulkSqlHelpers.NullableParam(phase.ParentKey, NpgsqlTypes.NpgsqlDbType.Text));
            parameters.Add((int)phase.Status);
            parameters.Add(BulkSqlHelpers.NullableParam(phase.Started, NpgsqlTypes.NpgsqlDbType.TimestampTz));
            parameters.Add(BulkSqlHelpers.NullableParam(phase.Ended, NpgsqlTypes.NpgsqlDbType.TimestampTz));
            rows.Add($"({string.Join(", ", Enumerable.Range(offset, ActivityPhaseBulkColumns.ActivityPhases.Length).Select(i => $"{{{i}}}"))})");
        }

        var updateAssignments = string.Join(", ",
            ActivityPhaseBulkColumns.ActivityPhasesUpdate.Select(c => $"\"{c}\" = EXCLUDED.\"{c}\""));

        var sql = $"""
            INSERT INTO "ActivityPhases" ({BulkSqlHelpers.ToQuotedList(ActivityPhaseBulkColumns.ActivityPhases)})
            VALUES {string.Join(", ", rows)}
            ON CONFLICT ("Id") DO UPDATE SET {updateAssignments}
            """;

        await _context.Database.ExecuteSqlRawAsync(sql, parameters);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Opens its connections with <see cref="ConnectionStringForParallelWrites"/>, the one other writes off the context's
    /// own connection use, else with the context's; null when neither is known.
    /// </remarks>
    public IActivityProgressWriter? CreateActivityProgressWriter()
    {
        var connectionString = ConnectionStringForParallelWrites ?? _context.Database.GetConnectionString();
        return string.IsNullOrEmpty(connectionString) ? null : new ActivityProgressWriter(connectionString);
    }

    public async Task RecordExclusionDiscardCountsAsync(Guid activityId, IReadOnlyDictionary<int, long> entriesDiscardedByContainerId)
    {
        ArgumentNullException.ThrowIfNull(entriesDiscardedByContainerId);

        if (entriesDiscardedByContainerId.Count == 0)
            return;

        // The same incremental upsert every other counter uses, which is what makes calling this once per page
        // and once at the end of a run interchangeable.
        await ActivityStatCounterWriter.UpsertDeltasAsync(_context, entriesDiscardedByContainerId.ToDictionary(
            entry => new ActivityStatCounterKey(activityId, ActivityStatDimension.ExcludedContainer,
                entry.Key.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            entry => entry.Value));
    }

    public Task<ActivityRpeiErrorCounts> GetActivityRpeiErrorCountsAsync(Guid activityId)
        => _repo.Activity.GetActivityRpeiErrorCountsAsync(activityId);

    // Bulk RPEI operations (BulkInsertRpeisAsync, BulkUpdateRpeiOutcomesAsync,
    // PersistRpeiCsoChangesAsync, DetachRpeisFromChangeTracker,
    // UpdateActivityProgressOutOfBandAsync) are owned implementations in
    // SyncRepository.RpeiOperations.cs — not delegates.

    #endregion

    #region Import completeness (#2521)

    /// <inheritdoc />
    public async Task<DateTime> MarkImportIncompleteAsync(int connectedSystemId, DateTime startedWritingAt)
    {
        // A narrow status-mark update (exempt from the bulk column-list rule), committed on its own before the import's
        // first write. It keeps a time already held: the marker says when the earliest unfinished import began writing.
        await _context.ConnectedSystems
            .Where(cs => cs.Id == connectedSystemId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(cs => cs.ImportIncompleteSince, cs => cs.ImportIncompleteSince ?? startedWritingAt));

        var held = await _context.ConnectedSystems
            .AsNoTracking()
            .Where(cs => cs.Id == connectedSystemId)
            .Select(cs => cs.ImportIncompleteSince)
            .SingleAsync();
        return held.HasValue ? DateTime.SpecifyKind(held.Value, DateTimeKind.Utc) : startedWritingAt;
    }

    /// <inheritdoc />
    public async Task ClearImportIncompleteAsync(int connectedSystemId)
    {
        // A narrow status-mark update (exempt from the bulk column-list rule), made once the import has completed.
        await _context.ConnectedSystems
            .Where(cs => cs.Id == connectedSystemId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(cs => cs.ImportIncompleteSince, (DateTime?)null));
    }

    /// <inheritdoc />
    public async Task SetLastSyncCompletedAtAsync(int connectedSystemId, DateTime completedAt)
    {
        // A narrow status-mark update (exempt from the bulk column-list rule): runtime state is written only by its own
        // statement, never by a save of the whole Connected System (#2950).
        await _context.ConnectedSystems
            .Where(cs => cs.Id == connectedSystemId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(cs => cs.LastSyncCompletedAt, completedAt));
    }

    #endregion

    #region Synchronisation Rules and Configuration

    public Task<List<SyncRule>> GetSyncRulesAsync(int connectedSystemId, bool includeDisabled, bool withChangeTracking = false)
        => _repo.ConnectedSystems.GetSyncRulesAsync(connectedSystemId, includeDisabled, withChangeTracking);

    public Task<List<SyncRule>> GetAllSyncRulesAsync(bool withChangeTracking = false)
        => _repo.ConnectedSystems.GetSyncRulesAsync(withChangeTracking);

    public Task<Dictionary<int, string>> GetSyncRuleNamesByIdsAsync(IReadOnlyCollection<int> syncRuleIds)
        => _repo.ConnectedSystems.GetSyncRuleNamesByIdsAsync(syncRuleIds);

    public async Task<ObjectMatchingRuleMode?> GetObjectMatchingRuleModeAsync(int connectedSystemId)
    {
        return await _context.ConnectedSystems
            .AsNoTracking()
            .Where(cs => cs.Id == connectedSystemId)
            .Select(cs => (ObjectMatchingRuleMode?)cs.ObjectMatchingRuleMode)
            .SingleOrDefaultAsync();
    }

    public async Task<HashSet<int>> GetSyncRuleIdsWithInitialPasswordEnabledAsync(IReadOnlyCollection<int> syncRuleIds)
    {
        if (syncRuleIds.Count == 0)
            return [];

        var enabled = await _context.SyncRuleInitialPasswords
            .AsNoTracking()
            .Where(ip => ip.Enabled && syncRuleIds.Contains(ip.SyncRuleId))
            .Select(ip => ip.SyncRuleId)
            .ToListAsync();

        return [.. enabled];
    }

    public Task<List<ConnectedSystemObjectType>> GetObjectTypesAsync(int connectedSystemId)
        => _repo.ConnectedSystems.GetObjectTypesAsync(connectedSystemId);

    public Task<Dictionary<int, string>> GetConnectedSystemNamesAsync()
        // EF projection is fine here: a tiny table read at most once per run profile execution (the
        // worker caches the map), not a per-object hot-path query.
        => _context.ConnectedSystems
            .AsNoTracking()
            .Select(cs => new { cs.Id, cs.Name })
            .ToDictionaryAsync(cs => cs.Id, cs => cs.Name);

    public Task<Dictionary<int, string>> GetConnectorDefinitionNamesAsync(IReadOnlyCollection<int> connectedSystemIds)
        // EF projection is fine here: two configuration-sized tables, read once when an export evaluation cache is
        // built (#3210), not a per-object hot-path query.
        => _context.ConnectedSystems
            .AsNoTracking()
            .Where(cs => connectedSystemIds.Contains(cs.Id))
            .Select(cs => new { cs.Id, cs.ConnectorDefinition.Name })
            .ToDictionaryAsync(cs => cs.Id, cs => cs.Name);

    public Task<Dictionary<int, string>> GetMetaverseAttributeNamesAsync()
        // Same rationale as the Connected System names above: a tiny table, read at most once per run.
        => _context.MetaverseAttributes
            .AsNoTracking()
            .Select(a => new { a.Id, a.Name })
            .ToDictionaryAsync(a => a.Id, a => a.Name);

    #endregion

    #region Change Tracker Management

    public void ClearChangeTracker()
        => _repo.ClearChangeTracker();

    public void ClearChangeTrackerRetaining(params object[] retained)
    {
        _repo.ClearChangeTracker();

        // Entry().State attaches the one entity and traverses nothing, so none of a retained entity's navigations comes
        // back with it.
        foreach (var entity in retained)
            _context.Entry(entity).State = EntityState.Unchanged;
    }

    public int GetChangeTrackerEntityCount()
    {
        // Use AutoDetectChangesEnabled=false to prevent Entries() from triggering DetectChanges(),
        // which could walk navigation properties and throw identity conflicts.
        var wasEnabled = _context.ChangeTracker.AutoDetectChangesEnabled;
        _context.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            return _context.ChangeTracker.Entries().Count();
        }
        finally
        {
            _context.ChangeTracker.AutoDetectChangesEnabled = wasEnabled;
        }
    }

    public void SetAutoDetectChangesEnabled(bool enabled)
        => _repo.SetAutoDetectChangesEnabled(enabled);

    /// <summary>
    /// Selectively detaches schema/type entities from the change tracker without affecting
    /// CSOs or their AttributeValues. This prevents tracker bloat during import processing
    /// while preserving the in-memory attribute modifications needed by the save phase.
    /// </summary>
    public void DetachSchemaEntitiesFromTracker()
    {
        var wasEnabled = _context.ChangeTracker.AutoDetectChangesEnabled;
        _context.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            var detachCount = 0;
            foreach (var entry in _context.ChangeTracker.Entries().ToList())
            {
                var type = entry.Entity.GetType();
                // Detach schema entities that are loaded via Include chains but not needed
                // after import processing. Keep CSOs and their AttributeValues tracked.
                if (type == typeof(JIM.Models.Staging.ConnectedSystemObjectType) ||
                    type == typeof(JIM.Models.Staging.ConnectedSystemObjectTypeAttribute) ||
                    type == typeof(JIM.Models.Core.MetaverseAttribute))
                {
                    entry.State = EntityState.Detached;
                    detachCount++;
                }
            }
            if (detachCount > 0)
                Log.Debug("DetachSchemaEntitiesFromTracker: Detached {Count} schema entities", detachCount);
        }
        finally
        {
            _context.ChangeTracker.AutoDetectChangesEnabled = wasEnabled;
        }
    }

    #endregion

    #region MVO Change History

    public Task CreateMetaverseObjectChangeDirectAsync(MetaverseObjectChange change)
        => _repo.Metaverse.CreateMetaverseObjectChangeDirectAsync(change);

    // PersistPendingMvoChangesAsync is an owned implementation in
    // SyncRepository.MvoChangeOperations.cs — not a delegate.

    #endregion

    #region Connected System Object — Singular Convenience Methods

    public Task CreateConnectedSystemObjectAsync(ConnectedSystemObject connectedSystemObject)
        => _repo.ConnectedSystems.CreateConnectedSystemObjectAsync(connectedSystemObject);

    public async Task UpdateConnectedSystemObjectAsync(ConnectedSystemObject connectedSystemObject)
    {
        await _repo.ConnectedSystems.UpdateConnectedSystemObjectAsync(connectedSystemObject);
        await ClearCoverageOfUnjoinedAsync([connectedSystemObject]);
    }

    public Task UpdateConnectedSystemObjectWithNewAttributeValuesAsync(
        ConnectedSystemObject connectedSystemObject,
        List<ConnectedSystemObjectAttributeValue> newAttributeValues)
        => _repo.ConnectedSystems.UpdateConnectedSystemObjectWithNewAttributeValuesAsync(connectedSystemObject, newAttributeValues);

    public Task<bool> TryClaimConnectedSystemObjectForJoinAsync(Guid connectedSystemObjectId, Guid metaverseObjectId, DateTime dateJoined, int joinSyncRuleId, string joinSyncRuleName, int? joinObjectMatchingRuleId, string? joinMatchValue)
        => _repo.ConnectedSystems.TryClaimConnectedSystemObjectForJoinAsync(connectedSystemObjectId, metaverseObjectId, dateJoined, joinSyncRuleId, joinSyncRuleName, joinObjectMatchingRuleId, joinMatchValue);

    #endregion

    #region Pending Export — Singular Convenience Methods

    public async Task CreatePendingExportAsync(PendingExport pendingExport)
    {
        await ExecuteQueuedDeletesForAsync([pendingExport.ConnectedSystemObjectId]);
        await _repo.ConnectedSystems.CreatePendingExportAsync(pendingExport);
    }

    public Task DeletePendingExportAsync(PendingExport pendingExport)
    {
        ForgetQueued([pendingExport]);
        return _repo.ConnectedSystems.DeletePendingExportAsync(pendingExport);
    }

    public Task UpdatePendingExportAsync(PendingExport pendingExport)
    {
        ThrowIfAnyQueued([pendingExport.Id], nameof(UpdatePendingExportAsync));
        return _repo.ConnectedSystems.UpdatePendingExportAsync(pendingExport);
    }

    public Task AppendAttributeChangesToPendingExportAsync(
        Guid pendingExportId,
        IReadOnlyList<PendingExportAttributeValueChange> changesToAdd,
        IReadOnlyList<Guid> changeIdsToRemove)
    {
        ThrowIfAnyQueued([pendingExportId], nameof(AppendAttributeChangesToPendingExportAsync));
        return _repo.ConnectedSystems.AppendAttributeChangesToPendingExportAsync(pendingExportId, changesToAdd, changeIdsToRemove);
    }

    public Task<List<PendingExport>> GetUpdatePendingExportsWithQueuedChangesPossiblyWithoutAuthorityAsync(int connectedSystemId, IReadOnlyCollection<int> classMembershipAttributeIds)
        => _repo.ConnectedSystems.GetUpdatePendingExportsWithQueuedChangesPossiblyWithoutAuthorityAsync(connectedSystemId, classMembershipAttributeIds);

    public Task<(int ChangesWithdrawn, int PendingExportsDeleted)> WithdrawPendingExportAttributeChangesAsync(IReadOnlyCollection<Guid> attributeChangeIds)
    {
        // Addressed by change, so it cannot say which objects it touches: drop every prefetched answer.
        ForgetAllPrefetched();
        return _repo.ConnectedSystems.WithdrawPendingExportAttributeChangesAsync(attributeChangeIds);
    }

    #endregion

    #region Export Evaluation Support

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByMetaverseObjectIdAsync(Guid metaverseObjectId)
        => _repo.ConnectedSystems.GetConnectedSystemObjectsByMetaverseObjectIdAsync(metaverseObjectId);

    /// <inheritdoc />
    public async Task<Dictionary<Guid, List<ConnectedSystemObject>>> GetConnectedSystemObjectsByMetaverseObjectIdsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds, int excludeConnectedSystemId, int maxValuesPerMetaverseObject)
    {
        var requested = metaverseObjectIds.Distinct().ToList();
        if (requested.Count == 0)
            return [];

        // First the value count behind each object, so one holding more than the budget (a large group) is left to the
        // single read rather than loaded with the rest of the page.
        var valueCounts = await _context.ConnectedSystemObjectAttributeValues
            .Where(av => av.ConnectedSystemObject.MetaverseObjectId != null
                         && requested.Contains(av.ConnectedSystemObject.MetaverseObjectId.Value)
                         && av.ConnectedSystemObject.ConnectedSystemId != excludeConnectedSystemId)
            .GroupBy(av => av.ConnectedSystemObject.MetaverseObjectId!.Value)
            .Select(group => new { MetaverseObjectId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(entry => entry.MetaverseObjectId, entry => entry.Count);

        var result = requested
            .Where(id => valueCounts.GetValueOrDefault(id) <= maxValuesPerMetaverseObject)
            .ToDictionary(id => id, _ => new List<ConnectedSystemObject>());
        if (result.Count == 0)
            return result;

        // The single read's include shape, so a re-elected survivor needs no further load. A page is at most a few
        // hundred objects, so one IN list suffices.
        var ids = result.Keys.ToList();
        var joined = await _context.ConnectedSystemObjects
            .Include(cso => cso.Type)
            .Include(cso => cso.AttributeValues)
                .ThenInclude(av => av.Attribute)
            .Where(cso => cso.MetaverseObjectId != null && ids.Contains(cso.MetaverseObjectId.Value)
                          && cso.ConnectedSystemId != excludeConnectedSystemId)
            .ToListAsync();

        foreach (var cso in joined)
            result[cso.MetaverseObjectId!.Value].Add(cso);
        return result;
    }

    public Task<Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>> GetConnectedSystemObjectsByTargetSystemsAsync(
        IEnumerable<int> targetConnectedSystemIds)
        => _repo.ConnectedSystems.GetConnectedSystemObjectsByTargetSystemsAsync(targetConnectedSystemIds);

    public Task<Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>> GetConnectedSystemObjectsByMvoIdsAndTargetSystemsAsync(
        IEnumerable<Guid> mvoIds, IEnumerable<int> targetConnectedSystemIds)
        => _repo.ConnectedSystems.GetConnectedSystemObjectsByMvoIdsAndTargetSystemsAsync(mvoIds, targetConnectedSystemIds);

    public Task<List<ConnectedSystemObjectAttributeValue>> GetCsoAttributeValuesByCsoIdsAsync(IEnumerable<Guid> csoIds)
        => _repo.ConnectedSystems.GetCsoAttributeValuesByCsoIdsAsync(csoIds);

    public Task<List<ConnectedSystemObjectAttributeValue>> GetConnectedSystemObjectAttributeValuesAsync(
        IReadOnlyCollection<Guid> connectedSystemObjectIds, IReadOnlyCollection<int>? attributeIds)
        => _repo.ConnectedSystems.GetConnectedSystemObjectAttributeValuesAsync(connectedSystemObjectIds, attributeIds);

    public Task<List<ConnectedSystemObjectAttributeValue>> GetCsoAttributeValuesForExportEvaluationAsync(
        IReadOnlyCollection<Guid> csoIds, IReadOnlyCollection<ExportEvaluationMemberQuestion> memberQuestions)
        => _repo.ConnectedSystems.GetCsoAttributeValuesForExportEvaluationAsync(csoIds, memberQuestions);

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectByMetaverseObjectIdAsync(Guid metaverseObjectId, int connectedSystemId)
        => _repo.ConnectedSystems.GetConnectedSystemObjectByMetaverseObjectIdAsync(metaverseObjectId, connectedSystemId);

    /// <summary>
    /// The most Metaverse Object ids one statement of <see cref="GetReferenceDisplayIdentifiersByMetaverseObjectIdsAsync"/>
    /// looks up, which keeps the plan on the indexes and each result set bounded (#2939). Measured on a 22.6M-row value
    /// table: the plan stays on IX_ConnectedSystemObjectAttributeValues_CsoId_AttributeId up to 60,000 ids, at about 10 ms
    /// per 1,000, and flips to a parallel sequential scan between 60,000 and 70,000, at 1.5 to 3.3 s per call. 2,000 ids
    /// is below that floor rate (17.5 ms per 1,000); 10,000 runs at it, with a wide margin for the staler statistics seen
    /// mid-sync.
    /// </summary>
    internal const int ReferenceDisplayIdentifierChunkSize = 10_000;

    public async Task<Dictionary<Guid, string>> GetReferenceDisplayIdentifiersByMetaverseObjectIdsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds, int connectedSystemId)
    {
        if (metaverseObjectIds.Count == 0)
            return [];

        // Only the values a name can come from: the object type's name attributes and the object's two external ids,
        // each found through IX_ConnectedSystemObjectAttributeValues_CsoId_AttributeId, so a referenced group's member
        // values are never read. The left join keeps an object holding none of them, which is named by its id.
        const string sql = """
            SELECT cso."MetaverseObjectId", cso."Id", cso."ExternalIdAttributeId", cso."SecondaryExternalIdAttributeId",
                   v."AttributeId", v."Name", v."StringValue", v."DateTimeValue", v."IntValue", v."LongValue",
                   v."DecimalValue", v."ByteValue", v."GuidValue", v."BoolValue", v."ReferenceValueId", v."UnresolvedReferenceValue"
            FROM "ConnectedSystemObjects" cso
            LEFT JOIN LATERAL (
                SELECT av."AttributeId", attr."Name", av."StringValue", av."DateTimeValue", av."IntValue", av."LongValue",
                       av."DecimalValue", av."ByteValue", av."GuidValue", av."BoolValue", av."ReferenceValueId", av."UnresolvedReferenceValue"
                FROM "ConnectedSystemAttributes" attr
                JOIN "ConnectedSystemObjectAttributeValues" av
                  ON av."ConnectedSystemObjectId" = cso."Id" AND av."AttributeId" = attr."Id"
                WHERE attr."Id" = cso."ExternalIdAttributeId"
                   OR attr."Id" = cso."SecondaryExternalIdAttributeId"
                   OR (attr."ConnectedSystemObjectTypeId" = cso."TypeId" AND lower(attr."Name") = ANY(@nameAttributes))
            ) v ON true
            WHERE cso."ConnectedSystemId" = @connectedSystemId
              AND cso."MetaverseObjectId" = ANY(@metaverseObjectIds)
            """;

        // Each id once, so an object's rows all come from one chunk's statement, exactly as from a single statement.
        var chunks = metaverseObjectIds.Distinct().Chunk(ReferenceDisplayIdentifierChunkSize).ToList();
        using var loadSpan = CsoActivitySource.StartActivity("Cso.LoadReferenceDisplayIdentifiers");
        loadSpan?.SetTag("idCount", chunks.Sum(chunk => chunk.Length));
        loadSpan?.SetTag("chunkCount", chunks.Count);

        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        await using var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection);
        var transaction = (NpgsqlTransaction?)_context.Database.CurrentTransaction?.GetDbTransaction();

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter("connectedSystemId", NpgsqlDbType.Integer) { Value = connectedSystemId });
        var idsParameter = command.Parameters.Add(new NpgsqlParameter("metaverseObjectIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid));
        command.Parameters.Add(new NpgsqlParameter("nameAttributes", NpgsqlDbType.Array | NpgsqlDbType.Text)
            { Value = ObjectNaming.ConnectedSystemNameAttributes.Select(name => name.ToLowerInvariant()).ToArray() });

        // Each object is rebuilt with just these values, untracked, and named by the model's own rule, so the identifier
        // cannot drift from what the fully loaded object would give.
        var objectsByMetaverseObjectId = new Dictionary<Guid, ConnectedSystemObject>();
        foreach (var chunk in chunks)
        {
            idsParameter.Value = chunk;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var metaverseObjectId = reader.GetGuid(0);
                if (!objectsByMetaverseObjectId.TryGetValue(metaverseObjectId, out var cso))
                {
                    cso = new ConnectedSystemObject
                    {
                        Id = reader.GetGuid(1),
                        MetaverseObjectId = metaverseObjectId,
                        ConnectedSystemId = connectedSystemId,
                        ExternalIdAttributeId = reader.GetInt32(2),
                        SecondaryExternalIdAttributeId = reader.IsDBNull(3) ? null : reader.GetInt32(3)
                    };
                    objectsByMetaverseObjectId[metaverseObjectId] = cso;
                }

                if (reader.IsDBNull(4))
                    continue;

                var attributeId = reader.GetInt32(4);
                cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
                {
                    AttributeId = attributeId,
                    Attribute = new ConnectedSystemObjectTypeAttribute { Id = attributeId, Name = reader.GetString(5) },
                    StringValue = reader.IsDBNull(6) ? null : reader.GetString(6),
                    DateTimeValue = reader.IsDBNull(7) ? null : reader.GetDateTime(7),
                    IntValue = reader.IsDBNull(8) ? null : reader.GetInt32(8),
                    LongValue = reader.IsDBNull(9) ? null : reader.GetInt64(9),
                    DecimalValue = reader.IsDBNull(10) ? null : reader.GetDecimal(10),
                    ByteValue = reader.IsDBNull(11) ? null : reader.GetFieldValue<byte[]>(11),
                    GuidValue = reader.IsDBNull(12) ? null : reader.GetGuid(12),
                    BoolValue = reader.IsDBNull(13) ? null : reader.GetBoolean(13),
                    ReferenceValueId = reader.IsDBNull(14) ? null : reader.GetGuid(14),
                    ReferenceValue = reader.IsDBNull(14) ? null : new ConnectedSystemObject { Id = reader.GetGuid(14) },
                    UnresolvedReferenceValue = reader.IsDBNull(15) ? null : reader.GetString(15)
                });
            }
        }

        // ExportChangeHistoryBuilder.GetCsoDisplayIdentifier's rule; ReferenceDisplayIdentifierDatabaseTests holds the two equal.
        return objectsByMetaverseObjectId.ToDictionary(pair => pair.Key, pair => pair.Value.NameOrId ?? pair.Value.Id.ToString());
    }

    public Task<Dictionary<Guid, ReferenceAnchorSummary>> GetReferenceAnchorsByMetaverseObjectIdsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds, int connectedSystemId)
        => _repo.ConnectedSystems.GetReferenceAnchorsByMetaverseObjectIdsAsync(metaverseObjectIds, connectedSystemId);

    public Task<ConnectedSystemObjectTypeAttribute?> GetAttributeAsync(int id)
        => _repo.ConnectedSystems.GetAttributeAsync(id);

    public Task<Dictionary<int, ConnectedSystemObjectTypeAttribute>> GetAttributesByIdsAsync(IEnumerable<int> ids)
        => _repo.ConnectedSystems.GetAttributesByIdsAsync(ids);

    #endregion

    #region Export Execution Support

    public Task<int> GetExecutableExportCountAsync(int connectedSystemId)
        => _repo.ConnectedSystems.GetExecutableExportCountAsync(connectedSystemId);

    public Task<Dictionary<PendingExportChangeType, int>> GetExecutableExportCountsByChangeTypeAsync(int connectedSystemId)
        => _repo.ConnectedSystems.GetExecutableExportCountsByChangeTypeAsync(connectedSystemId);

    public Task<List<PendingExport>> GetExecutableExportsAsync(int connectedSystemId)
        => _repo.ConnectedSystems.GetExecutableExportsAsync(connectedSystemId);

    public Task<List<ExecutableExportSummary>> GetExecutableExportBatchSummaryAsync(int connectedSystemId, int take, DateTime? afterCreatedAt, Guid? afterId,
        IReadOnlyCollection<PendingExportChangeType>? excludedChangeTypes = null)
        => _repo.ConnectedSystems.GetExecutableExportBatchSummaryAsync(connectedSystemId, take, afterCreatedAt, afterId, excludedChangeTypes);

    public Task<List<Guid>> GetRemainingDeferredExportIdsAsync(int connectedSystemId, DateTime? afterCreatedAt, Guid? afterId)
        => _repo.ConnectedSystems.GetRemainingDeferredExportIdsAsync(connectedSystemId, afterCreatedAt, afterId);

    public Task<DeferredExportOrderingSummary> GetDeferredExportOrderingSummaryAsync(int connectedSystemId, IReadOnlyCollection<Guid> pendingExportIds)
        => _repo.ConnectedSystems.GetDeferredExportOrderingSummaryAsync(connectedSystemId, pendingExportIds);

    public Task<bool> AnyExecutableNonDeferredExportsAfterAsync(int connectedSystemId, DateTime? afterCreatedAt, Guid? afterId)
        => _repo.ConnectedSystems.AnyExecutableNonDeferredExportsAfterAsync(connectedSystemId, afterCreatedAt, afterId);

    public Task<DateTime> MarkPendingExportsAsExecutingAsync(IList<PendingExport> pendingExports)
        => _repo.ConnectedSystems.MarkPendingExportsAsExecutingAsync(pendingExports);

    public Task<IReadOnlySet<Guid>> ReleaseExecutingPendingExportsAsync(IReadOnlyCollection<PendingExportRetryState> states, DateTime markedAt)
        => _repo.ConnectedSystems.ReleaseExecutingPendingExportsAsync(states, markedAt);

    public Task<int> RecoverStrandedExecutingPendingExportsAsync()
        => _repo.ConnectedSystems.RecoverStrandedExecutingPendingExportsAsync();

    public async Task<List<PendingExport>> GetPendingExportsByIdsAsync(IReadOnlyCollection<Guid> pendingExportIds)
        => HideQueued(await _repo.ConnectedSystems.GetPendingExportsByIdsAsync(pendingExportIds));

    #endregion

    #region Preview Backstops (#288)

    /// <summary>
    /// Begins a transaction that is unconditionally rolled back when the returned scope is disposed (#288,
    /// PRD requirement 8): the outermost defence-in-depth layer around the preview's zero-side-effect
    /// guarantee. Null when the provider is not relational (the EF in-memory provider used by some tests),
    /// where there is no transaction to hold.
    /// </summary>
    public async Task<IAsyncDisposable?> BeginRollbackOnlyTransactionAsync()
    {
        if (!_context.Database.IsRelational())
            return null;

        var transaction = await _context.Database.BeginTransactionAsync();
        return new RollbackOnlyTransactionScope(transaction);
    }

    /// <inheritdoc />
    public ISyncRepositoryScope OpenIsolatedScope()
    {
        // The context's own options, so the isolated context reaches the same database (or in-memory store) with the
        // same tracking behaviour and configuration.
        if (_context.GetService<IDbContextOptions>() is not DbContextOptions<JimDbContext> options)
            throw new InvalidOperationException("OpenIsolatedScope: the context's own options are needed to open a context over the same database.");

        var repository = new PostgresDataRepository(new JimDbContext(options));
        return new SyncRepositoryScope(repository.Sync, repository);
    }

    /// <inheritdoc />
    public async Task<ISyncRepositoryTransaction?> BeginTransactionAsync()
    {
        if (!_context.Database.IsRelational() || _context.Database.CurrentTransaction != null)
            return null;

        return new SyncRepositoryTransaction(await _context.Database.BeginTransactionAsync());
    }

    /// <summary>Numbers this repository's savepoints, so each has a name of its own within its transaction.</summary>
    private int _savepointSequence;

    /// <inheritdoc />
    public async Task<ISyncRepositorySavepoint?> CreateSavepointAsync()
    {
        var transaction = _context.Database.CurrentTransaction;
        if (transaction == null || !_context.Database.IsRelational())
            return null;

        // Generated here and never from input, so it is always a plain identifier.
        var name = $"jim_savepoint_{++_savepointSequence}";
        var trackedJoins = CaptureTrackedJoinState(_context);
        await transaction.CreateSavepointAsync(name);
        return new SyncRepositorySavepoint(_context, transaction, name, trackedJoins);
    }

    /// <summary>
    /// The join state of every Connected System Object the context tracks, for a savepoint to put back on rollback. Change
    /// detection is suppressed while enumerating, for the reason given on <see cref="DetachTrackedEntities{T}"/>.
    /// </summary>
    private static List<TrackedJoinState> CaptureTrackedJoinState(DbContext context)
    {
        var autoDetectChanges = context.ChangeTracker.AutoDetectChangesEnabled;
        context.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            return context.ChangeTracker.Entries<ConnectedSystemObject>()
                .Select(e => new TrackedJoinState(e.Entity, e.Entity.MetaverseObject, e.Entity.MetaverseObjectId, e.Entity.JoinType,
                    e.Entity.DateJoined, e.Entity.JoinMethod, e.Entity.JoinSyncRuleId, e.Entity.JoinSyncRuleName,
                    e.Entity.JoinObjectMatchingRuleId, e.Entity.JoinMatchValue))
                .ToList();
        }
        finally
        {
            context.ChangeTracker.AutoDetectChangesEnabled = autoDetectChanges;
        }
    }

    /// <summary>A tracked Connected System Object's join, as it stood when a savepoint was created.</summary>
    private sealed record TrackedJoinState(
        ConnectedSystemObject Cso, MetaverseObject? MetaverseObject, Guid? MetaverseObjectId, ConnectedSystemObjectJoinType JoinType,
        DateTime? DateJoined, ConnectedSystemObjectJoinMethod? JoinMethod, int? JoinSyncRuleId, string? JoinSyncRuleName,
        int? JoinObjectMatchingRuleId, string? JoinMatchValue)
    {
        public void Restore()
        {
            Cso.MetaverseObject = MetaverseObject;
            Cso.MetaverseObjectId = MetaverseObjectId;
            Cso.JoinType = JoinType;
            Cso.DateJoined = DateJoined;
            Cso.JoinMethod = JoinMethod;
            Cso.JoinSyncRuleId = JoinSyncRuleId;
            Cso.JoinSyncRuleName = JoinSyncRuleName;
            Cso.JoinObjectMatchingRuleId = JoinObjectMatchingRuleId;
            Cso.JoinMatchValue = JoinMatchValue;
        }
    }

    /// <summary>
    /// A savepoint in the context's open transaction (#2848). Rolling back to it undoes the database's writes since, and
    /// puts back the tracked join state the raw-SQL join writers (the deletion disconnect and the Metaverse Object delete)
    /// fixed up to match them. Nothing else the tracker holds needs it: a step that rolls back retries the same objects,
    /// whose deletion brings the tracker and the database back into line, and a page's tracker is cleared once it is
    /// written.
    /// </summary>
    private sealed class SyncRepositorySavepoint(
        DbContext context, IDbContextTransaction transaction, string name, List<TrackedJoinState> trackedJoins) : ISyncRepositorySavepoint
    {
        public async Task RollbackAsync()
        {
            await transaction.RollbackToSavepointAsync(name);

            var autoDetectChanges = context.ChangeTracker.AutoDetectChangesEnabled;
            context.ChangeTracker.AutoDetectChangesEnabled = false;
            try
            {
                foreach (var join in trackedJoins)
                    join.Restore();
            }
            finally
            {
                context.ChangeTracker.AutoDetectChangesEnabled = autoDetectChanges;
            }
        }

        public Task ReleaseAsync() => transaction.ReleaseSavepointAsync(name);
    }

    /// <summary>
    /// A transaction the caller commits; disposed uncommitted, it rolls back (EF Core's own disposal behaviour).
    /// </summary>
    private sealed class SyncRepositoryTransaction(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction) : ISyncRepositoryTransaction
    {
        public Task CommitAsync() => transaction.CommitAsync();

        public ValueTask DisposeAsync() => transaction.DisposeAsync();
    }

    /// <summary>
    /// Disposal wrapper that rolls the wrapped transaction back unconditionally: commit is not offered,
    /// by design. Rolling back a transaction the server already aborted is a no-op, so disposal is safe
    /// on every path.
    /// </summary>
    private sealed class RollbackOnlyTransactionScope(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await transaction.RollbackAsync();
            await transaction.DisposeAsync();
        }
    }

    #endregion
}
