// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Models.Localisation;
using JIM.Application.Interfaces;
using JIM.Application.Servers.Preview;
using JIM.Models.Activities;
using JIM.Models.Preview;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using JIM.Models.Utility;
using Serilog;
using System.Text.Json;

namespace JIM.Application.Servers;

/// <summary>
/// Runs a configuration change preview: everything that is the same whatever surface is being previewed. Adapters
/// answer "what would this do?"; this server decides when to ask, what to record, how to summarise the answer, and
/// what an administrator is told when any of it goes wrong.
///
/// Two rules shape the whole class:
///
/// **A failed preview is failed, not partial.** An evaluation that dies halfway through has seen an arbitrary
/// subset of the population. Nothing computed from that subset is persisted, because a summary drawn from it would
/// under-count without saying so, and an under-count that looks authoritative is worse than no answer: it is the
/// mechanism by which a change gets approved as safe.
///
/// **Progress belongs on the Activity.** The `trg_activities_notify_progress` trigger watches the Activity's
/// Status, Message, ObjectsProcessed and ObjectsToProcess columns and nothing else. Stage transitions recorded only
/// on the preview row would raise no notification and leave the panel silent, so every stage change writes to both.
/// </summary>
public class ConfigurationChangePreviewServer
{
    /// <summary>
    /// How many delta rows are kept per summary group when the result is capped. Per-group rather than global so
    /// every group stays drillable: one enormous group under a global cap would starve every other group of rows,
    /// and the small, surprising group is usually the one worth reading.
    /// </summary>
    public const int MaximumDeltasPerGroup = 1_000;

    /// <summary>
    /// How often, in delta rows, evaluation progress is written back to the Activity. Every row would be a write per
    /// object; the notification listener already coalesces bursts over a 200 ms window, so a finer interval would
    /// buy the panel nothing and cost the database a great deal.
    /// </summary>
    private const int ProgressReportingInterval = 500;

    private readonly JimApplication _application;
    private readonly ConfigurationChangePreviewAdapterRegistry _adapters;

    public ConfigurationChangePreviewServer(JimApplication application, ConfigurationChangePreviewAdapterRegistry adapters)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _adapters = adapters ?? throw new ArgumentNullException(nameof(adapters));
    }

    /// <summary>
    /// Runs small previews in the host's own process. Set by JIM.Web at startup, following the same pattern as
    /// <see cref="JimApplication.CredentialProtection"/>: the implementation lives in the presentation host and
    /// cannot be constructed from here. Null in JIM.Worker and JIM.Scheduler, and in any host that has not
    /// registered one, in which case every preview goes to the worker; slower for a small preview, never wrong.
    /// </summary>
    public IConfigurationChangePreviewBackgroundRunner? BackgroundRunner { get; set; }

    /// <summary>
    /// Whether <paramref name="surface"/> can be previewed at all. Surfaces with no adapter keep the save-time
    /// acknowledgement and offer no preview; callers ask this rather than discovering it from an exception.
    /// </summary>
    public bool CanPreview(ConfigurationChangePreviewSurface surface) => _adapters.HasAdapterFor(surface);

    /// <summary>
    /// The type a proposal for <paramref name="surface"/> must be, as its adapter declares it. Exposed so
    /// JIM.Worker can reconstruct a queued proposal without the payload having to name its own type.
    /// </summary>
    /// <exception cref="InvalidOperationException">No adapter serves the surface.</exception>
    public Type GetProposalType(ConfigurationChangePreviewSurface surface) => _adapters.Get(surface).ProposalType;

    /// <summary>
    /// Starts a preview and sets its remaining stages running, wherever they belong. The single entry point a
    /// surface calls: where a preview executes is a capacity decision the framework makes from the adapter's cost
    /// estimate, and no caller should have to make it, or be able to get it wrong.
    /// </summary>
    public async Task<ConfigurationChangePreviewStartResult> StartAndDispatchPreviewAsync(ConfigurationChangePreviewRequest request)
    {
        var result = await StartPreviewAsync(request);

        // A proposal that cannot be applied, or a validation stage that failed, has already settled the preview.
        if (result.Failed || result.IsBlocked)
            return result;

        await DispatchAsync(result.ActivityId, request, result.Estimate!);
        return result;
    }

    /// <summary>
    /// What a preview would cost, without starting one. Exists for the informed choice a surface offers before a
    /// large preview runs: the administrator has to be told the row count and storage before being asked whether to
    /// keep all of it, and an estimate that created an Activity would leave one behind every time they declined.
    ///
    /// The adapter's own contract requires this to be cheap (set-based SQL, never a scan), which is what makes it
    /// reasonable to ask twice: once here, and once inside <see cref="StartPreviewAsync"/> where the dispatch
    /// decision needs it.
    /// </summary>
    /// <exception cref="InvalidOperationException">No adapter serves the requested surface.</exception>
    public async Task<PreviewCostEstimate> EstimatePreviewCostAsync(ConfigurationChangePreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Guid.Empty rather than an invented id: nothing here persists a row, and an adapter that used the id would
        // be reaching for an Activity that does not exist.
        return await _adapters.Get(request.Surface).EstimateCostAsync(BuildContext(request, Guid.Empty));
    }

    /// <summary>
    /// A preview's own row: stage statuses and timings, the estimate, the cap decision. Null when no preview exists
    /// for the Activity, which is also what a caller sees once retention has removed it.
    /// </summary>
    public async Task<ConfigurationChangePreview?> GetPreviewAsync(Guid activityId) =>
        await _application.Repository.ConfigurationChangePreviews.GetPreviewAsync(activityId);

    /// <summary>
    /// The most recently started preview of <paramref name="surface"/> for a Connected System, with its Activity, or
    /// null when there has been none. How a host finds the preview it started again after the administrator has
    /// navigated away and come back, so a running preview is reattached rather than started twice (#134).
    /// </summary>
    public async Task<ConfigurationChangePreview?> GetLatestConnectedSystemPreviewAsync(ConfigurationChangePreviewSurface surface, int connectedSystemId) =>
        await _application.Repository.ConfigurationChangePreviews.GetLatestConnectedSystemPreviewAsync(surface, connectedSystemId);

    /// <summary>
    /// Whether <paramref name="activityId"/> is a preview of <paramref name="surface"/> for the given Connected System.
    /// How a change citing a preview is checked at the boundary (#134): a deletion recording another system's preview,
    /// or a preview of a different kind of change, as the one that informed it would make its audit trail say
    /// something untrue.
    /// </summary>
    public async Task<bool> IsConnectedSystemPreviewAsync(Guid activityId, ConfigurationChangePreviewSurface surface, int connectedSystemId)
    {
        var preview = await _application.Repository.ConfigurationChangePreviews.GetPreviewAsync(activityId);
        if (preview?.Surface != surface)
            return false;

        var activity = await _application.Repository.Activity.GetActivityAsync(activityId);
        return activity is { TargetOperationType: ActivityTargetOperationType.Preview } && activity.ConnectedSystemId == connectedSystemId;
    }

    /// <summary>
    /// The most recently started preview of <paramref name="surface"/> for a Synchronisation Rule, with its Activity, or null
    /// when there has been none. How a host finds the deletion preview it started again after the administrator has navigated
    /// away and come back, so a running preview is reattached rather than started twice.
    /// </summary>
    public async Task<ConfigurationChangePreview?> GetLatestSyncRulePreviewAsync(ConfigurationChangePreviewSurface surface, int syncRuleId) =>
        await _application.Repository.ConfigurationChangePreviews.GetLatestSyncRulePreviewAsync(surface, syncRuleId);

    /// <summary>
    /// Whether <paramref name="activityId"/> is a preview of <paramref name="surface"/> for the given Synchronisation Rule that
    /// previewed the same option the change is making. How a deletion citing a preview is checked at the boundary: the
    /// deletion's two options do different things, so a Recall preview recorded against a Keep deletion (or another rule's
    /// preview, or one of a different kind of change) would make the audit trail say something untrue.
    /// </summary>
    /// <param name="keepContributedValues">The deletion's option. The previewed option is read from the proposal the preview
    /// stored, and a preview that stored none cannot be shown to match, so it is not accepted.</param>
    public async Task<bool> IsSyncRulePreviewAsync(Guid activityId, ConfigurationChangePreviewSurface surface, int syncRuleId, bool keepContributedValues)
    {
        var preview = await _application.Repository.ConfigurationChangePreviews.GetPreviewAsync(activityId);
        if (preview?.Surface != surface)
            return false;

        var activity = await _application.Repository.Activity.GetActivityAsync(activityId);
        if (activity is not { TargetOperationType: ActivityTargetOperationType.Preview } || activity.SyncRuleId != syncRuleId)
            return false;

        if (string.IsNullOrWhiteSpace(preview.ProposedConfigurationSnapshot))
            return false;

        try
        {
            var proposal = JsonSerializer.Deserialize<SyncRuleDeletionProposal>(preview.ProposedConfigurationSnapshot);
            return proposal != null && proposal.KeepContributedValues == keepContributedValues;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether anything has happened since the preview started that could change its answer: a run or object edit
    /// (the data it read has moved), or a configuration change that can change synchronisation outcomes (#134).
    /// Measured from the start, not the finish, because a run during the preview moved data it may already have read.
    /// </summary>
    /// <exception cref="InvalidOperationException">No preview Activity has this id.</exception>
    public async Task<ConfigurationChangePreviewStaleness> GetPreviewStalenessAsync(Guid activityId)
    {
        var activity = await _application.Repository.Activity.GetActivityAsync(activityId)
            ?? throw new InvalidOperationException($"No preview Activity {activityId} exists to judge the staleness of.");
        return await _application.Repository.Activity.GetPreviewStalenessSinceAsync(activity.Created);
    }

    /// <summary>
    /// Records the preview a change cites on the Activity recording the change (#2022): the link itself and, where
    /// something has happened since the preview started that could move its answer, when and what. Every path that
    /// makes a change citing a Connected System preview (a run, a deletion) records it here, so the portal, the REST
    /// API and PowerShell record the same thing for the same situation.
    /// </summary>
    /// <remarks>
    /// An out-of-date preview is recorded as such rather than refused or dropped. Staleness is judged across the whole
    /// deployment, so in any system with a schedule a preview is usually overtaken by the time someone acts on it;
    /// refusing would stop a scripted preview-then-run whenever a schedule ran in between, and dropping the link would
    /// say no preview was read. Whether the preview describes this change at all is the boundary's question, asked
    /// before this is called.
    /// </remarks>
    /// <param name="change">The Activity of the change, not yet saved.</param>
    /// <param name="previewActivityId">The preview the change cites, or null when it cites none.</param>
    /// <returns>What to tell the caller when the preview was out of date; otherwise null.</returns>
    public async Task<string?> RecordCitedPreviewAsync(Activity change, Guid? previewActivityId)
    {
        ArgumentNullException.ThrowIfNull(change);

        change.PreviewActivityId = previewActivityId;
        if (previewActivityId is not { } previewId)
            return null;

        // Retention can remove the preview between the boundary's check and this record. The change must not fail
        // part-way through (a deletion has fenced its system by now) over audit detail that can no longer be read.
        var preview = await _application.Repository.Activity.GetActivityAsync(previewId);
        if (preview == null)
        {
            Log.Warning("RecordCitedPreviewAsync: Cited preview {PreviewActivityId} no longer exists; recording the link without judging its staleness",
                previewId);
            return null;
        }

        var staleness = await _application.Repository.Activity.GetPreviewStalenessSinceAsync(preview.Created);
        if (!staleness.IsStale)
            return null;

        change.PreviewOvertakenAt = staleness.OvertakenAt;
        change.PreviewOvertakenBy = staleness.Describe();
        return $"The preview {previewId} was out of date ({change.PreviewOvertakenBy} after it started). " +
               "The change goes ahead and its Activity records that the preview informing it was out of date.";
    }

    /// <summary>
    /// A preview's summary groups, largest first: the landing view.
    /// </summary>
    public async Task<List<ConfigurationChangePreviewGroup>> GetPreviewGroupsAsync(Guid activityId) =>
        await _application.Repository.ConfigurationChangePreviews.GetPreviewGroupsAsync(activityId);

    /// <summary>
    /// A page of drill-down rows, optionally restricted to one summary group and to a text search over the columns
    /// the drill-down renders.
    /// </summary>
    public async Task<PagedResultSet<ConfigurationChangePreviewDelta>> GetPreviewDeltasAsync(Guid activityId, Guid? groupId, int page, int pageSize,
        string? search = null) =>
        await _application.Repository.ConfigurationChangePreviews.GetPreviewDeltasAsync(activityId, groupId, page, pageSize, search);

    /// <summary>
    /// Cancels a running preview. Previews running in this process stop directly; the rest are cancelled through
    /// their worker task, which the worker acts on at its next pass.
    /// </summary>
    /// <returns>False when no running preview was found to cancel, in which case it has already finished.</returns>
    public async Task<bool> CancelPreviewAsync(Guid activityId)
    {
        if (BackgroundRunner?.Cancel(activityId) == true)
            return true;

        var workerTask = await _application.Tasking.GetWorkerTaskByActivityIdAsync(activityId);
        if (workerTask is null)
            return false;

        // Request rather than cancel outright: a task the worker is already processing has to be told to stop and
        // given the chance to record that it did, which cancelling the record from underneath it would not allow.
        await _application.Tasking.RequestWorkerTaskCancellationAsync(workerTask.Id);
        return true;
    }

    private async Task DispatchAsync(Guid activityId, ConfigurationChangePreviewRequest request, PreviewCostEstimate estimate)
    {
        var threshold = await _application.ServiceSettings.GetConfigurationChangePreviewWorkerThresholdAsync();
        var runHere = BackgroundRunner is not null && estimate.AffectedObjects <= threshold;

        if (runHere)
        {
            BackgroundRunner!.Enqueue(activityId, request);
            Log.Debug("DispatchAsync: Preview {ActivityId} runs in this process ({Estimate} objects estimated, threshold {Threshold})",
                activityId, estimate.AffectedObjects, threshold);
            return;
        }

        await QueueWorkerTaskAsync(activityId, request, estimate, threshold);
    }

    private async Task QueueWorkerTaskAsync(Guid activityId, ConfigurationChangePreviewRequest request,
        PreviewCostEstimate estimate, int threshold)
    {
        var adapter = _adapters.Get(request.Surface);
        if (!adapter.ProposalType.IsInstanceOfType(request.ProposedConfiguration))
        {
            throw new InvalidOperationException(
                $"The proposed configuration for {request.Surface} is a {request.ProposedConfiguration.GetType().Name}, " +
                $"but its adapter declares {adapter.ProposalType.Name}. A proposal that cannot be serialised as the " +
                "declared type cannot be handed to JIM.Worker.");
        }

        var activity = await _application.Activities.GetActivityAsync(activityId)
                       ?? throw new InvalidOperationException($"Configuration change preview {activityId} has no Activity.");

        var workerTask = new ConfigurationChangePreviewWorkerTask
        {
            Surface = request.Surface,
            TargetId = request.TargetId,
            TargetGuidId = request.TargetGuidId,
            TargetName = request.TargetName,
            ProposedConfigurationPayload = JsonSerializer.Serialize(request.ProposedConfiguration, adapter.ProposalType),
            InitiatedByType = request.InitiatedByType,
            InitiatedById = request.InitiatedById,
            InitiatedByName = request.InitiatedByName,

            // The preview's Activity already exists; this task attaches to it rather than creating another, which
            // is what makes validation and evaluation one Activity rather than two unrelated ones.
            Activity = activity
        };

        var preview = await _application.Repository.ConfigurationChangePreviews.GetPreviewAsync(activityId);
        if (preview is not null)
        {
            preview.DispatchedToWorker = true;
            await _application.Repository.ConfigurationChangePreviews.UpdatePreviewAsync(preview);
        }

        await _application.Tasking.CreateWorkerTaskAsync(workerTask);
        Log.Debug("QueueWorkerTaskAsync: Preview {ActivityId} queued for JIM.Worker ({Estimate} objects estimated, threshold {Threshold})",
            activityId, estimate.AffectedObjects, threshold);
    }

    /// <summary>
    /// Creates the preview's Activity and runs stage 1 (validation) in the caller's thread, so a proposal that
    /// cannot be applied says so immediately instead of after an evaluation that could never have meant anything.
    ///
    /// The remaining stages are not started here. The caller runs them via
    /// <see cref="RunPreviewAsync"/>, in this process or in JIM.Worker; both paths execute the same code and write
    /// the same rows.
    /// </summary>
    /// <exception cref="InvalidOperationException">No adapter serves the requested surface.</exception>
    public async Task<ConfigurationChangePreviewStartResult> StartPreviewAsync(ConfigurationChangePreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Resolved before anything is persisted: a surface with no adapter is a caller error, and failing here
        // leaves no half-born preview Activity behind to explain.
        var adapter = _adapters.Get(request.Surface);

        var activity = BuildActivity(request);
        await _application.Activities.CreateActivityWithTriadAsync(activity, request.InitiatedByType, request.InitiatedById, request.InitiatedByName);

        var preview = new ConfigurationChangePreview
        {
            ActivityId = activity.Id,
            Surface = request.Surface,
            ProposedConfigurationSnapshot = request.ProposedConfigurationSnapshot ?? SnapshotOf(request.ProposedConfiguration),
            RequestedDeltaPersistence = request.DeltaPersistence,
            ValidationStatus = ConfigurationChangePreviewStageStatus.InProgress,
            ValidationStarted = DateTime.UtcNow
        };
        await _application.Repository.ConfigurationChangePreviews.CreatePreviewAsync(preview);

        var context = BuildContext(request, activity.Id);
        List<PreviewValidationFinding> findings;
        PreviewCostEstimate estimate;
        try
        {
            findings = await adapter.ValidateAsync(context) ?? [];
            if (findings.All(f => f.Severity != PreviewValidationSeverity.Blocking))
                findings.AddRange(await DescribeImportIncompleteConnectorSpacesAsync(adapter, context));
            preview.ValidationFindings = ConfigurationChangePreview.SerialiseValidationFindings(findings);
            preview.ValidationStatus = ConfigurationChangePreviewStageStatus.Complete;
            preview.ValidationCompleted = DateTime.UtcNow;

            if (findings.Any(f => f.Severity == PreviewValidationSeverity.Blocking))
            {
                // Nothing downstream is worth computing. Counting the objects a change would affect is a statement
                // about a change that will happen; this one cannot.
                preview.ImpactCountsStatus = ConfigurationChangePreviewStageStatus.NotApplicable;
                preview.SummaryStatus = ConfigurationChangePreviewStageStatus.NotApplicable;
                preview.DeltasStatus = ConfigurationChangePreviewStageStatus.NotApplicable;
                await _application.Repository.ConfigurationChangePreviews.UpdatePreviewAsync(preview);

                activity.MessageDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ActivityCannotBeApplied));
                await _application.Activities.CompleteActivityWithWarningAsync(activity);
                return new ConfigurationChangePreviewStartResult(activity.Id, findings);
            }

            estimate = await adapter.EstimateCostAsync(context);
            preview.EstimatedAffectedObjects = estimate.AffectedObjects;
            preview.EstimatedDeltaRows = estimate.EstimatedDeltaRows;
            await _application.Repository.ConfigurationChangePreviews.UpdatePreviewAsync(preview);
        }
        catch (Exception ex)
        {
            // Sanctioned broad catch (see src/CLAUDE.md, Activity execution boundaries): an adapter failure that
            // escaped here would leave a preview Activity in progress for ever, with nothing anywhere saying why.
            await FailPreviewAsync(preview, activity, ex, JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ActivityWhileValidating)),
                p =>
                {
                    if (p.ValidationStatus != ConfigurationChangePreviewStageStatus.Complete)
                        p.ValidationStatus = ConfigurationChangePreviewStageStatus.Failed;
                    else
                        // Validation had already finished; what failed was the cost estimate, which is stage 2's
                        // input and has no stage of its own.
                        p.ImpactCountsStatus = ConfigurationChangePreviewStageStatus.Failed;
                });
            return new ConfigurationChangePreviewStartResult(activity.Id, [], null, Failed: true);
        }

        return new ConfigurationChangePreviewStartResult(activity.Id, findings, estimate);
    }

    /// <summary>
    /// A warning for each Connector Space the preview evaluates as its synchronisation would whose Connected System is
    /// marked import incomplete (#2521, #3014): that synchronisation is refused, and the preview reads half an import.
    /// A warning rather than a block, because the preview is still worth reading for diagnosis.
    /// </summary>
    private async Task<List<PreviewValidationFinding>> DescribeImportIncompleteConnectorSpacesAsync(
        IConfigurationChangePreviewAdapter adapter, PreviewContext context)
    {
        var warnings = new List<PreviewValidationFinding>();
        foreach (var connectedSystemId in (await adapter.GetEvaluatedConnectorSpacesAsync(context)).Distinct())
        {
            var connectedSystem = await _application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
            if (connectedSystem?.ImportIncompleteSince is null)
                continue;

            // The remedy names the selected partitions where there are any, as the Connected System page does.
            connectedSystem.Partitions = [.. await _application.ConnectedSystems.GetConnectedSystemPartitionsAsync(connectedSystem)];
            warnings.Add(new PreviewValidationFinding(PreviewValidationSeverity.Warning,
                ImportCompleteness.DescribePreviewCaveat(connectedSystem), nameof(ConnectedSystem.ImportIncompleteSince)));
            Log.Information("DescribeImportIncompleteConnectorSpacesAsync: Preview {ActivityId} ({Surface}) evaluates Connected System {ConnectedSystemId}, marked import incomplete since {Since:o}; warned.",
                context.ActivityId, context.Surface, connectedSystemId, connectedSystem.ImportIncompleteSince);
        }

        return warnings;
    }

    /// <summary>
    /// Runs stages 2 to 4: the impact counts, the summary computed from the evaluated delta stream, and the delta
    /// rows kept behind it. Returns when the preview reaches a terminal state; failures are recorded on the preview
    /// and its Activity rather than thrown, because the caller is a background task with nobody to catch them.
    /// </summary>
    /// <param name="activityId">The Activity returned by <see cref="StartPreviewAsync"/>.</param>
    /// <param name="request">
    /// The same request stage 1 ran against. Passed again rather than reconstructed, because the proposed
    /// configuration is an unsaved object that exists only in the caller's hands.
    /// </param>
    /// <param name="cancellationToken">
    /// Honoured between deltas as well as inside the adapter: an administrator who cancels has said they no longer
    /// want the answer, and an adapter that ignores its token should not be able to keep a database connection busy
    /// producing one.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// The preview does not exist, or the request describes a different surface from the one the preview was
    /// started for. Evaluating a proposal against the wrong surface's adapter would produce a confident answer to a
    /// question nobody asked.
    /// </exception>
    public async Task RunPreviewAsync(Guid activityId, ConfigurationChangePreviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var preview = await _application.Repository.ConfigurationChangePreviews.GetPreviewAsync(activityId)
                      ?? throw new InvalidOperationException($"There is no configuration change preview for Activity {activityId}.");

        if (preview.Surface != request.Surface)
            throw new InvalidOperationException(
                $"Preview {activityId} was started for {preview.Surface} but the request describes {request.Surface}.");

        var activity = await _application.Activities.GetActivityAsync(activityId)
                       ?? throw new InvalidOperationException($"Configuration change preview {activityId} has no Activity.");

        if (preview.HasFailed || preview.ImpactCountsStatus == ConfigurationChangePreviewStageStatus.NotApplicable)
        {
            // Stage 1 either failed or blocked the proposal, and settled the remaining stages when it did.
            Log.Debug("RunPreviewAsync: Preview {ActivityId} settled during validation; nothing further to run", activityId);
            return;
        }

        var adapter = _adapters.Get(preview.Surface);
        var context = BuildContext(request, activityId);

        var (proceed, impactCounter) = await RunImpactCountsAsync(preview, activity, adapter, context, cancellationToken);
        if (!proceed)
            return;

        if (!await RunEvaluationAsync(preview, activity, adapter, context, impactCounter, cancellationToken))
            return;

        activity.MessageDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ActivityComplete));
        await _application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Stage 2. Proceed is false when the preview has reached a terminal state and nothing further should run. For an
    /// adapter that counts from its delta stream (<see cref="IConfigurationChangePreviewAdapter.CreateImpactCounterAsync"/>,
    /// #1530), the stage is left in progress and its counter returned, for the evaluation pass to feed and complete.
    /// </summary>
    private async Task<(bool Proceed, IPreviewImpactCounter? Counter)> RunImpactCountsAsync(ConfigurationChangePreview preview,
        Activity activity, IConfigurationChangePreviewAdapter adapter, PreviewContext context, CancellationToken cancellationToken)
    {
        preview.ImpactCountsStatus = ConfigurationChangePreviewStageStatus.InProgress;
        preview.ImpactCountsStarted = DateTime.UtcNow;
        await _application.Repository.ConfigurationChangePreviews.UpdatePreviewAsync(preview);

        activity.MessageDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ActivityCounting));
        activity.ObjectsToProcess = ClampToInt(preview.EstimatedDeltaRows);
        await _application.Activities.UpdateActivityAsync(activity);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var counter = adapter.ProducesDeltas ? await adapter.CreateImpactCounterAsync(context) : null;
            if (counter != null)
                return (true, counter);

            var counts = await adapter.CountImpactAsync(context) ?? [];
            preview.ImpactCounts = Serialise(counts);
            preview.ImpactCountsStatus = ConfigurationChangePreviewStageStatus.Complete;
            preview.ImpactCountsCompleted = DateTime.UtcNow;
            await _application.Repository.ConfigurationChangePreviews.UpdatePreviewAsync(preview);
            return (true, null);
        }
        catch (OperationCanceledException)
        {
            await CancelPreviewAsync(preview, activity,
                p => p.ImpactCountsStatus = ConfigurationChangePreviewStageStatus.Cancelled);
            return (false, null);
        }
        catch (Exception ex)
        {
            // Sanctioned broad catch (see src/CLAUDE.md, Activity execution boundaries).
            await FailPreviewAsync(preview, activity, ex, JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ActivityWhileCounting)),
                p => p.ImpactCountsStatus = ConfigurationChangePreviewStageStatus.Failed);
            return (false, null);
        }
    }

    /// <summary>
    /// Stages 3 and 4, which are one pass over one stream: the summary is computed from the same deltas that are
    /// persisted beneath it, so the two can never describe different populations. Returns false when the preview
    /// has reached a terminal state.
    /// </summary>
    /// <param name="impactCounter">
    /// Stage 2's counter, when the adapter counts from its delta stream (#1530): fed every delta of this pass, and its
    /// counts recorded only when the whole stream has been evaluated, exactly as the summary is, so a pass that fails
    /// or is cancelled midway leaves no partial count behind.
    /// </param>
    private async Task<bool> RunEvaluationAsync(ConfigurationChangePreview preview, Activity activity,
        IConfigurationChangePreviewAdapter adapter, PreviewContext context, IPreviewImpactCounter? impactCounter,
        CancellationToken cancellationToken)
    {
        if (!adapter.ProducesDeltas)
        {
            // A count-only adapter has not looked at individual objects; recording that as "no objects affected"
            // would be an answer it never gave.
            preview.SummaryStatus = ConfigurationChangePreviewStageStatus.NotApplicable;
            preview.DeltasStatus = ConfigurationChangePreviewStageStatus.NotApplicable;
            await _application.Repository.ConfigurationChangePreviews.UpdatePreviewAsync(preview);
            return true;
        }

        var startedAt = DateTime.UtcNow;
        preview.SummaryStatus = ConfigurationChangePreviewStageStatus.InProgress;
        preview.SummaryStarted = startedAt;
        preview.DeltasStatus = ConfigurationChangePreviewStageStatus.InProgress;
        preview.DeltasStarted = startedAt;
        await _application.Repository.ConfigurationChangePreviews.UpdatePreviewAsync(preview);

        activity.MessageDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ActivityEvaluating));
        await _application.Activities.UpdateActivityAsync(activity);

        // Read from the preview row, not from the request: a preview handed to JIM.Worker is run from the row, and
        // a choice that lived only in the requesting process would be silently downgraded on the way.
        var summariser = new PreviewSummariser(
            preview.RequestedDeltaPersistence == ConfigurationChangePreviewDeltaPersistence.Full ? null : MaximumDeltasPerGroup);
        try
        {
            await foreach (var delta in adapter.EvaluateDeltasAsync(context, cancellationToken).WithCancellation(cancellationToken))
            {
                // Checked here as well as inside the adapter: an adapter that ignores its token must not be able to
                // keep an abandoned preview running.
                cancellationToken.ThrowIfCancellationRequested();

                summariser.Add(delta);
                impactCounter?.Add(delta);

                if (summariser.TotalDeltas % ProgressReportingInterval == 0)
                {
                    activity.ObjectsProcessed = ClampToInt(summariser.TotalDeltas);
                    await _application.Activities.UpdateActivityAsync(activity);
                }
            }

            var groups = summariser.BuildGroups(context.ActivityId, await ResolveConnectedSystemNamesAsync(summariser));

            // Persisted only now that the stream has completed. Writing groups as they were discovered would leave
            // a preview that failed at 60% looking like a preview that finished, with counts to match.
            await _application.Repository.ConfigurationChangePreviews.CreatePreviewResultsAsync(groups);

            var completedAt = DateTime.UtcNow;
            if (impactCounter != null)
            {
                preview.ImpactCounts = Serialise(impactCounter.Build());
                preview.ImpactCountsStatus = ConfigurationChangePreviewStageStatus.Complete;
                preview.ImpactCountsCompleted = completedAt;
            }
            preview.SummaryStatus = ConfigurationChangePreviewStageStatus.Complete;
            preview.SummaryCompleted = completedAt;
            preview.DeltasStatus = ConfigurationChangePreviewStageStatus.Complete;
            preview.DeltasCompleted = completedAt;
            preview.DeltaPersistence = summariser.AnyGroupCapped
                ? ConfigurationChangePreviewDeltaPersistence.Capped
                : ConfigurationChangePreviewDeltaPersistence.Full;
            await _application.Repository.ConfigurationChangePreviews.UpdatePreviewAsync(preview);

            activity.ObjectsProcessed = ClampToInt(summariser.TotalDeltas);
            activity.ObjectsToProcess = activity.ObjectsProcessed;
            Log.Debug("RunPreviewAsync: Preview {ActivityId} evaluated {Deltas} deltas into {Groups} groups (capped: {Capped})",
                context.ActivityId, summariser.TotalDeltas, groups.Count, summariser.AnyGroupCapped);
            return true;
        }
        catch (OperationCanceledException)
        {
            await CancelPreviewAsync(preview, activity, p =>
            {
                if (impactCounter != null)
                    p.ImpactCountsStatus = ConfigurationChangePreviewStageStatus.Cancelled;
                p.SummaryStatus = ConfigurationChangePreviewStageStatus.Cancelled;
                p.DeltasStatus = ConfigurationChangePreviewStageStatus.Cancelled;
            });
            return false;
        }
        catch (Exception ex)
        {
            // Sanctioned broad catch (see src/CLAUDE.md, Activity execution boundaries).
            await FailPreviewAsync(preview, activity, ex, JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ActivityWhileEvaluating)), p =>
            {
                if (impactCounter != null)
                    p.ImpactCountsStatus = ConfigurationChangePreviewStageStatus.Failed;
                p.SummaryStatus = ConfigurationChangePreviewStageStatus.Failed;
                p.DeltasStatus = ConfigurationChangePreviewStageStatus.Failed;
            });
            return false;
        }
    }

    private async Task<IReadOnlyDictionary<int, string>> ResolveConnectedSystemNamesAsync(PreviewSummariser summariser)
    {
        if (summariser.ReferencedConnectedSystemIds.Count == 0)
            return new Dictionary<int, string>();

        return await _application.ConnectedSystems.GetConnectedSystemNamesAsync();
    }

    private async Task FailPreviewAsync(ConfigurationChangePreview preview, Activity activity, Exception exception,
        JimMessage whileDoing, Action<ConfigurationChangePreview> markStages)
    {
        markStages(preview);
        await _application.Repository.ConfigurationChangePreviews.UpdatePreviewAsync(preview);

        // The exception message is about the configuration and the failure, never about the objects evaluated:
        // delta values are personal data and must not reach an Activity's error text any more than a log line.
        Log.Error(exception, "Configuration change preview {ActivityId} failed while {WhileDoing}", activity.Id, whileDoing.ToEnglish());
        activity.MessageDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ActivityFailedWhile), whileDoing);
        await _application.Activities.FailActivityWithErrorAsync(activity, exception);
    }

    private async Task CancelPreviewAsync(ConfigurationChangePreview preview, Activity activity,
        Action<ConfigurationChangePreview> markStages)
    {
        markStages(preview);
        await _application.Repository.ConfigurationChangePreviews.UpdatePreviewAsync(preview);

        activity.MessageDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ActivityCancelled));
        await _application.Activities.CancelActivityAsync(activity);
    }

    private static Activity BuildActivity(ConfigurationChangePreviewRequest request)
    {
        var activity = new Activity
        {
            TargetType = ConfigurationChangePreviewSurfaces.ToActivityTargetType(request.Surface),
            TargetOperationType = ActivityTargetOperationType.Preview,
            TargetName = request.TargetName,
            MessageDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ActivityValidating))
        };

        // The per-target-type id column, so the preview is findable from the object it previewed. Which column that
        // is follows from the surface, exactly as it does for a configuration change Activity.
        switch (request.Surface)
        {
            // Both Synchronisation Rule surfaces land in the same column: the surface says what KIND of change was
            // previewed, and the column says which object it was about.
            case ConfigurationChangePreviewSurface.SynchronisationRule:
            case ConfigurationChangePreviewSurface.SynchronisationRuleScope:
            case ConfigurationChangePreviewSurface.SynchronisationRuleBehaviour:
            case ConfigurationChangePreviewSurface.SynchronisationRuleAttributeFlow:
            case ConfigurationChangePreviewSurface.SynchronisationRuleDeletion:
                activity.SyncRuleId = request.TargetId;
                break;
            // Every Connected System surface lands in the same column, for the same reason as the Synchronisation
            // Rule's: import scope, schema selection, deletion and a Full Synchronisation are different kinds of
            // change to one system.
            case ConfigurationChangePreviewSurface.ConnectedSystem:
            case ConfigurationChangePreviewSurface.ConnectedSystemSchema:
            case ConfigurationChangePreviewSurface.ConnectedSystemDeletion:
            case ConfigurationChangePreviewSurface.ConnectedSystemFullSynchronisation:
                activity.ConnectedSystemId = request.TargetId;
                break;
            // Object Matching is previewed per Connected System, in both modes and across the switch between them,
            // so the Activity attaches to the system rather than to whichever object type or Synchronisation Rule
            // happens to own the rules today.
            case ConfigurationChangePreviewSurface.ObjectMatching:
                activity.ConnectedSystemId = request.TargetId;
                break;
            case ConfigurationChangePreviewSurface.MetaverseObjectType:
                activity.MetaverseObjectTypeId = request.TargetId;
                break;
            case ConfigurationChangePreviewSurface.MetaverseAttribute:
                activity.MetaverseAttributeId = request.TargetId;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(request), request.Surface,
                    "Preview surface has no Activity target column. Add it here when adding the surface.");
        }

        return activity;
    }

    private static PreviewContext BuildContext(ConfigurationChangePreviewRequest request, Guid activityId) => new()
    {
        Surface = request.Surface,
        ActivityId = activityId,
        TargetId = request.TargetId,
        TargetGuidId = request.TargetGuidId,
        ProposedConfiguration = request.ProposedConfiguration,
        InitiatedByType = request.InitiatedByType,
        InitiatedById = request.InitiatedById,
        InitiatedByName = request.InitiatedByName
    };

    /// <summary>
    /// The proposal as stored with the preview, for the proposals a later change has to be checked against. Only a
    /// Synchronisation Rule deletion's, which a deletion citing the preview compares its own option with; every other surface
    /// stores a snapshot only when its caller supplies one.
    /// </summary>
    private static string? SnapshotOf(object? proposedConfiguration) =>
        proposedConfiguration is SyncRuleDeletionProposal proposal ? JsonSerializer.Serialize(proposal) : null;

    private static string Serialise<T>(List<T> values) => JsonSerializer.Serialize(values);

    private static int ClampToInt(long value) => value > int.MaxValue ? int.MaxValue : (int)value;
}
