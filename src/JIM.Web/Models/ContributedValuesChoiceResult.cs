// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Web.Models;

/// <summary>
/// How the recall-or-keep dialog for a Synchronisation Rule deletion was left, and so what its host does next.
/// </summary>
public enum ContributedValuesChoiceAction
{
    /// <summary>The administrator backed out of the deletion.</summary>
    Cancelled = 0,

    /// <summary>The administrator chose an option and confirmed the deletion.</summary>
    Confirmed = 1,

    /// <summary>The administrator asked to preview the option they had chosen first. The host starts the preview where its panel lives.</summary>
    PreviewRequested = 2,

    /// <summary>The administrator asked to read, or wait for, the deletion preview where its panel lives.</summary>
    ShowPreview = 3
}

/// <summary>
/// What the recall-or-keep dialog for a Synchronisation Rule deletion returns.
/// </summary>
/// <param name="Action">How the dialog was left.</param>
/// <param name="KeepContributedValues">The option chosen when it was left: keep the values (true) or recall them (false).</param>
public sealed record ContributedValuesChoiceResult(ContributedValuesChoiceAction Action, bool KeepContributedValues = false);
