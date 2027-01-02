// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Connectors.Sql;

/// <summary>
/// The exchange a PostgreSQL client makes before a TLS handshake: an eight-byte SSLRequest, answered with one byte.
/// </summary>
internal static class PostgreSqlSslRequest
{
    /// <summary>
    /// The message: its own length, then the request code 80877103, both big-endian.
    /// </summary>
    internal static ReadOnlySpan<byte> Message => [0, 0, 0, 8, 0x04, 0xD2, 0x16, 0x2F];

    /// <summary>
    /// Asks the server for TLS.
    /// </summary>
    /// <returns>True where the handshake may begin; false where the server says it does not offer TLS.</returns>
    /// <exception cref="IOException">The far end closed the connection or is not a PostgreSQL server.</exception>
    internal static bool Negotiate(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        stream.Write(Message);
        stream.Flush();

        return stream.ReadByte() switch
        {
            'S' => true,
            'N' => false,
            -1 => throw new IOException("The server closed the connection instead of answering a PostgreSQL SSLRequest."),
            _ => throw new IOException("The server's answer to a PostgreSQL SSLRequest was not one PostgreSQL gives.")
        };
    }
}
