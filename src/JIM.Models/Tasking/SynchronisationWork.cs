// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Tasking;

/// <summary>
/// Classifies every concrete <see cref="WorkerTask"/> type as either counted or not counted as synchronisation work
/// under way, which is the "runs under way" number Pause Synchronisation shows (#1619). A task type counts when it
/// changes synchronisation data (so it is unsafe to make a configuration change while one is running); previews,
/// auxiliary class discovery, history retention clean-up and example data generation change none, so they do not.
/// <para>
/// This is the single source of truth: the repository derives its count query from <see cref="CountedTaskTypes"/>,
/// and a unit test fails, naming the type, for any concrete task type missing from both sets, so a new task type
/// cannot go unclassified.
/// </para>
/// </summary>
public static class SynchronisationWork
{
    /// <summary>
    /// Task types that count as synchronisation work under way.
    /// </summary>
    public static IReadOnlyCollection<Type> CountedTaskTypes { get; } = new[]
    {
        typeof(SynchronisationWorkerTask),
        typeof(TemporalScopeReconciliationWorkerTask),
        typeof(RecallExportMappingValuesWorkerTask),
        typeof(DeleteSyncRuleWorkerTask),
        typeof(ClearConnectedSystemObjectsWorkerTask),
        typeof(DeleteConnectedSystemWorkerTask),
        typeof(SchemaRefreshRemovalWorkerTask)
    };

    /// <summary>
    /// Task types that change no synchronisation data and so do not count.
    /// </summary>
    public static IReadOnlyCollection<Type> UncountedTaskTypes { get; } = new[]
    {
        typeof(ConfigurationChangePreviewWorkerTask),
        typeof(AuxiliaryClassDiscoveryWorkerTask),
        typeof(HistoryRetentionCleanupWorkerTask),
        typeof(ExampleDataTemplateWorkerTask)
    };

    /// <summary>
    /// Whether the Worker Task counts as synchronisation work under way.
    /// </summary>
    public static bool Includes(WorkerTask workerTask)
    {
        ArgumentNullException.ThrowIfNull(workerTask);
        return Includes(workerTask.GetType());
    }

    /// <summary>
    /// Whether tasks of the given type count as synchronisation work under way. Throws for a type that is in neither
    /// set, so an unclassified task type fails fast rather than being silently treated as one or the other.
    /// </summary>
    public static bool Includes(Type workerTaskType)
    {
        ArgumentNullException.ThrowIfNull(workerTaskType);
        if (CountedTaskTypes.Contains(workerTaskType))
            return true;
        if (UncountedTaskTypes.Contains(workerTaskType))
            return false;
        throw new ArgumentException(
            $"{workerTaskType.Name} is not classified as synchronisation work; add it to {nameof(SynchronisationWork)}.",
            nameof(workerTaskType));
    }
}
