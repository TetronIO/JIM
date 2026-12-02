// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Connectors.Mock;
using JIM.Models.Activities;
using JIM.Models.Enums;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using JIM.Models.Transactional;
using JIM.Worker.Processors;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// An export run can carry the Connector's warnings (#1468). Before, an export had no Connector warning channel at all:
/// a SCIM export that gave up on Bulk part-way through, or was throttled to a crawl, looked like any other run.
/// </summary>
[TestFixture]
public class ExportConnectorWarningTests : WorkflowTestBase
{
    [Test]
    public async Task Export_ConnectorWarnsDuringTheRun_RecordsEachWarningOnTheActivityAsync()
    {
        var (connectedSystem, runProfile, activity) = await ArrangeAsync(exports: 2);
        var connector = new MockCallConnector()
            .WithExportWarning("Bulk exports were turned off for the rest of the run.", "BulkUnavailable")
            .WithExportWarning("The service provider rate-limited JIM.", "Throttled");

        await RunExportAsync(connector, connectedSystem, runProfile, activity);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(activity.WarningMessage, Does.StartWith(
                "Bulk exports were turned off for the rest of the run.\nThe service provider rate-limited JIM."));
            Assert.That(activity.RunProfileExecutionItems.Where(r => r.ErrorType is not null and not ActivityRunProfileExecutionItemErrorType.NotSet),
                Is.Empty, "A run-level warning creates no execution item, so the error counts are unaffected.");
        }
    }

    [Test]
    public async Task Export_ConnectorReportsHeavyThrottling_RecordsOneWarningWithTheTotalsAsync()
    {
        var (connectedSystem, runProfile, activity) = await ArrangeAsync(exports: 1);
        var connector = new MockCallConnector().WithExportThrottling(31, TimeSpan.FromSeconds(126));

        await RunExportAsync(connector, connectedSystem, runProfile, activity);

        Assert.That(activity.WarningMessage, Does.Contain("on 31 occasions").And.Contain("126 seconds"));
    }

    [Test]
    public async Task Export_NoConnectorWarnings_LeavesTheActivityWithoutOneAsync()
    {
        var (connectedSystem, runProfile, activity) = await ArrangeAsync(exports: 1);

        await RunExportAsync(new MockCallConnector(), connectedSystem, runProfile, activity);

        Assert.That(activity.WarningMessage, Is.Null);
    }

    [Test]
    public async Task ExecuteExportsAsync_NoProgressCallback_StillKeepsTheConnectorsWarningsAsync()
    {
        // A caller that wants no narration still gets the warnings: narration is cosmetic, a warning is not.
        var (connectedSystem, _, _) = await ArrangeAsync(exports: 1);
        var connector = new MockCallConnector().WithExportWarning("The service provider rate-limited JIM.", "Throttled");

        var result = await Jim.ExportExecution.ExecuteExportsAsync(connectedSystem, connector, SyncRunMode.PreviewAndSync);

        Assert.That(result.ConnectorWarnings.Warnings.Select(w => w.English), Is.EqualTo(new[] { "The service provider rate-limited JIM." }));
    }

    #region Helpers

    private async Task<(ConnectedSystem ConnectedSystem, ConnectedSystemRunProfile RunProfile, Activity Activity)> ArrangeAsync(int exports)
    {
        var connectedSystem = await CreateConnectedSystemAsync("Partner Portal");
        var csoType = await CreateCsoTypeAsync(connectedSystem.Id, "User");
        var displayNameAttr = csoType.Attributes.Single(a => a.Name == "DisplayName");
        for (var i = 0; i < exports; i++)
        {
            var cso = await CreateCsoAsync(connectedSystem.Id, csoType, $"Person {i}");
            CreatePendingExport(connectedSystem, cso, displayNameAttr);
        }

        var runProfile = await CreateRunProfileAsync(connectedSystem.Id, "Export", ConnectedSystemRunType.Export);
        var activity = await CreateActivityAsync(connectedSystem.Id, runProfile, ConnectedSystemRunType.Export);
        return (connectedSystem, runProfile, activity);
    }

    private async Task RunExportAsync(MockCallConnector connector, ConnectedSystem connectedSystem, ConnectedSystemRunProfile runProfile, Activity activity)
    {
        var workerTask = new SynchronisationWorkerTask(connectedSystem.Id, runProfile.Id)
        {
            Id = Guid.NewGuid(),
            Status = WorkerTaskStatus.Processing,
            Activity = activity
        };

        var processor = new SyncExportTaskProcessor(
            new SyncServer(Jim), SyncRepo, connector, connectedSystem, runProfile, workerTask, new CancellationTokenSource());

        await processor.PerformExportAsync();
    }

    private void CreatePendingExport(ConnectedSystem connectedSystem, ConnectedSystemObject cso, ConnectedSystemObjectTypeAttribute displayNameAttr)
    {
        SyncRepo.SeedPendingExport(new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = connectedSystem.Id,
            ConnectedSystem = connectedSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges =
            [
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "New Name",
                    Status = PendingExportAttributeChangeStatus.Pending
                }
            ]
        });
    }

    #endregion
}
