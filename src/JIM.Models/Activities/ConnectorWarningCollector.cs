// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;

namespace JIM.Models.Activities;

/// <summary>
/// Gathers the warnings a Connector raises during one run, through <c>IConnectorProgress.ReportWarningAsync</c> or a
/// result's warning, so every distinct one reaches the run's Activity rather than only the first (#1468).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A warning with a key is replaced by the next one reported under that key, keeping its place. A Connector keeps
/// its own running total (how often it was throttled, how long it waited) and reports it under one key, so the latest
/// report is the whole story.</item>
/// <item>A warning without a key is kept once: the same English reported again, as a warning repeated on every page
/// would be, says nothing new.</item>
/// <item>At most <see cref="MaxWarnings"/> are kept, so a run that warns about every object cannot write an unbounded
/// field. Beyond that each further distinct warning is counted in <see cref="NotKeptCount"/>.</item>
/// </list>
/// Safe to call from parallel work: a Connector may warn from several batches at once.
/// </remarks>
public sealed class ConnectorWarningCollector
{
    /// <summary>How many distinct warnings one run keeps for its Activity.</summary>
    public const int MaxWarnings = 20;

    /// <summary>The smallest share of a run spent waiting on a throttling Connected System that is reported as a warning.</summary>
    public const double ThrottlingShareThreshold = 0.10;

    /// <summary>The least total wait on a throttling Connected System that is reported as a warning, however short the run.</summary>
    public static readonly TimeSpan ThrottlingWaitThreshold = TimeSpan.FromSeconds(10);

    private readonly object _sync = new();
    private readonly List<ConnectorWarning> _warnings = [];
    private readonly HashSet<string> _notKept = new(StringComparer.Ordinal);
    private readonly long _startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
    private int _throttledCount;
    private TimeSpan _throttledWait;

    /// <summary>The warnings kept, in the order they were first reported.</summary>
    public IReadOnlyList<ConnectorWarning> Warnings
    {
        get
        {
            lock (_sync)
                return _warnings.ToList();
        }
    }

    /// <summary>How many distinct warnings were reported after <see cref="MaxWarnings"/> were already kept.</summary>
    public int NotKeptCount
    {
        get
        {
            lock (_sync)
                return _notKept.Count;
        }
    }

    /// <summary>How long since this collector was made, which is when the run it serves began.</summary>
    public TimeSpan Elapsed => System.Diagnostics.Stopwatch.GetElapsedTime(_startedAt);

    /// <summary>How many times the Connected System made JIM wait during the run, across every report.</summary>
    public int ThrottledCount
    {
        get
        {
            lock (_sync)
                return _throttledCount;
        }
    }

    /// <summary>How long JIM waited on the Connected System's throttling during the run, across every report.</summary>
    public TimeSpan ThrottledWait
    {
        get
        {
            lock (_sync)
                return _throttledWait;
        }
    }

    /// <summary>
    /// Adds throttling a Connector reported: how many times, and for how long in all, the Connected System made it wait
    /// since its last report. Reports add up, so several Connector instances (a parallel export) are counted together.
    /// </summary>
    public void RecordThrottling(int times, TimeSpan waited)
    {
        if (times <= 0 && waited <= TimeSpan.Zero)
            return;

        lock (_sync)
        {
            _throttledCount += Math.Max(0, times);
            _throttledWait += waited > TimeSpan.Zero ? waited : TimeSpan.Zero;
        }
    }

    /// <summary>
    /// Whether the run's throttling cost enough to tell an administrator: at least <see cref="ThrottlingShareThreshold"/>
    /// of the run and at least <see cref="ThrottlingWaitThreshold"/>. A Connected System that throttles a little on every
    /// run is working as designed, and a warning each time would turn every run amber and teach people to ignore it.
    /// </summary>
    /// <param name="runElapsed">How long the run took. Taken as at least the time spent waiting, since a run cannot be
    /// shorter than its own waits.</param>
    public bool IsThrottlingWorthReporting(TimeSpan runElapsed)
    {
        int count;
        TimeSpan wait;
        lock (_sync)
        {
            count = _throttledCount;
            wait = _throttledWait;
        }

        if (count == 0 || wait < ThrottlingWaitThreshold)
            return false;

        var run = runElapsed > wait ? runElapsed : wait;
        return wait.Ticks >= run.Ticks * ThrottlingShareThreshold;
    }

    /// <summary>Records a warning. Blank English is ignored.</summary>
    /// <param name="english">The warning's British English.</param>
    /// <param name="message">The warning as a message, where it was written as one.</param>
    /// <param name="key">The key a later report of the same warning replaces this one under; null for none.</param>
    public void Add(string english, JimMessage? message = null, string? key = null)
    {
        if (string.IsNullOrWhiteSpace(english))
            return;

        var warning = new ConnectorWarning(string.IsNullOrWhiteSpace(key) ? null : key, english, message);
        lock (_sync)
        {
            var existing = warning.Key != null
                ? _warnings.FindIndex(w => w.Key == warning.Key)
                : _warnings.FindIndex(w => w.Key == null && w.English == english);

            if (existing >= 0)
            {
                // the latest report under a key supersedes the earlier one; an identical unkeyed repeat changes nothing
                if (warning.Key != null)
                    _warnings[existing] = warning;
                return;
            }

            if (_warnings.Count >= MaxWarnings)
            {
                _notKept.Add(warning.Key != null ? "key:" + warning.Key : "text:" + english);
                return;
            }

            _warnings.Add(warning);
        }
    }
}
