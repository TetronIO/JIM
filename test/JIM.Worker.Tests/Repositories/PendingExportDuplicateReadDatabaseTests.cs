// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.PostgresData;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Repositories;

/// <summary>
/// Real-PostgreSQL verification that <c>GetPendingExportsLightweightByConnectedSystemObjectIdsAsync</c>
/// only reads: when more than one Pending Export exists for the same CSO (a data integrity violation
/// the unique index normally prevents) it throws <see cref="DuplicatePendingExportException"/> and
/// deletes nothing, and with no duplicates it returns one entry per CSO with its changes attached.
/// </summary>
/// <remarks>
/// Previews call this method, and a preview must change nothing; an earlier version deleted the
/// older duplicate (#3196). The tests drop the unique index to create the duplicates, then check the
/// rows are all still there. Opt-in via the same <c>JIM_TEST_RESET_*</c> environment variables as the
/// other <c>RequiresPostgres</c> fixtures; ignored when <c>JIM_TEST_RESET_DB</c> is absent.
/// </remarks>
[TestFixture]
[Category("RequiresPostgres")]
public class PendingExportDuplicateReadDatabaseTests
{
    private string _connectionString = null!;

    private JimDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        return new JimDbContext(options);
    }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL Pending Export duplicate read tests.");

        var host = Environment.GetEnvironmentVariable("JIM_TEST_RESET_HOST") ?? "localhost";
        var user = Environment.GetEnvironmentVariable("JIM_TEST_RESET_USER") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PASSWORD") ?? "postgres";
        var port = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PORT") ?? "5432";
        _connectionString = $"Host={host};Port={port};Database={dbName};Username={user};Password={pass}";

        using var ctx = NewContext();
        ctx.Database.Migrate();
    }

    [SetUp]
    public async Task SetUp()
    {
        await PostgresTestDatabase.ResetAsync(_connectionString);
    }

    /// <summary>
    /// Restores the unique index the seeding helper drops, so later fixtures sharing this test
    /// database see the real schema. The method under test leaves duplicates in place, so they are
    /// removed first (keeping the newest per CSO); the index cannot be recreated while they exist.
    /// </summary>
    [TearDown]
    public async Task TearDown()
    {
        await using var ctx = NewContext();
        await ctx.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""PendingExportAttributeValueChanges"" WHERE ""PendingExportId"" IN (
                SELECT ""Id"" FROM (
                  SELECT ""Id"", ROW_NUMBER() OVER (PARTITION BY ""ConnectedSystemObjectId"" ORDER BY ""CreatedAt"" DESC, ""Id"") AS rn
                  FROM ""PendingExports"" WHERE ""ConnectedSystemObjectId"" IS NOT NULL) d WHERE d.rn > 1)");
        await ctx.Database.ExecuteSqlRawAsync(
            @"DELETE FROM ""PendingExports"" WHERE ""Id"" IN (
                SELECT ""Id"" FROM (
                  SELECT ""Id"", ROW_NUMBER() OVER (PARTITION BY ""ConnectedSystemObjectId"" ORDER BY ""CreatedAt"" DESC, ""Id"") AS rn
                  FROM ""PendingExports"" WHERE ""ConnectedSystemObjectId"" IS NOT NULL) d WHERE d.rn > 1)");
        await ctx.Database.ExecuteSqlRawAsync(
            @"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_PendingExports_ConnectedSystemObjectId_Unique""
              ON ""PendingExports"" (""ConnectedSystemObjectId"") WHERE ""ConnectedSystemObjectId"" IS NOT NULL");
    }

    private sealed record SeededState(Guid Cso1Id, Guid Cso2Id, int SystemId, int MailAttrId);

    /// <summary>
    /// Seeds a Connected System with one schema attribute and two CSOs. Pending Exports are added
    /// per test via <see cref="AddPendingExportAsync"/>. The PendingExports unique index on
    /// ConnectedSystemObjectId only guards new writes; duplicates are therefore
    /// inserted with the index dropped, and removed again in TearDown.
    /// </summary>
    private async Task<SeededState> SeedTwoCsosAsync()
    {
        await using var seed = NewContext();

        var connectorDefinition = new ConnectorDefinition { Name = "Test Connector", BuiltIn = true };
        var system = new ConnectedSystem { Name = "Yellowstone HR", ConnectorDefinition = connectorDefinition };
        var csType = new ConnectedSystemObjectType { Name = "USER", ConnectedSystem = system, Selected = true };
        var mailAttr = new ConnectedSystemObjectTypeAttribute
        {
            Name = "mail", ConnectedSystemObjectType = csType, Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued, Selected = true
        };
        csType.Attributes.Add(mailAttr);
        seed.AddRange(connectorDefinition, system, csType);
        await seed.SaveChangesAsync();

        var csos = new List<ConnectedSystemObject>();
        for (var i = 0; i < 2; i++)
        {
            var cso = new ConnectedSystemObject
            {
                Type = csType,
                ConnectedSystem = system,
                Status = ConnectedSystemObjectStatus.Normal,
                ExternalIdAttributeId = mailAttr.Id
            };
            seed.Add(cso);
            csos.Add(cso);
        }
        await seed.SaveChangesAsync();

        return new SeededState(csos[0].Id, csos[1].Id, system.Id, mailAttr.Id);
    }

    /// <summary>
    /// Inserts a Pending Export (with one attribute value change) directly, bypassing the unique
    /// ConnectedSystemObjectId index the way historic data-integrity incidents did: the index is
    /// dropped for the insert and restored in TearDown once it has removed the duplicates.
    /// </summary>
    private async Task<Guid> AddPendingExportAsync(SeededState state, Guid csoId, DateTime createdAt)
    {
        await using var ctx = NewContext();
        await ctx.Database.ExecuteSqlRawAsync(@"DROP INDEX IF EXISTS ""IX_PendingExports_ConnectedSystemObjectId_Unique""");

        var pe = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = state.SystemId,
            ConnectedSystemObjectId = csoId,
            ChangeType = PendingExportChangeType.Update,
            Status = PendingExportStatus.Pending,
            CreatedAt = createdAt
        };
        pe.AttributeValueChanges.Add(new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(),
            AttributeId = state.MailAttrId,
            StringValue = $"user-{createdAt:HHmmssfff}@example.com",
            ChangeType = PendingExportAttributeChangeType.Update
        });
        ctx.Add(pe);
        await ctx.SaveChangesAsync();
        return pe.Id;
    }

    [Test]
    public async Task GetPendingExportsLightweightByConnectedSystemObjectIdsAsync_WithDuplicatePendingExportsForSameCso_ThrowsAndDeletesNothingAsync()
    {
        var state = await SeedTwoCsosAsync();
        var olderPeId = await AddPendingExportAsync(state, state.Cso1Id, DateTime.UtcNow.AddMinutes(-10));
        var newerPeId = await AddPendingExportAsync(state, state.Cso1Id, DateTime.UtcNow.AddMinutes(-1));

        await using var ctx = NewContext();
        var repository = new PostgresDataRepository(ctx);

        var ex = Assert.ThrowsAsync<DuplicatePendingExportException>(async () =>
            await repository.ConnectedSystems.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync([state.Cso1Id]));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.Contain(state.Cso1Id.ToString()));
            Assert.That(ex.Message, Does.Contain(olderPeId.ToString()));
            Assert.That(ex.Message, Does.Contain(newerPeId.ToString()));
        }

        await using var verify = NewContext();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await verify.PendingExports.CountAsync(), Is.EqualTo(2), "Both duplicate rows must remain.");
            Assert.That(await verify.PendingExports.AnyAsync(pe => pe.Id == olderPeId), Is.True);
            Assert.That(await verify.PendingExports.AnyAsync(pe => pe.Id == newerPeId), Is.True);
            Assert.That(await verify.PendingExportAttributeValueChanges.CountAsync(), Is.EqualTo(2),
                "Both duplicates' attribute value changes must remain.");
        }
    }

    [Test]
    public async Task GetPendingExportsLightweightByConnectedSystemObjectIdsAsync_WithoutDuplicates_ReturnsOneEntryPerCsoWithChangesAsync()
    {
        var state = await SeedTwoCsosAsync();
        var pe1 = await AddPendingExportAsync(state, state.Cso1Id, DateTime.UtcNow.AddMinutes(-10));
        var pe2 = await AddPendingExportAsync(state, state.Cso2Id, DateTime.UtcNow.AddMinutes(-5));

        await using var ctx = NewContext();
        var repository = new PostgresDataRepository(ctx);

        var result = await repository.ConnectedSystems.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync([state.Cso1Id, state.Cso2Id]);

        Assert.That(result, Has.Count.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result[state.Cso1Id].Id, Is.EqualTo(pe1));
            Assert.That(result[state.Cso2Id].Id, Is.EqualTo(pe2));
            Assert.That(result[state.Cso1Id].AttributeValueChanges, Has.Count.EqualTo(1));
            Assert.That(result[state.Cso2Id].AttributeValueChanges, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public async Task GetPendingExportsLightweightByConnectedSystemIdAsync_WithDuplicatePendingExportsForSameCso_ThrowsAndDeletesNothingAsync()
    {
        var state = await SeedTwoCsosAsync();
        var olderPeId = await AddPendingExportAsync(state, state.Cso1Id, DateTime.UtcNow.AddMinutes(-10));
        var newerPeId = await AddPendingExportAsync(state, state.Cso1Id, DateTime.UtcNow.AddMinutes(-1));

        await using var ctx = NewContext();
        var repository = new PostgresDataRepository(ctx);

        // Chunk size 1 puts the duplicates in different chunks: the check must span the whole result.
        var ex = Assert.ThrowsAsync<DuplicatePendingExportException>(async () =>
            await repository.ConnectedSystems.GetPendingExportsLightweightByConnectedSystemIdAsync(state.SystemId, chunkSize: 1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.Contain(state.Cso1Id.ToString()));
            Assert.That(ex.Message, Does.Contain(olderPeId.ToString()));
            Assert.That(ex.Message, Does.Contain(newerPeId.ToString()));
        }

        await using var verify = NewContext();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await verify.PendingExports.CountAsync(), Is.EqualTo(2), "Both duplicate rows must remain.");
            Assert.That(await verify.PendingExportAttributeValueChanges.CountAsync(), Is.EqualTo(2),
                "Both duplicates' attribute value changes must remain.");
        }
    }

    [Test]
    public async Task GetPendingExportsLightweightByConnectedSystemIdAsync_WithoutDuplicates_ReturnsOneEntryPerCsoWithChangesAsync()
    {
        var state = await SeedTwoCsosAsync();
        var pe1 = await AddPendingExportAsync(state, state.Cso1Id, DateTime.UtcNow.AddMinutes(-10));
        var pe2 = await AddPendingExportAsync(state, state.Cso2Id, DateTime.UtcNow.AddMinutes(-5));

        await using var ctx = NewContext();
        var repository = new PostgresDataRepository(ctx);

        var result = await repository.ConnectedSystems.GetPendingExportsLightweightByConnectedSystemIdAsync(state.SystemId, chunkSize: 1);

        Assert.That(result, Has.Count.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result[state.Cso1Id].Id, Is.EqualTo(pe1));
            Assert.That(result[state.Cso2Id].Id, Is.EqualTo(pe2));
            Assert.That(result[state.Cso1Id].AttributeValueChanges, Has.Count.EqualTo(1));
            Assert.That(result[state.Cso2Id].AttributeValueChanges, Has.Count.EqualTo(1));
        }
    }
}
