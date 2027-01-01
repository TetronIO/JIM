// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.PostgresData;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Repositories;

/// <summary>
/// Real-PostgreSQL checks that reading the first values of a large attribute, in id order, costs no more than the
/// object's own values. Left to choose, the planner walks the value table's primary key until it has met enough of the
/// object's rows, which for an object whose values were written after everyone else's is the whole table: opening a
/// group of 174,000 members read 18 million values and took over three seconds. The seed puts the object's values last
/// for that reason.
/// </summary>
/// <remarks>
/// Opt-in via the same <c>JIM_TEST_RESET_*</c> environment variables as the other database-backed tests;
/// ignored when <c>JIM_TEST_RESET_DB</c> is absent.
/// </remarks>
[TestFixture]
[Category("RequiresPostgres")]
public class LargeAttributeFirstValuesDatabaseTests
{
    private const int OtherValues = 20_000;
    private const int Members = 3_000;
    private const string MemberAttribute = "Static Members";

    /// <summary>The object's members and its few other values, with room for nothing else.</summary>
    private const int MostRowsARead = Members + 10;

    private string _connectionString = null!;

    private JimDbContext NewContext(params IInterceptor[] interceptors) => new(new DbContextOptionsBuilder<JimDbContext>()
        .UseNpgsql(_connectionString)
        .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
        .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
        .AddInterceptors(interceptors)
        .Options);

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL large attribute first values tests.");

        var host = Environment.GetEnvironmentVariable("JIM_TEST_RESET_HOST") ?? "localhost";
        var user = Environment.GetEnvironmentVariable("JIM_TEST_RESET_USER") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PASSWORD") ?? "postgres";
        var port = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PORT") ?? "5432";
        _connectionString = $"Host={host};Port={port};Database={dbName};Username={user};Password={pass}";

        using var ctx = NewContext();
        ctx.Database.Migrate();
    }

    [SetUp]
    public async Task SetUp() => await PostgresTestDatabase.ResetAsync(_connectionString);

    [Test]
    public async Task GetMetaverseObjectDetailAsync_LargeGroupWrittenLast_ReadsOnlyItsOwnValuesAsync()
    {
        var (groupId, _) = await SeedMetaverseAsync();
        var recorder = new CommandRecordingInterceptor();

        await using var ctx = NewContext(recorder);
        var detail = await new PostgresDataRepository(ctx).Metaverse.GetMetaverseObjectDetailAsync(groupId, MvoAttributeLoadStrategy.CappedMva);

        await AssertFirstTenAsync(detail!.MetaverseObject.AttributeValues.Select(v => v.Id), recorder, "MetaverseObjectAttributeValues");
    }

    [Test]
    public async Task GetAttributeValuesRangeAsync_MetaverseObjectWrittenLast_ReadsOnlyItsOwnValuesAsync()
    {
        var (groupId, _) = await SeedMetaverseAsync();
        var recorder = new CommandRecordingInterceptor();

        await using var ctx = NewContext(recorder);
        var range = await new PostgresDataRepository(ctx).Metaverse.GetAttributeValuesRangeAsync(groupId, MemberAttribute, 0, 10);

        Assert.That(range.TotalResults, Is.EqualTo(Members));
        await AssertFirstTenAsync(range.Results.Select(v => v.Id), recorder, "MetaverseObjectAttributeValues");
    }

    [Test]
    public async Task GetMetaverseAttributeCurrentValuesAsync_LargeGroupWrittenLast_ReadsOnlyItsOwnValuesAsync()
    {
        var (groupId, attributeId) = await SeedMetaverseAsync();
        var recorder = new CommandRecordingInterceptor();

        await using var ctx = NewContext(recorder);
        var (values, total) = await new PostgresDataRepository(ctx).Metaverse.GetMetaverseAttributeCurrentValuesAsync(groupId, attributeId, 10);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(total, Is.EqualTo(Members));
            Assert.That(values, Has.Count.EqualTo(10));
        }
        await AssertRowsReadAsync(recorder, "MetaverseObjectAttributeValues");
    }

    [Test]
    public async Task GetConnectedSystemObjectDetailAsync_LargeGroupWrittenLast_ReadsOnlyItsOwnValuesAsync()
    {
        var (systemId, groupId, _) = await SeedConnectedSystemAsync();
        var recorder = new CommandRecordingInterceptor();

        await using var ctx = NewContext(recorder);
        var detail = await new PostgresDataRepository(ctx).ConnectedSystems.GetConnectedSystemObjectDetailAsync(systemId, groupId, CsoAttributeLoadStrategy.CappedMva);

        await AssertFirstTenAsync(detail!.ConnectedSystemObject.AttributeValues.Select(v => v.Id), recorder, PlanRowsRead.AttributeValues);
    }

    [Test]
    public async Task GetAttributeValuesRangeAsync_ConnectedSystemObjectWrittenLast_ReadsOnlyItsOwnValuesAsync()
    {
        var (_, groupId, _) = await SeedConnectedSystemAsync();
        var recorder = new CommandRecordingInterceptor();

        await using var ctx = NewContext(recorder);
        var range = await new PostgresDataRepository(ctx).ConnectedSystems.GetAttributeValuesRangeAsync(groupId, MemberAttribute, 0, 10);

        Assert.That(range.TotalResults, Is.EqualTo(Members));
        await AssertFirstTenAsync(range.Results.Select(v => v.Id), recorder, PlanRowsRead.AttributeValues);
    }

    [Test]
    public async Task GetPendingExportDetailAsync_LargeExportWrittenLast_ReadsOnlyItsOwnChangesAsync()
    {
        var exportId = await SeedPendingExportsAsync();
        var recorder = new CommandRecordingInterceptor();

        await using var ctx = NewContext(recorder);
        var detail = await new PostgresDataRepository(ctx).ConnectedSystems.GetPendingExportDetailAsync(exportId);

        await AssertFirstTenAsync(detail!.PendingExport.AttributeValueChanges.Select(c => c.Id), recorder, "PendingExportAttributeValueChanges");
    }

    [Test]
    public async Task GetPendingExportAttributeChangesRangeAsync_LargeExportWrittenLast_ReadsOnlyItsOwnChangesAsync()
    {
        var exportId = await SeedPendingExportsAsync();
        var recorder = new CommandRecordingInterceptor();

        await using var ctx = NewContext(recorder);
        var range = await new PostgresDataRepository(ctx).ConnectedSystems.GetPendingExportAttributeChangesRangeAsync(exportId, MemberAttribute, 0, 10);

        Assert.That(range.TotalResults, Is.EqualTo(Members));
        await AssertFirstTenAsync(range.Results.Select(c => c.Id), recorder, "PendingExportAttributeValueChanges");
    }

    private async Task AssertFirstTenAsync(IEnumerable<Guid> ids, CommandRecordingInterceptor recorder, string table)
    {
        Assert.That(ids, Is.EqualTo(Enumerable.Range(OtherValues + 1, 10).Select(SeededId)), "the first ten by id, in order");
        await AssertRowsReadAsync(recorder, table);
    }

    private async Task AssertRowsReadAsync(CommandRecordingInterceptor recorder, string table)
    {
        foreach (var command in recorder.Commands)
        {
            var rows = await PlanRowsRead.FromAsync(_connectionString, [command], table);
            Assert.That(rows, Is.LessThanOrEqualTo(MostRowsARead), $"Reads other objects' values:\n{command.Text}");
        }
    }

    private static Guid SeededId(int n) => Guid.Parse($"00000000-0000-0000-0000-{n:x12}");

    private async Task<(Guid GroupId, int AttributeId)> SeedMetaverseAsync()
    {
        await using var seed = NewContext();
        var attribute = new MetaverseAttribute { Name = MemberAttribute, Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.MultiValued };
        var type = new MetaverseObjectType { Name = "Group", PluralName = "Groups" };
        var other = new MetaverseObject { Type = type, Created = DateTime.UtcNow };
        var group = new MetaverseObject { Type = type, Created = DateTime.UtcNow };
        seed.AddRange(attribute, type, other, group);
        await seed.SaveChangesAsync();
        await FillAsync(seed, "MetaverseObjectAttributeValues", "MetaverseObjectId", attribute.Id, other.Id, group.Id);
        return (group.Id, attribute.Id);
    }

    private async Task<(int SystemId, Guid GroupId, int AttributeId)> SeedConnectedSystemAsync()
    {
        await using var seed = NewContext();
        var definition = new ConnectorDefinition { Name = "Test Connector", BuiltIn = true };
        var system = new ConnectedSystem { Name = "Glitterband LDAP", ConnectorDefinition = definition };
        var type = new ConnectedSystemObjectType { Name = "group", ConnectedSystem = system, Selected = true };
        var attribute = new ConnectedSystemObjectTypeAttribute
        {
            Name = MemberAttribute, ConnectedSystemObjectType = type, Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.MultiValued, Selected = true
        };
        type.Attributes.Add(attribute);
        seed.AddRange(definition, system, type);
        await seed.SaveChangesAsync();

        ConnectedSystemObject Group() => new()
        {
            Type = type, ConnectedSystem = system, Status = ConnectedSystemObjectStatus.Normal, ExternalIdAttributeId = attribute.Id
        };
        var (other, group) = (Group(), Group());
        seed.AddRange(other, group);
        await seed.SaveChangesAsync();
        await FillAsync(seed, "ConnectedSystemObjectAttributeValues", "ConnectedSystemObjectId", attribute.Id, other.Id, group.Id);
        return (system.Id, group.Id, attribute.Id);
    }

    private async Task<Guid> SeedPendingExportsAsync()
    {
        var (systemId, _, attributeId) = await SeedConnectedSystemAsync();
        await using var seed = NewContext();
        PendingExport Export() => new() { Id = Guid.NewGuid(), ConnectedSystemId = systemId, ChangeType = PendingExportChangeType.Update };
        var (other, export) = (Export(), Export());
        seed.AddRange(other, export);
        await seed.SaveChangesAsync();
        await FillAsync(seed, "PendingExportAttributeValueChanges", "PendingExportId", attributeId, other.Id, export.Id);
        return export.Id;
    }

    /// <summary>
    /// Gives one object every low id and the object under test the ids after them, then refreshes the statistics the
    /// planner chooses by. Every other column a table requires takes its type's zero value.
    /// </summary>
    private static async Task FillAsync(JimDbContext context, string table, string ownerColumn, int attributeId, Guid other, Guid owner)
    {
        var required = await context.Database.SqlQueryRaw<string>(
            """
            SELECT column_name || ':' || data_type AS "Value" FROM information_schema.columns
            WHERE table_name = {0} AND is_nullable = 'NO' AND column_default IS NULL AND column_name NOT IN ('Id', 'AttributeId', {1})
            """, table, ownerColumn).ToListAsync();
        var columns = string.Concat(required.Select(c => $", \"{c.Split(':')[0]}\""));
        var zeros = string.Concat(required.Select(c => c.Split(':')[1] == "boolean" ? ", false" : ", 0"));
#pragma warning disable EF1002 // Table and column names come from this fixture and the schema, never from input.
        await context.Database.ExecuteSqlRawAsync(
            $$"""
            INSERT INTO "{{table}}" ("Id", "AttributeId", "{{ownerColumn}}", "StringValue"{{columns}})
            SELECT lpad(to_hex(n), 32, '0')::uuid, {0}, CASE WHEN n <= {1} THEN {2} ELSE {3} END, 'value ' || n{{zeros}}
            FROM generate_series(1, {4}) n
            """, attributeId, OtherValues, other, owner, OtherValues + Members);
        await context.Database.ExecuteSqlRawAsync($"ANALYZE \"{table}\"");
#pragma warning restore EF1002
    }
}
