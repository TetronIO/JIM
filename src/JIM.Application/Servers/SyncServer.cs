// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Interfaces;
using JIM.Application.Services;
using JIM.Application.UniqueValues;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Interfaces;
using JIM.Models.Localisation;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Transactional;
using JIM.Models.Utility;

namespace JIM.Application.Servers;

/// <summary>
/// Production implementation of <see cref="ISyncServer"/> that delegates to existing
/// application-layer servers for domain logic.
/// </summary>
public class SyncServer : ISyncServer
{
    private readonly JimApplication _jim;
    private readonly ISyncRepository _syncRepo;
    private readonly ExportEvaluationServer _exportEval;
    private readonly ExportExecutionServer _exportExec;
    private readonly ScopingEvaluationServer _scoping;
    private readonly DriftDetectionService _drift;

    public SyncServer(JimApplication jim)
    {
        _jim = jim;
        _syncRepo = jim.SyncRepo;
        _exportEval = jim.ExportEvaluation;
        _exportExec = jim.ExportExecution;
        _scoping = jim.ScopingEvaluation;
        _drift = jim.DriftDetection;
    }

    #region Settings

    public Task<int> GetSyncPageSizeAsync()
        => _jim.ServiceSettings.GetSyncPageSizeAsync();

    public Task<ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel> GetSyncOutcomeTrackingLevelAsync()
        => _jim.ServiceSettings.GetSyncOutcomeTrackingLevelAsync();

    public Task<bool> GetCsoChangeTrackingEnabledAsync()
        => _jim.ServiceSettings.GetCsoChangeTrackingEnabledAsync();

    public Task<bool> GetMvoChangeTrackingEnabledAsync()
        => _jim.ServiceSettings.GetMvoChangeTrackingEnabledAsync();

    #endregion

    #region Metaverse-Derived Attribute Flows

    // The rules come from the worker's all-rules load, which includes each rule's Metaverse Object Type with its
    // attributes, so the graph resolves mv["..."] names from those navigations without another query.
    public DerivedFlowGraph CreateDerivedFlowGraph(IReadOnlyCollection<SyncRule> allSyncRules)
        => DerivedFlowGraphFactory.Create(allSyncRules, []);

    #endregion

    #region Object Matching

    public Task<ImportMatch?> FindMatchingMetaverseObjectAsync(ConnectedSystemObject cso, List<ObjectMatchingRule> matchingRules, JoinMatchCandidates? prefetched = null)
        => _jim.ObjectMatching.FindMatchingMetaverseObjectAsync(cso, matchingRules, prefetched);

    public Task<JoinMatchCandidates> PrefetchJoinMatchesForPageAsync(
        IReadOnlyList<(ConnectedSystemObject ConnectedSystemObject, IReadOnlyList<ObjectMatchingRule> MatchingRules)> joins,
        int connectedSystemId)
        => _jim.ObjectMatching.PrefetchJoinMatchesForPageAsync(joins, connectedSystemId);

    public Task<SharedImportMatch?> FindSharedImportMatchAsync(
        ConnectedSystemObject joiningObject,
        ImportMatch match,
        ConnectedSystem connectedSystem,
        ConnectedSystemObjectType objectType,
        IReadOnlyList<SyncRule> importSyncRules,
        SyncRule? matchingSyncRule,
        Func<Guid, bool>? isPassedOver,
        JoinMatchCandidates? prefetched,
        IDictionary<(int ObjectMatchingRuleId, int ConnectedSystemObjectTypeId), ExpressionMatchValueIndex>? expressionIndexes)
        => _jim.ObjectMatching.FindSharedImportMatchAsync(_syncRepo, joiningObject, match, connectedSystem, objectType, importSyncRules,
            matchingSyncRule, isPassedOver, prefetched, expressionIndexes);

    #endregion

    #region Connected System Operations

    public Task RefreshAndAutoSelectContainersWithTriadAsync(
        ConnectedSystem connectedSystem,
        IConnector connector,
        IReadOnlyList<string> createdContainerExternalIds,
        ActivityInitiatorType initiatorType,
        Guid? initiatorId,
        string? initiatorName,
        Activity? parentActivity = null)
        => _jim.ConnectedSystems.RefreshAndAutoSelectContainersWithTriadAsync(
            connectedSystem, connector, createdContainerExternalIds,
            initiatorType, initiatorId, initiatorName, parentActivity);

    public Task UpdateConnectedSystemPersistedConnectorDataAsync(ConnectedSystem connectedSystem, string? persistedConnectorData)
        => _jim.ConnectedSystems.UpdateConnectedSystemPersistedConnectorDataAsync(connectedSystem, persistedConnectorData);

    public Task<List<ConnectedSystemPartitionWatermark>> GetConnectedSystemPartitionWatermarksAsync(int connectedSystemId)
        => _jim.ConnectedSystems.GetConnectedSystemPartitionWatermarksAsync(connectedSystemId);

    public Task<ImportWatermarkRecordingResult> RecordImportWatermarksAsync(ConnectedSystem connectedSystem, string? persistedConnectorData,
        IReadOnlyDictionary<int, string?> partitionWatermarks)
        => _jim.ConnectedSystems.RecordImportWatermarksAsync(connectedSystem, persistedConnectorData, partitionWatermarks);

    #endregion

    #region Activity Management

    public Task FailActivityWithErrorAsync(Activity activity, string errorMessage)
        => _jim.Activities.FailActivityWithErrorAsync(activity, errorMessage);

    public Task FailActivityWithErrorAsync(Activity activity, JimMessage errorMessage)
        => _jim.Activities.FailActivityWithErrorAsync(activity, errorMessage);

    public Task FailActivityWithErrorAsync(Activity activity, Exception exception)
        => _jim.Activities.FailActivityWithErrorAsync(activity, exception);

    #endregion

    #region MVO Deletion with Change Tracking

    public async Task<IReadOnlyList<GeneratedValueRetirement>> DeleteMetaverseObjectAsync(
        MetaverseObject metaverseObject,
        Activity activity,
        List<MetaverseObjectAttributeValue>? finalAttributeValues)
    {
        var changeTrackingEnabled = await GetMvoChangeTrackingEnabledAsync();

        if (changeTrackingEnabled)
        {
            var attributesToCapture = finalAttributeValues ?? metaverseObject.AttributeValues.ToList();
            var mvoId = metaverseObject.Id;

            var displayName = metaverseObject.Name ?? ObjectNaming.MetaverseNameFrom(attributesToCapture);

            var change = new MetaverseObjectChange
            {
                ChangeType = ObjectChangeType.Deleted,
                ChangeTime = DateTime.UtcNow,
                InitiatedByType = activity.InitiatedByType,
                InitiatedById = activity.InitiatedById,
                InitiatedByName = activity.InitiatedByName,
                ChangeInitiatorType = activity.InitiatedByType == ActivityInitiatorType.User
                    ? MetaverseObjectChangeInitiatorType.User
                    : MetaverseObjectChangeInitiatorType.NotSet,
                ActivityId = activity.Id,
                DeletedByRunProfileExecutionItemId = metaverseObject.DeletingRunProfileExecutionItemId,
                // The subject id, as every record of the object carries it (#2669), and the redundant deletion column
                // until it is retired.
                MetaverseObjectId = mvoId,
                DeletedMetaverseObjectId = mvoId,
                DeletedObjectTypeId = metaverseObject.Type?.Id,
                DeletedObjectDisplayName = displayName
            };

            // Contributor provenance (#1519 follow-up): attributesToCapture may be a snapshot taken before
            // this MVO's own navigation was loaded (the Worker's pre-recall capture), so resolve any
            // unloaded ContributedBySyncRule names via a single batched lookup rather than leaving them null.
            var syncRuleNameCache = new SyncRuleNameResolverCache(_syncRepo);
            await syncRuleNameCache.WarmAsync(attributesToCapture
                .Where(av => av.ContributedBySyncRuleId.HasValue && av.ContributedBySyncRule == null)
                .Select(av => av.ContributedBySyncRuleId!.Value));

            foreach (var attributeValue in attributesToCapture)
                change.AddAttributeValueChange(attributeValue, ValueChangeType.Remove, syncRuleNameCache.Resolve);

            // The deletion and its record in one transaction (#2669): a failure between the two must not leave the
            // object gone with no record of its going.
            await using var transaction = await _syncRepo.BeginTransactionAsync();
            var retired = await _syncRepo.DeleteMetaverseObjectAsync(metaverseObject);
            await _syncRepo.CreateMetaverseObjectChangeDirectAsync(change);
            if (transaction != null)
                await transaction.CommitAsync();
            return retired;
        }

        return await _syncRepo.DeleteMetaverseObjectAsync(metaverseObject);
    }

    /// <summary>
    /// Deletes multiple Metaverse Objects in one set-based pass, with change tracking (issue #993).
    /// Semantically equivalent to calling <see cref="DeleteMetaverseObjectAsync"/> per object, but the
    /// change-tracking flag is read once, the FK cleanup statements run once for the whole batch, and
    /// the Deleted change records are persisted via the bulk COPY path instead of one INSERT per
    /// attribute value. Used by the sync page flush where 0-grace-period deprovisioning can delete
    /// hundreds of objects per page.
    /// </summary>
    /// <param name="deletions">The Metaverse Objects to delete, each with the attribute values to
    /// record on its Deleted change record (captured before attribute recall removed them).</param>
    /// <param name="activity">The Activity the deletions are made in: its initiator is recorded on each Deleted
    /// change record, and the record links to it (#2460).</param>
    public async Task<IReadOnlyList<GeneratedValueRetirement>> DeleteMetaverseObjectsAsync(
        List<(MetaverseObject Mvo, List<MetaverseObjectAttributeValue> FinalAttributeValues)> deletions,
        Activity activity)
    {
        if (deletions.Count == 0)
            return [];

        var changeTrackingEnabled = await GetMvoChangeTrackingEnabledAsync();

        var changes = new List<MetaverseObjectChange>();
        using (var buildSpan = Diagnostics.Diagnostics.Sync.StartSpan("MvoDeletionBuildChangeRecords")
            .SetTag("mvoCount", deletions.Count)
            .SetTag("changeTrackingEnabled", changeTrackingEnabled))
        {
            if (changeTrackingEnabled)
            {
                // Contributor provenance (#1519 follow-up): one cache shared across the whole batch, so a
                // Synchronisation Rule contributing to many of these deletions costs at most one repository
                // round trip in total rather than one per deletion.
                var syncRuleNameCache = new SyncRuleNameResolverCache(_syncRepo);
                await syncRuleNameCache.WarmAsync(deletions
                    .SelectMany(d => d.FinalAttributeValues)
                    .Where(av => av.ContributedBySyncRuleId.HasValue && av.ContributedBySyncRule == null)
                    .Select(av => av.ContributedBySyncRuleId!.Value));

                foreach (var (metaverseObject, finalAttributeValues) in deletions)
                {
                    var attributesToCapture = finalAttributeValues;

                    var displayName = metaverseObject.Name ?? ObjectNaming.MetaverseNameFrom(attributesToCapture);

                    var change = new MetaverseObjectChange
                    {
                        Id = TimeOrderedIds.New(),
                        ChangeType = ObjectChangeType.Deleted,
                        ChangeTime = DateTime.UtcNow,
                        InitiatedByType = activity.InitiatedByType,
                        InitiatedById = activity.InitiatedById,
                        InitiatedByName = activity.InitiatedByName,
                        ChangeInitiatorType = activity.InitiatedByType == ActivityInitiatorType.User
                            ? MetaverseObjectChangeInitiatorType.User
                            : MetaverseObjectChangeInitiatorType.NotSet,
                        ActivityId = activity.Id,
                        DeletedByRunProfileExecutionItemId = metaverseObject.DeletingRunProfileExecutionItemId,
                        // The subject id, as every record of the object carries it (#2669).
                        MetaverseObjectId = metaverseObject.Id,
                        DeletedMetaverseObjectId = metaverseObject.Id,
                        DeletedObjectTypeId = metaverseObject.Type?.Id,
                        DeletedObjectDisplayName = displayName
                    };

                    foreach (var attributeValue in attributesToCapture)
                        change.AddAttributeValueChange(attributeValue, ValueChangeType.Remove, syncRuleNameCache.Resolve);

                    changes.Add(change);
                }
            }

            buildSpan.SetTag("changeCount", changes.Count);
            buildSpan.SetTag("attributeChangeCount", changes.Sum(c => c.AttributeChanges.Count));
            buildSpan.SetTag("valueChangeCount", changes.Sum(c => c.AttributeChanges.Sum(a => a.ValueChanges.Count)));
            buildSpan.SetSuccess();
        }

        // The deletions and their Deleted change records in one transaction (#2669): a failure between the two must not
        // leave objects gone with no record of their going. A caller already holding a transaction keeps it.
        await using var transaction = await _syncRepo.BeginTransactionAsync();

        var retired = await _syncRepo.DeleteMetaverseObjectsAsync(deletions.Select(d => d.Mvo).ToList());

        // Persist the Deleted change records after the deletions, matching the singular method's
        // ordering. The bulk COPY path writes the parent, attribute and value rows instead of the
        // singular path's one INSERT per row.
        if (changes.Count > 0)
        {
            using var persistSpan = Diagnostics.Diagnostics.Sync.StartSpan("MvoDeletionPersistChangeRecords")
                .SetTag("changeCount", changes.Count)
                .SetTag("attributeChangeCount", changes.Sum(c => c.AttributeChanges.Count))
                .SetTag("valueChangeCount", changes.Sum(c => c.AttributeChanges.Sum(a => a.ValueChanges.Count)));
            await _syncRepo.PersistPendingMvoChangesAsync(changes, []);
            persistSpan.SetSuccess();
        }

        if (transaction != null)
        {
            using (Diagnostics.Diagnostics.Sync.StartSpan("MvoDeletionCommit").SetTag("mvoCount", deletions.Count))
                await transaction.CommitAsync();
        }

        return retired;
    }

    #endregion

    #region CSO Persistence with Change Tracking

    public async Task<bool> CreateConnectedSystemObjectsAsync(
        List<ConnectedSystemObject> connectedSystemObjects,
        List<ActivityRunProfileExecutionItem> rpeis,
        HashSet<Guid>? previouslyCommittedCsoIds = null,
        Func<int, Task>? onBatchPersisted = null)
    {
        // The change records are built before anything is written, so the objects, their values, the execution items
        // and the change records can be written together (#2909). The objects are readied first: the change records
        // record each reference value as the create writes it.
        _syncRepo.PrepareConnectedSystemObjectsForCreate(connectedSystemObjects, previouslyCommittedCsoIds);
        var changeTrackingEnabled = await GetCsoChangeTrackingEnabledAsync();
        _jim.ConnectedSystems.LinkCreateChangeRecords(connectedSystemObjects, rpeis, changeTrackingEnabled);

        var usedRawSql = await _syncRepo.CreateConnectedSystemObjectsWithHistoryAsync(connectedSystemObjects, rpeis, previouslyCommittedCsoIds);
        if (onBatchPersisted != null)
            await onBatchPersisted(connectedSystemObjects.Count);

        return usedRawSql;
    }

    public async Task UpdateConnectedSystemObjectsAsync(
        List<ConnectedSystemObject> connectedSystemObjects,
        List<ActivityRunProfileExecutionItem> rpeis)
    {
        // Snapshot pending attribute changes BEFORE LinkUpdateChangeRecords, which clears
        // PendingAttributeValueAdditions/Removals after building change history records.
        // The repository needs these lists to persist attribute value inserts/deletes.
        var pendingAdditions = connectedSystemObjects
            .SelectMany(cso => cso.PendingAttributeValueAdditions.Select(av =>
            {
                // Ensure new attribute values have generated IDs and resolved FKs for raw SQL
                // bulk insert. EF Core would auto-generate IDs and resolve navigation→FK mappings,
                // but raw SQL requires all values set explicitly.
                if (av.Id == Guid.Empty)
                    av.Id = TimeOrderedIds.New();
                if (av.AttributeId == 0 && av.Attribute != null)
                    av.AttributeId = av.Attribute.Id;
                return (CsoId: cso.Id, Value: av);
            }))
            .ToList();
        var pendingRemovals = connectedSystemObjects
            .SelectMany(cso => cso.PendingAttributeValueRemovals)
            .Where(av => av.Id != Guid.Empty)
            .Select(av => av.Id)
            .ToList();

        var changeTrackingEnabled = await GetCsoChangeTrackingEnabledAsync();
        _jim.ConnectedSystems.LinkUpdateChangeRecords(connectedSystemObjects, rpeis, changeTrackingEnabled);

        await _syncRepo.UpdateConnectedSystemObjectsAsync(connectedSystemObjects, pendingAdditions, pendingRemovals);
    }

    public async Task DeleteConnectedSystemObjectsAsync(
        List<ConnectedSystemObject> connectedSystemObjects,
        List<ActivityRunProfileExecutionItem> rpeis)
    {
        var changeTrackingEnabled = await GetCsoChangeTrackingEnabledAsync();
        using (Diagnostics.Diagnostics.Sync.StartSpan("CsoDeletionBuildChangeRecords")
            .SetTag("csoCount", connectedSystemObjects.Count)
            .SetTag("changeTrackingEnabled", changeTrackingEnabled))
        {
            _jim.ConnectedSystems.LinkDeleteChangeRecords(connectedSystemObjects, rpeis, changeTrackingEnabled);
        }

        // Each Deleted change record belongs to the execution item reporting the deletion, by a foreign key, so the
        // items are given their ids now (time-ordered, as the records' are) and their rows are written with the records.
        foreach (var rpei in rpeis)
        {
            if (rpei.ActivityId == Guid.Empty && rpei.Activity != null)
                rpei.ActivityId = rpei.Activity.Id;
            if (rpei.Id == Guid.Empty)
                rpei.Id = TimeOrderedIds.New();
            if (rpei.ConnectedSystemObjectChange != null)
                rpei.ConnectedSystemObjectChange.ActivityRunProfileExecutionItemId = rpei.Id;
        }

        // The deletions, their execution items and their Deleted change records in one transaction (#2807): a failure
        // between them must not leave objects gone with no record of their going. Only the items' own rows are written
        // here; the page's execution item flush writes the rest of each item later (the outcomes the Metaverse Object
        // deletion flush goes on to add to it among them), told these rows exist. A caller already holding a
        // transaction keeps it.
        await using var transaction = await _syncRepo.BeginTransactionAsync();

        await _syncRepo.DeleteConnectedSystemObjectsAsync(connectedSystemObjects);

        using (Diagnostics.Diagnostics.Sync.StartSpan("CsoDeletionPersistExecutionItems").SetTag("rpeiCount", rpeis.Count))
            await _syncRepo.InsertRpeiRowsAsync(rpeis);

        var deletionRecords = rpeis.Where(r => r.ConnectedSystemObjectChange != null).ToList();
        if (deletionRecords.Count > 0)
        {
            using (Diagnostics.Diagnostics.Sync.StartSpan("CsoDeletionPersistChangeRecords")
                .SetTag("recordCount", deletionRecords.Count)
                .SetTag("attributeChangeCount", deletionRecords.Sum(r => r.ConnectedSystemObjectChange!.AttributeChanges.Count))
                .SetTag("valueCount", deletionRecords.Sum(r => r.ConnectedSystemObjectChange!.AttributeChanges.Sum(a => a.ValueChanges.Count))))
            {
                await _syncRepo.PersistRpeiCsoChangesAsync(deletionRecords);
            }
        }

        if (transaction != null)
        {
            using (Diagnostics.Diagnostics.Sync.StartSpan("CsoDeletionCommit").SetTag("csoCount", connectedSystemObjects.Count))
                await transaction.CommitAsync();
        }
    }

    public async Task DeleteConnectedSystemObjectsQuietlyAsync(List<ConnectedSystemObject> connectedSystemObjects, Activity activity)
    {
        // Built before the deletion, which takes the objects' attribute values with it; persisted after, so a record
        // never describes an object that is still there.
        var changeTrackingEnabled = await GetCsoChangeTrackingEnabledAsync();
        List<ConnectedSystemObjectChange> deletionRecords;
        using (Diagnostics.Diagnostics.Sync.StartSpan("CsoDeletionBuildChangeRecords")
            .SetTag("csoCount", connectedSystemObjects.Count)
            .SetTag("changeTrackingEnabled", changeTrackingEnabled))
        {
            deletionRecords = _jim.ConnectedSystems.BuildQuietDeletionChangeRecords(connectedSystemObjects, activity, changeTrackingEnabled);
        }

        // The deletions and their records in one transaction (#2669): a failure between the two must not leave objects
        // gone with no record of their going. A caller already holding a transaction keeps it.
        await using var transaction = await _syncRepo.BeginTransactionAsync();

        await _syncRepo.DeleteConnectedSystemObjectsAsync(connectedSystemObjects);

        if (deletionRecords.Count > 0)
        {
            using (Diagnostics.Diagnostics.Sync.StartSpan("CsoDeletionPersistChangeRecords")
                .SetTag("recordCount", deletionRecords.Count)
                .SetTag("attributeChangeCount", deletionRecords.Sum(r => r.AttributeChanges.Count))
                .SetTag("valueCount", deletionRecords.Sum(r => r.AttributeChanges.Sum(a => a.ValueChanges.Count))))
            {
                await _syncRepo.PersistCsoChangesAsync(deletionRecords);
            }
        }

        if (transaction != null)
        {
            using (Diagnostics.Diagnostics.Sync.StartSpan("CsoDeletionCommit").SetTag("csoCount", connectedSystemObjects.Count))
                await transaction.CommitAsync();
        }
    }

    public async Task CreateProvisioningCsoChangeRecordsAsync(
        List<ConnectedSystemObject> provisioningCsos,
        Dictionary<Guid, ActivityRunProfileExecutionItem> mvoIdToRpei)
    {
        var changeTrackingEnabled = await GetCsoChangeTrackingEnabledAsync();
        if (!changeTrackingEnabled)
            return;

        // Provisioning CSOs don't have dedicated RPEIs; the originating RPEI references the
        // source CSO (the import CSO that triggered export evaluation), not the provisioning CSO.
        // Resolve the correct RPEI via MVO ID lookup and create change records directly.
        foreach (var cso in provisioningCsos)
        {
            if (cso.MetaverseObjectId.HasValue && mvoIdToRpei.TryGetValue(cso.MetaverseObjectId.Value, out var rpei))
                _jim.ConnectedSystems.CreateChangeRecordForCso(cso, rpei, changeTrackingEnabled);
        }
    }

    #endregion

    #region Scoping Evaluation

    public bool IsCsoInScopeForImportRule(ConnectedSystemObject cso, SyncRule importRule)
        => _scoping.IsCsoInScopeForImportRule(cso, importRule);

    public bool IsMvoInScopeForExportRule(MetaverseObject mvo, SyncRule exportRule, MetaverseObjectConnections? connections)
        => _scoping.IsMvoInScopeForExportRule(mvo, exportRule, connections: connections);

    #endregion

    #region Drift Detection

    public DriftDetectionResult EvaluateDrift(
        ConnectedSystemObject cso,
        MetaverseObject? mvo,
        List<SyncRule> exportRules,
        Dictionary<(int ConnectedSystemId, int MvoAttributeId), List<SyncRuleMapping>>? importMappingsByAttribute = null,
        AttributePriorityContext? priorityContext = null,
        UniqueValueResolveOptions? generatedValueAssignments = null,
        IReadOnlyCollection<DriftHeldReferenceAnswer>? heldReferenceAnswers = null,
        MetaverseObjectConnections? connections = null,
        IReadOnlyList<SyncRule>? coveringExportRules = null)
        => _drift.EvaluateDrift(cso, mvo, exportRules, importMappingsByAttribute, priorityContext, generatedValueAssignments, heldReferenceAnswers, connections,
            coveringExportRules);

    public Task<MetaverseObjectConnections?> ReadExportConnectionsAsync(IReadOnlyCollection<Guid> metaverseObjectIds, IEnumerable<SyncRule> exportRules)
        => _exportEval.ReadConnectionsAsync(metaverseObjectIds, exportRules);

    #endregion

    #region Export Evaluation

    public Task<ExportEvaluationCache> BuildExportEvaluationCacheAsync(
        List<SyncRule>? preloadedSyncRules = null)
        => _exportEval.BuildExportEvaluationCacheAsync(preloadedSyncRules);

    public Task RefreshExportEvaluationCacheForPageAsync(ExportEvaluationCache cache, IEnumerable<Guid> mvoIds)
        => _exportEval.RefreshExportEvaluationCacheForPageAsync(cache, mvoIds);

    public Task RefreshExportEvaluationCacheForEvaluationsAsync(
        ExportEvaluationCache cache,
        IReadOnlyCollection<(MetaverseObject Mvo, IReadOnlyCollection<MetaverseObjectAttributeValue> ChangedAttributes)> evaluations)
        => _exportEval.RefreshExportEvaluationCacheForEvaluationsAsync(cache, evaluations);

    public Task PrefetchExportMatchCandidatesForPageAsync(ExportEvaluationCache cache, IReadOnlyCollection<MetaverseObject> metaverseObjects)
        => _exportEval.PrefetchExportMatchCandidatesForPageAsync(cache, metaverseObjects);

    public Task<ExportEvaluationResult> EvaluateExportRulesWithNoNetChangeDetectionAsync(
        MetaverseObject mvo,
        List<MetaverseObjectAttributeValue> changedAttributes,
        ExportEvaluationCache cache,
        bool deferSave = false,
        HashSet<MetaverseObjectAttributeValue>? removedAttributes = null,
        List<PendingExport>? existingPendingExports = null)
        => _exportEval.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, changedAttributes, cache, deferSave, removedAttributes, existingPendingExports);

    public Task<List<PendingExport>> EvaluateOutOfScopeExportsAsync(
        MetaverseObject mvo,
        ExportEvaluationCache cache,
        ExportEvaluationWorkingSet? workingSet = null,
        List<PendingExport>? existingPendingExports = null)
        => _exportEval.EvaluateOutOfScopeExportsAsync(mvo, cache, workingSet, existingPendingExports);

    public Task<List<PendingExport>> EvaluateMvoDeletionAsync(MetaverseObject mvo, ExportEvaluationCache? exportEvaluationCache = null,
        ExportEvaluationWorkingSet? workingSet = null)
        => _exportEval.EvaluateMvoDeletionAsync(mvo, exportEvaluationCache, workingSet);

    public Task<List<PendingExport>> EvaluateMvoDeletionsAsync(IReadOnlyCollection<MetaverseObject> mvos, ExportEvaluationCache? exportEvaluationCache = null,
        ExportEvaluationWorkingSet? workingSet = null)
        => _exportEval.EvaluateMvoDeletionsAsync(mvos, exportEvaluationCache, workingSet);

    public Task<ReferenceRecallContext> CaptureReferenceRecallContextAsync(IReadOnlyCollection<Guid> deletionCandidateMvoIds)
        => _exportEval.CaptureReferenceRecallContextAsync(deletionCandidateMvoIds);

    public Task<ReferenceRecallResult> StageReferenceRecallExportsAsync(ReferenceRecallContext context, IReadOnlyCollection<Guid> deletedMvoIds,
        ExportEvaluationCache? recallCache = null)
        => _exportEval.StageReferenceRecallExportsAsync(context, deletedMvoIds, recallCache);

    #endregion

    #region Export Execution

    public Task<ExportExecutionResult> ExecuteExportsAsync(
        ConnectedSystem connectedSystem,
        IConnector connector,
        SyncRunMode runMode = SyncRunMode.PreviewAndSync)
        => _exportExec.ExecuteExportsAsync(connectedSystem, connector, runMode);

    public Task<ExportExecutionResult> ExecuteExportsAsync(
        ConnectedSystem connectedSystem,
        IConnector connector,
        SyncRunMode runMode,
        ExportExecutionOptions? options,
        CancellationToken cancellationToken,
        Func<ExportProgressInfo, Task>? progressCallback = null,
        Func<IConnector>? connectorFactory = null,
        Func<ISyncRepositoryScope>? repositoryFactory = null,
        Func<List<ProcessedExportItem>, ISyncRepository, Task>? batchCompletedCallback = null,
        JIM.Application.UniqueValues.UniqueValueReservationSet? uniqueValueReservations = null,
        Action<IReadOnlyList<string>>? containersCreated = null,
        Guid? activityId = null)
        => _exportExec.ExecuteExportsAsync(
            connectedSystem, connector, runMode, options, cancellationToken,
            progressCallback, connectorFactory, repositoryFactory, batchCompletedCallback, uniqueValueReservations, containersCreated,
            activityId);

    #endregion
}
