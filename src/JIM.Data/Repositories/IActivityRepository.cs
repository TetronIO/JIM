// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Preview;
using JIM.Models.Activities.DTOs;
using JIM.Models.Enums;
using JIM.Models.Scheduling;
using JIM.Models.Transactional.DTOs;
using JIM.Models.Utility;

namespace JIM.Data.Repositories;

public interface IActivityRepository
{

    public Task CreateActivityAsync(Activity activity);

    /// <summary>
    /// Persists Run Profile Execution Items (including their sync outcome trees and any Connected System Object
    /// change snapshots carried on the outcomes) for an Activity that has already been persisted via
    /// <see cref="CreateActivityAsync"/> in the same unit of work. Items must reference related entities
    /// (Connected System Objects, Pending Exports) by scalar foreign key only; the implementation severs any
    /// navigation references to pre-existing entities so they cannot be re-inserted.
    /// Intended for small batches recorded outside sync task processing (for example Metaverse Object
    /// Housekeeping); sync processors use the bulk insert path on ISyncRepository instead.
    /// </summary>
    public Task CreateActivityRunProfileExecutionItemsAsync(IReadOnlyCollection<ActivityRunProfileExecutionItem> items);

    public Task UpdateActivityAsync(Activity activity);

    public Task DeleteActivityAsync(Activity activity);

    public Task<Activity?> GetActivityAsync(Guid id);

    /// <summary>
    /// Run Profile Safeguards (#1618): the newest Activity for an Export Run Profile execution against
    /// this Connected System that is no longer InProgress, so the Connected System page can show a
    /// notice when the most recent completed export withheld anything. Null when the system has no
    /// completed Export activity yet.
    /// </summary>
    public Task<Activity?> GetLatestCompletedExportActivityAsync(int connectedSystemId);

    /// <summary>
    /// The newest Full Synchronisation of this Connected System that completed (with or without warnings), or null when
    /// it has never completed one. Read for how long a Full Synchronisation of the system takes, and for whether one has
    /// run since a preview of it (#1530). Runs that failed or were cancelled are left out: they say neither.
    /// </summary>
    public Task<Activity?> GetLatestCompletedFullSynchronisationAsync(int connectedSystemId);

    /// <summary>
    /// Gets a page's worth of direct child activities for a given parent activity ID,
    /// ordered by creation date ascending.
    /// </summary>
    public Task<PagedResultSet<Activity>> GetChildActivitiesAsync(Guid parentActivityId, int page, int pageSize);

    /// <summary>
    /// Gets a window of one Activity's direct child Activities addressed by absolute <paramref name="offset"/>
    /// and <paramref name="count"/>, for the virtualised (infinite-scroll) child-Activity grid. Ordered by
    /// creation date ascending, and shares its query core with <see cref="GetChildActivitiesAsync"/> so the two
    /// reads can never disagree on which Activities are children.
    /// </summary>
    /// <param name="parentActivityId">The parent Activity whose direct children are wanted.</param>
    /// <param name="offset">The zero-based index of the first child wanted; negative values read as zero.</param>
    /// <param name="count">How many children are wanted; clamped to the repository's window-size cap.</param>
    /// <param name="includeTotalCount">Pass false to skip counting the whole match set when the caller already
    /// holds the total; the returned total is then null rather than zero
    /// (see <see cref="RangeResultSet{T}.TotalResults"/>).</param>
    public Task<RangeResultSet<Activity>> GetChildActivitiesRangeAsync(
        Guid parentActivityId,
        int offset,
        int count,
        string? searchQuery = null,
        bool includeTotalCount = true);

    /// <summary>
    /// One identity's most recent password changes and what each Connected System did with them (#1119,
    /// requirement 25), newest change first.
    /// <para>
    /// A purpose-built read rather than another set of filters on the general Activity list: that list already
    /// takes nineteen, none of them an identity, and this panel asks a single narrow question. It also needs the
    /// parents and their children together, which the general list cannot express at all.
    /// </para>
    /// <para>
    /// Read from Activities rather than from the queue because the queue row is deleted the moment the password
    /// arrives; the queue alone would show an identity's failures and none of its successes.
    /// </para>
    /// </summary>
    /// <param name="metaverseObjectId">The identity whose password changes are wanted.</param>
    /// <param name="maximumEvents">How many changes to return, newest first. The panel shows recent history, not
    /// an archive; the Activities list is where the whole record lives.</param>
    public Task<List<PasswordSynchronisationEvent>> GetPasswordSynchronisationEventsAsync(Guid metaverseObjectId, int maximumEvents);

    /// <summary>
    /// What each Connected System did with one password change (#1635): the child Activities under the change's
    /// own Activity, oldest first, in the same shape the identity's history uses. Empty where nothing has been
    /// attempted yet, or where the Activity does not exist.
    /// </summary>
    /// <param name="changeActivityId">The Activity recording the password change.</param>
    public Task<List<PasswordSynchronisationEventOutcome>> GetPasswordSynchronisationOutcomesAsync(Guid changeActivityId);

    /// <summary>
    /// What became of each of the given Exchange changes (#2021, Phase 6): the Activities recorded under each change's
    /// own Activity, oldest first, as projections. Empty for a change nothing has been recorded under yet.
    /// </summary>
    /// <param name="changeActivityIds">The Activities recording the Exchange changes.</param>
    public Task<List<ExchangeChangeEvent>> GetExchangeChangeEventsAsync(IReadOnlyCollection<Guid> changeActivityIds);

    /// <summary>
    /// The follow-up Activities of the given Run Profile Execution Items (#2668): those whose parent is one of the
    /// items, oldest first. Untracked; empty when none of the items has any.
    /// </summary>
    public Task<List<Activity>> GetFollowUpActivitiesAsync(IReadOnlyCollection<Guid> executionItemIds);

    /// <summary>
    /// Where the follow-ups of each of the given runs stand, counted by kind and state (#2021, Phase 6): Initial
    /// Passwords and Exchange recipient changes, each judged exactly as its own follow-up reads. One grouped read
    /// whatever the size of the runs; a run with no follow-ups contributes nothing.
    /// </summary>
    /// <param name="runActivityIds">The runs' Activities.</param>
    public Task<List<FollowUpStateCount>> GetFollowUpStateCountsAsync(IReadOnlyCollection<Guid> runActivityIds);

    /// <summary>
    /// Returns a dictionary mapping each activity ID (from the provided set) to its direct child activity count.
    /// IDs with no children are omitted from the result.
    /// </summary>
    public Task<Dictionary<Guid, int>> GetChildActivityCountsAsync(IEnumerable<Guid> activityIds);

    /// <summary>
    /// Retrieves a page's worth of top-level Activities, i.e. those that do not have a parent Activity.
    /// Every filter is optional and they combine with AND; the multi-valued ones are additive/OR within
    /// themselves. Callers that want a subset of Activity kinds (Operations > History wants Worker Task
    /// Activities) express it through <paramref name="typeFilter"/> and <paramref name="operationFilter"/>.
    /// </summary>
    public Task<PagedResultSet<Activity>> GetActivitiesAsync(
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
        IEnumerable<Guid>? scheduleFilter = null);

    /// <summary>
    /// Retrieves a window of top-level Activities addressed by absolute <paramref name="startIndex"/> and
    /// <paramref name="count"/>, for virtualised (infinite-scroll) list views. Takes the same filters as
    /// <see cref="GetActivitiesAsync"/> and shares its query core, so the two reads can never disagree on
    /// which Activities match. Pass <paramref name="includeTotalCount"/> as false to skip counting the whole
    /// match set when the caller already holds the total; the returned total is then null rather than zero
    /// (see <see cref="RangeResultSet{T}.TotalResults"/>).
    /// </summary>
    public Task<RangeResultSet<Activity>> GetActivitiesRangeAsync(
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
        bool includeTotalCount = true);

    /// <summary>
    /// The distinct Connected Systems, Run Profiles and Schedules present in the Worker Task Activity
    /// history, for the Operations > History filter drop-downs.
    /// </summary>
    public Task<ActivityFilterOptions> GetWorkerTaskActivityFilterOptionsAsync();

    /// <summary>
    /// The execution durations of each requested Run Profile's most recent successful runs (Complete or
    /// CompleteWithWarning), newest first and at most <paramref name="perRunProfile"/> each. A Run Profile with no
    /// successful run is absent from the result. Feeds the Operations page's estimated start times (#2549).
    /// </summary>
    public Task<Dictionary<int, List<TimeSpan>>> GetRecentSuccessfulRunProfileDurationsAsync(
        IReadOnlyCollection<int> runProfileIds, int perRunProfile);

    public Task<PagedResultSet<ActivityRunProfileExecutionItemHeader>> GetActivityRunProfileExecutionItemHeadersAsync(
        Guid activityId,
        int page,
        int pageSize,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = false,
        IEnumerable<string>? objectTypeFilter = null,
        IEnumerable<ActivityRunProfileExecutionItemErrorType>? errorTypeFilter = null,
        IEnumerable<ActivityRunProfileExecutionItemSyncOutcomeType>? outcomeTypeFilter = null);

    /// <summary>
    /// Gets a window of one Activity's Run Profile Execution Item headers addressed by absolute
    /// <paramref name="offset"/> and <paramref name="count"/>, for the virtualised (infinite-scroll)
    /// execution-item grid. Takes the same search, sort and filters as
    /// <see cref="GetActivityRunProfileExecutionItemHeadersAsync"/> and shares its query core, so the two reads
    /// can never disagree on which items match.
    /// </summary>
    /// <param name="activityId">The Activity whose execution items are wanted.</param>
    /// <param name="offset">The zero-based index of the first item wanted; negative values read as zero.</param>
    /// <param name="count">How many items are wanted; clamped to the repository's window-size cap.</param>
    /// <param name="searchQuery">Optional case-insensitive search over the display name and external ID, live
    /// or snapshot.</param>
    /// <param name="sortBy">Optional sort key: "externalid", "displayname"/"name", "type"/"objecttype",
    /// "errortype", or the item's id (the default).</param>
    /// <param name="sortDescending">Whether the sort is descending.</param>
    /// <param name="objectTypeFilter">Optional filter for Connected System Object Type names (additive/OR
    /// within the filter).</param>
    /// <param name="errorTypeFilter">Optional filter for error types (additive/OR within the filter).</param>
    /// <param name="outcomeTypeFilter">Optional filter for sync outcome types (additive/OR within the
    /// filter).</param>
    /// <param name="includeTotalCount">Pass false to skip counting the whole match set when the caller already
    /// holds the total; the returned total is then null rather than zero
    /// (see <see cref="RangeResultSet{T}.TotalResults"/>).</param>
    public Task<RangeResultSet<ActivityRunProfileExecutionItemHeader>> GetActivityRunProfileExecutionItemHeadersRangeAsync(
        Guid activityId,
        int offset,
        int count,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = false,
        IEnumerable<string>? objectTypeFilter = null,
        IEnumerable<ActivityRunProfileExecutionItemErrorType>? errorTypeFilter = null,
        IEnumerable<ActivityRunProfileExecutionItemSyncOutcomeType>? outcomeTypeFilter = null,
        bool includeTotalCount = true);

    public Task<ActivityRunProfileExecutionStats> GetActivityRunProfileExecutionStatsAsync(Guid activityId);

    /// <summary>
    /// How many objects of one Connected System Object Type a run gave each of the named outcomes (#2618): execution items
    /// of that type only, each object counted once per outcome however many times the outcome was recorded for it.
    /// Outcomes with no items are absent from the result.
    /// </summary>
    /// <param name="activityId">The synchronisation run's Activity.</param>
    /// <param name="connectedSystemObjectTypeId">The Connected System Object Type.</param>
    /// <param name="outcomes">The outcomes to count.</param>
    public Task<Dictionary<ActivityRunProfileExecutionItemSyncOutcomeType, int>> GetSyncOutcomeCountsForObjectTypeAsync(
        Guid activityId, int connectedSystemObjectTypeId, IReadOnlyCollection<ActivityRunProfileExecutionItemSyncOutcomeType> outcomes);

    /// <summary>
    /// Gets a lightweight progress snapshot for an Activity (#202): a scalar projection of the
    /// progress fields plus an operation-type breakdown from the Activity's stat counter rows.
    /// Cheap enough to serve at a high read frequency while a run is executing; never
    /// materialises Run Profile Execution Items. Returns null when the Activity does not exist.
    /// </summary>
    public Task<ActivityProgress?> GetActivityProgressAsync(Guid activityId);

    /// <summary>
    /// The recorded phases of a Run Profile execution (#454), in run order. Empty for Activities
    /// that are not Run Profile executions, and for runs that predate phase recording.
    /// </summary>
    public Task<List<ActivityPhase>> GetActivityPhasesAsync(Guid activityId);

    /// <summary>
    /// Finalises the Activity's Run Profile execution stat counters: recomputes the stats exactly
    /// from the persisted Run Profile Execution Items and Sync Outcomes, replaces the incremental
    /// counter rows with the exact values, and sets
    /// <see cref="Activity.RunProfileExecutionStatsFinalised"/> on the passed entity (the caller's
    /// subsequent <see cref="UpdateActivityAsync"/> persists the flag alongside the terminal
    /// status). Called by the completion paths so completed Activities serve stats from stored
    /// counters instead of re-aggregating; safe to call for Activities with no execution items.
    /// </summary>
    public Task FinaliseActivityRunProfileExecutionStatsAsync(Activity activity);

    /// <summary>
    /// A Run Profile Execution Item as its portal page shows it, bounded however large the group it changed (#2498):
    /// its own row and sync outcomes; its Connected System Object with only the attribute values that name and identify
    /// it, the joined Metaverse Object's row and type; and its change records (its own, and each outcome's staged
    /// snapshot) without their attribute changes, which are read a window at a time. Null when no item has the id.
    /// </summary>
    public Task<ActivityRunProfileExecutionItem?> GetActivityRunProfileExecutionItemDetailAsync(Guid id);

    /// <summary>
    /// One Run Profile Execution Item's own row, with no navigation loaded: its error type, message and stack trace,
    /// its snapshots and the ids of what it is about. The light counterpart of
    /// <see cref="GetActivityRunProfileExecutionItemDetailAsync"/>, which loads what the portal's detail page renders.
    /// Null when no item has the id.
    /// </summary>
    public Task<ActivityRunProfileExecutionItem?> GetActivityRunProfileExecutionItemCoreAsync(Guid id);

    /// <summary>
    /// The candidates an ambiguous match recorded with a Run Profile Execution Item (#2052), in the order recorded.
    /// Empty when the item recorded none.
    /// </summary>
    public Task<List<ActivityRunProfileExecutionItemMatchCandidate>> GetMatchCandidatesAsync(Guid runProfileExecutionItemId);

    /// <summary>
    /// A Run Profile Execution Item's Joined outcome, with none of its children, so a caller can say which Object
    /// Matching Rule made the join and on what value (#2052) without loading the item's tree. Null when the item
    /// recorded no Joined outcome.
    /// </summary>
    public Task<ActivityRunProfileExecutionItemSyncOutcome?> GetJoinedOutcomeAsync(Guid runProfileExecutionItemId);

    /// <summary>
    /// Every outcome a Run Profile Execution Item recorded, flat and with no navigations loaded, so a caller can build
    /// the item's outcome tree (#2033) from <c>ParentSyncOutcomeId</c> without loading the item's graph. Empty when the
    /// item recorded none.
    /// </summary>
    public Task<List<ActivityRunProfileExecutionItemSyncOutcome>> GetSyncOutcomesAsync(Guid runProfileExecutionItemId);

    /// <summary>
    /// Loads every causal edge whose effect is one of the given Run Profile Execution Items (#1223), so the
    /// upward walk can resolve a whole level of a cascade in one round trip.
    /// </summary>
    /// <remarks>
    /// Batched by design: a cohort can hold thousands of members, and a walk that queried per member would
    /// issue thousands of round trips to render one panel.
    /// </remarks>
    public Task<List<CausalEdge>> GetCausalEdgesByEffectRunProfileExecutionItemIdsAsync(IReadOnlyCollection<Guid> effectRunProfileExecutionItemIds);

    /// <summary>
    /// Maps Pending Export ids to the Run Profile Execution Item that executed each one's export (#1528), so
    /// the upward walk can follow a confirming import back to the export it confirms.
    /// </summary>
    /// <remarks>
    /// A confirming import's edge names the Pending Export it confirms and never an item: reconciliation
    /// deletes that Pending Export moments later, so the link has to be recorded there or not at all, and
    /// pairing a confirmation to an export by Connected System Object id alone can land on the wrong cycle
    /// because an object cycles through export and import repeatedly. The Pending Export id IS the cycle.
    /// The export execution's own <see cref="CausalEdgeType.PendingExportQueueingCausedExportExecution"/>
    /// edge carries the same id, so the pair identifies the executing item exactly. Nothing is written to
    /// support this: the join was always available, and only the walk was not spending it.
    /// </remarks>
    /// <param name="pendingExportIds">The Pending Export ids named by the confirmations at one level of the walk.</param>
    /// <returns>The executing item id per Pending Export id; ids with no recorded export execution are absent.</returns>
    public Task<Dictionary<Guid, Guid>> GetExportExecutionItemIdsByPendingExportIdsAsync(IReadOnlyCollection<Guid> pendingExportIds);

    /// <summary>
    /// Summarises the given Run Profile Execution Items for the causal walk (#1223): which still exist, and
    /// what each did to which Connected System Object.
    /// </summary>
    /// <remarks>
    /// Presence in the result is the retention check. The walk needs it to tell two situations apart that are
    /// otherwise identical: a cause with no edges above it is a genuine root and the chain is complete, whereas
    /// a cause whose item has aged out of history is a chain that was cut short. Both produce no further edges;
    /// only one of them lost information, and reporting the second as the first would tell an administrator
    /// they had the whole story when they did not.
    ///
    /// The change type, Connected System Object and Activity time carried per item are what let the walk
    /// continue past a synchronisation to the import that fed it, via
    /// <see cref="GetLatestImportItemForCsoAsync"/>.
    /// </remarks>
    public Task<Dictionary<Guid, CausalChainItemSummary>> GetRunProfileExecutionItemCausalSummariesAsync(
        IReadOnlyCollection<Guid> runProfileExecutionItemIds);

    /// <summary>
    /// The import event that last changed a Connected System Object at or before the given Activity time,
    /// excluding the asking item itself: the causal walk's source-import hop (#1223). Null where no import on
    /// the record is retained, in which case the chain ends at the synchronisation instead.
    /// </summary>
    public Task<CausalSourceImportEvent?> GetLatestImportItemForCsoAsync(
        Guid connectedSystemObjectId, DateTime atOrBeforeActivityExecuted, Guid excludeRunProfileExecutionItemId);

    /// <summary>
    /// The import event that last changed the record carrying the given external ID in the given Connected
    /// System, at or before the given Activity time, excluding the asking item itself: the source-import
    /// hop's degraded key (#1495). A deletion cascade hard-deletes the Connected System Object and nulls its
    /// id on every item that processed it, so the id-keyed walk of
    /// <see cref="GetLatestImportItemForCsoAsync"/> finds nothing exactly where an administrator most needs
    /// the chain; the external ID snapshotted on each item survives the deletion and reaches the same
    /// import. Null where no import on the record is retained.
    /// </summary>
    public Task<CausalSourceImportEvent?> GetLatestImportItemForExternalIdAsync(
        int connectedSystemId, string externalIdSnapshot, DateTime atOrBeforeActivityExecuted,
        Guid excludeRunProfileExecutionItemId);

    /// <summary>
    /// Reads one level of the downward causal walk (#1811) in one round trip: every consequence of the frontier's
    /// items, grouped into cohorts and counted in the database, with each cohort's first page of members and the
    /// members that carry the walk on; and, for the frontier's items that led nowhere, why.
    /// </summary>
    /// <remarks>
    /// The hops are the recorded edges whose cause is a frontier item; the confirming import of an export a
    /// frontier item executed; the first synchronisation of the same Connected System Object after a frontier
    /// import; and outstanding work, read live: a Pending Export a frontier item staged or executed that still
    /// exists, and a deletion it scheduled that the Metaverse Object still carries.
    ///
    /// Bounded by what it reads, never by what is recorded: a cohort's count is exact however large, while its
    /// members and its continuing items come back capped.
    /// </remarks>
    /// <param name="frontier">The items whose consequences to read, each with the cohort it belongs to.</param>
    /// <param name="memberPageSize">How many members to return per cohort.</param>
    /// <param name="continuingItemLimit">How many continuing items to return per cohort.</param>
    public Task<CausalConsequenceLevel> GetCausalConsequenceLevelAsync(
        IReadOnlyList<CausalConsequenceFrontierMember> frontier, int memberPageSize, int continuingItemLimit);

    /// <summary>
    /// Pages through one cohort's members (#1811): the consequences of the given frontier items that share the
    /// cohort's values, earliest first and then by name, optionally narrowed to members whose name contains the search text.
    /// </summary>
    /// <param name="frontier">The items whose consequences form the cohort: the parent cohort's members.</param>
    /// <param name="tuple">The cohort's shared values.</param>
    /// <param name="skip">How many members to skip.</param>
    /// <param name="take">How many members to return.</param>
    /// <param name="search">Text a member's name must contain, case-insensitively, or null for every member.</param>
    /// <returns>The page of members, and how many members match in total.</returns>
    public Task<(List<CausalConsequenceMember> Members, int TotalCount)> GetCausalConsequenceCohortMembersAsync(
        IReadOnlyList<Guid> frontier, CausalConsequenceCohortTuple tuple, int skip, int take, string? search);

    /// <summary>
    /// Loads the items the downward walk shows its cohorts through (#1811): each with its sync outcomes and its Activity,
    /// so the portal can place what the item recorded on the objects it happened to and name the run that did it.
    /// </summary>
    /// <param name="runProfileExecutionItemIds">One item per cohort.</param>
    /// <returns>The items found, by id; an item since purged is simply absent.</returns>
    public Task<Dictionary<Guid, ActivityRunProfileExecutionItem>> GetCausalConsequenceRepresentativesAsync(
        IReadOnlyCollection<Guid> runProfileExecutionItemIds);

    /// <summary>
    /// Reads one page of an object's causal timeline (#2100): the execution items about it, newest first by their
    /// Activity's time and then by id, with how many there are in all.
    /// </summary>
    /// <remarks>
    /// The items about an object come from several places, taken together and counted once each:
    /// <list type="bullet">
    /// <item><description>A Connected System Object: the items that processed it while it existed; once deleted, the
    /// item its deletion record names, and the items its deletion nulled the id on, found by the external ID and
    /// Connected System that record keeps, at or before the deletion.</description></item>
    /// <item><description>A Metaverse Object: the items its change records name, under its own id while it exists and
    /// under the id its deletion re-keys them to after; the items of the Connected System Objects joined to it; the
    /// items that record it directly; and the item that scheduled its deletion.</description></item>
    /// </list>
    /// One statement, whichever applies: a live object has no deletion record, and a deleted one has nothing left
    /// under its own id. Every source is read through an index, so a page costs the same however long the object's
    /// history.
    /// </remarks>
    /// <param name="subject">The object whose timeline to read.</param>
    /// <param name="skip">How many items to skip.</param>
    /// <param name="take">How many items to return.</param>
    /// <returns>The page of items, and how many items the object's timeline holds.</returns>
    public Task<(List<CausalTimelineEntry> Entries, int TotalCount)> GetCausalTimelinePageAsync(
        CausalTimelineSubject subject, int skip, int take);

    /// <summary>
    /// Reads the given execution items as timeline entries (#2100), each with its run named: the runs that queued a
    /// Pending Export, and the items a Causality Explorer trail names.
    /// </summary>
    /// <param name="runProfileExecutionItemIds">The items to read.</param>
    /// <returns>The items found, by id; an item since purged is simply absent.</returns>
    public Task<Dictionary<Guid, CausalTimelineEntry>> GetCausalTimelineEntriesAsync(
        IReadOnlyCollection<Guid> runProfileExecutionItemIds);

    /// <summary>
    /// The source-import hop for many items in one round trip (#2100): for each item, the import that last changed its
    /// record at or before its Activity ran, exactly as <see cref="GetLatestImportItemForCsoAsync"/> and
    /// <see cref="GetLatestImportItemForExternalIdAsync"/> find it one item at a time. Found by the record's id while it
    /// exists, and by the item's external ID within its Connected System once a deletion has nulled the id.
    /// </summary>
    /// <remarks>
    /// The causal walk asks per item because it asks about one member at a time; a page of timeline rows asks about
    /// fifty at once, and the explorer must not issue a query per row to word each one's nearest cause.
    /// </remarks>
    /// <param name="runProfileExecutionItemIds">The items whose source import to find.</param>
    /// <returns>The import event per item; items with no retained import are absent.</returns>
    public Task<Dictionary<Guid, CausalSourceImportEvent>> GetLatestImportEventsForItemsAsync(
        IReadOnlyCollection<Guid> runProfileExecutionItemIds);


    /// <summary>
    /// Gets all activities associated with a schedule execution.
    /// Used by the scheduler to determine step outcomes after worker tasks have been deleted.
    /// </summary>
    public Task<List<Activity>> GetActivitiesByScheduleExecutionAsync(Guid scheduleExecutionId);

    /// <summary>
    /// Gets the Activities of a Schedule Execution whose step did not succeed (#1787): it failed outright, completed with
    /// errors, or was cancelled (<see cref="JIM.Models.Scheduling.ScheduleFailureHandling.FailedStepOutcomes"/>), ordered
    /// by step index. Warnings are not failures. Read when a run reaches its end, to decide between Complete and
    /// Complete With Error and to name each failed step.
    /// </summary>
    public Task<List<Activity>> GetFailedScheduleExecutionActivitiesAsync(Guid scheduleExecutionId);

    /// <summary>
    /// Gets all activities for a specific step within a schedule execution.
    /// A step may have multiple activities if it runs multiple Run Profiles in parallel.
    /// </summary>
    public Task<List<Activity>> GetActivitiesByScheduleExecutionStepAsync(Guid scheduleExecutionId, int stepIndex);

    /// <summary>
    /// What each Schedule Execution's tasks have left behind, keyed by execution (#1162): one
    /// observation per Activity, carrying the step it belongs to, its name and its status.
    /// </summary>
    /// <remarks>
    /// A projection rather than the Activities themselves, and batched across executions rather than
    /// queried per execution, because the Operations queue re-reads this on every progress
    /// notification. Callers that also hold the queue's Worker Tasks must discard the observations
    /// whose <see cref="ScheduleStepObservation.ActivityId"/> they already have, since a task that has
    /// started is described by both records at once.
    /// </remarks>
    public Task<Dictionary<Guid, List<ScheduleStepObservation>>> GetScheduleStepOutcomesAsync(IReadOnlyCollection<Guid> scheduleExecutionIds);

        /// <summary>
    /// Whether any Run Profile has ever been executed, in any state (in progress, complete, failed or cancelled).
    /// Backs the home page's "Run your first synchronisation" setup step, which asks only whether an administrator
    /// has run one, never how it turned out. Run Profile configuration changes (create, update, delete) carry the
    /// same <see cref="ActivityTargetType.ConnectedSystemRunProfile"/> target type as executions, so implementations
    /// must additionally require <see cref="ActivityTargetOperationType.Execute"/>.
    /// </summary>
    public Task<bool> HasAnyRunProfileExecutionAsync();

    /// <summary>
    /// Whether any of an Activity's Run Profile Execution Items left reference values unresolved (#959), under any
    /// Unresolved Reference Handling: what decides whether the Activity's page offers View Affected Objects.
    /// </summary>
    public Task<bool> HasUnresolvedReferencesAsync(Guid activityId);

    /// <summary>
    /// Gets the highest configuration-change version recorded for a configuration object, identified by its activity
    /// target type (<see cref="ActivityTargetType.ConnectedSystem"/> or <see cref="ActivityTargetType.SynchronisationRule"/>) and
    /// database id, or 0 if none exist yet. Used to assign the next per-object version when capturing a configuration
    /// snapshot; version numbers never renumber, so retention removing older entries does not affect this.
    /// </summary>
    public Task<int> GetMaxConfigurationChangeVersionAsync(ActivityTargetType targetType, int targetObjectId);

    /// <summary>
    /// Gets the highest configuration-change version recorded for a Guid-keyed configuration object (e.g. a
    /// <see cref="ActivityTargetType.Schedule"/>), identified by its activity target type and Guid database id, or 0 if
    /// none exist yet. The Guid-keyed counterpart of <see cref="GetMaxConfigurationChangeVersionAsync(ActivityTargetType,int)"/>.
    /// </summary>
    public Task<int> GetMaxConfigurationChangeVersionAsync(ActivityTargetType targetType, Guid targetObjectId);

    /// <summary>
    /// Gets the snapshot JSON of the highest configuration-change version recorded for a configuration object, or null
    /// if none exists yet. Used by the idempotent capture guard: a new capture whose snapshot is identical to the
    /// latest stored one is skipped rather than recorded as a no-change version.
    /// </summary>
    public Task<string?> GetLatestConfigurationChangeSnapshotAsync(ActivityTargetType targetType, int targetObjectId);

    /// <summary>
    /// Gets the snapshot JSON of the highest configuration-change version recorded for a Guid-keyed configuration
    /// object (e.g. a <see cref="ActivityTargetType.Schedule"/>), or null if none exists yet. The Guid-keyed
    /// counterpart of <see cref="GetLatestConfigurationChangeSnapshotAsync(ActivityTargetType,int)"/>.
    /// </summary>
    public Task<string?> GetLatestConfigurationChangeSnapshotAsync(ActivityTargetType targetType, Guid targetObjectId);

    /// <summary>
    /// Counts the versioned configuration-change activities recorded for a configuration object.
    /// </summary>
    public Task<int> GetConfigurationChangeCountAsync(ActivityTargetType targetType, int targetObjectId);

    /// <summary>
    /// Counts the versioned configuration-change activities recorded for a Guid-keyed configuration object (e.g. a
    /// <see cref="ActivityTargetType.Schedule"/>).
    /// </summary>
    public Task<int> GetConfigurationChangeCountAsync(ActivityTargetType targetType, Guid targetObjectId);

    /// <summary>
    /// Returns a page of versioned configuration-change activities for a configuration object, newest version first,
    /// each including the raw snapshot JSON so the application layer can build summaries and diffs.
    /// </summary>
    public Task<List<ConfigurationChangeActivityData>> GetConfigurationChangeActivitiesAsync(ActivityTargetType targetType, int targetObjectId, int skip, int take);

    /// <summary>
    /// Returns a page of versioned configuration-change activities for a Guid-keyed configuration object, newest
    /// version first. The Guid-keyed counterpart of
    /// <see cref="GetConfigurationChangeActivitiesAsync(ActivityTargetType,int,int,int)"/>.
    /// </summary>
    public Task<List<ConfigurationChangeActivityData>> GetConfigurationChangeActivitiesAsync(ActivityTargetType targetType, Guid targetObjectId, int skip, int take);

    /// <summary>
    /// Returns the configuration-change activity for a specific version of a configuration object, or null if absent.
    /// </summary>
    public Task<ConfigurationChangeActivityData?> GetConfigurationChangeActivityByVersionAsync(ActivityTargetType targetType, int targetObjectId, int version);

    /// <summary>
    /// Returns the configuration-change activity for a specific version of a Guid-keyed configuration object, or null
    /// if absent.
    /// </summary>
    public Task<ConfigurationChangeActivityData?> GetConfigurationChangeActivityByVersionAsync(ActivityTargetType targetType, Guid targetObjectId, int version);

    /// <summary>
    /// Returns the configuration-change activity for the highest version below <paramref name="version"/> (the
    /// immediate predecessor), or null if none exists. Used to diff a version against the one before it.
    /// </summary>
    public Task<ConfigurationChangeActivityData?> GetConfigurationChangeActivityBeforeVersionAsync(ActivityTargetType targetType, int targetObjectId, int version);

    /// <summary>
    /// Returns the configuration-change activity for the highest version below <paramref name="version"/> of a
    /// Guid-keyed configuration object, or null if none exists.
    /// </summary>
    public Task<ConfigurationChangeActivityData?> GetConfigurationChangeActivityBeforeVersionAsync(ActivityTargetType targetType, Guid targetObjectId, int version);

    /// <summary>
    /// Gets the highest configuration-change version recorded for a string-keyed configuration object (e.g. a
    /// <see cref="ActivityTargetType.ServiceSetting"/>, keyed by its setting key), or 0 if none exist yet. The
    /// string-keyed counterpart of <see cref="GetMaxConfigurationChangeVersionAsync(ActivityTargetType,int)"/>.
    /// </summary>
    public Task<int> GetMaxConfigurationChangeVersionAsync(ActivityTargetType targetType, string targetObjectKey);

    /// <summary>
    /// Gets the snapshot JSON of the highest configuration-change version recorded for a string-keyed configuration
    /// object (e.g. a <see cref="ActivityTargetType.ServiceSetting"/>), or null if none exists yet. The string-keyed
    /// counterpart of <see cref="GetLatestConfigurationChangeSnapshotAsync(ActivityTargetType,int)"/>.
    /// </summary>
    public Task<string?> GetLatestConfigurationChangeSnapshotAsync(ActivityTargetType targetType, string targetObjectKey);

    /// <summary>
    /// Gets the snapshot JSON of the configuration that was in force for a configuration object at a point in time: the
    /// highest version recorded before <paramref name="at"/>. Null when no version was recorded before then, i.e. the
    /// object was created (or first captured) afterwards. Used by the configuration drift indicator (#2973) to compare the
    /// configuration the last Full Synchronisation ran with against the current one, so a change that has since been undone
    /// is not reported.
    /// </summary>
    public Task<string?> GetConfigurationChangeSnapshotInForceAsync(ActivityTargetType targetType, int targetObjectId, DateTime at);

    /// <summary>
    /// The string-keyed counterpart of
    /// <see cref="GetConfigurationChangeSnapshotInForceAsync(ActivityTargetType,int,DateTime)"/>, for a Service Setting.
    /// </summary>
    public Task<string?> GetConfigurationChangeSnapshotInForceAsync(ActivityTargetType targetType, string targetObjectKey, DateTime at);

    /// <summary>
    /// Counts the versioned configuration-change activities recorded for a string-keyed configuration object (e.g. a
    /// <see cref="ActivityTargetType.ServiceSetting"/>).
    /// </summary>
    public Task<int> GetConfigurationChangeCountAsync(ActivityTargetType targetType, string targetObjectKey);

    /// <summary>
    /// Returns a page of versioned configuration-change activities for a string-keyed configuration object, newest
    /// version first. The string-keyed counterpart of
    /// <see cref="GetConfigurationChangeActivitiesAsync(ActivityTargetType,int,int,int)"/>.
    /// </summary>
    public Task<List<ConfigurationChangeActivityData>> GetConfigurationChangeActivitiesAsync(ActivityTargetType targetType, string targetObjectKey, int skip, int take);

    /// <summary>
    /// Returns the configuration-change activity for a specific version of a string-keyed configuration object, or
    /// null if absent.
    /// </summary>
    public Task<ConfigurationChangeActivityData?> GetConfigurationChangeActivityByVersionAsync(ActivityTargetType targetType, string targetObjectKey, int version);

    /// <summary>
    /// Returns the configuration-change activity for the highest version below <paramref name="version"/> of a
    /// string-keyed configuration object, or null if none exists.
    /// </summary>
    public Task<ConfigurationChangeActivityData?> GetConfigurationChangeActivityBeforeVersionAsync(ActivityTargetType targetType, string targetObjectKey, int version);

    /// <summary>
    /// Queries the database for RPEI error counts for an activity, returning the total number of
    /// RPEIs with errors, the total number of RPEIs, and the number of UnhandledError RPEIs.
    /// Used to determine activity completion status (success/warning/failure) without loading
    /// RPEIs into memory.
    /// </summary>
    public Task<ActivityRpeiErrorCounts> GetActivityRpeiErrorCountsAsync(Guid activityId);

    /// <summary>
    /// Atomically increments <c>AttemptCount</c> and advances <c>LastSeen</c> on the aggregated failed-authentication
    /// Activity row matching (TargetType Authentication, <paramref name="apiKeyPrefix"/>, <paramref name="clientIp"/>,
    /// <paramref name="reason"/>, <paramref name="windowStart"/>). Callers must normalise a null API key prefix or
    /// client IP to <see cref="string.Empty"/> before calling, matching the partial unique index's dedup contract
    /// (Postgres unique indexes treat NULLs as distinct from one another).
    /// </summary>
    /// <returns>True if a matching row was found and incremented; false if no row exists yet for this window bucket
    /// (the caller must then create one).</returns>
    public Task<bool> IncrementAggregatedFailedAuthenticationAsync(string apiKeyPrefix, string clientIp, string reason, DateTime windowStart, DateTime lastSeen);

    /// <summary>
    /// Atomically increments <c>AttemptCount</c> and advances <c>LastSeen</c> on the aggregated refusal Activity for a run
    /// refused because synchronisation was paused (#1619): the row of target type Synchronisation and operation Refuse Run whose
    /// <c>AggregationWindowStart</c> is <paramref name="pausedAt"/> (which ties it to one pause), initiated by the given
    /// principal, for the given Run Profile or Schedule. Exactly one of <paramref name="connectedSystemRunProfileId"/> and
    /// <paramref name="scheduleId"/> identifies the target.
    /// </summary>
    /// <returns>True if a matching row was found and incremented; false if none exists yet for this pause, initiator and target
    /// (the caller must then create one).</returns>
    public Task<bool> IncrementAggregatedSynchronisationRefusalAsync(DateTime pausedAt, ActivityInitiatorType initiatedByType, Guid? initiatedById,
        int? connectedSystemRunProfileId, Guid? scheduleId, DateTime lastSeen);

    /// <summary>
    /// Adds a SCIM request tally to its window's summary Activity, in one atomic update: the counts are added, the
    /// first and last seen times widened, the latest rejection replaced when the tally has one, and the status raised
    /// to complete-with-warning once anything has been rejected.
    /// </summary>
    /// <returns>True if the window's Activity existed and was updated; false if the caller must create it.</returns>
    public Task<bool> AddToScimRequestSummaryAsync(JIM.Models.Scim.ScimRequestTally tally, JIM.Models.Localisation.JimMessage? warning);

    /// <summary>
    /// The requests a Connected System's SCIM endpoint rejected, across every key, in the SCIM request summary
    /// windows that began at or after <paramref name="since"/>.
    /// </summary>
    public Task<int> GetScimRequestRejectionsSinceAsync(int connectedSystemId, DateTime since, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns, for each of the given Connected Systems that has one, the <see cref="Activity.Executed"/> time of its
    /// most recent successfully completed Full Synchronisation. Systems that have never completed one are absent from
    /// the dictionary rather than carrying a sentinel date, so callers must distinguish "never" from "long ago".
    ///
    /// Runs that failed, errored or were cancelled do not count: a Full Synchronisation that did not finish cleanly
    /// cannot be relied on to have applied the configuration, so treating it as a reference point would hide real
    /// pending changes.
    /// </summary>
    public Task<Dictionary<int, DateTime>> GetLastFullSynchronisationStartsAsync(IList<int> connectedSystemIds);

    /// <summary>
    /// Returns the target columns and classification of every configuration change recorded at or after
    /// <paramref name="since"/> whose class is at least <paramref name="minimumClass"/>, for the caller to attribute
    /// to the Connected Systems it affects.
    ///
    /// Unlike the per-object configuration history queries, this deliberately does not require a captured version:
    /// deletions are recorded without one and are precisely the changes that most need surfacing.
    ///
    /// A change recorded as awaiting synchronisation (#2615), applied or not, is left out: the Connected System's next
    /// synchronisation applies it, so it is not a reason to run a Full Synchronisation. Those are reported separately, as
    /// <see cref="IConnectedSystemRepository.GetConfigurationChangesAwaitingSynchronisationAsync"/>.
    ///
    /// A change the save judged to need no Full Synchronisation (<see cref="Activity.ConfigurationChangeNeedsFullSynchronisation"/>
    /// false, such as an export rule's scope change, which the export review applies) is left out too. A null judgement
    /// counts.
    /// </summary>
    public Task<List<ConfigurationChangeImpactData>> GetConfigurationChangeImpactsSinceAsync(DateTime since, ConfigurationChangeClass minimumClass);

    /// <summary>
    /// What has happened since <paramref name="since"/> that could change a configuration change preview's answer
    /// (#134): the latest data-moving Activity (a run, housekeeping, a connector space cleared, a system deleted) and
    /// the latest configuration change that can change synchronisation outcomes, each null when there has been none.
    /// Previews and reads are neither.
    /// </summary>
    public Task<ConfigurationChangePreviewStaleness> GetPreviewStalenessSinceAsync(DateTime since);
}