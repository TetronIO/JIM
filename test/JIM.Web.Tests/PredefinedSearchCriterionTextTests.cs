// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Models.Core;
using JIM.Models.Search;
using JIM.Web.Localisation;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The value shown for a Predefined Search criterion (#3401). An absolute date set through the REST API can carry a time,
/// which must not be hidden, and is shown as stored (UTC), never moved to another time zone.
/// </summary>
[TestFixture]
[SetCulture("en-GB")]
public class PredefinedSearchCriterionTextTests
{
    private static PredefinedSearchCriteria Date(DateTime value) => new()
    {
        MetaverseAttribute = new MetaverseAttribute { Name = "Employee End Date", Type = AttributeDataType.DateTime },
        ValueMode = DateCriteriaValueMode.Absolute,
        DateTimeValue = value
    };

    [Test]
    public void Value_DateAtMidnight_ShowsTheDateAlone()
    {
        Assert.That(PredefinedSearchCriterionText.Value(Date(new DateTime(2026, 3, 5, 0, 0, 0, DateTimeKind.Utc))), Is.EqualTo("05/03/2026"));
    }

    [Test]
    public void Value_DateWithATime_ShowsTheStoredTimeToo()
    {
        Assert.That(PredefinedSearchCriterionText.Value(Date(new DateTime(2026, 3, 5, 23, 45, 0, DateTimeKind.Utc))), Is.EqualTo("05/03/2026 23:45"));
    }

    [Test]
    public void Value_DateWithSeconds_ShowsThemToo()
    {
        Assert.That(PredefinedSearchCriterionText.Value(Date(new DateTime(2026, 3, 5, 0, 0, 30, DateTimeKind.Utc))), Is.EqualTo("05/03/2026 00:00:30"));
    }

    [Test]
    public void Value_ObjectDate_IsShownAsADate()
    {
        var criterion = new PredefinedSearchCriteria
        {
            ObjectProperty = MetaverseObjectProperty.Created,
            ValueMode = DateCriteriaValueMode.Absolute,
            DateTimeValue = new DateTime(2026, 3, 5, 0, 0, 0, DateTimeKind.Utc)
        };

        Assert.That(PredefinedSearchCriterionText.Value(criterion), Is.EqualTo("05/03/2026"));
    }

    [Test]
    public void Value_Text_IsTheTextAlone()
    {
        var criterion = new PredefinedSearchCriteria
        {
            MetaverseAttribute = new MetaverseAttribute { Name = "Employee Type", Type = AttributeDataType.Text },
            StringValue = "Contractor"
        };

        Assert.That(PredefinedSearchCriterionText.Value(criterion), Is.EqualTo("Contractor"));
    }

    [TestCase("fr", false)]
    [TestCase("de", false)]
    [TestCase("fr", true)]
    [TestCase("de", true)]
    public void Value_RelativeDate_IsInTheViewersLanguage(string language, bool objectDate)
    {
        // NUnit restores the culture after each test.
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        var criterion = new PredefinedSearchCriteria
        {
            MetaverseAttribute = objectDate ? null! : new MetaverseAttribute { Name = "Employee End Date", Type = AttributeDataType.DateTime },
            ObjectProperty = objectDate ? MetaverseObjectProperty.Created : null,
            ValueMode = DateCriteriaValueMode.Relative,
            RelativeCount = 90,
            RelativeUnit = RelativeDateUnit.Days,
            RelativeDirection = RelativeDateDirection.Ago
        };

        var value = PredefinedSearchCriterionText.Value(criterion);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(value, Is.EqualTo(RelativeDateResolver.DescribeMessage(90, RelativeDateUnit.Days, RelativeDateDirection.Ago).Show()));
            Assert.That(value, Is.Not.EqualTo(RelativeDateResolver.Describe(90, RelativeDateUnit.Days, RelativeDateDirection.Ago)));
        }
    }
}
