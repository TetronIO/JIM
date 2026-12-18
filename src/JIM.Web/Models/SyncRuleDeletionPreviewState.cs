// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text.Json;
using JIM.Application;
using JIM.Models.Preview;

namespace JIM.Web.Models;

/// <summary>
/// What can be said about a Synchronisation Rule's latest deletion preview, and which option (keep or recall the values it
/// contributed) that preview was of. The two options do different things, so a preview of one says nothing about the other:
/// the administrator reads, and a deletion cites, only the preview of the option actually chosen (#3282).
/// </summary>
/// <param name="State">Where the latest preview stands, whichever option it was of.</param>
/// <param name="PreviewedKeepContributedValues">The option the preview stored: true for keep, false for recall, null where there
/// is no preview or it stored none that can be read (so it cannot be shown to match any choice).</param>
public sealed record SyncRuleDeletionPreviewState(ConnectedSystemPreviewState State, bool? PreviewedKeepContributedValues = null)
{
    /// <summary>No preview has been run.</summary>
    public static SyncRuleDeletionPreviewState None { get; } = new(new ConnectedSystemPreviewState(ConnectedSystemPreviewStatus.NotPreviewed));

    /// <summary>
    /// Whether a preview exists but was of the other option than <paramref name="keepContributedValues"/>, or of none that can
    /// be read: present, and no use to the choice being made.
    /// </summary>
    public bool IsOfAnotherOption(bool keepContributedValues) =>
        State.Status != ConnectedSystemPreviewStatus.NotPreviewed && PreviewedKeepContributedValues != keepContributedValues;

    /// <summary>
    /// The preview as it stands for the option being chosen: the latest preview where it was of that option, otherwise not
    /// previewed, so a Recall preview never reads as the answer for a Keep deletion.
    /// </summary>
    public ConnectedSystemPreviewState ForOption(bool keepContributedValues) =>
        IsOfAnotherOption(keepContributedValues) ? None.State : State;

    /// <summary>
    /// The preview a deletion with this option cites: only one of that option, and only one that finished (see
    /// <see cref="ConnectedSystemPreviewState.InformingPreviewActivityId"/>). Null otherwise, so the deletion records that no
    /// preview informed it rather than a preview of something else.
    /// </summary>
    public Guid? InformingPreviewActivityIdFor(bool keepContributedValues) => ForOption(keepContributedValues).InformingPreviewActivityId;

    /// <summary>
    /// The option to run again where a preview is already on show: the shown preview's own, so Run again re-asks the same
    /// question. Recall, the default, where there is none.
    /// </summary>
    public bool RunAgainKeepContributedValues => PreviewedKeepContributedValues ?? false;

    /// <summary>
    /// Reads a preview (carrying its Activity) and its staleness, and the option it stored.
    /// </summary>
    public static SyncRuleDeletionPreviewState From(ConfigurationChangePreview? preview, ConfigurationChangePreviewStaleness? staleness) =>
        new(ConnectedSystemPreviewState.From(preview, staleness), preview == null ? null : ReadOption(preview.ProposedConfigurationSnapshot));

    /// <summary>
    /// Reads the rule's latest deletion preview and, for a finished one, whether anything has overtaken it. Reads through the
    /// <see cref="JimApplication"/> it is given, so a caller deciding something now passes one created for the purpose.
    /// </summary>
    public static async Task<SyncRuleDeletionPreviewState> LoadAsync(JimApplication jim, int syncRuleId)
    {
        var preview = await jim.ConfigurationChangePreviews.GetLatestSyncRulePreviewAsync(
            ConfigurationChangePreviewSurface.SynchronisationRuleDeletion, syncRuleId);
        var staleness = preview is { IsComplete: true }
            ? await jim.ConfigurationChangePreviews.GetPreviewStalenessAsync(preview.ActivityId)
            : null;
        return From(preview, staleness);
    }

    private static bool? ReadOption(string? snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot))
            return null;

        try
        {
            return JsonSerializer.Deserialize<SyncRuleDeletionProposal>(snapshot)?.KeepContributedValues;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
