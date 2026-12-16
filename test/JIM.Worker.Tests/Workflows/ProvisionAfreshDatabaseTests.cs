// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Servers;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.PostgresData;
using JIM.TestSupport;
using JIM.Worker.Processors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// Real-PostgreSQL synchronisation runs of the export rule that is creating an account leaving the object's scope while the
/// account is still an unsent Create and another rule that provisions still covers the object. The run withdraws the Create
/// and provisions the account afresh from the remaining rule; only PostgreSQL shows that the deletes and the page flush's
/// inserts for the same Metaverse Object and Connected System cooperate on a context that tracked the old rows.
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class ProvisionAfreshDatabaseTests
{
    private string _connectionString = null!;

    private JimDbContext NewContext(bool trackAll = false)
    {
        var builder = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
        // The Worker tracks by default (src/JIM.Worker/Program.cs); a synchronisation run must too.
        if (trackAll)
            builder.UseQueryTrackingBehavior(QueryTrackingBehavior.TrackAll);
        return new JimDbContext(builder.Options);
    }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL provision-afresh tests.");

        var host = Environment.GetEnvironmentVariable("JIM_TEST_RESET_HOST") ?? "localhost";
        var user = Environment.GetEnvironmentVariable("JIM_TEST_RESET_USER") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PASSWORD") ?? "postgres";
        var port = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PORT") ?? "5432";
        _connectionString = $"Host={host};Port={port};Database={dbName};Username={user};Password={pass}";

        TestUtilities.SetEnvironmentVariables();
        using var ctx = NewContext();
        ctx.Database.Migrate();
    }

    [SetUp]
    public async Task SetUpAsync()
    {
        await PostgresTestDatabase.ResetAsync(_connectionString);
    }

    private int _hrExternalIdAttributeId;
    private int _hrDisplayNameAttributeId;
    private int _hrDepartmentAttributeId;
    private int _mvDisplayNameAttributeId;
    private int _mvDepartmentAttributeId;
    private int _hrId;
    private int _directoryId;
    private int _directoryTypeId;
    private int _mvTypeId;
    private int _cnAttributeId;
    private int _dnAttributeId;
    private int _descriptionAttributeId;

    #region Harness

    /// <summary>
    /// An HR system whose import rule projects people and flows display name and department, and a Directory with two export
    /// rules that provision: "Sales Export" (department Sales; writes cn and dn from the department) and "Marketing Export"
    /// (department Marketing; writes cn and dn from the display name). With <paramref name="withAddOn"/>, a third rule that
    /// does not provision covers every person and writes description. With <paramref name="salesAlsoWritesDescription"/>, "Sales Export"
    /// writes description too (from the department). The distinguished name is the secondary external ID.
    /// </summary>
    private async Task SeedConfigurationAsync(bool withAddOn, OutboundOutOfScopeAction outOfScopeAction = OutboundOutOfScopeAction.LeaveValues,
        bool salesAlsoWritesDescription = false)
    {
        await using var seed = NewContext();

        foreach (var (key, valueType, value) in new[]
                 {
                     (Constants.SettingKeys.SyncPageSize, ServiceSettingValueType.Integer, "100"),
                     ("ChangeTracking.CsoChanges.Enabled", ServiceSettingValueType.Boolean, "false"),
                     ("ChangeTracking.MvoChanges.Enabled", ServiceSettingValueType.Boolean, "false")
                 })
        {
            seed.ServiceSettingItems.Add(new ServiceSetting
            {
                Key = key, DisplayName = key, Category = ServiceSettingCategory.Synchronisation,
                ValueType = valueType, DefaultValue = value, Value = value
            });
        }

        ConnectedSystemObjectTypeAttribute Text(ConnectedSystemObjectType type, string name, bool externalId = false, bool secondaryExternalId = false) => new()
        {
            Name = name, ConnectedSystemObjectType = type, Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued,
            Selected = true, IsExternalId = externalId, IsSecondaryExternalId = secondaryExternalId
        };

        var connectorDefinition = new ConnectorDefinition { Name = "JIM Test Connector", BuiltIn = true };
        var hr = new ConnectedSystem { Name = "HR", ConnectorDefinition = connectorDefinition, ObjectMatchingRuleMode = ObjectMatchingRuleMode.SyncRule };
        var hrType = new ConnectedSystemObjectType { Name = "person", ConnectedSystem = hr, Selected = true };
        var hrExternalId = Text(hrType, "employeeId", externalId: true);
        var hrDisplayName = Text(hrType, "displayName");
        var hrDepartment = Text(hrType, "department");
        hrType.Attributes.AddRange([hrExternalId, hrDisplayName, hrDepartment]);

        var directory = new ConnectedSystem { Name = "Directory", ConnectorDefinition = connectorDefinition, ObjectMatchingRuleMode = ObjectMatchingRuleMode.SyncRule };
        var directoryType = new ConnectedSystemObjectType { Name = "account", ConnectedSystem = directory, Selected = true };
        var accountId = Text(directoryType, "accountId", externalId: true);
        var cn = Text(directoryType, "cn");
        var dn = Text(directoryType, "dn", secondaryExternalId: true);
        var description = Text(directoryType, "description");
        directoryType.Attributes.AddRange([accountId, cn, dn, description]);

        var mvType = new MetaverseObjectType { Name = "Person", PluralName = "People" };
        var mvDisplayName = new MetaverseAttribute
        {
            Name = "Display Name", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued, MetaverseObjectTypes = [mvType]
        };
        var mvDepartment = new MetaverseAttribute
        {
            Name = "Department", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued, MetaverseObjectTypes = [mvType]
        };

        seed.AddRange(connectorDefinition, hr, directory, hrType, directoryType, mvType, mvDisplayName, mvDepartment);
        await seed.SaveChangesAsync();
        seed.ConnectedSystemRunProfiles.Add(new ConnectedSystemRunProfile
            { ConnectedSystemId = hr.Id, Name = "Full Synchronisation", RunType = ConnectedSystemRunType.FullSynchronisation });
        await seed.SaveChangesAsync();

        var import = new SyncRule
        {
            Name = "HR Import", ConnectedSystem = hr, Direction = SyncRuleDirection.Import, Enabled = true,
            ConnectedSystemObjectType = hrType, MetaverseObjectType = mvType, ProjectToMetaverse = true
        };
        import.AttributeFlowRules.Add(new SyncRuleMapping
        {
            SyncRule = import, TargetMetaverseAttribute = mvDisplayName,
            Sources = { new SyncRuleMappingSource { Order = 0, ConnectedSystemAttribute = hrDisplayName } }
        });
        import.AttributeFlowRules.Add(new SyncRuleMapping
        {
            SyncRule = import, TargetMetaverseAttribute = mvDepartment,
            Sources = { new SyncRuleMappingSource { Order = 0, ConnectedSystemAttribute = hrDepartment } }
        });
        seed.SyncRules.Add(import);

        SyncRule ExportRule(string name, bool provisioning, string? department)
        {
            var rule = new SyncRule
            {
                Name = name, Direction = SyncRuleDirection.Export, Enabled = true,
                ConnectedSystemId = directory.Id, ConnectedSystemObjectTypeId = directoryType.Id, MetaverseObjectTypeId = mvType.Id,
                ProvisionToConnectedSystem = provisioning, OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect,
                OutboundOutOfScopeAction = outOfScopeAction,
                Created = DateTime.UtcNow.AddMinutes(-30), CoverageRecordedAt = DateTime.UtcNow.AddMinutes(-20)
            };
            if (department != null)
            {
                rule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
                {
                    Type = SearchGroupType.All,
                    Criteria = [new SyncRuleScopingCriteria
                    {
                        MetaverseAttributeId = mvDepartment.Id, ComparisonType = SearchComparisonType.Equals, StringValue = department, CaseSensitive = true
                    }]
                });
            }

            return rule;
        }

        void Map(SyncRule rule, ConnectedSystemObjectTypeAttribute target, MetaverseAttribute source) =>
            rule.AttributeFlowRules.Add(new SyncRuleMapping
            {
                SyncRule = rule, TargetConnectedSystemAttributeId = target.Id,
                Sources = { new SyncRuleMappingSource { Order = 0, MetaverseAttributeId = source.Id } }
            });

        var sales = ExportRule("Sales Export", provisioning: true, department: "Sales");
        Map(sales, cn, mvDepartment);
        Map(sales, dn, mvDepartment);
        if (salesAlsoWritesDescription)
            Map(sales, description, mvDepartment);
        var marketing = ExportRule("Marketing Export", provisioning: true, department: "Marketing");
        Map(marketing, cn, mvDisplayName);
        Map(marketing, dn, mvDisplayName);
        seed.SyncRules.AddRange(sales, marketing);
        if (withAddOn)
        {
            var addOn = ExportRule("Description Add-On", provisioning: false, department: null);
            Map(addOn, description, mvDisplayName);
            seed.SyncRules.Add(addOn);
        }

        await seed.SaveChangesAsync();

        _hrId = hr.Id;
        _directoryId = directory.Id;
        _directoryTypeId = directoryType.Id;
        _mvTypeId = mvType.Id;
        _mvDisplayNameAttributeId = mvDisplayName.Id;
        _mvDepartmentAttributeId = mvDepartment.Id;
        _hrExternalIdAttributeId = hrExternalId.Id;
        _hrDisplayNameAttributeId = hrDisplayName.Id;
        _hrDepartmentAttributeId = hrDepartment.Id;
        _cnAttributeId = cn.Id;
        _dnAttributeId = dn.Id;
        _descriptionAttributeId = description.Id;
        _salesRuleId = sales.Id;
        _marketingRuleId = marketing.Id;
    }

    private int _salesRuleId;
    private int _marketingRuleId;

    /// <summary>Creates Alice in the Sales department through the import's own create writer.</summary>
    private async Task CreateAliceAsync()
    {
        await using var ctx = NewContext();
        var typeId = ctx.ConnectedSystemObjectTypes.AsNoTracking().Single(t => t.ConnectedSystemId == _hrId).Id;
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(), ConnectedSystemId = _hrId, TypeId = typeId, ExternalIdAttributeId = _hrExternalIdAttributeId,
            Status = ConnectedSystemObjectStatus.Normal, Created = DateTime.UtcNow.AddHours(-2)
        };
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { Id = Guid.NewGuid(), AttributeId = _hrExternalIdAttributeId, StringValue = "E1" });
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { Id = Guid.NewGuid(), AttributeId = _hrDisplayNameAttributeId, StringValue = "Alice" });
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { Id = Guid.NewGuid(), AttributeId = _hrDepartmentAttributeId, StringValue = "Sales" });
        await new PostgresDataRepository(ctx).Sync.CreateConnectedSystemObjectsAsync([cso]);
    }

    /// <summary>Moves Alice's HR department, as the next import would have staged it.</summary>
    private async Task MoveAliceToAsync(string department)
    {
        await using var ctx = NewContext();
        await ctx.ConnectedSystemObjectAttributeValues
            .Where(av => av.AttributeId == _hrDepartmentAttributeId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(av => av.StringValue, department));
    }

    /// <summary>Runs a Full Synchronisation of HR on its own tracking context, as the Worker does, and returns its Activity.</summary>
    private async Task<Activity> RunFullSyncAsync()
    {
        await using var ctx = NewContext(trackAll: true);
        var repository = new PostgresDataRepository(ctx);
        using var jim = new JimApplication(repository, syncRepository: repository.Sync);
        var system = await jim.ConnectedSystems.GetConnectedSystemAsync(_hrId, withChangeTracking: true)
            ?? throw new InvalidOperationException("Connected System not found.");
        var runProfile = system.RunProfiles!.Single(rp => rp.RunType == ConnectedSystemRunType.FullSynchronisation);
        var activity = new Activity
        {
            TargetName = runProfile.Name, Status = ActivityStatus.InProgress, ConnectedSystemId = system.Id,
            ConnectedSystemRunProfileId = runProfile.Id, ConnectedSystemRunType = ConnectedSystemRunType.FullSynchronisation
        };
        ctx.Activities.Add(activity);
        await ctx.SaveChangesAsync();

        await new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(jim), jim.SyncRepository, system, runProfile, activity, new CancellationTokenSource())
            .PerformFullSyncAsync();

        var errors = activity.RunProfileExecutionItems.Where(i => i.ErrorType is { } e && e != ActivityRunProfileExecutionItemErrorType.NotSet).ToList();
        Assert.That(errors, Is.Empty, $"the run reported errors: {string.Join("; ", errors.Select(e => e.ErrorMessage))}");
        return activity;
    }

    private async Task<List<ConnectedSystemObject>> DirectoryAccountsAsync()
    {
        await using var ctx = NewContext();
        return await ctx.ConnectedSystemObjects.AsNoTracking().Include(c => c.AttributeValues)
            .Where(c => c.ConnectedSystemId == _directoryId).ToListAsync();
    }

    private async Task<List<PendingExport>> PendingExportsAsync()
    {
        await using var ctx = NewContext();
        return await ctx.PendingExports.AsNoTracking().Include(p => p.AttributeValueChanges).ToListAsync();
    }

    private async Task<List<ExportRuleCoverage>> CoveragesAsync()
    {
        await using var ctx = NewContext();
        return await ctx.ExportRuleCoverages.AsNoTracking().ToListAsync();
    }

    /// <summary>Provisions Alice in Sales, moves her to Marketing and synchronises again; returns the first account's id and the second run's Activity.</summary>
    private async Task<(Guid OldAccountId, Activity SecondRun)> ProvisionThenMoveAsync()
    {
        await CreateAliceAsync();
        await RunFullSyncAsync();

        var before = await DirectoryAccountsAsync();
        var createBefore = await PendingExportsAsync();
        Assert.That(before, Has.Count.EqualTo(1), "precondition: Sales Export provisioned Alice");
        Assert.That(createBefore.Single().ProvisioningSyncRuleId, Is.EqualTo(_salesRuleId), "precondition: the queued Create is Sales Export's");

        await MoveAliceToAsync("Marketing");
        return (before.Single().Id, await RunFullSyncAsync());
    }

    /// <summary>The outcome types the run recorded, read back from the database: the run writes them there, not onto the Activity it was handed.</summary>
    private async Task<List<ActivityRunProfileExecutionItemSyncOutcomeType>> OutcomesOfAsync(Activity activity)
    {
        await using var ctx = NewContext();
        return await ctx.ActivityRunProfileExecutionItemSyncOutcomes.AsNoTracking()
            .Where(o => ctx.ActivityRunProfileExecutionItems.Any(i => i.Id == o.ActivityRunProfileExecutionItemId && i.ActivityId == activity.Id))
            .Select(o => o.OutcomeType)
            .ToListAsync();
    }

    #endregion

    [Test]
    public async Task FullSync_CreatingRuleLeavesWhileItsCreateIsUnsent_WithdrawsItAndProvisionsAfreshFromTheRemainingRuleAsync()
    {
        await SeedConfigurationAsync(withAddOn: false);
        var (oldAccountId, secondRun) = await ProvisionThenMoveAsync();

        var accounts = await DirectoryAccountsAsync();
        var creates = await PendingExportsAsync();
        var coverages = await CoveragesAsync();
        var outcomes = await OutcomesOfAsync(secondRun);
        var newAccount = accounts.SingleOrDefault();
        var create = creates.SingleOrDefault();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accounts, Has.Count.EqualTo(1), "exactly one account for Alice in the Directory");
            Assert.That(newAccount?.Id, Is.Not.EqualTo(oldAccountId), "and it is a new one: the old placeholder is gone");
            Assert.That(newAccount?.Status, Is.EqualTo(ConnectedSystemObjectStatus.PendingProvisioning));
            Assert.That(newAccount?.JoinSyncRuleId, Is.EqualTo(_marketingRuleId), "managed by the remaining rule");
            Assert.That(newAccount?.SecondaryExternalIdAttributeId, Is.EqualTo(_dnAttributeId));
            Assert.That(newAccount?.AttributeValues.SingleOrDefault(av => av.AttributeId == _dnAttributeId)?.StringValue, Is.EqualTo("Alice"),
                "its secondary external ID is the remaining rule's, not the departed rule's");
            Assert.That(creates, Has.Count.EqualTo(1), "exactly one Pending Export, and the old one is gone");
            Assert.That(create?.ChangeType, Is.EqualTo(PendingExportChangeType.Create));
            Assert.That(create?.ConnectedSystemObjectId, Is.EqualTo(newAccount?.Id));
            Assert.That(create?.ProvisioningSyncRuleId, Is.EqualTo(_marketingRuleId));
            Assert.That(create?.AttributeValueChanges.Where(c => c.AttributeId == _cnAttributeId).Select(c => c.StringValue), Is.EqualTo(new[] { "Alice" }),
                "carrying the remaining rule's values only");
            Assert.That(coverages.Any(c => c.ConnectedSystemObjectId == oldAccountId), Is.False, "no coverage names the deleted account");
            Assert.That(outcomes.Count(o => o == ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled), Is.EqualTo(1));
            Assert.That(outcomes.Count(o => o == ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned), Is.EqualTo(1));
            Assert.That(outcomes, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule));
        }
    }

    [Test]
    public async Task FullSync_CreatingRuleLeavesWhileItsCreateIsUnsentAndAnAddOnCovers_TheAddOnsCoverageNamesTheNewAccountAsync()
    {
        await SeedConfigurationAsync(withAddOn: true);
        var (oldAccountId, secondRun) = await ProvisionThenMoveAsync();

        var accounts = await DirectoryAccountsAsync();
        var creates = await PendingExportsAsync();
        var coverages = await CoveragesAsync();
        var outcomes = await OutcomesOfAsync(secondRun);
        var newAccount = accounts.SingleOrDefault();
        var create = creates.SingleOrDefault();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accounts, Has.Count.EqualTo(1));
            Assert.That(newAccount?.Id, Is.Not.EqualTo(oldAccountId));
            Assert.That(creates, Has.Count.EqualTo(1));
            Assert.That(create?.ProvisioningSyncRuleId, Is.EqualTo(_marketingRuleId));
            Assert.That(create?.AttributeValueChanges.Where(c => c.AttributeId == _descriptionAttributeId).Select(c => c.StringValue), Is.EqualTo(new[] { "Alice" }),
                "the add-on's value joins the new Create");
            Assert.That(coverages.Any(c => c.ConnectedSystemObjectId == oldAccountId), Is.False, "no coverage names the deleted account");
            Assert.That(coverages.Count(c => c.ConnectedSystemObjectId == newAccount?.Id), Is.EqualTo(1), "the add-on's coverage names the new account");
            Assert.That(outcomes.Count(o => o == ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled), Is.EqualTo(1));
            Assert.That(outcomes.Count(o => o == ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned), Is.EqualTo(1));
            Assert.That(outcomes, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule));
        }
    }

    [Test]
    public async Task FullSync_CreatingRuleSetToRecallLeavesWhileItsCreateWasAttempted_HandsTheAccountOverAndPersistsTheNewManagersValuesAndTheRecallBehindTheCreateAsync()
    {
        // #3209: the Create may already have been sent, so the account is taken over by the remaining rule rather than cancelled, the
        // remaining rule's values are appended behind the Create, and the departed rule's value is replaced by its clear.
        await SeedConfigurationAsync(withAddOn: false, OutboundOutOfScopeAction.RecallValues, salesAlsoWritesDescription: true);
        await CreateAliceAsync();
        await RunFullSyncAsync();

        var accountBefore = (await DirectoryAccountsAsync()).Single();
        var createBefore = (await PendingExportsAsync()).Single();
        Assert.That(createBefore.AttributeValueChanges.Any(c => c.AttributeId == _descriptionAttributeId && c.SyncRuleId == _salesRuleId && c.StringValue == "Sales"),
            Is.True, "precondition: the Create carries Sales Export's description");
        await using (var ctx = NewContext())
        {
            await ctx.PendingExports.Where(p => p.Id == createBefore.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(p => p.LastAttemptedAt, DateTime.UtcNow)
                    .SetProperty(p => p.ErrorCount, 1));
        }

        await MoveAliceToAsync("Marketing");
        var secondRun = await RunFullSyncAsync();

        var accounts = await DirectoryAccountsAsync();
        var creates = await PendingExportsAsync();
        var outcomes = await OutcomesOfAsync(secondRun);
        var account = accounts.SingleOrDefault();
        var create = creates.SingleOrDefault();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accounts, Has.Count.EqualTo(1), "exactly one account for Alice in the Directory");
            Assert.That(account?.Id, Is.EqualTo(accountBefore.Id), "the same one: it is handed over, not replaced");
            Assert.That(account?.JoinSyncRuleId, Is.EqualTo(_marketingRuleId), "managed by the remaining rule");
            Assert.That(creates, Has.Count.EqualTo(1));
            Assert.That(create?.Id, Is.EqualTo(createBefore.Id), "the same Create row");
            Assert.That(create?.ChangeType, Is.EqualTo(PendingExportChangeType.Create), "still a Create");
            Assert.That(create?.ConnectedSystemObjectId, Is.EqualTo(account?.Id));
            Assert.That(create?.LastAttemptedAt, Is.Not.Null, "and still an attempted one");
            Assert.That(create?.AttributeValueChanges.Where(c => c.AttributeId == _cnAttributeId && c.SyncRuleId == _marketingRuleId).Select(c => c.StringValue),
                Is.EqualTo(new[] { "Alice" }), "carrying the remaining rule's value, which replaces the departed rule's");
            Assert.That(create?.AttributeValueChanges.Where(c => c.AttributeId == _descriptionAttributeId).Select(c => (c.SyncRuleId, c.StringValue, c.ChangeType)),
                Is.EqualTo(new[] { ((int?)_salesRuleId, (string?)null, PendingExportAttributeChangeType.Update) }),
                "and the departed rule's description replaced by its clear");
            Assert.That(outcomes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule));
            Assert.That(outcomes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
            Assert.That(outcomes, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled));
        }
    }
}
