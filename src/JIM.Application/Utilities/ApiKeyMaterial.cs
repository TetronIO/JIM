// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Security.Cryptography;
using System.Text;
using JIM.Models.Security;

namespace JIM.Application.Utilities;

/// <summary>
/// Generates API key secrets and hashes them for storage. JIM stores only the hash; the secret is shown once, when
/// the key is created.
/// </summary>
/// <remarks>
/// A stored hash says which algorithm made it, so the algorithm for new keys can change without invalidating existing
/// ones: a SHA-384 hash is stored as <c>sha384$</c> followed by lower-case hex, while a hash with no marker is SHA-256,
/// the format every key created before the marker existed was stored in. A key is looked up by every algorithm's hash
/// of the presented secret (<see cref="CandidateHashes"/>), and a key found on an older algorithm is rewritten with
/// the current one the next time it is used (<c>SecurityServer.UpgradeApiKeyHashAsync</c>). Moving new keys to another
/// algorithm means adding it to <see cref="ApiKeyHashAlgorithm"/> and to <see cref="Hash(string, ApiKeyHashAlgorithm)"/>,
/// then changing <see cref="CurrentHashAlgorithm"/>.
/// </remarks>
public static class ApiKeyMaterial
{
    /// <summary>
    /// The prefix every API key secret starts with.
    /// </summary>
    public const string Prefix = "jim_ak_";

    /// <summary>
    /// The algorithm new keys are hashed with, and the one older keys are moved to when they are next used.
    /// </summary>
    public const ApiKeyHashAlgorithm CurrentHashAlgorithm = ApiKeyHashAlgorithm.Sha384;

    private const string Sha384Marker = "sha384$";

    private static readonly ApiKeyHashAlgorithm[] AlgorithmsCurrentFirst =
        [CurrentHashAlgorithm, .. Enum.GetValues<ApiKeyHashAlgorithm>().Where(a => a != CurrentHashAlgorithm)];

    /// <summary>
    /// Generates a new secret: the prefix followed by 32 random bytes as lower-case hex.
    /// </summary>
    /// <returns>The full secret, and its first 12 characters for display (the prefix and four random characters).</returns>
    public static (string FullKey, string KeyPrefix) Generate()
    {
        var randomPart = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var fullKey = $"{Prefix}{randomPart}";
        return (fullKey, fullKey[..12]);
    }

    /// <summary>
    /// Hashes a secret with <see cref="CurrentHashAlgorithm"/>, as stored in <c>ApiKey.KeyHash</c>.
    /// </summary>
    public static string Hash(string apiKey) => Hash(apiKey, CurrentHashAlgorithm);

    /// <summary>
    /// Hashes a secret with the given algorithm, in the form <c>ApiKey.KeyHash</c> stores it.
    /// </summary>
    public static string Hash(string apiKey, ApiKeyHashAlgorithm algorithm)
    {
        var bytes = Encoding.UTF8.GetBytes(apiKey);
        return algorithm switch
        {
            ApiKeyHashAlgorithm.Sha256 => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            ApiKeyHashAlgorithm.Sha384 => Sha384Marker + Convert.ToHexString(SHA384.HashData(bytes)).ToLowerInvariant(),
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Not an API key hash algorithm.")
        };
    }

    /// <summary>
    /// Every algorithm's hash of a secret, the current algorithm's first: the stored hashes a key with this secret
    /// could hold.
    /// </summary>
    public static IReadOnlyList<string> CandidateHashes(string apiKey) =>
        AlgorithmsCurrentFirst.Select(a => Hash(apiKey, a)).ToList();

    /// <summary>
    /// The algorithm that made a stored hash, or null when the value is not a hash JIM recognises.
    /// </summary>
    public static ApiKeyHashAlgorithm? AlgorithmOf(string storedHash)
    {
        if (storedHash.StartsWith(Sha384Marker, StringComparison.Ordinal))
            return IsLowerHex(storedHash.AsSpan(Sha384Marker.Length), 96) ? ApiKeyHashAlgorithm.Sha384 : null;

        return IsLowerHex(storedHash, 64) ? ApiKeyHashAlgorithm.Sha256 : null;
    }

    /// <summary>
    /// Whether a stored hash was made with an algorithm other than <see cref="CurrentHashAlgorithm"/>.
    /// </summary>
    public static bool NeedsRehash(string storedHash) => AlgorithmOf(storedHash) != CurrentHashAlgorithm;

    private static bool IsLowerHex(ReadOnlySpan<char> value, int length)
    {
        if (value.Length != length)
            return false;

        foreach (var c in value)
        {
            if (!char.IsAsciiDigit(c) && c is not (>= 'a' and <= 'f'))
                return false;
        }
        return true;
    }
}
