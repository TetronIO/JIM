// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Tasking.DTOs;

/// <summary>
/// Result of creating a worker task, including any validation warnings.
/// </summary>
public class WorkerTaskCreationResult
{
    /// <summary>
    /// Whether the worker task was created successfully.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// The ID of the created worker task, if successful.
    /// </summary>
    public Guid? WorkerTaskId { get; set; }

    /// <summary>
    /// Warning messages that should be communicated to the caller.
    /// The task may still have been created despite warnings.
    /// </summary>
    public List<string> Warnings { get; set; } = new();

    /// <summary>
    /// What to tell the caller when the preview the task cites had been overtaken by the time it queued (#2022), or
    /// null. Kept apart from <see cref="Warnings"/> so a surface that has already asked the administrator about the
    /// out-of-date preview need not say it twice; every other caller passes it on with the rest.
    /// </summary>
    public string? CitedPreviewWarning { get; set; }

    /// <summary>
    /// Error message if the task was not created.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Why the task was refused, so callers can tell refusals apart without parsing <see cref="ErrorMessage"/>
    /// (#1619). <see cref="WorkerTaskRefusal.None"/> unless the refusal has a dedicated code.
    /// </summary>
    public WorkerTaskRefusal Refusal { get; set; }

    /// <summary>
    /// Creates a successful result with no warnings.
    /// </summary>
    public static WorkerTaskCreationResult Succeeded(Guid workerTaskId)
    {
        return new WorkerTaskCreationResult
        {
            Success = true,
            WorkerTaskId = workerTaskId
        };
    }

    /// <summary>
    /// Creates a successful result with warnings.
    /// </summary>
    public static WorkerTaskCreationResult SucceededWithWarnings(Guid workerTaskId, params string[] warnings)
    {
        return new WorkerTaskCreationResult
        {
            Success = true,
            WorkerTaskId = workerTaskId,
            Warnings = warnings.ToList()
        };
    }

    /// <summary>
    /// Creates a failed result with an error message, and optionally the reason for the refusal.
    /// </summary>
    public static WorkerTaskCreationResult Failed(string errorMessage, WorkerTaskRefusal refusal = WorkerTaskRefusal.None)
    {
        return new WorkerTaskCreationResult
        {
            Success = false,
            ErrorMessage = errorMessage,
            Refusal = refusal
        };
    }
}
