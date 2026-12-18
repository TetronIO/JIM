// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Security.Cryptography.X509Certificates;

namespace JIM.Utilities;

/// <summary>
/// Whether two certificates are the same certificate, for a trust decision.
/// </summary>
/// <remarks>
/// A trust decision compares the whole encoded certificate. The thumbprint .NET reports is a SHA-1 hash, and SHA-1's
/// collision resistance is broken: two different certificates with the same thumbprint can be made, so a thumbprint
/// match is not proof that a presented certificate is the one an administrator trusted. Thumbprints remain fine as
/// identifiers for display, lookup and de-duplication.
/// </remarks>
public static class CertificateIdentity
{
    /// <summary>
    /// Whether the two certificates have the same encoded form.
    /// </summary>
    public static bool SameCertificate(X509Certificate2 certificate, X509Certificate2 other) =>
        certificate.RawDataMemory.Span.SequenceEqual(other.RawDataMemory.Span);

    /// <summary>
    /// Whether the certificate's encoded form is the DER encoding given.
    /// </summary>
    public static bool SameCertificate(X509Certificate2 certificate, ReadOnlySpan<byte> derEncoded) =>
        certificate.RawDataMemory.Span.SequenceEqual(derEncoded);

    /// <summary>
    /// Whether the certificate is one of the candidates.
    /// </summary>
    public static bool IsAnyOf(X509Certificate2 certificate, IEnumerable<X509Certificate2> candidates) =>
        candidates.Any(candidate => SameCertificate(certificate, candidate));
}
