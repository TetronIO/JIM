// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Preview;

namespace JIM.Web.Models.Api;

/// <summary>
/// Starts a preview of deleting a Synchronisation Rule. The body is optional: the rule is named in the route, and the
/// default is to preview the deletion that recalls the values the rule contributed.
/// </summary>
public class StartSyncRuleDeletionPreviewRequest
{
    /// <summary>
    /// True to preview deleting the rule and keeping the values it contributed (they stay with no provenance and are
    /// never recalled); false (the default) to preview recalling them. Use the same choice when deleting the rule, or
    /// the preview is not accepted as the one behind the deletion.
    /// </summary>
    public bool KeepContributedValues { get; set; }

    /// <summary>
    /// Whether every drill-down row is kept, or only the per-group cap's worth. Capped by default, which is the
    /// right answer for all but the largest previews. Group counts are exact either way; this decides only how much
    /// of the detail behind them can be read back.
    /// </summary>
    public ConfigurationChangePreviewDeltaPersistence DeltaPersistence { get; set; } =
        ConfigurationChangePreviewDeltaPersistence.Capped;
}
