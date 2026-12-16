// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text;
using System.Text.Json.Nodes;
using JIM.TestGraphService;
using NUnit.Framework;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// The stand-in Microsoft Graph service can be told to answer reads from before the writes that precede them (#3220), as
/// Microsoft Graph does while its replicas catch up: a changed object still reads as it was, a created object is in no
/// list yet, and a group's members read as they were while Graph's changes already report who was added. It is what lets
/// a test prove, on purpose and every time, what a live tenant shows only when it happens to answer late.
/// </summary>
[TestFixture]
public class MockGraphTenantLagTests
{
    private const string GraphBase = "https://graph.microsoft.com/v1.0/";

    private MockGraphTenant _tenant = null!;

    [SetUp]
    public void SetUp()
    {
        _tenant = new MockGraphTenant { RecordsWrites = true };
        _tenant.AddUser("u1", "Ada", u => u["jobTitle"] = "Analyst");
        _tenant.AddUser("u2", "Grace", u => u["jobTitle"] = "Engineer");
        _tenant.AddGroup("g1", "Engineers");
        _tenant.Members["g1"] = [("user", "u1")];
    }

    #region Off by default

    [Test]
    public void Respond_NoLagSet_AWriteIsReadAtOnce()
    {
        Patch("users/u1", new JsonObject { ["jobTitle"] = "Senior Analyst" });
        var created = Create("users", NewUser("linus"));
        AddMember("g1", "u2");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JobTitleById("u1"), Is.EqualTo("Senior Analyst"));
            Assert.That(JobTitleInList("u1"), Is.EqualTo("Senior Analyst"));
            Assert.That(ListedIds("users"), Does.Contain(created));
            Assert.That(MemberIds("g1"), Is.EquivalentTo(new[] { "u1", "u2" }));
            Assert.That(_tenant.LagStatus, Is.EqualTo(new GraphLagStatus(GraphLag.None, 0, 0, 0)));
        }
    }

    #endregion

    #region A changed object reads as it was

    [Test]
    public void LagReads_PropertiesThenAChange_ListAndReadByIdAnswerTheEarlierValueUntilCaughtUp()
    {
        _tenant.LagReads(new GraphLag(Properties: true));

        Patch("users/u1", new JsonObject { ["jobTitle"] = "Senior Analyst" });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JobTitleById("u1"), Is.EqualTo("Analyst"), "a read by id answers from before the change");
            Assert.That(JobTitleInList("u1"), Is.EqualTo("Analyst"), "so does a list");
            Assert.That(JobTitleInList("u1", "users?$filter=startswith(displayName,'Ad')&$select=jobTitle"), Is.EqualTo("Analyst"), "and a filtered list");
            Assert.That(JobTitleById("u1"), Is.EqualTo("Analyst"), "for as long as the tenant is not caught up");
            Assert.That(JobTitleById("u2"), Is.EqualTo("Engineer"), "an object nothing wrote to is unaffected");
            Assert.That(_tenant.LagStatus.ObjectsBehind, Is.EqualTo(1));
        }

        var caughtUp = _tenant.CatchUp();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(caughtUp.ObjectsBehind, Is.EqualTo(1), "catching up says what had been held back");
            Assert.That(JobTitleById("u1"), Is.EqualTo("Senior Analyst"));
            Assert.That(JobTitleInList("u1"), Is.EqualTo("Senior Analyst"));
            Assert.That(_tenant.LagStatus.ObjectsBehind, Is.Zero);
        }
    }

    [Test]
    public void LagReads_PropertiesForTwoReads_TheThirdReadOfTheObjectAnswersTheChange()
    {
        _tenant.LagReads(new GraphLag(Properties: true, Reads: 2));

        Patch("users/u1", new JsonObject { ["jobTitle"] = "Senior Analyst" });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JobTitleById("u1"), Is.EqualTo("Analyst"), "first read");
            Assert.That(JobTitleInList("u1"), Is.EqualTo("Analyst"), "second read, in a list");
            Assert.That(JobTitleById("u1"), Is.EqualTo("Senior Analyst"), "third read");
            Assert.That(JobTitleInList("u1"), Is.EqualTo("Senior Analyst"));
        }
    }

    [Test]
    public void LagReads_PropertiesThenTwoChanges_ReadsAnswerFromBeforeTheFirst()
    {
        _tenant.LagReads(new GraphLag(Properties: true));

        Patch("users/u1", new JsonObject { ["jobTitle"] = "Senior Analyst" });
        Patch("users/u1", new JsonObject { ["jobTitle"] = "Principal Analyst" });

        Assert.That(JobTitleById("u1"), Is.EqualTo("Analyst"));
        _tenant.CatchUp();
        Assert.That(JobTitleById("u1"), Is.EqualTo("Principal Analyst"));
    }

    [Test]
    public void LagReads_Properties_ADeltaRoundStillReportsTheObjectChangedWithItsNewValue()
    {
        var link = DeltaLink("users", "jobTitle");
        _tenant.LagReads(new GraphLag(Properties: true));

        Patch("users/u1", new JsonObject { ["jobTitle"] = "Senior Analyst" });

        var reported = Round(link).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)reported["id"], Is.EqualTo("u1"));
            Assert.That((string?)reported["jobTitle"], Is.EqualTo("Senior Analyst"), "Graph's changes are not answered by the replica the read is");
            Assert.That(JobTitleById("u1"), Is.EqualTo("Analyst"), "so the two disagree, which is what a Delta Import must cope with");
        }
    }

    [Test]
    public void LagReads_PropertiesSetAfterAChange_TheEarlierChangeIsReadAtOnce()
    {
        Patch("users/u1", new JsonObject { ["jobTitle"] = "Senior Analyst" });

        _tenant.LagReads(new GraphLag(Properties: true));

        Assert.That(JobTitleById("u1"), Is.EqualTo("Senior Analyst"), "only writes made while lagging are held back");
    }

    [Test]
    public void LagReads_SwitchedOff_ShowsWhatWasHeldBack()
    {
        _tenant.LagReads(new GraphLag(Properties: true, Creations: true, Members: true));
        Patch("users/u1", new JsonObject { ["jobTitle"] = "Senior Analyst" });
        var created = Create("users", NewUser("linus"));
        AddMember("g1", "u2");

        var status = _tenant.LagReads(GraphLag.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status, Is.EqualTo(new GraphLagStatus(GraphLag.None, 0, 0, 0)));
            Assert.That(JobTitleById("u1"), Is.EqualTo("Senior Analyst"));
            Assert.That(ListedIds("users"), Does.Contain(created));
            Assert.That(MemberIds("g1"), Is.EquivalentTo(new[] { "u1", "u2" }));
        }
    }

    #endregion

    #region A created object is in no list yet

    [Test]
    public void LagReads_CreationsThenACreate_ListsAndDeltaRoundsLeaveItOutUntilCaughtUpAndAReadByIdFindsIt()
    {
        var link = DeltaLink("users", "displayName");
        _tenant.LagReads(new GraphLag(Creations: true));

        var created = Create("users", NewUser("linus"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ListedIds("users"), Is.EquivalentTo(new[] { "u1", "u2" }), "a list does not hold it yet");
            Assert.That(ListedIds("users?$filter=startswith(displayName,'linus')&$select=id"), Is.Empty, "nor a filtered list");
            Assert.That(Round(link), Is.Empty, "nor do Graph's changes report it");
            Assert.That((string?)Send(HttpMethod.Get, $"users/{created}?$select=displayName")["displayName"], Is.EqualTo("linus"), "a read by id finds it");
            Assert.That(_tenant.LagStatus.CreationsUnlisted, Is.EqualTo(1));
        }

        _tenant.CatchUp();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ListedIds("users"), Is.EquivalentTo(new[] { "u1", "u2", created }));
            Assert.That(Round(link).Select(e => (string?)e["id"]), Is.EqualTo(new[] { created }), "the round after it is listed reports it, once");
        }
    }

    [Test]
    public void LagReads_CreationsForOneRead_TheSecondListReadHoldsItAndTheNextDeltaRoundReportsIt()
    {
        var link = DeltaLink("groups", "displayName");
        _tenant.LagReads(new GraphLag(Creations: true, Reads: 1));

        var created = Create("groups", new JsonObject { ["displayName"] = "Analysts" });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ListedIds("groups"), Is.EquivalentTo(new[] { "g1" }), "first list read");
            Assert.That(ListedIds("groups"), Is.EquivalentTo(new[] { "g1", created }), "second list read");
            Assert.That(Round(link).Select(e => (string?)e["id"]), Is.EqualTo(new[] { created }));
        }
    }

    [Test]
    public void LagReads_CreationsThenTheNewObjectIsChanged_NoDeltaRoundReportsItUntilItIsListed()
    {
        var link = DeltaLink("users", "jobTitle");
        _tenant.LagReads(new GraphLag(Creations: true));
        var created = Create("users", NewUser("linus"));

        Patch($"users/{created}", new JsonObject { ["jobTitle"] = "Engineer" });

        Assert.That(Round(link), Is.Empty, "a change to an object Graph's changes have not reported made is not reported either");
        _tenant.CatchUp();
        var reported = Round(link).Single();
        Assert.That(((string?)reported["id"], (string?)reported["jobTitle"]), Is.EqualTo(((string?)created, (string?)"Engineer")));
    }

    #endregion

    #region A group's members read as they were

    [Test]
    public void LagReads_MembersThenAMemberAdded_TheMembersReadAsBeforeWhileTheDeltaRoundReportsWhoWasAdded()
    {
        var link = DeltaLink("groups", "displayName,members");
        _tenant.LagReads(new GraphLag(Members: true));

        AddMember("g1", "u2");

        var reported = Round(link).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MemberIds("g1"), Is.EqualTo(new[] { "u1" }), "the members are answered from before the addition");
            Assert.That(reported["members@delta"]!.AsArray().Select(m => ((string?)m!["id"], m["@removed"] != null)),
                Is.EqualTo(new[] { ((string?)"u2", false) }), "Graph's changes report who was added");
            Assert.That(_tenant.LagStatus.MembershipsBehind, Is.EqualTo(1));
        }

        _tenant.CatchUp();

        Assert.That(MemberIds("g1"), Is.EquivalentTo(new[] { "u1", "u2" }));
    }

    [Test]
    public void LagReads_MembersThenAMemberRemoved_TheMembersReadAsBeforeWhileTheDeltaRoundReportsWhoWasRemoved()
    {
        var link = DeltaLink("groups", "displayName,members");
        _tenant.LagReads(new GraphLag(Members: true));

        Send(HttpMethod.Delete, "groups/g1/members/u1/$ref");

        var reported = Round(link).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MemberIds("g1"), Is.EqualTo(new[] { "u1" }), "the members are answered from before the removal");
            Assert.That(reported["members@delta"]!.AsArray().Select(m => ((string?)m!["id"], m["@removed"] != null)),
                Is.EqualTo(new[] { ((string?)"u1", true) }), "Graph's changes report who was removed");
        }

        _tenant.CatchUp();

        Assert.That(MemberIds("g1"), Is.Empty);
    }

    [Test]
    public void LagReads_MembersForTwoReads_TheThirdReadOfTheMembersAnswersTheChange()
    {
        _tenant.LagReads(new GraphLag(Members: true, Reads: 2));

        AddMember("g1", "u2");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(MemberIds("g1"), Is.EqualTo(new[] { "u1" }), "first read");
            Assert.That(MemberIds("g1"), Is.EqualTo(new[] { "u1" }), "second read");
            Assert.That(MemberIds("g1"), Is.EquivalentTo(new[] { "u1", "u2" }), "third read");
        }
    }

    [Test]
    public void LagReads_MembersThenAGroupCreatedWithMembers_TheNewGroupIsListedAndReadButItsMembersAreNotFoundYet()
    {
        var link = DeltaLink("groups", "displayName,members");
        _tenant.LagReads(new GraphLag(Members: true));

        var created = Create("groups", new JsonObject
        {
            ["displayName"] = "Analysts",
            ["members@odata.bind"] = new JsonArray($"{GraphBase}directoryObjects/u1", $"{GraphBase}directoryObjects/u2")
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ListedIds("groups"), Does.Contain(created), "a list holds the new group");
            Assert.That((string?)Send(HttpMethod.Get, $"groups/{created}?$select=displayName")["displayName"], Is.EqualTo("Analysts"), "and a read by id finds it");
            Assert.That(StatusOf(HttpMethod.Get, $"groups/{created}/members?$select=id"), Is.EqualTo(404), "but a read of its members does not find the group yet, as Graph answers for a group just made");
            Assert.That(Round(link).Single()["members@delta"]!.AsArray().Select(m => (string?)m!["id"]), Is.EquivalentTo(new[] { "u1", "u2" }),
                "while Graph's changes report it with the members it was made with");
        }

        _tenant.CatchUp();

        Assert.That(MemberIds(created), Is.EquivalentTo(new[] { "u1", "u2" }));
    }

    #endregion

    #region Falling behind again

    [Test]
    public void FallBehind_AfterCatchingUp_AnswersFromBeforeTheWriteAgainForTheReadsAsked()
    {
        _tenant.LagReads(new GraphLag(Properties: true, Members: true));
        Patch("users/u1", new JsonObject { ["jobTitle"] = "Senior Analyst" });
        AddMember("g1", "u2");
        _tenant.CatchUp();
        Assert.That(JobTitleById("u1"), Is.EqualTo("Senior Analyst"), "arrange: caught up");

        var status = _tenant.FallBehind(reads: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((status.ObjectsBehind, status.MembershipsBehind), Is.EqualTo((1, 1)));
            Assert.That(JobTitleById("u1"), Is.EqualTo("Analyst"), "a replica that never received the write answers a later read");
            Assert.That(JobTitleById("u1"), Is.EqualTo("Senior Analyst"), "for the one read asked");
            Assert.That(MemberIds("g1"), Is.EqualTo(new[] { "u1" }));
            Assert.That(MemberIds("g1"), Is.EquivalentTo(new[] { "u1", "u2" }));
        }
    }

    [Test]
    public void FallBehind_NothingHadCaughtUp_HoldsNothingBack()
    {
        Patch("users/u1", new JsonObject { ["jobTitle"] = "Senior Analyst" });

        var status = _tenant.FallBehind(reads: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.ObjectsBehind, Is.Zero);
            Assert.That(JobTitleById("u1"), Is.EqualTo("Senior Analyst"));
        }
    }

    #endregion

    #region What a write that is not lagging reports

    [Test]
    public void Respond_MembershipWritesWhenRecordingWrites_DeltaRoundReportsWhoWasAddedAndRemoved()
    {
        var link = DeltaLink("groups", "displayName,members");

        AddMember("g1", "u2");
        Send(HttpMethod.Delete, "groups/g1/members/u1/$ref");

        var reported = Round(link).SelectMany(e => e["members@delta"]?.AsArray().Select(m => ((string?)m!["id"], m["@removed"] != null)) ?? []).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reported, Is.EqualTo(new[] { ((string?)"u2", false), ((string?)"u1", true) }), "as Graph reports a changed membership");
            Assert.That(MemberIds("g1"), Is.EqualTo(new[] { "u2" }), "and with no lag the members agree with it");
        }
    }

    #endregion

    #region The request log

    [Test]
    public void Respond_LoggingRequests_RecordsEachRequestAndEachOfABatchs()
    {
        _tenant.LogsRequests = true;

        Send(HttpMethod.Get, "users/u1?$select=jobTitle");
        Send(HttpMethod.Post, "$batch", new JsonObject
        {
            ["requests"] = new JsonArray(
                new JsonObject { ["id"] = "1", ["method"] = "PATCH", ["url"] = "/users/u1", ["body"] = new JsonObject { ["jobTitle"] = "Senior Analyst" } },
                new JsonObject { ["id"] = "2", ["method"] = "GET", ["url"] = "/groups/g1/members?$select=id" })
        });

        Assert.That(_tenant.RequestLog, Is.EqualTo(new[]
        {
            new GraphRequestLogEntry("GET", "users/u1", 200),
            new GraphRequestLogEntry("PATCH", "users/u1", 204),
            new GraphRequestLogEntry("GET", "groups/g1/members", 200)
        }));
    }

    [Test]
    public void Respond_NotLoggingRequests_KeepsNone()
    {
        Send(HttpMethod.Get, "users/u1?$select=jobTitle");

        Assert.That(_tenant.RequestLog, Is.Empty, "a scale run makes millions of requests, so the log is kept only when asked for");
    }

    #endregion

    private void Patch(string path, JsonObject body) => Send(new HttpMethod("PATCH"), path, body);

    private string Create(string collection, JsonObject body) => (string)Send(HttpMethod.Post, collection, body)["id"]!;

    private void AddMember(string groupId, string memberId) =>
        Send(HttpMethod.Post, $"groups/{groupId}/members/$ref", new JsonObject { ["@odata.id"] = $"{GraphBase}directoryObjects/{memberId}" });

    private string? JobTitleById(string id) => (string?)Send(HttpMethod.Get, $"users/{id}?$select=jobTitle")["jobTitle"];

    private string? JobTitleInList(string id, string list = "users?$select=jobTitle") =>
        (string?)Send(HttpMethod.Get, list)["value"]!.AsArray().Single(u => (string?)u!["id"] == id)!["jobTitle"];

    private List<string> ListedIds(string list) =>
        Send(HttpMethod.Get, list)["value"]!.AsArray().Select(o => (string)o!["id"]!).ToList();

    private List<string> MemberIds(string groupId) => ListedIds($"groups/{groupId}/members?$select=id");

    private static JsonObject NewUser(string name) => new()
    {
        ["displayName"] = name,
        ["userPrincipalName"] = $"{name}@contoso.com",
        ["passwordProfile"] = new JsonObject { ["password"] = "not-a-real-password" }
    };

    /// <summary>The link a round of changes starts from, tracking the properties named.</summary>
    private string DeltaLink(string collection, string select)
    {
        var link = (string)Send(HttpMethod.Get, $"{collection}/delta?$select={select}&$deltatoken=latest")["@odata.deltaLink"]!;
        return link[GraphBase.Length..];
    }

    /// <summary>Every entry of the round a link starts.</summary>
    private List<JsonObject> Round(string link)
    {
        var entries = new List<JsonObject>();
        string? next = link;
        while (next != null)
        {
            var page = Send(HttpMethod.Get, next);
            entries.AddRange(page["value"]!.AsArray().Select(e => e!.AsObject()));
            next = ((string?)page["@odata.nextLink"])?[GraphBase.Length..];
        }

        return entries;
    }

    private int StatusOf(HttpMethod method, string path)
    {
        using var response = _tenant.Respond(new HttpRequestMessage(method, $"{GraphBase}{path}"));
        return (int)response.StatusCode;
    }

    private JsonObject Send(HttpMethod method, string path, JsonObject? body = null)
    {
        using var request = new HttpRequestMessage(method, $"{GraphBase}{path}");
        if (body != null)
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = _tenant.Respond(request);
        Assert.That((int)response.StatusCode, Is.LessThan(400), $"{method} {path}");
        var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        return string.IsNullOrEmpty(text) ? [] : JsonNode.Parse(text)!.AsObject();
    }
}
