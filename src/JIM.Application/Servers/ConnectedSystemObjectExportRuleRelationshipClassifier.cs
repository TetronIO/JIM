// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Logic.DTOs;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using JIM.Models.Transactional;

namespace JIM.Application.Servers;

/// <summary>
/// Works out how each export Synchronisation Rule relates to one Connected System Object. Pure: it reads nothing, so the
/// classification is testable without a database.
/// </summary>
public static class ConnectedSystemObjectExportRuleRelationshipClassifier
{
    /// <summary>
    /// Classifies the enabled export rules that target the object's Connected System, Object Type and Metaverse Object Type.
    /// Manages first, then Covers by when the coverage began, then NeverCovered by name. An object that is not joined to a
    /// Metaverse Object has no relationships.
    /// </summary>
    /// <param name="source">The object's place, join, coverage and queued change.</param>
    /// <param name="managingRuleId">The export rule that manages the object, or null when none does.</param>
    /// <param name="exportRules">Synchronisation Rules to consider; those that are not enabled export rules for the object's
    /// system and types are ignored.</param>
    public static List<ConnectedSystemObjectExportRuleRelationship> Classify(
        ConnectedSystemObjectExportRuleSource source,
        int? managingRuleId,
        IEnumerable<SyncRuleHeader> exportRules)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(exportRules);

        if (source.MetaverseObjectTypeId is not { } metaverseObjectTypeId)
            return [];

        var queuedDeprovisioning = source.QueuedChangeType is PendingExportChangeType.Delete or PendingExportChangeType.Disable
            ? source.QueuedChangeType
            : null;

        var coverageBySyncRuleId = source.Coverage
            .GroupBy(entry => entry.SyncRuleId)
            .ToDictionary(group => group.Key, group => group.Min(entry => entry.Recorded));

        var relationships = new List<ConnectedSystemObjectExportRuleRelationship>();
        foreach (var rule in exportRules.Where(rule =>
                     rule.Direction == SyncRuleDirection.Export
                     && rule.Enabled
                     && rule.ConnectedSystemId == source.ConnectedSystemId
                     && rule.ConnectedSystemObjectTypeId == source.ConnectedSystemObjectTypeId
                     && rule.MetaverseObjectTypeId == metaverseObjectTypeId))
        {
            var relationship = new ConnectedSystemObjectExportRuleRelationship
            {
                SyncRuleId = rule.Id,
                SyncRuleName = rule.Name,
                DeprovisioningAction = rule.OutboundDeprovisionAction
            };

            if (managingRuleId == rule.Id)
            {
                relationship.Relationship = ExportRuleRelationship.Manages;
                relationship.Since = source.DateJoined;
                relationship.QueuedDeprovisioning = queuedDeprovisioning;
            }
            else if (coverageBySyncRuleId.TryGetValue(rule.Id, out var recorded))
            {
                relationship.Relationship = ExportRuleRelationship.Covers;
                relationship.Since = recorded;
                // Where an export rule manages the object, that rule alone decides its deprovisioning: a rule that only
                // covers it queued nothing.
                relationship.QueuedDeprovisioning = managingRuleId.HasValue ? null : queuedDeprovisioning;
            }
            else
            {
                relationship.Relationship = ExportRuleRelationship.NeverCovered;
            }

            relationships.Add(relationship);
        }

        return relationships
            .OrderBy(relationship => relationship.Relationship)
            .ThenBy(relationship => relationship.Relationship == ExportRuleRelationship.Covers ? relationship.Since : null)
            .ThenBy(relationship => relationship.SyncRuleName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
