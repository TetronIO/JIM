// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Models.Core;
using JIM.Models.Localisation;
using JIM.Models.Search;
using JIM.Utilities;

namespace JIM.Application.Utilities;

/// <summary>
/// What a Predefined Search criterion may be. The one set of rules for a criterion, whether it is added to a search
/// through the REST API or arrives with a new search (#3401); the operator rules themselves are
/// <see cref="CriterionValidation"/>'s.
/// </summary>
public static class PredefinedSearchCriterionRules
{
    /// <summary>
    /// Why a criterion cannot filter a search of this Metaverse Object Type on this attribute, or null when it can.
    /// </summary>
    /// <param name="attribute">The attribute the criterion names; null when there is no such attribute.</param>
    /// <param name="attributeId">The id the criterion gave.</param>
    /// <param name="assignedToType">Whether the attribute is assigned to the search's Metaverse Object Type.</param>
    /// <param name="objectTypeName">The search's Metaverse Object Type.</param>
    public static JimMessage? DescribeBindingProblem(MetaverseAttribute? attribute, int attributeId, bool assignedToType, string objectTypeName)
    {
        if (attribute == null)
            return ServerMessage.Create(nameof(ServerMessages.SearchCriterionAttributeNotFound), attributeId.ToString());

        return assignedToType
            ? null
            : ServerMessage.Create(nameof(ServerMessages.SearchCriterionAttributeNotBound), attribute.Name, objectTypeName);
    }

    /// <summary>
    /// Why a criterion does not name what it filters on, or null when it does: a Metaverse Attribute or a date of the
    /// Metaverse Object, exactly one of the two (#3400).
    /// </summary>
    public static JimMessage? DescribeSubjectProblem(PredefinedSearchCriteria criterion)
    {
        ArgumentNullException.ThrowIfNull(criterion);

        if (criterion.MetaverseAttributeId.HasValue == criterion.ObjectProperty.HasValue)
            return ServerMessage.Create(nameof(ServerMessages.SearchCriterionNeedsOneSubject));

        return criterion.ObjectProperty is { } property && !Enum.IsDefined(property)
            ? ServerMessage.Create(nameof(ServerMessages.SearchCriterionUnknownDate), ((int)property).ToString())
            : null;
    }

    /// <summary>
    /// Makes a criterion ready to store (only the value its attribute's data type uses, dates in UTC, nothing at all
    /// for an operator that takes no value), and returns why it cannot be saved, or null when it can.
    /// </summary>
    public static string? Prepare(PredefinedSearchCriteria criterion, MetaverseAttribute attribute)
    {
        ArgumentNullException.ThrowIfNull(criterion);
        ArgumentNullException.ThrowIfNull(attribute);

        return PrepareFor(criterion, attribute.Type, attribute.Name);
    }

    /// <summary>
    /// <see cref="Prepare"/> for a criterion on a date of the Metaverse Object. It takes a date as a DateTime attribute
    /// does, but not every operator of one: see <see cref="SearchComparisonOperators.ForObjectDates"/>.
    /// </summary>
    public static string? PrepareObjectDate(PredefinedSearchCriteria criterion)
    {
        ArgumentNullException.ThrowIfNull(criterion);
        var property = criterion.ObjectProperty
            ?? throw new ArgumentException("The criterion does not name a date of the Metaverse Object.", nameof(criterion));

        if (!SearchComparisonOperators.ForObjectDates.Contains(criterion.ComparisonType))
            return $"Operator '{criterion.ComparisonType}' cannot be used with the object date {property}. Use one of: {string.Join(", ", SearchComparisonOperators.ForObjectDates)}.";

        var reason = PrepareFor(criterion, AttributeDataType.DateTime, property.ToString());
        criterion.CaseSensitive = true; // there is no text to compare
        return reason;
    }

    private static string? PrepareFor(PredefinedSearchCriteria criterion, AttributeDataType dataType, string name)
    {
        if (criterion.ValueMode == DateCriteriaValueMode.Relative)
        {
            if (dataType == AttributeDataType.DateTime && criterion.DateTimeValue.HasValue)
                return "Provide either an absolute date value or relative fields, not both.";
            if (criterion.RelativeCount < 0)
                return "relativeCount must be zero or positive; use the direction to offset into the past or future.";

            KeepValueFor(criterion, null);
        }
        else
        {
            criterion.RelativeCount = null;
            criterion.RelativeUnit = null;
            criterion.RelativeDirection = null;

            if (dataType is not (AttributeDataType.Text or AttributeDataType.Number or AttributeDataType.LongNumber
                or AttributeDataType.Decimal or AttributeDataType.DateTime or AttributeDataType.Boolean or AttributeDataType.Guid))
                return $"Search criteria are not supported for {dataType} attributes.";

            KeepValueFor(criterion, dataType);
        }

        // The operator catalogue decides what this criterion may be (#2053): an operator offered for the attribute's
        // type in a Predefined Search, with the value it compares against. "has a value" and "has no value" store none.
        CriterionValidation.ClearValues(criterion);
        return CriterionValidation.Validate(criterion, dataType, CriterionContext.PredefinedSearch, name);
    }

    /// <summary>Keeps only the value carrier for <paramref name="type"/>, or none.</summary>
    private static void KeepValueFor(PredefinedSearchCriteria criterion, AttributeDataType? type)
    {
        if (type != AttributeDataType.Text)
            criterion.StringValue = null;
        if (type != AttributeDataType.Number)
            criterion.IntValue = null;
        if (type != AttributeDataType.LongNumber)
            criterion.LongValue = null;
        if (type != AttributeDataType.Decimal)
            criterion.DecimalValue = null;
        if (type != AttributeDataType.DateTime)
            criterion.DateTimeValue = null;
        else if (criterion.DateTimeValue is { } date)
            criterion.DateTimeValue = ToUtc(date);
        if (type != AttributeDataType.Boolean)
            criterion.BoolValue = null;
        if (type != AttributeDataType.Guid)
            criterion.GuidValue = null;
    }

    /// <summary>A date with no kind is taken to be UTC already, which is how JIM stores them.</summary>
    private static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
