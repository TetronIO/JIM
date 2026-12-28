// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Models.Core;
using JIM.Models.Search;
using JIM.PostgresData;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Runs the built-in joiner and leaver Predefined Searches, as JIM seeds them, against Users either side of each
/// boundary: a search whose definition is valid but whose dates are the wrong way round passes every test that only
/// checks it was created.
/// </summary>
/// <remarks>
/// Opt-in via the same <c>JIM_TEST_RESET_*</c> environment variables as the other database-backed tests; ignored
/// when <c>JIM_TEST_RESET_DB</c> is absent.
/// </remarks>
[TestFixture]
[Category("RequiresPostgres")]
public class BuiltInUserSearchesDatabaseTests
{
    private string _connectionString = null!;

    private JimDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.TrackAll)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        return new JimDbContext(options);
    }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL built-in search tests.");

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
        using var jim = new JimApplication(new PostgresDataRepository(NewContext()));
        await jim.Seeding.SeedAsync();
    }

    [TestCase(PredefinedSearch.JoiningSoonUri, new[] { "Starts in 29 days", "Starts today" })]
    [TestCase(PredefinedSearch.LeavingSoonUri, new[] { "Ends in 29 days", "Ends today" })]
    [TestCase(PredefinedSearch.HaveLeftUri, new[] { "Ended yesterday, disabled", "Ended yesterday, enabled", "Ended yesterday, unknown" })]
    [TestCase(PredefinedSearch.LeftButStillEnabledUri, new[] { "Ended yesterday, enabled" })]
    public async Task Search_ReturnsOnlyTheUsersItIsNamedForAsync(string uri, string[] expected)
    {
        await SeedUsersAsync();

        await using var ctx = NewContext();
        var jim = new JimApplication(new PostgresDataRepository(ctx));
        var search = await jim.Search.GetPredefinedSearchAsync(uri);
        Assert.That(search, Is.Not.Null, "the search must be seeded");

        var result = await jim.Metaverse.GetMetaverseObjectHeadersPagedAsync(search!, 1, 100);

        Assert.That(result.Results.Select(r => r.CachedDisplayName).OrderBy(n => n, StringComparer.Ordinal), Is.EqualTo(expected));
    }

    [Test]
    public async Task GetSearchedAttributesWithoutValuesAsync_NamesOnlyTheAttributesNoObjectOfTheTypeHoldsAsync()
    {
        await using (var ctx = NewContext())
        {
            var user = await ctx.MetaverseObjectTypes.SingleAsync(t => t.Name == Constants.BuiltInObjectTypes.User);
            var workload = await ctx.MetaverseObjectTypes.SingleAsync(t => t.Name == Constants.BuiltInObjectTypes.Workload);
            var end = await AttributeAsync(ctx, Constants.BuiltInAttributes.EmployeeEndDate);
            var enabled = await AttributeAsync(ctx, Constants.BuiltInAttributes.AccountEnabled);

            var leaver = new MetaverseObject { Type = user, CachedDisplayName = "Leaver" };
            leaver.AttributeValues.Add(new MetaverseObjectAttributeValue { Attribute = end, DateTimeValue = DateTime.UtcNow.AddDays(-5) });
            ctx.MetaverseObjects.Add(leaver);

            // Neither counts: a Workload's value says nothing about Users, and an asserted null is not a value.
            var app = new MetaverseObject { Type = workload, CachedDisplayName = "App" };
            app.AttributeValues.Add(new MetaverseObjectAttributeValue { Attribute = enabled, BoolValue = true });
            ctx.MetaverseObjects.Add(app);
            leaver.AttributeValues.Add(new MetaverseObjectAttributeValue { Attribute = enabled, NullValue = true });
            await ctx.SaveChangesAsync();
        }

        await using var readCtx = NewContext();
        var jim = new JimApplication(new PostgresDataRepository(readCtx));
        var search = await jim.Search.GetPredefinedSearchAsync(PredefinedSearch.LeftButStillEnabledUri);
        Assert.That(search, Is.Not.Null);

        var missing = await jim.Search.GetSearchedAttributesWithoutValuesAsync(search!);

        Assert.That(missing, Is.EqualTo(new[] { Constants.BuiltInAttributes.AccountEnabled }));
    }

    private async Task SeedUsersAsync()
    {
        await using var ctx = NewContext();
        var type = await ctx.MetaverseObjectTypes.SingleAsync(t => t.Name == Constants.BuiltInObjectTypes.User);
        var start = await AttributeAsync(ctx, Constants.BuiltInAttributes.EmployeeStartDate);
        var end = await AttributeAsync(ctx, Constants.BuiltInAttributes.EmployeeEndDate);
        var enabled = await AttributeAsync(ctx, Constants.BuiltInAttributes.AccountEnabled);
        var today = DateTime.UtcNow.Date;

        void Add(string name, int? startsIn = null, int? endsIn = null, bool? isEnabled = null)
        {
            var user = new MetaverseObject { Type = type, CachedDisplayName = name };
            if (startsIn.HasValue)
                user.AttributeValues.Add(new MetaverseObjectAttributeValue { Attribute = start, DateTimeValue = today.AddDays(startsIn.Value) });
            if (endsIn.HasValue)
                user.AttributeValues.Add(new MetaverseObjectAttributeValue { Attribute = end, DateTimeValue = today.AddDays(endsIn.Value) });
            if (isEnabled.HasValue)
                user.AttributeValues.Add(new MetaverseObjectAttributeValue { Attribute = enabled, BoolValue = isEnabled.Value });
            ctx.MetaverseObjects.Add(user);
        }

        Add("Started yesterday", startsIn: -1, isEnabled: true);
        Add("Starts today", startsIn: 0);
        Add("Starts in 29 days", startsIn: 29);
        Add("Starts in 31 days", startsIn: 31);
        Add("Ended yesterday, enabled", endsIn: -1, isEnabled: true);
        Add("Ended yesterday, disabled", endsIn: -1, isEnabled: false);
        Add("Ended yesterday, unknown", endsIn: -1);
        Add("Ends today", endsIn: 0, isEnabled: true);
        Add("Ends in 29 days", endsIn: 29, isEnabled: true);
        Add("Ends in 31 days", endsIn: 31, isEnabled: true);
        Add("No dates", isEnabled: true);
        await ctx.SaveChangesAsync();
    }

    private static Task<MetaverseAttribute> AttributeAsync(JimDbContext ctx, string name) =>
        ctx.MetaverseAttributes.SingleAsync(a => a.Name == name);
}
