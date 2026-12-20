// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Hosting;
using JIM.Models.Core;
using JIM.Models.Operations;

namespace JIM.Worker.Tests.Hosting;

/// <summary>
/// The start-up check every JIM service runs before anything else: it reads <c>JIM_FIPS_MODE</c>, asks OpenSSL what
/// it is running, records the verdict for the process, and gives the exit code a refused start must end with.
/// </summary>
[TestFixture]
public class FipsModeGuardTests
{
    private static readonly FipsProviderReading StrictFips = new()
    {
        FipsProviderActive = true,
        DefaultProviderActive = false,
        FipsPropertyDefault = true,
        FipsProviderVersion = "3.5.9"
    };

    private static readonly FipsProviderReading DefaultProviders = new()
    {
        FipsProviderActive = false,
        DefaultProviderActive = true,
        FipsPropertyDefault = false,
        FipsProviderVersion = null
    };

    [TearDown]
    public void TearDown() => FipsModeGuard.ResetForTests();

    private static Func<string, string?> Environment(string? fipsMode) =>
        name => name == Constants.Config.FipsMode ? fipsMode : null;

    [Test]
    public void Current_BeforeAnyCheck_IsOffAndNotRequested()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FipsModeGuard.Current.Requested, Is.False);
            Assert.That(FipsModeGuard.Current.Enabled, Is.False);
            Assert.That(FipsModeGuard.Current.Problem, Is.Null);
        }
    }

    [Test]
    public void Check_SwitchOnAndProcessInStrictFipsMode_RecordsEnabledForTheProcess()
    {
        var result = FipsModeGuard.Check(Environment("true"), () => StrictFips);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Enabled, Is.True);
            Assert.That(result.Problem, Is.Null);
            Assert.That(FipsModeGuard.Current, Is.EqualTo(result));
            Assert.That(FipsModeGuard.Current.ProviderVersion, Is.EqualTo("3.5.9"));
        }
    }

    [Test]
    public void Check_SwitchOnButDefaultProvidersLoaded_ReturnsProblem()
    {
        var result = FipsModeGuard.Check(Environment("true"), () => DefaultProviders);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Requested, Is.True);
            Assert.That(result.Enabled, Is.False);
            Assert.That(result.Problem, Is.Not.Null);
        }
    }

    [Test]
    public void Check_SwitchUnset_RecordsOffWithNoProblem()
    {
        var result = FipsModeGuard.Check(Environment(null), () => DefaultProviders);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Requested, Is.False);
            Assert.That(result.Enabled, Is.False);
            Assert.That(result.Problem, Is.Null);
        }
    }

    [Test]
    public void Check_ReadsTheSwitchFromJimFipsMode()
    {
        string? asked = null;

        FipsModeGuard.Check(name => { asked = name; return null; }, () => DefaultProviders);

        Assert.That(asked, Is.EqualTo("JIM_FIPS_MODE"));
    }

    [Test]
    public void Describe_Enabled_NamesTheProviderVersionAndCertificate()
    {
        var result = FipsModeGuard.Check(Environment("true"), () => StrictFips);

        var description = FipsModeGuard.Describe(result);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(description, Does.Contain("3.5.9"));
            Assert.That(description, Does.Contain("5586"));
        }
    }

    [Test]
    public void Describe_Off_SaysFipsModeIsOff()
    {
        var result = FipsModeGuard.Check(Environment(null), () => DefaultProviders);

        Assert.That(FipsModeGuard.Describe(result), Does.Contain("off"));
    }

    [Test]
    public void RefusedExitCode_IsNonZeroAndDistinctFromAServiceFailure()
    {
        // HostRunner returns 1 when a background service fails; a refused start should be told apart from that.
        Assert.That(FipsModeGuard.RefusedExitCode, Is.Not.EqualTo(0).And.Not.EqualTo(1));
    }
}
