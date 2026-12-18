// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Utilities;

namespace JIM.Web.Extensions.Api;

/// <summary>
/// Reads which certificate a trust request names: by its SHA-256 fingerprint or by its SHA-1 thumbprint, exactly one
/// of the two.
/// </summary>
/// <remarks>
/// The application layer takes either kind in one string and tells them apart by length, so the controllers only
/// have to make sure exactly one was given and that a value sent as a SHA-256 fingerprint really is one. A value sent
/// as a thumbprint is passed through as it always was: anything that names no presented certificate is refused later
/// as a mismatch, exactly as before the fingerprint field existed.
/// </remarks>
public static class CertificateSelection
{
    /// <summary>
    /// Works out the certificate a request names.
    /// </summary>
    /// <param name="thumbprint">The request's SHA-1 thumbprint, if any.</param>
    /// <param name="fingerprintSha256">The request's SHA-256 fingerprint, if any.</param>
    /// <param name="presenter">What presents the certificate, for the error message: "a server", "the identity provider".</param>
    /// <param name="expected">The value to match against the presented chain.</param>
    /// <param name="error">Why the request names no certificate, when it does not.</param>
    public static bool TryResolve(string? thumbprint, string? fingerprintSha256, string presenter, out string expected, out string? error)
    {
        var hasThumbprint = !string.IsNullOrWhiteSpace(thumbprint);
        var hasFingerprint = !string.IsNullOrWhiteSpace(fingerprintSha256);
        expected = string.Empty;

        if (hasThumbprint && hasFingerprint)
        {
            error = "Give fingerprintSha256 or thumbprint, not both.";
            return false;
        }

        if (!hasThumbprint && !hasFingerprint)
        {
            error = $"Name the certificate to trust with fingerprintSha256 or thumbprint. JIM will not trust whatever {presenter} happens to be presenting.";
            return false;
        }

        if (hasFingerprint && CertificateFingerprint.Identify(fingerprintSha256) != CertificateFingerprintKind.Sha256)
        {
            error = "fingerprintSha256 must be a SHA-256 fingerprint: 64 hexadecimal characters, with or without spaces or colons between the pairs.";
            return false;
        }

        expected = hasFingerprint ? fingerprintSha256! : thumbprint!;
        error = null;
        return true;
    }
}
