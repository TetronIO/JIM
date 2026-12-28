// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Search;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// What a Predefined Search criterion filters by, as the criteria editor's "Filter by" select holds it (#3400): a
/// Metaverse Attribute or a date of the Metaverse Object.
/// </summary>
[TestFixture]
public class PredefinedSearchCriterionSubjectTests
{
    private static readonly MetaverseAttribute OwnCreated = new() { Id = 7, Name = "Created", Type = AttributeDataType.Text };

    [Test]
    public void Of_AttributeNamedCreated_IsNotTheObjectDate()
    {
        var attribute = PredefinedSearchCriterionSubject.Of(OwnCreated);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(attribute, Is.Not.EqualTo(PredefinedSearchCriterionSubject.Created));
            Assert.That(attribute.DataType, Is.EqualTo(AttributeDataType.Text));
        }
    }

    [Test]
    public void ObjectDates_AreCreatedThenUpdated_AndCompareAsDateTime()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PredefinedSearchCriterionSubject.ObjectDates.Select(s => s.Property),
                Is.EqualTo(new MetaverseObjectProperty?[] { MetaverseObjectProperty.Created, MetaverseObjectProperty.LastUpdated }));
            Assert.That(PredefinedSearchCriterionSubject.ObjectDates.Select(s => s.DataType), Is.All.EqualTo(AttributeDataType.DateTime));
        }
    }

    [Test]
    public void From_ObjectDateCriterion_IsThatDate()
    {
        var criterion = new PredefinedSearchCriteria { ObjectProperty = MetaverseObjectProperty.LastUpdated };

        Assert.That(PredefinedSearchCriterionSubject.From(criterion, [OwnCreated]), Is.EqualTo(PredefinedSearchCriterionSubject.Updated));
    }

    [Test]
    public void From_CriterionWithOnlyTheAttributeId_FindsTheAttribute()
    {
        var criterion = new PredefinedSearchCriteria { MetaverseAttributeId = OwnCreated.Id };

        Assert.That(PredefinedSearchCriterionSubject.From(criterion, [OwnCreated])?.Attribute, Is.SameAs(OwnCreated));
    }

    [Test]
    public void From_CriterionNamingNothing_IsNull()
    {
        Assert.That(PredefinedSearchCriterionSubject.From(new PredefinedSearchCriteria(), [OwnCreated]), Is.Null);
    }

    [Test]
    public void ApplyTo_ObjectDate_ClearsTheAttribute()
    {
        var criterion = new PredefinedSearchCriteria { MetaverseAttribute = OwnCreated, MetaverseAttributeId = OwnCreated.Id };

        PredefinedSearchCriterionSubject.Created.ApplyTo(criterion);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(criterion.ObjectProperty, Is.EqualTo(MetaverseObjectProperty.Created));
            Assert.That(criterion.MetaverseAttribute, Is.Null);
            Assert.That(criterion.MetaverseAttributeId, Is.Null);
        }
    }

    [Test]
    public void ApplyTo_Attribute_ClearsTheObjectDate()
    {
        var criterion = new PredefinedSearchCriteria { ObjectProperty = MetaverseObjectProperty.Created };

        PredefinedSearchCriterionSubject.Of(OwnCreated).ApplyTo(criterion);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(criterion.ObjectProperty, Is.Null);
            Assert.That(criterion.MetaverseAttributeId, Is.EqualTo(OwnCreated.Id));
        }
    }
}
