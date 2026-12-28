// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.PostgresData;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Repositories;

/// <summary>
/// Real-PostgreSQL verification of the synchronisation Metaverse Object update path
/// (<c>SyncRepository.UpdateMetaverseObjectsAsync</c>).
///
/// Reproduces the pre-release Full Regression failure (Scenario-014-AttributePriority, activity
/// 019f4501-...): a Metaverse Object bulk-created via the raw COPY path is attached to the change
/// tracker without its real <c>xmin</c> (the concurrency token defaults to 0), so the next EF
/// <c>SaveChangesAsync</c> update of that object in the same flush issues <c>... WHERE xmin = 0</c>,
/// matches 0 rows, and throws <see cref="DbUpdateConcurrencyException"/> - an unhandled failure that
/// aborts the whole sync run. This is exactly the hazard the design note in
/// <c>SyncRepository.MvoOperations.cs</c> predicted. The EF Core in-memory provider does not enforce
/// xmin optimistic concurrency, so this can only be verified against a real database.
///
/// Opt-in via <c>JIM_TEST_RESET_DB</c>; ignored when it is absent.
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class MetaverseObjectBulkUpdateDatabaseTests
{
    private string _connectionString = null!;

    // Tracking is left at the default (TrackAll): the failure depends on the freshly-created MVO
    // remaining tracked with xmin = 0 between the create and the update, which is how the sync engine
    // reuses a single context across a page flush.
    private JimDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        return new JimDbContext(options);
    }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL Metaverse Object bulk-update tests.");

        var host = Environment.GetEnvironmentVariable("JIM_TEST_RESET_HOST") ?? "localhost";
        var user = Environment.GetEnvironmentVariable("JIM_TEST_RESET_USER") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PASSWORD") ?? "postgres";
        var port = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PORT") ?? "5432";
        _connectionString = $"Host={host};Port={port};Database={dbName};Username={user};Password={pass}";

        using var ctx = NewContext();
        ctx.Database.Migrate();
    }

    [SetUp]
    public async Task SetUp()
    {
        await PostgresTestDatabase.ResetAsync(_connectionString);
    }

    /// <summary>
    /// Seeds a Person Metaverse Object Type with three single-valued text attributes and returns their ids.
    /// </summary>
    private async Task<(int PersonTypeId, int DisplayNameId, int DepartmentId, int JobTitleId)> SeedTypeAsync()
    {
        await using var seed = NewContext();

        var personType = new MetaverseObjectType { Name = "Person", PluralName = "People", BuiltIn = true };
        var displayName = new MetaverseAttribute { Name = "Display Name", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued, BuiltIn = true };
        var department = new MetaverseAttribute { Name = "Department", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued, BuiltIn = true };
        var jobTitle = new MetaverseAttribute { Name = "Job Title", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued, BuiltIn = true };
        personType.Attributes.Add(displayName);
        personType.Attributes.Add(department);
        personType.Attributes.Add(jobTitle);

        seed.MetaverseObjectTypes.Add(personType);
        await seed.SaveChangesAsync();

        return (personType.Id, displayName.Id, department.Id, jobTitle.Id);
    }

    private static MetaverseObjectAttributeValue TextValue(int attributeId, string value) =>
        new() { AttributeId = attributeId, StringValue = value, NullValue = false };

    /// <summary>
    /// The core regression: after a raw bulk-create, updating the same Metaverse Object in the same
    /// context must persist the change rather than throw <see cref="DbUpdateConcurrencyException"/>.
    /// </summary>
    [Test]
    public async Task UpdateMetaverseObjectsAsync_AfterBulkCreateInSameContext_PersistsChangeAsync()
    {
        var ids = await SeedTypeAsync();

        await using var ctx = NewContext();
        var repo = new PostgresDataRepository(ctx);
        var personType = await ctx.MetaverseObjectTypes.FindAsync(ids.PersonTypeId);

        var mvo = new MetaverseObject
        {
            Type = personType!,
            AttributeValues = { TextValue(ids.DepartmentId, "Sales") }
        };

        // Raw COPY/INSERT create - attaches the MVO to the tracker with xmin defaulted to 0.
        await repo.Sync.CreateMetaverseObjectsAsync(new[] { mvo });

        // Attribute Flow adds a new value; the sync engine now queues the MVO for update.
        mvo.AttributeValues.Add(TextValue(ids.DisplayNameId, "Alice Example"));

        // Must not throw: on the pre-fix EF path this throws DbUpdateConcurrencyException (WHERE xmin = 0).
        await repo.Sync.UpdateMetaverseObjectsAsync(new[] { mvo });

        // Verify the change round-tripped through PostgreSQL.
        await using var verifyCtx = NewContext();
        var persisted = await verifyCtx.MetaverseObjects
            .Include(o => o.AttributeValues)
            .SingleAsync(o => o.Id == mvo.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persisted.AttributeValues, Has.Count.EqualTo(2), "both attribute values should be persisted");
            Assert.That(persisted.AttributeValues.Any(av => av.AttributeId == ids.DepartmentId && av.StringValue == "Sales"), Is.True, "original Department value");
            Assert.That(persisted.AttributeValues.Any(av => av.AttributeId == ids.DisplayNameId && av.StringValue == "Alice Example"), Is.True, "added Display Name value");
        }
    }

    /// <summary>
    /// A page writes the object as it loaded it, so a page that changed no value (it marked the object for deletion, say)
    /// must not write an older date over one recorded since by a sign-in (#3403).
    /// </summary>
    [Test]
    public async Task UpdateMetaverseObjectsAsync_LastUpdatedRecordedAfterLoad_IsNeverMovedBackAsync([Values] bool loadedWithADate)
    {
        var ids = await SeedTypeAsync();
        var recordedSince = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
        Guid id;
        await using (var seed = NewContext())
        {
            var mvo = new MetaverseObject { Type = (await seed.MetaverseObjectTypes.FindAsync(ids.PersonTypeId))! };
            if (loadedWithADate)
                mvo.LastUpdated = recordedSince.AddDays(-1);
            seed.MetaverseObjects.Add(mvo);
            await seed.SaveChangesAsync();
            id = mvo.Id;
        }

        await using var ctx = NewContext();
        var loaded = await ctx.MetaverseObjects.Include(m => m.Type).Include(m => m.AttributeValues).SingleAsync(m => m.Id == id);
        await using (var signIn = NewContext())
            await signIn.MetaverseObjects.Where(m => m.Id == id).ExecuteUpdateAsync(set => set.SetProperty(m => m.LastUpdated, recordedSince));

        await new PostgresDataRepository(ctx).Sync.UpdateMetaverseObjectsAsync(new[] { loaded });

        await using var verify = NewContext();
        Assert.That((await verify.MetaverseObjects.AsNoTracking().SingleAsync(m => m.Id == id)).LastUpdated, Is.EqualTo(recordedSince));
    }

    /// <summary>
    /// The update path must apply the full attribute-value delta: insert the added value and delete the
    /// removed one (the sync engine models a change of value as a remove + add), leaving unchanged values intact.
    /// </summary>
    [Test]
    public async Task UpdateMetaverseObjectsAsync_AppliesAttributeValueAddAndRemoveAsync()
    {
        var ids = await SeedTypeAsync();

        await using var ctx = NewContext();
        var repo = new PostgresDataRepository(ctx);
        var personType = await ctx.MetaverseObjectTypes.FindAsync(ids.PersonTypeId);

        var displayNameValue = TextValue(ids.DisplayNameId, "Alice Example");
        var departmentValue = TextValue(ids.DepartmentId, "Sales");
        var mvo = new MetaverseObject
        {
            Type = personType!,
            AttributeValues = { displayNameValue, departmentValue }
        };

        await repo.Sync.CreateMetaverseObjectsAsync(new[] { mvo });

        // Remove Department, add Job Title, leave Display Name unchanged.
        mvo.AttributeValues.Remove(departmentValue);
        mvo.AttributeValues.Add(TextValue(ids.JobTitleId, "Engineer"));

        await repo.Sync.UpdateMetaverseObjectsAsync(new[] { mvo });

        await using var verifyCtx = NewContext();
        var persisted = await verifyCtx.MetaverseObjects
            .Include(o => o.AttributeValues)
            .SingleAsync(o => o.Id == mvo.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persisted.AttributeValues, Has.Count.EqualTo(2), "one value removed, one added, one unchanged");
            Assert.That(persisted.AttributeValues.Any(av => av.AttributeId == ids.DisplayNameId && av.StringValue == "Alice Example"), Is.True, "unchanged Display Name retained");
            Assert.That(persisted.AttributeValues.Any(av => av.AttributeId == ids.JobTitleId && av.StringValue == "Engineer"), Is.True, "added Job Title persisted");
            Assert.That(persisted.AttributeValues.Any(av => av.AttributeId == ids.DepartmentId), Is.False, "removed Department deleted");
        }
    }

    /// <summary>
    /// The #119 deletion-trigger marker columns (DeletionTriggeredBySystemId/Name and the decision-time
    /// DeletionPolicySnapshotJson) travel through the same raw bulk create and update paths as the existing
    /// deletion markers (LastConnectorDisconnectedDate, DeletionInitiatedBy*). The in-memory provider stores
    /// the object graph verbatim, so only a real-PostgreSQL round trip proves the hand-written column lists
    /// and writers persist them.
    /// </summary>
    [Test]
    public async Task UpdateMetaverseObjectsAsync_DeletionTriggerMarkerColumns_RoundTripThroughBulkPathsAsync()
    {
        var ids = await SeedTypeAsync();

        await using var ctx = NewContext();
        var repo = new PostgresDataRepository(ctx);
        var personType = await ctx.MetaverseObjectTypes.FindAsync(ids.PersonTypeId);

        var snapshotJson = """{"deletionRule":"WhenAuthoritativeSourceDisconnected","triggerMode":"SpecificSourcesDisconnect"}""";
        var schedulingItemId = Guid.NewGuid();
        var mvo = new MetaverseObject
        {
            Type = personType!,
            AttributeValues = { TextValue(ids.DepartmentId, "Sales") },
            DeletionTriggeredBySystemId = 7,
            DeletionTriggeredBySystemName = "HR System",
            DeletionPolicySnapshotJson = snapshotJson,
            DeletionScheduledByRunProfileExecutionItemId = schedulingItemId
        };

        // Raw COPY/INSERT create must persist the marker columns.
        await repo.Sync.CreateMetaverseObjectsAsync(new[] { mvo });

        await using (var verifyCreateCtx = NewContext())
        {
            var created = await verifyCreateCtx.MetaverseObjects.AsNoTracking().SingleAsync(o => o.Id == mvo.Id);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(created.DeletionTriggeredBySystemId, Is.EqualTo(7), "bulk create must persist DeletionTriggeredBySystemId");
                Assert.That(created.DeletionTriggeredBySystemName, Is.EqualTo("HR System"), "bulk create must persist DeletionTriggeredBySystemName");
                Assert.That(created.DeletionPolicySnapshotJson, Is.EqualTo(snapshotJson), "bulk create must persist DeletionPolicySnapshotJson");
                Assert.That(created.DeletionScheduledByRunProfileExecutionItemId, Is.EqualTo(schedulingItemId),
                    "bulk create must persist DeletionScheduledByRunProfileExecutionItemId");
            }
        }

        // A rejoin cancels the scheduled deletion: the markers are cleared together, and the raw bulk update
        // must persist the cleared state (a dropped column here would silently resurrect the stale trigger).
        mvo.DeletionTriggeredBySystemId = null;
        mvo.DeletionTriggeredBySystemName = null;
        mvo.DeletionPolicySnapshotJson = null;
        mvo.DeletionScheduledByRunProfileExecutionItemId = null;
        await repo.Sync.UpdateMetaverseObjectsAsync(new[] { mvo });

        await using var verifyUpdateCtx = NewContext();
        var updated = await verifyUpdateCtx.MetaverseObjects.AsNoTracking().SingleAsync(o => o.Id == mvo.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated.DeletionTriggeredBySystemId, Is.Null, "bulk update must persist a cleared DeletionTriggeredBySystemId");
            Assert.That(updated.DeletionTriggeredBySystemName, Is.Null, "bulk update must persist a cleared DeletionTriggeredBySystemName");
            Assert.That(updated.DeletionPolicySnapshotJson, Is.Null, "bulk update must persist a cleared DeletionPolicySnapshotJson");
            Assert.That(updated.DeletionScheduledByRunProfileExecutionItemId, Is.Null,
                "bulk update must persist a cleared DeletionScheduledByRunProfileExecutionItemId");
        }
    }

    /// <summary>
    /// A configuration change to an export Synchronisation Rule flags every Metaverse Object of its type for review
    /// (#1925), from the portal's context, while a synchronisation may already hold some of those objects as it loaded
    /// them, unflagged. That synchronisation's update of such an object must not write its stale flag back: the object
    /// was evaluated against the rules the run read before the change, so the flag is the only thing that brings it to
    /// the next run's review, and losing it means the provisioning or deprovisioning the change asked for never happens.
    /// </summary>
    [Test]
    public async Task UpdateMetaverseObjectsAsync_FlaggedForScopeReviewAfterLoad_KeepsTheFlagAsync()
    {
        var ids = await SeedTypeAsync();

        await using var syncCtx = NewContext();
        var syncRepo = new PostgresDataRepository(syncCtx);
        var personType = await syncCtx.MetaverseObjectTypes.FindAsync(ids.PersonTypeId);
        var mvo = new MetaverseObject { Type = personType!, AttributeValues = { TextValue(ids.DepartmentId, "Sales") } };
        await syncRepo.Sync.CreateMetaverseObjectsAsync(new[] { mvo });

        // The administrator saves a scope-moving change from another context while the synchronisation holds the object.
        await using (var portalCtx = NewContext())
            await new PostgresDataRepository(portalCtx).Sync.FlagMetaverseObjectsOfTypeForScopeReviewAsync(ids.PersonTypeId);

        // The synchronisation's Attribute Flow changes the object it still holds unflagged, and persists it.
        mvo.AttributeValues.Add(TextValue(ids.JobTitleId, "Engineer"));
        await syncRepo.Sync.UpdateMetaverseObjectsAsync(new[] { mvo });

        await using var verifyCtx = NewContext();
        var persisted = await verifyCtx.MetaverseObjects.AsNoTracking().SingleAsync(o => o.Id == mvo.Id);
        Assert.That(persisted.ScopeReviewPending, Is.True, "the synchronisation wrote back the flag it loaded, losing the review");
    }

    /// <summary>
    /// A write outside synchronisation (a sign-in, a portal edit) flags the object and records what it changed (#2615),
    /// from its own context, while a synchronisation may already hold the object as it loaded it, without the record.
    /// That synchronisation's update must leave the record as the write left it: the record is the only thing that
    /// carries the changed values to the target systems, and a bulk update of the loaded copy would erase it.
    /// </summary>
    [Test]
    public async Task UpdateMetaverseObjectsAsync_UnsynchronisedChangesRecordedAfterLoad_KeepsTheRecordAsync()
    {
        var ids = await SeedTypeAsync();

        await using var syncCtx = NewContext();
        var syncRepo = new PostgresDataRepository(syncCtx);
        var personType = await syncCtx.MetaverseObjectTypes.FindAsync(ids.PersonTypeId);
        var mvo = new MetaverseObject { Type = personType!, AttributeValues = { TextValue(ids.DepartmentId, "Sales") } };
        await syncRepo.Sync.CreateMetaverseObjectsAsync(new[] { mvo });

        var recorded = new MetaverseObjectUnsynchronisedChanges();
        recorded.Record(null, [new MetaverseObjectAttributeValue { AttributeId = ids.DepartmentId, StringValue = "Sales" }]);
        await using (var signInCtx = NewContext())
        {
            var tracked = await signInCtx.MetaverseObjects.AsTracking().SingleAsync(o => o.Id == mvo.Id);
            tracked.ScopeReviewPending = true;
            tracked.UnsynchronisedChangesJson = recorded.ToJson();
            await new PostgresDataRepository(signInCtx).Metaverse.UpdateMetaverseObjectAsync(tracked);
        }

        mvo.AttributeValues.Add(TextValue(ids.JobTitleId, "Engineer"));
        await syncRepo.Sync.UpdateMetaverseObjectsAsync(new[] { mvo });

        await using var verifyCtx = NewContext();
        var persisted = await verifyCtx.MetaverseObjects.AsNoTracking().SingleAsync(o => o.Id == mvo.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(persisted.ScopeReviewPending, Is.True);
            Assert.That(MetaverseObjectUnsynchronisedChanges.FromJson(persisted.UnsynchronisedChangesJson)?.Removals, Is.EqualTo(recorded.Removals),
                "the synchronisation wrote back the null it loaded, erasing the change the write recorded");
        }
    }

    /// <summary>
    /// The Temporal Scope Reconciler (#892) flags an object and advances its LastScopeEvaluatedAt from its own context,
    /// on its own schedule, so it can do so while a synchronisation holds the object as it loaded it. The
    /// synchronisation's update must leave both columns as the reconciler wrote them.
    /// </summary>
    [Test]
    public async Task UpdateMetaverseObjectsAsync_ReconcilerMarkedAfterLoad_KeepsTheReconcilersColumnsAsync()
    {
        var ids = await SeedTypeAsync();

        await using var syncCtx = NewContext();
        var syncRepo = new PostgresDataRepository(syncCtx);
        var personType = await syncCtx.MetaverseObjectTypes.FindAsync(ids.PersonTypeId);
        var mvo = new MetaverseObject { Type = personType!, AttributeValues = { TextValue(ids.DepartmentId, "Sales") } };
        await syncRepo.Sync.CreateMetaverseObjectsAsync(new[] { mvo });

        var sweptAt = new DateTime(2026, 10, 6, 9, 0, 0, DateTimeKind.Utc);
        await using (var reconcilerCtx = NewContext())
            await new PostgresDataRepository(reconcilerCtx).Metaverse.MarkMetaverseObjectsScopeEvaluatedAsync([mvo.Id], [mvo.Id], sweptAt);

        mvo.AttributeValues.Add(TextValue(ids.JobTitleId, "Engineer"));
        await syncRepo.Sync.UpdateMetaverseObjectsAsync(new[] { mvo });

        await using var verifyCtx = NewContext();
        var persisted = await verifyCtx.MetaverseObjects.AsNoTracking().SingleAsync(o => o.Id == mvo.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(persisted.ScopeReviewPending, Is.True, "the reconciler's flag was overwritten");
            Assert.That(persisted.LastScopeEvaluatedAt, Is.EqualTo(sweptAt), "the reconciler's sweep time was overwritten");
        }
    }

    /// <summary>
    /// Seeds a Connected System and two import Synchronisation Rules, so attribute values can carry real provenance
    /// foreign keys.
    /// </summary>
    private async Task<(int SystemId, int FirstRuleId, int SecondRuleId)> SeedSystemAndRulesAsync(int metaverseObjectTypeId)
    {
        await using var seed = NewContext();

        var connectorDefinition = new ConnectorDefinition { Name = "Test Connector", BuiltIn = true };
        var system = new ConnectedSystem { Name = "HR System", ConnectorDefinition = connectorDefinition };
        var csType = new ConnectedSystemObjectType { Name = "USER", ConnectedSystem = system, Selected = true };
        seed.AddRange(connectorDefinition, system, csType);
        await seed.SaveChangesAsync();

        SyncRule NewRule(string name) => new()
        {
            Name = name,
            Direction = SyncRuleDirection.Import,
            ConnectedSystemId = system.Id,
            ConnectedSystemObjectTypeId = csType.Id,
            MetaverseObjectTypeId = metaverseObjectTypeId
        };

        var firstRule = NewRule("Import from HR");
        var secondRule = NewRule("Import from Contractors");
        seed.SyncRules.AddRange(firstRule, secondRule);
        await seed.SaveChangesAsync();

        return (system.Id, firstRule.Id, secondRule.Id);
    }

    /// <summary>
    /// Real-PostgreSQL coverage for the SamePageJoinConflict defensive collapse in
    /// <c>UpdateMetaverseObjectsBulkAsync</c>: two distinct <see cref="MetaverseObject"/> CLR instances for the
    /// SAME Id reaching one batch update call must not corrupt the write. This is the flush-side backstop for
    /// SyncTaskProcessorBase's page-flush accumulator, whose own queue-time dedup guard
    /// (<c>QueueMvoForUpdate</c>) is meant to prevent this shape from ever reaching here at all; this test
    /// proves the method survives a regression of that guard rather than aborting the whole Activity.
    /// <para>
    /// Pre-fix, this reproduces the real integration failure from Scenario 005's SamePageJoinConflict step:
    /// PostgreSQL applies a duplicate-keyed <c>UPDATE ... FROM (VALUES ...)</c> row nondeterministically
    /// (here, observably losing the deletion markers when the attribute-flow instance's row wins), and if
    /// the two instances happened to contribute the identical new attribute value Id twice, the raw SQL
    /// INSERT (no <c>ON CONFLICT</c>) would fail outright on <c>PK_MetaverseObjectAttributeValues</c>. The
    /// in-memory provider cannot reproduce either failure mode (no constraints, no VALUES-list semantics),
    /// so only a real round trip proves the collapse works.
    /// </para>
    /// </summary>
    [Test]
    public async Task UpdateMetaverseObjectsAsync_DistinctInstancesForSameId_CollapsesAndPreservesDeletionMarkersAsync()
    {
        var ids = await SeedTypeAsync();

        await using var ctx = NewContext();
        var repo = new PostgresDataRepository(ctx);
        var personType = await ctx.MetaverseObjectTypes.FindAsync(ids.PersonTypeId);

        // Seed the MVO as it would exist before the conflicting page: one existing, unrelated attribute value.
        var existingValue = TextValue(ids.DepartmentId, "Sales");
        var seedMvo = new MetaverseObject { Type = personType!, AttributeValues = { existingValue } };
        await repo.Sync.CreateMetaverseObjectsAsync(new[] { seedMvo });
        var mvoId = seedMvo.Id;

        var schedulingItemId = Guid.NewGuid();

        // Instance A: what MarkMvoForDeletionAsync's grace branch queues - the obsoleting CSO's own,
        // already-loaded MVO instance, carrying only the scalar deletion markers.
        var deletionOnlyInstance = new MetaverseObject
        {
            Id = mvoId,
            Type = personType!,
            AttributeValues = { existingValue },
            LastConnectorDisconnectedDate = DateTime.UtcNow,
            DeletionInitiatedByType = ActivityInitiatorType.System,
            DeletionTriggeredBySystemId = 7,
            DeletionTriggeredBySystemName = "HR System",
            DeletionPolicySnapshotJson = """{"deletionRule":"WhenLastConnectorDisconnected"}""",
            DeletionScheduledByRunProfileExecutionItemId = schedulingItemId
        };

        // Instance C: what the join/Attribute Flow path queues - a separately-loaded instance (no deletion
        // markers, as a fresh load performed before Pass 1's in-memory-only marker write would see) that
        // has flowed a new attribute value onto it.
        var newValue = TextValue(ids.DisplayNameId, "Alice Example");
        var attributeFlowInstance = new MetaverseObject
        {
            Id = mvoId,
            Type = personType!,
            AttributeValues = { existingValue, newValue }
        };

        // Must not throw, and must not silently corrupt either side's state.
        await repo.Sync.UpdateMetaverseObjectsAsync(new[] { deletionOnlyInstance, attributeFlowInstance });

        await using var verifyCtx = NewContext();
        var persisted = await verifyCtx.MetaverseObjects
            .AsNoTracking()
            .Include(o => o.AttributeValues)
            .SingleAsync(o => o.Id == mvoId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persisted.LastConnectorDisconnectedDate, Is.Not.Null,
                "the deletion markers carried only by the discarded instance must survive the collapse");
            Assert.That(persisted.DeletionTriggeredBySystemId, Is.EqualTo(7));
            Assert.That(persisted.DeletionPolicySnapshotJson, Is.Not.Null.And.Not.Empty);
            Assert.That(persisted.DeletionScheduledByRunProfileExecutionItemId, Is.EqualTo(schedulingItemId),
                "the bulk update writes the scheduling item, and the collapse keeps it with the other markers");
            Assert.That(persisted.AttributeValues.Count(av => av.AttributeId == ids.DisplayNameId), Is.EqualTo(1),
                "the join's flowed attribute value must be inserted exactly once, not lost or duplicated");
            Assert.That(persisted.AttributeValues.Any(av => av.AttributeId == ids.DepartmentId), Is.True,
                "the pre-existing, untouched value must survive");
        }
    }

    /// <summary>
    /// The provenance of a surviving attribute value (#1292) is the one thing the synchronisation engine changes on a
    /// row it does not replace: a winning contribution that supplies the value the Metaverse Object already holds
    /// stages neither an addition nor a removal, and instead takes the row's contributing rule and system over. The
    /// update path reconciled attribute values purely by id, so that mutation was silently dropped; only a real
    /// round trip proves it is written, because the in-memory provider stores the mutated object graph verbatim.
    /// </summary>
    [Test]
    public async Task UpdateMetaverseObjectsAsync_ProvenanceOfSurvivingAttributeValue_IsPersistedAsync()
    {
        var ids = await SeedTypeAsync();
        var rules = await SeedSystemAndRulesAsync(ids.PersonTypeId);

        await using var ctx = NewContext();
        var repo = new PostgresDataRepository(ctx);
        var personType = await ctx.MetaverseObjectTypes.FindAsync(ids.PersonTypeId);

        var departmentValue = TextValue(ids.DepartmentId, "Sales");
        departmentValue.ContributedBySystemId = rules.SystemId;
        departmentValue.ContributedBySyncRuleId = rules.SecondRuleId;

        var mvo = new MetaverseObject
        {
            Type = personType!,
            AttributeValues = { departmentValue, TextValue(ids.DisplayNameId, "Alice Example") }
        };

        await repo.Sync.CreateMetaverseObjectsAsync(new[] { mvo });

        // The higher-priority rule contributes the identical value and takes the row over; the value itself is untouched.
        departmentValue.ContributedBySyncRuleId = rules.FirstRuleId;

        await repo.Sync.UpdateMetaverseObjectsAsync(new[] { mvo });

        await using var verifyCtx = NewContext();
        var persisted = await verifyCtx.MetaverseObjects
            .AsNoTracking()
            .Include(o => o.AttributeValues)
            .SingleAsync(o => o.Id == mvo.Id);

        var department = persisted.AttributeValues.Single(av => av.AttributeId == ids.DepartmentId);
        var displayName = persisted.AttributeValues.Single(av => av.AttributeId == ids.DisplayNameId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(department.ContributedBySyncRuleId, Is.EqualTo(rules.FirstRuleId), "the taken-over provenance must reach the database");
            Assert.That(department.ContributedBySystemId, Is.EqualTo(rules.SystemId), "the contributing system is unchanged");
            Assert.That(department.StringValue, Is.EqualTo("Sales"), "the value itself is untouched by a provenance takeover");
            Assert.That(department.Id, Is.EqualTo(departmentValue.Id), "the row is updated in place, not churned");
            Assert.That(displayName.ContributedBySyncRuleId, Is.Null, "a value nobody took over keeps its provenance");
        }
    }

    /// <summary>
    /// #2472: when a Synchronisation Rule takes over a value a sign-in claim set, the row's source kind and claim
    /// type change with its contributing system and rule. Otherwise a value synchronisation now owns would still read
    /// as the token's, which is what a refresh of token-owned values (#2383) would wrongly act on.
    /// </summary>
    [Test]
    public async Task UpdateMetaverseObjectsAsync_RuleTakesOverSignInClaimValue_PersistsKindAndClearsClaimTypeAsync()
    {
        var ids = await SeedTypeAsync();
        var rules = await SeedSystemAndRulesAsync(ids.PersonTypeId);

        await using var ctx = NewContext();
        var repo = new PostgresDataRepository(ctx);
        var personType = await ctx.MetaverseObjectTypes.FindAsync(ids.PersonTypeId);

        var displayNameValue = TextValue(ids.DisplayNameId, "Alice Example");
        displayNameValue.ContributedByKind = ValueContributorKind.SignInClaim;
        displayNameValue.ContributedByClaimType = "name";

        var mvo = new MetaverseObject { Type = personType!, AttributeValues = { displayNameValue } };
        await repo.Sync.CreateMetaverseObjectsAsync(new[] { mvo });

        displayNameValue.ContributedBySystemId = rules.SystemId;
        displayNameValue.ContributedBySyncRuleId = rules.FirstRuleId;
        displayNameValue.ContributedByKind = ValueContributorKind.SynchronisationRule;
        displayNameValue.ContributedByClaimType = null;

        await repo.Sync.UpdateMetaverseObjectsAsync(new[] { mvo });

        await using var verifyCtx = NewContext();
        var persisted = await verifyCtx.MetaverseObjectAttributeValues.AsNoTracking().SingleAsync(av => av.Id == displayNameValue.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persisted.ContributedBySyncRuleId, Is.EqualTo(rules.FirstRuleId));
            Assert.That(persisted.ContributedByKind, Is.EqualTo(ValueContributorKind.SynchronisationRule));
            Assert.That(persisted.ContributedByClaimType, Is.Null);
        }
    }

    /// <summary>
    /// #2472: a value added through the update path's reconciliation insert keeps its source kind and claim type.
    /// </summary>
    [Test]
    public async Task UpdateMetaverseObjectsAsync_AddedValueWithContributorKind_PersistsKindAndClaimTypeAsync()
    {
        var ids = await SeedTypeAsync();

        await using var ctx = NewContext();
        var repo = new PostgresDataRepository(ctx);
        var personType = await ctx.MetaverseObjectTypes.FindAsync(ids.PersonTypeId);

        var mvo = new MetaverseObject { Type = personType!, AttributeValues = { TextValue(ids.DepartmentId, "Sales") } };
        await repo.Sync.CreateMetaverseObjectsAsync(new[] { mvo });

        var added = TextValue(ids.DisplayNameId, "Alice Example");
        added.ContributedByKind = ValueContributorKind.SignInClaim;
        added.ContributedByClaimType = "name";
        mvo.AttributeValues.Add(added);

        await repo.Sync.UpdateMetaverseObjectsAsync(new[] { mvo });

        await using var verifyCtx = NewContext();
        var persisted = await verifyCtx.MetaverseObjectAttributeValues.AsNoTracking().SingleAsync(av => av.Id == added.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persisted.ContributedByKind, Is.EqualTo(ValueContributorKind.SignInClaim));
            Assert.That(persisted.ContributedByClaimType, Is.EqualTo("name"));
        }
    }
}
