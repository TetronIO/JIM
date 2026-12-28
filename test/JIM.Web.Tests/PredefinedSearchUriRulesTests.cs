// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Search;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The URI a new Predefined Search is offered from its name, and what the portal refuses as one (#3401).
/// </summary>
[TestFixture]
public class PredefinedSearchUriRulesTests
{
    [TestCase("Contractors", "contractors")]
    [TestCase("All Devices", "all-devices")]
    [TestCase("  Joining -- Soon!  ", "joining-soon")]
    [TestCase("Employés à Zürich (2026)", "employes-a-zurich-2026")]
    [TestCase("!!!", "")]
    [TestCase("", "")]
    [TestCase(null, "")]
    public void Slug_Name_IsLowerCaseUnaccentedAndHyphenated(string? name, string expected)
    {
        Assert.That(PredefinedSearchUriRules.Slug(name), Is.EqualTo(expected));
    }

    [Test]
    public void Slug_LongName_IsCutToTheLongestUriWithoutATrailingHyphen()
    {
        var name = new string('a', PredefinedSearch.MaxUriLength - 1) + " bcd";

        var slug = PredefinedSearchUriRules.Slug(name);

        Assert.That(slug, Is.EqualTo(new string('a', PredefinedSearch.MaxUriLength - 1)));
    }

    [TestCase("", PredefinedSearchUriProblem.Required)]
    [TestCase("Contractors", PredefinedSearchUriProblem.Format)]
    [TestCase("a--b", PredefinedSearchUriProblem.Format)]
    [TestCase("-a", PredefinedSearchUriProblem.Format)]
    [TestCase("a b", PredefinedSearchUriProblem.Format)]
    [TestCase("new", PredefinedSearchUriProblem.Reserved)]
    public void Check_UnacceptableUri_SaysWhy(string uri, PredefinedSearchUriProblem expected)
    {
        Assert.That(PredefinedSearchUriRules.Check(uri), Is.EqualTo(expected));
    }

    [Test]
    public void Check_TooLongUri_SaysSo()
    {
        Assert.That(PredefinedSearchUriRules.Check(new string('a', PredefinedSearch.MaxUriLength + 1)), Is.EqualTo(PredefinedSearchUriProblem.TooLong));
    }

    [TestCase("contractors")]
    [TestCase("new-starters")]
    public void Check_AcceptableUri_ReportsNothing(string uri)
    {
        Assert.That(PredefinedSearchUriRules.Check(uri), Is.Null);
    }

    [Test]
    public void ListPath_UsesTheTypesPluralNameAsThePortalRoutesIt()
    {
        Assert.That(PredefinedSearchUriRules.ListPath("Service Accounts", "stale"), Is.EqualTo("/t/service-accounts/s/stale"));
    }
}
