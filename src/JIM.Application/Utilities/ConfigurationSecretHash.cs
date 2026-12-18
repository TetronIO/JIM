// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Security.Cryptography;
using System.Text;
using JIM.Models.Activities;

namespace JIM.Application.Utilities;

/// <summary>
/// The keyed hash that stands in for a secret value in configuration change history, so a change can be detected and
/// shown without the value being stored.
/// </summary>
/// <remarks>
/// A stored hash says which algorithm made it: <see cref="ConfigurationSecretHashAlgorithm.HmacSha256"/> is unmarked,
/// because every secret already in history is in that form, and any other algorithm is marked (for example
/// <c>hmac-sha384$</c>). Changing <see cref="CurrentAlgorithm"/> therefore leaves old history readable, but a secret's
/// first snapshot under the new algorithm will differ from its last under the old one and is reported as changed, since
/// without the value there is no way to tell. That is the safe direction for an audit trail, and is why the current
/// algorithm should change rarely, if ever.
/// </remarks>
public static class ConfigurationSecretHash
{
    /// <summary>
    /// The algorithm new snapshots hash secrets with.
    /// </summary>
    public const ConfigurationSecretHashAlgorithm CurrentAlgorithm = ConfigurationSecretHashAlgorithm.HmacSha256;

    private const string HmacSha384Marker = "hmac-sha384$";

    /// <summary>
    /// Hashes a secret's plaintext with <see cref="CurrentAlgorithm"/> under the instance's keyed-hash key.
    /// </summary>
    public static string Compute(string plaintext, byte[] key) => Compute(plaintext, key, CurrentAlgorithm);

    /// <summary>
    /// Hashes a secret's plaintext with the given algorithm under the instance's keyed-hash key, in its stored form.
    /// </summary>
    public static string Compute(string plaintext, byte[] key, ConfigurationSecretHashAlgorithm algorithm)
    {
        var bytes = Encoding.UTF8.GetBytes(plaintext);
        return algorithm switch
        {
            ConfigurationSecretHashAlgorithm.HmacSha256 => Convert.ToBase64String(HMACSHA256.HashData(key, bytes)),
            ConfigurationSecretHashAlgorithm.HmacSha384 => HmacSha384Marker + Convert.ToBase64String(HMACSHA384.HashData(key, bytes)),
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Not a configuration secret hash algorithm.")
        };
    }

    /// <summary>
    /// The algorithm that made a stored hash, or null when the value is not one (including the empty value recorded for
    /// a secret that could not be read).
    /// </summary>
    public static ConfigurationSecretHashAlgorithm? AlgorithmOf(string storedHash)
    {
        if (storedHash.StartsWith(HmacSha384Marker, StringComparison.Ordinal))
            return IsBase64OfLength(storedHash[HmacSha384Marker.Length..], 48) ? ConfigurationSecretHashAlgorithm.HmacSha384 : null;

        return IsBase64OfLength(storedHash, 32) ? ConfigurationSecretHashAlgorithm.HmacSha256 : null;
    }

    private static bool IsBase64OfLength(string value, int byteLength)
    {
        Span<byte> buffer = stackalloc byte[byteLength + 3];
        return Convert.TryFromBase64String(value, buffer, out var written) && written == byteLength;
    }
}
