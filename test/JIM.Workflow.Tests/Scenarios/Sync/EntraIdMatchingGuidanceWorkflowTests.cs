// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text;
using System.Text.Json.Nodes;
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
/// The Object Matching Rules the Microsoft Entra ID Connector's scenario guidance recommends
/// (docs/connectors/jim-graph-connector-matching.md), proved through the Connector as it ships, against the simulated
/// tenant, through JIM's own import, synchronisation and export. Each recommendation the page makes is backed by a test
/// here, and each caveat it gives by a characterisation.
/// <list type="bullet">
/// <item><b>Scenario A</b>, Entra ID as a target where only a person's main account carries their employee ID:
/// <c>employeeId</c>, then <c>userPrincipalName</c>.</item>
/// <item><b>Scenario B</b>, Entra ID as a target where secondary accounts carry the person's employee ID too: Entra's
/// <c>id</c> (flowed into the Metaverse's Object Identifier by an import rule), then <c>userPrincipalName</c>, with Remove Contributed
/// Attributes On Obsoletion off on the user Object Type.</item>
/// <item><b>Scenario C</b>, Entra ID as the source of people: <c>id</c>, then <c>userPrincipalName</c>, with a deletion
/// grace period on the Metaverse Object Type.</item>
/// </list>
/// All in simple mode, the product's default, where the user Object Type's rules serve both the import join and export
/// matching.
/// </summary>
[TestFixture]
public class EntraIdMatchingGuidanceWorkflowTests
{
    private const string Source = "HR";
    private const string Target = "Entra ID";
    private const string Ada = "Ada";
    private const string Grace = "Grace";
    private const string AdaUpn = "Ada@contoso.com";
    private const string AdaEmployeeId = "E100";

    /// <summary>Which recommended configuration the tenant's user accounts are matched with.</summary>
    public enum Recommendation
    {
        /// <summary>Scenario A: <c>employeeId</c>, then <c>userPrincipalName</c>.</summary>
        EmployeeIdThenUpn,

        /// <summary>Scenario B: Entra's <c>id</c>, then <c>userPrincipalName</c>.</summary>
        EntraIdThenUpn
    }

    /// <summary>Which system an administrator connecting JIM to a tenant that already holds accounts reads first.</summary>
    public enum FirstRead
    {
        /// <summary>The tenant is imported first, so the person's provisioning finds the account by export matching.</summary>
        TenantFirst,

        /// <summary>HR is synchronised first, so the person's Create is staged, and the import join then finds the account.</summary>
        SourceFirst
    }

    private WorkflowTestHarness _harness = null!;
    private MockGraphTenant _tenant = null!;
    private readonly Dictionary<string, Guid> _sourceIds = new();
    private MetaverseAttribute _mvObjectIdentifier = null!;
    private MetaverseAttribute _mvCn = null!;

    [SetUp]
    public void SetUp()
    {
        _harness = new WorkflowTestHarness();
        _tenant = new MockGraphTenant { RecordsWrites = true, LogsRequests = true };
        _sourceIds.Clear();
        foreach (var name in new[] { Ada, Grace })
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

    #region Scenario A: employeeId, then userPrincipalName

    /// <summary>
    /// Scenario A, onboarding: the tenant already holds Ada's account, under a user principal name HR does not know, with
    /// her employee ID. Whichever system is read first, the account is matched by its employee ID and taken over: JIM
    /// updates it to the values it manages and creates no second account.
    /// </summary>
    [TestCase(FirstRead.TenantFirst)]
    [TestCase(FirstRead.SourceFirst)]
    public async Task ScenarioA_AnExistingAccountIsMatchedByItsEmployeeIdAsync(FirstRead firstRead)
    {
        await SetUpTargetAsync(Recommendation.EmployeeIdThenUpn, removeContributedAttributesOnObsoletion: true);
        _tenant.AddUser("ada-existing", "Ada Lovelace", user =>
        {
            user["userPrincipalName"] = "ada.lovelace@contoso.com";
            user["mailNickname"] = "ada.lovelace";
            user["employeeId"] = AdaEmployeeId;
        });

        await OnboardAsync(firstRead);

        var account = _tenant.User("ada-existing")!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PersonOf(TargetCso("ada-existing")), Is.EqualTo(Person(Ada).Id), "Ada's existing account is joined to her");
            Assert.That(_tenant.Users.Count(user => (string?)user["employeeId"] == AdaEmployeeId), Is.EqualTo(1), "no second account is made for her");
            Assert.That((string?)account["userPrincipalName"], Is.EqualTo(AdaUpn), "JIM updates the account to the user principal name it manages");
            Assert.That((string?)account["displayName"], Is.EqualTo(Ada));
            Assert.That(_tenant.Users.Count(user => (string?)user["displayName"] == Grace), Is.EqualTo(1), "Grace, with no account, gets one");
        }
    }

    /// <summary>
    /// The caveat that rules Scenario A out where secondary accounts carry the person's employee ID (#3327): Ada's
    /// administrator account holds her employee ID too. Export matching finds two accounts for her and stops, so she gets
    /// no account. The tenant's next synchronisation runs the import join, where each account finds exactly one person,
    /// Ada; it now looks from her side as export matching does, finds the other account, and joins neither, whichever it
    /// reaches first. Each account is reported naming the other, and nothing is projected or created for her. Run after
    /// run the same, until the administrator account no longer carries her employee ID: then her main account joins.
    /// </summary>
    [Test]
    public async Task ScenarioA_ASecondaryAccountWithTheSameEmployeeId_NeitherAccountIsJoinedAndEachIsReportedNamingTheOtherAsync()
    {
        await SetUpTargetAsync(Recommendation.EmployeeIdThenUpn, removeContributedAttributesOnObsoletion: true);
        AddAdaWithAdministratorAccount();

        await _harness.ExecuteFullImportAsync(Target);
        await _harness.ExecuteFullSyncAsync(Target);
        await ImportAndSynchroniseSourceAsync();
        var target = _harness.GetConnectedSystem(Target);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TargetCso("ada-main").MetaverseObjectId, Is.Null, "export matching joins neither account");
            Assert.That(TargetCso("ada-admin").MetaverseObjectId, Is.Null);
            Assert.That(_harness.SyncRepo.ConnectedSystemObjects.Values.Any(cso => cso.ConnectedSystemId == target.Id && cso.MetaverseObjectId == Person(Ada).Id),
                Is.False, "and stages no account for Ada");
        }

        // Twice: the outcome does not depend on which account a synchronisation reaches first, or on an earlier run.
        for (var run = 1; run <= 2; run++)
        {
            await _harness.ExecuteFullImportAsync(Target);
            var sync = await _harness.ExecuteFullSyncAsync(Target);
            var main = TargetCso("ada-main");
            var admin = TargetCso("ada-admin");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(main.MetaverseObjectId, Is.Null, $"run {run}: the import join joins neither account");
                Assert.That(admin.MetaverseObjectId, Is.Null, $"run {run}");
                AssertReportedSharing(sync, main, admin);
                AssertReportedSharing(sync, admin, main);
                Assert.That(_harness.SyncRepo.MetaverseObjects.Count, Is.EqualTo(2),
                    $"run {run}: nothing is projected for either account (Ada and Grace only)");
                Assert.That(_tenant.Users.Count(user => (string?)user["employeeId"] == AdaEmployeeId), Is.EqualTo(2), $"run {run}: no account is made for her");
            }
        }

        // The administrator account stops carrying her employee ID, as the guidance advises: her main account joins.
        _tenant.User("ada-admin")!.Remove("employeeId");
        await _harness.ExecuteFullImportAsync(Target);
        await _harness.ExecuteFullSyncAsync(Target);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PersonOf(TargetCso("ada-main")), Is.EqualTo(Person(Ada).Id), "with the shared value gone, Ada's main account joins her");
            Assert.That(TargetCso("ada-admin").MetaverseObjectId, Is.Null, "and her administrator account stays unjoined");
        }
    }

    /// <summary>The account's item in the synchronisation is an ambiguous match that names the other account.</summary>
    private void AssertReportedSharing(Activity sync, ConnectedSystemObject account, ConnectedSystemObject other)
    {
        var items = sync.RunProfileExecutionItems
            .Concat(_harness.SyncRepo.Rpeis.Values.Where(item => item.ActivityId == sync.Id))
            .Distinct()
            .Where(item => item.ConnectedSystemObjectId == account.Id)
            .ToList();
        var item = items.SingleOrDefault(i => i.ErrorType == ActivityRunProfileExecutionItemErrorType.AmbiguousMatch);
        Assert.That(item, Is.Not.Null, $"{account.Id}: reported as an ambiguous match");
        if (item == null)
            return;
        var candidates = item.MatchCandidates.Concat(_harness.SyncRepo.MatchCandidates.Where(candidate => candidate.ActivityRunProfileExecutionItemId == item.Id));
        Assert.That(candidates.Select(candidate => candidate.CandidateId).Distinct(), Is.EqualTo(new[] { other.Id }), "naming the other account");
        Assert.That(item.ErrorMessage, Does.Contain("not joined yet").And.Contain(AdaEmployeeId), "with the rule's value");
    }

    /// <summary>
    /// Scenario A, restore (#3318): Ada's account is deleted, JIM stages creating it again, and an administrator restores
    /// it before JIM's export. The Create is refused once; the next import and synchronisation join the restored account by
    /// its employee ID, in place of the object awaiting its Create.
    /// </summary>
    [Test]
    public async Task ScenarioA_ARestoredAccountIsTakenBackAsync()
    {
        await SetUpTargetAsync(Recommendation.EmployeeIdThenUpn, removeContributedAttributesOnObsoletion: true);
        await ProvisionAsync();
        var adaId = UserId(Ada);
        await DeleteAndStageRecreationAsync(adaId);

        Assert.That(Send(HttpMethod.Post, $"directory/deletedItems/{adaId}/restore"), Is.EqualTo(200), "arrange: the account is restored");
        await _harness.ExecuteExportAsync(Target);
        await _harness.ExecuteDeltaImportAsync(Target);
        await _harness.ExecuteDeltaSyncAsync(Target);

        AssertTakenBack(adaId, AdaUpn);
    }

    #endregion

    #region Scenario B: Entra's id, then userPrincipalName

    /// <summary>
    /// Scenario B, onboarding: the tenant holds Ada's main account and her administrator account, both carrying her employee
    /// ID. No person holds either account's id yet, so the first rule finds nothing and the user principal name decides:
    /// Ada's main account is joined, and the administrator account, whose user principal name no person holds, is left
    /// alone. The import rule then flows the main account's id into the Metaverse.
    /// </summary>
    [TestCase(FirstRead.TenantFirst)]
    [TestCase(FirstRead.SourceFirst)]
    public async Task ScenarioB_AnExistingAccountIsMatchedByItsUserPrincipalNameAndASecondaryAccountIsLeftAloneAsync(FirstRead firstRead)
    {
        await SetUpTargetAsync(Recommendation.EntraIdThenUpn, removeContributedAttributesOnObsoletion: false);
        AddAdaWithAdministratorAccount();

        await OnboardAsync(firstRead);
        // The id the join flowed in reaches the Metaverse with the synchronisation after the join.
        await _harness.ExecuteDeltaImportAsync(Target);
        await _harness.ExecuteDeltaSyncAsync(Target);

        var admin = _tenant.User("ada-admin")!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PersonOf(TargetCso("ada-main")), Is.EqualTo(Person(Ada).Id), "Ada's main account is joined to her by its user principal name");
            Assert.That(TargetCso("ada-admin").MetaverseObjectId, Is.Null, "her administrator account, with the same employee ID, is not");
            Assert.That(ValueOf(Person(Ada), _mvObjectIdentifier), Is.EqualTo("ada-main"), "the main account's id is in the Metaverse");
            Assert.That((string?)admin["userPrincipalName"], Is.EqualTo("adm-Ada@contoso.com"), "the administrator account is left exactly as it was");
            Assert.That((string?)admin["displayName"], Is.EqualTo("Ada (administrator)"));
            Assert.That(_tenant.Users.Count(user => (string?)user["employeeId"] == AdaEmployeeId), Is.EqualTo(2), "no account is made for Ada");
        }
    }

    /// <summary>
    /// Scenario B, restore with nothing changed (#3318): as in Scenario A, the Create is refused once and the restored
    /// account is joined in place of the object awaiting its Create.
    /// </summary>
    [Test]
    public async Task ScenarioB_ARestoredAccountIsTakenBackAsync()
    {
        await SetUpTargetAsync(Recommendation.EntraIdThenUpn, removeContributedAttributesOnObsoletion: false);
        await ProvisionAsync();
        var adaId = UserId(Ada);
        await DeleteAndStageRecreationAsync(adaId);

        Assert.That(Send(HttpMethod.Post, $"directory/deletedItems/{adaId}/restore"), Is.EqualTo(200), "arrange: the account is restored");
        await _harness.ExecuteExportAsync(Target);
        await _harness.ExecuteDeltaImportAsync(Target);
        await _harness.ExecuteDeltaSyncAsync(Target);

        AssertTakenBack(adaId, AdaUpn);
    }

    /// <summary>
    /// Scenario B, the case its first rule is for: Ada's account is deleted and JIM stages creating it again, and before
    /// JIM's export an administrator restores it under a new user principal name. The next import and synchronisation run
    /// first. No person holds the new user principal name, but Ada still holds the account's id, because Remove Contributed
    /// Attributes On Obsoletion is off: the id rule joins the restored account in place of the object awaiting its Create,
    /// which is never sent. JIM then sets the user principal name it manages back.
    /// </summary>
    [Test]
    public async Task ScenarioB_AnAccountRestoredUnderANewUserPrincipalNameIsTakenBackByItsIdAsync()
    {
        await SetUpTargetAsync(Recommendation.EntraIdThenUpn, removeContributedAttributesOnObsoletion: false);
        await ProvisionAsync();
        var adaId = UserId(Ada);
        await DeleteAndStageRecreationAsync(adaId);
        Assert.That(ValueOf(Person(Ada), _mvObjectIdentifier), Is.EqualTo(adaId), "arrange: with obsoletion removal off, Ada keeps the deleted account's id");

        RestoreUnderANewUserPrincipalName(adaId);
        await _harness.ExecuteDeltaImportAsync(Target);
        await _harness.ExecuteDeltaSyncAsync(Target);
        await _harness.ExecuteExportAsync(Target);

        AssertTakenBack(adaId, AdaUpn);
        Assert.That(_tenant.Users.Count(user => (string?)user["employeeId"] == AdaEmployeeId), Is.EqualTo(1), "no second account is made");
    }

    /// <summary>
    /// CHARACTERISATION of why Scenario B turns Remove Contributed Attributes On Obsoletion off: with it on, the default, the
    /// import that reads the deletion withdraws the account's id from the Metaverse. The account restored under a new user
    /// principal name then matches neither rule, and JIM's Create, under a user principal name nobody holds any more, is
    /// accepted: the tenant ends up with two accounts for Ada.
    /// </summary>
    [Test]
    public async Task ScenarioB_ObsoletionRemovalOn_CharacterisationAnAccountRestoredUnderANewUserPrincipalNameIsNotMatchedAndASecondAccountIsMadeAsync()
    {
        await SetUpTargetAsync(Recommendation.EntraIdThenUpn, removeContributedAttributesOnObsoletion: true);
        await ProvisionAsync();
        var adaId = UserId(Ada);
        await DeleteAndStageRecreationAsync(adaId);
        Assert.That(ValueOf(Person(Ada), _mvObjectIdentifier), Is.Null, "arrange: with obsoletion removal on, the deleted account's id is withdrawn");

        RestoreUnderANewUserPrincipalName(adaId);
        await _harness.ExecuteDeltaImportAsync(Target);
        await _harness.ExecuteDeltaSyncAsync(Target);
        await _harness.ExecuteExportAsync(Target);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TargetCso(adaId).MetaverseObjectId, Is.Null, "the restored account is not joined");
            Assert.That(_tenant.Users.Count(user => (string?)user["employeeId"] == AdaEmployeeId), Is.EqualTo(2), "and a second account is made for Ada");
        }
    }

    #endregion

    #region Scenario C: Entra ID as the source of people

    /// <summary>
    /// Scenario C: Entra ID is the source of people, projecting each account into the Metaverse, with a deletion grace period
    /// so that a deleted account's person waits rather than going at once. Ada's account is deleted and restored under a new
    /// user principal name. The grace period keeps the person and the account's id, so the id rule joins the restored account
    /// back to the same person instead of projecting another.
    /// </summary>
    [Test]
    public async Task ScenarioC_AnAccountRestoredUnderANewUserPrincipalNameRejoinsItsPersonByItsIdAsync()
    {
        await SetUpSourceAsync();
        _tenant.AddUser("ada-main", Ada, user => { user["userPrincipalName"] = AdaUpn; user["mailNickname"] = Ada; });
        _tenant.AddUser("grace-main", Grace, user => { user["userPrincipalName"] = "Grace@contoso.com"; user["mailNickname"] = Grace; });
        await _harness.ExecuteFullImportAsync(Target);
        await _harness.ExecuteFullSyncAsync(Target);
        var ada = PersonOf(TargetCso("ada-main"));
        Assert.That(ada, Is.Not.Null, "arrange: Ada's account projects a person");

        Assert.That(Send(HttpMethod.Delete, "users/ada-main"), Is.EqualTo(204), "arrange: the account is deleted");
        await _harness.ExecuteDeltaImportAsync(Target);
        await _harness.ExecuteDeltaSyncAsync(Target);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_harness.SyncRepo.MetaverseObjects.ContainsKey(ada!.Value), Is.True, "arrange: the grace period keeps the person");
            Assert.That(ValueOf(_harness.SyncRepo.MetaverseObjects[ada.Value], _mvObjectIdentifier), Is.EqualTo("ada-main"), "arrange: and the account's id");
        }

        RestoreUnderANewUserPrincipalName("ada-main");
        await _harness.ExecuteDeltaImportAsync(Target);
        await _harness.ExecuteDeltaSyncAsync(Target);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PersonOf(TargetCso("ada-main")), Is.EqualTo(ada), "the restored account rejoins the same person");
            Assert.That(_harness.SyncRepo.MetaverseObjects.Count, Is.EqualTo(2), "no person is projected for it");
        }
    }

    /// <summary>
    /// Scenario C: the user principal name rule joins an account to a person another Connected System already brought into
    /// the Metaverse. HR projects Ada first; the tenant's account for her has no id any person holds, so the first rule finds
    /// nothing, and the user principal name joins it to her instead of projecting a second person.
    /// </summary>
    [Test]
    public async Task ScenarioC_AnAccountJoinsAPersonAnotherSystemProjectedByItsUserPrincipalNameAsync()
    {
        await SetUpSourceAsync(withHr: true);
        await ImportAndSynchroniseSourceAsync();
        _tenant.AddUser("ada-main", Ada, user => { user["userPrincipalName"] = AdaUpn; user["mailNickname"] = Ada; });

        await _harness.ExecuteFullImportAsync(Target);
        await _harness.ExecuteFullSyncAsync(Target);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PersonOf(TargetCso("ada-main")), Is.EqualTo(Person(Ada).Id), "the account joins the person HR projected");
            Assert.That(_harness.SyncRepo.MetaverseObjects.Count, Is.EqualTo(2), "no second person is projected for Ada");
        }
    }

    #endregion

    #region Steps

    /// <summary>Ada's main account and her administrator account, both carrying her employee ID.</summary>
    private void AddAdaWithAdministratorAccount()
    {
        _tenant.AddUser("ada-main", Ada, user =>
        {
            user["userPrincipalName"] = AdaUpn;
            user["mailNickname"] = Ada;
            user["jobTitle"] = "Analyst";
            user["employeeId"] = AdaEmployeeId;
        });
        _tenant.AddUser("ada-admin", "Ada (administrator)", user =>
        {
            user["userPrincipalName"] = "adm-Ada@contoso.com";
            user["mailNickname"] = "adm-Ada";
            user["employeeId"] = AdaEmployeeId;
        });
    }

    /// <summary>Connects JIM to a tenant that already holds accounts, reading the tenant or HR first, then exports.</summary>
    private async Task OnboardAsync(FirstRead firstRead)
    {
        if (firstRead == FirstRead.TenantFirst)
        {
            await _harness.ExecuteFullImportAsync(Target);
            await _harness.ExecuteFullSyncAsync(Target);
            await ImportAndSynchroniseSourceAsync();
        }
        else
        {
            await ImportAndSynchroniseSourceAsync();
            await _harness.ExecuteFullImportAsync(Target);
            await _harness.ExecuteFullSyncAsync(Target);
        }

        await _harness.ExecuteExportAsync(Target);
        await _harness.ExecuteFullImportAsync(Target);
        await _harness.ExecuteFullSyncAsync(Target);
    }

    /// <summary>Provisions HR's people to the tenant and confirms them, leaving the delta links the next Delta Import reads from.</summary>
    private async Task ProvisionAsync()
    {
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        await _harness.ExecuteFullImportAsync(Target);
        await _harness.ExecuteFullSyncAsync(Target);
        Assert.That(_harness.SyncRepo.PendingExports.Values, Is.Empty, "arrange: provisioned and confirmed, with nothing left to export");
    }

    /// <summary>An administrator deletes Ada's account; the next import reads the deletion, and the synchronisation stages creating it again.</summary>
    private async Task DeleteAndStageRecreationAsync(string adaId)
    {
        Assert.That(Send(HttpMethod.Delete, $"users/{adaId}"), Is.EqualTo(204), "arrange: the account is deleted");
        await _harness.ExecuteDeltaImportAsync(Target);
        await _harness.ExecuteDeltaSyncAsync(Target);
        var awaiting = _harness.SyncRepo.ConnectedSystemObjects.Values.Single(cso => cso.Status == ConnectedSystemObjectStatus.PendingProvisioning);
        Assert.That(_harness.SyncRepo.PendingExports.Values.Single(pe => pe.ConnectedSystemObjectId == awaiting.Id).ChangeType,
            Is.EqualTo(PendingExportChangeType.Create), "arrange: a Create is staged for Ada");
    }

    /// <summary>An administrator restores the account and gives it a new user principal name, as after a rename.</summary>
    private void RestoreUnderANewUserPrincipalName(string id)
    {
        Assert.That(Send(HttpMethod.Post, $"directory/deletedItems/{id}/restore"), Is.EqualTo(200), "arrange: the account is restored");
        Assert.That(Send(HttpMethod.Patch, $"users/{id}", new JsonObject { ["userPrincipalName"] = "ada.renamed@contoso.com" }), Is.EqualTo(204),
            "arrange: and given a new user principal name");
    }

    /// <summary>The restored account is joined to Ada, the object that awaited its Create is gone, and nothing is refused.</summary>
    private void AssertTakenBack(string adaId, string userPrincipalName)
    {
        var target = _harness.GetConnectedSystem(Target);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PersonOf(TargetCso(adaId)), Is.EqualTo(Person(Ada).Id), "the restored account is joined to Ada");
            Assert.That(_harness.SyncRepo.ConnectedSystemObjects.Values.Any(cso =>
                cso.ConnectedSystemId == target.Id && cso.Status == ConnectedSystemObjectStatus.PendingProvisioning), Is.False,
                "the object that awaited its Create is gone");
            Assert.That(_harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemId == target.Id && pe.ChangeType == PendingExportChangeType.Create),
                Is.Empty, "and so is its Create");
            Assert.That(_tenant.Users.Count(user => (string?)user["displayName"] == Ada), Is.EqualTo(1), "no second account is made");
        }
    }

    /// <summary>A request an administrator makes in the tenant, outside JIM, answered with its status.</summary>
    private int Send(HttpMethod method, string path, JsonObject? body = null)
    {
        using var request = new HttpRequestMessage(method, $"https://graph.microsoft.com/v1.0/{path}");
        if (method != HttpMethod.Delete)
            request.Content = new StringContent((body ?? new JsonObject()).ToJsonString(), Encoding.UTF8, "application/json");
        using var response = _tenant.Respond(request);
        return (int)response.StatusCode;
    }

    private string UserId(string name) => (string)_tenant.Users.Single(user => (string?)user["displayName"] == name)["id"]!;

    /// <summary>The Connected System Object JIM holds for a Graph object, by the id Graph gave it.</summary>
    private ConnectedSystemObject TargetCso(string graphId)
    {
        var target = _harness.GetConnectedSystem(Target);
        return _harness.SyncRepo.ConnectedSystemObjects.Values.Single(cso =>
            cso.ConnectedSystemId == target.Id &&
            cso.AttributeValues.Any(av => av.AttributeId == cso.ExternalIdAttributeId && av.StringValue == graphId));
    }

    private static Guid? PersonOf(ConnectedSystemObject cso) => cso.MetaverseObjectId;

    private MetaverseObject Person(string name) =>
        _harness.SyncRepo.MetaverseObjects.Values.Single(mvo => mvo.AttributeValues.Any(av => av.AttributeId == _mvCn.Id && av.StringValue == name));

    private static string? ValueOf(MetaverseObject mvo, MetaverseAttribute attribute) =>
        mvo.AttributeValues.FirstOrDefault(av => av.AttributeId == attribute.Id)?.StringValue;

    private static string SourceUserDn(string name) => $"CN={name},OU=Users,DC=source,DC=local";

    private async Task ImportAndSynchroniseSourceAsync()
    {
        var people = new[] { (Name: Ada, Title: "Analyst", EmployeeId: AdaEmployeeId), (Name: Grace, Title: "Engineer", EmployeeId: "E200") };
        _harness.GetConnector(Source).QueueImportObjects(people.Select(person => new ConnectedSystemImportObject
        {
            ChangeType = ObjectChangeType.NotSet,
            ObjectType = "User",
            Attributes =
            [
                new() { Name = "objectGUID", GuidValues = [_sourceIds[person.Name]] },
                new() { Name = "distinguishedName", StringValues = [SourceUserDn(person.Name)] },
                new() { Name = "cn", StringValues = [person.Name] },
                new() { Name = "title", StringValues = [person.Title] },
                new() { Name = "employeeId", StringValues = [person.EmployeeId] },
                new() { Name = "upn", StringValues = [$"{person.Name}@contoso.com"] }
            ]
        }).ToList());
        await _harness.ExecuteFullImportAsync(Source);
        await _harness.ExecuteFullSyncAsync(Source);
    }

    #endregion

    #region Set-up

    /// <summary>The tenant's user Object Type, as the Connector offers it.</summary>
    private async Task<ConnectedSystemObjectType> CreateTenantUserTypeAsync()
    {
        await _harness.CreateConnectedSystemAsync(Target, new InProcessGraphConnector(_tenant), InProcessGraphConnector.SettingValues());
        return await _harness.CreateObjectTypeAsync(Target, "user", t => t
            .WithStringExternalId("id")
            .WithStringAttribute("sourceOfAuthority")
            .WithStringAttribute("displayName")
            .WithStringAttribute("userPrincipalName")
            .WithStringAttribute("mailNickname")
            .WithStringAttribute("jobTitle")
            .WithStringAttribute("employeeId"));
    }

    /// <summary>
    /// Scenarios A and B: HR is the source of people, each provisioned to the tenant with the user principal name the
    /// Metaverse holds and their employee ID, and the tenant's accounts matched as <paramref name="recommendation"/> says.
    /// </summary>
    private async Task SetUpTargetAsync(Recommendation recommendation, bool removeContributedAttributesOnObsoletion)
    {
        await _harness.CreateConnectedSystemAsync(Source);
        await _harness.CreateObjectTypeAsync(Source, "User", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringSecondaryExternalId("distinguishedName")
            .WithStringAttribute("cn")
            .WithStringAttribute("title")
            .WithStringAttribute("employeeId")
            .WithStringAttribute("upn"));
        var targetUser = await CreateTenantUserTypeAsync();

        var personType = await _harness.CreateMetaverseObjectTypeAsync("Person", t => t
            .WithStringAttribute("cn")
            .WithStringAttribute("title")
            .WithStringAttribute("Employee ID")
            .WithStringAttribute("User Principal Name")
            .WithStringAttribute("Object Identifier"));
        var sourceUser = _harness.GetObjectType(Source, "User");
        var mvCn = _mvCn = await MetaverseAttributeAsync("cn");
        var mvTitle = await MetaverseAttributeAsync("title");
        var mvEmployeeId = await MetaverseAttributeAsync("Employee ID");
        var mvUpn = await MetaverseAttributeAsync("User Principal Name");
        _mvObjectIdentifier = await MetaverseAttributeAsync("Object Identifier");

        await _harness.CreateSyncRuleAsync("HR User Import", Source, "User", personType, SyncRuleDirection.Import, r => r
            .WithProjection()
            .WithAttributeFlow(mvCn, Attribute(sourceUser, "cn"))
            .WithAttributeFlow(mvTitle, Attribute(sourceUser, "title"))
            .WithAttributeFlow(mvEmployeeId, Attribute(sourceUser, "employeeId"))
            .WithAttributeFlow(mvUpn, Attribute(sourceUser, "upn")));
        await _harness.CreateSyncRuleAsync("Entra ID User Export", Target, "user", personType, SyncRuleDirection.Export, r => r
            .WithProvisioning()
            .WithAttributeFlow(mvCn, Attribute(targetUser, "displayName"))
            .WithAttributeFlow(mvCn, Attribute(targetUser, "mailNickname"))
            .WithAttributeFlow(mvTitle, Attribute(targetUser, "jobTitle"))
            .WithAttributeFlow(mvUpn, Attribute(targetUser, "userPrincipalName"))
            .WithAttributeFlow(mvEmployeeId, Attribute(targetUser, "employeeId")));

        if (recommendation == Recommendation.EmployeeIdThenUpn)
        {
            await _harness.AddSimpleModeObjectMatchingRuleAsync(Target, "user", personType, Attribute(targetUser, "employeeId"), mvEmployeeId);
        }
        else
        {
            // The account's id reaches the Metaverse through an import rule that flows it in and projects nothing.
            await _harness.CreateSyncRuleAsync("Entra ID User Anchor", Target, "user", personType, SyncRuleDirection.Import, r => r
                .WithProjection(false)
                .WithAttributeFlow(_mvObjectIdentifier, Attribute(targetUser, "id")));
            await _harness.AddSimpleModeObjectMatchingRuleAsync(Target, "user", personType, Attribute(targetUser, "id"), _mvObjectIdentifier);
        }

        await _harness.AddSimpleModeObjectMatchingRuleAsync(Target, "user", personType, Attribute(targetUser, "userPrincipalName"), mvUpn);
        targetUser.RemoveContributedAttributesOnObsoletion = removeContributedAttributesOnObsoletion;
        await _harness.DbContext.SaveChangesAsync();
    }

    /// <summary>
    /// Scenario C: the tenant is the source of people. Each account projects a person, with its id and user principal name,
    /// matched by id, then user principal name, and a deletion grace period on the person type. With <paramref name="withHr"/>, HR
    /// projects people too, under the same user principal names.
    /// </summary>
    private async Task SetUpSourceAsync(bool withHr = false)
    {
        if (withHr)
        {
            await _harness.CreateConnectedSystemAsync(Source);
            await _harness.CreateObjectTypeAsync(Source, "User", t => t
                .WithGuidExternalId("objectGUID")
                .WithStringSecondaryExternalId("distinguishedName")
                .WithStringAttribute("cn")
                .WithStringAttribute("title")
                .WithStringAttribute("employeeId")
                .WithStringAttribute("upn"));
        }

        var tenantUser = await CreateTenantUserTypeAsync();
        var personType = await _harness.CreateMetaverseObjectTypeAsync("Person", t => t
            .WithStringAttribute("cn")
            .WithStringAttribute("User Principal Name")
            .WithStringAttribute("Object Identifier"));
        personType.DeletionGracePeriod = TimeSpan.FromDays(7);
        var mvCn = _mvCn = await MetaverseAttributeAsync("cn");
        var mvUpn = await MetaverseAttributeAsync("User Principal Name");
        _mvObjectIdentifier = await MetaverseAttributeAsync("Object Identifier");

        if (withHr)
        {
            // Another Connected System that brings people into the Metaverse, under the same user principal names.
            var sourceUser = _harness.GetObjectType(Source, "User");
            await _harness.CreateSyncRuleAsync("HR User Import", Source, "User", personType, SyncRuleDirection.Import, r => r
                .WithProjection()
                .WithAttributeFlow(mvCn, Attribute(sourceUser, "cn"))
                .WithAttributeFlow(mvUpn, Attribute(sourceUser, "upn")));
        }

        await _harness.CreateSyncRuleAsync("Entra ID User Import", Target, "user", personType, SyncRuleDirection.Import, r => r
            .WithProjection()
            .WithAttributeFlow(mvCn, Attribute(tenantUser, "displayName"))
            .WithAttributeFlow(mvUpn, Attribute(tenantUser, "userPrincipalName"))
            .WithAttributeFlow(_mvObjectIdentifier, Attribute(tenantUser, "id")));
        await _harness.AddSimpleModeObjectMatchingRuleAsync(Target, "user", personType, Attribute(tenantUser, "id"), _mvObjectIdentifier);
        await _harness.AddSimpleModeObjectMatchingRuleAsync(Target, "user", personType, Attribute(tenantUser, "userPrincipalName"), mvUpn);
        await _harness.DbContext.SaveChangesAsync();
    }

    private static ConnectedSystemObjectTypeAttribute Attribute(ConnectedSystemObjectType objectType, string name) =>
        objectType.Attributes.First(a => a.Name == name);

    private Task<MetaverseAttribute> MetaverseAttributeAsync(string name) =>
        _harness.DbContext.MetaverseAttributes.FirstAsync(a => a.Name == name && a.MetaverseObjectTypes.Any(t => t.Name == "Person"));

    #endregion
}
