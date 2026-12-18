// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using JIM.Models.Core;

namespace JIM.Utilities;

/// <summary>
/// Fingerprints identifying a certificate to an administrator: the SHA-256 fingerprint JIM leads with, and the SHA-1
/// thumbprint older tooling still shows.
/// </summary>
/// <remarks>
/// Either fingerprint selects a certificate; neither is a trust decision, which compares the whole encoded
/// certificate (<see cref="CertificateIdentity"/>). Both are uppercase hexadecimal with no separators, the form
/// <see cref="X509Certificate2.Thumbprint"/> uses.
/// </remarks>
public static class CertificateFingerprint
{
    private const int Sha1Length = 40;
    private const int Sha256Length = 64;

    /// <summary>
    /// The certificate's SHA-256 fingerprint.
    /// </summary>
    public static string Sha256(X509Certificate2 certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.RawDataMemory.Span));

    /// <summary>
    /// The SHA-256 fingerprint of a DER-encoded certificate.
    /// </summary>
    public static string Sha256(ReadOnlySpan<byte> derEncoded) =>
        Convert.ToHexString(SHA256.HashData(derEncoded));

    /// <summary>
    /// A fingerprint as it was pasted (with spaces or colons between the pairs, in either case), reduced to the
    /// uppercase, unseparated form JIM compares.
    /// </summary>
    public static string Normalise(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        return new string(value.Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant();
    }

    /// <summary>
    /// Which kind of fingerprint a value is, recognised by its length once normalised.
    /// </summary>
    public static CertificateFingerprintKind Identify(string? value)
    {
        var normalised = Normalise(value);
        if (!normalised.All(char.IsAsciiHexDigit))
            return CertificateFingerprintKind.Unrecognised;

        return normalised.Length switch
        {
            Sha1Length => CertificateFingerprintKind.Sha1,
            Sha256Length => CertificateFingerprintKind.Sha256,
            _ => CertificateFingerprintKind.Unrecognised
        };
    }

    /// <summary>
    /// Whether a fingerprint an administrator gave, of either kind, identifies the certificate with the thumbprint and
    /// SHA-256 fingerprint given. A SHA-256 fingerprint never matches a certificate whose SHA-256 fingerprint is not
    /// known.
    /// </summary>
    public static bool Matches(string? given, string? sha1Thumbprint, string? sha256Fingerprint)
    {
        var normalised = Normalise(given);
        return Identify(normalised) switch
        {
            CertificateFingerprintKind.Sha1 => string.Equals(normalised, Normalise(sha1Thumbprint), StringComparison.Ordinal),
            CertificateFingerprintKind.Sha256 => string.Equals(normalised, Normalise(sha256Fingerprint), StringComparison.Ordinal),
            _ => false
        };
    }
}
