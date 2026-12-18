// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Transactional;

namespace JIM.Web.Models.Api;

/// <summary>
/// The speculative outcome of previewing a synchronisation for one object: what would happen were the
/// real synchronisation to run now. Nothing here is persisted; a preview that could not complete for an
/// expected reason (for example, the object does not exist) still returns, with the blocker in
/// <see cref="Errors"/> rather than the endpoint failing.
/// </summary>
public class SyncPreviewResponse
{
    /// <summary>
    /// The outcomes the synchronisation would produce, as a tree, in the same shape as the outcomes recorded on a
    /// Run Profile Execution Item.
    /// </summary>
    public List<SyncOutcomeNodeDto> OutcomeTree { get; set; } = [];

    /// <summary>
    /// The inbound summary: would the object project or join, and what Attribute Flows would result. Null
    /// for a Metaverse Object preview, which has no inbound chain.
    /// </summary>
    public SyncPreviewInboundSummaryDto? Inbound { get; set; }

    /// <summary>
    /// The Pending Exports that would be staged per target Connected System, were the real synchronisation
    /// to run. None of them is staged: the preview changes nothing.
    /// </summary>
    public List<SyncPreviewProposedExportDto> ProposedExports { get; set; } = [];

    /// <summary>
    /// Conditions that would prevent the real synchronisation. Distinct from <see cref="Warnings"/> so a
    /// caller can render blockers and advisories differently without parsing message text.
    /// </summary>
    public List<SyncPreviewMessageDto> Errors { get; set; } = [];

    /// <summary>
    /// Advisory conditions that would not prevent the real synchronisation.
    /// </summary>
    public List<SyncPreviewMessageDto> Warnings { get; set; } = [];

    /// <summary>
    /// Informational notes that explain the preview without changing it: an export Synchronisation Rule that left an
    /// Connected System Object alone because it never covered it, and since when a rule has managed or covered an object it would
    /// deprovision. They neither block nor change the outcome, and nothing in the real synchronisation is recorded for them.
    /// </summary>
    public List<SyncPreviewMessageDto> Notices { get; set; } = [];

    /// <summary>
    /// True when the preview surfaced at least one blocking condition (that is, <see cref="Errors"/> is
    /// non-empty).
    /// </summary>
    public bool HasBlockingErrors { get; set; }

    /// <summary>
    /// The Synchronisation Rules that participated at any step of the previewed chain.
    /// </summary>
    public List<SyncRuleReferenceDto> AffectedSyncRules { get; set; } = [];

    /// <summary>
    /// Each value the preview generated that the real synchronisation would also probe for (Unique Value
    /// Generation): the preview is a dry run and checks JIM's own records only, while the synchronisation also asks
    /// these Connected Systems whether the value is already in use, and generates a different value if one of them
    /// already has a Connected System Object using it. Empty when no generated value would be probed.
    /// </summary>
    public List<SyncPreviewGeneratedValueProbeDto> GeneratedValueProbes { get; set; } = [];

    public static SyncPreviewResponse FromModel(SyncPreviewResult result) => new()
    {
        OutcomeTree = [.. result.OutcomeTree.Select(SyncOutcomeNodeDto.FromModel)],
        Inbound = result.Inbound == null ? null : SyncPreviewInboundSummaryDto.FromModel(result.Inbound),
        ProposedExports = [.. result.Outbound.ProposedExports.Select(SyncPreviewProposedExportDto.FromModel)],
        Errors = [.. result.Errors.Select(SyncPreviewMessageDto.FromModel)],
        Warnings = [.. result.Warnings.Select(SyncPreviewMessageDto.FromModel)],
        Notices = [.. result.Notices.Select(SyncPreviewMessageDto.FromModel)],
        HasBlockingErrors = result.HasBlockingErrors,
        AffectedSyncRules = [.. result.AffectedSyncRules.Select(SyncRuleReferenceDto.FromModel)],
        GeneratedValueProbes = [.. result.GeneratedValueProbes.Select(SyncPreviewGeneratedValueProbeDto.FromModel)]
    };
}
