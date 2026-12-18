// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;

namespace JIM.Web.Models;

/// <summary>
/// Decides whether the Activity page shows its Run Profile Execution Items. Run Profile executions and Metaverse
/// Object Housekeeping batches always do, even before they have recorded an item. Any other Activity (a Synchronisation Rule
/// deleted with Recall, an export Attribute Flow removed with Recall, a Connected System deleted with Synchronised Deprovisioning, a Schema Refresh
/// removal) does once it has recorded at least one, so the items it wrote are never recorded and then hidden.
/// </summary>
public static class ActivityExecutionItemVisibility
{
    /// <summary>
    /// Whether the Activity is a run: a Run Profile execution or a Metaverse Object Housekeeping batch. Only a run
    /// has statistics cards, a follow-up panel and the other run-only content.
    /// </summary>
    public static bool IsRunActivity(ActivityTargetType targetType, ActivityTargetOperationType operationType) =>
        operationType == ActivityTargetOperationType.Execute
        && targetType is ActivityTargetType.ConnectedSystemRunProfile or ActivityTargetType.MetaverseObjectHousekeeping;

    /// <summary>
    /// Whether the Activity page renders its execution items section: always for a run, and for any other Activity
    /// only when it has recorded at least one item.
    /// </summary>
    public static bool ShowsExecutionItems(ActivityTargetType targetType, ActivityTargetOperationType operationType, int itemCount) =>
        IsRunActivity(targetType, operationType) || itemCount > 0;
}
