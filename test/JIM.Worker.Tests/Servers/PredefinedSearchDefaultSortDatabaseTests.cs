// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Search;
using JIM.PostgresData;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// A Predefined Search's default sort against PostgreSQL: seeding, the write path (with the no-tracking context
/// JIM.Web runs), and clearing it when its attribute stops being a column.
/// </summary>
/// <remarks>
/// Opt-in via the same <c>JIM_TEST_RESET_*</c> environment variables as the other database-backed tests; ignored
/// when <c>JIM_TEST_RESET_DB</c> is absent.
/// </remarks>
[TestFixture]
[Category("RequiresPostgres")]
public class PredefinedSearchDefaultSortDatabaseTests
{
    private const string CustomAttributeName = "Sort Test Attribute";

    private string _connectionString = null!;

    private JimDbContext NewContext(QueryTrackingBehavior tracking = QueryTrackingBehavior.NoTracking)
    {
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .UseQueryTrackingBehavior(tracking)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        return new JimDbContext(options);
    }

    private JimApplication NewJim(QueryTrackingBehavior tracking = QueryTrackingBehavior.NoTracking) =>
        new(new PostgresDataRepository(NewContext(tracking)));

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL default sort tests.");

        TestUtilities.SetEnvironmentVariables();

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
        using var jim = NewJim(QueryTrackingBehavior.TrackAll);
        await jim.Seeding.SeedAsync();
    }

    [TestCase(PredefinedSearch.JoiningSoonUri, "Employee Start Date", false)]
    [TestCase(PredefinedSearch.LeavingSoonUri, "Employee End Date", false)]
    [TestCase(PredefinedSearch.LeftButStillEnabledUri, "Employee End Date", false)]
    [TestCase(PredefinedSearch.HaveLeftUri, "Employee End Date", true)]
    [TestCase("users", "Display Name", false)]
    public async Task SeedAsync_BuiltInSearch_OpensSortedAsItsSubjectNeedsAsync(string uri, string sortKey, bool descending)
    {
        using var jim = NewJim();

        var search = await jim.Search.GetPredefinedSearchAsync(uri);

        Assert.That(search!.GetDefaultSort(), Is.EqualTo((sortKey, descending)));
    }

    [Test]
    public async Task SeedAsync_ExistingSearch_IsNotResortedAsync()
    {
        await UpdateSortAsync(PredefinedSearch.HaveLeftUri, search =>
        {
            search.DefaultSortAttributeId = null;
            search.DefaultSortProperty = MetaverseObjectProperty.Created;
        });

        using (var jim = NewJim(QueryTrackingBehavior.TrackAll))
            await jim.Seeding.SeedAsync();

        using var read = NewJim();
        var stored = await read.Search.GetPredefinedSearchAsync(PredefinedSearch.HaveLeftUri);
        Assert.That(stored!.GetDefaultSort().SortKey, Is.EqualTo(MetaverseObjectHeader.CreatedSortKey));
    }

    [TestCase(QueryTrackingBehavior.NoTracking)]
    [TestCase(QueryTrackingBehavior.TrackAll)]
    public async Task UpdatePredefinedSearchAsync_SortByAColumn_RoundTripsAndWritesNothingElseAsync(QueryTrackingBehavior tracking)
    {
        var departmentId = await AttributeIdAsync(Constants.BuiltInAttributes.Department);
        var attributesBefore = await RowVersionsAsync("MetaverseAttributes");
        var columnsBefore = await RowVersionsAsync("PredefinedSearchAttributes");

        await UpdateSortAsync(PredefinedSearch.LeavingSoonUri, search =>
        {
            search.DefaultSortAttributeId = departmentId;
            search.DefaultSortDescending = true;
        }, tracking);

        using var jim = NewJim();
        var stored = await jim.Search.GetPredefinedSearchAsync(PredefinedSearch.LeavingSoonUri);
        var attributesAfter = await RowVersionsAsync("MetaverseAttributes");
        var columnsAfter = await RowVersionsAsync("PredefinedSearchAttributes");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stored!.DefaultSortAttributeId, Is.EqualTo(departmentId));
            Assert.That(stored.GetDefaultSort(), Is.EqualTo((Constants.BuiltInAttributes.Department, true)));
            Assert.That(stored.MetaverseObjectType.Name, Is.EqualTo(Constants.BuiltInObjectTypes.User));
            Assert.That(attributesAfter, Is.EqualTo(attributesBefore), "no Metaverse Attribute row may be written");
            Assert.That(columnsAfter, Is.EqualTo(columnsBefore), "no column row may be written");
        }
    }

    [Test]
    public async Task UpdatePredefinedSearchAsync_SortByCreated_RoundTripsAsync()
    {
        await UpdateSortAsync(PredefinedSearch.LeavingSoonUri, search =>
        {
            search.DefaultSortAttributeId = null;
            search.DefaultSortProperty = MetaverseObjectProperty.Created;
        });

        using var jim = NewJim();
        var stored = await jim.Search.GetPredefinedSearchAsync(PredefinedSearch.LeavingSoonUri);
        Assert.That(stored!.GetDefaultSort(), Is.EqualTo((MetaverseObjectHeader.CreatedSortKey, false)));
    }

    [Test]
    public async Task UpdatePredefinedSearchAsync_SortByAnAttributeThatIsNotAColumn_IsRefusedAsync()
    {
        var startDateId = await AttributeIdAsync(Constants.BuiltInAttributes.EmployeeStartDate);

        await AssertRefusedAsync(search => search.DefaultSortAttributeId = startDateId, "not one of its columns");
    }

    [TestCase(AttributeDataType.Text, AttributePlurality.MultiValued)]
    [TestCase(AttributeDataType.Reference, AttributePlurality.SingleValued)]
    public async Task UpdatePredefinedSearchAsync_SortByAnUnsortableColumn_IsRefusedAsync(AttributeDataType type, AttributePlurality plurality)
    {
        var attributeId = await AddCustomColumnAsync(PredefinedSearch.LeavingSoonUri, type, plurality);

        await AssertRefusedAsync(search => search.DefaultSortAttributeId = attributeId, CustomAttributeName);
    }

    [Test]
    public async Task UpdatePredefinedSearchAsync_BothKindsOfSort_IsRefusedAsync()
    {
        await AssertRefusedAsync(search => search.DefaultSortProperty = MetaverseObjectProperty.Created, "not both");
    }

    [Test]
    public async Task UpdatePredefinedSearchAsync_UndefinedProperty_IsRefusedAsync()
    {
        await AssertRefusedAsync(search =>
        {
            search.DefaultSortAttributeId = null;
            search.DefaultSortProperty = (MetaverseObjectProperty)99;
        }, "99");
    }

    [Test]
    public async Task UpdatePredefinedSearchAsync_SortNoLongerSortable_DoesNotBlockOtherChangesAsync()
    {
        var attributeId = await AddCustomColumnAsync(PredefinedSearch.LeavingSoonUri, AttributeDataType.Text, AttributePlurality.SingleValued);
        await UpdateSortAsync(PredefinedSearch.LeavingSoonUri, search => search.DefaultSortAttributeId = attributeId);
        await using (var ctx = NewContext())
            await ctx.MetaverseAttributes.Where(a => a.Id == attributeId)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.AttributePlurality, AttributePlurality.MultiValued));

        await UpdateSortAsync(PredefinedSearch.LeavingSoonUri, search => search.IsEnabled = false);

        using var jim = NewJim();
        var stored = await jim.Search.GetPredefinedSearchAsync(PredefinedSearch.LeavingSoonUri);
        Assert.That(stored!.IsEnabled, Is.False);
    }

    [Test]
    public async Task CascadeDeleteMetaverseAttributeAsync_SortAttribute_ClearsTheSortAsync()
    {
        var attributeId = await SortLeavingSoonByCustomAttributeDescendingAsync();

        await using (var ctx = NewContext())
            await new PostgresDataRepository(ctx).Metaverse.CascadeDeleteMetaverseAttributeAsync(attributeId);

        await AssertSortClearedAsync();
    }

    [Test]
    public async Task CascadeUnassignAttributeFromObjectTypeAsync_SortAttribute_ClearsTheSortAsync()
    {
        var attributeId = await SortLeavingSoonByCustomAttributeDescendingAsync();
        int userTypeId;
        await using (var ctx = NewContext())
            userTypeId = (await ctx.MetaverseObjectTypes.SingleAsync(t => t.Name == Constants.BuiltInObjectTypes.User)).Id;

        await using (var ctx = NewContext())
            await new PostgresDataRepository(ctx).Metaverse.CascadeUnassignAttributeFromObjectTypeAsync(attributeId, userTypeId);

        await AssertSortClearedAsync();
    }

    [Test]
    public async Task ResetSystemAsync_BuiltInSearchSortedByACustomAttribute_ClearsTheSortAsync()
    {
        await SortLeavingSoonByCustomAttributeDescendingAsync();

        await using (var ctx = NewContext())
            await new PostgresDataRepository(ctx).System.ResetSystemAsync(includeAdministrators: false);

        await AssertSortClearedAsync();
    }

    [Test]
    public async Task HeadersReadWithTheDefaultSort_LeavingSoon_PutsTheSoonestLeaverFirstAsync()
    {
        await using (var ctx = NewContext(QueryTrackingBehavior.TrackAll))
        {
            var type = await ctx.MetaverseObjectTypes.SingleAsync(t => t.Name == Constants.BuiltInObjectTypes.User);
            var end = await ctx.MetaverseAttributes.SingleAsync(a => a.Name == Constants.BuiltInAttributes.EmployeeEndDate);
            foreach (var (name, days) in new[] { ("Alice", 20), ("Zoe", 2) })
            {
                var user = new MetaverseObject { Type = type, CachedDisplayName = name };
                user.AttributeValues.Add(new MetaverseObjectAttributeValue { Attribute = end, DateTimeValue = DateTime.UtcNow.Date.AddDays(days) });
                ctx.MetaverseObjects.Add(user);
            }
            await ctx.SaveChangesAsync();
        }

        using var jim = NewJim();
        var search = await jim.Search.GetPredefinedSearchAsync(PredefinedSearch.LeavingSoonUri);
        var (sortKey, descending) = search!.GetDefaultSort();

        var result = await jim.Metaverse.GetMetaverseObjectHeadersPagedAsync(search, 1, 10, sortBy: sortKey, sortDescending: descending);

        Assert.That(result.Results.Select(r => r.CachedDisplayName), Is.EqualTo(new[] { "Zoe", "Alice" }));
    }

    private async Task UpdateSortAsync(string uri, Action<PredefinedSearch> change, QueryTrackingBehavior tracking = QueryTrackingBehavior.NoTracking)
    {
        using var jim = NewJim(tracking);
        var full = await NewJim().Search.GetPredefinedSearchAsync(uri);
        var core = await jim.Search.GetPredefinedSearchCoreAsync(full!.Id);
        change(core!);
        await jim.Search.UpdatePredefinedSearchAsync(core!);
    }

    private async Task AssertRefusedAsync(Action<PredefinedSearch> change, string expectedInMessage)
    {
        var before = await RowVersionsAsync("PredefinedSearches");

        Assert.That(async () => await UpdateSortAsync(PredefinedSearch.LeavingSoonUri, change),
            Throws.ArgumentException.With.Message.Contain(expectedInMessage));

        Assert.That(await RowVersionsAsync("PredefinedSearches"), Is.EqualTo(before), "a refused change must write nothing");
    }

    private async Task<int> SortLeavingSoonByCustomAttributeDescendingAsync()
    {
        var attributeId = await AddCustomColumnAsync(PredefinedSearch.LeavingSoonUri, AttributeDataType.Text, AttributePlurality.SingleValued);
        await UpdateSortAsync(PredefinedSearch.LeavingSoonUri, search =>
        {
            search.DefaultSortAttributeId = attributeId;
            search.DefaultSortDescending = true;
        });
        return attributeId;
    }

    private async Task AssertSortClearedAsync()
    {
        await using var ctx = NewContext();
        var stored = await ctx.PredefinedSearches.SingleAsync(s => s.Uri == PredefinedSearch.LeavingSoonUri);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stored.DefaultSortAttributeId, Is.Null);
            Assert.That(stored.DefaultSortDescending, Is.False);
        }
    }

    private async Task<int> AddCustomColumnAsync(string uri, AttributeDataType type, AttributePlurality plurality)
    {
        await using var ctx = NewContext(QueryTrackingBehavior.TrackAll);
        var userType = await ctx.MetaverseObjectTypes.SingleAsync(t => t.Name == Constants.BuiltInObjectTypes.User);
        var search = await ctx.PredefinedSearches.Include(s => s.Attributes).SingleAsync(s => s.Uri == uri);
        var attribute = new MetaverseAttribute { Name = CustomAttributeName, Type = type, AttributePlurality = plurality, MetaverseObjectTypes = [userType] };
        search.Attributes.Add(new PredefinedSearchAttribute { MetaverseAttribute = attribute, Position = 20 });
        await ctx.SaveChangesAsync();
        return attribute.Id;
    }

    private async Task<int> AttributeIdAsync(string name)
    {
        await using var ctx = NewContext();
        return (await ctx.MetaverseAttributes.SingleAsync(a => a.Name == name)).Id;
    }

    /// <summary>PostgreSQL's per-row version, which changes whenever a row is rewritten, even with the same values.</summary>
    private async Task<List<string>> RowVersionsAsync(string table)
    {
        await using var ctx = NewContext();
#pragma warning disable EF1002 // The table name is a constant from this fixture.
        return await ctx.Database
            .SqlQueryRaw<string>($"""SELECT "Id"::text || ':' || xmin::text AS "Value" FROM "{table}" ORDER BY "Id" """)
            .ToListAsync();
#pragma warning restore EF1002
    }
}
