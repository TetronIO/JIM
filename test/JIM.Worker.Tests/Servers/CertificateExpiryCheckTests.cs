// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Security.Cryptography.X509Certificates;
using JIM.Application;
using JIM.Data;
using JIM.Models.Operations;
using JIM.Worker.Tests.Services;
using Moq;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// <see cref="JIM.Application.Servers.SystemHealthServer.GetCertificateExpiryAsync"/>: which certificates are reported,
/// in what order, and what a certificate JIM cannot read looks like.
/// </summary>
[TestFixture]
public class CertificateExpiryCheckTests
{
    private static readonly DateTime Now = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

    private Mock<IRepository> _mockRepository = null!;
    private JimApplication _jim = null!;
    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        _mockRepository = new Mock<IRepository>();
        _mockRepository.Setup(r => r.ServiceSettings).Returns(new JIM.TestSupport.InMemoryServiceSettingsRepository());
        _jim = new JimApplication(_mockRepository.Object);
        _folder = Directory.CreateTempSubdirectory("jim-cert-expiry-").FullName;
    }

    [TearDown]
    public void TearDown()
    {
        _jim.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Test]
    public async Task GetCertificateExpiryAsync_AllThreeReadable_ReportsEachInOrderAsync()
    {
        using var webAuthority = CertificateExpiryEvaluatorTests.CreateAuthority("CN=JIM certificate authority for jim.example.org (2026-02-14), O=JIM");
        using var web = CertificateExpiryEvaluatorTests.Issue(webAuthority, "CN=jim.example.org", Now.AddDays(45));
        using var databaseAuthority = CertificateExpiryEvaluatorTests.CreateAuthority("CN=JIM database certificate authority (2026-12-01), O=JIM", Now.AddDays(3650));
        using var database = CertificateExpiryEvaluatorTests.Issue(databaseAuthority, "CN=jim.database", Now.AddDays(3600));
        var webPath = WritePem("tls.crt", web, webAuthority);
        var authorityPath = WritePem("ca.crt", databaseAuthority);
        GivenDatabaseReading(DatabaseServerCertificateReading.Read("jim.database:5432", X509CertificateLoader.LoadCertificate(database.RawData)));

        var results = await _jim.SystemHealth.GetCertificateExpiryAsync(new CertificateExpirySources(webPath, authorityPath, "sudo /opt/jim/setup.sh"), Now, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.Select(r => r.Certificate), Is.EqualTo(new[]
            {
                JimCertificate.WebServer, JimCertificate.DatabaseServer, JimCertificate.DatabaseCertificateAuthority
            }));
            Assert.That(results[0].Subject, Is.EqualTo("CN=jim.example.org"), "a full chain file is read for its first certificate, the server's own");
            Assert.That(results[0].Status, Is.EqualTo(CertificateExpiryStatus.Within60Days));
            Assert.That(results[1].Location, Is.EqualTo("jim.database:5432"));
            Assert.That(results[1].RenewalCommand, Is.EqualTo("sudo /opt/jim/setup.sh --renew-database-certificate"));
            Assert.That(results[2].IssuedByInstaller, Is.True);
        }
    }

    [Test]
    public async Task GetCertificateExpiryAsync_NothingConfiguredAndDatabaseNotEncrypted_ReportsNothingAsync()
    {
        GivenDatabaseReading(DatabaseServerCertificateReading.NotUsingTls("jim.database:5432"));

        var results = await _jim.SystemHealth.GetCertificateExpiryAsync(new CertificateExpirySources(null, null, null), Now, CancellationToken.None);

        Assert.That(results, Is.Empty);
    }

    [Test]
    public async Task GetCertificateExpiryAsync_MissingFileAndUnreachableDatabase_ReportsThemUnavailableAsync()
    {
        var missing = Path.Combine(_folder, "missing.crt");
        GivenDatabaseReading(DatabaseServerCertificateReading.Failed("jim.database:5432", "Connection refused"));

        var results = await _jim.SystemHealth.GetCertificateExpiryAsync(new CertificateExpirySources(missing, null, null), Now, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.Select(r => r.Status), Is.All.EqualTo(CertificateExpiryStatus.Unavailable));
            Assert.That(results[0].Location, Is.EqualTo(missing));
            Assert.That(results[0].Reason, Does.Contain("does not exist"));
            Assert.That(results[1].Reason, Is.EqualTo("Connection refused"));
        }
    }

    [Test]
    public async Task GetCertificateExpiryAsync_FileIsNotACertificate_ReportsItUnavailableAsync()
    {
        var path = Path.Combine(_folder, "tls.crt");
        await File.WriteAllTextAsync(path, "not a certificate");
        GivenDatabaseReading(DatabaseServerCertificateReading.NotUsingTls("jim.database:5432"));

        var results = await _jim.SystemHealth.GetCertificateExpiryAsync(new CertificateExpirySources(path, null, null), Now, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results, Has.Count.EqualTo(1));
            Assert.That(results[0].Status, Is.EqualTo(CertificateExpiryStatus.Unavailable));
            Assert.That(results[0].Reason, Does.Contain("certificate"));
        }
    }

    private void GivenDatabaseReading(DatabaseServerCertificateReading reading) =>
        _mockRepository.Setup(r => r.ReadDatabaseServerCertificateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(reading);

    private string WritePem(string name, params X509Certificate2[] certificates)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, string.Concat(certificates.Select(c => c.ExportCertificatePem() + "\n")));
        return path;
    }
}
