// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;

using JIM.Models.Localisation;

namespace JIM.Models.Connectors;

/// <summary>
/// The result of trusting the certificate a Connected System's server presents.
/// </summary>
public class ServerCertificateTrustResult
{
    public ServerCertificateTrustOutcome Outcome { get; init; }

    /// <summary>
    /// The certificate as it now sits in the JIM certificate store. Set for
    /// <see cref="ServerCertificateTrustOutcome.Trusted"/> only.
    /// </summary>
    public TrustedCertificate? Certificate { get; init; }

    /// <summary>
    /// The thumbprint the administrator confirmed, and the one the server is presenting now. For
    /// <see cref="ServerCertificateTrustOutcome.ThumbprintMismatch"/> the confirmed fingerprint and both of the
    /// presented ones are set, so the two can be shown side by side rather than the administrator being told only
    /// that something changed. Null where the administrator confirmed a SHA-256 fingerprint instead
    /// (<see cref="ExpectedFingerprintSha256"/>).
    /// </summary>
    public string? ExpectedThumbprint { get; init; }

    public string? PresentedThumbprint { get; init; }

    /// <summary>
    /// The SHA-256 fingerprint the administrator confirmed, where they confirmed one rather than a thumbprint.
    /// </summary>
    public string? ExpectedFingerprintSha256 { get; init; }

    /// <summary>
    /// The SHA-256 fingerprint of the certificate the server is presenting now, or of the one chosen from its chain.
    /// </summary>
    public string? PresentedFingerprintSha256 { get; init; }

    /// <summary>
    /// Certificate authorities stored alongside the chosen certificate because JIM downloaded them rather than the
    /// server sending them: without them, a connection that cannot download them itself (the LDAP Connector, or any
    /// air-gapped deployment) could not link the server's certificate to the one trusted. Set for
    /// <see cref="ServerCertificateTrustOutcome.Trusted"/>.
    /// </summary>
    public List<TrustedCertificate> StoredIntermediates { get; init; } = [];

    /// <summary>
    /// A sentence explaining the outcome, suitable for showing.
    /// </summary>
    public string? Message
    {
        get => _message ?? Detail?.ToEnglish();
        init => _message = value;
    }

    private string? _message;

    /// <summary>
    /// The same explanation as a message the portal renders in the viewer's language; <see cref="Message"/> is its
    /// British English, which the REST API and logs keep reading. Null where there is no explanation to give.
    /// </summary>
    public JimMessage? Detail { get; init; }
}
