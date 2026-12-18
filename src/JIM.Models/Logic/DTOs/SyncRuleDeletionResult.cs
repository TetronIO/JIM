// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Logic.DTOs;

/// <summary>
/// The outcome of a Synchronisation Rule deletion request (#1537): whether the deletion completed
/// synchronously or a value recall was queued to run first, and the scale of the rule's contributed values
/// at decision time, so callers can build responses (the REST 202 tracking DTO, portal snackbar) without a
/// second query.
/// </summary>
public class SyncRuleDeletionResult
{
    /// <summary>
    /// True when the rule was disabled and a <see cref="Tasking.DeleteSyncRuleWorkerTask"/> was queued to
    /// recall its contributed values and then delete it; false when the rule was deleted synchronously
    /// (keep chosen, or no contributed values).
    /// </summary>
    public bool RecallQueued { get; set; }

    /// <summary>
    /// The queued deletion's Activity id when <see cref="RecallQueued"/> is true, so progress can be
    /// monitored from Operations. That Activity is the rule's Delete: it records the recall and the hand-over
    /// as the worker does them, and the rule's deletion as its last step. Null when the deletion completed
    /// synchronously.
    /// </summary>
    public Guid? DeletionActivityId { get; set; }

    /// <summary>
    /// How many Metaverse attribute values the rule contributed at decision time.
    /// </summary>
    public int AffectedValueCount { get; set; }

    /// <summary>
    /// How many distinct Metaverse Objects held at least one of those values at decision time.
    /// </summary>
    public int AffectedObjectCount { get; set; }

    /// <summary>
    /// The Metaverse-Derived Attribute Flows (#1750, FR 3) on other Synchronisation Rules that the deletion leaves with
    /// a missing input, because an attribute they read, directly or through other derived attributes, lost its last
    /// enabled contributor. A queued deletion disables the rule at once, so its dependants are reported at the same
    /// moment. Reported, never blocking.
    /// </summary>
    public List<DependentDerivedFlow> DependentDerivedFlows { get; set; } = new();

    private readonly List<string> _warnings = [];

    /// <summary>
    /// What the caller should be told that did not stop the deletion, for example that the preview it cited was out of
    /// date by the time the deletion was made. Empty when there is nothing to say.
    /// </summary>
    public IReadOnlyList<string> Warnings => _warnings;

    /// <summary>Adds a warning, where there is one, and returns this result.</summary>
    public SyncRuleDeletionResult WithWarning(string? warning)
    {
        if (!string.IsNullOrWhiteSpace(warning))
            _warnings.Add(warning);
        return this;
    }
}
