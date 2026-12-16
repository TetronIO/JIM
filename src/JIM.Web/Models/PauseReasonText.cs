// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Web.Resources;

namespace JIM.Web.Models;

/// <summary>
/// How a pause's reason is written where the portal runs it into a paragraph of its own text: the status bar, and the
/// notes about starting work while synchronisation is paused.
/// </summary>
public static class PauseReasonText
{
    /// <summary>
    /// The reason as a closed sentence. It is the administrator's own text and may already end its sentence (a full
    /// stop, a question); it is closed only when it does not, so the text that follows never runs on from it and never
    /// follows a doubled full stop.
    /// </summary>
    public static string AsSentence(string reason)
    {
        var trimmed = reason.Trim();
        if (trimmed.Length == 0)
            return trimmed;

        return trimmed[^1] is '.' or '!' or '?' or '…' or '。'
            ? trimmed
            : trimmed + SynchronisationStateText.ReasonSentenceEnd;
    }
}
