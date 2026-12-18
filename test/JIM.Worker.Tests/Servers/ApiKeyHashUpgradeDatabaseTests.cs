// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Utilities;
using JIM.Models.Security;
using JIM.PostgresData;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// A key stored with an unmarked SHA-256 hash, as every key created before stored hashes recorded their algorithm is,
/// must still be found by its secret, and moves to the current algorithm once used. The move is a conditional
/// set-based write, which the in-memory provider cannot exercise.
/// </summary>
/// <remarks>
/// Real PostgreSQL and a no-tracking context, as JIM.Web runs; opt-in via the <c>JIM_TEST_RESET_*</c> environment
/// variables like the other RequiresPostgres fixtures.
/// </remarks>
[TestFixture]
[Category("RequiresPostgres")]
public class ApiKeyHashUpgradeDatabaseTests
{
    private const string Secret = "jim_ak_0123456789abcdef0123456789abcdef0123456789abcdef0123456789ab";

    private string _connectionString = null!;

    private JimDbContext NewContext() => new(new DbContextOptionsBuilder<JimDbContext>()
        .UseNpgsql(_connectionString)
        .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
        .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
        .Options);

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var connectionString = PostgresTestDatabase.ConnectionStringFromEnvironment();
        if (connectionString == null)
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL API key hash tests.");
        _connectionString = connectionString!;

        using var ctx = NewContext();
        ctx.Database.Migrate();
    }

    [SetUp]
    public async Task SetUpAsync() => await PostgresTestDatabase.ResetAsync(_connectionString);

    [Test]
    public async Task LegacyKey_IsFoundBySecret_ThenMovedToTheCurrentAlgorithmAsync()
    {
        var legacyHash = ApiKeyMaterial.Hash(Secret, ApiKeyHashAlgorithm.Sha256);
        var id = await StoreKeyAsync(legacyHash);

        ApiKey? found = null;
        var upgraded = false;
        await WithJimAsync(async jim =>
        {
            found = await jim.Security.FindApiKeyAsync(Secret);
            upgraded = await jim.Security.UpgradeApiKeyHashAsync(found!, Secret);
        });

        ApiKey? foundAfter = null;
        await WithJimAsync(async jim => foundAfter = await jim.Security.FindApiKeyAsync(Secret));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found?.Id, Is.EqualTo(id));
            Assert.That(upgraded, Is.True);
            Assert.That(await StoredHashAsync(id), Is.EqualTo(ApiKeyMaterial.Hash(Secret)));
            Assert.That(foundAfter?.Id, Is.EqualTo(id), "the key must still authenticate after its hash moved");
        }
    }

    [Test]
    public async Task UpgradeKeyHashAsync_HashAlreadyChanged_WritesNothingAsync()
    {
        // Another request upgraded the key first: the write is conditional on the old hash, so this one is a no-op.
        var id = await StoreKeyAsync(ApiKeyMaterial.Hash(Secret));

        bool updated;
        await using (var ctx = NewContext())
        {
            updated = await new PostgresDataRepository(ctx).ApiKeys
                .UpgradeKeyHashAsync(id, ApiKeyMaterial.Hash(Secret, ApiKeyHashAlgorithm.Sha256), "sha384$overwritten");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated, Is.False);
            Assert.That(await StoredHashAsync(id), Is.EqualTo(ApiKeyMaterial.Hash(Secret)));
        }
    }

    private async Task<Guid> StoreKeyAsync(string keyHash)
    {
        await using var ctx = NewContext();
        var key = new ApiKey { Id = Guid.NewGuid(), Name = "Automation", KeyHash = keyHash, KeyPrefix = Secret[..12], IsEnabled = true };
        ctx.ApiKeys.Add(key);
        await ctx.SaveChangesAsync();
        return key.Id;
    }

    private async Task<string> StoredHashAsync(Guid id)
    {
        await using var ctx = NewContext();
        return await ctx.ApiKeys.Where(k => k.Id == id).Select(k => k.KeyHash).SingleAsync();
    }

    private async Task WithJimAsync(Func<JimApplication, Task> call)
    {
        await using var ctx = NewContext();
        using var jim = new JimApplication(new PostgresDataRepository(ctx));
        await call(jim);
    }
}
