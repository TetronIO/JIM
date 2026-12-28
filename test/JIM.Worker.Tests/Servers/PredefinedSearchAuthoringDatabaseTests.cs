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

    // -- Reserved URI ------------------------------------------------------------------------------------------------

    [Test]
    public async Task ReservedUri_IsRefusedOnCreateAndUpdateAsync()
    {
        var displayName = await AttributeIdsAsync(DisplayName);
        var custom = await CreateAsync("Starters", "starters-1", displayName);

        await AssertCreateRefusedAsync<ArgumentException>("'new' is reserved", () => CreateAsync("A", "new", displayName));
        Assert.That(async () => await UpdateAsync(custom.Id, s => s.Uri = "new"),
            Throws.InstanceOf<ArgumentException>().With.Message.Contain("'new' is reserved"));
    }

    // -- Create with criteria ----------------------------------------------------------------------------------------

    [TestCase(QueryTrackingBehavior.NoTracking)]
    [TestCase(QueryTrackingBehavior.TrackAll)]
    public async Task CreatePredefinedSearchAsync_NestedCriteria_AreSavedWithTheSearchAsOneChangeAsync(QueryTrackingBehavior tracking)
    {
        var ids = await AttributeIdsAsync(DisplayName, Department, StartDate);

        var created = await CreateAsync("Starters", "starters-1", [ids[0]], s =>
        {
            var first = Group(SearchGroupType.All,
                new PredefinedSearchCriteria { MetaverseAttributeId = ids[1], ComparisonType = SearchComparisonType.Equals, StringValue = "Finance", CaseSensitive = false, IntValue = 4 },
                new PredefinedSearchCriteria { MetaverseAttributeId = ids[2], ComparisonType = SearchComparisonType.GreaterThan, ValueMode = DateCriteriaValueMode.Relative, RelativeCount = 7, RelativeUnit = RelativeDateUnit.Days, RelativeDirection = RelativeDateDirection.Ago });
            first.ChildGroups.Add(Group(SearchGroupType.Any,
                new PredefinedSearchCriteria { MetaverseAttributeId = ids[0], ComparisonType = SearchComparisonType.HasValue, StringValue = "stale" }));
            s.CriteriaGroups.Add(first);
            s.CriteriaGroups.Add(Group(SearchGroupType.Any,
                new PredefinedSearchCriteria { MetaverseAttributeId = ids[2], ComparisonType = SearchComparisonType.LessThan, DateTimeValue = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Unspecified) }));
        }, tracking);

        using var jim = NewJim();
        var stored = await jim.Search.GetPredefinedSearchAsync(created.Id);
        var activity = await SingleActivityAsync(ActivityTargetOperationType.Create, created.Id);
        Assert.That(stored!.CriteriaGroups, Has.Count.EqualTo(2));
        var all = stored.CriteriaGroups[0];
        var any = stored.CriteriaGroups[1];
        Assert.That(all.Criteria, Has.Count.EqualTo(2));
        Assert.That(all.ChildGroups, Has.Count.EqualTo(1));
        var text = all.Criteria[0];
        var relative = all.Criteria[1];
        var nested = all.ChildGroups[0];
        var absolute = any.Criteria.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((all.Type, all.Position, any.Type, any.Position), Is.EqualTo((SearchGroupType.All, 0, SearchGroupType.Any, 1)));
            Assert.That((nested.Type, nested.Position), Is.EqualTo((SearchGroupType.Any, 0)));
            Assert.That((text.MetaverseAttributeId, text.ComparisonType, text.StringValue, text.CaseSensitive, text.IntValue, text.ValueMode),
                Is.EqualTo((ids[1], SearchComparisonType.Equals, "Finance", false, (int?)null, DateCriteriaValueMode.Absolute)));
            Assert.That((relative.MetaverseAttributeId, relative.ComparisonType, relative.ValueMode, relative.RelativeCount, relative.RelativeUnit, relative.RelativeDirection, relative.DateTimeValue),
                Is.EqualTo((ids[2], SearchComparisonType.GreaterThan, DateCriteriaValueMode.Relative, (int?)7, (RelativeDateUnit?)RelativeDateUnit.Days, (RelativeDateDirection?)RelativeDateDirection.Ago, (DateTime?)null)));
            Assert.That((nested.Criteria.Single().MetaverseAttributeId, nested.Criteria.Single().ComparisonType, nested.Criteria.Single().StringValue),
                Is.EqualTo((ids[0], SearchComparisonType.HasValue, (string?)null)));
            Assert.That(absolute.DateTimeValue, Is.EqualTo(new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc)));
            Assert.That(activity.ConfigurationChangeVersion, Is.EqualTo(1));
            Assert.That(activity.ConfigurationChangeSnapshot, Does.Contain("Finance").And.Contain("relativeCount"));
        }

        await using var ctx = NewContext();
        Assert.That(await ctx.Activities.CountAsync(a => a.PredefinedSearchId == created.Id), Is.EqualTo(1));
    }

    [Test]
    public async Task CreatePredefinedSearchAsync_UnusableCriteria_AreRefusedAndWriteNothingAsync()
    {
        var ids = await AttributeIdsAsync(DisplayName, StartDate);
        var unbound = await AddAttributeAsync("Unbound Thing", AttributeDataType.Text, bindToUser: false);

        var cases = new (string Expected, PredefinedSearchCriteria Criterion)[]
        {
            ("is not part of the 'User' Metaverse Object Type", new() { MetaverseAttributeId = unbound, ComparisonType = SearchComparisonType.Equals, StringValue = "x" }),
            ("not found", new() { MetaverseAttributeId = int.MaxValue, ComparisonType = SearchComparisonType.Equals, StringValue = "x" }),
            ("is not valid for the Text attribute", new() { MetaverseAttributeId = ids[0], ComparisonType = SearchComparisonType.LessThan, StringValue = "x" }),
            ("Invalid comparison type", new() { MetaverseAttributeId = ids[0], StringValue = "x" }),
            ("StringValue is required", new() { MetaverseAttributeId = ids[0], ComparisonType = SearchComparisonType.Equals }),
            ("relative date can only be compared", new() { MetaverseAttributeId = ids[0], ComparisonType = SearchComparisonType.Equals, ValueMode = DateCriteriaValueMode.Relative, RelativeCount = 1, RelativeUnit = RelativeDateUnit.Days, RelativeDirection = RelativeDateDirection.Ago }),
            ("zero or positive", new() { MetaverseAttributeId = ids[1], ComparisonType = SearchComparisonType.LessThan, ValueMode = DateCriteriaValueMode.Relative, RelativeCount = -1, RelativeUnit = RelativeDateUnit.Days, RelativeDirection = RelativeDateDirection.Ago }),
            ("not both", new() { MetaverseAttributeId = ids[1], ComparisonType = SearchComparisonType.LessThan, ValueMode = DateCriteriaValueMode.Relative, RelativeCount = 1, RelativeUnit = RelativeDateUnit.Days, RelativeDirection = RelativeDateDirection.Ago, DateTimeValue = DateTime.UtcNow }),
        };

        foreach (var (expected, criterion) in cases)
        {
            // Buried in a child group, to show that the whole tree is checked.
            await AssertCreateRefusedAsync<ArgumentException>(expected, () => CreateAsync("A", "a", [ids[0]], s =>
            {
                var top = Group(SearchGroupType.All);
                top.ChildGroups.Add(Group(SearchGroupType.All, criterion));
                s.CriteriaGroups.Add(top);
            }));
        }

        await AssertCreateRefusedAsync<ArgumentException>("group type", () => CreateAsync("A", "a", [ids[0]],
            s => s.CriteriaGroups.Add(Group((SearchGroupType)99))));
    }

    // -- Default for a Metaverse Object Type -------------------------------------------------------------------------

    [TestCase(QueryTrackingBehavior.NoTracking)]
    [TestCase(QueryTrackingBehavior.TrackAll)]
    public async Task CreatePredefinedSearchAsync_AsDefault_TakesItFromTheSearchThatHadItAsync(QueryTrackingBehavior tracking)
    {
        var (typeId, column) = await AddWidgetTypeAsync();
        var first = await CreateForTypeAsync(typeId, "First", "first", [column], s => s.IsDefaultForMetaverseObjectType = true);

        var second = await CreateForTypeAsync(typeId, "Second", "second", [column], s => s.IsDefaultForMetaverseObjectType = true, tracking, "moving it");

        var created = await SingleActivityAsync(ActivityTargetOperationType.Create, second.Id);
        var lost = await SingleActivityAsync(ActivityTargetOperationType.Update, first.Id);
        using var jim = NewJim();
        var displaced = await jim.Search.GetPredefinedSearchAsync(first.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await DefaultIdsAsync(typeId), Is.EqualTo(new[] { second.Id }));
            Assert.That(displaced!.LastUpdated, Is.Not.Null);
            Assert.That(lost.ParentActivityId, Is.EqualTo(created.Id));
            Assert.That(lost.ConfigurationChangeVersion, Is.EqualTo(2));
            Assert.That(lost.ChangeReason, Is.EqualTo("moving it"));
            Assert.That(lost.Status, Is.EqualTo(ActivityStatus.Complete));
        }
    }

    [TestCase(QueryTrackingBehavior.NoTracking)]
    [TestCase(QueryTrackingBehavior.TrackAll)]
    public async Task UpdatePredefinedSearchAsync_Default_MovesAndCanBeRemovedAsync(QueryTrackingBehavior tracking)
    {
        var (typeId, column) = await AddWidgetTypeAsync();
        var first = await CreateForTypeAsync(typeId, "First", "first", [column], s => s.IsDefaultForMetaverseObjectType = true);
        var second = await CreateForTypeAsync(typeId, "Second", "second", [column]);

        await UpdateAsync(second.Id, s => s.IsDefaultForMetaverseObjectType = true, [column], tracking);

        var taken = await SingleActivityAsync(ActivityTargetOperationType.Update, second.Id);
        var lost = await SingleActivityAsync(ActivityTargetOperationType.Update, first.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await DefaultIdsAsync(typeId), Is.EqualTo(new[] { second.Id }));
            Assert.That(lost.ParentActivityId, Is.EqualTo(taken.Id));
        }

        // Saving it again moves nothing, and removing it leaves the type without one.
        await UpdateAsync(second.Id, s => s.IsEnabled = true, tracking: tracking);
        Assert.That(await DefaultIdsAsync(typeId), Is.EqualTo(new[] { second.Id }));
        await UpdateAsync(second.Id, s => s.IsDefaultForMetaverseObjectType = false, tracking: tracking);
        Assert.That(await DefaultIdsAsync(typeId), Is.Empty);
    }

    [Test]
    public async Task Default_OnABuiltInTypeOrABuiltInSearch_IsRefusedAsync()
    {
        var displayName = await AttributeIdsAsync(DisplayName);
        var custom = await CreateAsync("Starters", "starters-1", displayName);

        await AssertCreateRefusedAsync<BuiltInPredefinedSearchException>("'User' is built in",
            () => CreateAsync("A", "a", displayName, s => s.IsDefaultForMetaverseObjectType = true));
        Assert.That(async () => await UpdateAsync(custom.Id, s => s.IsDefaultForMetaverseObjectType = true),
            Throws.InstanceOf<BuiltInPredefinedSearchException>().With.Message.Contain("'User'"));
        Assert.That(async () => await UpdateAsync(await SearchIdAsync("users"), s => s.IsDefaultForMetaverseObjectType = false),
            Throws.InstanceOf<BuiltInPredefinedSearchException>());
        Assert.That(await DefaultIdsAsync(await UserTypeIdAsync()), Is.EqualTo(new[] { await SearchIdAsync("users") }));
    }

    [Test]
    public async Task DefaultForCustomType_GivesTheTypeItsListOnlyWhileEnabledAsync()
    {
        var (typeId, column) = await AddWidgetTypeAsync();
        await AddWidgetAsync(typeId, column, "Sprocket");
        await AddWidgetAsync(typeId, column, "Cog");
        var search = await CreateForTypeAsync(typeId, "All Widgets", "all-widgets", [column], s =>
        {
            s.IsDefaultForMetaverseObjectType = true;
            s.IsEnabled = false;
            s.CriteriaGroups.Add(Group(SearchGroupType.All,
                new PredefinedSearchCriteria { MetaverseAttributeId = column, ComparisonType = SearchComparisonType.StartsWith, StringValue = "Spro" }));
        });

        // What the portal's /t/{plural} page asks.
        using (var jim = NewJim())
        {
            var type = await jim.Metaverse.GetMetaverseObjectTypeByPluralNameAsync("widgets", false);
            Assert.That(await jim.Search.GetPredefinedSearchAsync(type!), Is.Null);
        }

        await UpdateAsync(search.Id, s => s.IsEnabled = true);

        using (var jim = NewJim())
        {
            var type = await jim.Metaverse.GetMetaverseObjectTypeByPluralNameAsync("widgets", false);
            var list = await jim.Search.GetPredefinedSearchAsync(type!);
            var results = await jim.Metaverse.GetMetaverseObjectHeadersRangeAsync(list!, 0, 10);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(list!.Id, Is.EqualTo(search.Id));
                Assert.That(results.Results.Select(r => r.Name), Is.EqualTo(new[] { "Sprocket" }));
            }

            Assert.That(await jim.Search.DeletePredefinedSearchAsync(search.Id), Is.True);
            Assert.That(await jim.Search.GetPredefinedSearchAsync(type!), Is.Null);
        }
    }

    [Test]
    public async Task Database_TwoDefaultsForOneType_IsRefusedByTheIndexAsync()
    {
        var (typeId, column) = await AddWidgetTypeAsync();
        await CreateForTypeAsync(typeId, "First", "first", [column], s => s.IsDefaultForMetaverseObjectType = true);
        var second = await CreateForTypeAsync(typeId, "Second", "second", [column]);

        await using var ctx = NewContext(QueryTrackingBehavior.TrackAll);
        var stored = await ctx.PredefinedSearches.SingleAsync(s => s.Id == second.Id);
        stored.IsDefaultForMetaverseObjectType = true;

        Assert.That(async () => await ctx.SaveChangesAsync(), Throws.InstanceOf<NameNotUniqueException>());
    }

    // -- The write itself, where the server's own checks cannot reach ------------------------------------------------

    [TestCase(QueryTrackingBehavior.NoTracking)]
    [TestCase(QueryTrackingBehavior.TrackAll)]
    public async Task Repository_CreateTakingTheDefault_WhenTheUriIsTaken_LeavesEverythingAsItWasAsync(QueryTrackingBehavior tracking)
    {
        var (typeId, column) = await AddWidgetTypeAsync();
        var first = await CreateForTypeAsync(typeId, "First", "first", [column], s => s.IsDefaultForMetaverseObjectType = true);
        var before = await CountAsync();

        await using var ctx = NewContext(tracking);
        var repository = new PostgresDataRepository(ctx).Search;
        var displaced = await repository.GetPredefinedSearchCoreAsync(first.Id);
        displaced!.IsDefaultForMetaverseObjectType = false;
        var search = new PredefinedSearch { Name = "Second", Uri = "FIRST", IsDefaultForMetaverseObjectType = true };
        search.CriteriaGroups.Add(Group(SearchGroupType.All,
            new PredefinedSearchCriteria { MetaverseAttributeId = column, ComparisonType = SearchComparisonType.HasValue }));

        Assert.That(async () => await repository.CreatePredefinedSearchAsync(search, typeId, [column], displaced),
            Throws.InstanceOf<NameNotUniqueException>().And.Not.InstanceOf<PredefinedSearchDefaultNotUniqueException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await DefaultIdsAsync(typeId), Is.EqualTo(new[] { first.Id }));
            Assert.That(await CountAsync(), Is.EqualTo(before));
        }
    }

    [Test]
    public async Task Repository_SecondDefaultWithoutDisplacingTheFirst_IsReportedAsTheDefaultBeingTakenAsync()
    {
        var (typeId, column) = await AddWidgetTypeAsync();
        await CreateForTypeAsync(typeId, "First", "first", [column], s => s.IsDefaultForMetaverseObjectType = true);

        await using var ctx = NewContext();
        var repository = new PostgresDataRepository(ctx).Search;
        var search = new PredefinedSearch { Name = "Second", Uri = "second", IsDefaultForMetaverseObjectType = true };

        Assert.That(async () => await repository.CreatePredefinedSearchAsync(search, typeId, [column]),
            Throws.InstanceOf<PredefinedSearchDefaultNotUniqueException>());
    }

    [Test]
    public async Task Repository_CreateWithACriterionTheDatabaseRefuses_WritesNothingAsync()
    {
        var (typeId, column) = await AddWidgetTypeAsync();
        var before = await CountAsync();

        await using var ctx = NewContext();
        var repository = new PostgresDataRepository(ctx).Search;
        var search = new PredefinedSearch { Name = "Second", Uri = "second" };
        search.CriteriaGroups.Add(Group(SearchGroupType.All,
            new PredefinedSearchCriteria { MetaverseAttributeId = int.MaxValue, ComparisonType = SearchComparisonType.HasValue }));

        Assert.That(async () => await repository.CreatePredefinedSearchAsync(search, typeId, [column]), Throws.InstanceOf<DbUpdateException>());
        Assert.That(await CountAsync(), Is.EqualTo(before));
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

    private async Task<PredefinedSearch> CreateForTypeAsync(int typeId, string name, string uri, IReadOnlyList<int> columns,
        Action<PredefinedSearch>? change = null, QueryTrackingBehavior tracking = QueryTrackingBehavior.NoTracking, string? reason = null)
    {
        var search = new PredefinedSearch { Name = name, Uri = uri };
        change?.Invoke(search);
        using var jim = NewJim(tracking);
        return await jim.Search.CreatePredefinedSearchAsync(search, typeId, columns, changeReason: reason);
    }

    private static PredefinedSearchCriteriaGroup Group(SearchGroupType type, params PredefinedSearchCriteria[] criteria) =>
        new() { Type = type, Criteria = [.. criteria] };

    /// <summary>A custom Metaverse Object Type, "Widget", with Display Name assigned to it.</summary>
    private async Task<(int TypeId, int DisplayNameId)> AddWidgetTypeAsync()
    {
        await using var ctx = NewContext(QueryTrackingBehavior.TrackAll);
        var displayName = await ctx.MetaverseAttributes.SingleAsync(a => a.Name == DisplayName);
        var type = new MetaverseObjectType { Name = "Widget", PluralName = "Widgets", Attributes = [displayName] };
        ctx.MetaverseObjectTypes.Add(type);
        await ctx.SaveChangesAsync();
        return (type.Id, displayName.Id);
    }

    private async Task AddWidgetAsync(int typeId, int displayNameId, string name)
    {
        await using var ctx = NewContext(QueryTrackingBehavior.TrackAll);
        var type = await ctx.MetaverseObjectTypes.SingleAsync(t => t.Id == typeId);
        var attribute = await ctx.MetaverseAttributes.SingleAsync(a => a.Id == displayNameId);
        ctx.MetaverseObjects.Add(new MetaverseObject
        {
            Type = type,
            CachedDisplayName = name,
            AttributeValues = [new MetaverseObjectAttributeValue { Attribute = attribute, StringValue = name }]
        });
        await ctx.SaveChangesAsync();
    }

    private async Task<List<int>> DefaultIdsAsync(int typeId)
    {
        await using var ctx = NewContext();
        return await ctx.PredefinedSearches
            .Where(s => s.MetaverseObjectType.Id == typeId && s.IsDefaultForMetaverseObjectType)
            .Select(s => s.Id)
            .ToListAsync();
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

    private async Task<(int Searches, int Columns, int Activities, int Groups, int Criteria)> CountAsync()
    {
        await using var ctx = NewContext();
        return (await ctx.PredefinedSearches.CountAsync(), await ctx.PredefinedSearchAttributes.CountAsync(),
            await ctx.Activities.CountAsync(a => a.TargetType == ActivityTargetType.PredefinedSearch),
            await ctx.PredefinedSearchCriteriaGroups.CountAsync(), await ctx.PredefinedSearchCriteria.CountAsync());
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
