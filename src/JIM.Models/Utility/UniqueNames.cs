// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Utility;

/// <summary>
/// The rule that keeps the names an administrator picks things by unique (#3269, #3271, #3272): two names clash when
/// they are the same once leading and trailing spaces are removed and case is ignored, so "Nightly", "nightly" and
/// " Nightly " are one name. PowerShell matches names case-insensitively, so names that differ only in case would
/// still be ambiguous to a script. Shared by the servers, which refuse a clash, and the portal, which flags one as it
/// is typed, so both judge it the same way.
/// </summary>
/// <remarks>
/// This mirrors the database's unique indexes on <c>lower(btrim("Name"))</c>, which are the final arbiter:
/// <c>btrim</c> removes spaces only, so other whitespace is significant here too.
/// </remarks>
public static class UniqueNames
{
    /// <summary>
    /// The form a name is compared in: leading and trailing spaces removed, in lower case.
    /// </summary>
    public static string Normalise(string? name) => (name ?? string.Empty).Trim(' ').ToLowerInvariant();

    /// <summary>
    /// Whether two names are the same name for the purposes of uniqueness.
    /// </summary>
    public static bool AreSame(string? first, string? second) =>
        string.Equals(Normalise(first), Normalise(second), StringComparison.Ordinal);

    /// <summary>
    /// The name of the item among <paramref name="existing"/> that <paramref name="name"/> clashes with, as that item
    /// stores it, or null when the name is free. The item being renamed, <paramref name="excludeId"/>, never clashes
    /// with itself, so keeping a name or changing only its case is allowed.
    /// </summary>
    /// <param name="existing">The Id and name of every item the name must be unique among.</param>
    /// <param name="name">The name being given.</param>
    /// <param name="excludeId">The item being renamed; null when one is being created.</param>
    public static string? FindClash<TId>(IEnumerable<NamedItem<TId>> existing, string? name, TId? excludeId)
        where TId : struct, IEquatable<TId>
    {
        ArgumentNullException.ThrowIfNull(existing);

        foreach (var item in existing)
        {
            if (excludeId.HasValue && item.Id.Equals(excludeId.Value))
                continue;

            if (AreSame(item.Name, name))
                return item.Name;
        }

        return null;
    }
}

/// <summary>
/// An item's Id and name, read on their own so a new or renamed item's name can be checked against the others
/// (<see cref="UniqueNames"/>) without loading them whole.
/// </summary>
/// <param name="Id">The item's Id.</param>
/// <param name="Name">The item's name, as stored.</param>
public sealed record NamedItem<TId>(TId Id, string Name) where TId : struct;
