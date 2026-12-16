// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Collections.Concurrent;
using JIM.Connectors.Mock;
using JIM.Data.Repositories;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Workflow.Tests.Harness;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace JIM.Workflow.Tests.Scenarios.EntitlementManagement;

/// <summary>
/// Issue #3221: people with managers, and groups that nest groups, are provisioned by ONE export to a target system
/// that generates its own ids, as Microsoft Entra ID does (the target Object Types hold an External ID and no
/// Secondary External ID, so an object has no anchor until its Create has been written and answered).
///
/// Source Import → Full Synchronisation → one Export, and then nothing is left to export: every group was written
/// with every member, the member groups included, and every person with their manager, wherever each Pending Export
/// happened to be queued. Queue order follows the order the synchronisation reached the objects in, which among the
/// groups says nothing of which nests which; a group queued before the groups it nests used to be written without
/// them, and needed a second Export for those members.
/// </summary>
[TestFixture]
public class NestedGroupProvisioningTests
{
    private WorkflowTestHarness _harness = null!;

    /// <summary>Per Connected System Object of the target, the id the target system gave it when it was created.</summary>
    private ConcurrentDictionary<Guid, string> _generatedIds = null!;

    /// <summary>Per Pending Export, each write the Connector was handed for it: the change type and its changes' values.</summary>
    private ConcurrentDictionary<Guid, ConcurrentQueue<(PendingExportChangeType ChangeType, List<(string? Attribute, string? Value)> Changes)>> _writes = null!;

    // The people, each with their manager: a chief executive, two heads of department, and two people reporting to each
    // head. A manager chain three deep, all created by the one export.
    private static readonly (string Name, string? Manager)[] People =
    [
        ("Chief Executive", null),
        ("Head of Engineering", "Chief Executive"),
        ("Head of Finance", "Chief Executive"),
        ("Engineer One", "Head of Engineering"),
        ("Engineer Two", "Head of Engineering"),
        ("Accountant One", "Head of Finance"),
        ("Accountant Two", "Head of Finance")
    ];

    // The groups, each with its members: three of people, one of two of those groups, and one nesting that group in turn.
    private static readonly (string Name, string[] Members)[] Groups =
    [
        ("Everything", ["All Departments", "Staff"]),
        ("All Departments", ["Engineering", "Finance"]),
        ("Staff", People.Select(person => person.Name).ToArray()),
        ("Engineering", ["Head of Engineering", "Engineer One", "Engineer Two"]),
        ("Finance", ["Head of Finance", "Accountant One", "Accountant Two"])
    ];

    [SetUp]
    public void SetUp()
    {
        _harness = new WorkflowTestHarness();
        _generatedIds = new ConcurrentDictionary<Guid, string>();
        _writes = new ConcurrentDictionary<Guid, ConcurrentQueue<(PendingExportChangeType, List<(string?, string?)>)>>();
    }

    [TearDown]
    public void TearDown()
    {
        if (TestContext.CurrentContext.Result.Outcome.Status == NUnit.Framework.Interfaces.TestStatus.Failed)
        {
            Console.WriteLine("=== SNAPSHOT DIAGNOSTICS ===");
            _harness.PrintSnapshotSummaries();
        }

        _harness?.Dispose();
    }

    // How the Pending Exports stand in the queue when the Export runs: as the synchronisation queued them; with the groups
    // that nest groups ahead of everything else, outermost first; or with the whole queue back to front.
    private const string AsSynchronised = "as synchronised";
    private const string NestingGroupsFirst = "nesting groups first";
    private const string Reversed = "reversed";

    [TestCase(AsSynchronised, 1)]
    [TestCase(NestingGroupsFirst, 1)]
    [TestCase(Reversed, 1)]
    [TestCase(AsSynchronised, 2)]
    [TestCase(NestingGroupsFirst, 2)]
    [TestCase(Reversed, 2)]
    public async Task Provisioning_GroupsNestingGroupsAndPeopleWithManagers_AreAllWrittenWholeByOneExportAsync(string queueOrder, int maxParallelism)
    {
        await SetUpScenarioAsync();
        _harness.GetConnector("Source").QueueImportObjects(SourceObjects());
        await _harness.ExecuteFullImportAsync("Source");
        await _harness.ExecuteFullSyncAsync("Source");

        var targetId = _harness.GetConnectedSystem("Target").Id;
        var queued = _harness.SyncRepo.PendingExports.Values
            .Where(export => export.ConnectedSystemId == targetId)
            .ToDictionary(NameOf, export => export);
        Assert.That(queued.Keys, Is.EquivalentTo(People.Select(person => person.Name).Concat(Groups.Select(group => group.Name))),
            "the synchronisation queues a Create for every person and every group");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(queued.Values.Select(export => export.ChangeType), Is.All.EqualTo(PendingExportChangeType.Create));
            Assert.That(Groups.Select(group => queued[group.Name].AttributeValueChanges.Count(change => change.Attribute?.Name == "member")),
                Is.EqualTo(Groups.Select(group => group.Members.Length)), "each group's Create carries every member, awaiting that member's id");
            Assert.That(People.Where(person => person.Manager != null).Select(person => queued[person.Name].HasUnresolvedReferences), Is.All.True,
                "each report's Create carries their manager, awaiting the manager's id");
        }

        Requeue(queued, queueOrder);

        var result = await ExportOnceAsync(maxParallelism);

        string IdOf(string name) => _generatedIds.TryGetValue(queued[name].ConnectedSystemObjectId!.Value, out var id) ? id : $"no id was generated for {name}";
        List<string?> Sent(string name, string attribute) => _writes.TryGetValue(queued[name].Id, out var writes)
            ? writes.SelectMany(write => write.Changes).Where(change => change.Attribute == attribute).Select(change => change.Value).ToList()
            : [];

        using (Assert.EnterMultipleScope())
        {
            foreach (var (name, members) in Groups)
            {
                Assert.That(Sent(name, "member"), Is.EquivalentTo(members.Select(IdOf)),
                    $"'{name}' is written with every member, each as the id the target system gave it in this export");
            }

            foreach (var (name, manager) in People.Where(person => person.Manager != null))
                Assert.That(Sent(name, "manager"), Is.EqualTo(new[] { IdOf(manager!) }), $"{name} is written with their manager");

            Assert.That(_writes.Keys, Is.EquivalentTo(queued.Values.Select(export => export.Id)), "every Pending Export was written");
            Assert.That(_writes.Values.Select(writes => writes.Count), Is.All.EqualTo(1), "each in one write");
            Assert.That(_writes.Values.SelectMany(writes => writes).Select(write => write.ChangeType), Is.All.EqualTo(PendingExportChangeType.Create));

            var left = _harness.SyncRepo.PendingExports.Values
                .Where(export => export.ConnectedSystemId == targetId && (export.HasUnresolvedReferences || export.Status != PendingExportStatus.Exported))
                .Select(NameOf);
            Assert.That(left, Is.Empty, "nothing is left for a second Export: every Pending Export awaits only its confirming import");
            Assert.That(result.SuccessCount, Is.EqualTo(queued.Count));
            Assert.That(result.PartiallyExportedCount, Is.Zero, "nothing was written in part");
            Assert.That(result.DeferredCount, Is.Zero);
            Assert.That(result.FailedCount, Is.Zero);
        }
    }

    #region Helpers

    /// <summary>The display name a Pending Export's Create gives its object.</summary>
    private static string NameOf(PendingExport export) =>
        export.AttributeValueChanges.FirstOrDefault(change => change.Attribute?.Name == "displayName")?.StringValue ?? export.Id.ToString();

    /// <summary>
    /// Puts the Pending Exports in the queue order the test case names. The Export collects them in (CreatedAt, Id)
    /// order, so the queue is restated through CreatedAt, a millisecond apart.
    /// </summary>
    private static void Requeue(Dictionary<string, PendingExport> queued, string queueOrder)
    {
        var asSynchronised = queued.Values.OrderBy(export => export.CreatedAt).ThenBy(export => export.Id).ToList();
        var order = queueOrder switch
        {
            NestingGroupsFirst => new[] { queued["Everything"], queued["All Departments"] }
                .Concat(asSynchronised.Where(export => export != queued["Everything"] && export != queued["All Departments"]))
                .ToList(),
            Reversed => Enumerable.Reverse(asSynchronised).ToList(),
            _ => asSynchronised
        };

        var start = DateTime.UtcNow.AddMinutes(-10);
        for (var place = 0; place < order.Count; place++)
            order[place].CreatedAt = start.AddMilliseconds(place);
    }

    /// <summary>
    /// One Export to the target. With <paramref name="maxParallelism"/> above one, and batches small enough for there
    /// to be several, the deferred pass hands its batches to several workers, each with a Connector and a repository of
    /// its own, as the worker gives it; otherwise it writes them one after another.
    /// </summary>
    private Task<ExportExecutionResult> ExportOnceAsync(int maxParallelism)
    {
        var options = maxParallelism > 1
            ? new ExportExecutionOptions { BatchSize = 2, MaxParallelism = maxParallelism, DeferredChunkSize = 2 }
            : new ExportExecutionOptions { MaxParallelism = 1 };
        return _harness.Jim.ExportExecution.ExecuteExportsAsync(_harness.GetConnectedSystem("Target"), TargetConnector(), SyncRunMode.PreviewAndSync,
            options, CancellationToken.None, progressCallback: null,
            connectorFactory: TargetConnector,
            repositoryFactory: () => new SyncRepositoryScope(_harness.SyncRepo));
    }

    /// <summary>
    /// A Connector for a target system that generates its ids: it answers each Create with a new id, and records every
    /// write it was handed as it stood then.
    /// </summary>
    private MockCallConnector TargetConnector() => new MockCallConnector()
        .WithSecondaryExternalIdSupport(false)
        .WithConnectedSystemExportResultFactory(export =>
        {
            _writes.GetOrAdd(export.Id, _ => new ConcurrentQueue<(PendingExportChangeType, List<(string?, string?)>)>())
                .Enqueue((export.ChangeType, export.AttributeValueChanges.Select(change => (change.Attribute?.Name, change.StringValue)).ToList()));
            return export.ChangeType == PendingExportChangeType.Create
                ? ConnectedSystemExportResult.Succeeded(_generatedIds.GetOrAdd(export.ConnectedSystemObjectId!.Value, _ => Guid.NewGuid().ToString()))
                : ConnectedSystemExportResult.Succeeded();
        });

    private static string SourceDn(string name) => $"CN={name},OU=Directory,DC=source,DC=local";

    private static List<ConnectedSystemImportObject> SourceObjects()
    {
        var people = People.Select(person =>
        {
            var attributes = new List<ConnectedSystemImportObjectAttribute>
            {
                new() { Name = "objectGUID", GuidValues = [Guid.NewGuid()] },
                new() { Name = "distinguishedName", StringValues = [SourceDn(person.Name)] },
                new() { Name = "displayName", StringValues = [person.Name] }
            };
            if (person.Manager != null)
                attributes.Add(new ConnectedSystemImportObjectAttribute { Name = "manager", ReferenceValues = [SourceDn(person.Manager)] });
            return new ConnectedSystemImportObject { ChangeType = ObjectChangeType.NotSet, ObjectType = "Person", Attributes = attributes };
        });
        var groups = Groups.Select(group => new ConnectedSystemImportObject
        {
            ChangeType = ObjectChangeType.NotSet,
            ObjectType = "Group",
            Attributes =
            [
                new() { Name = "objectGUID", GuidValues = [Guid.NewGuid()] },
                new() { Name = "distinguishedName", StringValues = [SourceDn(group.Name)] },
                new() { Name = "displayName", StringValues = [group.Name] },
                new() { Name = "member", ReferenceValues = [.. group.Members.Select(SourceDn)] }
            ]
        });
        return [.. people, .. groups];
    }

    private async Task SetUpScenarioAsync()
    {
        // The source: a directory whose people have a manager and whose groups hold people and groups.
        await _harness.CreateConnectedSystemAsync("Source");
        await _harness.CreateObjectTypeAsync("Source", "Person", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringSecondaryExternalId("distinguishedName")
            .WithStringAttribute("displayName")
            .WithReferenceAttribute("manager"));
        await _harness.CreateObjectTypeAsync("Source", "Group", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringSecondaryExternalId("distinguishedName")
            .WithStringAttribute("displayName")
            .WithReferenceAttribute("member", isMultiValued: true));

        // The target: every object is known by the id the target system generates for it, and by nothing else.
        await _harness.CreateConnectedSystemAsync("Target", connector => connector.WithSecondaryExternalIdSupport(false));
        await _harness.CreateObjectTypeAsync("Target", "User", t => t
            .WithStringExternalId("id")
            .WithStringAttribute("displayName")
            .WithReferenceAttribute("manager"));
        await _harness.CreateObjectTypeAsync("Target", "Group", t => t
            .WithStringExternalId("id")
            .WithStringAttribute("displayName")
            .WithReferenceAttribute("member", isMultiValued: true));

        var personType = await _harness.CreateMetaverseObjectTypeAsync("Person", t => t
            .WithStringAttribute("displayName")
            .WithReferenceAttribute("manager"));
        var groupType = await _harness.CreateMetaverseObjectTypeAsync("Group", t => t
            .WithStringAttribute("displayName")
            .WithReferenceAttribute("member", isMultiValued: true));

        var sourcePerson = _harness.GetObjectType("Source", "Person");
        var sourceGroup = _harness.GetObjectType("Source", "Group");
        var targetUser = _harness.GetObjectType("Target", "User");
        var targetGroup = _harness.GetObjectType("Target", "Group");

        var mvPersonName = await _harness.DbContext.MetaverseAttributes.FirstAsync(a => a.Name == "displayName" && a.MetaverseObjectTypes.Any(t => t.Name == "Person"));
        var mvGroupName = await _harness.DbContext.MetaverseAttributes.FirstAsync(a => a.Name == "displayName" && a.MetaverseObjectTypes.Any(t => t.Name == "Group"));
        var mvManager = await _harness.DbContext.MetaverseAttributes.FirstAsync(a => a.Name == "manager");
        var mvMember = await _harness.DbContext.MetaverseAttributes.FirstAsync(a => a.Name == "member");

        await _harness.CreateSyncRuleAsync("Source Person Import", "Source", "Person", personType, SyncRuleDirection.Import, r => r
            .WithProjection()
            .WithAttributeFlow(mvPersonName, sourcePerson.Attributes.First(a => a.Name == "displayName"))
            .WithAttributeFlow(mvManager, sourcePerson.Attributes.First(a => a.Name == "manager")));
        await _harness.CreateSyncRuleAsync("Source Group Import", "Source", "Group", groupType, SyncRuleDirection.Import, r => r
            .WithProjection()
            .WithAttributeFlow(mvGroupName, sourceGroup.Attributes.First(a => a.Name == "displayName"))
            .WithAttributeFlow(mvMember, sourceGroup.Attributes.First(a => a.Name == "member")));

        await _harness.CreateSyncRuleAsync("Target User Export", "Target", "User", personType, SyncRuleDirection.Export, r => r
            .WithProvisioning()
            .WithAttributeFlow(mvPersonName, targetUser.Attributes.First(a => a.Name == "displayName"))
            .WithAttributeFlow(mvManager, targetUser.Attributes.First(a => a.Name == "manager")));
        await _harness.CreateSyncRuleAsync("Target Group Export", "Target", "Group", groupType, SyncRuleDirection.Export, r => r
            .WithProvisioning()
            .WithAttributeFlow(mvGroupName, targetGroup.Attributes.First(a => a.Name == "displayName"))
            .WithAttributeFlow(mvMember, targetGroup.Attributes.First(a => a.Name == "member")));
    }

    #endregion
}
