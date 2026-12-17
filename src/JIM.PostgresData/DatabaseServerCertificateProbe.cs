// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using JIM.Models.Operations;

namespace JIM.PostgresData;

/// <summary>
/// Reads the certificate a PostgreSQL server presents, by opening a connection of its own and stopping once the TLS
/// handshake is done. It sends no startup message, so no credentials and no database name ever cross it, and it
/// accepts whatever certificate is offered: it is reading the certificate, not trusting it. JIM's real connections
/// still check it as JIM_DB_SSL_MODE says.
/// </summary>
/// <remarks>
/// A separate connection rather than a hook into the driver's own handshake, because the driver's validation callback
/// is what enforces VerifyFull, and replacing it to observe the certificate would mean reimplementing that check. This
/// also reads the certificate of an organisation's own PostgreSQL server, which JIM has no file for.
/// </remarks>
public static class DatabaseServerCertificateProbe
{
    /// <summary>
    /// PostgreSQL's SSLRequest code: 1234 in the high 16 bits, 5679 in the low.
    /// </summary>
    private const int SslRequestCode = 80877103;

    /// <summary>
    /// Connects to the server, asks for TLS and returns the certificate it presents; or that the server does not offer
    /// TLS; or why neither could be found out.
    /// </summary>
    public static async Task<DatabaseServerCertificateReading> ReadAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var location = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, deadline.Token);
            var stream = client.GetStream();

            var request = new byte[8];
            BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(0, 4), request.Length);
            BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(4, 4), SslRequestCode);
            await stream.WriteAsync(request, deadline.Token);

            var answer = new byte[1];
            await stream.ReadExactlyAsync(answer, deadline.Token);
            if (answer[0] == (byte)'N')
                return DatabaseServerCertificateReading.NotUsingTls(location);
            if (answer[0] != (byte)'S')
                return DatabaseServerCertificateReading.Failed(location, $"The server answered the TLS request with an unexpected byte (0x{answer[0]:X2}); it may not be PostgreSQL.");

            await using var tls = new SslStream(stream, leaveInnerStreamOpen: false);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                // Reading, not trusting: see the class summary.
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            }, deadline.Token);

            return tls.RemoteCertificate is { } presented
                ? DatabaseServerCertificateReading.Read(location, new X509Certificate2(presented))
                : DatabaseServerCertificateReading.Failed(location, "The server completed the TLS handshake without presenting a certificate.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return DatabaseServerCertificateReading.Failed(location, $"The server did not answer within {timeout.TotalSeconds:0} seconds.");
        }
        catch (SocketException ex)
        {
            return DatabaseServerCertificateReading.Failed(location, ex.Message);
        }
        catch (IOException ex)
        {
            return DatabaseServerCertificateReading.Failed(location, ex.Message);
        }
        catch (AuthenticationException ex)
        {
            return DatabaseServerCertificateReading.Failed(location, ex.Message);
        }
    }

    /// <summary>
    /// The first server a connection string's Host names, and its port. Host can list several servers, separated by
    /// commas, each optionally with its own port ("host:port", or "[address]:port" for an IPv6 address); JIM connects to
    /// the first that answers, so the first is the one to read.
    /// </summary>
    public static (string Host, int Port) FirstEndpoint(string host, int defaultPort)
    {
        var first = host.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? host;

        if (first.StartsWith('['))
        {
            var close = first.IndexOf(']');
            if (close > 0)
            {
                var address = first[1..close];
                var rest = first[(close + 1)..];
                return rest.StartsWith(':') && int.TryParse(rest[1..], out var bracketedPort) ? (address, bracketedPort) : (address, defaultPort);
            }
        }

        // One colon is host:port; more than one is a bare IPv6 address.
        var colon = first.IndexOf(':');
        if (colon > 0 && colon == first.LastIndexOf(':') && int.TryParse(first[(colon + 1)..], out var port))
            return (first[..colon], port);

        return (first, defaultPort);
    }
}
