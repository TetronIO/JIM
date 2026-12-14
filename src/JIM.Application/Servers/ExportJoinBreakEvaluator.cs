// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Data.Common;
using JIM.Data.Repositories;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Utilities;
using Serilog;

namespace JIM.Application.Servers;

/// <summary>
/// Answers, for accounts an export rule's deprovisioning is about to disconnect, whether an enabled import rule still has the
/// account in scope and so holds its join (#3170), with the real import scope evaluation. The decision itself is the pure
/// <see cref="SyncEngine.DecideExportJoinBreak"/>; this class gathers what it needs, as cheaply as the case allows.
/// </summary>
/// <remarks>
/// Cost: an account whose join an export rule made, or whose Connected System and Object Type have no enabled import rule,
/// is answered without any load. An import rule with no scoping criteria has every account in scope, also with no load. Only
/// a scoped import rule needs the account's attribute values, read in one statement for all the accounts asked about in one
/// call (<see cref="DecideAsync"/>); the evaluation-per-account callers ask about one account, so cost one statement each, and
/// only when such a rule exists. Import rules are read once per Connected System for the life of the evaluator. When the
/// values cannot be read or a criterion cannot be evaluated the answer is "undecided", never a guess.
/// </remarks>
internal sealed class ExportJoinBreakEvaluator(ISyncRepository syncRepo, ScopingEvaluationServer scoping)
{
    private readonly Dictionary<int, List<SyncRule>> _importRulesBySystem = [];

    public async Task<Dictionary<Guid, ExportJoinBreakDecision>> DecideAsync(IReadOnlyCollection<ConnectedSystemObject> accounts)
    {
        var decisions = new Dictionary<Guid, ExportJoinBreakDecision>();
        var needingValues = new List<(ConnectedSystemObject Account, List<SyncRule> Rules)>();
        var answers = new Dictionary<Guid, List<(SyncRule ImportRule, bool? InScope)>>();

        foreach (var account in accounts.DistinctBy(account => account.Id))
        {
            if (SyncEngine.IsJoinMadeByExportRule(account))
            {
                decisions[account.Id] = new ExportJoinBreakDecision(ExportJoinBreakOutcome.BreakJoin);
                continue;
            }

            var rules = (await GetImportRulesAsync(account.ConnectedSystemId))
                .Where(rule => rule.ConnectedSystemObjectTypeId == account.TypeId)
                .ToList();
            if (rules.Count == 0)
            {
                decisions[account.Id] = new ExportJoinBreakDecision(ExportJoinBreakOutcome.BreakJoin);
                continue;
            }

            var scopes = new List<(SyncRule ImportRule, bool? InScope)>();
            var scoped = new List<SyncRule>();
            foreach (var rule in rules)
            {
                if (rule.ObjectScopingCriteriaGroups.Count == 0)
                    scopes.Add((rule, true));
                else
                    scoped.Add(rule);
            }

            answers[account.Id] = scopes;
            if (scoped.Count > 0 && !scopes.Any(scope => scope.InScope == true))
                needingValues.Add((account, scoped));
        }

        var values = await LoadValuesAsync(needingValues);
        foreach (var (account, scopedRules) in needingValues)
        {
            foreach (var rule in scopedRules)
                answers[account.Id].Add((rule, values == null ? null : Evaluate(account, rule, values)));
        }

        foreach (var account in accounts.DistinctBy(account => account.Id).Where(account => answers.ContainsKey(account.Id)))
            decisions[account.Id] = SyncEngine.DecideExportJoinBreak(account, answers[account.Id]);

        return decisions;
    }

    public async Task<ExportJoinBreakDecision> DecideAsync(ConnectedSystemObject account) => (await DecideAsync([account]))[account.Id];

    private bool? Evaluate(ConnectedSystemObject account, SyncRule rule, Dictionary<Guid, List<ConnectedSystemObjectAttributeValue>> values)
    {
        // A copy that holds the values the scope reads: the account the caller holds may not have loaded any, and loading them
        // onto it would change what the rest of the evaluation sees.
        var withValues = new ConnectedSystemObject
        {
            Id = account.Id,
            ConnectedSystemId = account.ConnectedSystemId,
            TypeId = account.TypeId,
            Type = account.Type,
            AttributeValues = new(values.GetValueOrDefault(account.Id) ?? [])
        };

        try
        {
            return scoping.IsCsoInScopeForImportRule(withValues, rule);
        }
        catch (InvalidOperationException ex)
        {
            Log.Warning("ExportJoinBreakEvaluator: Could not decide whether Connected System Object {CsoId} is in the scope of import rule {RuleName}, " +
                "so its join is kept: {Message}", account.Id, LogSanitiser.Sanitise(rule.Name), ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Reads what the scoped rules compare, and only that: the values of the attributes their criteria name, in one
    /// statement for every account that needs them. An account any of whose rules cannot list the attributes it reads (an
    /// expression, or a criterion naming none) is read whole instead, in a second statement. Both reads are untracked
    /// scalar projections, so nothing is attached to the account the caller holds or to anything the context tracks.
    /// Null when a read failed, so the accounts' joins are kept.
    /// </summary>
    private async Task<Dictionary<Guid, List<ConnectedSystemObjectAttributeValue>>?> LoadValuesAsync(
        List<(ConnectedSystemObject Account, List<SyncRule> Rules)> needing)
    {
        if (needing.Count == 0)
            return [];

        var narrow = new List<Guid>();
        var whole = new List<Guid>();
        var attributeIds = new HashSet<int>();
        foreach (var (account, rules) in needing)
        {
            var listed = new HashSet<int>();
            if (rules.All(rule => TryListCriteriaAttributeIds(rule, listed)))
            {
                narrow.Add(account.Id);
                attributeIds.UnionWith(listed);
            }
            else
            {
                whole.Add(account.Id);
            }
        }

        try
        {
            var loaded = new List<ConnectedSystemObjectAttributeValue>();
            if (narrow.Count > 0)
                loaded.AddRange(await syncRepo.GetConnectedSystemObjectAttributeValuesAsync(narrow, attributeIds));
            if (whole.Count > 0)
                loaded.AddRange(await syncRepo.GetConnectedSystemObjectAttributeValuesAsync(whole, null));

            return loaded.GroupBy(value => value.ConnectedSystemObject.Id)
                .ToDictionary(group => group.Key, group => group.ToList());
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            Log.Warning(ex, "ExportJoinBreakEvaluator: Could not read the attribute values of {Count} Connected System Object(s) to decide whether an import " +
                "rule still has them in scope, so their joins are kept", needing.Count);
            return null;
        }
    }

    /// <summary>
    /// Adds every attribute the rule's criteria compare to <paramref name="attributeIds"/>, at any depth. False when the
    /// criteria cannot be listed in advance: an expression reads whatever attributes it names, and a criterion with no
    /// attribute leaves nothing to list.
    /// </summary>
    private static bool TryListCriteriaAttributeIds(SyncRule rule, HashSet<int> attributeIds)
    {
        if (ScopingEvaluationServer.HasExpressionCriteria(rule))
            return false;

        return rule.ObjectScopingCriteriaGroups.All(group => TryListCriteriaAttributeIds(group, attributeIds));
    }

    private static bool TryListCriteriaAttributeIds(SyncRuleScopingCriteriaGroup group, HashSet<int> attributeIds)
    {
        foreach (var criterion in group.Criteria)
        {
            var id = criterion.ConnectedSystemAttributeId ?? criterion.ConnectedSystemAttribute?.Id;
            if (!id.HasValue)
                return false;
            attributeIds.Add(id.Value);
        }

        return group.ChildGroups.All(child => TryListCriteriaAttributeIds(child, attributeIds));
    }

    private async Task<List<SyncRule>> GetImportRulesAsync(int connectedSystemId)
    {
        if (_importRulesBySystem.TryGetValue(connectedSystemId, out var cached))
            return cached;

        var rules = (await syncRepo.GetSyncRulesAsync(connectedSystemId, includeDisabled: false))
            .Where(rule => rule.Enabled && rule.Direction == SyncRuleDirection.Import)
            .ToList();
        _importRulesBySystem[connectedSystemId] = rules;
        return rules;
    }
}
