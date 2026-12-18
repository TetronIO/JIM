// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;

namespace JIM.Web.Models.Api;

/// <summary>
/// Detailed API representation of a TrustedCertificate (excludes raw certificate bytes for security).
/// </summary>
public class TrustedCertificateDetailDto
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
    public string SerialNumber { get; set; } = null!;
    public DateTime ValidFrom { get; set; }
    public DateTime ValidTo { get; set; }
    public CertificateSourceType SourceType { get; set; }
    public string? FilePath { get; set; }
    public bool IsEnabled { get; set; }
    public DateTime CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? Notes { get; set; }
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

    /// <summary>
    /// Creates a detailed DTO from a TrustedCertificate entity.
    /// Note: CertificateData is intentionally excluded for security.
    /// </summary>
    public static TrustedCertificateDetailDto FromEntity(TrustedCertificate entity)
    {
        return new TrustedCertificateDetailDto
        {
            Id = entity.Id,
            Name = entity.Name,
            Thumbprint = entity.Thumbprint,
            FingerprintSha256 = entity.FingerprintSha256,
            Subject = entity.Subject,
            Issuer = entity.Issuer,
            SerialNumber = entity.SerialNumber,
            ValidFrom = entity.ValidFrom,
            ValidTo = entity.ValidTo,
            SourceType = entity.SourceType,
            FilePath = entity.FilePath,
            IsEnabled = entity.IsEnabled,
            CreatedAt = entity.Created,
            CreatedBy = entity.CreatedByName,
            Notes = entity.Notes,
            IsExpired = entity.IsExpired,
            IsExpiringSoon = entity.IsExpiringSoon,
            DaysUntilExpiry = entity.DaysUntilExpiry,
            TrustedFor = entity.TrustedFor
        };
    }
}
