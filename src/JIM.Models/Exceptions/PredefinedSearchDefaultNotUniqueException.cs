// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Exceptions;

/// <summary>
/// A Predefined Search could not be saved as the default for its Metaverse Object Type because another one became the
/// default at the same moment (#3401). The repository's translation of the unique index's refusal.
/// </summary>
public class PredefinedSearchDefaultNotUniqueException : NameNotUniqueException
{
    public PredefinedSearchDefaultNotUniqueException(string message, Exception? innerException) : base(message, innerException) { }
}
