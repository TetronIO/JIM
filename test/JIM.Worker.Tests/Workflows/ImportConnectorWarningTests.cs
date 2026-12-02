// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Interfaces;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using JIM.Worker.Processors;
using NUnit.Framework;
using Serilog;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// Warnings a Connector raises during an import reach the Activity (#1468): every distinct one, whether returned on a
/// page's result or raised through <see cref="IConnectorProgress.ReportWarningAsync(string, string?)"/> from anywhere in
/// the call, rather than only the first page's; and none becomes a Run Profile Execution Item.
/// </summary>
[TestFixture]
public class ImportConnectorWarningTests : WorkflowTestBase
{
    [Test]
    public async Task Import_DifferentWarningOnEachPage_RecordsBothAsync()
    {
        var context = await ArrangeAsync();

        await RunImportAsync(context, new WarningConnector(context.CsoType,
            new Page("EXT-1", ResultWarning: "Delta Import fell back to a full read.",
                ResultWarningType: ActivityRunProfileExecutionItemErrorType.DeltaImportFallbackToFullImport),
            new Page("EXT-2", ResultWarning: "Some multi-valued values were dropped.",
                ResultWarningType: ActivityRunProfileExecutionItemErrorType.MultiValuedToSingleValued)));

        Assert.That(context.Activity.WarningMessage, Is.EqualTo("Delta Import fell back to a full read.\nSome multi-valued values were dropped."),
            "Only the first page's warning used to be kept; a run that hit two conditions must report both.");
    }

    [Test]
    public async Task Import_SameWarningOnEveryPage_RecordsItOnceAsync()
    {
        var context = await ArrangeAsync();

        await RunImportAsync(context, new WarningConnector(context.CsoType,
            new Page("EXT-1", ResultWarning: "Delta Import fell back to a full read.",
                ResultWarningType: ActivityRunProfileExecutionItemErrorType.DeltaImportFallbackToFullImport),
            new Page("EXT-2", ResultWarning: "Delta Import fell back to a full read.",
                ResultWarningType: ActivityRunProfileExecutionItemErrorType.DeltaImportFallbackToFullImport)));

        Assert.That(context.Activity.WarningMessage, Is.EqualTo("Delta Import fell back to a full read."));
    }

    [Test]
    public async Task Import_WarningRaisedThroughProgress_ReachesTheActivityBesideTheResultsWarningAsync()
    {
        var context = await ArrangeAsync();

        await RunImportAsync(context, new WarningConnector(context.CsoType,
            new Page("EXT-1", ResultWarning: "Delta Import fell back to a full read.",
                ProgressWarning: "The service provider rate-limited JIM 3 times."),
            new Page("EXT-2", ProgressWarning: "The service provider rate-limited JIM 14 times.")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Activity.WarningMessage,
                Is.EqualTo("The service provider rate-limited JIM 14 times.\nDelta Import fell back to a full read."),
                "A running total reported under one key shows as it stood at the end of the run, in the place it was first reported.");
            Assert.That(context.Activity.RunProfileExecutionItems.Where(r => r.ErrorType is not null and not ActivityRunProfileExecutionItemErrorType.NotSet),
                Is.Empty, "A run-level warning is about the run, not an object, so it creates no execution item.");
        }
    }

    [Test]
    public async Task Import_ConnectorReportsHeavyThrottlingAcrossPages_RecordsOneWarningWithTheTotalsAsync()
    {
        var context = await ArrangeAsync();

        await RunImportAsync(context, new WarningConnector(context.CsoType,
            new Page("EXT-1", ThrottledTimes: 3, ThrottledSeconds: 20),
            new Page("EXT-2", ThrottledTimes: 11, ThrottledSeconds: 22)));

        Assert.That(context.Activity.WarningMessage, Does.Contain("on 14 occasions").And.Contain("42 seconds"),
            "each page reports the throttling since the last, and JIM adds them up for the run");
    }

    [Test]
    public async Task Import_ConnectorReportsLightThrottling_RecordsNoWarningAsync()
    {
        var context = await ArrangeAsync();

        await RunImportAsync(context, new WarningConnector(context.CsoType, new Page("EXT-1", ThrottledTimes: 2, ThrottledSeconds: 3)));

        Assert.That(context.Activity.WarningMessage, Is.Null, "three seconds of waiting is not worth an administrator's attention");
    }

    [Test]
    public async Task Import_NoWarnings_LeavesTheActivityWithoutOneAsync()
    {
        var context = await ArrangeAsync();

        await RunImportAsync(context, new WarningConnector(context.CsoType, new Page("EXT-1")));

        Assert.That(context.Activity.WarningMessage, Is.Null);
    }

    #region Helpers

    private sealed record ImportContext(
        ConnectedSystem ConnectedSystem,
        ConnectedSystemObjectType CsoType,
        ConnectedSystemRunProfile RunProfile,
        Activity Activity);

    private sealed record Page(
        string ExternalId,
        string? ResultWarning = null,
        ActivityRunProfileExecutionItemErrorType? ResultWarningType = null,
        string? ProgressWarning = null,
        int ThrottledTimes = 0,
        int ThrottledSeconds = 0);

    private async Task<ImportContext> ArrangeAsync()
    {
        var connectedSystem = await CreateConnectedSystemAsync("Partner Portal");
        var csoType = await CreateCsoTypeAsync(connectedSystem.Id, "User");
        var mvType = await CreateMvObjectTypeAsync("Person");
        await CreateImportSyncRuleAsync(connectedSystem.Id, csoType, mvType, "Partner Portal Import");

        var runProfile = await CreateRunProfileAsync(connectedSystem.Id, "Full Import", ConnectedSystemRunType.FullImport);
        var activity = await CreateActivityAsync(connectedSystem.Id, runProfile, ConnectedSystemRunType.FullImport);

        return new ImportContext(connectedSystem, csoType, runProfile, activity);
    }

    private async Task RunImportAsync(ImportContext context, IConnector connector)
    {
        var workerTask = new SynchronisationWorkerTask(context.ConnectedSystem.Id, context.RunProfile.Id)
        {
            Id = Guid.NewGuid(),
            Status = WorkerTaskStatus.Processing,
            Activity = context.Activity
        };

        var processor = new SyncImportTaskProcessor(
            Jim, SyncRepo, new SyncServer(Jim), new SyncEngine(),
            connector, context.ConnectedSystem, context.RunProfile, workerTask,
            new CancellationTokenSource());

        await processor.PerformImportAsync();
    }

    private static ConnectedSystemImportObject BuildImportObject(ConnectedSystemObjectType csoType, string externalId)
    {
        var externalIdAttribute = csoType.Attributes.First(a => a.IsExternalId);
        return new ConnectedSystemImportObject
        {
            ObjectType = csoType.Name,
            ChangeType = ObjectChangeType.Created,
            Attributes =
            [
                new ConnectedSystemImportObjectAttribute
                {
                    Name = externalIdAttribute.Name,
                    Type = externalIdAttribute.Type,
                    GuidValues = externalIdAttribute.Type == AttributeDataType.Guid ? [Guid.NewGuid()] : [],
                    StringValues = externalIdAttribute.Type == AttributeDataType.Text ? [externalId] : []
                }
            ]
        };
    }

    /// <summary>
    /// Hands over one page per call, warning as each page says: on the result, through progress under one key, or both.
    /// </summary>
    private sealed class WarningConnector(ConnectedSystemObjectType csoType, params Page[] pages) : IConnector, IConnectorImportUsingCalls
    {
        private int _next;

        public string Identifier => "test.connector";
        public string Name => "MockConnector";
        public string? Description => null;
        public string? Url => null;

        public void OpenImportConnection(List<ConnectedSystemSettingValue> settingValues, string? persistedConnectorData, ILogger logger) { }

        public string? CloseImportConnection() => null;

        public async Task<ConnectedSystemImportResult> ImportAsync(
            ConnectedSystem connectedSystem,
            ConnectedSystemRunProfile runProfile,
            List<ConnectedSystemPaginationToken> paginationTokens,
            string? persistedConnectorData,
            ILogger logger,
            CancellationToken cancellationToken,
            IConnectorProgress progress)
        {
            var page = pages[_next++];
            if (page.ProgressWarning != null)
                await progress.ReportWarningAsync(page.ProgressWarning, "Throttled");

            if (page.ThrottledTimes > 0)
                await progress.ReportThrottlingAsync(page.ThrottledTimes, TimeSpan.FromSeconds(page.ThrottledSeconds));

            var result = new ConnectedSystemImportResult
            {
                ImportObjects = [BuildImportObject(csoType, page.ExternalId)],
                WarningMessage = page.ResultWarning,
                WarningErrorType = page.ResultWarningType
            };

            if (_next < pages.Length)
                result.PaginationTokens.Add(new ConnectedSystemPaginationToken("page", _next.ToString()));

            return result;
        }
    }

    #endregion
}
