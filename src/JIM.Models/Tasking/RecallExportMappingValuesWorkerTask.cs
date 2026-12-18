// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.ComponentModel.DataAnnotations.Schema;

namespace JIM.Models.Tasking;

/// <summary>
/// Worker task that clears, from the Connected System Objects an export Synchronisation Rule covers, the values one of its Attribute Flow
/// mappings wrote, after that mapping was removed with Recall chosen (#2826). Queued when the removal is saved; the mapping
/// is already gone, so the task carries the attribute it wrote. An attribute another rule covering the Connected System Object still
/// writes, or the rule still writes through another mapping, is left as it is. Keep, or a mapping whose values no covered
/// Connected System Object holds, never queues this task.
/// </summary>
public class RecallExportMappingValuesWorkerTask : WorkerTask
{
    /// <summary>
    /// The id of the export Synchronisation Rule the removed mapping belonged to.
    /// </summary>
    public int SyncRuleId { get; set; }

    /// <summary>
    /// The id of the Connected System attribute the removed mapping wrote.
    /// </summary>
    public int ConnectedSystemAttributeId { get; set; }

    /// <summary>
    /// The Activity of the rule update that removed the mapping. Transient (never persisted on the task): it is set on the
    /// task's Activity when the task is created, so the recall appears under the update that caused it. Null when the recall
    /// is queued outside an update.
    /// </summary>
    [NotMapped]
    public Guid? ParentActivityId { get; set; }

    public RecallExportMappingValuesWorkerTask()
    {
        // for use by EntityFramework to construct db-sourced objects.
    }

    public RecallExportMappingValuesWorkerTask(int syncRuleId, int connectedSystemAttributeId)
    {
        SyncRuleId = syncRuleId;
        ConnectedSystemAttributeId = connectedSystemAttributeId;
    }
}
