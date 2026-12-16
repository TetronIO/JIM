// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Services;
using JIM.Models.Transactional;

namespace JIM.Worker.Tests.Services;

/// <summary>
/// Pins the order the export's deferred pass works through its exports in (#2905): the largest work first, so the
/// longest batch starts early enough for the others to overlap it, behind whatever it waits on. A reference to another
/// export of the pass resolves within the run only once that export has been written, so an export waiting on another
/// goes in a later stage than it, wherever the two were queued (#3221): queue order, (CreatedAt, Id), follows the order a
/// synchronisation happened to reach the objects in, not what refers to what. Only exports that refer to each other in a
/// cycle cannot all be ordered, and keep queue order among themselves.
/// </summary>
[TestFixture]
public class DeferredExportSchedulerTests
{
    private const int LargeChunk = 1_000;
    private const int LargeBatch = 1_000;

    [Test]
    public void Plan_IndependentExports_OrdersThemLargestFirst()
    {
        var ids = Ids(5);
        var summary = Summary(ids, [1, 5, 3, 8, 2]);

        var plan = DeferredExportScheduler.Plan(ids, summary, LargeChunk, LargeBatch);

        Assert.That(Order(plan), Is.EqualTo(new[] { ids[3], ids[1], ids[2], ids[4], ids[0] }));
    }

    [Test]
    public void Plan_EqualSizes_KeepsQueueOrderBetweenThem()
    {
        var ids = Ids(5);
        var summary = Summary(ids, [4, 7, 4, 7, 4]);

        var plan = DeferredExportScheduler.Plan(ids, summary, LargeChunk, LargeBatch);

        Assert.That(Order(plan), Is.EqualTo(new[] { ids[1], ids[3], ids[0], ids[2], ids[4] }),
            "a tie keeps the (CreatedAt, Id) order the ids were collected in");
    }

    [Test]
    public void Plan_NoChangeCountsKnown_KeepsQueueOrder()
    {
        var ids = Ids(4);

        var plan = DeferredExportScheduler.Plan(ids, new DeferredExportOrderingSummary(), chunkSize: 2, LargeBatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Order(plan), Is.EqualTo(ids));
            Assert.That(plan.WeightOf(ids[0]), Is.EqualTo(1), "an export with no known changes still weighs something");
        }
    }

    [Test]
    public void Plan_DependencyChain_KeepsItsOrderOneStageApart()
    {
        // A nested group chain whose anchors the target system generates: C contains B, B contains A. Queue order wrote A,
        // then B, then C, so each could resolve the one before it; the largest first would put C ahead of both.
        var ids = Ids(3);
        var summary = Summary(ids, [1, 5, 9], (1, 0), (2, 1));

        var plan = DeferredExportScheduler.Plan(ids, summary, LargeChunk, LargeBatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Order(plan), Is.EqualTo(ids), "each export after the one it waits on");
            Assert.That(plan.Stages.Select(stage => stage.SelectMany(chunk => chunk).ToArray()),
                Is.EqualTo(new[] { new[] { ids[0] }, new[] { ids[1] }, new[] { ids[2] } }), "each in a stage of its own");
            Assert.That(plan.DependentCount, Is.EqualTo(2));
        }
    }

    [Test]
    public void Plan_ExportWaitingOnAnIndependentExport_StartsInAChunkAfterItsEvenWithRoomToSpare()
    {
        // A chunk is resolved when it is loaded, before any of it is written, so an export sharing a chunk with the export
        // it waits on cannot resolve against it.
        var ids = Ids(3);
        var summary = Summary(ids, [2, 1, 3], (1, 0));

        var plan = DeferredExportScheduler.Plan(ids, summary, LargeChunk, LargeBatch);
        var chunks = plan.Chunks.ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Order(plan), Is.EqualTo(new[] { ids[2], ids[0], ids[1] }));
            Assert.That(ChunkIndexOf(chunks, ids[1]), Is.GreaterThan(ChunkIndexOf(chunks, ids[0])));
        }
    }

    [Test]
    public void Plan_ReferenceToAnExportQueuedLater_WaitsOnItAllTheSame()
    {
        // Where an export was queued says nothing of what it refers to: the order of a synchronisation's objects decides
        // it. The export queued first waits on the one queued after it, so it goes in the stage after that one's (#3221).
        var ids = Ids(2);
        var summary = Summary(ids, [5, 1], (0, 1));

        var plan = DeferredExportScheduler.Plan(ids, summary, LargeChunk, LargeBatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StagesOf(plan), Is.EqualTo(new[] { new[] { ids[1] }, new[] { ids[0] } }));
            Assert.That(plan.DependentCount, Is.EqualTo(1));
            Assert.That(plan.UnorderableDependencyCount, Is.Zero);
        }
    }

    // ─── A dependency orders two exports wherever they were queued (#3221) ───

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public void Plan_GroupNestingGroupsOfThePass_GoesAfterThemWhereverItWasQueued(int outerGroupPlaceAmongTheGroups)
    {
        // Scenario 036's provisioning to a target that generates its anchors: 22 users, three groups of users, and one group
        // whose members are two of those groups. The users were queued first (their Object Type is synchronised first); the
        // order of the four groups among themselves is whatever the synchronisation's page held them in.
        const int userCount = 22;
        var ids = Ids(userCount + 4);
        var users = Enumerable.Range(0, userCount).ToArray();
        var allDepartments = userCount + outerGroupPlaceAmongTheGroups;
        var groupsOfUsers = Enumerable.Range(userCount, 4).Where(position => position != allDepartments).ToArray();
        var (staff, engineering, finance) = (groupsOfUsers[0], groupsOfUsers[1], groupsOfUsers[2]);

        var sizes = Enumerable.Repeat(9, ids.Count).ToArray();
        sizes[staff] = 27;
        sizes[engineering] = 15;
        sizes[finance] = 14;
        sizes[allDepartments] = 7;
        var dependencies = users.Select(user => (staff, user))
            .Concat(users.Take(userCount / 2).Select(user => (engineering, user)))
            .Concat(users.Skip(userCount / 2).Select(user => (finance, user)))
            .Append((allDepartments, engineering))
            .Append((allDepartments, finance))
            .ToArray();

        var plan = DeferredExportScheduler.Plan(ids, Summary(ids, sizes, dependencies), chunkSize: 100, batchSize: 100);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StagesOf(plan), Is.EqualTo(new Guid[][]
            {
                users.Select(user => ids[user]).ToArray(),
                [ids[staff], ids[engineering], ids[finance]],
                [ids[allDepartments]]
            }), "the users, then the groups holding them, then the group holding two of those groups");
            Assert.That(plan.DependentCount, Is.EqualTo(4), "every group waits; the outer one no less for being queued first");
            Assert.That(plan.UnorderableDependencyCount, Is.Zero);
        }
    }

    [Test]
    public void Plan_GroupOfGroupsOfGroupsQueuedOutermostFirst_TakesAStageForEachLevel()
    {
        // D contains C, C contains B, B contains A, and they were queued D, C, B, A: every reference is to an export queued
        // later. The largest, D, goes last all the same.
        var ids = Ids(4);
        var summary = Summary(ids, [9, 5, 3, 1], (0, 1), (1, 2), (2, 3));

        var plan = DeferredExportScheduler.Plan(ids, summary, LargeChunk, LargeBatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StagesOf(plan), Is.EqualTo(new[] { new[] { ids[3] }, new[] { ids[2] }, new[] { ids[1] }, new[] { ids[0] } }));
            Assert.That(plan.DependentCount, Is.EqualTo(3));
        }
    }

    [Test]
    public void Plan_TwoGroupsSharingAGroupQueuedBetweenThem_BothGoAfterIt()
    {
        // Outer one, the shared inner group, outer two: one outer group was queued before the group they share, one after.
        var ids = Ids(4);
        var summary = Summary(ids, [4, 2, 6, 3], (0, 1), (2, 1));

        var plan = DeferredExportScheduler.Plan(ids, summary, LargeChunk, LargeBatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StagesOf(plan), Is.EqualTo(new[] { new[] { ids[3], ids[1] }, new[] { ids[2], ids[0] } }),
                "the shared group in the first stage, largest first among what waits on nothing; both outer groups after it");
            Assert.That(plan.DependentCount, Is.EqualTo(2));
        }
    }

    [Test]
    public void Plan_UserWhoseManagerAndManagersManagerAreCreatedByThePass_GoesAfterBoth()
    {
        // A dependency is the same whatever the attribute: a report queued before their manager, the manager before theirs,
        // and a second report of the same manager queued last.
        var ids = Ids(4);
        var summary = Summary(ids, [8, 8, 8, 8], (0, 1), (1, 2), (3, 1));

        var plan = DeferredExportScheduler.Plan(ids, summary, LargeChunk, LargeBatch);

        Assert.That(StagesOf(plan), Is.EqualTo(new[] { new[] { ids[2] }, new[] { ids[1] }, new[] { ids[0], ids[3] } }));
    }

    [Test]
    public void Plan_DependenciesInAnyQueueOrder_PutEveryExportInTheEarliestStageAfterAllItWaitsOn()
    {
        // 300 exports in a random queue order, each waiting on up to three exports that cannot wait on it in turn (so there
        // is no cycle), wherever those were queued.
        var random = new Random(3221);
        var ids = Ids(300);
        var rank = Enumerable.Range(0, ids.Count).OrderBy(_ => random.Next()).ToArray();
        var sizes = ids.Select(_ => random.Next(1, 50)).ToArray();
        var dependencies = new List<(int Referrer, int Target)>();
        for (var referrer = 0; referrer < ids.Count; referrer++)
        {
            var lowerRanked = Enumerable.Range(0, ids.Count).Where(target => rank[target] < rank[referrer]).ToArray();
            for (var n = 0; n < 3 && lowerRanked.Length > 0 && random.Next(3) > 0; n++)
                dependencies.Add((referrer, lowerRanked[random.Next(lowerRanked.Length)]));
        }

        var plan = DeferredExportScheduler.Plan(ids, Summary(ids, sizes, [.. dependencies]), chunkSize: 16, batchSize: 4);

        var stageOf = new Dictionary<Guid, int>();
        for (var stage = 0; stage < plan.Stages.Count; stage++)
        {
            foreach (var id in plan.Stages[stage].SelectMany(chunk => chunk))
                stageOf[id] = stage;
        }

        var targetsOf = dependencies.ToLookup(dependency => ids[dependency.Referrer], dependency => ids[dependency.Target]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Order(plan), Is.EquivalentTo(ids), "every export of the pass, once");
            Assert.That(ids.Where(id => stageOf[id] != (targetsOf[id].Any() ? 1 + targetsOf[id].Max(target => stageOf[target]) : 0)), Is.Empty,
                "each export is one stage after the latest of the exports it waits on, and in the first stage when it waits on none");
            Assert.That(plan.DependentCount, Is.EqualTo(ids.Count(id => targetsOf[id].Any())));
            Assert.That(plan.UnorderableDependencyCount, Is.Zero);
            Assert.That(plan.Stages.Select(stage => stage.SelectMany(chunk => chunk).Select(plan.WeightOf).ToArray()),
                Is.All.Ordered.Descending, "largest first within every stage");
            Assert.That(plan.Chunks.Max(chunk => chunk.Length), Is.LessThanOrEqualTo(16));
        }
    }

    [Test]
    public void Plan_VeryLongChainQueuedInReverse_IsOrderedWithoutRunningOutOfStack()
    {
        // Each export waits on the one queued after it: 20,000 stages, found by a walk that does not recurse.
        const int length = 20_000;
        var ids = Ids(length);
        var summary = Summary(ids, Enumerable.Repeat(1, length).ToArray(),
            Enumerable.Range(0, length - 1).Select(position => (position, position + 1)).ToArray());

        var plan = DeferredExportScheduler.Plan(ids, summary, LargeChunk, LargeBatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Stages, Has.Count.EqualTo(length));
            Assert.That(Order(plan), Is.EqualTo(Enumerable.Reverse(ids)));
            Assert.That(plan.DependentCount, Is.EqualTo(length - 1));
        }
    }

    // ─── Exports that refer to each other cannot all go after what they wait on (#3221) ───

    [Test]
    public void Plan_TwoExportsReferringToEachOther_KeepQueueOrderBetweenThem()
    {
        // Two new groups, each a member of the other. No order writes both before the other is resolved, so the pair is left
        // as queue order had it: the one queued second waits on the first, which is written without that member (in part,
        // where the Connector can add it later) and completed by a later export.
        var ids = Ids(2);
        var summary = Summary(ids, [3, 9], (0, 1), (1, 0));

        var plan = DeferredExportScheduler.Plan(ids, summary, LargeChunk, LargeBatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StagesOf(plan), Is.EqualTo(new[] { new[] { ids[0] }, new[] { ids[1] } }));
            Assert.That(plan.DependentCount, Is.EqualTo(1));
            Assert.That(plan.UnorderableDependencyCount, Is.EqualTo(1), "the first's reference to the second");
        }
    }

    [Test]
    public void Plan_ThreeExportsReferringRoundInACycle_KeepOnlyTheDependenciesQueueOrderHonouredAmongThem()
    {
        // A refers to B, B to C, C to A, queued A, B, C: among them only C's reference is to an export queued before it.
        var ids = Ids(3);
        var summary = Summary(ids, [2, 3, 4], (0, 1), (1, 2), (2, 0));

        var plan = DeferredExportScheduler.Plan(ids, summary, LargeChunk, LargeBatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StagesOf(plan), Is.EqualTo(new[] { new[] { ids[1], ids[0] }, new[] { ids[2] } }));
            Assert.That(plan.DependentCount, Is.EqualTo(1));
            Assert.That(plan.UnorderableDependencyCount, Is.EqualTo(2));
        }
    }

    [Test]
    public void Plan_ExportsOutsideACycle_AreOrderedAgainstItsExportsWhereverTheyWereQueued()
    {
        // Queued: D, A, B, E. A and B refer to each other. D, queued first, refers to B; A refers to E, queued last. Only the
        // pair's own references to each other cannot both be honoured.
        var ids = Ids(4);
        var summary = Summary(ids, [1, 1, 1, 1], (1, 2), (2, 1), (0, 2), (1, 3));

        var plan = DeferredExportScheduler.Plan(ids, summary, LargeChunk, LargeBatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StagesOf(plan), Is.EqualTo(new[] { new[] { ids[3] }, new[] { ids[1] }, new[] { ids[2] }, new[] { ids[0] } }),
                "E, then A which waits on it, then B which waits on A, then D which waits on B");
            Assert.That(plan.DependentCount, Is.EqualTo(3));
            Assert.That(plan.UnorderableDependencyCount, Is.EqualTo(1), "A's reference to B");
        }
    }

    [Test]
    public void Plan_MixedIndependentAndDependentExports_OrdersEachStageLargestFirstAfterTheStagesItWaitsOn()
    {
        // Queue order: U1(3), G1(10), G2(2, waits on G1), U2(7), G3(6, waits on G2), G4(4, waits on G1).
        var ids = Ids(6);
        var summary = Summary(ids, [3, 10, 2, 7, 6, 4], (2, 1), (4, 2), (5, 1));

        var plan = DeferredExportScheduler.Plan(ids, summary, LargeChunk, LargeBatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Stages.Select(stage => stage.SelectMany(chunk => chunk).ToArray()), Is.EqualTo(new[]
            {
                new[] { ids[1], ids[3], ids[0] },
                new[] { ids[5], ids[2] },
                new[] { ids[4] }
            }));
            Assert.That(plan.DependentCount, Is.EqualTo(3));
        }
    }

    [Test]
    public void Plan_DependenciesOnItselfOrOutsideThePass_AreIgnored()
    {
        var ids = Ids(2);
        var summary = new DeferredExportOrderingSummary
        {
            ChangeCounts = new Dictionary<Guid, int> { [ids[0]] = 1, [ids[1]] = 5 },
            Dependencies = [new(ids[1], ids[1]), new(ids[1], Guid.NewGuid()), new(Guid.NewGuid(), ids[0])]
        };

        var plan = DeferredExportScheduler.Plan(ids, summary, LargeChunk, LargeBatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Order(plan), Is.EqualTo(new[] { ids[1], ids[0] }));
            Assert.That(plan.Stages, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public void Plan_SkewedSizes_NoChunkIsHeavierOrLongerThanQueueOrderWouldHaveLoaded()
    {
        // Largest first gathers the heaviest exports together; cut by count alone, the first chunk would hold the heaviest
        // chunk's worth of every heavy export at once. The pass holds one chunk in memory, so no chunk may outweigh the
        // heaviest chunk queue order loaded.
        var random = new Random(2905);
        var ids = Ids(200);
        var sizes = ids.Select(_ => random.Next(10) == 0 ? random.Next(500, 5_000) : random.Next(1, 40)).ToArray();
        var summary = Summary(ids, sizes);
        const int chunkSize = 16;

        var plan = DeferredExportScheduler.Plan(ids, summary, chunkSize, batchSize: 4);

        var weightOf = ids.Select((id, i) => (id, size: sizes[i])).ToDictionary(p => p.id, p => p.size);
        var heaviestQueueOrderChunk = ids.Chunk(chunkSize).Max(chunk => chunk.Sum(id => weightOf[id]));
        var chunks = plan.Chunks.ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chunks.Max(chunk => chunk.Sum(id => weightOf[id])), Is.LessThanOrEqualTo(heaviestQueueOrderChunk));
            Assert.That(chunks.Max(chunk => chunk.Length), Is.LessThanOrEqualTo(chunkSize));
            Assert.That(Order(plan), Is.EquivalentTo(ids), "every export of the pass, once");
            Assert.That(Order(plan).First(), Is.EqualTo(ids[Array.IndexOf(sizes, sizes.Max())]), "the largest first");
        }
    }

    [Test]
    public void Plan_BatchWeightBudget_IsTheBatchSizesWorthOfTheAverageExport()
    {
        var ids = Ids(10);
        var summary = Summary(ids, [30, 20, 10, 10, 10, 5, 5, 5, 3, 2]);

        var plan = DeferredExportScheduler.Plan(ids, summary, LargeChunk, batchSize: 2);

        Assert.That(plan.BatchWeightBudget, Is.EqualTo(20), "two exports' worth of an average of 10 changes");
    }

    [Test]
    public void Plan_BatchWeightBudget_NeverExceedsQueueOrdersHeaviestBatch()
    {
        // One heavy export alone at the end: four exports' worth of the average (12) outweighs any batch queue order made.
        var ids = Ids(5);
        var summary = Summary(ids, [1, 1, 1, 1, 10]);

        var plan = DeferredExportScheduler.Plan(ids, summary, LargeChunk, batchSize: 4);

        Assert.That(plan.BatchWeightBudget, Is.EqualTo(10), "queue order's heaviest batch was the heavy export alone");
    }

    [Test]
    public void Plan_EqualSizes_CutsChunksAndBatchesWhereTheCountDoes()
    {
        // Weight only bites where exports differ: equal exports are cut exactly as queue order cut them.
        var ids = Ids(5);
        var summary = Summary(ids, [3, 3, 3, 3, 3]);

        var plan = DeferredExportScheduler.Plan(ids, summary, chunkSize: 2, batchSize: 2);
        var batches = DeferredExportScheduler.CutIntoBatches(ids, plan.WeightOf, batchSize: 2, plan.BatchWeightBudget);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Chunks.Select(chunk => chunk.Length), Is.EqualTo(new[] { 2, 2, 1 }));
            Assert.That(batches.Select(batch => batch.Count), Is.EqualTo(new[] { 2, 2, 1 }));
        }
    }

    [Test]
    public void CutIntoBatches_ClosesABatchAtTheBatchSizeOrTheWeightBudget()
    {
        int[] weights = [10, 6, 5, 4, 1, 1, 1];

        var batches = DeferredExportScheduler.CutIntoBatches(weights, w => w, batchSize: 3, weightBudget: 10);

        Assert.That(batches, Is.EqualTo(new[] { new[] { 10 }, new[] { 6 }, new[] { 5, 4, 1 }, new[] { 1, 1 } }));
    }

    [Test]
    public void CutIntoBatches_AnExportHeavierThanTheBudget_TakesABatchOfItsOwn()
    {
        int[] weights = [50, 1, 1];

        var batches = DeferredExportScheduler.CutIntoBatches(weights, w => w, batchSize: 5, weightBudget: 10);

        Assert.That(batches, Is.EqualTo(new[] { new[] { 50 }, new[] { 1, 1 } }));
    }

    // ─── Preparing a chunk ahead (#2605) ───

    [Test]
    public void Plan_ChunksOfAStageReferringToNoOtherExportOfIt_CanEachBePreparedAheadButTheFirst()
    {
        var ids = Ids(4);
        var summary = Summary(ids, [4, 3, 2, 1]);

        var plan = DeferredExportScheduler.Plan(ids, summary, chunkSize: 1, LargeBatch);

        Assert.That(Enumerable.Range(0, 4).Select(plan.CanPrepareAhead), Is.EqualTo(new[] { false, true, true, true }),
            "a stage's first chunk is never prepared before the stages ahead of it have finished");
    }

    [Test]
    public void Plan_ReferenceToAnExportInAnEarlierChunkOfTheSameStage_IsNotPreparedAhead()
    {
        // A refers to B, B to C, C to A, queued A, X, B, C. The cycle leaves A's reference to B imposing no stage, so the two
        // share one; but B is the largest and goes first, and a chunk prepared once B has been written resolves A's
        // reference, as the pass always has. Preparing A's chunk while B's batch still runs would leave it unresolved.
        var ids = Ids(4);
        var summary = Summary(ids, [1, 4, 5, 2], (0, 2), (2, 3), (3, 0));

        var plan = DeferredExportScheduler.Plan(ids, summary, chunkSize: 1, LargeBatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StagesOf(plan), Is.EqualTo(new[] { new[] { ids[2], ids[1], ids[0] }, new[] { ids[3] } }));
            Assert.That(plan.CanPrepareAhead(1), Is.True, "the chunk between them refers to nothing");
            Assert.That(plan.CanPrepareAhead(2), Is.False, "A's chunk waits until B's chunk has been handed out, as before");
            Assert.That(plan.CanPrepareAhead(3), Is.False, "the first chunk of the next stage");
        }
    }

    [Test]
    public void Plan_ReferenceToAnExportInALaterChunk_DoesNotHoldBackPreparingAhead()
    {
        // The same cycle queued A, B, C with A the largest: B's chunk comes after A's, and B refers only to C, a stage on.
        var ids = Ids(3);
        var summary = Summary(ids, [5, 1, 3], (0, 1), (1, 2), (2, 0));

        var plan = DeferredExportScheduler.Plan(ids, summary, chunkSize: 1, LargeBatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StagesOf(plan), Is.EqualTo(new[] { new[] { ids[0], ids[1] }, new[] { ids[2] } }));
            Assert.That(plan.CanPrepareAhead(1), Is.True);
        }
    }

    [Test]
    public void Plan_FirstChunkOfALaterStage_IsNotPreparedAhead()
    {
        var ids = Ids(3);
        var summary = Summary(ids, [1, 5, 4], (1, 0));

        var plan = DeferredExportScheduler.Plan(ids, summary, chunkSize: 1, LargeBatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Stages.Select(stage => stage.Count), Is.EqualTo(new[] { 2, 1 }));
            Assert.That(Enumerable.Range(0, 3).Select(plan.CanPrepareAhead), Is.EqualTo(new[] { false, true, false }));
            Assert.That(plan.CanPrepareAhead(3), Is.False, "past the last chunk");
        }
    }

    // ─── Helpers ───

    private static List<Guid> Ids(int count) => Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();

    /// <summary>The sizes by queue position, and each dependency as (referrer position, target position).</summary>
    private static DeferredExportOrderingSummary Summary(IReadOnlyList<Guid> ids, int[] sizes, params (int Referrer, int Target)[] dependencies) => new()
    {
        ChangeCounts = ids.Select((id, i) => (id, i)).ToDictionary(p => p.id, p => sizes[p.i]),
        Dependencies = dependencies.Select(d => new DeferredExportDependency(ids[d.Referrer], ids[d.Target])).ToList()
    };

    private static List<Guid> Order(DeferredExportPlan plan) => plan.Chunks.SelectMany(chunk => chunk).ToList();

    /// <summary>Each stage's exports, in the order the pass works through them.</summary>
    private static Guid[][] StagesOf(DeferredExportPlan plan) => plan.Stages.Select(stage => stage.SelectMany(chunk => chunk).ToArray()).ToArray();

    private static int ChunkIndexOf(List<Guid[]> chunks, Guid id) => chunks.FindIndex(chunk => chunk.Contains(id));
}
