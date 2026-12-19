// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Application;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Interfaces;
using JIM.Models.Localisation;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.PostgresData;
using JIM.Worker.Tests.Models;
using Microsoft.EntityFrameworkCore;
using MockQueryable.Moq;
using Moq;
using SyncRepository = JIM.InMemoryData.SyncRepository;

namespace JIM.Worker.Tests.OutboundSync;

/// <summary>
/// Tests for ExportExecutionServer parallel batch processing (Phase 3).
/// Validates that MaxParallelism > 1 processes batches concurrently using separate
/// DbContext and connector instances, and that results are correctly aggregated.
/// </summary>
[TestFixture]
public class ExportExecutionParallelBatchTests
{
    #region accessors
    private Mock<JimDbContext> MockJimDbContext { get; set; } = null!;
    private List<Activity> ActivitiesData { get; set; } = null!;
    private Mock<DbSet<Activity>> MockDbSetActivities { get; set; } = null!;
    private List<ConnectedSystem> ConnectedSystemsData { get; set; } = null!;
    private List<ConnectedSystemObject> ConnectedSystemObjectsData { get; set; } = null!;
    private Mock<DbSet<ConnectedSystemObject>> MockDbSetConnectedSystemObjects { get; set; } = null!;
    private List<ConnectedSystemRunProfile> ConnectedSystemRunProfilesData { get; set; } = null!;
    private Mock<DbSet<ConnectedSystemRunProfile>> MockDbSetConnectedSystemRunProfiles { get; set; } = null!;
    private Mock<DbSet<ConnectedSystem>> MockDbSetConnectedSystems { get; set; } = null!;
    private List<ConnectedSystemObjectType> ConnectedSystemObjectTypesData { get; set; } = null!;
    private Mock<DbSet<ConnectedSystemObjectType>> MockDbSetConnectedSystemObjectTypes { get; set; } = null!;
    private List<ConnectedSystemObjectTypeAttribute> ConnectedSystemAttributesData { get; set; } = null!;
    private Mock<DbSet<ConnectedSystemObjectTypeAttribute>> MockDbSetConnectedSystemAttributes { get; set; } = null!;
    private List<ConnectedSystemPartition> ConnectedSystemPartitionsData { get; set; } = null!;
    private Mock<DbSet<ConnectedSystemPartition>> MockDbSetConnectedSystemPartitions { get; set; } = null!;
    private List<PendingExport> PendingExportsData { get; set; } = null!;
    private Mock<DbSet<PendingExport>> MockDbSetPendingExports { get; set; } = null!;
    private List<MetaverseObjectType> MetaverseObjectTypesData { get; set; } = null!;
    private Mock<DbSet<MetaverseObjectType>> MockDbSetMetaverseObjectTypes { get; set; } = null!;
    private List<MetaverseObject> MetaverseObjectsData { get; set; } = null!;
    private Mock<DbSet<MetaverseObject>> MockDbSetMetaverseObjects { get; set; } = null!;
    private List<SyncRule> SyncRulesData { get; set; } = null!;
    private Mock<DbSet<SyncRule>> MockDbSetSyncRules { get; set; } = null!;
    private JimApplication Jim { get; set; } = null!;
    private SyncRepository SyncRepo { get; set; } = null!;
    #endregion

    [TearDown]
    public void TearDown()
    {
        Jim?.Dispose();
    }

    [SetUp]
    public void Setup()
    {
        TestUtilities.SetEnvironmentVariables();

        ConnectedSystemRunProfilesData = TestUtilities.GetConnectedSystemRunProfileData();
        MockDbSetConnectedSystemRunProfiles = ConnectedSystemRunProfilesData.BuildMockDbSet();

        var exportRunProfile = ConnectedSystemRunProfilesData.Single(rp => rp.Name == "Dummy Target System Export");
        ActivitiesData = TestUtilities.GetActivityData(exportRunProfile.RunType, exportRunProfile.Id);
        MockDbSetActivities = ActivitiesData.BuildMockDbSet();

        ConnectedSystemsData = TestUtilities.GetConnectedSystemData();
        MockDbSetConnectedSystems = ConnectedSystemsData.BuildMockDbSet();

        ConnectedSystemObjectTypesData = TestUtilities.GetConnectedSystemObjectTypeData();
        MockDbSetConnectedSystemObjectTypes = ConnectedSystemObjectTypesData.BuildMockDbSet();

        ConnectedSystemAttributesData = ConnectedSystemObjectTypesData.SelectMany(t => t.Attributes).ToList();
        MockDbSetConnectedSystemAttributes = ConnectedSystemAttributesData.BuildMockDbSet();

        ConnectedSystemObjectsData = TestUtilities.GetConnectedSystemObjectData();
        MockDbSetConnectedSystemObjects = ConnectedSystemObjectsData.BuildMockDbSet();

        ConnectedSystemPartitionsData = TestUtilities.GetConnectedSystemPartitionData();
        MockDbSetConnectedSystemPartitions = ConnectedSystemPartitionsData.BuildMockDbSet();

        PendingExportsData = new List<PendingExport>();
        MockDbSetPendingExports = PendingExportsData.BuildMockDbSet();

        MetaverseObjectTypesData = TestUtilities.GetMetaverseObjectTypeData();
        MockDbSetMetaverseObjectTypes = MetaverseObjectTypesData.BuildMockDbSet();

        MetaverseObjectsData = TestUtilities.GetMetaverseObjectData();
        MockDbSetMetaverseObjects = MetaverseObjectsData.BuildMockDbSet();

        SyncRulesData = TestUtilities.GetSyncRuleData();
        MockDbSetSyncRules = SyncRulesData.BuildMockDbSet();

        MockJimDbContext = new Mock<JimDbContext>();
        TestUtilities.SetUpEmptyConnectedSystemGraphMocks(MockJimDbContext);
        MockJimDbContext.Setup(m => m.Activities).Returns(MockDbSetActivities.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemAttributes).Returns(MockDbSetConnectedSystemAttributes.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemObjectTypes).Returns(MockDbSetConnectedSystemObjectTypes.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemObjects).Returns(MockDbSetConnectedSystemObjects.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemPartitions).Returns(MockDbSetConnectedSystemPartitions.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemRunProfiles).Returns(MockDbSetConnectedSystemRunProfiles.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystems).Returns(MockDbSetConnectedSystems.Object);
        MockJimDbContext.Setup(m => m.MetaverseObjectTypes).Returns(MockDbSetMetaverseObjectTypes.Object);
        MockJimDbContext.Setup(m => m.MetaverseObjects).Returns(MockDbSetMetaverseObjects.Object);
        MockJimDbContext.Setup(m => m.PendingExports).Returns(MockDbSetPendingExports.Object);
        MockJimDbContext.Setup(m => m.SyncRules).Returns(MockDbSetSyncRules.Object);
        // Collision Remediation reads whether Metaverse Object changes are tracked; an empty set falls back to the default.
        MockJimDbContext.Setup(m => m.ServiceSettingItems).Returns(new List<ServiceSetting>().BuildMockDbSet().Object);

        SyncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First());
        Jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: SyncRepo);
    }

    /// <summary>
    /// Tests that with MaxParallelism=1 (default), the sequential code path is used.
    /// The connector is called with batches sequentially and results are correct.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_MaxParallelism1_UsesSequentialPathAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        // Create 3 Pending Exports (fits in 1 batch with default size 100)
        for (var i = 0; i < 3; i++)
        {
            var cso = CreateCso(targetSystem, targetUserType);
            ConnectedSystemObjectsData.Add(cso);
            var pe = CreatePendingExport(targetSystem, cso, displayNameAttr, $"Value {i}");
            PendingExportsData.Add(pe);
            SyncRepo.SeedPendingExport(pe);
        }

        var mockConnector = CreateMockConnector(ConnectedSystemExportResult.Succeeded());

        var options = new ExportExecutionOptions
        {
            BatchSize = 100,
            MaxParallelism = 1
        };

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None);

        // Assert
        Assert.That(result.SuccessCount, Is.EqualTo(3));
        Assert.That(result.FailedCount, Is.EqualTo(0));
        Assert.That(result.ProcessedExportItems, Has.Count.EqualTo(3));
    }

    /// <summary>
    /// Tests that MaxParallelism > 1 without connector/repository factories falls back to sequential.
    /// This is the safety path - parallel execution requires both factories.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_MaxParallelismWithoutFactories_UsesSequentialPathAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        for (var i = 0; i < 3; i++)
        {
            var cso = CreateCso(targetSystem, targetUserType);
            ConnectedSystemObjectsData.Add(cso);
            var pe = CreatePendingExport(targetSystem, cso, displayNameAttr, $"Value {i}");
            PendingExportsData.Add(pe);
            SyncRepo.SeedPendingExport(pe);
        }

        var mockConnector = CreateMockConnector(ConnectedSystemExportResult.Succeeded());

        var options = new ExportExecutionOptions
        {
            BatchSize = 2,
            MaxParallelism = 4  // High parallelism but no factories
        };

        // Act - no connectorFactory or repositoryFactory passed
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None);

        // Assert - should still work via sequential path
        Assert.That(result.SuccessCount, Is.EqualTo(3));
        Assert.That(result.FailedCount, Is.EqualTo(0));
    }

    /// <summary>
    /// #1820: Max Export Parallelism is how many export batches run at once, and that includes the first pass, which
    /// carries every export without unresolved references. It ran one batch at a time whatever the setting said.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_MaxParallelism2_RunsImmediateBatchesConcurrentlyAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        SeedFreshExports(targetSystem, 4);

        // Each export call waits (bounded) until a second is in flight, so overlapping calls are what lets them finish.
        var inFlight = 0;
        var maxInFlight = 0;
        var secondInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<List<ConnectedSystemExportResult>> WaitForCompany(IList<PendingExport> exports)
        {
            var now = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref maxInFlight, now);
            if (now >= 2)
                secondInFlight.TrySetResult();
            await Task.WhenAny(secondInFlight.Task, Task.Delay(TimeSpan.FromSeconds(2)));
            Interlocked.Decrement(ref inFlight);
            return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
        }

        var primaryConnector = CreateAsyncScriptedConnector(WaitForCompany);
        Func<IConnector> connectorFactory = () => CreateAsyncScriptedConnector(WaitForCompany).Object;
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, primaryConnector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 2, MaxParallelism = 2 },
            CancellationToken.None, connectorFactory: connectorFactory, repositoryFactory: repositoryFactory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(maxInFlight, Is.EqualTo(2), "both batches of the first pass should be with a Connector at once");
            Assert.That(result.SuccessCount, Is.EqualTo(4));
            Assert.That(result.FailedCount, Is.EqualTo(0));
            Assert.That(result.ProcessedExportItems, Has.Count.EqualTo(4));
        }
    }

    /// <summary>
    /// #1820: each worker keeps its Connector for every batch it runs. Opening a connection per batch cost a bind per 100
    /// exports, and against a remote directory over TLS that is a round trip worth avoiding.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelImmediateBatches_EachWorkerOpensOneConnectorForAllItsBatchesAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        SeedFreshExports(targetSystem, 8);

        // A worker opens its Connector with the first batch it takes, so the second worker has to take one for there to be
        // a Connector to count. Each export call therefore waits (bounded) until a second is in flight: without that, one
        // worker can run all eight batches before the other is scheduled, and no second Connector is ever opened.
        var exportCalls = 0;
        var inFlight = 0;
        var secondInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<List<ConnectedSystemExportResult>> Succeed(IList<PendingExport> exports)
        {
            Interlocked.Increment(ref exportCalls);
            if (Interlocked.Increment(ref inFlight) >= 2)
                secondInFlight.TrySetResult();
            await Task.WhenAny(secondInFlight.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Interlocked.Decrement(ref inFlight);
            return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
        }

        var primaryConnector = CreateAsyncScriptedConnector(Succeed);
        var workerConnectors = new System.Collections.Concurrent.ConcurrentBag<Mock<IConnectorExportUsingCalls>>();
        Func<IConnector> connectorFactory = () =>
        {
            var connector = CreateAsyncScriptedConnector(Succeed);
            workerConnectors.Add(connector.As<IConnectorExportUsingCalls>());
            return connector.Object;
        };
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, primaryConnector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 1, MaxParallelism = 2 },
            CancellationToken.None, connectorFactory: connectorFactory, repositoryFactory: repositoryFactory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(8));
            Assert.That(exportCalls, Is.EqualTo(8), "one export call per batch");
            Assert.That(workerConnectors, Has.Count.EqualTo(1), "with two workers, one Connector beyond the primary is opened, for every batch its worker runs");
            foreach (var connector in workerConnectors)
            {
                connector.Verify(c => c.OpenExportConnection(It.IsAny<IList<ConnectedSystemSettingValue>>(), It.IsAny<string?>()), Times.Once);
                connector.Verify(c => c.CloseExportConnection(), Times.Once);
            }
        }
    }

    /// <summary>
    /// #1820: a failed batch on the first pass stops further batches being taken, as the sequential pass always has (the
    /// Connector is likely broken). A batch already with the other worker finishes and is recorded; nothing further is
    /// read, marked or sent, so every export beyond is left exactly as it was for the next run.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelImmediateBatchFails_StopsTakingFurtherBatchesAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var exports = SeedFreshExports(targetSystem, 8);
        var before = exports.ToDictionary(pe => pe.Id, PendingExportRetryState.Of);

        // The second worker's batch fails once the primary's (worker 0, first batch) is with its Connector (see
        // SecondWorkerRendezvous). The primary's batch finishes only once the failed worker closes its Connector, which it
        // does after stopping the taking (#3235), so the primary's worker finds nothing more to take.
        var rendezvous = new SecondWorkerRendezvous();
        var failedConnectorClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primaryConnector = CreateAsyncScriptedConnector(async sent =>
        {
            await rendezvous.ArriveAndWaitAsync();
            await Task.WhenAny(failedConnectorClosed.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            return sent.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
        });
        Func<IConnector> connectorFactory = () =>
        {
            var failing = CreateAsyncScriptedConnector(_ =>
            {
                rendezvous.Arrive();
                throw new InvalidOperationException("The directory went away");
            });
            failing.As<IConnectorExportUsingCalls>().Setup(c => c.CloseExportConnection())
                .Callback(() => failedConnectorClosed.TrySetResult())
                .Returns((string?)null);
            return failing.Object;
        };
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, primaryConnector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 1, MaxParallelism = 2 },
            CancellationToken.None, connectorFactory: connectorFactory, repositoryFactory: repositoryFactory);

        var untouched = exports.Skip(2).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.FailedCount, Is.EqualTo(1), "the failed batch is recorded");
            Assert.That(result.SuccessCount, Is.EqualTo(1), "the batch already with the other worker finishes");
            Assert.That(untouched.Select(PendingExportRetryState.Of), Is.EqualTo(untouched.Select(pe => before[pe.Id])),
                "no batch is taken after the failure");
            Assert.That(untouched.Select(pe => pe.Status), Has.All.EqualTo(PendingExportStatus.Pending));
        }
    }

    /// <summary>
    /// #2813: the caller selects a batch by summary, so when a worker cannot load the batch on its own context there is
    /// no copy of its exports to name the failures from. Each failure is still recorded, naming its object and change as
    /// before: the exports are loaded on the caller's context to describe them.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelBatchCannotBeLoaded_RecordsAFailureNamingEachObjectAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var exports = SeedFreshExports(targetSystem, 4);
        var connector = CreateMockConnector(ConnectedSystemExportResult.Succeeded());

        // Each worker's first batch fails to load, and a failure stops the taking, so the second worker has to have taken
        // its batch before the first worker's load fails (see SecondWorkerRendezvous).
        var rendezvous = new SecondWorkerRendezvous();
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, connector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 1, MaxParallelism = 2 },
            CancellationToken.None, connectorFactory: () => CreateMockConnector(ConnectedSystemExportResult.Succeeded()).Object,
            repositoryFactory: () => new SyncRepositoryScope(new UnloadableSyncRepository(rendezvous)));

        var objectByExport = exports.ToDictionary(pe => pe.Id, pe => pe.ConnectedSystemObject);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.Zero, "no batch could be loaded, so none was sent");
            Assert.That(result.FailedCount, Is.EqualTo(2), "each worker's first batch failed, and a failed batch stops the taking");
            Assert.That(result.ProcessedExportItems, Has.Count.EqualTo(2));
            Assert.That(result.ProcessedExportItems.All(item => !item.Succeeded && item.ErrorMessage!.Contains(UnloadableSyncRepository.Failure)), Is.True,
                "each item reports the load's failure");
            Assert.That(result.ProcessedExportItems.All(item => item.ConnectedSystemObject != null
                && item.ConnectedSystemObject.Id == objectByExport[item.PendingExportId!.Value]!.Id), Is.True,
                "each item names its export's object, as it did when the caller held the batch's exports");
            Assert.That(result.ProcessedExportItems.All(item => item.ChangeType == PendingExportChangeType.Update), Is.True);
        }
    }

    /// <summary>
    /// #1820: progress writes through the caller's DbContext, which is not safe for two workers at once, so it is never
    /// run concurrently; and every batch's items reach the callback exactly once, each on its own batch's repository
    /// (#2902), never the caller's.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelImmediateBatches_NeverReportProgressConcurrentlyAndHandEachItemOnOnceAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var exports = SeedFreshExports(targetSystem, 9);

        var inCallerContext = 0;
        var overlaps = 0;
        async Task UseCallerContextAsync()
        {
            if (Interlocked.Increment(ref inCallerContext) > 1)
                Interlocked.Increment(ref overlaps);
            await Task.Delay(5);
            Interlocked.Decrement(ref inCallerContext);
        }

        var streamedIds = new System.Collections.Concurrent.ConcurrentBag<Guid?>();
        var writtenOn = new System.Collections.Concurrent.ConcurrentBag<ISyncRepository>();
        Func<List<ProcessedExportItem>, ISyncRepository, Task> batchCompleted = async (items, repository) =>
        {
            await Task.Delay(5);
            writtenOn.Add(repository);
            foreach (var item in items)
                streamedIds.Add(item.PendingExportId);
        };
        Func<ExportProgressInfo, Task> progress = _ => UseCallerContextAsync();

        Task<List<ConnectedSystemExportResult>> Succeed(IList<PendingExport> sent) =>
            Task.FromResult(sent.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList());
        var primaryConnector = CreateAsyncScriptedConnector(Succeed);
        Func<IConnector> connectorFactory = () => CreateAsyncScriptedConnector(Succeed).Object;
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, primaryConnector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 1, MaxParallelism = 3 },
            CancellationToken.None, progress, connectorFactory: connectorFactory, repositoryFactory: repositoryFactory,
            batchCompletedCallback: batchCompleted);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(9));
            Assert.That(overlaps, Is.EqualTo(0), "progress must never be reported by two workers at once");
            Assert.That(streamedIds, Is.EquivalentTo(exports.Select(pe => (Guid?)pe.Id)), "every export's item is streamed exactly once");
            Assert.That(writtenOn, Has.None.SameAs(SyncRepo), "every batch's items are written on the batch's own repository");
            Assert.That(writtenOn.Distinct().Count(), Is.EqualTo(9), "each batch has a repository of its own");
        }
    }

    /// <summary>
    /// #2902: each parallel batch writes its execution items on its own repository, so two batches' writes run at the
    /// same time rather than queueing for the caller's context one at a time.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelBatches_WriteTheirItemsAtTheSameTimeAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        SeedFreshExports(targetSystem, 4);

        var inFlight = 0;
        var mostInFlight = 0;
        var anotherWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<List<ProcessedExportItem>, ISyncRepository, Task> batchCompleted = async (_, _) =>
        {
            var writing = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref mostInFlight, writing);
            if (writing > 1)
                anotherWriteStarted.TrySetResult();

            // Held open until another batch's write starts, or long enough to show that none can while this one runs.
            await Task.WhenAny(anotherWriteStarted.Task, Task.Delay(TimeSpan.FromSeconds(2)));
            Interlocked.Decrement(ref inFlight);
        };

        Task<List<ConnectedSystemExportResult>> Succeed(IList<PendingExport> sent) =>
            Task.FromResult(sent.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList());
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, CreateAsyncScriptedConnector(Succeed).Object, SyncRunMode.PreviewAndSync,
            new ExportExecutionOptions { BatchSize = 1, MaxParallelism = 2 }, CancellationToken.None,
            connectorFactory: () => CreateAsyncScriptedConnector(Succeed).Object, repositoryFactory: repositoryFactory,
            batchCompletedCallback: batchCompleted);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(4));
            Assert.That(mostInFlight, Is.GreaterThan(1), "a second batch's items are written while the first batch's are");
        }
    }

    /// <summary>
    /// #2902: progress is reported while a batch's execution items are still being written; it no longer queues behind
    /// them for the caller's context.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelBatches_ReportProgressWhileABatchsItemsAreBeingWrittenAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        SeedFreshExports(targetSystem, 4);

        var writes = 0;
        var firstWriteOpen = 0;
        var reportedDuringTheFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstWriteSawAReport = false;
        Func<List<ProcessedExportItem>, ISyncRepository, Task> batchCompleted = async (_, _) =>
        {
            if (Interlocked.Increment(ref writes) != 1)
                return;

            // The first batch's write stays open until progress is reported for another batch, or long enough to show
            // that none can be while it is open.
            Volatile.Write(ref firstWriteOpen, 1);
            firstWriteSawAReport = await Task.WhenAny(reportedDuringTheFirstWrite.Task, Task.Delay(TimeSpan.FromSeconds(2))) == reportedDuringTheFirstWrite.Task;
            Volatile.Write(ref firstWriteOpen, 0);
        };
        Func<ExportProgressInfo, Task> progress = info =>
        {
            if (info.Phase == ExportPhase.Executing && Volatile.Read(ref firstWriteOpen) == 1)
                reportedDuringTheFirstWrite.TrySetResult();
            return Task.CompletedTask;
        };

        Task<List<ConnectedSystemExportResult>> Succeed(IList<PendingExport> sent) =>
            Task.FromResult(sent.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList());
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, CreateAsyncScriptedConnector(Succeed).Object, SyncRunMode.PreviewAndSync,
            new ExportExecutionOptions { BatchSize = 1, MaxParallelism = 2 }, CancellationToken.None, progress,
            connectorFactory: () => CreateAsyncScriptedConnector(Succeed).Object, repositoryFactory: repositoryFactory,
            batchCompletedCallback: batchCompleted);

        Assert.That(firstWriteSawAReport, Is.True, "another batch's progress is reported while the first batch's items are written");
    }

    /// <summary>
    /// #2902: the run's context gate summary has no execution item writes in it: they are made on each batch's own
    /// repository, and only taking the next batch and reporting progress use the caller's context.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelBatches_TakeTheContextGateOnlyForTheNextBatchAndProgressAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        SeedFreshExports(targetSystem, 6);

        Task<List<ConnectedSystemExportResult>> Succeed(IList<PendingExport> sent) =>
            Task.FromResult(sent.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList());
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, CreateAsyncScriptedConnector(Succeed).Object, SyncRunMode.PreviewAndSync,
            new ExportExecutionOptions { BatchSize = 2, MaxParallelism = 3 }, CancellationToken.None, _ => Task.CompletedTask,
            connectorFactory: () => CreateAsyncScriptedConnector(Succeed).Object, repositoryFactory: repositoryFactory,
            batchCompletedCallback: (_, _) => Task.CompletedTask);

        Assert.That(result.ContextGateTimings.Snapshot().Select(t => t.Purpose),
            Is.SubsetOf(new[] { ExportContextGatePurpose.NextBatch, ExportContextGatePurpose.Progress }));
    }

    /// <summary>
    /// #2902: a parallel batch whose execution items cannot be written fails the run, as on the sequential path, rather
    /// than being taken for a failed attempt at a batch whose results are already recorded and the run carrying on
    /// without its items.
    /// </summary>
    [Test]
    public void ExecuteExportsAsync_ParallelBatchsItemsCannotBeWritten_FailsTheRun()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        SeedFreshExports(targetSystem, 6);

        var writes = 0;
        Func<List<ProcessedExportItem>, ISyncRepository, Task> batchCompleted = (_, _) => Interlocked.Increment(ref writes) == 2
            ? throw new InvalidOperationException("The execution items could not be written")
            : Task.CompletedTask;

        Task<List<ConnectedSystemExportResult>> Succeed(IList<PendingExport> sent) =>
            Task.FromResult(sent.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList());
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var thrown = Assert.ThrowsAsync<InvalidOperationException>(async () => await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, CreateAsyncScriptedConnector(Succeed).Object, SyncRunMode.PreviewAndSync,
            new ExportExecutionOptions { BatchSize = 2, MaxParallelism = 2 }, CancellationToken.None,
            connectorFactory: () => CreateAsyncScriptedConnector(Succeed).Object, repositoryFactory: repositoryFactory,
            batchCompletedCallback: batchCompleted));

        Assert.That(thrown!.Message, Is.EqualTo("The execution items could not be written"));
    }

    /// <summary>
    /// #2902: the execution items reporting a failed parallel batch, when they cannot be written, fail the run as on the
    /// sequential path; they were logged and lost, and the run completed as though every failure had been recorded.
    /// </summary>
    [Test]
    public void ExecuteExportsAsync_ParallelFailedBatchsItemsCannotBeWritten_FailsTheRun()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        SeedFreshExports(targetSystem, 4);

        Func<List<ProcessedExportItem>, ISyncRepository, Task> batchCompleted = (items, _) => items.Any(item => !item.Succeeded)
            ? throw new InvalidOperationException("The execution items could not be written")
            : Task.CompletedTask;

        // Only the second worker's Connector fails, so the second worker has to take a batch (see SecondWorkerRendezvous).
        var rendezvous = new SecondWorkerRendezvous();
        async Task<List<ConnectedSystemExportResult>> Succeed(IList<PendingExport> sent)
        {
            await rendezvous.ArriveAndWaitAsync();
            return sent.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
        }
        Task<List<ConnectedSystemExportResult>> Fail(IList<PendingExport> _)
        {
            rendezvous.Arrive();
            throw new InvalidOperationException("The directory went away");
        }
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var thrown = Assert.ThrowsAsync<InvalidOperationException>(async () => await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, CreateAsyncScriptedConnector(Succeed).Object, SyncRunMode.PreviewAndSync,
            new ExportExecutionOptions { BatchSize = 2, MaxParallelism = 2 }, CancellationToken.None,
            connectorFactory: () => CreateAsyncScriptedConnector(Fail).Object,
            repositoryFactory: repositoryFactory, batchCompletedCallback: batchCompleted));

        Assert.That(thrown!.Message, Is.EqualTo("The execution items could not be written"));
    }

    /// <summary>
    /// #1820: cancelling a run while first-pass batches are with their Connectors leaves nothing Executing: each
    /// interrupted batch is put back exactly as it was, and no further batch is taken.
    /// </summary>
    [Test]
    public void ExecuteExportsAsync_ParallelImmediateBatchCancelled_LeavesNothingExecuting()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var exports = SeedFreshExports(targetSystem, 6);
        var before = exports.ToDictionary(pe => pe.Id, PendingExportRetryState.Of);

        using var cts = new CancellationTokenSource();
        Task<List<ConnectedSystemExportResult>> CancelTheRun(IList<PendingExport> _)
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }

        var primaryConnector = CreateAsyncScriptedConnector(CancelTheRun);
        Func<IConnector> connectorFactory = () => CreateAsyncScriptedConnector(CancelTheRun).Object;
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        Assert.CatchAsync<OperationCanceledException>(async () => await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, primaryConnector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 2, MaxParallelism = 2 },
            cts.Token, connectorFactory: connectorFactory, repositoryFactory: repositoryFactory));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exports.Select(pe => pe.Status), Has.None.EqualTo(PendingExportStatus.Executing));
            Assert.That(exports.Select(PendingExportRetryState.Of), Is.EqualTo(exports.Select(pe => before[pe.Id])),
                "every change is exactly as it was before the run");
        }
    }

    /// <summary>
    /// Run Profile Safeguards (#1618) hold on a parallel first pass: a change type over its limit is withheld for the
    /// whole run, so no worker is ever handed one, and every export of it is left as it was.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelImmediateBatches_NeverSendAWithheldChangeTypeAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var exports = SeedFreshExports(targetSystem, 6);
        var before = exports.ToDictionary(pe => pe.Id, PendingExportRetryState.Of);

        var exportCalls = 0;
        Task<List<ConnectedSystemExportResult>> Succeed(IList<PendingExport> sent)
        {
            Interlocked.Increment(ref exportCalls);
            return Task.FromResult(sent.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList());
        }
        var primaryConnector = CreateAsyncScriptedConnector(Succeed);
        Func<IConnector> connectorFactory = () => CreateAsyncScriptedConnector(Succeed).Object;
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, primaryConnector.Object, SyncRunMode.PreviewAndSync,
            new ExportExecutionOptions { BatchSize = 1, MaxParallelism = 3, MaxUpdates = 3 },
            CancellationToken.None, connectorFactory: connectorFactory, repositoryFactory: repositoryFactory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exportCalls, Is.EqualTo(0), "no batch of a withheld type reaches a Connector");
            Assert.That(result.UpdatesWithheld, Is.EqualTo(6));
            Assert.That(exports.Select(PendingExportRetryState.Of), Is.EqualTo(exports.Select(pe => before[pe.Id])),
                "the withheld exports are left as they were");
        }
    }

    /// <summary>
    /// Tests that when a connector throws during sequential batch-loading, exports processed
    /// before the failure are still counted. The failure stops further batch processing but
    /// does not roll back already-completed batches.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ConnectorFailsOnSecondBatch_FirstBatchSucceedsAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        // Create 4 Pending Exports - 2 batches of 2
        for (var i = 0; i < 4; i++)
        {
            var cso = CreateCso(targetSystem, targetUserType);
            ConnectedSystemObjectsData.Add(cso);
            var pe = CreatePendingExport(targetSystem, cso, displayNameAttr, $"Value {i}");
            PendingExportsData.Add(pe);
            SyncRepo.SeedPendingExport(pe);
        }

        // Connector succeeds on first call, throws on second call
        var callCount = 0;
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
            {
                var currentCall = Interlocked.Increment(ref callCount);
                if (currentCall >= 2)
                    throw new Exception("Simulated batch failure on second call");
                return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
            });

        var options = new ExportExecutionOptions
        {
            BatchSize = 2,
            MaxParallelism = 1
        };

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None);

        // Assert - first batch (2 exports) succeeded before the connector threw on second batch
        Assert.That(result.SuccessCount, Is.EqualTo(2), "First batch should succeed before connector failure");
    }

    /// <summary>
    /// Tests that cancellation stops all parallel batches.
    /// </summary>
    [Test]
    public void ExecuteExportsAsync_WhenCancelled_StopsAllBatches()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        // Create 6 Pending Exports - 3 batches of 2
        for (var i = 0; i < 6; i++)
        {
            var cso = CreateCso(targetSystem, targetUserType);
            ConnectedSystemObjectsData.Add(cso);
            var pe = CreatePendingExport(targetSystem, cso, displayNameAttr, $"Value {i}");
            PendingExportsData.Add(pe);
            SyncRepo.SeedPendingExport(pe);
        }

        var primaryConnector = CreateMockConnector(ConnectedSystemExportResult.Succeeded());

        Func<IConnector> connectorFactory = () => CreateMockConnector(ConnectedSystemExportResult.Succeeded()).Object;
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        using var cts = new CancellationTokenSource();
        cts.Cancel(); // Cancel immediately

        var options = new ExportExecutionOptions
        {
            BatchSize = 2,
            MaxParallelism = 3
        };

        // Act & Assert - should throw OperationCanceledException
        Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await Jim.ExportExecution.ExecuteExportsAsync(
                targetSystem,
                primaryConnector.Object,
                SyncRunMode.PreviewAndSync,
                options,
                cts.Token,
                connectorFactory: connectorFactory,
                repositoryFactory: repositoryFactory);
        });
    }

    /// <summary>
    /// Tests that progress callback is invoked during parallel batch processing
    /// and that progress counts are correct.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelWithProgressCallback_ReportsProgressAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        for (var i = 0; i < 4; i++)
        {
            var cso = CreateCso(targetSystem, targetUserType);
            ConnectedSystemObjectsData.Add(cso);
            var pe = CreatePendingExport(targetSystem, cso, displayNameAttr, $"Value {i}");
            PendingExportsData.Add(pe);
            SyncRepo.SeedPendingExport(pe);
        }

        var primaryConnector = CreateMockConnector(ConnectedSystemExportResult.Succeeded());

        Func<IConnector> connectorFactory = () => CreateMockConnector(ConnectedSystemExportResult.Succeeded()).Object;
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var progressReports = new List<ExportProgressInfo>();
        Func<ExportProgressInfo, Task> progressCallback = info =>
        {
            lock (progressReports)
            {
                progressReports.Add(info);
            }
            return Task.CompletedTask;
        };

        var options = new ExportExecutionOptions
        {
            BatchSize = 2,
            MaxParallelism = 2
        };

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            primaryConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None,
            progressCallback,
            connectorFactory: connectorFactory,
            repositoryFactory: repositoryFactory);

        // Assert - progress was reported
        Assert.That(progressReports.Count, Is.GreaterThan(0), "Expected progress to be reported");
        Assert.That(progressReports.Any(p => p.Phase == ExportPhase.Preparing), Is.True, "Expected Preparing phase");
        Assert.That(progressReports.Any(p => p.Phase == ExportPhase.Executing), Is.True, "Expected Executing phase");
        Assert.That(progressReports.Any(p => p.Phase == ExportPhase.Completed), Is.True, "Expected Completed phase");
    }

    /// <summary>
    /// Tests that with only 1 batch (even when MaxParallelism > 1), the sequential path is used.
    /// Parallel overhead is unnecessary for a single batch.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_SingleBatchWithHighParallelism_UsesSequentialPathAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        // Create 2 exports with BatchSize=100, so only 1 batch
        for (var i = 0; i < 2; i++)
        {
            var cso = CreateCso(targetSystem, targetUserType);
            ConnectedSystemObjectsData.Add(cso);
            var pe = CreatePendingExport(targetSystem, cso, displayNameAttr, $"Value {i}");
            PendingExportsData.Add(pe);
            SyncRepo.SeedPendingExport(pe);
        }

        var primaryConnector = CreateMockConnector(ConnectedSystemExportResult.Succeeded());

        var connectorFactoryCalled = false;
        Func<IConnector> connectorFactory = () =>
        {
            connectorFactoryCalled = true;
            return CreateMockConnector(ConnectedSystemExportResult.Succeeded()).Object;
        };

        var repoFactoryCalled = false;
        Func<ISyncRepositoryScope> repositoryFactory = () =>
        {
            repoFactoryCalled = true;
            return new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));
        };

        var options = new ExportExecutionOptions
        {
            BatchSize = 100,  // Large batch size -> 1 batch
            MaxParallelism = 4
        };

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            primaryConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None,
            connectorFactory: connectorFactory,
            repositoryFactory: repositoryFactory);

        // Assert - sequential path used (factories never called since only 1 batch)
        Assert.That(result.SuccessCount, Is.EqualTo(2));
        Assert.That(connectorFactoryCalled, Is.False, "Connector factory should not be called for single batch");
        Assert.That(repoFactoryCalled, Is.False, "Repository factory should not be called for single batch");
    }

    /// <summary>
    /// Tests that ProcessedExportItems are correctly aggregated from parallel batches.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelBatches_AggregatesProcessedExportItemsAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        // Create 6 Pending Exports - 3 batches of 2
        var expectedIds = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            var cso = CreateCso(targetSystem, targetUserType);
            ConnectedSystemObjectsData.Add(cso);
            var pe = CreatePendingExport(targetSystem, cso, displayNameAttr, $"Value {i}");
            PendingExportsData.Add(pe);
            SyncRepo.SeedPendingExport(pe);
            expectedIds.Add(pe.Id);
        }

        var primaryConnector = CreateMockConnector(ConnectedSystemExportResult.Succeeded());
        Func<IConnector> connectorFactory = () => CreateMockConnector(ConnectedSystemExportResult.Succeeded()).Object;
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var options = new ExportExecutionOptions
        {
            BatchSize = 2,
            MaxParallelism = 3
        };

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            primaryConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None,
            connectorFactory: connectorFactory,
            repositoryFactory: repositoryFactory);

        // Assert - all 6 export items aggregated
        Assert.That(result.SuccessCount, Is.EqualTo(6));
        Assert.That(result.ProcessedExportItems, Has.Count.EqualTo(6));
        Assert.That(result.ProcessedExportItems.All(item => item.Succeeded), Is.True);
    }

    /// <summary>
    /// Run Profile Safeguards (#1618): a withheld change type must never reach the parallel deferred
    /// batch dispatcher at all, however many batches an allowed type spans. The ledger's filtering in
    /// <c>ProcessDeferredExportsAsync</c> runs before <c>exportsToWrite</c> is split into batches, so
    /// a withheld type is excluded before parallel dispatch, not raced against it.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelDeferredBatches_WithheldTypeNeverReachesDispatchAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var baseTime = DateTime.UtcNow.AddMinutes(-10);

        // A resolvable reference target shared by every deferred export below.
        var referencedMvoId = SeedResolvableReferenceTarget(targetSystem, targetUserType);
        PendingExport CreateDeferredExport(PendingExportChangeType changeType, DateTime createdAt) =>
            SeedResolvableDeferredExport(targetSystem, targetUserType, changeType, createdAt, referencedMvoId);

        // 4 allowed-type (Update, no limit) deferred exports: with BatchSize=2 these span 2 batches,
        // enough for the parallel dispatcher (useParallelBatches requires deferredBatches.Count > 1).
        var deferredUpdates = Enumerable.Range(0, 4)
            .Select(i => CreateDeferredExport(PendingExportChangeType.Update, baseTime.AddSeconds(i)))
            .ToList();

        // 2 withheld-type (Create, limit 1) deferred exports, later in queue order so the primary
        // loop's fast-path collection (unfiltered by change type) is what gathers them.
        var deferredCreates = Enumerable.Range(0, 2)
            .Select(i => CreateDeferredExport(PendingExportChangeType.Create, baseTime.AddSeconds(10 + i)))
            .ToList();

        var primaryConnector = CreateMockConnector(ConnectedSystemExportResult.Succeeded());

        var connectorFactoryCalled = false;
        Func<IConnector> connectorFactory = () =>
        {
            connectorFactoryCalled = true;
            return CreateMockConnector(ConnectedSystemExportResult.Succeeded()).Object;
        };
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var options = new ExportExecutionOptions
        {
            BatchSize = 2,
            MaxParallelism = 2,
            MaxCreates = 1
        };

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            primaryConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None,
            connectorFactory: connectorFactory,
            repositoryFactory: repositoryFactory);

        // Assert - the allowed type completed via genuine parallel dispatch
        Assert.That(connectorFactoryCalled, Is.True, "the 4 allowed-type exports must have gone through the parallel path to prove the guard, not merely the sequential fallback");
        Assert.That(result.SuccessCount, Is.EqualTo(4));
        Assert.That(deferredUpdates, Has.All.Matches<PendingExport>(u => u.Status == PendingExportStatus.Exported));

        // Assert - the withheld type never reached any batch, parallel or otherwise
        Assert.That(result.CreatesWithheld, Is.EqualTo(2));
        Assert.That(deferredCreates, Has.All.Matches<PendingExport>(c => c.Status == PendingExportStatus.Pending));
        Assert.That(result.ProcessedExportItems.Any(item => item.ChangeType == PendingExportChangeType.Create), Is.False);
    }

    /// <summary>
    /// #1875: a parallel batch's own connector was opened outside the block that closes and disposes it, so one that
    /// failed to connect was neither closed nor disposed, and anything it returned at close (a pin the failure
    /// invalidated) was lost. The batch still fails; its connector must still be closed.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelDeferredBatches_BatchConnectorThatFailsToOpenIsStillClosedAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var baseTime = DateTime.UtcNow.AddMinutes(-10);

        // 4 deferred exports: with BatchSize=2 these span 2 batches, enough for the parallel dispatcher, and the
        // second batch runs on a connector of its own from the factory.
        var referencedMvoId = SeedResolvableReferenceTarget(targetSystem, targetUserType);
        for (var i = 0; i < 4; i++)
            SeedResolvableDeferredExport(targetSystem, targetUserType, PendingExportChangeType.Update, baseTime.AddSeconds(i), referencedMvoId);

        var primaryConnector = CreateMockConnector(ConnectedSystemExportResult.Succeeded());

        var batchConnectors = new System.Collections.Concurrent.ConcurrentBag<Mock<IConnectorExportUsingCalls>>();
        Func<IConnector> connectorFactory = () =>
        {
            var batchConnector = CreateMockConnector(ConnectedSystemExportResult.Succeeded());
            var exportCalls = batchConnector.As<IConnectorExportUsingCalls>();
            exportCalls.Setup(c => c.OpenExportConnection(It.IsAny<IList<ConnectedSystemSettingValue>>(), It.IsAny<string?>()))
                .Throws(new InvalidOperationException("simulated connection failure"));
            batchConnectors.Add(exportCalls);
            return batchConnector.Object;
        };
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var options = new ExportExecutionOptions
        {
            BatchSize = 2,
            MaxParallelism = 2
        };

        // Act
        await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            primaryConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None,
            connectorFactory: connectorFactory,
            repositoryFactory: repositoryFactory);

        // Assert
        Assert.That(batchConnectors, Is.Not.Empty, "precondition: the parallel path created a batch connector of its own");
        foreach (var batchConnector in batchConnectors)
            batchConnector.Verify(c => c.CloseExportConnection(), Times.Once,
                "a batch connector that failed to open must still be closed, so what it returns at close can be persisted");
    }

    /// <summary>
    /// Every connector used for an export must be told the Connected System's managed scope (#1764), not only
    /// the primary one. Each parallel batch gets a fresh connector from the factory, and one that never receives
    /// the scope writes wherever the Attribute Flow points it, including into containers the next import cannot
    /// read back: the very churn the managed scope exists to prevent (#1250, #1255).
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelDeferredBatches_EveryConnectorReceivesManagedScopeAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var baseTime = DateTime.UtcNow.AddMinutes(-10);

        // A selection with an exclusion beneath it, so the scope stated must carry both (#1255).
        var serviceAccounts = new ConnectedSystemContainer { Name = "Service Accounts", ExternalId = "OU=Service Accounts,OU=Corp,DC=test,DC=local", Excluded = true };
        var corp = new ConnectedSystemContainer { Name = "Corp", ExternalId = "OU=Corp,DC=test,DC=local", Selected = true };
        serviceAccounts.ParentContainer = corp;
        corp.ChildContainers.Add(serviceAccounts);
        targetSystem.Partitions = [new ConnectedSystemPartition { Name = "test.local", Selected = true, Containers = [corp] }];

        // 4 deferred exports: with BatchSize=2 these span 2 batches, enough for the parallel dispatcher.
        var referencedMvoId = SeedResolvableReferenceTarget(targetSystem, targetUserType);
        for (var i = 0; i < 4; i++)
            SeedResolvableDeferredExport(targetSystem, targetUserType, PendingExportChangeType.Update, baseTime.AddSeconds(i), referencedMvoId);

        var primaryConnector = CreateMockConnector(ConnectedSystemExportResult.Succeeded());
        var primaryScope = primaryConnector.As<IConnectorManagedScope>();

        var batchScopes = new System.Collections.Concurrent.ConcurrentBag<Mock<IConnectorManagedScope>>();
        Func<IConnector> connectorFactory = () =>
        {
            var batchConnector = CreateMockConnector(ConnectedSystemExportResult.Succeeded());
            batchScopes.Add(batchConnector.As<IConnectorManagedScope>());
            return batchConnector.Object;
        };
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var options = new ExportExecutionOptions
        {
            BatchSize = 2,
            MaxParallelism = 2
        };

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            primaryConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None,
            connectorFactory: connectorFactory,
            repositoryFactory: repositoryFactory);

        // Assert - the exports went through genuine parallel dispatch, so a batch connector was in play
        Assert.That(result.SuccessCount, Is.EqualTo(4));
        Assert.That(batchScopes, Is.Not.Empty, "the exports must have gone through the parallel path, not the sequential fallback");

        // Assert - every batch connector and the primary connector were told the same scope
        var expectedScope = new[] { corp, serviceAccounts };
        foreach (var batchScope in batchScopes)
            batchScope.Verify(s => s.SetManagedScope(It.Is<IReadOnlyList<ConnectedSystemContainer>>(scope => scope.OrderBy(c => c.ExternalId).SequenceEqual(expectedScope.OrderBy(c => c.ExternalId)))), Times.Once,
                "a parallel batch's connector must receive the managed scope, or it can write outside the selected containers");
        primaryScope.Verify(s => s.SetManagedScope(It.Is<IReadOnlyList<ConnectedSystemContainer>>(scope => scope.OrderBy(c => c.ExternalId).SequenceEqual(expectedScope.OrderBy(c => c.ExternalId)))), Times.Once);
    }

    /// <summary>
    /// A Connected System with no container selections states no scope at all: the connector is never asked,
    /// so an unset scope keeps permitting everything, exactly as it did before managed scope existed.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_NoContainerSelections_DoesNotStateManagedScopeAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());
        targetSystem.Partitions = null;

        var cso = CreateCso(targetSystem, targetUserType);
        ConnectedSystemObjectsData.Add(cso);
        var pe = CreatePendingExport(targetSystem, cso, displayNameAttr, "Value");
        PendingExportsData.Add(pe);
        SyncRepo.SeedPendingExport(pe);

        var connector = CreateMockConnector(ConnectedSystemExportResult.Succeeded());
        var scope = connector.As<IConnectorManagedScope>();

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            connector.Object,
            SyncRunMode.PreviewAndSync,
            new ExportExecutionOptions(),
            CancellationToken.None);

        // Assert
        Assert.That(result.SuccessCount, Is.EqualTo(1));
        scope.Verify(s => s.SetManagedScope(It.IsAny<IReadOnlyList<ConnectedSystemContainer>>()), Times.Never);
    }

    /// <summary>
    /// Tests that the ExportExecutionOptions.MaxParallelism defaults to 1 (sequential).
    /// </summary>
    /// <summary>
    /// The deferred pass sends Creates too, once their references resolve, and decides for each of its batches whether
    /// an Initial Password follows exactly as the first pass does (#2039): a Create sent without the flag would be
    /// created enabled on Active Directory and refused there.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_DeferredCreateFromARuleThatAsksForAPassword_IsHandedToTheConnectorFlaggedAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var referencedMvoId = SeedResolvableReferenceTarget(targetSystem, targetUserType);
        SyncRepo.SeedSyncRule(ProvisioningRuleAskingForAPassword(targetSystem));

        var create = SeedResolvableDeferredExport(targetSystem, targetUserType, PendingExportChangeType.Create, DateTime.UtcNow.AddMinutes(-1), referencedMvoId);
        create.ProvisioningSyncRuleId = InitialPasswordRuleId;

        var handedToConnector = new System.Collections.Concurrent.ConcurrentBag<(Guid Id, bool InitialPasswordFollows)>();
        var connector = CreateCapturingConnector(handedToConnector);

        await Jim.ExportExecution.ExecuteExportsAsync(targetSystem, connector.Object, SyncRunMode.PreviewAndSync,
            new ExportExecutionOptions { BatchSize = 10, MaxParallelism = 1 }, CancellationToken.None);

        Assert.That(handedToConnector.Where(h => h.Id == create.Id).Select(h => h.InitialPasswordFollows), Is.EqualTo(new[] { true }));
    }

    /// <summary>
    /// Parallel deferred batches re-load their Pending Exports on a repository of their own, so each batch must make
    /// the decision against that repository; one deciding only on the primary would hand a fresh, unflagged copy to
    /// every connector but the first (#2039).
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelDeferredBatches_CreateFromARuleThatAsksForAPasswordIsFlaggedOnEveryConnectorAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var referencedMvoId = SeedResolvableReferenceTarget(targetSystem, targetUserType);
        var rule = ProvisioningRuleAskingForAPassword(targetSystem);
        SyncRepo.SeedSyncRule(rule);

        var baseTime = DateTime.UtcNow.AddMinutes(-10);
        var creates = Enumerable.Range(0, 2)
            .Select(i => SeedResolvableDeferredExport(targetSystem, targetUserType, PendingExportChangeType.Create, baseTime.AddSeconds(i), referencedMvoId))
            .ToList();
        foreach (var create in creates)
            create.ProvisioningSyncRuleId = InitialPasswordRuleId;

        var handedToConnector = new System.Collections.Concurrent.ConcurrentBag<(Guid Id, bool InitialPasswordFollows)>();
        var connectorFactoryCalled = false;
        Func<IConnector> connectorFactory = () =>
        {
            connectorFactoryCalled = true;
            return CreateCapturingConnector(handedToConnector).Object;
        };
        Func<ISyncRepositoryScope> repositoryFactory = () =>
            new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData, syncRules: [rule]));

        await Jim.ExportExecution.ExecuteExportsAsync(targetSystem, CreateCapturingConnector(handedToConnector).Object, SyncRunMode.PreviewAndSync,
            new ExportExecutionOptions { BatchSize = 1, MaxParallelism = 2 }, CancellationToken.None,
            connectorFactory: connectorFactory, repositoryFactory: repositoryFactory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(connectorFactoryCalled, Is.True, "precondition: the second batch ran on a connector of its own");
            Assert.That(handedToConnector.Select(h => h.Id), Is.EquivalentTo(creates.Select(c => c.Id)));
            Assert.That(handedToConnector.Select(h => h.InitialPasswordFollows), Is.All.True);
        }
    }

    /// <summary>
    /// An Update to an account still owed a password is flagged on the instances each parallel batch re-loaded, through
    /// the batch's own repository (#2158): the owed passwords exist only there, so a decision made on the primary's
    /// repository, or on the primary's copies, would hand every Connector an unflagged Update that Active Directory then
    /// refuses.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelBatch_UpdateToAnAccountOwedAPassword_IsFlaggedOnTheBatchsOwnInstancesAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var referencedMvoId = SeedResolvableReferenceTarget(targetSystem, targetUserType);

        var baseTime = DateTime.UtcNow.AddMinutes(-10);
        var updates = Enumerable.Range(0, 2)
            .Select(i => SeedResolvableDeferredExport(targetSystem, targetUserType, PendingExportChangeType.Update, baseTime.AddSeconds(i), referencedMvoId))
            .ToList();
        foreach (var update in updates)
            update.ConnectedSystemObject!.MetaverseObjectId = Guid.NewGuid();

        var handedToConnector = new System.Collections.Concurrent.ConcurrentBag<(Guid Id, bool InitialPasswordFollows)>();
        var connectorFactoryCalled = false;
        Func<IConnector> connectorFactory = () =>
        {
            connectorFactoryCalled = true;
            return CreateCapturingConnector(handedToConnector, setsPasswords: true).Object;
        };
        Func<ISyncRepositoryScope> repositoryFactory = () =>
        {
            var batchRepository = TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData);
            batchRepository.QueuePasswordChangesAsync(updates.Select(update => OwedPassword(targetSystem.Id, update.ConnectedSystemObject!)).ToList())
                .GetAwaiter().GetResult();
            return new SyncRepositoryScope(batchRepository);
        };

        await Jim.ExportExecution.ExecuteExportsAsync(targetSystem, CreateCapturingConnector(handedToConnector, setsPasswords: true).Object, SyncRunMode.PreviewAndSync,
            new ExportExecutionOptions { BatchSize = 1, MaxParallelism = 2 }, CancellationToken.None,
            connectorFactory: connectorFactory, repositoryFactory: repositoryFactory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(connectorFactoryCalled, Is.True, "precondition: the second batch ran on a connector of its own");
            Assert.That(handedToConnector.Select(h => h.Id), Is.EquivalentTo(updates.Select(u => u.Id)));
            Assert.That(handedToConnector.Select(h => h.InitialPasswordFollows), Is.All.True);
            Assert.That(SyncRepo.GetMetaverseObjectIdsOwedPasswordCallCount, Is.Zero, "decided through each batch's own repository, never the primary's");
        }
    }

    private static PendingPasswordChange OwedPassword(int connectedSystemId, ConnectedSystemObject account) => new()
    {
        Id = Guid.NewGuid(),
        MetaverseObjectId = account.MetaverseObjectId!.Value,
        ConnectedSystemId = connectedSystemId,
        ConnectedSystemObjectId = account.Id,
        Origin = PendingPasswordChangeOrigin.Provisioned,
        Status = PendingPasswordChangeStatus.Parked,
        CreatedAt = DateTime.UtcNow,
        ExpiresAt = DateTime.UtcNow.AddDays(7),
        ActivityId = Guid.NewGuid()
    };

    [Test]
    public void ExportExecutionOptions_MaxParallelism_DefaultsTo1()
    {
        var options = new ExportExecutionOptions();
        Assert.That(options.MaxParallelism, Is.EqualTo(1), "MaxParallelism should default to 1 for safe sequential behaviour");
    }

    /// <summary>
    /// Tests that the ExportExecutionOptions.BatchSize defaults to 100.
    /// </summary>
    [Test]
    public void ExportExecutionOptions_BatchSize_DefaultsTo100()
    {
        var options = new ExportExecutionOptions();
        Assert.That(options.BatchSize, Is.EqualTo(100));
    }

    #region Batch interruption (#2083)

    /// <summary>
    /// #2083: a run cancelled while the Connector held a batch left every Pending Export in it Executing, which neither
    /// the export queue nor import reconciliation reads, until the Worker restarted. Nothing was recorded for the batch,
    /// so it must go back exactly as it was before it was sent, with no attempt counted.
    /// </summary>
    [Test]
    public void ExecuteExportsAsync_CancelledWhileTheConnectorHoldsABatch_PutsTheBatchBackAsItWas()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var exports = SeedExportsRetriedOnce(targetSystem, 3);
        var before = exports.Select(PendingExportRetryState.Of).ToList();

        using var cts = new CancellationTokenSource();
        var connector = CreateScriptedConnector((_, _) =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        Assert.ThrowsAsync<OperationCanceledException>(async () => await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, connector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 100 }, cts.Token));

        Assert.That(exports.Select(PendingExportRetryState.Of), Is.EqualTo(before));
    }

    /// <summary>
    /// #2083: a Connector that stops at a safe point on cancellation reports what it wrote and marks the rest not
    /// attempted. What it wrote is recorded (a Create's External ID, its execution item), and what it never started goes
    /// back as it was, uncounted and with no execution item, so the next run carries on without resending a write that
    /// already happened. The run then stops before the next batch.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ConnectorReportsTheRestNotAttemptedOnCancellation_RecordsWhatWasWrittenAndPutsTheRestBackAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var exports = SeedFreshExports(targetSystem, 5);
        var before = exports.ToDictionary(pe => pe.Id, PendingExportRetryState.Of);

        using var cts = new CancellationTokenSource();
        var calls = 0;
        var connector = CreateScriptedConnector((sent, _) =>
        {
            calls++;
            cts.Cancel();
            return sent.Select((_, i) => i == 0 ? ConnectedSystemExportResult.Succeeded() : ConnectedSystemExportResult.NotAttempted()).ToList();
        });
        var recorded = new List<ProcessedExportItem>();

        Assert.ThrowsAsync<OperationCanceledException>(async () => await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, connector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 3 }, cts.Token,
            batchCompletedCallback: (items, _) => { recorded.AddRange(items); return Task.CompletedTask; }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls, Is.EqualTo(1), "the run stops before sending another batch");
            Assert.That(exports[0].Status, Is.EqualTo(PendingExportStatus.Exported));
            Assert.That(exports.Skip(1).Select(PendingExportRetryState.Of), Is.EqualTo(exports.Skip(1).Select(pe => before[pe.Id])),
                "the changes never started, and the batch never sent, are as they were");
            Assert.That(recorded.Select(item => (item.PendingExportId, item.Succeeded)), Is.EqualTo(new[] { ((Guid?)exports[0].Id, true) }),
                "one execution item, for the change that was written");
        }
    }

    /// <summary>
    /// #2083: the deferred pass had no handling at all. A run cancelled part-way through it left the interrupted batch
    /// Executing, and the execution items of the deferred batches already written, which are only handed on once the pass
    /// ends, were never recorded.
    /// </summary>
    [Test]
    public void ExecuteExportsAsync_CancelledDuringTheDeferredPass_RecordsTheBatchesWrittenAndPutsTheInterruptedOneBack()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var exports = SeedResolvableDeferredExports(targetSystem, targetUserType, 4);

        using var cts = new CancellationTokenSource();
        var connector = CreateScriptedConnector((sent, call) =>
        {
            if (call == 1)
                return sent.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        var recorded = new List<ProcessedExportItem>();

        Assert.ThrowsAsync<OperationCanceledException>(async () => await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, connector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 2, MaxParallelism = 1 }, cts.Token,
            batchCompletedCallback: (items, _) => { recorded.AddRange(items); return Task.CompletedTask; }));

        var written = exports.Where(pe => pe.Status == PendingExportStatus.Exported).ToList();
        var interrupted = exports.Except(written).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(written, Has.Count.EqualTo(2));
            Assert.That(recorded.Select(item => item.PendingExportId), Is.EquivalentTo(written.Select(pe => (Guid?)pe.Id)),
                "the first deferred batch's execution items are recorded");
            Assert.That(interrupted, Has.All.Matches<PendingExport>(pe => pe.Status == PendingExportStatus.Pending && pe.ErrorCount == 0),
                "the interrupted batch goes back to Pending, uncounted");
        }
    }

    /// <summary>
    /// #2083: a deferred batch whose Connector threw escaped the deferred pass with its Pending Exports still Executing.
    /// It is a failed attempt like any other batch failure: counted, scheduled for a retry, and reported per change.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_DeferredBatchConnectorThrows_FailsTheBatchAndLeavesNothingExecutingAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var exports = SeedResolvableDeferredExports(targetSystem, targetUserType, 4);

        var connector = CreateScriptedConnector((sent, call) => call == 1
            ? sent.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList()
            : throw new InvalidOperationException("The directory went away"));
        var recorded = new List<ProcessedExportItem>();

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, connector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 2, MaxParallelism = 1 }, CancellationToken.None,
            batchCompletedCallback: (items, _) => { recorded.AddRange(items); return Task.CompletedTask; });

        var failed = exports.Where(pe => pe.Status != PendingExportStatus.Exported).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failed, Has.Count.EqualTo(2));
            Assert.That(failed, Has.All.Matches<PendingExport>(pe =>
                pe.Status == PendingExportStatus.Pending && pe.ErrorCount == 1 && pe.LastErrorMessage!.Contains("The directory went away")));
            Assert.That(result.FailedCount, Is.EqualTo(2));
            Assert.That(recorded.Where(item => !item.Succeeded).Select(item => (item.PendingExportId, item.ConnectedSystemObject)),
                Is.EquivalentTo(failed.Select(pe => ((Guid?)pe.Id, pe.ConnectedSystemObject))),
                "each failure names its Pending Export and its Connected System Object");
        }
    }

    /// <summary>
    /// #2083: a parallel batch that threw was counted as failed, with execution items naming no object, but its Pending
    /// Exports were never written: they stayed Executing until the Worker restarted.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelDeferredBatchThrows_RecordsAFailedAttemptOnEachOfItsPendingExportsAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var exports = SeedResolvableDeferredExports(targetSystem, targetUserType, 4);

        // Only the second worker's Connector throws, so the second worker has to take a batch (see SecondWorkerRendezvous).
        var rendezvous = new SecondWorkerRendezvous();
        var primaryConnector = CreateAsyncScriptedConnector(async sent =>
        {
            await rendezvous.ArriveAndWaitAsync();
            return sent.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
        });
        Func<IConnector> connectorFactory = () => CreateScriptedConnector((_, _) =>
        {
            rendezvous.Arrive();
            throw new InvalidOperationException("The directory went away");
        }).Object;
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, primaryConnector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 2, MaxParallelism = 2 },
            CancellationToken.None, connectorFactory: connectorFactory, repositoryFactory: repositoryFactory);

        var failed = exports.Where(pe => pe.Status != PendingExportStatus.Exported).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failed, Has.Count.EqualTo(2));
            Assert.That(failed, Has.All.Matches<PendingExport>(pe =>
                pe.Status == PendingExportStatus.Pending && pe.ErrorCount == 1 && pe.LastErrorMessage!.Contains("The directory went away")));
            Assert.That(result.FailedCount, Is.EqualTo(2));
            Assert.That(result.ProcessedExportItems.Where(item => !item.Succeeded).Select(item => item.PendingExportId),
                Is.EquivalentTo(failed.Select(pe => (Guid?)pe.Id)));
        }
    }

    /// <summary>
    /// #2852: the deferred pass hands each batch's execution items on as the batch completes, sequentially and in
    /// parallel alike, as the first pass does. Held until the pass ended, every item of a 500,000-object initial load's
    /// deferred pass (3.7 million change objects) stayed in memory, and was written in one go at the run's last moment.
    /// </summary>
    [TestCase(1)]
    [TestCase(2)]
    public async Task ExecuteExportsAsync_DeferredBatches_HandEachBatchsItemsOnAsTheBatchCompletesAsync(int maxParallelism)
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var exports = SeedResolvableDeferredExports(targetSystem, targetUserType, 6);

        var handedOn = new System.Collections.Concurrent.ConcurrentQueue<List<ProcessedExportItem>>();
        var handedOnBeforeEachSend = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var sends = 0;
        List<ConnectedSystemExportResult> Succeed(IList<PendingExport> sent, int _)
        {
            Interlocked.Increment(ref sends);
            handedOnBeforeEachSend.Enqueue(handedOn.Sum(items => items.Count));
            return sent.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
        }

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, CreateScriptedConnector(Succeed).Object, SyncRunMode.PreviewAndSync,
            new ExportExecutionOptions { BatchSize = 2, MaxParallelism = maxParallelism }, CancellationToken.None,
            connectorFactory: () => CreateScriptedConnector(Succeed).Object,
            repositoryFactory: () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData)),
            batchCompletedCallback: (items, _) => { handedOn.Enqueue(items); return Task.CompletedTask; });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(6));
            Assert.That(sends, Is.EqualTo(3), "six deferred exports in batches of two");
            Assert.That(handedOn, Has.Count.EqualTo(3), "one hand-over per deferred batch, and nothing left over for the end of the run");
            Assert.That(handedOn, Has.All.Count.EqualTo(2), "each hand-over carries one batch's items");
            Assert.That(handedOn.SelectMany(items => items).Select(item => item.PendingExportId),
                Is.EquivalentTo(exports.Select(pe => (Guid?)pe.Id)), "every export's item is handed on exactly once");
            Assert.That(handedOnBeforeEachSend.Max(), Is.GreaterThanOrEqualTo(2),
                "the last batch is sent only once an earlier batch's items have been handed on");
            Assert.That(result.ProcessedExportItems, Is.Empty);
        }
    }

    /// <summary>
    /// #2852: a parallel deferred batch that fails after earlier ones were written leaves their items handed on, and
    /// hands on its own failure once: no item is lost, and none is handed on twice.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelDeferredBatchFailsAfterOthersWereWritten_HandsEachItemOnOnceAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var exports = SeedResolvableDeferredExports(targetSystem, targetUserType, 6);

        var sends = 0;
        List<ConnectedSystemExportResult> SucceedThenFail(IList<PendingExport> sent, int _) =>
            Interlocked.Increment(ref sends) == 3
                ? throw new InvalidOperationException("The directory went away")
                : sent.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
        var handedOn = new System.Collections.Concurrent.ConcurrentQueue<ProcessedExportItem>();

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, CreateScriptedConnector(SucceedThenFail).Object, SyncRunMode.PreviewAndSync,
            new ExportExecutionOptions { BatchSize = 2, MaxParallelism = 2 }, CancellationToken.None,
            connectorFactory: () => CreateScriptedConnector(SucceedThenFail).Object,
            repositoryFactory: () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData)),
            batchCompletedCallback: (items, _) => { foreach (var item in items) handedOn.Enqueue(item); return Task.CompletedTask; });

        var failed = exports.Where(pe => pe.Status != PendingExportStatus.Exported).Select(pe => (Guid?)pe.Id).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(4));
            Assert.That(result.FailedCount, Is.EqualTo(2));
            Assert.That(failed, Has.Count.EqualTo(2));
            Assert.That(handedOn.Select(item => item.PendingExportId), Is.EquivalentTo(exports.Select(pe => (Guid?)pe.Id)),
                "every export's item is handed on exactly once");
            Assert.That(handedOn.Where(item => !item.Succeeded).Select(item => item.PendingExportId), Is.EquivalentTo(failed));
            Assert.That(result.ProcessedExportItems, Is.Empty);
        }
    }

    /// <summary>
    /// #2851: a batch's results are written through the export-result writer, handed exactly the changes export sent
    /// (writable now and Pending or Exported Not Confirmed, an empty-string reference marker counting as resolved), all
    /// marked at one time, and exactly the changes whose value or holds changed since the batch was sent: an Initial
    /// Password hold this write clears, and a value the Connector substituted as it wrote. A failed export's changes are
    /// in neither.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_WrittenBatch_HandsTheWriterExactlyTheChangesSentAndThoseRevisedAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayName = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());
        var manager = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        // One attribute per change sent, so the batch is not refused for carrying two changes to a single-valued attribute.
        ConnectedSystemObjectTypeAttribute Attribute(MockTargetSystemAttributeNames name) => targetUserType.Attributes.Single(a => a.Name == name.ToString());
        PendingExportAttributeValueChange Change(ConnectedSystemObjectTypeAttribute attribute, string? value,
            PendingExportAttributeChangeStatus status = PendingExportAttributeChangeStatus.Pending) => new()
        {
            Id = Guid.NewGuid(), ChangeType = PendingExportAttributeChangeType.Update, AttributeId = attribute.Id, Attribute = attribute,
            StringValue = value, Status = status
        };

        var written = SeedFreshExports(targetSystem, 2);
        var (export, failing) = (written[0], written[1]);
        var pending = export.AttributeValueChanges.Single();
        var notConfirmed = Change(Attribute(MockTargetSystemAttributeNames.Mail), "ada@panoply.local", PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        var awaitingConfirmation = Change(displayName, "Countess", PendingExportAttributeChangeStatus.ExportedPendingConfirmation);
        var unresolved = Change(manager, null);
        unresolved.UnresolvedReferenceValue = Guid.NewGuid().ToString();
        var emptyMarker = Change(manager, "CN=Charles Babbage");
        emptyMarker.UnresolvedReferenceValue = "";
        var holdCleared = Change(Attribute(MockTargetSystemAttributeNames.JobTitle), "Analyst");
        holdCleared.AwaitsInitialPassword = true;
        var substituted = Change(Attribute(MockTargetSystemAttributeNames.EmployeeId), null);
        export.AttributeValueChanges.AddRange([notConfirmed, awaitingConfirmation, unresolved, emptyMarker, holdCleared, substituted]);

        var writes = new List<PendingExportResultWrite>();
        SyncRepo.OnPendingExportResultsWritten = writes.Add;
        var connector = CreateScriptedConnector((sent, _) =>
        {
            // As the LDAP Connector records the default it writes for a protected attribute it cannot clear.
            substituted.StringValue = "9223372036854775807";
            return sent.Select(pe => pe.Id == failing.Id ? ConnectedSystemExportResult.Failed("Refused") : ConnectedSystemExportResult.Succeeded()).ToList();
        });

        var result = await Jim.ExportExecution.ExecuteExportsAsync(targetSystem, connector.Object, SyncRunMode.PreviewAndSync,
            new ExportExecutionOptions { BatchSize = 100, MaxParallelism = 1 }, CancellationToken.None);

        Assert.That((result.SuccessCount, result.FailedCount, result.PartiallyExportedCount), Is.EqualTo((1, 1, 1)));
        Assert.That(writes, Has.Count.EqualTo(1), "the batch's results are written once");
        var write = writes.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(write.PendingExports.Select(pe => pe.Id), Is.EquivalentTo(new[] { export.Id, failing.Id }));
            Assert.That(write.SentChanges.Select(c => c.Id), Is.EquivalentTo(new[] { pending.Id, notConfirmed.Id, emptyMarker.Id, holdCleared.Id, substituted.Id }));
            Assert.That(write.SentChanges, Has.All.Matches<PendingExportAttributeValueChange>(c =>
                c.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation && c.LastExportedAt == write.SentAt));
            Assert.That(write.RevisedChanges.Select(c => c.Id), Is.EquivalentTo(new[] { holdCleared.Id, substituted.Id }));
            Assert.That(holdCleared.AwaitsInitialPassword, Is.False);
            Assert.That(failing.AttributeValueChanges.Single().Status, Is.EqualTo(PendingExportAttributeChangeStatus.Pending));
        }
    }

    /// <summary>
    /// #2197: a parallel batch whose Connector created a container and then failed still hands the container on to be
    /// selected. Captured only from a batch that succeeded, the container of a failed one was lost when its Connector
    /// was closed and disposed, and the accounts created in it stayed unconfirmed.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelDeferredBatchCreatesAContainerThenThrows_StillReportsTheContainerAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        SeedResolvableDeferredExports(targetSystem, targetUserType, 4);

        var primaryConnector = CreateMockConnector(ConnectedSystemExportResult.Succeeded());
        Func<IConnector> connectorFactory = () =>
        {
            var created = new List<string>();
            var connector = CreateScriptedConnector((_, _) =>
            {
                created.Add("OU=New,DC=panoply,DC=local");
                throw new InvalidOperationException("The directory went away");
            });
            connector.As<IConnectorContainerCreation>().Setup(c => c.CreatedContainerExternalIds).Returns(() => created.ToList());
            return connector.Object;
        };
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));
        var reported = new List<string>();

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, primaryConnector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 2, MaxParallelism = 2 },
            CancellationToken.None, connectorFactory: connectorFactory, repositoryFactory: repositoryFactory,
            containersCreated: reported.AddRange);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.FailedCount, Is.EqualTo(2), "the batch failed");
            Assert.That(result.CreatedContainerExternalIds, Is.EqualTo(new[] { "OU=New,DC=panoply,DC=local" }));
            Assert.That(reported, Is.EqualTo(new[] { "OU=New,DC=panoply,DC=local" }));
        }
    }

    /// <summary>
    /// #2083: a parallel batch cancelled while its Connector held it was left Executing.
    /// </summary>
    [Test]
    public void ExecuteExportsAsync_ParallelDeferredBatchCancelled_LeavesNothingExecuting()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var exports = SeedResolvableDeferredExports(targetSystem, targetUserType, 4);

        using var cts = new CancellationTokenSource();
        var primaryConnector = CreateMockConnector(ConnectedSystemExportResult.Succeeded());
        Func<IConnector> connectorFactory = () => CreateScriptedConnector((_, _) =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }).Object;
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var before = exports.ToDictionary(pe => pe.Id, PendingExportRetryState.Of);

        Assert.CatchAsync<OperationCanceledException>(async () => await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, primaryConnector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 2, MaxParallelism = 2 },
            cts.Token, connectorFactory: connectorFactory, repositoryFactory: repositoryFactory));

        var notWritten = exports.Where(pe => pe.Status != PendingExportStatus.Exported).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(notWritten, Is.Not.Empty, "the cancelled batch is among them");
            Assert.That(notWritten.Select(PendingExportRetryState.Of), Is.EqualTo(notWritten.Select(pe => before[pe.Id])),
                "every change not written is exactly as it was before the run");
        }
    }

    /// <summary>
    /// #2083: a Connector reporting a change not attempted while the run carries on is not exporting it. Putting it back
    /// silently would repeat that every run with nothing to show for it; it is a failed attempt with an execution item.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ConnectorReportsNotAttemptedWithoutTheRunBeingCancelled_CountsAFailedAttemptAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var exports = SeedFreshExports(targetSystem, 3);
        var connector = CreateScriptedConnector((sent, _) =>
            sent.Select((_, i) => i == 0 ? ConnectedSystemExportResult.Succeeded() : ConnectedSystemExportResult.NotAttempted()).ToList());

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, connector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 100 }, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exports[0].Status, Is.EqualTo(PendingExportStatus.Exported));
            Assert.That(exports.Skip(1), Has.All.Matches<PendingExport>(pe =>
                pe.Status == PendingExportStatus.Pending && pe.ErrorCount == 1 && pe.LastErrorMessage!.Contains("not attempted")));
            Assert.That(result.FailedCount, Is.EqualTo(2));
            Assert.That(result.ProcessedExportItems.Where(item => !item.Succeeded).Select(item => item.PendingExportId),
                Is.EquivalentTo(exports.Skip(1).Select(pe => (Guid?)pe.Id)));

            // JIM's own wording travels as a message, so the portal reads it in the viewer's language (#3094).
            var failed = result.ProcessedExportItems.Where(item => !item.Succeeded).ToList();
            Assert.That(failed.Select(item => item.ErrorMessageDetail?.ToEnglish()), Has.All.EqualTo(
                "The Connector reported this change as not attempted, although the export run was not cancelled."));
            Assert.That(failed.Select(item => item.ErrorMessage), Has.All.EqualTo(failed[0].ErrorMessageDetail!.ToEnglish()));
            Assert.That(MessageRenderer.Render(failed[0].ErrorMessageDetail!, CultureInfo.GetCultureInfo("fr"), CultureInfo.GetCultureInfo("fr")), Is.EqualTo(
                "Le connecteur a signalé cette modification comme non tentée, alors que l’exécution d’exportation n’a pas été annulée."));
            Assert.That(MessageRenderer.Render(failed[0].ErrorMessageDetail!, CultureInfo.GetCultureInfo("de"), CultureInfo.GetCultureInfo("de")), Is.EqualTo(
                "Der Connector hat diese Änderung als nicht versucht gemeldet, obwohl die Exportausführung nicht abgebrochen wurde."));

            // The Pending Export keeps the same message as its last error, beside the English.
            Assert.That(exports.Skip(1).Select(pe => pe.LastErrorMessageDetail?.ToEnglish()), Has.All.EqualTo(
                "The Connector reported this change as not attempted, although the export run was not cancelled."));
            Assert.That(exports.Skip(1).Select(pe => pe.LastErrorMessage), Has.All.EqualTo(
                "The Connector reported this change as not attempted, although the export run was not cancelled."));
        }
    }

    /// <summary>
    /// #3094: an error the Connector worded stays its own text, with no message, and a message an earlier failure stored
    /// is cleared rather than left to outlive its English.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ConnectorWordedFailureAfterAJimWordedOne_StoresTheTextAndClearsTheMessageAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var exports = SeedFreshExports(targetSystem, 1);
        exports[0].LastErrorMessageDetail = JIM.Application.Localisation.ActivityMessage.ExportFailedNoReason();
        var connector = CreateScriptedConnector((_, _) => [ConnectedSystemExportResult.Failed("The directory went away.")]);

        await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, connector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 100 }, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exports[0].LastErrorMessage, Is.EqualTo("The directory went away."));
            Assert.That(exports[0].LastErrorMessageDetailJson, Is.Null);
        }
    }

    /// <summary>
    /// #3094: a Connector that refuses a change and gives no reason leaves JIM to word the error, which is kept as a message.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ConnectorRefusesWithoutAReason_StoresJimsWordingAsAMessageAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var exports = SeedFreshExports(targetSystem, 1);
        var connector = CreateScriptedConnector((_, _) => [new ConnectedSystemExportResult { Success = false }]);

        await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, connector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 100 }, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exports[0].LastErrorMessage, Is.EqualTo("Export failed"));
            Assert.That(exports[0].LastErrorMessageDetail?.Key, Is.EqualTo("ExportFailedNoReason"));
        }
    }

    /// <summary>
    /// #2197: a batch's results are recorded before anything that processes them further can fail. Collision Remediation
    /// failing for one rejected change used to fail the whole batch before any result was recorded, so a change the
    /// Connector had written was counted as a failed attempt and sent again (a Create, a second time).
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_CollisionRemediationFailsForOneChange_RecordsTheOthersResultsFirstAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        targetSystem.ConnectorDefinition.SupportsUniquenessRejectionClassification = true;
        var exports = SeedFreshExports(targetSystem, 2);
        var written = new HashSet<Guid>();
        SyncRepo.OnPendingExportsUpdated = ids => written.UnionWith(ids);
        SyncRepo.FailSyncRuleLoadWith = new InvalidOperationException("The Synchronisation Rules could not be read.");
        var rejection = ConnectedSystemExportResult.Failed("That value is already in use.");
        rejection.ErrorType = ConnectedSystemExportErrorType.UniqueValueAlreadyInUse;
        var connector = CreateScriptedConnector((_, _) => [ConnectedSystemExportResult.Succeeded(), rejection]);

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, connector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 100 }, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(written, Does.Contain(exports[0].Id), "the written change's result is recorded");
            Assert.That(result.ProcessedExportItems.Where(item => item.Succeeded).Select(item => item.PendingExportId),
                Is.EqualTo(new[] { (Guid?)exports[0].Id }));
            Assert.That(result.ProcessedExportItems.Where(item => !item.Succeeded).Select(item => item.PendingExportId),
                Is.EqualTo(new[] { (Guid?)exports[1].Id }), "only the change whose remediation failed is reported failed");
        }
    }

    /// <summary>
    /// #2197: a Connector that returns fewer results than it was handed changes has not said what became of the rest, and
    /// a change JIM cannot account for is never read as a success: that would confirm a write nobody made. Each missing
    /// result is a failed attempt, with an execution item.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ConnectorReturnsTooFewResults_CountsEachMissingOneAsAFailedAttemptAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var exports = SeedFreshExports(targetSystem, 3);
        var connector = CreateScriptedConnector((_, _) => [ConnectedSystemExportResult.Succeeded()]);

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, connector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 100 }, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exports[0].Status, Is.EqualTo(PendingExportStatus.Exported));
            Assert.That(exports.Skip(1), Has.All.Matches<PendingExport>(pe =>
                pe.Status == PendingExportStatus.Pending && pe.ErrorCount == 1 && pe.LastErrorMessage!.Contains("no result")));
            Assert.That(result.SuccessCount, Is.EqualTo(1));
            Assert.That(result.FailedCount, Is.EqualTo(2));

            var failed = result.ProcessedExportItems.Where(item => !item.Succeeded).ToList();
            Assert.That(failed.Select(item => item.ErrorMessageDetail?.ToEnglish()), Has.All.EqualTo(
                "The Connector returned no result for this change, so JIM cannot tell whether it was written; it will be sent again."));
            Assert.That(MessageRenderer.Render(failed[0].ErrorMessageDetail!, CultureInfo.GetCultureInfo("fr"), CultureInfo.GetCultureInfo("fr")), Is.EqualTo(
                "Le connecteur n’a renvoyé aucun résultat pour cette modification ; JIM ne peut donc pas savoir si elle a été écrite et elle sera renvoyée."));
            Assert.That(exports.Skip(1).Select(pe => pe.LastErrorMessageDetail?.ToEnglish()), Has.All.EqualTo(
                "The Connector returned no result for this change, so JIM cannot tell whether it was written; it will be sent again."));
        }
    }

    /// <summary>
    /// #2197: when the run has been cancelled, a change the Connector returned no result for is taken to be one it never
    /// started: it goes back as it was, uncounted, as a change the Connector reports not attempted does (#2083).
    /// </summary>
    [Test]
    public void ExecuteExportsAsync_ConnectorReturnsTooFewResultsOnCancellation_PutsTheMissingOnesBackAsItWas()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var exports = SeedFreshExports(targetSystem, 3);
        var before = exports.ToDictionary(pe => pe.Id, PendingExportRetryState.Of);

        using var cts = new CancellationTokenSource();
        var connector = CreateScriptedConnector((_, _) =>
        {
            cts.Cancel();
            return [ConnectedSystemExportResult.Succeeded()];
        });

        Assert.ThrowsAsync<OperationCanceledException>(async () => await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, connector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 100 }, cts.Token));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exports[0].Status, Is.EqualTo(PendingExportStatus.Exported));
            Assert.That(exports.Skip(1).Select(PendingExportRetryState.Of), Is.EqualTo(exports.Skip(1).Select(pe => before[pe.Id])));
        }
    }

    /// <summary>
    /// #2083: a parallel batch whose Connector fails, and then fails again as its connection is closed, is one failed
    /// batch: its failure is recorded once, and the close failure is reported beside it rather than as the batch failing
    /// a second time with execution items naming no object.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelBatchFailsAndItsConnectionFailsToClose_RecordsTheFailureOnceAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var exports = SeedResolvableDeferredExports(targetSystem, targetUserType, 4);

        var primaryConnector = CreateMockConnector(ConnectedSystemExportResult.Succeeded());
        Func<IConnector> connectorFactory = () => CreateScriptedConnector(
            (_, _) => throw new InvalidOperationException("The directory went away"),
            closeFailure: new InvalidOperationException("The connection was already broken")).Object;
        Func<ISyncRepositoryScope> repositoryFactory = () => new SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, primaryConnector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 2, MaxParallelism = 2 },
            CancellationToken.None, connectorFactory: connectorFactory, repositoryFactory: repositoryFactory);

        var failed = exports.Where(pe => pe.Status != PendingExportStatus.Exported).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failed, Has.Count.EqualTo(2));
            Assert.That(result.FailedCount, Is.EqualTo(2), "the batch's failure is counted once");
            Assert.That(result.ProcessedExportItems.Count(item => !item.Succeeded && item.PendingExportId == null), Is.EqualTo(1),
                "the close failure is reported once, beside the batch's own items");
        }
    }

    /// <summary>
    /// #2083: an <see cref="OperationCanceledException"/> nobody asked for, such as an HTTP client's timeout, was taken
    /// for the run being cancelled: the batch was left Executing and the run ended as "Export cancelled". It is a failed
    /// attempt at the batch.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ConnectorTimesOutWithoutTheRunBeingCancelled_FailsTheBatchRatherThanCancellingTheRunAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var exports = SeedFreshExports(targetSystem, 3);
        var connector = CreateScriptedConnector((_, _) =>
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."));

        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem, connector.Object, SyncRunMode.PreviewAndSync, new ExportExecutionOptions { BatchSize = 100 }, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exports, Has.All.Matches<PendingExport>(pe =>
                pe.Status == PendingExportStatus.Pending && pe.ErrorCount == 1 && pe.LastErrorMessage!.Contains("HttpClient.Timeout")));
            Assert.That(result.FailedCount, Is.EqualTo(3));
            Assert.That(result.ProcessedExportItems.Select(item => item.PendingExportId), Is.EquivalentTo(exports.Select(pe => (Guid?)pe.Id)));
        }
    }

    #endregion

    #region Helper Methods

    /// <summary>
    /// A per-batch repository whose context cannot load the batch, as when it cannot reach the database.
    /// </summary>
    private sealed class UnloadableSyncRepository(SecondWorkerRendezvous rendezvous) : SyncRepository
    {
        public const string Failure = "The batch's context could not reach the database";

        public override async Task<List<PendingExport>> GetPendingExportsByIdsAsync(IReadOnlyCollection<Guid> pendingExportIds)
        {
            await rendezvous.ArriveAndWaitAsync();
            throw new InvalidOperationException(Failure);
        }
    }

    /// <summary>
    /// Holds the first worker to arrive (bounded) until a second worker's call is in flight, for tests whose outcome
    /// needs both workers to take a batch. Each worker is handed its first batch by a loop on the caller's thread (#2605),
    /// so a second worker starts only if that loop takes a batch before worker 0 finishes its own and comes back for the
    /// next. A Connector that answers at once lets worker 0 win that race whenever the caller's thread is descheduled
    /// (#3186, #3235). While worker 0 waits here it cannot take a batch, so the loop always hands the second worker one.
    /// The wait is bounded, so a test whose second worker never starts fails on its assertions instead of hanging.
    /// </summary>
    private sealed class SecondWorkerRendezvous
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
        private readonly TaskCompletionSource _secondArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        /// <summary>
        /// Records a call from a worker; the second call releases any worker waiting.
        /// </summary>
        public void Arrive()
        {
            if (Interlocked.Increment(ref _arrived) >= 2)
                _secondArrived.TrySetResult();
        }

        /// <summary>
        /// Records a call, then waits (bounded) until a second has been recorded.
        /// </summary>
        public async Task ArriveAndWaitAsync()
        {
            Arrive();
            await Task.WhenAny(_secondArrived.Task, Task.Delay(Bound));
        }
    }

    /// <summary>
    /// Seeds a Metaverse Object with a joined CSO carrying an external identifier, so a deferred export
    /// referencing it resolves on the second pass.
    /// </summary>
    private Guid SeedResolvableReferenceTarget(ConnectedSystem targetSystem, ConnectedSystemObjectType targetUserType)
    {
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());
        var referencedMvoId = Guid.NewGuid();
        SyncRepo.SeedMetaverseObject(new MetaverseObject { Id = referencedMvoId });
        var referencedCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObjectId = referencedMvoId,
            AttributeValues = new()
            {
                new() { Id = Guid.NewGuid(), Attribute = objectGuidAttr, AttributeId = objectGuidAttr.Id, GuidValue = Guid.NewGuid() }
            }
        };
        SyncRepo.SeedConnectedSystemObject(referencedCso);
        return referencedMvoId;
    }

    /// <summary>
    /// Seeds a Pending Export whose reference is unresolved on the first pass but resolvable against
    /// <paramref name="referencedMvoId"/>, so it is written by the deferred pass.
    /// </summary>
    private PendingExport SeedResolvableDeferredExport(
        ConnectedSystem targetSystem,
        ConnectedSystemObjectType targetUserType,
        PendingExportChangeType changeType,
        DateTime createdAt,
        Guid referencedMvoId)
    {
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());

        var cso = CreateCso(targetSystem, targetUserType);
        ConnectedSystemObjectsData.Add(cso);
        SyncRepo.SeedConnectedSystemObject(cso);

        var export = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = changeType,
            CreatedAt = createdAt,
            HasUnresolvedReferences = true,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Resolvable",
                    Status = PendingExportAttributeChangeStatus.Pending
                },
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = managerAttr.Id,
                    Attribute = managerAttr,
                    UnresolvedReferenceValue = referencedMvoId.ToString(),
                    Status = PendingExportAttributeChangeStatus.Pending
                }
            }
        };
        PendingExportsData.Add(export);
        SyncRepo.SeedPendingExport(export);
        return export;
    }

    private static ConnectedSystemObject CreateCso(ConnectedSystem system, ConnectedSystemObjectType type)
    {
        return new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = system.Id,
            Type = type,
            TypeId = type.Id,
            AttributeValues = new()
        };
    }

    private static PendingExport CreatePendingExport(
        ConnectedSystem system,
        ConnectedSystemObject cso,
        ConnectedSystemObjectTypeAttribute attr,
        string value)
    {
        return new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = system.Id,
            ConnectedSystem = system,
            ConnectedSystemObject = cso,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = attr.Id,
                    Attribute = attr,
                    StringValue = value,
                    Status = PendingExportAttributeChangeStatus.Pending
                }
            }
        };
    }

    private const int InitialPasswordRuleId = 92039;

    private static SyncRule ProvisioningRuleAskingForAPassword(ConnectedSystem targetSystem) => new()
    {
        Id = InitialPasswordRuleId,
        Name = "Provision Users with an Initial Password",
        Direction = SyncRuleDirection.Export,
        ConnectedSystemId = targetSystem.Id,
        ProvisionToConnectedSystem = true,
        InitialPassword = new SyncRuleInitialPassword { SyncRuleId = InitialPasswordRuleId, Enabled = true }
    };

    /// <summary>
    /// A connector that succeeds for everything and records, as it is handed each Pending Export, whether an Initial
    /// Password was said to follow it.
    /// </summary>
    private static Mock<IConnector> CreateCapturingConnector(System.Collections.Concurrent.ConcurrentBag<(Guid Id, bool InitialPasswordFollows)> handedToConnector,
        bool setsPasswords = false)
    {
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        if (setsPasswords)
            mockConnector.As<IConnectorPasswordManagement>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
            {
                foreach (var handed in exports.Select(export => (export.Id, export.InitialPasswordFollows)))
                    handedToConnector.Add(handed);
                return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
            });
        return mockConnector;
    }

    /// <summary>
    /// A Connector whose every export call is answered by <paramref name="script"/>, given what was sent and which call
    /// this is, counting from one. The script may throw.
    /// </summary>
    private static Mock<IConnector> CreateScriptedConnector(
        Func<IList<PendingExport>, int, List<ConnectedSystemExportResult>> script,
        Exception? closeFailure = null)
    {
        var call = 0;
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        if (closeFailure != null)
            mockExportConnector.Setup(c => c.CloseExportConnection()).Throws(closeFailure);
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .Returns((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                Task.FromResult(script(exports, Interlocked.Increment(ref call))));
        return mockConnector;
    }

    /// <summary>
    /// Seeds <paramref name="count"/> Update exports never yet attempted, queued a second apart so they are sent in order.
    /// </summary>
    private List<PendingExport> SeedFreshExports(ConnectedSystem targetSystem, int count)
    {
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());
        var queuedAt = DateTime.UtcNow.AddMinutes(-30);
        var exports = new List<PendingExport>();
        for (var i = 0; i < count; i++)
        {
            var cso = CreateCso(targetSystem, targetUserType);
            ConnectedSystemObjectsData.Add(cso);
            var pe = CreatePendingExport(targetSystem, cso, displayNameAttr, $"Value {i}");
            pe.CreatedAt = queuedAt.AddSeconds(i);
            PendingExportsData.Add(pe);
            SyncRepo.SeedPendingExport(pe);
            exports.Add(pe);
        }
        return exports;
    }

    /// <summary>
    /// Seeds <paramref name="count"/> Update exports that have failed once before, so putting one back has a previous
    /// attempt, the start of its run of failures and an error message to preserve.
    /// </summary>
    private List<PendingExport> SeedExportsRetriedOnce(ConnectedSystem targetSystem, int count)
    {
        var exports = SeedFreshExports(targetSystem, count);
        foreach (var pe in exports)
        {
            pe.ErrorCount = 1;
            pe.LastAttemptedAt = DateTime.UtcNow.AddMinutes(-10);
            pe.FailingSince = DateTime.UtcNow.AddMinutes(-10);
            pe.LastErrorMessage = "An earlier attempt failed";
        }
        return exports;
    }

    /// <summary>
    /// Seeds <paramref name="count"/> deferred Update exports that resolve on the deferred pass, a second apart.
    /// </summary>
    private List<PendingExport> SeedResolvableDeferredExports(ConnectedSystem targetSystem, ConnectedSystemObjectType targetUserType, int count)
    {
        var referencedMvoId = SeedResolvableReferenceTarget(targetSystem, targetUserType);
        var queuedAt = DateTime.UtcNow.AddMinutes(-30);
        return Enumerable.Range(0, count)
            .Select(i => SeedResolvableDeferredExport(targetSystem, targetUserType, PendingExportChangeType.Update, queuedAt.AddSeconds(i), referencedMvoId))
            .ToList();
    }

    /// <summary>
    /// A Connector whose every export call is answered by <paramref name="script"/>, which may wait or throw.
    /// </summary>
    private static Mock<IConnector> CreateAsyncScriptedConnector(Func<IList<PendingExport>, Task<List<ConnectedSystemExportResult>>> script)
    {
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .Returns((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) => script(exports));
        return mockConnector;
    }

    private static void InterlockedMax(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var seen = Interlocked.CompareExchange(ref target, value, current);
            if (seen == current)
                return;
            current = seen;
        }
    }

    private static Mock<IConnector> CreateMockConnector(ConnectedSystemExportResult defaultResult)
    {
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                exports.Select(_ => defaultResult).ToList());
        return mockConnector;
    }

    #endregion
}
