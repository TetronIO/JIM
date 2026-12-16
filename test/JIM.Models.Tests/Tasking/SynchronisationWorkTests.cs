// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using JIM.Models.Tasking;
using NUnit.Framework;

namespace JIM.Models.Tests.Tasking;

/// <summary>
/// Tests <see cref="SynchronisationWork"/>, the single classification of which Worker Task types count as
/// synchronisation work under way for Pause Synchronisation (#1619).
/// </summary>
[TestFixture]
public class SynchronisationWorkTests
{
    private static IEnumerable<Type> ConcreteWorkerTaskTypes() =>
        typeof(WorkerTask).Assembly.GetTypes().Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(WorkerTask)));

    [Test]
    public void EveryConcreteWorkerTaskType_IsClassifiedInExactlyOneSet()
    {
        var problems = new List<string>();
        foreach (var type in ConcreteWorkerTaskTypes())
        {
            var counted = SynchronisationWork.CountedTaskTypes.Contains(type);
            var uncounted = SynchronisationWork.UncountedTaskTypes.Contains(type);
            if (counted && uncounted)
                problems.Add($"{type.Name} is in both sets");
            else if (!counted && !uncounted)
                problems.Add($"{type.Name} is not classified; add it to {nameof(SynchronisationWork)}");
        }

        Assert.That(problems, Is.Empty, string.Join("; ", problems));
    }

    [Test]
    public void ClassifiedTypes_AreAllConcreteWorkerTaskTypes()
    {
        var concrete = ConcreteWorkerTaskTypes().ToHashSet();
        var unknown = SynchronisationWork.CountedTaskTypes.Concat(SynchronisationWork.UncountedTaskTypes)
            .Where(t => !concrete.Contains(t)).Select(t => t.Name).ToList();

        Assert.That(unknown, Is.Empty, string.Join(", ", unknown));
    }

    [TestCase(typeof(SynchronisationWorkerTask), true)]
    [TestCase(typeof(TemporalScopeReconciliationWorkerTask), true)]
    [TestCase(typeof(RecallExportMappingValuesWorkerTask), true)]
    [TestCase(typeof(DeleteSyncRuleWorkerTask), true)]
    [TestCase(typeof(ClearConnectedSystemObjectsWorkerTask), true)]
    [TestCase(typeof(DeleteConnectedSystemWorkerTask), true)]
    [TestCase(typeof(SchemaRefreshRemovalWorkerTask), true)]
    [TestCase(typeof(ConfigurationChangePreviewWorkerTask), false)]
    [TestCase(typeof(AuxiliaryClassDiscoveryWorkerTask), false)]
    [TestCase(typeof(HistoryRetentionCleanupWorkerTask), false)]
    [TestCase(typeof(ExampleDataTemplateWorkerTask), false)]
    public void Includes_ByType_ReturnsExpected(Type type, bool expected)
    {
        Assert.That(SynchronisationWork.Includes(type), Is.EqualTo(expected));
    }

    [Test]
    public void Includes_ByInstance_UsesTheRuntimeType()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SynchronisationWork.Includes(new SynchronisationWorkerTask()), Is.True);
            Assert.That(SynchronisationWork.Includes(new HistoryRetentionCleanupWorkerTask()), Is.False);
        }
    }

    [Test]
    public void Includes_UnclassifiedType_Throws()
    {
        Assert.Throws<ArgumentException>(() => SynchronisationWork.Includes(typeof(string)));
    }
}
