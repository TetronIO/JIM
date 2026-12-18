// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Core.DTOs;

/// <summary>
/// Lightweight representation of a trusted certificate for list views.
/// </summary>
public class TrustedCertificateHeader
{
    public Guid Id { get; set; }
    public string Name { get; set; } = null!;
    public string Thumbprint { get; set; } = null!;

    /// <summary>
    /// The certificate's SHA-256 fingerprint, uppercase hexadecimal with no separators: the fingerprint to compare
    /// against the one a certificate authority publishes. Null where JIM could not read the certificate to work it out
    /// (a certificate registered by file path whose file is missing).
    /// </summary>
    public string? FingerprintSha256 { get; set; }

    public string Subject { get; set; } = null!;
    public string Issuer { get; set; } = null!;
    public DateTime ValidFrom { get; set; }
    public DateTime ValidTo { get; set; }
    public CertificateSourceType SourceType { get; set; }
    public bool IsEnabled { get; set; }
    public bool IsExpired { get; set; }
    public bool IsExpiringSoon { get; set; }
    public int DaysUntilExpiry { get; set; }

    /// <summary>
    /// What the certificate is trusted for: Connectors, sign-in (the identity provider), or both.
    /// </summary>
    public CertificateTrustPurpose TrustedFor { get; set; }

    /// <summary>
    /// Whether the certificate vouches for the identity provider now, as of JIM's last check of it.
    /// </summary>
    public bool UsedBySignIn { get; set; }

    /// <summary>
    /// Whether it is the only certificate that vouches for the identity provider, so disabling it, deleting it, or no
    /// longer trusting it for sign-in would stop everyone signing in.
    /// </summary>
    public bool SignInDependsOnIt { get; set; }

    public static TrustedCertificateHeader FromEntity(TrustedCertificate cert)
    {
        return new TrustedCertificateHeader
        {
            Id = cert.Id,
            Name = cert.Name,
            Thumbprint = cert.Thumbprint,
            FingerprintSha256 = cert.FingerprintSha256,
            Subject = cert.Subject,
            Issuer = cert.Issuer,
            ValidFrom = cert.ValidFrom,
            ValidTo = cert.ValidTo,
            SourceType = cert.SourceType,
            IsEnabled = cert.IsEnabled,
            IsExpired = cert.IsExpired,
            IsExpiringSoon = cert.IsExpiringSoon,
            DaysUntilExpiry = cert.DaysUntilExpiry,
            TrustedFor = cert.TrustedFor
        };
    }
}
