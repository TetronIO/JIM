// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Exceptions;

/// <summary>
/// A Connected System, Synchronisation Rule, Schedule, Metaverse Attribute, Metaverse Object Type or Data Generation
/// Template could not be saved because another one already has its name (or, for a Metaverse Object Type, its plural
/// name), compared ignoring case and leading or trailing spaces (#3271, #3272, #3298).
/// <para>
/// The repository's translation of the <c>23505</c> a name's unique index raises. The server checks for a clash before
/// it writes, so this is only reached when two saves race: the index lets exactly one of them through, and the other
/// surfaces here for the server to report as the same refusal its own check gives.
/// </para>
/// </summary>
public class NameNotUniqueException : OperationalException
{
    public NameNotUniqueException(string message) : base(message) { }

    public NameNotUniqueException(string message, Exception? innerException) : base(message, innerException) { }
}
