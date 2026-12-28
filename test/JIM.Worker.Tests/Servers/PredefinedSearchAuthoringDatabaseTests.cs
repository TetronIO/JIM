// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Exceptions;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Search;
using JIM.PostgresData;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Creating, editing and deleting Predefined Searches against PostgreSQL, with the no-tracking context JIM.Web runs.
/// </summary>
/// <remarks>
/// Opt-in via the same <c>JIM_TEST_RESET_*</c> environment variables as the other database-backed tests; ignored
/// when <c>JIM_TEST_RESET_DB</c> is absent.
/// </remarks>
[TestFixture]
[Category("RequiresPostgres")]
public class PredefinedSearchAuthoringDatabaseTests
{
    private static readonly string Department = Constants.BuiltInAttributes.Department;
    private static readonly string DisplayName = Constants.BuiltInAttributes.DisplayName;
    private static readonly string StartDate = Constants.BuiltInAttributes.EmployeeStartDate;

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
        new(new PostgresDataRepository(NewContext(tracking))) { CredentialProtection = new SeedingTestHarness.FakeProtection() };

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL Predefined Search tests.");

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

    // -- Create ------------------------------------------------------------------------------------------------------

    [TestCase(QueryTrackingBehavior.NoTracking)]
    [TestCase(QueryTrackingBehavior.TrackAll)]
    public async Task CreatePredefinedSearchAsync_ValidSearch_RoundTripsWithColumnsInTheOrderGivenAsync(QueryTrackingBehavior tracking)
    {
        var columns = await AttributeIdsAsync(Department, DisplayName, StartDate);

        var created = await CreateAsync("  Starters ", "starters-1", columns, s => s.DefaultSortAttributeId = columns[2], tracking, "for HR");

        using var jim = NewJim();
        var stored = await jim.Search.GetPredefinedSearchAsync(created.Id);
        var activity = await SingleActivityAsync(ActivityTargetOperationType.Create, created.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(created.Id, Is.GreaterThan(0));
            Assert.That(stored!.Name, Is.EqualTo("Starters"));
            Assert.That(stored.Uri, Is.EqualTo("starters-1"));
            Assert.That(stored.BuiltIn, Is.False);
            Assert.That(stored.IsEnabled, Is.True);
            Assert.That(stored.IsDefaultForMetaverseObjectType, Is.False);
            Assert.That(stored.MetaverseObjectType.Name, Is.EqualTo(Constants.BuiltInObjectTypes.User));
            Assert.That(stored.Attributes.Select(a => (a.MetaverseAttribute.Id, a.Position)),
                Is.EqualTo(new[] { (columns[0], 0), (columns[1], 1), (columns[2], 2) }));
            Assert.That(stored.DefaultSortAttributeId, Is.EqualTo(columns[2]));
            Assert.That(activity.ConfigurationChangeVersion, Is.EqualTo(1));
            Assert.That(activity.ChangeReason, Is.EqualTo("for HR"));
            Assert.That(activity.ConfigurationChangeSnapshot, Does.Contain("Starters"));
        }
    }

    [TestCase("", "a-uri", "needs a name")]
    [TestCase("   ", "a-uri", "needs a name")]
    [TestCase("A name", "", "needs a URI")]
    [TestCase("A name", "Has-Capitals", "cannot be used as a URI")]
    [TestCase("A name", "two--hyphens", "cannot be used as a URI")]
    [TestCase("A name", "-leading", "cannot be used as a URI")]
    [TestCase("A name", "with space", "cannot be used as a URI")]
    [TestCase("A name", "trailing-newline\n", "cannot be used as a URI")]
    public async Task CreatePredefinedSearchAsync_InvalidNameOrUri_IsRefusedAndWritesNothingAsync(string name, string uri, string expected)
    {
        var columns = await AttributeIdsAsync(DisplayName);

        await AssertCreateRefusedAsync<ArgumentException>(expected, () => CreateAsync(name, uri, columns));
    }

    [Test]
    public async Task CreatePredefinedSearchAsync_NameOrUriTooLong_IsRefusedAsync()
    {
        var columns = await AttributeIdsAsync(DisplayName);

        await AssertCreateRefusedAsync<ArgumentException>("at most 200", () => CreateAsync(new string('n', 201), "a-uri", columns));
        await AssertCreateRefusedAsync<ArgumentException>("at most 200", () => CreateAsync("A name", new string('u', 201), columns));
    }

    [Test]
    public async Task CreatePredefinedSearchAsync_NameTakenIgnoringCaseAndSpaces_IsAConflictAsync()
    {
        var columns = await AttributeIdsAsync(DisplayName);
        await CreateAsync("Starters", "starters-1", columns);

        await AssertCreateRefusedAsync<NameConflictException>("already a Predefined Search named 'Starters'",
            () => CreateAsync("  sTARTERS ", "starters-2", columns));
    }

    [Test]
    public async Task CreatePredefinedSearchAsync_UriTaken_IsAConflictAsync()
    {
        var columns = await AttributeIdsAsync(DisplayName);

        await AssertCreateRefusedAsync<NameConflictException>("already uses the URI 'users'",
            () => CreateAsync("Another", "users", columns));
    }

    [Test]
    public async Task CreatePredefinedSearchAsync_UnusableColumns_AreRefusedAsync()
    {
        var displayName = (await AttributeIdsAsync(DisplayName))[0];
        var binary = await AddAttributeAsync("Binary Thing", AttributeDataType.Binary, bindToUser: true);
        var unbound = await AddAttributeAsync("Unbound Thing", AttributeDataType.Text, bindToUser: false);

        await AssertCreateRefusedAsync<ArgumentException>("at least one column", () => CreateAsync("A", "a", []));
        await AssertCreateRefusedAsync<ArgumentException>("more than once", () => CreateAsync("A", "a", [displayName, displayName]));
        await AssertCreateRefusedAsync<ArgumentException>("Binary", () => CreateAsync("A", "a", [displayName, binary]));
        await AssertCreateRefusedAsync<ArgumentException>("not assigned", () => CreateAsync("A", "a", [unbound]));
        await AssertCreateRefusedAsync<ArgumentException>("not assigned", () => CreateAsync("A", "a", [int.MaxValue]));
    }

    [Test]
    public async Task CreatePredefinedSearchAsync_UnknownObjectType_IsRefusedAsync()
    {
        var columns = await AttributeIdsAsync(DisplayName);

        await AssertCreateRefusedAsync<ArgumentException>("no Metaverse Object Type", async () =>
        {
            using var jim = NewJim();
            return await jim.Search.CreatePredefinedSearchAsync(new PredefinedSearch { Name = "A", Uri = "a" }, int.MaxValue, columns);
        });
    }

    [Test]
    public async Task CreatePredefinedSearchAsync_SortNotAmongColumns_IsRefusedAsync()
    {
        var columns = await AttributeIdsAsync(DisplayName, StartDate);

        await AssertCreateRefusedAsync<ArgumentException>("not one of its columns",
            () => CreateAsync("A", "a", [columns[0]], s => s.DefaultSortAttributeId = columns[1]));
    }

    // -- Update ------------------------------------------------------------------------------------------------------

    [TestCase(QueryTrackingBehavior.NoTracking)]
    [TestCase(QueryTrackingBehavior.TrackAll)]
    public async Task UpdatePredefinedSearchAsync_EverythingAtOnce_IsOneActivityAndOneChangeAsync(QueryTrackingBehavior tracking)
    {
        var columns = await AttributeIdsAsync(DisplayName, Department, StartDate);
        var created = await CreateAsync("Starters", "starters-1", [columns[0], columns[1]]);
        var rowsBefore = await ColumnRowIdsAsync(created.Id);

        await UpdateAsync(created.Id, s =>
        {
            s.Name = " New Starters ";
            s.Uri = "new-starters";
            s.IsEnabled = false;
            s.DefaultSortAttributeId = columns[2];
        }, [columns[2], columns[0]], tracking);

        using var jim = NewJim();
        var stored = await jim.Search.GetPredefinedSearchAsync(created.Id);
        var activity = await SingleActivityAsync(ActivityTargetOperationType.Update, created.Id);
        var rowsAfter = await ColumnRowIdsAsync(created.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((stored!.Name, stored.Uri, stored.IsEnabled), Is.EqualTo(("New Starters", "new-starters", false)));
            Assert.That(stored.Attributes.Select(a => (a.MetaverseAttribute.Id, a.Position)), Is.EqualTo(new[] { (columns[2], 0), (columns[0], 1) }));
            Assert.That(stored.DefaultSortAttributeId, Is.EqualTo(columns[2]));
            Assert.That(stored.MetaverseObjectType.Name, Is.EqualTo(Constants.BuiltInObjectTypes.User));
            Assert.That(rowsAfter[columns[0]], Is.EqualTo(rowsBefore[columns[0]]), "a column that stays keeps its row");
            Assert.That(activity.ConfigurationChangeVersion, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task UpdatePredefinedSearchAsync_ColumnsReorderedOnly_RecordsANewVersionAsync()
    {
        var columns = await AttributeIdsAsync(DisplayName, Department);
        var created = await CreateAsync("Starters", "starters-1", columns);

        await UpdateAsync(created.Id, _ => { }, [columns[1], columns[0]]);

        var activity = await SingleActivityAsync(ActivityTargetOperationType.Update, created.Id);
        Assert.That(activity.ConfigurationChangeVersion, Is.EqualTo(2));
    }

    [Test]
    public async Task UpdatePredefinedSearchAsync_RemovingTheSortColumn_NeedsANewSortAsync()
    {
        var columns = await AttributeIdsAsync(DisplayName, Department);
        var created = await CreateAsync("Starters", "starters-1", columns, s => s.DefaultSortAttributeId = columns[1]);
        var before = await ColumnRowIdsAsync(created.Id);

        Assert.That(async () => await UpdateAsync(created.Id, s => s.Name = "Renamed", [columns[0]]),
            Throws.ArgumentException.With.Message.Contain($"sorted by '{Department}'"));

        using (var jim = NewJim())
        {
            var unchanged = await jim.Search.GetPredefinedSearchAsync(created.Id);
            Assert.That(unchanged!.Name, Is.EqualTo("Starters"));
        }
        Assert.That(await ColumnRowIdsAsync(created.Id), Is.EqualTo(before));

        await UpdateAsync(created.Id, s => s.DefaultSortAttributeId = null, [columns[0]]);
        Assert.That((await ColumnRowIdsAsync(created.Id)).Keys, Is.EqualTo(new[] { columns[0] }));
    }

    [Test]
    public async Task UpdatePredefinedSearchAsync_NameOrUriOfAnotherSearch_IsAConflictAsync()
    {
        var columns = await AttributeIdsAsync(DisplayName);
        var created = await CreateAsync("Starters", "starters-1", columns);
        await CreateAsync("Leavers", "leavers-1", columns);

        Assert.That(async () => await UpdateAsync(created.Id, s => s.Name = "LEAVERS"), Throws.InstanceOf<NameConflictException>());
        Assert.That(async () => await UpdateAsync(created.Id, s => s.Uri = "leavers-1"), Throws.InstanceOf<NameConflictException>());
        Assert.That(async () => await UpdateAsync(created.Id, s => s.Name = "starters"), Throws.Nothing, "its own name in another case is no clash");
    }

    [Test]
    public async Task UpdatePredefinedSearchAsync_BuiltInNameOrUri_IsRefusedAsync()
    {
        var id = await SearchIdAsync("users");

        Assert.That(async () => await UpdateAsync(id, s => s.Name = "Staff"), Throws.InstanceOf<BuiltInPredefinedSearchException>());
        Assert.That(async () => await UpdateAsync(id, s => s.Uri = "staff"), Throws.InstanceOf<BuiltInPredefinedSearchException>());
    }

    [Test]
    public async Task UpdatePredefinedSearchAsync_BuiltInColumnsAndEnabled_CanChangeAsync()
    {
        var id = await SearchIdAsync("users");
        var columns = await AttributeIdsAsync(Department, DisplayName);

        await UpdateAsync(id, s => s.IsEnabled = false, columns);

        using var jim = NewJim();
        var stored = await jim.Search.GetPredefinedSearchAsync(id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stored!.IsEnabled, Is.False);
            Assert.That(stored.Attributes.Select(a => a.MetaverseAttribute.Id), Is.EqualTo(columns));
        }
    }

    // -- Lost races --------------------------------------------------------------------------------------------------

    [Test]
    public async Task SearchRepository_CreateWithAUriTakenMeanwhile_IsRefusedByTheIndexAsync()
    {
        var columns = await AttributeIdsAsync(DisplayName);
        var typeId = await UserTypeIdAsync();
        await using var ctx = NewContext();
        var repository = new PostgresDataRepository(ctx);

        Assert.That(async () => await repository.Search.CreatePredefinedSearchAsync(
                new PredefinedSearch { Name = "Racer", Uri = "USERS" }, typeId, columns),
            Throws.InstanceOf<NameNotUniqueException>());
        Assert.That(async () => await ctx.SaveChangesAsync(), Throws.Nothing, "nothing may be left pending on the context");
        Assert.That(await CountSearchesAsync("Racer"), Is.Zero);
    }

    [Test]
    public async Task SearchRepository_UpdateToAUriTakenMeanwhile_IsRefusedByTheIndexAsync()
    {
        var columns = await AttributeIdsAsync(DisplayName, Department);
        var created = await CreateAsync("Starters", "starters-1", [columns[0]]);
        var before = await ColumnRowIdsAsync(created.Id);
        await using var ctx = NewContext();
        var repository = new PostgresDataRepository(ctx);
        var core = await repository.Search.GetPredefinedSearchCoreAsync(created.Id);
        core!.Uri = "Users";

        Assert.That(async () => await repository.Search.UpdatePredefinedSearchAsync(core, [columns[1]]),
            Throws.InstanceOf<NameNotUniqueException>());
        Assert.That(async () => await ctx.SaveChangesAsync(), Throws.Nothing, "nothing may be left pending on the context");
        Assert.That(await ColumnRowIdsAsync(created.Id), Is.EqualTo(before), "the columns are written in the same transaction");
    }

    // -- Delete ------------------------------------------------------------------------------------------------------

    [TestCase(QueryTrackingBehavior.NoTracking)]
    [TestCase(QueryTrackingBehavior.TrackAll)]
    public async Task DeletePredefinedSearchAsync_Custom_RemovesItWithItsColumnsAndCriteriaAsync(QueryTrackingBehavior tracking)
    {
        var columns = await AttributeIdsAsync(DisplayName);
        var created = await CreateAsync("Starters", "starters-1", columns);
        using (var jim = NewJim())
        {
            var group = await jim.Search.CreatePredefinedSearchCriteriaGroupAsync(created.Id, null, SearchGroupType.All, 0);
            await jim.Search.CreatePredefinedSearchCriteriaGroupAsync(created.Id, group.Id, SearchGroupType.Any, 0);
        }

        bool deleted;
        using (var jim = NewJim(tracking))
            deleted = await jim.Search.DeletePredefinedSearchAsync(created.Id, changeReason: "not needed");

        await using var ctx = NewContext();
        var activity = await ctx.Activities.SingleAsync(a =>
            a.TargetType == ActivityTargetType.PredefinedSearch && a.TargetOperationType == ActivityTargetOperationType.Delete);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deleted, Is.True);
            Assert.That(await ctx.PredefinedSearches.AnyAsync(s => s.Id == created.Id), Is.False);
            Assert.That(await ctx.PredefinedSearchAttributes.AnyAsync(a => a.PredefinedSearch.Id == created.Id), Is.False);
            Assert.That(activity.TargetName, Is.EqualTo("Starters"));
            Assert.That(activity.ChangeReason, Is.EqualTo("not needed"));
            Assert.That(activity.ConfigurationChangeSnapshot, Does.Contain("starters-1"));
        }
    }

    [Test]
    public async Task DeletePredefinedSearchAsync_BuiltIn_IsRefusedAsync()
    {
        var id = await SearchIdAsync("users");
        using var jim = NewJim();

        Assert.That(async () => await jim.Search.DeletePredefinedSearchAsync(id), Throws.InstanceOf<BuiltInPredefinedSearchException>());

        await using var ctx = NewContext();
        Assert.That(await ctx.PredefinedSearches.AnyAsync(s => s.Id == id), Is.True);
    }

    [Test]
    public async Task DeletePredefinedSearchAsync_Unknown_ReturnsFalseAsync()
    {
        using var jim = NewJim();

        Assert.That(await jim.Search.DeletePredefinedSearchAsync(int.MaxValue), Is.False);
    }

    // -- Around the edges --------------------------------------------------------------------------------------------

    [Test]
    public async Task ResetSystemAsync_CustomSearch_IsRemovedAndABuiltInCanBeLeftWithNoColumnsAsync()
    {
        var custom = await AddAttributeAsync("Reset Thing", AttributeDataType.Text, bindToUser: true);
        var created = await CreateAsync("Starters", "starters-1", [custom]);
        var builtInId = await SearchIdAsync("users");
        await UpdateAsync(builtInId, s => s.DefaultSortAttributeId = null, [custom]);

        await using (var ctx = NewContext())
            await new PostgresDataRepository(ctx).System.ResetSystemAsync(includeAdministrators: false);

        await using var read = NewContext();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await read.PredefinedSearches.AnyAsync(s => s.Id == created.Id), Is.False);
            Assert.That(await read.PredefinedSearches.AnyAsync(s => s.Id == builtInId), Is.True);
            Assert.That(await read.PredefinedSearchAttributes.CountAsync(a => a.PredefinedSearch.Id == builtInId), Is.Zero);
        }
    }

    [Test]
    public async Task CascadeDeleteMetaverseAttributeAsync_OnlyColumn_LeavesTheSearchWithNoneAsync()
    {
        var custom = await AddAttributeAsync("Only Thing", AttributeDataType.Text, bindToUser: true);
        var created = await CreateAsync("Starters", "starters-1", [custom]);

        await using (var ctx = NewContext())
            await new PostgresDataRepository(ctx).Metaverse.CascadeDeleteMetaverseAttributeAsync(custom);

        using var jim = NewJim();
        var stored = await jim.Search.GetPredefinedSearchAsync(created.Id);
        var headers = await jim.Search.GetPredefinedSearchHeadersAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stored!.Attributes, Is.Empty);
            Assert.That(headers.Select(h => h.Id), Does.Contain(created.Id));
        }
    }

    // -- Helpers -----------------------------------------------------------------------------------------------------

    private async Task<PredefinedSearch> CreateAsync(string name, string uri, IReadOnlyList<int> columns,
        Action<PredefinedSearch>? change = null, QueryTrackingBehavior tracking = QueryTrackingBehavior.NoTracking, string? reason = null)
    {
        var search = new PredefinedSearch { Name = name, Uri = uri };
        change?.Invoke(search);
        var typeId = await UserTypeIdAsync();
        using var jim = NewJim(tracking);
        return await jim.Search.CreatePredefinedSearchAsync(search, typeId, columns, changeReason: reason);
    }

    private async Task UpdateAsync(int id, Action<PredefinedSearch> change, IReadOnlyList<int>? columns = null,
        QueryTrackingBehavior tracking = QueryTrackingBehavior.NoTracking)
    {
        using var jim = NewJim(tracking);
        var core = await jim.Search.GetPredefinedSearchCoreAsync(id);
        change(core!);
        await jim.Search.UpdatePredefinedSearchAsync(core!, columnAttributeIds: columns);
    }

    private async Task AssertCreateRefusedAsync<TException>(string expected, Func<Task<PredefinedSearch>> create) where TException : Exception
    {
        var before = await CountAsync();

        Assert.That(async () => await create(), Throws.InstanceOf<TException>().With.Message.Contain(expected));

        Assert.That(await CountAsync(), Is.EqualTo(before), "a refused create must write nothing");
    }

    private async Task<(int Searches, int Columns, int Activities)> CountAsync()
    {
        await using var ctx = NewContext();
        return (await ctx.PredefinedSearches.CountAsync(), await ctx.PredefinedSearchAttributes.CountAsync(),
            await ctx.Activities.CountAsync(a => a.TargetType == ActivityTargetType.PredefinedSearch));
    }

    private async Task<int> CountSearchesAsync(string name)
    {
        await using var ctx = NewContext();
        return await ctx.PredefinedSearches.CountAsync(s => s.Name == name);
    }

    /// <summary>The newest Activity of that operation on the search, asserting there is only one.</summary>
    private async Task<Activity> SingleActivityAsync(ActivityTargetOperationType operation, int searchId)
    {
        await using var ctx = NewContext();
        return await ctx.Activities.SingleAsync(a => a.PredefinedSearchId == searchId && a.TargetOperationType == operation);
    }

    private async Task<Dictionary<int, int>> ColumnRowIdsAsync(int searchId)
    {
        await using var ctx = NewContext();
        var columns = await ctx.PredefinedSearchAttributes
            .Where(a => a.PredefinedSearch.Id == searchId)
            .OrderBy(a => a.Position)
            .Select(a => new { AttributeId = a.MetaverseAttribute.Id, a.Id })
            .ToListAsync();
        return columns.ToDictionary(a => a.AttributeId, a => a.Id);
    }

    private async Task<int> SearchIdAsync(string uri)
    {
        await using var ctx = NewContext();
        return (await ctx.PredefinedSearches.SingleAsync(s => s.Uri == uri)).Id;
    }

    private async Task<int> UserTypeIdAsync()
    {
        await using var ctx = NewContext();
        return (await ctx.MetaverseObjectTypes.SingleAsync(t => t.Name == Constants.BuiltInObjectTypes.User)).Id;
    }

    private async Task<List<int>> AttributeIdsAsync(params string[] names)
    {
        await using var ctx = NewContext();
        var attributes = await ctx.MetaverseAttributes.Where(a => names.Contains(a.Name)).ToListAsync();
        return names.Select(n => attributes.Single(a => a.Name == n).Id).ToList();
    }

    private async Task<int> AddAttributeAsync(string name, AttributeDataType type, bool bindToUser)
    {
        await using var ctx = NewContext(QueryTrackingBehavior.TrackAll);
        var attribute = new MetaverseAttribute { Name = name, Type = type, AttributePlurality = AttributePlurality.SingleValued };
        if (bindToUser)
            attribute.MetaverseObjectTypes = [await ctx.MetaverseObjectTypes.SingleAsync(t => t.Name == Constants.BuiltInObjectTypes.User)];
        ctx.MetaverseAttributes.Add(attribute);
        await ctx.SaveChangesAsync();
        return attribute.Id;
    }
}
