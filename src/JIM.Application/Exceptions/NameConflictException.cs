// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Localisation;
using JIM.Models.Localisation;

namespace JIM.Application.Exceptions;

/// <summary>
/// Thrown when a Connected System, Synchronisation Rule, Schedule (#3271, #3272), Metaverse Attribute, Metaverse Object
/// Type, Data Generation Template (#3298) or Predefined Search (#3401) is created with, or renamed to, a name another one
/// of its kind already has. A Metaverse Object Type's plural name and a Predefined Search's URI are held to the same rule.
/// Names are compared ignoring case and leading or trailing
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

    /// <summary>
    /// True when the clash is on a Predefined Search's URI rather than its name, so the portal can show the refusal
    /// against the right field.
    /// </summary>
    public bool IsUri { get; }

    private NameConflictException(string requestedName, string existingName, JimMessage detail, Exception? innerException,
        bool isPluralName = false, bool isUri = false)
        : base(detail.ToEnglish(), innerException)
    {
        RequestedName = requestedName;
        ExistingName = existingName;
        Detail = detail;
        IsPluralName = isPluralName;
        IsUri = isUri;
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
    /// A Predefined Search name another Predefined Search already has (#3401).
    /// </summary>
    public static NameConflictException PredefinedSearch(string requestedName, string existingName, Exception? innerException = null) =>
        new(requestedName, existingName,
            ServerMessage.Create(nameof(Resources.ServerMessages.SearchNameExists), existingName),
            innerException);

    /// <summary>
    /// A Predefined Search URI another Predefined Search already has (#3401), ignoring case.
    /// </summary>
    public static NameConflictException PredefinedSearchUri(string requestedUri, string existingUri, Exception? innerException = null) =>
        new(requestedUri, existingUri,
            ServerMessage.Create(nameof(Resources.ServerMessages.SearchUriExists), existingUri),
            innerException, isUri: true);

    /// <summary>
    /// Another Predefined Search became the default for a Metaverse Object Type while this one was being saved as it
    /// (#3401).
    /// </summary>
    public static NameConflictException PredefinedSearchDefault(string objectTypeName, Exception? innerException = null) =>
        new(objectTypeName, objectTypeName,
            ServerMessage.Create(nameof(Resources.ServerMessages.SearchDefaultTaken), objectTypeName),
            innerException);

    /// <summary>
    /// A Data Generation Template name another Data Generation Template already has (#3298).
    /// </summary>
    public static NameConflictException ExampleDataTemplate(string requestedName, string existingName, Exception? innerException = null) =>
        new(requestedName, existingName,
            ServerMessage.Create(nameof(Resources.ServerMessages.ExampleTemplateNameExists), existingName),
            innerException);
}
