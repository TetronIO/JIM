// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Operations;

namespace JIM.Utilities.Tests;

public class FipsModeEvaluatorTests
{
    private static readonly FipsProviderReading Strict = new()
    {
        FipsProviderActive = true,
        DefaultProviderActive = false,
        FipsPropertyDefault = true,
        FipsProviderVersion = FipsModeEvaluator.ValidatedProviderVersion
    };

    private static readonly FipsProviderReading Standard = new()
    {
        FipsProviderActive = false,
        DefaultProviderActive = true,
        FipsPropertyDefault = false,
        FipsProviderVersion = null
    };

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("false")]
    [TestCase("False")]
    public void Evaluate_SwitchOffAndStandardOpenSsl_NotRequestedNotEnabledAndMayStart(string? value)
    {
        var result = FipsModeEvaluator.Evaluate(value, Standard);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Requested, Is.False);
            Assert.That(result.Enabled, Is.False);
            Assert.That(result.ProviderVersion, Is.Null);
            Assert.That(result.Problem, Is.Null);
        }
    }

    [TestCase("true")]
    [TestCase("TRUE")]
    [TestCase(" True ")]
    public void Evaluate_SwitchOnAndStrictFipsMode_EnabledWithTheProviderVersion(string value)
    {
        var result = FipsModeEvaluator.Evaluate(value, Strict);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Requested, Is.True);
            Assert.That(result.Enabled, Is.True);
            Assert.That(result.ProviderVersion, Is.EqualTo("3.5.9"));
            Assert.That(result.Problem, Is.Null);
        }
    }

    [TestCase("yes")]
    [TestCase("1")]
    [TestCase("on")]
    [TestCase("strict")]
    public void Evaluate_SwitchValueNotTrueOrFalse_RefusesToStartNamingTheValue(string value)
    {
        // A security switch that quietly read "yes" as off would leave an organisation believing it was in FIPS mode.
        var result = FipsModeEvaluator.Evaluate(value, Strict);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Problem, Does.Contain("JIM_FIPS_MODE"));
            Assert.That(result.Problem, Does.Contain(value));
            Assert.That(result.Enabled, Is.False);
        }
    }

    [Test]
    public void Evaluate_SwitchOnButFipsProviderNotActive_RefusesToStart()
    {
        var result = FipsModeEvaluator.Evaluate("true", Strict with { FipsProviderActive = false, FipsProviderVersion = null });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Requested, Is.True);
            Assert.That(result.Enabled, Is.False);
            Assert.That(result.Problem, Does.Contain("FIPS provider is not active"));
        }
    }

    [Test]
    public void Evaluate_SwitchOnButDefaultProviderAlsoActive_RefusesToStart()
    {
        var result = FipsModeEvaluator.Evaluate("true", Strict with { DefaultProviderActive = true });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Enabled, Is.False);
            Assert.That(result.Problem, Does.Contain("default provider is active"));
        }
    }

    [Test]
    public void Evaluate_SwitchOnButFipsNotTheDefaultProperty_RefusesToStart()
    {
        var result = FipsModeEvaluator.Evaluate("true", Strict with { FipsPropertyDefault = false });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Enabled, Is.False);
            Assert.That(result.Problem, Does.Contain("fips=yes"));
        }
    }

    [Test]
    public void Evaluate_SwitchOnButProviderIsNotTheValidatedVersion_RefusesToStart()
    {
        var result = FipsModeEvaluator.Evaluate("true", Strict with { FipsProviderVersion = "3.5.8" });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Enabled, Is.False);
            Assert.That(result.Problem, Does.Contain("3.5.8"));
            Assert.That(result.Problem, Does.Contain("3.5.9"));
        }
    }

    [Test]
    public void Evaluate_SwitchOnAndOpenSslCouldNotBeRead_RefusesToStart()
    {
        var result = FipsModeEvaluator.Evaluate("true", FipsProviderReading.Unavailable);

        Assert.That(result.Problem, Is.Not.Null);
    }

    [Test]
    public void Evaluate_SwitchOffButProcessIsInStrictFipsMode_ReportsEnabledAndMayStart()
    {
        // Reports what the process is in, not what was asked for: an operator who configured OpenSSL by hand is told
        // the truth.
        var result = FipsModeEvaluator.Evaluate(null, Strict);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Requested, Is.False);
            Assert.That(result.Enabled, Is.True);
            Assert.That(result.Problem, Is.Null);
        }
    }

    [Test]
    public void Evaluate_SwitchOffAndFipsProviderBesideDefault_NotEnabled()
    {
        var result = FipsModeEvaluator.Evaluate(null, Strict with { DefaultProviderActive = true });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Enabled, Is.False);
            Assert.That(result.ProviderVersion, Is.Null);
            Assert.That(result.Problem, Is.Null);
        }
    }
}
