// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Security.Cryptography.X509Certificates;

namespace JIM.Connectors.Sql.Providers;

/// <summary>
/// The discrete Connectivity settings an administrator supplies, from which a provider builds its own
/// connection string. JIM never asks for a connection string directly: hand-written strings hide
/// credentials in plain text and let a deployment quietly disable encryption.
/// <para>
/// <see cref="ToString"/> is overridden to redact the password. A record's generated ToString would
/// otherwise print every member, and this type is exactly the sort of thing that ends up interpolated
/// into an exception message or a debug log line.
/// </para>
/// </summary>
internal sealed record SqlConnectionSettings
{
    /// <summary>
    /// Host name or address of the database server.
    /// </summary>
    internal required string Host { get; init; }

    /// <summary>
    /// Listener port. Null means the provider's default for the chosen transport.
    /// </summary>
    internal int? Port { get; init; }

    /// <summary>
    /// The database (initial catalog) to connect to. Used by SQL Server and PostgreSQL.
    /// </summary>
    internal string? DatabaseName { get; init; }

    /// <summary>
    /// The Oracle service name. Mutually exclusive with <see cref="Sid"/>.
    /// </summary>
    internal string? ServiceName { get; init; }

    /// <summary>
    /// The Oracle System Identifier, for estates that still address databases that way.
    /// </summary>
    internal string? Sid { get; init; }

    internal string? Username { get; init; }

    /// <summary>
    /// Held only long enough to build a connection string. Persisted encrypted, never logged.
    /// </summary>
    internal string? Password { get; init; }

    /// <summary>
    /// How the connection is protected in transit. Where that is TLS, server certificate trust is
    /// resolved against the operating system bundle plus Admin &gt; Certificates; there is deliberately
    /// no blanket trust-server-certificate option.
    /// </summary>
    internal SqlConnectionEncryption Encryption { get; init; }

    internal int? ConnectionTimeoutSeconds { get; init; }

    /// <summary>
    /// The time zone a zoneless date and time column records its values in, as the administrator
    /// declared it in the Database Time Zone setting.
    /// <para>
    /// A connection setting rather than only an interpretation rule applied afterwards, because one
    /// dialect converts before JIM ever sees a value: Oracle returns a <c>TIMESTAMP WITH LOCAL TIME
    /// ZONE</c> column in the <i>session's</i> time zone, so the session has to be pinned to this zone
    /// as the connection opens or the reading depends on which host the Worker ran on. See
    /// <see cref="OracleProvider.ConfigureOpenedConnection"/>.
    /// </para>
    /// <para>
    /// UTC by default, matching the setting's own default and the one zone that needs no interpreting.
    /// </para>
    /// </summary>
    internal TimeZoneInfo DatabaseTimeZone { get; init; } = TimeZoneInfo.Utc;

    /// <summary>
    /// What this connection may accept in addition to whatever the operating system's bundle already
    /// vouches for: a file holding the server's own certificate where the provider matches that exactly,
    /// or a wallet folder holding a trusted root and the intermediates beneath it where the provider
    /// declares <see cref="ISqlProvider.TrustAnchorMustBeRoot"/>. Null on every ordinary connection.
    /// <para>
    /// Set only after a TLS connection has been refused, and only for a chain JIM's own certificate store
    /// vouches for, so it can never widen trust beyond what an administrator added in Admin &gt; Certificates.
    /// </para>
    /// </summary>
    internal string? PinnedTrustPath { get; init; }

    /// <summary>
    /// The JIM certificate store's enabled certificates, for a provider that validates the server's certificate through
    /// JIM as the connection opens (<see cref="ISqlProvider.ValidatesCertificatesThroughJim"/>). Empty for every other.
    /// They have to outlive the connection: cancelling a statement opens another, which validates again.
    /// </summary>
    internal IReadOnlyList<X509Certificate2> TrustedCertificates { get; init; } = [];

    public override string ToString()
    {
        return $"{nameof(SqlConnectionSettings)} {{ Host = {Host}, Port = {Port?.ToString() ?? "(default)"}, DatabaseName = {DatabaseName}, ServiceName = {ServiceName}, Sid = {Sid}, Username = {Username}, Password = (redacted), Encryption = {Encryption}, ConnectionTimeoutSeconds = {ConnectionTimeoutSeconds}, DatabaseTimeZone = {DatabaseTimeZone.Id}, PinnedTrustPath = {PinnedTrustPath} }}";
    }
}
