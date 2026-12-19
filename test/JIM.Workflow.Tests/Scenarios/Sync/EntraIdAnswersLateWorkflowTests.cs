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
/// What JIM does when Microsoft Graph answers late, proven on purpose (#3220): the Microsoft Entra ID Connector as it
/// ships, against the simulated tenant the integration stack serves as a stand-in for Microsoft Graph, through JIM's own
/// import, synchronisation and export. The tenant is told to answer reads from before the writes JIM has just made
/// (<see cref="MockGraphTenant.LagReads"/>), which a live tenant does only when it happens to, so until now each of
/// these behaviours had been seen working in a live run without a test that makes it happen.
/// <para>
/// Nothing here waits: every wait the Connector takes returns at once (<see cref="InProcessGraphConnector"/>), the
/// tenant catches up when the test says so, and the settling window is passed by moving the time a change was exported
/// back (<see cref="MoveTimePastTheSettlingWindow"/>).
/// </para>
/// </summary>
[TestFixture]
public class EntraIdAnswersLateWorkflowTests
{
    private const string Source = "HR";
    private const string Target = "Entra ID";
    private const string Ada = "Ada";
    private const string Grace = "Grace";
    private const string Linus = "Linus";
    private const string Engineering = "Engineering";
    private const string Research = "Research";
    private const string HeldStatement = "We exported a change, and this import does not show it yet.";
    private const string HeldCreateStatement = "We exported the creation of this object, and this import read every object and does not list it yet.";
    private const string HeldCreateNotReturnedStatement = "We exported the creation of this object, and this import did not return it yet.";
    private const string CreateNotReturnedStatement = "The Create export succeeded, but this import did not return the object";

    /// <summary>The reads of a changed object a Delta Import makes before it gives up on Graph agreeing with itself: one, and four more.</summary>
    private const int ReadsBeforeGivingUp = 5;

    private WorkflowTestHarness _harness = null!;
    private MockGraphTenant _tenant = null!;

    /// <summary>What the source holds, and so what the next import from it returns.</summary>
    private readonly Dictionary<string, (string Title, string Department)> _sourceUsers = new();
    private readonly Dictionary<string, List<string>> _sourceGroups = new();
    private readonly Dictionary<string, Guid> _sourceIds = new();

    [SetUp]
    public void SetUp()
    {
        _harness = new WorkflowTestHarness();
        _tenant = new MockGraphTenant { RecordsWrites = true, LogsRequests = true };
        _sourceUsers.Clear();
        _sourceGroups.Clear();
        _sourceIds.Clear();

        foreach (var name in new[] { Ada, Grace, Linus, Engineering, Research })
            _sourceIds[name] = Guid.NewGuid();

        _sourceUsers[Ada] = ("Analyst", "Research");
        _sourceUsers[Grace] = ("Engineer", "Research");
        _sourceGroups[Engineering] = [Ada];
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

    #region A changed attribute Graph still reads as it was

    /// <summary>
    /// The whole cycle for a changed attribute: the export, an import Graph answers with the earlier value, the
    /// synchronisation that follows, the next export, and the import after Graph has caught up.
    /// <para>
    /// For a Delta Import this is also the Connector reading the object again (#3198): Graph's changes report the new
    /// value while its read by id answers the earlier one, so the Connector reads the object again, four times, before
    /// handing over what it read and naming the object for the next Delta Import to read.
    /// </para>
    /// </summary>
    [TestCase(ConnectedSystemRunType.DeltaImport, ConnectedSystemRunType.FullSynchronisation, true)]
    [TestCase(ConnectedSystemRunType.DeltaImport, ConnectedSystemRunType.DeltaSynchronisation, true)]
    [TestCase(ConnectedSystemRunType.DeltaImport, ConnectedSystemRunType.DeltaSynchronisation, false)]
    [TestCase(ConnectedSystemRunType.FullImport, ConnectedSystemRunType.FullSynchronisation, true)]
    [TestCase(ConnectedSystemRunType.FullImport, ConnectedSystemRunType.DeltaSynchronisation, true)]
    [TestCase(ConnectedSystemRunType.FullImport, ConnectedSystemRunType.FullSynchronisation, false)]
    public async Task ExportedAttributeChange_GraphStillReadsTheEarlierValue_IsHeldUntilGraphCatchesUpAndNeverSentAgainAsync(
        ConnectedSystemRunType importType, ConnectedSystemRunType synchronisation, bool enforceState)
    {
        await SetUpAsync(enforceState);
        await ProvisionAsync();
        var adaId = UserId(Ada);
        var ada = TargetCso(adaId);

        // A job title changes at the source and is exported; Graph accepts it, and goes on reading the title from before.
        _tenant.LagReads(new GraphLag(Properties: true));
        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        var exported = ExportedChanges(ada, "jobTitle");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exported, Has.Count.EqualTo(1), "arrange: the job title was exported");
            Assert.That((string?)_tenant.User(adaId)!["jobTitle"], Is.EqualTo("Senior Analyst"), "arrange: Graph holds the change");
            Assert.That(_tenant.LagStatus.ObjectsBehind, Is.EqualTo(1), "arrange: and reads it as it was");
        }

        var mark = Mark();
        var import = await ImportTargetAsync(importType);
        await _harness.TakeSnapshotAsync($"After the {importType} Graph answered late");
        AssertHeld(import, ada, exported);
        if (importType == ConnectedSystemRunType.DeltaImport)
        {
            Assert.That(ReadsById("users", adaId, mark), Is.EqualTo(ReadsBeforeGivingUp),
                "the Connector read the object again, four times, when its read disagreed with the change Graph reported");
        }

        // The import wrote the earlier title onto the object, so the synchronisation finds it differing from what the
        // Metaverse wants. It stages nothing for it: the change is held.
        await SynchroniseTargetAsync(synchronisation);
        await _harness.TakeSnapshotAsync($"After the {synchronisation}");
        AssertStillHeldAsExported(ada, exported, $"after the {synchronisation}");

        mark = Mark();
        await _harness.ExecuteExportAsync(Target);
        Assert.That(Since(mark).Where(request => request.Path.Contains(adaId)), Is.Empty,
            "the next export asks nothing of Graph for the object: its change is held, not queued again");

        // Graph catches up, and the import that shows the value confirms the export.
        _tenant.CatchUp();
        mark = Mark();
        import = await ImportTargetAsync(importType);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PendingExportsOf(ada), Is.Empty, "an import that shows the value confirms the export");
            Assert.That(ItemsOf(import, ada).Select(item => item.ErrorType),
                Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "and reports no error for the object");
            Assert.That(StringValueOf(ada, "jobTitle"), Is.EqualTo("Senior Analyst"));
            if (importType == ConnectedSystemRunType.DeltaImport)
            {
                Assert.That(ReadsById("users", adaId, mark), Is.EqualTo(1),
                    "Graph reported no further change to the object: the Delta Import read it because the one before named it to be read again");
            }
        }

        // And nothing is left to do for it.
        await SynchroniseTargetAsync(synchronisation);
        mark = Mark();
        await _harness.ExecuteExportAsync(Target);
        Assert.That(Since(mark).Where(IsWrite), Is.Empty, "nothing is written to Graph once the change is confirmed");
    }

    /// <summary>
    /// Reading again is enough when Graph catches up within the run (#3198): the third read of the object agrees with
    /// the change Graph reported, so the import stages the new value and confirms the export there and then.
    /// </summary>
    [Test]
    public async Task ExportedAttributeChange_GraphAnswersTheThirdReadOfTheObject_TheDeltaImportReadsItAgainAndConfirmsTheExportAsync()
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();
        var adaId = UserId(Ada);
        var ada = TargetCso(adaId);

        _tenant.LagReads(new GraphLag(Properties: true, Reads: 2));
        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        Assert.That(ExportedChanges(ada, "jobTitle"), Has.Count.EqualTo(1), "arrange: the job title was exported");

        var mark = Mark();
        var import = await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadsById("users", adaId, mark), Is.EqualTo(3), "the object was read, and read again twice, until its read agreed with the change Graph reported");
            Assert.That(PendingExportsOf(ada), Is.Empty, "the import confirms the export");
            Assert.That(ItemsOf(import, ada).Select(item => item.InformationMessage), Is.All.Null, "with nothing held to say");
            Assert.That(ItemsOf(import, ada).Select(item => item.ErrorType),
                Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet));
            Assert.That(StringValueOf(ada, "jobTitle"), Is.EqualTo("Senior Analyst"));
        }
    }

    #endregion

    #region A created object no list holds yet

    /// <summary>
    /// The whole cycle for an object JIM created that a Full Import does not list yet: held, not created a second time,
    /// and confirmed by the import that lists it.
    /// </summary>
    [TestCase(ConnectedSystemRunType.FullSynchronisation)]
    [TestCase(ConnectedSystemRunType.DeltaSynchronisation)]
    public async Task ExportedCreate_AFullImportDoesNotListItYet_IsHeldUntilGraphListsItAndNeverCreatedAgainAsync(ConnectedSystemRunType synchronisation)
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        // A person joins at the source and is created in Graph, which does not list the new user yet.
        _tenant.LagReads(new GraphLag(Creations: true));
        _sourceUsers[Linus] = ("Engineer", "Development");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        var linusId = UserId(Linus);
        var create = _harness.SyncRepo.PendingExports.Values.Single(pe => pe.ChangeType == PendingExportChangeType.Create);
        var linusCsoId = create.ConnectedSystemObjectId;
        var exportedAt = create.AttributeValueChanges.Select(c => c.LastExportedAt).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(create.Status, Is.EqualTo(PendingExportStatus.Exported), "arrange: the creation was exported");
            Assert.That(_tenant.LagStatus.CreationsUnlisted, Is.EqualTo(1), "arrange: and Graph does not list the user yet");
        }

        var import = await ImportTargetAsync(ConnectedSystemRunType.FullImport);
        await _harness.TakeSnapshotAsync("After the Full Import that does not list the user");
        var items = AllItemsOf(import);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items.Select(item => item.InformationMessage).Where(message => message != null),
                Has.Exactly(1).StartsWith(HeldCreateStatement), "the import says the creation awaits confirmation");
            Assert.That(items.Where(item => item.InformationMessage != null).ToList(), Has.Count.EqualTo(1),
                "and says it once: the import read every object, so it is not also said to have not returned the user");
            Assert.That(items.Select(item => item.ErrorType),
                Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "a hold is not an error");
            Assert.That(import.WarningMessage, Is.Null, "nor a warning");
        }

        await SynchroniseTargetAsync(synchronisation);
        var queued = _harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == linusCsoId).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(queued.Select(pe => (pe.ChangeType, pe.Status)), Is.EqualTo(new[] { (PendingExportChangeType.Create, PendingExportStatus.Exported) }),
                "the creation is still exported and awaiting confirmation");
            Assert.That(queued.SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Status),
                Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
            Assert.That(queued.SelectMany(pe => pe.AttributeValueChanges).Select(c => c.LastExportedAt), Is.EqualTo(exportedAt));
        }

        var mark = Mark();
        await _harness.ExecuteExportAsync(Target);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Since(mark).Where(IsWrite), Is.Empty, "the next export does not create the user again, or write anything else");
            Assert.That(Since(mark).Where(request => request.Path.Contains(linusId)), Is.Empty, "it asks nothing of Graph for the user");
        }

        _tenant.CatchUp();
        await ImportTargetAsync(ConnectedSystemRunType.FullImport);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == linusCsoId), Is.Empty,
                "an import that lists the user confirms its creation");
            Assert.That(_tenant.Users.Count(user => (string?)user["displayName"] == Linus), Is.EqualTo(1), "and Graph holds one such user");
        }
    }

    /// <summary>
    /// A Delta Import is told only what Graph's changes report, and they do not report the new user yet. JIM has the
    /// Connector read each object whose export awaits confirmation (#3224), so the import reads the user by the id the
    /// creation was given, finds it, and confirms the creation, without waiting for Graph to report it. Inside the
    /// window or after it makes no difference: the read shows the user.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ExportedCreate_ADeltaImportIsNotToldOfItYet_ReadsTheObjectByItsIdAndConfirmsTheCreationAsync(bool theWindowHasPassed)
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _tenant.LagReads(new GraphLag(Creations: true));
        _sourceUsers[Linus] = ("Engineer", "Development");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        var linusId = UserId(Linus);
        var create = _harness.SyncRepo.PendingExports.Values.Single(pe => pe.ChangeType == PendingExportChangeType.Create);
        var linusCsoId = create.ConnectedSystemObjectId;
        Assert.That(create.Status, Is.EqualTo(PendingExportStatus.Exported), "arrange: the creation was exported");
        if (theWindowHasPassed)
            MoveTimePastTheSettlingWindow(linusCsoId);

        var mark = Mark();
        var import = await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);
        await _harness.TakeSnapshotAsync("After the Delta Import Graph did not report the user to");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_tenant.LagStatus.CreationsUnlisted, Is.EqualTo(1), "arrange: Graph still reports the user to nothing");
            Assert.That(Since(mark).Where(request => request.Path == $"users/{linusId}").Select(request => (request.Method, request.Status)),
                Is.EqualTo(new[] { ("GET", 200) }), "the Delta Import read the user by its id, once, because its creation awaits confirmation");
            Assert.That(_harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == linusCsoId), Is.Empty,
                "and confirms the creation");
            Assert.That(AllItemsOf(import).Select(item => item.ErrorType),
                Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "it reports no error");
            Assert.That(import.WarningMessage, Is.Null, "or warning");
            Assert.That(_harness.SyncRepo.ConnectedSystemObjects[linusCsoId!.Value].Status, Is.EqualTo(ConnectedSystemObjectStatus.Normal),
                "the object is no longer awaiting provisioning");
        }

        await SynchroniseTargetAsync(ConnectedSystemRunType.DeltaSynchronisation);
        mark = Mark();
        await _harness.ExecuteExportAsync(Target);
        Assert.That(Since(mark).Where(IsWrite), Is.Empty, "the next export writes nothing to Graph: the user is not created again");

        // Graph reporting the user later changes nothing.
        _tenant.CatchUp();
        await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_harness.SyncRepo.PendingExports.Values, Is.Empty, "nothing is left to export");
            Assert.That(_tenant.Users.Count(user => (string?)user["displayName"] == Linus), Is.EqualTo(1), "and Graph holds one such user");
        }
    }

    /// <summary>
    /// When Graph cannot find the new user by its id either, a Delta Import inside the window holds the creation and
    /// says so on an item for the object (#3224), where it used to say nothing. Nothing is sent again, and the Delta
    /// Import whose read finds the user confirms the creation.
    /// </summary>
    [Test]
    public async Task ExportedCreate_ADeltaImportIsNotToldOfItAndGraphCannotFindItByItsId_IsHeldAndSaidSoUntilTheReadFindsItAsync()
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _tenant.LagReads(new GraphLag(Creations: true));
        _sourceUsers[Linus] = ("Engineer", "Development");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        var linusId = UserId(Linus);
        var create = _harness.SyncRepo.PendingExports.Values.Single(pe => pe.ChangeType == PendingExportChangeType.Create);
        var linusCsoId = create.ConnectedSystemObjectId;
        var exportedAt = create.AttributeValueChanges.Select(c => c.LastExportedAt).ToList();

        _tenant.NotYetReadable[linusId] = 1;
        var mark = Mark();
        var import = await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);
        await _harness.TakeSnapshotAsync("After the Delta Import that could not find the user");
        var items = AllItemsOf(import);
        var queued = _harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == linusCsoId).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Since(mark).Where(request => request.Path == $"users/{linusId}").Select(request => request.Status), Is.EqualTo(new[] { 404 }),
                "arrange: the Delta Import read the user by its id, and Graph could not find it");
            Assert.That(items.Where(item => item.ConnectedSystemObjectId == linusCsoId).Select(item => item.InformationMessage),
                Has.Exactly(1).StartsWith(HeldCreateNotReturnedStatement), "the import says on an item for the object that its creation awaits confirmation");
            Assert.That(items.Select(item => item.ErrorType),
                Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "a hold is not an error");
            Assert.That(import.WarningMessage, Is.Null, "nor a warning");
            Assert.That(queued.Select(pe => (pe.ChangeType, pe.Status)), Is.EqualTo(new[] { (PendingExportChangeType.Create, PendingExportStatus.Exported) }),
                "the creation is still exported and awaiting confirmation");
            Assert.That(queued.SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Status),
                Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
            Assert.That(queued.SelectMany(pe => pe.AttributeValueChanges).Select(c => c.LastExportedAt), Is.EqualTo(exportedAt));
        }

        await SynchroniseTargetAsync(ConnectedSystemRunType.DeltaSynchronisation);
        mark = Mark();
        await _harness.ExecuteExportAsync(Target);
        Assert.That(Since(mark), Is.Empty, "the next export asks nothing of Graph: the user is not created again");

        // Graph still reports the user to nothing, but now finds it by its id.
        await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_tenant.LagStatus.CreationsUnlisted, Is.EqualTo(1), "arrange: Graph still reports the user to nothing");
            Assert.That(_harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == linusCsoId), Is.Empty,
                "the Delta Import whose read finds the user confirms its creation");
            Assert.That(_tenant.Users.Count(user => (string?)user["displayName"] == Linus), Is.EqualTo(1), "and Graph holds one such user");
        }
    }

    /// <summary>
    /// Once the window has passed, a Delta Import that is not told of the new user and cannot find it by its id reports
    /// the creation as not confirmed (#3224), where it used to say nothing for as long as Graph reported nothing, and the
    /// Create is sent again. The Connector first asks Graph for the user by the id the first send was given, finds it,
    /// and makes no second user.
    /// </summary>
    [Test]
    public async Task ExportedCreate_TheSettlingWindowPassesAndADeltaImportNeitherIsToldOfItNorFindsItByItsId_IsReportedNotConfirmedAndTheCreateSentAgainMakesNoSecondObjectAsync()
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _tenant.LagReads(new GraphLag(Creations: true));
        _sourceUsers[Linus] = ("Engineer", "Development");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        var linusId = UserId(Linus);
        var create = _harness.SyncRepo.PendingExports.Values.Single(pe => pe.ChangeType == PendingExportChangeType.Create);
        var linusCsoId = create.ConnectedSystemObjectId;

        MoveTimePastTheSettlingWindow(linusCsoId);
        _tenant.NotYetReadable[linusId] = 1;
        var import = await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);
        await _harness.TakeSnapshotAsync("After the Delta Import outside the window that could not find the user");
        var items = AllItemsOf(import);
        var queued = _harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == linusCsoId).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items.Where(item => item.ConnectedSystemObjectId == linusCsoId).Select(item => item.ErrorType),
                Is.EqualTo(new[] { (ActivityRunProfileExecutionItemErrorType?)ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed }),
                "outside the window the import reports the creation as not confirmed");
            Assert.That(items.Where(item => item.ConnectedSystemObjectId == linusCsoId).Select(item => item.ErrorMessage),
                Has.All.StartsWith(CreateNotReturnedStatement), "and says the import did not return the object");
            Assert.That(items.Select(item => item.InformationMessage).Where(message => message != null), Is.Empty, "it does not say it is waiting");
            Assert.That(queued.Select(pe => (pe.ChangeType, pe.Status)), Is.EqualTo(new[] { (PendingExportChangeType.Create, PendingExportStatus.ExportNotConfirmed) }),
                "the creation is marked to be sent again, still as a creation");
        }

        await SynchroniseTargetAsync(ConnectedSystemRunType.DeltaSynchronisation);
        var mark = Mark();
        await _harness.ExecuteExportAsync(Target);
        var sent = Since(mark).Select(request => (request.Method, request.Path, request.Status)).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sent, Is.EqualTo(new[] { ("GET", $"users/{linusId}", 200), ("PATCH", $"users/{linusId}", 204) }),
                "the Create sent again first asks Graph for the user the first send made, finds it, and updates it: it creates no second user");
            Assert.That(_tenant.Users.Count(user => (string?)user["displayName"] == Linus), Is.EqualTo(1));
        }

        await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);
        Assert.That(_harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == linusCsoId), Is.Empty,
            "and the Delta Import that reads the user confirms its creation");
    }

    #endregion

    #region A group's members Graph still reads as they were

    /// <summary>
    /// The whole cycle for a member added to a group whose members Graph goes on reading as they were, while its changes
    /// already report the addition.
    /// <para>
    /// For a Delta Import this is also the Connector reading the members again (#3200): the members it read do not hold
    /// the member Graph reported added, so it reads them again, four times, before handing over what it read and naming
    /// the group for the next Delta Import to read.
    /// </para>
    /// </summary>
    [TestCase(ConnectedSystemRunType.DeltaImport, ConnectedSystemRunType.FullSynchronisation, true)]
    [TestCase(ConnectedSystemRunType.DeltaImport, ConnectedSystemRunType.DeltaSynchronisation, true)]
    [TestCase(ConnectedSystemRunType.DeltaImport, ConnectedSystemRunType.FullSynchronisation, false)]
    [TestCase(ConnectedSystemRunType.FullImport, ConnectedSystemRunType.FullSynchronisation, true)]
    [TestCase(ConnectedSystemRunType.FullImport, ConnectedSystemRunType.DeltaSynchronisation, true)]
    [TestCase(ConnectedSystemRunType.FullImport, ConnectedSystemRunType.DeltaSynchronisation, false)]
    public async Task ExportedMemberAddition_GraphStillReadsTheMembersAsTheyWere_IsHeldUntilGraphCatchesUpAndNeverSentAgainAsync(
        ConnectedSystemRunType importType, ConnectedSystemRunType synchronisation, bool enforceState)
    {
        await SetUpAsync(enforceState);
        await ProvisionAsync();
        var groupId = GroupId(Engineering);
        var group = TargetCso(groupId);

        // A member is added at the source and exported; Graph accepts it, and goes on reading the members from before.
        _tenant.LagReads(new GraphLag(Members: true));
        _sourceGroups[Engineering].Add(Grace);
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        var exported = ExportedChanges(group, "members");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exported.Select(c => c.ChangeType), Is.EqualTo(new[] { PendingExportAttributeChangeType.Add }), "arrange: the one member addition was exported");
            Assert.That(_tenant.Members[groupId].Select(m => m.Id), Is.EquivalentTo(new[] { UserId(Ada), UserId(Grace) }), "arrange: Graph holds the addition");
            Assert.That(_tenant.LagStatus.MembershipsBehind, Is.EqualTo(1), "arrange: and reads the members as they were");
        }

        var mark = Mark();
        var import = await ImportTargetAsync(importType);
        await _harness.TakeSnapshotAsync($"After the {importType} Graph answered late");
        AssertHeld(import, group, exported);
        if (importType == ConnectedSystemRunType.DeltaImport)
        {
            Assert.That(MembersReads(groupId, mark), Is.EqualTo(ReadsBeforeGivingUp),
                "the Connector read the members again, four times, when they did not hold the member Graph reported added");
        }

        await SynchroniseTargetAsync(synchronisation);
        await _harness.TakeSnapshotAsync($"After the {synchronisation}");
        AssertStillHeldAsExported(group, exported, $"after the {synchronisation}");

        mark = Mark();
        await _harness.ExecuteExportAsync(Target);
        Assert.That(Since(mark).Where(request => request.Path.Contains(groupId)), Is.Empty,
            "the next export asks nothing of Graph for the group: the member addition is held, not queued again");

        _tenant.CatchUp();
        mark = Mark();
        import = await ImportTargetAsync(importType);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PendingExportsOf(group), Is.Empty, "an import that lists the member confirms the export");
            Assert.That(ItemsOf(import, group).Select(item => item.ErrorType),
                Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "and reports no error for the group");
            if (importType == ConnectedSystemRunType.DeltaImport)
            {
                Assert.That(MembersReads(groupId, mark), Is.EqualTo(1),
                    "Graph reported no further change to the group: the Delta Import read its members because the one before named it to be read again");
            }
        }

        await SynchroniseTargetAsync(synchronisation);
        mark = Mark();
        await _harness.ExecuteExportAsync(Target);
        Assert.That(Since(mark).Where(IsWrite), Is.Empty, "nothing is written to Graph once the addition is confirmed");
    }

    /// <summary>
    /// Reading again is enough when Graph catches up within the run (#3200): the third read of the members holds the
    /// member Graph reported added, so the import stages it and confirms the export there and then.
    /// </summary>
    [Test]
    public async Task ExportedMemberAddition_GraphAnswersTheThirdReadOfTheMembers_TheDeltaImportReadsThemAgainAndConfirmsTheExportAsync()
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();
        var groupId = GroupId(Engineering);
        var group = TargetCso(groupId);

        _tenant.LagReads(new GraphLag(Members: true, Reads: 2));
        _sourceGroups[Engineering].Add(Grace);
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        Assert.That(ExportedChanges(group, "members"), Has.Count.EqualTo(1), "arrange: the member addition was exported");

        var mark = Mark();
        var import = await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(MembersReads(groupId, mark), Is.EqualTo(3), "the members were read, and read again twice, until they held the member Graph reported added");
            Assert.That(PendingExportsOf(group), Is.Empty, "the import confirms the export");
            Assert.That(ItemsOf(import, group).Select(item => item.InformationMessage), Is.All.Null, "with nothing held to say");
            Assert.That(ItemsOf(import, group).Select(item => item.ErrorType),
                Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet));
        }
    }

    #endregion

    #region A new group whose members Graph does not find yet

    /// <summary>
    /// A group JIM has just created is listed, and read by its id, while a read of its members is answered 404 (#3202).
    /// The import asks again, and when Graph answers within the run it reads the members and confirms the creation.
    /// </summary>
    [TestCase(ConnectedSystemRunType.FullImport)]
    [TestCase(ConnectedSystemRunType.DeltaImport)]
    public async Task ExportedGroupCreate_GraphDoesNotFindItsMembersAtFirst_TheImportAsksAgainAndConfirmsTheCreationAsync(ConnectedSystemRunType importType)
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _tenant.LagReads(new GraphLag(Members: true, Reads: 2));
        _sourceGroups[Research] = [Ada, Grace];
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        var groupId = GroupId(Research);
        var create = _harness.SyncRepo.PendingExports.Values.Single(pe => pe.ChangeType == PendingExportChangeType.Create);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(create.Status, Is.EqualTo(PendingExportStatus.Exported), "arrange: the creation was exported");
            Assert.That(_tenant.Members[groupId].Select(m => m.Id), Is.EquivalentTo(new[] { UserId(Ada), UserId(Grace) }), "arrange: with its members");
            Assert.That(_tenant.LagStatus.MembershipsBehind, Is.EqualTo(1), "arrange: which Graph does not find yet");
        }

        var mark = Mark();
        var import = await ImportTargetAsync(importType);
        await _harness.TakeSnapshotAsync($"After the {importType}");

        var membersReads = Since(mark).Where(request => request.Path == $"groups/{groupId}/members").Select(request => request.Status).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(membersReads, Is.EqualTo(new[] { 404, 404, 200 }), "the members were asked for again until Graph found the group");
            Assert.That(_harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == create.ConnectedSystemObjectId), Is.Empty,
                "the import confirms the creation, members included");
            Assert.That(AllItemsOf(import).Select(item => item.ErrorType),
                Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "and reports no error");
            Assert.That(import.WarningMessage, Is.Null, "or warning");
            Assert.That(ReferenceCountOf(TargetCso(groupId), "members"), Is.EqualTo(2), "the group is held with both its members");
        }
    }

    /// <summary>
    /// When Graph does not find the new group's members throughout the import (#3202), the import says the members could
    /// not be read, keeps the group, and names it for the next Delta Import to read. The group is there, so its creation
    /// is confirmed; its members were exported and have not been shown, so they stay awaiting confirmation, held and
    /// stated like any other change Graph does not show yet (#3224). Nothing is sent to Graph again meanwhile, and the
    /// Delta Import after Graph has caught up reads the members and confirms them.
    /// </summary>
    [TestCase(ConnectedSystemRunType.FullImport)]
    [TestCase(ConnectedSystemRunType.DeltaImport)]
    public async Task ExportedGroupCreate_GraphDoesNotFindItsMembersThroughoutTheImport_ConfirmsTheGroupHoldsItsMembersAndConfirmsThemOnceTheyAreReadAsync(ConnectedSystemRunType importType)
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _tenant.LagReads(new GraphLag(Members: true));
        _sourceGroups[Research] = [Ada, Grace];
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        var groupId = GroupId(Research);
        var create = _harness.SyncRepo.PendingExports.Values.Single(pe => pe.ChangeType == PendingExportChangeType.Create);
        Assert.That(create.Status, Is.EqualTo(PendingExportStatus.Exported), "arrange: the creation was exported");

        var mark = Mark();
        var import = await ImportTargetAsync(importType);
        await _harness.TakeSnapshotAsync($"After the {importType} that could not read the members");
        var membersReads = Since(mark).Where(request => request.Path == $"groups/{groupId}/members").Select(request => request.Status).ToList();
        var group = TargetCso(groupId);
        var items = ItemsOf(import, group);

        // The members are left as JIM holds them, and what JIM holds is what the export wrote onto the object, which no
        // import has shown. The group itself was read, so its creation is confirmed and what is left is an Update; the
        // member additions stay awaiting confirmation, held because they were sent inside the window.
        var pendingExports = _harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == create.ConnectedSystemObjectId).ToList();
        var awaiting = pendingExports.SelectMany(pe => pe.AttributeValueChanges).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(membersReads, Is.EqualTo(new[] { 404, 404, 404, 404 }), "the members were asked for again, three times, before the import gave up");
            Assert.That(items.Select(item => item.ErrorType), Is.EqualTo(new[] { (ActivityRunProfileExecutionItemErrorType?)ActivityRunProfileExecutionItemErrorType.ImportAttributeValueError }),
                "the group's item says its members could not be read");
            Assert.That(items.Select(item => item.ErrorMessage), Has.All.Contains("The next Delta Import reads the group again."),
                "and that the next Delta Import reads the group again");
            Assert.That(items.Select(item => item.InformationMessage), Has.All.StartsWith(HeldStatement),
                "and that the export of its members awaits confirmation");
            Assert.That(AllItemsOf(import).Except(items).Select(item => item.ErrorType),
                Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "nothing else is reported");
            Assert.That(ReferenceCountOf(group, "members"), Is.EqualTo(2), "the group is kept, with the members JIM holds for it");
            Assert.That(group.Status, Is.EqualTo(ConnectedSystemObjectStatus.Normal), "the group was read, so it is no longer awaiting provisioning");
            Assert.That(pendingExports.Select(pe => (pe.ChangeType, pe.Status)), Is.EqualTo(new[] { (PendingExportChangeType.Update, PendingExportStatus.Exported) }),
                "the creation is confirmed, and what is left of its Pending Export is an Update that has been exported");
            Assert.That(awaiting.Select(c => (c.Attribute?.Name, c.ChangeType, c.Status)), Is.EqualTo(Enumerable.Repeat(
                    ((string?)"members", PendingExportAttributeChangeType.Add, PendingExportAttributeChangeStatus.ExportedPendingConfirmation), 2)),
                "the two member additions were exported and not shown, so they still await confirmation");
        }

        await SynchroniseTargetAsync(ConnectedSystemRunType.FullSynchronisation);
        mark = Mark();
        await _harness.ExecuteExportAsync(Target);
        Assert.That(Since(mark).Where(IsWrite), Is.Empty, "nothing is written to Graph while the members cannot be read");

        _tenant.CatchUp();
        mark = Mark();
        import = await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Since(mark).Where(request => request.Path == $"groups/{groupId}/members").Select(request => request.Status), Is.EqualTo(new[] { 200 }),
                "Graph reported no further change to the group: the Delta Import read its members because the import before named it to be read again");
            Assert.That(AllItemsOf(import).Select(item => item.ErrorType),
                Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "and reports no error");
            Assert.That(ReferenceCountOf(group, "members"), Is.EqualTo(2), "the group is held with both its members, now as Graph read them");
            Assert.That(_harness.SyncRepo.PendingExports.Values, Is.Empty, "the import that reads the members confirms them, and nothing is left to export");
        }
    }

    /// <summary>
    /// The hold on a new group's members lasts for the window and no longer (#3224): when Graph still does not find the
    /// members once it has passed, the import reports their export as not confirmed and the next export sends them
    /// again, as for any change Graph does not show.
    /// </summary>
    [Test]
    public async Task ExportedGroupCreate_TheSettlingWindowPassesBeforeGraphFindsItsMembers_ReportsTheMembersNotConfirmedAndSendsThemAgainAsync()
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _tenant.LagReads(new GraphLag(Members: true));
        _sourceGroups[Research] = [Ada, Grace];
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        var groupId = GroupId(Research);
        var create = _harness.SyncRepo.PendingExports.Values.Single(pe => pe.ChangeType == PendingExportChangeType.Create);
        var groupCsoId = create.ConnectedSystemObjectId;

        // Inside the window the members are held; the Connector names the group for the next Delta Import to read.
        await ImportTargetAsync(ConnectedSystemRunType.FullImport);
        var group = TargetCso(groupId);
        Assert.That(PendingExportsOf(group).SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Status),
            Is.EqualTo(Enumerable.Repeat(PendingExportAttributeChangeStatus.ExportedPendingConfirmation, 2)), "arrange: the member additions are held");

        // The window passes, and Graph still does not find the group's members.
        MoveTimePastTheSettlingWindow(groupCsoId);
        var import = await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);
        await _harness.TakeSnapshotAsync("After the Delta Import outside the window that could not read the members");
        var items = ItemsOf(import, group);
        var changes = PendingExportsOf(group).SelectMany(pe => pe.AttributeValueChanges).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items, Has.Count.EqualTo(1), "one item for the group");
            Assert.That(items.Select(item => item.InformationMessage), Is.All.Null, "outside the window the import does not say it is waiting");
            Assert.That(items.SelectMany(item => item.SyncOutcomes).Select(outcome => outcome.OutcomeType),
                Has.Some.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.ExportFailed), "it reports the export of the members as not confirmed");
            Assert.That(changes.Select(c => (c.Attribute?.Name, c.Status)), Is.EqualTo(Enumerable.Repeat(
                    ((string?)"members", PendingExportAttributeChangeStatus.ExportedNotConfirmed), 2)),
                "and the member additions are marked to be sent again");
            Assert.That(PendingExportsOf(group).Select(pe => (pe.ChangeType, pe.Status)), Is.EqualTo(new[] { (PendingExportChangeType.Update, PendingExportStatus.ExportNotConfirmed) }));
        }

        var mark = Mark();
        await _harness.ExecuteExportAsync(Target);
        Assert.That(Since(mark).Where(IsWrite).Select(request => request.Path), Has.Some.StartsWith($"groups/{groupId}"),
            "the next export sends the members to Graph again");

        _tenant.CatchUp();
        await ImportTargetAsync(ConnectedSystemRunType.FullImport);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PendingExportsOf(group), Is.Empty, "and the import that reads the members confirms them");
            Assert.That(_tenant.Members[groupId].Select(m => m.Id), Is.EquivalentTo(new[] { UserId(Ada), UserId(Grace) }), "Graph holds the two members, once each");
        }
    }

    #endregion

    #region The settling window passes before Graph catches up

    /// <summary>
    /// The hold lasts for the window and no longer: a change first imported after the window has passed, which Graph
    /// still does not show, is reported as not confirmed, as for any Connector, and the next export sends it again.
    /// No rule enforces state here, so what sends it again is the retry of an unconfirmed export and not a Drift
    /// Correction.
    /// </summary>
    [TestCase(ConnectedSystemRunType.FullImport)]
    [TestCase(ConnectedSystemRunType.DeltaImport)]
    public async Task ExportedAttributeChange_FirstImportedAfterTheSettlingWindowHasPassed_IsReportedNotConfirmedAndSentAgainAsync(ConnectedSystemRunType importType)
    {
        await SetUpAsync(enforceState: false);
        await ProvisionAsync();
        var adaId = UserId(Ada);
        var ada = TargetCso(adaId);

        _tenant.LagReads(new GraphLag(Properties: true));
        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        Assert.That(ExportedChanges(ada, "jobTitle"), Has.Count.EqualTo(1), "arrange: the job title was exported");

        MoveTimePastTheSettlingWindow(ada.Id);
        var import = await ImportTargetAsync(importType);
        await _harness.TakeSnapshotAsync($"After the {importType} outside the window");

        await AssertReportedNotConfirmedAndSentAgainAsync(import, ada, adaId);

        _tenant.CatchUp();
        await ImportTargetAsync(ConnectedSystemRunType.FullImport);
        Assert.That(PendingExportsOf(ada), Is.Empty, "and the import that shows the value confirms it");
    }

    /// <summary>
    /// A change a Delta Import held is judged again by the next Delta Import, which reads the object because the first
    /// named it to be read again (#3198). The window has passed by then and Graph still reads the earlier value, so the
    /// change is reported as not confirmed and the next export sends it again.
    /// </summary>
    [Test]
    public async Task HeldAttributeChange_TheSettlingWindowPassesBeforeTheDeltaImportThatReadsTheObjectAgain_IsReportedNotConfirmedAndSentAgainAsync()
    {
        await SetUpAsync(enforceState: false);
        await ProvisionAsync();
        var adaId = UserId(Ada);
        var ada = TargetCso(adaId);

        _tenant.LagReads(new GraphLag(Properties: true));
        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        var exported = ExportedChanges(ada, "jobTitle");

        // Inside the window the change is held, and the Connector names the object to be read again.
        var import = await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);
        AssertHeld(import, ada, exported);

        // The window passes, and Graph still reads the earlier title. It reports no further change to the object.
        MoveTimePastTheSettlingWindow(ada.Id);
        var mark = Mark();
        import = await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);
        await _harness.TakeSnapshotAsync("After the Delta Import outside the window");
        Assert.That(ReadsById("users", adaId, mark), Is.EqualTo(1), "the Delta Import read the object the one before named");

        await AssertReportedNotConfirmedAndSentAgainAsync(import, ada, adaId);
    }

    /// <summary>
    /// A change a Full Import held is judged again by a later Full Import that Graph answers with the same earlier value
    /// (#3224). The first import stamped the object's content hash, and an object whose content is unchanged is
    /// otherwise passed over before reconciliation; one with an export awaiting confirmation is not, so once the window
    /// has passed the export is reported as not confirmed and the next export sends it again.
    /// </summary>
    [Test]
    public async Task HeldAttributeChange_TheSettlingWindowPassesAndAFullImportReadsTheSameEarlierValue_IsReportedNotConfirmedAndSentAgainAsync()
    {
        await SetUpAsync(enforceState: false);
        await ProvisionAsync();
        var adaId = UserId(Ada);
        var ada = TargetCso(adaId);

        _tenant.LagReads(new GraphLag(Properties: true));
        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        var exported = ExportedChanges(ada, "jobTitle");

        // Inside the window the change is held.
        var import = await ImportTargetAsync(ConnectedSystemRunType.FullImport);
        AssertHeld(import, ada, exported);

        // The window passes, and Graph still reads the earlier title.
        MoveTimePastTheSettlingWindow(ada.Id);
        import = await ImportTargetAsync(ConnectedSystemRunType.FullImport);
        await _harness.TakeSnapshotAsync("After the Full Import outside the window");

        await AssertReportedNotConfirmedAndSentAgainAsync(import, ada, adaId);
    }

    /// <summary>
    /// The same for a Full Import still inside the window (#3224): the second one is answered with the same earlier
    /// value, and it holds the change and says so again, where it used to pass the object over and say nothing.
    /// </summary>
    [Test]
    public async Task HeldAttributeChange_ASecondFullImportInsideTheWindowReadsTheSameEarlierValue_HoldsItAndSaysSoAgainAsync()
    {
        await SetUpAsync(enforceState: false);
        await ProvisionAsync();
        var ada = TargetCso(UserId(Ada));

        _tenant.LagReads(new GraphLag(Properties: true));
        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        var exported = ExportedChanges(ada, "jobTitle");

        var import = await ImportTargetAsync(ConnectedSystemRunType.FullImport);
        AssertHeld(import, ada, exported);

        import = await ImportTargetAsync(ConnectedSystemRunType.FullImport);
        await _harness.TakeSnapshotAsync("After the second Full Import inside the window");
        AssertHeld(import, ada, exported);
    }

    /// <summary>
    /// A change is judged by every Delta Import while it awaits confirmation, whether or not Graph reports the object to
    /// it (#3224). Graph reports nothing further for an object whose change it has already reported, and the Connector
    /// names the object to be read again once, so the import itself has the Connector read each object whose export
    /// awaits confirmation: inside the window the change is held and stated each time, and the first Delta Import after
    /// the window reads the earlier value once more, reports the export as not confirmed, and the next export sends it
    /// again.
    /// </summary>
    [Test]
    public async Task HeldAttributeChange_TheSettlingWindowPassesAndGraphReportsNothingFurtherOfTheObject_EveryDeltaImportReadsItAgainAndTheFirstAfterTheWindowReportsItNotConfirmedAsync()
    {
        await SetUpAsync(enforceState: false);
        await ProvisionAsync();
        var adaId = UserId(Ada);
        var ada = TargetCso(adaId);

        _tenant.LagReads(new GraphLag(Properties: true));
        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        var exported = ExportedChanges(ada, "jobTitle");

        // Inside the window the change is held twice: by the Delta Import Graph reported it to, and by the next, which
        // reads the object because the first named it.
        var import = await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);
        AssertHeld(import, ada, exported);
        import = await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);
        AssertHeld(import, ada, exported);

        // Neither Graph nor the Connector's own list names the object to the third. JIM has it read all the same.
        var mark = Mark();
        import = await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);
        await _harness.TakeSnapshotAsync("After the Delta Import nothing named the object to");
        Assert.That(ReadsById("users", adaId, mark), Is.EqualTo(1), "the Delta Import read the object because its export awaits confirmation");
        AssertHeld(import, ada, exported);

        // The window passes, and Graph still reads the earlier title.
        MoveTimePastTheSettlingWindow(ada.Id);
        mark = Mark();
        import = await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);
        await _harness.TakeSnapshotAsync("After the Delta Import outside the window");
        Assert.That(ReadsById("users", adaId, mark), Is.EqualTo(1), "the first Delta Import after the window read the object once more");

        await AssertReportedNotConfirmedAndSentAgainAsync(import, ada, adaId);
    }

    /// <summary>
    /// When Graph cannot find the object at all (the read by its id is answered 404), a Delta Import has nothing to
    /// judge the change against (#3224). It is still judged: held and stated inside the window, and reported as not
    /// confirmed by the first Delta Import after it, so it can never wait for ever.
    /// </summary>
    [Test]
    public async Task HeldAttributeChange_ADeltaImportReadsTheObjectAgainAndGraphCannotFindIt_IsHeldInsideTheWindowAndReportedNotConfirmedOnceItHasPassedAsync()
    {
        await SetUpAsync(enforceState: false);
        await ProvisionAsync();
        var adaId = UserId(Ada);
        var ada = TargetCso(adaId);

        _tenant.LagReads(new GraphLag(Properties: true));
        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        var exported = ExportedChanges(ada, "jobTitle");

        // Graph reports the change to the first Delta Import, and to the second the Connector names the object.
        AssertHeld(await ImportTargetAsync(ConnectedSystemRunType.DeltaImport), ada, exported);
        AssertHeld(await ImportTargetAsync(ConnectedSystemRunType.DeltaImport), ada, exported);

        // The third is told of nothing, reads the object because its export awaits confirmation, and is answered 404.
        _tenant.NotYetReadable[adaId] = 1;
        var mark = Mark();
        var import = await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);
        Assert.That(Since(mark).Where(request => request.Path == $"users/{adaId}").Select(request => request.Status), Is.EqualTo(new[] { 404 }),
            "arrange: the Delta Import read the object, and Graph could not find it");
        AssertHeld(import, ada, exported);

        // The window passes, and Graph still cannot find it.
        MoveTimePastTheSettlingWindow(ada.Id);
        _tenant.NotYetReadable[adaId] = 1;
        import = await ImportTargetAsync(ConnectedSystemRunType.DeltaImport);
        await _harness.TakeSnapshotAsync("After the Delta Import outside the window that could not find the object");

        await AssertReportedNotConfirmedAndSentAgainAsync(import, ada, adaId);
    }

    /// <summary>
    /// The same for a member added to a group (#3224): held and stated by every import inside the window, whether it is
    /// a Full Import reading the same members again or a Delta Import Graph reports nothing further to, and reported as
    /// not confirmed by the first import after the window, with the addition sent again.
    /// </summary>
    [TestCase(ConnectedSystemRunType.FullImport)]
    [TestCase(ConnectedSystemRunType.DeltaImport)]
    public async Task HeldMemberAddition_TheSettlingWindowPassesAndGraphStillReadsTheMembersAsTheyWere_IsHeldByEveryImportAndReportedNotConfirmedByTheFirstAfterTheWindowAsync(
        ConnectedSystemRunType importType)
    {
        await SetUpAsync(enforceState: false);
        await ProvisionAsync();
        var groupId = GroupId(Engineering);
        var group = TargetCso(groupId);

        _tenant.LagReads(new GraphLag(Members: true));
        _sourceGroups[Engineering].Add(Grace);
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        var exported = ExportedChanges(group, "members");

        // Three imports inside the window. For a Delta Import, Graph reports the change to the first and the Connector
        // names the group to the second; the third reads its members because the export awaits confirmation.
        AssertHeld(await ImportTargetAsync(importType), group, exported);
        AssertHeld(await ImportTargetAsync(importType), group, exported);
        var mark = Mark();
        var import = await ImportTargetAsync(importType);
        await _harness.TakeSnapshotAsync($"After the third {importType} inside the window");
        AssertHeld(import, group, exported);
        if (importType == ConnectedSystemRunType.DeltaImport)
            Assert.That(MembersReads(groupId, mark), Is.EqualTo(1), "the Delta Import read the group's members because its export awaits confirmation");

        // The window passes, and Graph still reads the members as they were.
        MoveTimePastTheSettlingWindow(group.Id);
        import = await ImportTargetAsync(importType);
        await _harness.TakeSnapshotAsync($"After the {importType} outside the window");
        var items = ItemsOf(import, group);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items.Select(item => item.ErrorType), Is.EqualTo(new[] { (ActivityRunProfileExecutionItemErrorType?)ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed }),
                "outside the window the import reports the addition as not confirmed, as for any Connector");
            Assert.That(items.Select(item => item.InformationMessage), Is.All.Null, "and does not say it is waiting");
            Assert.That(PendingExportsOf(group).SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Status),
                Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedNotConfirmed), "the addition is marked to be sent again");
        }

        mark = Mark();
        await _harness.ExecuteExportAsync(Target);
        Assert.That(Since(mark).Where(IsWrite).Select(request => request.Path), Has.Some.StartsWith($"groups/{groupId}"),
            "the next export sends the addition to Graph again");

        _tenant.CatchUp();
        await ImportTargetAsync(ConnectedSystemRunType.FullImport);
        Assert.That(PendingExportsOf(group), Is.Empty, "and the import that lists the member confirms it");
    }

    /// <summary>
    /// The same for a created object a Full Import still does not list once the window has passed: it is reported as not
    /// confirmed and the Create is sent again. The Connector first asks Graph for the object by the id the first send
    /// was given, finds it, and makes no second object.
    /// </summary>
    [Test]
    public async Task ExportedCreate_TheSettlingWindowPassesBeforeGraphListsIt_IsReportedNotConfirmedAndTheCreateSentAgainMakesNoSecondObjectAsync()
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _tenant.LagReads(new GraphLag(Creations: true));
        _sourceUsers[Linus] = ("Engineer", "Development");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        var linusId = UserId(Linus);
        var create = _harness.SyncRepo.PendingExports.Values.Single(pe => pe.ChangeType == PendingExportChangeType.Create);
        var linusCsoId = create.ConnectedSystemObjectId;

        MoveTimePastTheSettlingWindow(linusCsoId);
        var import = await ImportTargetAsync(ConnectedSystemRunType.FullImport);
        await _harness.TakeSnapshotAsync("After the Full Import outside the window");
        var items = AllItemsOf(import);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items.Select(item => item.ErrorType), Has.Exactly(1).EqualTo(ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed),
                "outside the window the import reports the creation as not confirmed");
            Assert.That(items.Select(item => item.InformationMessage).Where(message => message != null), Is.Empty, "and does not say it is waiting");
        }

        await SynchroniseTargetAsync(ConnectedSystemRunType.FullSynchronisation);
        var mark = Mark();
        await _harness.ExecuteExportAsync(Target);
        var sent = Since(mark).Select(request => (request.Method, request.Path, request.Status)).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sent, Is.EqualTo(new[] { ("GET", $"users/{linusId}", 200), ("PATCH", $"users/{linusId}", 204) }),
                "the Create sent again first asks Graph for the user the first send made, finds it, and updates it: it creates no second user");
            Assert.That(_tenant.Users.Count(user => (string?)user["displayName"] == Linus), Is.EqualTo(1));
        }

        _tenant.CatchUp();
        await ImportTargetAsync(ConnectedSystemRunType.FullImport);
        Assert.That(_harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == linusCsoId), Is.Empty,
            "and the import that lists the user confirms its creation");
    }

    #endregion

    #region A confirmed change Graph later reads as it was (a documented limit)

    /// <summary>
    /// A documented limit (#3220, decided 2026-12-19; see Troubleshooting Exports, Export Pending). Once an import has
    /// confirmed a change, nothing is held for it any more. If a later Full Import is answered by a replica that never
    /// received the write, JIM takes the earlier value as the object's current one: with state enforced the
    /// synchronisation stages a Drift Correction and the next export writes the same value a second time, and without it
    /// nothing is staged and the object stays as it was read until an import shows the value again. Nothing is lost and
    /// no wrong value is written. The hold is deliberately not extended past confirmation: it would also hide a genuine
    /// change made in the tenant in the minutes after it.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task ConfirmedAttributeChange_ALaterFullImportReadsTheEarlierValue_ADocumentedLimitTheSameValueIsWrittenAgainOnlyWhereStateIsEnforcedAsync(bool enforceState)
    {
        await SetUpAsync(enforceState);
        await ProvisionAsync();
        var adaId = UserId(Ada);
        var ada = TargetCso(adaId);

        // A change is exported, Graph shows it, and the import confirms it.
        _tenant.LagReads(new GraphLag(Properties: true));
        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        _tenant.CatchUp();
        await ImportTargetAsync(ConnectedSystemRunType.FullImport);
        await SynchroniseTargetAsync(ConnectedSystemRunType.FullSynchronisation);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PendingExportsOf(ada), Is.Empty, "arrange: the change is confirmed");
            Assert.That(StringValueOf(ada, "jobTitle"), Is.EqualTo("Senior Analyst"));
        }

        // A replica that never received the write answers the next Full Import.
        Assert.That(_tenant.FallBehind(reads: 0).ObjectsBehind, Is.EqualTo(1), "arrange: Graph reads the object as it was before the change again");
        var import = await ImportTargetAsync(ConnectedSystemRunType.FullImport);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(StringValueOf(ada, "jobTitle"), Is.EqualTo("Analyst"), "the import takes the earlier value as the object's current one");
            Assert.That(ItemsOf(import, ada).Select(item => item.InformationMessage), Is.All.Null, "nothing is held: the change was already confirmed");
            Assert.That(ItemsOf(import, ada).Select(item => item.ErrorType), Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet));
        }

        await SynchroniseTargetAsync(ConnectedSystemRunType.FullSynchronisation);
        await _harness.TakeSnapshotAsync("After the synchronisation of the earlier value");
        var staged = PendingExportsOf(ada).SelectMany(pe => pe.AttributeValueChanges).Select(c => (c.Attribute?.Name, c.StringValue, c.Status)).ToList();
        var mark = Mark();
        await _harness.ExecuteExportAsync(Target);
        var written = Since(mark).Where(IsWrite).Select(request => (request.Method, request.Path, request.Status)).ToList();

        if (enforceState)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(staged, Is.EqualTo(new[] { ((string?)"jobTitle", (string?)"Senior Analyst", PendingExportAttributeChangeStatus.Pending) }),
                    "with state enforced, the synchronisation stages a Drift Correction restoring the value");
                Assert.That(written, Is.EqualTo(new[] { ("PATCH", $"users/{adaId}", 204) }), "and the next export writes the same value to Graph a second time: one redundant write");
            }
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(staged, Is.Empty, "without state enforced, nothing is staged");
                Assert.That(written, Is.Empty, "and nothing is written to Graph");
            }
        }

        // Either way the object is right again once an import shows the value.
        _tenant.CatchUp();
        await ImportTargetAsync(ConnectedSystemRunType.FullImport);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(StringValueOf(ada, "jobTitle"), Is.EqualTo("Senior Analyst"));
            Assert.That(PendingExportsOf(ada), Is.Empty);
        }
    }

    #endregion

    #region Steps

    private int Mark() => _tenant.RequestLog.Count;

    private List<GraphRequestLogEntry> Since(int mark) => _tenant.RequestLog.Skip(mark).ToList();

    private static bool IsWrite(GraphRequestLogEntry request) => request.Method != "GET";

    /// <summary>How many times an object was read by its id since the mark.</summary>
    private int ReadsById(string collection, string id, int mark) =>
        Since(mark).Count(request => request.Method == "GET" && request.Path == $"{collection}/{id}");

    /// <summary>How many times a group's members were read since the mark, counted by first page.</summary>
    private int MembersReads(string groupId, int mark) =>
        Since(mark).Count(request => request.Method == "GET" && request.Path == $"groups/{groupId}/members");

    private string UserId(string name) => (string)_tenant.Users.Single(user => (string?)user["displayName"] == name)["id"]!;

    private string GroupId(string name) => (string)_tenant.Groups.Single(group => (string?)group["displayName"] == name)["id"]!;

    /// <summary>
    /// Moves time past the settling window for an object's exported changes, by moving the time they were exported back
    /// by more than the Connector's ten minutes. The import takes a clock, but the synchronisation and the export read
    /// the system's, so moving the export time is what moves all three alike.
    /// </summary>
    private void MoveTimePastTheSettlingWindow(Guid? connectedSystemObjectId)
    {
        foreach (var change in _harness.SyncRepo.PendingExports.Values
                     .Where(pe => pe.ConnectedSystemObjectId == connectedSystemObjectId)
                     .SelectMany(pe => pe.AttributeValueChanges))
            change.LastExportedAt = change.LastExportedAt?.AddMinutes(-11);
    }

    private async Task ImportAndSynchroniseSourceAsync()
    {
        var users = _sourceUsers.Select(user => new ConnectedSystemImportObject
        {
            ChangeType = ObjectChangeType.NotSet,
            ObjectType = "User",
            Attributes =
            [
                new() { Name = "objectGUID", GuidValues = [_sourceIds[user.Key]] },
                new() { Name = "distinguishedName", StringValues = [SourceUserDn(user.Key)] },
                new() { Name = "cn", StringValues = [user.Key] },
                new() { Name = "title", StringValues = [user.Value.Title] },
                new() { Name = "department", StringValues = [user.Value.Department] }
            ]
        });
        var groups = _sourceGroups.Select(group => new ConnectedSystemImportObject
        {
            ChangeType = ObjectChangeType.NotSet,
            ObjectType = "Group",
            Attributes =
            [
                new() { Name = "objectGUID", GuidValues = [_sourceIds[group.Key]] },
                new() { Name = "distinguishedName", StringValues = [$"CN={group.Key},OU=Groups,DC=source,DC=local"] },
                new() { Name = "cn", StringValues = [group.Key] },
                new() { Name = "member", ReferenceValues = [.. group.Value.Select(SourceUserDn)] }
            ]
        });

        _harness.GetConnector(Source).QueueImportObjects([.. users, .. groups]);
        await _harness.ExecuteFullImportAsync(Source);
        await _harness.ExecuteFullSyncAsync(Source);
    }

    /// <summary>An import of the tenant through the Connector: what it returns is whatever Graph answers at this moment.</summary>
    private Task<Activity> ImportTargetAsync(ConnectedSystemRunType importType) =>
        importType == ConnectedSystemRunType.DeltaImport
            ? _harness.ExecuteDeltaImportAsync(Target)
            : _harness.ExecuteFullImportAsync(Target);

    private Task<Activity> SynchroniseTargetAsync(ConnectedSystemRunType synchronisation) =>
        synchronisation == ConnectedSystemRunType.DeltaSynchronisation
            ? _harness.ExecuteDeltaSyncAsync(Target)
            : _harness.ExecuteFullSyncAsync(Target);

    /// <summary>
    /// Brings the source's users and its group into the Metaverse and into Graph, and confirms them there, with no lag:
    /// Graph holds everything it was sent, nothing is left to export, and the last Full Import left the delta links the
    /// next Delta Import reads from.
    /// </summary>
    private async Task ProvisionAsync()
    {
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync(Target);
        await _harness.ExecuteFullImportAsync(Target);
        await _harness.ExecuteFullSyncAsync(Target);

        // A reference to an object created in the same export goes out in a second pass.
        await _harness.ExecuteExportAsync(Target);
        await _harness.ExecuteFullImportAsync(Target);
        await _harness.ExecuteFullSyncAsync(Target);

        await _harness.TakeSnapshotAsync("Provisioned");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_harness.SyncRepo.PendingExports.Values, Is.Empty, "arrange: provisioned and confirmed, with nothing left to export");
            Assert.That(_tenant.Users.Select(user => (string?)user["displayName"]), Is.EquivalentTo(_sourceUsers.Keys), "arrange: Graph holds the users");
            Assert.That(_tenant.Members[GroupId(Engineering)].Select(m => m.Id), Is.EquivalentTo(_sourceGroups[Engineering].Select(UserId)),
                "arrange: and the group with its members");
        }
    }

    private static string SourceUserDn(string name) => $"CN={name},OU=Users,DC=source,DC=local";

    /// <summary>The Connected System Object JIM holds for a Graph object, by the id Graph gave it.</summary>
    private ConnectedSystemObject TargetCso(string graphId)
    {
        var target = _harness.GetConnectedSystem(Target);
        return _harness.SyncRepo.ConnectedSystemObjects.Values.Single(cso =>
            cso.ConnectedSystemId == target.Id &&
            cso.AttributeValues.Any(av => av.AttributeId == cso.ExternalIdAttributeId && av.StringValue == graphId));
    }

    private static string? StringValueOf(ConnectedSystemObject cso, string attributeName) =>
        cso.AttributeValues.SingleOrDefault(av => av.Attribute?.Name == attributeName)?.StringValue;

    private static int ReferenceCountOf(ConnectedSystemObject cso, string attributeName) =>
        cso.AttributeValues.Count(av => av.Attribute?.Name == attributeName);

    private List<PendingExport> PendingExportsOf(ConnectedSystemObject cso) =>
        _harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == cso.Id).ToList();

    private List<ActivityRunProfileExecutionItem> AllItemsOf(Activity activity) =>
        activity.RunProfileExecutionItems
            .Concat(_harness.SyncRepo.Rpeis.Values.Where(item => item.ActivityId == activity.Id))
            .Distinct()
            .ToList();

    private List<ActivityRunProfileExecutionItem> ItemsOf(Activity activity, ConnectedSystemObject cso) =>
        AllItemsOf(activity).Where(item => item.ConnectedSystemObjectId == cso.Id).ToList();

    #endregion

    #region Assertions

    private sealed record ExportedChange(string Name, PendingExportAttributeChangeType ChangeType, DateTime? LastExportedAt, int ExportAttemptCount);

    /// <summary>The object's changes for the named attributes, as the export left them: sent once, awaiting confirmation.</summary>
    private List<ExportedChange> ExportedChanges(ConnectedSystemObject cso, params string[] attributeNames)
    {
        var changes = PendingExportsOf(cso)
            .SelectMany(pe => pe.AttributeValueChanges)
            .Where(c => attributeNames.Contains(c.Attribute?.Name))
            .ToList();
        Assert.That(changes.Select(c => c.Status), Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation),
            "arrange: the changes were exported and await confirmation");
        Assert.That(changes.Select(c => c.LastExportedAt), Is.All.Not.Null, "arrange: the export recorded when it sent them");
        return changes.Select(c => new ExportedChange(c.Attribute!.Name, c.ChangeType, c.LastExportedAt, c.ExportAttemptCount)).ToList();
    }

    /// <summary>
    /// The import held the changes: one item for the object carrying the statement, nothing reported as an error or as a
    /// warning, and the Pending Export still awaiting confirmation.
    /// </summary>
    private void AssertHeld(Activity import, ConnectedSystemObject cso, List<ExportedChange> exported)
    {
        var items = ItemsOf(import, cso);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items, Has.Count.EqualTo(1), "one item for the object");
            Assert.That(items.Select(item => item.InformationMessage).Where(message => message != null),
                Has.Exactly(1).StartsWith(HeldStatement), "the import says on the object's item that the export awaits confirmation");
            Assert.That(items.Select(item => item.ErrorType),
                Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "a hold is not an error");
            Assert.That(AllItemsOf(import).Select(item => item.ErrorType),
                Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "and the import reports no error for anything else");
            Assert.That(import.WarningMessage, Is.Null, "nor is it a warning on the Activity");
        }

        AssertStillHeldAsExported(cso, exported, "after the import");
    }

    /// <summary>
    /// The import reported the object's export as not confirmed, with nothing said about waiting, and the next export
    /// sends the change to Graph again.
    /// </summary>
    private async Task AssertReportedNotConfirmedAndSentAgainAsync(Activity import, ConnectedSystemObject cso, string graphId)
    {
        var items = ItemsOf(import, cso);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items.Select(item => item.ErrorType), Is.EqualTo(new[] { (ActivityRunProfileExecutionItemErrorType?)ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed }),
                "outside the window the import reports the export as not confirmed, as for any Connector");
            Assert.That(items.Select(item => item.InformationMessage), Is.All.Null, "and does not say it is waiting");
            Assert.That(PendingExportsOf(cso).SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Status),
                Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedNotConfirmed), "the change is marked to be sent again");
        }

        var mark = Mark();
        await _harness.ExecuteExportAsync(Target);
        Assert.That(Since(mark).Where(IsWrite).Select(request => (request.Method, request.Path, request.Status)),
            Is.EqualTo(new[] { ("PATCH", $"users/{graphId}", 204) }), "the next export sends the change again");
    }

    /// <summary>The object's one Pending Export is as the export left it: Exported, each change awaiting confirmation.</summary>
    private void AssertStillHeldAsExported(ConnectedSystemObject cso, List<ExportedChange> exported, string when)
    {
        var pendingExports = PendingExportsOf(cso);
        var changes = pendingExports.SelectMany(pe => pe.AttributeValueChanges).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pendingExports.Select(pe => pe.Status), Is.EqualTo(new[] { PendingExportStatus.Exported }),
                $"{when}, the object's Pending Export is still Exported: a held change is not queued again");
            foreach (var held in exported)
            {
                var now = changes.Where(c => c.Attribute?.Name == held.Name).ToList();
                Assert.That(now, Has.Count.EqualTo(1), $"{when}, {held.Name}: one change, the held one");
                Assert.That(now.Select(c => c.Status), Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation),
                    $"{when}, {held.Name}: still awaiting confirmation");
                Assert.That(now.Select(c => c.ChangeType), Is.All.EqualTo(held.ChangeType), $"{when}, {held.Name}: the same change");
                Assert.That(now.Select(c => c.LastExportedAt), Is.All.EqualTo(held.LastExportedAt),
                    $"{when}, {held.Name}: its export time is kept, so the window still runs from when it was sent");
                Assert.That(now.Select(c => c.ExportAttemptCount), Is.All.EqualTo(held.ExportAttemptCount), $"{when}, {held.Name}: its attempt count is kept");
            }

            Assert.That(changes, Has.Count.EqualTo(exported.Count), $"{when}, nothing else is queued for the object");
        }
    }

    #endregion

    #region Set-up

    /// <summary>
    /// A source of users and groups, and a Microsoft Entra ID tenant they are provisioned to through the Connector. A
    /// user's name, job title and department flow to Graph, and a group's members flow as references.
    /// </summary>
    private async Task SetUpAsync(bool enforceState)
    {
        await _harness.CreateConnectedSystemAsync(Source);
        await _harness.CreateObjectTypeAsync(Source, "User", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringSecondaryExternalId("distinguishedName")
            .WithStringAttribute("cn")
            .WithStringAttribute("title")
            .WithStringAttribute("department"));
        await _harness.CreateObjectTypeAsync(Source, "Group", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringSecondaryExternalId("distinguishedName")
            .WithStringAttribute("cn")
            .WithReferenceAttribute("member", isMultiValued: true));

        // The Object Types and attributes are the Connector's own, named as its schema names them.
        await _harness.CreateConnectedSystemAsync(Target, new InProcessGraphConnector(_tenant), InProcessGraphConnector.SettingValues());
        await _harness.CreateObjectTypeAsync(Target, "user", t => t
            .WithStringExternalId("id")
            .WithStringAttribute("sourceOfAuthority")
            .WithStringAttribute("displayName")
            .WithStringAttribute("userPrincipalName")
            .WithStringAttribute("mailNickname")
            .WithStringAttribute("jobTitle")
            .WithStringAttribute("department"));
        await _harness.CreateObjectTypeAsync(Target, "group", t => t
            .WithStringExternalId("id")
            .WithStringAttribute("sourceOfAuthority")
            .WithStringAttribute("displayName")
            .WithStringAttribute("mailNickname")
            .WithReferenceAttribute("members", isMultiValued: true));

        var personType = await _harness.CreateMetaverseObjectTypeAsync("Person", t => t
            .WithStringAttribute("cn")
            .WithStringAttribute("title")
            .WithStringAttribute("department"));
        var groupType = await _harness.CreateMetaverseObjectTypeAsync("Group", t => t
            .WithStringAttribute("cn")
            .WithReferenceAttribute("member", isMultiValued: true));

        var sourceUser = _harness.GetObjectType(Source, "User");
        var sourceGroup = _harness.GetObjectType(Source, "Group");
        var targetUser = _harness.GetObjectType(Target, "user");
        var targetGroup = _harness.GetObjectType(Target, "group");

        var mvPersonCn = await MetaverseAttributeAsync("cn", "Person");
        var mvTitle = await MetaverseAttributeAsync("title", "Person");
        var mvDepartment = await MetaverseAttributeAsync("department", "Person");
        var mvGroupCn = await MetaverseAttributeAsync("cn", "Group");
        var mvMember = await MetaverseAttributeAsync("member", "Group");

        await _harness.CreateSyncRuleAsync("HR User Import", Source, "User", personType, SyncRuleDirection.Import, r => r
            .WithProjection()
            .WithAttributeFlow(mvPersonCn, Attribute(sourceUser, "cn"))
            .WithAttributeFlow(mvTitle, Attribute(sourceUser, "title"))
            .WithAttributeFlow(mvDepartment, Attribute(sourceUser, "department")));
        await _harness.CreateSyncRuleAsync("HR Group Import", Source, "Group", groupType, SyncRuleDirection.Import, r => r
            .WithProjection()
            .WithAttributeFlow(mvGroupCn, Attribute(sourceGroup, "cn"))
            .WithAttributeFlow(mvMember, Attribute(sourceGroup, "member")));

        await _harness.CreateSyncRuleAsync("Entra ID User Export", Target, "user", personType, SyncRuleDirection.Export, r => r
            .WithProvisioning()
            .WithEnforceState(enforceState)
            .WithAttributeFlow(mvPersonCn, Attribute(targetUser, "displayName"))
            .WithAttributeFlow(mvPersonCn, Attribute(targetUser, "mailNickname"))
            .WithAttributeFlow(mvTitle, Attribute(targetUser, "jobTitle"))
            .WithAttributeFlow(mvDepartment, Attribute(targetUser, "department"))
            .WithExpressionFlow("mv[\"cn\"] + \"@contoso.com\"", Attribute(targetUser, "userPrincipalName")));
        await _harness.CreateSyncRuleAsync("Entra ID Group Export", Target, "group", groupType, SyncRuleDirection.Export, r => r
            .WithProvisioning()
            .WithEnforceState(enforceState)
            .WithAttributeFlow(mvGroupCn, Attribute(targetGroup, "displayName"))
            .WithAttributeFlow(mvGroupCn, Attribute(targetGroup, "mailNickname"))
            .WithAttributeFlow(mvMember, Attribute(targetGroup, "members")));
    }

    private static ConnectedSystemObjectTypeAttribute Attribute(ConnectedSystemObjectType objectType, string name) =>
        objectType.Attributes.First(a => a.Name == name);

    private Task<MetaverseAttribute> MetaverseAttributeAsync(string name, string objectTypeName) =>
        _harness.DbContext.MetaverseAttributes.FirstAsync(a => a.Name == name && a.MetaverseObjectTypes.Any(t => t.Name == objectTypeName));

    #endregion
}
