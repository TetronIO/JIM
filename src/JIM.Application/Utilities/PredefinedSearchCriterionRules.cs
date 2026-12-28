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
    /// Makes a criterion ready to store (only the value its attribute's data type uses, dates in UTC, nothing at all
    /// for an operator that takes no value), and returns why it cannot be saved, or null when it can.
    /// </summary>
    public static string? Prepare(PredefinedSearchCriteria criterion, MetaverseAttribute attribute)
    {
        ArgumentNullException.ThrowIfNull(criterion);
        ArgumentNullException.ThrowIfNull(attribute);

        if (criterion.ValueMode == DateCriteriaValueMode.Relative)
        {
            if (attribute.Type == AttributeDataType.DateTime && criterion.DateTimeValue.HasValue)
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

            if (attribute.Type is not (AttributeDataType.Text or AttributeDataType.Number or AttributeDataType.LongNumber
                or AttributeDataType.Decimal or AttributeDataType.DateTime or AttributeDataType.Boolean or AttributeDataType.Guid))
                return $"Search criteria are not supported for {attribute.Type} attributes.";

            KeepValueFor(criterion, attribute.Type);
        }

        // The operator catalogue decides what this criterion may be (#2053): an operator offered for the attribute's
        // type in a Predefined Search, with the value it compares against. "has a value" and "has no value" store none.
        CriterionValidation.ClearValues(criterion);
        return CriterionValidation.Validate(criterion, attribute.Type, CriterionContext.PredefinedSearch, attribute.Name);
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
