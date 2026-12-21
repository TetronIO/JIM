// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Connectors;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.PostgresData;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Real-PostgreSQL verification of the upgrade step that carries the LDAP Connector's withdrawn Delete Behaviour =
/// Disable over to export Synchronisation Rules, run as the first upgraded startup runs it: before the Connector
/// Definition sync deletes the setting and, by cascade, its values. The mock-based <see cref="LdapDeleteBehaviourUpgradeTests"/>
/// covers the decisions; this covers the tracked rule save, the set-based Pending Export update and the ordering
/// against the definition sync, which only a real database shows.
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class LdapDeleteBehaviourUpgradeDatabaseTests
{
    private string _connectionString = null!;

    // TrackAll, as JIM.Worker configures it: the worker is the only host that seeds.
    private JimDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.TrackAll)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        return new JimDbContext(options);
    }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL LDAP Delete Behaviour upgrade tests.");

        TestUtilities.SetEnvironmentVariables();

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

    [Test]
    public async Task FirstUpgradedStartup_DisablingSystemsRulesAndQueuedDeletesBecomeDisable_AndTheSettingGoesAsync()
    {
        var seeded = await SeedV100DatabaseAsync();

        await StartUpAsync();

        await using (var ctx = NewContext())
        {
            var actions = await ctx.SyncRules.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.OutboundDeprovisionAction);
            Assert.That(actions[seeded.DisablingDeleteRuleId], Is.EqualTo(OutboundDeprovisionAction.Disable),
                "the disabling system's Delete rule must now disable");
            Assert.That(actions[seeded.DisablingDisconnectRuleId], Is.EqualTo(OutboundDeprovisionAction.Disconnect));
            Assert.That(actions[seeded.DeletingDeleteRuleId], Is.EqualTo(OutboundDeprovisionAction.Delete),
                "a system that deleted in v1.0.0 goes on deleting");

            var changeTypes = await ctx.PendingExports.AsNoTracking().ToDictionaryAsync(pe => pe.Id, pe => pe.ChangeType);
            Assert.That(changeTypes[seeded.DisablingQueuedDeleteId], Is.EqualTo(PendingExportChangeType.Disable));
            Assert.That(changeTypes[seeded.DisablingQueuedUpdateId], Is.EqualTo(PendingExportChangeType.Update));
            Assert.That(changeTypes[seeded.DeletingQueuedDeleteId], Is.EqualTo(PendingExportChangeType.Delete));

            Assert.That(await ctx.ConnectorDefinitionSettings.AnyAsync(s => s.Name == "Delete Behaviour"), Is.False,
                "the definition sync still withdraws Delete Behaviour, after the conversion has read it");

            // #3355: Directory C disabled through loginDisabled, which carries into the override with TRUE; Directory A's
            // userAccountControl, whose disable bit the built-in method sets, is cleared, as is Directory B's unused value.
            var settings = await ctx.ConnectedSystemSettingValues.AsNoTracking()
                .Where(v => (v.Setting.Name == "Disable Attribute" || v.Setting.Name == "Disable Value"))
                .Select(v => new { ConnectedSystemId = v.ConnectedSystem.Id, Name = v.Setting.Name, v.StringValue })
                .ToListAsync();
            string? Value(int systemId, string name) => settings.SingleOrDefault(s => s.ConnectedSystemId == systemId && s.Name == name)?.StringValue;
            Assert.That(Value(seeded.DirectoryCId, "Disable Attribute"), Is.EqualTo("loginDisabled"));
            Assert.That(Value(seeded.DirectoryCId, "Disable Value"), Is.EqualTo("TRUE"));
            Assert.That(Value(seeded.DirectoryAId, "Disable Attribute"), Is.Null);
            Assert.That(Value(seeded.DirectoryAId, "Disable Value"), Is.Null);
            Assert.That(Value(seeded.DirectoryBId, "Disable Attribute"), Is.Null);

            var carryActivities = await ctx.Activities.AsNoTracking()
                .Where(a => a.TargetType == ActivityTargetType.ConnectedSystem && a.ChangeReason != null && a.ChangeReason.Contains("v1.0.0"))
                .ToListAsync();
            Assert.That(carryActivities.Select(a => a.TargetName), Is.EquivalentTo(new[] { "Directory A", "Directory B", "Directory C" }));
            Assert.That(carryActivities.Single(a => a.TargetName == "Directory C").ChangeReason, Does.Contain("loginDisabled"));

            var ruleActivities = await ctx.Activities.AsNoTracking()
                .Where(a => a.TargetType == ActivityTargetType.SynchronisationRule && a.TargetOperationType == ActivityTargetOperationType.Update)
                .ToListAsync();
            Assert.That(ruleActivities.Select(a => a.TargetName), Is.EquivalentTo(new[] { "Directory A users out", "Directory C users out" }));
            Assert.That(ruleActivities, Has.All.Matches<Activity>(a => a.InitiatedByType == ActivityInitiatorType.System));
            Assert.That(ruleActivities, Has.All.Matches<Activity>(a => a.ChangeReason != null && a.ChangeReason.Contains("Delete Behaviour")));
        }

        // A second startup finds nothing to convert: the setting and its values are gone.
        await StartUpAsync();

        await using (var ctx = NewContext())
        {
            Assert.That(await ctx.Activities.CountAsync(a => a.TargetType == ActivityTargetType.SynchronisationRule), Is.EqualTo(2),
                "a later startup records nothing more");
            Assert.That(await ctx.Activities.CountAsync(a => a.TargetType == ActivityTargetType.ConnectedSystem && a.ChangeReason != null && a.ChangeReason.Contains("v1.0.0")),
                Is.EqualTo(3), "nor carries anything again");
        }
    }

    /// <summary>The seed steps an upgraded startup runs here, in the pipeline's order, each on a context of its own.</summary>
    private async Task StartUpAsync()
    {
        await using var ctx = NewContext();
        using var jim = new JimApplication(new PostgresDataRepository(ctx));
        var carry = await jim.Seeding.ConvertWithdrawnLdapDeleteBehaviourAsync();
        await jim.Seeding.SyncBuiltInConnectorDefinitionsAsync();
        await jim.Seeding.CarryWithdrawnLdapDisableAttributeAsync(carry);
        await jim.Seeding.CompleteSeedingActivityAsync();
    }

    private sealed record SeededIds(
        int DisablingDeleteRuleId,
        int DisablingDisconnectRuleId,
        int DeletingDeleteRuleId,
        Guid DisablingQueuedDeleteId,
        Guid DisablingQueuedUpdateId,
        Guid DeletingQueuedDeleteId,
        int DirectoryAId,
        int DirectoryBId,
        int DirectoryCId);

    /// <summary>
    /// What a v1.0.0 installation holds: the LDAP Connector Definition still declaring Delete Behaviour and Disable
    /// Attribute; Directory A with Delete Behaviour = Disable through userAccountControl, Directory B with Delete and the default
    /// Disable Attribute left behind, and Directory C with Disable through loginDisabled; export rules and queued changes.
    /// </summary>
    private async Task<SeededIds> SeedV100DatabaseAsync()
    {
        await using var seed = NewContext();

        var deleteBehaviour = new ConnectorDefinitionSetting { Name = "Delete Behaviour", Type = ConnectedSystemSettingType.DropDown, Category = ConnectedSystemSettingCategory.Export };
        var disableAttribute = new ConnectorDefinitionSetting { Name = "Disable Attribute", Type = ConnectedSystemSettingType.String, Category = ConnectedSystemSettingCategory.Export };
        var ldap = new ConnectorDefinition { Name = ConnectorConstants.LdapConnectorName, BuiltIn = true, Settings = [deleteBehaviour, disableAttribute] };
        var mvType = new MetaverseObjectType { Name = "User", PluralName = "Users", BuiltIn = true };
        seed.AddRange(ldap, mvType);
        await seed.SaveChangesAsync();

        var (directoryA, typeA, externalIdA) = await SystemAsync(seed, ldap, "Directory A", deleteBehaviour, "Disable", disableAttribute, "userAccountControl");
        var (directoryB, typeB, externalIdB) = await SystemAsync(seed, ldap, "Directory B", deleteBehaviour, "Delete", disableAttribute, "userAccountControl");
        var (directoryC, typeC, _) = await SystemAsync(seed, ldap, "Directory C", deleteBehaviour, "Disable", disableAttribute, "loginDisabled");

        var aDelete = Rule(directoryA, typeA, mvType, "Directory A users out", OutboundDeprovisionAction.Delete);
        var aDisconnect = Rule(directoryA, typeA, mvType, "Directory A groups out", OutboundDeprovisionAction.Disconnect);
        var bDelete = Rule(directoryB, typeB, mvType, "Directory B users out", OutboundDeprovisionAction.Delete);
        var cDelete = Rule(directoryC, typeC, mvType, "Directory C users out", OutboundDeprovisionAction.Delete);
        seed.SyncRules.AddRange(aDelete, aDisconnect, bDelete, cDelete);
        await seed.SaveChangesAsync();

        var aQueuedDelete = await QueuedAsync(seed, directoryA, typeA, externalIdA, PendingExportChangeType.Delete);
        var aQueuedUpdate = await QueuedAsync(seed, directoryA, typeA, externalIdA, PendingExportChangeType.Update);
        var bQueuedDelete = await QueuedAsync(seed, directoryB, typeB, externalIdB, PendingExportChangeType.Delete);

        return new SeededIds(aDelete.Id, aDisconnect.Id, bDelete.Id, aQueuedDelete, aQueuedUpdate, bQueuedDelete, directoryA.Id, directoryB.Id, directoryC.Id);
    }

    private static async Task<(ConnectedSystem System, ConnectedSystemObjectType Type, int ExternalIdAttributeId)> SystemAsync(
        JimDbContext seed, ConnectorDefinition ldap, string name,
        ConnectorDefinitionSetting deleteBehaviour, string deleteBehaviourValue,
        ConnectorDefinitionSetting disableAttribute, string? disableAttributeValue)
    {
        var system = new ConnectedSystem { Name = name, ConnectorDefinition = ldap };
        system.SettingValues.Add(new ConnectedSystemSettingValue { Setting = deleteBehaviour, StringValue = deleteBehaviourValue, ConnectedSystem = system });
        if (disableAttributeValue != null)
            system.SettingValues.Add(new ConnectedSystemSettingValue { Setting = disableAttribute, StringValue = disableAttributeValue, ConnectedSystem = system });

        var type = new ConnectedSystemObjectType { Name = "user", ConnectedSystem = system, Selected = true };
        var externalId = new ConnectedSystemObjectTypeAttribute
        {
            Name = "objectGUID", ConnectedSystemObjectType = type, Type = AttributeDataType.Guid,
            AttributePlurality = AttributePlurality.SingleValued, Selected = true, IsExternalId = true
        };
        type.Attributes.Add(externalId);
        seed.AddRange(system, type);
        await seed.SaveChangesAsync();
        return (system, type, externalId.Id);
    }

    private static SyncRule Rule(ConnectedSystem system, ConnectedSystemObjectType type, MetaverseObjectType mvType, string name, OutboundDeprovisionAction action) => new()
    {
        Name = name,
        ConnectedSystemId = system.Id,
        ConnectedSystemObjectTypeId = type.Id,
        MetaverseObjectTypeId = mvType.Id,
        Direction = SyncRuleDirection.Export,
        OutboundDeprovisionAction = action
    };

    private static async Task<Guid> QueuedAsync(JimDbContext seed, ConnectedSystem system, ConnectedSystemObjectType type, int externalIdAttributeId, PendingExportChangeType changeType)
    {
        var cso = new ConnectedSystemObject
        {
            Type = type,
            ConnectedSystem = system,
            Status = ConnectedSystemObjectStatus.Normal,
            ExternalIdAttributeId = externalIdAttributeId
        };
        seed.Add(cso);
        await seed.SaveChangesAsync();

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = system.Id,
            ConnectedSystemObjectId = cso.Id,
            ChangeType = changeType,
            Status = PendingExportStatus.Pending,
            CreatedAt = DateTime.UtcNow
        };
        seed.Add(pendingExport);
        await seed.SaveChangesAsync();
        return pendingExport.Id;
    }
}
