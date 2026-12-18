// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Enums;
using JIM.Models.Localisation;
using JIM.Models.Logic;
using JIM.Models.Resources;
using JIM.Models.Utility;
using Serilog;

namespace JIM.Application.Servers;

/// <summary>
/// The hand-over that is part of deleting an export Synchronisation Rule, under Recall and under Keep (#3293): each Connected
/// System Object the rule manages that another enabled provisioning export rule covers is handed to that rule, which manages it
/// from then on, rather than being left joined and managed by no rule (a state nothing can end, since a hand-over needs the
/// departed rule to still exist). Nothing is deprovisioned, and the new rule's Attribute Flows apply at the object's next
/// synchronisation.
/// </summary>
public partial class ConnectedSystemServer
{
    private const int ExportRuleHandOverRecordChunkSize = 500;

    /// <summary>
    /// How many Connected System Objects deleting <paramref name="departing"/> would hand to another export rule (#3293): the
    /// objects it manages that a candidate (<see cref="ExportRuleHandOverCandidates"/>) covers. A count query only.
    /// </summary>
    private async Task<int> CountExportRuleHandOversAsync(SyncRule departing)
    {
        var candidates = ExportRuleHandOverCandidates(await Application.SyncRepo.GetAllSyncRulesAsync(), departing);
        return candidates.Count == 0
            ? 0
            : await Application.SyncRepo.CountExportRuleHandOversAsync(departing.Id, candidates.Select(rule => rule.Id).ToList());
    }

    /// <summary>
    /// Hands the Connected System Objects the departing export rule manages to the other export rule that covers each (#3293),
    /// and records each on <paramref name="activity"/> as a Run Profile Execution Item. Must run BEFORE the rule is deleted, which
    /// clears every join's rule, and after any recall, which counts the covering rule's coverage record as it stood.
    /// </summary>
    /// <param name="departing">The export rule being deleted, as stored.</param>
    /// <param name="activity">The Activity to record the hand-overs on.</param>
    /// <returns>How many Connected System Objects were handed over.</returns>
    internal async Task<int> HandOverDepartingExportRuleObjectsAsync(SyncRule departing, Activity activity)
    {
        ArgumentNullException.ThrowIfNull(departing);
        ArgumentNullException.ThrowIfNull(activity);
        if (departing.Direction != SyncRuleDirection.Export)
            return 0;

        var candidates = ExportRuleHandOverCandidates(await Application.SyncRepo.GetAllSyncRulesAsync(), departing);
        if (candidates.Count == 0)
            return 0;

        var handedOver = await Application.SyncRepo.HandOverExportRuleManagedObjectsAsync(departing.Id, candidates);
        if (handedOver.Count == 0)
            return 0;

        var ruleById = candidates.ToDictionary(rule => rule.Id);
        foreach (var chunk in handedOver.Chunk(ExportRuleHandOverRecordChunkSize))
        {
            var mvoIds = chunk.Select(entry => entry.MetaverseObjectId).Distinct().ToList();
            var mvos = (await Application.SyncRepo.GetMetaverseObjectsByIdsNoTrackingAsync(mvoIds)).ToDictionary(mvo => mvo.Id);

            var items = chunk.Select(entry =>
            {
                var newRule = ruleById[entry.SyncRuleId];
                var mvo = mvos.GetValueOrDefault(entry.MetaverseObjectId);
                var item = new ActivityRunProfileExecutionItem
                {
                    Id = TimeOrderedIds.New(),
                    ObjectChangeType = ObjectChangeType.AttributeFlow,
                    DisplayNameSnapshot = mvo?.NameOrId ?? entry.MetaverseObjectId.ToString(),
                    ObjectTypeSnapshot = mvo?.Type?.Name
                };
                item.SyncOutcomes.Add(new ActivityRunProfileExecutionItemSyncOutcome
                {
                    OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule,
                    TargetEntityId = entry.ConnectedSystemObjectId,
                    TargetEntityDescription = departing.ConnectedSystem?.Name,
                    SyncRuleId = newRule.Id,
                    SyncRuleName = newRule.Name,
                    DetailMessageDetail = JimMessage.Create(MessageCatalogues.Sync, nameof(SyncMessages.ExportRuleHandOverOnDeletion), departing.Name, newRule.Name),
                    Ordinal = 0
                });
                item.OutcomeSummary = $"{ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule}:1";
                return item;
            }).ToList();

            await Application.Activities.AddRunProfileExecutionItemsAsync(activity, items);
        }

        Log.Information("HandOverDepartingExportRuleObjectsAsync: Synchronisation Rule {SyncRuleId}: {HandedOverCount} Connected System Object(s) " +
                        "handed to another export rule ({CandidateCount} candidate rule(s)); nothing deprovisioned.",
            departing.Id, handedOver.Count, candidates.Count);
        return handedOver.Count;
    }
}
