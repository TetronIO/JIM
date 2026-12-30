// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Models.Staging;

namespace JIM.Web.Models;

/// <summary>
/// How the portal writes a position a Connector describes in one of its import watermarks.
/// </summary>
public static class ImportWatermarkText
{
    /// <summary>
    /// One position: a number with its thousands separated, a point in time in local time, or the Connector's own text.
    /// </summary>
    public static string Value(ImportWatermarkPoint point) =>
        point.Number?.ToString("N0", CultureInfo.InvariantCulture)
        ?? point.Time?.ToLocalTime().ToFriendlyDate()
        ?? point.Text
        ?? string.Empty;
}
