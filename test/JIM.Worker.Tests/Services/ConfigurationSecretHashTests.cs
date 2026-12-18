// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Security.Cryptography;
using System.Text;
using JIM.Application.Utilities;
using JIM.Models.Activities;

namespace JIM.Worker.Tests.Services;

/// <summary>
/// The keyed hash that stands in for a secret in configuration change history. Its stored form must say which
/// algorithm made it, so the algorithm can change later, and the current algorithm's form must stay exactly what is
/// already in history, or every secret would read as changed the next time its object is saved.
/// </summary>
[TestFixture]
public class ConfigurationSecretHashTests
{
    private static readonly byte[] Key = Encoding.UTF8.GetBytes("a per-instance keyed-hash key, 32b");
    private const string Plaintext = "Server=sql01;Password=correct horse";

    [Test]
    public void Compute_CurrentAlgorithm_IsTheUnmarkedHmacSha256AlreadyInHistory()
    {
        using var hmac = new HMACSHA256(Key);
        var existing = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(Plaintext)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ConfigurationSecretHash.CurrentAlgorithm, Is.EqualTo(ConfigurationSecretHashAlgorithm.HmacSha256));
            Assert.That(ConfigurationSecretHash.Compute(Plaintext, Key), Is.EqualTo(existing));
        }
    }

    [Test]
    public void Compute_HmacSha384_IsMarkedWithItsAlgorithm()
    {
        using var hmac = new HMACSHA384(Key);
        var expected = "hmac-sha384$" + Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(Plaintext)));

        Assert.That(ConfigurationSecretHash.Compute(Plaintext, Key, ConfigurationSecretHashAlgorithm.HmacSha384), Is.EqualTo(expected));
    }

    [Test]
    public void AlgorithmOf_ReadsTheAlgorithmFromAStoredHash()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ConfigurationSecretHash.AlgorithmOf(ConfigurationSecretHash.Compute(Plaintext, Key, ConfigurationSecretHashAlgorithm.HmacSha256)),
                Is.EqualTo(ConfigurationSecretHashAlgorithm.HmacSha256));
            Assert.That(ConfigurationSecretHash.AlgorithmOf(ConfigurationSecretHash.Compute(Plaintext, Key, ConfigurationSecretHashAlgorithm.HmacSha384)),
                Is.EqualTo(ConfigurationSecretHashAlgorithm.HmacSha384));
            Assert.That(ConfigurationSecretHash.AlgorithmOf("md5$AAAA"), Is.Null);
            Assert.That(ConfigurationSecretHash.AlgorithmOf(string.Empty), Is.Null, "the empty marker for an unreadable secret is no hash");
        }
    }
}
