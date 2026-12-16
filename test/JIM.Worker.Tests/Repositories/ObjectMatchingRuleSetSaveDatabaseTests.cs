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
/// Real-PostgreSQL cover for saving the Simple mode Object Matching Rules of Connected System Object Types as sets
/// (<c>SaveObjectMatchingRuleSetsAsync</c>, #3145).
/// <para>
/// JIM.Web loads the rules untracked, with their Object Type, Metaverse attribute and source attribute navigations
/// populated, edits them in memory and saves them on another context. Only a real provider on a NoTracking context can
/// show that such a save does not try to insert those navigations again, that the rules and their sources are written
/// as they were given, and that a failure part way leaves the database exactly as it was.
/// </para>
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class ObjectMatchingRuleSetSaveDatabaseTests
{
    private string _connectionString = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        TestUtilities.SetEnvironmentVariables();

        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL matching-rule set save tests.");

        var host = Environment.GetEnvironmentVariable("JIM_TEST_RESET_HOST") ?? "localhost";
        var user = Environment.GetEnvironmentVariable("JIM_TEST_RESET_USER") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PASSWORD") ?? "postgres";
        var port = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PORT") ?? "5432";
        _connectionString = $"Host={host};Port={port};Database={dbName};Username={user};Password={pass}";

        using var ctx = NewContext();
        ctx.Database.Migrate();
    }

    /// <summary>A context configured as JIM.Web's is: NoTracking.</summary>
    private JimDbContext NewContext() => new(new DbContextOptionsBuilder<JimDbContext>()
        .UseNpgsql(_connectionString)
        .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
        .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
        .Options);

    private sealed record SeededType(int ObjectTypeId, int EmployeeIdAttributeId, int MailAttributeId, List<int> RuleIds);

    private sealed record Seeded(int ConnectedSystemId, int MetaverseObjectTypeId, int TargetAttributeId, List<SeededType> ObjectTypes);

    /// <summary>
    /// A Connected System with <paramref name="objectTypeCount"/> Object Types, each holding three rules in order: the
    /// first matches employeeId, the second mail, the third employeeId case sensitively.
    /// </summary>
    private async Task<Seeded> SeedAsync(int objectTypeCount = 1)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        await using var ctx = NewContext();

        var definition = new ConnectorDefinition { Name = $"omr-set-def-{suffix}" };
        ctx.ConnectorDefinitions.Add(definition);
        await ctx.SaveChangesAsync();

        var system = new ConnectedSystem { Name = $"omr-set-system-{suffix}", ConnectorDefinitionId = definition.Id };
        ctx.ConnectedSystems.Add(system);
        await ctx.SaveChangesAsync();

        var target = new MetaverseAttribute { Name = $"omr-set-target-{suffix}", Type = AttributeDataType.Text };
        var mvoType = new MetaverseObjectType { Name = $"omr-set-person-{suffix}", PluralName = $"omr-set-people-{suffix}", Attributes = [target] };
        ctx.MetaverseObjectTypes.Add(mvoType);
        await ctx.SaveChangesAsync();

        var types = new List<SeededType>();
        for (var i = 0; i < objectTypeCount; i++)
        {
            var objectType = new ConnectedSystemObjectType { ConnectedSystemId = system.Id, Name = $"type-{i}", Selected = true };
            ctx.ConnectedSystemObjectTypes.Add(objectType);
            await ctx.SaveChangesAsync();

            var employeeId = new ConnectedSystemObjectTypeAttribute { ConnectedSystemObjectType = objectType, Name = "employeeId", Type = AttributeDataType.Text, Selected = true };
            var mail = new ConnectedSystemObjectTypeAttribute { ConnectedSystemObjectType = objectType, Name = "mail", Type = AttributeDataType.Text, Selected = true };
            ctx.ConnectedSystemAttributes.AddRange(employeeId, mail);
            await ctx.SaveChangesAsync();

            var rules = new[]
            {
                NewStoredRule(objectType.Id, mvoType.Id, target.Id, 0, employeeId.Id, caseSensitive: false),
                NewStoredRule(objectType.Id, mvoType.Id, target.Id, 1, mail.Id, caseSensitive: false),
                NewStoredRule(objectType.Id, mvoType.Id, target.Id, 2, employeeId.Id, caseSensitive: true)
            };
            ctx.ObjectMatchingRules.AddRange(rules);
            await ctx.SaveChangesAsync();

            types.Add(new SeededType(objectType.Id, employeeId.Id, mail.Id, rules.Select(r => r.Id).ToList()));
        }

        return new Seeded(system.Id, mvoType.Id, target.Id, types);
    }

    private static ObjectMatchingRule NewStoredRule(int objectTypeId, int metaverseObjectTypeId, int targetId, int order, int attributeId, bool caseSensitive) => new()
    {
        Order = order,
        ConnectedSystemObjectTypeId = objectTypeId,
        MetaverseObjectTypeId = metaverseObjectTypeId,
        TargetMetaverseAttributeId = targetId,
        CaseSensitive = caseSensitive,
        Sources = [new ObjectMatchingRuleSource { Order = 0, ConnectedSystemAttributeId = attributeId }]
    };

    /// <summary>The Connected System's Object Types with their rules, loaded untracked as JIM.Web loads them.</summary>
    private async Task<List<ConnectedSystemObjectType>> LoadObjectTypesAsync(Seeded seeded)
    {
        await using var ctx = NewContext();
        var repository = new PostgresDataRepository(ctx);
        return await repository.ConnectedSystems.GetObjectTypesAsync(seeded.ConnectedSystemId);
    }

    /// <summary>Saves on a context of its own, as JIM.Web does after the load's scope has ended.</summary>
    private async Task SaveAsync(params ObjectMatchingRuleSet[] sets)
    {
        await using var ctx = NewContext();
        var repository = new PostgresDataRepository(ctx);
        await repository.ConnectedSystems.SaveObjectMatchingRuleSetsAsync(sets);
    }

    private async Task<List<ObjectMatchingRule>> ReadRulesAsync(int objectTypeId)
    {
        await using var ctx = NewContext();
        return await ctx.ObjectMatchingRules.Include(r => r.Sources)
            .Where(r => r.ConnectedSystemObjectTypeId == objectTypeId)
            .OrderBy(r => r.Order)
            .ToListAsync();
    }

    private static ObjectMatchingRuleSet SetOf(ConnectedSystemObjectType objectType, IEnumerable<ObjectMatchingRule> rules)
    {
        var list = rules.ToList();
        for (var i = 0; i < list.Count; i++)
            list[i].Order = i;
        return new ObjectMatchingRuleSet { ConnectedSystemObjectTypeId = objectType.Id, Rules = list };
    }

    /// <summary>A new rule carrying the navigations the portal would have loaded, to prove none are inserted again.</summary>
    private static ObjectMatchingRule NewRuleWithNavigations(ConnectedSystemObjectType objectType, ObjectMatchingRule modelOn, int attributeId) => new()
    {
        ConnectedSystemObjectTypeId = objectType.Id,
        ConnectedSystemObjectType = objectType,
        MetaverseObjectTypeId = modelOn.MetaverseObjectTypeId,
        MetaverseObjectType = modelOn.MetaverseObjectType,
        TargetMetaverseAttributeId = modelOn.TargetMetaverseAttributeId,
        TargetMetaverseAttribute = modelOn.TargetMetaverseAttribute,
        Sources =
        [
            new ObjectMatchingRuleSource
            {
                Order = 0,
                ConnectedSystemAttributeId = attributeId,
                ConnectedSystemAttribute = objectType.Attributes.Single(a => a.Id == attributeId)
            }
        ]
    };

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_AddDeleteReorderAndToggleInOneCall_RoundTripsOnAFreshContextAsync()
    {
        var seeded = await SeedAsync();
        var type = seeded.ObjectTypes.Single();
        var objectType = (await LoadObjectTypesAsync(seeded)).Single();
        var first = objectType.ObjectMatchingRules.Single(r => r.Id == type.RuleIds[0]);
        var second = objectType.ObjectMatchingRules.Single(r => r.Id == type.RuleIds[1]);
        var third = objectType.ObjectMatchingRules.Single(r => r.Id == type.RuleIds[2]);
        var firstSourceId = first.Sources.Single().Id;
        var thirdSourceId = third.Sources.Single().Id;

        // The second rule is deleted, the third moves to the front, the first is toggled and moves to the end, and a
        // new rule goes between them.
        first.CaseSensitive = true;
        var added = NewRuleWithNavigations(objectType, first, type.MailAttributeId);

        await SaveAsync(SetOf(objectType, [third, added, first]));

        var saved = await ReadRulesAsync(type.ObjectTypeId);
        var savedIds = await ReadRuleIdsAsync(type.ObjectTypeId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved, Has.Count.EqualTo(3));
            Assert.That(saved.Select(r => r.Order), Is.EqualTo(new[] { 0, 1, 2 }));
            Assert.That(saved[0].Id, Is.EqualTo(third.Id), "a kept rule keeps its id");
            Assert.That(saved[2].Id, Is.EqualTo(first.Id), "a kept rule keeps its id");
            Assert.That(saved[1].Id, Is.Not.AnyOf(type.RuleIds), "the new rule has an id of its own");
            Assert.That(savedIds, Does.Not.Contain(second.Id), "the rule the set no longer holds is gone");
            Assert.That(saved[2].CaseSensitive, Is.True, "the toggle was saved");
            Assert.That(saved[0].CaseSensitive, Is.True);
            Assert.That(saved[0].Sources.Select(s => s.Id), Is.EqualTo(new[] { thirdSourceId }), "a kept rule's source is untouched");
            Assert.That(saved[2].Sources.Select(s => s.Id), Is.EqualTo(new[] { firstSourceId }));
            Assert.That(saved[1].Sources.Select(s => s.ConnectedSystemAttributeId), Is.EqualTo(new int?[] { type.MailAttributeId }), "the new rule's source was inserted");
            Assert.That(saved.SelectMany(r => r.Sources).Select(s => s.ObjectMatchingRuleId), Is.EquivalentTo(saved.Select(r => r.Id)));
        }

        await using var assertCtx = NewContext();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await assertCtx.ObjectMatchingRuleSources.CountAsync(s => s.ObjectMatchingRuleId == second.Id), Is.Zero,
                "the removed rule's source went with it");
            Assert.That(await assertCtx.ConnectedSystemObjectTypes.CountAsync(t => t.ConnectedSystemId == seeded.ConnectedSystemId), Is.EqualTo(1),
                "the Object Type was not inserted again");
            Assert.That(await assertCtx.ConnectedSystemAttributes.CountAsync(a => a.ConnectedSystemObjectType.Id == type.ObjectTypeId), Is.EqualTo(2),
                "the attributes were not inserted again");
            Assert.That(await assertCtx.MetaverseAttributes.CountAsync(a => a.Id == seeded.TargetAttributeId), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_SourceEditedOnAKeptRule_ReplacesTheSourceAsASetAsync()
    {
        var seeded = await SeedAsync();
        var type = seeded.ObjectTypes.Single();
        var objectType = (await LoadObjectTypesAsync(seeded)).Single();
        var rules = objectType.ObjectMatchingRules.OrderBy(r => r.Order).ToList();
        rules[0].Sources.Clear();
        rules[0].Sources.Add(new ObjectMatchingRuleSource { Order = 0, Expression = "Trim(cs[\"employeeId\"])" });

        await SaveAsync(SetOf(objectType, rules));

        var saved = await ReadRulesAsync(type.ObjectTypeId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved[0].Sources, Has.Count.EqualTo(1));
            Assert.That(saved[0].Sources[0].Expression, Is.EqualTo("Trim(cs[\"employeeId\"])"));
            Assert.That(saved[0].Sources[0].ConnectedSystemAttributeId, Is.Null, "the attribute source it replaced is gone");
        }
    }

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_TwoObjectTypesInOneCall_SavesBothAsync()
    {
        var seeded = await SeedAsync(objectTypeCount: 2);
        var objectTypes = (await LoadObjectTypesAsync(seeded)).OrderBy(t => t.Name).ToList();
        var typeA = objectTypes[0];
        var typeB = objectTypes[1];
        var rulesA = typeA.ObjectMatchingRules.OrderBy(r => r.Order).ToList();
        var rulesB = typeB.ObjectMatchingRules.OrderBy(r => r.Order).ToList();

        // Type A reverses its rules; type B drops its first and gains one.
        rulesA.Reverse();
        var added = NewRuleWithNavigations(typeB, rulesB[0], seeded.ObjectTypes[1].MailAttributeId);
        var keptB = new List<ObjectMatchingRule> { rulesB[1], rulesB[2], added };

        await SaveAsync(SetOf(typeA, rulesA), SetOf(typeB, keptB));

        var savedA = await ReadRulesAsync(typeA.Id);
        var savedB = await ReadRulesAsync(typeB.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(savedA.Select(r => r.Id), Is.EqualTo(rulesA.Select(r => r.Id)));
            Assert.That(savedA.Select(r => r.Order), Is.EqualTo(new[] { 0, 1, 2 }));
            Assert.That(savedB.Select(r => r.Id).Take(2), Is.EqualTo(new[] { rulesB[1].Id, rulesB[2].Id }));
            Assert.That(savedB, Has.Count.EqualTo(3));
            Assert.That(savedB.Select(r => r.Id), Does.Not.Contain(rulesB[0].Id));
            Assert.That(savedB.All(r => r.ConnectedSystemObjectTypeId == typeB.Id), Is.True);
        }
    }

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_OneNewRuleViolatesAForeignKey_LeavesTheDatabaseExactlyAsItWasAsync()
    {
        var seeded = await SeedAsync(objectTypeCount: 2);
        var before = await SnapshotAsync(seeded);
        var objectTypes = (await LoadObjectTypesAsync(seeded)).OrderBy(t => t.Name).ToList();
        var typeA = objectTypes[0];
        var typeB = objectTypes[1];
        var rulesA = typeA.ObjectMatchingRules.OrderBy(r => r.Order).ToList();
        var rulesB = typeB.ObjectMatchingRules.OrderBy(r => r.Order).ToList();

        // Type A would be reordered, changed and lose a rule; type B's new rule names a Metaverse attribute that does not
        // exist, so the insert fails after type A's changes were staged.
        rulesA.Reverse();
        rulesA[0].CaseSensitive = !rulesA[0].CaseSensitive;
        var kept = new List<ObjectMatchingRule> { rulesA[0], rulesA[1] };
        var poisoned = NewRuleWithNavigations(typeB, rulesB[0], seeded.ObjectTypes[1].MailAttributeId);
        poisoned.TargetMetaverseAttributeId = 987654321;
        poisoned.TargetMetaverseAttribute = null;

        Assert.That(async () => await SaveAsync(SetOf(typeA, kept), SetOf(typeB, [.. rulesB, poisoned])),
            Throws.InstanceOf<DbUpdateException>());

        var after = await SnapshotAsync(seeded);
        Assert.That(after, Is.EqualTo(before), "nothing was written: not the reorder, the toggle, the removal or the other Object Type's rules");
    }

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_RuleNotStoredOnItsObjectType_IsRefusedAndWritesNothingAsync()
    {
        var seeded = await SeedAsync(objectTypeCount: 2);
        var before = await SnapshotAsync(seeded);
        var objectTypes = (await LoadObjectTypesAsync(seeded)).OrderBy(t => t.Name).ToList();
        var typeA = objectTypes[0];
        var foreignRule = objectTypes[1].ObjectMatchingRules.First();
        foreignRule.ConnectedSystemObjectTypeId = null; // as if the caller only knew its id, which is stored on the other Object Type

        Assert.That(async () => await SaveAsync(SetOf(typeA, [foreignRule])),
            Throws.TypeOf<InvalidDataException>().And.Message.Contains(foreignRule.Id.ToString()));

        Assert.That(await SnapshotAsync(seeded), Is.EqualTo(before));
    }

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_RemovedRule_DeletesItsConfigurationTestCasesLikeASingleDeletionAsync()
    {
        // The foreign key from a configuration test case to its rule cascades, so removing a rule through a set does what
        // deleting it on its own does.
        var seeded = await SeedAsync();
        var type = seeded.ObjectTypes.Single();
        var objectType = (await LoadObjectTypesAsync(seeded)).Single();
        var rules = objectType.ObjectMatchingRules.OrderBy(r => r.Order).ToList();
        int testCaseId;
        await using (var ctx = NewContext())
        {
            var testCase = new ConfigurationTestCase
            {
                Name = $"omr-set-case-{Guid.NewGuid():N}",
                Kind = ConfigurationTestCaseKind.ObjectMatchingRule,
                ObjectMatchingRuleId = rules[1].Id
            };
            ctx.ConfigurationTestCases.Add(testCase);
            await ctx.SaveChangesAsync();
            testCaseId = testCase.Id;
        }

        await SaveAsync(SetOf(objectType, [rules[0], rules[2]]));

        await using var assertCtx = NewContext();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await assertCtx.ConfigurationTestCases.CountAsync(c => c.Id == testCaseId), Is.Zero);
            Assert.That(await assertCtx.ObjectMatchingRules.CountAsync(r => r.ConnectedSystemObjectTypeId == type.ObjectTypeId), Is.EqualTo(2));
        }
    }

    private async Task<List<int>> ReadRuleIdsAsync(int objectTypeId)
    {
        await using var ctx = NewContext();
        return await ctx.ObjectMatchingRules.Where(r => r.ConnectedSystemObjectTypeId == objectTypeId).Select(r => r.Id).ToListAsync();
    }

    /// <summary>Every rule and source of the Connected System, flattened to comparable text.</summary>
    private async Task<List<string>> SnapshotAsync(Seeded seeded)
    {
        await using var ctx = NewContext();
        var typeIds = seeded.ObjectTypes.Select(t => t.ObjectTypeId).ToList();
        var rules = await ctx.ObjectMatchingRules.Include(r => r.Sources)
            .Where(r => r.ConnectedSystemObjectTypeId != null && typeIds.Contains(r.ConnectedSystemObjectTypeId.Value))
            .OrderBy(r => r.Id)
            .ToListAsync();
        return rules
            .Select(r => $"rule {r.Id} type {r.ConnectedSystemObjectTypeId} order {r.Order} cs {r.CaseSensitive} mvt {r.MetaverseObjectTypeId} target {r.TargetMetaverseAttributeId} " +
                         $"sources [{string.Join(";", r.Sources.OrderBy(s => s.Id).Select(s => $"{s.Id}:{s.Order}:{s.ConnectedSystemAttributeId}:{s.Expression}"))}]")
            .ToList();
    }
}
