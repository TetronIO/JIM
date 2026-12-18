// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Localisation;
using JIM.Models.Localisation;

namespace JIM.Application.Exceptions;

/// <summary>
/// Thrown when a Connected System, Synchronisation Rule, Schedule (#3271, #3272), Metaverse Attribute, Metaverse Object
/// Type or Data Generation Template (#3298) is created with, or renamed to, a name another one of its kind already has; a
/// Metaverse Object Type's plural name is held to the same rule. Names are compared ignoring case and leading or trailing
/// spaces, so "Nightly" and " nightly " clash; they are stored as given. The REST API answers it with 409 Conflict, and
/// the portal shows it against the name field.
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

    /// <summary>
    /// True when the clash is on a Metaverse Object Type's plural name rather than its name, so the portal can show the
    /// refusal against the right field.
    /// </summary>
    public bool IsPluralName { get; }

    private NameConflictException(string requestedName, string existingName, JimMessage detail, Exception? innerException,
        bool isPluralName = false)
        : base(detail.ToEnglish(), innerException)
    {
        RequestedName = requestedName;
        ExistingName = existingName;
        Detail = detail;
        IsPluralName = isPluralName;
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

    /// <summary>
    /// A Metaverse Attribute name another Metaverse Attribute already has (#3298).
    /// </summary>
    public static NameConflictException MetaverseAttribute(string requestedName, string existingName, Exception? innerException = null) =>
        new(requestedName, existingName,
            ServerMessage.Create(nameof(Resources.ServerMessages.AttributeNameExists), existingName),
            innerException);

    /// <summary>
    /// A Metaverse Object Type name another Metaverse Object Type already has (#3298).
    /// </summary>
    public static NameConflictException MetaverseObjectType(string requestedName, string existingName, Exception? innerException = null) =>
        new(requestedName, existingName,
            ServerMessage.Create(nameof(Resources.ServerMessages.ObjectTypeNameExists), existingName),
            innerException);

    /// <summary>
    /// A Metaverse Object Type plural name another Metaverse Object Type already has (#3298). The plural name names the
    /// type's objects in the portal's addresses and menus, so it is kept unique as the name is.
    /// </summary>
    public static NameConflictException MetaverseObjectTypePluralName(string requestedName, string existingName, Exception? innerException = null) =>
        new(requestedName, existingName,
            ServerMessage.Create(nameof(Resources.ServerMessages.ObjectTypePluralNameExists), existingName),
            innerException, isPluralName: true);

    /// <summary>
    /// A Data Generation Template name another Data Generation Template already has (#3298).
    /// </summary>
    public static NameConflictException ExampleDataTemplate(string requestedName, string existingName, Exception? innerException = null) =>
        new(requestedName, existingName,
            ServerMessage.Create(nameof(Resources.ServerMessages.ExampleTemplateNameExists), existingName),
            innerException);
}
