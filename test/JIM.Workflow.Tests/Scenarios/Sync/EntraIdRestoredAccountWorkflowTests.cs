// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.TestGraphService;
using JIM.Workflow.Tests.Harness;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace JIM.Workflow.Tests.Scenarios.Sync;

/// <summary>
/// An account JIM manages in Microsoft Entra ID, deleted there and restored from its deleted items after JIM's
/// synchronisation has staged creating it again (#3220, #3318): the Microsoft Entra ID Connector as it ships, against the
/// simulated tenant, through JIM's own import, synchronisation and export. Scenario 036 proves the two orders a live
/// tenant can show without timing it: restored before JIM's next run (nothing is staged), and not restored (the account
/// is created again). This is the order between them.
/// </summary>
[TestFixture]
public class EntraIdRestoredAccountWorkflowTests
{
    private const string Source = "HR";
    private const string Target = "Entra ID";
    private const string Ada = "Ada";
    private const string Grace = "Grace";
    private const string Engineering = "Engineering";
    private const string UserPrincipalNameTaken = "Another object with the same value for property userPrincipalName already exists.";

    /// <summary>How the tenant's user accounts are matched to people.</summary>
    public enum Matching
    {
        /// <summary>No Object Matching Rule at all.</summary>
        None,

        /// <summary>Advanced mode, with the rule on the export Synchronisation Rule only: export matching, no import join.</summary>
        ExportRuleOnly,

        /// <summary>Simple mode, the product's default: the rule on the user Object Type serves the import join and export matching.</summary>
        SimpleMode,

        /// <summary>Advanced mode, with the rule on an import Synchronisation Rule for the tenant's users, which projects nothing.</summary>
        ImportRule
    }

    private WorkflowTestHarness _harness = null!;
    private MockGraphTenant _tenant = null!;
    private readonly Dictionary<string, Guid> _sourceIds = new();

    [SetUp]
    public void SetUp()
    {
        _harness = new WorkflowTestHarness();
        _tenant = new MockGraphTenant { RecordsWrites = true, LogsRequests = true };
        _sourceIds.Clear();
        foreach (var name in new[] { Ada, Grace, Engineering })
            _sourceIds[name] = Guid.NewGuid();
    }

    [TearDown]
    public void TearDown()
    {
        if (TestContext.CurrentContext.Result.Outcome.Status == NUnit.Framework.Interfaces.TestStatus.Failed)
        {
            Console.WriteLine("=== SNAPSHOT DIAGNOSTICS ===");
            _harness.PrintSnapshotSummaries();
            Console.WriteLine("=== GRAPH REQUESTS ===");
            foreach (var request in _tenant.RequestLog)
                Console.WriteLine($"{request.Method} {request.Path} -> {request.Status}");
        }

        _harness?.Dispose();
    }

    /// <summary>
    /// With a matching rule the import join consults (simple mode, or an import rule in advanced mode), JIM takes the
    /// restored account back (#3318). The first export after the restore is still refused: JIM has not imported the account
    /// yet. The import then reads it as a new object, and the synchronisation's join finds the person, whose object in the
    /// tenant is still waiting for a Create the tenant never accepted. That object no longer blocks the join: the restored
    /// account is joined in its place, the waiting object and its Create are removed, and the Activity records the
    /// replacement. Nothing is refused again, and the restored account is left exactly as it was restored, in its group.
    /// </summary>
    [TestCase(Matching.SimpleMode, TestName = "AccountRestoredAfterItsRecreationWasStaged_SimpleModeMatchingRule_TheRestoredAccountIsJoinedInPlaceOfTheObjectAwaitingItsCreate")]
    [TestCase(Matching.ImportRule, TestName = "AccountRestoredAfterItsRecreationWasStaged_ImportRuleMatchingRule_TheRestoredAccountIsJoinedInPlaceOfTheObjectAwaitingItsCreate")]
    public async Task AccountRestoredAfterItsRecreationWasStaged_JoinedBackAsync(Matching matching)
    {
        await SetUpAsync(matching);
        await ProvisionAsync();
        var adaId = UserId(Ada);
        var adaPerson = TargetCso(adaId).MetaverseObjectId;
        var (awaiting, create) = await DeleteAndStageRecreationAsync(adaId, adaPerson);

        // The administrator restores the account before JIM's next export, which is refused: JIM does not know of it yet.
        Assert.That(Send(HttpMethod.Post, $"directory/deletedItems/{adaId}/restore"), Is.EqualTo(200), "arrange: the account is restored");
        await _harness.ExecuteExportAsync(Target);
        AssertRefused(create.Id, attempts: 1, "the first export");

        // The import reads the restored account; the synchronisation joins it in place of the object awaiting its Create.
        await _harness.ExecuteDeltaImportAsync(Target);
        var synchronisation = await _harness.ExecuteDeltaSyncAsync(Target);
        var restored = TargetCso(adaId);
        var outcomes = ItemsOf(synchronisation, restored).SelectMany(item => item.SyncOutcomes).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restored.MetaverseObjectId, Is.EqualTo(adaPerson), "the restored account is joined to the person");
            Assert.That(restored.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Joined));
            Assert.That(_harness.SyncRepo.ConnectedSystemObjects.ContainsKey(awaiting.Id), Is.False, "the object awaiting its Create is removed");
            Assert.That(_harness.SyncRepo.PendingExports.ContainsKey(create.Id), Is.False, "and so is its Create");
            Assert.That(outcomes.Select(outcome => outcome.OutcomeType), Is.SupersetOf(new[]
            {
                ActivityRunProfileExecutionItemSyncOutcomeType.Joined,
                ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled
            }), "the Activity records the join and the object it took the place of");
            Assert.That(outcomes.Single(outcome => outcome.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled).ParentSyncOutcome?.OutcomeType,
                Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.Joined), "beneath the join");
        }

        // Nothing is refused again: a full round of export, import and synchronisation leaves nothing to send.
        await _harness.ExecuteExportAsync(Target);
        await _harness.ExecuteDeltaImportAsync(Target);
        await _harness.ExecuteDeltaSyncAsync(Target);
        await _harness.ExecuteExportAsync(Target);
        Assert.That(_harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemId == _harness.GetConnectedSystem(Target).Id),
            Is.Empty, "nothing is left to export: no refused Create, and no membership the group already holds");

        AssertRestoredAccountUnharmed(adaId);
    }

    /// <summary>
    /// CHARACTERISATION of a configuration that cannot take the account back, not of the defect #3318 fixed. With no
    /// matching rule, or in advanced mode with the rule on the export Synchronisation Rule only, the import join has no rule
    /// to consult, so the restored account is never joined: export matching runs only when a Metaverse Object has no object
    /// in the system yet, and this one has the object awaiting its Create. The Create is refused at every export until an
    /// administrator acts (adds the rule to an import rule, or uses simple mode). Nothing is lost meanwhile: the restored
    /// account is left exactly as it was restored, in its group, and no second account is made.
    /// </summary>
    [TestCase(Matching.None, TestName = "AccountRestoredAfterItsRecreationWasStaged_NoMatchingRule_CharacterisationTheCreateIsRefusedAtEveryExportAndTheAccountIsNeverTakenBack")]
    [TestCase(Matching.ExportRuleOnly, TestName = "AccountRestoredAfterItsRecreationWasStaged_AdvancedModeExportRuleMatchingRuleOnly_CharacterisationTheCreateIsRefusedAtEveryExportAndTheAccountIsNeverTakenBack")]
    public async Task AccountRestoredAfterItsRecreationWasStaged_NoImportJoinAsync(Matching matching)
    {
        await SetUpAsync(matching);
        await ProvisionAsync();
        var adaId = UserId(Ada);
        var adaPerson = TargetCso(adaId).MetaverseObjectId;
        var (awaiting, create) = await DeleteAndStageRecreationAsync(adaId, adaPerson);

        // The administrator restores the account before JIM's next export.
        Assert.That(Send(HttpMethod.Post, $"directory/deletedItems/{adaId}/restore"), Is.EqualTo(200), "arrange: the account is restored");

        await _harness.ExecuteExportAsync(Target);
        AssertRefused(create.Id, attempts: 1, "the first export");

        // The import reads the restored account as a new object, and nothing joins it to the person.
        await _harness.ExecuteDeltaImportAsync(Target);
        await _harness.ExecuteDeltaSyncAsync(Target);
        var restored = TargetCso(adaId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restored.Id, Is.Not.EqualTo(awaiting.Id), "the import reads the restored account as an object of its own");
            Assert.That(restored.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.NotJoined), "and with no rule for the import join, nothing joins it to the person");
            Assert.That(restored.MetaverseObjectId, Is.Null);
            Assert.That(_harness.SyncRepo.ConnectedSystemObjects[awaiting.Id].MetaverseObjectId, Is.EqualTo(adaPerson),
                "the person keeps the object awaiting its Create");
        }

        await _harness.ExecuteExportAsync(Target);
        AssertRefused(create.Id, attempts: 2, "the export after the restore was imported");

        // A full cycle changes nothing.
        await _harness.ExecuteFullImportAsync(Target);
        await _harness.ExecuteFullSyncAsync(Target);
        await _harness.ExecuteExportAsync(Target);
        AssertRefused(create.Id, attempts: 3, "the export after a Full Import and Full Synchronisation");
        Assert.That(TargetCso(adaId).JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.NotJoined), "the restored account is still not taken back");

        AssertRestoredAccountUnharmed(adaId);
    }

    #region Steps

    /// <summary>
    /// An administrator deletes the account; the next import reads the deletion, and the synchronisation stages creating
    /// the account again for the person, who is still in scope. Returns the object awaiting its Create, and the Create.
    /// </summary>
    private async Task<(ConnectedSystemObject Awaiting, PendingExport Create)> DeleteAndStageRecreationAsync(string adaId, Guid? adaPerson)
    {
        Assert.That(Send(HttpMethod.Delete, $"users/{adaId}"), Is.EqualTo(204), "arrange: the account is deleted");
        await _harness.ExecuteDeltaImportAsync(Target);
        await _harness.ExecuteDeltaSyncAsync(Target);
        var awaiting = _harness.SyncRepo.ConnectedSystemObjects.Values.Single(cso => cso.Status == ConnectedSystemObjectStatus.PendingProvisioning);
        var create = PendingExportsOf(awaiting.Id).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(awaiting.MetaverseObjectId, Is.EqualTo(adaPerson), "arrange: the person's object in Entra ID now awaits its Create");
            Assert.That((create.ChangeType, create.Status), Is.EqualTo((PendingExportChangeType.Create, PendingExportStatus.Pending)), "arrange: a Create is staged");
        }

        return (awaiting, create);
    }

    /// <summary>Nothing is lost: the restored account is as it was restored, still in its group, and there is no second one.</summary>
    private void AssertRestoredAccountUnharmed(string adaId)
    {
        var account = _tenant.User(adaId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_tenant.Users.Count(user => (string?)user["displayName"] == Ada), Is.EqualTo(1), "no second account is made");
            Assert.That(account, Is.Not.Null);
            Assert.That((string?)account!["displayName"], Is.EqualTo(Ada));
            Assert.That((string?)account["jobTitle"], Is.EqualTo("Analyst"));
            Assert.That((string?)account["userPrincipalName"], Is.EqualTo("Ada@contoso.com"));
            Assert.That(_tenant.Members[GroupId(Engineering)].Select(member => member.Id), Does.Contain(adaId),
                "the restored account is still in the group it was restored to");
        }
    }

    /// <summary>A request an administrator makes in the tenant, outside JIM, answered with its status.</summary>
    private int Send(HttpMethod method, string path)
    {
        using var request = new HttpRequestMessage(method, $"https://graph.microsoft.com/v1.0/{path}");
        if (method == HttpMethod.Post)
            request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        using var response = _tenant.Respond(request);
        return (int)response.StatusCode;
    }

    private string UserId(string name) => (string)_tenant.Users.Single(user => (string?)user["displayName"] == name)["id"]!;

    private string GroupId(string name) => (string)_tenant.Groups.Single(group => (string?)group["displayName"] == name)["id"]!;

    /// <summary>The Connected System Object JIM holds for a Graph object, by the id Graph gave it.</summary>
    private ConnectedSystemObject TargetCso(string graphId)
    {
        var target = _harness.GetConnectedSystem(Target);
        return _harness.SyncRepo.ConnectedSystemObjects.Values.Single(cso =>
            cso.ConnectedSystemId == target.Id &&
            cso.AttributeValues.Any(av => av.AttributeId == cso.ExternalIdAttributeId && av.StringValue == graphId));
    }

    private List<PendingExport> PendingExportsOf(Guid csoId) =>
        _harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == csoId).ToList();

    /// <summary>The execution items an Activity recorded for an object.</summary>
    private List<ActivityRunProfileExecutionItem> ItemsOf(Activity activity, ConnectedSystemObject cso) =>
        activity.RunProfileExecutionItems
            .Concat(_harness.SyncRepo.Rpeis.Values.Where(item => item.ActivityId == activity.Id))
            .Distinct()
            .Where(item => item.ConnectedSystemObjectId == cso.Id)
            .ToList();

    /// <summary>The Create is still the one staged, refused once more because the restored account holds the name.</summary>
    private void AssertRefused(Guid createId, int attempts, string when)
    {
        Assert.That(_harness.SyncRepo.PendingExports.ContainsKey(createId), Is.True, $"after {when}, the Create is still staged");
        var create = _harness.SyncRepo.PendingExports[createId];
        using (Assert.EnterMultipleScope())
        {
            Assert.That((create.ChangeType, create.Status), Is.EqualTo((PendingExportChangeType.Create, PendingExportStatus.Pending)),
                $"after {when}, it is a Create still to be sent");
            Assert.That(create.ErrorCount, Is.EqualTo(attempts), $"after {when}, refused {attempts} time(s)");
            Assert.That(create.LastErrorMessage, Does.Contain(UserPrincipalNameTaken), $"after {when}, because the restored account holds the user principal name");
        }
    }

    private static string SourceUserDn(string name) => $"CN={name},OU=Users,DC=source,DC=local";

    private async Task ImportAndSynchroniseSourceAsync()
    {
        var users = new[] { (Name: Ada, Title: "Analyst"), (Name: Grace, Title: "Engineer") }.Select(user => new ConnectedSystemImportObject
        {
            ChangeType = ObjectChangeType.NotSet,
            ObjectType = "User",
            Attributes =
            [
                new() { Name = "objectGUID", GuidValues = [_sourceIds[user.Name]] },
                new() { Name = "distinguishedName", StringValues = [SourceUserDn(user.Name)] },
                new() { Name = "cn", StringValues = [user.Name] },
                new() { Name = "title", StringValues = [user.Title] }
            ]
        });
        var group = new ConnectedSystemImportObject
        {
            ChangeType = ObjectChangeType.NotSet,
            ObjectType = "Group",
            Attributes =
            [
                new() { Name = "objectGUID", GuidValues = [_sourceIds[Engineering]] },
                new() { Name = "distinguishedName", StringValues = [$"CN={Engineering},OU=Groups,DC=source,DC=local"] },
                new() { Name = "cn", StringValues = [Engineering] },
                new() { Name = "member", ReferenceValues = [SourceUserDn(Ada), SourceUserDn(Grace)] }
            ]
        };

        _harness.GetConnector(Source).QueueImportObjects([.. users, group]);
        await _harness.ExecuteFullImportAsync(Source);
        await _harness.ExecuteFullSyncAsync(Source);
    }

    /// <summary>
    /// Brings the source's users and its group into the Metaverse and into Graph, and confirms them there: a reference to
    /// an object created in the same export goes out in a second pass, and the last Full Import leaves the delta links the
    /// next Delta Import reads from.
    /// </summary>
    private async Task ProvisionAsync()
    {
        await ImportAndSynchroniseSourceAsync();
        for (var pass = 0; pass < 2; pass++)
        {
            await _harness.ExecuteExportAsync(Target);
            await _harness.ExecuteFullImportAsync(Target);
            await _harness.ExecuteFullSyncAsync(Target);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_harness.SyncRepo.PendingExports.Values, Is.Empty, "arrange: provisioned and confirmed, with nothing left to export");
            Assert.That(_tenant.Members[GroupId(Engineering)].Select(member => member.Id), Is.EquivalentTo(new[] { UserId(Ada), UserId(Grace) }),
                "arrange: Graph holds the group with both members");
        }
    }

    #endregion

    #region Set-up

    /// <summary>
    /// A source of users and a group, provisioned to a Microsoft Entra ID tenant through the Connector, as in Scenario 036.
    /// The matching rule, where <paramref name="matching"/> gives one, matches an account whose mail nickname is the
    /// person's name, as an administrator would add so that JIM takes an account already in the tenant rather than
    /// creating another.
    /// </summary>
    private async Task SetUpAsync(Matching matching)
    {
        await _harness.CreateConnectedSystemAsync(Source);
        await _harness.CreateObjectTypeAsync(Source, "User", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringSecondaryExternalId("distinguishedName")
            .WithStringAttribute("cn")
            .WithStringAttribute("title"));
        await _harness.CreateObjectTypeAsync(Source, "Group", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringSecondaryExternalId("distinguishedName")
            .WithStringAttribute("cn")
            .WithReferenceAttribute("member", isMultiValued: true));

        await _harness.CreateConnectedSystemAsync(Target, new InProcessGraphConnector(_tenant), InProcessGraphConnector.SettingValues());
        await _harness.CreateObjectTypeAsync(Target, "user", t => t
            .WithStringExternalId("id")
            .WithStringAttribute("sourceOfAuthority")
            .WithStringAttribute("displayName")
            .WithStringAttribute("userPrincipalName")
            .WithStringAttribute("mailNickname")
            .WithStringAttribute("jobTitle"));
        await _harness.CreateObjectTypeAsync(Target, "group", t => t
            .WithStringExternalId("id")
            .WithStringAttribute("sourceOfAuthority")
            .WithStringAttribute("displayName")
            .WithStringAttribute("mailNickname")
            .WithReferenceAttribute("members", isMultiValued: true));

        var personType = await _harness.CreateMetaverseObjectTypeAsync("Person", t => t
            .WithStringAttribute("cn")
            .WithStringAttribute("title"));
        var groupType = await _harness.CreateMetaverseObjectTypeAsync("Group", t => t
            .WithStringAttribute("cn")
            .WithReferenceAttribute("member", isMultiValued: true));

        var sourceUser = _harness.GetObjectType(Source, "User");
        var sourceGroup = _harness.GetObjectType(Source, "Group");
        var targetUser = _harness.GetObjectType(Target, "user");
        var targetGroup = _harness.GetObjectType(Target, "group");
        var mvPersonCn = await MetaverseAttributeAsync("cn", "Person");
        var mvTitle = await MetaverseAttributeAsync("title", "Person");
        var mvGroupCn = await MetaverseAttributeAsync("cn", "Group");
        var mvMember = await MetaverseAttributeAsync("member", "Group");

        await _harness.CreateSyncRuleAsync("HR User Import", Source, "User", personType, SyncRuleDirection.Import, r => r
            .WithProjection()
            .WithAttributeFlow(mvPersonCn, Attribute(sourceUser, "cn"))
            .WithAttributeFlow(mvTitle, Attribute(sourceUser, "title")));
        await _harness.CreateSyncRuleAsync("HR Group Import", Source, "Group", groupType, SyncRuleDirection.Import, r => r
            .WithProjection()
            .WithAttributeFlow(mvGroupCn, Attribute(sourceGroup, "cn"))
            .WithAttributeFlow(mvMember, Attribute(sourceGroup, "member")));

        await _harness.CreateSyncRuleAsync("Entra ID User Export", Target, "user", personType, SyncRuleDirection.Export, r =>
        {
            r.WithProvisioning()
                .WithAttributeFlow(mvPersonCn, Attribute(targetUser, "displayName"))
                .WithAttributeFlow(mvPersonCn, Attribute(targetUser, "mailNickname"))
                .WithAttributeFlow(mvTitle, Attribute(targetUser, "jobTitle"))
                .WithExpressionFlow("mv[\"cn\"] + \"@contoso.com\"", Attribute(targetUser, "userPrincipalName"));
            if (matching == Matching.ExportRuleOnly)
                r.WithObjectMatchingRule(Attribute(targetUser, "mailNickname"), mvPersonCn);
        });
        await _harness.CreateSyncRuleAsync("Entra ID Group Export", Target, "group", groupType, SyncRuleDirection.Export, r => r
            .WithProvisioning()
            .WithAttributeFlow(mvGroupCn, Attribute(targetGroup, "displayName"))
            .WithAttributeFlow(mvGroupCn, Attribute(targetGroup, "mailNickname"))
            .WithAttributeFlow(mvMember, Attribute(targetGroup, "members")));

        switch (matching)
        {
            case Matching.SimpleMode:
                await _harness.AddSimpleModeObjectMatchingRuleAsync(Target, "user", personType, Attribute(targetUser, "mailNickname"), mvPersonCn);
                break;
            case Matching.ImportRule:
                // Joins the tenant's accounts and nothing more: it projects none, and flows nothing in.
                await _harness.CreateSyncRuleAsync("Entra ID User Join", Target, "user", personType, SyncRuleDirection.Import, r => r
                    .WithProjection(false)
                    .WithObjectMatchingRule(Attribute(targetUser, "mailNickname"), mvPersonCn));
                break;
        }
    }

    private static ConnectedSystemObjectTypeAttribute Attribute(ConnectedSystemObjectType objectType, string name) =>
        objectType.Attributes.First(a => a.Name == name);

    private Task<MetaverseAttribute> MetaverseAttributeAsync(string name, string objectTypeName) =>
        _harness.DbContext.MetaverseAttributes.FirstAsync(a => a.Name == name && a.MetaverseObjectTypes.Any(t => t.Name == objectTypeName));

    #endregion
}
