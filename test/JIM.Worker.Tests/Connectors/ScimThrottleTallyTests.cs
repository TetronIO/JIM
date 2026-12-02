// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Connectors.SCIM;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// When throttling is worth a warning on the Activity (#1468). A provider that throttles a little on every run is
/// working as designed; warning each time would turn every run amber and teach administrators to ignore the status. So
/// only throttling that cost a real share of the run, and a real amount of time, is reported.
/// </summary>
[TestFixture]
public class ScimThrottleTallyTests
{
    [Test]
    public void IsWorthReporting_NoThrottling_IsFalse()
    {
        Assert.That(new ScimThrottleTally().IsWorthReporting(TimeSpan.FromMinutes(10)), Is.False);
    }

    [Test]
    public void IsWorthReporting_WaitsAboveBothThresholds_IsTrue()
    {
        var tally = new ScimThrottleTally();
        tally.Record(TimeSpan.FromSeconds(42));

        Assert.That(tally.IsWorthReporting(TimeSpan.FromMinutes(5)), Is.True, "42 s of a 5-minute run is 14%.");
    }

    [Test]
    public void IsWorthReporting_SmallShareOfALongRun_IsFalse()
    {
        var tally = new ScimThrottleTally();
        tally.Record(TimeSpan.FromSeconds(30));

        Assert.That(tally.IsWorthReporting(TimeSpan.FromMinutes(10)), Is.False, "30 s of a 10-minute run is 5%.");
    }

    [Test]
    public void IsWorthReporting_LargeShareOfAShortRunButOnlySeconds_IsFalse()
    {
        var tally = new ScimThrottleTally();
        tally.Record(TimeSpan.FromSeconds(4));

        Assert.That(tally.IsWorthReporting(TimeSpan.FromSeconds(8)), Is.False, "4 s is half the run, but nobody waited long.");
    }

    [Test]
    public void IsWorthReporting_ElapsedShorterThanTheWaits_TreatsTheWaitsAsTheRun()
    {
        // the run cannot have taken less time than it spent waiting; a clock that says otherwise is measuring something else
        var tally = new ScimThrottleTally();
        tally.Record(TimeSpan.FromSeconds(60));

        Assert.That(tally.IsWorthReporting(TimeSpan.FromMilliseconds(5)), Is.True);
    }

    [Test]
    public void Record_FromParallelCallers_CountsEveryWait()
    {
        var tally = new ScimThrottleTally();

        Parallel.For(0, 100, _ => tally.Record(TimeSpan.FromSeconds(1)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tally.Count, Is.EqualTo(100));
            Assert.That(tally.TotalWait, Is.EqualTo(TimeSpan.FromSeconds(100)));
        }
    }
}
