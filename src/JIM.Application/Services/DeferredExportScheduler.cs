// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Transactional;

namespace JIM.Application.Services;

/// <summary>
/// Orders the export's deferred pass so the largest work starts first (#2905), behind whatever it waits on: an export
/// referring to an object another export of the pass gives its anchor goes after that export, wherever the two were
/// queued (#3221).
/// </summary>
/// <remarks>
/// <para>
/// With several workers the pass can finish no sooner than its longest batch, and reaches that floor only when the longest
/// batch starts early enough for the others to overlap it. In queue order where the largest groups fell was arbitrary: at
/// 500,000 objects the largest group's batch was in the last chunk, and ran alone for over two minutes at the end.
/// </para>
/// <para>
/// The constraint is reference resolution. A chunk is resolved against the referenced objects' anchors as it is loaded,
/// before any of it is written. A reference to an object whose anchor is already held (a DN staged when the object was
/// provisioned, say) resolves wherever the export falls. A reference to an object written by another export of the pass,
/// whose anchor the target system generates or which the export renames, resolves only once that export has been
/// written. Such a dependency is kept: the waiting export goes in a later stage than the export it waits on, and stages
/// run one after another, so that export has always been written by the time the waiting export's chunk is loaded. A
/// chain of any depth takes a stage for each link: a group of groups of groups, or a user, their manager and that
/// manager's manager, all created by one run.
/// </para>
/// <para>
/// Where the two exports were queued does not come into it (#3221). Queue order, (CreatedAt, Id), follows the order a
/// synchronisation reached the objects in, which among objects of one type says nothing of which refers to which. The
/// pass once kept a dependency only on an export queued earlier, as queue order itself had served it, so a group queued
/// before the groups it nests was written without them and needed a second export for those members, or not, from one
/// run to the next of the same data.
/// </para>
/// <para>
/// Only a cycle cannot be ordered: two new groups that are each a member of the other, where neither can be written
/// with the other's anchor before the other exists. Among the exports of a cycle the dependencies on an export queued
/// earlier are kept and the rest are not (<see cref="DeferredExportPlan.UnorderableDependencyCount"/>), which leaves at
/// least one of them resolved without a reference: it is written in part where the Connector can add the reference
/// later, or held back whole, and a later export completes it (#1398). Every export outside the cycle is still ordered
/// against the exports in it.
/// </para>
/// <para>
/// Within a stage, exports run largest first. Chunks and batches are cut by weight as well as count, so gathering the
/// heaviest exports together neither loads more at once than queue order's heaviest chunk did (the pass holds one chunk in
/// memory) nor packs them into one batch that would outlast everything else.
/// </para>
/// <para>
/// The plan also says which chunks may be prepared ahead (#2605), while the batches of the chunk before them are still
/// being written: see <see cref="DeferredExportPlan.CanPrepareAhead"/>. No export of a stage waits on another export of
/// it in the sense above, but a stage may still hold one of a cycle's references that imposes no stage; the pass has
/// always resolved such a reference when the referrer's chunk was loaded after that export was written, so a chunk
/// holding one is not prepared ahead.
/// </para>
/// </remarks>
public static class DeferredExportScheduler
{
    /// <summary>
    /// Plans the order of the deferred pass.
    /// </summary>
    /// <param name="queueOrder">The pass's Pending Export ids, in the (CreatedAt, Id) order they were collected in.</param>
    /// <param name="summary">How much each export writes, and which wait on another export of the pass.</param>
    /// <param name="chunkSize">The most exports a chunk holds (<see cref="ExportExecutionOptions.DeferredChunkSize"/>).</param>
    /// <param name="batchSize">The most exports a batch holds (<see cref="ExportExecutionOptions.BatchSize"/>).</param>
    public static DeferredExportPlan Plan(IReadOnlyList<Guid> queueOrder, DeferredExportOrderingSummary summary, int chunkSize, int batchSize)
    {
        ArgumentNullException.ThrowIfNull(queueOrder);
        ArgumentNullException.ThrowIfNull(summary);
        chunkSize = Math.Max(1, chunkSize);
        batchSize = Math.Max(1, batchSize);

        // Position in queue order, the first occurrence winning (the collection never repeats an id; this is defensive).
        var position = new Dictionary<Guid, int>(queueOrder.Count);
        var ordered = new List<Guid>(queueOrder.Count);
        foreach (var id in queueOrder.Where(id => !position.ContainsKey(id)))
        {
            position[id] = ordered.Count;
            ordered.Add(id);
        }

        var weights = ordered.ToDictionary(id => id, id => Math.Max(1, summary.ChangeCounts.TryGetValue(id, out var count) ? count : 0));
        var totalWeight = weights.Values.Sum(w => (long)w);

        // The dependencies between two exports of the pass, by queue position.
        var dependencies = summary.Dependencies
            .Where(dependency => dependency.ReferrerId != dependency.TargetId
                && position.ContainsKey(dependency.ReferrerId) && position.ContainsKey(dependency.TargetId))
            .Select(dependency => (Referrer: position[dependency.ReferrerId], Target: position[dependency.TargetId]))
            .Distinct()
            .ToList();
        var staging = StageByDependency(ordered.Count, dependencies);
        var stageOf = ordered.ToDictionary(id => id, id => staging.StageOf[position[id]]);

        // No chunk outweighs the heaviest chunk queue order loaded, so the pass never holds more at once than it did. A batch
        // takes on no more than its share by count of the pass's weight (the batch size's worth of the average export), nor
        // more than queue order's heaviest batch. Where every export weighs the same, both cut exactly where the count does.
        long HeaviestQueueOrderRun(int runSize) => ordered.Count == 0
            ? long.MaxValue
            : ordered.Chunk(runSize).Max(run => run.Sum(id => (long)weights[id]));
        var chunkWeightBudget = HeaviestQueueOrderRun(chunkSize);
        var batchWeightBudget = ordered.Count == 0
            ? long.MaxValue
            : Math.Min((totalWeight * batchSize + ordered.Count - 1) / ordered.Count, HeaviestQueueOrderRun(batchSize));

        var stages = ordered
            .GroupBy(id => stageOf[id])
            .OrderBy(stage => stage.Key)
            .Select(stage => (IReadOnlyList<Guid[]>)CutIntoBatches(
                    stage.OrderByDescending(id => weights[id]).ThenBy(id => position[id]).ToList(),
                    id => weights[id], chunkSize, chunkWeightBudget)
                .Select(chunk => chunk.ToArray())
                .ToList())
            .ToList();

        return new DeferredExportPlan
        {
            Stages = stages,
            Weights = weights,
            BatchWeightBudget = batchWeightBudget,
            DependentCount = staging.DependentCount,
            UnorderableDependencyCount = staging.UnorderableDependencyCount,
            PreparableAhead = PreparableAhead(stages, summary.Dependencies)
        };
    }

    /// <summary>
    /// Gives each export of the pass its stage: one after the latest stage of the exports it waits on, and the first when
    /// it waits on none (#3221). An export waits on every export it depends on, wherever the two were queued, except
    /// within a cycle of exports that depend on each other, where it waits only on those queued before it.
    /// </summary>
    /// <remarks>
    /// Tarjan's algorithm finds the cycles (the strongly connected components of the dependencies) in one walk, and hands
    /// the components back with everything a component depends on ahead of it, which is the order the stages are worked
    /// out in. The walk keeps its own stack: a chain of dependencies as long as the pass must not run out of the thread's.
    /// </remarks>
    /// <param name="count">How many exports the pass holds; an export is named by its queue position.</param>
    /// <param name="dependencies">Each dependency between two different exports of the pass, once.</param>
    private static (int[] StageOf, int DependentCount, int UnorderableDependencyCount) StageByDependency(
        int count, IReadOnlyList<(int Referrer, int Target)> dependencies)
    {
        var stageOf = new int[count];
        if (dependencies.Count == 0)
            return (stageOf, 0, 0);

        // Each export's targets, side by side in one array: those of export n are targetsOf[firstTarget[n]..firstTarget[n + 1]].
        var firstTarget = new int[count + 1];
        foreach (var (referrer, _) in dependencies)
            firstTarget[referrer + 1]++;
        for (var n = 0; n < count; n++)
            firstTarget[n + 1] += firstTarget[n];
        var targetsOf = new int[dependencies.Count];
        var filled = new int[count];
        foreach (var (referrer, target) in dependencies)
            targetsOf[firstTarget[referrer] + filled[referrer]++] = target;

        const int unvisited = -1;
        var visitedAt = new int[count];
        Array.Fill(visitedAt, unvisited);
        var earliestReached = new int[count];
        var nextTarget = new int[count];
        var componentOf = new int[count];
        var awaitingComponent = new Stack<int>();
        var onAwaitingComponent = new bool[count];
        var walk = new Stack<int>();
        var visits = 0;
        var componentCount = 0;

        void Visit(int export)
        {
            visitedAt[export] = earliestReached[export] = visits++;
            nextTarget[export] = firstTarget[export];
            awaitingComponent.Push(export);
            onAwaitingComponent[export] = true;
            walk.Push(export);
        }

        for (var start = 0; start < count; start++)
        {
            if (visitedAt[start] != unvisited)
                continue;

            Visit(start);
            while (walk.Count > 0)
            {
                var export = walk.Peek();
                if (nextTarget[export] < firstTarget[export + 1])
                {
                    var target = targetsOf[nextTarget[export]++];
                    if (visitedAt[target] == unvisited)
                        Visit(target);
                    else if (onAwaitingComponent[target])
                        earliestReached[export] = Math.Min(earliestReached[export], visitedAt[target]);
                    continue;
                }

                // Everything the export leads to has been walked. It closes a component when it leads back to nothing
                // visited before it: the component is itself and whatever has been walked since and not yet placed.
                walk.Pop();
                if (walk.Count > 0)
                    earliestReached[walk.Peek()] = Math.Min(earliestReached[walk.Peek()], earliestReached[export]);
                if (earliestReached[export] != visitedAt[export])
                    continue;

                int member;
                do
                {
                    member = awaitingComponent.Pop();
                    onAwaitingComponent[member] = false;
                    componentOf[member] = componentCount;
                } while (member != export);
                componentCount++;
            }
        }

        // A dependency is kept unless both exports are in one component, a cycle, and the target was queued after the
        // referrer: within a cycle no order serves every dependency, so its exports keep queue order among themselves.
        bool Kept(int referrer, int target) => componentOf[referrer] != componentOf[target] || target < referrer;

        // A component is numbered after every component it depends on, and within one a kept target was queued earlier,
        // so in this order every kept target's stage is known before its referrer's.
        var dependentCount = 0;
        foreach (var export in Enumerable.Range(0, count).OrderBy(export => componentOf[export]).ThenBy(export => export))
        {
            var stage = 0;
            for (var n = firstTarget[export]; n < firstTarget[export + 1]; n++)
            {
                if (Kept(export, targetsOf[n]))
                    stage = Math.Max(stage, stageOf[targetsOf[n]] + 1);
            }

            stageOf[export] = stage;
            if (stage > 0)
                dependentCount++;
        }

        return (stageOf, dependentCount, dependencies.Count(dependency => !Kept(dependency.Referrer, dependency.Target)));
    }

    /// <summary>
    /// Per chunk, whether it may be prepared while the batches of the chunks before it in its stage are still being written
    /// (#2605; <see cref="DeferredExportPlan.CanPrepareAhead"/>). Every chunk but a stage's first, unless one of its exports
    /// refers to the object of an export in an earlier chunk of the stage whose anchor that export supplies. Such a
    /// reference imposes no stage (the two exports are in a cycle, and the one it names was queued later),
    /// but the pass resolves a chunk against what has been written by the time it is loaded, and so may resolve it; the
    /// chunk is loaded when it always was, so it resolves no less. Every other reference resolves the same whenever the
    /// chunk is prepared: to an object the pass does not give an anchor, a stage before (finished), or this chunk or one
    /// after it (not yet written either way).
    /// </summary>
    private static List<bool> PreparableAhead(IReadOnlyList<IReadOnlyList<Guid[]>> stages, IReadOnlyList<DeferredExportDependency> dependencies)
    {
        var located = new Dictionary<Guid, (int Stage, int Chunk)>();
        var preparable = new List<bool>();
        for (var stageIndex = 0; stageIndex < stages.Count; stageIndex++)
        {
            for (var chunkInStage = 0; chunkInStage < stages[stageIndex].Count; chunkInStage++)
            {
                foreach (var id in stages[stageIndex][chunkInStage])
                    located.TryAdd(id, (stageIndex, preparable.Count));
                preparable.Add(chunkInStage > 0);
            }
        }

        foreach (var dependency in dependencies)
        {
            if (located.TryGetValue(dependency.ReferrerId, out var referrer)
                && located.TryGetValue(dependency.TargetId, out var target)
                && referrer.Stage == target.Stage
                && target.Chunk < referrer.Chunk)
            {
                preparable[referrer.Chunk] = false;
            }
        }

        return preparable;
    }

    /// <summary>
    /// Cuts <paramref name="items"/> into consecutive runs, keeping their order: a run closes once it holds
    /// <paramref name="batchSize"/> items, or when the next item would take it over <paramref name="weightBudget"/>. An
    /// item heavier than the budget makes a run of its own. Cuts both the pass's chunks and their batches.
    /// </summary>
    public static List<List<T>> CutIntoBatches<T>(IReadOnlyList<T> items, Func<T, int> weightOf, int batchSize, long weightBudget)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(weightOf);
        batchSize = Math.Max(1, batchSize);

        var batches = new List<List<T>>();
        var current = new List<T>();
        long currentWeight = 0;
        foreach (var item in items)
        {
            var weight = Math.Max(1, weightOf(item));
            if (current.Count > 0 && (current.Count >= batchSize || currentWeight + weight > weightBudget))
            {
                batches.Add(current);
                current = [];
                currentWeight = 0;
            }

            current.Add(item);
            currentWeight += weight;
        }

        if (current.Count > 0)
            batches.Add(current);
        return batches;
    }
}
