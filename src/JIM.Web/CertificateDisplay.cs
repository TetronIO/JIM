// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Connectors;
using JIM.Web.Models;
using JIM.Web.Resources;

namespace JIM.Web;

/// <summary>
/// How certificate values are written wherever the portal shows them, so the certificate card, the trust dialog and
/// anything that follows present the same value the same way.
/// </summary>
public static class CertificateDisplay
{
    /// <summary>
    /// Groups a thumbprint into pairs, the way certificate viewers present one, so it can be compared by eye against
    /// the value the server's owner reads out.
    /// </summary>
    public static string FormatThumbprint(string? thumbprint)
    {
        if (string.IsNullOrWhiteSpace(thumbprint))
            return AdminText.CertificateUnknown;

        return string.Join(' ', Enumerable
            .Range(0, thumbprint.Length / 2)
            .Select(i => thumbprint.Substring(i * 2, 2)));
    }

    /// <summary>
    /// A fingerprint or thumbprint as the lines the portal shows it on: pairs grouped as <see cref="FormatThumbprint"/>
    /// groups them, 16 pairs to a line, so a SHA-256 fingerprint always breaks in the same place (two lines of 16) and
    /// can be compared line by line, and a SHA-1 thumbprint stays on one.
    /// </summary>
    public static IReadOnlyList<string> FingerprintLines(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
            return [FormatThumbprint(fingerprint)];

        const int pairsPerLine = 16;
        var pairs = Enumerable.Range(0, fingerprint.Length / 2).Select(i => fingerprint.Substring(i * 2, 2)).ToList();
        const int maximumOnOneLine = 20; // a SHA-1 thumbprint's 20 pairs read better whole than split 16 and 4
        if (pairs.Count <= maximumOnOneLine)
            return [string.Join(' ', pairs)];

        return pairs.Chunk(pairsPerLine).Select(line => string.Join(' ', line)).ToList();
    }

    /// <summary>
    /// Distinguished names read as "CN=dc01.corp.local, O=Corp"; the common name alone is what an administrator
    /// recognises, so lead with it and drop the rest.
    /// </summary>
    public static string FormatDistinguishedName(string? distinguishedName)
    {
        return PresentedServerCertificate.CommonNameOf(distinguishedName);
    }

    /// <summary>
    /// Where JIM found a certificate in a chain, in the few words a chain listing has room for.
    /// </summary>
    public static string FormatSource(ServerCertificateChainElementSource source) => source switch
    {
        ServerCertificateChainElementSource.SentByServer => AdminText.CertificateSourceSentByServer,
        ServerCertificateChainElementSource.Downloaded => AdminText.CertificateSourceDownloaded,
        ServerCertificateChainElementSource.JimCertificateStore => AdminText.CertificateSourceInStore,
        ServerCertificateChainElementSource.OperatingSystem => AdminText.CertificateSourceOperatingSystem,
        _ => CommonText.Unknown
    };

    public static string FormatRole(ServerCertificateChainRole role) => role switch
    {
        ServerCertificateChainRole.Root => AdminText.CertificateRoleRoot,
        ServerCertificateChainRole.Intermediate => AdminText.CertificateRoleIntermediate,
        _ => AdminText.CertificateRoleServer
    };
}
