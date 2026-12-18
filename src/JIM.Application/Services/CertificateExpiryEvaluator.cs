// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using JIM.Models.Operations;

namespace JIM.Application.Services;

/// <summary>
/// Decides how close a certificate JIM depends on is to expiring, whether JIM's installer made it, and the command that
/// renews it. Pure: the same certificate and moment always give the same answer.
/// </summary>
public static class CertificateExpiryEvaluator
{
    /// <summary>
    /// The command that runs the installer when the installation does not record its own (JIM_SETUP_COMMAND): where a
    /// root installation puts it.
    /// </summary>
    public const string DefaultSetupCommand = "sudo /opt/jim/setup.sh";

    /// <summary>
    /// The installer's own certificate authorities carry this organisation, and a common name starting with one of the
    /// prefixes below (deploy/setup.sh: create_certificate_authority and create_database_certificate).
    /// </summary>
    private const string InstallerOrganisation = "JIM";

    private const string InstallerWebAuthorityPrefix = "JIM certificate authority for ";

    private const string InstallerDatabaseAuthorityPrefix = "JIM database certificate authority";

    /// <summary>
    /// The stage a certificate expiring at <paramref name="notAfter"/> has reached at <paramref name="now"/>. Each
    /// boundary belongs to the more urgent stage: exactly 60 days left is <see cref="CertificateExpiryStatus.Within60Days"/>.
    /// </summary>
    public static CertificateExpiryStatus StatusFor(DateTime notAfter, DateTime now)
    {
        var remaining = notAfter - now;
        if (remaining <= TimeSpan.Zero)
            return CertificateExpiryStatus.Expired;
        if (remaining <= TimeSpan.FromDays(7))
            return CertificateExpiryStatus.Within7Days;
        if (remaining <= TimeSpan.FromDays(30))
            return CertificateExpiryStatus.Within30Days;
        if (remaining <= TimeSpan.FromDays(60))
            return CertificateExpiryStatus.Within60Days;
        return CertificateExpiryStatus.Valid;
    }

    /// <summary>
    /// Whole days until <paramref name="notAfter"/>, counted towards zero: 59.9 days is 59, and a day and a half past
    /// expiry is -1.
    /// </summary>
    public static int DaysRemaining(DateTime notAfter, DateTime now) => (int)Math.Truncate((notAfter - now).TotalDays);

    /// <summary>
    /// Describes a certificate JIM has read.
    /// </summary>
    /// <param name="certificate">Which certificate it is.</param>
    /// <param name="value">The certificate.</param>
    /// <param name="location">Where it was read: a file path, or the database server's host and port.</param>
    /// <param name="now">The moment of asking (UTC).</param>
    /// <param name="setupCommand">JIM_SETUP_COMMAND, the installation's own command for running the installer, or null.</param>
    public static CertificateExpiry Evaluate(JimCertificate certificate, X509Certificate2 value, string location, DateTime now, string? setupCommand)
    {
        var notAfter = value.NotAfter.ToUniversalTime();
        var issuedByInstaller = IsIssuedByInstaller(certificate, value);
        var recorded = string.IsNullOrWhiteSpace(setupCommand) ? null : setupCommand.Trim();
        var option = RenewalOption(certificate, issuedByInstaller);

        return new CertificateExpiry
        {
            Certificate = certificate,
            Status = StatusFor(notAfter, now),
            Location = location,
            Subject = value.Subject,
            Issuer = value.Issuer,
            NotAfter = notAfter,
            DaysRemaining = DaysRemaining(notAfter, now),
            FingerprintSha256 = value.GetCertHashString(HashAlgorithmName.SHA256),
            IssuedByInstaller = issuedByInstaller,
            RenewalCommand = option == null ? null : $"{recorded ?? DefaultSetupCommand} {option}",
            RenewalCommandAssumesDefaultLocation = option != null && recorded == null
        };
    }

    /// <summary>
    /// Describes a certificate JIM could not read.
    /// </summary>
    public static CertificateExpiry Unavailable(JimCertificate certificate, string location, string reason) => new()
    {
        Certificate = certificate,
        Status = CertificateExpiryStatus.Unavailable,
        Location = location,
        Reason = reason
    };

    /// <summary>
    /// The installer option that renews or replaces the certificate, or null for a certificate the installer does not
    /// look after. JIM's HTTPS certificate can always be replaced with the installer, whoever issued it; the database's
    /// certificates only when the installer made them for the bundled PostgreSQL.
    /// </summary>
    private static string? RenewalOption(JimCertificate certificate, bool issuedByInstaller) => certificate switch
    {
        JimCertificate.WebServer => issuedByInstaller ? "--renew-certificate" : "--certificate",
        _ => issuedByInstaller ? "--renew-database-certificate" : null
    };

    /// <summary>
    /// Whether the installer made the certificate, judged by the name of the authority that issued it (for a certificate
    /// authority, its own name). An organisation could give its authority the same name on purpose; the cost is only a
    /// renewal command that does not apply.
    /// </summary>
    private static bool IsIssuedByInstaller(JimCertificate certificate, X509Certificate2 value)
    {
        var (name, prefix) = certificate switch
        {
            JimCertificate.WebServer => (value.IssuerName, InstallerWebAuthorityPrefix),
            JimCertificate.DatabaseServer => (value.IssuerName, InstallerDatabaseAuthorityPrefix),
            _ => (value.SubjectName, InstallerDatabaseAuthorityPrefix)
        };

        string? commonName = null;
        string? organisation = null;
        foreach (var part in name.EnumerateRelativeDistinguishedNames())
        {
            switch (part.GetSingleElementType().Value)
            {
                case "2.5.4.3":
                    commonName = part.GetSingleElementValue();
                    break;
                case "2.5.4.10":
                    organisation = part.GetSingleElementValue();
                    break;
            }
        }

        return organisation == InstallerOrganisation
            && commonName != null
            && commonName.StartsWith(prefix, StringComparison.Ordinal);
    }
}
