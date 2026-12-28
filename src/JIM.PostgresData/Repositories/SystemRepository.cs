// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Data.Repositories;
using JIM.Models.Core;
using JIM.Models.Operations;
using JIM.Models.Utility;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Serilog;
namespace JIM.PostgresData.Repositories;

internal sealed class SystemRepository : ISystemRepository
{
    private readonly PostgresDataRepository _repository;

    public SystemRepository(PostgresDataRepository repository)
    {
        _repository = repository;
    }

    public async Task<SystemResetResult> ResetSystemAsync(bool includeAdministrators)
    {
        Log.Information("ResetSystemAsync: Starting factory reset (includeAdministrators={IncludeAdministrators})", includeAdministrators);

        var db = _repository.Database.Database;

        // Identify the Metaverse Objects holding the built-in Administrator role. In the default mode
        // these are preserved so the operator is not locked out of the portal; in the total-wipe mode
        // they are removed along with everything else.
        var adminMvoIds = await db.SqlQueryRaw<Guid>(
            @"SELECT DISTINCT mr.""StaticMembersId"" AS ""Value""
              FROM ""MetaverseObjectRole"" mr
              INNER JOIN ""Roles"" r ON mr.""RolesId"" = r.""Id""
              WHERE r.""Name"" = {0}", Constants.BuiltInRoles.Administrator)
            .ToListAsync();
        var adminMvoCount = adminMvoIds.Count;
        var totalMvoCount = await _repository.Database.MetaverseObjects.CountAsync();

        // Capture counts up-front so the result reflects what we removed, regardless of any
        // FK cascade work performed during the wipe.
        var result = new SystemResetResult
        {
            ConnectedSystemsRemoved = await _repository.Database.ConnectedSystems.CountAsync(),
            ConnectedSystemObjectsRemoved = await _repository.Database.ConnectedSystemObjects.CountAsync(),
            MetaverseObjectsRemoved = includeAdministrators ? totalMvoCount : totalMvoCount - adminMvoCount,
            // Change history is truncated in full in both modes (the preserve-administrators path does not
            // snapshot it), so these are whole-table counts rather than admin-adjusted ones.
            MetaverseObjectChangesRemoved = await _repository.Database.MetaverseObjectChanges.CountAsync(),
            ConnectedSystemObjectChangesRemoved = await _repository.Database.ConnectedSystemObjectChanges.CountAsync(),
            SyncRulesRemoved = await _repository.Database.SyncRules.CountAsync(),
            ObjectMatchingRulesRemoved = await _repository.Database.ObjectMatchingRules.CountAsync(),
            SchedulesRemoved = await _repository.Database.Schedules.CountAsync(),
            ScheduleExecutionsRemoved = await _repository.Database.ScheduleExecutions.CountAsync(),
            ActivitiesRemoved = await _repository.Database.Activities.CountAsync(),
            PendingExportsRemoved = await _repository.Database.PendingExports.CountAsync(),
            CustomMetaverseObjectTypesRemoved = await _repository.Database.MetaverseObjectTypes.CountAsync(t => !t.BuiltIn),
            CustomMetaverseAttributesRemoved = await _repository.Database.MetaverseAttributes.CountAsync(a => !a.BuiltIn),
            CustomRolesRemoved = await _repository.Database.Roles.CountAsync(r => !r.BuiltIn),
            CustomConnectorDefinitionsRemoved = await _repository.Database.ConnectorDefinitions.CountAsync(c => !c.BuiltIn),
            CustomPredefinedSearchesRemoved = await _repository.Database.PredefinedSearches.CountAsync(s => !s.BuiltIn),
            CustomExampleDataSetsRemoved = await _repository.Database.ExampleDataSets.CountAsync(s => !s.BuiltIn),
            CustomExampleDataTemplatesRemoved = await _repository.Database.ExampleDataTemplates.CountAsync(t => !t.BuiltIn),
            CustomApiKeysRemoved = await _repository.Database.ApiKeys.CountAsync(k => !k.IsInfrastructureKey),
            TrustedCertificatesRemoved = await _repository.Database.TrustedCertificates.CountAsync(),
            AdministratorsRetained = includeAdministrators ? 0 : adminMvoCount,
            AdministratorsRemoved = includeAdministrators ? adminMvoCount : 0
        };

        // Clear the change tracker before issuing raw SQL — otherwise any entities materialised
        // by the count queries above (or by earlier calls in the same DbContext lifetime) will
        // still be tracked, and subsequent SaveChangesAsync calls during re-seeding could
        // resurrect them.
        _repository.Database.ChangeTracker.Clear();

        await using var transaction = await db.BeginTransactionAsync();
        try
        {
            if (includeAdministrators)
                await WipeEverythingAsync(db);
            else
                await WipePreservingAdministratorsAsync(db, adminMvoIds);

            // Mixed tables: keep the rows seeded by SeedingServer (BuiltIn = true) and the
            // infrastructure API keys provisioned by JIM.Web/Program.cs. These deletes run in
            // both modes and cascade-clean any surviving attribute values / role memberships that
            // reference the custom rows being removed (for example a preserved administrator's
            // attribute value that pointed at a now-deleted custom Metaverse Attribute).
            await db.ExecuteSqlRawAsync(@"DELETE FROM ""PredefinedSearches"" WHERE ""BuiltIn"" = false;");
            await db.ExecuteSqlRawAsync(@"DELETE FROM ""ExampleDataTemplates"" WHERE ""BuiltIn"" = false;");
            await db.ExecuteSqlRawAsync(@"DELETE FROM ""ExampleDataSets"" WHERE ""BuiltIn"" = false;");
            await db.ExecuteSqlRawAsync(@"DELETE FROM ""Roles"" WHERE ""BuiltIn"" = false;");
            await db.ExecuteSqlRawAsync(@"DELETE FROM ""MetaverseObjectTypes"" WHERE ""BuiltIn"" = false;");

            // An administrator can point the SSO unique identifier at a custom Metaverse Attribute, and the
            // Service Settings singleton is preserved by the reset, so that reference outlives the attribute
            // delete below and fails it with 23503 (#1477). Cascading is not an option here: it would delete the
            // singleton itself. The mapping is customer configuration naming an attribute that is about to be
            // removed, so the reset clears it. DeletePathForeignKeyCoverageTests holds the matching allow-list
            // entry for this foreign key; keep the two in step.
            await db.ExecuteSqlRawAsync(
                @"UPDATE ""ServiceSettings"" SET ""SSOUniqueIdentifierMetaverseAttributeId"" = NULL
                  WHERE ""SSOUniqueIdentifierMetaverseAttributeId"" IN (
                      SELECT ""Id"" FROM ""MetaverseAttributes"" WHERE ""BuiltIn"" = false);");

            // A built-in Predefined Search survives the reset and can be sorted by a custom Metaverse Attribute; it goes
            // back to opening by Display Name.
            await db.ExecuteSqlRawAsync(
                @"UPDATE ""PredefinedSearches"" SET ""DefaultSortAttributeId"" = NULL, ""DefaultSortDescending"" = false
                  WHERE ""DefaultSortAttributeId"" IN (
                      SELECT ""Id"" FROM ""MetaverseAttributes"" WHERE ""BuiltIn"" = false);");
            await db.ExecuteSqlRawAsync(@"DELETE FROM ""MetaverseAttributes"" WHERE ""BuiltIn"" = false;");
            await db.ExecuteSqlRawAsync(@"DELETE FROM ""ConnectorDefinitions"" WHERE ""BuiltIn"" = false;");
            await db.ExecuteSqlRawAsync(@"DELETE FROM ""ApiKeys"" WHERE ""IsInfrastructureKey"" = false;");

            await transaction.CommitAsync();
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }

        // Drop everything from the EF change tracker post-wipe. Any entities materialised
        // earlier in the DbContext's lifetime now refer to rows that no longer exist; a
        // subsequent SaveChanges that traverses them would either resurrect deleted rows
        // (Added state) or throw a concurrency exception (Modified/Deleted state).
        _repository.Database.ChangeTracker.Clear();

        Log.Information(
            "ResetSystemAsync: Completed. Removed {ConnectedSystems} Connected Systems, {Csos} CSOs, {Mvos} MVOs ({AdminsRetained} administrators retained, {AdminsRemoved} removed), {MvoChanges} MVO change records, {CsoChanges} CSO change records, {SyncRules} Synchronisation Rules, {MatchingRules} Object Matching Rules, {Schedules} schedules, {ScheduleExecutions} schedule executions, {Activities} activities, {PendingExports} Pending Exports, {CustomTypes} custom MV object types, {CustomAttrs} custom MV attributes, {CustomRoles} custom roles, {CustomConnectors} custom connector definitions, {CustomSearches} custom predefined searches, {CustomDataSets} custom example data sets, {CustomDataTemplates} custom example data templates, {CustomApiKeys} custom API keys, {Certs} trusted certificates",
            result.ConnectedSystemsRemoved,
            result.ConnectedSystemObjectsRemoved,
            result.MetaverseObjectsRemoved,
            result.AdministratorsRetained,
            result.AdministratorsRemoved,
            result.MetaverseObjectChangesRemoved,
            result.ConnectedSystemObjectChangesRemoved,
            result.SyncRulesRemoved,
            result.ObjectMatchingRulesRemoved,
            result.SchedulesRemoved,
            result.ScheduleExecutionsRemoved,
            result.ActivitiesRemoved,
            result.PendingExportsRemoved,
            result.CustomMetaverseObjectTypesRemoved,
            result.CustomMetaverseAttributesRemoved,
            result.CustomRolesRemoved,
            result.CustomConnectorDefinitionsRemoved,
            result.CustomPredefinedSearchesRemoved,
            result.CustomExampleDataSetsRemoved,
            result.CustomExampleDataTemplatesRemoved,
            result.CustomApiKeysRemoved,
            result.TrustedCertificatesRemoved);

        return result;
    }

    // Pure-customer tables: TRUNCATE ... RESTART IDENTITY CASCADE wipes the table, resets identity
    // sequences to 1, and follows ON DELETE CASCADE FKs to children. Order in the list doesn't matter
    // for TRUNCATE — Postgres handles dependency resolution as long as every table in the dependency
    // chain is listed (or its referencing FKs are CASCADE).
    // ExampleDataTemplateAttributes is listed so no template attribute can still reference a custom Metaverse
    // Attribute when the mixed deletes remove it; the built-in template's attributes are restored by the seeding
    // pipeline the reset re-runs afterwards.
    // SynchronisationPauses is listed so a reset returns synchronisation to on: the pause row exists only while paused,
    // and a reset must not leave the system paused by a pause that no longer applies (#1619).
    // Internal so AuditReferenceCatalogueTests can hold every audit table to it: audit rows name objects by plain ids
    // (#2669), so no foreign key into ConnectedSystemObjects or MetaverseObjects empties them; only this list does.
    internal const string TruncateAllCustomerDataSql = @"
        TRUNCATE TABLE
            ""WorkerTasks"",
            ""DeferredReferences"",
            ""PendingExports"",
            ""ConnectedSystemObjectChanges"",
            ""MetaverseObjectChanges"",
            ""ScheduleExecutions"",
            ""Activities"",
            ""Schedules"",
            ""SyncRules"",
            ""ObjectMatchingRules"",
            ""ConnectedSystemObjects"",
            ""ConnectedSystems"",
            ""MetaverseObjects"",
            ""TrustedCertificates"",
            ""SynchronisationPauses"",
            ""ExampleDataTemplateAttributes""
        RESTART IDENTITY CASCADE;";

    /// <summary>
    /// Total-wipe path: TRUNCATE the pure-customer tables, removing every Metaverse Object
    /// (administrators included) and resetting identity sequences. The fastest option; used when the
    /// caller has explicitly opted to remove administrators.
    /// </summary>
    private static async Task WipeEverythingAsync(Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade db)
    {
        await TruncateAllCustomerDataAsync(db);
    }

    /// <summary>
    /// Runs <see cref="TruncateAllCustomerDataSql"/> while keeping the infrastructure API keys and their role
    /// memberships, which every reset preserves (#2389).
    /// </summary>
    /// <remarks>
    /// A scoped API key has a foreign key to its Connected System, so truncating <c>ConnectedSystems</c> with CASCADE
    /// empties the whole <c>ApiKeys</c> table, and <c>ApiKeyRole</c> after it, whatever the rows hold. The
    /// infrastructure keys are snapshotted into transaction-scoped temporary tables and restored after the truncate.
    /// They are never scoped, so they reference no Connected System, and the roles they hold are built-in roles the
    /// truncate does not touch; a custom role's membership is removed with the custom role later in the reset.
    /// </remarks>
    private static async Task TruncateAllCustomerDataAsync(Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade db)
    {
        await db.ExecuteSqlRawAsync(
            @"CREATE TEMP TABLE _reset_infrastructure_api_key ON COMMIT DROP AS
              SELECT * FROM ""ApiKeys"" WHERE ""IsInfrastructureKey"" = true;");
        await db.ExecuteSqlRawAsync(
            @"CREATE TEMP TABLE _reset_infrastructure_api_key_role ON COMMIT DROP AS
              SELECT * FROM ""ApiKeyRole"" WHERE ""ApiKeyId"" IN (SELECT ""Id"" FROM _reset_infrastructure_api_key);");

        await db.ExecuteSqlRawAsync(TruncateAllCustomerDataSql);

        await db.ExecuteSqlRawAsync(@"INSERT INTO ""ApiKeys"" SELECT * FROM _reset_infrastructure_api_key;");
        await db.ExecuteSqlRawAsync(@"INSERT INTO ""ApiKeyRole"" SELECT * FROM _reset_infrastructure_api_key_role;");
    }

    /// <summary>
    /// Default path: remove all customer data but preserve the Metaverse Objects holding the built-in
    /// Administrator role (and their built-in attribute values and Administrator role memberships), so
    /// the operator is not locked out of the portal.
    /// </summary>
    /// <remarks>
    /// A row-level approach cannot use the fast <c>TRUNCATE ... CASCADE</c> directly, because the cascade
    /// from the connected-system and Metaverse Object tables would truncate the entire
    /// <c>MetaverseObjectAttributeValues</c> table (it has foreign keys into both), destroying the
    /// preserved administrators' attribute values. So this path snapshots the administrators' rows into
    /// transaction-scoped temporary tables, runs the same fast full TRUNCATE, then restores them. On
    /// restore, references to now-deleted objects (other Metaverse Objects, Connected Systems, connector
    /// space objects) are nulled. Administrator attribute values that referenced custom Metaverse
    /// Attributes are subsequently cascade-removed when those custom attributes are deleted, so a
    /// preserved administrator ends up with built-in attribute values only.
    /// </remarks>
    private static async Task WipePreservingAdministratorsAsync(
        Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade db,
        List<Guid> adminMvoIds)
    {
        var adminIdParam = () => new NpgsqlParameter("adminIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid)
        {
            Value = adminMvoIds.ToArray()
        };

        // 1. Snapshot the administrators' objects, attribute values, and role memberships into
        //    transaction-scoped temporary tables (dropped automatically on commit).
        await db.ExecuteSqlRawAsync(
            @"CREATE TEMP TABLE _reset_admin_mvo ON COMMIT DROP AS
              SELECT * FROM ""MetaverseObjects"" WHERE ""Id"" = ANY(@adminIds);", adminIdParam());
        await db.ExecuteSqlRawAsync(
            @"CREATE TEMP TABLE _reset_admin_mvav ON COMMIT DROP AS
              SELECT * FROM ""MetaverseObjectAttributeValues"" WHERE ""MetaverseObjectId"" = ANY(@adminIds);", adminIdParam());
        await db.ExecuteSqlRawAsync(
            @"CREATE TEMP TABLE _reset_admin_role ON COMMIT DROP AS
              SELECT * FROM ""MetaverseObjectRole"" WHERE ""StaticMembersId"" = ANY(@adminIds);", adminIdParam());

        // 2. Full fast wipe (identical to the total-wipe path).
        await TruncateAllCustomerDataAsync(db);

        // 3. Restore the administrators. Null out references to objects that no longer exist before
        //    re-inserting the attribute values, so the inserts do not violate foreign keys.
        await db.ExecuteSqlRawAsync(@"INSERT INTO ""MetaverseObjects"" SELECT * FROM _reset_admin_mvo;");
        await db.ExecuteSqlRawAsync(
            @"UPDATE _reset_admin_mvav SET ""ReferenceValueId"" = NULL
              WHERE ""ReferenceValueId"" IS NOT NULL AND ""ReferenceValueId"" <> ALL(@adminIds);", adminIdParam());
        await db.ExecuteSqlRawAsync(@"UPDATE _reset_admin_mvav SET ""UnresolvedReferenceValueId"" = NULL WHERE ""UnresolvedReferenceValueId"" IS NOT NULL;");
        await db.ExecuteSqlRawAsync(@"UPDATE _reset_admin_mvav SET ""ContributedBySystemId"" = NULL WHERE ""ContributedBySystemId"" IS NOT NULL;");
        // Synchronisation Rules are truncated by the reset, so a preserved admin attribute value carrying
        // rule provenance (#91) would violate the ContributedBySyncRuleId foreign key on re-insert.
        await db.ExecuteSqlRawAsync(@"UPDATE _reset_admin_mvav SET ""ContributedBySyncRuleId"" = NULL WHERE ""ContributedBySyncRuleId"" IS NOT NULL;");
        // Rows the nulling left valueless (for example a Manager reference to a wiped object) assert
        // nothing and must not be restored as ghost rows (#1019). Predicate parity with
        // MetaverseObjectAttributeValue.IsValuelessReferenceRow.
        await db.ExecuteSqlRawAsync(
            @"DELETE FROM _reset_admin_mvav
              WHERE ""ReferenceValueId"" IS NULL
                AND ""UnresolvedReferenceValueId"" IS NULL
                AND ""StringValue"" IS NULL
                AND ""DateTimeValue"" IS NULL
                AND ""IntValue"" IS NULL
                AND ""LongValue"" IS NULL
                AND ""DecimalValue"" IS NULL
                AND ""ByteValue"" IS NULL
                AND ""GuidValue"" IS NULL
                AND ""BoolValue"" IS NULL
                AND ""NullValue"" = false;");
        await db.ExecuteSqlRawAsync(@"INSERT INTO ""MetaverseObjectAttributeValues"" SELECT * FROM _reset_admin_mvav;");
        await db.ExecuteSqlRawAsync(@"INSERT INTO ""MetaverseObjectRole"" SELECT * FROM _reset_admin_role;");
    }

    #region Service heartbeats

    /// <inheritdoc />
    public async Task UpsertServiceHeartbeatAsync(ServiceHeartbeat heartbeat)
    {
        // One statement, not read-then-write: this runs every few seconds from every service, and the unique index on
        // (Service, InstanceId) is what lets the database do the "insert or replace" without a second round trip.
        // Column lists come from the constants so they cannot drift from the model; the parameter order below MUST
        // match ServiceHeartbeatBulkColumns.ServiceHeartbeats exactly.
        var placeholders = string.Join(", ", Enumerable.Range(0, ServiceHeartbeatBulkColumns.ServiceHeartbeats.Length).Select(i => $"{{{i}}}"));
        var assignments = string.Join(", ", ServiceHeartbeatBulkColumns.ServiceHeartbeatsUpdate
            .Select(c => $"\"{c}\" = EXCLUDED.\"{c}\""));

        var sql = $"""
            INSERT INTO "ServiceHeartbeats" ({BulkSqlHelpers.ToQuotedList(ServiceHeartbeatBulkColumns.ServiceHeartbeats)}) VALUES ({placeholders})
            ON CONFLICT ("Service", "InstanceId") DO UPDATE SET {assignments}
            """;

        await _repository.Database.Database.ExecuteSqlRawAsync(sql,
            (int)heartbeat.Service,
            heartbeat.InstanceId,
            heartbeat.HostName,
            heartbeat.Version,
            heartbeat.StartedAt,
            heartbeat.LastSeenAt,
            BulkSqlHelpers.NullableParam(heartbeat.CurrentWork, NpgsqlDbType.Text),
            BulkSqlHelpers.NullableParam(heartbeat.CurrentWorkStartedAt, NpgsqlDbType.TimestampTz),
            BulkSqlHelpers.NullableParam(heartbeat.LastProgressAt, NpgsqlDbType.TimestampTz),
            BulkSqlHelpers.NullableParam(heartbeat.Detail, NpgsqlDbType.Text),
            BulkSqlHelpers.NullableParam(heartbeat.ProcessMemoryBytes, NpgsqlDbType.Bigint),
            BulkSqlHelpers.NullableParam(heartbeat.MemoryTotalBytes, NpgsqlDbType.Bigint),
            BulkSqlHelpers.NullableParam(heartbeat.MemoryAvailableBytes, NpgsqlDbType.Bigint),
            heartbeat.FipsMode,
            BulkSqlHelpers.NullableParam(heartbeat.FipsProviderVersion, NpgsqlDbType.Text));
    }

    /// <inheritdoc />
    public async Task<List<ServiceHeartbeat>> GetLatestServiceHeartbeatsAsync()
    {
        // The table holds one row per service instance seen in the last day (each service prunes its own on start),
        // so it is a handful of rows; reading them all and picking the newest per service in memory is one cheap
        // query rather than a correlated sub-select.
        var rows = await _repository.Database.ServiceHeartbeats
            .AsNoTracking()
            .OrderByDescending(h => h.LastSeenAt)
            .ToListAsync();

        return rows
            .GroupBy(h => h.Service)
            .Select(g => g.First())
            .ToList();
    }

    /// <inheritdoc />
    public async Task<int> PruneServiceHeartbeatsAsync(JimService service, DateTime olderThan)
    {
        return await _repository.Database.ServiceHeartbeats
            .Where(h => h.Service == service && h.LastSeenAt < olderThan)
            .ExecuteDeleteAsync();
    }

    #endregion
}
