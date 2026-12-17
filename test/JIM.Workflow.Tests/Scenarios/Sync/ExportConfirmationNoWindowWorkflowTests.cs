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
/// What confirms, reports and sends again an export to a Connected System whose Connector declares no export settling
/// window (#3247), on the shape most directories have: an object is named by a value known before it is created (its
/// distinguished name), a Full Import returns every object, and a Delta Import returns only what the system reports as
/// changed.
/// <para>
/// Such a Connector has no hold: a change an import reads and does not find is reported as not confirmed at once and
/// sent again by the next export. What these tests pin is which import judges a change, and that none confirms a
/// change it has not read:
/// </para>
/// <list type="bullet">
/// <item>the Full Import after an export compares every object the export wrote to, whatever JIM held for it before;</item>
/// <item>a change reported as not confirmed is reported again by every import that still does not show it, Full or
/// Delta, returned or not, with how many imports in a row have not shown it and since when; the next export sends it
/// once;</item>
/// <item>a Delta Import judges a change no import has judged since it was sent only on the objects it returns, and says
/// nothing of the others, which the next Full Import judges (that a Connector that can read one object again is handed
/// the objects to read, window or no window, is proposed and pinned as a known failure);</item>
/// <item>a value the import could not read confirms nothing.</item>
/// </list>
/// <see cref="ExportSettlingWorkflowTests"/> proves the same for a Connector that declares a window.
/// </summary>
[TestFixture]
public class ExportConfirmationNoWindowWorkflowTests
{
    private const string Ada = "Ada";
    private const string Grace = "Grace";
    private const string Linus = "Linus";
    private const string Engineering = "Engineering";
    private const string NotConfirmedStatement = "We exported a change, but did not get confirmation of it";
    private const string CreateNotListedStatement = "The Create export succeeded, but this import read every object and did not report this one back";

    private WorkflowTestHarness _harness = null!;

    /// <summary>What the source holds, and so what the next import from it returns.</summary>
    private readonly Dictionary<string, (string Title, string Department)> _sourceUsers = new();
    private readonly List<string> _sourceMembers = [];

    /// <summary>What the target holds at this moment in the test: not necessarily what it was last sent.</summary>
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

    #region (a) An export that changes nothing JIM holds

    /// <summary>
    /// A change is queued, and before it is exported the target comes to hold the value by another hand and an import
    /// reads it. The export then sends a value JIM already holds for the object, so recording it changes nothing. The
    /// Full Import that follows must still compare the object and confirm the export: passed over as unchanged, the
    /// export would await confirmation for ever, since nothing would ever make the object read differently.
    /// </summary>
    [Test]
    public async Task QueuedChange_TheTargetAlreadyHoldsTheValueWhenItIsExported_TheNextFullImportConfirmsItAsync()
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        var ada = TargetCso(Ada);
        Assert.That(PendingExportsOf(ada).Select(pe => pe.Status), Is.EqualTo(new[] { PendingExportStatus.Pending }), "arrange: the change is queued");

        // Someone makes the same change in the target, and an import reads it before the export runs.
        _targetUsers[Ada] = _sourceUsers[Ada];
        await ImportTargetAsync();
        Assert.That(PendingExportsOf(ada).Select(pe => pe.Status), Is.EqualTo(new[] { PendingExportStatus.Pending }), "arrange: and is still queued after the import");

        await _harness.ExecuteExportAsync("Target");
        await _harness.TakeSnapshotAsync("After the export of a value the object already held");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_sentToTarget.Where(sent => sent.ConnectedSystemObjectId == ada.Id).SelectMany(sent => sent.Attributes),
                Is.EquivalentTo(new[] { "title", "jobSummary" }), "arrange: the export sent the change");
            Assert.That(PendingExportsOf(ada).SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Status),
                Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation), "arrange: and it awaits confirmation");
        }

        var import = await ImportTargetAsync();
        await _harness.TakeSnapshotAsync("After the Full Import that follows it");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PendingExportsOf(ada), Is.Empty, "the Full Import after the export reads the values and confirms it");
            Assert.That(ItemsOf(import).Select(item => item.ErrorType),
                Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "with nothing reported");
        }
    }

    #endregion

    #region (b) A further import before the next export

    /// <summary>
    /// What an administrator sees across import, import, import, export, import when a write does not take. The first
    /// import after the export reads the earlier value, reports the export as not confirmed and marks it to be sent again.
    /// Every further Full Import before the next export reads the same object again and reports it again (#3247), each
    /// counting one more import in a row that has not confirmed it, dated from the first: an import does not pass the
    /// object over as unchanged while its change is outstanding. The reports send nothing; the next export sends the
    /// change once, the import after that counts on if it still does not show, and the import that shows it confirms it.
    /// </summary>
    [Test]
    public async Task UnconfirmedChange_EveryFurtherFullImportBeforeTheNextExport_ReportsItAgainWithACountAndTheNextExportSendsItOnceAsync()
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var ada = TargetCso(Ada);

        // The target accepted the write and did not keep it: it still answers with the earlier values.
        var first = await ImportTargetAsync();
        AssertReportedNotConfirmed(first, ada, "the first import after the export");
        var since = PendingExportsOf(ada).Single().NotConfirmedSince;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PendingExportsOf(ada).Single().NotConfirmedCount, Is.EqualTo(1), "one import has not confirmed it");
            Assert.That(since, Is.Not.Null, "dated from that import");
            Assert.That(ItemsOf(first).Single(item => item.ConnectedSystemObjectId == ada.Id).ErrorMessage, Does.Not.Contain("imports in a row"),
                "the first report carries no count");
        }

        var sentBefore = _sentToTarget.Count;
        for (var count = 2; count <= 3; count++)
        {
            var further = await ImportTargetAsync();
            await _harness.TakeSnapshotAsync($"After further Full Import {count} before the next export");
            AssertReportedNotConfirmed(further, ada, $"further Full Import {count}");
            var pendingExport = PendingExportsOf(ada).Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ItemsOf(further).Single(item => item.ConnectedSystemObjectId == ada.Id).ErrorMessage,
                    Does.Contain($"{count} imports in a row have now not confirmed this export"), $"further Full Import {count} says how many imports have not shown it");
                Assert.That(further.Status, Is.EqualTo(first.Status), "and its Activity completes as the first import's did");
                Assert.That(pendingExport.NotConfirmedCount, Is.EqualTo(count), "the Pending Export counts each import in a row");
                Assert.That(pendingExport.NotConfirmedSince, Is.EqualTo(since), "dated from the first of them");
                Assert.That(pendingExport.LastNotConfirmedAt, Is.GreaterThanOrEqualTo(since));
            }
        }

        Assert.That(_sentToTarget.Skip(sentBefore), Is.Empty, "reporting it again sends nothing");

        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore).Where(sent => sent.ConnectedSystemObjectId == ada.Id).Select(sent => sent.Attributes).ToList(),
            Has.Count.EqualTo(1).And.All.EquivalentTo(new[] { "title", "jobSummary" }), "the next export sends the change again, once");
        Assert.That(PendingExportsOf(ada).Single().NotConfirmedCount, Is.EqualTo(3), "sending it again does not end the run");

        var afterExport = await ImportTargetAsync();
        AssertReportedNotConfirmed(afterExport, ada, "the import after the export that sent it again");
        Assert.That(PendingExportsOf(ada).Single().NotConfirmedCount, Is.EqualTo(4), "which counts on from the run");

        // This time the target keeps the write.
        await _harness.ExecuteExportAsync("Target");
        _targetUsers[Ada] = _sourceUsers[Ada];
        await ImportTargetAsync();
        Assert.That(PendingExportsOf(ada), Is.Empty, "an import that shows the values confirms the export, and the run ends with it");

        // A later change that does not take starts a run of its own.
        _sourceUsers[Ada] = ("Principal Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        _targetUsers[Ada] = ("Senior Analyst", "Research");
        var next = await ImportTargetAsync();
        AssertReportedNotConfirmed(next, ada, "the first import after a later export");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PendingExportsOf(ada).Single().NotConfirmedCount, Is.EqualTo(1), "counted from one again");
            Assert.That(ItemsOf(next).Single(item => item.ConnectedSystemObjectId == ada.Id).ErrorMessage, Does.Not.Contain("imports in a row"));
        }
    }

    /// <summary>
    /// A change reported as not confirmed is confirmed by a later import that shows it, without being sent again: a
    /// directory that answered the first import from a server the write had not reached yet.
    /// </summary>
    [Test]
    public async Task UnconfirmedChange_AFurtherFullImportShowsTheValue_ConfirmsItWithoutItBeingSentAgainAsync()
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var ada = TargetCso(Ada);

        var first = await ImportTargetAsync();
        AssertReportedNotConfirmed(first, ada, "the first import after the export");

        var sentBefore = _sentToTarget.Count;
        _targetUsers[Ada] = _sourceUsers[Ada];
        var second = await ImportTargetAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PendingExportsOf(ada), Is.Empty, "the import that shows the values confirms the export");
            Assert.That(ItemsOf(second).Select(item => item.ErrorType),
                Is.All.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "with nothing reported");
            Assert.That(_sentToTarget.Skip(sentBefore), Is.Empty, "and nothing was sent again");
        }
    }

    #endregion

    #region (c) A Delta Import

    /// <summary>
    /// A write the target accepted and lost changes nothing there, so a Delta Import is told nothing of the object. Until
    /// an import has read the object, such an import cannot tell an object that was not changed from one it was not told
    /// of, so it reports nothing and the export goes on awaiting confirmation, however many Delta Imports run. The next
    /// Full Import reads the object, finds the earlier value and reports the export as not confirmed. From then on every
    /// Delta Import reports it again, though it is told nothing of the object (#3247), judging it from what JIM holds and
    /// counting one more import in a row each time; the reports send nothing, and the next export sends the change once.
    /// </summary>
    [Test]
    public async Task ExportedChange_DeltaImportsAreToldNothingOfTheObject_AwaitConfirmationUntilAFullImportReportsItAndThenEachReportsItAgainAsync()
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var ada = TargetCso(Ada);

        for (var round = 1; round <= 3; round++)
        {
            var delta = await _harness.ExecuteDeltaImportAsync("Target");
            await _harness.ExecuteDeltaSyncAsync("Target");
            var sentBefore = _sentToTarget.Count;
            await _harness.ExecuteExportAsync("Target");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ItemsOf(delta), Is.Empty, $"Delta Import {round} reports nothing");
                Assert.That(PendingExportsOf(ada).Select(pe => pe.Status), Is.EqualTo(new[] { PendingExportStatus.Exported }),
                    $"after Delta Import {round} the export still awaits confirmation");
                Assert.That(_sentToTarget.Skip(sentBefore), Is.Empty, $"and the export after Delta Import {round} sends nothing");
            }
        }

        Assert.That(_harness.SyncRepo.GetExportAwaitingFirstJudgementSummariesCallCount, Is.Zero,
            "no import of a Connector with no window asks which exports await their first judgement");

        var full = await ImportTargetAsync();
        await _harness.TakeSnapshotAsync("After the Full Import that reads the earlier value");
        AssertReportedNotConfirmed(full, ada, "the next Full Import");

        var sentBeforeDeltas = _sentToTarget.Count;
        for (var count = 2; count <= 3; count++)
        {
            var delta = await _harness.ExecuteDeltaImportAsync("Target");
            await _harness.TakeSnapshotAsync($"After Delta Import {count} that was told nothing of the object");
            AssertReportedNotConfirmed(delta, ada, $"Delta Import {count}, told nothing of the object");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ItemsOf(delta).Single(item => item.ConnectedSystemObjectId == ada.Id).ErrorMessage,
                    Does.Contain($"{count} imports in a row have now not confirmed this export"));
                Assert.That(PendingExportsOf(ada).Single().NotConfirmedCount, Is.EqualTo(count));
            }
        }

        Assert.That(_sentToTarget.Skip(sentBeforeDeltas), Is.Empty, "reporting it again sends nothing");
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBeforeDeltas).Where(sent => sent.ConnectedSystemObjectId == ada.Id).Select(sent => sent.Attributes).ToList(),
            Has.Count.EqualTo(1).And.All.EquivalentTo(new[] { "title", "jobSummary" }), "and the next export sends the change again, once");
    }

    /// <summary>
    /// A write someone overwrote back is a change in the target, so a Delta Import is told of the object. It reads the
    /// earlier value, reports the export as not confirmed, and the next export sends it again.
    /// </summary>
    [Test]
    public async Task ExportedChange_ADeltaImportReturnsTheObjectWithItsEarlierValue_ReportsItNotConfirmedAndItIsSentAgainAsync()
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var ada = TargetCso(Ada);

        _harness.GetConnector("Target").QueueImportObjects(TargetUser(Ada));
        var delta = await _harness.ExecuteDeltaImportAsync("Target");
        AssertReportedNotConfirmed(delta, ada, "the Delta Import that returns the object");

        var sentBefore = _sentToTarget.Count;
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore).Where(sent => sent.ConnectedSystemObjectId == ada.Id).SelectMany(sent => sent.Attributes),
            Is.EquivalentTo(new[] { "title", "jobSummary" }), "and the next export sends the change again");
    }

    /// <summary>
    /// The same for an object JIM created that the target accepted and does not hold: a Delta Import is told nothing of
    /// it, reports nothing, and the creation goes on awaiting confirmation. The next Full Import reads every object, does
    /// not list this one, reports the creation as not confirmed, and the next export sends the Create again.
    /// </summary>
    [Test]
    public async Task ExportedCreate_DeltaImportsAreToldNothingOfTheObject_AwaitsConfirmationUntilTheNextFullImportReportsItAndTheCreateIsSentAgainAsync()
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _sourceUsers[Linus] = ("Engineer", "Development");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var create = _harness.SyncRepo.PendingExports.Values.Single(pe => pe.ChangeType == PendingExportChangeType.Create);
        Assert.That(create.Status, Is.EqualTo(PendingExportStatus.Exported), "arrange: the creation was exported");
        var linusId = create.ConnectedSystemObjectId;

        for (var round = 1; round <= 3; round++)
        {
            var delta = await _harness.ExecuteDeltaImportAsync("Target");
            await _harness.ExecuteDeltaSyncAsync("Target");
            var sentBefore = _sentToTarget.Count;
            await _harness.ExecuteExportAsync("Target");
            var queued = _harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == linusId).ToList();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ItemsOf(delta), Is.Empty, $"Delta Import {round} reports nothing");
                Assert.That(queued.Select(pe => (pe.ChangeType, pe.Status)), Is.EqualTo(new[] { (PendingExportChangeType.Create, PendingExportStatus.Exported) }),
                    $"after Delta Import {round} the creation still awaits confirmation");
                Assert.That(_sentToTarget.Skip(sentBefore).Where(sent => sent.ConnectedSystemObjectId == linusId), Is.Empty,
                    $"and the export after Delta Import {round} does not create the object again");
            }
        }

        var full = await ImportTargetAsync();
        await _harness.TakeSnapshotAsync("After the Full Import that does not list the created object");
        var items = ItemsOf(full).Where(item => item.ConnectedSystemObjectId == linusId).ToList();
        var afterFull = _harness.SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == linusId).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items.Select(item => item.ErrorType), Is.EqualTo(new[] { (ActivityRunProfileExecutionItemErrorType?)ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed }),
                "the next Full Import reports the creation as not confirmed");
            Assert.That(items.Select(item => item.ErrorMessage), Has.All.StartsWith(CreateNotListedStatement));
            Assert.That(afterFull.Select(pe => (pe.ChangeType, pe.Status)), Is.EqualTo(new[] { (PendingExportChangeType.Create, PendingExportStatus.ExportNotConfirmed) }),
                "and marks it to be sent again, still as a creation");
        }

        // A further Full Import before the next export still does not list it, and reports it again (#3247).
        var further = await ImportTargetAsync();
        var furtherItems = ItemsOf(further).Where(item => item.ConnectedSystemObjectId == linusId).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(furtherItems.Select(item => item.ErrorType), Is.EqualTo(new[] { (ActivityRunProfileExecutionItemErrorType?)ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed }),
                "a further Full Import reports the creation as not confirmed again");
            Assert.That(furtherItems.Select(item => item.ErrorMessage), Has.All.StartsWith(CreateNotListedStatement)
                .And.All.Contains("2 imports in a row have now not confirmed this export"));
            Assert.That(_harness.SyncRepo.PendingExports.Values.Single(pe => pe.ConnectedSystemObjectId == linusId).NotConfirmedCount, Is.EqualTo(2));
        }

        var sentBeforeRetry = _sentToTarget.Count;
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBeforeRetry).Where(sent => sent.ConnectedSystemObjectId == linusId).ToList(), Has.Count.EqualTo(1),
            "the next export sends the Create again");
    }

    /// <summary>
    /// The rule proposed for a Delta Import (#3247): a Connector that can read one object again is handed the objects
    /// with an export awaiting confirmation before each Delta Import, window or no window, so the export is judged from a
    /// real read: here the read finds the earlier value, and the Delta Import reports the export as not confirmed although
    /// the target reported no change. Today only a Connector that declares a window is handed them; no Connector without
    /// one implements the interface, so nothing shipped behaves differently either way.
    /// </summary>
    [Test]
    [Explicit("Known failure (#3247): a Connector with no export settling window is not handed the objects to read again before a Delta Import; awaiting a decision")]
    public async Task ConnectorThatCanReadAnObjectAgain_ADeltaImportToldNothingOfTheObject_ReadsItAndReportsTheExportNotConfirmedAsync()
    {
        var connector = new ReadsAgainConnector();
        await SetUpAsync(enforceState: true, connector);
        connector.Read = handed =>
        {
            foreach (var name in _targetUsers.Keys.Where(name =>
                         handed.TryGetValue("User", out var ids) && ids.Contains(_targetIds[name].ToString(), StringComparer.OrdinalIgnoreCase)))
                connector.QueueImportObjects(TargetUser(name));
        };
        await ProvisionAsync();

        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var ada = TargetCso(Ada);

        connector.Handed.Clear();
        var delta = await _harness.ExecuteDeltaImportAsync("Target");
        await _harness.TakeSnapshotAsync("After the Delta Import that read the object again");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(connector.Handed, Has.Count.EqualTo(1), "the Delta Import hands the Connector the objects to read, once");
            Assert.That(connector.Handed.SelectMany(handed => handed.Values).SelectMany(ids => ids), Is.EqualTo(new[] { _targetIds[Ada].ToString() }).IgnoreCase,
                "which are the objects with an export awaiting confirmation");
        }

        AssertReportedNotConfirmed(delta, ada, "the Delta Import that read the object again");

        // Reported, the export no longer awaits a first judgement, so the next Delta Import is handed nothing.
        connector.Handed.Clear();
        await _harness.ExecuteDeltaImportAsync("Target");
        Assert.That(connector.Handed.SelectMany(handed => handed.Values).SelectMany(ids => ids), Is.Empty,
            "a Delta Import with nothing awaiting confirmation is handed no objects");
    }

    #endregion

    #region (d) A value the import could not read

    /// <summary>
    /// An import that cannot read an attribute's value leaves the attribute as JIM held it, which after an export is the
    /// value the export wrote there. That is no evidence the target holds it, so the export is not confirmed by it: the
    /// import reports the change as not confirmed, beside the value it could not read, and the next export sends it
    /// again. The change to the attribute the import did read is confirmed as usual.
    /// </summary>
    [Test]
    public async Task ExportedChange_TheImportCannotReadTheAttribute_IsNotConfirmedByTheValueTheExportWroteAndIsSentAgainAsync()
    {
        await SetUpAsync(enforceState: true);
        await ProvisionAsync();

        _sourceUsers[Ada] = ("Senior Analyst", "Research");
        await ImportAndSynchroniseSourceAsync();
        await _harness.ExecuteExportAsync("Target");
        var ada = TargetCso(Ada);

        // The target shows the new jobSummary, and answers for the title with a value the Connector cannot read.
        _targetUsers[Ada] = _sourceUsers[Ada];
        var import = await ImportTargetAsync(unreadableTitleOf: Ada);
        await _harness.TakeSnapshotAsync("After the Full Import that could not read the title");
        var items = ItemsOf(import).Where(item => item.ConnectedSystemObjectId == ada.Id).ToList();
        var changes = PendingExportsOf(ada).SelectMany(pe => pe.AttributeValueChanges).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items, Has.Count.EqualTo(1), "one item for the object");
            Assert.That(items.Select(item => item.AttributeValueErrorsJson), Is.All.Not.Null, "it carries the value the import could not read");
            Assert.That(changes.Select(c => (c.Attribute?.Name, c.Status)),
                Is.EqualTo(new[] { ((string?)"title", PendingExportAttributeChangeStatus.ExportedNotConfirmed) }),
                "the change to the attribute the import could not read is not confirmed, and the change it did read is");
            Assert.That(items.SelectMany(item => item.SyncOutcomes).Select(outcome => outcome.OutcomeType),
                Has.Some.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.ExportFailed), "and the item reports the export as not confirmed");
            Assert.That(PendingExportsOf(ada).Select(pe => pe.Status), Is.EqualTo(new[] { PendingExportStatus.ExportNotConfirmed }));
        }

        var sentBefore = _sentToTarget.Count;
        await _harness.ExecuteExportAsync("Target");
        Assert.That(_sentToTarget.Skip(sentBefore).Where(sent => sent.ConnectedSystemObjectId == ada.Id).SelectMany(sent => sent.Attributes),
            Is.EquivalentTo(new[] { "title" }), "the next export sends the title again");

        await ImportTargetAsync();
        Assert.That(PendingExportsOf(ada), Is.Empty, "and the import that reads the title confirms it");
    }

    #endregion

    #region Assertions

    /// <summary>The import reported the object's export as not confirmed, on one item, and marked it to be sent again.</summary>
    private void AssertReportedNotConfirmed(Activity import, ConnectedSystemObject cso, string which)
    {
        var items = ItemsOf(import).Where(item => item.ConnectedSystemObjectId == cso.Id).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items.Select(item => item.ErrorType), Is.EqualTo(new[] { (ActivityRunProfileExecutionItemErrorType?)ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed }),
                $"{which} reports the export as not confirmed, on one item for the object");
            Assert.That(items.Select(item => item.ErrorMessage), Has.All.StartsWith(NotConfirmedStatement));
            Assert.That(PendingExportsOf(cso).Select(pe => pe.Status), Is.EqualTo(new[] { PendingExportStatus.ExportNotConfirmed }),
                $"{which} marks the export not confirmed");
            Assert.That(PendingExportsOf(cso).SelectMany(pe => pe.AttributeValueChanges).Select(c => (c.Attribute?.Name, c.Status)),
                Is.EquivalentTo(new[]
                {
                    ((string?)"title", PendingExportAttributeChangeStatus.ExportedNotConfirmed),
                    ((string?)"jobSummary", PendingExportAttributeChangeStatus.ExportedNotConfirmed)
                }), $"{which} marks its changes to be sent again");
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

    /// <summary>The user as the target holds it at this moment in the test.</summary>
    private ConnectedSystemImportObject TargetUser(string name, bool unreadableTitle = false)
    {
        var user = _targetUsers[name];
        var importObject = new ConnectedSystemImportObject
        {
            ChangeType = ObjectChangeType.NotSet,
            ObjectType = "User",
            Attributes =
            [
                new() { Name = "objectGUID", GuidValues = [_targetIds[name]] },
                new() { Name = "distinguishedName", StringValues = [TargetUserDn(name)] },
                new() { Name = "cn", StringValues = [name] },
                new() { Name = "department", StringValues = [user.Department] },
                new() { Name = "jobSummary", StringValues = [$"Title: {user.Title}"] }
            ]
        };
        if (unreadableTitle)
            importObject.AddAttributeValueError("title", "\u0000", "It holds a character that cannot be read.");
        else
            importObject.Attributes.Add(new() { Name = "title", StringValues = [user.Title] });
        return importObject;
    }

    /// <summary>A Full Import of the target, answered with what the target holds at this moment in the test.</summary>
    private async Task<Activity> ImportTargetAsync(string? unreadableTitleOf = null)
    {
        var users = _targetUsers.Keys.Select(name => TargetUser(name, unreadableTitle: name == unreadableTitleOf));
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

    #endregion

    #region Set-up

    /// <summary>
    /// A Connector with no settling window that can read one object again: it keeps what JIM hands it before each Delta
    /// Import, and reads those objects as the test says.
    /// </summary>
    private sealed class ReadsAgainConnector : MockCallConnector, IConnectorObjectsToReadAgain
    {
        public List<IReadOnlyDictionary<string, IReadOnlyList<string>>> Handed { get; } = [];

        public Action<IReadOnlyDictionary<string, IReadOnlyList<string>>>? Read { get; set; }

        public void SetObjectsToReadAgain(IReadOnlyDictionary<string, IReadOnlyList<string>> externalIdsByObjectType)
        {
            Handed.Add(externalIdsByObjectType);
            Read?.Invoke(externalIdsByObjectType);
        }
    }

    /// <summary>
    /// A source of users and a group, and a target they are provisioned to, whose Connector declares no settling window.
    /// A user's title and department flow to the target directly, and its jobSummary is an expression of the title; the
    /// group's members flow as references.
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

        await _harness.CreateConnectedSystemAsync("Target", connector: targetConnector ?? new MockCallConnector());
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
