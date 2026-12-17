// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Models.Localisation;

namespace JIM.Application.Exceptions;

/// <summary>
/// Thrown when a Run Profile is created with, or renamed to, a name another Run Profile on the same Connected System
/// already has (#3269). Names are compared ignoring case and leading or trailing spaces, so "Full Import" and
/// " full import " clash; they are stored as given. The REST API answers it with 409 Conflict, and the portal shows it
/// against the name field.
/// </summary>
public class RunProfileNameConflictException : InvalidOperationException, IJimMessageCarrier
{
    /// <summary>
    /// The name the caller asked for.
    /// </summary>
    public string RequestedName { get; }

    /// <summary>
    /// The name of the Run Profile that already has it, as that Run Profile stores it.
    /// </summary>
    public string ExistingName { get; }

    /// <summary>
    /// The refusal, for rendering in the reader's language.
    /// </summary>
    public JimMessage Detail { get; }

    public RunProfileNameConflictException(string requestedName, string existingName, string connectedSystemName, Exception? innerException = null)
        : this(requestedName, existingName,
            ConnectedSystemMessage.Create(nameof(ConnectedSystemMessages.RunProfileNameNotUnique), existingName, connectedSystemName),
            innerException)
    {
    }

    private RunProfileNameConflictException(string requestedName, string existingName, JimMessage detail, Exception? innerException)
        : base(detail.ToEnglish(), innerException)
    {
        RequestedName = requestedName;
        ExistingName = existingName;
        Detail = detail;
    }
}
