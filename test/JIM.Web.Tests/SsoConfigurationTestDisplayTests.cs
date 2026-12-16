// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Linq;
using JIM.Models.Localisation;
using JIM.Models.Security;
using JIM.Web.Authentication;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// What the Test sign-in settings dialog shows for a result (#3151): the summary's severity, which checks open to
/// show their detail, and a name for every check.
/// </summary>
[TestFixture]
public class SsoConfigurationTestDisplayTests
{
    [TestCase(0, 0, Severity.Success)]
    [TestCase(0, 2, Severity.Warning)]
    [TestCase(1, 0, Severity.Error)]
    [TestCase(1, 1, Severity.Error)]
    public void SummarySeverity_FollowsTheWorstOutcome(int failed, int warnings, Severity expected)
    {
        var result = Result(failed, warnings);

        Assert.That(SsoConfigurationTestDisplay.SummarySeverity(result), Is.EqualTo(expected));
    }

    [Test]
    public void Summary_NamesTheCountsOfFailuresAndWarnings()
    {
        var summary = SsoConfigurationTestDisplay.Summary(Result(failed: 3, warnings: 2));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary, Does.Contain("3"));
            Assert.That(summary, Does.Contain("2"));
        }
    }

    [Test]
    public void Summary_AllPassed_DiffersFromAnyProblem()
    {
        Assert.That(SsoConfigurationTestDisplay.Summary(Result(0, 0)), Is.Not.EqualTo(SsoConfigurationTestDisplay.Summary(Result(0, 1))));
    }

    [TestCase(SsoConfigurationCheckOutcome.Failed, true)]
    [TestCase(SsoConfigurationCheckOutcome.Warning, true)]
    [TestCase(SsoConfigurationCheckOutcome.Passed, false)]
    [TestCase(SsoConfigurationCheckOutcome.NotChecked, false)]
    public void ShowsDetail_OnlyForAProblem(SsoConfigurationCheckOutcome outcome, bool expected)
    {
        var check = Check(SsoConfigurationCheckKind.ClientSecret, outcome);

        Assert.That(SsoConfigurationTestDisplay.ShowsDetail(check), Is.EqualTo(expected));
    }

    [Test]
    public void CheckName_EveryCheckHasItsOwn()
    {
        var names = Enum.GetValues<SsoConfigurationCheckKind>().Select(SsoConfigurationTestDisplay.CheckName).ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(names, Has.None.Empty);
            Assert.That(names, Is.Unique);
        }
    }

    [Test]
    public void OutcomeLabel_EveryOutcomeHasItsOwn()
    {
        var labels = Enum.GetValues<SsoConfigurationCheckOutcome>().Select(SsoConfigurationTestDisplay.OutcomeLabel).ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(labels, Has.None.Empty);
            Assert.That(labels, Is.Unique);
        }
    }

    private static SsoConfigurationTestResult Result(int failed, int warnings) => new(
        Enumerable.Repeat(SsoConfigurationCheckOutcome.Failed, failed)
            .Concat(Enumerable.Repeat(SsoConfigurationCheckOutcome.Warning, warnings))
            .Append(SsoConfigurationCheckOutcome.Passed)
            .Select(o => Check(SsoConfigurationCheckKind.Discovery, o))
            .ToList());

    private static SsoConfigurationCheck Check(SsoConfigurationCheckKind kind, SsoConfigurationCheckOutcome outcome) => new()
    {
        Kind = kind,
        Outcome = outcome,
        Settings = ["JIM_SSO_SECRET"],
        Summary = JimMessage.Create("JIM.Web:SignInText", "SsoTestRequiredPassed"),
        Fix = JimMessage.Create("JIM.Web:SignInText", "SsoTestRequiredMissingFix")
    };
}
