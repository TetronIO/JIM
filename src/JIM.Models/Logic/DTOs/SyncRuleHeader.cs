// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;

namespace JIM.Models.Logic.DTOs;

/// <summary>
/// A Synchronisation Rule in summary: what it connects, which way, and how it is set.
/// </summary>
public class SyncRuleHeader
{
    /// <summary>
    /// The ID of the Synchronisation Rule.
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// The name of the Synchronisation Rule.
    /// </summary>
    public string Name { get; set; } = null!;

    /// <summary>
    /// What the Synchronisation Rule is for, for administrators; null when none is set.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// When the Synchronisation Rule was created (UTC).
    /// </summary>
    public DateTime Created { get; set; }

    /// <summary>
    /// The ID of the Connected System the rule synchronises with.
    /// </summary>
    public int ConnectedSystemId { get; set; }

    /// <summary>
    /// The name of that Connected System.
    /// </summary>
    public string ConnectedSystemName { get; set; } = null!;

    /// <summary>
    /// The ID of the Connected System Object Type the rule applies to.
    /// </summary>
    public int ConnectedSystemObjectTypeId { get; set; }

    /// <summary>
    /// The name of that Connected System Object Type.
    /// </summary>
    public string ConnectedSystemObjectTypeName { get; set; } = null!;

    /// <summary>
    /// The ID of the Metaverse Object Type the rule applies to.
    /// </summary>
    public int MetaverseObjectTypeId { get; set; }

    /// <summary>
    /// The name of that Metaverse Object Type.
    /// </summary>
    public string MetaverseObjectTypeName { get; set; } = null!;

    /// <summary>
    /// Import for a rule that flows values from the Connected System into the Metaverse, Export for one that flows
    /// them out to it.
    /// </summary>
    public SyncRuleDirection Direction { get; set; }

    /// <summary>
    /// Whether an export rule creates a Connected System Object for each Metaverse Object in its scope that has
    /// none; null when it has not been set.
    /// </summary>
    public bool? ProvisionToConnectedSystem { get; set; }

    /// <summary>
    /// Whether an import rule creates a Metaverse Object for each Connected System Object in its scope that matches
    /// none; null when it has not been set.
    /// </summary>
    public bool? ProjectToMetaverse { get; set; }

    /// <summary>
    /// Whether the rule takes part in synchronisation; a disabled rule is skipped.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// For an export rule, whether a change imported from the Connected System re-evaluates the rule, so the value
    /// JIM exported is put back when the target drifts from it. Only meaningful on an export rule.
    /// </summary>
    public bool EnforceState { get; set; }

    /// <summary>
    /// For an export rule, what happens to a Connected System Object when its Metaverse Object leaves the rule's
    /// scope or is deleted: Disconnect breaks the join and leaves the object in the Connected System, Disable disables
    /// it there and then breaks the join, and Delete removes it from there. Only meaningful on an export rule.
    /// </summary>
    public OutboundDeprovisionAction OutboundDeprovisionAction { get; set; }

    /// <summary>
    /// Whether the Connector of the rule's Connected System can disable an account, so the rule may deprovision with
    /// Disable.
    /// </summary>
    public bool ConnectorSupportsDisable { get; set; }

    /// <summary>
    /// For an import rule, what happens when a Connected System Object leaves the rule's scope: Disconnect breaks
    /// the join, and RemainJoined keeps the join and stops the values flowing. Only meaningful on an import rule.
    /// </summary>
    public InboundOutOfScopeAction InboundOutOfScopeAction { get; set; }

    /// <summary>
    /// For an export rule, what happens to the values it wrote to a Connected System Object when a Metaverse Object leaves its scope and
    /// the Connected System Object stays: RecallValues clears them, and LeaveValues leaves them in place. Only meaningful on an export rule.
    /// </summary>
    public OutboundOutOfScopeAction OutboundOutOfScopeAction { get; set; }

    /// <summary>
    /// For an export rule that deprovisions with Disable, whether an account JIM disabled is re-enabled when the rule covers its
    /// person again. An Attribute Flow that sets the account's enabled state decides it instead. Only meaningful on such a rule.
    /// </summary>
    public bool ReEnableOnReturn { get; set; }

    /// <summary>
    /// For an import rule, how many saved changes (to this rule or to others on the same Connected System Object Type) are
    /// waiting for the Connected System's next synchronisation, which will then process every object of the rule's
    /// Connected System Object Type. Zero when none are, and for an export rule.
    /// </summary>
    public int AwaitingSynchronisationChangeCount { get; set; }

    /// <summary>
    /// For an export rule, how many Metaverse Objects of the rule's Metaverse Object Type are flagged for review against
    /// every export rule at the next synchronisation of any Connected System. Zero when none are, and for an import rule.
    /// </summary>
    public int ExportReviewPendingCount { get; set; }

    /// <summary>
    /// Creates a header from a SyncRule entity.
    /// </summary>
    public static SyncRuleHeader FromEntity(SyncRule entity)
    {
        return new SyncRuleHeader
        {
            Id = entity.Id,
            Name = entity.Name,
            Description = entity.Description,
            Created = entity.Created,
            ConnectedSystemId = entity.ConnectedSystemId,
            ConnectedSystemName = entity.ConnectedSystem?.Name ?? string.Empty,
            ConnectedSystemObjectTypeId = entity.ConnectedSystemObjectTypeId,
            ConnectedSystemObjectTypeName = entity.ConnectedSystemObjectType?.Name ?? string.Empty,
            MetaverseObjectTypeId = entity.MetaverseObjectTypeId,
            MetaverseObjectTypeName = entity.MetaverseObjectType?.Name ?? string.Empty,
            Direction = entity.Direction,
            ProvisionToConnectedSystem = entity.ProvisionToConnectedSystem,
            ProjectToMetaverse = entity.ProjectToMetaverse,
            Enabled = entity.Enabled,
            EnforceState = entity.EnforceState,
            OutboundDeprovisionAction = entity.OutboundDeprovisionAction,
            ConnectorSupportsDisable = entity.ConnectedSystem?.ConnectorDefinition?.SupportsDisable ?? false,
            InboundOutOfScopeAction = entity.InboundOutOfScopeAction,
            OutboundOutOfScopeAction = entity.OutboundOutOfScopeAction,
            ReEnableOnReturn = entity.ReEnableOnReturn
        };
    }
}