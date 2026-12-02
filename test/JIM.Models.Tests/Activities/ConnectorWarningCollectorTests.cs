// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Linq;
using System.Threading.Tasks;
using JIM.Models.Activities;
using NUnit.Framework;

namespace JIM.Models.Tests.Activities;

/// <summary>
/// How the warnings a Connector raises during a run are gathered for its Activity (#1468): every distinct warning is kept,
/// a keyed warning is replaced by its latest report, a repeat says nothing new, and the number kept is capped.
/// </summary>
[TestFixture]
public class ConnectorWarningCollectorTests
{
    [Test]
    public void Add_DistinctWarnings_KeepsEveryOneInTheOrderReported()
    {
        var collector = new ConnectorWarningCollector();

        collector.Add("Delta Import fell back to a full read.");
        collector.Add("The service provider rate-limited JIM.");

        Assert.That(collector.Warnings.Select(w => w.English), Is.EqualTo(new[]
        {
            "Delta Import fell back to a full read.",
            "The service provider rate-limited JIM."
        }), "A run that hit two conditions reports both; keeping only the first was the defect #1468 removes.");
    }

    [Test]
    public void Add_SameKeyTwice_KeepsTheLatestReportInTheFirstOnesPlace()
    {
        var collector = new ConnectorWarningCollector();

        collector.Add("Throttled 3 times.", key: "Throttled");
        collector.Add("Bulk was turned off.", key: "BulkUnavailable");
        collector.Add("Throttled 14 times.", key: "Throttled");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(collector.Warnings.Select(w => w.English), Is.EqualTo(new[] { "Throttled 14 times.", "Bulk was turned off." }),
                "A Connector keeps its own running total under one key, so its latest report supersedes the earlier ones.");
            Assert.That(collector.Warnings.Select(w => w.Key), Is.EqualTo(new[] { "Throttled", "BulkUnavailable" }));
        }
    }

    [Test]
    public void Add_IdenticalUnkeyedTextTwice_KeepsItOnce()
    {
        var collector = new ConnectorWarningCollector();

        collector.Add("Delta Import fell back to a full read.");
        collector.Add("Delta Import fell back to a full read.");

        Assert.That(collector.Warnings, Has.Count.EqualTo(1),
            "A warning repeated on every page says nothing the first did not.");
    }

    [Test]
    public void Add_BlankText_IsIgnored()
    {
        var collector = new ConnectorWarningCollector();

        collector.Add("   ");
        collector.Add(string.Empty, key: "Empty");

        Assert.That(collector.Warnings, Is.Empty);
    }

    [Test]
    public void Add_MoreDistinctWarningsThanTheCap_KeepsTheFirstOnesAndCountsTheRest()
    {
        var collector = new ConnectorWarningCollector();
        var total = ConnectorWarningCollector.MaxWarnings + 3;

        for (var i = 0; i < total; i++)
            collector.Add($"Warning {i}");

        // a warning already counted as not kept is not counted twice
        collector.Add($"Warning {total - 1}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(collector.Warnings, Has.Count.EqualTo(ConnectorWarningCollector.MaxWarnings));
            Assert.That(collector.Warnings[0].English, Is.EqualTo("Warning 0"));
            Assert.That(collector.NotKeptCount, Is.EqualTo(3));
        }
    }

    [Test]
    public void Add_KeyedReportAfterTheCapIsReached_StillReplacesAKeptWarning()
    {
        var collector = new ConnectorWarningCollector();
        collector.Add("Throttled 1 time.", key: "Throttled");
        for (var i = 1; i < ConnectorWarningCollector.MaxWarnings; i++)
            collector.Add($"Warning {i}");

        collector.Add("Throttled 9 times.", key: "Throttled");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(collector.Warnings[0].English, Is.EqualTo("Throttled 9 times."));
            Assert.That(collector.NotKeptCount, Is.Zero);
        }
    }

    [Test]
    public void Add_FromParallelCallers_AccountsForEveryWarning()
    {
        var collector = new ConnectorWarningCollector();

        Parallel.For(0, 200, i => collector.Add($"Warning {i}"));

        Assert.That(collector.Warnings.Count + collector.NotKeptCount, Is.EqualTo(200),
            "A Connector may warn from parallel internal work, so nothing may be lost to a race.");
    }

    [Test]
    public void RecordThrottling_ReportsFromSeveralCallers_AddsThemUp()
    {
        // a Connector reports what happened since its last report, and an export may run several Connector instances
        var collector = new ConnectorWarningCollector();

        collector.RecordThrottling(3, TimeSpan.FromSeconds(9));
        collector.RecordThrottling(11, TimeSpan.FromSeconds(33));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(collector.ThrottledCount, Is.EqualTo(14));
            Assert.That(collector.ThrottledWait, Is.EqualTo(TimeSpan.FromSeconds(42)));
        }
    }

    [Test]
    public void IsThrottlingWorthReporting_NoThrottling_IsFalse()
    {
        Assert.That(new ConnectorWarningCollector().IsThrottlingWorthReporting(TimeSpan.FromMinutes(10)), Is.False);
    }

    [Test]
    public void IsThrottlingWorthReporting_WaitsAboveBothThresholds_IsTrue()
    {
        var collector = new ConnectorWarningCollector();
        collector.RecordThrottling(14, TimeSpan.FromSeconds(42));

        Assert.That(collector.IsThrottlingWorthReporting(TimeSpan.FromMinutes(5)), Is.True, "42 s of a 5-minute run is 14%.");
    }

    [Test]
    public void IsThrottlingWorthReporting_SmallShareOfALongRun_IsFalse()
    {
        // a Connected System that throttles a little on every run is working as designed; warning each time would turn
        // every run amber and teach administrators to ignore the status
        var collector = new ConnectorWarningCollector();
        collector.RecordThrottling(10, TimeSpan.FromSeconds(30));

        Assert.That(collector.IsThrottlingWorthReporting(TimeSpan.FromMinutes(10)), Is.False, "30 s of a 10-minute run is 5%.");
    }

    [Test]
    public void IsThrottlingWorthReporting_LargeShareOfAShortRunButOnlySeconds_IsFalse()
    {
        var collector = new ConnectorWarningCollector();
        collector.RecordThrottling(2, TimeSpan.FromSeconds(4));

        Assert.That(collector.IsThrottlingWorthReporting(TimeSpan.FromSeconds(8)), Is.False, "4 s is half the run, but nobody waited long.");
    }

    [Test]
    public void IsThrottlingWorthReporting_ElapsedShorterThanTheWaits_TreatsTheWaitsAsTheRun()
    {
        // a run cannot have taken less time than it spent waiting; a clock that says otherwise is measuring something else
        var collector = new ConnectorWarningCollector();
        collector.RecordThrottling(1, TimeSpan.FromSeconds(60));

        Assert.That(collector.IsThrottlingWorthReporting(TimeSpan.FromMilliseconds(5)), Is.True);
    }
}
