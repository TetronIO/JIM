// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.TestGraphService;

/// <summary>
/// What the harness's <c>/_stand-in/lag</c> control asks for (#3220): answer reads from before the writes that follow,
/// as Microsoft Graph does for a while after it accepts a write, since it answers reads from replicas that receive the
/// write later. Every kind off, the default, is a tenant that reads its own writes at once, and switching a kind off
/// shows everything of that kind that was held back.
/// </summary>
/// <param name="Properties">
/// A changed object still reads as it was before the change, in a list and by its id, while a delta round reports it
/// changed with its new values: Graph's changes are not answered by the replica the read is.
/// </param>
/// <param name="Creations">
/// A created object is left out of lists and of delta rounds. A read of it by its id finds it, as a write that refers
/// to it does.
/// </param>
/// <param name="Members">
/// A group's members read as they were before a member was added or removed, while a delta round reports who was added
/// and who removed (<c>members@delta</c>). A read of the members of a group made meanwhile does not find the group
/// (HTTP 404), though a list holds it and a read by its id finds it.
/// </param>
/// <param name="Reads">
/// How many reads of each written object, or of each changed group's members, are answered from before the write, and
/// how many list reads leave a created object out. Zero holds them back until the harness catches the tenant up.
/// </param>
public sealed record GraphLag(bool Properties = false, bool Creations = false, bool Members = false, int Reads = 0)
{
    /// <summary>A tenant that reads its own writes at once.</summary>
    public static GraphLag None { get; } = new();
}

/// <summary>
/// The lag in force and what it holds back at this moment: objects read as they were before a change, created objects
/// no list holds yet, and groups whose members read as they were.
/// </summary>
public sealed record GraphLagStatus(GraphLag Lag, int ObjectsBehind, int CreationsUnlisted, int MembershipsBehind);

/// <summary>
/// What the harness's <c>/_stand-in/lag/fall-behind</c> control asks for: answer the next <see cref="Reads"/> reads of
/// everything that had caught up from before its write again, as a replica that never received the write answers a
/// later read. Zero holds them back until the harness catches the tenant up.
/// </summary>
public sealed record GraphLagFallBehind(int Reads = 0);

/// <summary>One Graph request the tenant answered, a <c>$batch</c>'s requests each on their own.</summary>
/// <param name="Path">The path below <c>/v1.0/</c>, without its query.</param>
public sealed record GraphRequestLogEntry(string Method, string Path, int Status);
