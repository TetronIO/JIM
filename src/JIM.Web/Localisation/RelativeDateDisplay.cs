// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Search;

namespace JIM.Web.Localisation;

/// <summary>
/// A criterion's relative date as the portal shows it: "90 days ago" in the viewer's language. Portal code uses this and
/// never <see cref="RelativeDateResolver.Describe"/> or a criterion's <c>ToString()</c>, which are always British English
/// for the logs, the REST API and configuration snapshots.
/// </summary>
public static class RelativeDateDisplay
{
    /// <summary>
    /// The relative date in the viewer's language; null when the criterion is not relative, or its count, unit or
    /// direction is not chosen yet.
    /// </summary>
    public static string? Describe(ICriterionValues criterion) =>
        criterion is { ValueMode: DateCriteriaValueMode.Relative, RelativeCount: { } count, RelativeUnit: { } unit, RelativeDirection: { } direction }
            ? RelativeDateResolver.DescribeMessage(count, unit, direction).Show()
            : null;
}
