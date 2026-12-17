// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using JIM.PostgresData;
using NUnit.Framework;

namespace JIM.Worker.Tests.Repositories;

/// <summary>
/// The probe speaks PostgreSQL's TLS negotiation to a stand-in server: the SSLRequest packet, the one-byte answer, then a
/// TLS handshake. A real server is not needed to prove the exchange; the database TLS deployment test proves it against
/// PostgreSQL itself.
/// </summary>
[TestFixture]
public class DatabaseServerCertificateProbeTests
{
    [Test]
    public async Task ReadAsync_ServerAcceptsTls_ReturnsItsCertificateAsync()
    {
        using var certificate = CreateServerCertificate();
        using var listener = Listen();
        var server = ServeOnceAsync(listener, accept: true, certificate);

        var reading = await DatabaseServerCertificateProbe.ReadAsync("127.0.0.1", Port(listener), TimeSpan.FromSeconds(10), CancellationToken.None);
        await server;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.Error, Is.Null);
            Assert.That(reading.NotEncrypted, Is.False);
            Assert.That(reading.Certificate, Is.Not.Null);
            Assert.That(reading.Certificate!.Thumbprint, Is.EqualTo(certificate.Thumbprint));
            Assert.That(reading.Location, Is.EqualTo($"127.0.0.1:{Port(listener)}"));
        }
    }

    [Test]
    public async Task ReadAsync_ServerRefusesTls_ReportsNotEncryptedAsync()
    {
        using var listener = Listen();
        var server = ServeOnceAsync(listener, accept: false, certificate: null);

        var reading = await DatabaseServerCertificateProbe.ReadAsync("127.0.0.1", Port(listener), TimeSpan.FromSeconds(10), CancellationToken.None);
        await server;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.NotEncrypted, Is.True);
            Assert.That(reading.Certificate, Is.Null);
            Assert.That(reading.Error, Is.Null);
        }
    }

    [Test]
    public async Task ReadAsync_NothingListening_ReportsWhyAsync()
    {
        int port;
        using (var listener = Listen())
            port = Port(listener);

        var reading = await DatabaseServerCertificateProbe.ReadAsync("127.0.0.1", port, TimeSpan.FromSeconds(10), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.Certificate, Is.Null);
            Assert.That(reading.NotEncrypted, Is.False);
            Assert.That(reading.Error, Is.Not.Null.And.Not.Empty);
        }
    }

    [TestCase("jim.database", 5432, "jim.database", 5432)]
    [TestCase("pg.example.org:6432", 5432, "pg.example.org", 6432)]
    [TestCase("primary.example.org,standby.example.org", 5433, "primary.example.org", 5433)]
    [TestCase("[::1]:6000", 5432, "::1", 6000)]
    [TestCase("::1", 5432, "::1", 5432)]
    public void FirstEndpoint_ConnectionStringHost_ReturnsTheFirstServer(string host, int port, string expectedHost, int expectedPort)
    {
        var (resolvedHost, resolvedPort) = DatabaseServerCertificateProbe.FirstEndpoint(host, port);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolvedHost, Is.EqualTo(expectedHost));
            Assert.That(resolvedPort, Is.EqualTo(expectedPort));
        }
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    /// <summary>
    /// Answers one connection as PostgreSQL does: reads the 8-byte SSLRequest, checks its code, answers S or N, and on S
    /// completes a TLS handshake.
    /// </summary>
    private static async Task ServeOnceAsync(TcpListener listener, bool accept, X509Certificate2? certificate)
    {
        using var client = await listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var request = new byte[8];
        await stream.ReadExactlyAsync(request);
        Assert.That(BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(0, 4)), Is.EqualTo(8));
        Assert.That(BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(4, 4)), Is.EqualTo(80877103));

        await stream.WriteAsync(new[] { (byte)(accept ? 'S' : 'N') });
        if (!accept)
            return;

        await using var tls = new SslStream(stream, leaveInnerStreamOpen: false);
        await tls.AuthenticateAsServerAsync(certificate!);

        // The probe closes once it has the certificate; wait for that rather than closing first.
        var buffer = new byte[1];
        try
        {
            _ = await tls.ReadAtLeastAsync(buffer, 1, throwOnEndOfStream: false);
        }
        catch (IOException)
        {
            // The probe closed the connection without a TLS close notification.
        }
    }

    private static X509Certificate2 CreateServerCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=jim.database", key, HashAlgorithmName.SHA256);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        // SslStream on Linux needs the key in an exportable form it can hand to OpenSSL.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
    }
}
