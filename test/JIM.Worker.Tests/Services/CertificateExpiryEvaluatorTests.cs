// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using JIM.Application.Services;
using JIM.Models.Operations;
using NUnit.Framework;

namespace JIM.Worker.Tests.Services;

[TestFixture]
public class CertificateExpiryEvaluatorTests
{
    private static readonly DateTime Now = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

    [TestCase(61, CertificateExpiryStatus.Valid)]
    [TestCase(60.01, CertificateExpiryStatus.Valid)]
    [TestCase(60, CertificateExpiryStatus.Within60Days)]
    [TestCase(31, CertificateExpiryStatus.Within60Days)]
    [TestCase(30, CertificateExpiryStatus.Within30Days)]
    [TestCase(8, CertificateExpiryStatus.Within30Days)]
    [TestCase(7, CertificateExpiryStatus.Within7Days)]
    [TestCase(0.01, CertificateExpiryStatus.Within7Days)]
    [TestCase(0, CertificateExpiryStatus.Expired)]
    [TestCase(-3, CertificateExpiryStatus.Expired)]
    public void StatusFor_DaysLeft_ReturnsStage(double daysLeft, CertificateExpiryStatus expected)
    {
        Assert.That(CertificateExpiryEvaluator.StatusFor(Now.AddDays(daysLeft), Now), Is.EqualTo(expected));
    }

    [TestCase(59.9, 59)]
    [TestCase(0.5, 0)]
    [TestCase(-1.5, -1)]
    public void DaysRemaining_PartDays_CountsWholeDaysTowardsZero(double daysLeft, int expected)
    {
        Assert.That(CertificateExpiryEvaluator.DaysRemaining(Now.AddDays(daysLeft), Now), Is.EqualTo(expected));
    }

    [Test]
    public void Evaluate_InstallerHttpsCertificate_OffersRenewCertificateWithRecordedCommand()
    {
        using var ca = CreateAuthority("CN=JIM certificate authority for jim.example.org (2026-02-14), O=JIM");
        using var leaf = Issue(ca, "CN=jim.example.org", Now.AddDays(29));

        var result = CertificateExpiryEvaluator.Evaluate(JimCertificate.WebServer, leaf, "/run/jim-tls/tls.crt", Now, "/srv/jim/setup.sh");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(CertificateExpiryStatus.Within30Days));
            Assert.That(result.IssuedByInstaller, Is.True);
            Assert.That(result.RenewalCommand, Is.EqualTo("/srv/jim/setup.sh --renew-certificate"));
            Assert.That(result.RenewalCommandAssumesDefaultLocation, Is.False);
            Assert.That(result.DaysRemaining, Is.EqualTo(29));
            Assert.That(result.Location, Is.EqualTo("/run/jim-tls/tls.crt"));
            Assert.That(result.FingerprintSha256, Is.EqualTo(leaf.GetCertHashString(HashAlgorithmName.SHA256)));
            Assert.That(result.Subject, Is.EqualTo("CN=jim.example.org"));
        }
    }

    [Test]
    public void Evaluate_NoRecordedSetupCommand_AssumesDefaultLocation()
    {
        using var ca = CreateAuthority("CN=JIM database certificate authority (2026-12-01), O=JIM");
        using var leaf = Issue(ca, "CN=jim.database", Now.AddDays(3650));

        var result = CertificateExpiryEvaluator.Evaluate(JimCertificate.DatabaseServer, leaf, "jim.database:5432", Now, setupCommand: null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(CertificateExpiryStatus.Valid));
            Assert.That(result.IssuedByInstaller, Is.True);
            Assert.That(result.RenewalCommand, Is.EqualTo("sudo /opt/jim/setup.sh --renew-database-certificate"));
            Assert.That(result.RenewalCommandAssumesDefaultLocation, Is.True);
        }
    }

    [Test]
    public void Evaluate_InstallerDatabaseAuthority_RecognisedFromItsOwnSubject()
    {
        using var ca = CreateAuthority("CN=JIM database certificate authority (2026-12-01), O=JIM");

        var result = CertificateExpiryEvaluator.Evaluate(JimCertificate.DatabaseCertificateAuthority, ca, "/run/jim-database-ca/ca.crt", Now, "sudo /opt/jim/setup.sh");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IssuedByInstaller, Is.True);
            Assert.That(result.RenewalCommand, Is.EqualTo("sudo /opt/jim/setup.sh --renew-database-certificate"));
        }
    }

    [Test]
    public void Evaluate_OrganisationHttpsCertificate_OffersInstallingANewOne()
    {
        using var ca = CreateAuthority("CN=Corp Issuing CA 2, O=Contoso");
        using var leaf = Issue(ca, "CN=jim.contoso.com", Now.AddDays(10));

        var result = CertificateExpiryEvaluator.Evaluate(JimCertificate.WebServer, leaf, "/run/jim-tls/tls.crt", Now, "sudo /opt/jim/setup.sh");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IssuedByInstaller, Is.False);
            Assert.That(result.RenewalCommand, Is.EqualTo("sudo /opt/jim/setup.sh --certificate"));
        }
    }

    [Test]
    public void Evaluate_OrganisationDatabaseCertificate_OffersNoCommand()
    {
        using var ca = CreateAuthority("CN=Corp Issuing CA 2, O=Contoso");
        using var leaf = Issue(ca, "CN=pg.contoso.com", Now.AddDays(10));

        var result = CertificateExpiryEvaluator.Evaluate(JimCertificate.DatabaseServer, leaf, "pg.contoso.com:5432", Now, "sudo /opt/jim/setup.sh");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IssuedByInstaller, Is.False);
            Assert.That(result.RenewalCommand, Is.Null);
            Assert.That(result.RenewalCommandAssumesDefaultLocation, Is.False);
        }
    }

    [Test]
    public void Evaluate_IssuerNamedLikeTheInstallersWithoutTheOrganisation_IsNotTheInstallers()
    {
        using var ca = CreateAuthority("CN=JIM certificate authority for jim.example.org (2026-02-14)");
        using var leaf = Issue(ca, "CN=jim.example.org", Now.AddDays(100));

        var result = CertificateExpiryEvaluator.Evaluate(JimCertificate.WebServer, leaf, "/run/jim-tls/tls.crt", Now, null);

        Assert.That(result.IssuedByInstaller, Is.False);
    }

    [Test]
    public void Unavailable_CarriesTheReasonAndNoDates()
    {
        var result = CertificateExpiryEvaluator.Unavailable(JimCertificate.DatabaseServer, "jim.database:5432", "connection refused");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(CertificateExpiryStatus.Unavailable));
            Assert.That(result.Reason, Is.EqualTo("connection refused"));
            Assert.That(result.NotAfter, Is.Null);
            Assert.That(result.DaysRemaining, Is.Null);
            Assert.That(result.RenewalCommand, Is.Null);
        }
    }

    internal static X509Certificate2 CreateAuthority(string subject, DateTime? notAfter = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        return request.CreateSelfSigned(Now.AddDays(-1), notAfter ?? Now.AddDays(3650));
    }

    internal static X509Certificate2 Issue(X509Certificate2 authority, string subject, DateTime notAfter)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        var serial = RandomNumberGenerator.GetBytes(16);
        using var issued = request.Create(authority, Now.AddDays(-1), notAfter, serial);
        return issued.CopyWithPrivateKey(key);
    }
}
