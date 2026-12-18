// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using JIM.Models.Core;
using JIM.TestSupport;

namespace JIM.Utilities.Tests;

/// <summary>
/// A certificate is identified to an administrator by a fingerprint: SHA-256, which JIM leads with, or the SHA-1
/// thumbprint older tooling still shows. Either selects a certificate; neither is a trust decision.
/// </summary>
[TestFixture]
public class CertificateFingerprintTests
{
    private X509Certificate2 _root = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _root = TestPki.CreateRoot("Contoso Root CA");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _root.Dispose();
    }

    [Test]
    public void Sha256_Certificate_ReturnsUppercaseHexOfTheEncodedCertificate()
    {
        var expected = Convert.ToHexString(SHA256.HashData(_root.RawData));

        Assert.That(CertificateFingerprint.Sha256(_root), Is.EqualTo(expected));
    }

    [Test]
    public void Sha256_EncodedForm_MatchesTheCertificate()
    {
        Assert.That(CertificateFingerprint.Sha256(_root.RawData), Is.EqualTo(CertificateFingerprint.Sha256(_root)));
    }

    [Test]
    public void Sha256_Certificate_IsSixtyFourCharactersLong()
    {
        Assert.That(CertificateFingerprint.Sha256(_root), Has.Length.EqualTo(64));
    }

    [TestCase("ab:cd:ef:01", "ABCDEF01")]
    [TestCase("AB CD EF 01", "ABCDEF01")]
    [TestCase("  abcdef01  ", "ABCDEF01")]
    [TestCase("", "")]
    [TestCase(null, "")]
    public void Normalise_PastedValue_RemovesSeparatorsAndUppercases(string? value, string expected)
    {
        Assert.That(CertificateFingerprint.Normalise(value), Is.EqualTo(expected));
    }

    [Test]
    public void Identify_FortyHexCharacters_IsSha1()
    {
        Assert.That(CertificateFingerprint.Identify(_root.Thumbprint), Is.EqualTo(CertificateFingerprintKind.Sha1));
    }

    [Test]
    public void Identify_SixtyFourHexCharacters_IsSha256()
    {
        Assert.That(CertificateFingerprint.Identify(CertificateFingerprint.Sha256(_root)), Is.EqualTo(CertificateFingerprintKind.Sha256));
    }

    [TestCase("")]
    [TestCase("ABCDEF")]
    [TestCase("ZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZ")]
    public void Identify_AnythingElse_IsUnrecognised(string value)
    {
        Assert.That(CertificateFingerprint.Identify(value), Is.EqualTo(CertificateFingerprintKind.Unrecognised));
    }

    [Test]
    public void Matches_Sha256WithSeparators_ReturnsTrue()
    {
        var spaced = string.Join(' ', CertificateFingerprint.Sha256(_root).Chunk(2).Select(pair => new string(pair)));

        Assert.That(CertificateFingerprint.Matches(spaced, _root.Thumbprint, CertificateFingerprint.Sha256(_root)), Is.True);
    }

    [Test]
    public void Matches_Sha1Thumbprint_ReturnsTrue()
    {
        Assert.That(CertificateFingerprint.Matches(_root.Thumbprint.ToLowerInvariant(), _root.Thumbprint, CertificateFingerprint.Sha256(_root)), Is.True);
    }

    [Test]
    public void Matches_DifferentCertificate_ReturnsFalse()
    {
        using var other = TestPki.CreateRoot("Contoso Root CA");

        Assert.That(CertificateFingerprint.Matches(CertificateFingerprint.Sha256(other), _root.Thumbprint, CertificateFingerprint.Sha256(_root)), Is.False);
    }

    [Test]
    public void Matches_Sha256WhenOnlyTheThumbprintIsKnown_ReturnsFalse()
    {
        Assert.That(CertificateFingerprint.Matches(CertificateFingerprint.Sha256(_root), _root.Thumbprint, null), Is.False);
    }

    [Test]
    public void Matches_UnrecognisedValue_ReturnsFalse()
    {
        Assert.That(CertificateFingerprint.Matches("ABCDEF", _root.Thumbprint, CertificateFingerprint.Sha256(_root)), Is.False);
    }
}
