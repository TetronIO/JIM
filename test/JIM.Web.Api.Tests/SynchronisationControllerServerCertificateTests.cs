// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using JIM.Application;
using JIM.Application.Expressions;
using JIM.Application.Interfaces;
using JIM.Connectors;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Connectors;
using JIM.Models.Core;
using JIM.Models.Interfaces;
using JIM.Models.Security;
using JIM.Models.Staging;
using JIM.Utilities;
using JIM.Web.Controllers.Api;
using JIM.Web.Models.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

/// <summary>
/// Covers the two server-certificate endpoints on SynchronisationController: reading what a Connected System's
/// server presents, and trusting it. Both take a Connected System rather than a host and port, and reading stores
/// nothing.
/// </summary>
[TestFixture]
public class SynchronisationControllerServerCertificateTests
{
    private const int ConnectedSystemId = 42;

    private Mock<IRepository> _mockRepository = null!;
    private Mock<IConnectedSystemRepository> _mockConnectedSystemRepo = null!;
    private Mock<IActivityRepository> _mockActivityRepo = null!;
    private Mock<IApiKeyRepository> _mockApiKeyRepo = null!;
    private Mock<ITrustedCertificateRepository> _mockCertRepo = null!;
    private Mock<IServerCertificateReader> _mockReader = null!;
    private JimApplication _application = null!;
    private SynchronisationController _controller = null!;
    private PresentedServerCertificate _leaf = null!;

    [SetUp]
    public void SetUp()
    {
        _mockRepository = new Mock<IRepository>();
        _mockConnectedSystemRepo = new Mock<IConnectedSystemRepository>();
        _mockActivityRepo = new Mock<IActivityRepository>();
        _mockApiKeyRepo = new Mock<IApiKeyRepository>();
        _mockCertRepo = new Mock<ITrustedCertificateRepository>();
        _mockReader = new Mock<IServerCertificateReader>();

        _mockRepository.Setup(r => r.ConnectedSystems).Returns(_mockConnectedSystemRepo.Object);
        _mockRepository.Setup(r => r.Activity).Returns(_mockActivityRepo.Object);
        _mockRepository.Setup(r => r.ApiKeys).Returns(_mockApiKeyRepo.Object);
        _mockRepository.Setup(r => r.TrustedCertificates).Returns(_mockCertRepo.Object);

        _mockActivityRepo.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);
        _mockActivityRepo.Setup(r => r.UpdateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);
        _mockCertRepo.Setup(r => r.GetEnabledAsync()).ReturnsAsync(new List<TrustedCertificate>());
        _mockCertRepo.Setup(r => r.ExistsByThumbprintAsync(It.IsAny<string>())).ReturnsAsync(false);
        _mockCertRepo.Setup(r => r.CreateAsync(It.IsAny<TrustedCertificate>())).ReturnsAsync((TrustedCertificate c) => c);

        _application = new JimApplication(_mockRepository.Object);
        _application.Certificates.ServerCertificateReader = _mockReader.Object;
        _application.Certificates.ConnectorFactory = new StubConnectorFactory();

        _controller = new SynchronisationController(
            new Mock<ILogger<SynchronisationController>>().Object,
            _application,
            new DynamicExpressoEvaluator(),
            new Mock<ICredentialProtectionService>().Object);

        // API-key authentication context, so the audit Activity has an initiator, as it does in production.
        var apiKeyId = Guid.NewGuid();
        _mockApiKeyRepo.Setup(r => r.GetByIdAsync(apiKeyId)).ReturnsAsync(new ApiKey { Id = apiKeyId, Name = "TestApiKey" });

        var identity = new ClaimsIdentity(
        [
            new Claim("auth_method", "api_key"),
            new Claim(ClaimTypes.NameIdentifier, apiKeyId.ToString()),
            new Claim(ClaimTypes.Name, "TestApiKey")
        ], "ApiKey");

        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
        };

        GenerateCertificate();
        GivenTheConnectedSystemExists();
        GivenTheServerPresentsItsCertificate();
    }

    [TearDown]
    public void TearDown()
    {
        _application?.Dispose();
    }

    #region Reading

    [Test]
    public async Task GetServerCertificateAsync_ReturnsWhatTheServerIsPresentingAsync()
    {
        var result = await _controller.GetServerCertificateAsync(ConnectedSystemId) as OkObjectResult;

        Assert.That(result, Is.Not.Null);
        var response = result!.Value as ServerCertificateResponse;
        Assert.That(response, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response!.Certificate.Thumbprint, Is.EqualTo(_leaf.Thumbprint));
            Assert.That(response!.ReadAt, Is.Not.EqualTo(default(DateTime)));
        }
        _mockCertRepo.Verify(r => r.CreateAsync(It.IsAny<TrustedCertificate>()), Times.Never);
    }

    [Test]
    public async Task GetServerCertificateAsync_ReturnsTheChainWithWhereEachCertificateCameFromAsync()
    {
        // Surface parity with the portal's chain listing (#1914): a script choosing what to trust needs the same view.
        var reading = ReadingOf(_leaf);
        reading.Diagnostic.Chain =
        [
            new ServerCertificateChainElement { Subject = _leaf.Subject, Thumbprint = _leaf.Thumbprint, Source = ServerCertificateChainElementSource.SentByServer },
            new ServerCertificateChainElement { Subject = "CN=Corp Root CA", Thumbprint = "CC", IsSelfSigned = true, Source = ServerCertificateChainElementSource.Downloaded, DownloadedFrom = "http://pki.corp.local/root.crt" }
        ];
        reading.Diagnostic.RootThumbprint = "CC";
        GivenTheServerPresents(reading);

        var result = await _controller.GetServerCertificateAsync(ConnectedSystemId) as OkObjectResult;

        var response = (ServerCertificateResponse)result!.Value!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Certificate.RootThumbprint, Is.EqualTo("CC"));
            Assert.That(response.Certificate.Chain.Select(e => e.Source), Is.EqualTo(new[] { ServerCertificateChainElementSource.SentByServer, ServerCertificateChainElementSource.Downloaded }));
            Assert.That(response.Certificate.Chain[1].DownloadedFrom, Is.EqualTo("http://pki.corp.local/root.crt"));
        }
    }

    [Test]
    public async Task GetServerCertificateAsync_WithAnUnknownConnectedSystem_ReturnsNotFoundAsync()
    {
        _mockConnectedSystemRepo
            .Setup(r => r.GetConnectedSystemCoreAsync(ConnectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync((ConnectedSystem?)null);

        var result = await _controller.GetServerCertificateAsync(ConnectedSystemId);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task GetServerCertificateAsync_WhenTheServerCannotBeReached_ReturnsBadGatewayAsync()
    {
        _mockReader
            .Setup(r => r.Read(It.IsAny<SecureEndpoint>(), It.IsAny<IReadOnlyCollection<X509Certificate2>>()))
            .Returns((ServerCertificateReading?)null);

        var result = await _controller.GetServerCertificateAsync(ConnectedSystemId) as ObjectResult;

        Assert.That(result, Is.Not.Null);
        Assert.That(result!.StatusCode, Is.EqualTo(StatusCodes.Status502BadGateway));
    }

    [Test]
    public async Task GetServerCertificateAsync_WhenTheSystemMakesNoEncryptedConnection_ReturnsBadRequestAsync()
    {
        GivenTheConnectedSystemExists(StubConnector.PlainConnectorName);

        var result = await _controller.GetServerCertificateAsync(ConnectedSystemId);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
    }

    /// <summary>
    /// The endpoint an administrator is configuring is not in the database, because JIM does not save settings that
    /// fail validation and a certificate it does not trust is a validation failure. The POST carries what is on
    /// screen so the certificate they are shown is the one blocking them.
    /// </summary>
    [Test]
    public async Task ReadServerCertificateAsync_WithSettingsThatHaveNotBeenSaved_ReadsTheEndpointOnScreenAsync()
    {
        GivenTheConnectedSystemExists(baseUrl: "https://old.corp.local/scim/v2");
        SecureEndpoint? probed = null;
        _mockReader
            .Setup(r => r.Read(It.IsAny<SecureEndpoint>(), It.IsAny<IReadOnlyCollection<X509Certificate2>>()))
            .Callback((SecureEndpoint endpoint, IReadOnlyCollection<X509Certificate2> _) => probed = endpoint)
            .Returns((ServerCertificateReading?)null);

        await _controller.ReadServerCertificateAsync(ConnectedSystemId, new ReadServerCertificateRequest
        {
            SettingValues = new Dictionary<int, ConnectedSystemSettingValueUpdate>
            {
                { 1, new ConnectedSystemSettingValueUpdate { StringValue = "https://hr.corp.local:8443/scim/v2" } }
            }
        });

        Assert.That(probed, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(probed!.Host, Is.EqualTo("hr.corp.local"));
            Assert.That(probed!.Port, Is.EqualTo(8443));
        }
    }

    #endregion

    #region Trusting

    [Test]
    public async Task TrustServerCertificateAsync_WithTheThumbprintTheAdministratorConfirmed_ReturnsCreatedAsync()
    {
        var result = await _controller.TrustServerCertificateAsync(ConnectedSystemId, new TrustServerCertificateRequest { Thumbprint = _leaf.Thumbprint }) as ObjectResult;

        Assert.That(result, Is.Not.Null);
        Assert.That(result!.StatusCode, Is.EqualTo(StatusCodes.Status201Created));
        var response = result!.Value as TrustServerCertificateResponse;
        Assert.That(response, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response!.Outcome, Is.EqualTo(ServerCertificateTrustOutcome.Trusted));
            Assert.That(response!.Certificate, Is.Not.Null);
        }
    }

    [Test]
    public async Task TrustServerCertificateAsync_WhenTheServerIsPresentingSomethingElse_ReturnsConflictWithBothThumbprintsAsync()
    {
        var result = await _controller.TrustServerCertificateAsync(ConnectedSystemId, new TrustServerCertificateRequest { Thumbprint = "0123456789ABCDEF0123456789ABCDEF01234567" }) as ConflictObjectResult;

        Assert.That(result, Is.Not.Null);
        var response = result!.Value as TrustServerCertificateResponse;
        Assert.That(response, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response!.Outcome, Is.EqualTo(ServerCertificateTrustOutcome.ThumbprintMismatch));
            Assert.That(response!.ExpectedThumbprint, Is.EqualTo("0123456789ABCDEF0123456789ABCDEF01234567"));
            Assert.That(response!.PresentedThumbprint, Is.EqualTo(_leaf.Thumbprint));
        }
        _mockCertRepo.Verify(r => r.CreateAsync(It.IsAny<TrustedCertificate>()), Times.Never);
    }

    [Test]
    public async Task TrustServerCertificateAsync_WithoutAThumbprint_ReturnsBadRequestAsync()
    {
        var result = await _controller.TrustServerCertificateAsync(ConnectedSystemId, new TrustServerCertificateRequest { Thumbprint = "  " });

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockReader.Verify(r => r.Read(It.IsAny<SecureEndpoint>(), It.IsAny<IReadOnlyCollection<X509Certificate2>>()), Times.Never);
    }

    [Test]
    public async Task TrustServerCertificateAsync_WithTheSha256FingerprintTheAdministratorConfirmed_ReturnsCreatedAsync()
    {
        var result = await _controller.TrustServerCertificateAsync(ConnectedSystemId,
            new TrustServerCertificateRequest { FingerprintSha256 = CertificateFingerprint.Sha256(_leaf.Data) }) as ObjectResult;

        Assert.That(result, Is.Not.Null);
        var response = result!.Value as TrustServerCertificateResponse;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.StatusCode, Is.EqualTo(StatusCodes.Status201Created));
            Assert.That(response!.Outcome, Is.EqualTo(ServerCertificateTrustOutcome.Trusted));
            Assert.That(response!.Certificate!.FingerprintSha256, Is.EqualTo(CertificateFingerprint.Sha256(_leaf.Data)));
        }
    }

    [Test]
    public async Task TrustServerCertificateAsync_WhenTheServerIsPresentingSomethingElseThanTheSha256Named_ReturnsConflictWithBothFingerprintsAsync()
    {
        var named = new string('A', 64);

        var result = await _controller.TrustServerCertificateAsync(ConnectedSystemId, new TrustServerCertificateRequest { FingerprintSha256 = named }) as ConflictObjectResult;

        Assert.That(result, Is.Not.Null);
        var response = (TrustServerCertificateResponse)result!.Value!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(ServerCertificateTrustOutcome.ThumbprintMismatch));
            Assert.That(response.ExpectedFingerprintSha256, Is.EqualTo(named));
            Assert.That(response.ExpectedThumbprint, Is.Null);
            Assert.That(response.PresentedFingerprintSha256, Is.EqualTo(CertificateFingerprint.Sha256(_leaf.Data)));
            Assert.That(response.PresentedThumbprint, Is.EqualTo(_leaf.Thumbprint));
        }
        _mockCertRepo.Verify(r => r.CreateAsync(It.IsAny<TrustedCertificate>()), Times.Never);
    }

    [Test]
    public async Task TrustServerCertificateAsync_WithBothAThumbprintAndASha256Fingerprint_ReturnsBadRequestAsync()
    {
        var result = await _controller.TrustServerCertificateAsync(ConnectedSystemId,
            new TrustServerCertificateRequest { Thumbprint = _leaf.Thumbprint, FingerprintSha256 = CertificateFingerprint.Sha256(_leaf.Data) });

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockReader.Verify(r => r.Read(It.IsAny<SecureEndpoint>(), It.IsAny<IReadOnlyCollection<X509Certificate2>>()), Times.Never);
    }

    [Test]
    public async Task TrustServerCertificateAsync_WithASha256FingerprintThatIsNotOne_ReturnsBadRequestAsync()
    {
        var result = await _controller.TrustServerCertificateAsync(ConnectedSystemId,
            new TrustServerCertificateRequest { FingerprintSha256 = _leaf.Thumbprint });

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockReader.Verify(r => r.Read(It.IsAny<SecureEndpoint>(), It.IsAny<IReadOnlyCollection<X509Certificate2>>()), Times.Never);
    }

    [Test]
    public async Task TrustServerCertificateAsync_WithAnUnknownConnectedSystem_ReturnsNotFoundAsync()
    {
        _mockConnectedSystemRepo
            .Setup(r => r.GetConnectedSystemCoreAsync(ConnectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync((ConnectedSystem?)null);

        var result = await _controller.TrustServerCertificateAsync(ConnectedSystemId, new TrustServerCertificateRequest { Thumbprint = _leaf.Thumbprint });

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task TrustServerCertificateAsync_WhenTheConnectionNeedsARootAndSomethingElseIsChosen_ReturnsBadRequestAndTrustsNothingAsync()
    {
        GivenTheConnectedSystemExists(StubConnector.RootOnlyConnectorName);
        GivenTheServerPresentsItsCertificate();

        var result = await _controller.TrustServerCertificateAsync(ConnectedSystemId, new TrustServerCertificateRequest { Thumbprint = _leaf.Thumbprint }) as BadRequestObjectResult;

        Assert.That(result, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(((TrustServerCertificateResponse)result!.Value!).Outcome, Is.EqualTo(ServerCertificateTrustOutcome.RootRequired));
            _mockCertRepo.Verify(r => r.CreateAsync(It.IsAny<TrustedCertificate>()), Times.Never);
        }
    }

    [Test]
    public async Task TrustServerCertificateAsync_WhenACertificateAuthorityInTheChainCannotBeReliedOn_ReturnsBadRequestAndTrustsNothingAsync()
    {
        var reading = ReadingOf(_leaf);
        reading.Diagnostic.FailureReason = ServerCertificateFailureReason.InvalidChain;
        reading.Diagnostic.Remediation = "Corp Issuing CA expired on 1 Jan 2026.";
        GivenTheServerPresents(reading);

        var result = await _controller.TrustServerCertificateAsync(ConnectedSystemId, new TrustServerCertificateRequest { Thumbprint = _leaf.Thumbprint }) as BadRequestObjectResult;

        Assert.That(result, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(((TrustServerCertificateResponse)result!.Value!).Outcome, Is.EqualTo(ServerCertificateTrustOutcome.InvalidChain));
            _mockCertRepo.Verify(r => r.CreateAsync(It.IsAny<TrustedCertificate>()), Times.Never);
        }
    }

    [Test]
    public async Task TrustServerCertificateAsync_WithARootAboveAnIntermediateJimDownloaded_ReportsTheIntermediateWasStoredTooAsync()
    {
        var intermediate = Describe("CN=Corp Issuing CA", ServerCertificateChainElementSource.Downloaded);
        var root = Describe("CN=Corp Root CA", ServerCertificateChainElementSource.Downloaded);
        GivenTheServerPresents(new ServerCertificateReading
        {
            Diagnostic = ReadingOf(_leaf).Diagnostic,
            Chain = new PresentedServerCertificateChain { Host = "hr.corp.local", Port = 443, ReadAt = DateTime.UtcNow, Leaf = _leaf, Intermediates = [intermediate], Root = root }
        });

        var result = await _controller.TrustServerCertificateAsync(ConnectedSystemId, new TrustServerCertificateRequest { Thumbprint = root.Thumbprint }) as ObjectResult;

        var response = (TrustServerCertificateResponse)result!.Value!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Status201Created));
            Assert.That(response.Certificate!.Thumbprint, Is.EqualTo(root.Thumbprint));
            Assert.That(response.StoredIntermediates.Select(c => c.Thumbprint), Is.EqualTo(new[] { intermediate.Thumbprint }));
        }
    }

    [Test]
    public async Task TrustServerCertificateAsync_WhenTheCertificateIsAlreadyTrusted_ReturnsOkAsync()
    {
        _mockCertRepo.Setup(r => r.ExistsByThumbprintAsync(_leaf.Thumbprint)).ReturnsAsync(true);
        _mockCertRepo.Setup(r => r.GetByThumbprintAsync(_leaf.Thumbprint))
            .ReturnsAsync(new TrustedCertificate { Id = Guid.NewGuid(), Name = "Leaf", Thumbprint = _leaf.Thumbprint, TrustedFor = CertificateTrustPurpose.Connectors });

        var result = await _controller.TrustServerCertificateAsync(ConnectedSystemId, new TrustServerCertificateRequest { Thumbprint = _leaf.Thumbprint }) as OkObjectResult;

        Assert.That(result, Is.Not.Null);
        var response = result!.Value as TrustServerCertificateResponse;
        Assert.That(response!.Outcome, Is.EqualTo(ServerCertificateTrustOutcome.AlreadyTrusted));
    }

    #endregion

    #region Arrangement

    private void GenerateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=hr.corp.local, O=Corp", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

        _leaf = new PresentedServerCertificate
        {
            Thumbprint = certificate.Thumbprint,
            Subject = certificate.Subject,
            Issuer = certificate.Issuer,
            ValidFrom = certificate.NotBefore.ToUniversalTime(),
            ValidTo = certificate.NotAfter.ToUniversalTime(),
            Data = certificate.Export(X509ContentType.Cert)
        };
    }

    private void GivenTheConnectedSystemExists(string connectorName = StubConnector.SecureConnectorName, string baseUrl = "https://hr.corp.local/scim/v2")
    {
        var connectedSystem = new ConnectedSystem
        {
            Id = ConnectedSystemId,
            Name = "HR Cloud",
            ConnectorDefinition = new ConnectorDefinition { Id = 1, Name = connectorName },
            SettingValues =
            [
                new ConnectedSystemSettingValue
                {
                    Setting = new ConnectorDefinitionSetting { Id = 1, Name = StubConnector.SettingBaseUrl },
                    StringValue = baseUrl
                }
            ]
        };

        _mockConnectedSystemRepo
            .Setup(r => r.GetConnectedSystemCoreAsync(ConnectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
    }

    private void GivenTheServerPresentsItsCertificate() => GivenTheServerPresents(ReadingOf(_leaf));

    private void GivenTheServerPresents(ServerCertificateReading reading)
    {
        _mockReader
            .Setup(r => r.Read(It.IsAny<SecureEndpoint>(), It.IsAny<IReadOnlyCollection<X509Certificate2>>()))
            .Returns(reading);
    }

    private static PresentedServerCertificate Describe(string subject, ServerCertificateChainElementSource source)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));

        return new PresentedServerCertificate
        {
            Thumbprint = certificate.Thumbprint,
            Subject = certificate.Subject,
            Issuer = certificate.Issuer,
            ValidFrom = certificate.NotBefore.ToUniversalTime(),
            ValidTo = certificate.NotAfter.ToUniversalTime(),
            Data = certificate.Export(X509ContentType.Cert),
            Source = source,
            DownloadedFrom = source == ServerCertificateChainElementSource.Downloaded ? "http://pki.corp.local/aia/ca.crt" : null
        };
    }

    private static ServerCertificateReading ReadingOf(PresentedServerCertificate leaf)
    {
        return new ServerCertificateReading
        {
            Diagnostic = new ServerCertificateDiagnostic
            {
                Host = "hr.corp.local",
                Port = 443,
                Subject = leaf.Subject,
                Issuer = leaf.Issuer,
                Thumbprint = leaf.Thumbprint,
                IsSelfSigned = true,
                FailureReason = ServerCertificateFailureReason.UntrustedIssuer
            },
            Chain = new PresentedServerCertificateChain
            {
                Host = "hr.corp.local",
                Port = 443,
                ReadAt = DateTime.UtcNow,
                IsSelfSigned = true,
                Leaf = leaf
            }
        };
    }

    private class StubConnectorFactory : IConnectorFactory
    {
        public IConnector Create(string connectorName, ICredentialProtection? credentialProtection = null, ICertificateProvider? certificateProvider = null)
        {
            return connectorName switch
            {
                StubConnector.PlainConnectorName => new StubPlainConnector(),
                StubConnector.RootOnlyConnectorName => new StubConnector(trustAnchorMustBeRoot: true),
                _ => new StubConnector()
            };
        }
    }

    private class StubConnector(bool trustAnchorMustBeRoot = false) : IConnector, IConnectorSecureEndpoint
    {
        public string Identifier => "test.connector";
        public const string SecureConnectorName = "Stub Secure Connector";
        public const string PlainConnectorName = "Stub Plain Connector";
        public const string RootOnlyConnectorName = "Stub Root-Only Connector";
        public const string SettingBaseUrl = "Base URL";

        public string Name => trustAnchorMustBeRoot ? RootOnlyConnectorName : SecureConnectorName;

        public string? Description => null;

        public string? Url => null;

        public SecureEndpoint? ResolveSecureEndpoint(List<ConnectedSystemSettingValue> settingValues)
        {
            var baseUrl = settingValues.SingleOrDefault(s => s.Setting.Name == SettingBaseUrl)?.StringValue;
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                return null;

            return new SecureEndpoint(uri.Host, uri.IsDefaultPort ? 443 : uri.Port, TimeSpan.FromSeconds(10), "test server", "HTTPS",
                TrustAnchorMustBeRoot: trustAnchorMustBeRoot);
        }
    }

    /// <summary>
    /// A connector that never makes an encrypted connection, and so does not implement
    /// <see cref="IConnectorSecureEndpoint"/> at all.
    /// </summary>
    private class StubPlainConnector : IConnector
    {
        public string Identifier => "test.connector";
        public string Name => StubConnector.PlainConnectorName;

        public string? Description => null;

        public string? Url => null;
    }

    #endregion
}
