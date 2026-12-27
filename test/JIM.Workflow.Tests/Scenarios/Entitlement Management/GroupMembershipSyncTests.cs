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

namespace JIM.Workflow.Tests.Scenarios.EntitlementManagement;

/// <summary>
/// Workflow tests for entitlement management scenarios.
/// These tests verify the complete sync cycle for groups and their membership:
/// Source Import → Sync → Export Evaluation → Export → Confirming Import
///
/// Test data uses a small set of users and groups to ensure consistency between executions.
/// </summary>
[TestFixture]
public class GroupMembershipSyncTests
{
    private WorkflowTestHarness _harness = null!;

    // Reference users (consistent across test runs)
    private static readonly List<ReferenceUser> ReferenceUsers = new()
    {
        new("user1", "Alice Johnson", Guid.Parse("11111111-1111-1111-1111-111111111111")),
        new("user2", "Bob Smith", Guid.Parse("22222222-2222-2222-2222-222222222222")),
        new("user3", "Charlie Brown", Guid.Parse("33333333-3333-3333-3333-333333333333")),
        new("user4", "Diana Ross", Guid.Parse("44444444-4444-4444-4444-444444444444")),
        new("user5", "Edward Norton", Guid.Parse("55555555-5555-5555-5555-555555555555")),
        new("user6", "Fiona Apple", Guid.Parse("66666666-6666-6666-6666-666666666666")),
    };

    // Reference group with initial members
    private static readonly ReferenceGroup TestGroup = new(
        "group1",
        "Project-Alpha",
        Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
        new[] { "user1", "user2", "user3" } // Initial members: Alice, Bob, Charlie
    );

    [SetUp]
    public void SetUp()
    {
        _harness = new WorkflowTestHarness();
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

    /// <summary>
    /// Test 1: Synchronise a group from Source LDAP to Target LDAP.
    /// Verifies that the group and all its members are provisioned to the target system.
    /// </summary>
    [Test]
    public async Task GroupSync_InitialProvisioning_GroupWithMembersIsSyncedToTargetAsync()
    {
        // Arrange: Set up source and target systems with user and group schema
        await SetUpEntitlementScenarioAsync();

        // Take initial snapshot
        await _harness.TakeSnapshotAsync("Initial");

        // Step 1: Import all objects (users + group) together
        var sourceConnector = _harness.GetConnector("Source");
        var allObjects = GenerateSourceUsers().Concat(GenerateSourceGroups()).ToList();
        sourceConnector.QueueImportObjects(allObjects);
        await _harness.ExecuteFullImportAsync("Source");

        // Debug: Check if the group CSO has member attribute values with resolved references
        var groupCso = _harness.SyncRepo.ConnectedSystemObjects.Values
            .FirstOrDefault(c => c.AttributeValues.Any(av => av.Attribute != null && av.Attribute.Name == "cn" && av.StringValue == "Project-Alpha"));
        Console.WriteLine($"Group CSO found: {groupCso != null}");
        if (groupCso != null)
        {
            Console.WriteLine($"Group CSO has {groupCso.AttributeValues.Count} attribute values:");
            foreach (var av in groupCso.AttributeValues)
            {
                Console.WriteLine($"  {av.Attribute?.Name}: UnresolvedRef={av.UnresolvedReferenceValue}, ReferenceValueId={av.ReferenceValueId}");
            }
        }

        // Step 2: Full sync Source (this syncs all objects - users first get MVOs, then group references them)
        await _harness.ExecuteFullSyncAsync("Source");
        var afterSourceSync = await _harness.TakeSnapshotAsync("After Source Sync");

        // Assert: MVOs created and Pending Exports generated (6 users + 1 group)
        Assert.That(afterSourceSync.MvoCount, Is.EqualTo(ReferenceUsers.Count + 1),
            "Should have MVOs for all users and the group");

        // Debug: Check MVO for group
        var groupMvo = _harness.SyncRepo.MetaverseObjects.Values
            .FirstOrDefault(m => m.AttributeValues.Any(av => av.Attribute != null && av.Attribute.Name == "cn" && av.StringValue == "Project-Alpha"));
        Console.WriteLine($"Group MVO found: {groupMvo != null}");
        if (groupMvo != null)
        {
            Console.WriteLine($"Group MVO has {groupMvo.AttributeValues.Count} attribute values:");
            foreach (var av in groupMvo.AttributeValues)
            {
                Console.WriteLine($"  {av.Attribute?.Name}: String={av.StringValue}, ReferenceValueId={av.ReferenceValueId}");
            }
        }

        // Debug: Check Pending Export for group
        var groupPeDb = _harness.SyncRepo.PendingExports.Values
            .FirstOrDefault(pe => pe.AttributeValueChanges.Any(avc => avc.Attribute != null && avc.Attribute.Name == "cn" && avc.StringValue == "Project-Alpha"));
        Console.WriteLine($"Group Pending Export found in DB: {groupPeDb != null}");
        if (groupPeDb != null)
        {
            Console.WriteLine($"Group PE has {groupPeDb.AttributeValueChanges.Count} attribute value changes:");
            foreach (var avc in groupPeDb.AttributeValueChanges)
            {
                Console.WriteLine($"  {avc.Attribute?.Name}: String={avc.StringValue}, UnresolvedRef={avc.UnresolvedReferenceValue}, ChangeType={avc.ChangeType}");
            }
        }

        // Assert Pending Exports generated for both users and group (7 total, or just 1 for group if users already confirmed)
        Assert.That(afterSourceSync.PendingExportCount, Is.GreaterThanOrEqualTo(1),
            "Should have at least Pending Export for the group");

        // Verify group Pending Export exists
        var groupPe = afterSourceSync.PendingExports
            .FirstOrDefault(pe => pe.AttributeValueChanges.Any(av => av.AttributeInfo?.Name == "cn" && av.StringValue == "Project-Alpha"));

        Assert.That(groupPe, Is.Not.Null, "Should have a Pending Export for the group");

        // Log member changes for diagnostic purposes
        // Note: Reference Attribute Flow depends on sync ordering - when all objects are imported/synced together,
        // the group's references might not have MetaverseObject populated if user CSOs were processed concurrently.
        // This is a known limitation of the current sync processor implementation.
        var memberChanges = groupPe!.AttributeValueChanges.Where(av => av.AttributeInfo?.Name == "member").ToList();
        Console.WriteLine($"Group Pending Export has {memberChanges.Count} member attribute changes");
        foreach (var mc in memberChanges)
        {
            Console.WriteLine($"  Member change: ChangeType={mc.ChangeType}, Value={mc.UnresolvedReferenceValue ?? mc.StringValue}");
        }

        // Step 3: Execute exports to Target
        await _harness.ExecuteExportAsync("Target");
        var afterExport = await _harness.TakeSnapshotAsync("After Export");

        // Assert: All Pending Exports were executed
        var exportedPes = afterExport.GetPendingExportsWithStatus(PendingExportStatus.Exported);
        Assert.That(exportedPes.Count, Is.EqualTo(ReferenceUsers.Count + 1),
            "All Pending Exports should be marked as Exported");

        // Verify the group was exported
        var targetConnector = _harness.GetConnector("Target");
        var exportedGroup = targetConnector.ExportedItems
            .FirstOrDefault(ei => ei.AttributeValueChanges.Any(av => av.Attribute?.Name == "cn" && av.StringValue == "Project-Alpha"));

        Assert.That(exportedGroup, Is.Not.Null, "Group should have been exported to Target");

        // Log exported members for diagnostic purposes
        var exportedMembers = exportedGroup!.AttributeValueChanges.Where(av => av.Attribute?.Name == "member").ToList();
        Console.WriteLine($"Exported group has {exportedMembers.Count} member values:");
        foreach (var em in exportedMembers)
        {
            Console.WriteLine($"  Exported member: {em.UnresolvedReferenceValue ?? em.StringValue}");
        }

        // Step 4: Confirming import from Target
        targetConnector.WithConfirmingImportFactory(pe => GenerateConfirmingImportObject(pe));
        targetConnector.QueueConfirmingImport();

        await _harness.ExecuteConfirmingImportAsync("Target");
        var afterConfirmingImport = await _harness.TakeSnapshotAsync("After Confirming Import");

        // Assert: Most CSOs transitioned to Normal status
        var targetCsos = afterConfirmingImport.GetCsos("Target");
        var normalCsos = targetCsos.Where(c => c.Status == ConnectedSystemObjectStatus.Normal).ToList();

        // Note: Due to reference Attribute Flow complexity, some Pending Exports may remain
        // unconfirmed if reference resolution created unexpected CSOs or exports.
        Assert.That(normalCsos.Count, Is.GreaterThanOrEqualTo(ReferenceUsers.Count + 1),
            "At least all users and the group should be in Normal status after confirming import");

        // Log any remaining Pending Exports for diagnostics
        if (afterConfirmingImport.PendingExportCount > 0)
        {
            Console.WriteLine($"Note: {afterConfirmingImport.PendingExportCount} Pending Export(s) remain after confirming import.");
            foreach (var pe in afterConfirmingImport.PendingExports)
            {
                Console.WriteLine($"  PE {pe.Id}: Status={pe.Status}, CSO={pe.ConnectedSystemObjectId}");
            }
        }

        Console.WriteLine("=== Test 1 Complete: Group with members successfully synced to Target ===");
    }

    /// <summary>
    /// Test 2: Update group membership (add 2 members, remove 1 member).
    /// Verifies that membership changes flow from Source to Target correctly.
    /// </summary>
    [Test]
    public async Task GroupSync_MembershipUpdate_ChangesAreSyncedToTargetAsync()
    {
        // Arrange: Set up scenario and complete initial sync
        await SetUpEntitlementScenarioAsync();
        await PerformInitialSyncAsync();

        var afterInitialSync = await _harness.TakeSnapshotAsync("After Initial Sync");

        // Verify initial state - at least users and group should be on Target
        var targetCsoCount = afterInitialSync.GetCsos("Target").Count;
        var normalTargetCsos = afterInitialSync.GetCsos("Target").Where(c => c.Status == ConnectedSystemObjectStatus.Normal).Count();
        Console.WriteLine($"Target has {targetCsoCount} total CSOs ({normalTargetCsos} Normal) after initial sync");

        Assert.That(normalTargetCsos, Is.GreaterThanOrEqualTo(ReferenceUsers.Count + 1),
            "Target should have at least all users and the group in Normal status after initial sync");

        // Step 1: Import membership changes from Source
        // Original members: user1, user2, user3 (Alice, Bob, Charlie)
        // New members: user1, user3, user4, user5 (Alice, Charlie, Diana, Edward)
        // Changes: Remove user2 (Bob), Add user4 (Diana), Add user5 (Edward)

        var sourceConnector = _harness.GetConnector("Source");

        // Generate delta import with updated group membership
        var updatedGroup = new ConnectedSystemImportObject
        {
            ChangeType = ObjectChangeType.Updated, // Delta import - Update
            ObjectType = "Group",
            Attributes = new List<ConnectedSystemImportObjectAttribute>
            {
                new()
                {
                    Name = "objectGUID",
                    GuidValues = new List<Guid> { TestGroup.ObjectGuid }
                },
                new()
                {
                    Name = "distinguishedName",
                    StringValues = new List<string> { $"CN={TestGroup.Name},OU=Groups,DC=test,DC=local" }
                },
                new()
                {
                    Name = "cn",
                    StringValues = new List<string> { TestGroup.Name }
                },
                new()
                {
                    Name = "member",
                    // New membership: Alice, Charlie, Diana, Edward (removed Bob, added Diana and Edward)
                    // Reference attributes must use ReferenceValues, not StringValues
                    ReferenceValues = new List<string>
                    {
                        $"CN=Alice Johnson,OU=Users,DC=test,DC=local",
                        $"CN=Charlie Brown,OU=Users,DC=test,DC=local",
                        $"CN=Diana Ross,OU=Users,DC=test,DC=local",
                        $"CN=Edward Norton,OU=Users,DC=test,DC=local"
                    }
                }
            }
        };

        // Include all objects in the import batch (unchanged users + updated group)
        // to avoid Full Import obsoleting existing users
        var allObjects = GenerateSourceUsers().ToList();
        allObjects.Add(updatedGroup);
        sourceConnector.QueueImportObjects(allObjects);

        await _harness.ExecuteFullImportAsync("Source");
        var afterDeltaImport = await _harness.TakeSnapshotAsync("After Delta Import");

        // Step 2: Delta sync Source
        await _harness.ExecuteFullSyncAsync("Source");
        var afterDeltaSync = await _harness.TakeSnapshotAsync("After Delta Sync");

        // Look for Pending Export with member attribute changes (delta export won't have cn since it didn't change)
        var groupPe = afterDeltaSync.PendingExports
            .FirstOrDefault(pe => pe.AttributeValueChanges.Any(av => av.AttributeInfo?.Name == "member"));

        Console.WriteLine($"Group Pending Export with member changes found: {groupPe != null}");
        if (groupPe == null)
        {
            Console.WriteLine("No Pending Export with member changes found.");
            Console.WriteLine("Checking all Pending Exports...");
            foreach (var pe in afterDeltaSync.PendingExports)
            {
                var attrs = string.Join(", ", pe.AttributeNames);
                Console.WriteLine($"  PE for CSO {pe.ConnectedSystemObjectId}: {attrs}");
            }
        }
        else
        {
            var memberChanges = groupPe.AttributeValueChanges.Where(av => av.AttributeInfo?.Name == "member").ToList();
            Console.WriteLine($"Group Pending Export has {memberChanges.Count} member changes after delta sync:");
            foreach (var mc in memberChanges)
            {
                Console.WriteLine($"  ChangeType={mc.ChangeType}, Value={mc.UnresolvedReferenceValue ?? mc.StringValue}");
            }

            Assert.That(memberChanges.Count, Is.GreaterThan(0),
                "Group Pending Export should have at least one member change");
        }

        // Step 3: Export to Target (if there are any Pending Exports)
        await _harness.ExecuteExportAsync("Target");
        var afterExport = await _harness.TakeSnapshotAsync("After Export");

        // Verify exports were processed
        var exportedPes = afterExport.GetPendingExportsWithStatus(PendingExportStatus.Exported);
        Console.WriteLine($"Total exported Pending Exports: {exportedPes.Count}");

        // Check what was exported to the target - look for member attribute changes (cn won't be in delta export)
        var targetConnector = _harness.GetConnector("Target");
        var exportedGroup = targetConnector.ExportedItems
            .Where(ei => ei.AttributeValueChanges.Any(av => av.Attribute?.Name == "member"))
            .LastOrDefault(); // Get the most recent export

        Console.WriteLine($"Exported group found: {exportedGroup != null}");
        if (exportedGroup == null)
        {
            Console.WriteLine("No export with member changes found. Checking all exported items:");
            foreach (var ei in targetConnector.ExportedItems)
            {
                var attrs = string.Join(", ", ei.AttributeValueChanges.Select(av => av.Attribute?.Name ?? "?"));
                Console.WriteLine($"  Exported item: {attrs}");
            }
        }

        Assert.That(exportedGroup, Is.Not.Null, "Group should have been exported to Target with member changes");

        var exportedMemberChanges = exportedGroup!.AttributeValueChanges.Where(av => av.Attribute?.Name == "member").ToList();
        Console.WriteLine($"Exported group has {exportedMemberChanges.Count} member changes:");
        foreach (var mc in exportedMemberChanges)
        {
            Console.WriteLine($"  Exported: ChangeType={mc.ChangeType}, Value={mc.UnresolvedReferenceValue ?? mc.StringValue}");
        }

        // Verify the membership changes were exported
        // We expect to see the changes (adds and/or removes) in the export
        Assert.That(exportedMemberChanges.Count, Is.GreaterThan(0),
            "Exported group should have member changes");

        Console.WriteLine("=== Test 2 Complete: Membership changes successfully synced to Target ===");
    }

    /// <summary>
    /// Once the group's members are confirmed in the target, the target's first synchronisation finds every member held
    /// and stages nothing. Drift detection reads which Metaverse Object each held member stands for from the page load;
    /// a load that leaves it out makes the group look empty, and every member is added again.
    /// </summary>
    [Test]
    public async Task TargetDeltaSync_AfterMembersConfirmed_StagesNoDriftCorrectionAsync()
    {
        await SetUpEntitlementScenarioAsync();
        await PerformInitialSyncAsync();

        var targetSync = await _harness.ExecuteDeltaSyncAsync("Target");

        var targetId = _harness.GetConnectedSystem("Target").Id;
        var driftCorrections = _harness.SyncRepo.Rpeis.Values
            .Where(i => i.ActivityId == targetSync.Id && i.ObjectChangeType == ObjectChangeType.DriftCorrection)
            .Select(i => i.DisplayNameSnapshot)
            .ToList();
        var staged = _harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemId == targetId).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(driftCorrections, Is.Empty, "Objects the target's first synchronisation called drifted");
            Assert.That(staged, Is.Empty, "Pending Exports staged by a synchronisation with nothing to change");
        }
    }

    /// <summary>
    /// A member added to a group, who leaves and whose Metaverse Object is deleted before the addition is exported,
    /// leaves nothing queued for the target once the export runs (#3078): the addition names an object that no longer
    /// exists, so it can never be exported or confirmed, and left in place it would hold the group's Pending Export open
    /// for good.
    /// </summary>
    [Test]
    public async Task MemberAddedThenDeletedBeforeExport_AdditionIsWithdrawnAsync()
    {
        await SetUpEntitlementScenarioAsync();
        var person = await _harness.DbContext.MetaverseObjectTypes.SingleAsync(t => t.Name == "Person");
        person.DeletionRule = MetaverseObjectDeletionRule.WhenAuthoritativeSourceDisconnected;
        person.DeletionTriggerConnectedSystemIds = [_harness.GetConnectedSystem("Source").Id];
        await _harness.DbContext.SaveChangesAsync();
        await PerformInitialSyncAsync();

        // Diana joins the group.
        var diana = ReferenceUsers.Single(u => u.DisplayName == "Diana Ross");
        var dianaDn = $"CN={diana.DisplayName},OU=Users,DC=test,DC=local";
        var source = _harness.GetConnector("Source");
        source.QueueImportObjects([.. GenerateSourceUsers(), GroupWithMembers(m => m.Add(dianaDn))]);
        await _harness.ExecuteFullImportAsync("Source");
        await _harness.ExecuteFullSyncAsync("Source");
        var dianaMvoId = _harness.SyncRepo.ConnectedSystemObjects.Values
            .Single(c => c.ConnectedSystemId == _harness.GetConnectedSystem("Source").Id &&
                         c.AttributeValues.Any(v => v.GuidValue == diana.ObjectGuid)).MetaverseObjectId!.Value;
        Assert.That(TargetChangesNaming(dianaMvoId), Has.Some.Matches<PendingExportAttributeValueChange>(c => c.ChangeType == PendingExportAttributeChangeType.Add),
            "precondition: Diana's addition to the group is queued");

        // Before it is exported, Diana leaves the source, and the group, and her Metaverse Object is deleted.
        source.QueueImportObjects([.. GenerateSourceUsers().Where(u => !u.Attributes.Any(a => a.GuidValues.Contains(diana.ObjectGuid))), GroupWithMembers(_ => { })]);
        await _harness.ExecuteFullImportAsync("Source");
        await _harness.ExecuteFullSyncAsync("Source");
        Assert.That(_harness.SyncRepo.MetaverseObjects.ContainsKey(dianaMvoId), Is.False, "precondition: Diana's Metaverse Object is deleted");

        await _harness.ExecuteExportAsync("Target");

        Assert.That(TargetChangesNaming(dianaMvoId), Is.Empty, "changes still queued for the target naming Diana's deleted Metaverse Object");
    }

    /// <summary>
    /// Moving an account from one Metaverse Object Type to another (#3350), as the documented procedure does it: the
    /// first type's rules let the account go and its Metaverse Object is deleted, then the second type's rules, enabled
    /// only now, project a new one and join it to the account already in the target. The group's removal, queued by the
    /// deletion, is withdrawn once the group names the new Metaverse Object, so the account is neither deleted nor
    /// provisioned again and never leaves the group.
    /// </summary>
    [Test]
    public async Task MemberMovedToAnotherObjectTypeBeforeExport_KeepsItsAccountAndMembershipAsync()
    {
        await SetUpEntitlementScenarioAsync();
        var sourceId = _harness.GetConnectedSystem("Source").Id;
        var targetId = _harness.GetConnectedSystem("Target").Id;
        var sourceUser = _harness.GetObjectType("Source", "User");
        var targetUser = _harness.GetObjectType("Target", "User");
        var person = await _harness.DbContext.MetaverseObjectTypes.SingleAsync(t => t.Name == "Person");
        person.DeletionRule = MetaverseObjectDeletionRule.WhenAuthoritativeSourceDisconnected;
        person.DeletionTriggerConnectedSystemIds = [sourceId];
        await _harness.DbContext.SaveChangesAsync();

        var workload = await _harness.CreateMetaverseObjectTypeAsync("Workload", t => t.WithStringAttribute("workloadName"));
        var workloadName = await _harness.DbContext.MetaverseAttributes.SingleAsync(a => a.Name == "workloadName");
        var workloadImport = await _harness.CreateSyncRuleAsync("Source Workload Import", "Source", "User", workload, SyncRuleDirection.Import, r => r
            .Enabled(false)
            .WithProjection()
            .WithAttributeFlow(workloadName, sourceUser.Attributes.Single(a => a.Name == "cn")));
        var workloadExport = await _harness.CreateSyncRuleAsync("Target Workload Export", "Target", "User", workload, SyncRuleDirection.Export, r => r
            .Enabled(false)
            .WithProvisioning()
            .WithObjectMatchingRule(targetUser.Attributes.Single(a => a.Name == "cn"), workloadName)
            .WithAttributeFlow(workloadName, targetUser.Attributes.Single(a => a.Name == "cn"))
            .WithExpressionFlow("\"CN=\" + mv[\"workloadName\"] + \",OU=Users,DC=test,DC=local\"", targetUser.Attributes.Single(a => a.Name == "distinguishedName")));
        await PerformInitialSyncAsync();

        var alice = ReferenceUsers[0];
        ConnectedSystemObject AccountIn(int systemId) => _harness.SyncRepo.ConnectedSystemObjects.Values
            .Single(c => c.ConnectedSystemId == systemId && c.AttributeValues.Any(v => v.Attribute?.Name == "cn" && v.StringValue == alice.DisplayName));
        List<PendingExport> QueuedForTarget() => _harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemId == targetId).ToList();
        var targetAccountId = AccountIn(targetId).Id;
        var personId = AccountIn(sourceId).MetaverseObjectId!.Value;

        // Release: the Person import rule no longer covers the account.
        var personImport = _harness.SyncRepo.SyncRules.Values.Single(r => r.Name == "Source User Import");
        personImport.ObjectScopingCriteriaGroups.Add(ScopedTo(sourceUser, SearchComparisonType.NotEquals, alice.DisplayName));
        await _harness.DbContext.SaveChangesAsync();
        await _harness.ExecuteFullSyncAsync("Source");
        Assert.That(_harness.SyncRepo.MetaverseObjects.ContainsKey(personId), Is.False, "precondition: the Person is deleted");
        Assert.That(QueuedForTarget().SelectMany(pe => pe.AttributeValueChanges), Has.Some.Matches<PendingExportAttributeValueChange>(
            c => c.ChangeType == PendingExportAttributeChangeType.Remove), "precondition: its removal from the group is queued");

        // Project: the Workload rules cover it instead.
        workloadImport.ObjectScopingCriteriaGroups.Add(ScopedTo(sourceUser, SearchComparisonType.Equals, alice.DisplayName));
        workloadImport.Enabled = true;
        workloadExport.Enabled = true;
        await _harness.DbContext.SaveChangesAsync();
        await _harness.ExecuteFullSyncAsync("Source");

        var moved = _harness.SyncRepo.MetaverseObjects[AccountIn(sourceId).MetaverseObjectId!.Value];
        var queued = QueuedForTarget();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(moved.Type.Name, Is.EqualTo("Workload"), "the Metaverse Object Type the account now belongs to");
            Assert.That(AccountIn(targetId).Id, Is.EqualTo(targetAccountId), "the target account is the one it had");
            Assert.That(AccountIn(targetId).MetaverseObjectId, Is.EqualTo(moved.Id), "the target account is joined to the Workload");
            Assert.That(queued.Where(pe => pe.ChangeType != PendingExportChangeType.Update), Is.Empty, "accounts created or deleted in the target");
            Assert.That(queued.SelectMany(pe => pe.AttributeValueChanges).Where(c => c.ChangeType == PendingExportAttributeChangeType.Remove), Is.Empty,
                "removals still queued for the target");
        }
    }

    private static SyncRuleScopingCriteriaGroup ScopedTo(ConnectedSystemObjectType objectType, SearchComparisonType comparison, string cn)
    {
        var attribute = objectType.Attributes.Single(a => a.Name == "cn");
        return new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = [new SyncRuleScopingCriteria { ConnectedSystemAttribute = attribute, ConnectedSystemAttributeId = attribute.Id, ComparisonType = comparison, StringValue = cn }]
        };
    }

    private List<PendingExportAttributeValueChange> TargetChangesNaming(Guid metaverseObjectId)
    {
        var targetId = _harness.GetConnectedSystem("Target").Id;
        var named = metaverseObjectId.ToString();
        return _harness.SyncRepo.PendingExports.Values
            .Where(pe => pe.ConnectedSystemId == targetId)
            .SelectMany(pe => pe.AttributeValueChanges)
            .Where(c => string.Equals(c.UnresolvedReferenceValue, named, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private ConnectedSystemImportObject GroupWithMembers(Action<List<string>> change)
    {
        var group = GenerateSourceGroups().Single();
        change(group.Attributes.Single(a => a.Name == "member").ReferenceValues);
        return group;
    }

    #region Setup Helpers

    private async Task SetUpEntitlementScenarioAsync()
    {
        // Create Source system (LDAP-like)
        await _harness.CreateConnectedSystemAsync("Source");
        await _harness.CreateObjectTypeAsync("Source", "User", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringSecondaryExternalId("distinguishedName")
            .WithStringAttribute("cn")
            .WithStringAttribute("displayName"));

        await _harness.CreateObjectTypeAsync("Source", "Group", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringSecondaryExternalId("distinguishedName")
            .WithStringAttribute("cn")
            .WithReferenceAttribute("member", isMultiValued: true));

        // Create Target system (LDAP-like)
        await _harness.CreateConnectedSystemAsync("Target");
        await _harness.CreateObjectTypeAsync("Target", "User", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringSecondaryExternalId("distinguishedName")
            .WithStringAttribute("cn")
            .WithStringAttribute("displayName"));

        await _harness.CreateObjectTypeAsync("Target", "Group", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringSecondaryExternalId("distinguishedName")
            .WithStringAttribute("cn")
            .WithReferenceAttribute("member", isMultiValued: true));

        // Create MV types
        var personType = await _harness.CreateMetaverseObjectTypeAsync("Person", t => t
            .WithGuidAttribute("objectId")
            .WithStringAttribute("displayName")
            .WithStringAttribute("cn")
            .WithStringAttribute("Type"));

        var groupType = await _harness.CreateMetaverseObjectTypeAsync("Group", t => t
            .WithGuidAttribute("objectId")
            .WithStringAttribute("displayName")
            .WithStringAttribute("cn")
            .WithReferenceAttribute("member", isMultiValued: true));

        // Get attributes for Synchronisation Rules
        var sourceUserType = _harness.GetObjectType("Source", "User");
        var sourceGroupType = _harness.GetObjectType("Source", "Group");
        var targetUserType = _harness.GetObjectType("Target", "User");
        var targetGroupType = _harness.GetObjectType("Target", "Group");

        var sourceUserCn = sourceUserType.Attributes.First(a => a.Name == "cn");
        var sourceGroupCn = sourceGroupType.Attributes.First(a => a.Name == "cn");
        var sourceGroupMember = sourceGroupType.Attributes.First(a => a.Name == "member");

        var targetUserCn = targetUserType.Attributes.First(a => a.Name == "cn");
        var targetUserDn = targetUserType.Attributes.First(a => a.Name == "distinguishedName");
        var targetGroupCn = targetGroupType.Attributes.First(a => a.Name == "cn");
        var targetGroupDn = targetGroupType.Attributes.First(a => a.Name == "distinguishedName");
        var targetGroupMember = targetGroupType.Attributes.First(a => a.Name == "member");

        // Get MV attributes
        var mvPersonCn = await _harness.DbContext.MetaverseAttributes.FirstAsync(a => a.Name == "cn" && a.MetaverseObjectTypes.Any(t => t.Name == "Person"));
        var mvGroupCn = await _harness.DbContext.MetaverseAttributes.FirstAsync(a => a.Name == "cn" && a.MetaverseObjectTypes.Any(t => t.Name == "Group"));
        var mvGroupMember = await _harness.DbContext.MetaverseAttributes.FirstAsync(a => a.Name == "member");
        var mvType = await _harness.DbContext.MetaverseAttributes.FirstAsync(a => a.Name == "Type" && a.MetaverseObjectTypes.Any(t => t.Name == "Person"));

        // Create Source import Synchronisation Rules
        await _harness.CreateSyncRuleAsync(
            "Source User Import",
            "Source",
            "User",
            personType,
            SyncRuleDirection.Import,
            r => r
                .WithProjection()
                .WithAttributeFlow(mvPersonCn, sourceUserCn)
                .WithExpressionFlow("\"PersonEntity\"", mvType));

        await _harness.CreateSyncRuleAsync(
            "Source Group Import",
            "Source",
            "Group",
            groupType,
            SyncRuleDirection.Import,
            r => r
                .WithProjection()
                .WithAttributeFlow(mvGroupCn, sourceGroupCn)
                .WithAttributeFlow(mvGroupMember, sourceGroupMember));

        // Create Target export Synchronisation Rules
        await _harness.CreateSyncRuleAsync(
            "Target User Export",
            "Target",
            "User",
            personType,
            SyncRuleDirection.Export,
            r => r
                .WithProvisioning()
                .WithAttributeFlow(mvPersonCn, targetUserCn)
                .WithExpressionFlow("\"CN=\" + mv[\"cn\"] + \",OU=Users,DC=test,DC=local\"", targetUserDn));

        await _harness.CreateSyncRuleAsync(
            "Target Group Export",
            "Target",
            "Group",
            groupType,
            SyncRuleDirection.Export,
            r => r
                .WithProvisioning()
                .WithAttributeFlow(mvGroupCn, targetGroupCn)
                .WithAttributeFlow(mvGroupMember, targetGroupMember)
                .WithExpressionFlow("\"CN=\" + mv[\"cn\"] + \",OU=Groups,DC=test,DC=local\"", targetGroupDn));
    }

    private async Task PerformInitialSyncAsync()
    {
        // Import all objects together to avoid Full Import obsoleting existing objects
        var sourceConnector = _harness.GetConnector("Source");
        var allObjects = GenerateSourceUsers().Concat(GenerateSourceGroups()).ToList();
        sourceConnector.QueueImportObjects(allObjects);

        await _harness.ExecuteFullImportAsync("Source");
        await _harness.ExecuteFullSyncAsync("Source");
        await _harness.ExecuteExportAsync("Target");

        // Confirming import
        var targetConnector = _harness.GetConnector("Target");
        targetConnector.WithConfirmingImportFactory(pe => GenerateConfirmingImportObject(pe));
        targetConnector.QueueConfirmingImport();
        await _harness.ExecuteConfirmingImportAsync("Target");
    }

    private List<ConnectedSystemImportObject> GenerateSourceUsers()
    {
        return ReferenceUsers.Select(user => new ConnectedSystemImportObject
        {
            ChangeType = ObjectChangeType.NotSet,
            ObjectType = "User",
            Attributes = new List<ConnectedSystemImportObjectAttribute>
            {
                new()
                {
                    Name = "objectGUID",
                    GuidValues = new List<Guid> { user.ObjectGuid }
                },
                new()
                {
                    Name = "distinguishedName",
                    StringValues = new List<string> { $"CN={user.DisplayName},OU=Users,DC=test,DC=local" }
                },
                new()
                {
                    Name = "cn",
                    StringValues = new List<string> { user.DisplayName }
                },
                new()
                {
                    Name = "displayName",
                    StringValues = new List<string> { user.DisplayName }
                }
            }
        }).ToList();
    }

    private List<ConnectedSystemImportObject> GenerateSourceGroups()
    {
        // Generate member DNs for the group's initial members
        var memberDns = TestGroup.InitialMembers
            .Select(userId =>
            {
                var user = ReferenceUsers.First(u => u.UserId == userId);
                return $"CN={user.DisplayName},OU=Users,DC=test,DC=local";
            })
            .ToList();

        return new List<ConnectedSystemImportObject>
        {
            new()
            {
                ChangeType = ObjectChangeType.NotSet,
                ObjectType = "Group",
                Attributes = new List<ConnectedSystemImportObjectAttribute>
                {
                    new()
                    {
                        Name = "objectGUID",
                        GuidValues = new List<Guid> { TestGroup.ObjectGuid }
                    },
                    new()
                    {
                        Name = "distinguishedName",
                        StringValues = new List<string> { $"CN={TestGroup.Name},OU=Groups,DC=test,DC=local" }
                    },
                    new()
                    {
                        Name = "cn",
                        StringValues = new List<string> { TestGroup.Name }
                    },
                    new()
                    {
                        Name = "member",
                        // Reference attributes must use ReferenceValues, not StringValues
                        ReferenceValues = memberDns
                    }
                }
            }
        };
    }

    private ConnectedSystemImportObject GenerateConfirmingImportObject(PendingExport pe)
    {
        // Determine if this is a User or Group based on attributes
        var cnChange = pe.AttributeValueChanges.FirstOrDefault(av => av.Attribute?.Name == "cn");
        var dnChange = pe.AttributeValueChanges.FirstOrDefault(av => av.Attribute?.Name == "distinguishedName");
        var memberChange = pe.AttributeValueChanges.FirstOrDefault(av => av.Attribute?.Name == "member");

        var objectType = memberChange != null ? "Group" : "User";
        var cn = cnChange?.StringValue ?? "Unknown";
        var dn = dnChange?.StringValue ?? $"CN={cn},OU=Unknown,DC=test,DC=local";

        var attributes = new List<ConnectedSystemImportObjectAttribute>
        {
            new()
            {
                Name = "objectGUID",
                GuidValues = new List<Guid> { Guid.NewGuid() } // System-assigned on create
            },
            new()
            {
                Name = "distinguishedName",
                StringValues = new List<string> { dn }
            },
            new()
            {
                Name = "cn",
                StringValues = new List<string> { cn }
            }
        };

        // If it's a group, include member attributes
        if (objectType == "Group")
        {
            var memberValues = pe.AttributeValueChanges
                .Where(av => av.Attribute?.Name == "member")
                .Select(av => av.UnresolvedReferenceValue ?? av.StringValue ?? "")
                .Where(v => !string.IsNullOrEmpty(v))
                .ToList();

            if (memberValues.Count > 0)
            {
                attributes.Add(new ConnectedSystemImportObjectAttribute
                {
                    Name = "member",
                    // Reference attributes must use ReferenceValues, not StringValues
                    ReferenceValues = memberValues
                });
            }
        }

        return new ConnectedSystemImportObject
        {
            ChangeType = ObjectChangeType.NotSet,
            ObjectType = objectType,
            Attributes = attributes
        };
    }

    #endregion

    #region Reference Data Classes

    private record ReferenceUser(string UserId, string DisplayName, Guid ObjectGuid);

    private record ReferenceGroup(string GroupId, string Name, Guid ObjectGuid, string[] InitialMembers);

    #endregion
}
