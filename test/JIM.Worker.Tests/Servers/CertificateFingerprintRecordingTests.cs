// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Security.Cryptography.X509Certificates;
using System.Text;
using JIM.Application;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.TestSupport;
using JIM.Utilities;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Every certificate in the JIM certificate store carries its SHA-256 fingerprint: recorded when it is added, and
/// worked out at start-up for certificates added before the fingerprint was recorded.
/// </summary>
[TestFixture]
public class CertificateFingerprintRecordingTests
{
    private Mock<IRepository> _mockRepository = null!;
    private Mock<ITrustedCertificateRepository> _mockCertRepo = null!;
    private Mock<IActivityRepository> _mockActivityRepo = null!;
    private JimApplication _jim = null!;
    private X509Certificate2 _certificate = null!;
    private X509Certificate2 _otherCertificate = null!;
    private readonly List<string> _temporaryFiles = [];
    private MetaverseObject _administrator = null!;

    [SetUp]
    public void SetUp()
    {
        _mockRepository = new Mock<IRepository>();
        _mockCertRepo = new Mock<ITrustedCertificateRepository>();
        _mockActivityRepo = new Mock<IActivityRepository>();
        _mockRepository.Setup(r => r.TrustedCertificates).Returns(_mockCertRepo.Object);
        _mockRepository.Setup(r => r.Activity).Returns(_mockActivityRepo.Object);
        _mockActivityRepo.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);
        _mockActivityRepo.Setup(r => r.UpdateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);
        _mockCertRepo.Setup(r => r.CreateAsync(It.IsAny<TrustedCertificate>())).ReturnsAsync((TrustedCertificate c) => c);

        _jim = new JimApplication(_mockRepository.Object);
        _administrator = new MetaverseObject { Id = Guid.NewGuid(), Type = new MetaverseObjectType { Id = 1, Name = "User" } };
        _administrator.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Attribute = new MetaverseAttribute { Id = 1, Name = Constants.BuiltInAttributes.DisplayName },
            StringValue = "Test Administrator"
        });
        _certificate = TestPki.CreateRoot("Contoso Root CA");
        _otherCertificate = TestPki.CreateRoot("Fabrikam Root CA");
    }

    [TearDown]
    public void TearDown()
    {
        _jim.Dispose();
        _certificate.Dispose();
        _otherCertificate.Dispose();
        foreach (var file in _temporaryFiles.Where(File.Exists))
            File.Delete(file);
    }

    [Test]
    public async Task AddFromDataAsync_DerCertificate_RecordsItsSha256FingerprintAsync()
    {
        var added = await _jim.Certificates.AddFromDataAsync("Contoso Root CA", _certificate.RawData, _administrator);

        Assert.That(added.FingerprintSha256, Is.EqualTo(CertificateFingerprint.Sha256(_certificate)));
    }

    [Test]
    public async Task AddFromFilePathAsync_PemFile_RecordsItsSha256FingerprintAsync()
    {
        var path = WriteTemporaryFile(Encoding.UTF8.GetBytes(_certificate.ExportCertificatePem()));

        var added = await _jim.Certificates.AddFromFilePathAsync("Contoso Root CA", path, _administrator);

        Assert.That(added.FingerprintSha256, Is.EqualTo(CertificateFingerprint.Sha256(_certificate)));
    }

    [Test]
    public async Task RecordMissingFingerprintsAsync_UploadedDerWithoutFingerprint_RecordsItAsync()
    {
        var stored = StoredUploaded(_certificate.RawData);
        _mockCertRepo.Setup(r => r.GetAllAsync()).ReturnsAsync([stored]);

        var recorded = await _jim.Certificates.RecordMissingFingerprintsAsync();

        Assert.That(recorded, Is.EqualTo(1));
        _mockCertRepo.Verify(r => r.SetFingerprintSha256Async(stored.Id, CertificateFingerprint.Sha256(_certificate)), Times.Once);
    }

    [Test]
    public async Task RecordMissingFingerprintsAsync_UploadedPemWithoutFingerprint_RecordsTheFingerprintOfTheDerEncodingAsync()
    {
        var stored = StoredUploaded(Encoding.UTF8.GetBytes(_certificate.ExportCertificatePem()));
        _mockCertRepo.Setup(r => r.GetAllAsync()).ReturnsAsync([stored]);

        await _jim.Certificates.RecordMissingFingerprintsAsync();

        _mockCertRepo.Verify(r => r.SetFingerprintSha256Async(stored.Id, CertificateFingerprint.Sha256(_certificate)), Times.Once);
    }

    [Test]
    public async Task RecordMissingFingerprintsAsync_FilePathCertificate_RecordsItAsync()
    {
        var stored = StoredFromFile(WriteTemporaryFile(_certificate.RawData));
        _mockCertRepo.Setup(r => r.GetAllAsync()).ReturnsAsync([stored]);

        await _jim.Certificates.RecordMissingFingerprintsAsync();

        _mockCertRepo.Verify(r => r.SetFingerprintSha256Async(stored.Id, CertificateFingerprint.Sha256(_certificate)), Times.Once);
    }

    [Test]
    public async Task RecordMissingFingerprintsAsync_FileMissing_LeavesTheFingerprintUnknownAsync()
    {
        var stored = StoredFromFile(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.cer"));
        _mockCertRepo.Setup(r => r.GetAllAsync()).ReturnsAsync([stored]);

        var recorded = await _jim.Certificates.RecordMissingFingerprintsAsync();

        Assert.That(recorded, Is.Zero);
        _mockCertRepo.Verify(r => r.SetFingerprintSha256Async(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task RecordMissingFingerprintsAsync_FileNowHoldsADifferentCertificate_LeavesTheFingerprintUnknownAsync()
    {
        // The file was replaced after the certificate was added: its fingerprint would describe a certificate other
        // than the one the store's thumbprint names.
        var stored = StoredFromFile(WriteTemporaryFile(_otherCertificate.RawData));
        _mockCertRepo.Setup(r => r.GetAllAsync()).ReturnsAsync([stored]);

        var recorded = await _jim.Certificates.RecordMissingFingerprintsAsync();

        Assert.That(recorded, Is.Zero);
        _mockCertRepo.Verify(r => r.SetFingerprintSha256Async(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task RecordMissingFingerprintsAsync_DataThatIsNotACertificate_LeavesTheFingerprintUnknownAsync()
    {
        var stored = StoredUploaded(Encoding.UTF8.GetBytes("not a certificate"));
        _mockCertRepo.Setup(r => r.GetAllAsync()).ReturnsAsync([stored]);

        var recorded = await _jim.Certificates.RecordMissingFingerprintsAsync();

        Assert.That(recorded, Is.Zero);
    }

    [Test]
    public async Task RecordMissingFingerprintsAsync_FingerprintAlreadyRecorded_LeavesItAloneAsync()
    {
        var stored = StoredUploaded(_certificate.RawData);
        stored.FingerprintSha256 = CertificateFingerprint.Sha256(_certificate);
        _mockCertRepo.Setup(r => r.GetAllAsync()).ReturnsAsync([stored]);

        var recorded = await _jim.Certificates.RecordMissingFingerprintsAsync();

        Assert.That(recorded, Is.Zero);
        _mockCertRepo.Verify(r => r.SetFingerprintSha256Async(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task RecordMissingFingerprintsAsync_EmptyStore_RecordsNothingAsync()
    {
        _mockCertRepo.Setup(r => r.GetAllAsync()).ReturnsAsync([]);

        Assert.That(await _jim.Certificates.RecordMissingFingerprintsAsync(), Is.Zero);
    }

    private TrustedCertificate StoredUploaded(byte[] data) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Contoso Root CA",
        Thumbprint = _certificate.Thumbprint,
        SourceType = CertificateSourceType.Uploaded,
        CertificateData = data
    };

    private TrustedCertificate StoredFromFile(string path) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Contoso Root CA",
        Thumbprint = _certificate.Thumbprint,
        SourceType = CertificateSourceType.FilePath,
        FilePath = path
    };

    private string WriteTemporaryFile(byte[] data)
    {
        var path = Path.Combine(Path.GetTempPath(), $"jim-fingerprint-{Guid.NewGuid():N}.cer");
        File.WriteAllBytes(path, data);
        _temporaryFiles.Add(path);
        return path;
    }
}
