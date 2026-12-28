// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Localisation;
using JIM.Models.Localisation;

namespace JIM.Application.Exceptions;

/// <summary>
/// Thrown when a change would delete a built-in Predefined Search, or alter what is fixed about one, or about the default
/// search of a built-in Metaverse Object Type (#3401). The REST API answers it with 409 Conflict.
/// </summary>
public class BuiltInPredefinedSearchException : InvalidOperationException, IJimMessageCarrier
{
    /// <summary>
    /// The refusal, for rendering in the reader's language.
    /// </summary>
    public JimMessage Detail { get; }

    private BuiltInPredefinedSearchException(JimMessage detail) : base(detail.ToEnglish()) => Detail = detail;

    /// <summary>A built-in search cannot be deleted.</summary>
    public static BuiltInPredefinedSearchException CannotDelete(string searchName) =>
        new(ServerMessage.Create(nameof(Resources.ServerMessages.SearchBuiltInCannotDelete), searchName));

    /// <summary>A built-in search's name and URI are fixed.</summary>
    public static BuiltInPredefinedSearchException FixedNameAndUri(string searchName) =>
        new(ServerMessage.Create(nameof(Resources.ServerMessages.SearchBuiltInFixed), searchName));

    /// <summary>A built-in search is, or is not, its type's default, and stays so.</summary>
    public static BuiltInPredefinedSearchException FixedDefault(string searchName) =>
        new(ServerMessage.Create(nameof(Resources.ServerMessages.SearchDefaultBuiltInSearch), searchName));

    /// <summary>A built-in Metaverse Object Type keeps its built-in default search.</summary>
    public static BuiltInPredefinedSearchException BuiltInTypeKeepsDefault(string objectTypeName) =>
        new(ServerMessage.Create(nameof(Resources.ServerMessages.SearchDefaultBuiltInType), objectTypeName));
}
