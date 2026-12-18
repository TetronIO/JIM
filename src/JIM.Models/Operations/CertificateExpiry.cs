// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Operations;

/// <summary>
/// When one certificate JIM depends on expires, and how to renew it. A read model: built from the certificate itself on
/// request, never stored.
/// </summary>
public class CertificateExpiry
{
    /// <summary>
    /// Which certificate this is.
    /// </summary>
    public JimCertificate Certificate { get; set; }

    /// <summary>
    /// How close it is to expiring.
    /// </summary>
    public CertificateExpiryStatus Status { get; set; }

    /// <summary>
    /// Where JIM read it: a file path, or the database server's host and port.
    /// </summary>
    public string Location { get; set; } = null!;

    /// <summary>
    /// The certificate's subject, or null when it could not be read.
    /// </summary>
    public string? Subject { get; set; }

    /// <summary>
    /// The certificate's issuer, or null when it could not be read.
    /// </summary>
    public string? Issuer { get; set; }

    /// <summary>
    /// When the certificate expires (UTC), or null when it could not be read.
    /// </summary>
    public DateTime? NotAfter { get; set; }

    /// <summary>
    /// Whole days until it expires, negative once it has; null when it could not be read.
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
    /// The command that renews or replaces the certificate on the JIM server, or null when the certificate is not one the
    /// installer looks after (an organisation's own database server).
    /// </summary>
    public string? RenewalCommand { get; set; }

    /// <summary>
    /// Whether <see cref="RenewalCommand"/> assumes JIM is installed in the default folder, because the installation does
    /// not record where it is (JIM_SETUP_COMMAND is not set).
    /// </summary>
    public bool RenewalCommandAssumesDefaultLocation { get; set; }

    /// <summary>
    /// Why the certificate could not be read, when <see cref="Status"/> is <see cref="CertificateExpiryStatus.Unavailable"/>;
    /// otherwise null.
    /// </summary>
    public string? Reason { get; set; }
}
