// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Reflection;
using JIM.Application.Interfaces;
using JIM.Application.Resources;
using JIM.Application.Servers;
using JIM.Application.Services;
using JIM.Connectors.Mock;
using JIM.InMemoryData;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Interfaces;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Worker.Models;
using JIM.Worker.Processors;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Processors;

/// <summary>
/// The export settling hold (#3210) for an exported Create a complete read does not list, through
/// <c>SyncImportTaskProcessor.RetryUnconfirmedExportedCreatesAsync</c>. An eventually consistent Connected System can
/// leave an object it has just created out of a list for a while, so where its Connector declares a settling window and
/// the Create was last sent inside it, the import holds the Create: it is not marked for retry, nothing is written for its
/// Pending Export, and an execution item says so as information (no error, no warning on the Activity). Outside the
/// window, for a Connector that declares none, and for a Create with no record of when it was sent, the Create is reported
/// and marked for retry as it always was (<see cref="UnconfirmedExportedCreateRetryTests"/>). Invokes the private steps by
/// reflection, as that fixture does, so the tests drive production code. The clock is the test's.
/// </summary>
[TestFixture]
public class UnconfirmedExportedCreateSettlingTests
{
    private const int ConnectedSystemId = 1;
    private const int ObjectTypeId = 100;
    private const int ExternalIdAttributeId = 10;
    private const int DisplayNameAttributeId = 20;
    private const string ExternalIdValue = "EMP0001";
    private static readonly DateTime ExportedAt = new(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);

    private const string Statement =
        "We exported the creation of this object, and this import read every object and does not list it yet. " +
        "This is expected of an eventually consistent Connected System, which can take a while to list an object it has just created. " +
        "Nothing has been sent again, and the next import will judge it again.";

    [Test]
    public async Task RetryUnconfirmedExportedCreates_CreateInsideTheWindowNotListed_IsHeldAndSaidSoAsInformationAsync()
    {
        var fixture = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(2));

        await ImportNotListingTheObjectAsync(fixture);

        var pendingExport = fixture.Repository.PendingExports[fixture.PendingExportId];
        var change = pendingExport.AttributeValueChanges.Single();
        var item = ExecutionItems(fixture.Processor).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pendingExport.ChangeType, Is.EqualTo(PendingExportChangeType.Create));
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.Exported), "held: not marked for retry");
            Assert.That(change.Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
            Assert.That(change.ExportAttemptCount, Is.EqualTo(1));
            Assert.That(fixture.Repository.ConnectedSystemObjects[fixture.CsoId].Status, Is.EqualTo(ConnectedSystemObjectStatus.PendingProvisioning));

            Assert.That(item.ConnectedSystemObjectId, Is.EqualTo(fixture.CsoId));
            Assert.That(item.ErrorType, Is.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "a hold is not an error");
            Assert.That(item.ErrorMessage, Is.Null);
            Assert.That(item.InformationMessage, Is.EqualTo(Statement));
            Assert.That(item.InformationMessageDetail?.Key, Is.EqualTo(nameof(ActivityMessages.ExportedCreateAwaitingConfirmation)));

            var outcome = item.SyncOutcomes.Single();
            Assert.That(outcome.OutcomeType, Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.ExportAwaitingConfirmation));

            Assert.That(CompletionStatus(fixture), Is.EqualTo(ActivityStatus.Complete), "the Activity completes with no warning");
            Assert.That(await fixture.Repository.GetExecutableExportsAsync(ConnectedSystemId), Is.Empty,
                "the next export run finds nothing to send for the held Create");
        }
    }

    [Test]
    public async Task RetryUnconfirmedExportedCreates_HeldCreateWithOutcomeTrackingOff_StillSaysSoOnTheItemAsync()
    {
        var fixture = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(2),
            trackingLevel: ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None);

        await ImportNotListingTheObjectAsync(fixture);

        var item = ExecutionItems(fixture.Processor).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.InformationMessage, Is.EqualTo(Statement), "the statement does not depend on outcomes being tracked");
            Assert.That(item.SyncOutcomes, Is.Empty, "no outcome is recorded when outcomes are not tracked");
            Assert.That(item.ErrorType, Is.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet));
            Assert.That(fixture.Repository.PendingExports[fixture.PendingExportId].Status, Is.EqualTo(PendingExportStatus.Exported));
            Assert.That(CompletionStatus(fixture), Is.EqualTo(ActivityStatus.Complete));
        }
    }

    [Test]
    public async Task RetryUnconfirmedExportedCreates_CreateOutsideTheWindowNotListed_IsReportedAndMarkedForRetryAsTodayAsync()
    {
        var fixture = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(11));

        await ImportNotListingTheObjectAsync(fixture);

        await AssertReportedAndMarkedForRetryAsync(fixture);
    }

    [Test]
    public async Task RetryUnconfirmedExportedCreates_ConnectorDeclaresNoWindow_IsReportedAndMarkedForRetryAsTodayAsync()
    {
        var fixture = BuildFixture(importStartsAfterExport: TimeSpan.FromSeconds(5), connector: new MockFileConnector());

        await ImportNotListingTheObjectAsync(fixture);

        await AssertReportedAndMarkedForRetryAsync(fixture);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Repository.GetExportedCreatePendingExportRetryCandidateSummariesCallCount, Is.EqualTo(1),
                "a Connector with no window costs the step nothing more: one lean projection per selected Object Type");
            Assert.That(fixture.Repository.GetExportedCreatePendingExportsForPendingProvisioningCsosCallCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task RetryUnconfirmedExportedCreates_NoRecordOfWhenTheCreateWasSent_IsReportedAndMarkedForRetryAsTodayAsync()
    {
        // Nothing shows the Create to be inside the window, so the import judges it as it always did.
        var fixture = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(2), lastExportedAt: null);

        await ImportNotListingTheObjectAsync(fixture);

        await AssertReportedAndMarkedForRetryAsync(fixture);
    }

    [Test]
    public async Task RetryUnconfirmedExportedCreates_HeldCreateStillNotListedByAnImportAfterTheWindow_IsReportedAndMarkedForRetryAsync()
    {
        // The hold never gives a Create up (#2119): it defers the verdict by one window and no longer.
        var held = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(2));
        await ImportNotListingTheObjectAsync(held);
        Assert.That(held.Repository.PendingExports[held.PendingExportId].Status, Is.EqualTo(PendingExportStatus.Exported));

        var later = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(12), continuing: held);
        await ImportNotListingTheObjectAsync(later);

        await AssertReportedAndMarkedForRetryAsync(later);
    }

    [Test]
    public async Task RetryUnconfirmedExportedCreates_HeldCreateListedByALaterImport_IsConfirmedAsTodayAsync()
    {
        var held = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(2));
        await ImportNotListingTheObjectAsync(held);
        var heldItem = ExecutionItems(held.Processor).Single();

        // The next import lists the object, with the value the Create wrote.
        var later = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(4), continuing: held);
        var listed = new ConnectedSystemImportObjectAttribute { Name = "id", Type = AttributeDataType.Text };
        listed.StringValues.Add(ExternalIdValue);
        var externalIdsImported = new ImportedExternalIds();
        externalIdsImported.Add(ObjectTypeId, listed);
        await ImportAsync(later, externalIdsImported);

        Assert.That(ExecutionItems(later.Processor), Is.Empty, "a listed object is left to reconciliation: nothing is held, nothing reported");

        var cso = later.Repository.ConnectedSystemObjects[later.CsoId];
        await ImportReconciliationInvoker.ReconcileAsync(later.Processor, [cso]);

        var confirmedItem = ExecutionItems(later.Processor).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(later.Repository.PendingExports.ContainsKey(later.PendingExportId), Is.False,
                "its only change is confirmed, so the Pending Export is done");
            Assert.That(confirmedItem.SyncOutcomes.Single().OutcomeType, Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.ExportConfirmed));
            Assert.That(confirmedItem.InformationMessage, Is.Null, "the import that confirms it has nothing to state");
            Assert.That(heldItem.InformationMessage, Is.EqualTo(Statement), "the earlier import's item stays the record of that import");
        }
    }

    [Test]
    public async Task RetryUnconfirmedExportedCreates_OneCreateInsideTheWindowAndOneOutside_EachIsJudgedOnItsOwnAsync()
    {
        var fixture = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(11));
        // A second Create, sent nine minutes after the first: two minutes before this import began.
        var (recentCsoId, recentPendingExportId) = SeedExportedCreate(fixture.Repository, "EMP0002", ExportedAt.AddMinutes(9));

        await ImportNotListingTheObjectAsync(fixture);

        var items = ExecutionItems(fixture.Processor);
        var reported = items.Single(i => i.ConnectedSystemObjectId == fixture.CsoId);
        var held = items.Single(i => i.ConnectedSystemObjectId == recentCsoId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items, Has.Count.EqualTo(2));
            Assert.That(fixture.Repository.PendingExports[fixture.PendingExportId].Status, Is.EqualTo(PendingExportStatus.ExportNotConfirmed));
            Assert.That(reported.ErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed));
            Assert.That(reported.InformationMessage, Is.Null);

            Assert.That(fixture.Repository.PendingExports[recentPendingExportId].Status, Is.EqualTo(PendingExportStatus.Exported));
            Assert.That(held.ErrorType, Is.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet));
            Assert.That(held.InformationMessage, Is.EqualTo(Statement));

            Assert.That((await fixture.Repository.GetExecutableExportsAsync(ConnectedSystemId)).Select(pe => pe.Id),
                Is.EqualTo(new[] { fixture.PendingExportId }), "only the Create outside the window is sent again");
        }
    }

    private static async Task AssertReportedAndMarkedForRetryAsync(Fixture fixture)
    {
        var pendingExport = fixture.Repository.PendingExports[fixture.PendingExportId];
        var item = ExecutionItems(fixture.Processor).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pendingExport.ChangeType, Is.EqualTo(PendingExportChangeType.Create));
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.ExportNotConfirmed));
            Assert.That(pendingExport.AttributeValueChanges.Single().Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedNotConfirmed));
            Assert.That(item.ErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed));
            Assert.That(item.ErrorMessageDetail?.Key, Is.EqualTo(nameof(ActivityMessages.ExportedCreateNotConfirmed)));
            Assert.That(item.InformationMessage, Is.Null);
            Assert.That(item.SyncOutcomes.Single().OutcomeType, Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.ExportFailed));
            Assert.That(CompletionStatus(fixture), Is.EqualTo(ActivityStatus.CompleteWithWarning));
            Assert.That((await fixture.Repository.GetExecutableExportsAsync(ConnectedSystemId)).Select(pe => pe.Id),
                Is.EqualTo(new[] { fixture.PendingExportId }), "the next export run sends the Create again");
        }
    }

    /// <summary>A Full Import that read one object, and not the one whose Create was exported.</summary>
    private static Task ImportNotListingTheObjectAsync(Fixture fixture) => ImportAsync(fixture, new ImportedExternalIds());

    /// <summary>
    /// The import as far as these tests need it: what it records before the Connector reads anything, then the step that
    /// looks for exported Creates the complete read did not list.
    /// </summary>
    private static async Task ImportAsync(Fixture fixture, ImportedExternalIds externalIdsImported)
    {
        await (Task)Method("RecordHoldsStandingAtImportStartAsync").Invoke(fixture.Processor, [])!;
        await (Task)Method("RetryUnconfirmedExportedCreatesAsync").Invoke(fixture.Processor, [externalIdsImported, new HashSet<Guid>(), null, 1])!;
    }

    private static MethodInfo Method(string name) =>
        typeof(SyncImportTaskProcessor).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException(
            $"SyncImportTaskProcessor.{name} was not found. Update this fixture to invoke the current production method.");

    /// <summary>How the Worker would complete the run's Activity, from the items the run raised.</summary>
    private static ActivityStatus CompletionStatus(Fixture fixture)
    {
        var items = ExecutionItems(fixture.Processor);
        var counts = new ActivityRpeiErrorCounts(
            TotalWithErrors: items.Count(i => i.ErrorType is not null and not ActivityRunProfileExecutionItemErrorType.NotSet),
            TotalRpeis: items.Count,
            TotalUnhandledErrors: items.Count(i => i.ErrorType == ActivityRunProfileExecutionItemErrorType.UnhandledError),
            TotalObjectTypeChangeRefusals: 0);
        return ActivityOutcomeEvaluator.Evaluate(counts, hasWarningMessage: !string.IsNullOrEmpty(fixture.Activity.WarningMessage),
            ConnectedSystemRunType.FullImport, objectsProcessed: 5);
    }

    private static object Field(SyncImportTaskProcessor processor, string fieldName) =>
        typeof(SyncImportTaskProcessor).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(processor)
        ?? throw new InvalidOperationException($"SyncImportTaskProcessor.{fieldName} was not found. Update this fixture if it has been renamed.");

    /// <summary>Every execution item the run raised: those it has recorded and those it still holds.</summary>
    private static List<ActivityRunProfileExecutionItem> ExecutionItems(SyncImportTaskProcessor processor)
    {
        var recorded = ((Activity)Field(processor, "_activity")).RunProfileExecutionItems;
        var held = (List<ActivityRunProfileExecutionItem>)Field(processor, "_activityRunProfileExecutionItems");
        return [.. recorded, .. held];
    }

    private sealed record Fixture(SyncImportTaskProcessor Processor, SyncRepository Repository, Guid CsoId, Guid PendingExportId, Activity Activity);

    /// <summary>A Connector for an eventually consistent Connected System: it declares a ten minute settling window.</summary>
    private sealed class EventuallyConsistentConnector : MockFileConnector, IConnectorExportSettling
    {
        public TimeSpan? ExportSettlingWindow => TimeSpan.FromMinutes(10);
    }

    private sealed class ManualTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private static readonly ConnectedSystemObjectTypeAttribute DisplayName = new()
    {
        Id = DisplayNameAttributeId, Name = "displayName", Type = AttributeDataType.Text,
        AttributePlurality = AttributePlurality.SingleValued, Selected = true
    };

    /// <summary>
    /// A Pending Provisioning object and its exported Create, sent at <paramref name="lastExportedAt"/> (null for no record
    /// of when).
    /// </summary>
    private static (Guid CsoId, Guid PendingExportId) SeedExportedCreate(SyncRepository repository, string externalId, DateTime? lastExportedAt)
    {
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = ConnectedSystemId,
            TypeId = ObjectTypeId,
            ExternalIdAttributeId = ExternalIdAttributeId,
            Status = ConnectedSystemObjectStatus.PendingProvisioning,
            Created = DateTime.UtcNow,
            AttributeValues =
            [
                new ConnectedSystemObjectAttributeValue { Id = Guid.NewGuid(), AttributeId = ExternalIdAttributeId, StringValue = externalId },
                new ConnectedSystemObjectAttributeValue
                {
                    Id = Guid.NewGuid(), AttributeId = DisplayNameAttributeId, Attribute = DisplayName, StringValue = "Ada Lovelace"
                }
            ]
        };
        repository.SeedConnectedSystemObject(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = ConnectedSystemId,
            ConnectedSystemObjectId = cso.Id,
            ConnectedSystemObject = cso,
            ChangeType = PendingExportChangeType.Create,
            Status = PendingExportStatus.Exported,
            AttributeValueChanges =
            [
                new PendingExportAttributeValueChange
                {
                    Id = Guid.NewGuid(),
                    AttributeId = DisplayNameAttributeId,
                    Attribute = DisplayName,
                    ChangeType = PendingExportAttributeChangeType.Add,
                    Status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation,
                    ExportAttemptCount = 1,
                    LastExportedAt = lastExportedAt,
                    StringValue = "Ada Lovelace"
                }
            ]
        };
        repository.SeedPendingExport(pendingExport);
        return (cso.Id, pendingExport.Id);
    }

    /// <summary>
    /// A Full Import beginning <paramref name="importStartsAfterExport"/> after an object's Create was exported. With
    /// <paramref name="continuing"/>, a later import of the same Connected System, as an earlier fixture left it.
    /// </summary>
    private static Fixture BuildFixture(TimeSpan importStartsAfterExport, IConnector? connector = null,
        ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel trackingLevel = ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed,
        Fixture? continuing = null)
        => BuildFixture(importStartsAfterExport, ExportedAt, connector, trackingLevel, continuing);

    private static Fixture BuildFixture(TimeSpan importStartsAfterExport, DateTime? lastExportedAt, IConnector? connector = null,
        ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel trackingLevel = ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed,
        Fixture? continuing = null)
    {
        var repository = continuing?.Repository ?? new SyncRepository();
        var (csoId, pendingExportId) = continuing == null
            ? SeedExportedCreate(repository, ExternalIdValue, lastExportedAt)
            : (continuing.CsoId, continuing.PendingExportId);

        var connectedSystem = new ConnectedSystem
        {
            Id = ConnectedSystemId,
            Name = "Entra ID",
            ObjectTypes =
            [
                new ConnectedSystemObjectType
                {
                    Id = ObjectTypeId,
                    Name = "user",
                    ConnectedSystemId = ConnectedSystemId,
                    Selected = true,
                    Attributes =
                    [
                        new ConnectedSystemObjectTypeAttribute
                        {
                            Id = ExternalIdAttributeId, Name = "id", Type = AttributeDataType.Text, IsExternalId = true, Selected = true
                        },
                        DisplayName
                    ]
                }
            ]
        };
        var runProfile = new ConnectedSystemRunProfile
        {
            Name = "Full Import", RunType = ConnectedSystemRunType.FullImport, ConnectedSystemId = ConnectedSystemId
        };

        var syncServer = new Mock<ISyncServer>();
        syncServer.Setup(s => s.GetSyncPageSizeAsync()).ReturnsAsync(500);

        var activity = new Activity { Id = Guid.NewGuid() };
        var processor = new SyncImportTaskProcessor(
            null!,
            repository,
            syncServer.Object,
            new SyncEngine(),
            connector ?? new EventuallyConsistentConnector(),
            connectedSystem,
            runProfile,
            TestUtilities.CreateTestWorkerTask(activity, initiatedBy: null),
            new CancellationTokenSource(),
            timeProvider: new ManualTimeProvider(ExportedAt + importStartsAfterExport));

        typeof(SyncImportTaskProcessor).GetField("_syncOutcomeTrackingLevel", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(processor, trackingLevel);

        return new Fixture(processor, repository, csoId, pendingExportId, activity);
    }
}
