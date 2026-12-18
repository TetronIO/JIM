// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.PostgresData;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Repositories;

/// <summary>
/// Real-PostgreSQL check that the join-break decision (#3170) reads only the attribute values a scoped import rule's
/// criteria compare, decides from the database whatever the account instance it is handed holds, and tracks nothing on the
/// context. The in-memory store cannot see which rows a query reads or what the change tracker holds.
/// Opt-in via JIM_TEST_RESET_*; ignored when absent.
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class ExportJoinBreakEvaluatorDatabaseTests
{
    private string _connectionString = null!;

    private JimDbContext NewContext(bool trackAll = false)
    {
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        var context = new JimDbContext(options);
        if (trackAll)
            context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        return context;
    }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL join break evaluator tests.");

        var host = Environment.GetEnvironmentVariable("JIM_TEST_RESET_HOST") ?? "localhost";
        var user = Environment.GetEnvironmentVariable("JIM_TEST_RESET_USER") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PASSWORD") ?? "postgres";
        var port = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PORT") ?? "5432";
        _connectionString = $"Host={host};Port={port};Database={dbName};Username={user};Password={pass}";

        using var ctx = NewContext();
        ctx.Database.Migrate();
    }

    [Test]
    public async Task DecideAsync_ScopedImportRule_DecidesFromTheDatabaseAndReadsOnlyTheCriteriaAttributeAsync()
    {
        var (inScope, outOfScope, otherAttributeId) = await SeedAsync();

        // The accounts are handed over with no values loaded, as the Disable completion and the scope exit hold them.
        await using var context = NewContext(trackAll: true);
        var accounts = await context.ConnectedSystemObjects.Include(o => o.Type).Where(o => o.Id == inScope || o.Id == outOfScope).ToListAsync();
        Assert.That(accounts.All(a => a.AttributeValues.Count == 0), Is.True, "arrange: no values are loaded on the instances");
        var trackedValuesBefore = context.ChangeTracker.Entries<ConnectedSystemObjectAttributeValue>().Count();

        var evaluator = new ExportJoinBreakEvaluator(new PostgresDataRepository(context).Sync, new ScopingEvaluationServer());
        var decisions = await evaluator.DecideAsync(accounts);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decisions[inScope].Outcome, Is.EqualTo(ExportJoinBreakOutcome.KeptByImportRule), "the account whose value is in the rule's scope is kept");
            Assert.That(decisions[outOfScope].Outcome, Is.EqualTo(ExportJoinBreakOutcome.BreakJoin), "the account whose value is out of the rule's scope is not");
            Assert.That(context.ChangeTracker.Entries<ConnectedSystemObjectAttributeValue>().Count(), Is.EqualTo(trackedValuesBefore),
                "no value was attached to the context");
            Assert.That(accounts.All(a => a.AttributeValues.Count == 0), Is.True, "and none to the accounts the caller holds");
        }

        // The read is narrow: the account also holds a value for an attribute no criterion compares, and the read returns only the compared one.
        var narrow = await new PostgresDataRepository(NewContext()).Sync.GetConnectedSystemObjectAttributeValuesAsync([inScope], [otherAttributeId]);
        var whole = await new PostgresDataRepository(NewContext()).Sync.GetConnectedSystemObjectAttributeValuesAsync([inScope], null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(narrow.Select(v => v.AttributeId).Distinct(), Is.EqualTo(new[] { otherAttributeId }));
            Assert.That(whole.Select(v => v.AttributeId).Distinct().Count(), Is.EqualTo(2), "a null attribute list reads every attribute");
        }
    }

    private async Task<(Guid InScope, Guid OutOfScope, int OtherAttributeId)> SeedAsync()
    {
        await using var seed = NewContext();
        var connectorDefinition = new ConnectorDefinition { Name = $"Test Connector {Guid.NewGuid():N}", BuiltIn = true };
        var system = new ConnectedSystem { Name = $"Test System {Guid.NewGuid():N}", ConnectorDefinition = connectorDefinition };
        var csType = new ConnectedSystemObjectType { Name = "user", ConnectedSystem = system, Selected = true };
        var department = new ConnectedSystemObjectTypeAttribute { Name = "dept", ConnectedSystemObjectType = csType, Type = AttributeDataType.Text, Selected = true };
        var title = new ConnectedSystemObjectTypeAttribute { Name = "title", ConnectedSystemObjectType = csType, Type = AttributeDataType.Text, Selected = true };
        csType.Attributes.AddRange([department, title]);
        var mvType = new MetaverseObjectType { Name = $"Person {Guid.NewGuid():N}", PluralName = $"People {Guid.NewGuid():N}" };
        var mvo = new MetaverseObject { Type = mvType };
        var mvo2 = new MetaverseObject { Type = mvType };
        seed.AddRange(connectorDefinition, system, csType, mvType, mvo, mvo2);

        seed.SyncRules.Add(new SyncRule
        {
            Name = $"Import {Guid.NewGuid():N}",
            Direction = SyncRuleDirection.Import,
            Enabled = true,
            ConnectedSystem = system,
            ConnectedSystemObjectType = csType,
            MetaverseObjectType = mvType,
            ObjectScopingCriteriaGroups =
            [
                new SyncRuleScopingCriteriaGroup
                {
                    Type = SearchGroupType.All,
                    Criteria = [new SyncRuleScopingCriteria { ConnectedSystemAttribute = department, ComparisonType = SearchComparisonType.Equals, StringValue = "Sales", CaseSensitive = true }]
                }
            ]
        });

        ConnectedSystemObject Account(MetaverseObject owner, string departmentValue)
        {
            var cso = new ConnectedSystemObject
            {
                Id = JIM.Models.Utility.TimeOrderedIds.New(),
                ConnectedSystem = system,
                Type = csType,
                Status = ConnectedSystemObjectStatus.Normal,
                MetaverseObject = owner,
                Created = DateTime.UtcNow
            };
            cso.RecordJoin(ConnectedSystemObjectJoinMethod.InboundMatching, null, DateTime.UtcNow);
            cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { ConnectedSystemObject = cso, Attribute = department, StringValue = departmentValue });
            cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { ConnectedSystemObject = cso, Attribute = title, StringValue = "Engineer" });
            return cso;
        }

        var inScope = Account(mvo, "Sales");
        var outOfScope = Account(mvo2, "Marketing");
        seed.ConnectedSystemObjects.AddRange(inScope, outOfScope);
        await seed.SaveChangesAsync();
        return (inScope.Id, outOfScope.Id, department.Id);
    }
}
