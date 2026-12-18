// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Localisation;
using JIM.Models.Localisation;

namespace JIM.Application.Exceptions;

/// <summary>
/// Thrown when a Connected System, Synchronisation Rule or Schedule is created with, or renamed to, a name another one of
/// its kind already has (#3271, #3272). Names are compared ignoring case and leading or trailing spaces, so "Nightly" and
/// " nightly " clash; they are stored as given. The REST API answers it with 409 Conflict, and the portal shows it
/// against the name field.
/// </summary>
public class NameConflictException : InvalidOperationException, IJimMessageCarrier
{
    /// <summary>
    /// The name the caller asked for.
    /// </summary>
    public string RequestedName { get; }

    /// <summary>
    /// The name of the item that already has it, as that item stores it.
    /// </summary>
    public string ExistingName { get; }

    /// <summary>
    /// The refusal, for rendering in the reader's language.
    /// </summary>
    public JimMessage Detail { get; }

    private NameConflictException(string requestedName, string existingName, JimMessage detail, Exception? innerException)
        : base(detail.ToEnglish(), innerException)
    {
        RequestedName = requestedName;
        ExistingName = existingName;
        Detail = detail;
    }

    /// <summary>
    /// A Connected System name another Connected System already has (#3271).
    /// </summary>
    public static NameConflictException ConnectedSystem(string requestedName, string existingName, Exception? innerException = null) =>
        new(requestedName, existingName,
            ConnectedSystemMessage.Create(nameof(Resources.ConnectedSystemMessages.ConnectedSystemNameNotUnique), existingName),
            innerException);

    /// <summary>
    /// A Synchronisation Rule name another Synchronisation Rule already has (#3271).
    /// </summary>
    public static NameConflictException SyncRule(string requestedName, string existingName, Exception? innerException = null) =>
        new(requestedName, existingName,
            ConnectedSystemMessage.Create(nameof(Resources.ConnectedSystemMessages.SyncRuleNameNotUnique), existingName),
            innerException);

    /// <summary>
    /// A Schedule name another Schedule already has (#3272).
    /// </summary>
    public static NameConflictException Schedule(string requestedName, string existingName, Exception? innerException = null) =>
        new(requestedName, existingName,
            ServerMessage.Create(nameof(Resources.ServerMessages.SchedNameNotUnique), existingName),
            innerException);
}
