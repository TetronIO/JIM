// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;
using JIM.Models.Activities;
using JIM.Models.Activities.DTOs;
using JIM.Models.Core;
using JIM.Models.Exchange;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Models.Transactional.DTOs;
using JIM.Models.Utility;
using JIM.Models.Sync;

namespace JIM.Data.Repositories;

/// <summary>
/// The read-only repository facade behind the synchronisation preview path (#288, PRD requirement 8):
/// one of the defence-in-depth layers around the zero-side-effect guarantee. Reads delegate to the
/// wrapped repository; any member that would persist a change throws
/// <see cref="PreviewWriteAttemptedException"/>, so an orchestration bug that reaches for a write fails
/// loudly instead of committing. Change-tracker state operations (detach, clear, auto-detect toggling)
/// persist nothing and delegate, so reused read paths that tidy the tracker keep working. Generated
/// mechanically from <see cref="ISyncRepository"/>; a new interface member fails compilation here until
/// it is consciously classified, and the guard test suite sweeps the classification.
/// </summary>
public sealed class ReadOnlySyncRepositoryGuard(ISyncRepository inner) : ISyncRepository
{
    private readonly ISyncRepository _inner = inner;

    #region Reads and tracker-state operations (delegated)

    public Task<int> GetConnectedSystemObjectCountAsync(int connectedSystemId, int? partitionId = null)
        => _inner.GetConnectedSystemObjectCountAsync(connectedSystemId, partitionId);

    public Task<int> GetNonObsoleteConnectedSystemObjectCountAsync(int connectedSystemId, int? partitionId = null)
        => _inner.GetNonObsoleteConnectedSystemObjectCountAsync(connectedSystemId, partitionId);

    public Task<int> GetConnectedSystemObjectModifiedSinceCountAsync(int connectedSystemId, DateTime modifiedSince)
        => _inner.GetConnectedSystemObjectModifiedSinceCountAsync(connectedSystemId, modifiedSince);

    public Task<int> GetConnectedSystemObjectModifiedSinceOrOfTypesCountAsync(int connectedSystemId, DateTime modifiedSince, IReadOnlyCollection<int> objectTypeIds)
        => _inner.GetConnectedSystemObjectModifiedSinceOrOfTypesCountAsync(connectedSystemId, modifiedSince, objectTypeIds);

    public Task<IReadOnlySet<int>> GetConnectedSystemObjectTypeIdsAwaitingSynchronisationAsync(int connectedSystemId)
        => _inner.GetConnectedSystemObjectTypeIdsAwaitingSynchronisationAsync(connectedSystemId);

    public Task<IReadOnlyList<long>> GetConfigurationChangeSynchronisationIdsAwaitingAsync(int connectedSystemId)
        => _inner.GetConfigurationChangeSynchronisationIdsAwaitingAsync(connectedSystemId);

    public Task<PagedResultSet<ConnectedSystemObject>> GetConnectedSystemObjectsAsync(int connectedSystemId, int page, int pageSize, int? knownTotalCount = null, Guid? afterId = null, int? objectTypeId = null, DateTime? createdOnOrAfter = null, IReadOnlyCollection<Guid>? onlyIds = null)
        => _inner.GetConnectedSystemObjectsAsync(connectedSystemId, page, pageSize, knownTotalCount, afterId, objectTypeId, createdOnOrAfter, onlyIds);

    public Task<List<Guid>> GetConnectedSystemObjectIdsAsync(int connectedSystemId, int pageSize, Guid afterId, DateTime createdOnOrAfter)
        => _inner.GetConnectedSystemObjectIdsAsync(connectedSystemId, pageSize, afterId, createdOnOrAfter);

    public Task<IReadOnlySet<int>> GetConnectedSystemObjectTypeIdsInUseAsync(int connectedSystemId)
        => _inner.GetConnectedSystemObjectTypeIdsInUseAsync(connectedSystemId);

    public Task<Dictionary<int, IReadOnlySet<int>>> GetReferencedObjectTypeIdsAsync(IReadOnlyCollection<int> attributeIds)
        => _inner.GetReferencedObjectTypeIdsAsync(attributeIds);

    public Task<PagedResultSet<ConnectedSystemObject>> GetConnectedSystemObjectsModifiedSinceAsync(int connectedSystemId, DateTime modifiedSince, int page, int pageSize, int? knownTotalCount = null, Guid? afterId = null, int? objectTypeId = null, DateTime? createdOnOrAfter = null, SynchronisationValueLoadPlan? valueLoadPlan = null, IReadOnlyCollection<Guid>? onlyIds = null)
        => _inner.GetConnectedSystemObjectsModifiedSinceAsync(connectedSystemId, modifiedSince, page, pageSize, knownTotalCount, afterId, objectTypeId, createdOnOrAfter, valueLoadPlan, onlyIds);

    public Task<List<Guid>> GetConnectedSystemObjectIdsModifiedSinceAsync(int connectedSystemId, DateTime modifiedSince, int pageSize, Guid afterId, DateTime createdOnOrAfter)
        => _inner.GetConnectedSystemObjectIdsModifiedSinceAsync(connectedSystemId, modifiedSince, pageSize, afterId, createdOnOrAfter);

    public Task<List<(Guid Id, int ValueCount)>> GetConnectedSystemObjectValueCountsAsync(int connectedSystemId, int pageSize, Guid afterId, int? objectTypeId,
        DateTime? createdOnOrAfter, IReadOnlyCollection<Guid>? onlyIds, int valueCountCap)
        => _inner.GetConnectedSystemObjectValueCountsAsync(connectedSystemId, pageSize, afterId, objectTypeId, createdOnOrAfter, onlyIds, valueCountCap);

    public Task<List<(Guid Id, int ValueCount)>> GetConnectedSystemObjectValueCountsModifiedSinceAsync(int connectedSystemId, DateTime modifiedSince,
        int pageSize, Guid afterId, int? objectTypeId, DateTime? createdOnOrAfter, IReadOnlyCollection<Guid>? onlyIds, int valueCountCap,
        SynchronisationValueLoadPlan? valueLoadPlan = null, IReadOnlyCollection<Guid>? earlierCandidateIds = null)
        => _inner.GetConnectedSystemObjectValueCountsModifiedSinceAsync(connectedSystemId, modifiedSince, pageSize, afterId, objectTypeId, createdOnOrAfter,
            onlyIds, valueCountCap, valueLoadPlan, earlierCandidateIds);

    public Task<IReadOnlyDictionary<Guid, int>> GetConnectedSystemObjectValueCountsLoadedWholeOnPageAsync(IReadOnlyCollection<Guid> pageObjectIds,
        SynchronisationValueLoadPlan valueLoadPlan, int valueCountCap)
        => _inner.GetConnectedSystemObjectValueCountsLoadedWholeOnPageAsync(pageObjectIds, valueLoadPlan, valueCountCap);

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectAsync(int connectedSystemId, Guid csoId)
        => _inner.GetConnectedSystemObjectAsync(connectedSystemId, csoId);

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectWithAttributeValuesAsync(int connectedSystemId, Guid csoId)
        => _inner.GetConnectedSystemObjectWithAttributeValuesAsync(connectedSystemId, csoId);

    public Task<List<ConnectedSystemObjectExternalIdMatch?>> GetConnectedSystemObjectExternalIdMatchesAsync<T>(int connectedSystemId, int objectTypeId, int? partitionId,
        int attributeId, IReadOnlyList<T> attributeValues) where T : notnull
        => _inner.GetConnectedSystemObjectExternalIdMatchesAsync(connectedSystemId, objectTypeId, partitionId, attributeId, attributeValues);

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsForDeletionDetectionAsync(int connectedSystemId, IReadOnlyCollection<Guid> csoIds)
        => _inner.GetConnectedSystemObjectsForDeletionDetectionAsync(connectedSystemId, csoIds);

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectBySecondaryExternalIdAsync(int connectedSystemId, int objectTypeId, string secondaryExternalIdValue)
        => _inner.GetConnectedSystemObjectBySecondaryExternalIdAsync(connectedSystemId, objectTypeId, secondaryExternalIdValue);

    public Task<IReadOnlyList<(string Value, Guid ConnectedSystemObjectId, ConnectedSystemObjectStatus Status)>> GetConnectedSystemObjectsBySecondaryExternalIdValuesAsync(
        int connectedSystemId, int objectTypeId, int secondaryExternalIdAttributeId, IReadOnlyCollection<string> secondaryExternalIdValues)
        => _inner.GetConnectedSystemObjectsBySecondaryExternalIdValuesAsync(connectedSystemId, objectTypeId, secondaryExternalIdAttributeId, secondaryExternalIdValues);

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectBySecondaryExternalIdAnyTypeAsync(int connectedSystemId, string secondaryExternalIdValue)
        => _inner.GetConnectedSystemObjectBySecondaryExternalIdAnyTypeAsync(connectedSystemId, secondaryExternalIdValue);

    public Task<Dictionary<string, CsoImportStateLookupEntry>> GetAllCsoImportStateLookupAsync(int connectedSystemId)
        => _inner.GetAllCsoImportStateLookupAsync(connectedSystemId);

    public Task<Dictionary<string, CsoImportStateLookupEntry>> GetCsoImportStateLookupByExternalIdsAsync(int connectedSystemId, IReadOnlyCollection<CsoExternalIdProbe> probes)
        => _inner.GetCsoImportStateLookupByExternalIdsAsync(connectedSystemId, probes);

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsAsync(int connectedSystemId, IEnumerable<Guid> csoIds)
        => _inner.GetConnectedSystemObjectsByIdsAsync(connectedSystemId, csoIds);

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsAsync(int connectedSystemId, IEnumerable<Guid> csoIds,
        IReadOnlyCollection<int> excludedAttributeIds, IReadOnlyCollection<Guid> includedValueIds)
        => _inner.GetConnectedSystemObjectsByIdsAsync(connectedSystemId, csoIds, excludedAttributeIds, includedValueIds);

    public Task<List<HeldReferenceValueAnswer>> GetHeldReferenceValueAnswersAsync(IReadOnlyList<HeldReferenceValueQuestion> questions)
        => _inner.GetHeldReferenceValueAnswersAsync(questions);

    public Task<List<DriftHeldReferenceAnswer>> GetDriftHeldReferenceAnswersAsync(IReadOnlyList<DriftHeldReferenceQuestion> questions)
        => _inner.GetDriftHeldReferenceAnswersAsync(questions);

    public Task<HashSet<(Guid ConnectedSystemObjectId, int AttributeId)>> GetReferenceAttributesHeldAsImportedAsync(IReadOnlyList<HeldReferenceValueQuestion> questions)
        => _inner.GetReferenceAttributesHeldAsImportedAsync(questions);

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsNoTrackingAsync(int connectedSystemId, IEnumerable<Guid> csoIds)
        => _inner.GetConnectedSystemObjectsByIdsNoTrackingAsync(connectedSystemId, csoIds);

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsCoreByIdsNoTrackingAsync(int connectedSystemId, IEnumerable<Guid> csoIds,
        IReadOnlyCollection<int>? excludedAttributeIds = null)
        => _inner.GetConnectedSystemObjectsCoreByIdsNoTrackingAsync(connectedSystemId, csoIds, excludedAttributeIds);

    public Task<List<ProbedAttributeValues>> GetReconciliationProbeValuesAsync(IReadOnlyCollection<ReconciliationProbeQuestion> questions)
        => _inner.GetReconciliationProbeValuesAsync(questions);

    public Task<bool> DoesDatabaseFoldCaseLikeIdentifierKeyAsync()
        => _inner.DoesDatabaseFoldCaseLikeIdentifierKeyAsync();

    public Task<Dictionary<Guid, ConnectedSystemObjectDisplaySnapshot>> GetConnectedSystemObjectDisplaySnapshotsAsync(IReadOnlyCollection<Guid> csoIds)
        => _inner.GetConnectedSystemObjectDisplaySnapshotsAsync(csoIds);

    public Task<Dictionary<string, ConnectedSystemObject>> GetConnectedSystemObjectsByAttributeValuesAsync(int connectedSystemId, int attributeId, IEnumerable<string> attributeValues)
        => _inner.GetConnectedSystemObjectsByAttributeValuesAsync(connectedSystemId, attributeId, attributeValues);

    public Task<Dictionary<string, ConnectedSystemObject>> GetConnectedSystemObjectsBySecondaryExternalIdAnyTypeValuesAsync(int connectedSystemId, IEnumerable<string> secondaryExternalIdValues)
        => _inner.GetConnectedSystemObjectsBySecondaryExternalIdAnyTypeValuesAsync(connectedSystemId, secondaryExternalIdValues);

    public Task<Dictionary<string, Guid>> GetConnectedSystemObjectIdsByAttributeValuesAsync(int connectedSystemId, int attributeId, IEnumerable<string> attributeValues)
        => _inner.GetConnectedSystemObjectIdsByAttributeValuesAsync(connectedSystemId, attributeId, attributeValues);

    public Task<Dictionary<string, Guid>> GetConnectedSystemObjectIdsBySecondaryExternalIdAnyTypeValuesAsync(int connectedSystemId, IEnumerable<string> secondaryExternalIdValues)
        => _inner.GetConnectedSystemObjectIdsBySecondaryExternalIdAnyTypeValuesAsync(connectedSystemId, secondaryExternalIdValues);

    public Task<List<OutstandingReferenceValue>> GetOutstandingReferenceValuesAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => _inner.GetOutstandingReferenceValuesAsync(connectedSystemObjectIds);

    public Task<int> ApplyOutstandingReferenceResolutionsAsync(IReadOnlyList<OutstandingReferenceResolution> resolutions)
        => throw new PreviewWriteAttemptedException(nameof(ApplyOutstandingReferenceResolutionsAsync));

    public Task<int> ReopenReferencesToRetiredObjectsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds, IReadOnlyCollection<Guid> retiredConnectedSystemObjectIds,
        IReadOnlyCollection<Guid> executionItemIds)
        => throw new PreviewWriteAttemptedException(nameof(ReopenReferencesToRetiredObjectsAsync));

    public Task<List<int>> GetAllExternalIdAttributeValuesOfTypeIntAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
        => _inner.GetAllExternalIdAttributeValuesOfTypeIntAsync(connectedSystemId, objectTypeId, partitionId);

    public Task<List<string>> GetAllExternalIdAttributeValuesOfTypeStringAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
        => _inner.GetAllExternalIdAttributeValuesOfTypeStringAsync(connectedSystemId, objectTypeId, partitionId);

    public Task<List<Guid>> GetAllExternalIdAttributeValuesOfTypeGuidAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
        => _inner.GetAllExternalIdAttributeValuesOfTypeGuidAsync(connectedSystemId, objectTypeId, partitionId);

    public Task<List<long>> GetAllExternalIdAttributeValuesOfTypeLongAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
        => _inner.GetAllExternalIdAttributeValuesOfTypeLongAsync(connectedSystemId, objectTypeId, partitionId);

    public Task<List<decimal>> GetAllExternalIdAttributeValuesOfTypeDecimalAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
        => _inner.GetAllExternalIdAttributeValuesOfTypeDecimalAsync(connectedSystemId, objectTypeId, partitionId);

    public Task<List<PendingExport>> GetExportedCreatePendingExportsForPendingProvisioningCsosAsync(int connectedSystemId, int objectTypeId, int? partitionId = null, IReadOnlyCollection<Guid>? pendingExportIds = null)
        => _inner.GetExportedCreatePendingExportsForPendingProvisioningCsosAsync(connectedSystemId, objectTypeId, partitionId, pendingExportIds);

    public Task<List<PendingExportRetryCandidateSummary>> GetExportedCreatePendingExportRetryCandidateSummariesAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
        => _inner.GetExportedCreatePendingExportRetryCandidateSummariesAsync(connectedSystemId, objectTypeId, partitionId);

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsForReferenceResolutionAsync(IList<Guid> csoIds)
        => _inner.GetConnectedSystemObjectsForReferenceResolutionAsync(csoIds);

    public Task<Dictionary<Guid, string>> GetReferenceExternalIdsAsync(Guid csoId)
        => _inner.GetReferenceExternalIdsAsync(csoId);

    public Task<Dictionary<Guid, Dictionary<Guid, string>>> GetReferenceExternalIdsForCsosAsync(IReadOnlyCollection<Guid> csoIds,
        IReadOnlyCollection<int>? excludedAttributeIds = null)
        => _inner.GetReferenceExternalIdsForCsosAsync(csoIds, excludedAttributeIds);

    public Task<List<int>> GetJoinedConnectedSystemIdsByMetaverseObjectIdAsync(Guid metaverseObjectId)
        => _inner.GetJoinedConnectedSystemIdsByMetaverseObjectIdAsync(metaverseObjectId);

    public Task<int> GetConnectedSystemObjectCountByMvoAsync(int connectedSystemId, Guid metaverseObjectId)
        => _inner.GetConnectedSystemObjectCountByMvoAsync(connectedSystemId, metaverseObjectId);

    public Task<IReadOnlyList<Guid>> FindMetaverseObjectIdsByMatchValuesAsync(int metaverseObjectTypeId, int metaverseAttributeId, AttributeDataType valueType, IReadOnlyList<object> values, bool caseSensitive, int take)
        => _inner.FindMetaverseObjectIdsByMatchValuesAsync(metaverseObjectTypeId, metaverseAttributeId, valueType, values, caseSensitive, take);

    public Task<int> CountMetaverseObjectsByMatchValuesAsync(int metaverseObjectTypeId, int metaverseAttributeId, AttributeDataType valueType, IReadOnlyList<object> values, bool caseSensitive)
        => _inner.CountMetaverseObjectsByMatchValuesAsync(metaverseObjectTypeId, metaverseAttributeId, valueType, values, caseSensitive);

    public Task<MetaverseObject?> GetMetaverseObjectForJoinMatchAsync(Guid metaverseObjectId)
        => _inner.GetMetaverseObjectForJoinMatchAsync(metaverseObjectId);

    public Task<IReadOnlyList<(object Value, Guid MetaverseObjectId)>> FindMetaverseObjectIdsByEachMatchValueAsync(int metaverseObjectTypeId, int metaverseAttributeId, AttributeDataType valueType, IReadOnlyList<object> values, bool caseSensitive, int takePerValue)
        => _inner.FindMetaverseObjectIdsByEachMatchValueAsync(metaverseObjectTypeId, metaverseAttributeId, valueType, values, caseSensitive, takePerValue);

    public Task<IReadOnlyDictionary<Guid, MetaverseObject>> GetMetaverseObjectsForJoinMatchAsync(IReadOnlyCollection<Guid> metaverseObjectIds)
        => _inner.GetMetaverseObjectsForJoinMatchAsync(metaverseObjectIds);

    public Task<IReadOnlyDictionary<Guid, int>> GetConnectedSystemObjectCountsByMvoAsync(int connectedSystemId, IReadOnlyCollection<Guid> metaverseObjectIds)
        => _inner.GetConnectedSystemObjectCountsByMvoAsync(connectedSystemId, metaverseObjectIds);

    public Task<IReadOnlyList<(object Value, Guid ConnectedSystemObjectId, int MetaverseObjectTypeId)>> GetExportMatchJoinedObjectsAsync(int connectedSystemId, int connectedSystemObjectTypeId, string connectedSystemAttributeName, AttributeDataType dataType, bool caseSensitive, IReadOnlyCollection<object> values)
        => _inner.GetExportMatchJoinedObjectsAsync(connectedSystemId, connectedSystemObjectTypeId, connectedSystemAttributeName, dataType, caseSensitive, values);

    public IAsyncEnumerable<(Guid ConnectedSystemObjectId, IReadOnlyList<ConnectedSystemObjectAttributeValue> Values)> StreamConnectedSystemObjectValuesJoinedToOtherTypes(
        int connectedSystemId, int connectedSystemObjectTypeId, IReadOnlyCollection<int> attributeIds, int metaverseObjectTypeId)
        => _inner.StreamConnectedSystemObjectValuesJoinedToOtherTypes(connectedSystemId, connectedSystemObjectTypeId, attributeIds, metaverseObjectTypeId);

    public IAsyncEnumerable<(Guid ConnectedSystemObjectId, IReadOnlyList<ConnectedSystemObjectAttributeValue> Values)> StreamUnjoinedConnectedSystemObjectValues(
        int connectedSystemId, int connectedSystemObjectTypeId, IReadOnlyCollection<int> attributeIds)
        => _inner.StreamUnjoinedConnectedSystemObjectValues(connectedSystemId, connectedSystemObjectTypeId, attributeIds);

    public Task<IReadOnlyList<(object Value, Guid ConnectedSystemObjectId)>> GetExportMatchCandidateIdsAsync(int connectedSystemId, int connectedSystemObjectTypeId, string connectedSystemAttributeName, AttributeDataType dataType, bool caseSensitive, IReadOnlyCollection<object> values)
        => _inner.GetExportMatchCandidateIdsAsync(connectedSystemId, connectedSystemObjectTypeId, connectedSystemAttributeName, dataType, caseSensitive, values);

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectForExportMatchAsync(Guid connectedSystemObjectId)
        => _inner.GetConnectedSystemObjectForExportMatchAsync(connectedSystemObjectId);

    public Task<List<Guid>> GetMetaverseObjectIdsWithScopeReviewPendingAsync(int maxResults)
        => _inner.GetMetaverseObjectIdsWithScopeReviewPendingAsync(maxResults);

    public Task<List<MetaverseObject>> GetMetaverseObjectsByIdsNoTrackingAsync(IEnumerable<Guid> ids)
        => _inner.GetMetaverseObjectsByIdsNoTrackingAsync(ids);

    public Task<List<MetaverseObject>> GetMetaverseObjectsByIdsForUpdateAsync(IEnumerable<Guid> ids)
        => _inner.GetMetaverseObjectsByIdsForUpdateAsync(ids);

    public Task<List<Guid>> GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync(int syncRuleId)
        => _inner.GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync(syncRuleId);

    public Task<List<Guid>> GetMetaverseObjectIdsWithStrandedValuesContributedBySyncRuleAsync(int syncRuleId, int connectedSystemId)
        => _inner.GetMetaverseObjectIdsWithStrandedValuesContributedBySyncRuleAsync(syncRuleId, connectedSystemId);

    public Task<Dictionary<Guid, string?>> GetMetaverseObjectDisplayNamesAsync(IReadOnlyCollection<Guid> ids)
        => _inner.GetMetaverseObjectDisplayNamesAsync(ids);

    public Task<List<MvoReferenceRecallCandidate>> GetMetaverseObjectReferenceRecallCandidatesAsync(IReadOnlyCollection<Guid> referencedMetaverseObjectIds)
        => _inner.GetMetaverseObjectReferenceRecallCandidatesAsync(referencedMetaverseObjectIds);

    public Task<List<MetaverseObjectRecallSummary>> GetMetaverseObjectRecallSummariesAsync(IReadOnlyCollection<Guid> metaverseObjectIds, IReadOnlyCollection<int> scopingAttributeIds)
        => _inner.GetMetaverseObjectRecallSummariesAsync(metaverseObjectIds, scopingAttributeIds);

    public Task<List<ConnectedSystemObjectRecallTarget>> GetConnectedSystemObjectRecallTargetsAsync(IReadOnlyCollection<Guid> metaverseObjectIds, IReadOnlyCollection<int> targetConnectedSystemIds)
        => _inner.GetConnectedSystemObjectRecallTargetsAsync(metaverseObjectIds, targetConnectedSystemIds);

    public Task<List<CsoReferenceValueMatch>> GetCsoReferenceValueMatchesAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds, IReadOnlyCollection<int> connectedSystemAttributeIds, IReadOnlyCollection<Guid> deletedReferenceCsoIds, IReadOnlyCollection<string> referenceValues)
        => _inner.GetCsoReferenceValueMatchesAsync(connectedSystemObjectIds, connectedSystemAttributeIds, deletedReferenceCsoIds, referenceValues);

    public Task<List<PendingExport>> GetPendingExportsAsync(int connectedSystemId)
        => _inner.GetPendingExportsAsync(connectedSystemId);

    public Task<List<PendingExport>> GetPendingExportsWithUnresolvedReferencesAsync(int connectedSystemId)
        => _inner.GetPendingExportsWithUnresolvedReferencesAsync(connectedSystemId);

    public Task<List<PendingExport>> GetPendingExportsWithUnresolvedReferencesToAsync(int connectedSystemId, IReadOnlyCollection<Guid> metaverseObjectIds)
        => _inner.GetPendingExportsWithUnresolvedReferencesToAsync(connectedSystemId, metaverseObjectIds);

    public Task<List<PendingExport>> GetPendingExportsAwaitingRemovalOfReferencesToAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => _inner.GetPendingExportsAwaitingRemovalOfReferencesToAsync(connectedSystemId, connectedSystemObjectIds);

    public Task<int> GetPendingExportsCountAsync(int connectedSystemId)
        => _inner.GetPendingExportsCountAsync(connectedSystemId);

    public Task<Dictionary<int, SyncRuleInitialPassword>> GetInitialPasswordConfigurationsAsync(IReadOnlyCollection<int> syncRuleIds)
        => _inner.GetInitialPasswordConfigurationsAsync(syncRuleIds);

    public Task<ConnectedSystemPasswordPolicy?> GetDiscoveredPasswordPolicyAsync(int connectedSystemId)
        => _inner.GetDiscoveredPasswordPolicyAsync(connectedSystemId);

    public Task<List<PendingPasswordChange>> GetDuePasswordChangesAsync(int connectedSystemId, DateTime asOf, int maximum)
        => _inner.GetDuePasswordChangesAsync(connectedSystemId, asOf, maximum);

    public Task<List<int>> GetConnectedSystemIdsWithDuePasswordChangesAsync(DateTime asOf, TimeSpan claimLease)
        => _inner.GetConnectedSystemIdsWithDuePasswordChangesAsync(asOf, claimLease);

    public Task<DeliveryQueueOutlook> GetPasswordQueueDeliveryOutlookAsync(DateTime asOf, TimeSpan claimLease)
        => _inner.GetPasswordQueueDeliveryOutlookAsync(asOf, claimLease);

    public Task<List<PendingPasswordChange>> GetPasswordChangesByActivityAsync(Guid activityId)
        => _inner.GetPasswordChangesByActivityAsync(activityId);

    public Task<Dictionary<int, PasswordQueueAttention>> GetPasswordQueueAttentionAsync(IReadOnlyCollection<int> connectedSystemIds)
        => _inner.GetPasswordQueueAttentionAsync(connectedSystemIds);

    public Task<Dictionary<int, InitialPasswordAttention>> GetProvisionedPasswordAttentionBySyncRuleAsync(IReadOnlyCollection<int> syncRuleIds)
        => _inner.GetProvisionedPasswordAttentionBySyncRuleAsync(syncRuleIds);

    public Task<List<InitialPasswordRejection>> GetParkedProvisionedPasswordReasonsAsync(int syncRuleId)
        => _inner.GetParkedProvisionedPasswordReasonsAsync(syncRuleId);

    public Task<RangeResultSet<PendingPasswordChangeHeader>> GetPendingPasswordChangeHeadersAsync(
        PendingPasswordChangeFilter filter,
        int startIndex,
        int count,
        string sortBy,
        bool sortDescending,
        bool includeTotalCount)
        => _inner.GetPendingPasswordChangeHeadersAsync(filter, startIndex, count, sortBy, sortDescending, includeTotalCount);

    public Task<PasswordQueueSummary> GetPasswordQueueSummaryAsync(DateTime asOf)
        => _inner.GetPasswordQueueSummaryAsync(asOf);

    public Task<PendingExport?> GetPendingExportByConnectedSystemObjectIdAsync(Guid connectedSystemObjectId)
        => _inner.GetPendingExportByConnectedSystemObjectIdAsync(connectedSystemObjectId);

    public Task<PendingExport?> GetPendingExportLightweightByConnectedSystemObjectIdAsync(Guid connectedSystemObjectId)
        => _inner.GetPendingExportLightweightByConnectedSystemObjectIdAsync(connectedSystemObjectId);

    public Task<Dictionary<Guid, PendingExport>> GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(IEnumerable<Guid> connectedSystemObjectIds)
        => _inner.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(connectedSystemObjectIds);

    /// <inheritdoc />
    public Task<HashSet<Guid>> GetConnectedSystemObjectIdsWithPendingExportsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => _inner.GetConnectedSystemObjectIdsWithPendingExportsAsync(connectedSystemObjectIds);

    public Task<MetaverseObjectConnections> GetMetaverseObjectConnectionsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds,
        IReadOnlyCollection<int> connectedSystemObjectTypeIds)
        => _inner.GetMetaverseObjectConnectionsAsync(metaverseObjectIds, connectedSystemObjectTypeIds);

    public Task<Dictionary<Guid, HashSet<int>>> GetExportRuleCoveragesAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => _inner.GetExportRuleCoveragesAsync(connectedSystemObjectIds);

    public Task<DateTime?> GetExportRuleCoverageRecordedAsync(Guid connectedSystemObjectId, int syncRuleId)
        => _inner.GetExportRuleCoverageRecordedAsync(connectedSystemObjectId, syncRuleId);

    public Task<JIM.Models.Logic.DTOs.ExportRuleCoveredValueCounts> GetExportRuleCoveredValueCountsAsync(int syncRuleId, IReadOnlyCollection<int> attributeIds)
        => _inner.GetExportRuleCoveredValueCountsAsync(syncRuleId, attributeIds);

    public Task<int> GetExportRuleManagedObjectCountAsync(int syncRuleId)
        => _inner.GetExportRuleManagedObjectCountAsync(syncRuleId);

    public Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId)>> GetExportRuleCoveredAccountPageAsync(int syncRuleId, Guid afterId, int take)
        => _inner.GetExportRuleCoveredAccountPageAsync(syncRuleId, afterId, take);

    public Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId)>> GetExportRuleManagedAccountPageAsync(int syncRuleId, Guid afterId, int take)
        => _inner.GetExportRuleManagedAccountPageAsync(syncRuleId, afterId, take);

    public Task<JIM.Models.Logic.DTOs.ExportRuleCoveredValueCounts> GetExportRuleManagedValueCountsAsync(int syncRuleId, IReadOnlyCollection<int> attributeIds)
        => _inner.GetExportRuleManagedValueCountsAsync(syncRuleId, attributeIds);

    public Task<int> CountExportRuleHandOversAsync(int departingSyncRuleId, IReadOnlyCollection<int> candidateSyncRuleIds)
        => _inner.CountExportRuleHandOversAsync(departingSyncRuleId, candidateSyncRuleIds);

    public Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId, int SyncRuleId)>> GetExportRuleHandOverPageAsync(
        int departingSyncRuleId, IReadOnlyCollection<int> candidateSyncRuleIds, Guid afterId, int take)
        => _inner.GetExportRuleHandOverPageAsync(departingSyncRuleId, candidateSyncRuleIds, afterId, take);

    public Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId, int SyncRuleId)>> HandOverExportRuleManagedObjectsAsync(
        int departingSyncRuleId, IReadOnlyList<SyncRule> candidates)
        => throw new PreviewWriteAttemptedException(nameof(HandOverExportRuleManagedObjectsAsync));

    public Task AddExportRuleCoveragesAsync(IReadOnlyCollection<ExportRuleCoverage> coverages)
        => throw new PreviewWriteAttemptedException(nameof(AddExportRuleCoveragesAsync));

    public Task DeleteExportRuleCoveragesAsync(IReadOnlyCollection<(Guid ConnectedSystemObjectId, int SyncRuleId)> coverages)
        => throw new PreviewWriteAttemptedException(nameof(DeleteExportRuleCoveragesAsync));

    public Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId)>> GetJoinedConnectedSystemObjectPageAsync(
        int connectedSystemId, int connectedSystemObjectTypeId, Guid afterId, int take)
        => _inner.GetJoinedConnectedSystemObjectPageAsync(connectedSystemId, connectedSystemObjectTypeId, afterId, take);

    public Task<int> CountExportRulesAwaitingCoverageAsync()
        => _inner.CountExportRulesAwaitingCoverageAsync();

    public Task MarkSyncRuleCoverageRecordedAsync(int syncRuleId, DateTime recordedAt)
        => throw new PreviewWriteAttemptedException(nameof(MarkSyncRuleCoverageRecordedAsync));

    public Task<HashSet<Guid>> GetCsoIdsWithPendingExportsByConnectedSystemAsync(int connectedSystemId)
        => _inner.GetCsoIdsWithPendingExportsByConnectedSystemAsync(connectedSystemId);

    public Task<Dictionary<Guid, PendingExport>> GetPendingExportsLightweightByConnectedSystemIdAsync(int connectedSystemId, int? chunkSize = null)
        => _inner.GetPendingExportsLightweightByConnectedSystemIdAsync(connectedSystemId, chunkSize);

    public Task<List<CrossPageMergeRpei>> GetRpeisWithMvoChangeIdsForCrossPageMergeAsync(Guid activityId, IReadOnlyCollection<Guid> csoIds)
        => _inner.GetRpeisWithMvoChangeIdsForCrossPageMergeAsync(activityId, csoIds);

    public void DetachRpeisFromChangeTracker(List<ActivityRunProfileExecutionItem> rpeis)
        => _inner.DetachRpeisFromChangeTracker(rpeis);

    public Task<ActivityRpeiErrorCounts> GetActivityRpeiErrorCountsAsync(Guid activityId)
        => _inner.GetActivityRpeiErrorCountsAsync(activityId);

    public Task<List<SyncRule>> GetSyncRulesAsync(int connectedSystemId, bool includeDisabled, bool withChangeTracking = false)
        => _inner.GetSyncRulesAsync(connectedSystemId, includeDisabled, withChangeTracking);

    public Task<List<SyncRule>> GetAllSyncRulesAsync(bool withChangeTracking = false)
        => _inner.GetAllSyncRulesAsync(withChangeTracking);

    public Task<Dictionary<int, string>> GetSyncRuleNamesByIdsAsync(IReadOnlyCollection<int> syncRuleIds)
        => _inner.GetSyncRuleNamesByIdsAsync(syncRuleIds);

    public Task<ObjectMatchingRuleMode?> GetObjectMatchingRuleModeAsync(int connectedSystemId)
        => _inner.GetObjectMatchingRuleModeAsync(connectedSystemId);

    public Task<HashSet<int>> GetSyncRuleIdsWithInitialPasswordEnabledAsync(IReadOnlyCollection<int> syncRuleIds)
        => _inner.GetSyncRuleIdsWithInitialPasswordEnabledAsync(syncRuleIds);

    public Task<HashSet<Guid>> GetMetaverseObjectIdsOwedPasswordAsync(int connectedSystemId, IReadOnlyCollection<Guid> metaverseObjectIds)
        => _inner.GetMetaverseObjectIdsOwedPasswordAsync(connectedSystemId, metaverseObjectIds);

    public Task<HashSet<Guid>> GetConnectedSystemObjectIdsAwaitingInitialPasswordAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => _inner.GetConnectedSystemObjectIdsAwaitingInitialPasswordAsync(connectedSystemId, connectedSystemObjectIds);

    public Task<HashSet<Guid>> GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds,
        DateTime exportedAfter)
        => _inner.GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync(connectedSystemId, connectedSystemObjectIds, exportedAfter);

    public Task<List<ExportAwaitingConfirmationSummary>> GetExportAwaitingConfirmationSummariesAsync(int connectedSystemId, bool includeChangesAwaitingFirstJudgement,
        int? partitionId = null)
        => _inner.GetExportAwaitingConfirmationSummariesAsync(connectedSystemId, includeChangesAwaitingFirstJudgement, partitionId);

    public Task<Dictionary<Guid, Guid>> GetMetaverseObjectIdsByConnectedSystemObjectIdAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => _inner.GetMetaverseObjectIdsByConnectedSystemObjectIdAsync(connectedSystemObjectIds);

    public Task<HashSet<Guid>> GetConnectedSystemObjectIdsWithExchangeChangeAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => _inner.GetConnectedSystemObjectIdsWithExchangeChangeAsync(connectedSystemId, connectedSystemObjectIds);

    public Task<List<PendingExchangeChange>> GetExchangeChangesByActivityAsync(IReadOnlyCollection<Guid> activityIds)
        => _inner.GetExchangeChangesByActivityAsync(activityIds);

    public Task<PendingExchangeChange?> GetExchangeChangeForConnectedSystemObjectAsync(Guid connectedSystemObjectId)
        => _inner.GetExchangeChangeForConnectedSystemObjectAsync(connectedSystemObjectId);

    public Task<HashSet<Guid>> GetConnectedSystemObjectIdsWithReleasedExchangeHoldsAsync(int connectedSystemId)
        => _inner.GetConnectedSystemObjectIdsWithReleasedExchangeHoldsAsync(connectedSystemId);

    public Task<HashSet<Guid>> GetConnectedSystemObjectIdsWithQueuedExchangeHoldsAsync(int connectedSystemId)
        => _inner.GetConnectedSystemObjectIdsWithQueuedExchangeHoldsAsync(connectedSystemId);

    public Task<HashSet<Guid>> GetConnectedSystemObjectIdsAwaitingExchangeAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => _inner.GetConnectedSystemObjectIdsAwaitingExchangeAsync(connectedSystemId, connectedSystemObjectIds);

    public Task<List<int>> GetConnectedSystemIdsWithDueExchangeChangesAsync(DateTime asOf, TimeSpan claimLease)
        => _inner.GetConnectedSystemIdsWithDueExchangeChangesAsync(asOf, claimLease);

    public Task<DeliveryQueueOutlook> GetExchangeQueueDeliveryOutlookAsync(DateTime asOf, TimeSpan claimLease)
        => _inner.GetExchangeQueueDeliveryOutlookAsync(asOf, claimLease);

    public Task<List<ExchangeDeliveryObject>> GetExchangeDeliveryObjectsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => _inner.GetExchangeDeliveryObjectsAsync(connectedSystemObjectIds);

    public Task<RangeResultSet<PendingExchangeChangeHeader>> GetPendingExchangeChangeHeadersAsync(
        PendingExchangeChangeFilter filter,
        int startIndex,
        int count,
        string sortBy,
        bool sortDescending,
        bool includeTotalCount)
        => _inner.GetPendingExchangeChangeHeadersAsync(filter, startIndex, count, sortBy, sortDescending, includeTotalCount);

    public Task<ExchangeQueueSummary> GetExchangeQueueSummaryAsync(DateTime asOf)
        => _inner.GetExchangeQueueSummaryAsync(asOf);

    public Task<int> CountWaitingExchangeChangesAsync(int connectedSystemId)
        => _inner.CountWaitingExchangeChangesAsync(connectedSystemId);

    public Task<HashSet<int>> GetConnectedSystemIdsNotManagingExchangeRecipientsAsync(IReadOnlyCollection<int> connectedSystemIds)
        => _inner.GetConnectedSystemIdsNotManagingExchangeRecipientsAsync(connectedSystemIds);

    public Task<AccountEnablementFacts> GetAccountEnablementFactsAsync(int connectedSystemId, Guid pendingPasswordChangeId, Guid connectedSystemObjectId,
        DateTime exportsInFlightSince)
        => _inner.GetAccountEnablementFactsAsync(connectedSystemId, pendingPasswordChangeId, connectedSystemObjectId, exportsInFlightSince);

    public Task<List<InitialPasswordHoldSummary>> GetInitialPasswordHoldSummariesAsync(int connectedSystemId)
        => _inner.GetInitialPasswordHoldSummariesAsync(connectedSystemId);

    public Task<List<ConnectedSystemObjectType>> GetObjectTypesAsync(int connectedSystemId)
        => _inner.GetObjectTypesAsync(connectedSystemId);

    public Task<Dictionary<int, string>> GetConnectedSystemNamesAsync()
        => _inner.GetConnectedSystemNamesAsync();

    public Task<Dictionary<int, string>> GetConnectorDefinitionNamesAsync(IReadOnlyCollection<int> connectedSystemIds)
        => _inner.GetConnectorDefinitionNamesAsync(connectedSystemIds);

    public void ClearChangeTracker()
        => _inner.ClearChangeTracker();

    public void ClearChangeTrackerRetaining(params object[] retained)
        => _inner.ClearChangeTrackerRetaining(retained);

    public int GetChangeTrackerEntityCount()
        => _inner.GetChangeTrackerEntityCount();

    public void DetachSchemaEntitiesFromTracker()
        => _inner.DetachSchemaEntitiesFromTracker();

    public void SetAutoDetectChangesEnabled(bool enabled)
        => _inner.SetAutoDetectChangesEnabled(enabled);

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByMetaverseObjectIdAsync(Guid metaverseObjectId)
        => _inner.GetConnectedSystemObjectsByMetaverseObjectIdAsync(metaverseObjectId);

    public Task<Dictionary<Guid, List<ConnectedSystemObject>>> GetConnectedSystemObjectsByMetaverseObjectIdsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds, int excludeConnectedSystemId, int maxValuesPerMetaverseObject)
        => _inner.GetConnectedSystemObjectsByMetaverseObjectIdsAsync(metaverseObjectIds, excludeConnectedSystemId, maxValuesPerMetaverseObject);

    public Task<Dictionary<Guid, List<ConnectedSystemObject>>> GetConnectedSystemObjectsForMvoDeletionAsync(IReadOnlyCollection<Guid> metaverseObjectIds)
        => _inner.GetConnectedSystemObjectsForMvoDeletionAsync(metaverseObjectIds);

    public Task<Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>> GetConnectedSystemObjectsByTargetSystemsAsync(IEnumerable<int> targetConnectedSystemIds)
        => _inner.GetConnectedSystemObjectsByTargetSystemsAsync(targetConnectedSystemIds);

    public Task<Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>> GetConnectedSystemObjectsByMvoIdsAndTargetSystemsAsync(IEnumerable<Guid> mvoIds, IEnumerable<int> targetConnectedSystemIds)
        => _inner.GetConnectedSystemObjectsByMvoIdsAndTargetSystemsAsync(mvoIds, targetConnectedSystemIds);

    public Task<List<ConnectedSystemObjectAttributeValue>> GetCsoAttributeValuesByCsoIdsAsync(IEnumerable<Guid> csoIds)
        => _inner.GetCsoAttributeValuesByCsoIdsAsync(csoIds);

    public Task<List<ConnectedSystemObjectAttributeValue>> GetConnectedSystemObjectAttributeValuesAsync(
        IReadOnlyCollection<Guid> connectedSystemObjectIds, IReadOnlyCollection<int>? attributeIds)
        => _inner.GetConnectedSystemObjectAttributeValuesAsync(connectedSystemObjectIds, attributeIds);

    public Task<List<ConnectedSystemObjectAttributeValue>> GetCsoAttributeValuesForExportEvaluationAsync(
        IReadOnlyCollection<Guid> csoIds, IReadOnlyCollection<ExportEvaluationMemberQuestion> memberQuestions)
        => _inner.GetCsoAttributeValuesForExportEvaluationAsync(csoIds, memberQuestions);

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectByMetaverseObjectIdAsync(Guid metaverseObjectId, int connectedSystemId)
        => _inner.GetConnectedSystemObjectByMetaverseObjectIdAsync(metaverseObjectId, connectedSystemId);

    public Task<Dictionary<Guid, string>> GetReferenceDisplayIdentifiersByMetaverseObjectIdsAsync(IReadOnlyCollection<Guid> metaverseObjectIds, int connectedSystemId)
        => _inner.GetReferenceDisplayIdentifiersByMetaverseObjectIdsAsync(metaverseObjectIds, connectedSystemId);

    public Task<Dictionary<Guid, ReferenceAnchorSummary>> GetReferenceAnchorsByMetaverseObjectIdsAsync(IReadOnlyCollection<Guid> metaverseObjectIds, int connectedSystemId)
        => _inner.GetReferenceAnchorsByMetaverseObjectIdsAsync(metaverseObjectIds, connectedSystemId);

    public Task<ConnectedSystemObjectTypeAttribute?> GetAttributeAsync(int id)
        => _inner.GetAttributeAsync(id);

    public Task<Dictionary<int, ConnectedSystemObjectTypeAttribute>> GetAttributesByIdsAsync(IEnumerable<int> ids)
        => _inner.GetAttributesByIdsAsync(ids);

    public Task<int> GetExecutableExportCountAsync(int connectedSystemId)
        => _inner.GetExecutableExportCountAsync(connectedSystemId);

    public Task<Dictionary<PendingExportChangeType, int>> GetExecutableExportCountsByChangeTypeAsync(int connectedSystemId)
        => _inner.GetExecutableExportCountsByChangeTypeAsync(connectedSystemId);

    public Task<List<PendingExport>> GetExecutableExportsAsync(int connectedSystemId)
        => _inner.GetExecutableExportsAsync(connectedSystemId);

    public Task<List<ExecutableExportSummary>> GetExecutableExportBatchSummaryAsync(int connectedSystemId, int take, DateTime? afterCreatedAt, Guid? afterId,
        IReadOnlyCollection<PendingExportChangeType>? excludedChangeTypes = null)
        => _inner.GetExecutableExportBatchSummaryAsync(connectedSystemId, take, afterCreatedAt, afterId, excludedChangeTypes);

    public Task<List<Guid>> GetRemainingDeferredExportIdsAsync(int connectedSystemId, DateTime? afterCreatedAt, Guid? afterId)
        => _inner.GetRemainingDeferredExportIdsAsync(connectedSystemId, afterCreatedAt, afterId);

    public Task<DeferredExportOrderingSummary> GetDeferredExportOrderingSummaryAsync(int connectedSystemId, IReadOnlyCollection<Guid> pendingExportIds)
        => _inner.GetDeferredExportOrderingSummaryAsync(connectedSystemId, pendingExportIds);

    public Task<bool> AnyExecutableNonDeferredExportsAfterAsync(int connectedSystemId, DateTime? afterCreatedAt, Guid? afterId)
        => _inner.AnyExecutableNonDeferredExportsAfterAsync(connectedSystemId, afterCreatedAt, afterId);

    public Task<List<PendingExport>> GetPendingExportsByIdsAsync(IReadOnlyCollection<Guid> pendingExportIds)
        => _inner.GetPendingExportsByIdsAsync(pendingExportIds);

    /// <summary>
    /// The rollback-only transaction is itself a preview backstop, so the guard hands it through.
    /// </summary>
    public Task<IAsyncDisposable?> BeginRollbackOnlyTransactionAsync()
        => _inner.BeginRollbackOnlyTransactionAsync();

    /// <summary>
    /// The isolated repository is guarded too, so a walk moved onto it keeps the guard's guarantee.
    /// </summary>
    public ISyncRepositoryScope OpenIsolatedScope()
    {
        var isolated = _inner.OpenIsolatedScope();
        return new SyncRepositoryScope(new ReadOnlySyncRepositoryGuard(isolated.Repository), isolated);
    }

    public Task<Dictionary<int, string>> GetMetaverseAttributeNamesAsync()
        => _inner.GetMetaverseAttributeNamesAsync();

    public Task<HashSet<string>> GetMetaverseAttributeValuesInUseAsync(int metaverseAttributeId, IReadOnlyCollection<string> normalisedValues, Guid? excludingMetaverseObjectId)
        => _inner.GetMetaverseAttributeValuesInUseAsync(metaverseAttributeId, normalisedValues, excludingMetaverseObjectId);

    public Task<HashSet<string>> GetConnectedSystemAttributeValuesInUseAsync(int connectedSystemObjectTypeAttributeId, IReadOnlyCollection<string> normalisedValues, Guid? excludingConnectedSystemObjectId)
        => _inner.GetConnectedSystemAttributeValuesInUseAsync(connectedSystemObjectTypeAttributeId, normalisedValues, excludingConnectedSystemObjectId);

    /// <inheritdoc />
    public Task<IReadOnlyList<ConnectorSpaceValueHolder>> GetConnectedSystemAttributeValueHoldersAsync(int connectedSystemObjectTypeAttributeId, IReadOnlyCollection<string> normalisedValues)
        => _inner.GetConnectedSystemAttributeValueHoldersAsync(connectedSystemObjectTypeAttributeId, normalisedValues);

    public Task<IReadOnlyList<string>> GetConnectedSystemAttributeSampleValuesAsync(int connectedSystemObjectTypeAttributeId, int maximumCount)
        => _inner.GetConnectedSystemAttributeSampleValuesAsync(connectedSystemObjectTypeAttributeId, maximumCount);

    /// <inheritdoc />
    public Task<IReadOnlyList<ConnectorSpaceValueHolder>> GetConnectedSystemAttributeNumberHoldersAsync(int connectedSystemObjectTypeAttributeId, IReadOnlyCollection<long> values)
        => _inner.GetConnectedSystemAttributeNumberHoldersAsync(connectedSystemObjectTypeAttributeId, values);

    public Task<HashSet<long>> GetMetaverseAttributeNumbersInUseAsync(int metaverseAttributeId, IReadOnlyCollection<long> values, Guid? excludingMetaverseObjectId)
        => _inner.GetMetaverseAttributeNumbersInUseAsync(metaverseAttributeId, values, excludingMetaverseObjectId);

    public Task<HashSet<long>> GetConnectedSystemAttributeNumbersInUseAsync(int connectedSystemObjectTypeAttributeId, IReadOnlyCollection<long> values, Guid? excludingConnectedSystemObjectId)
        => _inner.GetConnectedSystemAttributeNumbersInUseAsync(connectedSystemObjectTypeAttributeId, values, excludingConnectedSystemObjectId);

    public Task<HashSet<string>> GetGeneratedValueAssignmentValuesInUseAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, IReadOnlyCollection<string> normalisedValues, Guid? excludingObjectId)
        => _inner.GetGeneratedValueAssignmentValuesInUseAsync(metaverseAttributeId, connectedSystemObjectTypeAttributeId, normalisedValues, excludingObjectId);

    public Task<GeneratedValueAssignment?> GetGeneratedValueAssignmentAsync(Guid metaverseObjectId, int metaverseAttributeId)
        => _inner.GetGeneratedValueAssignmentAsync(metaverseObjectId, metaverseAttributeId);

    public Task<GeneratedValueAssignment?> GetGeneratedValueAssignmentForConnectedSystemObjectAsync(Guid connectedSystemObjectId, int connectedSystemObjectTypeAttributeId)
        => _inner.GetGeneratedValueAssignmentForConnectedSystemObjectAsync(connectedSystemObjectId, connectedSystemObjectTypeAttributeId);

    public Task<List<GeneratedValueAssignment>> GetGeneratedValueAssignmentsForMetaverseObjectsAsync(IReadOnlyCollection<Guid> metaverseObjectIds)
        => _inner.GetGeneratedValueAssignmentsForMetaverseObjectsAsync(metaverseObjectIds);

    public Task<List<GeneratedValueAssignment>> GetGeneratedValueAssignmentsForConnectedSystemObjectsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => _inner.GetGeneratedValueAssignmentsForConnectedSystemObjectsAsync(connectedSystemObjectIds);

    public Task<List<GeneratedValueAssignment>> GetGeneratedValueAssignmentsForGenerationAsync(int syncRuleMappingGenerationId)
        => _inner.GetGeneratedValueAssignmentsForGenerationAsync(syncRuleMappingGenerationId);

    public Task<GeneratedValueSequence?> GetGeneratedValueSequenceAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId)
        => _inner.GetGeneratedValueSequenceAsync(metaverseAttributeId, connectedSystemObjectTypeAttributeId);

    public Task<int> CountMetaverseObjectsAwaitingGeneratedValueAsync(int metaverseObjectTypeId, int connectedSystemId, int metaverseAttributeId)
        => _inner.CountMetaverseObjectsAwaitingGeneratedValueAsync(metaverseObjectTypeId, connectedSystemId, metaverseAttributeId);

    public Task<List<GeneratedValueAssignmentHeader>> GetGeneratedValueAssignmentHeadersForMetaverseObjectAsync(Guid metaverseObjectId)
        => _inner.GetGeneratedValueAssignmentHeadersForMetaverseObjectAsync(metaverseObjectId);

    public Task<GeneratedValueAssignment?> GetGeneratedValueAssignmentByIdAsync(Guid assignmentId)
        => _inner.GetGeneratedValueAssignmentByIdAsync(assignmentId);

    public Task<RangeResultSet<GeneratedValueDecisionHeader>> GetGeneratedValueDecisionHeadersAsync(GeneratedValueDecisionQuery query, int offset, int count, bool includeTotalCount)
        => _inner.GetGeneratedValueDecisionHeadersAsync(query, offset, count, includeTotalCount);

    public Task<List<Guid>> GetGeneratedValueDecisionIdsAsync(GeneratedValueDecisionQuery query)
        => _inner.GetGeneratedValueDecisionIdsAsync(query);

    public Task<List<GeneratedValueDecisionCount>> GetGeneratedValueDecisionCountsAsync(DateTime correctedSince)
        => _inner.GetGeneratedValueDecisionCountsAsync(correctedSince);

    public Task<List<GeneratedValueRevisionPending>> GetGeneratedValueRevisionsPendingAsync(int maxResults)
        => _inner.GetGeneratedValueRevisionsPendingAsync(maxResults);

    public Task<bool> AnyGeneratedValueRevisionsPendingAsync()
        => _inner.AnyGeneratedValueRevisionsPendingAsync();

    public Task<bool> HasGeneratedValueRevisionPendingAsync(Guid metaverseObjectId, int metaverseAttributeId)
        => _inner.HasGeneratedValueRevisionPendingAsync(metaverseObjectId, metaverseAttributeId);

    public Task<HashSet<string>> GetRetiredGeneratedValuesInUseAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, IReadOnlyCollection<string> normalisedValues)
        => _inner.GetRetiredGeneratedValuesInUseAsync(metaverseAttributeId, connectedSystemObjectTypeAttributeId, normalisedValues);

    public Task<List<RetiredGeneratedValueCount>> GetRetiredGeneratedValueCountsAsync(IReadOnlyCollection<int> metaverseAttributeIds, IReadOnlyCollection<int> connectedSystemObjectTypeAttributeIds)
        => _inner.GetRetiredGeneratedValueCountsAsync(metaverseAttributeIds, connectedSystemObjectTypeAttributeIds);

    public Task<(List<RetiredGeneratedValueHeader> Items, int? TotalCount)> GetRetiredGeneratedValueHeadersRangeAsync(
        int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, string? search, int offset, int count, bool includeTotalCount)
        => _inner.GetRetiredGeneratedValueHeadersRangeAsync(metaverseAttributeId, connectedSystemObjectTypeAttributeId, search, offset, count, includeTotalCount);

    public Task<List<RetiredGeneratedValueHeader>> GetRetiredGeneratedValueHeadersForObjectAsync(Guid fromObjectId)
        => _inner.GetRetiredGeneratedValueHeadersForObjectAsync(fromObjectId);

    public Task<long?> GetHighestNumericValueForAttributeAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId)
        => _inner.GetHighestNumericValueForAttributeAsync(metaverseAttributeId, connectedSystemObjectTypeAttributeId);

    public Task<SequenceHeldRun> GetSequenceHeldRunAsync(SequenceSkipQuery query)
        => _inner.GetSequenceHeldRunAsync(query);

    #endregion

    #region Writes (always throw)

    public Task<DateTime> MarkImportIncompleteAsync(int connectedSystemId, DateTime startedWritingAt)
        => throw new PreviewWriteAttemptedException(nameof(MarkImportIncompleteAsync));

    public Task ClearImportIncompleteAsync(int connectedSystemId)
        => throw new PreviewWriteAttemptedException(nameof(ClearImportIncompleteAsync));

    public Task SetLastSyncCompletedAtAsync(int connectedSystemId, DateTime completedAt)
        => throw new PreviewWriteAttemptedException(nameof(SetLastSyncCompletedAtAsync));

    public Task StampImportStateAsync(IReadOnlyCollection<(Guid CsoId, Guid? Hash, Guid? Fingerprint)> stamps)
        => throw new PreviewWriteAttemptedException(nameof(StampImportStateAsync));

    public Task CreateConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects, HashSet<Guid>? previouslyCommittedCsoIds = null)
        => throw new PreviewWriteAttemptedException(nameof(CreateConnectedSystemObjectsAsync));

    public void PrepareConnectedSystemObjectsForCreate(List<ConnectedSystemObject> connectedSystemObjects, HashSet<Guid>? previouslyCommittedCsoIds = null)
        => _inner.PrepareConnectedSystemObjectsForCreate(connectedSystemObjects, previouslyCommittedCsoIds);

    public Task<bool> CreateConnectedSystemObjectsWithHistoryAsync(List<ConnectedSystemObject> connectedSystemObjects,
        List<ActivityRunProfileExecutionItem> rpeis, HashSet<Guid>? previouslyCommittedCsoIds = null)
        => throw new PreviewWriteAttemptedException(nameof(CreateConnectedSystemObjectsWithHistoryAsync));

    public Task UpdateConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects, List<(Guid CsoId, ConnectedSystemObjectAttributeValue Value)>? pendingAdditions = null, List<Guid>? pendingRemovalIds = null)
        => throw new PreviewWriteAttemptedException(nameof(UpdateConnectedSystemObjectsAsync));

    public Task<int> UpdateConnectedSystemObjectJoinStatesAsync(List<ConnectedSystemObject> connectedSystemObjects,
        IReadOnlyDictionary<Guid, uint>? synchronisationPendingSeenRowVersions = null)
        => throw new PreviewWriteAttemptedException(nameof(UpdateConnectedSystemObjectJoinStatesAsync));

    public Task ClearConnectedSystemObjectScopeReviewPendingAsync(IReadOnlyCollection<Guid> ids)
        => throw new PreviewWriteAttemptedException(nameof(ClearConnectedSystemObjectScopeReviewPendingAsync));

    public Task<int> MarkConnectedSystemObjectsDerivedInputChangePendingAsync(IReadOnlyCollection<DerivedInputChangeMark> marks)
        => throw new PreviewWriteAttemptedException(nameof(MarkConnectedSystemObjectsDerivedInputChangePendingAsync));

    public Task<int> MarkConnectedSystemObjectsSynchronisationPendingAsync(IReadOnlyCollection<SynchronisationPendingMark> marks)
        => throw new PreviewWriteAttemptedException(nameof(MarkConnectedSystemObjectsSynchronisationPendingAsync));

    public Task<int> MarkSharedMatchPartnersSynchronisationPendingAsync(int connectedSystemId, DateTime modifiedSince)
        => throw new PreviewWriteAttemptedException(nameof(MarkSharedMatchPartnersSynchronisationPendingAsync));

    public Task UpdateConnectedSystemObjectDisabledByJimAsync(IReadOnlyDictionary<Guid, DateTime?> records)
        => throw new PreviewWriteAttemptedException(nameof(UpdateConnectedSystemObjectDisabledByJimAsync));

    public Task UpdateConnectedSystemObjectSharedMatchesAsync(IReadOnlyDictionary<Guid, Guid?> records)
        => throw new PreviewWriteAttemptedException(nameof(UpdateConnectedSystemObjectSharedMatchesAsync));

    public Task<ConnectedSystemObjectMarkClearResult> ClearConnectedSystemObjectMarksAsync(IReadOnlyCollection<ConnectedSystemObjectMarkClear> clears)
        => throw new PreviewWriteAttemptedException(nameof(ClearConnectedSystemObjectMarksAsync));

    public Task UpdateConnectedSystemObjectsWithNewAttributeValuesAsync(List<(ConnectedSystemObject cso, List<ConnectedSystemObjectAttributeValue> newAttributeValues)> updates,
        IReadOnlyCollection<Guid>? supersededValueIds = null)
        => throw new PreviewWriteAttemptedException(nameof(UpdateConnectedSystemObjectsWithNewAttributeValuesAsync));

    public Task<int> UpdateConnectedSystemObjectPartitionsAsync(IReadOnlyCollection<(Guid ConnectedSystemObjectId, int PartitionId)> placements)
        => throw new PreviewWriteAttemptedException(nameof(UpdateConnectedSystemObjectPartitionsAsync));

    public Task ApplyExportedAttributeValuesAsync(List<ConnectedSystemObjectAttributeValue> additions, List<Guid> removalValueIds, IReadOnlyCollection<Guid> affectedCsoIds)
        => throw new PreviewWriteAttemptedException(nameof(ApplyExportedAttributeValuesAsync));

    public Task DeleteConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects)
        => throw new PreviewWriteAttemptedException(nameof(DeleteConnectedSystemObjectsAsync));

    public Task<int> FixupCrossBatchReferenceIdsAsync(int connectedSystemId, int? batchSize = null)
        => throw new PreviewWriteAttemptedException(nameof(FixupCrossBatchReferenceIdsAsync));

    public Task<int> FixupCrossBatchChangeRecordReferenceIdsAsync(int connectedSystemId, int? batchSize = null)
        => throw new PreviewWriteAttemptedException(nameof(FixupCrossBatchChangeRecordReferenceIdsAsync));

    public Task<int> FixupMvoReferenceValueIdsAsync(IReadOnlyList<(Guid MvoId, int AttributeId, Guid TargetMvoId)> fixups)
        => throw new PreviewWriteAttemptedException(nameof(FixupMvoReferenceValueIdsAsync));

    public Task<bool> ClearMetaverseObjectScopeReviewPendingAsync(IReadOnlyDictionary<Guid, uint> seenRowVersions, DateTime? exportRulesReadWatermark)
        => throw new PreviewWriteAttemptedException(nameof(ClearMetaverseObjectScopeReviewPendingAsync));

    public Task<int> ClearMetaverseObjectScopeReviewPendingForUncoveredTypesAsync(IReadOnlyCollection<int> coveredMetaverseObjectTypeIds, DateTime? exportRulesReadWatermark)
        => throw new PreviewWriteAttemptedException(nameof(ClearMetaverseObjectScopeReviewPendingForUncoveredTypesAsync));

    public Task<int> FlagMetaverseObjectsOfTypeForScopeReviewAsync(int metaverseObjectTypeId)
        => throw new PreviewWriteAttemptedException(nameof(FlagMetaverseObjectsOfTypeForScopeReviewAsync));

    public Task<int> FlagMetaverseObjectsForScopeReviewAsync(IReadOnlyCollection<Guid> ids)
        => throw new PreviewWriteAttemptedException(nameof(FlagMetaverseObjectsForScopeReviewAsync));

    public Task CreateMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects)
        => throw new PreviewWriteAttemptedException(nameof(CreateMetaverseObjectsAsync));

    public Task CreateUnpublishedMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects, Guid activityId)
        => throw new PreviewWriteAttemptedException(nameof(CreateUnpublishedMetaverseObjectsAsync));

    public Task PublishMetaverseObjectsAsync(IReadOnlyCollection<Guid> metaverseObjectIds)
        => throw new PreviewWriteAttemptedException(nameof(PublishMetaverseObjectsAsync));

    public Task<UnpublishedMetaverseObjectRemoval> RemoveUnpublishedMetaverseObjectsAsync(IReadOnlyCollection<Guid>? metaverseObjectIds = null)
        => throw new PreviewWriteAttemptedException(nameof(RemoveUnpublishedMetaverseObjectsAsync));

    public Task UpdateMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects)
        => throw new PreviewWriteAttemptedException(nameof(UpdateMetaverseObjectsAsync));

    public Task SetMetaverseObjectLastConnectorDisconnectedDateAsync(Guid metaverseObjectId, DateTime lastConnectorDisconnectedDate)
        => throw new PreviewWriteAttemptedException(nameof(SetMetaverseObjectLastConnectorDisconnectedDateAsync));

    public Task<IReadOnlyList<GeneratedValueRetirement>> DeleteMetaverseObjectAsync(MetaverseObject metaverseObject)
        => throw new PreviewWriteAttemptedException(nameof(DeleteMetaverseObjectAsync));

    public Task<IReadOnlyList<GeneratedValueRetirement>> DeleteMetaverseObjectsAsync(IReadOnlyCollection<MetaverseObject> metaverseObjects)
        => throw new PreviewWriteAttemptedException(nameof(DeleteMetaverseObjectsAsync));

    public Task DeleteMetaverseObjectAttributeValuesByIdsAsync(IReadOnlyList<Guid> attributeValueIds)
        => throw new PreviewWriteAttemptedException(nameof(DeleteMetaverseObjectAttributeValuesByIdsAsync));

    public Task CreatePendingExportsAsync(IEnumerable<PendingExport> pendingExports)
        => throw new PreviewWriteAttemptedException(nameof(CreatePendingExportsAsync));


    public Task<List<PendingPasswordChange>> QueuePasswordChangesAsync(IEnumerable<PendingPasswordChange> changes)
        => throw new PreviewWriteAttemptedException(nameof(QueuePasswordChangesAsync));

    public Task<List<ProvisionedPasswordStagingOutcome>> StageProvisionedPasswordChangesAsync(IReadOnlyCollection<PendingPasswordChange> changes)
        => throw new PreviewWriteAttemptedException(nameof(StageProvisionedPasswordChangesAsync));

    public Task<int> MarkOwedInitialPasswordsAsSetByAttributeFlowAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => throw new PreviewWriteAttemptedException(nameof(MarkOwedInitialPasswordsAsSetByAttributeFlowAsync));

    public Task<List<ExchangeChangeStagingOutcome>> StageExchangeChangesAsync(IReadOnlyCollection<PendingExchangeChange> changes)
        => throw new PreviewWriteAttemptedException(nameof(StageExchangeChangesAsync));

    public Task<List<PendingExchangeChange>> ClaimDueExchangeChangesAsync(int connectedSystemId, string claimedBy, DateTime asOf, TimeSpan lease, int maximum)
        => throw new PreviewWriteAttemptedException(nameof(ClaimDueExchangeChangesAsync));

    public Task<int> ReleaseExchangeChangeClaimsAsync(IEnumerable<Guid> ids, string claimedBy)
        => throw new PreviewWriteAttemptedException(nameof(ReleaseExchangeChangeClaimsAsync));

    public Task<List<RetriedExchangeChange>> RetryExchangeChangesAsync(PendingExchangeChangeFilter filter)
        => throw new PreviewWriteAttemptedException(nameof(RetryExchangeChangesAsync));

    public Task RecordExchangeChangeAttemptsAsync(IEnumerable<PendingExchangeChange> changes, string claimedBy)
        => throw new PreviewWriteAttemptedException(nameof(RecordExchangeChangeAttemptsAsync));

    public Task<int> DeleteExchangeChangesAsync(IEnumerable<Guid> ids, string claimedBy)
        => throw new PreviewWriteAttemptedException(nameof(DeleteExchangeChangesAsync));

    public Task<int> DeleteTerminalExchangeChangesAsync(DateTime olderThan, int maxRecords)
        => throw new PreviewWriteAttemptedException(nameof(DeleteTerminalExchangeChangesAsync));

    public Task CreateActivitiesAsync(IReadOnlyCollection<Activity> activities)
        => throw new PreviewWriteAttemptedException(nameof(CreateActivitiesAsync));

    public Task<List<PendingPasswordChange>> ClaimDuePasswordChangesAsync(int connectedSystemId, string claimedBy, DateTime asOf, TimeSpan lease, int maximum, bool excludePropagated)
        => throw new PreviewWriteAttemptedException(nameof(ClaimDuePasswordChangesAsync));

    public Task<int> ReleasePasswordChangeClaimsAsync(IEnumerable<Guid> ids)
        => throw new PreviewWriteAttemptedException(nameof(ReleasePasswordChangeClaimsAsync));

    public Task RecordPasswordChangeAttemptsAsync(IEnumerable<PendingPasswordChange> changes)
        => throw new PreviewWriteAttemptedException(nameof(RecordPasswordChangeAttemptsAsync));

    public Task DeletePasswordChangesAsync(IEnumerable<Guid> ids)
        => throw new PreviewWriteAttemptedException(nameof(DeletePasswordChangesAsync));

    public Task<int> ExpirePasswordChangesAsync(int connectedSystemId, DateTime asOf, bool excludePropagated)
        => throw new PreviewWriteAttemptedException(nameof(ExpirePasswordChangesAsync));

    public Task<int> ReleasePasswordChangesForDeliveryAsync(int connectedSystemId)
        => throw new PreviewWriteAttemptedException(nameof(ReleasePasswordChangesForDeliveryAsync));

    public Task<int> ReleaseParkedProvisionedPasswordChangesAsync(int syncRuleId)
        => throw new PreviewWriteAttemptedException(nameof(ReleaseParkedProvisionedPasswordChangesAsync));

    public Task<int> DeleteTerminalPasswordChangesAsync(DateTime olderThan, int maxRecords)
        => throw new PreviewWriteAttemptedException(nameof(DeleteTerminalPasswordChangesAsync));

    public Task<int> RetryPasswordChangesAsync(PendingPasswordChangeFilter filter)
        => throw new PreviewWriteAttemptedException(nameof(RetryPasswordChangesAsync));

    public Task<int> CancelPasswordChangesAsync(
        PendingPasswordChangeFilter filter,
        Guid? cancelledById,
        string? cancelledByName,
        DateTime asOf)
        => throw new PreviewWriteAttemptedException(nameof(CancelPasswordChangesAsync));

    public Task DeletePendingExportsAsync(IEnumerable<PendingExport> pendingExports)
        => throw new PreviewWriteAttemptedException(nameof(DeletePendingExportsAsync));

    public Task UpdatePendingExportsAsync(IEnumerable<PendingExport> pendingExports)
        => throw new PreviewWriteAttemptedException(nameof(UpdatePendingExportsAsync));

    public Task UpdatePendingExportResultsAsync(PendingExportResultWrite results)
        => throw new PreviewWriteAttemptedException(nameof(UpdatePendingExportResultsAsync));

    public Task PersistResolvedReferencesAsync(IReadOnlyCollection<PendingExport> pendingExports, IReadOnlyCollection<PendingExportAttributeValueChange> resolvedChanges)
        => throw new PreviewWriteAttemptedException(nameof(PersistResolvedReferencesAsync));

    public Task<int> DeletePendingExportsByConnectedSystemObjectIdsAsync(IEnumerable<Guid> connectedSystemObjectIds)
        => throw new PreviewWriteAttemptedException(nameof(DeletePendingExportsByConnectedSystemObjectIdsAsync));

    public Task<IReadOnlyList<DeletedPendingExportSummary>> DeletePendingExportsOfDeletedObjectsAsync(IEnumerable<Guid> connectedSystemObjectIds)
        => throw new PreviewWriteAttemptedException(nameof(DeletePendingExportsOfDeletedObjectsAsync));

    public Task<int> DeleteConnectedSystemObjectsByIdsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => throw new PreviewWriteAttemptedException(nameof(DeleteConnectedSystemObjectsByIdsAsync));

    public Task DeleteUntrackedPendingExportsAsync(IEnumerable<PendingExport> untrackedPendingExports)
        => throw new PreviewWriteAttemptedException(nameof(DeleteUntrackedPendingExportsAsync));

    public Task DeleteUntrackedPendingExportAttributeValueChangesAsync(IEnumerable<PendingExportAttributeValueChange> untrackedAttributeValueChanges)
        => throw new PreviewWriteAttemptedException(nameof(DeleteUntrackedPendingExportAttributeValueChangesAsync));

    public Task UpdateUntrackedPendingExportsAsync(IEnumerable<PendingExport> untrackedPendingExports)
        => throw new PreviewWriteAttemptedException(nameof(UpdateUntrackedPendingExportsAsync));

    public Task UpdateActivityAsync(Activity activity)
        => throw new PreviewWriteAttemptedException(nameof(UpdateActivityAsync));

    public Task UpdateActivityMessageAsync(Activity activity, string message)
        => throw new PreviewWriteAttemptedException(nameof(UpdateActivityMessageAsync));

    public Task UpdateActivityMessageAsync(Activity activity, JimMessage message)
        => throw new PreviewWriteAttemptedException(nameof(UpdateActivityMessageAsync));

    public Task UpdateActivityProgressOutOfBandAsync(Activity activity)
        => throw new PreviewWriteAttemptedException(nameof(UpdateActivityProgressOutOfBandAsync));

    public Task SaveActivityPhasesAsync(IReadOnlyList<ActivityPhase> phases)
        => throw new PreviewWriteAttemptedException(nameof(SaveActivityPhasesAsync));

    public IActivityProgressWriter? CreateActivityProgressWriter()
        => throw new PreviewWriteAttemptedException(nameof(CreateActivityProgressWriter));

    public Task RecordExclusionDiscardCountsAsync(Guid activityId, IReadOnlyDictionary<int, long> entriesDiscardedByContainerId)
        => throw new PreviewWriteAttemptedException(nameof(RecordExclusionDiscardCountsAsync));

    public Task<bool> BulkInsertRpeisAsync(List<ActivityRunProfileExecutionItem> rpeis, IReadOnlySet<Guid>? rowsAlreadyWritten = null)
        => throw new PreviewWriteAttemptedException(nameof(BulkInsertRpeisAsync));

    public Task InsertRpeiRowsAsync(List<ActivityRunProfileExecutionItem> rpeis)
        => throw new PreviewWriteAttemptedException(nameof(InsertRpeiRowsAsync));

    // Readies objects in memory and writes nothing, so it delegates; the write it prepares for is refused below.
    public SynchronisationHistoryBatch PrepareSynchronisationHistory(
        IReadOnlyList<ActivityRunProfileExecutionItem> items,
        IReadOnlySet<Guid>? itemIdsWrittenWithDeletion,
        bool includeItemChangeRecords,
        IReadOnlyList<MetaverseObjectChange> newMetaverseObjectChanges,
        IReadOnlyList<MetaverseObjectChange> metaverseObjectChangeAppends,
        int page,
        int totalPages)
        => _inner.PrepareSynchronisationHistory(items, itemIdsWrittenWithDeletion, includeItemChangeRecords,
            newMetaverseObjectChanges, metaverseObjectChangeAppends, page, totalPages);

    // A read, so it delegates.
    public Task FindSynchronisationHistoryReferenceTargetsAsync(SynchronisationHistoryBatch batch)
        => _inner.FindSynchronisationHistoryReferenceTargetsAsync(batch);

    public Task<bool> WriteSynchronisationHistoryAsync(SynchronisationHistoryBatch batch)
        => throw new PreviewWriteAttemptedException(nameof(WriteSynchronisationHistoryAsync));

    public bool SupportsConcurrentHistoryWrites => _inner.SupportsConcurrentHistoryWrites;

    public bool HasOpenTransaction => _inner.HasOpenTransaction;

    public Task BulkUpdateRpeiOutcomesAsync(List<ActivityRunProfileExecutionItem> rpeis, List<ActivityRunProfileExecutionItemSyncOutcome> newOutcomes)
        => throw new PreviewWriteAttemptedException(nameof(BulkUpdateRpeiOutcomesAsync));

    public Task UpdateUnresolvedReferenceReportsAsync(IReadOnlyList<UnresolvedReferenceReport> reports)
        => throw new PreviewWriteAttemptedException(nameof(UpdateUnresolvedReferenceReportsAsync));

    public Task PersistRpeiCsoChangesAsync(List<ActivityRunProfileExecutionItem> rpeis, bool allowParallelWrite = false)
        => throw new PreviewWriteAttemptedException(nameof(PersistRpeiCsoChangesAsync));

    public Task PersistCsoChangesAsync(List<ConnectedSystemObjectChange> changes, bool allowParallelWrite = false)
        => throw new PreviewWriteAttemptedException(nameof(PersistCsoChangesAsync));

    public Task CreateMetaverseObjectChangeDirectAsync(MetaverseObjectChange change)
        => throw new PreviewWriteAttemptedException(nameof(CreateMetaverseObjectChangeDirectAsync));

    public Task PersistPendingMvoChangesAsync(List<MetaverseObjectChange> newChanges, List<MetaverseObjectChange> attributeAppendsToExistingChanges)
        => throw new PreviewWriteAttemptedException(nameof(PersistPendingMvoChangesAsync));

    public Task CreateConnectedSystemObjectAsync(ConnectedSystemObject connectedSystemObject)
        => throw new PreviewWriteAttemptedException(nameof(CreateConnectedSystemObjectAsync));

    public Task UpdateConnectedSystemObjectAsync(ConnectedSystemObject connectedSystemObject)
        => throw new PreviewWriteAttemptedException(nameof(UpdateConnectedSystemObjectAsync));

    public Task UpdateConnectedSystemObjectWithNewAttributeValuesAsync(ConnectedSystemObject connectedSystemObject, List<ConnectedSystemObjectAttributeValue> newAttributeValues)
        => throw new PreviewWriteAttemptedException(nameof(UpdateConnectedSystemObjectWithNewAttributeValuesAsync));

    public Task<bool> TryClaimConnectedSystemObjectForJoinAsync(Guid connectedSystemObjectId, Guid metaverseObjectId, DateTime dateJoined, int joinSyncRuleId, string joinSyncRuleName, int? joinObjectMatchingRuleId, string? joinMatchValue)
        => throw new PreviewWriteAttemptedException(nameof(TryClaimConnectedSystemObjectForJoinAsync));

    public Task CreatePendingExportAsync(PendingExport pendingExport)
        => throw new PreviewWriteAttemptedException(nameof(CreatePendingExportAsync));

    public Task DeletePendingExportAsync(PendingExport pendingExport)
        => throw new PreviewWriteAttemptedException(nameof(DeletePendingExportAsync));

    public void BeginPendingExportBatch()
        => throw new PreviewWriteAttemptedException(nameof(BeginPendingExportBatch));

    public Task DeletePendingExportForMergeAsync(PendingExport pendingExport)
        => throw new PreviewWriteAttemptedException(nameof(DeletePendingExportForMergeAsync));

    public Task FlushPendingExportBatchAsync()
        => throw new PreviewWriteAttemptedException(nameof(FlushPendingExportBatchAsync));

    // A read, but only meaningful inside a Pending Export batch, which a preview can never open.
    public Task PrefetchPendingExportsForBatchAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => throw new PreviewWriteAttemptedException(nameof(PrefetchPendingExportsForBatchAsync));

    public void AbandonPendingExportBatch()
        => throw new PreviewWriteAttemptedException(nameof(AbandonPendingExportBatch));

    public Task UpdatePendingExportAsync(PendingExport pendingExport)
        => throw new PreviewWriteAttemptedException(nameof(UpdatePendingExportAsync));

    public Task AppendAttributeChangesToPendingExportAsync(
        Guid pendingExportId,
        IReadOnlyList<PendingExportAttributeValueChange> changesToAdd,
        IReadOnlyList<Guid> changeIdsToRemove)
        => throw new PreviewWriteAttemptedException(nameof(AppendAttributeChangesToPendingExportAsync));

    public Task<List<PendingExport>> GetUpdatePendingExportsWithQueuedChangesPossiblyWithoutAuthorityAsync(int connectedSystemId, IReadOnlyCollection<int> classMembershipAttributeIds)
        => _inner.GetUpdatePendingExportsWithQueuedChangesPossiblyWithoutAuthorityAsync(connectedSystemId, classMembershipAttributeIds);

    public Task<(int ChangesWithdrawn, int PendingExportsDeleted)> WithdrawPendingExportAttributeChangesAsync(IReadOnlyCollection<Guid> attributeChangeIds)
        => throw new PreviewWriteAttemptedException(nameof(WithdrawPendingExportAttributeChangesAsync));

    public Task DisconnectConnectedSystemObjectsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => throw new PreviewWriteAttemptedException(nameof(DisconnectConnectedSystemObjectsAsync));

    public Task<DateTime> MarkPendingExportsAsExecutingAsync(IList<PendingExport> pendingExports)
        => throw new PreviewWriteAttemptedException(nameof(MarkPendingExportsAsExecutingAsync));

    public Task<ISyncRepositoryTransaction?> BeginTransactionAsync()
        => throw new PreviewWriteAttemptedException(nameof(BeginTransactionAsync));

    public Task<ISyncRepositorySavepoint?> CreateSavepointAsync()
        => throw new PreviewWriteAttemptedException(nameof(CreateSavepointAsync));

    public Task<int> RemovePendingExportsStagedForTransactionAsync()
        => throw new PreviewWriteAttemptedException(nameof(RemovePendingExportsStagedForTransactionAsync));

    public Task<IReadOnlySet<Guid>> ReleaseExecutingPendingExportsAsync(IReadOnlyCollection<PendingExportRetryState> states, DateTime markedAt)
        => throw new PreviewWriteAttemptedException(nameof(ReleaseExecutingPendingExportsAsync));

    public Task<int> RecoverStrandedExecutingPendingExportsAsync()
        => throw new PreviewWriteAttemptedException(nameof(RecoverStrandedExecutingPendingExportsAsync));

    public Task<int> RemoveIncompletePendingExportsAsync()
        => throw new PreviewWriteAttemptedException(nameof(RemoveIncompletePendingExportsAsync));

    public Task SetPendingExportQueueingItemsAsync(IReadOnlyCollection<(Guid PendingExportId, Guid QueuedByRunProfileExecutionItemId)> stamps)
        => throw new PreviewWriteAttemptedException(nameof(SetPendingExportQueueingItemsAsync));

    public Task BulkInsertCausalEdgesAsync(List<CausalEdge> edges)
        => throw new PreviewWriteAttemptedException(nameof(BulkInsertCausalEdgesAsync));

    public Task CreateGeneratedValueAssignmentsAsync(IReadOnlyCollection<GeneratedValueAssignment> assignments)
        => throw new PreviewWriteAttemptedException(nameof(CreateGeneratedValueAssignmentsAsync));

    public Task UpdateGeneratedValueAssignmentAsync(GeneratedValueAssignment assignment)
        => throw new PreviewWriteAttemptedException(nameof(UpdateGeneratedValueAssignmentAsync));

    public Task<GeneratedValueRevisionResult> ApplyGeneratedValueRevisionAsync(GeneratedValueRevision revision)
        => throw new PreviewWriteAttemptedException(nameof(ApplyGeneratedValueRevisionAsync));

    public Task DeleteGeneratedValueRevisionsPendingAsync(IReadOnlyCollection<Guid> ids)
        => throw new PreviewWriteAttemptedException(nameof(DeleteGeneratedValueRevisionsPendingAsync));

    public Task<int> ReleaseParkedPendingExportsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => throw new PreviewWriteAttemptedException(nameof(ReleaseParkedPendingExportsAsync));

    public Task<int> ClearRenameAuthorisationsAfterSuccessfulExportAsync(int connectedSystemId, IReadOnlyCollection<Guid> metaverseObjectIds, IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => throw new PreviewWriteAttemptedException(nameof(ClearRenameAuthorisationsAfterSuccessfulExportAsync));

    public Task DeleteGeneratedValueAssignmentsAsync(IReadOnlyCollection<Guid> assignmentIds)
        => throw new PreviewWriteAttemptedException(nameof(DeleteGeneratedValueAssignmentsAsync));

    public Task<IReadOnlyList<GeneratedValueRetirement>> RetireAndDeleteGeneratedValueAssignmentsAsync(IReadOnlyCollection<Guid> assignmentIds, RetiredGeneratedValueReason reason, Guid? activityId)
        => throw new PreviewWriteAttemptedException(nameof(RetireAndDeleteGeneratedValueAssignmentsAsync));

    public Task<int> DeleteRetiredGeneratedValuesForAttributeAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId)
        => throw new PreviewWriteAttemptedException(nameof(DeleteRetiredGeneratedValuesForAttributeAsync));

    public Task<GeneratedValueSequenceBlock> ReserveGeneratedValueSequenceBlockAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, long floor, int count, int increment)
        => throw new PreviewWriteAttemptedException(nameof(ReserveGeneratedValueSequenceBlockAsync));

    public Task<bool> ReturnUnusedGeneratedValueSequenceNumbersAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, GeneratedValueSequenceBlock block, long firstUnused)
        => throw new PreviewWriteAttemptedException(nameof(ReturnUnusedGeneratedValueSequenceNumbersAsync));

    public Task IncrementGeneratedValueSequenceAssignedCountAsync(int sequenceId, long by)
        => throw new PreviewWriteAttemptedException(nameof(IncrementGeneratedValueSequenceAssignedCountAsync));

    public Task<long?> RaiseGeneratedValueSequenceIfHigherAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, long newStart, int syncRuleMappingId)
        => throw new PreviewWriteAttemptedException(nameof(RaiseGeneratedValueSequenceIfHigherAsync));

    public Task<long?> ResetGeneratedValueSequenceAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, long newValue, int syncRuleMappingId)
        => throw new PreviewWriteAttemptedException(nameof(ResetGeneratedValueSequenceAsync));

    public Task<IReadOnlyList<ClaimedConfigurationChangeSynchronisation>> ClaimConfigurationChangeSynchronisationsAsync(int connectedSystemId, IReadOnlyCollection<long> eligibleIds, Guid runActivityId)
        => throw new PreviewWriteAttemptedException(nameof(ClaimConfigurationChangeSynchronisationsAsync));

    public Task<int> ApplyClaimedConfigurationChangeSynchronisationsAsync(Guid runActivityId)
        => throw new PreviewWriteAttemptedException(nameof(ApplyClaimedConfigurationChangeSynchronisationsAsync));

    #endregion
}
