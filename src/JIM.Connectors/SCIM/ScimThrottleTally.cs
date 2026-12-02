// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Connectors.SCIM;

/// <summary>
/// How often a service provider made JIM wait during one run, and for how long in all: each retry the provider asked
/// for with HTTP 429 or a <c>Retry-After</c>, and each pause JIM took because the provider said its allowance was nearly
/// spent. A transient server error retried with JIM's own back-off is not throttling and is not counted.
/// </summary>
/// <remarks>
/// <see cref="ScimHttpClient"/> keeps the tally; the Connector reads it after each call and raises one warning for the
/// run when <see cref="IsWorthReporting"/> says so (#1468). Counting where the waits happen and reporting where the
/// Connector already holds its progress reporter keeps the HTTP layer free of JIM's reporting. Safe to record from
/// parallel requests.
/// </remarks>
public sealed class ScimThrottleTally
{
    /// <summary>The smallest share of a run spent waiting on the provider that is reported as a warning.</summary>
    public const double ReportingShareThreshold = 0.10;

    /// <summary>The least total wait that is reported as a warning, however short the run.</summary>
    public static readonly TimeSpan ReportingWaitThreshold = TimeSpan.FromSeconds(10);

    private int _count;
    private long _totalWaitTicks;

    /// <summary>How many times the provider made JIM wait.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>How long JIM waited on the provider in all.</summary>
    public TimeSpan TotalWait => TimeSpan.FromTicks(Interlocked.Read(ref _totalWaitTicks));

    /// <summary>Records one wait the provider asked for.</summary>
    public void Record(TimeSpan wait)
    {
        Interlocked.Increment(ref _count);
        Interlocked.Add(ref _totalWaitTicks, Math.Max(0, wait.Ticks));
    }

    /// <summary>
    /// Whether the throttling cost enough to tell an administrator: at least <see cref="ReportingShareThreshold"/> of
    /// the run and at least <see cref="ReportingWaitThreshold"/>. A provider that throttles a little on every run is
    /// working as designed, and warning each time would turn every run amber and teach people to ignore the status.
    /// </summary>
    /// <param name="runElapsed">How long the run has taken so far. Taken as at least the time spent waiting, since a
    /// run cannot be shorter than its own waits.</param>
    public bool IsWorthReporting(TimeSpan runElapsed)
    {
        var totalWait = TotalWait;
        if (Count == 0 || totalWait < ReportingWaitThreshold)
            return false;

        var run = runElapsed > totalWait ? runElapsed : totalWait;
        return totalWait.Ticks >= run.Ticks * ReportingShareThreshold;
    }
}
