// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Operations;

namespace JIM.Web.Models.Api;

/// <summary>
/// The health of JIM's background services at one moment, as <c>GET /api/v1/system/health</c> returns it. Built
/// from the same <see cref="ServiceHealthReport"/> the Operations page reads, so the portal, the REST API and
/// PowerShell always agree about whether a service is alive.
/// </summary>
public class ServiceHealthResponse
{
    /// <summary>
    /// The worst status among the services (Healthy, Degraded or Unhealthy), and at least Degraded when
    /// <c>webFipsModeMismatch</c> is true. A monitoring script that alerts on anything other than Healthy needs to read
    /// nothing else.
    /// </summary>
    public ServiceHealthStatus Overall { get; set; }

    /// <summary>
    /// The version of the web tier that answered, for comparison with each service's own version; a mismatch
    /// means a partial upgrade.
    /// </summary>
    public string WebVersion { get; set; } = string.Empty;

    /// <summary>
    /// Whether the web tier that answered runs in FIPS mode: every cryptographic operation through the validated OpenSSL
    /// FIPS Provider, approved mode only.
    /// </summary>
    public bool WebFipsMode { get; set; }

    /// <summary>
    /// The FIPS provider version the web tier runs when <c>webFipsMode</c> is true; null otherwise.
    /// </summary>
    public string? WebFipsProviderVersion { get; set; }

    /// <summary>
    /// True when the web tier that answered is not in FIPS mode while a running service is. FIPS mode on in any part of
    /// JIM means every part should be in it; a service out of step is reported on its own entry, with the condition
    /// FipsModeMismatch.
    /// </summary>
    public bool WebFipsModeMismatch { get; set; }

    /// <summary>
    /// When (UTC) the verdicts were derived. Every "last seen n seconds ago" reason is relative to this moment.
    /// </summary>
    public DateTime GeneratedAt { get; set; }

    /// <summary>
    /// One entry per service the deployment runs, in the order WorkerSync, WorkerDelivery, WorkerExchange, Scheduler.
    /// A service that has never reported is present as Unhealthy (NeverStarted) rather than missing.
    /// </summary>
    public List<ServiceHealthEntryResponse> Services { get; set; } = [];

    /// <summary>
    /// When the certificates JIM depends on expire: the HTTPS certificate JIM serves, the database server's, and the
    /// certificate authority JIM checks the database server against, each where JIM is configured with it. They do not
    /// affect <c>overall</c>. Empty until JIM has first read them, shortly after it starts.
    /// </summary>
    public List<CertificateExpiryResponse> Certificates { get; set; } = [];

    /// <summary>
    /// When (UTC) JIM last read its certificates, which it does every hour; null before it first has.
    /// </summary>
    public DateTime? CertificatesCheckedAt { get; set; }

    /// <summary>
    /// Projects the application's report for the API.
    /// </summary>
    public static ServiceHealthResponse FromReport(ServiceHealthReport report) => FromReport(report, [], null);

    /// <summary>
    /// Projects the application's report, and the latest reading of JIM's certificates, for the API.
    /// </summary>
    public static ServiceHealthResponse FromReport(ServiceHealthReport report, IEnumerable<CertificateExpiry> certificates, DateTime? certificatesCheckedAt)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(certificates);

        return new ServiceHealthResponse
        {
            Overall = report.Overall,
            WebVersion = report.WebVersion,
            WebFipsMode = report.WebFipsMode,
            WebFipsProviderVersion = report.WebFipsProviderVersion,
            WebFipsModeMismatch = report.WebFipsModeMismatch,
            GeneratedAt = report.GeneratedAt,
            Services = report.Services.Select(ServiceHealthEntryResponse.FromHealth).ToList(),
            Certificates = certificates.Select(CertificateExpiryResponse.FromExpiry).ToList(),
            CertificatesCheckedAt = certificatesCheckedAt
        };
    }
}

/// <summary>
/// The health of one background service, as derived from the newest heartbeat it wrote.
/// </summary>
public class ServiceHealthEntryResponse
{
    /// <summary>
    /// Which service this is. WorkerSync is the Worker's synchronisation loop, WorkerDelivery its password delivery
    /// loop, WorkerExchange its Exchange delivery loop, and Scheduler the Scheduler.
    /// </summary>
    public JimService Service { get; set; }

    /// <summary>
    /// The verdict: Healthy (heartbeating within its interval), Degraded (alive, but its heartbeat is overdue, its
    /// current work has stalled, its memory is low, or it is out of step with the rest of JIM on FIPS mode) or Unhealthy (no heartbeat long enough to presume it down, or
    /// never started).
    /// </summary>
    public ServiceHealthStatus Status { get; set; }

    /// <summary>
    /// Why the service has that status: Heartbeating, HeartbeatOverdue, Stalled, MemoryLow (85% or more of the
    /// memory it can draw on is in use), FipsModeMismatch (not in FIPS mode while another part of JIM is), NoHeartbeat
    /// or NeverStarted. Each condition belongs to exactly one status.
    /// </summary>
    public ServiceHealthCondition Condition { get; set; }

    /// <summary>
    /// The condition in plain words with the figures that matter, for example "No heartbeat for 4 minutes".
    /// </summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    /// The reporting instance (host name plus a per-process id), or null when the service has never reported.
    /// </summary>
    public string? InstanceId { get; set; }

    /// <summary>
    /// The host the reporting instance runs on, or null when the service has never reported.
    /// </summary>
    public string? HostName { get; set; }

    /// <summary>
    /// The JIM version the reporting instance runs, or null when the service has never reported.
    /// </summary>
    public string? Version { get; set; }

    /// <summary>
    /// When (UTC) the reporting instance started, or null when the service has never reported.
    /// </summary>
    public DateTime? StartedAt { get; set; }

    /// <summary>
    /// When (UTC) the service last reported, or null when it never has.
    /// </summary>
    public DateTime? LastSeenAt { get; set; }

    /// <summary>
    /// What the service said it was doing when it last reported, or null when idle or never seen.
    /// </summary>
    public string? CurrentWork { get; set; }

    /// <summary>
    /// When (UTC) the current work began, or null when idle or never seen.
    /// </summary>
    public DateTime? CurrentWorkStartedAt { get; set; }

    /// <summary>
    /// When (UTC) the current work last moved forward, or null when idle, never seen, or when the service cannot
    /// tell progress apart from liveness.
    /// </summary>
    public DateTime? LastProgressAt { get; set; }

    /// <summary>
    /// Free text the service left beside its state (queue counts, why it is waiting), or null.
    /// </summary>
    public string? Detail { get; set; }

    /// <summary>
    /// The memory the service's process held at its last heartbeat, in bytes, or null when it did not report it.
    /// </summary>
    public long? ProcessMemoryBytes { get; set; }

    /// <summary>
    /// The memory the service's process can draw on in all, in bytes: its container's memory limit when one is set,
    /// otherwise the host's memory. Null when not reported.
    /// </summary>
    public long? MemoryTotalBytes { get; set; }

    /// <summary>
    /// How much of the total memory was still available at the last heartbeat, in bytes, counting file cache the
    /// system can reclaim. Null when not reported.
    /// </summary>
    public long? MemoryAvailableBytes { get; set; }

    /// <summary>
    /// Whether the service runs in FIPS mode, as it last reported: every cryptographic operation through the validated
    /// OpenSSL FIPS Provider, approved mode only. Null when the service has never reported.
    /// </summary>
    public bool? FipsMode { get; set; }

    /// <summary>
    /// The FIPS provider version the service runs when <c>fipsMode</c> is true; null otherwise.
    /// </summary>
    public string? FipsProviderVersion { get; set; }

    /// <summary>
    /// Projects one service's verdict for the API.
    /// </summary>
    public static ServiceHealthEntryResponse FromHealth(ServiceHealth health)
    {
        ArgumentNullException.ThrowIfNull(health);

        return new ServiceHealthEntryResponse
        {
            Service = health.Service,
            Status = health.Status,
            Condition = health.Condition,
            Reason = health.Reason,
            InstanceId = health.InstanceId,
            HostName = health.HostName,
            Version = health.Version,
            StartedAt = health.StartedAt,
            LastSeenAt = health.LastSeenAt,
            CurrentWork = health.CurrentWork,
            CurrentWorkStartedAt = health.CurrentWorkStartedAt,
            LastProgressAt = health.LastProgressAt,
            Detail = health.Detail,
            ProcessMemoryBytes = health.ProcessMemoryBytes,
            MemoryTotalBytes = health.MemoryTotalBytes,
            MemoryAvailableBytes = health.MemoryAvailableBytes,
            FipsMode = health.FipsMode,
            FipsProviderVersion = health.FipsProviderVersion
        };
    }
}
