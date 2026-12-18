// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Security.Cryptography.X509Certificates;
using JIM.TestSupport;

namespace JIM.Utilities.Tests;

/// <summary>
/// Trust decisions ask whether two certificates are the same certificate. They compare the whole encoded certificate,
/// not the SHA-1 thumbprint, whose collision resistance is broken.
/// </summary>
[TestFixture]
public class CertificateIdentityTests
{
    private X509Certificate2 _root = null!;
    private X509Certificate2 _otherRoot = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _root = TestPki.CreateRoot("Contoso Root CA");
        _otherRoot = TestPki.CreateRoot("Contoso Root CA");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _root.Dispose();
        _otherRoot.Dispose();
    }

    [Test]
    public void SameCertificate_SeparateInstancesOfOneCertificate_ReturnsTrue()
    {
        using var copy = X509CertificateLoader.LoadCertificate(_root.RawData);

        Assert.That(CertificateIdentity.SameCertificate(_root, copy), Is.True);
    }

    [Test]
    public void SameCertificate_DifferentCertificatesWithTheSameSubject_ReturnsFalse()
    {
        Assert.That(CertificateIdentity.SameCertificate(_root, _otherRoot), Is.False);
    }

    [Test]
    public void SameCertificate_EncodedFormOfTheCertificate_ReturnsTrue()
    {
        Assert.That(CertificateIdentity.SameCertificate(_root, _root.RawData), Is.True);
    }

    [Test]
    public void SameCertificate_EncodedFormOfAnotherCertificate_ReturnsFalse()
    {
        Assert.That(CertificateIdentity.SameCertificate(_root, _otherRoot.RawData), Is.False);
    }

    [Test]
    public void IsAnyOf_CertificateAmongCandidates_ReturnsTrue()
    {
        using var copy = X509CertificateLoader.LoadCertificate(_root.RawData);

        Assert.That(CertificateIdentity.IsAnyOf(copy, [_otherRoot, _root]), Is.True);
    }

    [Test]
    public void IsAnyOf_CertificateNotAmongCandidates_ReturnsFalse()
    {
        Assert.That(CertificateIdentity.IsAnyOf(_root, [_otherRoot]), Is.False);
    }
}
