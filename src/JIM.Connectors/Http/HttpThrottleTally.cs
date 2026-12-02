// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Connectors.Http;

/// <summary>
/// How often a Connected System made an HTTP Connector wait, and for how long in all: each retry it asked for with HTTP
/// 429 or a <c>Retry-After</c>, and each pause because it said its rate-limit allowance was nearly spent. A transient
/// failure retried on JIM's own back-off is not counted, and nor is pacing a Connector applies of its own accord.
/// </summary>
/// <remarks>
/// Kept by the Connector's HTTP client, where the waits happen. After each call the Connector hands JIM what is new
/// through <c>IConnectorProgress.ReportThrottlingAsync</c>, and JIM adds it up for the run and decides whether it is worth
/// a warning (#1468), so the same threshold and wording apply to every Connector. Safe to use from parallel requests.
/// </remarks>
public sealed class HttpThrottleTally
{
    private readonly object _sync = new();
    private int _count;
    private TimeSpan _totalWait;
    private int _reportedCount;
    private TimeSpan _reportedWait;

    /// <summary>How many times the Connected System has made the client wait.</summary>
    public int Count
    {
        get
        {
            lock (_sync)
                return _count;
        }
    }

    /// <summary>How long the client has waited on the Connected System in all.</summary>
    public TimeSpan TotalWait
    {
        get
        {
            lock (_sync)
                return _totalWait;
        }
    }

    /// <summary>Records one wait the Connected System asked for.</summary>
    public void Record(TimeSpan wait)
    {
        lock (_sync)
        {
            _count++;
            _totalWait += wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }
    }

    /// <summary>The waits recorded since the last call, which this call marks as reported.</summary>
    public (int Times, TimeSpan Waited) TakeUnreported()
    {
        lock (_sync)
        {
            var unreported = (_count - _reportedCount, _totalWait - _reportedWait);
            _reportedCount = _count;
            _reportedWait = _totalWait;
            return unreported;
        }
    }
}
