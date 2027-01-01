// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Data.Common;
using JIM.Application;
using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Security;
using JIM.PostgresData;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Repositories;

/// <summary>
/// The initial administrator signing in for the first time twice at once, from two browsers or from the portal and the
/// API together, is created once (#3447). Two Users with one identifier would lock the only administrator out.
/// </summary>
/// <remarks>
/// Opt-in via the <c>JIM_TEST_RESET_*</c> environment variables; ignored when <c>JIM_TEST_RESET_DB</c> is absent.
/// </remarks>
[TestFixture]
[Category("RequiresPostgres")]
[NonParallelizable]
public class InitialAdministratorSignInDatabaseTests
{
    private const string Subject = "initial-admin-subject";

    private string _connectionString = null!;
    private string? _originalInitialAdmin;

    private JimDbContext NewContext(params IInterceptor[] interceptors)
    {
        // As JIM.Web registers it: reads do not track unless they ask to.
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .AddInterceptors(interceptors)
            .Options;
        return new JimDbContext(options);
    }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var connectionString = PostgresTestDatabase.ConnectionStringFromEnvironment();
        if (connectionString == null)
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL initial administrator sign-in tests.");
        _connectionString = connectionString!;

        using var ctx = NewContext();
        ctx.Database.Migrate();
    }

    [SetUp]
    public async Task SetUp()
    {
        _originalInitialAdmin = Environment.GetEnvironmentVariable(Constants.Config.SsoInitialAdmin);
        Environment.SetEnvironmentVariable(Constants.Config.SsoInitialAdmin, Subject);
        await PostgresTestDatabase.ResetAsync(_connectionString);
        await SeedAsync();
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(Constants.Config.SsoInitialAdmin, _originalInitialAdmin);
    }

    [Test]
    public async Task ResolveOrProvisionSsoIdentityAsync_TwoFirstSignInsAtOnce_CreatesOneAdministratorAsync()
    {
        // Each sign-in looks for the User, and neither goes on until both have found none.
        var rendezvous = new FirstLookupRendezvous(participants: 2);

        var users = await Task.WhenAll(SignInAsync(rendezvous), SignInAsync(rendezvous));

        await using var ctx = NewContext();
        var members = await ctx.Roles.Where(r => r.Name == Constants.BuiltInRoles.Administrator).SelectMany(r => r.StaticMembers).ToListAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rendezvous.Met, Is.True, "both sign-ins looked before either created the User");
            Assert.That(await ctx.MetaverseObjects.CountAsync(), Is.EqualTo(1));
            Assert.That(users.Select(u => u?.Id).Distinct().Count(), Is.EqualTo(1), "both sign-ins are the same User");
            Assert.That(members.Select(m => m.Id), Is.EqualTo(new[] { users[0]!.Id }));
        }

        var later = await SignInAsync();
        Assert.That(later?.Id, Is.EqualTo(users[0]!.Id), "a later sign-in still works");
    }

    [Test]
    public async Task ResolveOrProvisionSsoIdentityAsync_ExistingUserWithoutTheRoleSignsInTwiceAtOnce_GivenTheRoleOnceAsync()
    {
        var userId = await AddUserAsync();
        var rendezvous = new FirstLookupRendezvous(participants: 2);

        var users = await Task.WhenAll(SignInAsync(rendezvous), SignInAsync(rendezvous));

        await using var ctx = NewContext();
        var members = await ctx.Roles.Where(r => r.Name == Constants.BuiltInRoles.Administrator).SelectMany(r => r.StaticMembers).ToListAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(users.Select(u => u?.Id), Is.All.EqualTo(userId));
            Assert.That(members.Select(m => m.Id), Is.EqualTo(new[] { userId }));
        }
    }

    [Test]
    public async Task ResolveOrProvisionSsoIdentityAsync_SignInFails_LeavesTheNextOneFreeToCreateAsync()
    {
        await using (var ctx = NewContext())
            await ctx.Roles.ExecuteDeleteAsync();
        Assert.That(async () => await SignInAsync(), Throws.Exception, "there is no Administrator role to give");

        await using (var locks = NewContext())
        {
            var held = await locks.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE locktype = 'advisory'").SingleAsync();
            Assert.That(held, Is.Zero, "the lock is released when creation fails");
        }
    }

    [Test]
    public async Task ResolveOrProvisionSsoIdentityAsync_TwoUsersHoldTheIdentifier_SaysWhichAsync()
    {
        var first = await AddUserAsync();
        var second = await AddUserAsync();

        var exception = Assert.ThrowsAsync<MetaverseObjectNotUniqueException>(async () => await SignInAsync());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.MetaverseObjectIds, Is.EquivalentTo(new[] { first, second }));
            Assert.That(exception.AttributeName, Is.EqualTo(Constants.BuiltInAttributes.SubjectIdentifier));
            Assert.That(exception.Message, Does.Not.Contain(Subject), "the message never carries the claim's value");
        }
    }

    private async Task<MetaverseObject?> SignInAsync(params IInterceptor[] interceptors)
    {
        // Each sign-in has a JimApplication of its own, as each request to JIM.Web does.
        await using var ctx = NewContext(interceptors);
        var repository = new PostgresDataRepository(ctx);
        using var jim = new JimApplication(repository, syncRepository: repository.Sync);
        return await jim.Auth.ResolveOrProvisionSsoIdentityAsync(new SsoIdentity { UniqueId = Subject, DisplayName = "Initial Admin" });
    }

    private async Task<Guid> AddUserAsync()
    {
        await using var ctx = NewContext();
        var user = new MetaverseObject
        {
            Id = Guid.NewGuid(),
            Type = await ctx.MetaverseObjectTypes.AsTracking().SingleAsync(),
            Origin = MetaverseObjectOrigin.Internal
        };
        foreach (var (name, value) in new[] { (Constants.BuiltInAttributes.SubjectIdentifier, Subject), (Constants.BuiltInAttributes.DisplayName, "Initial Admin") })
        {
            user.AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                MetaverseObject = user,
                Attribute = await ctx.MetaverseAttributes.AsTracking().SingleAsync(a => a.Name == name),
                StringValue = value
            });
        }
        ctx.MetaverseObjects.Add(user);
        await ctx.SaveChangesAsync();
        return user.Id;
    }

    private async Task SeedAsync()
    {
        await using var ctx = NewContext();
        MetaverseAttribute Text(string name) => new()
        {
            Name = name,
            Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued,
            BuiltIn = true
        };
        var subject = Text(Constants.BuiltInAttributes.SubjectIdentifier);
        ctx.MetaverseAttributes.AddRange(subject, Text(Constants.BuiltInAttributes.Type), Text(Constants.BuiltInAttributes.DisplayName));
        ctx.MetaverseObjectTypes.Add(new MetaverseObjectType { Name = Constants.BuiltInObjectTypes.User, PluralName = "Users", BuiltIn = true });
        ctx.Roles.Add(new Role { Name = Constants.BuiltInRoles.Administrator, BuiltIn = true });
        ctx.ServiceSettings.Add(new ServiceSettings
        {
            SSOUniqueIdentifierClaimType = "sub",
            SSOUniqueIdentifierMetaverseAttribute = subject
        });
        await ctx.SaveChangesAsync();
    }

    /// <summary>
    /// Holds each sign-in after its first look for the User until every sign-in has looked, so each has found the same
    /// state before any acts on it.
    /// </summary>
    private sealed class FirstLookupRendezvous(int participants) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _allLooked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _looked;

        public bool Met => _allLooked.Task.IsCompleted;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (!Met && command.CommandText.Contains("FROM \"MetaverseObjectAttributeValues\"", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref _looked) >= participants)
                    _allLooked.TrySetResult();
                await _allLooked.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            }

            return result;
        }
    }
}
