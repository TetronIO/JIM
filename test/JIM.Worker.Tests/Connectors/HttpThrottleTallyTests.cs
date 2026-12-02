// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Connectors.Http;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// The count an HTTP Connector keeps of the waits a Connected System asked for (#1468). The Connector hands JIM what is
/// new after each call, and JIM adds it up and decides whether it is worth a warning, so the tally only has to count.
/// </summary>
[TestFixture]
public class HttpThrottleTallyTests
{
    [Test]
    public void TakeUnreported_AfterWaits_ReturnsThemAndStartsAgain()
    {
        var tally = new HttpThrottleTally();
        tally.Record(TimeSpan.FromSeconds(17));
        tally.Record(TimeSpan.FromSeconds(5));

        var first = tally.TakeUnreported();
        tally.Record(TimeSpan.FromSeconds(3));
        var second = tally.TakeUnreported();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo((2, TimeSpan.FromSeconds(22))));
            Assert.That(second, Is.EqualTo((1, TimeSpan.FromSeconds(3))), "only what is new since the last report");
            Assert.That(tally.Count, Is.EqualTo(3), "the run's own total is kept");
            Assert.That(tally.TotalWait, Is.EqualTo(TimeSpan.FromSeconds(25)));
        }
    }

    [Test]
    public void TakeUnreported_NothingSinceTheLastReport_ReturnsNothing()
    {
        var tally = new HttpThrottleTally();
        tally.Record(TimeSpan.FromSeconds(1));
        tally.TakeUnreported();

        Assert.That(tally.TakeUnreported(), Is.EqualTo((0, TimeSpan.Zero)));
    }

    [Test]
    public void RecordAndTake_FromParallelCallers_LoseNothing()
    {
        var tally = new HttpThrottleTally();
        var taken = new System.Collections.Concurrent.ConcurrentBag<(int Times, TimeSpan Waited)>();

        Parallel.For(0, 200, i =>
        {
            tally.Record(TimeSpan.FromSeconds(1));
            if (i % 10 == 0)
                taken.Add(tally.TakeUnreported());
        });
        taken.Add(tally.TakeUnreported());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(taken.Sum(t => t.Times), Is.EqualTo(200), "parallel batches report through one tally; every wait is reported once");
            Assert.That(taken.Aggregate(TimeSpan.Zero, (sum, t) => sum + t.Waited), Is.EqualTo(TimeSpan.FromSeconds(200)));
        }
    }
}
