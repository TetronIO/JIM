// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Models.Localisation;
using JIM.Models.Search;
using JIM.Web.Localisation;
using NUnit.Framework;

namespace JIM.Web.Tests.Localisation;

/// <summary>
/// A criterion's relative date in the viewer's language: the right unit, direction and plural form for the language, and
/// nothing for a criterion that has no complete relative date. The wording is the translators' and is not asserted.
/// </summary>
[TestFixture]
public class RelativeDateDisplayTests
{
    [Test]
    public void Describe_EveryUnitAndDirection_UsesTheLanguagesOwnPluralForm(
        [Values("en-GB", "fr", "de")] string language,
        [Values] RelativeDateUnit unit,
        [Values] RelativeDateDirection direction,
        [Values(0, 1, 5)] int count)
    {
        UseLanguage(language);

        // French treats zero as singular; English and German treat only one as singular.
        var form = count == 1 || (count == 0 && language == "fr") ? "One" : "Other";
        var template = MessageCatalogueSources.Template(MessageCatalogues.ScopingCriteria, $"Relative{unit}{direction}{form}", CultureInfo.GetCultureInfo(language));

        Assert.That(template, Is.Not.Null);
        Assert.That(RelativeDateDisplay.Describe(Relative(count, unit, direction)), Is.EqualTo(string.Format(CultureInfo.CurrentCulture, template!, count)));
    }

    [Test]
    public void Describe_InATranslatedLanguage_IsNeverTheEnglish(
        [Values("fr", "de")] string language,
        [Values] RelativeDateUnit unit,
        [Values] RelativeDateDirection direction)
    {
        UseLanguage(language);

        Assert.That(RelativeDateDisplay.Describe(Relative(5, unit, direction)), Is.Not.EqualTo(RelativeDateResolver.Describe(5, unit, direction)));
    }

    [Test]
    public void Describe_AnAbsoluteDate_IsNull()
    {
        var criterion = Relative(5, RelativeDateUnit.Days, RelativeDateDirection.Ago);
        criterion.ValueMode = DateCriteriaValueMode.Absolute;

        Assert.That(RelativeDateDisplay.Describe(criterion), Is.Null);
    }

    [TestCase(null, RelativeDateUnit.Days, RelativeDateDirection.Ago)]
    [TestCase(5, null, RelativeDateDirection.Ago)]
    [TestCase(5, RelativeDateUnit.Days, null)]
    public void Describe_AnIncompleteRelativeDate_IsNull(int? count, RelativeDateUnit? unit, RelativeDateDirection? direction)
    {
        Assert.That(RelativeDateDisplay.Describe(Relative(count, unit, direction)), Is.Null);
    }

    private static CriterionValues Relative(int? count, RelativeDateUnit? unit, RelativeDateDirection? direction) => new()
    {
        ValueMode = DateCriteriaValueMode.Relative,
        RelativeCount = count,
        RelativeUnit = unit,
        RelativeDirection = direction
    };

    // NUnit restores both cultures after each test.
    private static void UseLanguage(string language) =>
        CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(language);
}
