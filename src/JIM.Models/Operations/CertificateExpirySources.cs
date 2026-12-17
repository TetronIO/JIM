// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;

namespace JIM.Models.Operations;

/// <summary>
/// Where to find the certificates JIM watches for expiry, and the installer command to renew them with.
/// </summary>
/// <param name="WebServerCertificatePath">The PEM file the web container serves HTTPS with, or null where JIM does not serve HTTPS itself.</param>
/// <param name="DatabaseRootCertificatePath">JIM_DB_SSL_ROOT_CERT: the certificate authority JIM checks the database's certificate against, or null.</param>
/// <param name="SetupCommand">JIM_SETUP_COMMAND: the command that runs the installer on this installation's server, or null.</param>
public sealed record CertificateExpirySources(string? WebServerCertificatePath, string? DatabaseRootCertificatePath, string? SetupCommand)
{
    /// <summary>
    /// The database and installer settings from the environment, with the web container's certificate where the caller
    /// serves one.
    /// </summary>
    public static CertificateExpirySources FromEnvironment(string? webServerCertificatePath) => new(
        webServerCertificatePath,
        Environment.GetEnvironmentVariable(Constants.Config.DatabaseSslRootCertificate),
        Environment.GetEnvironmentVariable(Constants.Config.SetupCommand));
}
