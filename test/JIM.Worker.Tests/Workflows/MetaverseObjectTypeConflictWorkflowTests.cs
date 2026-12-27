// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Worker.Processors;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// Import Synchronisation Rules for one Metaverse Object Type covering an account that belongs, or would be joined, to a
/// Metaverse Object of another (#3391). Before this, the rule wrote to the other type's object: its values were removed on
/// every other synchronisation and put back by the next, and an export rule scoped on one of them queued a deletion of the
/// live target account each time.
/// <list type="bullet">
/// <item>Joined: nothing on the object changes, and every run reports a Metaverse Object Type Conflict naming the rule.</item>
/// <item>Not joined: only the covering rules' Object Types are searched for a match, whichever matching mode is used.</item>
/// <item>Provisioning: an account another Metaverse Object is joined to is reported, never duplicated.</item>
/// </list>
/// </summary>
[TestFixture]
public class MetaverseObjectTypeConflictWorkflowTests : WorkflowTestBase
{
    private const string AccountName = "svc-backup";
    private const string PersonKind = "Person";
    private const string ApplicationKind = "Application";

    #region Joined to an object of another type

    [TestCase(false, TestName = "FullSync_AccountMovesToARuleForAnotherType_ChangesNothingAndReportsItEveryRunAsync")]
    [TestCase(true, TestName = "FullSync_RulesForTwoTypesCoverAJoinedAccount_ChangesNothingAndReportsItEveryRunAsync")]
    public async Task FullSync_JoinedAccountCoveredForAnotherTypeAsync(bool userRuleStillCoversIt)
    {
        var ctx = await ArrangeAsync(userRuleCoversEverything: userRuleStillCoversIt);
        await ProjectAndProvisionUserAsync(ctx);
        await SetKindAsync(ctx, ApplicationKind);

        for (var run = 1; run <= 3; run++)
        {
            var activity = await RunFullSyncAsync(ctx.Source);

            var user = SyncRepo.MetaverseObjects.Values.Single();
            var item = ErrorsOf(activity).SingleOrDefault();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(user.Type.Id, Is.EqualTo(ctx.User.Id));
                Assert.That(ValuesOf(user, ctx.DisplayName), Is.EqualTo(new[] { AccountName }), $"run {run}: the value stays, once");
                Assert.That(ValuesOf(user, ctx.Kind), Is.Empty, $"run {run}: the Workload rule fills nothing in");
                Assert.That(SyncRepo.PendingExports.Values, Is.Empty, $"run {run}: the target account is left alone");
                Assert.That(item?.ErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.MetaverseObjectTypeConflict));
                Assert.That(item?.ErrorMessage, Does.Contain("'Import Workloads'").And.Contain("Workload").And.Contain("User").And.Contain(user.NameOrId));
                Assert.That(item?.ErrorMessage, Does.Not.Contain("'Import Users'"), "only the rule at odds with the object is named");
            }
        }
    }

    [Test]
    public async Task DeltaSync_AccountMovesToARuleForAnotherType_ChangesNothingAndReportsItAsync()
    {
        var ctx = await ArrangeAsync();
        await ProjectAndProvisionUserAsync(ctx);
        await SetKindAsync(ctx, ApplicationKind);

        var activity = await RunDeltaSyncAsync(ctx.Source);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ValuesOf(SyncRepo.MetaverseObjects.Values.Single(), ctx.DisplayName), Is.EqualTo(new[] { AccountName }));
            Assert.That(SyncRepo.PendingExports.Values, Is.Empty);
            Assert.That(ErrorsOf(activity).Select(i => i.ErrorType), Is.EqualTo(new[] { ActivityRunProfileExecutionItemErrorType.MetaverseObjectTypeConflict }));
        }
    }

    [Test]
    public async Task FullSync_RulesCorrected_ResumesUpdatingTheObjectAsync()
    {
        var ctx = await ArrangeAsync();
        await ProjectAndProvisionUserAsync(ctx);
        await SetKindAsync(ctx, ApplicationKind);
        await RunFullSyncAsync(ctx.Source);
        await SetKindAsync(ctx, PersonKind, displayName: "svc-backup-2");

        var activity = await RunFullSyncAsync(ctx.Source);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ErrorsOf(activity), Is.Empty);
            Assert.That(ValuesOf(SyncRepo.MetaverseObjects.Values.Single(), ctx.DisplayName), Is.EqualTo(new[] { "svc-backup-2" }));
        }
    }

    /// <summary>
    /// Upgrading from a release that removed the value and queued the deletion: the object is no longer written to, so
    /// nothing would put the value back and the deletion would stand. It is withdrawn.
    /// </summary>
    [Test]
    public async Task FullSync_DeletionQueuedByAnEarlierReleasesRemoval_WithdrawsItAsync()
    {
        var ctx = await ArrangeAsync();
        await ProjectAndProvisionUserAsync(ctx);
        await SetKindAsync(ctx, ApplicationKind);
        SyncRepo.MetaverseObjects.Values.Single().AttributeValues.RemoveAll(av => av.AttributeId == ctx.DisplayName.Id);
        QueueDeletion(ctx);

        await RunFullSyncAsync(ctx.Source);

        Assert.That(SyncRepo.PendingExports.Values, Is.Empty);
    }

    [Test]
    public async Task FullSync_DeletionQueuedForAnotherReason_KeepsItAsync()
    {
        // The value the export rule is scoped on is still there, so the conflict did not cause the deletion.
        var ctx = await ArrangeAsync();
        await ProjectAndProvisionUserAsync(ctx);
        await SetKindAsync(ctx, ApplicationKind);
        QueueDeletion(ctx);

        await RunFullSyncAsync(ctx.Source);

        Assert.That(SyncRepo.PendingExports.Values.Select(pe => pe.ChangeType), Is.EqualTo(new[] { PendingExportChangeType.Delete }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PreviewSyncForCsoAsync_JoinedAccountCoveredForAnotherType_ReportsTheConflictAsync(bool userRuleStillCoversIt)
    {
        var ctx = await ArrangeAsync(userRuleCoversEverything: userRuleStillCoversIt);
        await ProjectAndProvisionUserAsync(ctx);
        await SetKindAsync(ctx, ApplicationKind);

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(ctx.Source.Id, ctx.AccountId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(preview.Errors.Select(e => e.Code), Is.EqualTo(new[] { SyncPreviewMessageCode.MetaverseObjectTypeConflict }));
            Assert.That(preview.Errors.Single().Detail, Does.Contain("'Import Workloads'"));
            Assert.That(preview.OutcomeTree, Is.Empty);
            Assert.That(preview.Outbound.ProposedExports, Is.Empty);
        }
    }

    #endregion

    #region Not joined

    [TestCase(ObjectMatchingRuleMode.ConnectedSystem)]
    [TestCase(ObjectMatchingRuleMode.SyncRule)]
    public async Task FullSync_UnjoinedAccountMatchesAnObjectOfAnotherType_ProjectsItsOwnAndDoesNotDuplicateTheTargetAccountAsync(ObjectMatchingRuleMode mode)
    {
        var ctx = await ArrangeAsync(mode);
        var user = await ProjectAndProvisionUserAsync(ctx);
        Unjoin(ctx);
        await SetKindAsync(ctx, ApplicationKind);

        for (var run = 1; run <= 2; run++)
        {
            var activity = await RunFullSyncAsync(ctx.Source);

            var workload = SyncRepo.MetaverseObjects.Values.SingleOrDefault(m => m.Type.Id == ctx.Workload.Id);
            var item = ErrorsOf(activity).SingleOrDefault();
            var targetAccounts = SyncRepo.ConnectedSystemObjects.Values.Where(c => c.ConnectedSystemId == ctx.Target.Id).ToList();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(SyncRepo.ConnectedSystemObjects[ctx.AccountId].MetaverseObjectId, Is.EqualTo(workload?.Id).And.Not.Null, $"run {run}");
                Assert.That(ValuesOf(user, ctx.DisplayName), Is.EqualTo(new[] { AccountName }), $"run {run}: the User is left alone");
                Assert.That(targetAccounts.Select(c => c.MetaverseObjectId), Is.EqualTo(new Guid?[] { user.Id }), $"run {run}: no second account");
                Assert.That(SyncRepo.PendingExports.Values, Is.Empty, $"run {run}");
                Assert.That(item?.ErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.CouldNotJoinDueToExistingJoin), $"run {run}");
                Assert.That(item?.MetaverseObjectId, Is.EqualTo(workload?.Id));
                Assert.That(item?.ErrorMessage, Does.Contain("'Target'").And.Contain("User").And.Contain(user.NameOrId).And.Contain("\"E1\""));
            }
        }
    }

    [Test]
    public async Task FullSync_ExpressionRuleMatchesAnAccountAnotherTypeHolds_DoesNotDuplicateItAsync()
    {
        var ctx = await ArrangeAsync();
        UseExpressionForTargetMatching(ctx);
        await ProjectAndProvisionUserAsync(ctx);
        Unjoin(ctx);
        await SetKindAsync(ctx, ApplicationKind);

        var activity = await RunFullSyncAsync(ctx.Source);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.ConnectedSystemObjects.Values.Count(c => c.ConnectedSystemId == ctx.Target.Id), Is.EqualTo(1));
            Assert.That(ErrorsOf(activity).Select(i => i.ErrorType), Is.EqualTo(new[] { ActivityRunProfileExecutionItemErrorType.CouldNotJoinDueToExistingJoin }));
        }
    }

    /// <summary>Nothing changes on the Workload when its account is released, so the run has to come back to it.</summary>
    [Test]
    public async Task DeltaSync_AccountAnotherTypeHeldIsDisconnected_JoinsItWithoutAnyOtherChangeAsync()
    {
        var ctx = await ArrangeAsync();
        await ProjectAndProvisionUserAsync(ctx);
        Unjoin(ctx);
        await SetKindAsync(ctx, ApplicationKind);
        await RunFullSyncAsync(ctx.Source);
        var target = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Target.Id);
        Unjoin(target);

        var activity = await RunDeltaSyncAsync(ctx.Source);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ErrorsOf(activity), Is.Empty);
            Assert.That(target.MetaverseObjectId, Is.EqualTo(SyncRepo.MetaverseObjects.Values.Single(m => m.Type.Id == ctx.Workload.Id).Id));
            Assert.That(SyncRepo.ConnectedSystemObjects.Values.Count(c => c.ConnectedSystemId == ctx.Target.Id), Is.EqualTo(1));
        }
    }

    /// <summary>One unjoined target account, and a User and a Workload that both match it on the same page.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task FullSync_ObjectsOfTwoTypesMatchOneAccountInOneRun_OneJoinsItAndTheOtherIsReportedAsync(bool expression)
    {
        var ctx = await ArrangeAsync();
        if (expression)
            UseExpressionForTargetMatching(ctx);
        var target = await CreateCsoAsync(ctx.Target.Id, ctx.TargetType, AccountName, "E1");
        var workloadAccount = await CreateCsoAsync(ctx.Source.Id, ctx.SourceType, "svc-other", "E1");
        SetValue(workloadAccount, ctx.SourceType, "Kind", ApplicationKind);

        var activity = await RunFullSyncAsync(ctx.Source);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.MetaverseObjects.Values.Select(m => m.Id), Does.Contain(target.MetaverseObjectId).And.Exactly(2).Items);
            Assert.That(SyncRepo.ConnectedSystemObjects.Values.Count(c => c.ConnectedSystemId == ctx.Target.Id), Is.EqualTo(1));
            Assert.That(ErrorsOf(activity).Select(i => i.ErrorType), Is.EqualTo(new[] { ActivityRunProfileExecutionItemErrorType.CouldNotJoinDueToExistingJoin }));
        }
    }

    [TestCase(ObjectMatchingRuleMode.ConnectedSystem)]
    [TestCase(ObjectMatchingRuleMode.SyncRule)]
    public async Task FullSync_RulesForTwoTypesCoverAnUnjoinedAccountMatchingOneOfThem_JoinsNothingAndReportsItAsync(ObjectMatchingRuleMode mode)
    {
        var ctx = await ArrangeAsync(mode, userRuleCoversEverything: true);
        var user = await ProjectAndProvisionUserAsync(ctx);
        Unjoin(ctx);
        await SetKindAsync(ctx, ApplicationKind);

        var activity = await RunFullSyncAsync(ctx.Source);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.ConnectedSystemObjects[ctx.AccountId].MetaverseObjectId, Is.Null);
            Assert.That(SyncRepo.MetaverseObjects.Values.Single().Id, Is.EqualTo(user.Id), "nothing is projected either");
            Assert.That(ErrorsOf(activity).Select(i => i.ErrorType), Is.EqualTo(new[] { ActivityRunProfileExecutionItemErrorType.MetaverseObjectTypeConflict }));
            Assert.That(SyncRepo.PendingExports.Values, Is.Empty);
        }
    }

    [Test]
    public async Task FullSync_SimpleModeAnotherAccountOnlyAnotherTypesRuleCovers_DoesNotStopTheJoinAsync()
    {
        // Two unjoined accounts hold E1. Only the person's is looked for among Users, so it alone matches the User.
        var ctx = await ArrangeAsync(ObjectMatchingRuleMode.ConnectedSystem);
        var user = await ProjectAndProvisionUserAsync(ctx);
        Unjoin(ctx);
        var workloadAccount = await CreateCsoAsync(ctx.Source.Id, ctx.SourceType, "svc-other", "E1");
        SetValue(workloadAccount, ctx.SourceType, "Kind", ApplicationKind);

        await RunFullSyncAsync(ctx.Source);

        Assert.That(SyncRepo.ConnectedSystemObjects[ctx.AccountId].MetaverseObjectId, Is.EqualTo(user.Id));
    }

    [TestCase(ObjectMatchingRuleMode.ConnectedSystem)]
    [TestCase(ObjectMatchingRuleMode.SyncRule)]
    public async Task PreviewSyncForCsoAsync_UnjoinedAccountMatchesAnObjectOfAnotherType_PredictsTheRunAsync(ObjectMatchingRuleMode mode)
    {
        var ctx = await ArrangeAsync(mode);
        await ProjectAndProvisionUserAsync(ctx);
        Unjoin(ctx);
        await SetKindAsync(ctx, ApplicationKind);

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(ctx.Source.Id, ctx.AccountId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(preview.Inbound!.WouldProject, Is.True);
            Assert.That(preview.Inbound.ProjectedMetaverseObjectTypeId, Is.EqualTo(ctx.Workload.Id));
            Assert.That(preview.Errors.Select(e => e.Code), Is.EqualTo(new[] { SyncPreviewMessageCode.CouldNotJoinDueToExistingJoin }));
            Assert.That(preview.Outbound.ProposedExports, Is.Empty);
        }
    }

    [TestCase(ObjectMatchingRuleMode.ConnectedSystem)]
    [TestCase(ObjectMatchingRuleMode.SyncRule)]
    public async Task PreviewSyncForCsoAsync_RulesForTwoTypesCoverAnUnjoinedAccountMatchingOneOfThem_ReportsTheConflictAsync(ObjectMatchingRuleMode mode)
    {
        var ctx = await ArrangeAsync(mode, userRuleCoversEverything: true);
        await ProjectAndProvisionUserAsync(ctx);
        Unjoin(ctx);
        await SetKindAsync(ctx, ApplicationKind);

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(ctx.Source.Id, ctx.AccountId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(preview.Errors.Select(e => e.Code), Is.EqualTo(new[] { SyncPreviewMessageCode.MetaverseObjectTypeConflict }));
            Assert.That(preview.OutcomeTree, Is.Empty);
        }
    }

    #endregion

    #region Arrangement

    private sealed record Context(ConnectedSystem Source, ConnectedSystemObjectType SourceType, ConnectedSystem Target, ConnectedSystemObjectType TargetType,
        MetaverseObjectType User, MetaverseObjectType Workload, MetaverseAttribute DisplayName, MetaverseAttribute Kind, IReadOnlyList<SyncRule> ExportRules, Guid AccountId);

    /// <summary>
    /// A source whose accounts the User rule covers unless their Kind is Application, which the Workload rule covers, both
    /// disconnecting an account that leaves them; and a target both types provision to, matching on Employee ID, whose
    /// export rules cover an object with a Display Name and delete the account of one without.
    /// </summary>
    private async Task<Context> ArrangeAsync(ObjectMatchingRuleMode mode = ObjectMatchingRuleMode.SyncRule, bool userRuleCoversEverything = false)
    {
        var source = await CreateConnectedSystemAsync("Source");
        source.ObjectMatchingRuleMode = mode;
        var target = await CreateConnectedSystemAsync("Target");
        var sourceType = await CreateCsoTypeAsync(source.Id, "Account", new List<ConnectedSystemObjectTypeAttribute>
        {
            new() { Name = "ExternalId", Type = AttributeDataType.Guid, IsExternalId = true, Selected = true },
            new() { Name = "DisplayName", Type = AttributeDataType.Text, Selected = true },
            new() { Name = "EmployeeId", Type = AttributeDataType.Text, Selected = true },
            new() { Name = "Kind", Type = AttributeDataType.Text, Selected = true }
        });
        sourceType.RemoveContributedAttributesOnObsoletion = true;
        var targetType = await CreateCsoTypeAsync(target.Id, "TargetAccount");

        var user = await CreateMvObjectTypeAsync("User");
        user.DeletionRule = MetaverseObjectDeletionRule.Manual;
        var workload = await CreateMvObjectTypeAsync("Workload");
        var displayName = user.Attributes.First(a => a.Name == "DisplayName");
        var employeeId = user.Attributes.First(a => a.Name == "EmployeeId");
        var kind = user.Attributes.First(a => a.Name == "Type");

        var importUsers = await CreateImportSyncRuleAsync(source.Id, sourceType, user, "Import Users");
        var importWorkloads = await CreateImportSyncRuleAsync(source.Id, sourceType, workload, "Import Workloads");
        foreach (var rule in new[] { importUsers, importWorkloads })
        {
            rule.InboundOutOfScopeAction = InboundOutOfScopeAction.Disconnect;
            AddImportFlow(rule, sourceType, "DisplayName", displayName);
            AddImportFlow(rule, sourceType, "EmployeeId", employeeId);
        }
        AddImportFlow(importWorkloads, sourceType, "Kind", kind);

        if (!userRuleCoversEverything)
            ScopeToKind(importUsers, sourceType, SearchComparisonType.NotEquals);
        ScopeToKind(importWorkloads, sourceType, SearchComparisonType.Equals);

        var sourceEmployeeId = sourceType.Attributes.Single(a => a.Name == "EmployeeId");
        if (mode == ObjectMatchingRuleMode.ConnectedSystem)
        {
            foreach (var type in new[] { user, workload })
            {
                var matching = MatchingRule(null, type, employeeId, sourceEmployeeId);
                matching.ConnectedSystemObjectType = sourceType;
                matching.ConnectedSystemObjectTypeId = sourceType.Id;
                sourceType.ObjectMatchingRules.Add(matching);
            }
        }
        else
        {
            importUsers.ObjectMatchingRules.Add(MatchingRule(importUsers, user, employeeId, sourceEmployeeId));
            importWorkloads.ObjectMatchingRules.Add(MatchingRule(importWorkloads, workload, employeeId, sourceEmployeeId));
        }

        var exportRules = new List<SyncRule>();
        foreach (var type in new[] { user, workload })
        {
            var rule = await CreateExportSyncRuleAsync(target.Id, targetType, type, $"Export {type.Name}s", true, OutboundDeprovisionAction.Delete);
            AddExportFlow(rule, targetType, "DisplayName", displayName);
            AddExportFlow(rule, targetType, "EmployeeId", employeeId);
            rule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
            {
                Type = SearchGroupType.All,
                Criteria = [new SyncRuleScopingCriteria { MetaverseAttribute = displayName, ComparisonType = SearchComparisonType.HasValue }]
            });
            rule.ObjectMatchingRules.Add(MatchingRule(rule, type, employeeId, targetType.Attributes.Single(a => a.Name == "EmployeeId")));
            exportRules.Add(rule);
        }
        await DbContext.SaveChangesAsync();

        var account = await CreateCsoAsync(source.Id, sourceType, AccountName, "E1");
        SetValue(account, sourceType, "Kind", PersonKind);
        return new Context(source, sourceType, target, targetType, user, workload, displayName, kind, exportRules, account.Id);
    }

    /// <summary>Synchronises the account as a User and has the target accept what that provisions.</summary>
    private async Task<MetaverseObject> ProjectAndProvisionUserAsync(Context ctx)
    {
        await RunFullSyncAsync(ctx.Source);

        var provisioned = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Target.Id);
        provisioned.Status = ConnectedSystemObjectStatus.Normal;
        SetValue(provisioned, ctx.TargetType, "EmployeeId", "E1");
        SetValue(provisioned, ctx.TargetType, "DisplayName", AccountName);
        SyncRepo.ClearAllPendingExports();
        return SyncRepo.MetaverseObjects.Values.Single();
    }

    private async Task SetKindAsync(Context ctx, string kind, string? displayName = null)
    {
        var account = SyncRepo.ConnectedSystemObjects[ctx.AccountId];
        SetValue(account, ctx.SourceType, "Kind", kind);
        if (displayName != null)
            SetValue(account, ctx.SourceType, "DisplayName", displayName);
        await ModifyCsoAsync(account);
    }

    /// <summary>The target's matching rules compute the Employee ID with an expression rather than read an attribute.</summary>
    private static void UseExpressionForTargetMatching(Context ctx)
    {
        foreach (var source in ctx.ExportRules.SelectMany(rule => rule.ObjectMatchingRules).SelectMany(rule => rule.Sources))
        {
            source.ConnectedSystemAttribute = null;
            source.ConnectedSystemAttributeId = null;
            source.Expression = "Upper(cs[\"EmployeeId\"])";
        }
    }

    private void Unjoin(Context ctx) => Unjoin(SyncRepo.ConnectedSystemObjects[ctx.AccountId]);

    private void Unjoin(ConnectedSystemObject account)
    {
        SyncRepo.MetaverseObjects[account.MetaverseObjectId!.Value].ConnectedSystemObjects.RemoveAll(c => c.Id == account.Id);
        account.MetaverseObject = null;
        account.MetaverseObjectId = null;
        account.ClearJoinRecord();
    }

    private void QueueDeletion(Context ctx)
    {
        var account = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Target.Id);
        SyncRepo.SeedPendingExport(new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = ctx.Target.Id,
            ConnectedSystemObjectId = account.Id,
            ConnectedSystemObject = account,
            SourceMetaverseObjectId = account.MetaverseObjectId,
            ChangeType = PendingExportChangeType.Delete,
            Status = PendingExportStatus.Pending
        });
    }

    private static List<string?> ValuesOf(MetaverseObject mvo, MetaverseAttribute attribute) =>
        mvo.AttributeValues.Where(av => av.AttributeId == attribute.Id && !av.NullValue).Select(av => av.StringValue).ToList();

    private List<ActivityRunProfileExecutionItem> ErrorsOf(Activity activity) =>
        SyncRepo.Rpeis.Values.Where(r => r.ActivityId == activity.Id)
            .Concat(activity.RunProfileExecutionItems)
            .DistinctBy(r => r.Id)
            .Where(r => r.ErrorType is not (null or ActivityRunProfileExecutionItemErrorType.NotSet))
            .ToList();

    private static ObjectMatchingRule MatchingRule(SyncRule? syncRule, MetaverseObjectType type, MetaverseAttribute target, ConnectedSystemObjectTypeAttribute source) => new()
    {
        SyncRule = syncRule,
        SyncRuleId = syncRule?.Id,
        Order = 0,
        CaseSensitive = true,
        MetaverseObjectType = type,
        MetaverseObjectTypeId = type.Id,
        TargetMetaverseAttribute = target,
        TargetMetaverseAttributeId = target.Id,
        Sources = [new ObjectMatchingRuleSource { Order = 0, ConnectedSystemAttribute = source, ConnectedSystemAttributeId = source.Id }]
    };

    private static void ScopeToKind(SyncRule rule, ConnectedSystemObjectType type, SearchComparisonType comparison) =>
        rule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria =
            [
                new SyncRuleScopingCriteria
                {
                    ConnectedSystemAttribute = type.Attributes.Single(a => a.Name == "Kind"),
                    ComparisonType = comparison,
                    StringValue = ApplicationKind,
                    CaseSensitive = true
                }
            ]
        });

    private static void AddImportFlow(SyncRule rule, ConnectedSystemObjectType type, string sourceName, MetaverseAttribute target)
    {
        var source = type.Attributes.Single(a => a.Name == sourceName);
        rule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            SyncRule = rule,
            SyncRuleId = rule.Id,
            Priority = 1,
            TargetMetaverseAttribute = target,
            TargetMetaverseAttributeId = target.Id,
            Sources = { new SyncRuleMappingSource { Order = 0, ConnectedSystemAttribute = source, ConnectedSystemAttributeId = source.Id } }
        });
    }

    private static void AddExportFlow(SyncRule rule, ConnectedSystemObjectType type, string targetName, MetaverseAttribute source)
    {
        var target = type.Attributes.Single(a => a.Name == targetName);
        rule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            SyncRule = rule,
            SyncRuleId = rule.Id,
            TargetConnectedSystemAttribute = target,
            TargetConnectedSystemAttributeId = target.Id,
            Sources = { new SyncRuleMappingSource { Order = 0, MetaverseAttribute = source, MetaverseAttributeId = source.Id } }
        });
    }

    private static void SetValue(ConnectedSystemObject cso, ConnectedSystemObjectType type, string attributeName, string value)
    {
        var attribute = type.Attributes.Single(a => a.Name == attributeName);
        cso.AttributeValues.RemoveAll(av => av.AttributeId == attribute.Id);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = attribute.Id,
            Attribute = attribute,
            StringValue = value,
            ConnectedSystemObject = cso
        });
    }

    private async Task<Activity> RunFullSyncAsync(ConnectedSystem connectedSystem)
    {
        var reloaded = await ReloadEntityAsync(connectedSystem);
        var profile = await CreateRunProfileAsync(reloaded.Id, "Full Sync", ConnectedSystemRunType.FullSynchronisation);
        var activity = await CreateActivityAsync(reloaded.Id, profile, ConnectedSystemRunType.FullSynchronisation);
        await new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, reloaded, profile, activity, new CancellationTokenSource())
            .PerformFullSyncAsync();
        return activity;
    }

    private async Task<Activity> RunDeltaSyncAsync(ConnectedSystem connectedSystem)
    {
        var reloaded = await ReloadEntityAsync(connectedSystem);
        var profile = await CreateRunProfileAsync(reloaded.Id, "Delta Sync", ConnectedSystemRunType.DeltaSynchronisation);
        var activity = await CreateActivityAsync(reloaded.Id, profile, ConnectedSystemRunType.DeltaSynchronisation);
        await new SyncDeltaSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, reloaded, profile, activity, new CancellationTokenSource())
            .PerformDeltaSyncAsync();
        return activity;
    }

    #endregion
}
