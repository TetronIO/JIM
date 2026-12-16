// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Sync;

/// <summary>
/// The outcome of an outbound synchronisation preview over a population of Metaverse Objects (#288 plan
/// Phase 2): the decision records a real evaluation would act on, with nothing staged and nothing persisted.
/// </summary>
public class OutboundPreviewResult
{
    /// <summary>
    /// One entry per (Metaverse Object, export Synchronisation Rule) decision.
    /// </summary>
    public List<OutboundPreviewEntry> Entries { get; init; } = [];

    /// <summary>
    /// Metaverse Objects two or more enabled export Synchronisation Rules have in scope for the same Connected System and
    /// Connected System Object Type (#2820). A real evaluation stages nothing for those rules on that object, so they have
    /// no entry in <see cref="Entries"/>.
    /// </summary>
    public List<ExportRuleOverlap> RuleOverlaps { get; init; } = [];

    /// <summary>
    /// Connected System Objects a covering export Synchronisation Rule would take over when the Metaverse Object leaves the
    /// scope of the rule that manages them (#2822). A real evaluation deprovisions none of them.
    /// </summary>
    public List<ExportRuleHandOver> HandOvers { get; init; } = [];

    /// <summary>
    /// The values export rules set to Recall its values would clear from accounts they would stop covering while the
    /// accounts stay (#2826). Their clears are among <see cref="Entries"/>, as Updates.
    /// </summary>
    public List<ExportRuleRecall> Recalls { get; init; } = [];

    /// <summary>
    /// Joined accounts an export rule would leave alone as the Metaverse Object leaves its scope, and why (#3170). The run
    /// records nothing for these, so neither does the preview's outcome tree; they are explained to the reader instead.
    /// </summary>
    public List<ExportRuleScopeExitNote> ScopeExitNotes { get; init; } = [];

    /// <summary>
    /// How many of the requested Metaverse Objects were evaluated.
    /// </summary>
    public int EvaluatedMetaverseObjectCount { get; set; }

    /// <summary>
    /// How many of the requested Metaverse Objects were skipped because they no longer exist or carry no
    /// Type (no export Synchronisation Rule can be matched without one).
    /// </summary>
    public int SkippedMetaverseObjectCount { get; set; }
}
