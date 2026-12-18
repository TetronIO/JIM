// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Models.Operations;
using JIM.Web.Localisation;
using JIM.Web.Resources;
using MudBlazor;

namespace JIM.Web.Models;

/// <summary>
/// How the certificates JIM depends on read on screen (#3259): the notices administrators see above every page from
/// 60 days before one expires, and the rows of the Certificates panel on the Operations page.
/// <para>
/// A dismissed notice stays hidden only while the certificate stays at the stage it was dismissed at: the key names the
/// certificate's thumbprint and its stage, so the notice comes back at 30 days, again at 7, and for a renewed certificate
/// that reaches a stage again later. An expired certificate's notice cannot be dismissed, because JIM is already failing.
/// </para>
/// </summary>
public static class CertificateExpiryDisplay
{
    /// <summary>
    /// The notices to show, most urgent first, leaving out any the administrator has dismissed at its current stage.
    /// </summary>
    public static List<CertificateExpiryNotice> Notices(IEnumerable<CertificateExpiry> certificates, IReadOnlySet<string> dismissed)
    {
        ArgumentNullException.ThrowIfNull(certificates);
        ArgumentNullException.ThrowIfNull(dismissed);

        return certificates
            .Where(c => IsDue(c.Status))
            .Where(c => c.Status == CertificateExpiryStatus.Expired || !dismissed.Contains(DismissKey(c)))
            .OrderByDescending(c => c.Status)
            .ThenBy(c => c.DaysRemaining ?? int.MaxValue)
            .Select(c => new CertificateExpiryNotice(
                c,
                SeverityOf(c.Status),
                Dismissible: c.Status != CertificateExpiryStatus.Expired,
                Headline(c),
                Instruction(c),
                c.RenewalCommand,
                c.RenewalCommandAssumesDefaultLocation))
            .ToList();
    }

    /// <summary>
    /// What the browser stores when the administrator dismisses a certificate's notice: the certificate, which copy of it,
    /// and the stage it had reached.
    /// </summary>
    public static string DismissKey(CertificateExpiry certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return $"{certificate.Certificate}|{certificate.FingerprintSha256 ?? certificate.Location}|{certificate.Status}";
    }

    /// <summary>
    /// The dismissed keys still worth keeping: those that match a certificate as it stands. Anything else names a stage
    /// the certificate has left, or a certificate that has been replaced, and would only grow the stored list.
    /// </summary>
    public static List<string> KeepDismissed(IEnumerable<string> dismissed, IEnumerable<CertificateExpiry> certificates)
    {
        ArgumentNullException.ThrowIfNull(dismissed);
        ArgumentNullException.ThrowIfNull(certificates);

        var current = certificates.Select(DismissKey).ToHashSet(StringComparer.Ordinal);
        return dismissed.Where(current.Contains).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Whether JIM has read its certificates and found no database certificate, which means its connection to the
    /// database is not encrypted.
    /// </summary>
    public static bool DatabaseNotUsingTls(IEnumerable<CertificateExpiry> certificates, DateTime? checkedAt)
    {
        ArgumentNullException.ThrowIfNull(certificates);
        return checkedAt.HasValue && certificates.All(c => c.Certificate != JimCertificate.DatabaseServer);
    }

    /// <summary>
    /// The certificate's name in the Certificates panel.
    /// </summary>
    public static string Name(JimCertificate certificate) => certificate switch
    {
        JimCertificate.WebServer => HealthText.CertExpiryNameWebServer,
        JimCertificate.DatabaseServer => HealthText.CertExpiryNameDatabaseServer,
        JimCertificate.DatabaseCertificateAuthority => HealthText.CertExpiryNameDatabaseAuthority,
        _ => certificate.ToString()
    };

    /// <summary>
    /// The status word in the Certificates panel.
    /// </summary>
    public static string StatusText(CertificateExpiryStatus status) => status switch
    {
        CertificateExpiryStatus.Valid => HealthText.CertExpiryStatusValid,
        CertificateExpiryStatus.Within60Days => HealthText.CertExpiryStatusWithin60Days,
        CertificateExpiryStatus.Within30Days => HealthText.CertExpiryStatusWithin30Days,
        CertificateExpiryStatus.Within7Days => HealthText.CertExpiryStatusWithin7Days,
        CertificateExpiryStatus.Expired => HealthText.CertExpiryStatusExpired,
        CertificateExpiryStatus.Unavailable => HealthText.CertExpiryStatusUnavailable,
        _ => status.ToString()
    };

    /// <summary>
    /// The colour of the status chip in the Certificates panel.
    /// </summary>
    public static Color StatusColour(CertificateExpiryStatus status) => status switch
    {
        CertificateExpiryStatus.Valid => Color.Success,
        CertificateExpiryStatus.Within60Days => Color.Info,
        CertificateExpiryStatus.Within30Days => Color.Warning,
        CertificateExpiryStatus.Within7Days or CertificateExpiryStatus.Expired => Color.Error,
        _ => Color.Default
    };

    /// <summary>
    /// Who issued the certificate, for the Certificates panel.
    /// </summary>
    public static string IssuedBy(CertificateExpiry certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return certificate.IssuedByInstaller ? HealthText.CertExpiryIssuedByInstaller : HealthText.CertExpiryIssuedByOrganisation;
    }

    /// <summary>
    /// The expiry date, in the viewer's language, or null when the certificate could not be read.
    /// </summary>
    public static string? ExpiryDate(CertificateExpiry certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return certificate.NotAfter?.ToString("D", CultureInfo.CurrentCulture);
    }

    /// <summary>
    /// How far away the expiry is ("in 20 days", "today", "2 days ago"), or null when the certificate could not be read.
    /// </summary>
    public static string? Distance(CertificateExpiry certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);

        if (certificate.DaysRemaining is not { } days)
            return null;

        if (certificate.Status == CertificateExpiryStatus.Expired)
        {
            var ago = Math.Max(-days, 0);
            return ago == 0
                ? HealthText.CertExpiryToday
                : string.Format(CultureInfo.CurrentCulture, PluralRules.Choose(ago, HealthText.CertExpiryDaysAgoOne, HealthText.CertExpiryDaysAgoOther), ago);
        }

        return days == 0
            ? HealthText.CertExpiryToday
            : string.Format(CultureInfo.CurrentCulture, PluralRules.Choose(days, HealthText.CertExpiryInDaysOne, HealthText.CertExpiryInDaysOther), days);
    }

    /// <summary>
    /// The page that explains renewing this kind of certificate.
    /// </summary>
    public static string DocsUrl(JimCertificate certificate) => certificate == JimCertificate.WebServer
        ? Services.CertificateExpiryMonitor.WebServerDocsUrl
        : Services.CertificateExpiryMonitor.DatabaseDocsUrl;

    private static bool IsDue(CertificateExpiryStatus status) => status is CertificateExpiryStatus.Within60Days
        or CertificateExpiryStatus.Within30Days or CertificateExpiryStatus.Within7Days or CertificateExpiryStatus.Expired;

    private static Severity SeverityOf(CertificateExpiryStatus status) => status switch
    {
        CertificateExpiryStatus.Within60Days => Severity.Info,
        CertificateExpiryStatus.Within30Days => Severity.Warning,
        _ => Severity.Error
    };

    private static string Headline(CertificateExpiry certificate)
    {
        var (one, other, today, expired) = certificate.Certificate switch
        {
            JimCertificate.WebServer => (HealthText.CertExpiryWebServerExpiresOne, HealthText.CertExpiryWebServerExpiresOther,
                HealthText.CertExpiryWebServerExpiresToday, HealthText.CertExpiryWebServerExpired),
            JimCertificate.DatabaseServer => (HealthText.CertExpiryDatabaseServerExpiresOne, HealthText.CertExpiryDatabaseServerExpiresOther,
                HealthText.CertExpiryDatabaseServerExpiresToday, HealthText.CertExpiryDatabaseServerExpired),
            _ => (HealthText.CertExpiryDatabaseAuthorityExpiresOne, HealthText.CertExpiryDatabaseAuthorityExpiresOther,
                HealthText.CertExpiryDatabaseAuthorityExpiresToday, HealthText.CertExpiryDatabaseAuthorityExpired)
        };

        var date = ExpiryDate(certificate) ?? string.Empty;
        var days = certificate.DaysRemaining ?? 0;

        if (certificate.Status == CertificateExpiryStatus.Expired)
            return string.Format(CultureInfo.CurrentCulture, expired, date);

        return days <= 0
            ? string.Format(CultureInfo.CurrentCulture, today, date)
            : string.Format(CultureInfo.CurrentCulture, PluralRules.Choose(days, one, other), days, date);
    }

    private static string Instruction(CertificateExpiry certificate) => (certificate.Certificate, certificate.IssuedByInstaller) switch
    {
        (JimCertificate.WebServer, true) => HealthText.CertExpiryRenewWebServer,
        (JimCertificate.WebServer, false) => HealthText.CertExpiryInstallOrganisation,
        (_, true) => HealthText.CertExpiryRenewDatabase,
        _ => HealthText.CertExpiryRenewOrganisationDatabase
    };
}
