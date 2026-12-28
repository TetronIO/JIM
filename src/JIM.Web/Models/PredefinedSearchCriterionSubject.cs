// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Search;

namespace JIM.Web.Models;

/// <summary>
/// What a Predefined Search criterion filters by: a Metaverse Attribute, or a date of the Metaverse Object itself
/// (#3400). Attributes are told apart from the dates by what they are, never by name, so an attribute an administrator
/// has called "Created" stays its own choice.
/// </summary>
public sealed class PredefinedSearchCriterionSubject : IEquatable<PredefinedSearchCriterionSubject>
{
    private PredefinedSearchCriterionSubject(MetaverseAttribute? attribute, MetaverseObjectProperty? property)
    {
        Attribute = attribute;
        Property = property;
    }

    public static PredefinedSearchCriterionSubject Created { get; } = new(null, MetaverseObjectProperty.Created);

    public static PredefinedSearchCriterionSubject Updated { get; } = new(null, MetaverseObjectProperty.LastUpdated);

    /// <summary>The object dates, in the order they are offered.</summary>
    public static IReadOnlyList<PredefinedSearchCriterionSubject> ObjectDates { get; } = [Created, Updated];

    public static PredefinedSearchCriterionSubject Of(MetaverseAttribute attribute) => new(attribute, null);

    /// <summary>
    /// What the criterion filters by, or null while it names nothing. The attribute is taken from
    /// <paramref name="attributes"/> where it is there, and from the criterion otherwise.
    /// </summary>
    public static PredefinedSearchCriterionSubject? From(PredefinedSearchCriteria criterion, IReadOnlyList<MetaverseAttribute> attributes)
    {
        if (criterion.ObjectProperty is { } property)
            return ObjectDates.FirstOrDefault(d => d.Property == property);

        var id = criterion.MetaverseAttribute?.Id ?? criterion.MetaverseAttributeId;
        var attribute = attributes.FirstOrDefault(a => a.Id == id) ?? criterion.MetaverseAttribute;
        return attribute == null ? null : Of(attribute);
    }

    /// <summary>The attribute; null for an object date.</summary>
    public MetaverseAttribute? Attribute { get; }

    /// <summary>The object date; null for an attribute.</summary>
    public MetaverseObjectProperty? Property { get; }

    public string Name => Property is { } property ? ObjectDateNames.Of(property) : Attribute!.Name;

    public AttributeDataType DataType => Attribute?.Type ?? AttributeDataType.DateTime;

    /// <summary>Points the criterion at this, and away from whatever it named before.</summary>
    public void ApplyTo(PredefinedSearchCriteria criterion)
    {
        criterion.ObjectProperty = Property;
        criterion.MetaverseAttribute = Attribute;
        criterion.MetaverseAttributeId = Attribute?.Id;
    }

    public bool Equals(PredefinedSearchCriterionSubject? other) =>
        other != null && Property == other.Property && Attribute?.Id == other.Attribute?.Id;

    public override bool Equals(object? obj) => Equals(obj as PredefinedSearchCriterionSubject);

    public override int GetHashCode() => HashCode.Combine(Property, Attribute?.Id);
}
