// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Operations;

namespace JIM.Web.Models.Api;

/// <summary>
/// When one certificate JIM depends on expires, and the command that renews it.
/// </summary>
public class CertificateExpiryResponse
{
    /// <summary>
    /// Which certificate this is: WebServer (the HTTPS certificate JIM serves), DatabaseServer (the database server's)
    /// or DatabaseCertificateAuthority (the certificate authority JIM checks the database server's certificate against).
    /// </summary>
    public JimCertificate Certificate { get; set; }

    /// <summary>
    /// How close it is to expiring: Valid (more than 60 days left), Within60Days, Within30Days, Within7Days, Expired,
    /// or Unavailable when it could not be read (see <c>reason</c>).
    /// </summary>
    public CertificateExpiryStatus Status { get; set; }

    /// <summary>
    /// Where JIM read it: a file path inside JIM's container, or the database server's host and port.
    /// </summary>
    public string Location { get; set; } = string.Empty;

    /// <summary>
    /// The certificate's subject, or null when it could not be read.
    /// </summary>
    public string? Subject { get; set; }

    /// <summary>
    /// The certificate's issuer, or null when it could not be read.
    /// </summary>
    public string? Issuer { get; set; }

    /// <summary>
    /// When (UTC) the certificate expires, or null when it could not be read.
    /// </summary>
    public DateTime? NotAfter { get; set; }

    /// <summary>
    /// Whole days until the certificate expires, negative once it has; null when it could not be read.
    /// </summary>
    public int? DaysRemaining { get; set; }

    /// <summary>
    /// The certificate's SHA-256 fingerprint, which changes when it is renewed; null when it could not be read.
    /// </summary>
    public string? FingerprintSha256 { get; set; }

    /// <summary>
    /// Whether JIM's installer created the certificate, in which case one installer command renews it.
    /// </summary>
    public bool IssuedByInstaller { get; set; }

    /// <summary>
    /// The command to run on the JIM server to renew the certificate, or to install your organisation's renewed one;
    /// null for your own database server's certificate, which is renewed the way your organisation renews any other.
    /// </summary>
    public string? RenewalCommand { get; set; }

    /// <summary>
    /// Whether <c>renewalCommand</c> assumes JIM is installed in the default folder, /opt/jim, because the installation
    /// does not record where it is (JIM_SETUP_COMMAND is not set).
    /// </summary>
    public bool RenewalCommandAssumesDefaultLocation { get; set; }

    /// <summary>
    /// Why the certificate could not be read, when <c>status</c> is Unavailable; otherwise null.
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>
    /// Projects one certificate's reading for the API.
    /// </summary>
    public static CertificateExpiryResponse FromExpiry(CertificateExpiry expiry)
    {
        ArgumentNullException.ThrowIfNull(expiry);

        return new CertificateExpiryResponse
        {
            Certificate = expiry.Certificate,
            Status = expiry.Status,
            Location = expiry.Location,
            Subject = expiry.Subject,
            Issuer = expiry.Issuer,
            NotAfter = expiry.NotAfter,
            DaysRemaining = expiry.DaysRemaining,
            FingerprintSha256 = expiry.FingerprintSha256,
            IssuedByInstaller = expiry.IssuedByInstaller,
            RenewalCommand = expiry.RenewalCommand,
            RenewalCommandAssumesDefaultLocation = expiry.RenewalCommandAssumesDefaultLocation,
            Reason = expiry.Reason
        };
    }
}
