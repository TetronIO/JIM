// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Operations;
using JIM.Web.Models;
using JIM.Web.Resources;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// Which notices administrators see about JIM's own certificates, how urgently, in what order, and what dismissing one
/// does (#3259): a notice comes back at the next stage, and an expired certificate's cannot be dismissed at all.
/// </summary>
[TestFixture]
public class CertificateExpiryDisplayTests
{
    private static readonly HashSet<string> NoneDismissed = [];

    [TestCase(CertificateExpiryStatus.Valid)]
    [TestCase(CertificateExpiryStatus.Unavailable)]
    public void Notices_NothingDue_NoNotice(CertificateExpiryStatus status)
    {
        Assert.That(CertificateExpiryDisplay.Notices([Expiry(JimCertificate.WebServer, status, 200)], NoneDismissed), Is.Empty);
    }

    [TestCase(CertificateExpiryStatus.Within60Days, Severity.Info)]
    [TestCase(CertificateExpiryStatus.Within30Days, Severity.Warning)]
    [TestCase(CertificateExpiryStatus.Within7Days, Severity.Error)]
    [TestCase(CertificateExpiryStatus.Expired, Severity.Error)]
    public void Notices_EachStage_HasItsSeverity(CertificateExpiryStatus status, Severity severity)
    {
        var notice = CertificateExpiryDisplay.Notices([Expiry(JimCertificate.WebServer, status, 5)], NoneDismissed).Single();

        Assert.That(notice.Severity, Is.EqualTo(severity));
    }

    [Test]
    public void Notices_SeveralDue_MostUrgentFirst()
    {
        var notices = CertificateExpiryDisplay.Notices(
        [
            Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within60Days, 50),
            Expiry(JimCertificate.DatabaseServer, CertificateExpiryStatus.Expired, -2),
            Expiry(JimCertificate.DatabaseCertificateAuthority, CertificateExpiryStatus.Within30Days, 20)
        ], NoneDismissed);

        Assert.That(notices.Select(n => n.Certificate.Certificate), Is.EqualTo(new[]
        {
            JimCertificate.DatabaseServer, JimCertificate.DatabaseCertificateAuthority, JimCertificate.WebServer
        }));
    }

    [Test]
    public void Notices_DismissedAtThisStage_Hidden()
    {
        var certificate = Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within30Days, 20);
        var dismissed = new HashSet<string> { CertificateExpiryDisplay.DismissKey(certificate) };

        Assert.That(CertificateExpiryDisplay.Notices([certificate], dismissed), Is.Empty);
    }

    [Test]
    public void Notices_DismissedAtAnEarlierStage_ComesBack()
    {
        var atSixty = Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within60Days, 40);
        var atThirty = Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within30Days, 20);
        var dismissed = new HashSet<string> { CertificateExpiryDisplay.DismissKey(atSixty) };

        Assert.That(CertificateExpiryDisplay.Notices([atThirty], dismissed), Has.Count.EqualTo(1));
    }

    [Test]
    public void Notices_RenewedCertificateAtTheSameStage_ComesBack()
    {
        var old = Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within30Days, 20, thumbprint: "OLD");
        var renewed = Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within30Days, 25, thumbprint: "NEW");
        var dismissed = new HashSet<string> { CertificateExpiryDisplay.DismissKey(old) };

        Assert.That(CertificateExpiryDisplay.Notices([renewed], dismissed), Has.Count.EqualTo(1));
    }

    [Test]
    public void Notices_Expired_CannotBeDismissedAndShowsEvenIfDismissed()
    {
        var expired = Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Expired, -1);
        var dismissed = new HashSet<string> { CertificateExpiryDisplay.DismissKey(expired) };

        var notice = CertificateExpiryDisplay.Notices([expired], dismissed).Single();

        Assert.That(notice.Dismissible, Is.False);
    }

    [TestCase(CertificateExpiryStatus.Within60Days)]
    [TestCase(CertificateExpiryStatus.Within30Days)]
    [TestCase(CertificateExpiryStatus.Within7Days)]
    public void Notices_NotYetExpired_CanBeDismissed(CertificateExpiryStatus status)
    {
        Assert.That(CertificateExpiryDisplay.Notices([Expiry(JimCertificate.WebServer, status, 5)], NoneDismissed).Single().Dismissible, Is.True);
    }

    [Test]
    public void Notices_CarryTheRenewalCommandAndWhetherItAssumesTheDefaultLocation()
    {
        var certificate = Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within7Days, 3);
        certificate.RenewalCommand = "sudo /opt/jim/setup.sh --renew-certificate";
        certificate.RenewalCommandAssumesDefaultLocation = true;

        var notice = CertificateExpiryDisplay.Notices([certificate], NoneDismissed).Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(notice.Command, Is.EqualTo("sudo /opt/jim/setup.sh --renew-certificate"));
            Assert.That(notice.AssumesDefaultLocation, Is.True);
        }
    }

    [Test]
    public void Notices_HeadlineGivesTheDaysLeft()
    {
        var notice = CertificateExpiryDisplay.Notices([Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within30Days, 29)], NoneDismissed).Single();

        Assert.That(notice.Headline, Does.Contain("29"));
    }

    [Test]
    public void Notices_InstructionDependsOnWhoIssuedTheCertificate()
    {
        var installerWeb = Notice(JimCertificate.WebServer, installer: true);
        var organisationWeb = Notice(JimCertificate.WebServer, installer: false);
        var installerDatabase = Notice(JimCertificate.DatabaseServer, installer: true);
        var organisationDatabase = Notice(JimCertificate.DatabaseServer, installer: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new[] { installerWeb, organisationWeb, installerDatabase, organisationDatabase }.Distinct().Count(), Is.EqualTo(4));
        }

        static string Notice(JimCertificate kind, bool installer)
        {
            var certificate = Expiry(kind, CertificateExpiryStatus.Within30Days, 20);
            certificate.IssuedByInstaller = installer;
            return CertificateExpiryDisplay.Notices([certificate], NoneDismissed).Single().Instruction;
        }
    }

    [Test]
    public void KeepDismissed_DropsKeysForCertificatesNoLongerAtThatStage()
    {
        var current = Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within30Days, 20);
        var earlier = Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within60Days, 40);
        var dismissed = new HashSet<string> { CertificateExpiryDisplay.DismissKey(current), CertificateExpiryDisplay.DismissKey(earlier) };

        Assert.That(CertificateExpiryDisplay.KeepDismissed(dismissed, [current]),
            Is.EquivalentTo(new[] { CertificateExpiryDisplay.DismissKey(current) }));
    }

    [Test]
    public void DatabaseNotUsingTls_CheckedWithNoDatabaseCertificate_True()
    {
        Assert.That(CertificateExpiryDisplay.DatabaseNotUsingTls([Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Valid, 200)], checkedAt: DateTime.UtcNow), Is.True);
    }

    [Test]
    public void DatabaseNotUsingTls_NotYetChecked_False()
    {
        Assert.That(CertificateExpiryDisplay.DatabaseNotUsingTls([], checkedAt: null), Is.False);
    }

    [Test]
    public void DatabaseNotUsingTls_DatabaseCertificateRead_False()
    {
        Assert.That(CertificateExpiryDisplay.DatabaseNotUsingTls([Expiry(JimCertificate.DatabaseServer, CertificateExpiryStatus.Valid, 200)], checkedAt: DateTime.UtcNow), Is.False);
    }

    [Test]
    public void IssuedBy_IssuedByInstaller_NamesTheInstaller()
    {
        var certificate = Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Valid, 200);
        certificate.Issuer = "CN=JIM Installer CA, O=JIM";

        Assert.That(CertificateExpiryDisplay.IssuedBy(certificate), Is.EqualTo(HealthText.CertExpiryIssuedByInstaller));
    }

    [Test]
    public void IssuedBy_OrganisationIssuer_NamesTheIssuersCommonName()
    {
        var certificate = OrganisationCertificate("CN=jim.database, O=Panoply Ltd", "CN=Panoply Issuing CA, O=Panoply Ltd, C=GB");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CertificateExpiryDisplay.IssuedBy(certificate), Is.EqualTo("Panoply Issuing CA"));
            Assert.That(CertificateExpiryDisplay.IssuedByDetail(certificate), Is.EqualTo("CN=Panoply Issuing CA, O=Panoply Ltd, C=GB"));
        }
    }

    [Test]
    public void IssuedBy_IssuerWithoutCommonName_ShowsTheWholeIssuerAndNoDetail()
    {
        var certificate = OrganisationCertificate("CN=jim.database", "OU=Certificate Services, O=Panoply Ltd");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CertificateExpiryDisplay.IssuedBy(certificate), Is.EqualTo("OU=Certificate Services, O=Panoply Ltd"));
            Assert.That(CertificateExpiryDisplay.IssuedByDetail(certificate), Is.Null);
        }
    }

    [Test]
    public void IssuedBy_SelfSigned_SaysSo()
    {
        var certificate = OrganisationCertificate("CN=Panoply Root CA, O=Panoply Ltd", "CN=Panoply Root CA, O=Panoply Ltd");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CertificateExpiryDisplay.IssuedBy(certificate), Is.EqualTo(HealthText.CertExpiryIssuedBySelfSigned));
            Assert.That(CertificateExpiryDisplay.IssuedByDetail(certificate), Is.EqualTo("CN=Panoply Root CA, O=Panoply Ltd"));
        }
    }

    [Test]
    public void IssuedBy_IssuerNotKnown_FallsBackToTheOrganisation()
    {
        var certificate = OrganisationCertificate("CN=jim.database", issuer: null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CertificateExpiryDisplay.IssuedBy(certificate), Is.EqualTo(HealthText.CertExpiryIssuedByOrganisation));
            Assert.That(CertificateExpiryDisplay.IssuedByDetail(certificate), Is.Null);
        }
    }

    [Test]
    public void AttentionCount_CountsEveryCertificateThatNeedsSomeone()
    {
        CertificateExpiry[] certificates =
        [
            Expiry(JimCertificate.WebServer, CertificateExpiryStatus.Within60Days, 50),
            Expiry(JimCertificate.DatabaseServer, CertificateExpiryStatus.Expired, -2),
            new() { Certificate = JimCertificate.DatabaseCertificateAuthority, Status = CertificateExpiryStatus.Unavailable, Location = "/x" }
        ];

        Assert.That(CertificateExpiryDisplay.AttentionCount(certificates), Is.EqualTo(3));
    }

    [TestCase(CertificateExpiryStatus.Within30Days, 1)]
    [TestCase(CertificateExpiryStatus.Within7Days, 1)]
    [TestCase(CertificateExpiryStatus.Valid, 0)]
    public void AttentionCount_ValidCertificatesAreNotCounted(CertificateExpiryStatus status, int expected)
    {
        Assert.That(CertificateExpiryDisplay.AttentionCount([Expiry(JimCertificate.WebServer, status, 10)]), Is.EqualTo(expected));
    }

    private static CertificateExpiry OrganisationCertificate(string subject, string? issuer)
    {
        var certificate = Expiry(JimCertificate.DatabaseServer, CertificateExpiryStatus.Valid, 200);
        certificate.IssuedByInstaller = false;
        certificate.Subject = subject;
        certificate.Issuer = issuer;
        return certificate;
    }

    private static CertificateExpiry Expiry(JimCertificate certificate, CertificateExpiryStatus status, int days, string thumbprint = "AB12") => new()
    {
        Certificate = certificate,
        Status = status,
        Location = "/run/jim-tls/tls.crt",
        NotAfter = new DateTime(2027, 2, 14, 9, 0, 0, DateTimeKind.Utc),
        DaysRemaining = days,
        FingerprintSha256 = thumbprint,
        IssuedByInstaller = true,
        RenewalCommand = "sudo /opt/jim/setup.sh --renew-certificate"
    };
}
