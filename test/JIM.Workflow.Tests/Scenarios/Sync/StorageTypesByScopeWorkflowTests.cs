// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Workflow.Tests.Harness;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace JIM.Workflow.Tests.Scenarios.Sync;

/// <summary>
/// How a Connected System stores an account is not what the account is (#3350). One Metaverse Object Type, Workload, is
/// provisioned as either of two Object Types in the same system, each by its own export rule, chosen by scope.
/// </summary>
[TestFixture]
public class StorageTypesByScopeWorkflowTests
{
    private const string UserType = "user";
    private const string ManagedType = "msDS-GroupManagedServiceAccount";

    private WorkflowTestHarness _harness = null!;

    [SetUp]
    public void SetUp() => _harness = new WorkflowTestHarness();

    [TearDown]
    public void TearDown()
    {
        if (TestContext.CurrentContext.Result.Outcome.Status == NUnit.Framework.Interfaces.TestStatus.Failed)
            _harness.PrintSnapshotSummaries();
        _harness?.Dispose();
    }

    [Test]
    public async Task FullSync_OneMetaverseObjectTypeScopedToTwoObjectTypes_ProvisionsEachAsItsOwnAsync()
    {
        await SetUpAsync();
        _harness.GetConnector("Register").QueueImportObjects([Entry("Backup", "standard"), Entry("Payroll", "managed")]);

        await _harness.ExecuteFullImportAsync("Register");
        await _harness.ExecuteFullSyncAsync("Register");

        var directoryId = _harness.GetConnectedSystem("Directory").Id;
        var accounts = _harness.SyncRepo.ConnectedSystemObjects.Values.Where(c => c.ConnectedSystemId == directoryId).ToList();
        var provisioned = _harness.SyncRepo.PendingExports.Values
            .Where(pe => pe.ConnectedSystemId == directoryId && pe.ChangeType == PendingExportChangeType.Create)
            .Select(pe => (
                Type: accounts.Single(c => c.Id == pe.ConnectedSystemObjectId).TypeId,
                Name: pe.AttributeValueChanges.Single(c => c.Attribute.Name == "cn").StringValue))
            .ToList();
        Assert.That(provisioned, Is.EquivalentTo(new[]
        {
            (_harness.GetObjectType("Directory", UserType).Id, "Backup"),
            (_harness.GetObjectType("Directory", ManagedType).Id, "Payroll")
        }));
    }

    private async Task SetUpAsync()
    {
        await _harness.CreateConnectedSystemAsync("Register");
        await _harness.CreateObjectTypeAsync("Register", "entry", t => t.WithGuidExternalId("id").WithStringAttribute("name").WithStringAttribute("storage"));
        await _harness.CreateConnectedSystemAsync("Directory");
        foreach (var type in new[] { UserType, ManagedType })
        {
            await _harness.CreateObjectTypeAsync("Directory", type, t => t
                .WithGuidExternalId("objectGUID")
                .WithStringSecondaryExternalId("distinguishedName")
                .WithStringAttribute("cn"));
        }

        var workload = await _harness.CreateMetaverseObjectTypeAsync("Workload", t => t.WithStringAttribute("workloadName").WithStringAttribute("storage"));
        var name = await _harness.DbContext.MetaverseAttributes.SingleAsync(a => a.Name == "workloadName");
        var storage = await _harness.DbContext.MetaverseAttributes.SingleAsync(a => a.Name == "storage");
        var entry = _harness.GetObjectType("Register", "entry");
        await _harness.CreateSyncRuleAsync("Register Workloads", "Register", "entry", workload, SyncRuleDirection.Import, r => r
            .WithProjection()
            .WithAttributeFlow(name, entry.Attributes.Single(a => a.Name == "name"))
            .WithAttributeFlow(storage, entry.Attributes.Single(a => a.Name == "storage")));

        await ExportAsync(workload, UserType, name, storage, "standard");
        await ExportAsync(workload, ManagedType, name, storage, "managed");
    }

    private async Task ExportAsync(MetaverseObjectType workload, string objectType, MetaverseAttribute name, MetaverseAttribute storage, string storedAs)
    {
        var target = _harness.GetObjectType("Directory", objectType);
        var rule = await _harness.CreateSyncRuleAsync($"Workloads stored as {objectType}", "Directory", objectType, workload, SyncRuleDirection.Export, r => r
            .WithProvisioning()
            .WithAttributeFlow(name, target.Attributes.Single(a => a.Name == "cn"))
            .WithExpressionFlow("\"CN=\" + mv[\"workloadName\"] + \",OU=Workloads,DC=test,DC=local\"", target.Attributes.Single(a => a.Name == "distinguishedName")));
        rule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = [new SyncRuleScopingCriteria { MetaverseAttribute = storage, MetaverseAttributeId = storage.Id, ComparisonType = SearchComparisonType.Equals, StringValue = storedAs }]
        });
        await _harness.DbContext.SaveChangesAsync();
    }

    private static ConnectedSystemImportObject Entry(string name, string storage) => new()
    {
        ChangeType = ObjectChangeType.NotSet,
        ObjectType = "entry",
        Attributes =
        [
            new() { Name = "id", GuidValues = [Guid.NewGuid()] },
            new() { Name = "name", StringValues = [name] },
            new() { Name = "storage", StringValues = [storage] }
        ]
    };
}
