// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Servers;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using JIM.Models.Transactional;
using JIM.Worker.Processors;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// The arrangement shared by the workflow tests of an export Synchronisation Rule on a SURVIVING Connected System losing a
/// Metaverse Object from its scope because something else is removed: a Connected System's deletion, or a Synchronisation
/// Rule's deletion with value recall. HR projects and contributes DisplayName and EmployeeId; AD has a base rule and an add-on
/// rule exporting them, and real synchronisation runs provision the account.
/// </summary>
public abstract class ExportRuleScopeExitWorkflowTestBase : SynchronisedDeprovisioningTestBase
{
    protected enum AddOnScope
    {
        /// <summary>The add-on rule covers everyone, so only the base rule's scope can move.</summary>
        None,

        /// <summary>In scope while the Metaverse Object's EmployeeId starts with "EMP".</summary>
        EmployeeIdStartsWithEmp,

        /// <summary>In scope while the identity holds a Connected System Object of the HR Object Type (a connection criterion).</summary>
        ConnectionToHr
    }

    protected sealed record Arrangement(ConnectedSystem Hr, ConnectedSystemObject JaneHrObject, ConnectedSystem Ad, SyncRule Base, SyncRule AddOn,
        ConnectedSystemObjectType HrType, SyncRule HrImport);

    protected async Task<Arrangement> ArrangeAsync(OutboundOutOfScopeAction action, AddOnScope addOnScope, bool recallOnObsoletion = true,
        bool addOnProvisions = false, bool baseScopedOnDisplayName = false, bool adHasImportRule = false)
    {
        var mvType = await CreateMvObjectTypeAsync("Person");
        var mvDisplayName = mvType.Attributes.First(x => x.Name == "DisplayName");
        var mvEmployeeId = mvType.Attributes.First(x => x.Name == "EmployeeId");

        var hr = await CreateConnectedSystemAsync("HR");
        var hrType = await CreateCsoTypeAsync(hr.Id, "User",
        [
            new ConnectedSystemObjectTypeAttribute { Name = "ExternalId", Type = AttributeDataType.Guid, IsExternalId = true, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "DisplayName", Type = AttributeDataType.Text, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "EmployeeId", Type = AttributeDataType.Text, Selected = true }
        ]);
        hrType.RemoveContributedAttributesOnObsoletion = recallOnObsoletion;
        var hrImport = await CreateImportSyncRuleAsync(hr.Id, hrType, mvType, "HR Import");
        hrImport.AttributeFlowRules.Add(BuildDirectImportMapping(hrImport, mvDisplayName, hrType.Attributes.Single(x => x.Name == "DisplayName")));
        hrImport.AttributeFlowRules.Add(BuildDirectImportMapping(hrImport, mvEmployeeId, hrType.Attributes.Single(x => x.Name == "EmployeeId")));
        var jane = await CreateCsoAsync(hr.Id, hrType, "Jane Smith", "EMP001");

        var ad = await CreateConnectedSystemAsync("AD");
        var adType = await CreateCsoTypeAsync(ad.Id, "user",
        [
            new ConnectedSystemObjectTypeAttribute { Name = "ExternalId", Type = AttributeDataType.Guid, IsExternalId = true, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "DisplayName", Type = AttributeDataType.Text, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "EmployeeId", Type = AttributeDataType.Text, Selected = true }
        ]);
        // A second import source for the Person type: while one remains, a synchronisation recalls what an obsoleted object
        // contributed (#1570); with HR the only source it keeps the values as last known state, which is not what a deletion does.
        if (adHasImportRule)
            await CreateImportSyncRuleAsync(ad.Id, adType, mvType, "AD Import");
        var baseRule = await CreateExportSyncRuleAsync(ad.Id, adType, mvType, "AD Base Accounts");
        AddExportFlow(baseRule, adType, "DisplayName", mvDisplayName);
        var addOn = await CreateExportSyncRuleAsync(ad.Id, adType, mvType, "AD Manager Attributes", enableProvisioning: addOnProvisions);
        AddExportFlow(addOn, adType, "EmployeeId", mvEmployeeId);
        addOn.OutboundOutOfScopeAction = action;
        baseRule.OutboundOutOfScopeAction = action;

        switch (addOnScope)
        {
            case AddOnScope.EmployeeIdStartsWithEmp:
                addOn.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
                {
                    Type = SearchGroupType.All,
                    Criteria = [new SyncRuleScopingCriteria { MetaverseAttribute = mvEmployeeId, ComparisonType = SearchComparisonType.StartsWith, StringValue = "EMP", CaseSensitive = true }]
                });
                break;
            case AddOnScope.ConnectionToHr:
                addOn.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
                {
                    Type = SearchGroupType.All,
                    Criteria = [new SyncRuleScopingCriteria { ConnectedObjectType = hrType, ConnectedObjectTypeId = hrType.Id, ComparisonType = SearchComparisonType.HasValue }]
                });
                break;
        }

        if (baseScopedOnDisplayName)
        {
            baseRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
            {
                Type = SearchGroupType.All,
                Criteria = [new SyncRuleScopingCriteria { MetaverseAttribute = mvDisplayName, ComparisonType = SearchComparisonType.Equals, StringValue = "Jane Smith", CaseSensitive = true }]
            });
        }

        // Rules created since coverage recording began; each sends everything when it starts covering an account.
        baseRule.CoverageRecordedAt = DateTime.UtcNow;
        addOn.CoverageRecordedAt = DateTime.UtcNow;
        await DbContext.SaveChangesAsync();

        var arrangement = new Arrangement(hr, jane, ad, baseRule, addOn, hrType, hrImport);

        // Real synchronisation provisions the account; applying its Pending Exports is what the target's export does.
        await RunSyncAsync(hr, "Joiner");
        ApplyStagedExports(ad);
        return arrangement;
    }

    /// <summary>
    /// A real synchronisation in which the add-on rule, still in scope, queues an Update for the account that is not exported:
    /// HR's EmployeeId moves from EMP001 to EMP002.
    /// </summary>
    protected async Task QueueAddOnChangeAsync(Arrangement a)
    {
        SetHrValue(a, "EmployeeId", "EMP002");
        await ModifyCsoAsync(a.JaneHrObject);
        await RunSyncAsync(a.Hr, "Queue a change");
    }

    /// <summary>
    /// Stops the context tracking the rows the arrangement's synchronisation runs left modified, which the in-memory store no
    /// longer holds under that key (the runs write through the sync repository), so a later save of an unrelated change does not
    /// try to update them.
    /// </summary>
    protected void DetachModifiedEntries()
    {
        foreach (var entry in DbContext.ChangeTracker.Entries().Where(e => e.State == Microsoft.EntityFrameworkCore.EntityState.Modified).ToList())
            entry.State = Microsoft.EntityFrameworkCore.EntityState.Detached;
    }

    protected void SetHrValue(Arrangement a, string attributeName, string value) =>
        a.JaneHrObject.AttributeValues.Single(v => v.Attribute?.Name == attributeName).StringValue = value;

    protected async Task<Activity> RunSyncAsync(ConnectedSystem system, string label)
    {
        var profile = await CreateRunProfileAsync(system.Id, label, ConnectedSystemRunType.FullSynchronisation);
        var reloaded = await ReloadEntityAsync(system);
        var activity = await CreateActivityAsync(reloaded.Id, profile, ConnectedSystemRunType.FullSynchronisation);
        await new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, reloaded, profile, activity, new CancellationTokenSource())
            .PerformFullSyncAsync();
        return activity;
    }

    protected static HashSet<string?> UpdatedAttributes(IEnumerable<PreviewDelta> deltas, Guid accountId) =>
        deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageUpdateExport && d.ConnectedSystemObjectId == accountId)
            .Select(d => d.AttributeName).ToHashSet();

    protected ConnectedSystemObject AdAccount(Arrangement a) =>
        SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == a.Ad.Id);

    protected IEnumerable<PendingExportAttributeValueChange> PendingChanges(Arrangement a) =>
        SyncRepo.PendingExports.Values
            .Where(pe => pe.ConnectedSystemObjectId == AdAccount(a).Id && pe.ChangeType == PendingExportChangeType.Update)
            .SelectMany(pe => pe.AttributeValueChanges);

    protected HashSet<string?> StagedAttributeNames(Arrangement a) => PendingChanges(a).Select(c => c.Attribute?.Name).ToHashSet();

    /// <summary>The attributes a Pending Export on the account clears: a RemoveAll, or an all-null Update (how a single-valued attribute is cleared).</summary>
    protected HashSet<string?> ClearedAttributeNames(Arrangement a) =>
        PendingChanges(a).Where(c => c.ChangeType == PendingExportAttributeChangeType.RemoveAll ||
                                     (c.ChangeType == PendingExportAttributeChangeType.Update && c.StringValue == null))
            .Select(c => c.Attribute?.Name).ToHashSet();

    protected List<PendingExportAttributeValueChange> QueuedAddOnChanges(Arrangement a) =>
        PendingChanges(a)
            .Where(c => c.SyncRuleId == a.AddOn.Id && c.Status is PendingExportAttributeChangeStatus.Pending or PendingExportAttributeChangeStatus.ExportedNotConfirmed
                        && c.ChangeType is PendingExportAttributeChangeType.Add or PendingExportAttributeChangeType.Update
                        && c.StringValue != null)
            .ToList();

    protected static string Describe(PendingExportAttributeValueChange change) =>
        $"{change.Attribute?.Name}={change.StringValue ?? "(null)"} [{change.ChangeType}, {change.Status}, rule {change.SyncRuleId}]";

    protected static List<ActivityRunProfileExecutionItemSyncOutcomeType> OutcomeTypes(Activity activity)
    {
        var types = new List<ActivityRunProfileExecutionItemSyncOutcomeType>();
        void Walk(IEnumerable<ActivityRunProfileExecutionItemSyncOutcome> outcomes)
        {
            foreach (var outcome in outcomes)
            {
                types.Add(outcome.OutcomeType);
                Walk(outcome.Children);
            }
        }
        foreach (var item in activity.RunProfileExecutionItems)
            Walk(item.SyncOutcomes);
        return types;
    }

    protected static void AddExportFlow(SyncRule rule, ConnectedSystemObjectType csoType, string csAttributeName, MetaverseAttribute source)
    {
        var target = csoType.Attributes.Single(x => x.Name == csAttributeName);
        rule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            SyncRule = rule,
            SyncRuleId = rule.Id,
            TargetConnectedSystemAttribute = target,
            TargetConnectedSystemAttributeId = target.Id,
            Sources = { new SyncRuleMappingSource { Order = 0, MetaverseAttribute = source, MetaverseAttributeId = source.Id } }
        });
    }
}
