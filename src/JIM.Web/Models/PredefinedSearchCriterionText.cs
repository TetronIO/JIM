// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Models.Core;
using JIM.Models.Search;
using JIM.Web.Localisation;
using JIM.Web.Resources;

namespace JIM.Web.Models;

/// <summary>
/// A Predefined Search criterion's value on its own, for showing after the Metaverse Attribute and the comparison.
/// </summary>
public static class PredefinedSearchCriterionText
{
    public static string Value(PredefinedSearchCriteria criterion) => DataType(criterion) switch
    {
        AttributeDataType.Text => criterion.StringValue ?? string.Empty,
        AttributeDataType.Number => criterion.IntValue?.ToString(CultureInfo.CurrentCulture) ?? string.Empty,
        AttributeDataType.LongNumber => criterion.LongValue?.ToString(CultureInfo.CurrentCulture) ?? string.Empty,
        AttributeDataType.Decimal => criterion.DecimalValue?.ToString(CultureInfo.CurrentCulture) ?? string.Empty,
        AttributeDataType.Guid => criterion.GuidValue?.ToString() ?? string.Empty,
        AttributeDataType.Boolean => criterion.BoolValue switch { true => SearchText.Yes, false => SearchText.No, _ => string.Empty },
        AttributeDataType.DateTime when criterion.ValueMode != DateCriteriaValueMode.Relative => Date(criterion.DateTimeValue),
        AttributeDataType.DateTime => RelativeDateDisplay.Describe(criterion) ?? string.Empty,
        _ => criterion.ToString()
    };

    // A date of the Metaverse Object names no attribute, and is a date all the same.
    private static AttributeDataType? DataType(PredefinedSearchCriteria criterion) =>
        criterion.ObjectProperty.HasValue ? AttributeDataType.DateTime : criterion.MetaverseAttribute?.Type;

    // As stored, which is UTC, with no conversion, as the criterion's own description has it. A time is shown only when
    // there is one: the portal's date picker sets none, but the REST API can.
    private static string Date(DateTime? value)
    {
        if (value is not { } date)
            return string.Empty;

        var format = date.TimeOfDay == TimeSpan.Zero ? "d" : date.Second == 0 ? "g" : "G";
        return date.ToString(format, CultureInfo.CurrentCulture);
    }
}
