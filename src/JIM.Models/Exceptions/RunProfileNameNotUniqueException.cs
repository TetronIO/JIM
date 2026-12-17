// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Exceptions;

/// <summary>
/// A Run Profile could not be saved because another Run Profile on the same Connected System already has its name,
/// compared ignoring case and leading or trailing spaces (#3269).
/// <para>
/// The repository's translation of the <c>23505</c> the database's unique index raises. The server checks for a clash
/// before it writes, so this is only reached when two saves race: the index lets exactly one of them through, and the
/// other surfaces here for the server to report as the same refusal its own check gives.
/// </para>
/// </summary>
public class RunProfileNameNotUniqueException : OperationalException
{
    public RunProfileNameNotUniqueException(string message) : base(message) { }

    public RunProfileNameNotUniqueException(string message, Exception? innerException) : base(message, innerException) { }
}
