// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Security;
using JIM.Web.Models.Api;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

/// <summary>
/// A certificate in the JIM certificate store reaches API clients with its SHA-256 fingerprint beside its SHA-1
/// thumbprint, in the list and in the detail alike, and with null where the fingerprint is not known.
/// </summary>
[TestFixture]
public class TrustedCertificateFingerprintDtoTests
{
    private const string Fingerprint = "A3F19C0E5B7D2468E1C93A0F7B25D8146CE90B3A7F12D4E85B60C9A31E7F2D48";

    [Test]
    public void TrustedCertificateHeader_FromEntity_CarriesTheSha256Fingerprint()
    {
        Assert.That(TrustedCertificateHeader.FromEntity(Certificate(Fingerprint)).FingerprintSha256, Is.EqualTo(Fingerprint));
    }

    [Test]
    public void TrustedCertificateDetailDto_FromEntity_CarriesTheSha256Fingerprint()
    {
        Assert.That(TrustedCertificateDetailDto.FromEntity(Certificate(Fingerprint)).FingerprintSha256, Is.EqualTo(Fingerprint));
    }

    [Test]
    public void TrustedCertificateDetailDto_FromEntity_FingerprintNotKnown_IsNull()
    {
        Assert.That(TrustedCertificateDetailDto.FromEntity(Certificate(null)).FingerprintSha256, Is.Null);
    }

    [Test]
    public void IdentityProviderTrustStatusDto_FromStatus_CarriesEachPresentedCertificatesSha256FingerprintAndTheSuggestedOne()
    {
        var presented = new IdentityProviderCertificate { Thumbprint = "AB", FingerprintSha256 = Fingerprint };
        var status = new IdentityProviderTrustStatus { PresentedChain = [presented] };

        var dto = IdentityProviderTrustStatusDto.FromStatus(status, includeStoreDetail: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto.PresentedChain[0].FingerprintSha256, Is.EqualTo(Fingerprint));
            Assert.That(dto.SuggestedFingerprintSha256, Is.EqualTo(Fingerprint));
        }
    }

    private static TrustedCertificate Certificate(string? fingerprint) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Contoso Root CA",
        Thumbprint = "7B44E1902CF6A83D5518BE7719A0C4D62F8E3B01",
        FingerprintSha256 = fingerprint,
        Subject = "CN=Contoso Root CA",
        Issuer = "CN=Contoso Root CA",
        SerialNumber = "01",
        ValidFrom = DateTime.UtcNow.AddDays(-1),
        ValidTo = DateTime.UtcNow.AddYears(1)
    };
}
