// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Npgsql;

namespace JIM.PostgresData;

/// <summary>
/// How JIM's own connection to its database is protected: the TLS mode, and the certificate authority it verifies the
/// database's certificate against (#3240).
/// </summary>
public sealed record DatabaseTransportSecuritySettings(SslMode Mode, string? RootCertificate)
{
    /// <summary>
    /// Whether the connection is encrypted and the database's certificate is checked, so an impostor cannot stand in for
    /// it. Only VerifyCA and VerifyFull do both; Require encrypts but trusts any certificate.
    /// </summary>
    public bool IsVerified => Mode is SslMode.VerifyCA or SslMode.VerifyFull;
}
