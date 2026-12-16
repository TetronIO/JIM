// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Collections.Concurrent;
using JIM.Application;
using JIM.Data.Repositories;
using JIM.Models.Core;
using JIM.Models.Interfaces;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.PostgresData;
using JIM.Worker.Tests.Models;
using MockQueryable.Moq;
using Moq;
using SyncRepository = JIM.InMemoryData.SyncRepository;

namespace JIM.Worker.Tests.OutboundSync;

/// <summary>
/// Issue #3221. One export run creates objects that refer to each other in a target system that generates its anchors
/// (the id Microsoft Entra ID gives a new user or group): a group whose members are groups the same run creates, a user
/// whose manager it creates. Such a reference resolves only once the referenced object has been written, so the export
/// holding it must be written after that one. Whether it was depended on where the two Pending Exports happened to be
/// queued: a group queued before the groups it nests was written without them, and needed a second export for those
/// members. The order of the queue must not matter. Only objects that refer to each other in a cycle cannot all be
/// written whole, and for those the run still writes what it can and leaves the rest to the next export (#1398).
/// </summary>
public class DeferredPassDependencyOrderTests
{
    private Mock<JimDbContext> MockJimDbContext { get; set; } = null!;
    private List<ConnectedSystem> ConnectedSystemsData { get; set; } = null!;
    private List<ConnectedSystemObject> ConnectedSystemObjectsData { get; set; } = null!;
    private List<ConnectedSystemObjectType> ConnectedSystemObjectTypesData { get; set; } = null!;
    private List<PendingExport> PendingExportsData { get; set; } = null!;
    private JimApplication Jim { get; set; } = null!;
    private SyncRepository SyncRepo { get; set; } = null!;
    private ConnectedSystem TargetSystem { get; set; } = null!;
    private ConnectedSystemObjectType TargetType { get; set; } = null!;
    private ConnectedSystemObjectTypeAttribute DisplayNameAttr { get; set; } = null!;
    private ConnectedSystemObjectTypeAttribute ManagerAttr { get; set; } = null!;
    private ConnectedSystemObjectTypeAttribute ObjectGuidAttr { get; set; } = null!;
    private ConnectedSystemObjectTypeAttribute MemberAttr { get; set; } = null!;
    private DateTime QueueStart { get; set; }

    /// <summary>Per Connected System Object, the anchor the target system generated when it was created.</summary>
    private ConcurrentDictionary<Guid, string> GeneratedAnchors { get; set; } = null!;

    /// <summary>Per Pending Export, each write the Connector was handed for it: the change type, and the changes' values.</summary>
    private ConcurrentDictionary<Guid, ConcurrentQueue<(PendingExportChangeType ChangeType, List<(int AttributeId, string? Value)> Changes)>> Sent { get; set; } = null!;

    [TearDown]
    public void TearDown() => Jim?.Dispose();

    [SetUp]
    public void Setup()
    {
        TestUtilities.SetEnvironmentVariables();

        ConnectedSystemsData = TestUtilities.GetConnectedSystemData();
        ConnectedSystemObjectTypesData = TestUtilities.GetConnectedSystemObjectTypeData();
        ConnectedSystemObjectsData = TestUtilities.GetConnectedSystemObjectData();
        PendingExportsData = [];

        MockJimDbContext = new Mock<JimDbContext>();
        TestUtilities.SetUpEmptyConnectedSystemGraphMocks(MockJimDbContext);
        MockJimDbContext.Setup(m => m.ConnectedSystems).Returns(ConnectedSystemsData.BuildMockDbSet().Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemObjectTypes).Returns(ConnectedSystemObjectTypesData.BuildMockDbSet().Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemObjects).Returns(ConnectedSystemObjectsData.BuildMockDbSet().Object);
        MockJimDbContext.Setup(m => m.PendingExports).Returns(PendingExportsData.BuildMockDbSet().Object);

        SyncRepo = TestUtilities.CreateSyncRepository();
        Jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: SyncRepo);

        TargetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        TargetType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        DisplayNameAttr = TargetType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());
        ManagerAttr = TargetType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        ObjectGuidAttr = TargetType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());
        MemberAttr = new ConnectedSystemObjectTypeAttribute { Id = 900, Name = "member", Type = AttributeDataType.Reference, AttributePlurality = AttributePlurality.MultiValued };

        QueueStart = DateTime.UtcNow.AddMinutes(-10);
        GeneratedAnchors = new ConcurrentDictionary<Guid, string>();
        Sent = new ConcurrentDictionary<Guid, ConcurrentQueue<(PendingExportChangeType, List<(int, string?)>)>>();
    }

    #region helpers

    /// <summary>
    /// An object the run is to create: its Metaverse Object, and its Connected System Object in the target, provisioned
    /// but holding no anchor, since the target system generates one when it creates the object.
    /// </summary>
    private (MetaverseObject Mvo, ConnectedSystemObject Cso) SeedUnwrittenObject(string name)
    {
        var mvo = new MetaverseObject { Id = Guid.NewGuid(), CachedDisplayName = name };
        SyncRepo.SeedMetaverseObject(mvo);
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = TargetSystem.Id,
            ConnectedSystem = TargetSystem,
            Type = TargetType,
            TypeId = TargetType.Id,
            MetaverseObjectId = mvo.Id,
            ExternalIdAttributeId = ObjectGuidAttr.Id,
            Status = ConnectedSystemObjectStatus.Normal,
            AttributeValues = []
        };
        ConnectedSystemObjectsData.Add(cso);
        SyncRepo.SeedConnectedSystemObject(cso);
        return (mvo, cso);
    }

    private PendingExportAttributeValueChange Name(string value) => new()
    {
        Id = Guid.NewGuid(),
        AttributeId = DisplayNameAttr.Id,
        Attribute = DisplayNameAttr,
        ChangeType = PendingExportAttributeChangeType.Update,
        StringValue = value,
        Status = PendingExportAttributeChangeStatus.Pending
    };

    private PendingExportAttributeValueChange Member((MetaverseObject Mvo, ConnectedSystemObject Cso) member) => Reference(MemberAttr, member, PendingExportAttributeChangeType.Add);

    private PendingExportAttributeValueChange Manager((MetaverseObject Mvo, ConnectedSystemObject Cso) manager) => Reference(ManagerAttr, manager, PendingExportAttributeChangeType.Update);

    private static PendingExportAttributeValueChange Reference(ConnectedSystemObjectTypeAttribute attribute, (MetaverseObject Mvo, ConnectedSystemObject Cso) referenced,
        PendingExportAttributeChangeType changeType) => new()
    {
        Id = Guid.NewGuid(),
        AttributeId = attribute.Id,
        Attribute = attribute,
        ChangeType = changeType,
        UnresolvedReferenceValue = referenced.Mvo.Id.ToString(),
        Status = PendingExportAttributeChangeStatus.Pending
    };

    /// <summary>
    /// Queues the object's Create at <paramref name="placeInQueue"/>: the deferred pass collects its exports in
    /// (CreatedAt, Id) order, so a lower place is an export queued earlier.
    /// </summary>
    private PendingExport QueueCreate((MetaverseObject Mvo, ConnectedSystemObject Cso) created, int placeInQueue, params PendingExportAttributeValueChange[] changes)
    {
        var export = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemObjectId = created.Cso.Id,
            ConnectedSystemObject = created.Cso,
            ConnectedSystemId = TargetSystem.Id,
            ConnectedSystem = TargetSystem,
            SourceMetaverseObjectId = created.Mvo.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Create,
            CreatedAt = QueueStart.AddMilliseconds(placeInQueue),
            HasUnresolvedReferences = changes.Any(c => c.UnresolvedReferenceValue != null),
            AttributeValueChanges = new(changes)
        };
        foreach (var change in export.AttributeValueChanges)
            change.PendingExportId = export.Id;
        PendingExportsData.Add(export);
        SyncRepo.SeedPendingExport(export);
        return export;
    }

    /// <summary>
    /// A Connector for a target system that generates its anchors: it answers each Create with a new id, and records
    /// every write it was handed.
    /// </summary>
    private IConnector GeneratingConnector()
    {
        var connector = new Mock<IConnector>();
        connector.Setup(c => c.Name).Returns("Generating Test Connector");
        connector.As<IConnectorExportUsingCalls>()
            .Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) => exports.Select(export =>
            {
                Sent.GetOrAdd(export.Id, _ => new ConcurrentQueue<(PendingExportChangeType, List<(int, string?)>)>())
                    .Enqueue((export.ChangeType, export.AttributeValueChanges.Select(change => (change.AttributeId, change.StringValue)).ToList()));
                return export.ChangeType == PendingExportChangeType.Create
                    ? ConnectedSystemExportResult.Succeeded(GeneratedAnchors.GetOrAdd(export.ConnectedSystemObjectId!.Value, _ => Guid.NewGuid().ToString()))
                    : ConnectedSystemExportResult.Succeeded();
            }).ToList());
        return connector.Object;
    }

    /// <summary>
    /// One export run. With <paramref name="maxParallelism"/> above one the deferred pass hands its batches to several
    /// workers, each with a Connector and a repository of its own, as the worker gives it; otherwise it writes them one
    /// after another.
    /// </summary>
    private Task<ExportExecutionResult> RunExportAsync(int maxParallelism, int batchSize, int chunkSize)
    {
        var options = new ExportExecutionOptions { BatchSize = batchSize, MaxParallelism = maxParallelism, DeferredChunkSize = chunkSize };
        return Jim.ExportExecution.ExecuteExportsAsync(TargetSystem, GeneratingConnector(), SyncRunMode.PreviewAndSync,
            options, CancellationToken.None, progressCallback: null,
            connectorFactory: GeneratingConnector,
            repositoryFactory: () => new SyncRepositoryScope(SyncRepo));
    }

    /// <summary>The values of <paramref name="attribute"/> the Connector was handed for the export, over all its writes.</summary>
    private List<string?> ValuesSent(PendingExport export, ConnectedSystemObjectTypeAttribute attribute) =>
        Sent.TryGetValue(export.Id, out var writes)
            ? writes.SelectMany(write => write.Changes).Where(change => change.AttributeId == attribute.Id).Select(change => change.Value).ToList()
            : [];

    private string AnchorOf((MetaverseObject Mvo, ConnectedSystemObject Cso) written) =>
        GeneratedAnchors.TryGetValue(written.Cso.Id, out var anchor) ? anchor : $"no anchor was generated for {written.Mvo.CachedDisplayName}";

    #endregion

    /// <summary>
    /// The shape Scenario 036 provisions: users with a manager, groups of users, and one group whose members are two of
    /// those groups, all created by one export run in a target that generates its anchors. Wherever the outer group's
    /// export was queued among the others, the one run writes it with its two member groups, and nothing is left for a
    /// second.
    /// </summary>
    [TestCase(1, 100, 1_000, 0, TestName = "ExecuteExportsAsync_GroupNestingGroupsOfTheSameRun_Sequential_OuterGroupQueuedFirst")]
    [TestCase(1, 100, 1_000, 8, TestName = "ExecuteExportsAsync_GroupNestingGroupsOfTheSameRun_Sequential_OuterGroupQueuedBetweenItsMembers")]
    [TestCase(1, 100, 1_000, 99, TestName = "ExecuteExportsAsync_GroupNestingGroupsOfTheSameRun_Sequential_OuterGroupQueuedLast")]
    [TestCase(1, 2, 2, 0, TestName = "ExecuteExportsAsync_GroupNestingGroupsOfTheSameRun_SequentialInSmallChunks_OuterGroupQueuedFirst")]
    [TestCase(2, 2, 2, 0, TestName = "ExecuteExportsAsync_GroupNestingGroupsOfTheSameRun_Parallel_OuterGroupQueuedFirst")]
    [TestCase(2, 2, 2, 8, TestName = "ExecuteExportsAsync_GroupNestingGroupsOfTheSameRun_Parallel_OuterGroupQueuedBetweenItsMembers")]
    [TestCase(4, 1, 1, 0, TestName = "ExecuteExportsAsync_GroupNestingGroupsOfTheSameRun_ParallelOneExportToABatch_OuterGroupQueuedFirst")]
    [TestCase(2, 2, 2, 99, TestName = "ExecuteExportsAsync_GroupNestingGroupsOfTheSameRun_Parallel_OuterGroupQueuedLast")]
    public async Task ExecuteExportsAsync_GroupNestingGroupsOfTheSameRun_IsWrittenWithThemInOneRunAsync(int maxParallelism, int batchSize, int chunkSize, int outerGroupPlaceInQueue)
    {
        // Two heads of department with no manager, and two people reporting to each.
        var headOfEngineering = SeedUnwrittenObject("Head of Engineering");
        var headOfFinance = SeedUnwrittenObject("Head of Finance");
        var engineers = new[] { SeedUnwrittenObject("Engineer One"), SeedUnwrittenObject("Engineer Two") };
        var accountants = new[] { SeedUnwrittenObject("Accountant One"), SeedUnwrittenObject("Accountant Two") };
        var staff = SeedUnwrittenObject("Staff");
        var engineering = SeedUnwrittenObject("Engineering");
        var finance = SeedUnwrittenObject("Finance");
        var allDepartments = SeedUnwrittenObject("All Departments");

        // The users are queued first, as a synchronisation queues them (their Object Type is synchronised first), then the
        // groups: places 1 to 6 the users, 7 Engineering, 9 Finance, 10 Staff. The outer group's place is the test case's.
        QueueCreate(headOfEngineering, 1, Name("Head of Engineering"));
        QueueCreate(headOfFinance, 2, Name("Head of Finance"));
        var reportExports = new List<PendingExport>
        {
            QueueCreate(engineers[0], 3, Name("Engineer One"), Manager(headOfEngineering)),
            QueueCreate(engineers[1], 4, Name("Engineer Two"), Manager(headOfEngineering)),
            QueueCreate(accountants[0], 5, Name("Accountant One"), Manager(headOfFinance)),
            QueueCreate(accountants[1], 6, Name("Accountant Two"), Manager(headOfFinance))
        };
        var engineeringExport = QueueCreate(engineering, 7, Name("Engineering"), Member(headOfEngineering), Member(engineers[0]), Member(engineers[1]));
        var financeExport = QueueCreate(finance, 9, Name("Finance"), Member(headOfFinance), Member(accountants[0]), Member(accountants[1]));
        var staffExport = QueueCreate(staff, 10, Name("Staff"), Member(headOfEngineering), Member(headOfFinance),
            Member(engineers[0]), Member(engineers[1]), Member(accountants[0]), Member(accountants[1]));
        var allDepartmentsExport = QueueCreate(allDepartments, outerGroupPlaceInQueue, Name("All Departments"), Member(engineering), Member(finance));

        var result = await RunExportAsync(maxParallelism, batchSize, chunkSize);

        var exports = SyncRepo.PendingExports.Values.ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ValuesSent(allDepartmentsExport, MemberAttr), Is.EquivalentTo(new[] { AnchorOf(engineering), AnchorOf(finance) }),
                "the outer group is written with both of its member groups, each as the id the target system gave it in this run");
            Assert.That(Sent[allDepartmentsExport.Id], Has.Count.EqualTo(1), "in one write");
            Assert.That(Sent[allDepartmentsExport.Id].Single().ChangeType, Is.EqualTo(PendingExportChangeType.Create), "its Create, whole");

            Assert.That(ValuesSent(engineeringExport, MemberAttr),
                Is.EquivalentTo(new[] { AnchorOf(headOfEngineering), AnchorOf(engineers[0]), AnchorOf(engineers[1]) }));
            Assert.That(ValuesSent(financeExport, MemberAttr),
                Is.EquivalentTo(new[] { AnchorOf(headOfFinance), AnchorOf(accountants[0]), AnchorOf(accountants[1]) }));
            Assert.That(ValuesSent(staffExport, MemberAttr), Has.Count.EqualTo(6).And.None.Null);
            Assert.That(reportExports.Select(report => ValuesSent(report, ManagerAttr).SingleOrDefault()),
                Is.EqualTo(new[] { AnchorOf(headOfEngineering), AnchorOf(headOfEngineering), AnchorOf(headOfFinance), AnchorOf(headOfFinance) }),
                "every report is written with their manager");

            Assert.That(Sent.Keys, Is.EquivalentTo(exports.Select(export => export.Id)), "every export was written");
            Assert.That(Sent.Values.Select(writes => writes.Count), Is.All.EqualTo(1), "each once");
            Assert.That(exports.Where(export => export.HasUnresolvedReferences || export.Status != PendingExportStatus.Exported).Select(export => export.ConnectedSystemObject?.Id),
                Is.Empty, "nothing is left for a second export: every export awaits only its confirming import");
            Assert.That(result.SuccessCount, Is.EqualTo(10));
            Assert.That(result.PartiallyExportedCount, Is.Zero, "nothing was written in part");
            Assert.That(result.DeferredCount, Is.Zero);
            Assert.That(result.FailedCount, Is.Zero);
        }
    }

    /// <summary>
    /// A group of groups of groups, and a second outer group sharing the innermost one, queued outermost first: every
    /// reference is to an export queued later. One run writes them all whole.
    /// </summary>
    [TestCase(1, 100, 1_000, TestName = "ExecuteExportsAsync_GroupsNestedThreeDeepQueuedOutermostFirst_Sequential")]
    [TestCase(2, 1, 1, TestName = "ExecuteExportsAsync_GroupsNestedThreeDeepQueuedOutermostFirst_Parallel")]
    public async Task ExecuteExportsAsync_GroupsNestedThreeDeepQueuedOutermostFirst_AreAllWrittenWholeInOneRunAsync(int maxParallelism, int batchSize, int chunkSize)
    {
        var member = SeedUnwrittenObject("A Member");
        var inner = SeedUnwrittenObject("Inner");
        var middle = SeedUnwrittenObject("Middle");
        var outer = SeedUnwrittenObject("Outer");
        var otherOuter = SeedUnwrittenObject("Other Outer");

        var outerExport = QueueCreate(outer, 1, Name("Outer"), Member(middle));
        var otherOuterExport = QueueCreate(otherOuter, 2, Name("Other Outer"), Member(inner), Member(middle));
        var middleExport = QueueCreate(middle, 3, Name("Middle"), Member(inner));
        var innerExport = QueueCreate(inner, 4, Name("Inner"), Member(member));
        QueueCreate(member, 5, Name("A Member"));

        var result = await RunExportAsync(maxParallelism, batchSize, chunkSize);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ValuesSent(innerExport, MemberAttr), Is.EqualTo(new[] { AnchorOf(member) }));
            Assert.That(ValuesSent(middleExport, MemberAttr), Is.EqualTo(new[] { AnchorOf(inner) }));
            Assert.That(ValuesSent(outerExport, MemberAttr), Is.EqualTo(new[] { AnchorOf(middle) }));
            Assert.That(ValuesSent(otherOuterExport, MemberAttr), Is.EquivalentTo(new[] { AnchorOf(inner), AnchorOf(middle) }));
            Assert.That(Sent.Values.Select(writes => writes.Count), Is.All.EqualTo(1), "each export written once");
            Assert.That(SyncRepo.PendingExports.Values.Where(export => export.HasUnresolvedReferences || export.Status != PendingExportStatus.Exported), Is.Empty,
                "nothing is left for a second export");
            Assert.That(result.SuccessCount, Is.EqualTo(5));
            Assert.That(result.PartiallyExportedCount, Is.Zero);
        }
    }

    /// <summary>
    /// A user whose manager the same run creates, and whose manager's manager it creates too, with the report queued
    /// before the manager and the manager before theirs. The dependency is the same whatever the attribute.
    /// </summary>
    [TestCase(1, 100, 1_000, TestName = "ExecuteExportsAsync_ManagerChainQueuedReportFirst_Sequential")]
    [TestCase(2, 1, 1, TestName = "ExecuteExportsAsync_ManagerChainQueuedReportFirst_Parallel")]
    public async Task ExecuteExportsAsync_ManagerChainQueuedReportFirst_EveryManagerIsWrittenInOneRunAsync(int maxParallelism, int batchSize, int chunkSize)
    {
        var director = SeedUnwrittenObject("Director");
        var manager = SeedUnwrittenObject("Manager");
        var report = SeedUnwrittenObject("Report");
        var otherReport = SeedUnwrittenObject("Other Report");

        var reportExport = QueueCreate(report, 1, Name("Report"), Manager(manager));
        var managerExport = QueueCreate(manager, 2, Name("Manager"), Manager(director));
        QueueCreate(director, 3, Name("Director"));
        var otherReportExport = QueueCreate(otherReport, 4, Name("Other Report"), Manager(manager));

        var result = await RunExportAsync(maxParallelism, batchSize, chunkSize);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ValuesSent(managerExport, ManagerAttr), Is.EqualTo(new[] { AnchorOf(director) }));
            Assert.That(ValuesSent(reportExport, ManagerAttr), Is.EqualTo(new[] { AnchorOf(manager) }));
            Assert.That(ValuesSent(otherReportExport, ManagerAttr), Is.EqualTo(new[] { AnchorOf(manager) }));
            Assert.That(Sent.Values.Select(writes => writes.Count), Is.All.EqualTo(1), "each export written once");
            Assert.That(SyncRepo.PendingExports.Values.Where(export => export.HasUnresolvedReferences || export.Status != PendingExportStatus.Exported), Is.Empty,
                "nothing is left for a second export");
            Assert.That(result.PartiallyExportedCount, Is.Zero);
        }
    }

    /// <summary>
    /// Two new groups, each a member of the other. Neither can be written with the other's id before the other exists, so
    /// no order completes both: the first is written without that member and stays pending for it, the second is written
    /// whole, and the next export sends the first its member. A group that nests one of the pair is still written whole.
    /// </summary>
    [TestCase(1, 100, 1_000, TestName = "ExecuteExportsAsync_TwoGroupsThatAreMembersOfEachOther_Sequential")]
    [TestCase(2, 1, 1, TestName = "ExecuteExportsAsync_TwoGroupsThatAreMembersOfEachOther_Parallel")]
    public async Task ExecuteExportsAsync_TwoGroupsThatAreMembersOfEachOther_OneIsWrittenInPartAndCompletedByTheNextExportAsync(int maxParallelism, int batchSize, int chunkSize)
    {
        var first = SeedUnwrittenObject("First");
        var second = SeedUnwrittenObject("Second");
        var outer = SeedUnwrittenObject("Outer");

        var outerExport = QueueCreate(outer, 1, Name("Outer"), Member(second));
        var firstExport = QueueCreate(first, 2, Name("First"), Member(second));
        var secondExport = QueueCreate(second, 3, Name("Second"), Member(first));

        var result = await RunExportAsync(maxParallelism, batchSize, chunkSize);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ValuesSent(secondExport, MemberAttr), Is.EqualTo(new[] { AnchorOf(first) }), "the second of the pair is written whole, after the first");
            Assert.That(ValuesSent(outerExport, MemberAttr), Is.EqualTo(new[] { AnchorOf(second) }),
                "the group nesting one of the pair is written whole too, though it was queued before both");
            Assert.That(ValuesSent(firstExport, MemberAttr), Is.Empty, "the first is written without the member that does not exist yet");
            Assert.That(Sent[firstExport.Id].Single().ChangeType, Is.EqualTo(PendingExportChangeType.Create));
            Assert.That(firstExport.Status, Is.EqualTo(PendingExportStatus.Pending), "and stays pending for it");
            Assert.That(firstExport.ChangeType, Is.EqualTo(PendingExportChangeType.Update), "as an Update: the group exists now");
            Assert.That(result.PartiallyExportedCount, Is.EqualTo(1));
            Assert.That(result.SuccessCount, Is.EqualTo(3));
        }

        await RunExportAsync(maxParallelism, batchSize, chunkSize);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Sent[firstExport.Id], Has.Count.EqualTo(2), "the next export writes the first again");
            Assert.That(Sent[firstExport.Id].Last().ChangeType, Is.EqualTo(PendingExportChangeType.Update));
            Assert.That(Sent[firstExport.Id].Last().Changes, Is.EqualTo(new[] { (MemberAttr.Id, (string?)AnchorOf(second)) }), "with the one member it lacked");
            Assert.That(SyncRepo.PendingExports.Values.Where(export => export.HasUnresolvedReferences || export.Status != PendingExportStatus.Exported), Is.Empty);
        }
    }
}
