// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Resources;
using JIM.Application.Localisation;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Localisation;
using JIM.Models.Logic;
using JIM.Models.Logic.DTOs;
using JIM.Models.Resources;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using JIM.Models.Transactional;
using JIM.Models.Utility;
using JIM.Utilities;
using Serilog;

namespace JIM.Application.Servers;

/// <summary>
/// Recall of what an export Synchronisation Rule wrote to the accounts it covers (#2826), when the rule is deleted, or one of
/// its Attribute Flow mappings is removed, with Recall chosen: the clearing changes are staged on each account's Pending
/// Export, and each account is recorded on the task's Activity.
/// </summary>
public partial class ConnectedSystemServer
{
    private const int ExportRecallPageSize = 500;

    /// <summary>The most not-found covered Connected System Objects logged one by one; the rest are counted in the summary.</summary>
    private const int ExportRecallMaxNotFoundLogged = 50;

    /// <summary>
    /// Executes a queued <see cref="RecallExportMappingValuesWorkerTask"/> (#2826), on the worker: clears the attribute the
    /// removed mapping wrote from each account the rule covers, unless another rule covering the account, or the rule itself
    /// through another mapping, still writes it.
    /// </summary>
    public async Task<SyncRuleDeletionRecallResult> ExecuteExportMappingRecallAsync(RecallExportMappingValuesWorkerTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        var activity = task.Activity ?? throw new InvalidDataException("ExecuteExportMappingRecallAsync: the task must carry the Activity it was queued under.");

        var syncRule = await GetSyncRuleAsync(task.SyncRuleId)
            ?? throw new InvalidDataException($"ExecuteExportMappingRecallAsync: Synchronisation Rule {task.SyncRuleId} no longer exists; nothing to recall.");
        var attribute = syncRule.ConnectedSystemObjectType?.Attributes.FirstOrDefault(a => a.Id == task.ConnectedSystemAttributeId)
            ?? throw new InvalidDataException($"ExecuteExportMappingRecallAsync: attribute {task.ConnectedSystemAttributeId} is not one of Synchronisation Rule {task.SyncRuleId}'s Object Type's.");

        var result = new SyncRuleDeletionRecallResult();
        if (syncRule.AttributeFlowRules.Any(mapping => mapping.ResolveTargetConnectedSystemAttributeId() == attribute.Id))
        {
            // Another of the rule's mappings writes the attribute, so the rule still owns its value: nothing to clear.
            Log.Information("ExecuteExportMappingRecallAsync: Synchronisation Rule {SyncRuleId} still writes attribute {AttributeId} through another mapping; nothing recalled.",
                syncRule.Id, attribute.Id);
        }
        else
        {
            var departing = new SyncRule
            {
                Id = syncRule.Id,
                Name = syncRule.Name,
                AttributeFlowRules = [new SyncRuleMapping { TargetConnectedSystemAttribute = attribute, TargetConnectedSystemAttributeId = attribute.Id }]
            };
            result = await RecallExportRuleValuesAsync(syncRule, departing, activity,
                nameof(SyncMessages.ExportRuleValuesRecalledOnMappingRemoval));
        }

        activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.ExportMappingRemovalRecalled),
            $"'{attribute.Name}'", result.MetaverseObjectsProcessed, result.PendingExportsStaged);
        Log.Information("ExecuteExportMappingRecallAsync: Synchronisation Rule {SyncRuleId}, attribute {AttributeName}: cleared from {AccountCount} account(s); " +
            "{PendingExportCount} Pending Export(s) staged.", syncRule.Id, LogSanitiser.Sanitise(attribute.Name), result.MetaverseObjectsProcessed, result.PendingExportsStaged);
        return result;
    }

    /// <summary>
    /// Clears what <paramref name="departing"/> writes from each account <paramref name="syncRule"/> is recorded as covering
    /// (#2826), a page at a time, and records each account it changed on <paramref name="activity"/>. An attribute another
    /// enabled export rule covering the account writes (its managing rule, or a rule the coverage record lists) is left as it
    /// is, as is one the account holds no value for. In the result, the processed count is of accounts changed, and the values
    /// recalled are the attributes cleared.
    /// </summary>
    /// <param name="syncRule">The export rule whose coverage record names the accounts, as stored.</param>
    /// <param name="departing">What is being recalled: the rule itself on deletion, or a stand-in carrying only the removed
    /// mapping's attribute.</param>
    /// <param name="activity">The task's Activity, for progress and the per-account items.</param>
    /// <param name="detailMessageKey">The <see cref="SyncMessages"/> key describing why the values were cleared.</param>
    internal async Task<SyncRuleDeletionRecallResult> RecallExportRuleValuesAsync(SyncRule syncRule, SyncRule departing, Activity activity, string detailMessageKey)
    {
        var result = new SyncRuleDeletionRecallResult();
        var recallableAttributeIds = departing.AttributeFlowRules
            .Where(SyncEngine.RecallCanClear)
            .Select(mapping => mapping.TargetConnectedSystemAttribute!.Id)
            .Distinct()
            .ToList();
        if (recallableAttributeIds.Count == 0)
            return result;

        var allSyncRules = await Application.SyncRepo.GetAllSyncRulesAsync();
        var otherExportRules = OtherEnabledExportRules(allSyncRules, syncRule);
        var cache = await Application.ExportEvaluation.BuildExportEvaluationCacheAsync(allSyncRules, [syncRule.ConnectedSystemId]);

        activity.ObjectsToProcess = (await Application.SyncRepo.GetExportRuleCoveredValueCountsAsync(syncRule.Id, recallableAttributeIds)).AccountCount;
        activity.ObjectsProcessed = 0;
        await Application.Repository.Activity.UpdateActivityAsync(activity);

        var notFound = 0;
        var after = Guid.Empty;
        while (true)
        {
            var page = await Application.SyncRepo.GetExportRuleCoveredAccountPageAsync(syncRule.Id, after, ExportRecallPageSize);
            if (page.Count == 0)
                break;
            after = page[^1].ConnectedSystemObjectId;

            var mvoIds = page.Select(entry => entry.MetaverseObjectId).Distinct().ToList();
            await Application.ExportEvaluation.RefreshExportEvaluationCacheForPageAsync(cache, mvoIds);
            var mvos = (await Application.SyncRepo.GetMetaverseObjectsByIdsNoTrackingAsync(mvoIds)).ToDictionary(mvo => mvo.Id);

            var items = new List<ActivityRunProfileExecutionItem>();
            var pairs = page
                .Select(entry => (Entry: entry, Mvo: mvos.GetValueOrDefault(entry.MetaverseObjectId),
                    Account: cache.CsoLookup.TryGetValue((entry.MetaverseObjectId, syncRule.ConnectedSystemId), out var account) && account.Id == entry.ConnectedSystemObjectId ? account : null))
                .ToList();

            // A covered Connected System Object the cache cannot supply is not recalled. That can be legitimate (the object was
            // re-joined elsewhere since coverage was recorded), so the run carries on, but it is never skipped silently.
            foreach (var missing in pairs.Where(pair => pair.Mvo == null || pair.Account == null))
            {
                notFound++;
                if (notFound <= ExportRecallMaxNotFoundLogged)
                    Log.Warning("RecallExportRuleValuesAsync: Synchronisation Rule {SyncRuleId} covers Connected System Object {ConnectedSystemObjectId} " +
                                "(Metaverse Object {MetaverseObjectId}) but it was not found for recall; nothing was recalled from it.",
                        syncRule.Id, missing.Entry.ConnectedSystemObjectId, missing.Entry.MetaverseObjectId);
            }

            var accounts = pairs
                .Where(pair => pair.Mvo != null && pair.Account is { Status: ConnectedSystemObjectStatus.Normal })
                .Select(pair => (Mvo: pair.Mvo!, Account: pair.Account!));
            foreach (var (mvo, account) in accounts)
            {
                var stillCovering = ExportRulesStillCoveringAccount(otherExportRules, account, cache);
                var changes = SyncEngine.PlanExportRuleRecall(departing, stillCovering, attributeId =>
                    cache.CsoAttributeValues[(account.Id, attributeId)].Any() ||
                    cache.PartiallyLoadedCsoAttributeValues.ContainsKey((account.Id, attributeId)));
                if (changes.Count == 0)
                    continue;

                // The clears answer the deletion or removal itself, not the rule or mapping, which no longer exist or no
                // longer write the attribute: attributed to a rule, they would be withdrawn as having no authority before
                // they could be exported. The rule's name is kept on each, for the history.
                foreach (var change in changes)
                    change.SyncRuleId = null;

                if (await Application.ExportEvaluation.StageExportRuleRecallAsync(mvo, syncRule, changes, cache))
                    result.PendingExportsStaged++;
                result.MetaverseObjectsProcessed++;
                result.ValuesRecalled += changes.Count;
                result.AttributesCleared += changes.Count;
                items.Add(BuildExportRecallExecutionItem(mvo, account, syncRule, changes, detailMessageKey));
            }

            await Application.Activities.AddRunProfileExecutionItemsAsync(activity, items);
            activity.ObjectsProcessed += items.Count;
            await Application.Repository.Activity.UpdateActivityAsync(activity);
        }

        if (notFound > 0)
            Log.Warning("RecallExportRuleValuesAsync: Synchronisation Rule {SyncRuleId}: {NotFoundCount} covered Connected System Object(s) were not found " +
                        "and nothing was recalled from them.", syncRule.Id, notFound);
        Log.Information("RecallExportRuleValuesAsync: Synchronisation Rule {SyncRuleId}: {Processed} Connected System Object(s) changed, " +
                        "{PendingExportCount} Pending Export(s) staged, {NotFoundCount} not found.",
            syncRule.Id, result.MetaverseObjectsProcessed, result.PendingExportsStaged, notFound);
        return result;
    }

    /// <summary>
    /// The other enabled export rules that write the same Object Type of the same Connected System as
    /// <paramref name="syncRule"/>: the only rules that can still cover an account it covers. One selection, shared by the
    /// recall and by its preview, so the two cannot disagree about which rules count.
    /// </summary>
    internal static List<SyncRule> OtherEnabledExportRules(IEnumerable<SyncRule> allSyncRules, SyncRule syncRule) =>
        allSyncRules
            .Where(rule => rule.Enabled && rule.Direction == SyncRuleDirection.Export && rule.Id != syncRule.Id &&
                           rule.ConnectedSystemId == syncRule.ConnectedSystemId && rule.ConnectedSystemObjectTypeId == syncRule.ConnectedSystemObjectTypeId)
            .ToList();

    /// <summary>
    /// Of <paramref name="otherExportRules"/>, those still covering <paramref name="account"/>: its managing rule and any rule
    /// the account's coverage record lists. What these write is not cleared when a rule leaves. One selection, shared by the
    /// recall and by its preview.
    /// </summary>
    internal static List<SyncRule> ExportRulesStillCoveringAccount(IEnumerable<SyncRule> otherExportRules, ConnectedSystemObject account,
        ExportEvaluationCache cache)
    {
        var recorded = cache.Coverage!.TryGetValue(account.Id, out var held) ? held : [];
        var managingRuleId = SyncEngine.ManagingExportRuleId(account);
        return otherExportRules.Where(rule => rule.Id == managingRuleId || recorded.Contains(rule.Id)).ToList();
    }

    /// <summary>
    /// The execution item recording an account whose values an export rule's deletion or mapping removal cleared (#2826).
    /// </summary>
    private static ActivityRunProfileExecutionItem BuildExportRecallExecutionItem(MetaverseObject mvo, ConnectedSystemObject account,
        SyncRule syncRule, List<PendingExportAttributeValueChange> changes, string detailMessageKey)
    {
        var item = new ActivityRunProfileExecutionItem
        {
            Id = TimeOrderedIds.New(),
            ObjectChangeType = ObjectChangeType.AttributeFlow,
            DisplayNameSnapshot = mvo.NameOrId,
            ObjectTypeSnapshot = mvo.Type?.Name
        };
        var attributeNames = string.Join(", ", changes.Select(change => change.Attribute?.Name ?? change.AttributeId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        item.SyncOutcomes.Add(new ActivityRunProfileExecutionItemSyncOutcome
        {
            OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled,
            TargetEntityId = account.Id,
            TargetEntityDescription = syncRule.ConnectedSystem?.Name,
            SyncRuleId = syncRule.Id,
            SyncRuleName = syncRule.Name,
            DetailMessage = JimMessage.Create(MessageCatalogues.Sync, detailMessageKey, syncRule.Name, attributeNames).ToEnglish(),
            DetailCount = changes.Count,
            Ordinal = 0
        });
        item.OutcomeSummary = $"{ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled}:1";
        return item;
    }
}
