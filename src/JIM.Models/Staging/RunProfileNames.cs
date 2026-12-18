// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Staging.DTOs;
using JIM.Models.Utility;

namespace JIM.Models.Staging;

/// <summary>
/// The rule that keeps Run Profile names unique within a Connected System (#3269): two names clash when they are the
/// same once leading and trailing spaces are removed and case is ignored, so "Full Import", "full import" and
/// " Full Import " are one name. Shared by the server, which refuses a clash, and the portal, which flags one as it is
/// typed, so both judge it the same way.
/// </summary>
/// <remarks>
/// This mirrors the database's unique index on <c>("ConnectedSystemId", lower(btrim("Name")))</c>, which is the final
/// arbiter: <c>btrim</c> removes spaces only, so other whitespace is significant here too.
/// </remarks>
public static class RunProfileNames
{
    /// <summary>
    /// The form a Run Profile name is compared in: leading and trailing spaces removed, in lower case. The same rule as
    /// every other name an administrator picks something by (<see cref="UniqueNames"/>).
    /// </summary>
    public static string Normalise(string? name) => UniqueNames.Normalise(name);

    /// <summary>
    /// Whether two Run Profile names are the same name for the purposes of uniqueness.
    /// </summary>
    public static bool AreSame(string? first, string? second) =>
        string.Equals(Normalise(first), Normalise(second), StringComparison.Ordinal);

    /// <summary>
    /// The name of the Run Profile among <paramref name="existing"/> that <paramref name="name"/> clashes with, or null
    /// when it is free. The Run Profile being renamed, <paramref name="excludeRunProfileId"/>, never clashes with
    /// itself, so keeping a name or changing only its case is allowed.
    /// </summary>
    /// <param name="existing">The Id and name of every Run Profile on the Connected System.</param>
    /// <param name="name">The name being given.</param>
    /// <param name="excludeRunProfileId">The Run Profile being renamed; null when one is being created.</param>
    public static string? FindClash(IEnumerable<ConnectedSystemRunProfileName> existing, string? name, int? excludeRunProfileId)
    {
        ArgumentNullException.ThrowIfNull(existing);

        foreach (var runProfile in existing)
        {
            if (excludeRunProfileId.HasValue && runProfile.Id == excludeRunProfileId.Value)
                continue;

            if (AreSame(runProfile.Name, name))
                return runProfile.Name;
        }

        return null;
    }
}
