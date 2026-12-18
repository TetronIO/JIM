// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Servers;
using JIM.Application.Utilities;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Security;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Tests how <see cref="SecurityServer"/> finds an API key from its secret when stored hashes are made with more than
/// one algorithm: keys created before the algorithm was recorded hold an unmarked SHA-256 hash, newer ones a marked hash
/// of the current algorithm, and both must authenticate. A key still on an older algorithm is moved to the current one
/// the next time it is used.
/// </summary>
[TestFixture]
public class ApiKeyLookupTests
{
    private const string Secret = "jim_ak_0123456789abcdef0123456789abcdef0123456789abcdef0123456789ab";

    private Mock<IRepository> _repo = null!;
    private Mock<IApiKeyRepository> _apiKeyRepo = null!;
    private JimApplication _jim = null!;

    [SetUp]
    public void SetUp()
    {
        TestUtilities.SetEnvironmentVariables();

        _repo = new Mock<IRepository>();
        _apiKeyRepo = new Mock<IApiKeyRepository>();
        _repo.Setup(r => r.ApiKeys).Returns(_apiKeyRepo.Object);
        _apiKeyRepo.Setup(r => r.GetByHashesAsync(It.IsAny<IReadOnlyCollection<string>>())).ReturnsAsync([]);

        _jim = new JimApplication(_repo.Object);
    }

    [TearDown]
    public void TearDown() => _jim?.Dispose();

    [Test]
    public async Task FindApiKeyAsync_LooksUpEveryAlgorithmsHashOfTheSecretAsync()
    {
        IReadOnlyCollection<string>? searched = null;
        _apiKeyRepo.Setup(r => r.GetByHashesAsync(It.IsAny<IReadOnlyCollection<string>>()))
            .Callback<IReadOnlyCollection<string>>(h => searched = h)
            .ReturnsAsync([]);

        await _jim.Security.FindApiKeyAsync(Secret);

        Assert.That(searched, Is.EquivalentTo(ApiKeyMaterial.CandidateHashes(Secret)));
    }

    [Test]
    public async Task FindApiKeyAsync_KeyStoredWithUnmarkedSha256_IsFoundAsync()
    {
        var legacy = StoredKey(ApiKeyMaterial.Hash(Secret, ApiKeyHashAlgorithm.Sha256));

        var found = await _jim.Security.FindApiKeyAsync(Secret);

        Assert.That(found, Is.SameAs(legacy));
    }

    [Test]
    public async Task FindApiKeyAsync_KeyStoredWithCurrentAlgorithm_IsFoundAsync()
    {
        var current = StoredKey(ApiKeyMaterial.Hash(Secret));

        var found = await _jim.Security.FindApiKeyAsync(Secret);

        Assert.That(found, Is.SameAs(current));
    }

    [Test]
    public async Task FindApiKeyAsync_NoMatch_ReturnsNullAsync()
    {
        var found = await _jim.Security.FindApiKeyAsync(Secret);

        Assert.That(found, Is.Null);
    }

    [Test]
    public void FindApiKeyAsync_SecretMatchesTwoKeys_RefusesRatherThanPickingOneAsync()
    {
        // Two keys can only share a secret if something stored it twice; authenticating as either would be a guess.
        var first = NewKey(ApiKeyMaterial.Hash(Secret, ApiKeyHashAlgorithm.Sha256));
        var second = NewKey(ApiKeyMaterial.Hash(Secret));
        _apiKeyRepo.Setup(r => r.GetByHashesAsync(It.IsAny<IReadOnlyCollection<string>>())).ReturnsAsync([first, second]);

        Assert.That(async () => await _jim.Security.FindApiKeyAsync(Secret), Throws.InvalidOperationException);
    }

    [Test]
    public async Task UpgradeApiKeyHashAsync_KeyOnOlderAlgorithm_RewritesItWithTheCurrentOneAsync()
    {
        var legacyHash = ApiKeyMaterial.Hash(Secret, ApiKeyHashAlgorithm.Sha256);
        var key = NewKey(legacyHash);
        _apiKeyRepo.Setup(r => r.UpgradeKeyHashAsync(key.Id, legacyHash, ApiKeyMaterial.Hash(Secret))).ReturnsAsync(true);

        var upgraded = await _jim.Security.UpgradeApiKeyHashAsync(key, Secret);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(upgraded, Is.True);
            Assert.That(key.KeyHash, Is.EqualTo(ApiKeyMaterial.Hash(Secret)));
        }
        _apiKeyRepo.Verify(r => r.UpgradeKeyHashAsync(key.Id, legacyHash, ApiKeyMaterial.Hash(Secret)), Times.Once);
    }

    [Test]
    public async Task UpgradeApiKeyHashAsync_KeyOnCurrentAlgorithm_WritesNothingAsync()
    {
        var key = NewKey(ApiKeyMaterial.Hash(Secret));

        var upgraded = await _jim.Security.UpgradeApiKeyHashAsync(key, Secret);

        Assert.That(upgraded, Is.False);
        _apiKeyRepo.Verify(r => r.UpgradeKeyHashAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task UpgradeApiKeyHashAsync_AnotherRequestUpgradedItFirst_LeavesTheKeyAsItIsAsync()
    {
        // The repository's write is conditional on the old hash, so two requests racing to upgrade one key cannot
        // overwrite each other; the loser is told nothing changed.
        var legacyHash = ApiKeyMaterial.Hash(Secret, ApiKeyHashAlgorithm.Sha256);
        var key = NewKey(legacyHash);
        _apiKeyRepo.Setup(r => r.UpgradeKeyHashAsync(key.Id, legacyHash, It.IsAny<string>())).ReturnsAsync(false);

        var upgraded = await _jim.Security.UpgradeApiKeyHashAsync(key, Secret);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(upgraded, Is.False);
            Assert.That(key.KeyHash, Is.EqualTo(legacyHash));
        }
    }

    [Test]
    public void UpgradeApiKeyHashAsync_SecretIsNotThisKeys_Throws()
    {
        var key = NewKey(ApiKeyMaterial.Hash("jim_ak_someoneelse0123456789abcdef0123456789abcdef0123456789abcdef", ApiKeyHashAlgorithm.Sha256));

        Assert.That(async () => await _jim.Security.UpgradeApiKeyHashAsync(key, Secret), Throws.ArgumentException);
        _apiKeyRepo.Verify(r => r.UpgradeKeyHashAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    private ApiKey StoredKey(string keyHash)
    {
        var key = NewKey(keyHash);
        _apiKeyRepo.Setup(r => r.GetByHashesAsync(It.Is<IReadOnlyCollection<string>>(h => h.Contains(keyHash)))).ReturnsAsync([key]);
        return key;
    }

    private static ApiKey NewKey(string keyHash) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Automation",
        KeyHash = keyHash,
        KeyPrefix = Secret[..12],
        IsEnabled = true
    };
}
