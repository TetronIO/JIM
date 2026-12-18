// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using JIM.Application.Utilities;
using JIM.Models.Core;
using JIM.Models.Security;
using JIM.Web.Middleware.Api;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

[TestFixture]
public class ApiKeyAuthenticationTests
{
    #region GenerateApiKey tests

    [Test]
    public void GenerateApiKey_ReturnsKeyWithCorrectPrefix()
    {
        var (fullKey, keyPrefix) = ApiKeyMaterial.Generate();

        Assert.That(fullKey, Does.StartWith("jim_ak_"));
    }

    [Test]
    public void GenerateApiKey_ReturnsPrefixMatchingKeyStart()
    {
        var (fullKey, keyPrefix) = ApiKeyMaterial.Generate();

        Assert.That(fullKey, Does.StartWith(keyPrefix));
    }

    [Test]
    public void GenerateApiKey_ReturnsPrefixOfLength12()
    {
        var (_, keyPrefix) = ApiKeyMaterial.Generate();

        // jim_ak_ (7) + 5 chars = 12
        Assert.That(keyPrefix.Length, Is.EqualTo(12));
    }

    [Test]
    public void GenerateApiKey_ReturnsUniqueKeys()
    {
        var (key1, _) = ApiKeyMaterial.Generate();
        var (key2, _) = ApiKeyMaterial.Generate();

        Assert.That(key1, Is.Not.EqualTo(key2));
    }

    [Test]
    public void GenerateApiKey_ReturnsKeyWithExpectedLength()
    {
        var (fullKey, _) = ApiKeyMaterial.Generate();

        // jim_ak_ (7) + 64 hex chars = 71
        Assert.That(fullKey.Length, Is.EqualTo(71));
    }

    #endregion

    #region HashApiKey tests

    [Test]
    public void HashApiKey_ReturnsSameHashForSameKey()
    {
        var key = "jim_ak_test123";

        var hash1 = ApiKeyMaterial.Hash(key);
        var hash2 = ApiKeyMaterial.Hash(key);

        Assert.That(hash1, Is.EqualTo(hash2));
    }

    [Test]
    public void HashApiKey_ReturnsDifferentHashForDifferentKeys()
    {
        var hash1 = ApiKeyMaterial.Hash("jim_ak_test123");
        var hash2 = ApiKeyMaterial.Hash("jim_ak_test456");

        Assert.That(hash1, Is.Not.EqualTo(hash2));
    }

    [Test]
    public void Hash_NewKey_IsSha384MarkedWithItsAlgorithm()
    {
        const string key = "jim_ak_test123";
        var expected = "sha384$" + Convert.ToHexString(SHA384.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

        var hash = ApiKeyMaterial.Hash(key);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ApiKeyMaterial.CurrentHashAlgorithm, Is.EqualTo(ApiKeyHashAlgorithm.Sha384));
            Assert.That(hash, Is.EqualTo(expected));
        }
    }

    [Test]
    public void Hash_Sha256_KeepsTheUnmarkedFormatExistingKeysAreStoredIn()
    {
        // Every key created before algorithms were recorded is stored as bare lower-case SHA-256 hex. That format must
        // not change, or those keys stop authenticating.
        const string key = "jim_ak_test123";
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

        Assert.That(ApiKeyMaterial.Hash(key, ApiKeyHashAlgorithm.Sha256), Is.EqualTo(expected));
    }

    [Test]
    public void CandidateHashes_ReturnsOneHashPerAlgorithm_CurrentFirst()
    {
        const string key = "jim_ak_test123";

        var candidates = ApiKeyMaterial.CandidateHashes(key);

        Assert.That(candidates, Is.EqualTo(new[]
        {
            ApiKeyMaterial.Hash(key, ApiKeyHashAlgorithm.Sha384),
            ApiKeyMaterial.Hash(key, ApiKeyHashAlgorithm.Sha256)
        }));
    }

    [Test]
    public void AlgorithmOf_ReadsTheAlgorithmFromAStoredHash()
    {
        const string key = "jim_ak_test123";

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ApiKeyMaterial.AlgorithmOf(ApiKeyMaterial.Hash(key, ApiKeyHashAlgorithm.Sha256)), Is.EqualTo(ApiKeyHashAlgorithm.Sha256));
            Assert.That(ApiKeyMaterial.AlgorithmOf(ApiKeyMaterial.Hash(key, ApiKeyHashAlgorithm.Sha384)), Is.EqualTo(ApiKeyHashAlgorithm.Sha384));
            Assert.That(ApiKeyMaterial.AlgorithmOf("md5$0123"), Is.Null);
            Assert.That(ApiKeyMaterial.AlgorithmOf("not a hash"), Is.Null);
        }
    }

    [Test]
    public void NeedsRehash_TrueOnlyForHashesNotMadeWithTheCurrentAlgorithm()
    {
        const string key = "jim_ak_test123";

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ApiKeyMaterial.NeedsRehash(ApiKeyMaterial.Hash(key, ApiKeyHashAlgorithm.Sha256)), Is.True);
            Assert.That(ApiKeyMaterial.NeedsRehash(ApiKeyMaterial.Hash(key)), Is.False);
        }
    }

    #endregion

    #region Integration tests

    [Test]
    public void GeneratedKey_ProducesDifferentHashesForDifferentKeys()
    {
        var (key1, _) = ApiKeyMaterial.Generate();
        var (key2, _) = ApiKeyMaterial.Generate();

        var hash1 = ApiKeyMaterial.Hash(key1);
        var hash2 = ApiKeyMaterial.Hash(key2);

        Assert.That(hash1, Is.Not.EqualTo(hash2));
    }

    #endregion

    #region BuildApiKeyClaims tests

    [Test]
    public void BuildApiKeyClaims_InfrastructureKey_IncludesInfrastructureClaim()
    {
        var apiKey = new ApiKey
        {
            Id = System.Guid.NewGuid(),
            Name = "Infrastructure Key",
            KeyPrefix = "jim_ak_abcde",
            IsInfrastructureKey = true
        };

        var claims = ApiKeyAuthenticationHandler.BuildApiKeyClaims(apiKey);

        Assert.That(claims.Any(c => c.Type == Constants.BuiltInClaims.IsInfrastructureKey && c.Value == "true"), Is.True);
    }

    [Test]
    public void BuildApiKeyClaims_OrdinaryKey_OmitsInfrastructureClaim()
    {
        var apiKey = new ApiKey
        {
            Id = System.Guid.NewGuid(),
            Name = "Ordinary Key",
            KeyPrefix = "jim_ak_fghij",
            IsInfrastructureKey = false
        };

        var claims = ApiKeyAuthenticationHandler.BuildApiKeyClaims(apiKey);

        Assert.That(claims.Any(c => c.Type == Constants.BuiltInClaims.IsInfrastructureKey), Is.False);
    }

    [Test]
    public void BuildApiKeyClaims_ScopedKey_CarriesItsScopeAndNoRoleClaims()
    {
        // Not even the virtual User role, and not a role the key should never have been given: a scoped key's
        // principal must satisfy no role check anywhere in JIM.
        var apiKey = new ApiKey
        {
            Id = System.Guid.NewGuid(),
            Name = "Entra provisioning",
            KeyPrefix = "jim_ak_pqrst",
            Scope = ApiKeyScope.ScimServiceProvider,
            ScopeConnectedSystemId = 7,
            Roles = [new Role { Name = Constants.BuiltInRoles.Administrator }]
        };

        var claims = ApiKeyAuthenticationHandler.BuildApiKeyClaims(apiKey);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claims.Where(c => c.Type == Constants.BuiltInRoles.RoleClaimType), Is.Empty);
            Assert.That(claims.Single(c => c.Type == Constants.BuiltInClaims.KeyScope).Value, Is.EqualTo(ApiKeyScopeNames.ScimServiceProviderReadWrite));
            Assert.That(claims.Single(c => c.Type == Constants.BuiltInClaims.KeyScopeConnectedSystemId).Value, Is.EqualTo("7"));
            Assert.That(claims.Single(c => c.Type == ClaimTypes.NameIdentifier).Value, Is.EqualTo(apiKey.Id.ToString()));
        }
    }

    [Test]
    public void BuildApiKeyClaims_UnscopedKey_CarriesNoScopeClaims()
    {
        var apiKey = new ApiKey { Id = System.Guid.NewGuid(), Name = "Some Key", KeyPrefix = "jim_ak_uvwxy" };

        var claims = ApiKeyAuthenticationHandler.BuildApiKeyClaims(apiKey);

        Assert.That(claims.Any(c => c.Type == Constants.BuiltInClaims.KeyScope || c.Type == Constants.BuiltInClaims.KeyScopeConnectedSystemId), Is.False);
    }

    [Test]
    public void BuildApiKeyClaims_UnscopedKey_IncludesIdentityAndVirtualUserRole()
    {
        var apiKey = new ApiKey
        {
            Id = System.Guid.NewGuid(),
            Name = "Some Key",
            KeyPrefix = "jim_ak_klmno",
            IsInfrastructureKey = false
        };

        var claims = ApiKeyAuthenticationHandler.BuildApiKeyClaims(apiKey);

        Assert.That(claims.Any(c => c.Type == ClaimTypes.NameIdentifier && c.Value == apiKey.Id.ToString()), Is.True);
        Assert.That(claims.Any(c => c.Type == ClaimTypes.Name && c.Value == apiKey.Name), Is.True);
        Assert.That(claims.Any(c => c.Type == Constants.BuiltInRoles.RoleClaimType && c.Value == Constants.BuiltInRoles.User), Is.True);
    }

    #endregion
}
