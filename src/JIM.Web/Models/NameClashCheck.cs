// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Models.Utility;

namespace JIM.Web.Models;

/// <summary>
/// Flags, as it is typed, a name another Connected System, Synchronisation Rule or Schedule already has (#3271, #3272),
/// by the rule the server applies (<see cref="UniqueNames"/>): case and leading or trailing spaces are ignored, and the
/// item being renamed never clashes with itself, so keeping a name or changing only its case is fine.
/// </summary>
/// <remarks>
/// The names are read once, when the form opens, so a name saved by someone else since cannot be seen here. The server
/// refuses that one, and <see cref="RefusedByServer"/> keeps its refusal on the field until the name changes.
/// </remarks>
/// <typeparam name="TId">The type of the items' Ids.</typeparam>
public sealed class NameClashCheck<TId> where TId : struct, IEquatable<TId>
{
    private readonly IReadOnlyList<NamedItem<TId>> _existing;
    private readonly string _takenFormat;
    private (string Name, string Refusal)? _refusedByServer;

    /// <param name="existing">The Id and name of every item the name must be unique among.</param>
    /// <param name="takenFormat">The message for a taken name; <c>{0}</c> is the name of the item that has it, as stored.</param>
    /// <param name="excludeId">The item being renamed; null when one is being created.</param>
    public NameClashCheck(IEnumerable<NamedItem<TId>> existing, string takenFormat, TId? excludeId = null)
    {
        _existing = existing.ToList();
        _takenFormat = takenFormat;
        ExcludeId = excludeId;
    }

    /// <summary>
    /// The item being renamed, which never clashes with itself; null when one is being created.
    /// </summary>
    public TId? ExcludeId { get; set; }

    /// <summary>
    /// The message for the name field, or null when the name is free (or empty, which the field's own Required check
    /// reports).
    /// </summary>
    public string? Validate(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        if (_refusedByServer is { } refused && UniqueNames.AreSame(refused.Name, name))
            return refused.Refusal;

        var clash = UniqueNames.FindClash(_existing, name, ExcludeId);
        return clash == null ? null : string.Format(CultureInfo.CurrentCulture, _takenFormat, clash);
    }

    /// <summary>
    /// Whether the name is free, as far as this check can tell.
    /// </summary>
    public bool IsFree(string? name) => Validate(name) == null;

    /// <summary>
    /// Keeps the server's refusal of a name, so the field goes on showing it until the name changes.
    /// </summary>
    /// <param name="name">The name the server refused.</param>
    /// <param name="refusal">The refusal, in the reader's language.</param>
    public void RefusedByServer(string name, string refusal) => _refusedByServer = (name, refusal);
}
