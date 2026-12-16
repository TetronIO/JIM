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
using JIM.Worker.Processors;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Processors;

/// <summary>
/// The confirming import's side of the export settling hold (#3210), through <c>SyncImportTaskProcessor</c>: an import of a
/// Connected System whose Connector declares a settling window holds an exported change it does not show while the
/// change is inside that window, says so on the object's execution item as information (no error, no warning on the
/// Activity), and leaves nothing for the next export run to send; outside the window, and for a Connector that declares
/// none, the change is reported and queued to be sent again as it always was. Invokes the private steps by reflection, as
/// <see cref="ReconcileAwaitingExchangeTests"/> does, so the fixture drives production code. The clock is the test's.
/// </summary>
[TestFixture]
public class ReconcileExportSettlingTests
{
    private const int ConnectedSystemId = 1;
    private const int ObjectTypeId = 100;
    private const int DepartmentAttributeId = 40;
    private static readonly DateTime ExportedAt = new(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);

    private const string Statement =
        "We exported a change, and this import does not show it yet. Details: 1 attribute(s): department. " +
        "This is expected of an eventually consistent Connected System, which can answer with earlier values for a while after a change. " +
        "Nothing has been sent again, and the next import will judge the change again.";

    [Test]
    public async Task ReconcilePendingExports_ChangeInsideTheWindowTheImportDoesNotShow_IsHeldAndSaidSoAsInformationAsync()
    {
        var fixture = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(2), importedDepartment: "Sales");

        await ImportAsync(fixture);

        var pendingExport = fixture.Repository.PendingExports[fixture.PendingExportId];
        var change = pendingExport.AttributeValueChanges.Single();
        var item = ExecutionItems(fixture.Processor).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(change.Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
            Assert.That(change.ExportAttemptCount, Is.EqualTo(1));
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.Exported));

            Assert.That(item.ErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "a hold is not an error");
            Assert.That(item.ErrorMessage, Is.Null);
            Assert.That(item.InformationMessage, Is.EqualTo(Statement));
            Assert.That(item.InformationMessageDetail?.Key, Is.EqualTo(nameof(ActivityMessages.ExportAwaitingConfirmation)));
            Assert.That(item.ConnectedSystemObjectId, Is.EqualTo(fixture.Cso.Id));

            var outcome = item.SyncOutcomes.Single();
            Assert.That(outcome.OutcomeType, Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.ExportAwaitingConfirmation));
            Assert.That(outcome.DetailCount, Is.EqualTo(1));
            Assert.That(item.OutcomeSummary, Is.EqualTo("ExportAwaitingConfirmation:1"));

            Assert.That(await ActivityStatusAsync(fixture), Is.EqualTo(ActivityStatus.Complete), "the Activity completes with no warning");
            Assert.That(await fixture.Repository.GetExecutableExportsAsync(ConnectedSystemId), Is.Empty,
                "the next export run finds nothing to send for the held change");
        }
    }

    [Test]
    public async Task ReconcilePendingExports_HeldChangeWithOutcomeTrackingOff_StillSaysSoOnTheItemAsync()
    {
        var fixture = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(2), importedDepartment: "Sales",
            trackingLevel: ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None);

        await ImportAsync(fixture);

        var item = ExecutionItems(fixture.Processor).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.InformationMessage, Is.EqualTo(Statement), "the statement does not depend on outcomes being tracked");
            Assert.That(item.SyncOutcomes, Is.Empty, "no outcome is recorded when outcomes are not tracked");
            Assert.That(item.OutcomeSummary, Is.Null);
            Assert.That(item.ErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet));
            Assert.That(await ActivityStatusAsync(fixture), Is.EqualTo(ActivityStatus.Complete));
        }
    }

    [Test]
    public async Task ReconcilePendingExports_HeldChangeOnAnObjectTheImportChanged_IsSaidOnTheImportsOwnItemAsync()
    {
        var fixture = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(2), importedDepartment: "Sales");
        var importItem = new ActivityRunProfileExecutionItem
        {
            Id = Guid.NewGuid(), ConnectedSystemObjectId = fixture.Cso.Id, ObjectChangeType = ObjectChangeType.Updated
        };
        // The outcome the import itself records on the item of an object it updated.
        SyncOutcomeBuilder.AddRootOutcome(importItem, ActivityRunProfileExecutionItemSyncOutcomeType.CsoUpdated);

        await ImportAsync(fixture, new Dictionary<Guid, ActivityRunProfileExecutionItem> { [fixture.Cso.Id] = importItem });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ExecutionItems(fixture.Processor), Is.Empty, "one item per object: reconciliation raises none beside the import's");
            Assert.That(importItem.InformationMessage, Is.EqualTo(Statement));
            Assert.That(importItem.ErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet));
            Assert.That(importItem.SyncOutcomes.Select(o => o.OutcomeType), Is.EqualTo(new[]
            {
                ActivityRunProfileExecutionItemSyncOutcomeType.CsoUpdated,
                ActivityRunProfileExecutionItemSyncOutcomeType.ExportAwaitingConfirmation
            }));
            Assert.That(importItem.OutcomeSummary, Is.EqualTo("CsoUpdated:1,ExportAwaitingConfirmation:1"));
        }
    }

    [Test]
    public async Task ReconcilePendingExports_ChangeOutsideTheWindowTheImportDoesNotShow_IsReportedAndQueuedAsTodayAsync()
    {
        var fixture = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(11), importedDepartment: "Sales");

        await ImportAsync(fixture);

        var pendingExport = fixture.Repository.PendingExports[fixture.PendingExportId];
        var item = ExecutionItems(fixture.Processor).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pendingExport.AttributeValueChanges.Single().Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedNotConfirmed));
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.ExportNotConfirmed));
            Assert.That(item.ErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed));
            Assert.That(item.InformationMessage, Is.Null);
            Assert.That(item.SyncOutcomes.Single().OutcomeType, Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.ExportFailed));
            Assert.That(await ActivityStatusAsync(fixture), Is.EqualTo(ActivityStatus.CompleteWithWarning));
            Assert.That((await fixture.Repository.GetExecutableExportsAsync(ConnectedSystemId)).Select(pe => pe.Id),
                Is.EqualTo(new[] { fixture.PendingExportId }), "the next export run sends it again");
        }
    }

    [Test]
    public async Task ReconcilePendingExports_ConnectorDeclaresNoWindow_IsReportedAndQueuedAsTodayAsync()
    {
        var fixture = BuildFixture(importStartsAfterExport: TimeSpan.FromSeconds(5), importedDepartment: "Sales", connector: new MockFileConnector());

        await ImportAsync(fixture);

        var pendingExport = fixture.Repository.PendingExports[fixture.PendingExportId];
        var item = ExecutionItems(fixture.Processor).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pendingExport.AttributeValueChanges.Single().Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedNotConfirmed));
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.ExportNotConfirmed));
            Assert.That(item.ErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed));
            Assert.That(item.InformationMessage, Is.Null);
        }
    }

    [Test]
    public async Task ReconcilePendingExports_ChangeInsideTheWindowTheImportShows_IsConfirmedAsTodayAsync()
    {
        var fixture = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(2), importedDepartment: "Engineering");

        await ImportAsync(fixture);

        var item = ExecutionItems(fixture.Processor).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Repository.PendingExports.ContainsKey(fixture.PendingExportId), Is.False,
                "its only change is confirmed, so the Pending Export is done");
            Assert.That(item.InformationMessage, Is.Null);
            Assert.That(item.SyncOutcomes.Single().OutcomeType, Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.ExportConfirmed));
        }
    }

    [Test]
    public async Task ReconcilePendingExports_HeldChangeStillNotShownByAnImportAfterTheWindow_IsReportedAndQueuedAsync()
    {
        // The hold never gives a change up (#2119): it defers the verdict by one window and no longer.
        var held = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(2), importedDepartment: "Sales");
        await ImportAsync(held);
        Assert.That(ExecutionItems(held.Processor).Single().ErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet));

        var later = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(12), importedDepartment: "Sales", continuing: held);
        await ImportAsync(later);

        var pendingExport = later.Repository.PendingExports[later.PendingExportId];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pendingExport.AttributeValueChanges.Single().Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedNotConfirmed));
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.ExportNotConfirmed));
            Assert.That(ExecutionItems(later.Processor).Single().ErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed));
            Assert.That((await later.Repository.GetExecutableExportsAsync(ConnectedSystemId)).Select(pe => pe.Id),
                Is.EqualTo(new[] { later.PendingExportId }));
        }
    }

    [Test]
    public async Task ReconcilePendingExports_HeldChangeShownByALaterImport_IsConfirmedAndTheEarlierStatementStandsAsync()
    {
        var held = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(2), importedDepartment: "Sales");
        await ImportAsync(held);
        var heldItem = ExecutionItems(held.Processor).Single();
        Assert.That(heldItem.InformationMessage, Is.EqualTo(Statement));

        // The Connected System has caught up: the later import reads the exported value.
        held.Cso.AttributeValues.Single().StringValue = "Engineering";
        var later = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(4), importedDepartment: "Engineering", continuing: held);
        await ImportAsync(later);

        var confirmedItem = ExecutionItems(later.Processor).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(later.Repository.PendingExports.ContainsKey(later.PendingExportId), Is.False, "confirmed, so the Pending Export is done");
            Assert.That(confirmedItem, Is.Not.SameAs(heldItem), "each import records its own item");
            Assert.That(confirmedItem.SyncOutcomes.Single().OutcomeType, Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.ExportConfirmed));
            Assert.That(confirmedItem.InformationMessage, Is.Null, "a confirmation says nothing of a hold");

            Assert.That(heldItem.InformationMessage, Is.EqualTo(Statement), "the earlier import's statement is its record and stays as it was");
            Assert.That(heldItem.SyncOutcomes.Single().OutcomeType, Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.ExportAwaitingConfirmation));
        }
    }

    [Test]
    public async Task ReconcilePendingExports_ConfirmedChangeBesideAHeldOne_AreSaidOnOneItemAsync()
    {
        var fixture = BuildFixture(importStartsAfterExport: TimeSpan.FromMinutes(2), importedDepartment: "Sales", alsoConfirmedJobTitle: true);

        await ImportAsync(fixture);

        var pendingExport = fixture.Repository.PendingExports[fixture.PendingExportId];
        var item = ExecutionItems(fixture.Processor).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pendingExport.AttributeValueChanges.Select(c => c.Attribute!.Name), Is.EqualTo(new[] { "department" }),
                "the confirmed change is taken off the Pending Export and the held one stays");
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.Exported));
            Assert.That(item.SyncOutcomes.Select(o => o.OutcomeType), Is.EquivalentTo(new[]
            {
                ActivityRunProfileExecutionItemSyncOutcomeType.ExportConfirmed,
                ActivityRunProfileExecutionItemSyncOutcomeType.ExportAwaitingConfirmation
            }));
            Assert.That(item.InformationMessage, Is.EqualTo(Statement));
            Assert.That(item.ErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet));
            Assert.That(await fixture.Repository.GetExecutableExportsAsync(ConnectedSystemId), Is.Empty);
        }
    }

    /// <summary>
    /// The import as far as these tests need it: what it records before the Connector reads anything, then reconciliation
    /// of the one object it returned.
    /// </summary>
    private static async Task ImportAsync(Fixture fixture, Dictionary<Guid, ActivityRunProfileExecutionItem>? importItemsByCsoId = null)
    {
        const string methodName = "RecordHoldsStandingAtImportStartAsync";
        var method = typeof(SyncImportTaskProcessor).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException(
                $"SyncImportTaskProcessor.{methodName} was not found. Update this fixture to invoke the current production method.");
        await (Task)method.Invoke(fixture.Processor, [])!;

        await ImportReconciliationInvoker.ReconcileAsync(fixture.Processor, [fixture.Cso], [[fixture.Cso]], importItemsByCsoId);
    }

    /// <summary>How the Worker would complete the run's Activity, from the items the run recorded.</summary>
    private static async Task<ActivityStatus> ActivityStatusAsync(Fixture fixture)
    {
        var counts = await fixture.Repository.GetActivityRpeiErrorCountsAsync(fixture.Activity.Id);
        return ActivityOutcomeEvaluator.Evaluate(counts, hasWarningMessage: !string.IsNullOrEmpty(fixture.Activity.WarningMessage),
            ConnectedSystemRunType.DeltaImport, objectsProcessed: 5);
    }

    private static object Field(SyncImportTaskProcessor processor, string fieldName) =>
        typeof(SyncImportTaskProcessor).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(processor)
        ?? throw new InvalidOperationException($"SyncImportTaskProcessor.{fieldName} was not found. Update this fixture if it has been renamed.");

    /// <summary>
    /// Every execution item the run raised: those it has recorded (written with their batch since #2908) and those it
    /// still holds.
    /// </summary>
    private static List<ActivityRunProfileExecutionItem> ExecutionItems(SyncImportTaskProcessor processor)
    {
        var recorded = ((Activity)Field(processor, "_activity")).RunProfileExecutionItems;
        var held = (List<ActivityRunProfileExecutionItem>)Field(processor, "_activityRunProfileExecutionItems");
        return [.. recorded, .. held];
    }

    private sealed record Fixture(SyncImportTaskProcessor Processor, SyncRepository Repository, ConnectedSystemObject Cso, Guid PendingExportId,
        Activity Activity);

    /// <summary>A Connector for an eventually consistent Connected System: it declares a ten minute settling window.</summary>
    private sealed class EventuallyConsistentConnector : MockFileConnector, IConnectorExportSettling
    {
        public TimeSpan? ExportSettlingWindow => TimeSpan.FromMinutes(10);
    }

    private sealed class ManualTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    /// <summary>
    /// A joined user whose import, beginning <paramref name="importStartsAfterExport"/> after the export, read the given
    /// department, and its Pending Export asserting "Engineering", exported once. With <paramref name="continuing"/>, a
    /// later import of the same object and Pending Export, as an earlier fixture left them.
    /// </summary>
    private static Fixture BuildFixture(TimeSpan importStartsAfterExport, string importedDepartment, IConnector? connector = null,
        ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel trackingLevel = ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed,
        bool alsoConfirmedJobTitle = false, Fixture? continuing = null)
    {
        var repository = continuing?.Repository ?? new SyncRepository();
        var department = new ConnectedSystemObjectTypeAttribute
        {
            Id = DepartmentAttributeId, Name = "department", Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued, Selected = true
        };
        var jobTitle = new ConnectedSystemObjectTypeAttribute
        {
            Id = DepartmentAttributeId + 1, Name = "jobTitle", Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued, Selected = true
        };

        var cso = continuing?.Cso;
        var pendingExportId = continuing?.PendingExportId ?? Guid.NewGuid();
        if (cso == null)
        {
            cso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = ConnectedSystemId,
                TypeId = ObjectTypeId,
                MetaverseObjectId = Guid.NewGuid(),
                Status = ConnectedSystemObjectStatus.Normal,
                Created = DateTime.UtcNow,
                AttributeValues =
                [
                    new ConnectedSystemObjectAttributeValue
                    {
                        Id = Guid.NewGuid(), AttributeId = department.Id, Attribute = department, StringValue = importedDepartment
                    }
                ]
            };
            if (alsoConfirmedJobTitle)
                cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
                {
                    Id = Guid.NewGuid(), AttributeId = jobTitle.Id, Attribute = jobTitle, StringValue = "Engineer"
                });
            repository.SeedConnectedSystemObject(cso);

            var pendingExport = new PendingExport
            {
                Id = pendingExportId,
                ConnectedSystemId = ConnectedSystemId,
                ConnectedSystemObjectId = cso.Id,
                ConnectedSystemObject = cso,
                ChangeType = PendingExportChangeType.Update,
                Status = PendingExportStatus.Exported,
                AttributeValueChanges = [Exported(department, "Engineering")]
            };
            if (alsoConfirmedJobTitle)
                pendingExport.AttributeValueChanges.Add(Exported(jobTitle, "Engineer"));
            repository.SeedPendingExport(pendingExport);
        }

        var connectedSystem = new ConnectedSystem
        {
            Id = ConnectedSystemId,
            Name = "Entra ID",
            ObjectTypes =
            [
                new ConnectedSystemObjectType
                {
                    Id = ObjectTypeId, Name = "user", ConnectedSystemId = ConnectedSystemId, Selected = true, Attributes = [department, jobTitle]
                }
            ]
        };
        var runProfile = new ConnectedSystemRunProfile
        {
            Name = "Delta Import", RunType = ConnectedSystemRunType.DeltaImport, ConnectedSystemId = ConnectedSystemId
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

        return new Fixture(processor, repository, cso, pendingExportId, activity);
    }

    private static PendingExportAttributeValueChange Exported(ConnectedSystemObjectTypeAttribute attribute, string value) => new()
    {
        Id = Guid.NewGuid(),
        AttributeId = attribute.Id,
        Attribute = attribute,
        ChangeType = PendingExportAttributeChangeType.Update,
        Status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation,
        ExportAttemptCount = 1,
        LastExportedAt = ExportedAt,
        StringValue = value
    };
}
