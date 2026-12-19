// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;

namespace JIM.Web.Models;

/// <summary>
/// Builds the outcome filter chips of the Activity page. The page names the outcome types it knows from a run's
/// statistics; this adds every other outcome type the Activity's items record, so none is left without a chip.
/// </summary>
public static class ActivityOutcomeChips
{
    /// <summary>
    /// The existing chips unchanged and in their order, followed by a chip for each outcome type in
    /// <paramref name="recordedCounts"/> that has a count above zero and is not already among them, in outcome type order.
    /// </summary>
    public static List<(ActivityRunProfileExecutionItemSyncOutcomeType Type, int Count)> WithRecordedOutcomes(
        IEnumerable<(ActivityRunProfileExecutionItemSyncOutcomeType Type, int Count)> existing,
        IReadOnlyDictionary<ActivityRunProfileExecutionItemSyncOutcomeType, int> recordedCounts)
    {
        var chips = existing.ToList();
        var present = chips.Select(chip => chip.Type).ToHashSet();

        chips.AddRange(recordedCounts
            .Where(recorded => recorded.Value > 0 && !present.Contains(recorded.Key))
            .OrderBy(recorded => (int)recorded.Key)
            .Select(recorded => (recorded.Key, recorded.Value)));

        return chips;
    }
}
