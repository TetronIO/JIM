// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Interfaces;

namespace JIM.Models.Core;

/// <summary>
/// Represents a trusted CA certificate stored in the JIM certificate store.
/// Used by Connectors for validating secure connections (LDAPS, HTTPS, etc.), and by sign-in for trusting the
/// identity provider, according to <see cref="TrustedFor"/>.
/// </summary>
public class TrustedCertificate : IAuditable
{
    /// <summary>
    /// Unique identifier for the certificate record.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// User-friendly name for the certificate (e.g., "Corp Enterprise Root CA").
    /// </summary>
    public string Name { get; set; } = null!;

    /// <summary>
    /// The certificate's SHA-1 thumbprint, uppercase and unseparated, identifying it for display and lookup.
    /// </summary>
    /// <remarks>
    /// An identifier only: SHA-1's collision resistance is broken, so trust decisions compare the whole certificate
    /// instead (<c>CertificateIdentity</c> in JIM.Utilities).
    /// </remarks>
    public string Thumbprint { get; set; } = null!;

    /// <summary>
    /// The certificate's SHA-256 fingerprint, uppercase and unseparated: the fingerprint to compare against the one a
    /// certificate authority publishes. Null where it is not known: a certificate registered by file path whose file
    /// could not be read when JIM worked it out.
    /// </summary>
    /// <remarks>
    /// Recorded when the certificate is added. Certificates added before the fingerprint was recorded have it worked
    /// out at start-up (<c>CertificateServer.RecordMissingFingerprintsAsync</c>). Like <see cref="Thumbprint"/>, an
    /// identifier only.
    /// </remarks>
    public string? FingerprintSha256 { get; set; }

    /// <summary>
    /// Certificate subject (CN, O, OU, etc.).
    /// </summary>
    public string Subject { get; set; } = null!;

    /// <summary>
    /// Certificate issuer distinguished name.
    /// </summary>
    public string Issuer { get; set; } = null!;

    /// <summary>
    /// Certificate serial number.
    /// </summary>
    public string SerialNumber { get; set; } = null!;

    /// <summary>
    /// Certificate validity start date (NotBefore).
    /// </summary>
    public DateTime ValidFrom { get; set; }

    /// <summary>
    /// Certificate expiry date (NotAfter).
    /// </summary>
    public DateTime ValidTo { get; set; }

    /// <summary>
    /// How the certificate was added to the store.
    /// </summary>
    public CertificateSourceType SourceType { get; set; }

    /// <summary>
    /// PEM or DER encoded certificate data.
    /// Only populated when SourceType is Uploaded.
    /// </summary>
    public byte[]? CertificateData { get; set; }

    /// <summary>
    /// Path to the certificate file relative to the connector-files mount.
    /// Only populated when SourceType is FilePath.
    /// </summary>
    public string? FilePath { get; set; }

    /// <summary>
    /// Whether this certificate is currently active and should be used for validation.
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// What this certificate vouches for: Connectors, sign-in (the identity provider), or both. A certificate is only
    /// ever used for the purposes it is trusted for.
    /// </summary>
    public CertificateTrustPurpose TrustedFor { get; set; } = CertificateTrustPurpose.Connectors;

    /// <summary>
    /// When the entity was created (UTC).
    /// </summary>
    public DateTime Created { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The type of security principal that created this entity.
    /// </summary>
    public ActivityInitiatorType CreatedByType { get; set; }

    /// <summary>
    /// The unique identifier of the principal that created this entity.
    /// Null for system-created (seeded) entities.
    /// </summary>
    public Guid? CreatedById { get; set; }

    /// <summary>
    /// The display name of the principal at the time of creation.
    /// Retained even if the principal is later deleted.
    /// </summary>
    public string? CreatedByName { get; set; }

    /// <summary>
    /// When the entity was last modified (UTC). Null if never modified after creation.
    /// </summary>
    public DateTime? LastUpdated { get; set; }

    /// <summary>
    /// The type of security principal that last modified this entity.
    /// </summary>
    public ActivityInitiatorType LastUpdatedByType { get; set; }

    /// <summary>
    /// The unique identifier of the principal that last modified this entity.
    /// </summary>
    public Guid? LastUpdatedById { get; set; }

    /// <summary>
    /// The display name of the principal at the time of the last modification.
    /// </summary>
    public string? LastUpdatedByName { get; set; }

    /// <summary>
    /// Optional notes about the certificate (e.g., purpose, renewal info).
    /// </summary>
    public string? Notes { get; set; }

    /// <summary>
    /// Indicates whether the certificate has expired.
    /// </summary>
    public bool IsExpired => DateTime.UtcNow > ValidTo;

    /// <summary>
    /// Indicates whether the certificate will expire within 30 days.
    /// </summary>
    public bool IsExpiringSoon => !IsExpired && DateTime.UtcNow > ValidTo.AddDays(-30);

    /// <summary>
    /// Number of days until the certificate expires (negative if already expired).
    /// </summary>
    public int DaysUntilExpiry => (int)(ValidTo - DateTime.UtcNow).TotalDays;
}
