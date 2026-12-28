// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Search;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The criteria of a Predefined Search that does not exist yet (#3401), held in memory by object reference, and the
/// graph handed to the server to create it with.
/// </summary>
[TestFixture]
public class PredefinedSearchCriteriaDraftTests
{
    private static readonly MetaverseAttribute Status = new() { Id = 9, Name = "Status", Type = AttributeDataType.Text };

    private static PredefinedSearchCriteria Criterion(string value) => new()
    {
        MetaverseAttribute = Status,
        MetaverseAttributeId = Status.Id,
        ComparisonType = SearchComparisonType.Equals,
        StringValue = value
    };

    [Test]
    public void AddCriterion_WithoutAGroup_MakesAnAllGroupAroundIt()
    {
        var groups = new List<PredefinedSearchCriteriaGroup>();
        var criterion = Criterion("Active");

        PredefinedSearchCriteriaDraft.AddCriterion(groups, null, criterion);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(groups, Has.Count.EqualTo(1));
            Assert.That(groups[0].Type, Is.EqualTo(SearchGroupType.All));
            Assert.That(groups[0].Criteria, Is.EqualTo(new[] { criterion }));
        }
    }

    [Test]
    public void RemoveGroup_NestedGroup_RemovesOnlyThatOne()
    {
        var groups = new List<PredefinedSearchCriteriaGroup>();
        var parent = PredefinedSearchCriteriaDraft.AddGroup(groups, null, SearchGroupType.All);
        var first = PredefinedSearchCriteriaDraft.AddGroup(groups, parent, SearchGroupType.Any);
        var second = PredefinedSearchCriteriaDraft.AddGroup(groups, parent, SearchGroupType.Any);

        PredefinedSearchCriteriaDraft.RemoveGroup(groups, first);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(groups, Is.EqualTo(new[] { parent }));
            Assert.That(parent.ChildGroups, Is.EqualTo(new[] { second }));
        }
    }

    [Test]
    public void Replace_EditedCopy_ChangesTheCriterionInPlace()
    {
        var existing = Criterion("Active");
        var edited = PredefinedSearchCriteriaDraft.Copy(existing);
        edited.StringValue = "Leaver";
        Assert.That(existing.StringValue, Is.EqualTo("Active"), "editing the copy must not change the original");

        PredefinedSearchCriteriaDraft.Replace(existing, edited);

        Assert.That(existing.StringValue, Is.EqualTo("Leaver"));
    }

    [Test]
    public void Replace_WithAnObjectDateCriterion_LeavesNothingOfTheAttributeOne()
    {
        var existing = Criterion("Active");

        PredefinedSearchCriteriaDraft.Replace(existing, new PredefinedSearchCriteria
        {
            ObjectProperty = MetaverseObjectProperty.LastUpdated,
            ComparisonType = SearchComparisonType.HasNoValue
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(existing.ObjectProperty, Is.EqualTo(MetaverseObjectProperty.LastUpdated));
            Assert.That(existing.MetaverseAttributeId, Is.Null);
            Assert.That(existing.MetaverseAttribute, Is.Null);
        }
    }

    [Test]
    public void ForSubmission_NestedCriteria_NumbersPositionsAndCarriesAttributeIdsOnly()
    {
        var groups = new List<PredefinedSearchCriteriaGroup>();
        var first = PredefinedSearchCriteriaDraft.AddGroup(groups, null, SearchGroupType.All);
        var second = PredefinedSearchCriteriaDraft.AddGroup(groups, null, SearchGroupType.Any);
        var child = PredefinedSearchCriteriaDraft.AddGroup(groups, second, SearchGroupType.All);
        PredefinedSearchCriteriaDraft.AddCriterion(groups, child, Criterion("Active"));
        PredefinedSearchCriteriaDraft.RemoveGroup(groups, first);
        var third = PredefinedSearchCriteriaDraft.AddGroup(groups, null, SearchGroupType.All);

        var submitted = PredefinedSearchCriteriaDraft.ForSubmission(groups);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(submitted.Select(g => g.Position), Is.EqualTo(new[] { 0, 1 }));
            Assert.That(submitted[0].ChildGroups[0].Criteria[0].MetaverseAttributeId, Is.EqualTo(Status.Id));
            Assert.That(submitted[0].ChildGroups[0].Criteria[0].MetaverseAttribute, Is.Null);
            Assert.That(child.Criteria[0].MetaverseAttribute, Is.SameAs(Status), "what is on screen is left as it was");
            Assert.That(submitted[1], Is.Not.SameAs(third));
        }
    }
}
