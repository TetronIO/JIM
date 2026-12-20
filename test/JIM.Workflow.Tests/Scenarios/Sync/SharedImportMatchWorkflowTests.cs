// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Workflow.Tests.Harness;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace JIM.Workflow.Tests.Scenarios.Sync;

/// <summary>
/// An import join looks from the Metaverse Object's side too, as export matching does (#3327): where another unjoined
/// object of the same Connected System also matches the Metaverse Object on the same rule, neither is joined, whichever
/// the synchronisation reaches first. Each is an AmbiguousMatch naming the other, and neither projects. An object that
/// could never take the identity (joined to another Metaverse Object, obsolete, out of scope) does not count, and an
/// existing join keeps the refusal it always had.
/// </summary>
[TestFixture]
public class SharedImportMatchWorkflowTests
{
    private const string Hr = "HR";
    private const string Ad = "AD";

    private WorkflowTestHarness _harness = null!;

    public enum Mode
    {
        /// <summary>Object Matching Rules on the AD import Synchronisation Rule.</summary>
        Advanced,

        /// <summary>Object Matching Rules on the AD Object Type.</summary>
        Simple
    }

    [SetUp]
    public void SetUp() => _harness = new WorkflowTestHarness();

    [TearDown]
    public void TearDown() => _harness?.Dispose();

    /// <summary>
    /// Two unjoined accounts carry one person's employee ID: neither joins, on one page or across pages, and each names the
    /// other. Removing the value from one, then a Full Synchronisation, joins the other.
    /// </summary>
    [TestCase(Mode.Advanced, 0)]
    [TestCase(Mode.Simple, 0)]
    [TestCase(Mode.Advanced, 1)]
    [TestCase(Mode.Simple, 1)]
    public async Task TwoUnjoinedAccountsMatchOnePerson_NeitherJoinsAndEachNamesTheOtherAsync(Mode mode, int pageSize)
    {
        if (pageSize > 0)
            await SetSyncPageSizeAsync(pageSize);
        await SetUpAsync(mode);
        await ImportPeopleAsync(("Ada", "E1"));

        _harness.GetConnector(Ad).QueueImportObjects([Account("ada", "E1"), Account("ada-admin", "E1")]);
        await _harness.ExecuteFullImportAsync(Ad);
        var sync = await _harness.ExecuteFullSyncAsync(Ad);

        var main = Cso("ada");
        var admin = Cso("ada-admin");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(main.MetaverseObjectId, Is.Null, "the main account is not joined");
            Assert.That(admin.MetaverseObjectId, Is.Null, "nor is the administrator account");
            Assert.That(_harness.SyncRepo.MetaverseObjects, Has.Count.EqualTo(1), "neither projects");
            AssertReportedSharing(sync, main, admin);
            AssertReportedSharing(sync, admin, main);
        }

        // The administrator account no longer carries the employee ID: the main account joins Ada.
        _harness.GetConnector(Ad).QueueImportObjects([Account("ada", "E1", main.ExternalIdAttributeValue!.GuidValue), Account("ada-admin", null, admin.ExternalIdAttributeValue!.GuidValue)]);
        await _harness.ExecuteFullImportAsync(Ad);
        await _harness.ExecuteFullSyncAsync(Ad);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Cso("ada").MetaverseObjectId, Is.EqualTo(Person("Ada").Id), "the main account joins Ada");
            Assert.That(Cso("ada-admin").MetaverseObjectId, Is.Null, "the administrator account stays unjoined");
        }
    }

    /// <summary>
    /// The other account is out of scope for the import join, so it could never take the identity: the account in scope
    /// joins. In advanced mode it is the matching rule's scope that counts; in simple mode, every import rule's.
    /// </summary>
    [TestCase(Mode.Advanced)]
    [TestCase(Mode.Simple)]
    public async Task TheOtherAccountIsOutOfScope_TheAccountInScopeJoinsAsync(Mode mode)
    {
        await SetUpAsync(mode, scopedToUk: true);
        await ImportPeopleAsync(("Ada", "E1"));

        _harness.GetConnector(Ad).QueueImportObjects([Account("ada", "E1", region: "UK"), Account("ada-fr", "E1", region: "FR")]);
        await _harness.ExecuteFullImportAsync(Ad);
        var sync = await _harness.ExecuteFullSyncAsync(Ad);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Cso("ada").MetaverseObjectId, Is.EqualTo(Person("Ada").Id), "the account in scope joins");
            Assert.That(Cso("ada-fr").MetaverseObjectId, Is.Null);
            Assert.That(ErrorsOf(sync), Does.Not.Contain(ActivityRunProfileExecutionItemErrorType.AmbiguousMatch));
        }
    }

    /// <summary>
    /// An account that arrives after the person's account joined keeps the refusal it always had: Could Not Join Due To
    /// Existing Join, and the existing join is kept.
    /// </summary>
    [TestCase(Mode.Advanced)]
    [TestCase(Mode.Simple)]
    public async Task AnAccountArrivesAfterThePersonsAccountJoined_IsRefusedAsBeforeAsync(Mode mode)
    {
        await SetUpAsync(mode);
        await ImportPeopleAsync(("Ada", "E1"));

        _harness.GetConnector(Ad).QueueImportObjects([Account("ada", "E1")]);
        await _harness.ExecuteFullImportAsync(Ad);
        await _harness.ExecuteFullSyncAsync(Ad);
        var main = Cso("ada");
        Assert.That(main.MetaverseObjectId, Is.EqualTo(Person("Ada").Id), "precondition: the main account joined");

        _harness.GetConnector(Ad).QueueImportObjects([Account("ada", "E1", main.ExternalIdAttributeValue!.GuidValue), Account("ada-admin", "E1")]);
        await _harness.ExecuteFullImportAsync(Ad);
        var sync = await _harness.ExecuteFullSyncAsync(Ad);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Cso("ada").MetaverseObjectId, Is.EqualTo(Person("Ada").Id), "the main account stays joined");
            Assert.That(Cso("ada-admin").MetaverseObjectId, Is.Null);
            Assert.That(ErrorOf(sync, Cso("ada-admin")), Is.EqualTo(ActivityRunProfileExecutionItemErrorType.CouldNotJoinDueToExistingJoin));
        }
    }

    /// <summary>
    /// The other account carries the person's employee ID but is joined to someone else: it could never take the identity,
    /// so the new account joins.
    /// </summary>
    [TestCase(Mode.Advanced)]
    [TestCase(Mode.Simple)]
    public async Task TheOtherAccountIsJoinedToAnotherPerson_TheNewAccountJoinsAsync(Mode mode)
    {
        await SetUpAsync(mode);
        await ImportPeopleAsync(("Ada", "E1"), ("Bob", "E2"));

        _harness.GetConnector(Ad).QueueImportObjects([Account("bob", "E2")]);
        await _harness.ExecuteFullImportAsync(Ad);
        await _harness.ExecuteFullSyncAsync(Ad);
        var bob = Cso("bob");
        Assert.That(bob.MetaverseObjectId, Is.EqualTo(Person("Bob").Id), "precondition: Bob's account joined Bob");

        _harness.GetConnector(Ad).QueueImportObjects([Account("bob", "E1", bob.ExternalIdAttributeValue!.GuidValue), Account("ada", "E1")]);
        await _harness.ExecuteFullImportAsync(Ad);
        var sync = await _harness.ExecuteFullSyncAsync(Ad);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Cso("ada").MetaverseObjectId, Is.EqualTo(Person("Ada").Id), "the new account joins Ada");
            Assert.That(Cso("bob").MetaverseObjectId, Is.EqualTo(Person("Bob").Id), "Bob's account stays joined to Bob");
            Assert.That(ErrorsOf(sync), Does.Not.Contain(ActivityRunProfileExecutionItemErrorType.AmbiguousMatch));
        }
    }

    /// <summary>
    /// Two accounts shared the person's employee ID, so neither joined; the administrator account is then deleted from the
    /// directory. Obsolete, it could never take the identity, so the main account joins.
    /// </summary>
    [TestCase(Mode.Advanced)]
    [TestCase(Mode.Simple)]
    public async Task TheOtherAccountIsDeleted_TheRemainingAccountJoinsAsync(Mode mode)
    {
        await SetUpAsync(mode);
        await ImportPeopleAsync(("Ada", "E1"));

        _harness.GetConnector(Ad).QueueImportObjects([Account("ada", "E1"), Account("ada-admin", "E1")]);
        await _harness.ExecuteFullImportAsync(Ad);
        await _harness.ExecuteFullSyncAsync(Ad);
        var main = Cso("ada");
        Assert.That(main.MetaverseObjectId, Is.Null, "precondition: the shared match joined neither");

        _harness.GetConnector(Ad).QueueImportObjects([Account("ada", "E1", main.ExternalIdAttributeValue!.GuidValue)]);
        await _harness.ExecuteFullImportAsync(Ad);
        var sync = await _harness.ExecuteFullSyncAsync(Ad);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Cso("ada").MetaverseObjectId, Is.EqualTo(Person("Ada").Id), "the remaining account joins Ada");
            Assert.That(ErrorsOf(sync), Does.Not.Contain(ActivityRunProfileExecutionItemErrorType.AmbiguousMatch));
        }
    }

    #region A Delta Synchronisation revisits the objects that shared a match (#3334)

    /// <summary>
    /// The administrator removes the shared employee ID from the administrator account. The main account's own data has
    /// not changed, but the next Delta Synchronisation processes it with the administrator account, and it joins.
    /// </summary>
    [TestCase(Mode.Advanced, 0)]
    [TestCase(Mode.Simple, 0)]
    [TestCase(Mode.Advanced, 1)]
    [TestCase(Mode.Simple, 1)]
    public async Task DeltaSync_TheSharedValueIsRemovedFromOneAccount_TheOtherAccountJoinsAsync(Mode mode, int pageSize)
    {
        if (pageSize > 0)
            await SetSyncPageSizeAsync(pageSize);
        await SetUpAsync(mode);
        var (main, admin) = await ImportTwoAccountsSharingAdasEmployeeIdAsync();

        _harness.GetConnector(Ad).QueueImportObjects([Account("ada", "E1", GuidOf(main)), Account("ada-admin", null, GuidOf(admin))]);
        await _harness.ExecuteFullImportAsync(Ad);
        var sync = await _harness.ExecuteDeltaSyncAsync(Ad);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Cso("ada").MetaverseObjectId, Is.EqualTo(Person("Ada").Id), "the main account joins Ada in the same Delta Synchronisation");
            Assert.That(Cso("ada-admin").MetaverseObjectId, Is.Null, "the administrator account stays unjoined");
            Assert.That(ErrorsOf(sync), Does.Not.Contain(ActivityRunProfileExecutionItemErrorType.AmbiguousMatch));
            Assert.That(Cso("ada").SharedMatchMetaverseObjectId, Is.Null, "the main account's shared-match record is cleared");
            Assert.That(Cso("ada-admin").SharedMatchMetaverseObjectId, Is.Null, "so is the administrator account's");
            Assert.That(Cso("ada").SynchronisationPending, Is.False, "the revisit's mark is cleared once processed");
        }
    }

    /// <summary>The administrator account is deleted from the directory: the next Delta Synchronisation joins the main account.</summary>
    [TestCase(Mode.Advanced)]
    [TestCase(Mode.Simple)]
    public async Task DeltaSync_TheOtherAccountIsDeleted_TheRemainingAccountJoinsAsync(Mode mode)
    {
        await SetUpAsync(mode);
        var (main, _) = await ImportTwoAccountsSharingAdasEmployeeIdAsync();

        _harness.GetConnector(Ad).QueueImportObjects([Account("ada", "E1", GuidOf(main))]);
        await _harness.ExecuteFullImportAsync(Ad);
        var sync = await _harness.ExecuteDeltaSyncAsync(Ad);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Cso("ada").MetaverseObjectId, Is.EqualTo(Person("Ada").Id), "the remaining account joins Ada");
            Assert.That(ErrorsOf(sync), Does.Not.Contain(ActivityRunProfileExecutionItemErrorType.AmbiguousMatch));
        }
    }

    /// <summary>The administrator account moves out of the join's scope: the next Delta Synchronisation joins the main account.</summary>
    [TestCase(Mode.Advanced)]
    [TestCase(Mode.Simple)]
    public async Task DeltaSync_TheOtherAccountMovesOutOfScope_TheAccountInScopeJoinsAsync(Mode mode)
    {
        await SetUpAsync(mode, scopedToUk: true);
        var (main, admin) = await ImportTwoAccountsSharingAdasEmployeeIdAsync();

        _harness.GetConnector(Ad).QueueImportObjects([Account("ada", "E1", GuidOf(main)), Account("ada-admin", "E1", GuidOf(admin), region: "FR")]);
        await _harness.ExecuteFullImportAsync(Ad);
        var sync = await _harness.ExecuteDeltaSyncAsync(Ad);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Cso("ada").MetaverseObjectId, Is.EqualTo(Person("Ada").Id), "the account in scope joins Ada");
            Assert.That(ErrorsOf(sync), Does.Not.Contain(ActivityRunProfileExecutionItemErrorType.AmbiguousMatch));
        }
    }

    /// <summary>
    /// Three accounts share the employee ID and the value is removed from one: the other two are processed with it, and
    /// each is still an ambiguous match naming the other.
    /// </summary>
    [TestCase(Mode.Advanced)]
    [TestCase(Mode.Simple)]
    public async Task DeltaSync_ThreeAccountsShareAndOneIsResolved_TheOtherTwoAreStillAmbiguousAsync(Mode mode)
    {
        await SetUpAsync(mode);
        await ImportPeopleAsync(("Ada", "E1"));
        _harness.GetConnector(Ad).QueueImportObjects([Account("ada", "E1"), Account("ada-admin", "E1"), Account("ada-test", "E1")]);
        await _harness.ExecuteFullImportAsync(Ad);
        await _harness.ExecuteFullSyncAsync(Ad);
        var (main, admin, test) = (Cso("ada"), Cso("ada-admin"), Cso("ada-test"));
        Assert.That(new[] { main, admin, test }.Select(cso => cso.MetaverseObjectId), Has.All.Null, "precondition: none joined");

        _harness.GetConnector(Ad).QueueImportObjects([Account("ada", "E1", GuidOf(main)), Account("ada-admin", null, GuidOf(admin)), Account("ada-test", "E1", GuidOf(test))]);
        await _harness.ExecuteFullImportAsync(Ad);
        var sync = await _harness.ExecuteDeltaSyncAsync(Ad);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new[] { Cso("ada"), Cso("ada-admin"), Cso("ada-test") }.Select(cso => cso.MetaverseObjectId), Has.All.Null, "none joins");
            AssertReportedSharing(sync, Cso("ada"), Cso("ada-test"));
            AssertReportedSharing(sync, Cso("ada-test"), Cso("ada"));
            Assert.That(ErrorOf(sync, Cso("ada-admin")), Is.Null, "the administrator account no longer shares");
            Assert.That(Cso("ada").SharedMatchMetaverseObjectId, Is.EqualTo(Person("Ada").Id), "the two still sharing keep their record");
            Assert.That(Cso("ada-test").SharedMatchMetaverseObjectId, Is.EqualTo(Person("Ada").Id));
            Assert.That(Cso("ada-admin").SharedMatchMetaverseObjectId, Is.Null);
        }
    }

    /// <summary>
    /// A Delta Synchronisation that selects none of the accounts sharing a match (another account changed) leaves them
    /// alone: only the partners of an object the run selects are revisited, not every ambiguous object on every run.
    /// </summary>
    [TestCase(Mode.Advanced)]
    [TestCase(Mode.Simple)]
    public async Task DeltaSync_AnUnrelatedAccountChanges_TheAccountsSharingAMatchAreNotRevisitedAsync(Mode mode)
    {
        await SetUpAsync(mode);
        await ImportPeopleAsync(("Ada", "E1"), ("Bob", "E2"));
        _harness.GetConnector(Ad).QueueImportObjects([Account("ada", "E1"), Account("ada-admin", "E1"), Account("bob", "E2")]);
        await _harness.ExecuteFullImportAsync(Ad);
        await _harness.ExecuteFullSyncAsync(Ad);
        var (main, admin, bob) = (Cso("ada"), Cso("ada-admin"), Cso("bob"));
        Assert.That(main.SharedMatchMetaverseObjectId, Is.EqualTo(Person("Ada").Id), "precondition: the shared match is recorded");

        _harness.GetConnector(Ad).QueueImportObjects([Account("ada", "E1", GuidOf(main)), Account("ada-admin", "E1", GuidOf(admin)), Account("bob", "E2", GuidOf(bob), region: "FR")]);
        await _harness.ExecuteFullImportAsync(Ad);
        var sync = await _harness.ExecuteDeltaSyncAsync(Ad);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ItemsOf(sync).Select(item => item.ConnectedSystemObjectId), Does.Not.Contain(main.Id).And.Not.Contain(admin.Id),
                "neither account sharing the match is processed");
            Assert.That(Cso("ada").SharedMatchMetaverseObjectId, Is.EqualTo(Person("Ada").Id), "the record is kept");
            Assert.That(Cso("ada").SynchronisationPending, Is.False, "and neither is marked for a later run");
        }
    }

    /// <summary>Ada's main and administrator accounts share her employee ID after a Full Synchronisation, so neither joined.</summary>
    private async Task<(ConnectedSystemObject Main, ConnectedSystemObject Admin)> ImportTwoAccountsSharingAdasEmployeeIdAsync()
    {
        await ImportPeopleAsync(("Ada", "E1"));
        _harness.GetConnector(Ad).QueueImportObjects([Account("ada", "E1"), Account("ada-admin", "E1")]);
        await _harness.ExecuteFullImportAsync(Ad);
        await _harness.ExecuteFullSyncAsync(Ad);
        var (main, admin) = (Cso("ada"), Cso("ada-admin"));
        Assert.That(main.MetaverseObjectId, Is.Null, "precondition: the shared match joined neither");
        Assert.That(main.SharedMatchMetaverseObjectId, Is.EqualTo(Person("Ada").Id), "precondition: each records the person they shared");
        Assert.That(admin.SharedMatchMetaverseObjectId, Is.EqualTo(Person("Ada").Id));
        return (main, admin);
    }

    private static Guid GuidOf(ConnectedSystemObject cso) => cso.ExternalIdAttributeValue!.GuidValue!.Value;

    #endregion

    #region helpers

    private async Task SetUpAsync(Mode mode, bool scopedToUk = false)
    {
        await _harness.CreateConnectedSystemAsync(Hr);
        await _harness.CreateObjectTypeAsync(Hr, "User", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringAttribute("cn")
            .WithStringAttribute("employeeId"));
        await _harness.CreateConnectedSystemAsync(Ad);
        await _harness.CreateObjectTypeAsync(Ad, "User", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringAttribute("cn")
            .WithStringAttribute("employeeId")
            .WithStringAttribute("region"));

        var personType = await _harness.CreateMetaverseObjectTypeAsync("Person", t => t
            .WithStringAttribute("cn")
            .WithStringAttribute("employeeId"));
        var mvCn = await _harness.DbContext.MetaverseAttributes.FirstAsync(a => a.Name == "cn");
        var mvEmployeeId = await _harness.DbContext.MetaverseAttributes.FirstAsync(a => a.Name == "employeeId");
        var hrUser = _harness.GetObjectType(Hr, "User");
        var adUser = _harness.GetObjectType(Ad, "User");
        ConnectedSystemObjectTypeAttribute Attribute(ConnectedSystemObjectType type, string name) => type.Attributes.First(a => a.Name == name);

        await _harness.CreateSyncRuleAsync("HR Import", Hr, "User", personType, SyncRuleDirection.Import, r => r
            .WithProjection()
            .WithAttributeFlow(mvCn, Attribute(hrUser, "cn"))
            .WithAttributeFlow(mvEmployeeId, Attribute(hrUser, "employeeId")));

        var adImport = await _harness.CreateSyncRuleAsync("AD Join", Ad, "User", personType, SyncRuleDirection.Import, r =>
        {
            r.WithProjection(false);
            if (mode == Mode.Advanced)
                r.WithObjectMatchingRule(Attribute(adUser, "employeeId"), mvEmployeeId);
        });
        if (mode == Mode.Simple)
            await _harness.AddSimpleModeObjectMatchingRuleAsync(Ad, "User", personType, Attribute(adUser, "employeeId"), mvEmployeeId);

        if (scopedToUk)
        {
            var region = Attribute(adUser, "region");
            adImport.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
            {
                Type = SearchGroupType.All,
                Criteria = [new SyncRuleScopingCriteria
                {
                    ConnectedSystemAttribute = region, ConnectedSystemAttributeId = region.Id,
                    ComparisonType = SearchComparisonType.Equals, StringValue = "UK"
                }]
            });
            await _harness.DbContext.SaveChangesAsync();
        }
    }

    private async Task ImportPeopleAsync(params (string Name, string EmployeeId)[] people)
    {
        _harness.GetConnector(Hr).QueueImportObjects([.. people.Select(p => new ConnectedSystemImportObject
        {
            ChangeType = ObjectChangeType.NotSet,
            ObjectType = "User",
            Attributes =
            [
                new() { Name = "objectGUID", GuidValues = [Guid.NewGuid()] },
                new() { Name = "cn", StringValues = [p.Name] },
                new() { Name = "employeeId", StringValues = [p.EmployeeId] }
            ]
        })]);
        await _harness.ExecuteFullImportAsync(Hr);
        await _harness.ExecuteFullSyncAsync(Hr);
    }

    private static ConnectedSystemImportObject Account(string cn, string? employeeId, Guid? objectGuid = null, string region = "UK")
    {
        var attributes = new List<ConnectedSystemImportObjectAttribute>
        {
            new() { Name = "objectGUID", GuidValues = [objectGuid ?? Guid.NewGuid()] },
            new() { Name = "cn", StringValues = [cn] },
            new() { Name = "region", StringValues = [region] }
        };
        if (employeeId != null)
            attributes.Add(new() { Name = "employeeId", StringValues = [employeeId] });
        return new ConnectedSystemImportObject { ChangeType = ObjectChangeType.NotSet, ObjectType = "User", Attributes = attributes };
    }

    private async Task SetSyncPageSizeAsync(int pageSize)
    {
        _harness.DbContext.ServiceSettingItems.Add(new ServiceSetting
        {
            Key = Constants.SettingKeys.SyncPageSize,
            DisplayName = "Sync page size",
            Category = ServiceSettingCategory.Synchronisation,
            ValueType = ServiceSettingValueType.Integer,
            DefaultValue = "500",
            Value = pageSize.ToString()
        });
        await _harness.DbContext.SaveChangesAsync();
    }

    private ConnectedSystemObject Cso(string cn)
    {
        var adId = _harness.GetConnectedSystem(Ad).Id;
        return _harness.SyncRepo.ConnectedSystemObjects.Values.Single(cso =>
            cso.ConnectedSystemId == adId && cso.Status != ConnectedSystemObjectStatus.Obsolete &&
            cso.AttributeValues.Any(v => v.Attribute?.Name == "cn" && v.StringValue == cn));
    }

    private MetaverseObject Person(string name) =>
        _harness.SyncRepo.MetaverseObjects.Values.Single(mvo => mvo.AttributeValues.Any(v => v.Attribute?.Name == "cn" && v.StringValue == name));

    private IEnumerable<ActivityRunProfileExecutionItem> ItemsOf(Activity sync) =>
        sync.RunProfileExecutionItems.Concat(_harness.SyncRepo.Rpeis.Values.Where(item => item.ActivityId == sync.Id)).Distinct();

    private List<ActivityRunProfileExecutionItemErrorType?> ErrorsOf(Activity sync) =>
        [.. ItemsOf(sync).Select(item => item.ErrorType)];

    private ActivityRunProfileExecutionItemErrorType? ErrorOf(Activity sync, ConnectedSystemObject cso) =>
        ItemsOf(sync).Where(item => item.ConnectedSystemObjectId == cso.Id)
            .Select(item => item.ErrorType)
            .FirstOrDefault(error => error is not null and not ActivityRunProfileExecutionItemErrorType.NotSet);

    /// <summary>The account's item is an ambiguous match naming the other account, with the value they share.</summary>
    private void AssertReportedSharing(Activity sync, ConnectedSystemObject account, ConnectedSystemObject other)
    {
        var item = ItemsOf(sync).SingleOrDefault(i =>
            i.ConnectedSystemObjectId == account.Id && i.ErrorType == ActivityRunProfileExecutionItemErrorType.AmbiguousMatch);
        Assert.That(item, Is.Not.Null, $"{account.Id}: reported as an ambiguous match");
        if (item == null)
            return;
        var candidates = item.MatchCandidates
            .Concat(_harness.SyncRepo.MatchCandidates.Where(candidate => candidate.ActivityRunProfileExecutionItemId == item.Id))
            .ToList();
        Assert.That(candidates.Select(candidate => candidate.CandidateId).Distinct(), Is.EqualTo(new[] { other.Id }), "naming the other account");
        Assert.That(candidates.Select(candidate => candidate.CandidateKind), Has.All.EqualTo(MatchCandidateKind.ConnectedSystemObject));
        Assert.That(item.ErrorMessage, Does.Contain("not joined yet").And.Contain("E1"), "with the rule's value");
    }

    #endregion
}
