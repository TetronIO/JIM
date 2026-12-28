// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;
using System.Globalization;
using JIM.Application.Servers.Scoping;
using JIM.Application.Utilities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Logic.Scoping;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using JIM.Models.Sync;
using JIM.Models.Transactional;
using JIM.Models.Utility;

namespace JIM.Application.Servers;

public partial class MetaverseServer
{
    /// <summary>
    /// Clock skew allowed between the host that created an Activity and the Worker that made a join within it, when
    /// matching a join to its Activity by time.
    /// </summary>
    private static readonly TimeSpan JoinActivityWindowTolerance = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Explains why a Metaverse Object is connected where it is, and, on request, why it is not connected elsewhere
    /// (#348). Each joined connection carries how it was joined and the scoping of every relevant enabled
    /// Synchronisation Rule, evaluated now; each enabled export rule whose Connected System holds no object joined to
    /// this one becomes a not-connected entry with its reason, hint, bullets and summary. Returns null for an unknown
    /// Metaverse Object.
    /// </summary>
    /// <param name="metaverseObjectId">The Metaverse Object to explain.</param>
    /// <param name="includeNotConnected">Whether to evaluate the not-connected entries as well; null in the result
    /// when not.</param>
    /// <remarks>
    /// A fixed number of reads, whatever the number of rules, criteria or connections: the Metaverse Object's header,
    /// its joined objects, the type's enabled rules with their scoping trees, the joined objects' Pending Exports, the
    /// Metaverse Object's values for the criteria attributes, the joined objects' values for theirs, and the join
    /// history. Every evaluation then runs in memory against one instant, so relative dates resolve identically
    /// throughout.
    /// </remarks>
    public async Task<MetaverseObjectConnectionExplanations?> GetMetaverseObjectConnectionExplanationsAsync(Guid metaverseObjectId, bool includeNotConnected)
    {
        var header = await Application.Repository.Metaverse.GetMetaverseObjectHeaderAsync(metaverseObjectId);
        if (header == null)
            return null;

        var evaluatedAt = DateTime.UtcNow;
        var joinedObjects = await Application.Repository.ConnectedSystems.GetConnectedSystemObjectsCoreByMetaverseObjectIdAsync(metaverseObjectId);
        var rules = (await Application.Repository.ConnectedSystems.GetSyncRulesForScopingExplanationAsync(header.TypeId))
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        await AttachScopedSchemasAsync(rules, header.TypeId);

        var joinedSystemIds = joinedObjects.Select(cso => cso.ConnectedSystemId).ToHashSet();
        var rulesOnJoinedSystems = rules.Where(r => joinedSystemIds.Contains(r.ConnectedSystemId)).ToList();
        var notConnectedRules = includeNotConnected
            ? rules
                .Where(r => r.Direction == SyncRuleDirection.Export
                    && !joinedSystemIds.Contains(r.ConnectedSystemId)
                    && r.ConnectedSystem.Status != ConnectedSystemStatus.Deleting)
                .OrderBy(r => r.ConnectedSystem.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : [];

        // Export rules on a joined system explain the connection (same object type) or conflict with it (another
        // type); import rules matter only for the object type they read.
        var exportRulesToEvaluate = rulesOnJoinedSystems.Where(r => r.Direction == SyncRuleDirection.Export).Concat(notConnectedRules).ToList();
        var importRulesByConnection = joinedObjects.ToDictionary(cso => cso.Id, cso => rulesOnJoinedSystems
            .Where(r => r.Direction == SyncRuleDirection.Import && r.ConnectedSystemId == cso.ConnectedSystemId && r.ConnectedSystemObjectTypeId == cso.TypeId)
            .ToList());

        // The criteria's attributes are enough for attribute criteria; an expression criterion (#2054) reads its inputs by
        // name from the whole object, so where one is in play the whole object is read instead.
        var metaverseObject = new MetaverseObject { Id = metaverseObjectId };
        if (exportRulesToEvaluate.Any(ScopingEvaluationServer.HasExpressionCriteria))
        {
            metaverseObject = await Application.Repository.Metaverse.GetMetaverseObjectAsync(metaverseObjectId) ?? metaverseObject;
        }
        else
        {
            var metaverseAttributeIds = CriteriaAttributeIds(exportRulesToEvaluate, criterion => criterion.MetaverseAttribute?.Id);
            if (metaverseAttributeIds.Count > 0)
                metaverseObject.AttributeValues = new(await Application.Repository.Metaverse.GetMetaverseObjectAttributeValuesAsync(metaverseObjectId, metaverseAttributeIds));
        }

        var objectValues = await LoadConnectedSystemObjectScopingValuesAsync(importRulesByConnection);

        var pendingExports = joinedObjects.Count > 0
            ? await Application.Repository.ConnectedSystems.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(joinedObjects.Select(cso => cso.Id))
            : new Dictionary<Guid, PendingExport>();

        var pendingProvisioningQueuedBy = joinedObjects
            .Where(cso => cso.Status == ConnectedSystemObjectStatus.PendingProvisioning)
            .Select(cso => (cso.Id, QueuedBy: pendingExports.GetValueOrDefault(cso.Id)?.QueuedByRunProfileExecutionItemId))
            .Where(p => p.QueuedBy.HasValue)
            .ToDictionary(p => p.Id, p => p.QueuedBy!.Value);
        var joinHistory = joinedObjects.Count > 0
            ? await Application.Repository.ConnectedSystems.GetJoinHistoryAsync(joinedObjects.Select(cso => cso.Id).ToList(), pendingProvisioningQueuedBy)
            : [];

        // The Object Matching Rules that made the matching joins (#2052), so each join can say what it compared.
        var joiningRuleIds = joinedObjects.Where(cso => cso.JoinObjectMatchingRuleId.HasValue)
            .Select(cso => cso.JoinObjectMatchingRuleId!.Value).Distinct().ToList();
        var joiningRules = joiningRuleIds.Count > 0
            ? (await Application.Repository.ConnectedSystems.GetObjectMatchingRulesAsync(joiningRuleIds)).ToDictionary(r => r.Id)
            : new Dictionary<int, ObjectMatchingRule>();

        // Connection criteria (#2021) read the joined objects already loaded above, so they cost no further read.
        var connections = MetaverseObjectConnections.FromJoined(metaverseObjectId, joinedObjects);
        var scoping = Application.ScopingEvaluation;
        var exportExplanations = exportRulesToEvaluate
            .DistinctBy(r => r.Id)
            .ToDictionary(r => r.Id, r => scoping.ExplainMvoForExportRule(metaverseObject, r, evaluatedAt, connections));

        var result = new MetaverseObjectConnectionExplanations
        {
            MetaverseObjectId = metaverseObjectId,
            DisplayName = header.Name,
            EvaluatedAt = evaluatedAt
        };

        foreach (var cso in joinedObjects)
        {
            var importRules = importRulesByConnection[cso.Id];
            var exportRules = rulesOnJoinedSystems
                .Where(r => r.Direction == SyncRuleDirection.Export && r.ConnectedSystemId == cso.ConnectedSystemId)
                .ToList();
            pendingExports.TryGetValue(cso.Id, out var pendingExport);

            var row = new MetaverseObjectConnectionExplanation();
            PopulateConnectionRow(row, cso, isSource: importRules.Count > 0,
                isTarget: exportRules.Any(r => r.ConnectedSystemObjectTypeId == cso.TypeId), pendingExport);

            row.Join = BuildJoinRecord(cso, pendingExport, joinHistory, rules, joiningRules);

            var objectForScoping = importRules.Any(ScopingEvaluationServer.HasExpressionCriteria)
                ? await Application.Repository.ConnectedSystems.GetConnectedSystemObjectAsync(cso.ConnectedSystemId, cso.Id) ?? cso
                : new ConnectedSystemObject
                {
                    Id = cso.Id,
                    AttributeValues = objectValues.TryGetValue(cso.Id, out var values) ? new(values) : []
                };
            row.Scoping = importRules.Select(r => scoping.ExplainCsoForImportRule(objectForScoping, r, evaluatedAt))
                .Concat(exportRules.Where(r => r.ConnectedSystemObjectTypeId == cso.TypeId).Select(r => exportExplanations[r.Id]))
                .OrderBy(e => e.SyncRuleName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            row.Conflicts = exportRules
                .Select(r => (Rule: r, Conflict: SyncEngine.DetectExportObjectTypeConflict(metaverseObject, r, cso)))
                .Where(c => c.Conflict != null)
                .Select(c => BuildConflict(c.Rule, c.Conflict!, cso.ConnectedSystem.Name, exportExplanations[c.Rule.Id]))
                .ToList();

            result.Connections.Add(row);
        }

        if (includeNotConnected)
            result.NotConnected = notConnectedRules
                .Select(r => BuildNotConnectedEntry(r, exportExplanations[r.Id], header.Name, header.ScopeReviewPending))
                .ToList();

        return result;
    }

    /// <summary>
    /// An enabled export rule that cannot connect because the connection holds the Metaverse Object's slot in its
    /// Connected System (D6), worded as synchronisation reports it.
    /// </summary>
    private static ConnectionObjectTypeConflict BuildConflict(SyncRule rule, ExportObjectTypeConflict conflict, string connectedSystemName,
        ScopingExplanation scoping) => new()
    {
        SyncRuleId = rule.Id,
        SyncRuleName = rule.Name,
        TargetObjectTypeName = conflict.TargetObjectTypeName,
        ExistingObjectTypeName = conflict.ExistingObjectTypeName,
        Description = ScopingExplanationSummariser.DescribeObjectTypeConflict(rule.Name, conflict.TargetObjectTypeName,
            conflict.ExistingObjectTypeName, connectedSystemName),
        DescriptionDetail = ScopingExplanationSummariser.DescribeObjectTypeConflictMessage(rule.Name, conflict.TargetObjectTypeName,
            conflict.ExistingObjectTypeName, connectedSystemName),
        Scoping = scoping
    };

    /// <summary>
    /// Gives each rule with an expression criterion its scoped object type with that type's attributes (#2054). The rules
    /// are loaded as a lean projection, and an expression's inputs are checked against the scoped type's attributes:
    /// without them every expression criterion would read as one that cannot be evaluated.
    /// </summary>
    private async Task AttachScopedSchemasAsync(List<SyncRule> rules, int metaverseObjectTypeId)
    {
        var expressionRules = rules.Where(ScopingEvaluationServer.HasExpressionCriteria).ToList();
        if (expressionRules.Count == 0)
            return;

        if (expressionRules.Any(r => r.Direction == SyncRuleDirection.Export))
        {
            var metaverseObjectType = await Application.Repository.Metaverse.GetMetaverseObjectTypeAsync(metaverseObjectTypeId, includeChildObjects: true);
            foreach (var rule in expressionRules.Where(r => r.Direction == SyncRuleDirection.Export))
                rule.MetaverseObjectType = metaverseObjectType ?? rule.MetaverseObjectType;
        }

        foreach (var typeRules in expressionRules.Where(r => r.Direction == SyncRuleDirection.Import).GroupBy(r => r.ConnectedSystemObjectTypeId))
        {
            var objectType = await Application.Repository.ConnectedSystems.GetObjectTypeAsync(typeRules.Key);
            foreach (var rule in typeRules)
                rule.ConnectedSystemObjectType = objectType ?? rule.ConnectedSystemObjectType;
        }
    }

    /// <summary>
    /// Loads every joined object's values for the attributes its import rules' criteria compare, in one read.
    /// </summary>
    private async Task<Dictionary<Guid, List<ConnectedSystemObjectAttributeValue>>> LoadConnectedSystemObjectScopingValuesAsync(
        Dictionary<Guid, List<SyncRule>> importRulesByConnection)
    {
        var objectIds = importRulesByConnection.Where(p => p.Value.Count > 0).Select(p => p.Key).ToList();
        var attributeIds = CriteriaAttributeIds(importRulesByConnection.Values.SelectMany(r => r), criterion => criterion.ConnectedSystemAttribute?.Id);
        if (objectIds.Count == 0 || attributeIds.Count == 0)
            return [];

        var values = await Application.Repository.ConnectedSystems.GetConnectedSystemObjectAttributeValuesAsync(objectIds, attributeIds);
        return values.GroupBy(v => v.ConnectedSystemObject.Id).ToDictionary(g => g.Key, g => g.ToList());
    }

    /// <summary>
    /// Every attribute the rules' scoping criteria compare, at any depth.
    /// </summary>
    private static HashSet<int> CriteriaAttributeIds(IEnumerable<SyncRule> rules, Func<SyncRuleScopingCriteria, int?> attributeId)
    {
        var ids = new HashSet<int>();
        foreach (var group in rules.SelectMany(r => r.ObjectScopingCriteriaGroups))
            AddCriteriaAttributeIds(group, attributeId, ids);
        return ids;
    }

    private static void AddCriteriaAttributeIds(SyncRuleScopingCriteriaGroup group, Func<SyncRuleScopingCriteria, int?> attributeId, HashSet<int> ids)
    {
        foreach (var id in group.Criteria.Select(attributeId).Where(id => id.HasValue))
            ids.Add(id!.Value);
        foreach (var child in group.ChildGroups)
            AddCriteriaAttributeIds(child, attributeId, ids);
    }

    /// <summary>
    /// How a connection was joined: the rule recorded on the object when it was joined; for an object joined before
    /// joins were recorded, the rule its history names, where history still holds it; otherwise not recorded. The
    /// Activity link comes from history either way.
    /// </summary>
    private static JoinRecord BuildJoinRecord(ConnectedSystemObject cso, PendingExport? pendingExport, List<JoinHistoryEntry> joinHistory,
        List<SyncRule> rules, Dictionary<int, ObjectMatchingRule> joiningRules)
    {
        var evidence = FindJoinEvidence(cso, joinHistory);
        var record = new JoinRecord
        {
            JoinType = cso.JoinType,
            DateJoined = cso.DateJoined,
            ActivityId = evidence?.ActivityId,
            RunProfileExecutionItemId = evidence?.RunProfileExecutionItemId
        };

        if (cso.JoinMethod.HasValue || cso.JoinSyncRuleName != null)
        {
            record.Method = cso.JoinMethod;
            record.SyncRuleId = cso.JoinSyncRuleId;
            record.SyncRuleName = cso.JoinSyncRuleName;
            record.Source = JoinRecordSource.Recorded;
        }
        else if (cso.Status == ConnectedSystemObjectStatus.PendingProvisioning && pendingExport?.ProvisioningSyncRuleId is { } provisioningRuleId)
        {
            // Still pending: the Pending Export names the rule that is provisioning it.
            record.Method = ConnectedSystemObjectJoinMethod.Provisioning;
            record.SyncRuleId = provisioningRuleId;
            record.SyncRuleName = rules.FirstOrDefault(r => r.Id == provisioningRuleId)?.Name ?? evidence?.SyncRuleName;
            record.Source = record.SyncRuleName != null ? JoinRecordSource.Derived : JoinRecordSource.NotRecorded;
        }
        else
        {
            // History says how the object joined; only a projection's or a provisioning's names the rule (export
            // matching leaves no history at all, so a join in history was an inbound match).
            record.Method = evidence?.JoinType switch
            {
                ConnectedSystemObjectJoinType.Projected => ConnectedSystemObjectJoinMethod.Projection,
                ConnectedSystemObjectJoinType.Provisioned => ConnectedSystemObjectJoinMethod.Provisioning,
                ConnectedSystemObjectJoinType.Joined => ConnectedSystemObjectJoinMethod.InboundMatching,
                _ => null
            };
            record.SyncRuleId = evidence?.SyncRuleId;
            record.SyncRuleName = evidence?.SyncRuleName;
            record.Source = record.SyncRuleName != null ? JoinRecordSource.Derived : JoinRecordSource.NotRecorded;
        }

        // What a matching join matched on (#2052). The value is kept on the object; what the rule compares is read from
        // the rule while it exists.
        record.ObjectMatchingRuleId = cso.JoinObjectMatchingRuleId;
        record.MatchValue = cso.JoinMatchValue;
        if (cso.JoinObjectMatchingRuleId is { } matchingRuleId && joiningRules.TryGetValue(matchingRuleId, out var matchingRule))
        {
            var source = matchingRule.Sources.Count == 1 ? matchingRule.Sources[0] : null;
            record.MatchedAttributeName = matchingRule.TargetMetaverseAttribute?.Name;
            record.MatchSource = string.IsNullOrWhiteSpace(source?.Expression) ? source?.ConnectedSystemAttribute?.Name : source.Expression;
        }

        record.DescriptionDetail = ScopingExplanationSummariser.DescribeJoinMessage(record);
        record.Description = record.DescriptionDetail.ToEnglish();
        return record;
    }

    /// <summary>
    /// The history that made the object's current join: of the same kind, from an Activity running when the object was
    /// joined, the latest if several. History from an earlier join of the same object is not this join's.
    /// </summary>
    private static JoinHistoryEntry? FindJoinEvidence(ConnectedSystemObject cso, List<JoinHistoryEntry> joinHistory)
    {
        var candidates = joinHistory.Where(h => h.ConnectedSystemObjectId == cso.Id && h.JoinType == cso.JoinType);
        if (cso.DateJoined is { } dateJoined)
        {
            candidates = candidates.Where(h =>
                h.ActivityCreated - JoinActivityWindowTolerance <= dateJoined
                && (h.ActivityDuration == null || dateJoined <= h.ActivityCreated + h.ActivityDuration.Value + JoinActivityWindowTolerance));
        }

        return candidates.OrderByDescending(h => h.ActivityCreated).FirstOrDefault();
    }

    /// <summary>
    /// Why an enabled export rule has not connected the Metaverse Object to its Connected System (D5): scoping that
    /// cannot be evaluated, out of scope, or in scope but not provisioning or not yet provisioned.
    /// </summary>
    private static NotConnectedEntry BuildNotConnectedEntry(SyncRule rule, ScopingExplanation explanation, string? objectDisplayName,
        bool scopeReviewPending)
    {
        var reason = explanation.Outcome switch
        {
            ScopingRuleOutcome.Undetermined => NotConnectedReason.RuleMisconfigured,
            ScopingRuleOutcome.OutOfScope => NotConnectedReason.NotInScope,
            _ => rule.ProvisionToConnectedSystem == true ? NotConnectedReason.NotYetProvisioned : NotConnectedReason.ProvisioningDisabled
        };

        var summary = ScopingExplanationSummariser.SummariseNotConnected(objectDisplayName, rule.ConnectedSystem.Name,
            rule.ConnectedSystem.Status == ConnectedSystemStatus.Disabled, reason, explanation, scopeReviewPending);

        return new NotConnectedEntry
        {
            ConnectedSystemId = rule.ConnectedSystemId,
            ConnectedSystemName = rule.ConnectedSystem.Name,
            ConnectedSystemStatus = rule.ConnectedSystem.Status,
            SyncRuleId = rule.Id,
            SyncRuleName = rule.Name,
            ObjectTypeName = rule.ConnectedSystemObjectType?.Name ?? string.Empty,
            Reason = reason,
            Hint = summary.Hint,
            BulletsTitle = summary.BulletsTitle,
            Bullets = summary.Bullets,
            Summary = summary.Summary,
            HintDetail = summary.HintDetail,
            BulletsTitleDetail = summary.BulletsTitleDetail,
            SummaryDetail = summary.SummaryDetail,
            Scoping = explanation
        };
    }

    /// <summary>
    /// Fills a Connections tab row: the object's identity, its Connected System, its role and its derived state.
    /// </summary>
    private static void PopulateConnectionRow(MetaverseObjectConnection row, ConnectedSystemObject cso, bool isSource, bool isTarget,
        PendingExport? pendingExport)
    {
        var state = ConnectedSystemObjectConnectionStateResolver.Resolve(cso.Status, pendingExport);
        row.ConnectedSystemObjectId = cso.Id;
        row.ExternalId = NullIfEmpty(cso.ExternalIdAttributeValue?.ToStringNoName());
        row.SecondaryExternalId = NullIfEmpty(cso.SecondaryExternalIdAttributeValue?.ToStringNoName());
        // A pending value is shown only where there is no confirmed one, as the Connector Space list does: a queued
        // rename does not displace what the Connected System currently holds.
        row.PendingExternalId = row.ExternalId == null ? PendingValueText(pendingExport, cso.ExternalIdAttributeId) : null;
        row.PendingSecondaryExternalId = row.SecondaryExternalId == null ? PendingValueText(pendingExport, cso.SecondaryExternalIdAttributeId) : null;
        row.ConnectedSystemId = cso.ConnectedSystemId;
        row.ConnectedSystemName = cso.ConnectedSystem.Name;
        row.ObjectTypeName = cso.Type.Name;
        row.JoinType = cso.JoinType;
        row.IsSource = isSource;
        row.IsTarget = isTarget;
        row.State = state;
        row.PendingAttributeChangeCount = state == ConnectedSystemObjectConnectionState.UpdatePending
            ? pendingExport?.AttributeValueChanges.Count
            : null;
        row.Created = cso.Created;
        row.LastUpdated = cso.LastUpdated;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    /// <summary>
    /// The value a Pending Export will write to the given attribute, rendered as an External ID is; null when the
    /// export carries no value for it.
    /// </summary>
    private static string? PendingValueText(PendingExport? pendingExport, int? attributeId)
    {
        if (pendingExport == null || attributeId == null)
            return null;

        var change = pendingExport.AttributeValueChanges.FirstOrDefault(avc => avc.AttributeId == attributeId);
        if (change == null)
            return null;

        if (!string.IsNullOrEmpty(change.StringValue))
            return change.StringValue;
        if (change.DateTimeValue != null)
            return AttributeDateDisplay.Format(change.DateTimeValue.Value);
        if (change.IntValue != null)
            return change.IntValue.Value.ToString(CultureInfo.InvariantCulture);
        if (change.LongValue != null)
            return change.LongValue.Value.ToString(CultureInfo.InvariantCulture);
        if (change.DecimalValue != null)
            return change.DecimalValue.Value.ToString(CultureInfo.InvariantCulture);
        if (change.GuidValue != null)
            return change.GuidValue.Value.ToString();
        return change.BoolValue?.ToString();
    }
}
