// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.PostgresData;
using JIM.TestSupport;
using JIM.Utilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Real-PostgreSQL verification of the offset/count header read
/// (<see cref="JIM.Application.Servers.MetaverseServer.GetMetaverseObjectHeadersRangeAsync"/>) that backs the
/// virtualised (infinite-scroll) Metaverse Object list. Like the paged reader it shares, this method is hand-written
/// raw PostgreSQL (OFFSET/LIMIT over a projected header query), so the EF Core in-memory provider cannot execute it;
/// the windowing and total-count semantics are only verifiable against a real database.
/// </summary>
/// <remarks>
/// Opt-in via the same <c>JIM_TEST_RESET_*</c> environment variables as the other database-backed tests; ignored
/// when <c>JIM_TEST_RESET_DB</c> is absent.
/// </remarks>
[TestFixture]
[Category("RequiresPostgres")]
public class MetaverseObjectHeaderRangeDatabaseTests
{
    private string _connectionString = null!;

    private JimDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        return new JimDbContext(options);
    }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL header-range tests.");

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
    /// Seeds a User type and <paramref name="count"/> objects named "User 01", "User 02", ... (zero-padded so
    /// lexical order matches numeric order), then persists a criteria-free Predefined Search over the type (which
    /// matches every object of the type). Returns the search id.
    /// </summary>
    private async Task<int> SeedAsync(int count)
    {
        await using var ctx = NewContext();
        var type = new MetaverseObjectType { Name = "User", PluralName = "Users", BuiltIn = true };
        ctx.MetaverseObjectTypes.Add(type);

        for (var i = 1; i <= count; i++)
            ctx.MetaverseObjects.Add(new MetaverseObject { Type = type, CachedDisplayName = $"User {i:D2}" });

        var search = new PredefinedSearch { Name = "All Users", Uri = "all-users", MetaverseObjectType = type };
        ctx.PredefinedSearches.Add(search);
        await ctx.SaveChangesAsync();
        return search.Id;
    }

    private async Task<(JimApplication Jim, PredefinedSearch Search)> LoadAsync(int searchId)
    {
        var jim = new JimApplication(new PostgresDataRepository(NewContext()));
        var search = await jim.Search.GetPredefinedSearchAsync(searchId);
        Assert.That(search, Is.Not.Null);
        return (jim, search!);
    }

    private static readonly string DisplayName = Constants.BuiltInAttributes.DisplayName;

    [Test]
    public async Task Range_FirstWindow_ReturnsLeadingSliceAndFullTotalAsync()
    {
        var searchId = await SeedAsync(10);
        var (jim, search) = await LoadAsync(searchId);

        var result = await jim.Metaverse.GetMetaverseObjectHeadersRangeAsync(search, offset: 0, count: 3, sortBy: DisplayName, sortDescending: false);

        Assert.That(result.TotalResults, Is.EqualTo(10));
        Assert.That(result.Results.Select(r => r.CachedDisplayName), Is.EqualTo(new[] { "User 01", "User 02", "User 03" }));
    }

    [Test]
    public async Task Range_SortedByCreated_UsesTheObjectsOwnDate_NotAnAttributeOfThatNameAsync([Values] bool descending)
    {
        var searchId = await SeedAsync(3);
        await using (var ctx = NewContext())
        {
            // The attribute's values run the opposite way to the objects' own dates, so sorting by it reverses the list.
            var attribute = new MetaverseAttribute { Name = "Created", Type = AttributeDataType.Number };
            ctx.MetaverseAttributes.Add(attribute);
            var users = await ctx.MetaverseObjects.AsTracking().OrderBy(o => o.CachedDisplayName).ToListAsync();
            for (var i = 0; i < users.Count; i++)
            {
                users[i].Created = new DateTime(2026, 1, 1 + i, 0, 0, 0, DateTimeKind.Utc);
                users[i].AttributeValues.Add(new MetaverseObjectAttributeValue { Attribute = attribute, IntValue = users.Count - i });
            }
            await ctx.SaveChangesAsync();
        }
        var (jim, search) = await LoadAsync(searchId);

        var result = await jim.Metaverse.GetMetaverseObjectHeadersRangeAsync(search, offset: 0, count: 3,
            sortBy: MetaverseObjectHeader.CreatedSortKey, sortDescending: descending);

        var oldestFirst = new[] { "User 01", "User 02", "User 03" };
        Assert.That(result.Results.Select(r => r.CachedDisplayName), Is.EqualTo(descending ? oldestFirst.Reverse() : oldestFirst));
    }

    [Test]
    public async Task Range_SortedByUpdated_PutsAnObjectThatNeverChangedAsLeastRecentlyUpdatedAsync([Values] bool descending)
    {
        var searchId = await SeedAsync(3);
        var firstChange = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        await using (var ctx = NewContext())
        {
            // User 01 never changed; User 02 changed last.
            var users = await ctx.MetaverseObjects.AsTracking().OrderBy(o => o.CachedDisplayName).ToListAsync();
            users[1].LastUpdated = firstChange.AddDays(1);
            users[2].LastUpdated = firstChange;
            await ctx.SaveChangesAsync();
        }
        var (jim, search) = await LoadAsync(searchId);

        var result = await jim.Metaverse.GetMetaverseObjectHeadersRangeAsync(search, offset: 0, count: 3,
            sortBy: MetaverseObjectHeader.UpdatedSortKey, sortDescending: descending);

        var leastRecentFirst = new (string?, DateTime?)[] { ("User 01", null), ("User 03", firstChange), ("User 02", firstChange.AddDays(1)) };
        Assert.That(result.Results.Select(r => (r.CachedDisplayName, r.LastUpdated)),
            Is.EqualTo(descending ? leastRecentFirst.Reverse() : leastRecentFirst));
    }

    [Test]
    public async Task Range_SortedByCreated_ObjectsCreatedTogether_EachAppearInExactlyOneWindowAsync([Values] bool descending)
    {
        // An import creates many objects in the same instant; unless ties have an order, windows repeat and skip rows.
        const int count = 200;
        var searchId = await SeedAsync(count);
        await using (var ctx = NewContext())
            await ctx.MetaverseObjects.ExecuteUpdateAsync(s => s.SetProperty(o => o.Created, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        var (jim, search) = await LoadAsync(searchId);

        var seen = new List<Guid>();
        for (var offset = 0; offset < count; offset += 20)
        {
            var window = await jim.Metaverse.GetMetaverseObjectHeadersRangeAsync(search, offset, count: 20,
                sortBy: MetaverseObjectHeader.CreatedSortKey, sortDescending: descending);
            seen.AddRange(window.Results.Select(r => r.Id));
        }

        Assert.That(seen, Is.Unique);
        Assert.That(seen, Has.Count.EqualTo(count));
    }

    [Test]
    public async Task Range_MidWindow_ReturnsCorrectSliceAtAbsoluteOffsetAsync()
    {
        var searchId = await SeedAsync(10);
        var (jim, search) = await LoadAsync(searchId);

        var result = await jim.Metaverse.GetMetaverseObjectHeadersRangeAsync(search, offset: 3, count: 3, sortBy: DisplayName, sortDescending: false);

        Assert.That(result.TotalResults, Is.EqualTo(10));
        Assert.That(result.Results.Select(r => r.CachedDisplayName), Is.EqualTo(new[] { "User 04", "User 05", "User 06" }));
    }

    [Test]
    public async Task Range_WindowStraddlingEnd_ReturnsRemainderAsync()
    {
        var searchId = await SeedAsync(10);
        var (jim, search) = await LoadAsync(searchId);

        var result = await jim.Metaverse.GetMetaverseObjectHeadersRangeAsync(search, offset: 9, count: 5, sortBy: DisplayName, sortDescending: false);

        Assert.That(result.TotalResults, Is.EqualTo(10));
        Assert.That(result.Results.Select(r => r.CachedDisplayName), Is.EqualTo(new[] { "User 10" }));
    }

    [Test]
    public async Task Range_OffsetBeyondEnd_ReturnsEmptyButPreservesTotalAsync()
    {
        var searchId = await SeedAsync(10);
        var (jim, search) = await LoadAsync(searchId);

        var result = await jim.Metaverse.GetMetaverseObjectHeadersRangeAsync(search, offset: 100, count: 10, sortBy: DisplayName, sortDescending: false);

        // The virtualiser sizes the scroll area from TotalResults, so it must stay correct past the last window.
        Assert.That(result.TotalResults, Is.EqualTo(10));
        Assert.That(result.Results, Is.Empty);
    }

    [Test]
    public async Task Range_FullWindow_MatchesPagedReaderAsync()
    {
        var searchId = await SeedAsync(10);
        var (jim, search) = await LoadAsync(searchId);

        var range = await jim.Metaverse.GetMetaverseObjectHeadersRangeAsync(search, offset: 0, count: 10, sortBy: DisplayName, sortDescending: false);
        var paged = await jim.Metaverse.GetMetaverseObjectHeadersPagedAsync(search, page: 1, pageSize: 10, sortBy: DisplayName, sortDescending: false);

        Assert.That(range.TotalResults, Is.EqualTo(paged.TotalResults));
        Assert.That(range.Results.Select(r => r.CachedDisplayName), Is.EqualTo(paged.Results.Select(r => r.CachedDisplayName)));
    }

    [Test]
    public async Task Range_CountAboveCap_ClampsToFiveHundredAsync()
    {
        var searchId = await SeedAsync(505);
        var (jim, search) = await LoadAsync(searchId);

        var result = await jim.Metaverse.GetMetaverseObjectHeadersRangeAsync(search, offset: 0, count: 1000, sortBy: DisplayName, sortDescending: false);

        using (Assert.EnterMultipleScope())
        {
            // The window is clamped to bound latency, while the total still reflects every matching object. The cap is
            // 500 rather than the paged reader's 100 because nothing here is a person choosing a page size: the
            // virtualiser asks for as many rows as the viewport needs, and a clamp it can reach silently renders the
            // shortfall as blank rows. See the cap's own comment in MetaverseRepository for how 500 was derived.
            Assert.That(result.TotalResults, Is.EqualTo(505));
            Assert.That(result.Results, Has.Count.EqualTo(500));
        }
    }

    [Test]
    public async Task Range_TotalCountNotRequested_ReturnsWindowWithNoTotalAsync()
    {
        var searchId = await SeedAsync(10);
        var (jim, search) = await LoadAsync(searchId);

        var result = await jim.Metaverse.GetMetaverseObjectHeadersRangeAsync(
            search, offset: 3, count: 3, sortBy: DisplayName, sortDescending: false, includeTotalCount: false);

        using (Assert.EnterMultipleScope())
        {
            // Null rather than zero: the count query did not run, and zero would read as "nothing matches", which is
            // the one wrong answer a caller cannot distinguish from a real result.
            Assert.That(result.TotalResults, Is.Null);
            Assert.That(result.Results.Select(r => r.CachedDisplayName), Is.EqualTo(new[] { "User 04", "User 05", "User 06" }));
        }
    }

    [Test]
    public async Task Range_TotalCountNotRequested_ReturnsTheSameWindowAsACountedReadAsync()
    {
        var searchId = await SeedAsync(10);
        var (jim, search) = await LoadAsync(searchId);

        // Skipping the count must change what the caller is told about the total and nothing else; the window itself
        // comes from the same filtered, sorted query either way.
        var counted = await jim.Metaverse.GetMetaverseObjectHeadersRangeAsync(
            search, offset: 5, count: 4, sortBy: DisplayName, sortDescending: true);
        var uncounted = await jim.Metaverse.GetMetaverseObjectHeadersRangeAsync(
            search, offset: 5, count: 4, sortBy: DisplayName, sortDescending: true, includeTotalCount: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(counted.TotalResults, Is.EqualTo(10));
            Assert.That(uncounted.TotalResults, Is.Null);
            Assert.That(uncounted.Results.Select(r => r.CachedDisplayName),
                Is.EqualTo(counted.Results.Select(r => r.CachedDisplayName)));
        }
    }

    // ─── sorting by a non-text attribute ───

    /// <summary>
    /// Seeds four users holding one value each of <paramref name="attributeType"/>, save the last, which holds none.
    /// The values run Bob, Carol, Alice from lowest to highest, so neither name order nor creation order passes for a
    /// sort by value. The search lists the attribute only when <paramref name="listed"/>.
    /// </summary>
    private async Task<int> SeedTypedAsync(AttributeDataType attributeType, bool listed)
    {
        await using var ctx = NewContext();
        var type = new MetaverseObjectType { Name = "User", PluralName = "Users", BuiltIn = true };
        var attribute = new MetaverseAttribute { Name = "Sorted", Type = attributeType, AttributePlurality = AttributePlurality.SingleValued, BuiltIn = true };
        type.Attributes.Add(attribute);
        ctx.MetaverseObjectTypes.Add(type);

        var ranks = new[] { ("Alice", 10), ("Bob", 2), ("Carol", 9) };
        foreach (var (name, rank) in ranks)
        {
            var user = new MetaverseObject { Type = type, CachedDisplayName = name };
            user.AttributeValues.Add(ValueOf(attribute, rank));
            ctx.MetaverseObjects.Add(user);
        }
        ctx.MetaverseObjects.Add(new MetaverseObject { Type = type, CachedDisplayName = "Dave" });

        var search = new PredefinedSearch { Name = "All Users", Uri = "all-users", MetaverseObjectType = type };
        if (listed)
            search.Attributes.Add(new PredefinedSearchAttribute { MetaverseAttribute = attribute });
        ctx.PredefinedSearches.Add(search);
        await ctx.SaveChangesAsync();
        return search.Id;
    }

    // Ranks 2, 9 and 10 sort differently as text ("10" first), so a sort that compares text is caught too.
    private static MetaverseObjectAttributeValue ValueOf(MetaverseAttribute attribute, int rank) => attribute.Type switch
    {
        AttributeDataType.DateTime => new() { Attribute = attribute, DateTimeValue = new DateTime(2026, 1, rank, 0, 0, 0, DateTimeKind.Utc) },
        AttributeDataType.Number => new() { Attribute = attribute, IntValue = rank },
        AttributeDataType.LongNumber => new() { Attribute = attribute, LongValue = rank },
        AttributeDataType.Decimal => new() { Attribute = attribute, DecimalValue = rank },
        AttributeDataType.Guid => new() { Attribute = attribute, GuidValue = new Guid(rank, 0, 0, new byte[8]) },
        _ => throw new ArgumentOutOfRangeException(nameof(attribute))
    };

    [Test]
    public async Task Range_SortedByNonTextAttribute_OrdersByItsValueWithNoValueLastAsync(
        [Values(AttributeDataType.DateTime, AttributeDataType.Number, AttributeDataType.LongNumber, AttributeDataType.Decimal, AttributeDataType.Guid)] AttributeDataType attributeType,
        [Values] bool listed)
    {
        var searchId = await SeedTypedAsync(attributeType, listed);
        var (jim, search) = await LoadAsync(searchId);

        var ascending = await jim.Metaverse.GetMetaverseObjectHeadersRangeAsync(search, offset: 0, count: 10, sortBy: "sorted", sortDescending: false);
        var descending = await jim.Metaverse.GetMetaverseObjectHeadersRangeAsync(search, offset: 0, count: 10, sortBy: "sorted", sortDescending: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ascending.Results.Select(r => r.CachedDisplayName), Is.EqualTo(new[] { "Bob", "Carol", "Alice", "Dave" }));
            Assert.That(descending.Results.Select(r => r.CachedDisplayName), Is.EqualTo(new[] { "Alice", "Carol", "Bob", "Dave" }));
        }
    }

    [Test]
    public async Task Range_SortedByBooleanAttribute_OrdersFalseTrueThenNoValueAsync()
    {
        await using (var ctx = NewContext())
        {
            var type = new MetaverseObjectType { Name = "User", PluralName = "Users", BuiltIn = true };
            var enabled = new MetaverseAttribute { Name = "Enabled", Type = AttributeDataType.Boolean, AttributePlurality = AttributePlurality.SingleValued, BuiltIn = true };
            type.Attributes.Add(enabled);
            ctx.MetaverseObjectTypes.Add(type);
            ctx.MetaverseObjects.Add(new MetaverseObject { Type = type, CachedDisplayName = "None" });
            ctx.MetaverseObjects.Add(new MetaverseObject { Type = type, CachedDisplayName = "On", AttributeValues = { new MetaverseObjectAttributeValue { Attribute = enabled, BoolValue = true } } });
            ctx.MetaverseObjects.Add(new MetaverseObject { Type = type, CachedDisplayName = "Off", AttributeValues = { new MetaverseObjectAttributeValue { Attribute = enabled, BoolValue = false } } });
            var searchToSave = new PredefinedSearch { Name = "All Users", Uri = "all-users", MetaverseObjectType = type };
            searchToSave.Attributes.Add(new PredefinedSearchAttribute { MetaverseAttribute = enabled });
            ctx.PredefinedSearches.Add(searchToSave);
            await ctx.SaveChangesAsync();
        }

        var jim = new JimApplication(new PostgresDataRepository(NewContext()));
        var search = await jim.Search.GetPredefinedSearchAsync("all-users");

        var result = await jim.Metaverse.GetMetaverseObjectHeadersRangeAsync(search!, offset: 0, count: 10, sortBy: "Enabled", sortDescending: false);

        Assert.That(result.Results.Select(r => r.CachedDisplayName), Is.EqualTo(new[] { "Off", "On", "None" }));
    }
}
