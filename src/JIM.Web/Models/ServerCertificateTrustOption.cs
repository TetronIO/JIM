// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Connectors;

namespace JIM.Web.Models;

/// <summary>
/// One certificate in a server's chain, and whether an administrator can choose to trust it.
/// </summary>
/// <remarks>
/// JIM accepts a server when any certificate in its chain is in the JIM certificate store, so every certificate in
/// the chain is a working choice (#1914). What differs is how long the decision lasts: the higher the certificate,
/// the more renewals it survives, which is why the options are ordered from the top. The exception is a connection
/// that accepts only a root (Oracle Database over TCPS, #2581), which is offered the root alone, or nothing where JIM
/// could not find it; the rest of its chain is still shown, for reference.
/// </remarks>
public class ServerCertificateTrustOption
{
    public ServerCertificateChainElement Element { get; init; } = null!;

    public ServerCertificateChainRole Role { get; init; }

    /// <summary>
    /// Whether trusting this certificate would make the connection work. False only on a connection that accepts
    /// only a root, for every certificate but the root.
    /// </summary>
    public bool CanBeTrusted { get; init; }

    /// <summary>
    /// The most durable choice, where there is more than one.
    /// </summary>
    public bool IsRecommended { get; init; }

    /// <summary>
    /// For a downloaded certificate, the common name of the certificate whose Authority Information Access extension
    /// named the address, so the administrator can judge where it came from.
    /// </summary>
    public string? AddressGivenBy { get; init; }

    /// <summary>
    /// Certificate authorities between the server's certificate and this one that JIM downloaded rather than the
    /// server sending, and which JIM therefore stores alongside it so connections can link the two.
    /// </summary>
    public List<ServerCertificateChainElement> AlsoStored { get; init; } = [];

    public string Thumbprint => Element.Thumbprint;

    /// <summary>
    /// The SHA-256 fingerprint, or empty where the reading predates fingerprints.
    /// </summary>
    public string FingerprintSha256 => Element.FingerprintSha256;

    /// <summary>
    /// What names this certificate when it is trusted: its SHA-256 fingerprint, or its thumbprint for a reading
    /// recorded before JIM reported fingerprints.
    /// </summary>
    public string Selector => string.IsNullOrEmpty(Element.FingerprintSha256) ? Element.Thumbprint : Element.FingerprintSha256;

    public string CommonName => PresentedServerCertificate.CommonNameOf(Element.Subject);

    /// <summary>
    /// The certificates in the chain an administrator could trust, the most durable first.
    /// </summary>
    public static List<ServerCertificateTrustOption> For(ServerCertificateDiagnostic diagnostic) =>
        Chain(diagnostic).Where(option => option.CanBeTrusted).ToList();

    /// <summary>
    /// Every certificate in the chain, the root first, each saying whether it can be trusted.
    /// </summary>
    public static List<ServerCertificateTrustOption> Chain(ServerCertificateDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        var chain = diagnostic.Chain.Count > 0 ? diagnostic.Chain : ChainRecordedBeforeJimDescribedChains(diagnostic);
        var options = new List<ServerCertificateTrustOption>();

        for (var index = chain.Count - 1; index >= 0; index--)
        {
            var element = chain[index];
            var role = element.IsSelfSigned ? ServerCertificateChainRole.Root
                : index == 0 ? ServerCertificateChainRole.Server
                : ServerCertificateChainRole.Intermediate;
            options.Add(new ServerCertificateTrustOption
            {
                Element = element,
                Role = role,
                CanBeTrusted = !diagnostic.TrustAnchorMustBeRoot || role == ServerCertificateChainRole.Root,
                IsRecommended = chain.Count > 1 && index == chain.Count - 1,
                AddressGivenBy = element.Source == ServerCertificateChainElementSource.Downloaded && index > 0
                    ? PresentedServerCertificate.CommonNameOf(chain[index - 1].Subject)
                    : null,
                AlsoStored = chain.Take(index).Skip(1).Where(below => below.Source == ServerCertificateChainElementSource.Downloaded).ToList()
            });
        }

        return options;
    }

    /// <summary>
    /// Diagnostics recorded on Activities before JIM described chains carry only the server's certificate and, where
    /// the server sent it, the thumbprint of its issuer. The trust action reads the server again in any case.
    /// </summary>
    private static List<ServerCertificateChainElement> ChainRecordedBeforeJimDescribedChains(ServerCertificateDiagnostic diagnostic)
    {
        var chain = new List<ServerCertificateChainElement>
        {
            new()
            {
                Subject = diagnostic.Subject ?? string.Empty,
                Issuer = diagnostic.Issuer ?? string.Empty,
                Thumbprint = diagnostic.Thumbprint ?? string.Empty,
                FingerprintSha256 = diagnostic.FingerprintSha256 ?? string.Empty,
                ValidFrom = diagnostic.ValidFrom ?? default,
                ValidTo = diagnostic.ValidTo ?? default,
                IsSelfSigned = diagnostic.IsSelfSigned
            }
        };

        if (!string.IsNullOrEmpty(diagnostic.IssuerThumbprint) && !diagnostic.IsSelfSigned)
        {
            chain.Add(new ServerCertificateChainElement
            {
                Subject = diagnostic.Issuer ?? string.Empty,
                Thumbprint = diagnostic.IssuerThumbprint,
                FingerprintSha256 = diagnostic.IssuerFingerprintSha256 ?? string.Empty,
                IsCertificateAuthority = true
            });
        }

        return chain;
    }
}
