// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Security.Cryptography.X509Certificates;

namespace JIM.Models.Operations;

/// <summary>
/// What reading the database server's certificate found: the certificate, that the connection does not use TLS, or why
/// it could not be read.
/// </summary>
public sealed class DatabaseServerCertificateReading
{
    private DatabaseServerCertificateReading(string location, X509Certificate2? certificate, bool notEncrypted, string? error)
    {
        Location = location;
        Certificate = certificate;
        NotEncrypted = notEncrypted;
        Error = error;
    }

    /// <summary>
    /// The database server's host and port.
    /// </summary>
    public string Location { get; }

    /// <summary>
    /// The certificate the server presented, or null.
    /// </summary>
    public X509Certificate2? Certificate { get; }

    /// <summary>
    /// Whether JIM's connection to the database is not encrypted, so there is no certificate to watch.
    /// </summary>
    public bool NotEncrypted { get; }

    /// <summary>
    /// Why the certificate could not be read, or null.
    /// </summary>
    public string? Error { get; }

    public static DatabaseServerCertificateReading Read(string location, X509Certificate2 certificate) => new(location, certificate, false, null);

    public static DatabaseServerCertificateReading NotUsingTls(string location) => new(location, null, true, null);

    public static DatabaseServerCertificateReading Failed(string location, string error) => new(location, null, false, error);
}
