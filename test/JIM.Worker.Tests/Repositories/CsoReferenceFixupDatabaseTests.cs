// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Staging;
using JIM.PostgresData;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace JIM.Worker.Tests.Repositories;

/// <summary>
/// Real-PostgreSQL checks of the Connected System Object reference fix-up (#2706): which outstanding references it
/// resolves (a value holding a reference by identifier, with no id yet), by Secondary External ID and by External ID
/// (#3205), which it leaves for a later run, that it marks the objects holding what it resolves pending
/// synchronisation (#3205), that it reads nothing of the objects references could name when nothing is outstanding,
/// and the spans it reports.
/// </summary>
/// <remarks>
/// Objects and their values are written through the import's own create writer, so the tests see the state a run
/// leaves rather than a hand-built one. Spans are read through the trace of a span the test starts itself, so a
/// fix-up elsewhere in the run cannot be mistaken for this one. The case-exact rule (#2051) is covered by
/// <see cref="CaseExactIdentifierLookupDatabaseTests"/>. Opt-in via the <c>JIM_TEST_RESET_*</c> environment variables;
/// ignored when <c>JIM_TEST_RESET_DB</c> is absent.
/// </remarks>
[TestFixture]
[Category("RequiresPostgres")]
public class CsoReferenceFixupDatabaseTests
{
    private const string ManagerDn = "CN=Mo Manager,OU=People,DC=glitterband,DC=local";

    private static readonly ActivitySource TestSource = new("JIM.Tests.CsoReferenceFixupSpans");

    private string _connectionString = null!;
    private ActivityListener _listener = null!;
    private readonly ConcurrentQueue<Activity> _stopped = new();

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var connectionString = PostgresTestDatabase.ConnectionStringFromEnvironment();
        if (connectionString == null)
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping the real-PostgreSQL Connected System Object reference fix-up tests.");
        _connectionString = connectionString!;

        using var ctx = NewContext();
        ctx.Database.Migrate();

        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name.StartsWith("JIM.", StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _stopped.Enqueue
        };
        ActivitySource.AddActivityListener(_listener);
    }

    [OneTimeTearDown]
    public void OneTimeTearDown() => _listener?.Dispose();

    [SetUp]
    public async Task SetUpAsync() => await PostgresTestDatabase.ResetAsync(_connectionString);

    private JimDbContext NewContext() => NewContext(_connectionString);

    private static JimDbContext NewContext(string connectionString) => NewContext(options => options.UseNpgsql(connectionString));

    private static JimDbContext NewContext(NpgsqlConnection connection) => NewContext(options => options.UseNpgsql(connection));

    private static JimDbContext NewContext(Action<DbContextOptionsBuilder<JimDbContext>> useNpgsql)
    {
        var builder = new DbContextOptionsBuilder<JimDbContext>();
        useNpgsql(builder);
        return new JimDbContext(builder
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options);
    }

    /// <summary>
    /// A reference whose object is not in the system yet (a group imported before the person it names, in an earlier
    /// run) is held by DN alone; when the object arrives in a later run, that run's fix-up resolves it.
    /// </summary>
    [Test]
    public async Task FixupCrossBatchReferenceIdsAsync_TargetArrivesInALaterRun_IsResolvedByThatRunAsync()
    {
        var seed = await SeedSystemAsync();
        var (_, valueIds) = await WriteObjectWithReferencesAsync(seed.Glitterband, "CN=Staff,OU=Groups,DC=glitterband,DC=local", ManagerDn.ToLowerInvariant());

        var firstRun = await FixupAsync(seed.Glitterband.SystemId);
        var managerId = await WritePersonAsync(seed.Glitterband, ManagerDn);
        var laterRun = await FixupAsync(seed.Glitterband.SystemId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstRun, Is.Zero, "nothing holds the DN yet");
            Assert.That(laterRun, Is.EqualTo(1), "the later run resolves it");
            Assert.That(await ReadReferenceValueIdAsync(valueIds[0]), Is.EqualTo(managerId), "ignoring case, as DNs compare");
        }
    }

    [Test]
    public async Task FixupCrossBatchReferenceIdsAsync_ReferenceNamingNoObject_StaysUnresolvedAsync()
    {
        var seed = await SeedSystemAsync();
        await WritePersonAsync(seed.Glitterband, ManagerDn);
        var (_, valueIds) = await WriteObjectWithReferencesAsync(seed.Glitterband, "CN=Staff,OU=Groups,DC=glitterband,DC=local",
            "CN=Nobody,OU=People,DC=glitterband,DC=local");

        var resolved = await FixupAsync(seed.Glitterband.SystemId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.Zero);
            Assert.That(await ReadReferenceValueIdAsync(valueIds[0]), Is.Null, "a later run may yet find the object it names");
        }
    }

    /// <summary>
    /// The resolutions are applied in bounded statements; with a batch smaller than the backlog every outstanding
    /// reference must still be resolved to the object it names, once. A reference that already holds an id is not
    /// re-pointed, even where its DN now names another object, and another system's references are left alone, even
    /// where their DN names an object in this one.
    /// </summary>
    [Test]
    public async Task FixupCrossBatchReferenceIdsAsync_BatchSizeSmallerThanBacklog_ResolvesEachOutstandingReferenceOnceAsync()
    {
        var seed = await SeedSystemAsync();
        var people = new List<(string Dn, Guid Id)>();
        for (var n = 1; n <= 7; n++)
        {
            var dn = $"CN=Person {n},OU=People,DC=glitterband,DC=local";
            people.Add((dn, await WritePersonAsync(seed.Glitterband, dn)));
        }
        var (_, outstandingIds) = await WriteObjectWithReferencesAsync(seed.Glitterband, "CN=Staff,OU=Groups,DC=glitterband,DC=local",
            [.. people.Select(p => p.Dn.ToUpperInvariant())]);
        var formerManagerId = await WritePersonAsync(seed.Glitterband, "CN=Former Manager,OU=People,DC=glitterband,DC=local");
        var resolvedValueId = await WriteResolvedReferenceAsync(seed, people[0].Dn, formerManagerId);
        var (_, otherSystemIds) = await WriteObjectWithReferencesAsync(seed.Yellowstone, "uid=staff,ou=Groups,dc=yellowstone,dc=local", people[0].Dn);

        int resolved;
        await using (var ctx = NewContext())
            resolved = await new PostgresDataRepository(ctx).Sync.FixupCrossBatchReferenceIdsAsync(seed.Glitterband.SystemId, batchSize: 2);

        var actual = new List<Guid?>();
        foreach (var valueId in outstandingIds)
            actual.Add(await ReadReferenceValueIdAsync(valueId));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.EqualTo(people.Count), "each outstanding reference is resolved and counted once");
            Assert.That(actual, Is.EqualTo(people.Select(p => (Guid?)p.Id)), "each resolves to the person whose DN it names, ignoring case");
            Assert.That(await ReadReferenceValueIdAsync(resolvedValueId), Is.EqualTo(formerManagerId), "a reference holding an id keeps it");
            Assert.That(await ReadReferenceValueIdAsync(otherSystemIds[0]), Is.Null, "another system's references are not resolved");
        }
    }

    /// <summary>
    /// Two objects holding the same DN (a duplicated Secondary External ID) both match a reference naming it; the
    /// reference takes one of them and is counted once, as the single UPDATE the fix-up replaced left it, even when the
    /// two matches would fall in different batches.
    /// </summary>
    [Test]
    public async Task FixupCrossBatchReferenceIdsAsync_ReferenceNamingTwoObjectsWithTheSameDn_ResolvesToOneAndCountsItOnceAsync()
    {
        var seed = await SeedSystemAsync();
        var firstId = await WritePersonAsync(seed.Glitterband, ManagerDn);
        var secondId = await WritePersonAsync(seed.Glitterband, ManagerDn);
        var (_, valueIds) = await WriteObjectWithReferencesAsync(seed.Glitterband, "CN=Staff,OU=Groups,DC=glitterband,DC=local", ManagerDn);

        int resolved;
        await using (var ctx = NewContext())
            resolved = await new PostgresDataRepository(ctx).Sync.FixupCrossBatchReferenceIdsAsync(seed.Glitterband.SystemId, batchSize: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.EqualTo(1), "one reference, resolved once");
            Assert.That(await ReadReferenceValueIdAsync(valueIds[0]), Is.AnyOf(firstId, secondId));
        }
    }

    /// <summary>
    /// #2849: reading the outstanding references and finding their resolutions run with JIT off, each for its own batch's
    /// transaction and no longer (the resolutions are applied with it on again), and turning it off raises no warning in
    /// the database log (a <c>SET LOCAL</c> logs one wherever it is the first statement of a batch outside a transaction
    /// block). The value the statement that turns it off returns is not read as either count.
    /// </summary>
    [Test]
    public async Task FixupCrossBatchReferenceIdsAsync_FindingTheResolutions_RunsWithJitOffForEachBatchWithoutAWarningAsync()
    {
        var seed = await SeedSystemAsync();
        var managerId = await WritePersonAsync(seed.Glitterband, ManagerDn);
        var (_, valueIds) = await WriteObjectWithReferencesAsync(seed.Glitterband, "CN=Staff,OU=Groups,DC=glitterband,DC=local",
            ManagerDn.ToUpperInvariant(), "CN=Nobody,OU=People,DC=glitterband,DC=local");

        await using var recorder = await StatementPlanRecorder.OpenAsync(_connectionString);
        Assert.That(await recorder.ShowAsync("jit"), Is.EqualTo("on"), "precondition: JIT is on outside the batches, or the test proves nothing");

        int resolved;
        await using (var ctx = NewContext(recorder.Connection))
            resolved = await new PostgresDataRepository(ctx).Sync.FixupCrossBatchReferenceIdsAsync(seed.Glitterband.SystemId);

        var jitAfterwards = await recorder.ShowAsync("jit");
        var readOutstanding = recorder.PlansOf("CREATE TEMP TABLE \"_jim_cso_reference_outstanding\"");
        var findResolutions = recorder.PlansOf("CREATE TEMP TABLE \"_jim_cso_reference_fixup\"");
        var applyResolutions = recorder.PlansOf("UPDATE \"ConnectedSystemObjectAttributeValues\" av");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorder.Notices.Where(n => n.InvariantSeverity == "WARNING").Select(n => n.MessageText), Is.Empty,
                "turning JIT off raises no warning");
            Assert.That(readOutstanding, Has.Count.EqualTo(1).And.All.Contains("jit = 'off'"), "reading the outstanding references runs with JIT off");
            Assert.That(findResolutions, Has.Count.EqualTo(1).And.All.Contains("jit = 'off'"), "finding their resolutions runs with JIT off");
            Assert.That(applyResolutions, Is.Not.Empty.And.None.Contains("jit = 'off'"), "applying them runs with JIT on again");
            Assert.That(jitAfterwards, Is.EqualTo("on"), "JIT is off for each batch's transaction only");

            Assert.That(resolved, Is.EqualTo(1), "the one resolvable reference is resolved and counted");
            Assert.That(await ReadReferenceValueIdAsync(valueIds[0]), Is.EqualTo(managerId), "to the object it names, ignoring case");
            Assert.That(await ReadReferenceValueIdAsync(valueIds[1]), Is.Null, "the reference naming no object stays outstanding");
        }
    }

    [Test]
    public async Task FixupCrossBatchReferenceIdsAsync_NonPositiveBatchSize_ThrowsAsync()
    {
        await using var ctx = NewContext();
        var repository = new PostgresDataRepository(ctx);

        Assert.That(async () => await repository.Sync.FixupCrossBatchReferenceIdsAsync(1, batchSize: 0),
            Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    /// <summary>
    /// The common case after most imports: nothing is outstanding, so the fix-up must not read the objects references
    /// could name at all. Another session holds the Connected System attribute table exclusively, which only matching a
    /// reference against Secondary External IDs needs, so a statement that so much as names it waits, and the fix-up's
    /// short lock timeout turns that wait into a failure rather than a hang.
    /// </summary>
    [Test]
    public async Task FixupCrossBatchReferenceIdsAsync_NothingOutstanding_DoesNotTouchTheTargetSideAsync()
    {
        var seed = await SeedSystemAsync();
        var managerId = await WritePersonAsync(seed.Glitterband, ManagerDn);
        await WriteResolvedReferenceAsync(seed, ManagerDn, managerId);

        await using var locker = new NpgsqlConnection(_connectionString);
        await locker.OpenAsync();
        await using var lockTransaction = await locker.BeginTransactionAsync();
        await using (var lockCommand = new NpgsqlCommand("""LOCK TABLE "ConnectedSystemAttributes" IN ACCESS EXCLUSIVE MODE""", locker, lockTransaction))
            await lockCommand.ExecuteNonQueryAsync();

        var shortLockTimeout = new NpgsqlConnectionStringBuilder(_connectionString) { Options = "-c lock_timeout=2s" };
        int resolved;
        await using (var ctx = NewContext(shortLockTimeout.ConnectionString))
            resolved = await new PostgresDataRepository(ctx).Sync.FixupCrossBatchReferenceIdsAsync(seed.Glitterband.SystemId);

        Assert.That(resolved, Is.Zero, "with nothing outstanding there is nothing to resolve, and nothing to read it from");
    }

    [Test]
    public async Task FixupCrossBatchReferenceIdsAsync_OneResolvableOfTwoReferences_ReportsResolveSpanWithCountsAndAChildPerStepAsync()
    {
        var seed = await SeedSystemAsync();
        await WritePersonAsync(seed.Glitterband, ManagerDn);
        await WriteObjectWithReferencesAsync(seed.Glitterband, "CN=Staff,OU=Groups,DC=glitterband,DC=local",
            ManagerDn, "CN=Nobody,OU=People,DC=glitterband,DC=local");
        await using var ctx = NewContext();
        var repository = new PostgresDataRepository(ctx);

        var spans = await RecordAsync(() => repository.Sync.FixupCrossBatchReferenceIdsAsync(seed.Glitterband.SystemId));

        var resolve = spans.Single(s => s.DisplayName == "Cso.ResolveReferences");
        var children = spans.Where(s => s.ParentSpanId == resolve.SpanId).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolve.GetTagItem("connectedSystemId"), Is.EqualTo(seed.Glitterband.SystemId));
            Assert.That(resolve.GetTagItem("markedCount"), Is.EqualTo(2), "the parent span counts the outstanding references read");
            Assert.That(resolve.GetTagItem("candidateCount"), Is.EqualTo(1), "the parent span counts the resolutions found");
            Assert.That(resolve.GetTagItem("resolvedCount"), Is.EqualTo(1), "the parent span counts the resolutions applied");
            Assert.That(children.Select(s => s.DisplayName), Is.EquivalentTo(new[]
            {
                "Cso.ResolveReferences.FindCandidates", "Cso.ResolveReferences.Apply"
            }), "one child for finding the resolutions and one for applying them");
            var find = children.Single(s => s.DisplayName == "Cso.ResolveReferences.FindCandidates");
            Assert.That(find.GetTagItem("markedCount"), Is.EqualTo(2), "the finding step reports how many outstanding references it read");
            Assert.That(find.GetTagItem("candidateCount"), Is.EqualTo(1), "the finding step reports what it found");
            Assert.That(children.Single(s => s.DisplayName == "Cso.ResolveReferences.Apply").GetTagItem("resolvedCount"),
                Is.EqualTo(1), "the applying step reports what it resolved");
        }
    }

    #region References by External ID, and the mark on the objects holding them (#3205)

    /// <summary>
    /// A member deleted in the source and restored under the same id (#3205): the group kept the member's identifier
    /// when the member's object was deleted, the import that creates the restored member saves nothing of the group,
    /// and the source names a member by its External ID, so no Secondary External ID matches. The fix-up links the kept
    /// identifier to the new object, compared as the External ID's data type compares, and marks the group pending
    /// synchronisation, in the database and on the instance the run's context tracks. A value already holding an id
    /// is not re-pointed, and an object holding nothing the fix-up resolved is not written.
    /// </summary>
    [TestCase(AttributeDataType.Guid, "5f0c3a8e-2f0b-4f55-9d55-6a4f6f1f1c01", "5F0C3A8E-2F0B-4F55-9D55-6A4F6F1F1C01", "7a1d9c2e-0b3f-4c66-8e77-1b2c3d4e5f02", "9b2e0d3f-1c4a-4d77-9f88-2c3d4e5f6a03", "0c3f1e4a-2d5b-4e88-8a99-3d4e5f6a7b04")]
    [TestCase(AttributeDataType.Text, "Leaver-01", "leaver-01", "stayer-01", "group-01", "group-02")]
    public async Task FixupCrossBatchReferenceIdsAsync_KeptIdentifierNamingAnObjectByExternalId_IsLinkedAndItsHolderMarkedAsync(
        AttributeDataType externalIdType, string externalId, string heldAs, string otherExternalId, string groupExternalId, string bystanderExternalId)
    {
        var seed = await SeedExternalIdSystemAsync(externalIdType);
        var otherId = await WriteIdentifiedAsync(seed.User, otherExternalId);
        var kept = Reference(seed, heldAs);
        var alreadyLinked = Reference(seed, heldAs, otherId);
        var groupId = await WriteIdentifiedAsync(seed.Group, groupExternalId, [kept, alreadyLinked], alreadyWritten: [otherId]);
        var bystanderId = await WriteIdentifiedAsync(seed.Group, bystanderExternalId);
        var restoredId = await WriteIdentifiedAsync(seed.User, externalId);
        await SetMarksAsync(seed.SystemId, marked: false);
        var groupBefore = await ReadMarkAsync(groupId);
        var bystanderBefore = await ReadMarkAsync(bystanderId);

        int resolved;
        bool trackedMarkBefore;
        bool trackedMarkAfter;
        EntityState trackedState;
        await using (var ctx = NewContext())
        {
            var tracked = await ctx.ConnectedSystemObjects.SingleAsync(cso => cso.Id == groupId);
            trackedMarkBefore = tracked.SynchronisationPending;
            resolved = await new PostgresDataRepository(ctx).Sync.FixupCrossBatchReferenceIdsAsync(seed.SystemId);
            trackedMarkAfter = tracked.SynchronisationPending;
            trackedState = ctx.Entry(tracked).State;
        }

        var groupAfter = await ReadMarkAsync(groupId);
        var bystanderAfter = await ReadMarkAsync(bystanderId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await ReadReferenceValueIdAsync(alreadyLinked.Id), Is.EqualTo(otherId), "a value already holding an id is never re-pointed");
            Assert.That(groupBefore.Marked, Is.False, "precondition: the group is not marked");
            Assert.That(trackedMarkBefore, Is.False, "precondition: nor is the tracked instance");

            Assert.That(resolved, Is.EqualTo(1));
            Assert.That(await ReadReferenceValueIdAsync(kept.Id), Is.EqualTo(restoredId), "the kept identifier is linked to the object carrying that External ID");
            Assert.That(groupAfter.Marked, Is.True, "the object holding the linked value is marked pending synchronisation");
            Assert.That(groupAfter.RowVersion, Is.Not.EqualTo(groupBefore.RowVersion), "and its row version moved");
            Assert.That(trackedMarkAfter, Is.True, "the tracked instance reads as marked");
            Assert.That(trackedState, Is.EqualTo(EntityState.Unchanged), "as persisted, not as a change to write");
            Assert.That(bystanderAfter, Is.EqualTo(bystanderBefore), "an object holding nothing the fix-up resolved is not written");
            Assert.That((await ReadMarkAsync(restoredId)).Marked, Is.False, "nor is the object the value now names");
        }
    }

    /// <summary>
    /// The mark is written even where the object holding the value already carries it (#3205), so the row version
    /// moves: a synchronisation that read the object before its value was linked clears the mark under the version it
    /// read (#2092), and a mark left unwritten would keep that version and be cleared with the link never processed.
    /// The same holds for a value linked by Secondary External ID, which changes what its object flows just as much.
    /// </summary>
    [Test]
    public async Task FixupCrossBatchReferenceIdsAsync_HolderOfALinkedValue_IsWrittenWhetherOrNotAlreadyMarkedAsync(
        [Values] bool bySecondaryExternalId, [Values] bool alreadyMarked)
    {
        int systemId;
        Guid holderId;
        Guid valueId;
        Guid targetId;
        if (bySecondaryExternalId)
        {
            var seed = await SeedSystemAsync();
            (holderId, var valueIds) = await WriteObjectWithReferencesAsync(seed.Glitterband, "CN=Staff,OU=Groups,DC=glitterband,DC=local", ManagerDn.ToUpperInvariant());
            targetId = await WritePersonAsync(seed.Glitterband, ManagerDn);
            systemId = seed.Glitterband.SystemId;
            valueId = valueIds[0];
        }
        else
        {
            var seed = await SeedExternalIdSystemAsync(AttributeDataType.Guid);
            var externalId = Guid.NewGuid().ToString();
            var kept = Reference(seed, externalId);
            holderId = await WriteIdentifiedAsync(seed.Group, Guid.NewGuid().ToString(), [kept]);
            targetId = await WriteIdentifiedAsync(seed.User, externalId);
            systemId = seed.SystemId;
            valueId = kept.Id;
        }

        await SetMarksAsync(systemId, alreadyMarked);
        var before = await ReadMarkAsync(holderId);

        var resolved = await FixupAsync(systemId);

        var after = await ReadMarkAsync(holderId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.Marked, Is.EqualTo(alreadyMarked), "precondition");
            Assert.That(resolved, Is.EqualTo(1));
            Assert.That(await ReadReferenceValueIdAsync(valueId), Is.EqualTo(targetId));
            Assert.That(after.Marked, Is.True, "the object holding the linked value is marked pending synchronisation");
            Assert.That(after.RowVersion, Is.Not.EqualTo(before.RowVersion), "and its row version moved");
        }
    }

    /// <summary>
    /// A reference is read as the External ID's data type before it is compared, as the import's own lookup reads it
    /// (#1285): the forms both .NET and PostgreSQL read as that type match, and text that cannot be read as it matches
    /// nothing, stays outstanding and fails no statement.
    /// </summary>
    [TestCase(AttributeDataType.Guid, "5f0c3a8e-2f0b-4f55-9d55-6a4f6f1f1c01",
        new[] { "5F0C3A8E-2F0B-4F55-9D55-6A4F6F1F1C01", "{5f0c3a8e-2f0b-4f55-9d55-6a4f6f1f1c01}", "5f0c3a8e2f0b4f559d556a4f6f1f1c01", " 5f0c3a8e-2f0b-4f55-9d55-6a4f6f1f1c01 " },
        new[] { "not-a-guid", "5f0c3a8e-2f0b-4f55-9d55", "5f0c-3a8e-2f0b-4f55-9d55-6a4f-6f1f-1c01" })]
    [TestCase(AttributeDataType.Number, "42",
        new[] { " 42 ", "+42", "042" },
        new[] { "forty-two", "0x2A", "4_2", "42.0", "99999999999999999999" })]
    [TestCase(AttributeDataType.LongNumber, "9000000042",
        new[] { "9000000042", " +9000000042" },
        new[] { "9000000042.0", "99999999999999999999999999" })]
    [TestCase(AttributeDataType.Decimal, "12.50",
        new[] { "12.5", " 12.500 ", "+12.5" },
        new[] { "twelve", "12.5.0", "0x0C" })]
    public async Task FixupCrossBatchReferenceIdsAsync_ReferenceReadAsTheExternalIdsDataType_MatchesOnlyWhereItReadsAsThatTypeAsync(
        AttributeDataType externalIdType, string externalId, string[] formsNamingIt, string[] formsNamingNothing)
    {
        var seed = await SeedExternalIdSystemAsync(externalIdType);
        var naming = formsNamingIt.Select(form => Reference(seed, form)).ToList();
        var namingNothing = formsNamingNothing.Select(form => Reference(seed, form)).ToList();
        await WriteIdentifiedAsync(seed.Group, OtherExternalId(externalIdType, 1), [.. naming, .. namingNothing]);
        var targetId = await WriteIdentifiedAsync(seed.User, externalId);

        var resolved = 0;
        Assert.That(async () => resolved = await FixupAsync(seed.SystemId), Throws.Nothing, "text that cannot be read as the type fails no statement");

        var linked = new List<Guid?>();
        foreach (var value in naming)
            linked.Add(await ReadReferenceValueIdAsync(value.Id));
        var leftOutstanding = new List<Guid?>();
        foreach (var value in namingNothing)
            leftOutstanding.Add(await ReadReferenceValueIdAsync(value.Id));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.EqualTo(naming.Count));
            Assert.That(linked, Is.All.EqualTo(targetId), "every form that reads as the External ID names its object");
            Assert.That(leftOutstanding, Is.All.Null, "a form that does not read as it names nothing");
        }
    }

    /// <summary>
    /// A text External ID is compared ignoring case unless its attribute is case-exact (#2051), as the import's own
    /// lookup compares it.
    /// </summary>
    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task FixupCrossBatchReferenceIdsAsync_TextExternalIdDifferingOnlyInCase_MatchesUnlessTheAttributeIsCaseExactAsync(
        bool caseExact, bool expectResolved)
    {
        var seed = await SeedExternalIdSystemAsync(AttributeDataType.Text, caseExact: caseExact);
        var differingInCase = Reference(seed, "LEAVER-01");
        var exact = Reference(seed, "Leaver-01");
        await WriteIdentifiedAsync(seed.Group, "group-01", [differingInCase, exact]);
        var targetId = await WriteIdentifiedAsync(seed.User, "Leaver-01");

        var resolved = await FixupAsync(seed.SystemId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.EqualTo(expectResolved ? 2 : 1));
            Assert.That(await ReadReferenceValueIdAsync(exact.Id), Is.EqualTo(targetId), "the identifier as written always matches");
            Assert.That(await ReadReferenceValueIdAsync(differingInCase.Id), Is.EqualTo(expectResolved ? targetId : (Guid?)null));
        }
    }

    /// <summary>
    /// An identifier that objects of two Object Types carry is ambiguous unless the reference declares its target
    /// Object Type (#1285): the fix-up does not guess between them, as the import does not, and marks nothing it did
    /// not link.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task FixupCrossBatchReferenceIdsAsync_ExternalIdCarriedByTwoObjectTypes_IsLinkedOnlyWhereTheTargetIsDeclaredAsync(bool targetDeclared)
    {
        var seed = await SeedExternalIdSystemAsync(AttributeDataType.Text, memberDeclaresUser: targetDeclared);
        var userId = await WriteIdentifiedAsync(seed.User, "shared-01");
        await WriteIdentifiedAsync(seed.Group, "shared-01");
        var member = Reference(seed, "shared-01");
        var groupId = await WriteIdentifiedAsync(seed.Group, "group-01", [member]);
        await SetMarksAsync(seed.SystemId, marked: false);
        var before = await ReadMarkAsync(groupId);

        var resolved = await FixupAsync(seed.SystemId);

        var after = await ReadMarkAsync(groupId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.EqualTo(targetDeclared ? 1 : 0));
            Assert.That(await ReadReferenceValueIdAsync(member.Id), Is.EqualTo(targetDeclared ? userId : (Guid?)null));
            Assert.That(after.Marked, Is.EqualTo(targetDeclared));
            Assert.That(after.RowVersion != before.RowVersion, Is.EqualTo(targetDeclared), "the object is written only where its value is linked");
        }
    }

    /// <summary>
    /// A reference whose Object Type is resolved by Secondary External ID (a text one, and no declared target) is not
    /// looked up by External ID, as the import does not look it up that way: a DN that happens to equal some object's
    /// External ID names nothing.
    /// </summary>
    [Test]
    public async Task FixupCrossBatchReferenceIdsAsync_ReferenceResolvedBySecondaryExternalId_IsNotLookedUpByExternalIdAsync()
    {
        var seed = await SeedExternalIdSystemAsync(AttributeDataType.Text, groupHasTextSecondaryExternalId: true);
        await WriteIdentifiedAsync(seed.User, "user-01");
        var member = Reference(seed, "user-01");
        await WriteIdentifiedAsync(seed.Group, "group-01", [member]);

        var resolved = await FixupAsync(seed.SystemId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.Zero);
            Assert.That(await ReadReferenceValueIdAsync(member.Id), Is.Null);
        }
    }

    /// <summary>
    /// An object of another Connected System is not named by an External ID it happens to carry: the lookup is of this
    /// Connected System's Object Types alone.
    /// </summary>
    [Test]
    public async Task FixupCrossBatchReferenceIdsAsync_ExternalIdCarriedByAnotherSystemsObject_IsNotLinkedAsync()
    {
        var seed = await SeedExternalIdSystemAsync(AttributeDataType.Text);
        var other = await SeedExternalIdSystemAsync(AttributeDataType.Text, name: "Yellowstone");
        await WriteIdentifiedAsync(other.User, "user-01");
        var member = Reference(seed, "user-01");
        await WriteIdentifiedAsync(seed.Group, "group-01", [member]);

        var resolved = await FixupAsync(seed.SystemId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.Zero);
            Assert.That(await ReadReferenceValueIdAsync(member.Id), Is.Null);
        }
    }

    /// <summary>
    /// Looking references up by External ID runs with JIT off as the rest of the finding does (#2849), and the
    /// resolutions it finds are applied with the others: each batch marks the objects holding its values and gives
    /// the values their ids, more than one batch included.
    /// </summary>
    [Test]
    public async Task FixupCrossBatchReferenceIdsAsync_LookingUpByExternalId_RunsWithJitOffAndAppliesInBatchesAsync()
    {
        var seed = await SeedExternalIdSystemAsync(AttributeDataType.Guid);
        var externalIds = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid().ToString()).ToList();
        var members = externalIds.Select(externalId => Reference(seed, externalId)).ToList();
        var groupId = await WriteIdentifiedAsync(seed.Group, Guid.NewGuid().ToString(), members);
        var userIds = new List<Guid>();
        foreach (var externalId in externalIds)
            userIds.Add(await WriteIdentifiedAsync(seed.User, externalId));
        await SetMarksAsync(seed.SystemId, marked: false);

        await using var recorder = await StatementPlanRecorder.OpenAsync(_connectionString);
        int resolved;
        await using (var ctx = NewContext(recorder.Connection))
            resolved = await new PostgresDataRepository(ctx).Sync.FixupCrossBatchReferenceIdsAsync(seed.SystemId, batchSize: 2);

        var linked = new List<Guid?>();
        foreach (var member in members)
            linked.Add(await ReadReferenceValueIdAsync(member.Id));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorder.Notices.Where(n => n.InvariantSeverity == "WARNING").Select(n => n.MessageText), Is.Empty);
            Assert.That(recorder.PlansOf("CREATE TEMP TABLE \"_jim_cso_reference_probes\""), Has.Count.EqualTo(1).And.All.Contains("jit = 'off'"),
                "writing what to look up by External ID runs with JIT off");
            Assert.That(recorder.PlansOf("INSERT INTO \"_jim_cso_reference_fixup\""), Has.Count.EqualTo(1).And.All.Contains("jit = 'off'"),
                "and so does looking it up");
            Assert.That(recorder.PlansOf("UPDATE \"ConnectedSystemObjects\" AS cso"), Has.Count.EqualTo(3), "each of the three batches marks the objects holding its values");
            Assert.That(recorder.PlansOf("UPDATE \"ConnectedSystemObjectAttributeValues\" av"), Has.Count.EqualTo(3), "and gives the values their ids");

            Assert.That(resolved, Is.EqualTo(5));
            Assert.That(linked, Is.EqualTo(userIds.Select(id => (Guid?)id)), "each identifier is linked to the object carrying it");
            Assert.That((await ReadMarkAsync(groupId)).Marked, Is.True);
        }
    }

    #endregion

    /// <summary>
    /// Runs <paramref name="action"/> under a span of the test's own and returns every span completed in its trace.
    /// </summary>
    private async Task<List<Activity>> RecordAsync(Func<Task> action)
    {
        ActivityTraceId traceId;
        using (var root = TestSource.StartActivity("Test"))
        {
            Assert.That(root, Is.Not.Null, "the test's listener samples its own source");
            traceId = root!.TraceId;
            await action();
        }
        return [.. _stopped.Where(s => s.TraceId == traceId)];
    }

    #region seeding

    private sealed record SeededType(int SystemId, int TypeId, int DnId, int MemberId);

    private sealed record SeededSystems(SeededType Glitterband, SeededType Yellowstone);

    /// <summary>
    /// Two Connected Systems whose objects carry their DN as the Secondary External ID and a multi-valued Reference
    /// attribute.
    /// </summary>
    private async Task<SeededSystems> SeedSystemAsync()
    {
        await using var seed = NewContext();
        var connectorDefinition = new ConnectorDefinition { Name = "Test Connector", BuiltIn = true };
        var glitterband = NewSystem(connectorDefinition, "Glitterband");
        var yellowstone = NewSystem(connectorDefinition, "Yellowstone");
        seed.AddRange(connectorDefinition, glitterband.ObjectType, yellowstone.ObjectType);
        await seed.SaveChangesAsync();

        return new SeededSystems(glitterband.ToSeeded(), yellowstone.ToSeeded());
    }

    private sealed record NewSystemSchema(ConnectedSystemObjectType ObjectType, ConnectedSystemObjectTypeAttribute Dn, ConnectedSystemObjectTypeAttribute Member)
    {
        public SeededType ToSeeded() => new(ObjectType.ConnectedSystem.Id, ObjectType.Id, Dn.Id, Member.Id);
    }

    private static NewSystemSchema NewSystem(ConnectorDefinition connectorDefinition, string name)
    {
        var system = new ConnectedSystem { Name = name, ConnectorDefinition = connectorDefinition };
        var objectType = new ConnectedSystemObjectType { Name = "entry", ConnectedSystem = system, Selected = true };
        var dn = new ConnectedSystemObjectTypeAttribute
        {
            Name = "distinguishedName", ConnectedSystemObjectType = objectType, Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued, Selected = true, IsSecondaryExternalId = true
        };
        var member = new ConnectedSystemObjectTypeAttribute
        {
            Name = "member", ConnectedSystemObjectType = objectType, Type = AttributeDataType.Reference,
            AttributePlurality = AttributePlurality.MultiValued, Selected = true
        };
        objectType.Attributes.AddRange([dn, member]);
        return new NewSystemSchema(objectType, dn, member);
    }

    /// <summary>
    /// An object in the given system whose Secondary External ID is the given DN, through the import's create writer.
    /// </summary>
    private async Task<Guid> WritePersonAsync(SeededType type, string dn)
    {
        var person = NewObject(type, dn);
        await using var ctx = NewContext();
        await new PostgresDataRepository(ctx).Sync.CreateConnectedSystemObjectsAsync([person]);
        return person.Id;
    }

    /// <summary>
    /// An object in the given system holding references by DN alone, as an import writes references to objects it did
    /// not know; returns the object's id and its reference values' ids, in the order given.
    /// </summary>
    private async Task<(Guid ObjectId, List<Guid> ValueIds)> WriteObjectWithReferencesAsync(
        SeededType type, string dn, params string[] referenceDns)
    {
        var owner = NewObject(type, dn);
        var values = referenceDns
            .Select(referenceDn => new ConnectedSystemObjectAttributeValue
            {
                Id = Guid.NewGuid(), AttributeId = type.MemberId, UnresolvedReferenceValue = referenceDn
            })
            .ToList();
        owner.AttributeValues.AddRange(values);

        await using var ctx = NewContext();
        await new PostgresDataRepository(ctx).Sync.CreateConnectedSystemObjectsAsync([owner]);
        return (owner.Id, values.Select(v => v.Id).ToList());
    }

    /// <summary>
    /// An object in the Glitterband system holding a reference the import resolved: its DN and the id of the object
    /// it was resolved to, which the writer keeps because that object is already written.
    /// </summary>
    private async Task<Guid> WriteResolvedReferenceAsync(SeededSystems seed, string referenceDn, Guid referencedObjectId)
    {
        var owner = NewObject(seed.Glitterband, $"CN=Holder {Guid.NewGuid():N},OU=Groups,DC=glitterband,DC=local");
        var value = new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), AttributeId = seed.Glitterband.MemberId, UnresolvedReferenceValue = referenceDn, ReferenceValueId = referencedObjectId
        };
        owner.AttributeValues.Add(value);

        await using var ctx = NewContext();
        await new PostgresDataRepository(ctx).Sync.CreateConnectedSystemObjectsAsync([owner], previouslyCommittedCsoIds: [referencedObjectId]);
        Assert.That(await ReadReferenceValueIdAsync(value.Id), Is.EqualTo(referencedObjectId), "precondition: the writer keeps the id");
        return value.Id;
    }

    private static ConnectedSystemObject NewObject(SeededType type, string dn)
    {
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(), ConnectedSystemId = type.SystemId, TypeId = type.TypeId, ExternalIdAttributeId = type.DnId,
            SecondaryExternalIdAttributeId = type.DnId, Status = ConnectedSystemObjectStatus.Normal
        };
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { Id = Guid.NewGuid(), AttributeId = type.DnId, StringValue = dn });
        return cso;
    }

    private sealed record SeededIdentifiedType(int SystemId, int TypeId, int ExternalIdAttributeId, AttributeDataType ExternalIdType);

    private sealed record SeededExternalIdSystem(int SystemId, SeededIdentifiedType User, SeededIdentifiedType Group, int MemberId);

    /// <summary>
    /// A Connected System whose objects are identified by an External ID of the given data type and carry no Secondary
    /// External ID, as a source that names a member by its id is: a user Object Type, and a group Object Type with a
    /// multi-valued member reference, which declares users as its target only where asked. The group can be given a
    /// text Secondary External ID, which makes its references ones the import resolves by Secondary External ID alone.
    /// </summary>
    private async Task<SeededExternalIdSystem> SeedExternalIdSystemAsync(AttributeDataType externalIdType, bool caseExact = false,
        bool memberDeclaresUser = false, bool groupHasTextSecondaryExternalId = false, string name = "Meridian")
    {
        await using var seed = NewContext();
        var connectorDefinition = new ConnectorDefinition { Name = $"{name} Test Connector", BuiltIn = true };
        var system = new ConnectedSystem { Name = name, ConnectorDefinition = connectorDefinition };
        var user = new ConnectedSystemObjectType { Name = "user", ConnectedSystem = system, Selected = true };
        var userExternalId = ExternalIdAttribute(user);
        var group = new ConnectedSystemObjectType { Name = "group", ConnectedSystem = system, Selected = true };
        var groupExternalId = ExternalIdAttribute(group);
        var member = new ConnectedSystemObjectTypeAttribute
        {
            Name = "member", ConnectedSystemObjectType = group, Type = AttributeDataType.Reference,
            AttributePlurality = AttributePlurality.MultiValued, Selected = true, ReferencedObjectType = memberDeclaresUser ? user : null
        };
        group.Attributes.Add(member);
        if (groupHasTextSecondaryExternalId)
        {
            group.Attributes.Add(new ConnectedSystemObjectTypeAttribute
            {
                Name = "distinguishedName", ConnectedSystemObjectType = group, Type = AttributeDataType.Text,
                AttributePlurality = AttributePlurality.SingleValued, Selected = true, IsSecondaryExternalId = true
            });
        }

        seed.AddRange(connectorDefinition, user, group);
        await seed.SaveChangesAsync();

        return new SeededExternalIdSystem(system.Id,
            new SeededIdentifiedType(system.Id, user.Id, userExternalId.Id, externalIdType),
            new SeededIdentifiedType(system.Id, group.Id, groupExternalId.Id, externalIdType),
            member.Id);

        ConnectedSystemObjectTypeAttribute ExternalIdAttribute(ConnectedSystemObjectType objectType)
        {
            var attribute = new ConnectedSystemObjectTypeAttribute
            {
                Name = "id", ConnectedSystemObjectType = objectType, Type = externalIdType,
                AttributePlurality = AttributePlurality.SingleValued, Selected = true, IsExternalId = true, CaseExact = caseExact
            };
            objectType.Attributes.Add(attribute);
            return attribute;
        }
    }

    /// <summary>
    /// An object of the given type identified by the given External ID, stored in the column its data type is stored
    /// in, through the import's create writer, with any further values given. A reference value keeps an id it holds
    /// only where the object it names is listed as already written.
    /// </summary>
    private async Task<Guid> WriteIdentifiedAsync(SeededIdentifiedType type, string externalId,
        IReadOnlyCollection<ConnectedSystemObjectAttributeValue>? values = null, HashSet<Guid>? alreadyWritten = null)
    {
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(), ConnectedSystemId = type.SystemId, TypeId = type.TypeId, ExternalIdAttributeId = type.ExternalIdAttributeId,
            Status = ConnectedSystemObjectStatus.Normal
        };
        var identifier = new ConnectedSystemObjectAttributeValue { Id = Guid.NewGuid(), AttributeId = type.ExternalIdAttributeId };
        switch (type.ExternalIdType)
        {
            case AttributeDataType.Guid:
                identifier.GuidValue = Guid.Parse(externalId);
                break;
            case AttributeDataType.Number:
                identifier.IntValue = int.Parse(externalId, CultureInfo.InvariantCulture);
                break;
            case AttributeDataType.LongNumber:
                identifier.LongValue = long.Parse(externalId, CultureInfo.InvariantCulture);
                break;
            case AttributeDataType.Decimal:
                identifier.DecimalValue = decimal.Parse(externalId, CultureInfo.InvariantCulture);
                break;
            default:
                identifier.StringValue = externalId;
                break;
        }

        cso.AttributeValues.Add(identifier);
        cso.AttributeValues.AddRange(values ?? []);

        await using var ctx = NewContext();
        await new PostgresDataRepository(ctx).Sync.CreateConnectedSystemObjectsAsync([cso], previouslyCommittedCsoIds: alreadyWritten);
        return cso.Id;
    }

    /// <summary>
    /// A member reference held by identifier, as an import writes one, with the id of the object it names where given.
    /// </summary>
    private static ConnectedSystemObjectAttributeValue Reference(SeededExternalIdSystem seed, string heldAs, Guid? referencedObjectId = null) => new()
    {
        Id = Guid.NewGuid(), AttributeId = seed.MemberId, UnresolvedReferenceValue = heldAs, ReferenceValueId = referencedObjectId
    };

    /// <summary>An External ID of the given data type that no test's object under test carries.</summary>
    private static string OtherExternalId(AttributeDataType externalIdType, int n) => externalIdType switch
    {
        AttributeDataType.Guid => Guid.NewGuid().ToString(),
        AttributeDataType.Number => (1000 + n).ToString(CultureInfo.InvariantCulture),
        AttributeDataType.LongNumber => (8_000_000_000L + n).ToString(CultureInfo.InvariantCulture),
        AttributeDataType.Decimal => (1000.5m + n).ToString(CultureInfo.InvariantCulture),
        _ => $"other-{n}"
    };

    /// <summary>
    /// Sets or clears the synchronisation-pending mark of every object in the Connected System: the create writer marks
    /// what it creates, so a test of what marks an object starts by clearing it.
    /// </summary>
    private async Task SetMarksAsync(int connectedSystemId, bool marked)
    {
        await using var ctx = NewContext();
        await ctx.Database.ExecuteSqlRawAsync(
            @"UPDATE ""ConnectedSystemObjects"" SET ""SynchronisationPending"" = {0} WHERE ""ConnectedSystemId"" = {1}", marked, connectedSystemId);
    }

    private async Task<(bool Marked, uint RowVersion)> ReadMarkAsync(Guid objectId)
    {
        await using var ctx = NewContext();
        var row = await ctx.ConnectedSystemObjects.AsNoTracking().Where(cso => cso.Id == objectId)
            .Select(cso => new { cso.SynchronisationPending, cso.xmin }).SingleAsync();
        return (row.SynchronisationPending, row.xmin);
    }

    private async Task<int> FixupAsync(int connectedSystemId)
    {
        await using var ctx = NewContext();
        return await new PostgresDataRepository(ctx).Sync.FixupCrossBatchReferenceIdsAsync(connectedSystemId);
    }

    private async Task<Guid?> ReadReferenceValueIdAsync(Guid valueId)
    {
        await using var ctx = NewContext();
        return await ctx.ConnectedSystemObjectAttributeValues
            .AsNoTracking()
            .Where(av => av.Id == valueId)
            .Select(av => av.ReferenceValueId)
            .SingleAsync();
    }

    #endregion
}
