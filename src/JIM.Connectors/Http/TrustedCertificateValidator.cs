// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using JIM.Models.Core;
using JIM.Utilities;
using Serilog;

namespace JIM.Connectors.Http;

/// <summary>
/// Decides whether to trust a connected service's TLS certificate: the platform's own validation first,
/// then JIM's trusted certificate store, which lets a deployment trust an internal CA without
/// installing it on the host.
/// <para>
/// Extracted from the HTTP handler so the trust rules are unit-testable without a TLS handshake.
/// </para>
/// <para>
/// Deliberately stricter than <c>LdapConnector.ValidateServerCertificate</c>. JIM's store answers one
/// question, "do we trust the issuer", so it waives an unknown certificate authority and nothing else:
/// an expired certificate is not a trust-configuration gap, and a hostname mismatch is an interception
/// signal rather than a missing trust anchor. The LDAP implementation inspects chain elements without
/// checking whether the chain otherwise built, and so would accept both.
/// </para>
/// </summary>
public class TrustedCertificateValidator
{
    private readonly IReadOnlyList<X509Certificate2> _trustedCertificates;
    private readonly ILogger _logger;

    /// <param name="trustedCertificates">Enabled certificates from the JIM store; may be empty.</param>
    public TrustedCertificateValidator(IReadOnlyList<X509Certificate2> trustedCertificates, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(trustedCertificates);
        ArgumentNullException.ThrowIfNull(logger);

        _trustedCertificates = trustedCertificates;
        _logger = logger;
    }

    /// <summary>
    /// Validates the endpoint's certificate.
    /// </summary>
    /// <remarks>
    /// The decision is <see cref="CertificateStoreTrust.Evaluate"/>'s, the same one sign-in and the certificate
    /// diagnosis make, so a connection and the diagnosis shown when it fails cannot disagree. This validator used to
    /// build its own chain from the leaf and JIM's certificates alone, without the intermediates the server sent, so a
    /// server trusted through its root CA was refused while the diagnosis reported it trusted (#3286).
    /// </remarks>
    /// <param name="certificate">The certificate the endpoint presented.</param>
    /// <param name="chain">The chain the callback received; the certificates the server sent are in its extra store.</param>
    /// <param name="sslPolicyErrors">The platform's verdict.</param>
    /// <returns>True to accept the certificate.</returns>
    public bool Validate(X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors sslPolicyErrors)
    {
        var decision = CertificateStoreTrust.Evaluate(certificate, chain, sslPolicyErrors, _trustedCertificates);

        switch (decision.Outcome)
        {
            case CertificateStoreTrustOutcome.TrustedByOperatingSystem:
                return true;

            case CertificateStoreTrustOutcome.TrustedByJimCertificateStore:
                _logger.Debug("The connected service's TLS certificate was validated via JIM's trusted certificate store.");
                return true;

            case CertificateStoreTrustOutcome.NoCertificate:
                _logger.Warning("The connected service presented no TLS certificate.");
                return false;

            case CertificateStoreTrustOutcome.NameMismatch:
                // A hostname mismatch is an interception signal, not a missing trust anchor, so nothing in the store
                // waives it.
                _logger.Warning(
                    "The connected service's TLS certificate failed validation with {SslPolicyErrors}, which JIM's trusted certificates cannot waive. Thumbprint: {Thumbprint}",
                    sslPolicyErrors, certificate?.Thumbprint);
                return false;

            default:
                if (_trustedCertificates.Count == 0)
                {
                    _logger.Warning(
                        "The connected service's TLS certificate is not trusted by the system CA store, and no trusted certificates are configured in JIM. Thumbprint: {Thumbprint}",
                        certificate?.Thumbprint);
                }
                else
                {
                    _logger.Warning(
                        "The connected service's TLS certificate is not trusted by the system CA store, and its chain is invalid or reaches no certificate trusted by JIM. Thumbprint: {Thumbprint}",
                        certificate?.Thumbprint);
                }

                return false;
        }
    }
}
