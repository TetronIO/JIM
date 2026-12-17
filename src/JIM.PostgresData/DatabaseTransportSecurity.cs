// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using Npgsql;
using Serilog;

namespace JIM.PostgresData;

/// <summary>
/// Reads and applies JIM_DB_SSL_MODE and JIM_DB_SSL_ROOT_CERT, the bootstrap settings for TLS on JIM's database
/// connection. They are environment variables because JIM needs them before it can reach the database that holds every
/// other setting.
/// </summary>
public static class DatabaseTransportSecurity
{
    /// <summary>
    /// The mode used when JIM_DB_SSL_MODE is not set. This is Npgsql's own default, and so what every installation used
    /// before the setting existed; changing it would break a working configuration on upgrade. It is deprecated, and
    /// becomes VerifyFull in JIM 2.0.
    /// </summary>
    public const SslMode DefaultMode = SslMode.Prefer;

    private static readonly SslMode[] Modes = [SslMode.Disable, SslMode.Allow, SslMode.Prefer, SslMode.Require, SslMode.VerifyCA, SslMode.VerifyFull];

    /// <summary>
    /// Validates the two settings. Anything that would leave the connection weaker than the administrator intended stops
    /// JIM with an error naming the setting, rather than falling back.
    /// </summary>
    /// <param name="mode">JIM_DB_SSL_MODE: one of the six mode names, in any case; unset or blank means <see cref="DefaultMode"/>.</param>
    /// <param name="rootCertificate">JIM_DB_SSL_ROOT_CERT: path to the PEM certificate authority that signs the database's certificate.</param>
    /// <param name="fileExists">Checks that the root certificate file exists; <see cref="File.Exists"/> outside tests.</param>
    public static DatabaseTransportSecuritySettings Parse(string? mode, string? rootCertificate, Func<string, bool> fileExists)
    {
        var sslMode = ParseMode(mode);

        if (string.IsNullOrWhiteSpace(rootCertificate))
            return new DatabaseTransportSecuritySettings(sslMode, null);

        rootCertificate = rootCertificate.Trim();
        var settings = new DatabaseTransportSecuritySettings(sslMode, rootCertificate);

        // Npgsql ignores a root certificate unless the mode verifies, so accepting one here would let an administrator
        // believe the connection is verified when it is not.
        if (!settings.IsVerified)
            throw new InvalidOperationException(
                $"{Constants.Config.DatabaseSslRootCertificate} is set, but {Constants.Config.DatabaseSslMode} is {sslMode}, which does not check the " +
                $"database's certificate. Set {Constants.Config.DatabaseSslMode} to VerifyFull (or VerifyCA), or remove {Constants.Config.DatabaseSslRootCertificate}.");

        if (!fileExists(rootCertificate))
            throw new InvalidOperationException(
                $"{Constants.Config.DatabaseSslRootCertificate} names '{rootCertificate}', which does not exist. Mount the database's certificate authority " +
                "certificate at that path, or correct the setting.");

        return settings;
    }

    /// <summary>Reads the two settings from the environment and validates them.</summary>
    public static DatabaseTransportSecuritySettings FromEnvironment() => Parse(
        Environment.GetEnvironmentVariable(Constants.Config.DatabaseSslMode),
        Environment.GetEnvironmentVariable(Constants.Config.DatabaseSslRootCertificate),
        File.Exists);

    /// <summary>
    /// Adds the settings to a connection string. The mode is always written, even when it is the default, so the
    /// connection's behaviour does not depend on the driver's default. The builder quotes values, so a path containing a
    /// semicolon cannot split the connection string.
    /// </summary>
    public static string AppendTo(string connectionString, DatabaseTransportSecuritySettings settings)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { SslMode = settings.Mode };
        if (settings.RootCertificate != null)
            builder.RootCertificate = settings.RootCertificate;
        return builder.ConnectionString;
    }

    /// <summary>
    /// The line each service logs at startup about its database connection: a warning when the connection is not
    /// verified, so the weaker configuration is visible rather than silent.
    /// </summary>
    public static (bool IsWarning, string Message) DescribeForLog(DatabaseTransportSecuritySettings settings)
    {
        if (settings.IsVerified)
            return (false, settings.RootCertificate == null
                ? $"Database connection: TLS required, certificate verified ({settings.Mode}) against the system's trusted certificate authorities."
                : $"Database connection: TLS required, certificate verified ({settings.Mode}) against {settings.RootCertificate}.");

        var what = settings.Mode switch
        {
            SslMode.Disable => "is not encrypted",
            SslMode.Require => "is encrypted, but the database's certificate is not checked",
            _ => "is encrypted only if the database offers TLS, and the database's certificate is not checked"
        };

        return (true,
            $"Database connection {what} ({Constants.Config.DatabaseSslMode} is {settings.Mode}). Set {Constants.Config.DatabaseSslMode} to VerifyFull, " +
            $"with {Constants.Config.DatabaseSslRootCertificate} if the database's certificate authority is not already trusted. " +
            $"When {Constants.Config.DatabaseSslMode} is not set, JIM 2.0 will use VerifyFull.");
    }

    /// <summary>
    /// Logs the database connection's transport security, as <see cref="DescribeForLog"/> describes it. Each service
    /// calls this once, after it has configured logging: the connection string is built before then, so logging it
    /// there would reach no log.
    /// </summary>
    public static void LogConfiguration()
    {
        var (isWarning, message) = DescribeForLog(FromEnvironment());
        if (isWarning)
            Log.Warning("{DatabaseTransportSecurity}", message);
        else
            Log.Information("{DatabaseTransportSecurity}", message);
    }

    private static SslMode ParseMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
            return DefaultMode;

        // Match names only: Enum.TryParse would also accept "3" or "Prefer, Require".
        var trimmed = mode.Trim();
        foreach (var candidate in Modes)
        {
            if (string.Equals(candidate.ToString(), trimmed, StringComparison.OrdinalIgnoreCase))
                return candidate;
        }

        throw new InvalidOperationException(
            $"{Constants.Config.DatabaseSslMode} is '{trimmed}', which is not a TLS mode JIM knows. Use one of: {string.Join(", ", Modes)}.");
    }
}
