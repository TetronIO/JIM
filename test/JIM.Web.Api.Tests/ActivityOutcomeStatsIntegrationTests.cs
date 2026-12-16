// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Linq;
using System.Threading.Tasks;
using JIM.Data;
using JIM.Models.Activities;
using JIM.Models.Activities.DTOs;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.PostgresData;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

/// <summary>
/// Integration tests for ActivitiesRepository.GetActivityRunProfileExecutionStatsAsync()
/// and GetActivityRunProfileExecutionItemHeadersAsync(). These verify the dual-path
/// database query logic: outcome-based stats derivation vs legacy RPEI ObjectChangeType fallback.
/// Uses EF Core InMemory database to exercise real EF queries without requiring PostgreSQL.
/// </summary>
[TestFixture]
public class ActivityOutcomeStatsIntegrationTests
{
    private JimDbContext _dbContext = null!;
    private PostgresDataRepository _repository = null!;

    [SetUp]
    public void SetUp()
    {
        // Set environment variables needed by JIM (even though they won't be used with in-memory DB)
        Environment.SetEnvironmentVariable(Constants.Config.DatabaseHostname, "dummy");
        Environment.SetEnvironmentVariable(Constants.Config.DatabaseName, "dummy");
        Environment.SetEnvironmentVariable(Constants.Config.DatabaseUsername, "dummy");
        Environment.SetEnvironmentVariable(Constants.Config.DatabasePassword, "dummy");

        // Note: InMemory provider does not support QueryTrackingBehavior.NoTracking correctly —
        // it always tracks internally and produces identity conflicts when entities are re-attached.
        // Production uses NoTracking by default (configured in Program.cs / JimDbContext).
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .EnableSensitiveDataLogging()
            .Options;

        _dbContext = new JimDbContext(options);
        _repository = new PostgresDataRepository(_dbContext);
    }

    [TearDown]
    public void TearDown()
    {
        _dbContext?.Dispose();
    }

    #region Helper Methods

    private async Task<Activity> CreateActivityAsync(
        int objectsProcessed = 0,
        int pendingExportsConfirmed = 0,
        ActivityTargetType targetType = ActivityTargetType.ConnectedSystemRunProfile)
    {
        var activity = new Activity
        {
            Id = Guid.NewGuid(),
            TargetType = targetType,
            Status = ActivityStatus.Complete,
            Created = DateTime.UtcNow,
            ObjectsProcessed = objectsProcessed,
            PendingExportsConfirmed = pendingExportsConfirmed
        };
        _dbContext.Activities.Add(activity);
        await _dbContext.SaveChangesAsync();
        return activity;
    }

    private async Task<ActivityRunProfileExecutionItem> CreateRpeiAsync(
        Activity activity,
        ObjectChangeType changeType,
        ActivityRunProfileExecutionItemErrorType? errorType = null,
        NoChangeReason? noChangeReason = null,
        string? outcomeSummary = null)
    {
        var rpei = new ActivityRunProfileExecutionItem
        {
            Id = Guid.NewGuid(),
            ActivityId = activity.Id,
            ObjectChangeType = changeType,
            ErrorType = errorType,
            NoChangeReason = noChangeReason,
            OutcomeSummary = outcomeSummary
        };
        _dbContext.ActivityRunProfileExecutionItems.Add(rpei);
        await _dbContext.SaveChangesAsync();
        return rpei;
    }

    private async Task<ActivityRunProfileExecutionItemSyncOutcome> CreateOutcomeAsync(
        ActivityRunProfileExecutionItem rpei,
        ActivityRunProfileExecutionItemSyncOutcomeType outcomeType,
        ActivityRunProfileExecutionItemSyncOutcome? parent = null,
        int ordinal = 0,
        int? detailCount = null,
        string? targetEntityDescription = null)
    {
        var outcome = new ActivityRunProfileExecutionItemSyncOutcome
        {
            Id = Guid.NewGuid(),
            ActivityRunProfileExecutionItemId = rpei.Id,
            OutcomeType = outcomeType,
            ParentSyncOutcomeId = parent?.Id,
            Ordinal = ordinal,
            DetailCount = detailCount,
            TargetEntityDescription = targetEntityDescription
        };
        _dbContext.ActivityRunProfileExecutionItemSyncOutcomes.Add(outcome);
        await _dbContext.SaveChangesAsync();
        return outcome;
    }

    #endregion

    #region Test 1: Import outcome-based stats

    [Test]
    public async Task GetStats_ImportOutcomeBased_DerivesCsoStatsFromOutcomesAsync()
    {
        // Arrange: Activity with 10 objects processed
        var activity = await CreateActivityAsync(objectsProcessed: 10);

        // 3 Added RPEIs with CsoAdded outcomes
        for (var i = 0; i < 3; i++)
        {
            var rpei = await CreateRpeiAsync(activity, ObjectChangeType.Added);
            await CreateOutcomeAsync(rpei, ActivityRunProfileExecutionItemSyncOutcomeType.CsoAdded, detailCount: 15);
        }

        // 2 Updated RPEIs with CsoUpdated outcomes
        for (var i = 0; i < 2; i++)
        {
            var rpei = await CreateRpeiAsync(activity, ObjectChangeType.Updated);
            await CreateOutcomeAsync(rpei, ActivityRunProfileExecutionItemSyncOutcomeType.CsoUpdated, detailCount: 5);
        }

        // 1 Deleted RPEI with DeletionDetected outcome
        var deletedRpei = await CreateRpeiAsync(activity, ObjectChangeType.Deleted);
        await CreateOutcomeAsync(deletedRpei, ActivityRunProfileExecutionItemSyncOutcomeType.DeletionDetected);

        // 1 Updated RPEI with CsoUpdated + ExportConfirmed child (confirming import)
        var confirmedRpei = await CreateRpeiAsync(activity, ObjectChangeType.Updated);
        var confirmedRoot = await CreateOutcomeAsync(confirmedRpei, ActivityRunProfileExecutionItemSyncOutcomeType.CsoUpdated);
        await CreateOutcomeAsync(confirmedRpei, ActivityRunProfileExecutionItemSyncOutcomeType.ExportConfirmed, parent: confirmedRoot, ordinal: 1);

        // 1 Updated RPEI with CsoUpdated + ExportFailed child
        var failedRpei = await CreateRpeiAsync(activity, ObjectChangeType.Updated);
        var failedRoot = await CreateOutcomeAsync(failedRpei, ActivityRunProfileExecutionItemSyncOutcomeType.CsoUpdated);
        await CreateOutcomeAsync(failedRpei, ActivityRunProfileExecutionItemSyncOutcomeType.ExportFailed, parent: failedRoot, ordinal: 1);

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert
        Assert.That(stats.TotalCsoAdds, Is.EqualTo(3));
        Assert.That(stats.TotalCsoUpdates, Is.EqualTo(4)); // 2 + 1 confirmed + 1 failed
        Assert.That(stats.TotalCsoDeletes, Is.EqualTo(1)); // DeletionDetected counts towards deletes
        Assert.That(stats.TotalObjectChangeCount, Is.EqualTo(8)); // Total RPEIs
        Assert.That(stats.TotalObjectsProcessed, Is.EqualTo(10));
        Assert.That(stats.TotalUnchanged, Is.EqualTo(2)); // 10 - 8

        // All sync/export stats should be zero
        Assert.That(stats.TotalProjections, Is.EqualTo(0));
        Assert.That(stats.TotalJoins, Is.EqualTo(0));
        Assert.That(stats.TotalExported, Is.EqualTo(0));
        Assert.That(stats.TotalDeprovisioned, Is.EqualTo(0));
    }

    #endregion

    #region Test 2: Legacy fallback (no outcomes)

    [Test]
    public async Task GetStats_LegacyFallback_DerivesFromRpeiObjectChangeTypeAsync()
    {
        // Arrange: Activity with RPEIs but NO outcomes — triggers legacy fallback path
        var activity = await CreateActivityAsync(objectsProcessed: 10);

        // Import RPEIs
        for (var i = 0; i < 3; i++)
            await CreateRpeiAsync(activity, ObjectChangeType.Added);
        for (var i = 0; i < 2; i++)
            await CreateRpeiAsync(activity, ObjectChangeType.Updated);
        await CreateRpeiAsync(activity, ObjectChangeType.Deleted);

        // Sync RPEIs
        await CreateRpeiAsync(activity, ObjectChangeType.Projected);
        await CreateRpeiAsync(activity, ObjectChangeType.Joined);

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert: stats derived from ObjectChangeType counts
        Assert.That(stats.TotalCsoAdds, Is.EqualTo(3));
        Assert.That(stats.TotalCsoUpdates, Is.EqualTo(2));
        Assert.That(stats.TotalCsoDeletes, Is.EqualTo(1));
        Assert.That(stats.TotalProjections, Is.EqualTo(1));
        Assert.That(stats.TotalJoins, Is.EqualTo(1));
        Assert.That(stats.TotalObjectChangeCount, Is.EqualTo(8));

        // Outcome-only concepts are zero in legacy mode
        Assert.That(stats.TotalProvisioned, Is.EqualTo(0));
        Assert.That(stats.TotalPendingExports, Is.EqualTo(0));
    }

    #endregion

    #region Test 3: Sync nested tree

    [Test]
    public async Task GetStats_SyncNestedTree_CountsAllOutcomeNodesAsync()
    {
        // Arrange: Projected→AttributeFlow→Provisioned→PendingExportCreated
        //          Joined→AttributeFlow→PendingExportCreated
        var activity = await CreateActivityAsync();

        // RPEI 1: Projected tree
        var rpei1 = await CreateRpeiAsync(activity, ObjectChangeType.Projected);
        var projected = await CreateOutcomeAsync(rpei1, ActivityRunProfileExecutionItemSyncOutcomeType.Projected);
        var af1 = await CreateOutcomeAsync(rpei1, ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow, parent: projected, detailCount: 12);
        var prov = await CreateOutcomeAsync(rpei1, ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned, parent: af1, targetEntityDescription: "AD");
        await CreateOutcomeAsync(rpei1, ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated, parent: prov, ordinal: 0, targetEntityDescription: "System A");
        await CreateOutcomeAsync(rpei1, ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated, parent: af1, ordinal: 1, targetEntityDescription: "System B");

        // RPEI 2: Joined tree
        var rpei2 = await CreateRpeiAsync(activity, ObjectChangeType.Joined);
        var joined = await CreateOutcomeAsync(rpei2, ActivityRunProfileExecutionItemSyncOutcomeType.Joined);
        var af2 = await CreateOutcomeAsync(rpei2, ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow, parent: joined, detailCount: 8);
        await CreateOutcomeAsync(rpei2, ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated, parent: af2, targetEntityDescription: "System A");

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert
        Assert.That(stats.TotalProjections, Is.EqualTo(1));
        Assert.That(stats.TotalJoins, Is.EqualTo(1));
        Assert.That(stats.TotalAttributeFlows, Is.EqualTo(2)); // One per RPEI tree
        Assert.That(stats.TotalProvisioned, Is.EqualTo(1));
        Assert.That(stats.TotalPendingExports, Is.EqualTo(3)); // 3 PendingExportCreated outcomes
        Assert.That(stats.TotalObjectChangeCount, Is.EqualTo(2)); // 2 RPEIs
    }

    #endregion

    #region Test 4: Disconnection scenarios

    [Test]
    public async Task GetStats_DisconnectionScenarios_CountsAllDisconnectionTypesAsync()
    {
        // Arrange
        var activity = await CreateActivityAsync();

        // RPEI 1: Disconnected + CsoDeleted siblings
        var rpei1 = await CreateRpeiAsync(activity, ObjectChangeType.Disconnected);
        await CreateOutcomeAsync(rpei1, ActivityRunProfileExecutionItemSyncOutcomeType.Disconnected, ordinal: 0);
        await CreateOutcomeAsync(rpei1, ActivityRunProfileExecutionItemSyncOutcomeType.CsoDeleted, ordinal: 1);

        // RPEI 2: DisconnectedOutOfScope
        var rpei2 = await CreateRpeiAsync(activity, ObjectChangeType.DisconnectedOutOfScope);
        await CreateOutcomeAsync(rpei2, ActivityRunProfileExecutionItemSyncOutcomeType.DisconnectedOutOfScope);

        // RPEI 3: Disconnected → MvoDeleted → Deprovisioned
        var rpei3 = await CreateRpeiAsync(activity, ObjectChangeType.Disconnected);
        var disc3 = await CreateOutcomeAsync(rpei3, ActivityRunProfileExecutionItemSyncOutcomeType.Disconnected);
        var mvoDel = await CreateOutcomeAsync(rpei3, ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeleted, parent: disc3);
        await CreateOutcomeAsync(rpei3, ActivityRunProfileExecutionItemSyncOutcomeType.Deprovisioned, parent: mvoDel);

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert
        Assert.That(stats.TotalDisconnections, Is.EqualTo(2)); // 2 Disconnected outcomes
        Assert.That(stats.TotalDisconnectedOutOfScope, Is.EqualTo(1));
        Assert.That(stats.TotalCsoDeletes, Is.EqualTo(1)); // CsoDeleted counted in deletes
        Assert.That(stats.TotalDeprovisioned, Is.EqualTo(1));
    }

    #endregion

    #region Test 5: Drift correction

    [Test]
    public async Task GetStats_DriftCorrection_CountedFromOutcomesAsync()
    {
        // Arrange: 2 drift corrections, each with a PendingExportCreated child
        var activity = await CreateActivityAsync();

        for (var i = 0; i < 2; i++)
        {
            var rpei = await CreateRpeiAsync(activity, ObjectChangeType.DriftCorrection);
            var drift = await CreateOutcomeAsync(rpei, ActivityRunProfileExecutionItemSyncOutcomeType.DriftCorrection);
            await CreateOutcomeAsync(rpei, ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated, parent: drift);
        }

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert
        Assert.That(stats.TotalDriftCorrections, Is.EqualTo(2));
        Assert.That(stats.TotalPendingExports, Is.EqualTo(2));
    }

    #endregion

    #region Test 6: Export outcomes

    [Test]
    public async Task GetStats_ExportOutcomes_CountsExportedAndDeprovisionedAsync()
    {
        // Arrange
        var activity = await CreateActivityAsync();

        for (var i = 0; i < 3; i++)
        {
            var rpei = await CreateRpeiAsync(activity, ObjectChangeType.Exported);
            await CreateOutcomeAsync(rpei, ActivityRunProfileExecutionItemSyncOutcomeType.Exported, detailCount: 8);
        }

        var deprovRpei = await CreateRpeiAsync(activity, ObjectChangeType.Deprovisioned);
        await CreateOutcomeAsync(deprovRpei, ActivityRunProfileExecutionItemSyncOutcomeType.Deprovisioned);

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert
        Assert.That(stats.TotalExported, Is.EqualTo(3));
        Assert.That(stats.TotalDeprovisioned, Is.EqualTo(1));

        // Import/sync stats should be zero
        Assert.That(stats.TotalCsoAdds, Is.EqualTo(0));
        Assert.That(stats.TotalProjections, Is.EqualTo(0));
    }

    #endregion

    #region Test 7: Multi-system provisioning

    [Test]
    public async Task GetStats_MultiSystemProvisioning_CountsEachTargetSystemAsync()
    {
        // Arrange: 1 RPEI with Projected → AttributeFlow → 3×(Provisioned → PendingExportCreated)
        var activity = await CreateActivityAsync();

        var rpei = await CreateRpeiAsync(activity, ObjectChangeType.Projected);
        var projected = await CreateOutcomeAsync(rpei, ActivityRunProfileExecutionItemSyncOutcomeType.Projected);
        var af = await CreateOutcomeAsync(rpei, ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow, parent: projected, detailCount: 10);

        var systems = new[] { "AD", "LDAP", "SCIM" };
        for (var i = 0; i < systems.Length; i++)
        {
            var prov = await CreateOutcomeAsync(rpei, ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned,
                parent: af, ordinal: i, targetEntityDescription: systems[i]);
            await CreateOutcomeAsync(rpei, ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated,
                parent: prov, targetEntityDescription: systems[i]);
        }

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert: each target system counts separately
        Assert.That(stats.TotalProjections, Is.EqualTo(1));
        Assert.That(stats.TotalAttributeFlows, Is.EqualTo(1));
        Assert.That(stats.TotalProvisioned, Is.EqualTo(3)); // One per target system
        Assert.That(stats.TotalPendingExports, Is.EqualTo(3)); // One PendingExportCreated per system
        Assert.That(stats.TotalObjectChangeCount, Is.EqualTo(1)); // Still just 1 RPEI
    }

    #endregion

    #region Test 8: RPEI-only types alongside outcomes

    [Test]
    public async Task GetStats_RpeiOnlyTypes_AlwaysDerivedFromRpeisAsync()
    {
        // Arrange: mix of RPEIs with outcomes (triggers outcome path) and RPEI-only types
        var activity = await CreateActivityAsync(objectsProcessed: 20);

        // 1 Projected RPEI with outcome (triggers hasOutcomes = true)
        var projRpei = await CreateRpeiAsync(activity, ObjectChangeType.Projected);
        await CreateOutcomeAsync(projRpei, ActivityRunProfileExecutionItemSyncOutcomeType.Projected);

        // RPEI-only types — no outcome equivalent, always counted from RPEIs
        for (var i = 0; i < 2; i++)
            await CreateRpeiAsync(activity, ObjectChangeType.OutOfScopeRetainJoin);

        await CreateRpeiAsync(activity, ObjectChangeType.Created);

        // NoChange RPEIs with reasons
        for (var i = 0; i < 3; i++)
            await CreateRpeiAsync(activity, ObjectChangeType.NoChange, noChangeReason: NoChangeReason.MvoNoAttributeChanges);
        for (var i = 0; i < 2; i++)
            await CreateRpeiAsync(activity, ObjectChangeType.NoChange, noChangeReason: NoChangeReason.CsoAlreadyCurrent);

        // PendingExport RPEI (legacy type — outcome path uses PendingExportCreated outcomes instead)
        await CreateRpeiAsync(activity, ObjectChangeType.PendingExport);

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert: outcome-derived stat
        Assert.That(stats.TotalProjections, Is.EqualTo(1));

        // RPEI-only types always from RPEIs
        Assert.That(stats.TotalOutOfScopeRetainJoin, Is.EqualTo(2));
        Assert.That(stats.TotalCreated, Is.EqualTo(1));
        Assert.That(stats.TotalMvoNoAttributeChanges, Is.EqualTo(3));
        Assert.That(stats.TotalCsoAlreadyCurrent, Is.EqualTo(2));

        // PendingExport: outcome path uses PendingExportCreated outcomes (0 here), not RPEI ObjectChangeType
        Assert.That(stats.TotalPendingExports, Is.EqualTo(0));

        Assert.That(stats.TotalObjectChangeCount, Is.EqualTo(10)); // All 10 RPEIs
        Assert.That(stats.TotalObjectsProcessed, Is.EqualTo(20));
    }

    #endregion

    #region Test 9: Error counting per-RPEI

    [Test]
    public async Task GetStats_ErrorCounting_AlwaysPerRpeiRegardlessOfOutcomesAsync()
    {
        // Arrange: RPEIs with various error types, all with outcomes
        var activity = await CreateActivityAsync();

        // Errors that should be counted
        var rpei1 = await CreateRpeiAsync(activity, ObjectChangeType.Projected,
            errorType: ActivityRunProfileExecutionItemErrorType.UnhandledError);
        await CreateOutcomeAsync(rpei1, ActivityRunProfileExecutionItemSyncOutcomeType.Projected);

        var rpei2 = await CreateRpeiAsync(activity, ObjectChangeType.Joined,
            errorType: ActivityRunProfileExecutionItemErrorType.AmbiguousMatch);
        await CreateOutcomeAsync(rpei2, ActivityRunProfileExecutionItemSyncOutcomeType.Joined);

        var rpei3 = await CreateRpeiAsync(activity, ObjectChangeType.Updated,
            errorType: ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed);
        await CreateOutcomeAsync(rpei3, ActivityRunProfileExecutionItemSyncOutcomeType.CsoUpdated);

        var rpei4 = await CreateRpeiAsync(activity, ObjectChangeType.Updated,
            errorType: ActivityRunProfileExecutionItemErrorType.ExportConfirmationFailed);
        await CreateOutcomeAsync(rpei4, ActivityRunProfileExecutionItemSyncOutcomeType.CsoUpdated);

        // Non-errors (NotSet and null) — should NOT be counted
        var rpei5 = await CreateRpeiAsync(activity, ObjectChangeType.Added,
            errorType: ActivityRunProfileExecutionItemErrorType.NotSet);
        await CreateOutcomeAsync(rpei5, ActivityRunProfileExecutionItemSyncOutcomeType.CsoAdded);

        var rpei6 = await CreateRpeiAsync(activity, ObjectChangeType.Added, errorType: null);
        await CreateOutcomeAsync(rpei6, ActivityRunProfileExecutionItemSyncOutcomeType.CsoAdded);

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert: errors counted per-RPEI regardless of outcomes
        Assert.That(stats.TotalObjectErrors, Is.EqualTo(4));
        Assert.That(stats.ErrorTypeCounts[ActivityRunProfileExecutionItemErrorType.UnhandledError], Is.EqualTo(1));
        Assert.That(stats.ErrorTypeCounts[ActivityRunProfileExecutionItemErrorType.AmbiguousMatch], Is.EqualTo(1));
        Assert.That(stats.ErrorTypeCounts[ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed], Is.EqualTo(1));
        Assert.That(stats.ErrorTypeCounts[ActivityRunProfileExecutionItemErrorType.ExportConfirmationFailed], Is.EqualTo(1));

        // Pending Export reconciliation stats derived from error types
        Assert.That(stats.TotalPendingExportsRetrying, Is.EqualTo(1));
        Assert.That(stats.TotalPendingExportsFailed, Is.EqualTo(1));

        // Outcome-derived stats should still be correct
        Assert.That(stats.TotalProjections, Is.EqualTo(1));
        Assert.That(stats.TotalJoins, Is.EqualTo(1));
        Assert.That(stats.TotalCsoAdds, Is.EqualTo(2));
        Assert.That(stats.TotalCsoUpdates, Is.EqualTo(2));
    }

    #endregion

    #region Exports awaiting confirmation (#3210)

    [Test]
    public async Task GetStats_ExportAwaitingConfirmationOutcomes_CountedApartFromRetryingAsync()
    {
        // Arrange: a confirming import that held two objects' changes while the Connected System settles
        // (one merged onto the import's own item, one on an item raised for it), and reported a third
        // as not confirmed.
        var activity = await CreateActivityAsync(objectsProcessed: 5);

        var heldOnImportItem = await CreateRpeiAsync(activity, ObjectChangeType.Updated);
        await CreateOutcomeAsync(heldOnImportItem, ActivityRunProfileExecutionItemSyncOutcomeType.CsoUpdated);
        await CreateOutcomeAsync(heldOnImportItem, ActivityRunProfileExecutionItemSyncOutcomeType.ExportAwaitingConfirmation, detailCount: 2, ordinal: 1);

        var heldOnRaisedItem = await CreateRpeiAsync(activity, ObjectChangeType.Updated);
        await CreateOutcomeAsync(heldOnRaisedItem, ActivityRunProfileExecutionItemSyncOutcomeType.ExportAwaitingConfirmation, detailCount: 1);

        var notConfirmed = await CreateRpeiAsync(activity, ObjectChangeType.Updated,
            errorType: ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed);
        await CreateOutcomeAsync(notConfirmed, ActivityRunProfileExecutionItemSyncOutcomeType.ExportFailed);

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert: one per object holding a change, whatever the number of changes held on it; a held
        // change is not an error and is not counted as retrying.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stats.TotalPendingExportsAwaitingConfirmation, Is.EqualTo(2));
            Assert.That(stats.TotalPendingExportsRetrying, Is.EqualTo(1));
            Assert.That(stats.TotalObjectErrors, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task GetStats_NoExportAwaitingConfirmationOutcomes_CountIsZeroAsync()
    {
        var activity = await CreateActivityAsync(objectsProcessed: 1);
        var rpei = await CreateRpeiAsync(activity, ObjectChangeType.Updated);
        await CreateOutcomeAsync(rpei, ActivityRunProfileExecutionItemSyncOutcomeType.CsoUpdated);

        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        Assert.That(stats.TotalPendingExportsAwaitingConfirmation, Is.EqualTo(0));
    }

    #endregion

    #region Test 10: OutcomeSummary on item headers

    [Test]
    public async Task GetItemHeaders_OutcomeSummary_AppearsOnHeadersAsync()
    {
        // Arrange: 2 RPEIs — one with OutcomeSummary, one without (legacy)
        var activity = await CreateActivityAsync();

        var rpei1 = await CreateRpeiAsync(activity, ObjectChangeType.Projected,
            outcomeSummary: "Projected:1,AttributeFlow:12,PendingExportCreated:2");
        await CreateOutcomeAsync(rpei1, ActivityRunProfileExecutionItemSyncOutcomeType.Projected);

        await CreateRpeiAsync(activity, ObjectChangeType.Added, outcomeSummary: null);

        // Act
        var result = await _repository.Activity.GetActivityRunProfileExecutionItemHeadersAsync(
            activity.Id, page: 1, pageSize: 20);

        // Assert
        Assert.That(result.TotalResults, Is.EqualTo(2));

        var itemWithSummary = result.Results.Single(r => r.ObjectChangeType == ObjectChangeType.Projected);
        Assert.That(itemWithSummary.OutcomeSummary, Is.EqualTo("Projected:1,AttributeFlow:12,PendingExportCreated:2"));

        var itemWithoutSummary = result.Results.Single(r => r.ObjectChangeType == ObjectChangeType.Added);
        Assert.That(itemWithoutSummary.OutcomeSummary, Is.Null);
    }

    #endregion

    #region Test 11: Unique Value Generation stats

    [Test]
    public async Task GetStats_GeneratedValueOutcomeBased_CountsAssignedAndFailuresAsync()
    {
        // Arrange: 2 GeneratedValueAssigned outcomes (children of a Joined or AttributeFlow root, mirroring where
        // the worker records them), plus one RPEI per generation failure kind. The retired GeneratedValueAdopted
        // outcome (never recorded since adoption was removed, #242) is seeded too, and must not be counted.
        var activity = await CreateActivityAsync();

        var rpei1 = await CreateRpeiAsync(activity, ObjectChangeType.Joined);
        var joined = await CreateOutcomeAsync(rpei1, ActivityRunProfileExecutionItemSyncOutcomeType.Joined);
        await CreateOutcomeAsync(rpei1, ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueAssigned, parent: joined, ordinal: 0);
        await CreateOutcomeAsync(rpei1, ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueAdopted, parent: joined, ordinal: 1);

        var rpei2 = await CreateRpeiAsync(activity, ObjectChangeType.AttributeFlow);
        var attributeFlow = await CreateOutcomeAsync(rpei2, ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow);
        await CreateOutcomeAsync(rpei2, ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueAssigned, parent: attributeFlow, ordinal: 0);

        await CreateRpeiAsync(activity, ObjectChangeType.AttributeFlow, errorType: ActivityRunProfileExecutionItemErrorType.GeneratedValueExhausted);
        await CreateRpeiAsync(activity, ObjectChangeType.AttributeFlow, errorType: ActivityRunProfileExecutionItemErrorType.GeneratedValueWidthExceeded);
        await CreateRpeiAsync(activity, ObjectChangeType.Updated, errorType: ActivityRunProfileExecutionItemErrorType.GeneratedValueCollisionUnresolved);

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert
        Assert.That(stats.TotalGeneratedValues, Is.EqualTo(2));
        Assert.That(stats.TotalGeneratedValueFailures, Is.EqualTo(3));
    }

    [Test]
    public async Task GetStats_CollisionRemediationOutcomes_CountsCorrectedAndNeedingDecisionAsync()
    {
        // Arrange: an export run (Unique Value Generation, #242, release 4) where two rejected values were corrected
        // (GeneratedValueRemediated roots on their export items) and one needs a decision (its item's error type).
        var activity = await CreateActivityAsync();

        var corrected1 = await CreateRpeiAsync(activity, ObjectChangeType.PendingExport);
        await CreateOutcomeAsync(corrected1, ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueRemediated);
        var corrected2 = await CreateRpeiAsync(activity, ObjectChangeType.PendingExport);
        await CreateOutcomeAsync(corrected2, ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueRemediated);
        var exported = await CreateRpeiAsync(activity, ObjectChangeType.Exported);
        await CreateOutcomeAsync(exported, ActivityRunProfileExecutionItemSyncOutcomeType.Exported);
        await CreateRpeiAsync(activity, ObjectChangeType.Exported, errorType: ActivityRunProfileExecutionItemErrorType.GeneratedValueCollisionUnresolved);

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stats.TotalGeneratedValuesRemediated, Is.EqualTo(2));
            Assert.That(stats.TotalGeneratedValuesNeedingDecision, Is.EqualTo(1));
            Assert.That(stats.TotalExported, Is.EqualTo(1), "a corrected value is not counted as exported");
        }
    }

    [Test]
    public async Task GetStats_GeneratedValueWaitingOutcomes_CountsValuesHeldBackAsync()
    {
        // Arrange: Generated Value Forms (#2023). Two objects projected without their Account Name because the Email
        // built from it needs a Region they have not got, recorded as GeneratedValueWaiting beneath the projection;
        // a third was generated after a candidate was passed over, which is not a wait.
        var activity = await CreateActivityAsync();

        var waiting1 = await CreateRpeiAsync(activity, ObjectChangeType.Projected);
        var projected1 = await CreateOutcomeAsync(waiting1, ActivityRunProfileExecutionItemSyncOutcomeType.Projected);
        await CreateOutcomeAsync(waiting1, ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueWaiting, parent: projected1, ordinal: 0);
        var waiting2 = await CreateRpeiAsync(activity, ObjectChangeType.Projected);
        var projected2 = await CreateOutcomeAsync(waiting2, ActivityRunProfileExecutionItemSyncOutcomeType.Projected);
        await CreateOutcomeAsync(waiting2, ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueWaiting, parent: projected2, ordinal: 0);
        var generated = await CreateRpeiAsync(activity, ObjectChangeType.Projected);
        var projected3 = await CreateOutcomeAsync(generated, ActivityRunProfileExecutionItemSyncOutcomeType.Projected);
        await CreateOutcomeAsync(generated, ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueCandidatesSkipped, parent: projected3, ordinal: 0);
        await CreateOutcomeAsync(generated, ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueAssigned, parent: projected3, ordinal: 1);

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stats.TotalGeneratedValuesWaiting, Is.EqualTo(2));
            Assert.That(stats.TotalGeneratedValues, Is.EqualTo(1), "a passed-over candidate is not a value generated");
            Assert.That(stats.TotalGeneratedValueFailures, Is.Zero, "waiting is not a failure");
        }
    }

    [Test]
    public async Task GetStats_LegacyFallback_GeneratedValueStatsAreZeroAsync()
    {
        // Arrange: no outcomes; the legacy RPEI-based fallback has no ObjectChangeType equivalent for
        // Unique Value Generation, exactly like TotalProvisioned in Test 2.
        var activity = await CreateActivityAsync();
        await CreateRpeiAsync(activity, ObjectChangeType.Joined);

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert
        Assert.That(stats.TotalGeneratedValues, Is.EqualTo(0));

        // Failures are always derived from RPEI error types (unconditional), so this stays 0 too, with no
        // errors seeded.
        Assert.That(stats.TotalGeneratedValueFailures, Is.EqualTo(0));
    }

    #endregion

    #region Metaverse Object Housekeeping stats

    [Test]
    public async Task GetStats_HousekeepingOutcomeBased_DerivesMvoDeletedFromOutcomesAsync()
    {
        // Arrange: a Metaverse Object Housekeeping Activity (#1020) — deletions carry MvoDeleted
        // outcomes and staged recall exports carry PendingExportCreated outcomes.
        var activity = await CreateActivityAsync(objectsProcessed: 3, targetType: ActivityTargetType.MetaverseObjectHousekeeping);

        for (var i = 0; i < 3; i++)
        {
            var rpei = await CreateRpeiAsync(activity, ObjectChangeType.Deleted);
            await CreateOutcomeAsync(rpei, ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeleted);
        }

        var recallRpei = await CreateRpeiAsync(activity, ObjectChangeType.PendingExport);
        await CreateOutcomeAsync(recallRpei, ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated);

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert
        Assert.That(stats.TotalMvoDeleted, Is.EqualTo(3));
        Assert.That(stats.TotalPendingExports, Is.EqualTo(1));
        Assert.That(stats.TotalCsoDeletes, Is.EqualTo(0),
            "Metaverse Object deletions must not be reported as CSO deletions");
    }

    [Test]
    public async Task GetStats_HousekeepingLegacyFallback_CountsDeletedRpeisAsMvoDeletedAsync()
    {
        // Arrange: no outcomes (tracking level None) — the fallback derives from ObjectChangeType, and
        // because the Activity is a housekeeping batch its Deleted items are Metaverse Object deletions.
        var activity = await CreateActivityAsync(objectsProcessed: 4, targetType: ActivityTargetType.MetaverseObjectHousekeeping);
        for (var i = 0; i < 4; i++)
            await CreateRpeiAsync(activity, ObjectChangeType.Deleted);

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert
        Assert.That(stats.TotalMvoDeleted, Is.EqualTo(4));
        Assert.That(stats.TotalCsoDeletes, Is.EqualTo(0),
            "Metaverse Object deletions must not be reported as CSO deletions");
    }

    [Test]
    public async Task GetStats_RunProfileLegacyFallback_DoesNotCountDeletedAsMvoDeletedAsync()
    {
        // Arrange: pin — a Run Profile execution's Deleted items remain CSO deletions in the fallback.
        var activity = await CreateActivityAsync(objectsProcessed: 2);
        await CreateRpeiAsync(activity, ObjectChangeType.Deleted);

        // Act
        var stats = await _repository.Activity.GetActivityRunProfileExecutionStatsAsync(activity.Id);

        // Assert
        Assert.That(stats.TotalMvoDeleted, Is.EqualTo(0));
        Assert.That(stats.TotalCsoDeletes, Is.EqualTo(1));
    }

    #endregion
}
