// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using System.Linq.Expressions;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Preview;
using JIM.Models.Activities.DTOs;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Scheduling;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Models.Transactional.DTOs;
using JIM.Models.Utility;
using Microsoft.EntityFrameworkCore;
namespace JIM.PostgresData.Repositories;

public partial class ActivityRepository : IActivityRepository
{
    private PostgresDataRepository Repository { get; }

    internal ActivityRepository(PostgresDataRepository dataRepository)
    {
        Repository = dataRepository;
    }

    public async Task CreateActivityAsync(Activity activity)
    {
        Repository.Database.Activities.Add(activity);
        await Repository.Database.SaveChangesAsync();
    }

    /// <inheritdoc />
    public async Task CreateActivityRunProfileExecutionItemsAsync(IReadOnlyCollection<ActivityRunProfileExecutionItem> items)
    {
        if (items.Count == 0)
            return;

        foreach (var item in items.Where(i => i.Id == Guid.Empty))
            item.Id = TimeOrderedIds.New();

        // The item's object is an unmapped working reference (#2669), so the id is what is written: the one set, else the
        // working reference's.
        foreach (var item in items.Where(i => i.ConnectedSystemObjectId == null && i.ConnectedSystemObject is { Id: var id } && id != Guid.Empty))
            item.ConnectedSystemObjectId = item.ConnectedSystemObject!.Id;

        // Connected System Object change snapshots carried on the sync outcomes name their attributes, as a change names
        // its object and a value its referenced object, by plain id (#2669, #2931): nothing for AddRange to traverse into,
        // and the id written is the one set, else the working reference's.
        var changeSnapshots = items
            .SelectMany(i => i.SyncOutcomes.Select(o => o.ConnectedSystemObjectChange))
            .Concat(items.Select(i => i.ConnectedSystemObjectChange))
            .Where(c => c != null)
            .Select(c => c!)
            .Distinct()
            .ToList();

        // A snapshot built from a Pending Export carries the object each resolved reference was resolved to by its id
        // alone (ResolvedReferenceCsoId, #2700), and that id is a soft pointer: the object may have been deleted since.
        // As the bulk change record writer does, the id is written only where the object's row exists, so a reference to
        // a deleted object is recorded by its DN and marked, rather than failing the whole save (and with it the
        // housekeeping or withdrawal recording the snapshot) on the foreign key.
        var existingReferencedObjectIds = await GetExistingConnectedSystemObjectIdsAsync(changeSnapshots
            .SelectMany(c => c.AttributeChanges)
            .SelectMany(ac => ac.ValueChanges)
            .Where(vc => vc.ReferenceValueId.HasValue)
            .Select(vc => vc.ReferenceValueId!.Value));

        foreach (var change in changeSnapshots)
        {
            foreach (var attributeChange in change.AttributeChanges)
            {
                attributeChange.AttributeId = attributeChange.AttributeIdForWrite();

                // Marked as the bulk change record writer marks them (#2690), so the change record reference fix-up
                // resolves what this path writes too: a snapshot of staged or withdrawn reference values names its
                // objects by DN where an earlier export resolved them, and otherwise by display text, which is never
                // marked (#2700). A reference written with its object's id is never marked; one whose object has no row
                // is written without the id, and marked.
                foreach (var valueChange in attributeChange.ValueChanges.Where(vc =>
                             vc.ReferenceValueId is { } referencedId && !existingReferencedObjectIds.Contains(referencedId)))
                    valueChange.ReferenceValueId = null;

                foreach (var valueChange in attributeChange.ValueChanges)
                    valueChange.SetUnresolvedReferenceMark(attributeChange.AttributeType, referenceIdWritten: valueChange.ReferenceValueId.HasValue);
            }
        }

        Repository.Database.ActivityRunProfileExecutionItems.AddRange(items);

        await Repository.Database.SaveChangesAsync();

        // Maintain the Activity stat counters (#1078) for this EF-persisted batch too, so
        // housekeeping Activities read their stats from counters like the bulk sync paths.
        // Runs after SaveChangesAsync so EF's fixup has stamped each outcome's RPEI foreign key.
        var syncOutcomes = items.SelectMany(i => i.SyncOutcomes).ToList();
        await ActivityStatCounterWriter.UpsertDeltasAsync(
            Repository.Database, ActivityStatCounterCalculator.CalculateRpeiInsertDeltas(items, syncOutcomes));

        // Drain any causal edges buffered on these items (#1223). This path is EF-based and the buffer is
        // deliberately unmapped, so AddRange above does not reach the edges; without this, every edge written
        // by a caller that persists through here (Metaverse Object Housekeeping, which is where grace-period
        // deletions and their cascades happen) would be dropped with nothing failing. Ids are resolved here for
        // the same reason the bulk path resolves them at flush time: neither the item nor the outcome has one
        // until it is persisted.
        var edges = new List<CausalEdge>();
        foreach (var item in items.Where(i => i.CausalEdges.Count > 0))
        {
            foreach (var edge in item.CausalEdges)
                edge.ResolveTransientReferences(item.Id);

            edges.AddRange(item.CausalEdges);
        }

        if (edges.Count == 0)
            return;

        Repository.Database.CausalEdges.AddRange(edges);
        await Repository.Database.SaveChangesAsync();

        // Emptied once written, matching the bulk path: an item re-persisted later must not duplicate them.
        foreach (var item in items.Where(i => i.CausalEdges.Count > 0))
            item.CausalEdges.Clear();
    }

    /// <summary>
    /// Which of the given Connected System Object ids have a row, read inside the context's current transaction so rows
    /// it wrote count.
    /// </summary>
    private async Task<HashSet<Guid>> GetExistingConnectedSystemObjectIdsAsync(IEnumerable<Guid> candidateIds)
    {
        var candidates = candidateIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (candidates.Count == 0)
            return [];

        var existing = await Repository.Database.ConnectedSystemObjects
            .Where(cso => candidates.Contains(cso.Id))
            .Select(cso => cso.Id)
            .ToListAsync();
        return [.. existing];
    }

    public async Task UpdateActivityAsync(Activity activity)
    {
        // Use detach-safe update to avoid graph traversal on detached Activity entities.
        // After ClearChangeTracker(), Update() would traverse RPEIs → CSO → MVO → Type → Attributes
        // causing identity conflicts with shared MetaverseAttribute/MetaverseObjectType instances.
        Repository.UpdateDetachedSafe(activity);
        await Repository.Database.SaveChangesAsync();
    }

    public async Task<int> GetScimRequestRejectionsSinceAsync(int connectedSystemId, DateTime since, CancellationToken cancellationToken = default)
    {
        return await Repository.Database.Activities
            .AsNoTracking()
            .Where(a => a.TargetType == ActivityTargetType.ScimRequests
                && a.ConnectedSystemId == connectedSystemId
                && a.AggregationWindowStart >= since)
            .SumAsync(a => a.TotalErrors, cancellationToken);
    }

    /// <summary>
    /// Atomically increments AttemptCount and advances LastSeen on the aggregated failed-authentication Activity row
    /// matching the given window bucket. On relational providers this issues a single atomic SQL UPDATE
    /// (<c>ExecuteUpdateAsync</c>), making concurrent increments for the same window race-safe. The in-memory test
    /// provider does not support <c>ExecuteUpdateAsync</c> (see the identical pattern in
    /// <c>SyncRepository.CsOperations.cs</c>), so it falls back to a tracked load/update/save.
    /// </summary>
    public async Task<bool> IncrementAggregatedFailedAuthenticationAsync(string apiKeyPrefix, string clientIp, string reason, DateTime windowStart, DateTime lastSeen)
    {
        var query = Repository.Database.Activities
            .Where(a => a.TargetType == ActivityTargetType.Authentication
                && a.ApiKeyPrefix == apiKeyPrefix
                && a.ClientIpAddress == clientIp
                && a.SecurityEventReason == reason
                && a.AggregationWindowStart == windowStart);

        if (Repository.Database.Database.IsRelational())
        {
            var rowsAffected = await query.ExecuteUpdateAsync(setters => setters
                .SetProperty(a => a.AttemptCount, a => (a.AttemptCount ?? 0) + 1)
                .SetProperty(a => a.LastSeen, lastSeen));
            return rowsAffected > 0;
        }

        // InMemory provider (tests): ExecuteUpdateAsync not supported.
        var existing = await query.AsTracking().SingleOrDefaultAsync();
        if (existing == null)
            return false;

        existing.AttemptCount = (existing.AttemptCount ?? 0) + 1;
        existing.LastSeen = lastSeen;
        await Repository.Database.SaveChangesAsync();
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> IncrementAggregatedSynchronisationRefusalAsync(DateTime pausedAt, ActivityInitiatorType initiatedByType, Guid? initiatedById,
        int? connectedSystemRunProfileId, Guid? scheduleId, DateTime lastSeen)
    {
        // The row is found by the pause it belongs to (the pause's start is its aggregation window), who was refused and
        // what they tried to start. A null id on either side matches only a null, which EF translates as IS NULL.
        var query = Repository.Database.Activities
            .Where(a => a.TargetType == ActivityTargetType.Synchronisation
                && a.TargetOperationType == ActivityTargetOperationType.RefuseRun
                && a.AggregationWindowStart == pausedAt
                && a.InitiatedByType == initiatedByType
                && a.InitiatedById == initiatedById
                && a.ConnectedSystemRunProfileId == connectedSystemRunProfileId
                && a.ScheduleId == scheduleId);

        if (Repository.Database.Database.IsRelational())
        {
            var rowsAffected = await query.ExecuteUpdateAsync(setters => setters
                .SetProperty(a => a.AttemptCount, a => (a.AttemptCount ?? 0) + 1)
                .SetProperty(a => a.LastSeen, lastSeen));
            return rowsAffected > 0;
        }

        // InMemory provider (tests): ExecuteUpdateAsync not supported.
        var existing = await query.AsTracking().SingleOrDefaultAsync();
        if (existing == null)
            return false;

        existing.AttemptCount = (existing.AttemptCount ?? 0) + 1;
        existing.LastSeen = lastSeen;
        await Repository.Database.SaveChangesAsync();
        return true;
    }

    /// <inheritdoc />
    /// <remarks>
    /// One atomic UPDATE, so concurrent flushes from several web instances add rather than overwrite; the in-memory
    /// test provider does not support <c>ExecuteUpdateAsync</c>, so it falls back to a tracked load and save.
    /// </remarks>
    public async Task<bool> AddToScimRequestSummaryAsync(JIM.Models.Scim.ScimRequestTally tally, JIM.Models.Localisation.JimMessage? warning)
    {
        var warningMessage = warning == null ? null : JIM.Models.Localisation.MessageRenderer.ToEnglish(warning);
        var warningDetailJson = JIM.Models.Localisation.MessageJson.Serialise(warning);
        var query = Repository.Database.Activities
            .Where(a => a.TargetType == ActivityTargetType.ScimRequests
                && a.ConnectedSystemId == tally.ConnectedSystemId
                && a.InitiatedById == tally.ApiKeyId
                && a.AggregationWindowStart == tally.WindowStart);

        if (Repository.Database.Database.IsRelational())
        {
            var rowsAffected = await query.ExecuteUpdateAsync(setters =>
            {
                setters
                    .SetProperty(a => a.TotalAdded, a => a.TotalAdded + tally.Created)
                    .SetProperty(a => a.TotalUpdated, a => a.TotalUpdated + tally.Updated)
                    .SetProperty(a => a.TotalDeleted, a => a.TotalDeleted + tally.Deleted)
                    .SetProperty(a => a.TotalErrors, a => a.TotalErrors + tally.Rejected)
                    .SetProperty(a => a.FirstSeen, a => a.FirstSeen < tally.FirstSeen ? a.FirstSeen : tally.FirstSeen)
                    .SetProperty(a => a.LastSeen, a => a.LastSeen > tally.LastSeen ? a.LastSeen : tally.LastSeen);
                if (warningMessage != null)
                    setters
                        .SetProperty(a => a.WarningMessage, warningMessage)
                        .SetProperty(a => a.WarningMessageDetailJson, warningDetailJson)
                        .SetProperty(a => a.Status, ActivityStatus.CompleteWithWarning);
            });
            return rowsAffected > 0;
        }

        // InMemory provider (tests): ExecuteUpdateAsync not supported.
        var existing = await query.AsTracking().SingleOrDefaultAsync();
        if (existing == null)
            return false;

        existing.TotalAdded += tally.Created;
        existing.TotalUpdated += tally.Updated;
        existing.TotalDeleted += tally.Deleted;
        existing.TotalErrors += tally.Rejected;
        existing.FirstSeen = existing.FirstSeen < tally.FirstSeen ? existing.FirstSeen : tally.FirstSeen;
        existing.LastSeen = existing.LastSeen > tally.LastSeen ? existing.LastSeen : tally.LastSeen;
        if (warningMessage != null)
        {
            existing.WarningMessage = warningMessage;
            existing.WarningMessageDetailJson = warningDetailJson;
            existing.Status = ActivityStatus.CompleteWithWarning;
        }
        await Repository.Database.SaveChangesAsync();
        return true;
    }

    public async Task<ActivityRpeiErrorCounts> GetActivityRpeiErrorCountsAsync(Guid activityId)
    {
        // One group or none, so Single: FirstOrDefault over a constant-key group makes EF Core log warning 10103.
        var counts = await Repository.Database.ActivityRunProfileExecutionItems
            .Where(r => r.Activity.Id == activityId)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                TotalRpeis = g.Count(),
                TotalWithErrors = g.Count(r => r.ErrorType != null && r.ErrorType != ActivityRunProfileExecutionItemErrorType.NotSet),
                TotalUnhandledErrors = g.Count(r => r.ErrorType == ActivityRunProfileExecutionItemErrorType.UnhandledError),
                TotalObjectTypeChangeRefusals = g.Count(r => r.ErrorType == ActivityRunProfileExecutionItemErrorType.ObjectTypeChanged)
            })
            .SingleOrDefaultAsync();

        return counts != null
            ? new ActivityRpeiErrorCounts(counts.TotalWithErrors, counts.TotalRpeis, counts.TotalUnhandledErrors, counts.TotalObjectTypeChangeRefusals)
            : new ActivityRpeiErrorCounts(0, 0, 0, 0);
    }

    public async Task DeleteActivityAsync(Activity activity)
    {
        Repository.Database.Activities.Remove(activity);
        await Repository.Database.SaveChangesAsync();
    }

    /// <summary>
    /// Retrieves a page's worth of top-level activities, i.e. those that do not have a parent activity.
    /// </summary>
    public async Task<PagedResultSet<Activity>> GetActivitiesAsync(
        int page,
        int pageSize,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        Guid? initiatedById = null,
        IEnumerable<ActivityTargetOperationType>? operationFilter = null,
        IEnumerable<ActivityOutcomeType>? outcomeFilter = null,
        IEnumerable<ActivityTargetType>? typeFilter = null,
        IEnumerable<ActivityStatus>? statusFilter = null,
        bool? hasChildActivities = null,
        IEnumerable<ActivityInitiatorType>? initiatorTypeFilter = null,
        DateTime? createdFrom = null,
        DateTime? createdTo = null,
        IEnumerable<string>? connectedSystemFilter = null,
        IEnumerable<string>? runProfileFilter = null,
        string? initiatedByFilter = null,
        bool? initiatedBySchedule = null,
        IEnumerable<Guid>? scheduleFilter = null)
    {
        if (pageSize < 1)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be a positive number");

        if (page < 1)
            page = 1;

        // limit page size to avoid increasing latency unnecessarily
        if (pageSize > 100)
            pageSize = 100;

        var query = BuildTopLevelActivitiesQuery(
            searchQuery, sortBy, sortDescending, initiatedById, operationFilter, outcomeFilter, typeFilter,
            statusFilter, hasChildActivities, initiatorTypeFilter, createdFrom, createdTo,
            connectedSystemFilter, runProfileFilter, initiatedByFilter, initiatedBySchedule, scheduleFilter);

        // Get total count for pagination
        var grossCount = await query.CountAsync();
        var offset = (page - 1) * pageSize;
        var results = await query.Skip(offset).Take(pageSize).ToListAsync();

        var pagedResultSet = new PagedResultSet<Activity>
        {
            PageSize = pageSize,
            TotalResults = grossCount,
            CurrentPage = page,
            Results = results
        };

        if (page == 1 && pagedResultSet.TotalPages == 0)
            return pagedResultSet;

        // don't let users try and request a page that doesn't exist
        if (page <= pagedResultSet.TotalPages)
            return pagedResultSet;

        pagedResultSet.TotalResults = 0;
        pagedResultSet.Results.Clear();
        return pagedResultSet;
    }

    /// <summary>
    /// The largest window any of this repository's range reads will return, bounding the latency of a single
    /// read. It is deliberately five times the paged readers' page-size cap, because the two caps protect against
    /// different things: a page size is a number a person picked from a fixed list and never approaches 100,
    /// whereas a virtualiser asks for however many rows the viewport needs, and a cap it can actually reach
    /// truncates the window silently, rendering the shortfall as blank rows rather than raising anything.
    /// 500 puts it out of a viewport's reach; the derivation from the list grid's height and row-height
    /// arithmetic lives on <c>MetaverseRepository.MaxHeaderWindowSize</c>, which this cap mirrors.
    /// </summary>
    private const int MaxActivityWindowSize = 500;

    /// <inheritdoc/>
    public async Task<RangeResultSet<Activity>> GetActivitiesRangeAsync(
        int startIndex,
        int count,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        Guid? initiatedById = null,
        IEnumerable<ActivityTargetOperationType>? operationFilter = null,
        IEnumerable<ActivityOutcomeType>? outcomeFilter = null,
        IEnumerable<ActivityTargetType>? typeFilter = null,
        IEnumerable<ActivityStatus>? statusFilter = null,
        bool? hasChildActivities = null,
        IEnumerable<ActivityInitiatorType>? initiatorTypeFilter = null,
        DateTime? createdFrom = null,
        DateTime? createdTo = null,
        IEnumerable<string>? connectedSystemFilter = null,
        IEnumerable<string>? runProfileFilter = null,
        string? initiatedByFilter = null,
        bool? initiatedBySchedule = null,
        IEnumerable<Guid>? scheduleFilter = null,
        bool includeTotalCount = true)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count), "count must be a positive number");

        if (startIndex < 0)
            startIndex = 0;

        if (count > MaxActivityWindowSize)
            count = MaxActivityWindowSize;

        var query = BuildTopLevelActivitiesQuery(
            searchQuery, sortBy, sortDescending, initiatedById, operationFilter, outcomeFilter, typeFilter,
            statusFilter, hasChildActivities, initiatorTypeFilter, createdFrom, createdTo,
            connectedSystemFilter, runProfileFilter, initiatedByFilter, initiatedBySchedule, scheduleFilter);

        // Counting scans every matching Activity rather than a window of them, so it is the expensive half of
        // this method at scale and is skipped entirely when the caller already holds the total. Sorting cannot
        // change how many Activities match, so a caller only has to re-count when the filters change.
        int? grossCount = null;
        if (includeTotalCount)
            grossCount = await query.CountAsync();

        var results = await query.Skip(startIndex).Take(count).ToListAsync();

        return new RangeResultSet<Activity>
        {
            Results = results,
            TotalResults = grossCount
        };
    }

    /// <summary>
    /// Shared query core for the paged and range Activity list reads: applies every filter and the sort to the
    /// top-level Activities (those with no parent Activity and no parent execution item) and returns the composed query for the caller to count and window.
    /// Shared so the two reads can never disagree on which Activities match; callers own input validation.
    /// </summary>
    private IQueryable<Activity> BuildTopLevelActivitiesQuery(
        string? searchQuery,
        string? sortBy,
        bool sortDescending,
        Guid? initiatedById,
        IEnumerable<ActivityTargetOperationType>? operationFilter,
        IEnumerable<ActivityOutcomeType>? outcomeFilter,
        IEnumerable<ActivityTargetType>? typeFilter,
        IEnumerable<ActivityStatus>? statusFilter,
        bool? hasChildActivities,
        IEnumerable<ActivityInitiatorType>? initiatorTypeFilter,
        DateTime? createdFrom,
        DateTime? createdTo,
        IEnumerable<string>? connectedSystemFilter,
        IEnumerable<string>? runProfileFilter,
        string? initiatedByFilter,
        bool? initiatedBySchedule,
        IEnumerable<Guid>? scheduleFilter)
    {
        // Top level means no parent of either kind: a follow-up of an execution item (#2668) is that item's child.
        var query = Repository.Database.Activities

            .Where(a => a.ParentActivityId == null && a.ParentRunProfileExecutionItemId == null)
            .AsQueryable();

        // Apply initiated by filter (searches by InitiatedById which covers both MVO and ApiKey)
        if (initiatedById.HasValue)
        {
            query = query.Where(a => a.InitiatedById == initiatedById.Value);
        }

        // Apply operation filter
        if (operationFilter != null)
        {
            var operations = operationFilter.ToList();
            if (operations.Count > 0)
                query = query.Where(a => operations.Contains(a.TargetOperationType));
        }

        // Apply type filter
        if (typeFilter != null)
        {
            var types = typeFilter.ToList();
            if (types.Count > 0)
                query = query.Where(a => types.Contains(a.TargetType));
        }

        // Apply status filter
        if (statusFilter != null)
        {
            var statuses = statusFilter.ToList();
            if (statuses.Count > 0)
                query = query.Where(a => statuses.Contains(a.Status));
        }

        // Apply initiator-type filter (user / API key / system)
        if (initiatorTypeFilter != null)
        {
            var initiatorTypes = initiatorTypeFilter.ToList();
            if (initiatorTypes.Count > 0)
                query = query.Where(a => initiatorTypes.Contains(a.InitiatedByType));
        }

        // Apply the Connected System filter, which matches the Activity's Target Context (the system the
        // operation was performed against). Configuration names ignore case (#2051). The names are matched
        // directly rather than resolved against today's configuration, because an Activity records the name the
        // system had at the time.
        var connectedSystems = connectedSystemFilter?.Select(name => name.ToLowerInvariant()).ToList();
        if (connectedSystems is { Count: > 0 })
            query = query.Where(a => a.TargetContext != null && connectedSystems.Contains(a.TargetContext.ToLower()));

        // Apply the Run Profile filter, which matches the Activity's Target Name, ignoring case likewise.
        var runProfiles = runProfileFilter?.Select(name => name.ToLowerInvariant()).ToList();
        if (runProfiles is { Count: > 0 })
            query = query.Where(a => a.TargetName != null && runProfiles.Contains(a.TargetName.ToLower()));

        // Apply the initiator-name filter. Distinct from initiatedById above: this is a case-insensitive
        // partial match on the recorded name, for callers who know who they are looking for but not their id.
        if (!string.IsNullOrWhiteSpace(initiatedByFilter))
        {
            var filterLower = initiatedByFilter.ToLower();
            query = query.Where(a => a.InitiatedByName != null && a.InitiatedByName.ToLower().Contains(filterLower));
        }

        // Apply the Schedule attribution filters. The attribution is denormalised onto the Activity, so both of
        // these are plain indexed predicates rather than a join through Schedule Executions.
        if (initiatedBySchedule == true)
        {
            query = query.Where(a => a.ScheduledByScheduleId != null);
        }
        else if (initiatedBySchedule == false)
        {
            query = query.Where(a => a.ScheduledByScheduleId == null);
        }

        var scheduleIds = scheduleFilter?.ToList();
        if (scheduleIds is { Count: > 0 })
            query = query.Where(a => a.ScheduledByScheduleId != null && scheduleIds.Contains(a.ScheduledByScheduleId!.Value));

        // Apply date-range filter (either bound may be open). Captured into non-nullable locals so the query
        // expressions carry plain DateTime values.
        if (createdFrom.HasValue)
        {
            var from = createdFrom.Value;
            query = query.Where(a => a.Created >= from);
        }
        if (createdTo.HasValue)
        {
            var to = createdTo.Value;
            query = query.Where(a => a.Created <= to);
        }

        // Apply outcome filter (activities that have > 0 for any of the selected outcome stat types)
        if (outcomeFilter != null)
        {
            var outcomes = outcomeFilter.ToList();
            if (outcomes.Count > 0)
            {
                query = query.Where(a =>
                    (outcomes.Contains(ActivityOutcomeType.Added) && a.TotalAdded > 0) ||
                    (outcomes.Contains(ActivityOutcomeType.Updated) && a.TotalUpdated > 0) ||
                    (outcomes.Contains(ActivityOutcomeType.Deleted) && a.TotalDeleted > 0) ||
                    (outcomes.Contains(ActivityOutcomeType.Projected) && a.TotalProjected > 0) ||
                    (outcomes.Contains(ActivityOutcomeType.Joined) && a.TotalJoined > 0) ||
                    (outcomes.Contains(ActivityOutcomeType.AttributeFlows) && a.TotalAttributeFlows > 0) ||
                    (outcomes.Contains(ActivityOutcomeType.Disconnected) && a.TotalDisconnected > 0) ||
                    (outcomes.Contains(ActivityOutcomeType.DriftCorrections) && a.TotalDriftCorrections > 0) ||
                    (outcomes.Contains(ActivityOutcomeType.Provisioned) && a.TotalProvisioned > 0) ||
                    (outcomes.Contains(ActivityOutcomeType.Exported) && a.TotalExported > 0) ||
                    (outcomes.Contains(ActivityOutcomeType.Deprovisioned) && a.TotalDeprovisioned > 0) ||
                    (outcomes.Contains(ActivityOutcomeType.Created) && a.TotalCreated > 0) ||
                    (outcomes.Contains(ActivityOutcomeType.PendingExports) && a.TotalPendingExports > 0) ||
                    (outcomes.Contains(ActivityOutcomeType.Errors) && a.TotalErrors > 0));
            }
        }

        // Apply search filter (target name, context, and initiated by name)
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var searchLower = searchQuery.ToLower();
            query = query.Where(a =>
                (a.TargetName != null && a.TargetName.ToLower().Contains(searchLower)) ||
                (a.TargetContext != null && a.TargetContext.ToLower().Contains(searchLower)) ||
                (a.InitiatedByName != null && a.InitiatedByName.ToLower().Contains(searchLower)));
        }

        // Apply child activities filter
        if (hasChildActivities == true)
        {
            query = query.Where(a => Repository.Database.Activities.Any(c => c.ParentActivityId == a.Id));
        }
        else if (hasChildActivities == false)
        {
            query = query.Where(a => !Repository.Database.Activities.Any(c => c.ParentActivityId == a.Id));
        }

        // Apply sorting
        var ordered = sortBy?.ToLower() switch
        {
            "targetcontext" or "connectedsystem" => sortDescending
                ? query.OrderByDescending(a => a.TargetContext)
                : query.OrderBy(a => a.TargetContext),
            "targettype" or "type" => sortDescending
                ? query.OrderByDescending(a => a.TargetType)
                : query.OrderBy(a => a.TargetType),
            "targetname" or "target" => sortDescending
                ? query.OrderByDescending(a => a.TargetName)
                : query.OrderBy(a => a.TargetName),
            "targetoperationtype" or "operation" => sortDescending
                ? query.OrderByDescending(a => a.TargetOperationType)
                : query.OrderBy(a => a.TargetOperationType),
            "initiatedbyname" or "initiatedby" => sortDescending
                ? query.OrderByDescending(a => a.InitiatedByName)
                : query.OrderBy(a => a.InitiatedByName),
            "status" => sortDescending
                ? query.OrderByDescending(a => a.Status)
                : query.OrderBy(a => a.Status),
            "executiontime" => sortDescending
                ? query.OrderByDescending(a => a.ExecutionTime)
                : query.OrderBy(a => a.ExecutionTime),
            _ => sortDescending
                ? query.OrderByDescending(a => a.Created)
                : query.OrderBy(a => a.Created) // Default: sort by Created
        };

        // Deterministic tie-break: Skip/Take windows are only stable under a total order, and every sort key
        // above can tie (a Schedule that fans several Run Profiles out at once stamps them all with the same
        // created time). Without it, PostgreSQL may order tied rows differently per window, repeating some
        // Activities and skipping others as the reader scrolls.
        return ordered.ThenBy(a => a.Id);
    }

    public async Task<Activity?> GetActivityAsync(Guid id)
    {
        return await Repository.Database.Activities
            .SingleOrDefaultAsync(a => a.Id == id);
    }

    /// <inheritdoc />
    public async Task<Activity?> GetLatestCompletedExportActivityAsync(int connectedSystemId)
    {
        return await Repository.Database.Activities
            .AsNoTracking()
            .Where(a => a.ConnectedSystemId == connectedSystemId
                        && a.TargetType == ActivityTargetType.ConnectedSystemRunProfile
                        && a.ConnectedSystemRunType == ConnectedSystemRunType.Export
                        && a.Status != ActivityStatus.InProgress)
            .OrderByDescending(a => a.Created)
            .ThenByDescending(a => a.Id)
            .FirstOrDefaultAsync();
    }

    public async Task<Activity?> GetLatestCompletedFullSynchronisationAsync(int connectedSystemId)
    {
        // TargetOperationType must be Execute, as in GetLastFullSynchronisationStartsAsync: Run Profile CRUD Activities
        // carry the run type too, and editing a Full Synchronisation Run Profile is not having run one.
        return await Repository.Database.Activities
            .AsNoTracking()
            .Where(a => a.ConnectedSystemId == connectedSystemId
                        && a.TargetType == ActivityTargetType.ConnectedSystemRunProfile
                        && a.TargetOperationType == ActivityTargetOperationType.Execute
                        && a.ConnectedSystemRunType == ConnectedSystemRunType.FullSynchronisation
                        && (a.Status == ActivityStatus.Complete || a.Status == ActivityStatus.CompleteWithWarning))
            .OrderByDescending(a => a.Executed)
            .ThenByDescending(a => a.Id)
            .FirstOrDefaultAsync();
    }

    /// <summary>
    /// Gets a page's worth of direct child activities for a given parent activity ID,
    /// ordered by creation date ascending.
    /// </summary>
    /// <inheritdoc />
    public async Task<List<PasswordSynchronisationEvent>> GetPasswordSynchronisationEventsAsync(Guid metaverseObjectId, int maximumEvents)
    {
        if (maximumEvents < 1)
            return [];

        // Two reads rather than an Include, so the limit applies to changes rather than to rows: a single
        // Include over parents and children, taken to a row count, can cut a change off from half its outcomes
        // and show an identity a success while hiding the refusal that followed it.
        var changes = await Repository.Database.Activities
            .AsNoTracking()
            .Where(a => a.MetaverseObjectId == metaverseObjectId
                        && a.TargetType == ActivityTargetType.PasswordSynchronisation
                        && a.ParentActivityId == null)
            .OrderByDescending(a => a.Created)
            .Take(maximumEvents)
            .Select(a => new PasswordSynchronisationEvent
            {
                ActivityId = a.Id,
                Created = a.Created,
                InitiatedByName = a.InitiatedByName,
                InitiatedByType = a.InitiatedByType,
                Message = a.Message,
                Status = a.Status,
                // The origin is the enum's name in TargetContext (#1635 for Explicit/Propagated, #1697 for
                // Provisioned, written by ExportExecutionServer when an export stages a newly provisioned
                // account's first password). Spelt out as string comparisons rather than Enum.Parse so it
                // translates to a CASE in the database, and so an Activity from before origins were recorded
                // (null, or anything else) projects to null.
                Origin = a.TargetContext == nameof(PendingPasswordChangeOrigin.Explicit) ? PendingPasswordChangeOrigin.Explicit
                    : a.TargetContext == nameof(PendingPasswordChangeOrigin.Propagated) ? PendingPasswordChangeOrigin.Propagated
                    : a.TargetContext == nameof(PendingPasswordChangeOrigin.Provisioned) ? PendingPasswordChangeOrigin.Provisioned
                    : (PendingPasswordChangeOrigin?)null
            })
            .ToListAsync();

        if (changes.Count == 0)
            return changes;

        var changeIds = changes.Select(c => c.ActivityId).ToList();

        var outcomes = await Repository.Database.Activities
            .AsNoTracking()
            .Where(a => a.ParentActivityId != null && changeIds.Contains(a.ParentActivityId.Value))
            .OrderBy(a => a.Created)
            .Select(a => new
            {
                ParentActivityId = a.ParentActivityId!.Value,
                // The same fields as OutcomeProjection below; an expression cannot be invoked inside another
                // projection, so the shape is repeated here and the per-change read keeps the shared one.
                Outcome = new PasswordSynchronisationEventOutcome
                {
                    ActivityId = a.Id,
                    ConnectedSystemId = a.ConnectedSystemId,
                    ConnectedSystemName = a.TargetName ?? string.Empty,
                    Status = a.Status,
                    ErrorMessage = a.ErrorMessage,
                    Message = a.Message,
                    OccurredAt = a.Created
                }
            })
            .ToListAsync();

        var byChange = outcomes
            .GroupBy(o => o.ParentActivityId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PasswordSynchronisationEventOutcome>)g.Select(o => o.Outcome).ToList());

        foreach (var change in changes)
        {
            if (byChange.TryGetValue(change.ActivityId, out var changeOutcomes))
                change.Outcomes = changeOutcomes;
        }

        return changes;
    }

    /// <inheritdoc />
    public async Task<List<PasswordSynchronisationEventOutcome>> GetPasswordSynchronisationOutcomesAsync(Guid changeActivityId)
    {
        return await Repository.Database.Activities
            .AsNoTracking()
            .Where(a => a.ParentActivityId == changeActivityId)
            .OrderBy(a => a.Created)
            .ThenBy(a => a.Id)
            .Select(OutcomeProjection)
            .ToListAsync();
    }

    /// <summary>
    /// One delivery outcome Activity in the shape the password surfaces read. An expression tree over the entity
    /// so EF Core projects it in the database rather than materialising the Activity; it must stay field-for-field
    /// identical to the inline projection in <see cref="GetPasswordSynchronisationEventsAsync"/>.
    /// </summary>
    private static readonly System.Linq.Expressions.Expression<Func<Activity, PasswordSynchronisationEventOutcome>> OutcomeProjection = a =>
        new PasswordSynchronisationEventOutcome
        {
            ActivityId = a.Id,
            ConnectedSystemId = a.ConnectedSystemId,
            ConnectedSystemName = a.TargetName ?? string.Empty,
            Status = a.Status,
            ErrorMessage = a.ErrorMessage,
            Message = a.Message,
            OccurredAt = a.Created
        };

    /// <inheritdoc />
    public async Task<List<ExchangeChangeEvent>> GetExchangeChangeEventsAsync(IReadOnlyCollection<Guid> changeActivityIds)
    {
        if (changeActivityIds.Count == 0)
            return [];

        // A handful per change at most: the lane records an Activity only when an outcome says something new. Served by
        // the index on ParentActivityId; projected, so no Activity is materialised.
        return await Repository.Database.Activities
            .AsNoTracking()
            .Where(a => a.ParentActivityId != null && changeActivityIds.Contains(a.ParentActivityId.Value))
            .OrderBy(a => a.Created)
            .ThenBy(a => a.Id)
            .Select(a => new ExchangeChangeEvent
            {
                ChangeActivityId = a.ParentActivityId!.Value,
                ActivityId = a.Id,
                Operation = a.TargetOperationType,
                Status = a.Status,
                Message = a.Message,
                ErrorMessage = a.ErrorMessage,
                OccurredAt = a.Created
            })
            .ToListAsync();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Raw SQL, because a run can have as many follow-ups as it exported accounts, and both list pages and run pages ask:
    /// the states are decided in the database and only the counts come back. <b>The CASE expressions mirror two
    /// in-memory readings and must be kept with them</b>: <c>ExchangeChangeOutcome.Describe</c> for an Exchange change,
    /// and <c>PasswordSynchronisationServer.GetChangeOutcomesAsync</c> (its row and history readings) for an Initial
    /// Password, which is never Held. <c>FollowUpStateCountDatabaseTests</c> holds the two readings to the same answer
    /// for every state. Served by IX_Activities_ParentRunProfileExecutionItemId, IX_Activities_ParentActivityId and the
    /// two queues' Activity indexes.
    /// </remarks>
    public async Task<List<FollowUpStateCount>> GetFollowUpStateCountsAsync(IReadOnlyCollection<Guid> runActivityIds)
    {
        if (runActivityIds.Count == 0)
            return [];

        var exchange = (int)ActivityTargetType.ExchangeRecipient;
        var password = (int)ActivityTargetType.PasswordSynchronisation;
        var sql = $"""
            WITH f AS (
                SELECT i."ActivityId" AS "RunActivityId", a."Id", a."TargetType", a."Status"
                FROM "ActivityRunProfileExecutionItems" i
                JOIN "Activities" a ON a."ParentRunProfileExecutionItemId" = i."Id"
                WHERE i."ActivityId" = ANY(@runActivityIds)
                  AND a."TargetType" IN ({exchange}, {password})
            )
            SELECT f."RunActivityId" AS "RunActivityId", f."TargetType" AS "Kind",
                CASE WHEN f."TargetType" = {exchange} THEN
                    CASE
                        WHEN q."Id" IS NOT NULL THEN
                            CASE q."Status"
                                WHEN {(int)PendingExchangeChangeStatus.Delivering} THEN 'Delivering'
                                WHEN {(int)PendingExchangeChangeStatus.Parked} THEN 'Parked'
                                WHEN {(int)PendingExchangeChangeStatus.Refused} THEN
                                    CASE WHEN f."Status" = {(int)ActivityStatus.CompleteWithWarning} THEN 'NotMade' ELSE 'Refused' END
                                -- Pending: held while its system does not manage Exchange recipients
                                -- (ExchangeChangeOutcome.StateOf), else retrying after an attempt, else queued.
                                ELSE CASE WHEN NOT qs."ManagesExchangeRecipients" THEN 'Held'
                                          WHEN q."LastAttemptedAt" IS NOT NULL THEN 'Retrying' ELSE 'Queued' END
                            END
                        WHEN c."Id" IS NOT NULL THEN
                            CASE c."TargetOperationType"
                                WHEN {(int)ActivityTargetOperationType.WithdrawExchangeRecipient} THEN 'Withdrawn'
                                WHEN {(int)ActivityTargetOperationType.ReplaceExchangeRecipient} THEN 'Replaced'
                                ELSE CASE WHEN c."Status" IN ({(int)ActivityStatus.CompleteWithError}, {(int)ActivityStatus.FailedWithError})
                                          THEN 'Parked' ELSE 'Delivered' END
                            END
                        ELSE
                            CASE
                                WHEN f."Status" IN ({(int)ActivityStatus.CompleteWithError}, {(int)ActivityStatus.FailedWithError}) THEN 'Refused'
                                WHEN f."Status" = {(int)ActivityStatus.CompleteWithWarning} THEN 'NotMade'
                                ELSE 'Withdrawn'
                            END
                    END
                ELSE
                    CASE
                        WHEN p."Id" IS NOT NULL THEN
                            CASE p."Status"
                                WHEN {(int)PendingPasswordChangeStatus.Delivering} THEN 'Delivering'
                                WHEN {(int)PendingPasswordChangeStatus.Parked} THEN 'Parked'
                                WHEN {(int)PendingPasswordChangeStatus.Expired} THEN 'Expired'
                                WHEN {(int)PendingPasswordChangeStatus.Cancelled} THEN 'Cancelled'
                                ELSE CASE WHEN p."LastAttemptedAt" IS NOT NULL THEN 'Retrying' ELSE 'Queued' END
                            END
                        WHEN pc."Id" IS NOT NULL THEN
                            CASE WHEN pc."Status" IN ({(int)ActivityStatus.Complete}, {(int)ActivityStatus.CompleteWithWarning}) THEN 'Set' ELSE 'Parked' END
                        ELSE 'Carried'
                    END
                END AS "State",
                count(*)::int AS "Count"
            FROM f
            LEFT JOIN "PendingExchangeChanges" q
                ON f."TargetType" = {exchange} AND q."ActivityId" = f."Id"
            LEFT JOIN "ConnectedSystems" qs ON qs."Id" = q."ConnectedSystemId"
            LEFT JOIN LATERAL (
                SELECT x."Id", x."TargetOperationType", x."Status"
                FROM "Activities" x
                WHERE f."TargetType" = {exchange} AND x."ParentActivityId" = f."Id"
                  AND x."TargetOperationType" <> {(int)ActivityTargetOperationType.RetryExchangeRecipient}
                ORDER BY x."Created" DESC, x."Id" DESC
                LIMIT 1) c ON TRUE
            LEFT JOIN LATERAL (
                SELECT r."Id", r."Status", r."LastAttemptedAt"
                FROM "PendingPasswordChanges" r
                WHERE f."TargetType" = {password} AND r."ActivityId" = f."Id"
                ORDER BY r."ConnectedSystemId"
                LIMIT 1) p ON TRUE
            LEFT JOIN LATERAL (
                SELECT y."Id", y."Status"
                FROM "Activities" y
                WHERE f."TargetType" = {password} AND y."ParentActivityId" = f."Id" AND y."ConnectedSystemId" IS NOT NULL
                ORDER BY y."Created" DESC, y."Id" DESC
                LIMIT 1) pc ON TRUE
            GROUP BY 1, 2, 3
            ORDER BY 1, 2, 3
            """;

        return await Repository.Database.Database
            .SqlQueryRaw<FollowUpStateCount>(sql,
                new Npgsql.NpgsqlParameter("runActivityIds", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid) { Value = runActivityIds.ToArray() })
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<List<Activity>> GetFollowUpActivitiesAsync(IReadOnlyCollection<Guid> executionItemIds)
    {
        if (executionItemIds.Count == 0)
            return [];

        // Served by the partial index IX_Activities_ParentRunProfileExecutionItemId.
        return await Repository.Database.Activities
            .AsNoTracking()
            .Where(a => a.ParentRunProfileExecutionItemId != null && executionItemIds.Contains(a.ParentRunProfileExecutionItemId.Value))
            .OrderBy(a => a.Created)
            .ThenBy(a => a.Id)
            .ToListAsync();
    }

    public async Task<PagedResultSet<Activity>> GetChildActivitiesAsync(Guid parentActivityId, int page, int pageSize)
    {
        if (pageSize < 1)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be a positive number");

        if (page < 1)
            page = 1;

        // limit page size to avoid increasing latency unnecessarily
        if (pageSize > 100)
            pageSize = 100;

        var offset = (page - 1) * pageSize;
        var (results, grossCount) = await QueryChildActivitiesByRangeAsync(
            parentActivityId, offset, pageSize, searchQuery: null, includeTotalCount: true);

        var pagedResultSet = new PagedResultSet<Activity>
        {
            PageSize = pageSize,
            // The count was requested above, so it is always present here; paging cannot work without it.
            TotalResults = grossCount ?? throw new InvalidOperationException(
                "The paged child Activity read asked for the total match count and did not receive one."),
            CurrentPage = page,
            Results = results
        };

        if (page == 1 && pagedResultSet.TotalPages == 0)
            return pagedResultSet;

        // don't let users try and request a page that doesn't exist
        if (page <= pagedResultSet.TotalPages)
            return pagedResultSet;

        pagedResultSet.TotalResults = 0;
        pagedResultSet.Results.Clear();
        return pagedResultSet;
    }

    /// <inheritdoc />
    public async Task<RangeResultSet<Activity>> GetChildActivitiesRangeAsync(
        Guid parentActivityId,
        int offset,
        int count,
        string? searchQuery = null,
        bool includeTotalCount = true)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count), "count must be a positive number");

        if (offset < 0)
            offset = 0;

        if (count > MaxActivityWindowSize)
            count = MaxActivityWindowSize;

        var (results, grossCount) = await QueryChildActivitiesByRangeAsync(
            parentActivityId, offset, count, searchQuery, includeTotalCount);

        return new RangeResultSet<Activity>
        {
            Results = results,
            TotalResults = grossCount
        };
    }

    /// <summary>
    /// Shared core for the paged and range child Activity reads: the direct children of one Activity,
    /// oldest first, windowed by absolute <paramref name="offset"/> and <paramref name="count"/>, alongside the
    /// total child count (or null for that total when <paramref name="includeTotalCount"/> is false). Shared so
    /// the two reads can never disagree on which Activities are children; callers own input validation.
    /// </summary>
    private async Task<(List<Activity> Results, int? TotalResults)> QueryChildActivitiesByRangeAsync(
        Guid parentActivityId,
        int offset,
        int count,
        string? searchQuery,
        bool includeTotalCount)
    {
        var children = Repository.Database.Activities
            .Where(a => a.ParentActivityId == parentActivityId);

        // Case-insensitive search over what the table shows for a child: what it acted on, and what it said.
        // ToLower/Contains rather than ILike so the shared core stays executable on the in-memory provider the
        // unit tier uses.
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var searchLower = searchQuery.ToLower();
            children = children.Where(a =>
                (a.TargetName != null && a.TargetName.ToLower().Contains(searchLower)) ||
                (a.TargetContext != null && a.TargetContext.ToLower().Contains(searchLower)) ||
                (a.Message != null && a.Message.ToLower().Contains(searchLower)));
        }

        var query = children
            .OrderBy(a => a.Created)
            // Deterministic tie-break: Skip/Take windows are only stable under a total order, and a run that
            // spawns its children in one batch gives them all the same created time. Without it, PostgreSQL may
            // order tied rows differently per window, repeating some children and skipping others.
            .ThenBy(a => a.Id);

        // Counting scans every child rather than a window of them, so it is skipped entirely when the caller
        // already holds the total. Ordering cannot change how many children there are.
        int? grossCount = null;
        if (includeTotalCount)
            grossCount = await query.CountAsync();

        var results = await query.Skip(offset).Take(count).ToListAsync();
        return (results, grossCount);
    }

    public async Task<Dictionary<Guid, int>> GetChildActivityCountsAsync(IEnumerable<Guid> activityIds)
    {
        var ids = activityIds.ToList();
        return await Repository.Database.Activities

            .Where(a => a.ParentActivityId != null && ids.Contains(a.ParentActivityId.Value))
            .GroupBy(a => a.ParentActivityId!.Value)
            .Select(g => new { ParentId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.ParentId, x => x.Count);
    }

    /// <inheritdoc />
    public async Task<Dictionary<int, List<TimeSpan>>> GetRecentSuccessfulRunProfileDurationsAsync(
        IReadOnlyCollection<int> runProfileIds, int perRunProfile)
    {
        if (runProfileIds.Count == 0 || perRunProfile <= 0)
            return new Dictionary<int, List<TimeSpan>>();

        // One query for every requested Run Profile: the queue rarely holds more than a handful of distinct profiles,
        // and the per-group Take translates to a ROW_NUMBER window over just their successful executions.
        var ids = runProfileIds.Distinct().ToList();
        var rows = await Repository.Database.Activities
            .AsNoTracking()
            .Where(a => a.ConnectedSystemRunProfileId != null
                        && ids.Contains(a.ConnectedSystemRunProfileId.Value)
                        && a.TargetType == ActivityTargetType.ConnectedSystemRunProfile
                        && a.TargetOperationType == ActivityTargetOperationType.Execute
                        && (a.Status == ActivityStatus.Complete || a.Status == ActivityStatus.CompleteWithWarning)
                        && a.ExecutionTime != null)
            .GroupBy(a => a.ConnectedSystemRunProfileId!.Value)
            .Select(g => new
            {
                RunProfileId = g.Key,
                Durations = g.OrderByDescending(a => a.Executed)
                    .ThenByDescending(a => a.Id)
                    .Take(perRunProfile)
                    .Select(a => a.ExecutionTime!.Value)
                    .ToList()
            })
            .ToListAsync();

        return rows.ToDictionary(r => r.RunProfileId, r => r.Durations);
    }

    public async Task<ActivityFilterOptions> GetWorkerTaskActivityFilterOptionsAsync()
    {
        var query = BuildWorkerTaskQuery();

        var connectedSystems = await query
            .Where(a => a.TargetContext != null)
            .Select(a => a.TargetContext!)
            .Distinct()
            .OrderBy(name => name)
            .ToListAsync();

        var runProfiles = await query
            .Where(a => a.TargetName != null)
            .Select(a => a.TargetName!)
            .Distinct()
            .OrderBy(name => name)
            .ToListAsync();

        // One option per Schedule id, carrying the most recently recorded name: a Schedule renamed part-way through
        // its history would otherwise yield two options sharing an id, which a MudSelect cannot represent.
        var schedules = await query
            .Where(a => a.ScheduledByScheduleId != null && a.ScheduledByScheduleName != null)
            .GroupBy(a => a.ScheduledByScheduleId!.Value)
            .Select(g => new ScheduleFilterOption
            {
                Id = g.Key,
                Name = g.OrderByDescending(a => a.Created).Select(a => a.ScheduledByScheduleName!).First()
            })
            .OrderBy(s => s.Name)
            .ToListAsync();

        return new ActivityFilterOptions
        {
            ConnectedSystems = connectedSystems,
            RunProfiles = runProfiles,
            Schedules = schedules
        };
    }

    /// <summary>
    /// Builds the base query for worker task activities, filtering to parent activities
    /// with worker task target types and operation types.
    ///
    /// Only <see cref="GetWorkerTaskActivityFilterOptionsAsync"/> uses this now: the Worker Task Activity
    /// *listing* is served by <see cref="GetActivitiesAsync"/>, to which Operations &gt; History passes the
    /// same target types and operations as its typeFilter and operationFilter. Keep the two in step; the
    /// drop-downs must offer exactly the values the list can return.
    /// </summary>
    private IQueryable<Activity> BuildWorkerTaskQuery()
    {
        // Worker task activity types - Run Profile executions and Connected System operations
        // Note: ExampleDataTemplate and HistoryRetentionCleanup are intentionally excluded
        var workerTaskTargetTypes = new[]
        {
            ActivityTargetType.ConnectedSystemRunProfile,
            ActivityTargetType.ConnectedSystem
        };

        // Worker task operations
        var workerTaskOperations = new[]
        {
            ActivityTargetOperationType.Execute,
            ActivityTargetOperationType.Clear,
            ActivityTargetOperationType.Delete
        };

        return Repository.Database.Activities

            .Where(a => a.ParentActivityId == null && a.ParentRunProfileExecutionItemId == null)
            .Where(a => workerTaskTargetTypes.Contains(a.TargetType) && workerTaskOperations.Contains(a.TargetOperationType))
            .AsQueryable();
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Schedule execution queries
    // -----------------------------------------------------------------------------------------------------------------

    public async Task<List<Activity>> GetActivitiesByScheduleExecutionAsync(Guid scheduleExecutionId)
    {
        return await Repository.Database.Activities

            .Where(a => a.ScheduleExecutionId == scheduleExecutionId)
            .OrderBy(a => a.ScheduleStepIndex)
            .ThenBy(a => a.Created)
            .ToListAsync();
    }

    public async Task<List<Activity>> GetFailedScheduleExecutionActivitiesAsync(Guid scheduleExecutionId)
    {
        // A local array, so the provider translates the membership test to an IN list.
        var failedOutcomes = ScheduleFailureHandling.FailedStepOutcomes.ToArray();
        return await Repository.Database.Activities
            .Where(a => a.ScheduleExecutionId == scheduleExecutionId && failedOutcomes.Contains(a.Status))
            .OrderBy(a => a.ScheduleStepIndex)
            .ThenBy(a => a.Created)
            .ToListAsync();
    }

    public async Task<Dictionary<Guid, List<ScheduleStepObservation>>> GetScheduleStepOutcomesAsync(IReadOnlyCollection<Guid> scheduleExecutionIds)
    {
        if (scheduleExecutionIds.Count == 0)
            return [];

        var rows = await Repository.Database.Activities
            .AsNoTracking()
            .Where(a => a.ScheduleExecutionId.HasValue &&
                        scheduleExecutionIds.Contains(a.ScheduleExecutionId.Value) &&
                        a.ScheduleStepIndex.HasValue)
            .OrderBy(a => a.ScheduleStepIndex)
            .ThenBy(a => a.Created)
            .Select(a => new
            {
                ScheduleExecutionId = a.ScheduleExecutionId!.Value,
                StepIndex = a.ScheduleStepIndex!.Value,
                ActivityId = a.Id,
                a.TargetType,
                a.TargetContext,
                a.TargetName,
                a.Status
            })
            .ToListAsync();

        return rows
            .GroupBy(r => r.ScheduleExecutionId)
            .ToDictionary(g => g.Key, g => g.Select(r => ScheduleStepReading.FromActivity(
                r.StepIndex, r.ActivityId, r.TargetType, r.TargetContext, r.TargetName, r.Status)).ToList());
    }

    public async Task<List<Activity>> GetActivitiesByScheduleExecutionStepAsync(Guid scheduleExecutionId, int stepIndex)
    {
        return await Repository.Database.Activities

            .Where(a => a.ScheduleExecutionId == scheduleExecutionId && a.ScheduleStepIndex == stepIndex)
            .OrderBy(a => a.Created)
            .ToListAsync();
    }

    /// <inheritdoc />
    /// <inheritdoc />
    public async Task<bool> HasUnresolvedReferencesAsync(Guid activityId)
    {
        // Stops at the first item that left any, which for a run that did is usually among the first read.
        return await Repository.Database.ActivityRunProfileExecutionItems
            .AnyAsync(i => i.ActivityId == activityId && i.UnresolvedReferenceCount > 0);
    }

    public async Task<bool> HasAnyRunProfileExecutionAsync()
    {
        // TargetOperationType must be Execute: creating, editing and deleting a Run Profile all record
        // ConnectedSystemRunProfile-typed Activities too, and without this filter merely defining a Run Profile
        // would read as having run one. Status is deliberately unfiltered; a run that is in progress or that
        // failed was still run, which is all this question asks.
        return await Repository.Database.Activities
            .AnyAsync(a => a.TargetType == ActivityTargetType.ConnectedSystemRunProfile
                           && a.TargetOperationType == ActivityTargetOperationType.Execute);
    }

    private IQueryable<Activity> ConfigurationChangeQuery(ActivityTargetType targetType, int targetObjectId)
    {
        // Membership of an object's configuration history is determined by "carries a captured snapshot version AND
        // belongs to this object (by FK)", NOT by the activity's own TargetType. A configuration object is changed both
        // by whole-object saves (TargetType SyncRule / ConnectedSystem) and by granular sub-entity endpoints whose
        // activities are typed for the child (ConnectedSystemRunProfile, ObjectMatchingRule, etc.). Keying on the FK +
        // version surfaces every versioned change regardless of which endpoint recorded it; only capture sets a version,
        // so non-configuration activities (which never carry one) are naturally excluded.
        var query = Repository.Database.Activities
            .Where(a => a.ConfigurationChangeVersion != null);

        return targetType switch
        {
            ActivityTargetType.ConnectedSystem => query.Where(a => a.ConnectedSystemId == targetObjectId),
            ActivityTargetType.SynchronisationRule => query.Where(a => a.SyncRuleId == targetObjectId),
            ActivityTargetType.MetaverseAttribute => query.Where(a => a.MetaverseAttributeId == targetObjectId),
            ActivityTargetType.MetaverseObjectType => query.Where(a => a.MetaverseObjectTypeId == targetObjectId),
            ActivityTargetType.PredefinedSearch => query.Where(a => a.PredefinedSearchId == targetObjectId),
            ActivityTargetType.Role => query.Where(a => a.RoleId == targetObjectId),
            ActivityTargetType.ConnectorDefinition => query.Where(a => a.ConnectorDefinitionId == targetObjectId),
            ActivityTargetType.ExampleDataTemplate => query.Where(a => a.ExampleDataTemplateId == targetObjectId),
            ActivityTargetType.ExampleDataSet => query.Where(a => a.ExampleDataSetId == targetObjectId),
            _ => throw new ArgumentOutOfRangeException(nameof(targetType), targetType,
                "Unsupported configuration target type for change history.")
        };
    }

    // Guid-keyed counterpart of ConfigurationChangeQuery, for configuration objects (e.g. a Schedule) whose id is a Guid
    // and which associate their change activities via a dedicated Guid foreign key rather than an integer one.
    private IQueryable<Activity> ConfigurationChangeQuery(ActivityTargetType targetType, Guid targetObjectId)
    {
        var query = Repository.Database.Activities
            .Where(a => a.ConfigurationChangeVersion != null);

        return targetType switch
        {
            ActivityTargetType.Schedule => query.Where(a => a.ScheduleId == targetObjectId),
            ActivityTargetType.TrustedCertificate => query.Where(a => a.TrustedCertificateId == targetObjectId),
            ActivityTargetType.ApiKey => query.Where(a => a.ApiKeyId == targetObjectId),
            _ => throw new ArgumentOutOfRangeException(nameof(targetType), targetType,
                "Unsupported Guid-keyed configuration target type for change history.")
        };
    }

    // String-keyed counterpart of ConfigurationChangeQuery, for configuration objects whose primary key is a string
    // (Service Settings, keyed by their setting key).
    private IQueryable<Activity> ConfigurationChangeQuery(ActivityTargetType targetType, string targetObjectKey)
    {
        var query = Repository.Database.Activities
            .Where(a => a.ConfigurationChangeVersion != null);

        return targetType switch
        {
            ActivityTargetType.ServiceSetting => query.Where(a => a.ServiceSettingKey == targetObjectKey),
            _ => throw new ArgumentOutOfRangeException(nameof(targetType), targetType,
                "Unsupported string-keyed configuration target type for change history.")
        };
    }

    private static readonly Expression<Func<Activity, ConfigurationChangeActivityData>> ToConfigurationChangeData = a => new ConfigurationChangeActivityData
    {
        ActivityId = a.Id,
        Version = a.ConfigurationChangeVersion ?? 0,
        Operation = a.TargetOperationType,
        InitiatedByType = a.InitiatedByType,
        InitiatedById = a.InitiatedById,
        InitiatedByName = a.InitiatedByName,
        When = a.Created,
        Reason = a.ChangeReason,
        ConfigurationTestGateNote = a.ConfigurationTestGateNote,
        SnapshotJson = a.ConfigurationChangeSnapshot
    };

    public async Task<int> GetMaxConfigurationChangeVersionAsync(ActivityTargetType targetType, int targetObjectId)
    {
        var max = await ConfigurationChangeQuery(targetType, targetObjectId).MaxAsync(a => (int?)a.ConfigurationChangeVersion);
        return max ?? 0;
    }

    public async Task<int> GetMaxConfigurationChangeVersionAsync(ActivityTargetType targetType, Guid targetObjectId)
    {
        var max = await ConfigurationChangeQuery(targetType, targetObjectId).MaxAsync(a => (int?)a.ConfigurationChangeVersion);
        return max ?? 0;
    }

    public async Task<string?> GetLatestConfigurationChangeSnapshotAsync(ActivityTargetType targetType, int targetObjectId)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectId)
            .OrderByDescending(a => a.ConfigurationChangeVersion)
            .Select(a => a.ConfigurationChangeSnapshot)
            .FirstOrDefaultAsync();
    }

    public async Task<string?> GetLatestConfigurationChangeSnapshotAsync(ActivityTargetType targetType, Guid targetObjectId)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectId)
            .OrderByDescending(a => a.ConfigurationChangeVersion)
            .Select(a => a.ConfigurationChangeSnapshot)
            .FirstOrDefaultAsync();
    }

    public async Task<string?> GetConfigurationChangeSnapshotInForceAsync(ActivityTargetType targetType, int targetObjectId, DateTime at)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectId)
            .Where(a => a.Created < at)
            .OrderByDescending(a => a.ConfigurationChangeVersion)
            .Select(a => a.ConfigurationChangeSnapshot)
            .FirstOrDefaultAsync();
    }

    public async Task<string?> GetConfigurationChangeSnapshotInForceAsync(ActivityTargetType targetType, string targetObjectKey, DateTime at)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectKey)
            .Where(a => a.Created < at)
            .OrderByDescending(a => a.ConfigurationChangeVersion)
            .Select(a => a.ConfigurationChangeSnapshot)
            .FirstOrDefaultAsync();
    }

    public async Task<int> GetConfigurationChangeCountAsync(ActivityTargetType targetType, int targetObjectId)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectId).CountAsync();
    }

    public async Task<int> GetConfigurationChangeCountAsync(ActivityTargetType targetType, Guid targetObjectId)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectId).CountAsync();
    }

    public async Task<List<ConfigurationChangeActivityData>> GetConfigurationChangeActivitiesAsync(ActivityTargetType targetType, int targetObjectId, int skip, int take)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectId)
            .OrderByDescending(a => a.ConfigurationChangeVersion)
            .Skip(skip)
            .Take(take)
            .Select(ToConfigurationChangeData)
            .ToListAsync();
    }

    public async Task<List<ConfigurationChangeActivityData>> GetConfigurationChangeActivitiesAsync(ActivityTargetType targetType, Guid targetObjectId, int skip, int take)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectId)
            .OrderByDescending(a => a.ConfigurationChangeVersion)
            .Skip(skip)
            .Take(take)
            .Select(ToConfigurationChangeData)
            .ToListAsync();
    }

    public async Task<ConfigurationChangeActivityData?> GetConfigurationChangeActivityByVersionAsync(ActivityTargetType targetType, int targetObjectId, int version)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectId)
            .Where(a => a.ConfigurationChangeVersion == version)
            .Select(ToConfigurationChangeData)
            .FirstOrDefaultAsync();
    }

    public async Task<ConfigurationChangeActivityData?> GetConfigurationChangeActivityByVersionAsync(ActivityTargetType targetType, Guid targetObjectId, int version)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectId)
            .Where(a => a.ConfigurationChangeVersion == version)
            .Select(ToConfigurationChangeData)
            .FirstOrDefaultAsync();
    }

    public async Task<ConfigurationChangeActivityData?> GetConfigurationChangeActivityBeforeVersionAsync(ActivityTargetType targetType, int targetObjectId, int version)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectId)
            .Where(a => a.ConfigurationChangeVersion < version)
            .OrderByDescending(a => a.ConfigurationChangeVersion)
            .Select(ToConfigurationChangeData)
            .FirstOrDefaultAsync();
    }

    public async Task<ConfigurationChangeActivityData?> GetConfigurationChangeActivityBeforeVersionAsync(ActivityTargetType targetType, Guid targetObjectId, int version)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectId)
            .Where(a => a.ConfigurationChangeVersion < version)
            .OrderByDescending(a => a.ConfigurationChangeVersion)
            .Select(ToConfigurationChangeData)
            .FirstOrDefaultAsync();
    }

    public async Task<int> GetMaxConfigurationChangeVersionAsync(ActivityTargetType targetType, string targetObjectKey)
    {
        var max = await ConfigurationChangeQuery(targetType, targetObjectKey).MaxAsync(a => (int?)a.ConfigurationChangeVersion);
        return max ?? 0;
    }

    public async Task<string?> GetLatestConfigurationChangeSnapshotAsync(ActivityTargetType targetType, string targetObjectKey)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectKey)
            .OrderByDescending(a => a.ConfigurationChangeVersion)
            .Select(a => a.ConfigurationChangeSnapshot)
            .FirstOrDefaultAsync();
    }

    public async Task<int> GetConfigurationChangeCountAsync(ActivityTargetType targetType, string targetObjectKey)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectKey).CountAsync();
    }

    public async Task<List<ConfigurationChangeActivityData>> GetConfigurationChangeActivitiesAsync(ActivityTargetType targetType, string targetObjectKey, int skip, int take)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectKey)
            .OrderByDescending(a => a.ConfigurationChangeVersion)
            .Skip(skip)
            .Take(take)
            .Select(ToConfigurationChangeData)
            .ToListAsync();
    }

    public async Task<ConfigurationChangeActivityData?> GetConfigurationChangeActivityByVersionAsync(ActivityTargetType targetType, string targetObjectKey, int version)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectKey)
            .Where(a => a.ConfigurationChangeVersion == version)
            .Select(ToConfigurationChangeData)
            .FirstOrDefaultAsync();
    }

    public async Task<ConfigurationChangeActivityData?> GetConfigurationChangeActivityBeforeVersionAsync(ActivityTargetType targetType, string targetObjectKey, int version)
    {
        return await ConfigurationChangeQuery(targetType, targetObjectKey)
            .Where(a => a.ConfigurationChangeVersion < version)
            .OrderByDescending(a => a.ConfigurationChangeVersion)
            .Select(ToConfigurationChangeData)
            .FirstOrDefaultAsync();
    }

    #region synchronisation related
    public async Task<PagedResultSet<ActivityRunProfileExecutionItemHeader>> GetActivityRunProfileExecutionItemHeadersAsync(
        Guid activityId,
        int page,
        int pageSize,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = false,
        IEnumerable<string>? objectTypeFilter = null,
        IEnumerable<ActivityRunProfileExecutionItemErrorType>? errorTypeFilter = null,
        IEnumerable<ActivityRunProfileExecutionItemSyncOutcomeType>? outcomeTypeFilter = null)
    {
        if (pageSize < 1)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be a positive number");

        if (page < 1)
            page = 1;

        // limit page size to avoid increasing latency unnecessarily
        if (pageSize > 100)
            pageSize = 100;

        var offset = (page - 1) * pageSize;
        var (results, totalCount) = await QueryActivityRunProfileExecutionItemHeadersByRangeAsync(
            activityId, offset, pageSize, searchQuery, sortBy, sortDescending,
            objectTypeFilter, errorTypeFilter, outcomeTypeFilter, includeTotalCount: true);

        // Build paged result set
        var pagedResultSet = new PagedResultSet<ActivityRunProfileExecutionItemHeader>
        {
            PageSize = pageSize,
            // The count was requested above, so it is always present here; paging cannot work without it.
            TotalResults = totalCount ?? throw new InvalidOperationException(
                "The paged execution item header read asked for the total match count and did not receive one."),
            CurrentPage = page,
            Results = results
        };

        if (page == 1 && pagedResultSet.TotalPages == 0)
            return pagedResultSet;

        // don't let users try and request a page that doesn't exist
        if (page <= pagedResultSet.TotalPages)
            return pagedResultSet;

        pagedResultSet.TotalResults = 0;
        pagedResultSet.Results.Clear();
        return pagedResultSet;
    }

    /// <inheritdoc />
    public async Task<RangeResultSet<ActivityRunProfileExecutionItemHeader>> GetActivityRunProfileExecutionItemHeadersRangeAsync(
        Guid activityId,
        int offset,
        int count,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = false,
        IEnumerable<string>? objectTypeFilter = null,
        IEnumerable<ActivityRunProfileExecutionItemErrorType>? errorTypeFilter = null,
        IEnumerable<ActivityRunProfileExecutionItemSyncOutcomeType>? outcomeTypeFilter = null,
        bool includeTotalCount = true)
    {
        if (count < 1)
            throw new ArgumentOutOfRangeException(nameof(count), "count must be a positive number");

        if (offset < 0)
            offset = 0;

        if (count > MaxActivityWindowSize)
            count = MaxActivityWindowSize;

        var (results, totalCount) = await QueryActivityRunProfileExecutionItemHeadersByRangeAsync(
            activityId, offset, count, searchQuery, sortBy, sortDescending,
            objectTypeFilter, errorTypeFilter, outcomeTypeFilter, includeTotalCount);

        return new RangeResultSet<ActivityRunProfileExecutionItemHeader>
        {
            Results = results,
            TotalResults = totalCount
        };
    }

    /// <summary>
    /// The ids of every Connected System attribute named after a candidate in
    /// <see cref="ObjectNaming.ConnectedSystemNameAttributes"/>, across all Connected Systems, as one list per
    /// candidate in preference order. Names match case-insensitively, as connector schemas vary in casing.
    /// </summary>
    private async Task<List<List<int>>> GetConnectedSystemNameAttributeIdTiersAsync()
    {
        var candidateNames = ObjectNaming.ConnectedSystemNameAttributes.Select(n => n.ToLower()).ToList();
        var candidates = await Repository.Database.ConnectedSystemAttributes
            .AsNoTracking()
            .Where(a => candidateNames.Contains(a.Name.ToLower()))
            .Select(a => new { a.Id, a.Name })
            .ToListAsync();

        return ObjectNaming.ConnectedSystemNameAttributes
            .Select(candidate => candidates
                .Where(a => string.Equals(a.Name, candidate, StringComparison.OrdinalIgnoreCase))
                .Select(a => a.Id)
                .ToList())
            .ToList();
    }

    /// <summary>
    /// Shared core for the paged and range Run Profile Execution Item header reads: applies every filter and the
    /// sort to one Activity's execution items, windows them by absolute <paramref name="offset"/> and
    /// <paramref name="count"/>, and projects the window to header DTOs, alongside the total match count (or
    /// null for that total when <paramref name="includeTotalCount"/> is false). Shared so the two reads can
    /// never disagree on which items match; callers own input validation and clamping.
    /// </summary>
    private async Task<(List<ActivityRunProfileExecutionItemHeader> Results, int? TotalResults)> QueryActivityRunProfileExecutionItemHeadersByRangeAsync(
        Guid activityId,
        int offset,
        int count,
        string? searchQuery,
        string? sortBy,
        bool sortDescending,
        IEnumerable<string>? objectTypeFilter,
        IEnumerable<ActivityRunProfileExecutionItemErrorType>? errorTypeFilter,
        IEnumerable<ActivityRunProfileExecutionItemSyncOutcomeType>? outcomeTypeFilter,
        bool includeTotalCount)
    {
        // Resolve the name candidates to attribute ids up front, one list per tier, so the sort, search and
        // projection below probe the (ConnectedSystemObjectId, AttributeId) index directly. Matching by
        // attribute name inside the read instead made PostgreSQL re-scan the whole attribute table once per
        // item per tier: a display-name sort over 40,000 items took 48 seconds and exceeded the command
        // timeout. Execution items can reference Connected System Objects in any system, so the tiers span
        // every system. Coalesced in tier order below; extend alongside ObjectNaming.ConnectedSystemNameAttributes
        // (guarded by ConnectedSystemNameAttributeTierCountTests).
        var nameAttributeIdTiers = await GetConnectedSystemNameAttributeIdTiersAsync();
        var nameTier1 = nameAttributeIdTiers[0];
        var nameTier2 = nameAttributeIdTiers[1];
        var nameTier3 = nameAttributeIdTiers[2];
        var allNameAttributeIds = nameAttributeIdTiers.SelectMany(tier => tier).ToList();

        // Header-tier read: do NOT eager-load the ConnectedSystemObject graph. The previous
        // implementation Include()d each RPEI's CSO plus its entire (multi-valued) AttributeValues
        // collection and then projected in memory, so a page that landed on a few large group CSOs
        // pulled tens of thousands of attribute-value rows into memory just to render 100 grid rows
        // (the 100% CPU seen on large activities). Instead, resolve the live display name / external
        // id / type via correlated subqueries in the SQL projection below.
        // AsNoTracking because this is a read-only projection.
        //
        // The item's Connected System Object is joined explicitly, on the id the item holds, rather than through the
        // item's navigation (#2669): the id is history and outlives the object, so "is it still there" is the join
        // finding a row, and an item whose object has gone falls back to its snapshots. A LEFT JOIN, the same SQL the
        // navigation produced.
        var query =
            from item in Repository.Database.ActivityRunProfileExecutionItems.AsNoTracking().Where(a => a.ActivityId == activityId)
            join liveObject in Repository.Database.ConnectedSystemObjects on item.ConnectedSystemObjectId equals (Guid?)liveObject.Id into liveObjects
            from cso in liveObjects.DefaultIfEmpty()
            select new { Item = item, Cso = cso };

        // Apply object type filter if specified (falls back to ObjectTypeSnapshot when CSO/Type is null)
        if (objectTypeFilter != null)
        {
            var objectTypes = objectTypeFilter.ToList();
            if (objectTypes.Count > 0)
            {
                query = query.Where(a =>
                    (a.Cso != null &&
                     a.Cso.Type != null &&
                     objectTypes.Contains(a.Cso.Type.Name)) ||
                    (a.Item.ObjectTypeSnapshot != null &&
                     objectTypes.Contains(a.Item.ObjectTypeSnapshot)));
            }
        }

        // Apply error type filter if specified
        if (errorTypeFilter != null)
        {
            var errorTypes = errorTypeFilter.ToList();
            if (errorTypes.Count > 0)
            {
                query = query.Where(a =>
                    a.Item.ErrorType != null &&
                    errorTypes.Contains(a.Item.ErrorType.Value));
            }
        }

        // Apply outcome type filter if specified — matches against the denormalised OutcomeSummary string
        if (outcomeTypeFilter != null)
        {
            // Pre-compute the "<OutcomeType>:" tokens client-side. Embedding ot.ToString() inside the
            // predicate makes EF Core try (and fail) to translate object.ToString() to SQL; hoisting it
            // out yields captured constant strings that translate to OutcomeSummary LIKE '%token%'.
            var outcomeTypes = outcomeTypeFilter.ToList();
            var outcomeTokens = outcomeTypes.Select(ot => ot + ":").ToList();

            // A retained join recorded before #1649 carries a stray AttributeFlow root, so its OutcomeSummary never
            // names OutOfScopeRetainJoin. The Activity's retained-join count comes from the items' change type, so
            // match that too, or the filter chip would promise rows it cannot show.
            var includeRetainedJoins = outcomeTypes.Contains(ActivityRunProfileExecutionItemSyncOutcomeType.OutOfScopeRetainJoin);
            if (outcomeTokens.Count > 0)
            {
                query = query.Where(a =>
                    (a.Item.OutcomeSummary != null && outcomeTokens.Any(token => a.Item.OutcomeSummary.Contains(token))) ||
                    (includeRetainedJoins && a.Item.ObjectChangeType == ObjectChangeType.OutOfScopeRetainJoin));
            }
        }

        // Apply search filter - search on display name and external ID (case-insensitive).
        // Object type is excluded from search as it has a dedicated filter control.
        // Falls back to snapshot fields when the item's Connected System Object is gone.
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var searchPattern = LikePattern.Contains(searchQuery);
            query = query.Where(a =>
                // Search the name candidates (live CSO attributes)
                (a.Cso != null &&
                 a.Cso.AttributeValues.Any(av =>
                    allNameAttributeIds.Contains(av.AttributeId) &&
                    av.StringValue != null &&
                    EF.Functions.ILike(av.StringValue, searchPattern))) ||
                // Search display name (snapshot fallback)
                (a.Item.DisplayNameSnapshot != null &&
                 EF.Functions.ILike(a.Item.DisplayNameSnapshot, searchPattern)) ||
                // Search external ID (live CSO attribute), rendered by the same shared definition the
                // projection below uses so a non-Text anchor is matchable as it is displayed (#1286)
                (a.Cso != null &&
                 a.Cso.AttributeValues
                    .Where(av => av.AttributeId == a.Cso.ExternalIdAttributeId)
                    .AsQueryable()
                    .Select(ExternalIdValueText.FromAttributeValue)
                    .Any(externalIdText => EF.Functions.ILike(externalIdText!, searchPattern))) ||
                // Search external ID (snapshot fallback)
                (a.Item.ExternalIdSnapshot != null &&
                 EF.Functions.ILike(a.Item.ExternalIdSnapshot, searchPattern)));
        }

        // Apply sorting
        var ordered = sortBy?.ToLower() switch
        {
            // Sorts on the rendered external id, so the sort key matches what the External Id column
            // shows for every anchor type rather than only for a Text one (#1286).
            "externalid" => sortDescending
                ? query.OrderByDescending(a => a.Cso != null
                    ? a.Cso.AttributeValues
                        .Where(av => av.AttributeId == a.Cso.ExternalIdAttributeId)
                        .AsQueryable()
                        .Select(ExternalIdValueText.FromAttributeValue)
                        .FirstOrDefault() ?? a.Item.ExternalIdSnapshot
                    : a.Item.ExternalIdSnapshot)
                : query.OrderBy(a => a.Cso != null
                    ? a.Cso.AttributeValues
                        .Where(av => av.AttributeId == a.Cso.ExternalIdAttributeId)
                        .AsQueryable()
                        .Select(ExternalIdValueText.FromAttributeValue)
                        .FirstOrDefault() ?? a.Item.ExternalIdSnapshot
                    : a.Item.ExternalIdSnapshot),
            // Sorts on the resolved live name, coalescing the naming tiers in preference order so the
            // sort key matches what the Display Name column renders, then the snapshot for deleted CSOs.
            "displayname" or "name" => sortDescending
                ? query.OrderByDescending(a => a.Cso != null
                    ? a.Cso.AttributeValues.Where(av => nameTier1.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault()
                      ?? a.Cso.AttributeValues.Where(av => nameTier2.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault()
                      ?? a.Cso.AttributeValues.Where(av => nameTier3.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault()
                      ?? a.Item.DisplayNameSnapshot
                    : a.Item.DisplayNameSnapshot)
                : query.OrderBy(a => a.Cso != null
                    ? a.Cso.AttributeValues.Where(av => nameTier1.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault()
                      ?? a.Cso.AttributeValues.Where(av => nameTier2.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault()
                      ?? a.Cso.AttributeValues.Where(av => nameTier3.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault()
                      ?? a.Item.DisplayNameSnapshot
                    : a.Item.DisplayNameSnapshot),
            "type" or "objecttype" => sortDescending
                ? query.OrderByDescending(a => a.Cso != null && a.Cso.Type != null
                    ? a.Cso.Type.Name
                    : a.Item.ObjectTypeSnapshot)
                : query.OrderBy(a => a.Cso != null && a.Cso.Type != null
                    ? a.Cso.Type.Name
                    : a.Item.ObjectTypeSnapshot),
            "errortype" => sortDescending
                ? query.OrderByDescending(a => a.Item.ErrorType)
                : query.OrderBy(a => a.Item.ErrorType),
            _ => sortDescending
                ? query.OrderByDescending(a => a.Item.Id)
                : query.OrderBy(a => a.Item.Id)
        };

        // Deterministic tie-break: Skip/Take windows are only stable under a total order, and every named sort
        // key above can tie (a run over one object type gives every item the same type; a clean run gives every
        // item the same null error type). Without it, PostgreSQL may order tied rows differently per window,
        // repeating some items and skipping others as the reader scrolls. The default sort is already by id, so
        // the tie-break is a no-op there rather than a second key that could disagree with the first.
        query = ordered.ThenBy(a => a.Item.Id);

        // Count query. It scans every matching item rather than a window of them, so it is the expensive half
        // of this method at scale and is skipped entirely when the caller already holds the total. Sorting
        // cannot change how many items match, so a caller only has to re-count when the filters change.
        int? totalCount = null;
        if (includeTotalCount)
            totalCount = await query.CountAsync();

        // Apply the window, then project in SQL to only the columns the header needs. The live
        // display name and external-id value are pulled with correlated subqueries against the CSO's
        // AttributeValues (no full-collection materialisation), falling back to the RPEI snapshot
        // columns when the CSO is gone or the value is absent. External-id formatting mirrors
        // ConnectedSystemObjectAttributeValue.ToStringNoName and runs in memory over the <= count
        // projected rows.
        var projected = await query
            .Skip(offset).Take(count)
            .Select(a => new
            {
                a.Item.Id,
                a.Item.ErrorType,
                a.Item.ObjectChangeType,
                a.Item.OutcomeSummary,
                a.Item.DisplayNameSnapshot,
                a.Item.ExternalIdSnapshot,
                a.Item.ObjectTypeSnapshot,
                a.Item.MetaverseObjectId,
                DisplayNameLive =
                    a.Cso!.AttributeValues.Where(av => nameTier1.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault()
                    ?? a.Cso!.AttributeValues.Where(av => nameTier2.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault()
                    ?? a.Cso!.AttributeValues.Where(av => nameTier3.Contains(av.AttributeId)).Select(av => av.StringValue).FirstOrDefault(),
                TypeLive = a.Cso!.Type!.Name,
                // External id rendered by ExternalIdValueText, the shared definition the Connector Space
                // list uses too. Keep the projection single-column: selecting an anonymous type of the raw
                // columns here (`.Select(av => new {...}).FirstOrDefault()`) makes EF Core emit a
                // ROW_NUMBER() window over the WHOLE AttributeValues table instead of a correlated
                // subquery, which is catastrophic at scale.
                ExtIdText = a.Cso!.AttributeValues
                    .Where(av => av.AttributeId == a.Cso!.ExternalIdAttributeId)
                    .AsQueryable()
                    .Select(ExternalIdValueText.FromAttributeValue)
                    .FirstOrDefault()
            })
            .ToListAsync();

        // Project to the header DTO in memory (fallback to snapshot fields when the live CSO value
        // is absent, preserving historical display data for deleted objects).
        var results = projected.Select(p => new ActivityRunProfileExecutionItemHeader
        {
            Id = p.Id,
            ExternalIdValue = p.ExtIdText ?? p.ExternalIdSnapshot,
            DisplayName = p.DisplayNameLive ?? p.DisplayNameSnapshot,
            ConnectedSystemObjectType = p.TypeLive ?? p.ObjectTypeSnapshot,
            ErrorType = p.ErrorType,
            ObjectChangeType = p.ObjectChangeType,
            MetaverseObjectId = p.MetaverseObjectId,
            OutcomeSummary = p.OutcomeSummary
        }).ToList();

        return (results, totalCount);
    }

    /// <summary>
    /// Normalised per-dimension stat counts for one Activity, buildable either from the persisted
    /// stat counter rows (#1078, the cheap path) or by aggregating the RPEI/outcome tables (the
    /// legacy and finalisation path). <see cref="BuildActivityRunProfileExecutionStats"/> maps
    /// either source onto the stats model identically.
    /// </summary>
    private sealed class ActivityStatAggregation
    {
        public Dictionary<ObjectChangeType, int> ChangeTypeCounts { get; } = new();
        public Dictionary<string, int> ObjectTypeCounts { get; } = new();
        public Dictionary<ActivityRunProfileExecutionItemErrorType, int> ErrorTypeCounts { get; } = new();
        public Dictionary<NoChangeReason, int> NoChangeReasonCounts { get; } = new();
        public Dictionary<ActivityRunProfileExecutionItemSyncOutcomeType, int> OutcomeTypeCounts { get; } = new();

        /// <summary>
        /// Entries an import read and discarded through an exclusion, keyed by the excluded Container's id
        /// (#1255). Only ever populated from the counter rows: there are no execution items to aggregate it
        /// from, which is the whole reason the count has to be written as the import runs.
        /// </summary>
        public Dictionary<int, int> ExclusionDiscardCounts { get; } = new();
    }

    public async Task<Dictionary<ActivityRunProfileExecutionItemSyncOutcomeType, int>> GetSyncOutcomeCountsForObjectTypeAsync(
        Guid activityId, int connectedSystemObjectTypeId, IReadOnlyCollection<ActivityRunProfileExecutionItemSyncOutcomeType> outcomes)
    {
        ArgumentNullException.ThrowIfNull(outcomes);
        if (outcomes.Count == 0)
            return [];

        // Distinct items, so an object that records an outcome twice (once on the object, once on a child) counts once.
        var rows = await Repository.Database.ActivityRunProfileExecutionItemSyncOutcomes
            .Where(o => o.ActivityRunProfileExecutionItem.ActivityId == activityId
                        && outcomes.Contains(o.OutcomeType)
                        // The item's object, found by the id it holds rather than its navigation (#2669).
                        && Repository.Database.ConnectedSystemObjects.Any(cso =>
                            cso.Id == o.ActivityRunProfileExecutionItem.ConnectedSystemObjectId && cso.TypeId == connectedSystemObjectTypeId))
            .Select(o => new { o.OutcomeType, o.ActivityRunProfileExecutionItemId })
            .Distinct()
            .GroupBy(o => o.OutcomeType)
            .Select(g => new { OutcomeType = g.Key, Count = g.Count() })
            .ToListAsync();

        return rows.ToDictionary(row => row.OutcomeType, row => row.Count);
    }

    public async Task<ActivityRunProfileExecutionStats> GetActivityRunProfileExecutionStatsAsync(Guid activityId)
    {
        // Get total objects processed from the activity itself (tracks all objects in scope)
        var activity = await Repository.Database.Activities.OrderBy(a => a.Id).FirstOrDefaultAsync(a => a.Id == activityId);

        // Counter maintenance is raw SQL; on non-relational providers (the EF in-memory test
        // provider) stats always derive from aggregation, exactly as before #1078.
        var isRelational = Repository.Database.Database.IsRelational();

        // Cheap path (#1078): in-progress Activities read the advisory incremental counters the
        // persistence paths maintain; finalised Activities read the exact stored counters. Either
        // way the read is O(counter rows), never an aggregation over the RPEI/outcome tables.
        if (activity != null && isRelational && (activity.Status == ActivityStatus.InProgress || activity.RunProfileExecutionStatsFinalised))
        {
            var counterAggregation = await BuildStatAggregationFromCountersAsync(activityId);
            return BuildActivityRunProfileExecutionStats(activityId, activity, counterAggregation);
        }

        // Legacy path: the Activity completed before the counter table existed (or the Activity
        // row is missing). Aggregate from the RPEI/outcome tables as before.
        var aggregation = await BuildStatAggregationFromRpeiTablesAsync(activityId);

        // Lazily finalise completed legacy Activities so every subsequent read is cheap; their
        // stats are immutable, so aggregating more than once is pure waste.
        if (activity != null && isRelational && IsTerminalActivityStatus(activity.Status))
        {
            await ReplaceCountersWithAggregationAsync(activity.Id, aggregation, alsoPersistFinalisedFlag: true);
            activity.RunProfileExecutionStatsFinalised = true;
        }

        return BuildActivityRunProfileExecutionStats(activityId, activity, aggregation);
    }

    /// <inheritdoc />
    public async Task FinaliseActivityRunProfileExecutionStatsAsync(Activity activity)
    {
        // Non-relational providers have no counter table; leaving the flag false keeps their
        // stats on the aggregation path, matching pre-#1078 behaviour.
        if (!Repository.Database.Database.IsRelational())
            return;

        var aggregation = await BuildStatAggregationFromRpeiTablesAsync(activity.Id);
        await ReplaceCountersWithAggregationAsync(activity.Id, aggregation, alsoPersistFinalisedFlag: false);

        // The caller's subsequent UpdateActivityAsync persists the flag together with the
        // terminal status; if that update never happens, the flag stays false and the lazy
        // finalisation above repairs it on first read.
        activity.RunProfileExecutionStatsFinalised = true;
    }

    /// <inheritdoc />
    public async Task<ActivityProgress?> GetActivityProgressAsync(Guid activityId)
    {
        // Scalar projection only: the progress read is served at a high frequency while a run is
        // executing, so it must never materialise the Activity's execution item graph.
        var progress = await Repository.Database.Activities
            .AsNoTracking()
            .Where(a => a.Id == activityId)
            .Select(a => new ActivityProgress
            {
                ActivityId = a.Id,
                Status = a.Status,
                Message = a.Message,
                MessageDetailJson = a.MessageDetailJson,
                ObjectsProcessed = a.ObjectsProcessed,
                ObjectsToProcess = a.ObjectsToProcess,
                Created = a.Created,
                Executed = a.Executed == default ? null : a.Executed,
                TargetType = a.TargetType,
                RunType = a.ConnectedSystemRunType
            })
            .SingleOrDefaultAsync();

        if (progress == null)
            return null;

        // The run's steps (#454). A handful of rows per Activity, and the progress read is the one
        // call the portal, the API and PowerShell all make while a run is executing, so the steps
        // travel with the progress rather than needing a second round trip.
        progress.Phases = await GetActivityPhasesAsync(activityId);

        // Operation breakdown from the stat counter rows (#1078): advisory incremental values
        // while the run is in flight, exact values once finalised. O(counter rows) either way.
        var counters = await Repository.Database.ActivityStatCounters
            .AsNoTracking()
            .Where(c => c.ActivityId == activityId &&
                        (c.Dimension == ActivityStatDimension.ObjectChangeType || c.Dimension == ActivityStatDimension.ErrorType))
            .ToListAsync();

        foreach (var counter in counters)
        {
            switch (counter.Dimension)
            {
                case ActivityStatDimension.ObjectChangeType when int.TryParse(counter.Key, out var changeType):
                    progress.OperationCounts[((ObjectChangeType)changeType).ToString()] = counter.Count;
                    break;
                case ActivityStatDimension.ErrorType:
                    progress.TotalErrors += counter.Count;
                    break;
            }
        }

        return progress;
    }

    public async Task<List<ActivityPhase>> GetActivityPhasesAsync(Guid activityId)
    {
        return await Repository.Database.ActivityPhases
            .AsNoTracking()
            .Where(p => p.ActivityId == activityId)
            .OrderBy(p => p.Order)
            .ToListAsync();
    }

    private static bool IsTerminalActivityStatus(ActivityStatus status) => status.IsTerminal();

    /// <summary>
    /// Builds the stat aggregation from the persisted <see cref="ActivityStatCounter"/> rows.
    /// Rows whose enum keys cannot be parsed (which should not occur) are skipped defensively.
    /// </summary>
    private async Task<ActivityStatAggregation> BuildStatAggregationFromCountersAsync(Guid activityId)
    {
        var aggregation = new ActivityStatAggregation();
        var counters = await Repository.Database.ActivityStatCounters
            .AsNoTracking()
            .Where(c => c.ActivityId == activityId)
            .ToListAsync();

        foreach (var counter in counters)
        {
            var count = (int)Math.Min(counter.Count, int.MaxValue);
            switch (counter.Dimension)
            {
                case ActivityStatDimension.ObjectTypeName:
                    aggregation.ObjectTypeCounts[counter.Key] = count;
                    break;
                case ActivityStatDimension.ObjectChangeType when int.TryParse(counter.Key, out var changeType):
                    aggregation.ChangeTypeCounts[(ObjectChangeType)changeType] = count;
                    break;
                case ActivityStatDimension.ErrorType when int.TryParse(counter.Key, out var errorType):
                    aggregation.ErrorTypeCounts[(ActivityRunProfileExecutionItemErrorType)errorType] = count;
                    break;
                case ActivityStatDimension.NoChangeReason when int.TryParse(counter.Key, out var reason):
                    aggregation.NoChangeReasonCounts[(NoChangeReason)reason] = count;
                    break;
                case ActivityStatDimension.OutcomeType when int.TryParse(counter.Key, out var outcomeType):
                    aggregation.OutcomeTypeCounts[(ActivityRunProfileExecutionItemSyncOutcomeType)outcomeType] = count;
                    break;
                case ActivityStatDimension.ExcludedContainer when int.TryParse(counter.Key, out var containerId):
                    aggregation.ExclusionDiscardCounts[containerId] = count;
                    break;
            }
        }

        return aggregation;
    }

    /// <summary>
    /// Builds the stat aggregation by aggregating the RPEI and Sync Outcome tables: the exact
    /// (and at scale, expensive) source used for legacy reads and completion-time finalisation.
    /// </summary>
    private async Task<ActivityStatAggregation> BuildStatAggregationFromRpeiTablesAsync(Guid activityId)
    {
        var aggregation = new ActivityStatAggregation();
        var rpeiQuery = Repository.Database.ActivityRunProfileExecutionItems
            .Where(q => q.Activity.Id == activityId);

        // The one dimension this source cannot answer, read from its counter rows so that an aggregation is a
        // complete answer whichever path built it. A discarded entry produced no execution item to aggregate,
        // which is exactly why the import writes the count as it runs (#1255).
        var exclusionCounters = await Repository.Database.ActivityStatCounters
            .AsNoTracking()
            .Where(c => c.ActivityId == activityId && c.Dimension == ActivityStatDimension.ExcludedContainer)
            .ToListAsync();
        foreach (var counter in exclusionCounters.Where(c => int.TryParse(c.Key, CultureInfo.InvariantCulture, out _)))
            aggregation.ExclusionDiscardCounts[int.Parse(counter.Key, CultureInfo.InvariantCulture)] =
                (int)Math.Min(counter.Count, int.MaxValue);

        var changeTypeData = await rpeiQuery
            .GroupBy(q => new { q.ObjectChangeType, q.NoChangeReason })
            .Select(g => new { g.Key.ObjectChangeType, g.Key.NoChangeReason, Count = g.Count() })
            .ToListAsync();
        foreach (var row in changeTypeData)
        {
            aggregation.ChangeTypeCounts[row.ObjectChangeType] =
                aggregation.ChangeTypeCounts.GetValueOrDefault(row.ObjectChangeType) + row.Count;

            // Reasons are only meaningful (and only consumed) for NoChange items.
            if (row.ObjectChangeType == ObjectChangeType.NoChange && row.NoChangeReason.HasValue)
            {
                aggregation.NoChangeReasonCounts[row.NoChangeReason.Value] =
                    aggregation.NoChangeReasonCounts.GetValueOrDefault(row.NoChangeReason.Value) + row.Count;
            }
        }

        // Object type counts with names. Falls back to ObjectTypeSnapshot when the item's Connected System Object is
        // gone (e.g. export RPEIs where the CSO was deleted). The object is joined explicitly on the id the item holds,
        // which is history and outlives the object (#2669), rather than through the item's navigation.
        var objectTypeCounts = await (
                from item in rpeiQuery
                join liveObject in Repository.Database.ConnectedSystemObjects on item.ConnectedSystemObjectId equals (Guid?)liveObject.Id into liveObjects
                from cso in liveObjects.DefaultIfEmpty()
                select cso != null && cso.Type != null ? cso.Type.Name : item.ObjectTypeSnapshot)
            .Where(name => name != null)
            .GroupBy(name => name!)
            .Select(g => new { TypeName = g.Key, Count = g.Count() })
            .ToListAsync();
        foreach (var row in objectTypeCounts)
            aggregation.ObjectTypeCounts[row.TypeName] = row.Count;

        var errorTypeCounts = await rpeiQuery
            .Where(q => q.ErrorType != null && q.ErrorType != ActivityRunProfileExecutionItemErrorType.NotSet)
            .GroupBy(q => q.ErrorType!.Value)
            .Select(g => new { ErrorType = g.Key, Count = g.Count() })
            .ToListAsync();
        foreach (var row in errorTypeCounts)
            aggregation.ErrorTypeCounts[row.ErrorType] = row.Count;

        var outcomeTypeCounts = await Repository.Database.ActivityRunProfileExecutionItemSyncOutcomes
            .Where(o => o.ActivityRunProfileExecutionItem.Activity.Id == activityId)
            .GroupBy(o => o.OutcomeType)
            .Select(g => new { OutcomeType = g.Key, Count = g.Count() })
            .ToListAsync();
        foreach (var row in outcomeTypeCounts)
            aggregation.OutcomeTypeCounts[row.OutcomeType] = row.Count;

        return aggregation;
    }

    /// <summary>
    /// Replaces the Activity's counter rows with the exact values from the given aggregation,
    /// atomically, optionally also persisting the finalised flag directly (used by the lazy
    /// legacy path, which has no subsequent Activity update to carry the flag).
    /// </summary>
    private async Task ReplaceCountersWithAggregationAsync(Guid activityId, ActivityStatAggregation aggregation, bool alsoPersistFinalisedFlag)
    {
        var deltas = new Dictionary<ActivityStatCounterKey, long>();
        foreach (var (changeType, count) in aggregation.ChangeTypeCounts)
            deltas[new ActivityStatCounterKey(activityId, ActivityStatDimension.ObjectChangeType, ActivityStatCounterCalculator.EnumKey(changeType))] = count;
        foreach (var (typeName, count) in aggregation.ObjectTypeCounts)
            deltas[new ActivityStatCounterKey(activityId, ActivityStatDimension.ObjectTypeName, typeName)] = count;
        foreach (var (errorType, count) in aggregation.ErrorTypeCounts)
            deltas[new ActivityStatCounterKey(activityId, ActivityStatDimension.ErrorType, ActivityStatCounterCalculator.EnumKey(errorType))] = count;
        foreach (var (reason, count) in aggregation.NoChangeReasonCounts)
            deltas[new ActivityStatCounterKey(activityId, ActivityStatDimension.NoChangeReason, ActivityStatCounterCalculator.EnumKey(reason))] = count;
        foreach (var (outcomeType, count) in aggregation.OutcomeTypeCounts)
            deltas[new ActivityStatCounterKey(activityId, ActivityStatDimension.OutcomeType, ActivityStatCounterCalculator.EnumKey(outcomeType))] = count;

        var database = Repository.Database.Database;
        var ownTransaction = database.CurrentTransaction == null ? await database.BeginTransactionAsync() : null;
        try
        {
            // Only the dimensions this aggregation recomputes. Counters that cannot be derived from the execution
            // items (the exclusion discard counts, #1255: a discarded entry produced no item) would otherwise be
            // deleted and never rewritten, so the Activity would lose them the moment it completed.
            await database.ExecuteSqlRawAsync(
                @"DELETE FROM ""ActivityStatCounters"" WHERE ""ActivityId"" = {0} AND ""Dimension"" = ANY({1})",
                activityId,
                RunProfileExecutionStatsDimensions.RecomputedFromExecutionItems.Select(d => (int)d).ToArray());
            await ActivityStatCounterWriter.UpsertDeltasAsync(Repository.Database, deltas);
            if (alsoPersistFinalisedFlag)
                await database.ExecuteSqlRawAsync(@"UPDATE ""Activities"" SET ""RunProfileExecutionStatsFinalised"" = TRUE WHERE ""Id"" = {0}", activityId);
            if (ownTransaction != null)
                await ownTransaction.CommitAsync();
        }
        finally
        {
            if (ownTransaction != null)
                await ownTransaction.DisposeAsync();
        }
    }

    /// <summary>
    /// Maps a stat aggregation onto the stats model. Preserves the pre-counter semantics exactly:
    /// when outcome counts exist they drive the richer per-outcome stats (e.g. one object exported
    /// to two systems counts twice), otherwise the RPEI ObjectChangeType counts drive the legacy
    /// mapping, with the Activity's target type disambiguating housekeeping deletions.
    /// </summary>
    private static ActivityRunProfileExecutionStats BuildActivityRunProfileExecutionStats(Guid activityId, Activity? activity, ActivityStatAggregation aggregation)
    {
        var totalObjectsProcessed = activity?.ObjectsProcessed ?? 0;
        var hasOutcomes = aggregation.OutcomeTypeCounts.Count > 0;

        var objectTypeCounts = aggregation.ObjectTypeCounts;
        var errorTypeCounts = aggregation.ErrorTypeCounts;
        var totalObjectTypes = objectTypeCounts.Count;

        // Shared stats always come from RPEIs. Total errors equals the sum of the per-error-type
        // counts because both use the same predicate (ErrorType set and not NotSet).
        var totalObjectChangeCount = aggregation.ChangeTypeCounts.Values.Sum();
        var totalObjectErrors = errorTypeCounts.Values.Sum();

        int ChangeTypeCount(ObjectChangeType changeType) => aggregation.ChangeTypeCounts.GetValueOrDefault(changeType);
        int OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType outcomeType) => aggregation.OutcomeTypeCounts.GetValueOrDefault(outcomeType);

        // --- Outcome-based or RPEI-based stats depending on whether outcomes exist ---
        int totalCsoAdds, totalCsoUpdates, totalCsoDeletes;
        int totalProjections, totalJoins, totalAttributeFlows;
        int totalDisconnections, totalDisconnectedOutOfScope;
        int totalExported, totalDeprovisioned;
        int totalPendingExportsFromOutcomes;
        int totalDriftCorrections;
        int totalProvisioned;
        int totalMvoDeleted;
        int totalGeneratedValues;
        int totalGeneratedValuesRemediated;
        int totalGeneratedValuesWaiting;

        if (hasOutcomes)
        {
            // Import stats from outcomes. Deletions: CsoDeleted (sync-phase actual deletions)
            // + DeletionDetected (import-phase detection).
            totalCsoAdds = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.CsoAdded);
            totalCsoUpdates = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.CsoUpdated);
            totalCsoDeletes = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.CsoDeleted)
                + OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.DeletionDetected);

            // Sync stats from outcomes
            totalProjections = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.Projected);
            totalJoins = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.Joined);
            totalAttributeFlows = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow);
            totalDisconnections = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.Disconnected);
            totalDisconnectedOutOfScope = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.DisconnectedOutOfScope);

            // Export stats from outcomes
            totalExported = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.Exported);
            totalDeprovisioned = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.Deprovisioned);

            // Pending Export, drift correction, provisioning and Metaverse Object deletion
            // stats from outcomes (housekeeping batches, #1020)
            // Both staging outcome types: a queued deprovision is a Pending Export, and only its intent differs
            totalPendingExportsFromOutcomes = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated)
                                              + OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.DeprovisionQueued);
            totalDriftCorrections = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.DriftCorrection);
            totalProvisioned = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned);
            totalMvoDeleted = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeleted);

            // Unique Value Generation (#242): an outcome-only concept, like Provisioned above; no
            // ObjectChangeType equivalent exists for the legacy fallback below.
            totalGeneratedValues = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueAssigned);
            totalGeneratedValuesRemediated = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueRemediated);
            totalGeneratedValuesWaiting = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueWaiting);
        }
        else
        {
            // Legacy fallback: derive stats from RPEI ObjectChangeType (pre-outcome graph behaviour).
            // ObjectChangeType.Deleted is ambiguous between CSO and Metaverse Object deletions; the
            // Activity's target type disambiguates: a housekeeping batch only ever deletes MVOs.
            var isHousekeeping = activity?.TargetType == ActivityTargetType.MetaverseObjectHousekeeping;
            var totalDeleted = ChangeTypeCount(ObjectChangeType.Deleted);

            totalCsoAdds = ChangeTypeCount(ObjectChangeType.Added);
            totalCsoUpdates = ChangeTypeCount(ObjectChangeType.Updated);
            totalCsoDeletes = isHousekeeping ? 0 : totalDeleted;
            totalMvoDeleted = isHousekeeping ? totalDeleted : 0;

            totalProjections = ChangeTypeCount(ObjectChangeType.Projected);
            totalJoins = ChangeTypeCount(ObjectChangeType.Joined);
            totalAttributeFlows = ChangeTypeCount(ObjectChangeType.AttributeFlow);

            totalDisconnections = ChangeTypeCount(ObjectChangeType.Disconnected);
            totalDisconnectedOutOfScope = ChangeTypeCount(ObjectChangeType.DisconnectedOutOfScope);

            totalExported = ChangeTypeCount(ObjectChangeType.Exported);
            totalDeprovisioned = ChangeTypeCount(ObjectChangeType.Deprovisioned);

            totalPendingExportsFromOutcomes = 0;

            totalDriftCorrections = ChangeTypeCount(ObjectChangeType.DriftCorrection);

            totalProvisioned = 0; // Provisioned is an outcome-only concept; no ObjectChangeType equivalent

            // Unique Value Generation (#242): likewise an outcome-only concept, predating this graph's legacy path.
            totalGeneratedValues = 0;
            totalGeneratedValuesRemediated = 0;
            totalGeneratedValuesWaiting = 0;
        }

        // --- Stats that always come from RPEIs ---
        // Created has no outcome type equivalent; OutOfScopeRetainJoin has had one since #1649, but items recorded
        // before then carry a stray AttributeFlow root instead, so the item's own change type is the only count
        // that is right for every Activity.
        var totalOutOfScopeRetainJoin = ChangeTypeCount(ObjectChangeType.OutOfScopeRetainJoin);
        var totalCreated = ChangeTypeCount(ObjectChangeType.Created);

        // Pending Export stats: use outcome-based count when available, otherwise fall back to RPEI count
        var totalPendingExports = hasOutcomes ? totalPendingExportsFromOutcomes : ChangeTypeCount(ObjectChangeType.PendingExport);

        // Pending Export reconciliation stats (populated during confirming import)
        // TotalPendingExportsConfirmed is stored directly on the Activity (not derived from RPEIs)
        var totalPendingExportsConfirmed = activity?.PendingExportsConfirmed ?? 0;
        // Retrying and Failed are derived from error type counts
        errorTypeCounts.TryGetValue(ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed, out var totalPendingExportsRetrying);
        errorTypeCounts.TryGetValue(ActivityRunProfileExecutionItemErrorType.ExportConfirmationFailed, out var totalPendingExportsFailed);
        // Held while an eventually consistent Connected System settles (#3210): not an error, so it has no error type
        // to count; an outcome-only concept, zero where outcomes were not tracked.
        var totalPendingExportsAwaitingConfirmation = OutcomeCount(ActivityRunProfileExecutionItemSyncOutcomeType.ExportAwaitingConfirmation);

        // Unique Value Generation (#242): counted from RPEI error types the same way, always per-RPEI
        // regardless of hasOutcomes.
        // Release 4: the items whose rejected generated value waits on an administrator's decision.
        var totalGeneratedValuesNeedingDecision =
            errorTypeCounts.GetValueOrDefault(ActivityRunProfileExecutionItemErrorType.GeneratedValueCollisionUnresolved);
        var totalGeneratedValueFailures =
            errorTypeCounts.GetValueOrDefault(ActivityRunProfileExecutionItemErrorType.GeneratedValueExhausted) +
            errorTypeCounts.GetValueOrDefault(ActivityRunProfileExecutionItemErrorType.GeneratedValueWidthExceeded) +
            errorTypeCounts.GetValueOrDefault(ActivityRunProfileExecutionItemErrorType.GeneratedValueCollisionUnresolved);

        // NoChange stats (always from RPEIs — no outcome equivalent)
        var totalMvoNoAttributeChanges = aggregation.NoChangeReasonCounts.GetValueOrDefault(NoChangeReason.MvoNoAttributeChanges);
        var totalCsoAlreadyCurrent = aggregation.NoChangeReasonCounts.GetValueOrDefault(NoChangeReason.CsoAlreadyCurrent);

        return new ActivityRunProfileExecutionStats
        {
            ActivityId = activityId,
            TotalObjectsProcessed = totalObjectsProcessed,
            TotalObjectChangeCount = totalObjectChangeCount,
            TotalObjectErrors = totalObjectErrors,
            TotalObjectTypes = totalObjectTypes,
            ObjectTypeCounts = objectTypeCounts,
            ErrorTypeCounts = errorTypeCounts,
            OutcomeTypeCounts = new Dictionary<ActivityRunProfileExecutionItemSyncOutcomeType, int>(aggregation.OutcomeTypeCounts),
            EntriesDiscardedByExcludedContainer = aggregation.ExclusionDiscardCounts,

            // Import stats
            TotalCsoAdds = totalCsoAdds,
            TotalCsoUpdates = totalCsoUpdates,
            TotalCsoDeletes = totalCsoDeletes,

            // Sync stats
            TotalProjections = totalProjections,
            TotalJoins = totalJoins,
            TotalAttributeFlows = totalAttributeFlows,
            TotalDisconnections = totalDisconnections,
            TotalDisconnectedOutOfScope = totalDisconnectedOutOfScope,
            TotalOutOfScopeRetainJoin = totalOutOfScopeRetainJoin,
            TotalDriftCorrections = totalDriftCorrections,
            TotalProvisioned = totalProvisioned,
            TotalMvoDeleted = totalMvoDeleted,
            TotalGeneratedValues = totalGeneratedValues,
            TotalGeneratedValueFailures = totalGeneratedValueFailures,
            TotalGeneratedValuesRemediated = totalGeneratedValuesRemediated,
            TotalGeneratedValuesWaiting = totalGeneratedValuesWaiting,
            TotalGeneratedValuesNeedingDecision = totalGeneratedValuesNeedingDecision,

            // Direct creation stats
            TotalCreated = totalCreated,

            // Export stats
            TotalExported = totalExported,
            TotalDeprovisioned = totalDeprovisioned,

            // Pending Export stats
            TotalPendingExports = totalPendingExports,

            // Pending Export reconciliation stats
            TotalPendingExportsConfirmed = totalPendingExportsConfirmed,
            TotalPendingExportsRetrying = totalPendingExportsRetrying,
            TotalPendingExportsFailed = totalPendingExportsFailed,
            TotalPendingExportsAwaitingConfirmation = totalPendingExportsAwaitingConfirmation,

            // NoChange stats
            TotalMvoNoAttributeChanges = totalMvoNoAttributeChanges,
            TotalCsoAlreadyCurrent = totalCsoAlreadyCurrent,
        };
    }

    /// <summary>
    /// Loads every causal edge whose effect is one of the given Run Profile Execution Items (#1223).
    /// </summary>
    public async Task<List<CausalEdge>> GetCausalEdgesByEffectRunProfileExecutionItemIdsAsync(IReadOnlyCollection<Guid> effectRunProfileExecutionItemIds)
    {
        if (effectRunProfileExecutionItemIds.Count == 0)
            return [];

        var ids = effectRunProfileExecutionItemIds as List<Guid> ?? effectRunProfileExecutionItemIds.ToList();
        return await Repository.Database.CausalEdges
            .AsNoTracking()
            .Where(e => ids.Contains(e.EffectRunProfileExecutionItemId))
            .OrderBy(e => e.Created)
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<Dictionary<Guid, Guid>> GetExportExecutionItemIdsByPendingExportIdsAsync(IReadOnlyCollection<Guid> pendingExportIds)
    {
        if (pendingExportIds.Count == 0)
            return [];

        var ids = pendingExportIds as List<Guid> ?? pendingExportIds.ToList();
        var rows = await Repository.Database.CausalEdges
            .AsNoTracking()
            .Where(e => e.EdgeType == CausalEdgeType.PendingExportQueueingCausedExportExecution &&
                        e.CausePendingExportId.HasValue &&
                        ids.Contains(e.CausePendingExportId.Value))
            .OrderBy(e => e.Created)
            .Select(e => new { PendingExportId = e.CausePendingExportId!.Value, e.EffectRunProfileExecutionItemId })
            .ToListAsync();

        // A Pending Export is executed once and deleted, so one row per id is the shape. Grouping rather than
        // keying directly is defensive only: a duplicate must not throw and take the whole panel with it, and
        // the earliest edge is the one that executed the export the confirmation is about.
        return rows
            .GroupBy(r => r.PendingExportId)
            .ToDictionary(g => g.Key, g => g.First().EffectRunProfileExecutionItemId);
    }

    /// <summary>
    /// Summarises the given Run Profile Execution Items for the causal walk (#1223); presence in the result is
    /// the retention check.
    /// </summary>
    public async Task<Dictionary<Guid, CausalChainItemSummary>> GetRunProfileExecutionItemCausalSummariesAsync(
        IReadOnlyCollection<Guid> runProfileExecutionItemIds)
    {
        if (runProfileExecutionItemIds.Count == 0)
            return [];

        var ids = runProfileExecutionItemIds as List<Guid> ?? runProfileExecutionItemIds.ToList();
        // A scalar projection: the walk needs a handful of fields per cause, and materialising execution items
        // to answer it would load attribute graphs for every cause in a cascade.
        var summaries = await Repository.Database.ActivityRunProfileExecutionItems
            .AsNoTracking()
            .Where(r => ids.Contains(r.Id))
            .Select(r => new CausalChainItemSummary
            {
                Id = r.Id,
                ObjectChangeType = r.ObjectChangeType,
                ConnectedSystemObjectId = r.ConnectedSystemObjectId,
                ActivityExecuted = r.Activity.Executed,
                ConnectedSystemId = r.Activity.ConnectedSystemId,
                ExternalIdSnapshot = r.ExternalIdSnapshot
            })
            .ToListAsync();

        return summaries.ToDictionary(s => s.Id);
    }

    /// <summary>
    /// The import event that last changed a Connected System Object at or before the given Activity time,
    /// excluding the asking item itself (#1223).
    /// </summary>
    public async Task<CausalSourceImportEvent?> GetLatestImportItemForCsoAsync(
        Guid connectedSystemObjectId, DateTime atOrBeforeActivityExecuted, Guid excludeRunProfileExecutionItemId)
    {
        return await GetLatestImportEventAsync(
            Repository.Database.ActivityRunProfileExecutionItems
                .Where(r => r.ConnectedSystemObjectId == connectedSystemObjectId),
            atOrBeforeActivityExecuted, excludeRunProfileExecutionItemId);
    }

    /// <summary>
    /// The source-import hop's degraded key (#1495): the same event as
    /// <see cref="GetLatestImportItemForCsoAsync"/>, found by the external ID snapshotted on the items after
    /// the record's deletion has nulled the id they would otherwise be walked on.
    /// </summary>
    public async Task<CausalSourceImportEvent?> GetLatestImportItemForExternalIdAsync(
        int connectedSystemId, string externalIdSnapshot, DateTime atOrBeforeActivityExecuted,
        Guid excludeRunProfileExecutionItemId)
    {
        return await GetLatestImportEventAsync(
            Repository.Database.ActivityRunProfileExecutionItems
                .Where(r => r.ExternalIdSnapshot == externalIdSnapshot
                    && r.Activity.ConnectedSystemId == connectedSystemId),
            atOrBeforeActivityExecuted, excludeRunProfileExecutionItemId);
    }

    /// <summary>
    /// The item types an import records, which are what the source-import hop looks for on a record's timeline. Shared
    /// by the per-item reads and the batched one (<see cref="GetLatestImportEventsForItemsAsync"/>), which must agree.
    /// </summary>
    private static readonly ObjectChangeType[] SourceImportChangeTypes =
        [ObjectChangeType.Added, ObjectChangeType.Updated, ObjectChangeType.Deleted];

    /// <summary>
    /// The latest import-side event among <paramref name="candidateRecords"/> at or before the given
    /// Activity time, excluding the asking item: the shared shape of the causal walk's two timeline keys.
    /// Between two imports in one run, the higher id, so the answer is the same on every read and matches the
    /// batched read's.
    /// </summary>
    private async Task<CausalSourceImportEvent?> GetLatestImportEventAsync(
        IQueryable<ActivityRunProfileExecutionItem> candidateRecords, DateTime atOrBeforeActivityExecuted,
        Guid excludeRunProfileExecutionItemId)
    {
        return await candidateRecords
            .AsNoTracking()
            .Where(r => r.Id != excludeRunProfileExecutionItemId
                && SourceImportChangeTypes.Contains(r.ObjectChangeType)
                && r.Activity.Executed <= atOrBeforeActivityExecuted)
            .OrderByDescending(r => r.Activity.Executed)
            .ThenByDescending(r => r.Id)
            .Select(r => new CausalSourceImportEvent
            {
                RunProfileExecutionItemId = r.Id,
                ChangeType = r.ObjectChangeType,
                DisplayName = r.DisplayNameSnapshot,
                Occurred = r.Activity.Executed,
                ConnectedSystemId = r.Activity.ConnectedSystemId,
                // The Activity model carries the system by id alone; resolve the name live. Unlike the edge
                // snapshots this is a derived hop, so a deleted system degrades the sentence rather than
                // falsifying history.
                ConnectedSystemName = Repository.Database.ConnectedSystems
                    .Where(cs => cs.Id == r.Activity.ConnectedSystemId)
                    .Select(cs => cs.Name)
                    .FirstOrDefault()
            })
            .FirstOrDefaultAsync();
    }

    public async Task<ActivityRunProfileExecutionItem?> GetActivityRunProfileExecutionItemCoreAsync(Guid id)
    {
        // The item's own row and nothing it points at: callers read its columns only, so none of the graph
        // GetActivityRunProfileExecutionItemDetailAsync loads for the portal is paid for here.
        return await Repository.Database.ActivityRunProfileExecutionItems
            .AsNoTracking()
            .SingleOrDefaultAsync(i => i.Id == id);
    }

    /// <inheritdoc />
    public async Task<List<ActivityRunProfileExecutionItemMatchCandidate>> GetMatchCandidatesAsync(Guid runProfileExecutionItemId)
    {
        return await Repository.Database.ActivityRunProfileExecutionItemMatchCandidates
            .AsNoTracking()
            .Where(c => c.ActivityRunProfileExecutionItemId == runProfileExecutionItemId)
            .OrderBy(c => c.Ordinal)
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<ActivityRunProfileExecutionItemSyncOutcome?> GetJoinedOutcomeAsync(Guid runProfileExecutionItemId)
    {
        return await Repository.Database.ActivityRunProfileExecutionItemSyncOutcomes
            .AsNoTracking()
            .Where(o => o.ActivityRunProfileExecutionItemId == runProfileExecutionItemId
                        && o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.Joined)
            .OrderBy(o => o.Ordinal)
            .FirstOrDefaultAsync();
    }

    /// <inheritdoc />
    public async Task<List<ActivityRunProfileExecutionItemSyncOutcome>> GetSyncOutcomesAsync(Guid runProfileExecutionItemId)
    {
        return await Repository.Database.ActivityRunProfileExecutionItemSyncOutcomes
            .AsNoTracking()
            .Where(o => o.ActivityRunProfileExecutionItemId == runProfileExecutionItemId)
            .ToListAsync();
    }

    /// <inheritdoc />
    public async Task<ActivityRunProfileExecutionItem?> GetActivityRunProfileExecutionItemDetailAsync(Guid id)
    {
        // Every collection here is bounded by the item, never by the objects it touched (#2498). Change records come
        // without their attribute changes; their values are summarised and read a window at a time. The item's Connected
        // System Object is not loaded through the item: the id the item holds is history and outlives the object
        // (#2669), so callers resolve it by id.
        return await Repository.Database.ActivityRunProfileExecutionItems
            .AsNoTracking()
            .AsSplitQuery()
            // For deletions, the preserved object type supports the deletion rule display.
            .Include(q => q.ConnectedSystemObjectChange)
                .ThenInclude(c => c!.DeletedObjectType)
            .Include(q => q.MetaverseObjectChange)
            // Each outcome's staged change names the record it staged; its values are summarised like the item's.
            .Include(q => q.SyncOutcomes)
                .ThenInclude(o => o.ConnectedSystemObjectChange)
            .SingleOrDefaultAsync(q => q.Id == id);
    }
    #endregion

    #region configuration drift
    public async Task<Dictionary<int, DateTime>> GetLastFullSynchronisationStartsAsync(IList<int> connectedSystemIds)
    {
        if (connectedSystemIds.Count == 0)
            return new Dictionary<int, DateTime>();

        // TargetOperationType must be Execute: Run Profile CRUD activities carry ConnectedSystemRunType too (so the
        // run type survives the profile's deletion), and without this filter deleting a Full Synchronisation Run
        // Profile would be mistaken for having run one.
        //
        // CompleteWithWarning counts: a warning is a non-fatal operational note (e.g. a delta falling back to a full
        // import), not a reason to distrust that the run applied the configuration. Errors, failures and cancellations
        // do not count, so a system whose Full Synchronisation failed keeps reporting its changes as pending.
        return await Repository.Database.Activities
            .Where(a => a.ConnectedSystemId != null
                        && connectedSystemIds.Contains(a.ConnectedSystemId!.Value)
                        && a.TargetType == ActivityTargetType.ConnectedSystemRunProfile
                        && a.TargetOperationType == ActivityTargetOperationType.Execute
                        && a.ConnectedSystemRunType == ConnectedSystemRunType.FullSynchronisation
                        && (a.Status == ActivityStatus.Complete || a.Status == ActivityStatus.CompleteWithWarning))
            .GroupBy(a => a.ConnectedSystemId!.Value)
            .Select(g => new { ConnectedSystemId = g.Key, LastStart = g.Max(a => a.Executed) })
            .ToDictionaryAsync(x => x.ConnectedSystemId, x => x.LastStart);
    }

    public async Task<List<ConfigurationChangeImpactData>> GetConfigurationChangeImpactsSinceAsync(DateTime since, ConfigurationChangeClass minimumClass)
    {
        // A change recorded as awaiting synchronisation, applied or not, is left out (#2615). The Connected System's next
        // synchronisation carries it to the objects that already exist, so it is neither a reason to run a Full
        // Synchronisation nor, once applied, anything still to do. The recorded row names the Activity that saved the
        // change, which is how the two are matched; the drift indicator reports the waiting ones separately. Every change
        // JIM does not apply by itself (an export Attribute Flow edit, a Metaverse Attribute change) has no row and stays.
        //
        // Nor is a change the save judged to need no Full Synchronisation (#2615): an export rule's scope or Deprovisioning
        // Action change is applied by the review the save flags, at the next synchronisation of any Connected System, and has
        // no row to match. The judgement is on the Activity, and only an explicit false leaves a change out: a null is a change
        // captured before it was recorded, or one the save could not judge, and counts as it always did.
        return await Repository.Database.Activities
            .Where(a => a.Created >= since && a.ConfigurationChangeClass >= minimumClass
                        && a.ConfigurationChangeNeedsFullSynchronisation != false
                        && !Repository.Database.ConfigurationChangeSynchronisations.Any(c => c.ConfigurationChangeActivityId == a.Id))
            .Select(a => new ConfigurationChangeImpactData
            {
                When = a.Created,
                Class = a.ConfigurationChangeClass,
                Version = a.ConfigurationChangeVersion,
                ConnectedSystemId = a.ConnectedSystemId,
                SyncRuleId = a.SyncRuleId,
                MetaverseObjectTypeId = a.MetaverseObjectTypeId,
                MetaverseAttributeId = a.MetaverseAttributeId,
                ServiceSettingKey = a.ServiceSettingKey
            })
            .ToListAsync();
    }

    /// <summary>
    /// The work that moves the identity data a preview evaluated, as the target and operation each records. Named
    /// pair by pair rather than by target type alone, because a target type spans both data and configuration: a Run
    /// Profile is executed (data) but also created and edited (configuration that moves nothing until it runs), and the
    /// only Metaverse Object Activities JIM writes are an administrator's first sign-in, which no preview reasoned about.
    /// </summary>
    private static readonly ActivityTargetType[] DataMovingExecutions =
    [
        ActivityTargetType.ConnectedSystemRunProfile,
        ActivityTargetType.MetaverseObjectHousekeeping,
        ActivityTargetType.TemporalScopeReconciliation,
        ActivityTargetType.DataGeneration
    ];

    /// <summary>
    /// Connected System operations that move identity data: clearing a connector space, the data-removal half of a schema
    /// refresh, and deleting a system by either mode.
    /// </summary>
    private static readonly ActivityTargetOperationType[] DataMovingConnectedSystemOperations =
    [
        ActivityTargetOperationType.Clear,
        ActivityTargetOperationType.SchemaRefreshRemoval,
        ActivityTargetOperationType.Deprovision,
        ActivityTargetOperationType.Delete
    ];

    public async Task<ConfigurationChangePreviewStaleness> GetPreviewStalenessSinceAsync(DateTime since)
    {
        // The latest of each kind, as the Activity itself (#2022): what overtook a preview is said to the administrator
        // about to act on it, and recorded on what they then do.
        var dataChange = await LatestOvertakingActivityAsync(Repository.Database.Activities
            .Where(a => a.Created > since
                        && ((a.TargetOperationType == ActivityTargetOperationType.Execute && DataMovingExecutions.Contains(a.TargetType))
                            || (a.TargetType == ActivityTargetType.ConnectedSystem && DataMovingConnectedSystemOperations.Contains(a.TargetOperationType))
                            // A Synchronisation Rule deletion recalls its values or hands its joins over, and an export Attribute
                            // Flow removed with Recall clears what it wrote.
                            || (a.TargetType == ActivityTargetType.SynchronisationRule
                                && (a.TargetOperationType == ActivityTargetOperationType.RecallAttributeValues
                                    // A whole rule's deletion names no rule; removing one Attribute Flow names the rule it
                                    // leaves in place and moves no data itself (its recall, if any, counts on its own).
                                    // Deleting that rule later clears the Attribute Flow's SyncRuleId too, so it then
                                    // counts as well; harmless, as the rule's own deletion already makes the preview stale.
                                    || (a.TargetOperationType == ActivityTargetOperationType.Delete && a.SyncRuleId == null))))));

        // A new Synchronisation Rule carries no class (a create has nothing to diff), but it can contribute exactly
        // what a preview reported as cleared, so it counts as surely as an edit to an existing rule does.
        var configurationChange = await LatestOvertakingActivityAsync(Repository.Database.Activities
            .Where(a => a.Created > since
                        && (a.ConfigurationChangeClass >= ConfigurationChangeClass.SyncAffecting
                            || (a.TargetType == ActivityTargetType.SynchronisationRule
                                && a.TargetOperationType == ActivityTargetOperationType.Create))));

        return new ConfigurationChangePreviewStaleness(dataChange, configurationChange);
    }

    private static Task<PreviewOvertakingActivity?> LatestOvertakingActivityAsync(IQueryable<Activity> candidates) =>
        candidates
            .OrderByDescending(a => a.Created)
            .Select(a => new PreviewOvertakingActivity(a.Id, a.Created, a.TargetType, a.TargetOperationType, a.TargetName, a.TargetContext,
                a.ConnectedSystemId, a.SyncRuleId))
            .FirstOrDefaultAsync();
    #endregion

    // Bulk RPEI operations (BulkInsertRpeisAsync, BulkUpdateRpeiOutcomesAsync,
    // PersistRpeiCsoChangesAsync, DetachRpeisFromChangeTracker, UpdateActivityProgressOutOfBandAsync)
    // have been moved to PostgresData.SyncRepository.RpeiOperations.cs — they are Worker-only
    // and no longer part of the shared IActivityRepository interface.
}
