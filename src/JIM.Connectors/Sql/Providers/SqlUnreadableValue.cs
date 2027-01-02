// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Connectors.Sql.Providers;

/// <summary>
/// Stands in a row for a value the database holds and JIM has no equivalent of (PostgreSQL's <c>infinity</c> and
/// <c>NaN</c>, say), so that the attribute it belongs to is reported against its own object rather than an invented
/// value being imported, or the whole run failing over one cell.
/// </summary>
/// <param name="RawText">The value as the database would write it, or null where there is nothing useful to show.</param>
/// <param name="Reason">Why JIM cannot hold it, for the administrator.</param>
internal sealed record SqlUnreadableValue(string? RawText, string Reason)
{
    /// <summary>
    /// The exception every conversion raises on meeting one, which the import reports as that value's error.
    /// </summary>
    internal InvalidCastException ToException() => new(Reason);

    public override string ToString() => RawText ?? string.Empty;
}
