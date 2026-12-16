// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Net;
using JIM.Connectors.Graph;
using JIM.Models.Activities;
using JIM.Models.Enums;
using JIM.Models.Staging;
using NUnit.Framework;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// The Microsoft Graph Connector's Delta Import: Graph's delta rounds say which objects changed, and each is read again
/// for its current state, since JIM stages a changed object whole.
/// </summary>
[TestFixture]
public class GraphConnectorDeltaImportTests : GraphImportTestBase
{
    [Test]
    public async Task DeltaImport_ChangedUser_IsReadAgainAndStagedAsUpdatedWithItsCurrentStateAsync()
    {
        Tenant.AddUser("u1", "Ada", u => u["jobTitle"] = "Analyst");
        Tenant.AddUser("u2", "Grace");
        var system = ConnectedSystem(Users("displayName", "jobTitle"));
        var state = await FullImportStateAsync(system);

        Tenant.Users.Single(u => (string)u["id"]! == "u1")["jobTitle"] = "Engineer";
        Tenant.RecordChange("users", "u1");
        var results = await DeltaAsync(system, state);

        var ada = results.SelectMany(r => r.ImportObjects).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Values(ada, "id"), Is.EqualTo(new[] { "u1" }));
            Assert.That(ada.ChangeType, Is.EqualTo(ObjectChangeType.Updated));
            Assert.That(Values(ada, "jobTitle"), Is.EqualTo(new[] { "Engineer" }));
            Assert.That(Values(ada, "displayName"), Is.EqualTo(new[] { "Ada" }));
            Assert.That(Values(ada, "sourceOfAuthority"), Is.EqualTo(new[] { "cloud" }));
            Assert.That(results.Select(r => r.CompleteRead), Is.All.False);
            Assert.That(results.Select(r => r.WarningMessage), Is.All.Null);
            Assert.That(DeltaRunListRequests(), Is.Empty, "A Delta Import must not read the whole collection.");
        }
    }

    [Test]
    public async Task DeltaImport_ChangedUser_IsReadWithItsSelectionAndManagerAsync()
    {
        Tenant.AddUser("boss", "Grace");
        Tenant.AddUser("u1", "Ada");
        var system = ConnectedSystem(Users("displayName", "manager"));
        var state = await FullImportStateAsync(system);

        Tenant.Users.Single(u => (string)u["id"]! == "u1")["managerId"] = "boss";
        Tenant.RecordChange("users", "u1");
        var results = await DeltaAsync(system, state);

        var read = DeltaRunGraphRequests().Single(r => r.RequestUri!.AbsolutePath == "/v1.0/$batch");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.SelectMany(r => r.ImportObjects).Single().Attributes.Single(a => a.Name == "manager").ReferenceValues, Is.EqualTo(new[] { "boss" }));
            Assert.That(read.Body, Does.Contain("/users/u1?$select="));
            Assert.That(read.Body, Does.Contain("$expand=manager($select=id)"));
        }
    }

    [Test]
    public async Task DeltaImport_ChangedGroup_IsReadAgainWithItsWholeMembershipAsync()
    {
        // Graph's members@delta carries only the members added and removed, and JIM stages a changed object whole, so a
        // changed group's membership is read in full, exactly as a Full Import reads it.
        Tenant.MembersPageSize = 2;
        Tenant.AddGroup("g1", "Finance");
        Tenant.Members["g1"] = [("user", "u1"), ("user", "u2")];
        var system = ConnectedSystem(Groups("displayName", "members"));
        var state = await FullImportStateAsync(system);

        Tenant.Members["g1"].Add(("user", "u3"));
        Tenant.RecordChange("groups", "g1");
        var objects = (await DeltaAsync(system, state)).SelectMany(r => r.ImportObjects).ToList();

        Assert.That(objects.Single().Attributes.Single(a => a.Name == "members").ReferenceValues, Is.EqualTo(new[] { "u1", "u2", "u3" }));
    }

    [Test]
    public async Task DeltaImport_RemovedObjects_AreStagedAsDeletedWithoutReadingThemAsync([Values("deleted", "changed")] string reason)
    {
        // "changed" is Graph's word for an object in the recycle bin, which is gone from the directory all the same.
        Tenant.AddUser("u1", "Ada");
        Tenant.AddUser("u2", "Grace");
        var system = ConnectedSystem(Users("displayName"));
        var state = await FullImportStateAsync(system);

        Tenant.RecordRemoval("users", "u2", reason);
        var removed = (await DeltaAsync(system, state)).SelectMany(r => r.ImportObjects).Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(removed.ObjectType, Is.EqualTo("user"));
            Assert.That(removed.ChangeType, Is.EqualTo(ObjectChangeType.Deleted));
            Assert.That(Values(removed, "id"), Is.EqualTo(new[] { "u2" }));
            Assert.That(DeltaRunGraphRequests().Select(r => r.RequestUri!.AbsolutePath), Does.Not.Contain("/v1.0/$batch"));
        }
    }

    [Test]
    public async Task DeltaImport_ObjectRemovedAndRestoredInOneRound_IsStagedAsItNowStandsAsync()
    {
        Tenant.AddUser("u1", "Ada");
        var system = ConnectedSystem(Users("displayName"));
        var state = await FullImportStateAsync(system);

        Tenant.RecordRemoval("users", "u1", "changed");
        Tenant.AddUser("u1", "Ada Restored");
        Tenant.RecordChange("users", "u1");
        var objects = (await DeltaAsync(system, state)).SelectMany(r => r.ImportObjects).ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(objects, Has.Count.EqualTo(1));
            Assert.That(objects.Single().ChangeType, Is.EqualTo(ObjectChangeType.Updated));
            Assert.That(Values(objects.Single(), "displayName"), Is.EqualTo(new[] { "Ada Restored" }));
        }
    }

    [Test]
    public async Task DeltaImport_ObjectChangedThenRemovedInOneRound_IsStagedAsDeletedAsync()
    {
        Tenant.AddUser("u1", "Ada");
        var system = ConnectedSystem(Users("displayName"));
        var state = await FullImportStateAsync(system);

        Tenant.RecordChange("users", "u1");
        Tenant.RecordRemoval("users", "u1");
        var objects = (await DeltaAsync(system, state)).SelectMany(r => r.ImportObjects).ToList();

        Assert.That(objects.Single().ChangeType, Is.EqualTo(ObjectChangeType.Deleted));
    }

    [Test]
    public async Task DeltaImport_GroupReportedOnSeveralPages_IsReadOnceAsync()
    {
        // A large group's member changes are spread over several delta pages, each carrying the group again.
        Tenant.DeltaPageSize = 1;
        Tenant.AddGroup("g1", "Finance");
        Tenant.Members["g1"] = [("user", "u1")];
        var system = ConnectedSystem(Groups("displayName", "members"));
        var state = await FullImportStateAsync(system);

        Tenant.RecordChange("groups", "g1");
        Tenant.RecordChange("groups", "g1");
        Tenant.RecordChange("groups", "g1");
        Tenant.MembersRequested.Clear();
        var objects = (await DeltaAsync(system, state)).SelectMany(r => r.ImportObjects).ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(objects, Has.Count.EqualTo(1));
            Assert.That(Tenant.MembersRequested, Is.EqualTo(new[] { "g1" }));
        }
    }

    [Test]
    public async Task DeltaImport_ManyChanges_ArePagedAtTheRunProfilesPageSizeAsync()
    {
        for (var i = 1; i <= 5; i++)
            Tenant.AddUser($"u{i}", $"User {i}");
        var system = ConnectedSystem(Users("displayName"));
        var state = await FullImportStateAsync(system);

        for (var i = 1; i <= 5; i++)
            Tenant.RecordChange("users", $"u{i}");
        var results = await DeltaAsync(system, state, pageSize: 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.Select(r => r.ImportObjects.Count), Is.EqualTo(new[] { 2, 2, 1 }));
            Assert.That(results.SelectMany(r => r.ImportObjects).Select(o => Values(o, "id").Single()), Is.EquivalentTo(new[] { "u1", "u2", "u3", "u4", "u5" }));
        }
    }

    [Test]
    public async Task DeltaImport_UsersAndGroups_BothRoundsAreReadAndBothLinksAdvancedOnTheLastPageOnlyAsync()
    {
        Tenant.AddUser("u1", "Ada");
        Tenant.AddGroup("g1", "Finance");
        var system = ConnectedSystem(Users("displayName"), Groups("displayName"));
        var state = await FullImportStateAsync(system);

        Tenant.RecordChange("users", "u1");
        Tenant.RecordChange("groups", "g1");
        var results = await DeltaAsync(system, state);

        var next = GraphImportState.Read(results.Last().PersistedConnectorData, Logger);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.SelectMany(r => r.ImportObjects).Select(o => o.ObjectType), Is.EqualTo(new[] { "user", "group" }));
            Assert.That(results.Take(results.Count - 1).Select(r => r.PersistedConnectorData), Is.All.Null);
            Assert.That(next!.DeltaLinks["user"], Does.Not.Contain(FakeGraphTenant.BaselineToken("users")));
            Assert.That(next.DeltaLinks["group"], Does.Not.Contain(FakeGraphTenant.BaselineToken("groups")));
        }
    }

    [Test]
    public async Task DeltaImport_NoChanges_StagesNothingAndStillAdvancesTheLinksAsync()
    {
        Tenant.AddUser("u1", "Ada");
        var system = ConnectedSystem(Users("displayName"));
        var state = await FullImportStateAsync(system);

        var results = await DeltaAsync(system, state);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.SelectMany(r => r.ImportObjects), Is.Empty);
            Assert.That(results.Last().PersistedConnectorData, Is.Not.Null);
            Assert.That(results.Single().CompleteRead, Is.False);
        }
    }

    [Test]
    public async Task DeltaImport_NoPersistedState_ReadsEveryObjectAndSaysSoAsync()
    {
        Tenant.AddUser("u1", "Ada");
        Tenant.AddUser("u2", "Grace");
        var system = ConnectedSystem(Users("displayName"));

        var results = await DeltaAsync(system, persistedConnectorData: null, pageSize: 1);

        AssertReadEveryObject(results, "u1", "u2");
        Assert.That(results.First().WarningMessage, Does.Contain("no delta link"));
    }

    [TestCase(HttpStatusCode.Gone, "resyncRequired")]
    [TestCase(HttpStatusCode.BadRequest, "syncStateNotFound")]
    public async Task DeltaImport_DeltaLinkNoLongerHonoured_ReadsEveryObjectAndSaysSoAsync(HttpStatusCode status, string code)
    {
        Tenant.AddUser("u1", "Ada");
        Tenant.AddUser("u2", "Grace");
        var system = ConnectedSystem(Users("displayName"));
        var state = await FullImportStateAsync(system);

        Tenant.ExpiredDeltaTokens[FakeGraphTenant.BaselineToken("users")] = (status, code);
        var results = await DeltaAsync(system, state, pageSize: 1);

        AssertReadEveryObject(results, "u1", "u2");
        Assert.That(results.First().WarningMessage, Does.Contain("seven days"));
    }

    [Test]
    public async Task DeltaImport_SecondTypesLinkNoLongerHonoured_ReadsEveryObjectOfBothTypesAsync()
    {
        // JIM holds a run to the answer its first page gives, so whether a run reads everything is settled before any
        // object is returned, for every Object Type.
        Tenant.AddUser("u1", "Ada");
        Tenant.AddGroup("g1", "Finance");
        var system = ConnectedSystem(Users("displayName"), Groups("displayName"));
        var state = await FullImportStateAsync(system);

        Tenant.ExpiredDeltaTokens[FakeGraphTenant.BaselineToken("groups")] = (HttpStatusCode.Gone, "resyncRequired");
        var results = await DeltaAsync(system, state);

        AssertReadEveryObject(results, "u1", "g1");
    }

    [Test]
    public async Task DeltaImport_AttributeSelectionChangedSinceTheBaseline_ReadsEveryObjectAndSaysSoAsync()
    {
        // A delta round tracks only what its first request selected, so a newly selected attribute's changes would never
        // be reported.
        Tenant.AddUser("u1", "Ada");
        var state = await FullImportStateAsync(ConnectedSystem(Users("displayName")));

        var results = await DeltaAsync(ConnectedSystem(Users("displayName", "jobTitle")), state);

        AssertReadEveryObject(results, "u1");
        Assert.That(results.First().WarningMessage, Does.Contain("selected attributes"));
    }

    [Test]
    public async Task DeltaImport_ObjectTypeNewlySelected_ReadsEveryObjectAsync()
    {
        Tenant.AddUser("u1", "Ada");
        Tenant.AddGroup("g1", "Finance");
        var state = await FullImportStateAsync(ConnectedSystem(Users("displayName")));

        var results = await DeltaAsync(ConnectedSystem(Users("displayName"), Groups("displayName")), state);

        AssertReadEveryObject(results, "u1", "g1");
    }

    [TestCase(true, false, "cloud")]
    [TestCase(false, true, "onPremisesDirectory")]
    public async Task DeltaImport_SourceOfAuthorityChanged_IsReadFromTheObjectsChangeAsync(bool synchronisedBefore, bool synchronisedAfter, string expected)
    {
        // Entra ID clears onPremisesSyncEnabled when an object's Source of Authority is switched to Entra ID, and sets it
        // again when Cloud Sync takes the object back over. Graph's changes report both like any other change, so a
        // Delta Import needs no other signal and never reads every object for it.
        Tenant.AddUser("u1", "Ada", u => u["onPremisesSyncEnabled"] = synchronisedBefore ? true : null);
        Tenant.AddUser("u2", "Grace");
        var system = ConnectedSystem(Users("displayName"));
        var state = await FullImportStateAsync(system);

        Tenant.Users.Single(u => (string)u["id"]! == "u1")["onPremisesSyncEnabled"] = synchronisedAfter ? true : null;
        Tenant.RecordChange("users", "u1");
        var results = await DeltaAsync(system, state);

        var ada = results.SelectMany(r => r.ImportObjects).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Values(ada, "id"), Is.EqualTo(new[] { "u1" }));
            Assert.That(Values(ada, "sourceOfAuthority"), Is.EqualTo(new[] { expected }));
            Assert.That(results.Select(r => r.CompleteRead), Is.All.False);
            Assert.That(results.Select(r => r.WarningMessage), Is.All.Null);
        }
    }

    [Test]
    public async Task DeltaImport_MemberReadHiddenGrantedSinceTheBaseline_ReadsEveryObjectAsync()
    {
        // Hidden memberships the Connector could not read before were never baselined, so no delta round would report them.
        Tenant.Roles = ["User.Read.All", "Group.Read.All"];
        Tenant.AddGroup("g1", "Board", g => g["visibility"] = "HiddenMembership");
        var system = ConnectedSystem(Groups("displayName", "members"));
        var state = await FullImportStateAsync(system);

        Tenant.Roles = GraphTestTokens.AllPermissions;
        var results = await DeltaAsync(system, state);

        AssertReadEveryObject(results, "g1");
    }

    [Test]
    public async Task DeltaImport_ChangedObjectNotYetReadable_IsReadAgainUntilGraphFindsItAsync()
    {
        // Replication delay can leave an object Graph has just reported as changed unreadable for a few seconds.
        var system = ConnectedSystem(Users("displayName"));
        var state = await FullImportStateAsync(system);

        Tenant.AddUser("u1", "Ada");
        Tenant.RecordChange("users", "u1");
        Tenant.NotYetReadable["u1"] = 2;
        var objects = (await DeltaAsync(system, state)).SelectMany(r => r.ImportObjects).ToList();

        Assert.That(Values(objects.Single(), "displayName"), Is.EqualTo(new[] { "Ada" }));
    }

    [Test]
    public void DeltaImport_ChangedObjectNeverFound_FailsTheRunSoTheChangeIsReadAgainNextTimeAsync()
    {
        // Staging it as deleted could delete an object that exists; skipping it would advance the link past its change.
        // Failing keeps the old link, and the next run either reads it or is told it was removed.
        Tenant.AddUser("u1", "Ada");
        var system = ConnectedSystem(Users("displayName"));
        var state = FullImportStateAsync(system).GetAwaiter().GetResult();

        Tenant.RecordChange("users", "u1");
        Tenant.NotYetReadable["u1"] = 100;

        var ex = Assert.ThrowsAsync<GraphRequestException>(async () => await DeltaAsync(system, state));
        Assert.That(ex!.Message, Does.Contain("u1"));
    }

    [Test]
    public async Task DeltaImport_ReadAnswersWithTheObjectAsItWasBeforeTheChange_IsReadAgainUntilItAgreesWithTheChangeAsync()
    {
        // Graph reports a change once, and the read of the object that follows can be answered by a replica the change
        // has not reached (#3029): a user Cloud Sync had just taken over was reported, read as still managed in Entra ID,
        // and never reported again. The change itself says what the object now holds, so a read that disagrees with it
        // is read again.
        Tenant.AddUser("u1", "Ada", u => u["jobTitle"] = "Analyst");
        Tenant.AddUser("u2", "Grace");
        var system = ConnectedSystem(Users("displayName", "jobTitle"));
        var state = await FullImportStateAsync(system);

        Tenant.AnswerReadsAsItStandsNow("users", "u1", reads: 3);
        var ada = Tenant.Users.Single(u => (string)u["id"]! == "u1");
        ada["onPremisesSyncEnabled"] = true;
        ada["jobTitle"] = "Engineer";
        Tenant.RecordChange("users", "u1");
        Tenant.RecordChange("users", "u2");
        var results = await DeltaAsync(system, state);

        var objects = results.SelectMany(r => r.ImportObjects).ToList();
        var staged = objects.Single(o => Values(o, "id").Single() == "u1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(objects, Has.Count.EqualTo(2), "Each object is staged once, however many times it is read.");
            Assert.That(Values(staged, "sourceOfAuthority"), Is.EqualTo(new[] { "onPremisesDirectory" }));
            Assert.That(Values(staged, "jobTitle"), Is.EqualTo(new[] { "Engineer" }));
            Assert.That(ReadAgain(results), Is.Empty);
            Assert.That(results.Select(r => r.WarningMessage), Is.All.Null);
        }
    }

    [Test]
    public async Task DeltaImport_ReadNeverAgreesWithTheChange_IsStagedAsReadAndReadAgainByTheNextDeltaImportAsync()
    {
        // Which of the two is the later cannot be known: the read may be behind the change, or the object may have
        // changed again since the round was read. What was read is staged, and the next Delta Import reads the object
        // again whether or not Graph reports it again, so a change is not lost until the next Full Import.
        Tenant.AddUser("u1", "Ada", u => u["jobTitle"] = "Analyst");
        var system = ConnectedSystem(Users("displayName", "jobTitle"));
        var state = await FullImportStateAsync(system);

        Tenant.AnswerReadsAsItStandsNow("users", "u1", reads: 100);
        Tenant.Users.Single(u => (string)u["id"]! == "u1")["jobTitle"] = "Engineer";
        Tenant.RecordChange("users", "u1");
        var first = await DeltaAsync(system, state);

        Tenant.AnswerReadsAsItStandsNow("users", "u1", reads: 0);
        var second = await DeltaAsync(system, first.Last().PersistedConnectorData);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Values(first.SelectMany(r => r.ImportObjects).Single(), "jobTitle"), Is.EqualTo(new[] { "Analyst" }));
            Assert.That(ReadAgain(first), Is.EqualTo(new[] { "user:u1" }));
            Assert.That(Values(second.SelectMany(r => r.ImportObjects).Single(), "jobTitle"), Is.EqualTo(new[] { "Engineer" }));
            Assert.That(second.SelectMany(r => r.ImportObjects).Single().ChangeType, Is.EqualTo(ObjectChangeType.Updated));
            Assert.That(ReadAgain(second), Is.Empty, "An object is carried to the next Delta Import once, not until it agrees.");
            Assert.That(second.Select(r => r.CompleteRead), Is.All.False);
        }
    }

    [Test]
    public async Task DeltaImport_ValueClearedButReadAnswersWithIt_IsReadAgainAsync()
    {
        // A change that clears a value reports it as null, which a read that still answers with the value disagrees with.
        Tenant.AddUser("u1", "Ada", u => u["jobTitle"] = "Analyst");
        var system = ConnectedSystem(Users("displayName", "jobTitle"));
        var state = await FullImportStateAsync(system);

        Tenant.AnswerReadsAsItStandsNow("users", "u1", reads: 2);
        Tenant.Users.Single(u => (string)u["id"]! == "u1")["jobTitle"] = null;
        Tenant.RecordChange("users", "u1");
        var results = await DeltaAsync(system, state);

        Assert.That(Values(results.SelectMany(r => r.ImportObjects).Single(), "jobTitle"), Is.Empty);
    }

    [Test]
    public async Task DeltaImport_GroupReadAnswersAsItWasBeforeTheChange_IsStagedOnceWithItsMembershipAsync()
    {
        Tenant.AddGroup("g1", "Finance");
        Tenant.Members["g1"] = [("user", "u1"), ("user", "u2")];
        var system = ConnectedSystem(Groups("displayName", "description", "members"));
        var state = await FullImportStateAsync(system);

        Tenant.AnswerReadsAsItStandsNow("groups", "g1", reads: 2);
        Tenant.Groups.Single(g => (string)g["id"]! == "g1")["description"] = "The finance team";
        Tenant.RecordChange("groups", "g1");
        var results = await DeltaAsync(system, state);

        var group = results.SelectMany(r => r.ImportObjects).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Values(group, "description"), Is.EqualTo(new[] { "The finance team" }));
            Assert.That(group.Attributes.Single(a => a.Name == "members").ReferenceValues, Is.EquivalentTo(new[] { "u1", "u2" }));
            Assert.That(Tenant.MembersRequested.Skip(_membersRequestedByTheFullImport), Is.EqualTo(new[] { "g1" }),
                "A group whose read disagrees with its change has its membership read once, when it is staged.");
        }
    }

    [Test]
    public async Task DeltaImport_MembersReadAnswersFromBeforeAMemberWasAddedAndAnotherRemoved_IsReadAgainUntilItAgreesAsync()
    {
        // A group's members are read by a request of their own, which can be answered from before a change as a read
        // of the group can. A round reports who was added and who removed, so the members read must hold the one and
        // not the other.
        Tenant.AddGroup("g1", "Finance");
        Tenant.Members["g1"] = [("user", "u1"), ("user", "u2")];
        var system = ConnectedSystem(Groups("displayName", "members"));
        var state = await FullImportStateAsync(system);

        Tenant.AnswerMembersAsTheyStandNow("g1", reads: 2);
        Tenant.Members["g1"].Remove("u1");
        Tenant.Members["g1"].Add(("user", "u3"));
        Tenant.RecordRelationshipChange("groups", "g1", "members", added: [("user", "u3")], removed: [("user", "u1")]);
        var results = await DeltaAsync(system, state);

        var group = results.SelectMany(r => r.ImportObjects).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(group.Attributes.Single(a => a.Name == "members").ReferenceValues, Is.EquivalentTo(new[] { "u2", "u3" }));
            Assert.That(ReadAgain(results), Is.Empty);
        }
    }

    [Test]
    public async Task DeltaImport_MembersReadNeverAgreesWithTheChange_IsStagedAsReadAndReadAgainByTheNextDeltaImportAsync()
    {
        Tenant.AddGroup("g1", "Finance");
        Tenant.Members["g1"] = [("user", "u1")];
        var system = ConnectedSystem(Groups("displayName", "members"));
        var state = await FullImportStateAsync(system);

        Tenant.AnswerMembersAsTheyStandNow("g1", reads: 100);
        Tenant.Members["g1"].Add(("user", "u2"));
        Tenant.RecordRelationshipChange("groups", "g1", "members", added: [("user", "u2")]);
        var first = await DeltaAsync(system, state);

        Tenant.AnswerMembersAsTheyStandNow("g1", reads: 0);
        var second = await DeltaAsync(system, first.Last().PersistedConnectorData);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.SelectMany(r => r.ImportObjects).Single().Attributes.Single(a => a.Name == "members").ReferenceValues, Is.EqualTo(new[] { "u1" }));
            Assert.That(ReadAgain(first), Is.EqualTo(new[] { "group:g1" }));
            Assert.That(second.SelectMany(r => r.ImportObjects).Single().Attributes.Single(a => a.Name == "members").ReferenceValues, Is.EquivalentTo(new[] { "u1", "u2" }));
            Assert.That(ReadAgain(second), Is.Empty);
        }
    }

    [Test]
    public async Task DeltaImport_MemberJimDoesNotImportWasAdded_IsNotExpectedAmongTheMembersReadAsync()
    {
        // Devices, contacts and service principals are left out of what is read of a group's members.
        Tenant.AddGroup("g1", "Finance");
        Tenant.Members["g1"] = [("user", "u1")];
        var system = ConnectedSystem(Groups("displayName", "members"));
        var state = await FullImportStateAsync(system);

        Tenant.Members["g1"].Add(("device", "d1"));
        Tenant.RecordRelationshipChange("groups", "g1", "members", added: [("device", "d1")]);
        var results = await DeltaAsync(system, state);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.SelectMany(r => r.ImportObjects).Single().Attributes.Single(a => a.Name == "members").ReferenceValues, Is.EqualTo(new[] { "u1" }));
            Assert.That(ReadAgain(results), Is.Empty);
            Assert.That(Tenant.MembersRequested.Skip(_membersRequestedByTheFullImport), Is.EqualTo(new[] { "g1" }), "Nothing disagreed, so the members are read once.");
        }
    }

    [Test]
    public async Task DeltaImport_MembersCannotBeRead_IsNotComparedWithTheChangeAsync()
    {
        // JIM keeps the members it holds of a group whose members could not be read, so there is nothing to compare.
        Tenant.AddGroup("g1", "Finance");
        Tenant.Members["g1"] = [("user", "u1")];
        var system = ConnectedSystem(Groups("displayName", "members"));
        var state = await FullImportStateAsync(system);

        Tenant.Members["g1"].Add(("user", "u2"));
        Tenant.RecordRelationshipChange("groups", "g1", "members", added: [("user", "u2")]);
        Tenant.MembersFailures["g1"] = HttpStatusCode.Forbidden;
        var results = await DeltaAsync(system, state);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.SelectMany(r => r.ImportObjects).Single().AttributeValueErrors!.Select(e => e.AttributeName), Is.EqualTo(new[] { "members" }));
            Assert.That(ReadAgain(results), Is.Empty);
            Assert.That(Tenant.MembersRequested.Skip(_membersRequestedByTheFullImport), Is.EqualTo(new[] { "g1" }));
        }
    }

    [Test]
    public async Task DeltaImport_UserReadAnswersWithTheManagerFromBeforeTheChange_IsReadAgainUntilItAgreesAsync()
    {
        Tenant.AddUser("old", "Grace");
        Tenant.AddUser("new", "Edsger");
        Tenant.AddUser("u1", "Ada", u => u["managerId"] = "old");
        var system = ConnectedSystem(Users("displayName", "manager"));
        var state = await FullImportStateAsync(system);

        Tenant.AnswerReadsAsItStandsNow("users", "u1", reads: 2);
        Tenant.Users.Single(u => (string)u["id"]! == "u1")["managerId"] = "new";
        Tenant.RecordRelationshipChange("users", "u1", "manager", added: [("user", "new")], removed: [("user", "old")]);
        var results = await DeltaAsync(system, state);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.SelectMany(r => r.ImportObjects).Single().Attributes.Single(a => a.Name == "manager").ReferenceValues, Is.EqualTo(new[] { "new" }));
            Assert.That(ReadAgain(results), Is.Empty);
        }
    }

    [Test]
    public async Task DeltaImport_NewGroupsMembersAnswerNotFoundAtFirst_AreAskedForAgainUntilTheyAnswerAsync()
    {
        // A group just made can be reported and read while a replica that has not yet received it answers 404 for its
        // members (seen live with a group Entra Cloud Sync had just made, run 49692241418).
        var system = ConnectedSystem(Groups("displayName", "members"));
        var state = await FullImportStateAsync(system);

        Tenant.AddGroup("g1", "Finance");
        Tenant.Members["g1"] = [("user", "u1")];
        Tenant.RecordChange("groups", "g1");
        Tenant.AnswerMembersNotFound("g1", reads: 2);
        var results = await DeltaAsync(system, state);

        var group = results.SelectMany(r => r.ImportObjects).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(group.AttributeValueErrors, Is.Null.Or.Empty);
            Assert.That(group.Attributes.Single(a => a.Name == "members").ReferenceValues, Is.EqualTo(new[] { "u1" }));
            Assert.That(ReadAgain(results), Is.Empty);
        }
    }

    [Test]
    public async Task DeltaImport_GroupsMembersNeverAnswer_IsReportedAndReadAgainByTheNextDeltaImportAsync()
    {
        // Graph reports the new group once. Left there, JIM would hold it without its members until a Full Import.
        var system = ConnectedSystem(Groups("displayName", "members"));
        var state = await FullImportStateAsync(system);

        Tenant.AddGroup("g1", "Finance");
        Tenant.Members["g1"] = [("user", "u1")];
        Tenant.RecordChange("groups", "g1");
        Tenant.AnswerMembersNotFound("g1", reads: 100);
        var first = await DeltaAsync(system, state);

        Tenant.AnswerMembersNotFound("g1", reads: 0);
        var second = await DeltaAsync(system, first.Last().PersistedConnectorData);

        var unread = first.SelectMany(r => r.ImportObjects).Single();
        var read = second.SelectMany(r => r.ImportObjects).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(unread.AttributeValueErrors!.Single().AttributeName, Is.EqualTo("members"));
            Assert.That(unread.AttributeValueErrors!.Single().Reason, Does.Contain("404").And.Contain("next Delta Import"));
            Assert.That(ReadAgain(first), Is.EqualTo(new[] { "group:g1" }));
            Assert.That(read.AttributeValueErrors, Is.Null.Or.Empty);
            Assert.That(read.Attributes.Single(a => a.Name == "members").ReferenceValues, Is.EqualTo(new[] { "u1" }));
            Assert.That(ReadAgain(second), Is.Empty);
        }
    }

    [Test]
    public async Task FullImport_GroupsMembersNeverAnswer_IsReadAgainByTheNextDeltaImportAsync()
    {
        // A Full Import lists the group, so Graph's changes from then on do not report it: the run names it itself.
        Tenant.AddGroup("g1", "Finance");
        Tenant.Members["g1"] = [("user", "u1")];
        Tenant.AnswerMembersNotFound("g1", reads: 100);
        var system = ConnectedSystem(Groups("displayName", "members"));
        var state = await FullImportStateAsync(system);

        Tenant.AnswerMembersNotFound("g1", reads: 0);
        var results = await DeltaAsync(system, state);

        var group = results.SelectMany(r => r.ImportObjects).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GraphImportState.Read(state, Logger)!.ReadAgain["group"], Is.EqualTo(new[] { "g1" }));
            Assert.That(group.Attributes.Single(a => a.Name == "members").ReferenceValues, Is.EqualTo(new[] { "u1" }));
            Assert.That(ReadAgain(results), Is.Empty);
        }
    }

    [Test]
    public async Task DeltaImport_ObjectCarriedFromTheLastRunHasSinceGone_IsLeftForGraphToReportAsRemovedAsync()
    {
        // An object read again because the last run could not settle it was not reported by this round. If Graph can no
        // longer find it, its removal is on its way in a later round, so the run neither fails nor stages a deletion.
        Tenant.AddUser("u1", "Ada", u => u["jobTitle"] = "Analyst");
        var system = ConnectedSystem(Users("displayName", "jobTitle"));
        var state = await FullImportStateAsync(system);

        Tenant.AnswerReadsAsItStandsNow("users", "u1", reads: 100);
        Tenant.Users.Single(u => (string)u["id"]! == "u1")["jobTitle"] = "Engineer";
        Tenant.RecordChange("users", "u1");
        var first = await DeltaAsync(system, state);

        Tenant.Users.Remove("u1");
        var second = await DeltaAsync(system, first.Last().PersistedConnectorData);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.SelectMany(r => r.ImportObjects), Is.Empty);
            Assert.That(ReadAgain(second), Is.Empty);
        }
    }

    [Test]
    public async Task DeltaImport_ManyReadsDisagreeWithTheirChanges_HoldsOnlySoManyToReadAgainAsync()
    {
        // Reading again is bounded, so a tenant where many reads disagree costs a run one short wait, not one per object.
        var count = GraphConnectorImport.MaximumReadAgain + 5;
        for (var i = 0; i < count; i++)
            Tenant.AddUser($"u{i:000}", $"User {i}", u => u["jobTitle"] = "Analyst");
        var system = ConnectedSystem(Users("displayName", "jobTitle"));
        var state = await FullImportStateAsync(system, pageSize: 500);

        for (var i = 0; i < count; i++)
        {
            Tenant.AnswerReadsAsItStandsNow("users", $"u{i:000}", reads: 100);
            Tenant.Users.Single(u => (string)u["id"]! == $"u{i:000}")["jobTitle"] = "Engineer";
            Tenant.RecordChange("users", $"u{i:000}");
        }

        var results = await DeltaAsync(system, state, pageSize: 100);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.SelectMany(r => r.ImportObjects).Select(o => Values(o, "id").Single()).ToList(), Is.Unique.And.Count.EqualTo(count));
            Assert.That(results.Select(r => r.ImportObjects.Count), Is.All.LessThanOrEqualTo(100), "Objects read again are paged like any others.");
            Assert.That(ReadAgain(results), Has.Count.EqualTo(GraphConnectorImport.MaximumReadAgain));
        }
    }

    // -- Objects with an export awaiting confirmation, which JIM names for every Delta Import to read (#3224) ---------

    [Test]
    public async Task DeltaImport_ObjectNamedToReadAgainThatGraphDoesNotReport_IsReadByItsIdAndStagedAsItStandsAsync()
    {
        // Graph reported the change once, to an earlier run, and the object then read as it did before the change. No
        // later round reports it, so only being named brings it back.
        Tenant.AddUser("u1", "Ada", u => u["jobTitle"] = "Analyst");
        Tenant.AddUser("u2", "Grace");
        var system = ConnectedSystem(Users("displayName", "jobTitle"));
        var state = await FullImportStateAsync(system);
        Tenant.Users.Single(u => (string)u["id"]! == "u1")["jobTitle"] = "Engineer";

        var results = await DeltaAsync(system, state, objectsToReadAgain: Named("user", "u1"));

        var ada = results.SelectMany(r => r.ImportObjects).Single();
        var reads = DeltaRunGraphRequests().Where(r => r.RequestUri!.AbsolutePath == "/v1.0/$batch").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Values(ada, "id"), Is.EqualTo(new[] { "u1" }));
            Assert.That(ada.ChangeType, Is.EqualTo(ObjectChangeType.Updated));
            Assert.That(Values(ada, "jobTitle"), Is.EqualTo(new[] { "Engineer" }), "the object is staged as Graph reads it now");
            Assert.That(reads, Has.Count.EqualTo(1), "one read, by id");
            Assert.That(reads.Single().Body, Does.Contain("/users/u1?$select=").And.Not.Contain("/users/u2"));
            Assert.That(DeltaRunListRequests(), Is.Empty, "A Delta Import must not read the whole collection.");
            Assert.That(results.Select(r => r.CompleteRead), Is.All.False);
            Assert.That(ReadAgain(results), Is.Empty, "JIM names the objects afresh for every run, so the Connector does not keep them");
        }
    }

    [Test]
    public async Task DeltaImport_GroupNamedToReadAgain_IsReadWithItsWholeMembershipAsync()
    {
        Tenant.AddGroup("g1", "Finance");
        Tenant.Members["g1"] = [("user", "u1")];
        var system = ConnectedSystem(Groups("displayName", "members"));
        var state = await FullImportStateAsync(system);
        Tenant.Members["g1"] = [("user", "u1"), ("user", "u2")];

        var results = await DeltaAsync(system, state, objectsToReadAgain: Named("group", "g1"));

        var group = results.SelectMany(r => r.ImportObjects).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(group.Attributes.Single(a => a.Name == "members").ReferenceValues, Is.EquivalentTo(new[] { "u1", "u2" }));
            Assert.That(Tenant.MembersRequested.Skip(_membersRequestedByTheFullImport).Count(), Is.EqualTo(1), "its members are read once, in full");
        }
    }

    [Test]
    public async Task DeltaImport_ObjectNamedToReadAgainThatTheRoundAlsoReports_IsReadOnceAsync()
    {
        Tenant.AddUser("u1", "Ada", u => u["jobTitle"] = "Analyst");
        var system = ConnectedSystem(Users("displayName", "jobTitle"));
        var state = await FullImportStateAsync(system);
        Tenant.Users.Single(u => (string)u["id"]! == "u1")["jobTitle"] = "Engineer";
        Tenant.RecordChange("users", "u1");

        var results = await DeltaAsync(system, state, objectsToReadAgain: Named("user", "u1"));

        var reads = DeltaRunGraphRequests().Where(r => r.RequestUri!.AbsolutePath == "/v1.0/$batch").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.SelectMany(r => r.ImportObjects).Select(o => Values(o, "id").Single()), Is.EqualTo(new[] { "u1" }), "staged once");
            Assert.That(reads, Has.Count.EqualTo(1));
            Assert.That(reads.Single().Body!.Split("/users/u1?$select=").Length - 1, Is.EqualTo(1), "and read once");
        }
    }

    [Test]
    public async Task DeltaImport_ObjectNamedToReadAgainThatGraphCannotFind_IsLeftOutNeitherAFailureNorADeletionAsync()
    {
        // An object JIM created that Graph does not show yet, or one deleted since: either way this run says nothing of
        // it, and JIM judges the export from what it holds.
        Tenant.AddUser("u1", "Ada");
        var system = ConnectedSystem(Users("displayName"));
        var state = await FullImportStateAsync(system);

        var results = await DeltaAsync(system, state, objectsToReadAgain: Named("user", "not-there-yet"));

        var reads = DeltaRunGraphRequests().Where(r => r.RequestUri!.AbsolutePath == "/v1.0/$batch").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.SelectMany(r => r.ImportObjects), Is.Empty);
            Assert.That(results.Select(r => r.WarningMessage), Is.All.Null);
            Assert.That(reads, Has.Count.EqualTo(1), "asked for once, with no pause and no second attempt");
            Assert.That(ReadAgain(results), Is.Empty);
            Assert.That(results.Last().PersistedConnectorData, Is.Not.Null, "the run completes and records its links");
        }
    }

    [Test]
    public async Task DeltaImport_ManyObjectsNamedToReadAgain_AreReadTwentyABatchAsync()
    {
        var ids = Enumerable.Range(1, 25).Select(i => $"u{i}").ToList();
        foreach (var id in ids)
            Tenant.AddUser(id, $"User {id}");
        var system = ConnectedSystem(Users("displayName"));
        var state = await FullImportStateAsync(system);

        var results = await DeltaAsync(system, state, objectsToReadAgain: Named("user", [.. ids]));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.SelectMany(r => r.ImportObjects).Select(o => Values(o, "id").Single()), Is.EquivalentTo(ids));
            Assert.That(DeltaRunGraphRequests().Count(r => r.RequestUri!.AbsolutePath == "/v1.0/$batch"), Is.EqualTo(2), "25 reads are two batches of at most 20");
        }
    }

    [Test]
    public async Task DeltaImport_ObjectNamedToReadAgainOfAnObjectTypeNotSelected_IsNotReadAsync()
    {
        Tenant.AddUser("u1", "Ada");
        Tenant.AddGroup("g1", "Finance");
        var system = ConnectedSystem(Users("displayName"));
        var state = await FullImportStateAsync(system);

        var results = await DeltaAsync(system, state, objectsToReadAgain: Named("group", "g1"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.SelectMany(r => r.ImportObjects), Is.Empty);
            Assert.That(DeltaRunGraphRequests().Where(r => r.RequestUri!.AbsolutePath == "/v1.0/$batch"), Is.Empty);
        }
    }

    [Test]
    public async Task DeltaImport_ObjectsNamedForOneRun_AreNotReadByTheNextRunOfTheSameConnectorAsync()
    {
        // JIM names the objects before each Delta Import; a run it names none for must read none, even on a Connector
        // instance an earlier run was handed some for.
        Tenant.AddUser("u1", "Ada");
        var system = ConnectedSystem(Users("displayName"));
        var state = await FullImportStateAsync(system);
        var connector = new StubbedTransportGraphConnector(Tenant.Handler);

        var first = await RunAsync(connector, system, ConnectedSystemRunType.DeltaImport, state, objectsToReadAgain: Named("user", "u1"));
        _deltaRunStartsAt = Tenant.Handler.Requests.Count;
        var second = await RunAsync(connector, system, ConnectedSystemRunType.DeltaImport, first.Last().PersistedConnectorData);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.SelectMany(r => r.ImportObjects).Select(o => Values(o, "id").Single()), Is.EqualTo(new[] { "u1" }));
            Assert.That(second.SelectMany(r => r.ImportObjects), Is.Empty);
            Assert.That(DeltaRunGraphRequests().Where(r => r.RequestUri!.AbsolutePath == "/v1.0/$batch"), Is.Empty);
        }
    }

    [Test]
    public async Task FullImport_ObjectsNamedToReadAgain_ChangesNothingOfTheReadAsync()
    {
        // JIM hands them only to a Delta Import; a Connector handed them anyway reads every object once, as it does.
        Tenant.AddUser("u1", "Ada");
        Tenant.AddUser("u2", "Grace");
        var system = ConnectedSystem(Users("displayName"));

        var results = await RunAsync(new StubbedTransportGraphConnector(Tenant.Handler), system, ConnectedSystemRunType.FullImport, null,
            objectsToReadAgain: Named("user", "u1"));

        Assert.That(results.SelectMany(r => r.ImportObjects).Select(o => Values(o, "id").Single()), Is.EquivalentTo(new[] { "u1", "u2" }));
    }

    [Test]
    public void GetPhases_DeltaImport_DeclaresPreparingAndFetching()
    {
        var phases = new GraphConnector().GetPhases(ConnectedSystem(Users("displayName")), new ConnectedSystemRunProfile { Name = "Delta Import", RunType = ConnectedSystemRunType.DeltaImport });

        Assert.That(phases.Select(p => p.Key), Is.EqualTo(new[] { GraphConnectorPhases.Prepare, GraphConnectorPhases.Fetch }));
    }

    [Test]
    public async Task DescribeImportWatermark_FullImportState_DescribesEachObjectTypeByWhenItsLinkWasTakenAsync()
    {
        Tenant.AddUser("u1", "Ada");
        Tenant.AddGroup("g1", "Finance");
        var before = DateTime.UtcNow;
        var state = await FullImportStateAsync(ConnectedSystem(Users("displayName"), Groups("displayName")));

        var description = new GraphConnector().DescribeImportWatermark(state, Logger);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(description!.Kind, Is.EqualTo("delta link"));
            Assert.That(description.Points.Select(p => p.Scope), Is.EquivalentTo(new[] { "user", "group" }));
            Assert.That(description.Points.Select(p => p.Time), Is.All.GreaterThanOrEqualTo(before.AddSeconds(-1)));
        }
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("not json")]
    public void DescribeImportWatermark_NoReadableState_IsNull(string? persisted)
    {
        Assert.That(new GraphConnector().DescribeImportWatermark(persisted, Logger), Is.Null);
    }

    [Test]
    public void RemoveImportWatermark_LeavesNothing()
    {
        Assert.That(new GraphConnector().RemoveImportWatermark("""{"deltaLinks":{"user":"x"}}""", Logger), Is.Null);
    }

    private async Task<string> FullImportStateAsync(ConnectedSystem connectedSystem, int pageSize = 100)
    {
        var results = await RunAsync(connectedSystem, pageSize);
        _membersRequestedByTheFullImport = Tenant.MembersRequested.Count;
        return results.Last().PersistedConnectorData ?? throw new AssertionException("The Full Import persisted no state.");
    }

    private int _membersRequestedByTheFullImport;

    /// <summary>The objects a run's persisted state names for the next Delta Import to read again, each as <c>type:id</c>.</summary>
    private List<string> ReadAgain(List<ConnectedSystemImportResult> results) =>
        GraphImportState.Read(results.Last().PersistedConnectorData, Logger)!.ReadAgain
            .SelectMany(t => t.Value.Select(id => $"{t.Key}:{id}"))
            .ToList();

    private async Task<List<ConnectedSystemImportResult>> DeltaAsync(ConnectedSystem connectedSystem, string? persistedConnectorData, int pageSize = 100,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? objectsToReadAgain = null)
    {
        _deltaRunStartsAt = Tenant.Handler.Requests.Count;
        return await RunAsync(new StubbedTransportGraphConnector(Tenant.Handler), connectedSystem, ConnectedSystemRunType.DeltaImport,
            persistedConnectorData, pageSize, objectsToReadAgain);
    }

    /// <summary>The objects JIM hands a Delta Import to read because an export to them awaits confirmation (#3224).</summary>
    private static Dictionary<string, IReadOnlyList<string>> Named(string objectType, params string[] ids) => new() { [objectType] = ids };

    private int _deltaRunStartsAt;

    private List<StubHttpMessageHandler.RecordedRequest> DeltaRunGraphRequests() =>
        Tenant.Handler.Requests.Skip(_deltaRunStartsAt).Where(r => r.RequestUri!.Host == "graph.microsoft.com").ToList();

    /// <summary>Requests the Delta Import made for a whole collection rather than for its changes.</summary>
    private List<string> DeltaRunListRequests() => DeltaRunGraphRequests()
        .Where(r => r.RequestUri!.AbsolutePath is "/v1.0/users" or "/v1.0/groups" && Query(r, "$filter") == null)
        .Select(r => r.RequestUri!.ToString())
        .ToList();

    private static void AssertReadEveryObject(List<ConnectedSystemImportResult> results, params string[] ids)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.Select(r => r.CompleteRead), Is.All.True, "A run that cannot read the changes reads every object, on every page.");
            Assert.That(results.SelectMany(r => r.ImportObjects).Select(o => Values(o, "id").Single()), Is.EquivalentTo(ids));
            Assert.That(results.First().WarningErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.DeltaImportFallbackToFullImport));
            Assert.That(results.Last().PersistedConnectorData, Is.Not.Null, "A full read takes new links for the next Delta Import.");
        }
    }
}
