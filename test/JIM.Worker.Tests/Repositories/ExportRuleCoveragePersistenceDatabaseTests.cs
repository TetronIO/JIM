// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.PostgresData;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Repositories;

/// <summary>
/// Real-PostgreSQL round trip for the export rule coverage record (#2826): the raw-SQL insert writes every column in order,
/// a row already held is left as it was, the read answers per object, the delete removes exactly the pairs named, and
/// deleting the object or the rule takes its rows with it. The in-memory store cannot see any of this.
/// Opt-in via JIM_TEST_RESET_*; ignored when absent.
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class ExportRuleCoveragePersistenceDatabaseTests
{
    private string _connectionString = null!;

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
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL export rule coverage tests.");

        var host = Environment.GetEnvironmentVariable("JIM_TEST_RESET_HOST") ?? "localhost";
        var user = Environment.GetEnvironmentVariable("JIM_TEST_RESET_USER") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PASSWORD") ?? "postgres";
        var port = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PORT") ?? "5432";
        _connectionString = $"Host={host};Port={port};Database={dbName};Username={user};Password={pass}";

        using var ctx = NewContext();
        ctx.Database.Migrate();
    }

    [Test]
    public async Task AddExportRuleCoveragesAsync_ThenRead_RoundTripsEveryColumnAsync()
    {
        var (csoIds, ruleIds) = await SeedAsync(objects: 2, rules: 2);
        var recorded = new DateTime(2026, 11, 26, 9, 30, 15, DateTimeKind.Utc);

        await using (var write = NewContext())
        {
            await new PostgresDataRepository(write).Sync.AddExportRuleCoveragesAsync(
            [
                new ExportRuleCoverage { ConnectedSystemObjectId = csoIds[0], SyncRuleId = ruleIds[0], Recorded = recorded },
                new ExportRuleCoverage { ConnectedSystemObjectId = csoIds[0], SyncRuleId = ruleIds[1], Recorded = recorded },
                new ExportRuleCoverage { ConnectedSystemObjectId = csoIds[1], SyncRuleId = ruleIds[1], Recorded = recorded }
            ]);
        }

        await using var read = NewContext();
        var coverage = await new PostgresDataRepository(read).Sync.GetExportRuleCoveragesAsync(csoIds);
        var row = await read.ExportRuleCoverages.AsNoTracking().SingleAsync(c => c.ConnectedSystemObjectId == csoIds[1]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(coverage[csoIds[0]], Is.EquivalentTo(ruleIds));
            Assert.That(coverage[csoIds[1]], Is.EquivalentTo(new[] { ruleIds[1] }));
            Assert.That(row.SyncRuleId, Is.EqualTo(ruleIds[1]));
            Assert.That(row.Recorded.ToUniversalTime(), Is.EqualTo(recorded));
        }
    }

    [Test]
    public async Task GetExportRuleCoverageRecordedAsync_ForACoveredPair_ReturnsWhenItWasFirstRecordedAsync()
    {
        var (csoIds, ruleIds) = await SeedAsync(objects: 1, rules: 2);
        var recorded = new DateTime(2026, 11, 26, 9, 30, 15, DateTimeKind.Utc);
        await using (var write = NewContext())
        {
            await new PostgresDataRepository(write).Sync.AddExportRuleCoveragesAsync(
                [new ExportRuleCoverage { ConnectedSystemObjectId = csoIds[0], SyncRuleId = ruleIds[0], Recorded = recorded }]);
        }

        await using var read = NewContext();
        var sync = new PostgresDataRepository(read).Sync;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((await sync.GetExportRuleCoverageRecordedAsync(csoIds[0], ruleIds[0]))?.ToUniversalTime(), Is.EqualTo(recorded));
            Assert.That(await sync.GetExportRuleCoverageRecordedAsync(csoIds[0], ruleIds[1]), Is.Null, "a rule that does not cover the object has no date");
        }
    }

    [Test]
    public async Task AddExportRuleCoveragesAsync_RowAlreadyHeld_KeepsTheFirstRecordAsync()
    {
        var (csoIds, ruleIds) = await SeedAsync(objects: 1, rules: 1);
        var first = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

        await using (var write = NewContext())
        {
            var sync = new PostgresDataRepository(write).Sync;
            await sync.AddExportRuleCoveragesAsync([new ExportRuleCoverage { ConnectedSystemObjectId = csoIds[0], SyncRuleId = ruleIds[0], Recorded = first }]);
            await sync.AddExportRuleCoveragesAsync([new ExportRuleCoverage { ConnectedSystemObjectId = csoIds[0], SyncRuleId = ruleIds[0], Recorded = first.AddDays(5) }]);
        }

        await using var read = NewContext();
        var row = await read.ExportRuleCoverages.AsNoTracking().SingleAsync(c => c.ConnectedSystemObjectId == csoIds[0]);
        Assert.That(row.Recorded.ToUniversalTime(), Is.EqualTo(first));
    }

    [Test]
    public async Task DeleteExportRuleCoveragesAsync_RemovesOnlyTheNamedPairsAsync()
    {
        var (csoIds, ruleIds) = await SeedAsync(objects: 1, rules: 2);
        await using (var write = NewContext())
        {
            var sync = new PostgresDataRepository(write).Sync;
            await sync.AddExportRuleCoveragesAsync(ruleIds.Select(id =>
                new ExportRuleCoverage { ConnectedSystemObjectId = csoIds[0], SyncRuleId = id, Recorded = DateTime.UtcNow }).ToList());
            await sync.DeleteExportRuleCoveragesAsync([(csoIds[0], ruleIds[0])]);
        }

        await using var read = NewContext();
        var coverage = await new PostgresDataRepository(read).Sync.GetExportRuleCoveragesAsync(csoIds);
        Assert.That(coverage[csoIds[0]], Is.EquivalentTo(new[] { ruleIds[1] }));
    }

    [Test]
    public async Task DeletingTheObjectOrTheRule_TakesItsCoverageWithItAsync()
    {
        var (csoIds, ruleIds) = await SeedAsync(objects: 2, rules: 2);
        await using (var write = NewContext())
        {
            await new PostgresDataRepository(write).Sync.AddExportRuleCoveragesAsync(
            [
                new ExportRuleCoverage { ConnectedSystemObjectId = csoIds[0], SyncRuleId = ruleIds[0], Recorded = DateTime.UtcNow },
                new ExportRuleCoverage { ConnectedSystemObjectId = csoIds[1], SyncRuleId = ruleIds[1], Recorded = DateTime.UtcNow }
            ]);
        }

        await using (var delete = NewContext())
        {
            await delete.ConnectedSystemObjects.Where(o => o.Id == csoIds[0]).ExecuteDeleteAsync();
            await delete.SyncRules.Where(r => r.Id == ruleIds[1]).ExecuteDeleteAsync();
        }

        await using var read = NewContext();
        var remaining = await read.ExportRuleCoverages.AsNoTracking()
            .CountAsync(c => csoIds.Contains(c.ConnectedSystemObjectId));
        Assert.That(remaining, Is.Zero);
    }

    [Test]
    public async Task GetJoinedConnectedSystemObjectPageAsync_PagesJoinedAccountsInIdOrderAsync()
    {
        var (csoIds, ruleIds) = await SeedAsync(objects: 3, rules: 1);
        var mvoIds = await JoinAsync(csoIds.Take(2).ToList());
        int systemId, typeId;
        await using (var read = NewContext())
        {
            var rule = await read.SyncRules.AsNoTracking().SingleAsync(r => r.Id == ruleIds[0]);
            (systemId, typeId) = (rule.ConnectedSystemId, rule.ConnectedSystemObjectTypeId);
        }

        await using var context = NewContext();
        var sync = new PostgresDataRepository(context).Sync;
        var first = await sync.GetJoinedConnectedSystemObjectPageAsync(systemId, typeId, Guid.Empty, take: 1);
        var second = await sync.GetJoinedConnectedSystemObjectPageAsync(systemId, typeId, first[0].ConnectedSystemObjectId, take: 1);
        var third = await sync.GetJoinedConnectedSystemObjectPageAsync(systemId, typeId, second[0].ConnectedSystemObjectId, take: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Concat(second).ToList(), Is.EquivalentTo(csoIds.Take(2).Zip(mvoIds).ToList()),
                "each joined account once, with the Metaverse Object it is joined to");
            Assert.That(third, Is.Empty, "the unjoined account is not paged");
        }
    }

    [Test]
    public async Task MarkSyncRuleCoverageRecordedAsync_SetsTheColumnOnceAndLeavesLastUpdatedAloneAsync()
    {
        var (_, ruleIds) = await SeedAsync(objects: 0, rules: 1);
        var first = new DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc);

        await using (var write = NewContext())
        {
            var sync = new PostgresDataRepository(write).Sync;
            await sync.MarkSyncRuleCoverageRecordedAsync(ruleIds[0], first);
            await sync.MarkSyncRuleCoverageRecordedAsync(ruleIds[0], first.AddHours(1));
        }

        await using var read = NewContext();
        var rule = await read.SyncRules.AsNoTracking().SingleAsync(r => r.Id == ruleIds[0]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rule.CoverageRecordedAt?.ToUniversalTime(), Is.EqualTo(first));
            Assert.That(rule.LastUpdated, Is.Null, "recording the rule's coverage is not a change to its configuration");
        }
    }

    [Test]
    public async Task GetExportRuleCoveredValueCountsAsync_CountsTheValuesAndAccountsOfTheAttributesAskedAboutAsync()
    {
        var (csoIds, ruleIds) = await SeedAsync(objects: 3, rules: 1);
        int employeeTypeId, otherId;
        await using (var write = NewContext())
        {
            var csType = await write.ConnectedSystemObjects.Where(o => o.Id == csoIds[0]).Select(o => o.Type).SingleAsync();
            var employeeType = new ConnectedSystemObjectTypeAttribute { Name = "employeeType", Type = AttributeDataType.Text, ConnectedSystemObjectType = csType };
            var other = new ConnectedSystemObjectTypeAttribute { Name = "other", Type = AttributeDataType.Text, ConnectedSystemObjectType = csType };
            write.AddRange(employeeType, other);
            await write.SaveChangesAsync();
            (employeeTypeId, otherId) = (employeeType.Id, other.Id);

            ConnectedSystemObjectAttributeValue Value(Guid csoId, ConnectedSystemObjectTypeAttribute attribute, string text) => new()
            {
                Id = JIM.Models.Utility.TimeOrderedIds.New(), ConnectedSystemObject = write.ConnectedSystemObjects.Find(csoId)!,
                Attribute = attribute, AttributeId = attribute.Id, StringValue = text
            };
            write.AddRange(
                Value(csoIds[0], employeeType, "Manager"),
                Value(csoIds[1], employeeType, "Manager"),
                Value(csoIds[1], employeeType, "Director"),
                Value(csoIds[2], employeeType, "Manager"), // not covered
                Value(csoIds[0], other, "x"));            // not asked about
            await write.SaveChangesAsync();
            await new PostgresDataRepository(write).Sync.AddExportRuleCoveragesAsync(csoIds.Take(2)
                .Select(id => new ExportRuleCoverage { ConnectedSystemObjectId = id, SyncRuleId = ruleIds[0], Recorded = DateTime.UtcNow }).ToList());
        }

        await using var read = NewContext();
        var counts = await new PostgresDataRepository(read).Sync.GetExportRuleCoveredValueCountsAsync(ruleIds[0], [employeeTypeId]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(counts.Attributes, Is.EqualTo(new[] { (employeeTypeId, 3, 2) }), "three values on the two covered accounts");
            Assert.That(counts.AccountCount, Is.EqualTo(2));
            Assert.That(counts.Attributes.Select(a => a.AttributeId), Does.Not.Contain(otherId));
        }
    }

    [Test]
    public async Task GetExportRuleCoveredAccountPageAsync_PagesTheJoinedAccountsTheRuleCoversInIdOrderAsync()
    {
        var (csoIds, ruleIds) = await SeedAsync(objects: 3, rules: 1);
        var mvoIds = await JoinAsync(csoIds.Take(2).ToList());
        await using (var write = NewContext())
        {
            await new PostgresDataRepository(write).Sync.AddExportRuleCoveragesAsync(csoIds
                .Select(id => new ExportRuleCoverage { ConnectedSystemObjectId = id, SyncRuleId = ruleIds[0], Recorded = DateTime.UtcNow }).ToList());
        }

        await using var context = NewContext();
        var sync = new PostgresDataRepository(context).Sync;
        var first = await sync.GetExportRuleCoveredAccountPageAsync(ruleIds[0], Guid.Empty, take: 1);
        var second = await sync.GetExportRuleCoveredAccountPageAsync(ruleIds[0], first[0].ConnectedSystemObjectId, take: 1);
        var third = await sync.GetExportRuleCoveredAccountPageAsync(ruleIds[0], second[0].ConnectedSystemObjectId, take: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Concat(second).ToList(), Is.EquivalentTo(csoIds.Take(2).Zip(mvoIds).ToList()));
            Assert.That(third, Is.Empty, "an account no longer joined is left out");
        }
    }

    // -- Managed objects and the hand-over (#3293) -----------------------------------------------------------------------

    [Test]
    public async Task GetExportRuleManagedAccountPageAsync_PagesOnlyTheLiveObjectsTheRuleJoinedByProvisioningOrExportMatchingAsync()
    {
        var (csoIds, ruleIds) = await SeedAsync(objects: 6, rules: 2);
        var mvoIds = await JoinAsync(csoIds);
        await ManageAsync(csoIds[0], ruleIds[0], ConnectedSystemObjectJoinMethod.Provisioning, ConnectedSystemObjectJoinType.Provisioned);
        await ManageAsync(csoIds[1], ruleIds[0], ConnectedSystemObjectJoinMethod.ExportMatching, ConnectedSystemObjectJoinType.Joined);
        await ManageAsync(csoIds[2], ruleIds[0], ConnectedSystemObjectJoinMethod.InboundMatching, ConnectedSystemObjectJoinType.Joined);       // an import join
        await ManageAsync(csoIds[3], ruleIds[1], ConnectedSystemObjectJoinMethod.Provisioning, ConnectedSystemObjectJoinType.Provisioned);    // another rule's
        await ManageAsync(csoIds[4], ruleIds[0], ConnectedSystemObjectJoinMethod.Provisioning, ConnectedSystemObjectJoinType.Provisioned, ConnectedSystemObjectStatus.Obsolete);
        // csoIds[5] is managed by no rule.

        await using var context = NewContext();
        var sync = new PostgresDataRepository(context).Sync;
        var first = await sync.GetExportRuleManagedAccountPageAsync(ruleIds[0], Guid.Empty, take: 1);
        var second = await sync.GetExportRuleManagedAccountPageAsync(ruleIds[0], first[0].ConnectedSystemObjectId, take: 1);
        var third = await sync.GetExportRuleManagedAccountPageAsync(ruleIds[0], second[0].ConnectedSystemObjectId, take: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Concat(second).ToList(), Is.EquivalentTo(csoIds.Take(2).Zip(mvoIds).ToList()), "provisioned and export matched, each with its Metaverse Object");
            Assert.That(third, Is.Empty, "an import join, another rule's object, an obsolete one and an unmanaged one are left out");
            Assert.That(await sync.GetExportRuleManagedObjectCountAsync(ruleIds[0]), Is.EqualTo(2), "the page and the count agree");
        }
    }

    [Test]
    public async Task GetExportRuleManagedValueCountsAsync_CountsTheValuesAndObjectsOfTheManagedSetAsync()
    {
        var (csoIds, ruleIds) = await SeedAsync(objects: 3, rules: 1);
        await JoinAsync(csoIds);
        await ManageAsync(csoIds[0], ruleIds[0], ConnectedSystemObjectJoinMethod.Provisioning, ConnectedSystemObjectJoinType.Provisioned);
        await ManageAsync(csoIds[1], ruleIds[0], ConnectedSystemObjectJoinMethod.Provisioning, ConnectedSystemObjectJoinType.Provisioned);
        int attributeId;
        await using (var write = NewContext())
        {
            var csType = await write.ConnectedSystemObjects.Where(o => o.Id == csoIds[0]).Select(o => o.Type).SingleAsync();
            var attribute = new ConnectedSystemObjectTypeAttribute { Name = "employeeType", Type = AttributeDataType.Text, ConnectedSystemObjectType = csType };
            write.Add(attribute);
            await write.SaveChangesAsync();
            attributeId = attribute.Id;
            ConnectedSystemObjectAttributeValue Value(Guid csoId, string text) => new()
            {
                Id = JIM.Models.Utility.TimeOrderedIds.New(), ConnectedSystemObject = write.ConnectedSystemObjects.Find(csoId)!,
                Attribute = attribute, AttributeId = attribute.Id, StringValue = text
            };
            write.AddRange(Value(csoIds[0], "Manager"), Value(csoIds[1], "Manager"), Value(csoIds[1], "Director"), Value(csoIds[2], "Manager")); // csoIds[2] is not managed
            await write.SaveChangesAsync();
        }

        await using var read = NewContext();
        var counts = await new PostgresDataRepository(read).Sync.GetExportRuleManagedValueCountsAsync(ruleIds[0], [attributeId]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(counts.Attributes, Is.EqualTo(new[] { (attributeId, 3, 2) }));
            Assert.That(counts.AccountCount, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task CountAndPageExportRuleHandOversAsync_AgreeAndChooseTheLowestCoveringCandidateAsync()
    {
        var (csoIds, ruleIds) = await SeedAsync(objects: 4, rules: 3); // ruleIds[0] departs; [1] and [2] may take over
        var mvoIds = await JoinAsync(csoIds);
        foreach (var id in csoIds)
            await ManageAsync(id, ruleIds[0], ConnectedSystemObjectJoinMethod.Provisioning, ConnectedSystemObjectJoinType.Provisioned);
        await ManageAsync(csoIds[3], ruleIds[0], ConnectedSystemObjectJoinMethod.Provisioning, ConnectedSystemObjectJoinType.Provisioned, ConnectedSystemObjectStatus.Obsolete);
        await using (var write = NewContext())
        {
            await new PostgresDataRepository(write).Sync.AddExportRuleCoveragesAsync(
            [
                Cover(csoIds[0], ruleIds[1]), Cover(csoIds[0], ruleIds[2]), // both cover: the lower wins
                Cover(csoIds[1], ruleIds[2]),
                Cover(csoIds[3], ruleIds[1])                                // obsolete: never handed over
                // csoIds[2] is covered by nobody
            ]);
        }

        await using var context = NewContext();
        var sync = new PostgresDataRepository(context).Sync;
        var candidates = new[] { ruleIds[1], ruleIds[2] };
        var count = await sync.CountExportRuleHandOversAsync(ruleIds[0], candidates);
        var first = await sync.GetExportRuleHandOverPageAsync(ruleIds[0], candidates, Guid.Empty, take: 1);
        var second = await sync.GetExportRuleHandOverPageAsync(ruleIds[0], candidates, first[0].ConnectedSystemObjectId, take: 1);
        var third = await sync.GetExportRuleHandOverPageAsync(ruleIds[0], candidates, second[0].ConnectedSystemObjectId, take: 1);
        var onlyOne = await sync.CountExportRuleHandOversAsync(ruleIds[0], [ruleIds[1]]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(count, Is.EqualTo(2), "distinct objects, not (object, rule) pairs");
            Assert.That(first.Concat(second).ToList(), Is.EquivalentTo(new[] { (csoIds[0], mvoIds[0], ruleIds[1]), (csoIds[1], mvoIds[1], ruleIds[2]) }));
            Assert.That(third, Is.Empty);
            Assert.That(onlyOne, Is.EqualTo(1));
            Assert.That(await sync.CountExportRuleHandOversAsync(ruleIds[0], []), Is.Zero);
        }
    }

    [Test]
    public async Task HandOverExportRuleManagedObjectsAsync_RepointsTheJoinAndDropsTheNewManagersCoverageAsync()
    {
        var (csoIds, ruleIds) = await SeedAsync(objects: 3, rules: 3);
        var mvoIds = await JoinAsync(csoIds);
        foreach (var id in csoIds)
            await ManageAsync(id, ruleIds[0], ConnectedSystemObjectJoinMethod.Provisioning, ConnectedSystemObjectJoinType.Provisioned);
        await using (var write = NewContext())
        {
            await new PostgresDataRepository(write).Sync.AddExportRuleCoveragesAsync(
                [Cover(csoIds[0], ruleIds[1]), Cover(csoIds[0], ruleIds[2]), Cover(csoIds[1], ruleIds[2])]);
        }

        List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId, int SyncRuleId)> handedOver;
        await using (var write = NewContext())
        {
            var candidates = await write.SyncRules.AsNoTracking().Where(r => r.Id == ruleIds[1] || r.Id == ruleIds[2]).ToListAsync();
            handedOver = await new PostgresDataRepository(write).Sync.HandOverExportRuleManagedObjectsAsync(ruleIds[0], candidates);
        }

        await using var read = NewContext();
        var csos = await read.ConnectedSystemObjects.AsNoTracking().Where(o => csoIds.Contains(o.Id)).ToDictionaryAsync(o => o.Id);
        var coverage = await read.ExportRuleCoverages.AsNoTracking().Where(c => csoIds.Contains(c.ConnectedSystemObjectId))
            .Select(c => new { c.ConnectedSystemObjectId, c.SyncRuleId }).ToListAsync();
        var newManagerName = (await read.SyncRules.AsNoTracking().SingleAsync(r => r.Id == ruleIds[1])).Name;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(handedOver.OrderBy(h => h.ConnectedSystemObjectId).ToList(),
                Is.EqualTo(new[] { (csoIds[0], mvoIds[0], ruleIds[1]), (csoIds[1], mvoIds[1], ruleIds[2]) }.OrderBy(h => h.Item1).ToList()));
            Assert.That(csos[csoIds[0]].JoinSyncRuleId, Is.EqualTo(ruleIds[1]), "the lowest covering rule manages it now");
            Assert.That(csos[csoIds[0]].JoinSyncRuleName, Is.EqualTo(newManagerName));
            Assert.That(csos[csoIds[1]].JoinSyncRuleId, Is.EqualTo(ruleIds[2]));
            Assert.That(csos[csoIds[2]].JoinSyncRuleId, Is.EqualTo(ruleIds[0]), "nothing covers it, so it stays joined to the departing rule");
            Assert.That(csos[csoIds[0]].JoinMethod, Is.EqualTo(ConnectedSystemObjectJoinMethod.Provisioning), "how the object was joined is not rewritten");
            Assert.That(csos[csoIds[0]].MetaverseObjectId, Is.EqualTo(mvoIds[0]));
            Assert.That(coverage.Select(c => (c.ConnectedSystemObjectId, c.SyncRuleId)), Is.EquivalentTo(new[] { (csoIds[0], ruleIds[2]) }),
                "the new manager's own rows go; the other candidate's stays");
        }
    }

    [Test]
    public async Task HandOverExportRuleManagedObjectsAsync_ThenDeletingTheRuleThroughEf_KeepsTheHandOverOnTrackedObjectsAsync()
    {
        // The deletion that follows removes the rule through EF, whose client-side SetNull fix-up would overwrite the hand-over on a
        // tracked object still pointing at the departed rule. The raw write must fix tracked objects up, and detach the coverage it removed.
        var (csoIds, ruleIds) = await SeedAsync(objects: 1, rules: 2);
        await JoinAsync(csoIds);
        await ManageAsync(csoIds[0], ruleIds[0], ConnectedSystemObjectJoinMethod.Provisioning, ConnectedSystemObjectJoinType.Provisioned);
        await using (var write = NewContext())
            await new PostgresDataRepository(write).Sync.AddExportRuleCoveragesAsync([Cover(csoIds[0], ruleIds[1])]);

        await using (var worker = NewContext())
        {
            worker.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            var trackedCso = await worker.ConnectedSystemObjects.SingleAsync(o => o.Id == csoIds[0]);
            var trackedCoverage = await worker.ExportRuleCoverages.SingleAsync(c => c.ConnectedSystemObjectId == csoIds[0]);
            var departing = await worker.SyncRules.SingleAsync(r => r.Id == ruleIds[0]);
            var candidate = await worker.SyncRules.AsNoTracking().SingleAsync(r => r.Id == ruleIds[1]);

            await new PostgresDataRepository(worker).Sync.HandOverExportRuleManagedObjectsAsync(ruleIds[0], [candidate]);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(trackedCso.JoinSyncRuleId, Is.EqualTo(ruleIds[1]), "the tracked object is fixed up");
                Assert.That(trackedCso.JoinSyncRuleName, Is.EqualTo(candidate.Name));
                Assert.That(worker.Entry(trackedCoverage).State, Is.EqualTo(EntityState.Detached), "the removed coverage row is detached");
            }

            worker.SyncRules.Remove(departing);
            await worker.SaveChangesAsync();
        }

        await using var read = NewContext();
        var cso = await read.ConnectedSystemObjects.AsNoTracking().SingleAsync(o => o.Id == csoIds[0]);
        Assert.That(cso.JoinSyncRuleId, Is.EqualTo(ruleIds[1]), "deleting the departed rule left the hand-over in place");
    }

    private static ExportRuleCoverage Cover(Guid csoId, int ruleId) => new() { ConnectedSystemObjectId = csoId, SyncRuleId = ruleId, Recorded = DateTime.UtcNow };

    private async Task ManageAsync(Guid csoId, int ruleId, ConnectedSystemObjectJoinMethod method, ConnectedSystemObjectJoinType joinType,
        ConnectedSystemObjectStatus status = ConnectedSystemObjectStatus.Normal)
    {
        await using var context = NewContext();
        var name = (await context.SyncRules.AsNoTracking().SingleAsync(r => r.Id == ruleId)).Name;
        await context.ConnectedSystemObjects.Where(o => o.Id == csoId).ExecuteUpdateAsync(setters => setters
            .SetProperty(o => o.JoinSyncRuleId, ruleId)
            .SetProperty(o => o.JoinSyncRuleName, name)
            .SetProperty(o => o.JoinMethod, method)
            .SetProperty(o => o.JoinType, joinType)
            .SetProperty(o => o.Status, status));
    }

    public enum JoinBreakPath { JoinStateFlush, Disconnect, MetaverseObjectDeletion }

    [TestCase(JoinBreakPath.JoinStateFlush)]
    [TestCase(JoinBreakPath.Disconnect)]
    [TestCase(JoinBreakPath.MetaverseObjectDeletion)]
    public async Task BreakingTheJoin_ClearsTheAccountsCoverageInTheSameWriteAsync(JoinBreakPath path)
    {
        // #3170: a coverage row never outlives the join it was recorded under. The joined account at index 0 loses its join by
        // the path under test; the one at index 1 stays joined and keeps its row.
        var (csoIds, ruleIds) = await SeedAsync(objects: 2, rules: 1);
        var mvoIds = await JoinAsync(csoIds);
        await using (var write = NewContext())
        {
            await new PostgresDataRepository(write).Sync.AddExportRuleCoveragesAsync(csoIds
                .Select(id => new ExportRuleCoverage { ConnectedSystemObjectId = id, SyncRuleId = ruleIds[0], Recorded = DateTime.UtcNow }).ToList());
        }

        await using (var context = NewContext())
        {
            var sync = new PostgresDataRepository(context).Sync;
            switch (path)
            {
                case JoinBreakPath.JoinStateFlush:
                    var cso = await context.ConnectedSystemObjects.AsNoTracking().SingleAsync(o => o.Id == csoIds[0]);
                    cso.MetaverseObjectId = null;
                    cso.MetaverseObject = null;
                    cso.ClearJoinRecord();
                    await sync.UpdateConnectedSystemObjectJoinStatesAsync([cso]);
                    break;
                case JoinBreakPath.Disconnect:
                    await sync.DisconnectConnectedSystemObjectsAsync([csoIds[0]]);
                    break;
                default:
                    var mvo = await context.MetaverseObjects.SingleAsync(o => o.Id == mvoIds[0]);
                    await sync.DeleteMetaverseObjectsAsync([mvo]);
                    break;
            }
        }

        await using var read = NewContext();
        var remaining = await read.ExportRuleCoverages.AsNoTracking().Where(c => csoIds.Contains(c.ConnectedSystemObjectId))
            .Select(c => c.ConnectedSystemObjectId).ToListAsync();
        Assert.That(remaining, Is.EqualTo(new[] { csoIds[1] }), "only the account that is still joined keeps its coverage");
    }

    private async Task<List<Guid>> JoinAsync(List<Guid> csoIds)
    {
        await using var context = NewContext();
        var mvType = await context.MetaverseObjectTypes.OrderByDescending(t => t.Id).FirstAsync();
        var mvos = csoIds.Select(_ => new MetaverseObject { Id = JIM.Models.Utility.TimeOrderedIds.New(), Type = mvType, Created = DateTime.UtcNow }).ToList();
        context.MetaverseObjects.AddRange(mvos);
        await context.SaveChangesAsync();
        foreach (var (csoId, mvo) in csoIds.Zip(mvos))
            await context.ConnectedSystemObjects.Where(o => o.Id == csoId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(o => o.MetaverseObjectId, mvo.Id));
        return mvos.Select(mvo => mvo.Id).ToList();
    }

    private async Task<(List<Guid> CsoIds, List<int> RuleIds)> SeedAsync(int objects, int rules)
    {
        await using var seed = NewContext();
        var connectorDefinition = new ConnectorDefinition { Name = $"Test Connector {Guid.NewGuid():N}", BuiltIn = true };
        var system = new ConnectedSystem { Name = $"Test System {Guid.NewGuid():N}", ConnectorDefinition = connectorDefinition };
        var csType = new ConnectedSystemObjectType { Name = "user", ConnectedSystem = system, Selected = true };
        var mvType = new MetaverseObjectType { Name = $"Person {Guid.NewGuid():N}", PluralName = $"People {Guid.NewGuid():N}" };
        seed.AddRange(connectorDefinition, system, csType, mvType);

        var syncRules = Enumerable.Range(1, rules).Select(i => new SyncRule
        {
            Name = $"Export Rule {i} {Guid.NewGuid():N}",
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            ConnectedSystem = system,
            ConnectedSystemObjectType = csType,
            MetaverseObjectType = mvType
        }).ToList();
        seed.SyncRules.AddRange(syncRules);

        var csos = Enumerable.Range(1, objects).Select(_ => new ConnectedSystemObject
        {
            Id = JIM.Models.Utility.TimeOrderedIds.New(),
            ConnectedSystem = system,
            Type = csType,
            Status = ConnectedSystemObjectStatus.Normal,
            JoinType = ConnectedSystemObjectJoinType.NotJoined,
            Created = DateTime.UtcNow
        }).ToList();
        seed.ConnectedSystemObjects.AddRange(csos);
        await seed.SaveChangesAsync();

        return (csos.Select(o => o.Id).ToList(), syncRules.Select(r => r.Id).ToList());
    }
}
