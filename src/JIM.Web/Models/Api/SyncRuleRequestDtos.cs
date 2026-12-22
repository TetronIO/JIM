// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.ComponentModel.DataAnnotations;
using JIM.Models.Core;
using JIM.Models.Logic;

namespace JIM.Web.Models.Api;

/// <summary>
/// Request DTO for creating a new Synchronisation Rule.
/// </summary>
public class CreateSyncRuleRequest
{
    /// <summary>
    /// The name for the Synchronisation Rule.
    /// </summary>
    [Required]
    [StringLength(200, MinimumLength = 1)]
    public string Name { get; set; } = null!;

    /// <summary>
    /// An optional description of what the Synchronisation Rule is for.
    /// </summary>
    [StringLength(1000)]
    public string? Description { get; set; }

    /// <summary>
    /// The ID of the Connected System this rule applies to.
    /// </summary>
    [Required]
    public int ConnectedSystemId { get; set; }

    /// <summary>
    /// The ID of the Connected System Object Type.
    /// </summary>
    [Required]
    public int ConnectedSystemObjectTypeId { get; set; }

    /// <summary>
    /// The ID of the Metaverse Object Type.
    /// </summary>
    [Required]
    public int MetaverseObjectTypeId { get; set; }

    /// <summary>
    /// The direction of the Synchronisation Rule (Import or Export).
    /// </summary>
    [Required]
    public SyncRuleDirection Direction { get; set; }

    /// <summary>
    /// Whether this rule should also cause objects to be projected to the Metaverse (for Import rules).
    /// </summary>
    public bool? ProjectToMetaverse { get; set; }

    /// <summary>
    /// Whether this rule should also cause objects to be provisioned to the Connected System (for Export rules).
    /// </summary>
    public bool? ProvisionToConnectedSystem { get; set; }

    /// <summary>
    /// Whether the Synchronisation Rule is enabled.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// For Export rules: When true (default), inbound changes from the target system will trigger
    /// re-evaluation of this export rule to detect and remediate drift.
    /// Only applicable when Direction = Export.
    /// </summary>
    public bool EnforceState { get; set; } = true;

    /// <summary>
    /// For Export rules: Action to take when an MVO falls out of this rule's scope or is deleted
    /// (Disconnect, the default, breaks the join and leaves the CSO untouched in the target system;
    /// Delete queues a delete PendingExport). Only applicable when Direction = Export.
    /// </summary>
    public OutboundDeprovisionAction? OutboundDeprovisionAction { get; set; }

    /// <summary>
    /// For Import rules: what happens when a Connected System Object falls out of this rule's scope. Disconnect (the
    /// default) breaks the join; RemainJoined keeps the join and stops Attribute Flow. Refused on an export rule.
    /// </summary>
    public InboundOutOfScopeAction? InboundOutOfScopeAction { get; set; }

    /// <summary>
    /// For Export rules: what happens to the values this rule wrote to a Connected System Object when a Metaverse Object leaves its scope
    /// and the Connected System Object stays. RecallValues (the default) clears them; LeaveValues leaves them in place. Refused on an
    /// import rule.
    /// </summary>
    public OutboundOutOfScopeAction? OutboundOutOfScopeAction { get; set; }

    /// <summary>
    /// For Export rules that deprovision with Disable: whether an account JIM disabled is re-enabled when this rule covers its
    /// person again. An Attribute Flow that sets the account's enabled state decides it instead. Refused on an import rule.
    /// True when omitted.
    /// </summary>
    public bool? ReEnableOnReturn { get; set; }

    /// <summary>
    /// An optional reason for the change, recorded against this Synchronisation Rule's change history.
    /// </summary>
    [StringLength(2000)]
    public string? ChangeReason { get; set; }
}

/// <summary>
/// Request DTO for updating an existing Synchronisation Rule.
/// </summary>
public class UpdateSyncRuleRequest : IConfigurationTestGateRequest
{
    /// <summary>
    /// Save even though configuration test cases stop passing; Configuration History records which, by name.
    /// </summary>
    public bool? SaveAnyway { get; set; }

    /// <summary>
    /// Take what the configuration now gives as what each configuration test case that stopped passing expects, and
    /// save. A case whose new result cannot be expected still refuses the save unless <c>saveAnyway</c> is set too.
    /// </summary>
    public bool? AcceptNewResults { get; set; }

    /// <summary>
    /// The updated name for the Synchronisation Rule.
    /// </summary>
    [StringLength(200, MinimumLength = 1)]
    public string? Name { get; set; }

    /// <summary>
    /// An optional description of what the Synchronisation Rule is for.
    /// Omit to leave the existing description unchanged; supply an empty string to clear it.
    /// </summary>
    [StringLength(1000)]
    public string? Description { get; set; }

    /// <summary>
    /// Whether the Synchronisation Rule is enabled.
    /// </summary>
    public bool? Enabled { get; set; }

    /// <summary>
    /// Whether this rule should also cause objects to be projected to the Metaverse (for Import rules).
    /// </summary>
    public bool? ProjectToMetaverse { get; set; }

    /// <summary>
    /// Whether this rule should also cause objects to be provisioned to the Connected System (for Export rules).
    /// </summary>
    public bool? ProvisionToConnectedSystem { get; set; }

    /// <summary>
    /// For Export rules: When true (default), inbound changes from the target system will trigger
    /// re-evaluation of this export rule to detect and remediate drift.
    /// Only applicable when Direction = Export.
    /// </summary>
    public bool? EnforceState { get; set; }

    /// <summary>
    /// For Import rules: Action to take when a CSO falls out of this rule's scope.
    /// Disconnect breaks the CSO -> MVO join; whether the attributes contributed by
    /// this Connected System are also recalled from the MVO depends on the CSO type's
    /// RemoveContributedAttributesOnObsoletion flag, the MVO type's deletion grace
    /// period, and whether the MVO is slated for immediate deletion. RemainJoined
    /// keeps the join intact and stops further Attribute Flow. Only applicable when
    /// Direction = Import. Omitted or null leaves the stored action unchanged.
    /// Preview the change first with POST sync-rules/{id}/destructive-toggles/preview.
    /// </summary>
    public InboundOutOfScopeAction? InboundOutOfScopeAction { get; set; }

    /// <summary>
    /// For Export rules: Action to take when an MVO falls out of this rule's scope or is deleted
    /// (Disconnect breaks the join and leaves the CSO untouched in the target system;
    /// Delete queues a delete PendingExport). Only applicable when Direction = Export.
    /// Omitted or null leaves the stored action unchanged.
    /// Preview the change first with POST sync-rules/{id}/destructive-toggles/preview.
    /// </summary>
    public OutboundDeprovisionAction? OutboundDeprovisionAction { get; set; }

    /// <summary>
    /// For Export rules: what happens to the values this rule wrote to a Connected System Object when a Metaverse Object leaves its scope
    /// and the Connected System Object stays. RecallValues clears them; LeaveValues leaves them in place. Refused on an import rule.
    /// Omitted or null leaves the stored action unchanged.
    /// </summary>
    public OutboundOutOfScopeAction? OutboundOutOfScopeAction { get; set; }

    /// <summary>
    /// For Export rules that deprovision with Disable: whether an account JIM disabled is re-enabled when this rule covers its
    /// person again. An Attribute Flow that sets the account's enabled state decides it instead. Refused on an import rule.
    /// Omitted or null leaves the stored setting unchanged.
    /// </summary>
    public bool? ReEnableOnReturn { get; set; }

    /// <summary>
    /// An optional reason for the change, recorded against this Synchronisation Rule's change history.
    /// </summary>
    [StringLength(2000)]
    public string? ChangeReason { get; set; }

    /// <summary>
    /// The Configuration Change Preview this change was made after reading, where one was run
    /// (the ActivityId returned by POST sync-rules/{id}/destructive-toggles/preview). Recorded on the
    /// change's Activity so "previewed, then applied" is auditable rather than a claim.
    /// </summary>
    public Guid? PreviewActivityId { get; set; }
}
