// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Bunit;
using JIM.Models.Core;
using JIM.Models.Search;
using JIM.Web.Localisation;
using JIM.Web.Shared;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// Covers what <see cref="CriterionValueEditor"/> asks for under each operator (#2053): nothing for "has a value" and
/// "has no value", which compare against no value, and a pattern, checked as it is typed, for the pattern operators.
/// </summary>
[TestFixture]
public class CriterionValueEditorTests : JimComponentTestContext
{
    private IRenderedComponent<CriterionValueEditor> RenderEditor(SearchComparisonType op, AttributeDataType type, string? value = null) =>
        Render<CriterionValueEditor>(p => p
            .Add(c => c.Criterion, new CriterionValues { ComparisonType = op, StringValue = value })
            .Add(c => c.AttributeType, type));

    [TestCase(SearchComparisonType.HasValue, AttributeDataType.Text)]
    [TestCase(SearchComparisonType.HasNoValue, AttributeDataType.Number)]
    [TestCase(SearchComparisonType.HasNoValue, AttributeDataType.DateTime)]
    public void PresenceOperator_AsksForNoValue(SearchComparisonType op, AttributeDataType type)
    {
        var cut = RenderEditor(op, type);

        Assert.That(cut.Markup.Trim(), Is.Empty);
    }

    [Test]
    public void NoOperatorChosenYet_StillShowsTheValueInput()
    {
        var cut = RenderEditor(SearchComparisonType.NotSet, AttributeDataType.Text);

        Assert.That(cut.FindComponent<MudTextField<string>>().Instance.Label, Is.EqualTo("Text Value"));
    }

    [Test]
    public void PatternOperator_AsksForAPattern()
    {
        var cut = RenderEditor(SearchComparisonType.MatchesPattern, AttributeDataType.Text);

        Assert.That(cut.FindComponent<MudTextField<string>>().Instance.Label, Is.EqualTo("Pattern"));
    }

    [Test]
    public void PatternOperator_InvalidPattern_ShowsWhyBeforeSaving()
    {
        var cut = RenderEditor(SearchComparisonType.NotMatchesPattern, AttributeDataType.Text, "[a-z");

        Assert.That(cut.Markup, Does.Contain("The pattern is not a valid regular expression"));
    }

    [Test]
    public void PatternOperator_ValidPattern_ShowsNoError()
    {
        var cut = RenderEditor(SearchComparisonType.MatchesPattern, AttributeDataType.Text, @"^[a-z.]+@example\.org$");

        Assert.That(cut.Markup, Does.Not.Contain("not a valid regular expression"));
    }

    [Test]
    [SetUICulture("fr")]
    public void RelativeDate_InFrench_PreviewsTheDateInFrench()
    {
        var criterion = new CriterionValues
        {
            ComparisonType = SearchComparisonType.LessThan,
            ValueMode = DateCriteriaValueMode.Relative,
            RelativeCount = 90,
            RelativeUnit = RelativeDateUnit.Days,
            RelativeDirection = RelativeDateDirection.Ago
        };

        var cut = Render<CriterionValueEditor>(p => p
            .Add(c => c.Criterion, criterion)
            .Add(c => c.AttributeType, AttributeDataType.DateTime));

        var preview = cut.Find(".jim-section-caption").TextContent;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(preview, Does.Contain(RelativeDateResolver.DescribeMessage(90, RelativeDateUnit.Days, RelativeDateDirection.Ago).Show()));
            Assert.That(preview, Does.Not.Contain(RelativeDateResolver.Describe(90, RelativeDateUnit.Days, RelativeDateDirection.Ago)));
        }
    }
}
