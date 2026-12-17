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
/// Real-PostgreSQL runs of the stranded value sweep (#1549) and the export Synchronisation Rule scope exits its recall causes
/// (#3256), the way the Worker runs them: HR's Connector Space is cleared through the application's own clear (which hard-deletes
/// the Connected System Objects and arms the sweep), a Full Import later completes, and then a Full Synchronisation of HR runs
/// with the sweep straight after it on the same <see cref="JimApplication"/> and tracking context. The in-memory provider tracks
/// navigations for free and tolerates duplicate tracking, so a missing Include or a tracking conflict in the scope-exit handling
/// (value recall, withdrawal of queued changes, hand-over of an account, coverage persistence) only shows here.
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class StrandedValueSweepDatabaseTests
{
    private string _connectionString = null!;

    private JimDbContext NewContext(bool trackAll = false)
    {
        var builder = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
        // The Worker tracks by default (src/JIM.Worker/Program.cs); the Full Synchronisation and the sweep must too.
        if (trackAll)
            builder.UseQueryTrackingBehavior(QueryTrackingBehavior.TrackAll);
        return new JimDbContext(builder.Options);
    }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL stranded value sweep tests.");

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

    private enum AddOnScope
    {
        /// <summary>Covers everyone.</summary>
        None,

        /// <summary>In scope while the Metaverse Object's EmployeeId starts with "EMP".</summary>
        EmployeeIdStartsWithEmp
    }

    private int _hrId;
    private int _adId;
    private int _hrExternalIdAttributeId;
    private int _hrDisplayNameAttributeId;
    private int _hrEmployeeIdAttributeId;
    private int _adEmployeeIdAttributeId;
    private int _baseRuleId;
    private int _addOnRuleId;
    private Guid _janeHrObjectId;

    #region Harness

    /// <summary>
    /// HR projects people and flows DisplayName and EmployeeId; the Directory has its own import rule (a second import source, so the
    /// recall is not held back as last known state, #1570), a base rule exporting DisplayName and an add-on rule exporting EmployeeId.
    /// </summary>
    private async Task SeedConfigurationAsync(OutboundOutOfScopeAction action, AddOnScope addOnScope, bool addOnProvisions = false, bool baseScopedOnDisplayName = false)
    {
        await using var seed = NewContext();

        foreach (var (key, valueType, value) in new[]
                 {
                     (Constants.SettingKeys.SyncPageSize, ServiceSettingValueType.Integer, "100"),
                     ("ChangeTracking.CsoChanges.Enabled", ServiceSettingValueType.Boolean, "false"),
                     ("ChangeTracking.MvoChanges.Enabled", ServiceSettingValueType.Boolean, "false"),
                     // The one HR object departs and none is re-imported, which the shortfall check would otherwise refuse as a broken re-import.
                     (Constants.SettingKeys.PostClearReconciliationMaxMissingPercent, ServiceSettingValueType.Integer, "100")
                 })
        {
            seed.ServiceSettingItems.Add(new ServiceSetting
            {
                Key = key, DisplayName = key, Category = ServiceSettingCategory.Synchronisation,
                ValueType = valueType, DefaultValue = value, Value = value
            });
        }

        ConnectedSystemObjectTypeAttribute Attribute(ConnectedSystemObjectType type, string name, AttributeDataType dataType, bool externalId = false) => new()
        {
            Name = name, ConnectedSystemObjectType = type, Type = dataType, AttributePlurality = AttributePlurality.SingleValued,
            Selected = true, IsExternalId = externalId
        };

        var connectorDefinition = new ConnectorDefinition { Name = "JIM Test Connector", BuiltIn = true };
        var hr = new ConnectedSystem { Name = "HR", ConnectorDefinition = connectorDefinition, ObjectMatchingRuleMode = ObjectMatchingRuleMode.SyncRule };
        var hrType = new ConnectedSystemObjectType { Name = "User", ConnectedSystem = hr, Selected = true, RemoveContributedAttributesOnObsoletion = true };
        var hrExternalId = Attribute(hrType, "ExternalId", AttributeDataType.Guid, externalId: true);
        var hrDisplayName = Attribute(hrType, "DisplayName", AttributeDataType.Text);
        var hrEmployeeId = Attribute(hrType, "EmployeeId", AttributeDataType.Text);
        hrType.Attributes.AddRange([hrExternalId, hrDisplayName, hrEmployeeId]);

        var directory = new ConnectedSystem { Name = "AD", ConnectorDefinition = connectorDefinition, ObjectMatchingRuleMode = ObjectMatchingRuleMode.SyncRule };
        var adType = new ConnectedSystemObjectType { Name = "user", ConnectedSystem = directory, Selected = true };
        var adExternalId = Attribute(adType, "ExternalId", AttributeDataType.Guid, externalId: true);
        var adDisplayName = Attribute(adType, "DisplayName", AttributeDataType.Text);
        var adEmployeeId = Attribute(adType, "EmployeeId", AttributeDataType.Text);
        adType.Attributes.AddRange([adExternalId, adDisplayName, adEmployeeId]);

        var mvType = new MetaverseObjectType { Name = "Person", PluralName = "People", DeletionRule = MetaverseObjectDeletionRule.WhenLastConnectorDisconnected };
        var mvDisplayName = new MetaverseAttribute
        {
            Name = "DisplayName", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued, MetaverseObjectTypes = [mvType]
        };
        var mvEmployeeId = new MetaverseAttribute
        {
            Name = "EmployeeId", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued, MetaverseObjectTypes = [mvType]
        };

        seed.AddRange(connectorDefinition, hr, directory, hrType, adType, mvType, mvDisplayName, mvEmployeeId);
        await seed.SaveChangesAsync();
        seed.ConnectedSystemRunProfiles.Add(new ConnectedSystemRunProfile
            { ConnectedSystemId = hr.Id, Name = "Full Synchronisation", RunType = ConnectedSystemRunType.FullSynchronisation });
        await seed.SaveChangesAsync();

        void ImportFlow(SyncRule rule, MetaverseAttribute target, ConnectedSystemObjectTypeAttribute source) =>
            rule.AttributeFlowRules.Add(new SyncRuleMapping
            {
                SyncRule = rule, TargetMetaverseAttribute = target, Priority = int.MaxValue,
                Sources = { new SyncRuleMappingSource { Order = 0, ConnectedSystemAttribute = source } }
            });

        var hrImport = new SyncRule
        {
            Name = "HR Import", ConnectedSystem = hr, Direction = SyncRuleDirection.Import, Enabled = true,
            ConnectedSystemObjectType = hrType, MetaverseObjectType = mvType, ProjectToMetaverse = true
        };
        ImportFlow(hrImport, mvDisplayName, hrDisplayName);
        ImportFlow(hrImport, mvEmployeeId, hrEmployeeId);
        var adImport = new SyncRule
        {
            Name = "AD Import", ConnectedSystem = directory, Direction = SyncRuleDirection.Import, Enabled = true,
            ConnectedSystemObjectType = adType, MetaverseObjectType = mvType, ProjectToMetaverse = false
        };
        seed.SyncRules.AddRange(hrImport, adImport);

        SyncRule ExportRule(string name, bool provisioning)
        {
            var rule = new SyncRule
            {
                Name = name, Direction = SyncRuleDirection.Export, Enabled = true,
                ConnectedSystemId = directory.Id, ConnectedSystemObjectTypeId = adType.Id, MetaverseObjectTypeId = mvType.Id,
                ProvisionToConnectedSystem = provisioning, OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect,
                OutboundOutOfScopeAction = action,
                Created = DateTime.UtcNow.AddMinutes(-30), CoverageRecordedAt = DateTime.UtcNow.AddMinutes(-20)
            };
            return rule;
        }

        void ExportFlow(SyncRule rule, ConnectedSystemObjectTypeAttribute target, MetaverseAttribute source) =>
            rule.AttributeFlowRules.Add(new SyncRuleMapping
            {
                SyncRule = rule, TargetConnectedSystemAttributeId = target.Id,
                Sources = { new SyncRuleMappingSource { Order = 0, MetaverseAttributeId = source.Id } }
            });

        SyncRuleScopingCriteriaGroup Scope(MetaverseAttribute attribute, SearchComparisonType comparison, string value) => new()
        {
            Type = SearchGroupType.All,
            Criteria = [new SyncRuleScopingCriteria { MetaverseAttributeId = attribute.Id, ComparisonType = comparison, StringValue = value, CaseSensitive = true }]
        };

        var baseRule = ExportRule("AD Base Accounts", provisioning: true);
        ExportFlow(baseRule, adDisplayName, mvDisplayName);
        if (baseScopedOnDisplayName)
            baseRule.ObjectScopingCriteriaGroups.Add(Scope(mvDisplayName, SearchComparisonType.Equals, "Jane Smith"));
        var addOn = ExportRule("AD Manager Attributes", provisioning: addOnProvisions);
        ExportFlow(addOn, adEmployeeId, mvEmployeeId);
        if (addOnScope == AddOnScope.EmployeeIdStartsWithEmp)
            addOn.ObjectScopingCriteriaGroups.Add(Scope(mvEmployeeId, SearchComparisonType.StartsWith, "EMP"));
        seed.SyncRules.AddRange(baseRule, addOn);
        await seed.SaveChangesAsync();

        _hrId = hr.Id;
        _adId = directory.Id;
        _hrExternalIdAttributeId = hrExternalId.Id;
        _hrDisplayNameAttributeId = hrDisplayName.Id;
        _hrEmployeeIdAttributeId = hrEmployeeId.Id;
        _adEmployeeIdAttributeId = adEmployeeId.Id;
        _baseRuleId = baseRule.Id;
        _addOnRuleId = addOn.Id;
    }

    private async Task CreateJaneAsync()
    {
        await using var ctx = NewContext();
        var typeId = ctx.ConnectedSystemObjectTypes.AsNoTracking().Single(t => t.ConnectedSystemId == _hrId).Id;
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(), ConnectedSystemId = _hrId, TypeId = typeId, ExternalIdAttributeId = _hrExternalIdAttributeId,
            Status = ConnectedSystemObjectStatus.Normal, Created = DateTime.UtcNow.AddHours(-2)
        };
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { Id = Guid.NewGuid(), AttributeId = _hrExternalIdAttributeId, GuidValue = Guid.NewGuid() });
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { Id = Guid.NewGuid(), AttributeId = _hrDisplayNameAttributeId, StringValue = "Jane Smith" });
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { Id = Guid.NewGuid(), AttributeId = _hrEmployeeIdAttributeId, StringValue = "EMP001" });
        await new PostgresDataRepository(ctx).Sync.CreateConnectedSystemObjectsAsync([cso]);
        _janeHrObjectId = cso.Id;
    }

    private async Task MoveJaneToEmployeeIdAsync(string employeeId)
    {
        await using var ctx = NewContext();
        await ctx.ConnectedSystemObjectAttributeValues
            .Where(av => EF.Property<Guid>(av, "ConnectedSystemObjectId") == _janeHrObjectId && av.AttributeId == _hrEmployeeIdAttributeId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(av => av.StringValue, employeeId));
    }

    /// <summary>
    /// A Full Synchronisation of HR on its own tracking context, as the Worker runs one, optionally followed by the stranded value
    /// sweep on the same <see cref="JimApplication"/> exactly as <c>Worker.cs</c> calls it.
    /// </summary>
    private async Task<Activity> RunFullSyncAsync(bool thenSweepIfArmed = false)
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

        if (thenSweepIfArmed)
        {
            var sweep = await jim.ConnectedSystems.ExecuteStrandedValueSweepIfArmedAsync(system, activity);
            Assert.That(sweep, Is.Not.Null, "the sweep was armed, so it ran");
            Assert.That(sweep!.Skipped || sweep.Refused, Is.False, $"the sweep ran: {sweep.SkipReason}{sweep.RefuseReason}");
        }

        return activity;
    }

    /// <summary>What a target's export does with the Pending Exports of real runs: the account becomes a normal object carrying what was sent.</summary>
    private async Task ApplyExportsAsync()
    {
        await using var ctx = NewContext();
        var pendingExports = await ctx.PendingExports.AsNoTracking().Include(p => p.AttributeValueChanges)
            .Where(p => p.ConnectedSystemId == _adId && p.ConnectedSystemObjectId != null).ToListAsync();
        foreach (var pendingExport in pendingExports)
        {
            await ctx.ConnectedSystemObjects.Where(c => c.Id == pendingExport.ConnectedSystemObjectId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(c => c.Status, ConnectedSystemObjectStatus.Normal));
            foreach (var change in pendingExport.AttributeValueChanges
                         .Where(c => c.ChangeType is PendingExportAttributeChangeType.Add or PendingExportAttributeChangeType.Update && (c.StringValue != null || c.GuidValue != null)))
            {
                var value = new ConnectedSystemObjectAttributeValue
                {
                    Id = Guid.NewGuid(), AttributeId = change.AttributeId, StringValue = change.StringValue, GuidValue = change.GuidValue
                };
                ctx.ConnectedSystemObjectAttributeValues.Add(value);
                ctx.Entry(value).Property("ConnectedSystemObjectId").CurrentValue = pendingExport.ConnectedSystemObjectId!.Value;
            }
        }
        await ctx.SaveChangesAsync();
        await ctx.PendingExports.Where(p => p.ConnectedSystemId == _adId).ExecuteDeleteAsync();
    }

    /// <summary>
    /// Clears HR's Connector Space through the application's own clear, which hard-deletes its Connected System Objects and arms the
    /// sweep, then records a Full Import completing afterwards, which opens the gate (#1605).
    /// </summary>
    private async Task ClearHrAndCompleteReimportAsync()
    {
        await using (var ctx = NewContext())
        {
            using var jim = new JimApplication(new PostgresDataRepository(ctx));
            await jim.ConnectedSystems.ClearConnectedSystemObjectsAsync(_hrId);
        }

        await Task.Delay(50);
        await using (var ctx = NewContext())
        {
            using var jim = new JimApplication(new PostgresDataRepository(ctx));
            var system = await jim.ConnectedSystems.GetConnectedSystemAsync(_hrId) ?? throw new InvalidOperationException("Connected System not found.");
            await jim.ConnectedSystems.RecordSuccessfulFullImportAsync(system, DateTime.UtcNow);
        }
    }

    /// <summary>Provisions Jane's account by a real Full Synchronisation and sends it, so it looks already exported.</summary>
    private async Task ProvisionAndExportAsync()
    {
        await CreateJaneAsync();
        await RunFullSyncAsync();
        await ApplyExportsAsync();
    }

    private async Task<ConnectedSystemObject> AccountAsync()
    {
        await using var ctx = NewContext();
        return await ctx.ConnectedSystemObjects.AsNoTracking().Include(c => c.AttributeValues).SingleAsync(c => c.ConnectedSystemId == _adId);
    }

    private async Task<List<PendingExportAttributeValueChange>> PendingChangesAsync()
    {
        await using var ctx = NewContext();
        return await ctx.PendingExportAttributeValueChanges.AsNoTracking()
            .Where(c => ctx.PendingExports.Any(p => p.Id == c.PendingExportId && p.ConnectedSystemId == _adId))
            .ToListAsync();
    }

    private async Task<List<MetaverseObjectAttributeValue>> MetaverseValuesAsync()
    {
        await using var ctx = NewContext();
        return await ctx.MetaverseObjectAttributeValues.AsNoTracking().ToListAsync();
    }

    private async Task<List<ExportRuleCoverage>> CoveragesAsync()
    {
        await using var ctx = NewContext();
        return await ctx.ExportRuleCoverages.AsNoTracking().ToListAsync();
    }

    private async Task<List<ActivityRunProfileExecutionItemSyncOutcomeType>> OutcomesOfAsync(Activity activity)
    {
        await using var ctx = NewContext();
        return await ctx.ActivityRunProfileExecutionItemSyncOutcomes.AsNoTracking()
            .Where(o => ctx.ActivityRunProfileExecutionItems.Any(i => i.Id == o.ActivityRunProfileExecutionItemId && i.ActivityId == activity.Id))
            .Select(o => o.OutcomeType)
            .ToListAsync();
    }

    private async Task<List<string>> ErroredItemsOfAsync(Activity activity)
    {
        await using var ctx = NewContext();
        return await ctx.ActivityRunProfileExecutionItems.AsNoTracking()
            .Where(i => i.ActivityId == activity.Id && i.ErrorType != null && i.ErrorType != ActivityRunProfileExecutionItemErrorType.NotSet)
            .Select(i => i.ErrorType + ": " + i.ErrorMessage)
            .ToListAsync();
    }

    #endregion

    [Test]
    public async Task Sweep_AddOnRuleSetToRecallLeavesScopeBecauseTheStrandedValueIsRecalled_StagesTheClearAndPersistsTheOutcomeAsync()
    {
        await SeedConfigurationAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.EmployeeIdStartsWithEmp);
        await ProvisionAndExportAsync();
        Assert.That((await AccountAsync()).AttributeValues.Any(v => v.AttributeId == _adEmployeeIdAttributeId && v.StringValue == "EMP001"), Is.True,
            "precondition: the account was sent with the add-on rule's EmployeeId");
        await ClearHrAndCompleteReimportAsync();

        var activity = await RunFullSyncAsync(thenSweepIfArmed: true);

        var changes = await PendingChangesAsync();
        var outcomes = await OutcomesOfAsync(activity);
        var errored = await ErroredItemsOfAsync(activity);
        var metaverseValues = await MetaverseValuesAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(metaverseValues.Where(v => v.StringValue == "EMP001"), Is.Empty, "the stranded EmployeeId HR contributed is recalled from the Metaverse Object");
            Assert.That(changes.Where(c => c.SyncRuleId == _addOnRuleId && c.AttributeId == _adEmployeeIdAttributeId
                                           && (c.ChangeType == PendingExportAttributeChangeType.RemoveAll
                                               || (c.ChangeType == PendingExportAttributeChangeType.Update && c.StringValue == null))),
                Is.Not.Empty, "the add-on rule's clear of the account's EmployeeId is staged as a Pending Export");
            Assert.That(outcomes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
            Assert.That(errored, Is.Empty, "no execution item errored");
        }
    }

    [Test]
    public async Task Sweep_AddOnRuleLeavesScopeWithAQueuedChange_WithdrawsItAndPersistsTheWithdrawalAsync()
    {
        await SeedConfigurationAsync(OutboundOutOfScopeAction.LeaveValues, AddOnScope.EmployeeIdStartsWithEmp);
        await ProvisionAndExportAsync();
        await MoveJaneToEmployeeIdAsync("EMP002");
        await RunFullSyncAsync();
        var queued = (await PendingChangesAsync()).Where(c => c.SyncRuleId == _addOnRuleId && c.StringValue == "EMP002").ToList();
        Assert.That(queued, Is.Not.Empty, "precondition: the add-on rule has an unexported change queued by a real synchronisation");
        await ClearHrAndCompleteReimportAsync();

        var activity = await RunFullSyncAsync(thenSweepIfArmed: true);

        var changes = await PendingChangesAsync();
        var outcomes = await OutcomesOfAsync(activity);
        var errored = await ErroredItemsOfAsync(activity);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.Where(c => c.SyncRuleId == _addOnRuleId && c.StringValue == "EMP002"
                                           && c.Status is PendingExportAttributeChangeStatus.Pending or PendingExportAttributeChangeStatus.ExportedNotConfirmed),
                Is.Empty, "the departed rule's queued change is withdrawn");
            Assert.That(outcomes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn));
            Assert.That(errored, Is.Empty, "no execution item errored");
        }
    }

    [Test]
    public async Task Sweep_ManagingProvisioningRuleLeavesScopeWhileAnotherCovers_HandsTheAccountOverAndPersistsTheOutcomeAsync()
    {
        await SeedConfigurationAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.None, addOnProvisions: true, baseScopedOnDisplayName: true);
        await ProvisionAndExportAsync();
        var accountBefore = await AccountAsync();
        Assert.That(accountBefore.JoinSyncRuleId, Is.EqualTo(_baseRuleId), "precondition: the base rule manages the account");
        await ClearHrAndCompleteReimportAsync();

        var activity = await RunFullSyncAsync(thenSweepIfArmed: true);

        var account = await AccountAsync();
        var coverages = await CoveragesAsync();
        var outcomes = await OutcomesOfAsync(activity);
        var errored = await ErroredItemsOfAsync(activity);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(account.Id, Is.EqualTo(accountBefore.Id), "the account is handed over, not deleted");
            Assert.That(account.JoinSyncRuleId, Is.EqualTo(_addOnRuleId), "it is managed by the rule still covering the identity");
            Assert.That(coverages.Where(c => c.ConnectedSystemObjectId == accountBefore.Id), Is.Empty,
                "the rule that took the account over no longer counts as covering it");
            Assert.That(outcomes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule));
            Assert.That(errored, Is.Empty, "no execution item errored");
        }
    }
}
