// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Interfaces;
using JIM.Models.Operations;
using JIM.Utilities;
using Serilog;

namespace JIM.Web.Services;

/// <summary>
/// Reads when JIM's certificates expire shortly after start-up and every <see cref="Interval"/>, and holds the result
/// for the portal's notice, the Operations page and the API (#3259).
/// </summary>
/// <remarks>
/// <para>
/// The certificates watched are the HTTPS certificate JIM serves (the file Kestrel is configured with), the database
/// server's (read through PostgreSQL's TLS negotiation, so it works for an organisation's own server too) and the
/// certificate authority JIM checks the database server against (JIM_DB_SSL_ROOT_CERT). Reading them costs a file
/// read and a connection to the database, so it is done here, once an hour, rather than on each page load.
/// </para>
/// <para>
/// Each time a certificate moves into another stage (60, 30 and 7 days before it expires, expired, unreadable, or
/// renewed) the log says so, with the command that renews it, so that a deployment whose administrators never sign in
/// to the portal still has the warning in its container log.
/// </para>
/// </remarks>
public sealed class CertificateExpiryMonitor : BackgroundService, ICertificateExpiryMonitor
{
    /// <summary>
    /// How often the certificates are read. Stages are days apart, so an hour is ample.
    /// </summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>
    /// The page explaining how to renew the HTTPS certificate.
    /// </summary>
    public static readonly string WebServerDocsUrl = DocsSite.PageUrl("administration/tls-and-reverse-proxy.md#renewing-the-certificate");

    /// <summary>
    /// The page explaining how to renew the bundled database's certificate and its authority.
    /// </summary>
    public static readonly string DatabaseDocsUrl = DocsSite.PageUrl("administration/database-connection-security.md#renewing-the-certificate");

    private readonly Func<CancellationToken, Task<List<CertificateExpiry>>> _check;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile IReadOnlyList<CertificateExpiry> _current = [];
    private DateTime? _checkedAt;

    /// <summary>
    /// Reads the certificates through the application layer: the HTTPS certificate from the file Kestrel is
    /// configured with, the others from the settings JIM connects to its database with.
    /// </summary>
    public CertificateExpiryMonitor(IJimApplicationFactory applicationFactory, IConfiguration configuration)
        : this(async cancellationToken =>
        {
            var sources = CertificateExpirySources.FromEnvironment(configuration["Kestrel:Certificates:Default:Path"]);
            using var jim = applicationFactory.Create();
            return await jim.SystemHealth.GetCertificateExpiryAsync(sources, DateTime.UtcNow, cancellationToken);
        })
    {
    }

    /// <param name="check">Reads the certificates.</param>
    public CertificateExpiryMonitor(Func<CancellationToken, Task<List<CertificateExpiry>>> check)
    {
        _check = check;
    }

    public IReadOnlyList<CertificateExpiry> Current => _current;

    public DateTime? CheckedAt => _checkedAt;

    /// <summary>
    /// Reads the certificates now. When the read fails, what was last read stands and the next check tries again.
    /// </summary>
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            List<CertificateExpiry> current;
            try
            {
                current = await _check(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning(ex, "Could not check when JIM's certificates expire; the next check is in {Interval}", Interval);
                return;
            }

            foreach (var change in StageChanges(_current, current))
                LogStageChange(change);

            _current = current;
            _checkedAt = DateTime.UtcNow;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The certificates whose stage differs from the last reading: on the first reading, every one not
    /// <see cref="CertificateExpiryStatus.Valid"/>; after that, every one that moved, renewals back to Valid included.
    /// </summary>
    public static List<CertificateExpiry> StageChanges(IReadOnlyList<CertificateExpiry> previous, IReadOnlyList<CertificateExpiry> current)
    {
        var before = previous.ToDictionary(c => c.Certificate, c => c.Status);
        return current
            .Where(c => before.TryGetValue(c.Certificate, out var was) ? was != c.Status : c.Status != CertificateExpiryStatus.Valid)
            .ToList();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            await CheckAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private static void LogStageChange(CertificateExpiry certificate)
    {
        var location = LogSanitiser.Sanitise(certificate.Location);
        // i18n: exempt - service log text, written in en-GB like every other log line, not portal text
        var renewal = certificate.RenewalCommand == null
            ? "Renew it the way your organisation renews its certificates."
            : $"Renew it on the JIM server with: {certificate.RenewalCommand}"; // i18n: exempt - service log text
        switch (certificate.Status)
        {
            case CertificateExpiryStatus.Valid:
                Log.Information("JIM's {Certificate} certificate ({Location}) now expires on {NotAfter:yyyy-MM-dd}",
                    certificate.Certificate, location, certificate.NotAfter);
                break;
            case CertificateExpiryStatus.Expired:
                Log.Warning("JIM's {Certificate} certificate ({Location}) expired on {NotAfter:yyyy-MM-dd}. {Renewal}",
                    certificate.Certificate, location, certificate.NotAfter, LogSanitiser.Sanitise(renewal));
                break;
            case CertificateExpiryStatus.Unavailable:
                Log.Warning("Could not read JIM's {Certificate} certificate ({Location}) to check when it expires: {Reason}",
                    certificate.Certificate, location, LogSanitiser.Sanitise(certificate.Reason));
                break;
            default:
                Log.Warning("JIM's {Certificate} certificate ({Location}) expires in {Days} days, on {NotAfter:yyyy-MM-dd}. {Renewal}",
                    certificate.Certificate, location, certificate.DaysRemaining, certificate.NotAfter, LogSanitiser.Sanitise(renewal));
                break;
        }
    }
}
