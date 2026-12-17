// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Connectors.Mock;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Interfaces;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Workflow.Tests.Harness;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace JIM.Workflow.Tests.Scenarios.Sync;

/// <summary>
/// The whole cycle around a change held while an eventually consistent Connected System settles (#3210): an export, a
/// confirming import that answers with the values from before it, the synchronisation that follows, the next export,
/// and the import that finally shows the change.
/// <para>
/// The import holds the change and says so. What these tests pin is that the hold survives what runs next. The import
/// has written the earlier value onto the Connected System Object, so the synchronisation finds the object differing
/// from what the Metaverse Object wants; were it to stage that difference again, as a Drift Correction or as an
/// evaluated export, the next export would send the value a second time, which is the redundant write the hold exists
/// to stop.
/// </para>
/// <para>
/// They also pin that a held change is judged by every import, whether or not the import returns its object (#3224),
/// here for a Connector that cannot be asked to read one object again: a Delta Import that returns nothing holds the
/// change and says so inside the window, and reports it as not confirmed once the window has passed.
/// <see cref="EntraIdAnswersLateWorkflowTests"/> proves the same for the Microsoft Entra ID Connector, which reads the
/// object by its id.
/// </para>
/// </summary>
[TestFixture]
public class ExportSettlingWorkflowTests
{
    private const string Ada = "Ada";
    private const string Grace = "Grace";
    private const string Linus = "Linus";
    private const string Engineering = "Engineering";
    private const string HeldStatement = "We exported a change, and this import does not show it yet.";
    private const string HeldCreateStatement = "We exported the creation of this object, and this import read every object and does not list it yet.";
    private const string HeldCreateNotReturnedStatement = "We exported the creation of this object, and this import did not return it yet.";
    private const string CreateNotReturnedStatement = "The Create export succeeded, but this import did not return the object";

    private WorkflowTestHarness _harness = null!;

    /// <summary>What the source holds, and so what the next import from it returns.</summary>
    private readonly Dictionary<string, (string Title, string Department)> _sourceUsers = new();
    private readonly List<string> _sourceMembers = [];

    /// <summary>What the target answers the next import with: not necessarily what it was last sent.</summary>
    private readonly Dictionary<string, (string Title, string Department)> _targetUsers = new();
    private readonly List<string> _targetMembers = [];

    private readonly Dictionary<string, Guid> _sourceIds = new();
    private readonly Dictionary<string, Guid> _targetIds = new();

    /// <summary>Every change the target's Connector was handed, in order: the object, and the attributes written.</summary>
    private readonly List<(Guid? ConnectedSystemObjectId, List<string> Attributes)> _sentToTarget = [];

    [SetUp]
    public void SetUp()
    {
        _harness = new WorkflowTestHarness();
        _sourceUsers.Clear();
        _sourceMembers.Clear();
        _targetUsers.Clear();
        _targetMembers.Clear();
        _sourceIds.Clear();
        _targetIds.Clear();
        _sentToTarget.Clear();

        foreach (var name in new[] { Ada, Grace, Linus, Engineering })
        {
            _sourceIds[name] = Guid.NewGuid();
            _targetIds[name] = Guid.NewGuid();
        }

        _sourceUsers[Ada] = ("Analyst", "Research");
        _sourceUsers[Grace] = ("Engineer", "Research");
        _sourceMembers.Add(Ada);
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

    [TestCase(ConnectedSystemRunType.FullSynchronisation, true)]
    [TestCase(ConnectedSystemRunType.DeltaSynchronisation, true)]
    [TestCase(ConnectedSystemRunType.FullSynchronisation, false)]
    [TestCase(ConnectedSystemRunType.DeltaSynchronisation, false)]
    public async Task HeldAttributeChange_TheSynchronisationAfterTheImport_KeepsItHeldAndTheNextExportSendsNothingAsync(
        ConnectedSystemRunType synchronisation, bool enforceState)
    {
        await SetUpAsync(enforceState);
        await ProvisionAsync();

        // A job title changes at the source, is exported, and the target answers the import with the title from before.
        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var ada = TargetCso(Ada);
        var exported = ExportedChanges(ada, "title", "jobSummary");
        Assert.That(exported.Select(c => c.Name), Is.EquivalentTo(new[] { "title", "jobSummary" }), "arrange: both changes were exported");

        var import = await ImportTargetAsync();
        AssertHeld(import, ada, exported);
        await AssertThePreviewProposesNoCorrectionAsync(ada, enforceState);

        var askedBefore = _harness.SyncRepo.GetConnectedSystemObjectIdsAwaitingConfirmationSinceCallCount;
        var batchesBefore = _harness.SyncRepo.GetConnectedSystemObjectIdsAwaitingInitialPasswordCallCount;
        await SynchroniseTargetAsync(synchronisation);
        await _harness.TakeSnapshotAsync($"After the target's {synchronisation}");
        AssertStillHeldAsExported(ada, exported, $"after the target's {synchronisation}");

        // One lookup per batch of drift evaluations (a page, and a Full Synchronisation's pass over the references it
        // resolves across pages), which is how often the Initial Password hold is looked up; none where no rule enforces state.
        var asked = _harness.SyncRepo.GetConnectedSystemObjectIdsAwaitingConfirmationSinceCallCount - askedBefore;
        var batches = _harness.SyncRepo.GetConnectedSystemObjectIdsAwaitingInitialPasswordCallCount - batchesBefore;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(asked, Is.EqualTo(batches), "what is held for settling is asked once for each batch of drift evaluations");
            Assert.That(asked, enforceState ? Is.InRange(1, 2) : Is.Zero,
                "a batch for each page of this small Connector Space, and at most one more for references resolved across pages; none when no rule enforces state");
        }

        var sentBefore = _sentToTarget.Count;
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore).Where(sent => sent.ConnectedSystemObjectId == ada.Id), Is.Empty,
            "the next export sends nothing for the object: its changes are held, not queued again");

        // The target has caught up, and the import that shows the values confirms them.
        _targetUsers[Ada] = _sourceUsers[Ada];
        await ImportTargetAsync();
        Assert.That(PendingExportsOf(ada), Is.Empty, "an import that shows the values confirms the export");
    }

    [TestCase(ConnectedSystemRunType.FullSynchronisation, true)]
    [TestCase(ConnectedSystemRunType.DeltaSynchronisation, true)]
    [TestCase(ConnectedSystemRunType.FullSynchronisation, false)]
    [TestCase(ConnectedSystemRunType.DeltaSynchronisation, false)]
    public async Task HeldMemberAddition_TheSynchronisationAfterTheImport_KeepsItHeldAndTheNextExportSendsNothingAsync(
        ConnectedSystemRunType synchronisation, bool enforceState)
    {
        await SetUpAsync(enforceState);
        await ProvisionAsync();

        // A member is added at the source and exported, and the target answers the import with the group as it was.
        _sourceMembers.Add(Grace);
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var group = TargetCso(Engineering);
        var exported = ExportedChanges(group, "member");
        Assert.That(exported, Has.Count.EqualTo(1), "arrange: the one member addition was exported");
        Assert.That(exported.Single().ChangeType, Is.EqualTo(PendingExportAttributeChangeType.Add));

        var import = await ImportTargetAsync();
        AssertHeld(import, group, exported);
        await AssertThePreviewProposesNoCorrectionAsync(group, enforceState);

        await SynchroniseTargetAsync(synchronisation);
        await _harness.TakeSnapshotAsync($"After the target's {synchronisation}");
        AssertStillHeldAsExported(group, exported, $"after the target's {synchronisation}");

        var sentBefore = _sentToTarget.Count;
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore).Where(sent => sent.ConnectedSystemObjectId == group.Id), Is.Empty,
            "the next export sends nothing for the group: the member addition is held, not queued again");

        _targetMembers.Add(Grace);
        await ImportTargetAsync();
        Assert.That(PendingExportsOf(group), Is.Empty, "an import that lists the member confirms the export");
    }

    /// <summary>
    /// The other route to the same redundant write: while the change is held, something else about the person changes at
    /// the source, and its synchronisation evaluates the person's exports again. An expression mapping is evaluated on
    /// any change to the Metaverse Object, and the target's object holds the earlier value, so the evaluation restates
    /// exactly what the held change asserts.
    /// </summary>
    [TestCase(ConnectedSystemRunType.FullSynchronisation)]
    [TestCase(ConnectedSystemRunType.DeltaSynchronisation)]
    public async Task HeldAttributeChange_AnotherChangeToThePersonIsSynchronised_KeepsItHeldAndSendsOnlyTheOtherChangeAsync(
        ConnectedSystemRunType synchronisation)
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var ada = TargetCso(Ada);
        var exported = ExportedChanges(ada, "title", "jobSummary");
        var import = await ImportTargetAsync();
        AssertHeld(import, ada, exported);

        // The department changes while the title is held.
        _sourceUsers[Ada] = ("Senior Analyst", "Development");
        await ImportAndSynchroniseSourceAsync(synchronisation);
        await _harness.TakeSnapshotAsync($"After the source's {synchronisation}");

        var changes = PendingExportsOf(ada).SelectMany(pe => pe.AttributeValueChanges).ToList();
        using (Assert.EnterMultipleScope())
        {
            foreach (var held in exported)
            {
                var now = changes.Where(c => c.Attribute?.Name == held.Name).ToList();
                Assert.That(now, Has.Count.EqualTo(1), $"{held.Name}: one change, the held one");
                Assert.That(now.Select(c => c.Status), Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation),
                    $"{held.Name}: still awaiting confirmation, not queued again by the evaluation");
                Assert.That(now.Select(c => c.LastExportedAt), Is.All.EqualTo(held.LastExportedAt), $"{held.Name}: its export time is kept");
            }

            Assert.That(changes.Where(c => c.Attribute?.Name == "department").Select(c => c.Status),
                Is.EqualTo(new[] { PendingExportAttributeChangeStatus.Pending }), "the department change is queued");
        }

        var sentBefore = _sentToTarget.Count;
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore).Where(sent => sent.ConnectedSystemObjectId == ada.Id).SelectMany(sent => sent.Attributes),
            Is.EqualTo(new[] { "department" }), "only the department is sent: the held changes are not sent again");
    }

    /// <summary>
    /// The same for a group: while a member's addition is held, another member is removed at the source and its
    /// synchronisation evaluates the group's exports again. Only the removal is queued and sent; the held addition stays
    /// as it was exported, through the evaluation's merge and through the export that sends the removal.
    /// </summary>
    [TestCase(ConnectedSystemRunType.FullSynchronisation)]
    [TestCase(ConnectedSystemRunType.DeltaSynchronisation)]
    public async Task HeldMemberAddition_AnotherMemberChangeIsSynchronised_KeepsItHeldAndSendsOnlyTheOtherChangeAsync(
        ConnectedSystemRunType synchronisation)
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _sourceMembers.Add(Grace);
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var group = TargetCso(Engineering);
        var exported = ExportedChanges(group, "member");
        var import = await ImportTargetAsync();
        AssertHeld(import, group, exported);

        // Ada leaves the group while Grace's addition is held.
        _sourceMembers.Remove(Ada);
        await ImportAndSynchroniseSourceAsync(synchronisation);
        await _harness.TakeSnapshotAsync($"After the source's {synchronisation}");

        AssertTheHeldAdditionAndOneOtherChange($"after the source's {synchronisation}", PendingExportAttributeChangeStatus.Pending);

        var sentBefore = _sentToTarget.Count;
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore).Where(sent => sent.ConnectedSystemObjectId == group.Id).SelectMany(sent => sent.Attributes),
            Is.EqualTo(new[] { "member" }), "one member change is sent, the removal: the held addition is not sent again");
        AssertTheHeldAdditionAndOneOtherChange("after the export of the removal", PendingExportAttributeChangeStatus.ExportedPendingConfirmation);

        void AssertTheHeldAdditionAndOneOtherChange(string when, PendingExportAttributeChangeStatus statusOfTheRemoval)
        {
            var changes = PendingExportsOf(group).SelectMany(pe => pe.AttributeValueChanges).ToList();
            // The addition is told from the removal by its change type: a merge may carry a change into a rebuilt
            // Pending Export as a copy, so its id is not what identifies it.
            var held = changes.Where(c => c.ChangeType == PendingExportAttributeChangeType.Add).ToList();
            var others = changes.Where(c => c.ChangeType != PendingExportAttributeChangeType.Add).ToList();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(held, Has.Count.EqualTo(1), $"{when}: the held addition is still on the group's Pending Export");
                Assert.That(held.Select(c => c.Status), Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation),
                    $"{when}: the addition still awaits confirmation, not queued again");
                Assert.That(held.Select(c => c.LastExportedAt), Is.All.EqualTo(exported.Single().LastExportedAt), $"{when}: its export time is kept");
                Assert.That(held.Select(c => c.ExportAttemptCount), Is.All.EqualTo(1), $"{when}: it was sent once");
                Assert.That(others.Select(c => (c.Attribute?.Name, c.ChangeType, c.Status)),
                    Is.EqualTo(new[] { ((string?)"member", PendingExportAttributeChangeType.Remove, statusOfTheRemoval) }),
                    $"{when}: the one other change is the removal");
            }
        }
    }

    /// <summary>
    /// A held change does not shield the rest of the object: a value somebody changed in the target is corrected at once,
    /// and the correction, which replaces the object's Pending Export, carries the held changes with it as they were.
    /// </summary>
    [TestCase(ConnectedSystemRunType.FullSynchronisation)]
    [TestCase(ConnectedSystemRunType.DeltaSynchronisation)]
    public async Task HeldAttributeChange_AnotherAttributeDriftsInTheTarget_IsCorrectedAndTheHeldChangeKeptAsync(ConnectedSystemRunType synchronisation)
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var ada = TargetCso(Ada);
        var exported = ExportedChanges(ada, "title", "jobSummary");

        // The target answers with the title from before the export, and with a department somebody changed there.
        _targetUsers[Ada] = ("Analyst", "Changed In The Target");
        var import = await ImportTargetAsync();
        AssertHeld(import, ada, exported);

        await SynchroniseTargetAsync(synchronisation);
        await _harness.TakeSnapshotAsync($"After the target's {synchronisation}");

        var changes = PendingExportsOf(ada).SelectMany(pe => pe.AttributeValueChanges).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PendingExportsOf(ada), Has.Count.EqualTo(1), "one Pending Export for the object");
            foreach (var held in exported)
            {
                var now = changes.Where(c => c.Attribute?.Name == held.Name).ToList();
                Assert.That(now, Has.Count.EqualTo(1), $"{held.Name}: one change, the held one");
                Assert.That(now.Select(c => c.Status), Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation),
                    $"{held.Name}: still awaiting confirmation");
                Assert.That(now.Select(c => c.LastExportedAt), Is.All.EqualTo(held.LastExportedAt), $"{held.Name}: its export time is kept");
                Assert.That(now.Select(c => c.ExportAttemptCount), Is.All.EqualTo(held.ExportAttemptCount), $"{held.Name}: its attempt count is kept");
            }

            Assert.That(changes.Where(c => c.Attribute?.Name == "department").Select(c => (c.Status, c.StringValue)),
                Is.EqualTo(new[] { (PendingExportAttributeChangeStatus.Pending, (string?)"Research") }), "the drifted department is corrected");
            Assert.That(changes, Has.Count.EqualTo(exported.Count + 1), "nothing else is queued for the object");
        }

        var sentBefore = _sentToTarget.Count;
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore).Where(sent => sent.ConnectedSystemObjectId == ada.Id).SelectMany(sent => sent.Attributes),
            Is.EqualTo(new[] { "department" }), "only the correction is sent: the held changes are not sent again");
    }

    /// <summary>
    /// An object JIM created that the import does not list yet is held too. The synchronisation that follows has nothing
    /// to restate for it, and the next export does not create it a second time.
    /// </summary>
    [TestCase(ConnectedSystemRunType.FullSynchronisation)]
    [TestCase(ConnectedSystemRunType.DeltaSynchronisation)]
    public async Task HeldCreate_TheSynchronisationAfterTheImport_KeepsItHeldAndTheNextExportSendsNothingAsync(ConnectedSystemRunType synchronisation)
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        // A person joins at the source and is created in the target, which does not list the new object yet.
        _sourceUsers[Linus] = ("Engineer", "Development");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var create = _harness.SyncRepo.PendingExports.Values.Single(pe => pe.ChangeType == PendingExportChangeType.Create);
        Assert.That(create.Status, Is.EqualTo(PendingExportStatus.Exported), "arrange: the creation was exported");
        var linusId = create.ConnectedSystemObjectId;
        var exportedAt = create.AttributeValueChanges.Select(c => c.LastExportedAt).ToList();

        var import = await ImportTargetAsync();
        Assert.That(import.RunProfileExecutionItems.Concat(_harness.SyncRepo.Rpeis.Values.Where(item => item.ActivityId == import.Id))
                .Select(item => item.InformationMessage).Where(message => message != null).Distinct(),
            Has.Exactly(1).StartsWith(HeldCreateStatement), "the import says the creation awaits confirmation");

        await SynchroniseTargetAsync(synchronisation);

        var queued = _harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == linusId).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(queued.Select(pe => (pe.ChangeType, pe.Status)), Is.EqualTo(new[] { (PendingExportChangeType.Create, PendingExportStatus.Exported) }),
                "the creation is still exported and awaiting confirmation");
            Assert.That(queued.SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Status),
                Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
            Assert.That(queued.SelectMany(pe => pe.AttributeValueChanges).Select(c => c.LastExportedAt), Is.EqualTo(exportedAt));
        }

        var sentBefore = _sentToTarget.Count;
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore).Where(sent => sent.ConnectedSystemObjectId == linusId), Is.Empty,
            "the next export does not create the object again");

        _targetUsers[Linus] = _sourceUsers[Linus];
        await ImportTargetAsync();
        Assert.That(_harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == linusId), Is.Empty,
            "an import that lists the object confirms its creation");
    }

    /// <summary>
    /// The hold lasts for the window and no longer (#2119): once the window has passed, the synchronisation treats the
    /// object as it always did, and an enforcing rule corrects the value the target still does not hold.
    /// </summary>
    [Test]
    public async Task ChangeExportedBeforeTheWindow_TheSynchronisationAfterTheImport_CorrectsItAsBeforeAsync()
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var ada = TargetCso(Ada);
        foreach (var change in PendingExportsOf(ada).SelectMany(pe => pe.AttributeValueChanges))
            change.LastExportedAt = DateTime.UtcNow.AddMinutes(-11);

        await ImportTargetAsync();
        await SynchroniseTargetAsync(ConnectedSystemRunType.FullSynchronisation);

        var sentBefore = _sentToTarget.Count;
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore).Where(sent => sent.ConnectedSystemObjectId == ada.Id).SelectMany(sent => sent.Attributes),
            Is.EquivalentTo(new[] { "title", "jobSummary" }), "outside the window the values are sent again, as for any Connector");
    }

    /// <summary>
    /// A Connector that declares no window is untouched: its unconfirmed change is reported and sent again.
    /// </summary>
    [Test]
    public async Task ConnectorDeclaresNoWindow_TheSynchronisationAfterTheImport_SendsTheChangeAgainAsBeforeAsync()
    {
        await SetUpAsync(enforceState: true, targetConnector: new MockCallConnector());
        await ProvisionAsync();

        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var ada = TargetCso(Ada);

        await ImportTargetAsync();
        await SynchroniseTargetAsync(ConnectedSystemRunType.FullSynchronisation);

        var sentBefore = _sentToTarget.Count;
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore).Where(sent => sent.ConnectedSystemObjectId == ada.Id).SelectMany(sent => sent.Attributes),
            Is.EquivalentTo(new[] { "title", "jobSummary" }), "with no window the values are sent again");
        Assert.That(_harness.SyncRepo.GetConnectedSystemObjectIdsAwaitingConfirmationSinceCallCount, Is.Zero,
            "a synchronisation never asks what is held for a Connector that declares no window");
    }

    #region An import that does not return the object

    /// <summary>
    /// A held change is judged by every import, not only one that returns its object (#3224). This Connector declares a
    /// window and cannot be asked to read an object again, and its Delta Import returns nothing: the target reports no
    /// further change. Inside the window the change is held and the import says so; the first import after the window
    /// reports it as not confirmed, and the next export sends it again.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task HeldAttributeChange_ADeltaImportDoesNotReturnTheObject_IsHeldAndSaidSoInsideTheWindowAndReportedNotConfirmedOnceItHasPassedAsync(bool enforceState)
    {
        await SetUpAsync(enforceState);
        await ProvisionAsync();

        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var ada = TargetCso(Ada);
        var exported = ExportedChanges(ada, "title", "jobSummary");

        // Twice inside the window: each Delta Import that returns nothing holds the changes and says so.
        var askedBefore = _harness.SyncRepo.GetExportAwaitingConfirmationSummariesCallCount;
        var import = await _harness.ExecuteDeltaImportAsync("Target");
        await _harness.TakeSnapshotAsync("After the Delta Import that returned nothing");
        AssertHeld(import, ada, exported);
        Assert.That(ItemsOf(import), Has.Count.EqualTo(1), "one item, for the object whose export awaits confirmation");
        Assert.That(_harness.SyncRepo.GetExportAwaitingConfirmationSummariesCallCount - askedBefore, Is.EqualTo(1),
            "the import asks once which exports await confirmation");
        import = await _harness.ExecuteDeltaImportAsync("Target");
        AssertHeld(import, ada, exported);

        var sentBefore = _sentToTarget.Count;
        await SynchroniseTargetAsync(ConnectedSystemRunType.DeltaSynchronisation);
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore), Is.Empty, "nothing is sent while the changes are held");

        // The window passes, and the Delta Import still returns nothing.
        MoveTimePastTheSettlingWindow(ada.Id);
        import = await _harness.ExecuteDeltaImportAsync("Target");
        await _harness.TakeSnapshotAsync("After the Delta Import outside the window that returned nothing");
        var items = ItemsOf(import);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items.Select(item => (item.ConnectedSystemObjectId, item.ErrorType)),
                Is.EqualTo(new[] { ((Guid?)ada.Id, (ActivityRunProfileExecutionItemErrorType?)ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed) }),
                "outside the window the import reports the export as not confirmed, on one item for the object");
            Assert.That(items.Select(item => item.ErrorMessage), Has.All.StartsWith("We exported a change, but did not get confirmation of it"));
            Assert.That(items.Select(item => item.InformationMessage), Is.All.Null, "and does not say it is waiting");
            Assert.That(PendingExportsOf(ada).Select(pe => pe.Status), Is.EqualTo(new[] { PendingExportStatus.ExportNotConfirmed }));
            Assert.That(PendingExportsOf(ada).SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Status),
                Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedNotConfirmed), "the changes are marked to be sent again");
        }

        sentBefore = _sentToTarget.Count;
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore).Where(sent => sent.ConnectedSystemObjectId == ada.Id).SelectMany(sent => sent.Attributes),
            Is.EquivalentTo(new[] { "title", "jobSummary" }), "the next export sends them again");

        // The target has caught up, and the import that shows the values confirms them.
        _targetUsers[Ada] = _sourceUsers[Ada];
        await ImportTargetAsync();
        Assert.That(PendingExportsOf(ada), Is.Empty, "an import that shows the values confirms the export");
    }

    /// <summary>
    /// Every import after the window reports the change again, not only the first (#3247), and counts it: inside the
    /// window an import holds the change, says so, and counts nothing; once the window has passed, each Delta Import that
    /// still does not show the change reports it, one more import in a row each time, dated from the first. The next
    /// export sends it once; inside the window that export opens, the change is held again and the count stands; once
    /// that window has passed too, the next import counts on from it; and the import that shows the values confirms
    /// the export.
    /// </summary>
    [Test]
    public async Task HeldAttributeChange_EveryImportAfterTheWindow_ReportsItAgainWithHowManyImportsHaveNotShownItAsync()
    {
        await SetUpAsync(enforceState: false);
        await ProvisionAsync();

        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var ada = TargetCso(Ada);
        var exported = ExportedChanges(ada, "title", "jobSummary");

        var import = await _harness.ExecuteDeltaImportAsync("Target");
        AssertHeld(import, ada, exported);
        Assert.That(PendingExportsOf(ada).Single().NotConfirmedCount, Is.Zero, "an import inside the window counts nothing");

        MoveTimePastTheSettlingWindow(ada.Id);
        var first = await _harness.ExecuteDeltaImportAsync("Target");
        var second = await _harness.ExecuteDeltaImportAsync("Target");
        await _harness.TakeSnapshotAsync("After two Delta Imports outside the window that returned nothing");
        var pendingExport = PendingExportsOf(ada).Single();
        var firstItems = ItemsOf(first);
        var secondItems = ItemsOf(second);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstItems.Select(item => item.ErrorType), Is.EqualTo(new[] { (ActivityRunProfileExecutionItemErrorType?)ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed }),
                "the first import after the window reports the export as not confirmed");
            Assert.That(firstItems.Select(item => item.ErrorMessage), Has.None.Contains("imports in a row"), "with no count, since it is the first");
            Assert.That(secondItems.Select(item => item.ErrorType), Is.EqualTo(new[] { (ActivityRunProfileExecutionItemErrorType?)ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed }),
                "and so does the next, which reads it no better");
            Assert.That(secondItems.Select(item => item.ErrorMessage), Has.All.Contains("2 imports in a row have now not confirmed this export"));
            Assert.That(pendingExport.NotConfirmedCount, Is.EqualTo(2), "two imports in a row have not confirmed it");
            Assert.That(pendingExport.NotConfirmedSince, Is.Not.Null);
            Assert.That(pendingExport.LastNotConfirmedAt, Is.GreaterThanOrEqualTo(pendingExport.NotConfirmedSince ?? DateTime.MaxValue), "dated from the first of them");
        }

        var since = pendingExport.NotConfirmedSince;
        var sentBefore = _sentToTarget.Count;
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore).Count(sent => sent.ConnectedSystemObjectId == ada.Id), Is.EqualTo(1), "the next export sends it once");

        import = await _harness.ExecuteDeltaImportAsync("Target");
        AssertHeld(import, ada, ExportedChanges(ada, "title", "jobSummary"));
        Assert.That(PendingExportsOf(ada).Single().NotConfirmedCount, Is.EqualTo(2), "inside the window the send opens, the count stands");

        MoveTimePastTheSettlingWindow(ada.Id);
        var third = await _harness.ExecuteDeltaImportAsync("Target");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ItemsOf(third).Select(item => item.ErrorMessage), Has.All.Contains("3 imports in a row have now not confirmed this export"));
            Assert.That(PendingExportsOf(ada).Single().NotConfirmedCount, Is.EqualTo(3), "and once it has passed, the next import counts on");
            Assert.That(PendingExportsOf(ada).Single().NotConfirmedSince, Is.EqualTo(since), "from the same first import");
        }

        await _harness.ExecuteExportAsync("Target");
        _targetUsers[Ada] = _sourceUsers[Ada];
        await ImportTargetAsync();
        Assert.That(PendingExportsOf(ada), Is.Empty, "an import that shows the values confirms the export");
    }

    /// <summary>
    /// The same for a member added to a group (#3224): a Delta Import that does not return the group holds the addition
    /// inside the window and says so, and reports it as not confirmed once the window has passed.
    /// </summary>
    [Test]
    public async Task HeldMemberAddition_ADeltaImportDoesNotReturnTheGroup_IsHeldAndSaidSoInsideTheWindowAndReportedNotConfirmedOnceItHasPassedAsync()
    {
        await SetUpAsync(enforceState: false);
        await ProvisionAsync();

        _sourceMembers.Add(Grace);
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var group = TargetCso(Engineering);
        var exported = ExportedChanges(group, "member");
        Assert.That(exported.Select(c => c.ChangeType), Is.EqualTo(new[] { PendingExportAttributeChangeType.Add }), "arrange: the one member addition was exported");

        var import = await _harness.ExecuteDeltaImportAsync("Target");
        AssertHeld(import, group, exported);

        MoveTimePastTheSettlingWindow(group.Id);
        import = await _harness.ExecuteDeltaImportAsync("Target");
        var items = ItemsOf(import);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items.Select(item => (item.ConnectedSystemObjectId, item.ErrorType)),
                Is.EqualTo(new[] { ((Guid?)group.Id, (ActivityRunProfileExecutionItemErrorType?)ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed) }),
                "outside the window the import reports the addition as not confirmed");
            Assert.That(PendingExportsOf(group).SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Status),
                Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedNotConfirmed), "and marks it to be sent again");
        }

        var sentBefore = _sentToTarget.Count;
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore).Where(sent => sent.ConnectedSystemObjectId == group.Id).SelectMany(sent => sent.Attributes),
            Is.EqualTo(new[] { "member" }), "the next export sends the addition again");
    }

    /// <summary>
    /// The same for an object JIM created (#3224). A Delta Import that does not return it says nothing of whether it is
    /// there, so inside the window the creation is held and the import says so; the first import after the window
    /// reports it as not confirmed, and the next export sends the Create again.
    /// </summary>
    [Test]
    public async Task HeldCreate_ADeltaImportDoesNotReturnTheObject_IsHeldAndSaidSoInsideTheWindowAndReportedNotConfirmedOnceItHasPassedAsync()
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _sourceUsers[Linus] = ("Engineer", "Development");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var create = _harness.SyncRepo.PendingExports.Values.Single(pe => pe.ChangeType == PendingExportChangeType.Create);
        Assert.That(create.Status, Is.EqualTo(PendingExportStatus.Exported), "arrange: the creation was exported");
        var linusId = create.ConnectedSystemObjectId;
        var exportedAt = create.AttributeValueChanges.Select(c => c.LastExportedAt).ToList();

        var import = await _harness.ExecuteDeltaImportAsync("Target");
        await _harness.TakeSnapshotAsync("After the Delta Import that did not return the new object");
        var items = ItemsOf(import);
        var queued = _harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == linusId).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items.Select(item => item.ConnectedSystemObjectId), Is.EqualTo(new[] { linusId }), "one item, for the object whose creation awaits confirmation");
            Assert.That(items.Select(item => item.InformationMessage), Has.All.StartsWith(HeldCreateNotReturnedStatement),
                "the import says the creation awaits confirmation");
            Assert.That(items.Select(item => item.ErrorType), Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "a hold is not an error");
            Assert.That(queued.Select(pe => (pe.ChangeType, pe.Status)), Is.EqualTo(new[] { (PendingExportChangeType.Create, PendingExportStatus.Exported) }),
                "the creation is still exported and awaiting confirmation");
            Assert.That(queued.SelectMany(pe => pe.AttributeValueChanges).Select(c => c.LastExportedAt), Is.EqualTo(exportedAt));
        }

        var sentBefore = _sentToTarget.Count;
        await SynchroniseTargetAsync(ConnectedSystemRunType.DeltaSynchronisation);
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore).Where(sent => sent.ConnectedSystemObjectId == linusId), Is.Empty,
            "the next export does not create the object again");

        MoveTimePastTheSettlingWindow(linusId);
        import = await _harness.ExecuteDeltaImportAsync("Target");
        await _harness.TakeSnapshotAsync("After the Delta Import outside the window that did not return the new object");
        items = ItemsOf(import);
        queued = _harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == linusId).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items.Select(item => (item.ConnectedSystemObjectId, item.ErrorType)),
                Is.EqualTo(new[] { (linusId, (ActivityRunProfileExecutionItemErrorType?)ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed) }),
                "outside the window the import reports the creation as not confirmed");
            Assert.That(items.Select(item => item.ErrorMessage), Has.All.StartsWith(CreateNotReturnedStatement));
            Assert.That(items.Select(item => item.InformationMessage), Is.All.Null, "and does not say it is waiting");
            Assert.That(queued.Select(pe => (pe.ChangeType, pe.Status)), Is.EqualTo(new[] { (PendingExportChangeType.Create, PendingExportStatus.ExportNotConfirmed) }),
                "the creation is marked to be sent again, still as a creation");
        }

        sentBefore = _sentToTarget.Count;
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore).Where(sent => sent.ConnectedSystemObjectId == linusId).ToList(), Has.Count.EqualTo(1),
            "the next export sends the Create again");
    }

    /// <summary>
    /// A Connector that declares no window is untouched (#3224): absence from its Delta Import says nothing, so the
    /// import reports nothing for an object it did not return and the export goes on awaiting confirmation, as before.
    /// </summary>
    [Test]
    public async Task ConnectorDeclaresNoWindow_ADeltaImportDoesNotReturnTheObject_ReportsNothingAndLeavesTheExportAwaitingConfirmationAsBeforeAsync()
    {
        await SetUpAsync(enforceState: false, targetConnector: new MockCallConnector());
        await ProvisionAsync();

        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var ada = TargetCso(Ada);
        var exported = ExportedChanges(ada, "title", "jobSummary");

        MoveTimePastTheSettlingWindow(ada.Id);
        var import = await _harness.ExecuteDeltaImportAsync("Target");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ItemsOf(import), Is.Empty, "the import reports nothing");
            Assert.That(_harness.SyncRepo.GetExportAwaitingFirstJudgementSummariesCallCount, Is.Zero,
                "and no import of a Connector with no window asks which exports await their first judgement");
            Assert.That(PendingExportsOf(ada).Select(pe => pe.Status), Is.EqualTo(new[] { PendingExportStatus.Exported }));
            Assert.That(PendingExportsOf(ada).SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Status),
                Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation), "and the changes still await confirmation");
            Assert.That(PendingExportsOf(ada).SelectMany(pe => pe.AttributeValueChanges).ToList(), Has.Count.EqualTo(exported.Count));
        }
    }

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

    /// <summary>The import held the changes: nothing reported as an error, and the object's item says so.</summary>
    private void AssertHeld(Activity import, ConnectedSystemObject cso, List<ExportedChange> exported)
    {
        var items = import.RunProfileExecutionItems
            .Concat(_harness.SyncRepo.Rpeis.Values.Where(item => item.ActivityId == import.Id))
            .Where(item => item.ConnectedSystemObjectId == cso.Id)
            .Distinct()
            .ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items.Select(item => item.InformationMessage).Where(message => message != null),
                Has.Exactly(1).StartsWith(HeldStatement), "the import says on the object's item that the export awaits confirmation");
            Assert.That(items.Select(item => item.ErrorType),
                Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "a hold is not an error");
        }

        AssertStillHeldAsExported(cso, exported, "after the import");
    }

    /// <summary>
    /// The synchronisation preview of the object says what the synchronisation does: it proposes no correction, and no
    /// export, for a change that is held.
    /// </summary>
    private async Task AssertThePreviewProposesNoCorrectionAsync(ConnectedSystemObject cso, bool enforceState)
    {
        var preview = await _harness.Jim.SyncPreview.PreviewSyncForCsoAsync(_harness.GetConnectedSystem("Target").Id, cso.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(preview.Errors, Is.Empty, "arrange: the preview ran");
            Assert.That(preview.DriftCorrections, Is.Empty,
                $"the preview proposes no correction restating the held change (state enforced: {enforceState})");
            Assert.That(preview.Outbound.ProposedExports, Is.Empty, "the preview proposes no export for the held change");
        }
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

    #region Steps

    private async Task ImportAndSynchroniseSourceAsync(ConnectedSystemRunType synchronisation = ConnectedSystemRunType.FullSynchronisation)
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
        var group = new ConnectedSystemImportObject
        {
            ChangeType = ObjectChangeType.NotSet,
            ObjectType = "Group",
            Attributes =
            [
                new() { Name = "objectGUID", GuidValues = [_sourceIds[Engineering]] },
                new() { Name = "distinguishedName", StringValues = [$"CN={Engineering},OU=Groups,DC=source,DC=local"] },
                new() { Name = "cn", StringValues = [Engineering] },
                new() { Name = "member", ReferenceValues = [.. _sourceMembers.Select(SourceUserDn)] }
            ]
        };

        _harness.GetConnector("Source").QueueImportObjects([.. users, group]);
        await _harness.ExecuteFullImportAsync("Source");
        if (synchronisation == ConnectedSystemRunType.DeltaSynchronisation)
            await _harness.ExecuteDeltaSyncAsync("Source");
        else
            await _harness.ExecuteFullSyncAsync("Source");
    }

    /// <summary>A Full Import of the target, answered with what the target holds at this moment in the test.</summary>
    private async Task<Activity> ImportTargetAsync()
    {
        var users = _targetUsers.Select(user => new ConnectedSystemImportObject
        {
            ChangeType = ObjectChangeType.NotSet,
            ObjectType = "User",
            Attributes =
            [
                new() { Name = "objectGUID", GuidValues = [_targetIds[user.Key]] },
                new() { Name = "distinguishedName", StringValues = [TargetUserDn(user.Key)] },
                new() { Name = "cn", StringValues = [user.Key] },
                new() { Name = "title", StringValues = [user.Value.Title] },
                new() { Name = "department", StringValues = [user.Value.Department] },
                new() { Name = "jobSummary", StringValues = [$"Title: {user.Value.Title}"] }
            ]
        });
        var group = new ConnectedSystemImportObject
        {
            ChangeType = ObjectChangeType.NotSet,
            ObjectType = "Group",
            Attributes =
            [
                new() { Name = "objectGUID", GuidValues = [_targetIds[Engineering]] },
                new() { Name = "distinguishedName", StringValues = [$"CN={Engineering},OU=Groups,DC=target,DC=local"] },
                new() { Name = "cn", StringValues = [Engineering] },
                new() { Name = "member", ReferenceValues = [.. _targetMembers.Select(TargetUserDn)] }
            ]
        };

        _harness.GetConnector("Target").QueueImportObjects([.. users, group]);
        return await _harness.ExecuteFullImportAsync("Target");
    }

    private Task<Activity> SynchroniseTargetAsync(ConnectedSystemRunType synchronisation) =>
        synchronisation == ConnectedSystemRunType.DeltaSynchronisation
            ? _harness.ExecuteDeltaSyncAsync("Target")
            : _harness.ExecuteFullSyncAsync("Target");

    /// <summary>
    /// Brings the source's two users and its group into the Metaverse and the target, and confirms them there: the target
    /// holds everything it was sent, and nothing is left to export.
    /// </summary>
    private async Task ProvisionAsync()
    {
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");

        foreach (var user in _sourceUsers)
            _targetUsers[user.Key] = user.Value;
        _targetMembers.AddRange(_sourceMembers);
        await ImportTargetAsync();
        await _harness.ExecuteFullSyncAsync("Target");

        // A reference to an object created in the same export goes out in a second pass.
        await _harness.ExecuteExportAsync("Target");
        await ImportTargetAsync();
        await _harness.ExecuteFullSyncAsync("Target");

        await _harness.TakeSnapshotAsync("Provisioned");
        Assert.That(_harness.SyncRepo.PendingExports.Values, Is.Empty, "arrange: provisioned and confirmed, with nothing left to export");
        _sentToTarget.Clear();
    }

    private static string SourceUserDn(string name) => $"CN={name},OU=Users,DC=source,DC=local";

    private static string TargetUserDn(string name) => $"CN={name},OU=Users,DC=target,DC=local";

    private ConnectedSystemObject TargetCso(string name)
    {
        var target = _harness.GetConnectedSystem("Target");
        return _harness.SyncRepo.ConnectedSystemObjects.Values.Single(cso =>
            cso.ConnectedSystemId == target.Id &&
            cso.AttributeValues.Any(av => av.AttributeId == cso.ExternalIdAttributeId && av.GuidValue == _targetIds[name]));
    }

    private List<PendingExport> PendingExportsOf(ConnectedSystemObject cso) =>
        _harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == cso.Id).ToList();

    private List<ActivityRunProfileExecutionItem> ItemsOf(Activity activity) =>
        activity.RunProfileExecutionItems
            .Concat(_harness.SyncRepo.Rpeis.Values.Where(item => item.ActivityId == activity.Id))
            .Distinct()
            .ToList();

    /// <summary>
    /// Moves time past the settling window for an object's exported changes, by moving the time they were exported back
    /// by more than the Connector's ten minutes.
    /// </summary>
    private void MoveTimePastTheSettlingWindow(Guid? connectedSystemObjectId)
    {
        foreach (var change in _harness.SyncRepo.PendingExports.Values
                     .Where(pe => pe.ConnectedSystemObjectId == connectedSystemObjectId)
                     .SelectMany(pe => pe.AttributeValueChanges))
            change.LastExportedAt = change.LastExportedAt?.AddMinutes(-11);
    }

    #endregion

    #region Set-up

    /// <summary>A Connector for an eventually consistent Connected System: it declares a ten minute settling window.</summary>
    private sealed class EventuallyConsistentConnector : MockCallConnector, IConnectorExportSettling
    {
        public TimeSpan? ExportSettlingWindow => TimeSpan.FromMinutes(10);
    }

    /// <summary>
    /// A source of users and a group, and a target they are provisioned to. A user's title and department flow to the
    /// target directly, and its jobSummary is an expression of the title; the group's members flow as references.
    /// </summary>
    private async Task SetUpAsync(bool enforceState, MockCallConnector? targetConnector = null)
    {
        await _harness.CreateConnectedSystemAsync("Source");
        await _harness.CreateObjectTypeAsync("Source", "User", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringSecondaryExternalId("distinguishedName")
            .WithStringAttribute("cn")
            .WithStringAttribute("title")
            .WithStringAttribute("department"));
        await _harness.CreateObjectTypeAsync("Source", "Group", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringSecondaryExternalId("distinguishedName")
            .WithStringAttribute("cn")
            .WithReferenceAttribute("member", isMultiValued: true));

        await _harness.CreateConnectedSystemAsync("Target", connector: targetConnector ?? new EventuallyConsistentConnector());
        _harness.GetConnector("Target").WithConnectedSystemExportResultFactory(pendingExport =>
        {
            _sentToTarget.Add((pendingExport.ConnectedSystemObjectId, pendingExport.AttributeValueChanges.Select(c => c.Attribute!.Name).ToList()));
            return pendingExport.ChangeType == PendingExportChangeType.Create
                ? ConnectedSystemExportResult.Succeeded(Guid.NewGuid().ToString())
                : ConnectedSystemExportResult.Succeeded();
        });
        await _harness.CreateObjectTypeAsync("Target", "User", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringSecondaryExternalId("distinguishedName")
            .WithStringAttribute("cn")
            .WithStringAttribute("title")
            .WithStringAttribute("department")
            .WithStringAttribute("jobSummary"));
        await _harness.CreateObjectTypeAsync("Target", "Group", t => t
            .WithGuidExternalId("objectGUID")
            .WithStringSecondaryExternalId("distinguishedName")
            .WithStringAttribute("cn")
            .WithReferenceAttribute("member", isMultiValued: true));

        var personType = await _harness.CreateMetaverseObjectTypeAsync("Person", t => t
            .WithStringAttribute("cn")
            .WithStringAttribute("title")
            .WithStringAttribute("department"));
        var groupType = await _harness.CreateMetaverseObjectTypeAsync("Group", t => t
            .WithStringAttribute("cn")
            .WithReferenceAttribute("member", isMultiValued: true));

        var sourceUser = _harness.GetObjectType("Source", "User");
        var sourceGroup = _harness.GetObjectType("Source", "Group");
        var targetUser = _harness.GetObjectType("Target", "User");
        var targetGroup = _harness.GetObjectType("Target", "Group");

        var mvPersonCn = await MetaverseAttributeAsync("cn", "Person");
        var mvTitle = await MetaverseAttributeAsync("title", "Person");
        var mvDepartment = await MetaverseAttributeAsync("department", "Person");
        var mvGroupCn = await MetaverseAttributeAsync("cn", "Group");
        var mvMember = await MetaverseAttributeAsync("member", "Group");

        await _harness.CreateSyncRuleAsync("Source User Import", "Source", "User", personType, SyncRuleDirection.Import, r => r
            .WithProjection()
            .WithAttributeFlow(mvPersonCn, Attribute(sourceUser, "cn"))
            .WithAttributeFlow(mvTitle, Attribute(sourceUser, "title"))
            .WithAttributeFlow(mvDepartment, Attribute(sourceUser, "department")));
        await _harness.CreateSyncRuleAsync("Source Group Import", "Source", "Group", groupType, SyncRuleDirection.Import, r => r
            .WithProjection()
            .WithAttributeFlow(mvGroupCn, Attribute(sourceGroup, "cn"))
            .WithAttributeFlow(mvMember, Attribute(sourceGroup, "member")));

        await _harness.CreateSyncRuleAsync("Target User Export", "Target", "User", personType, SyncRuleDirection.Export, r => r
            .WithProvisioning()
            .WithEnforceState(enforceState)
            .WithAttributeFlow(mvPersonCn, Attribute(targetUser, "cn"))
            .WithAttributeFlow(mvTitle, Attribute(targetUser, "title"))
            .WithAttributeFlow(mvDepartment, Attribute(targetUser, "department"))
            .WithExpressionFlow("\"Title: \" + mv[\"title\"]", Attribute(targetUser, "jobSummary"))
            .WithExpressionFlow("\"CN=\" + mv[\"cn\"] + \",OU=Users,DC=target,DC=local\"", Attribute(targetUser, "distinguishedName")));
        await _harness.CreateSyncRuleAsync("Target Group Export", "Target", "Group", groupType, SyncRuleDirection.Export, r => r
            .WithProvisioning()
            .WithEnforceState(enforceState)
            .WithAttributeFlow(mvGroupCn, Attribute(targetGroup, "cn"))
            .WithAttributeFlow(mvMember, Attribute(targetGroup, "member"))
            .WithExpressionFlow("\"CN=\" + mv[\"cn\"] + \",OU=Groups,DC=target,DC=local\"", Attribute(targetGroup, "distinguishedName")));
    }

    private static ConnectedSystemObjectTypeAttribute Attribute(ConnectedSystemObjectType objectType, string name) =>
        objectType.Attributes.First(a => a.Name == name);

    private Task<MetaverseAttribute> MetaverseAttributeAsync(string name, string objectTypeName) =>
        _harness.DbContext.MetaverseAttributes.FirstAsync(a => a.Name == name && a.MetaverseObjectTypes.Any(t => t.Name == objectTypeName));

    #endregion
}
