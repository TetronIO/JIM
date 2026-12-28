// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace JIM.PostgresData;

/// <summary>
/// Shared clean-up of reference attribute rows on surviving Metaverse Objects when other Metaverse
/// Objects are deleted (#1019). Valueless rows are deleted outright: nulling their FK (the pre-#1019
/// behaviour) left informationless "ghost" rows that rendered as blank entries in member lists,
/// inflated member counts, and staged all-null attribute changes on later exports. Rows carrying any
/// payload keep the legacy behaviour of having only their reference nulled.
/// Used by both the plural (<c>SyncRepository.DeleteMetaverseObjectsAsync</c>) and singular
/// (<c>MetaverseRepository.DeleteMetaverseObjectAsync</c>) deletion paths. The SQL predicate must
/// stay in step with <see cref="MetaverseObjectAttributeValue.IsValuelessReferenceRow"/> and the
/// DeleteGhostMetaverseReferenceAttributeValues clean-up migration; parity is pinned by
/// MvoDeletionGhostReferenceRowDatabaseTests.
/// </summary>
internal static class MetaverseReferenceRowCleanup
{
    /// <summary>
    /// Deletes valueless reference rows on surviving Metaverse Objects that point at the deleted
    /// MVOs, nulls the reference on any remaining (payload-carrying) rows, and surgically removes
    /// tracked instances of the deleted rows from the change tracker. Must run BEFORE the deleted
    /// MVOs are passed to Remove/RemoveRange: EF's client-side cascade fix-up fires at Remove time
    /// and would otherwise mark the raw-deleted rows Modified (an UPDATE against a missing row
    /// throws DbUpdateConcurrencyException and poisons the worker's long-lived context).
    /// A surviving object that loses a reference this way has changed, so its last updated date is set (#3403).
    /// Returns how many rows each of its two statements deleted and cleared, which the deleters
    /// report on their spans.
    /// </summary>
    internal static async Task<(int RowsDeleted, int RowsCleared)> CleanUpReferencesToDeletedMvosAsync(JimDbContext context, Guid[] deletedMvoIds)
    {
        await RecordSurvivingReferencersChangedAsync(context, deletedMvoIds);

        // Rows owned by the deleted MVOs themselves are excluded from the DELETE: they die with
        // their owner via the database cascade, and raw-deleting them here would make EF's cascade
        // delete at SaveChanges target already-missing rows (zero rows affected -> concurrency
        // exception). Only rows on SURVIVING owners are ghost candidates.
        var rowsDeleted = await context.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""MetaverseObjectAttributeValues""
              WHERE ""ReferenceValueId"" = ANY({0})
                AND NOT (""MetaverseObjectId"" = ANY({0}))
                AND ""StringValue"" IS NULL
                AND ""DateTimeValue"" IS NULL
                AND ""IntValue"" IS NULL
                AND ""LongValue"" IS NULL
                AND ""DecimalValue"" IS NULL
                AND ""ByteValue"" IS NULL
                AND ""GuidValue"" IS NULL
                AND ""BoolValue"" IS NULL
                AND ""UnresolvedReferenceValueId"" IS NULL
                AND ""NullValue"" = false",
            deletedMvoIds);

        // Payload-carrying rows on surviving owners, and all rows owned by the co-deleted MVOs,
        // keep the legacy behaviour: reference nulled, row preserved (the co-deleted MVOs' own rows
        // are removed moments later by the database cascade when their owner row is deleted).
        var rowsCleared = await context.Database.ExecuteSqlRawAsync(
            @"UPDATE ""MetaverseObjectAttributeValues"" SET ""ReferenceValueId"" = NULL WHERE ""ReferenceValueId"" = ANY({0})",
            deletedMvoIds);

        RemoveTrackedValuelessReferenceRows(context, deletedMvoIds.ToHashSet());
        return (rowsDeleted, rowsCleared);
    }

    /// <summary>
    /// Sets the last updated date of every surviving Metaverse Object that references a deleted one, before its rows go.
    /// The objects are locked first and in Id order, the order the page flush takes them in, so the two cannot deadlock.
    /// </summary>
    private static async Task RecordSurvivingReferencersChangedAsync(JimDbContext context, Guid[] deletedMvoIds)
    {
        const string sql = """
            WITH locked AS (
                SELECT mvo."Id"
                FROM "MetaverseObjects" mvo
                WHERE mvo."Id" IN (
                        SELECT av."MetaverseObjectId" FROM "MetaverseObjectAttributeValues" av WHERE av."ReferenceValueId" = ANY(@deletedIds))
                  AND NOT (mvo."Id" = ANY(@deletedIds))
                ORDER BY mvo."Id"
                FOR NO KEY UPDATE OF mvo
            )
            UPDATE "MetaverseObjects" mvo SET "LastUpdated" = GREATEST(mvo."LastUpdated", @changedAt)
            FROM locked
            WHERE mvo."Id" = locked."Id"
            RETURNING mvo."Id", mvo."LastUpdated", mvo.xmin
            """;

        var written = new Dictionary<Guid, (DateTime LastUpdated, uint RowVersion)>();
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        await using (var connectionLease = await RawSqlConnectionLease.AcquireAsync(connection))
        {
            await using var command = new NpgsqlCommand(sql, connection,
                (NpgsqlTransaction?)context.Database.CurrentTransaction?.GetDbTransaction());
            command.Parameters.Add(new NpgsqlParameter("deletedIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = deletedMvoIds });
            command.Parameters.Add(new NpgsqlParameter("changedAt", NpgsqlDbType.TimestampTz) { Value = DateTime.UtcNow });
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                written[reader.GetGuid(0)] = (reader.GetDateTime(1), reader.GetFieldValue<uint>(2));
        }

        if (written.Count == 0)
            return;

        // Tracked instances take the date and the row version as persisted values, not as a pending change, so a later
        // whole-entity save neither writes the old date back nor fails its xmin check.
        var autoDetectChanges = context.ChangeTracker.AutoDetectChangesEnabled;
        context.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            foreach (var entry in context.ChangeTracker.Entries<MetaverseObject>()
                .Where(e => e.State is EntityState.Unchanged or EntityState.Modified).ToList())
            {
                if (!written.TryGetValue(entry.Entity.Id, out var row))
                    continue;

                SetAsPersisted(entry.Property(mvo => mvo.LastUpdated), row.LastUpdated);
                SetAsPersisted(entry.Property(mvo => mvo.xmin), row.RowVersion);
            }
        }
        finally
        {
            context.ChangeTracker.AutoDetectChangesEnabled = autoDetectChanges;
        }
    }

    private static void SetAsPersisted<TValue>(PropertyEntry<MetaverseObject, TValue> property, TValue value)
    {
        property.CurrentValue = value;
        property.OriginalValue = value;
        property.IsModified = false;
    }

    /// <summary>
    /// Removes tracked instances of the raw-deleted ghost rows from every tracked parent's
    /// AttributeValues collection and detaches them. Both halves are load-bearing: a still-tracked
    /// instance is marked Modified by EF's ClientSetNull cascade fix-up when the referenced MVO is
    /// removed (UPDATE against a deleted row throws), and a detached instance still reachable from a
    /// tracked parent's collection is re-attached as Added by the next DetectChanges and silently
    /// re-inserted. Runs with change detection suspended because ChangeTracker.Entries() otherwise
    /// triggers DetectChanges, which mid-sync can attach undetected duplicate-key graphs.
    /// </summary>
    private static void RemoveTrackedValuelessReferenceRows(JimDbContext context, HashSet<Guid> deletedMvoIds)
    {
        var autoDetectChanges = context.ChangeTracker.AutoDetectChangesEnabled;
        context.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            var ghostEntries = context.ChangeTracker.Entries<MetaverseObjectAttributeValue>()
                .Where(e => e.State != EntityState.Detached &&
                            ReferencesDeletedMvo(e.Entity, deletedMvoIds) &&
                            e.Entity.IsValuelessReferenceRow() &&
                            !IsOwnedByDeletedMvo(e, deletedMvoIds))
                .ToList();
            if (ghostEntries.Count == 0)
                return;

            var ghostInstances = ghostEntries.Select(e => e.Entity).ToHashSet();
            foreach (var mvoEntry in context.ChangeTracker.Entries<MetaverseObject>())
                mvoEntry.Entity.AttributeValues.RemoveAll(ghostInstances.Contains);

            foreach (var ghostEntry in ghostEntries)
                ghostEntry.State = EntityState.Detached;
        }
        finally
        {
            context.ChangeTracker.AutoDetectChangesEnabled = autoDetectChanges;
        }
    }

    private static bool ReferencesDeletedMvo(MetaverseObjectAttributeValue attributeValue, HashSet<Guid> deletedMvoIds)
    {
        return (attributeValue.ReferenceValueId.HasValue && deletedMvoIds.Contains(attributeValue.ReferenceValueId.Value)) ||
               (attributeValue.ReferenceValue != null && deletedMvoIds.Contains(attributeValue.ReferenceValue.Id));
    }

    private static bool IsOwnedByDeletedMvo(EntityEntry<MetaverseObjectAttributeValue> entry, HashSet<Guid> deletedMvoIds)
    {
        // The owner FK is a shadow property (the model has no MetaverseObjectId scalar), so probe it
        // via the entry; fall back to the navigation for graphs built in memory.
        if (entry.Property("MetaverseObjectId").CurrentValue is Guid ownerId && deletedMvoIds.Contains(ownerId))
            return true;
        return entry.Entity.MetaverseObject != null && deletedMvoIds.Contains(entry.Entity.MetaverseObject.Id);
    }
}
