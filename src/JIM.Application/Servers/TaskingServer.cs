// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;
using JIM.Application.Resources;
using JIM.Application.Localisation;
using JIM.Application.Services;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Operations;
using JIM.Models.Preview;
using JIM.Models.Scheduling;
using JIM.Models.Security;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using JIM.Models.Tasking.DTOs;
using JIM.Utilities;
using Serilog;

namespace JIM.Application.Servers
{
    public class TaskingServer
    {
        private JimApplication Application { get; }

        internal TaskingServer(JimApplication application)
        {
            Application = application;
        }

        public async Task<WorkerTask?> GetWorkerTaskAsync(Guid id)
        {
            return await Application.Repository.Tasking.GetWorkerTaskAsync(id);
        }

        /// <summary>
        /// The worker task tracking a given Activity, or null when none is queued or processing for it.
        /// </summary>
        public async Task<WorkerTask?> GetWorkerTaskByActivityIdAsync(Guid activityId)
        {
            return await Application.Repository.Tasking.GetWorkerTaskByActivityIdAsync(activityId);
        }

        public async Task<List<WorkerTask>> GetWorkerTasksAsync()
        {
            return await Application.Repository.Tasking.GetWorkerTasksAsync();
        }

        /// <summary>
        /// The persisted deletion task for a Connected System (any status), with its Activity, or null when
        /// none is queued or processing. Used by the fenced-system deletion exits (#809): a surviving task
        /// means the run is queued or executing (its checkpoint intact); no task on a fenced system means a
        /// run failed and its row was removed at the worker's boundary.
        /// </summary>
        public async Task<DeleteConnectedSystemWorkerTask?> GetDeleteConnectedSystemWorkerTaskAsync(int connectedSystemId)
        {
            return await Application.Repository.Tasking.GetDeleteConnectedSystemWorkerTaskAsync(connectedSystemId);
        }

        /// <summary>
        /// Retrieves a list of the current tasks, with any inherited task information formatted into the name,
        /// i.e. Connected System name and Connected System Run Profile name for a SynchronisationWorkerTask.
        /// </summary>
        public async Task<List<WorkerTaskHeader>> GetWorkerTaskHeadersAsync()
        {
            return await Application.Repository.Tasking.GetWorkerTaskHeadersAsync();
        }

        /// <summary>
        /// Creates an activity from a worker task, using the initiator triad from the task.
        /// Also copies schedule execution context if the task is part of a scheduled execution.
        /// </summary>
        /// <param name="activity">The Activity to create.</param>
        /// <param name="workerTask">The task it tracks.</param>
        /// <param name="readPause">How to read the pause in force, once per request; null where the task cannot have been flagged to run while paused.</param>
        private async Task CreateActivityFromWorkerTaskAsync(Activity activity, WorkerTask workerTask, Func<Task<SynchronisationPause?>>? readPause = null)
        {
            // A run the request said to start even though synchronisation is paused is marked on its own Activity (#1619), because
            // an Activity's message is the Worker's progress line and is cleared when the run ends. A task without the flag is never
            // marked, paused or not.
            if (workerTask.RunWhilePaused && readPause != null && await readPause() is { } pauseInForce)
            {
                activity.StartedWhilePausedBy = ActivityMessage.PausedByName(pauseInForce);
                activity.StartedWhilePausedReason = pauseInForce.Reason;
                activity.StartedWhilePausedActivityId = pauseInForce.PauseActivityId;
            }

            // Copy schedule execution context so that Activities survive worker task deletion
            // and the scheduler can query step outcomes directly from Activities.
            if (workerTask.ScheduleExecutionId.HasValue)
            {
                activity.ScheduleExecutionId = workerTask.ScheduleExecutionId;
                activity.ScheduleStepIndex = workerTask.ScheduleStepIndex;

                // Parallel steps share a step index; the step id is what tells their Activities apart when the
                // scheduler applies the failing step's own Continue On Failure setting (#1768).
                activity.ScheduleStepId = workerTask.ScheduleStepId;

                // Denormalise the producing Schedule's identity for the same durability reason (issue #1196):
                // Schedule -> ScheduleExecution cascades on delete, so an Activity that resolved its Schedule through
                // the execution would lose its attribution the moment the Schedule was deleted. The execution already
                // carries the Schedule's name denormalised, so one lookup supplies both values.
                var scheduleExecution = await Application.Scheduler.GetScheduleExecutionAsync(workerTask.ScheduleExecutionId.Value);
                if (scheduleExecution != null)
                {
                    activity.ScheduledByScheduleId = scheduleExecution.ScheduleId;
                    activity.ScheduledByScheduleName = scheduleExecution.ScheduleName;
                }
            }

            await Application.Activities.CreateActivityWithTriadAsync(
                activity,
                workerTask.InitiatedByType,
                workerTask.InitiatedById,
                workerTask.InitiatedByName);
        }

        public async Task<WorkerTaskCreationResult> CreateWorkerTaskAsync(WorkerTask workerTask)
        {
            var warnings = new List<string>();
            string? citedPreviewWarning = null;

            // The pause (#1619) is read at most once per request, and only when something here needs it: a hand-queued Run Profile
            // run (to refuse it), or a task flagged to run while paused (to mark its Activity). With synchronisation on, nothing
            // else reads it.
            SynchronisationPause? pause = null;
            var pauseRead = false;
            async Task<SynchronisationPause?> ReadPauseAsync()
            {
                if (!pauseRead)
                {
                    pause = await Application.Repository.Tasking.GetSynchronisationPauseAsync();
                    pauseRead = true;
                }

                return pause;
            }

            if (workerTask is SynchronisationWorkerTask synchronisationWorkerTask)
            {
                // A disabled Run Profile cannot run (#2740). Refused here, where every run is queued (the portal, the REST
                // API, PowerShell and Schedule steps alike), and first, since why it is disabled is the reason worth
                // giving: a Run Profile a removed partition disabled would otherwise pass the partition checks below.
                var disabledRunProfileRefusal = await GetDisabledRunProfileRefusalAsync(synchronisationWorkerTask);
                if (disabledRunProfileRefusal != null)
                {
                    Log.Warning("CreateWorkerTaskAsync: Blocking execution - {Message}", disabledRunProfileRefusal);
                    return WorkerTaskCreationResult.Failed(disabledRunProfileRefusal);
                }

                // Validate partition selections for connectors that support partitions
                var validationResult = await ValidatePartitionSelectionsAsync(synchronisationWorkerTask);
                if (validationResult.HasError)
                {
                    return WorkerTaskCreationResult.Failed(validationResult.ErrorMessage!);
                }
                if (!string.IsNullOrEmpty(validationResult.WarningMessage))
                    warnings.Add(validationResult.WarningMessage);

                // every CRUD operation requires tracking with an activity...
                // Core: only .Name and .Status are read for activity context; Run Profiles are loaded separately.
                var connectedSystem = await Application.ConnectedSystems.GetConnectedSystemCoreAsync(synchronisationWorkerTask.ConnectedSystemId);

                // A Deleting Connected System is fenced (#809): its deletion or Synchronised Deprovisioning
                // run must not race a run profile execution, so refuse to queue one. This is the single
                // choke point every run profile path (portal, REST, scheduler) queues through.
                if (connectedSystem?.Status == ConnectedSystemStatus.Deleting)
                {
                    return WorkerTaskCreationResult.Failed(
                        $"Connected System '{connectedSystem.Name}' is being deleted; run profiles cannot be executed against it.");
                }

                var runProfiles = await Application.ConnectedSystems.GetConnectedSystemRunProfilesAsync(synchronisationWorkerTask.ConnectedSystemId);
                var runProfile = runProfiles.Single(rp => rp.Id == synchronisationWorkerTask.ConnectedSystemRunProfileId);

                // The preview the administrator read before starting the run (#1530) is checked here, where every run is
                // queued, so no path records a link the others would refuse.
                if (synchronisationWorkerTask.PreviewActivityId is { } previewActivityId &&
                    await GetPreviewCitationRefusalAsync(previewActivityId, synchronisationWorkerTask.ConnectedSystemId, runProfile) is { } refusal)
                {
                    return WorkerTaskCreationResult.Failed(refusal);
                }

                // While synchronisation is paused, a run requested by hand is refused unless the request says to run while paused
                // (#1619). Placed after every other refusal, so only a run that would otherwise have been queued is refused for the
                // pause, and before its Activity exists, so a refused run leaves no Run Profile Activity for run history to mistake for
                // a run. A Schedule step is never refused here, flagged or not: whether the Schedule may run was decided when it started,
                // and one already running when the pause was applied must finish every step.
                if (synchronisationWorkerTask.ScheduleExecutionId == null
                    && !synchronisationWorkerTask.RunWhilePaused
                    && await ReadPauseAsync() is { } pauseRefusing)
                {
                    var pausedRefusal = ActivityMessage.SynchronisationPausedRefusal(pauseRefusing);
                    var pausedMessage = pausedRefusal.ToEnglish();
                    Log.Warning("CreateWorkerTaskAsync: Blocking execution of Run Profile {RunProfileId} on Connected System {ConnectedSystemId} - synchronisation is paused by {PausedBy}",
                        synchronisationWorkerTask.ConnectedSystemRunProfileId, synchronisationWorkerTask.ConnectedSystemId, LogSanitiser.Sanitise(pauseRefusing.PausedByName));
                    await Application.SynchronisationState.RecordRefusedRunAsync(pauseRefusing, pausedRefusal,
                        synchronisationWorkerTask.InitiatedByType, synchronisationWorkerTask.InitiatedById, synchronisationWorkerTask.InitiatedByName,
                        runProfile.Name, connectedSystem?.Name, runProfile.Id, scheduleId: null);
                    return WorkerTaskCreationResult.Failed(pausedMessage, WorkerTaskRefusal.SynchronisationPaused);
                }

                var activity = NewRunProfileExecutionActivity(synchronisationWorkerTask.ConnectedSystemId, connectedSystem?.Name, runProfile);

                // Judged before the run's own Activity exists, so the run cannot count as having overtaken its preview.
                citedPreviewWarning = await Application.ConfigurationChangePreviews.RecordCitedPreviewAsync(activity, synchronisationWorkerTask.PreviewActivityId);
                await CreateActivityFromWorkerTaskAsync(activity, workerTask, ReadPauseAsync);

                // associate the activity with the worker task so the worker task processor can complete the activity when done.
                workerTask.Activity = activity;
            }
            else if (workerTask is ExampleDataTemplateWorkerTask dataGenerationWorkerTask)

            {
                var template = await Application.ExampleData.GetTemplateAsync(dataGenerationWorkerTask.TemplateId) ??
                    throw new InvalidDataException("CreateWorkerTaskAsync: template not found for id " + dataGenerationWorkerTask.TemplateId);

                // every data generation operation requires tracking with an activity. A generation run is an
                // operational activity, not a configuration change, so it is recorded under the DataGeneration target
                // type (System category), distinct from the template's own configuration-change history
                // (ExampleDataTemplate). It still links to its template via ExampleDataTemplateId for context.
                var activity = new Activity
                {
                    TargetName = template.Name,
                    TargetType = ActivityTargetType.DataGeneration,
                    TargetOperationType = ActivityTargetOperationType.Execute,
                    ExampleDataTemplateId = template.Id
                };
                await CreateActivityFromWorkerTaskAsync(activity, workerTask, ReadPauseAsync);

                // associate the activity with the worker task so the worker task processor can complete the activity when done.
                workerTask.Activity = activity;
            }
            else if (workerTask is ClearConnectedSystemObjectsWorkerTask clearConnectedSystemObjectsTask)
            {
                // every crud operation requires tracking with an activity...
                // Core: only .Name is read for activity context.
                var connectedSystem = await Application.ConnectedSystems.GetConnectedSystemCoreAsync(clearConnectedSystemObjectsTask.ConnectedSystemId);

                // A Deleting Connected System is fenced (#809): its Connector Space must not be cleared while
                // its own deletion or Synchronised Deprovisioning run is in flight, mirroring the fencing
                // already applied to run profile execution above. This is the single choke point every clear
                // path (portal, REST, PowerShell) queues through.
                if (connectedSystem?.Status == ConnectedSystemStatus.Deleting)
                {
                    return WorkerTaskCreationResult.Failed(
                        $"Connected System '{connectedSystem.Name}' is being deleted; its Connector Space cannot be cleared.");
                }

                var activity = new Activity
                {
                    TargetName = connectedSystem?.Name,
                    TargetType = ActivityTargetType.ConnectedSystem,
                    TargetOperationType = ActivityTargetOperationType.Clear,
                    ConnectedSystemId = clearConnectedSystemObjectsTask.ConnectedSystemId,
                };
                await CreateActivityFromWorkerTaskAsync(activity, workerTask, ReadPauseAsync);

                // associate the activity with the worker task so the worker task processor can complete the activity when done.
                workerTask.Activity = activity;
            }
            else if (workerTask is DeleteConnectedSystemWorkerTask deleteConnectedSystemTask)
            {
                // Connected System deletion requires tracking with an activity for audit purposes.
                // The TargetName must be populated since the Connected System will be deleted.
                // Core: only .Name is read for activity context.
                // The operation type records which deletion mode ran (#809): Deprovision for Synchronised
                // Deprovisioning, Delete for the immediate deletion, so the audit trail distinguishes them.
                var connectedSystem = await Application.ConnectedSystems.GetConnectedSystemCoreAsync(deleteConnectedSystemTask.ConnectedSystemId);
                var activity = new Activity
                {
                    TargetName = connectedSystem?.Name ?? $"Connected System {deleteConnectedSystemTask.ConnectedSystemId}",
                    TargetType = ActivityTargetType.ConnectedSystem,
                    TargetOperationType = deleteConnectedSystemTask.SynchronisedDeprovisioning
                        ? ActivityTargetOperationType.Deprovision
                        : ActivityTargetOperationType.Delete,
                    ConnectedSystemId = deleteConnectedSystemTask.ConnectedSystemId,
                };

                // Carry the optional deletion reason onto the queued Activity now, so it survives to when the worker
                // runs the deletion (the reason is transient on the task and never persisted there).
                if (!string.IsNullOrWhiteSpace(deleteConnectedSystemTask.ChangeReason))
                    activity.ChangeReason = deleteConnectedSystemTask.ChangeReason.Trim();

                // Likewise the preview that informed the deletion (#134), so the Activity answers whether the
                // administrator looked first however the task ends, and whether it was out of date (#2022).
                citedPreviewWarning = await Application.ConfigurationChangePreviews.RecordCitedPreviewAsync(activity, deleteConnectedSystemTask.PreviewActivityId);

                // A finish-immediately deletion on a fenced system abandons the remaining Synchronised
                // Deprovisioning work (#809); record that on the Activity at queue time so the audit trail
                // says so however the task ends.
                if (deleteConnectedSystemTask.AbandonsDeprovisioningRun)
                    activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SynchronisedDeprovisioningAbandoned));

                await CreateActivityFromWorkerTaskAsync(activity, workerTask, ReadPauseAsync);

                // associate the activity with the worker task so the worker task processor can complete the activity when done.
                workerTask.Activity = activity;
            }
            else if (workerTask is SchemaRefreshRemovalWorkerTask schemaRefreshRemovalTask)
            {
                // The data-removal half of the schema refresh decision's Apply and Remove option (#1485) is
                // tracked with its own Activity so the queue and history carry the removal distinctly from the
                // refresh's ImportSchema Activity. Core: only .Name is read for activity context.
                var connectedSystem = await Application.ConnectedSystems.GetConnectedSystemCoreAsync(schemaRefreshRemovalTask.ConnectedSystemId);
                var activity = new Activity
                {
                    TargetName = connectedSystem?.Name,
                    TargetType = ActivityTargetType.ConnectedSystem,
                    TargetOperationType = ActivityTargetOperationType.SchemaRefreshRemoval,
                    ConnectedSystemId = schemaRefreshRemovalTask.ConnectedSystemId,
                };
                await CreateActivityFromWorkerTaskAsync(activity, workerTask, ReadPauseAsync);

                // associate the activity with the worker task so the worker task processor can complete the activity when done.
                workerTask.Activity = activity;
            }
            else if (workerTask is DeleteSyncRuleWorkerTask deleteSyncRuleTask)
            {
                // Deleting a Synchronisation Rule with contributed values (#1537) queues the recall-then-delete as the
                // rule's Delete Activity, the same Activity a deletion without a recall records, so the history shows
                // what the administrator did rather than how the worker does it; the recall's items are recorded on it.
                // The rule still exists at queue time (it is disabled, not deleted, until the task's final step), so
                // its name resolves; tolerate its absence the way the other queue branches do.
                var syncRule = await Application.ConnectedSystems.GetSyncRuleAsync(deleteSyncRuleTask.SyncRuleId);
                var connectedSystem = syncRule != null
                    ? await Application.ConnectedSystems.GetConnectedSystemCoreAsync(syncRule.ConnectedSystemId)
                    : null;
                var activity = new Activity
                {
                    TargetName = syncRule?.Name ?? $"Synchronisation Rule {deleteSyncRuleTask.SyncRuleId}",
                    TargetContext = connectedSystem?.Name,
                    TargetType = ActivityTargetType.SynchronisationRule,
                    TargetOperationType = ActivityTargetOperationType.Delete,
                    // Like the synchronous deletion, no SyncRuleId: the rule is about to cease to exist. The Connected System
                    // survives the deletion, so its id is the durable link once the rule is gone.
                    ConnectedSystemId = syncRule?.ConnectedSystemId,
                    // A deletion made as part of a larger decision parents itself under that decision's Activity.
                    ParentActivityId = deleteSyncRuleTask.ParentActivityId
                };

                // Carry the optional deletion reason onto the queued Activity now, so it survives to when the
                // worker runs (the reason is transient on the task and never persisted there).
                if (!string.IsNullOrWhiteSpace(deleteSyncRuleTask.ChangeReason))
                    activity.ChangeReason = deleteSyncRuleTask.ChangeReason.Trim();

                // Likewise the preview that informed the deletion, so the deletion's Activity answers whether the administrator
                // looked first however the task ends, and whether that preview was out of date.
                citedPreviewWarning = await Application.ConfigurationChangePreviews.RecordCitedPreviewAsync(activity, deleteSyncRuleTask.PreviewActivityId);

                await CreateActivityFromWorkerTaskAsync(activity, workerTask, ReadPauseAsync);

                // associate the activity with the worker task so the worker task processor can complete the activity when done.
                workerTask.Activity = activity;
            }
            else if (workerTask is RecallExportMappingValuesWorkerTask recallExportMappingValuesTask)
            {
                // Clearing what a removed export mapping wrote (#2826) is tracked with its own Activity, targeting the rule,
                // which survives the removal.
                var syncRule = await Application.ConnectedSystems.GetSyncRuleAsync(recallExportMappingValuesTask.SyncRuleId);
                var connectedSystem = syncRule != null
                    ? await Application.ConnectedSystems.GetConnectedSystemCoreAsync(syncRule.ConnectedSystemId)
                    : null;
                var activity = new Activity
                {
                    TargetName = syncRule?.Name ?? $"Synchronisation Rule {recallExportMappingValuesTask.SyncRuleId}",
                    TargetContext = connectedSystem?.Name,
                    TargetType = ActivityTargetType.SynchronisationRule,
                    TargetOperationType = ActivityTargetOperationType.RecallAttributeValues,
                    SyncRuleId = syncRule?.Id,
                    ConnectedSystemId = syncRule?.ConnectedSystemId,
                    // The recall belongs to the rule update that removed the mapping.
                    ParentActivityId = recallExportMappingValuesTask.ParentActivityId
                };
                await CreateActivityFromWorkerTaskAsync(activity, workerTask, ReadPauseAsync);
                workerTask.Activity = activity;
            }
            else if (workerTask is ConfigurationChangePreviewWorkerTask)
            {
                // The only task type that does NOT create its Activity. A preview's Activity already exists,
                // because stage 1 validation ran in the request path and recorded its findings against it; making
                // a second one here would split one preview across two Activities, and leave the panel watching
                // the wrong one.
                if (workerTask.Activity == null)
                    return WorkerTaskCreationResult.Failed("A configuration change preview task must carry the Activity its preview was started under.");
            }
            else if (workerTask is AuxiliaryClassDiscoveryWorkerTask auxiliaryClassDiscoveryTask)
            {
                // Core: only .Name is read for activity context.
                var connectedSystem = await Application.ConnectedSystems.GetConnectedSystemCoreAsync(auxiliaryClassDiscoveryTask.ConnectedSystemId);
                var activity = new Activity
                {
                    TargetName = connectedSystem?.Name ?? $"Connected System {auxiliaryClassDiscoveryTask.ConnectedSystemId}",
                    TargetType = ActivityTargetType.ConnectedSystem,
                    TargetOperationType = ActivityTargetOperationType.DiscoverAuxiliaryClasses,
                    ConnectedSystemId = auxiliaryClassDiscoveryTask.ConnectedSystemId
                };
                await CreateActivityFromWorkerTaskAsync(activity, workerTask, ReadPauseAsync);

                // associate the activity with the worker task so the worker task processor can complete the activity when done.
                workerTask.Activity = activity;
            }
            else if (workerTask is TemporalScopeReconciliationWorkerTask)
            {
                // The Temporal Scope Reconciler sweep (issue #892) is a system-wide maintenance operation not
                // scoped to a single entity, so it is tracked with a system-targeted activity for audit purposes.
                var activity = NewTemporalScopeReconciliationActivity();
                await CreateActivityFromWorkerTaskAsync(activity, workerTask, ReadPauseAsync);

                // associate the activity with the worker task so the worker task processor can complete the activity when done.
                workerTask.Activity = activity;
            }
            else if (workerTask is HistoryRetentionCleanupWorkerTask)
            {
                // A retention pass removes history across every class of record rather than changing one entity,
                // so it is tracked with a system-targeted Activity, under the same target type the manual and
                // API-initiated cleanups use. That is what keeps one deployment's retention history in one place
                // however it was triggered.
                var activity = NewHistoryRetentionCleanupActivity();
                await CreateActivityFromWorkerTaskAsync(activity, workerTask, ReadPauseAsync);

                // associate the activity with the worker task so the worker task processor can complete the activity when done.
                workerTask.Activity = activity;
            }

            await Application.Repository.Tasking.CreateWorkerTaskAsync(workerTask);

            // A Run Profile run started by hand while synchronisation is paused is counted for the resume Activity to report. A
            // Schedule step is not counted here: the Schedule's start counts once. The run is already queued, so a failure to
            // count it is logged and does not turn a queued run into an error.
            if (workerTask is SynchronisationWorkerTask { ScheduleExecutionId: null, RunWhilePaused: true } && pause != null)
            {
                try
                {
                    await Application.Repository.Tasking.IncrementRunsStartedByAdministratorsAsync();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Error(ex, "CreateWorkerTaskAsync: Could not count the run started by an administrator while synchronisation is paused.");
                }
            }

            var result = warnings.Count > 0
                ? WorkerTaskCreationResult.SucceededWithWarnings(workerTask.Id, [.. warnings])
                : WorkerTaskCreationResult.Succeeded(workerTask.Id);
            result.CitedPreviewWarning = citedPreviewWarning;
            return result;
        }

        /// <summary>
        /// Records a Failed Activity for a Schedule Step whose Worker Task could not be queued (#1768), shaped exactly
        /// like the Activity the task would have produced and carrying the same Schedule context, so the step's row on
        /// the Schedule Execution shows it failed and why, and the scheduler's advancement sees it as a failed step.
        /// </summary>
        /// <remarks>
        /// Tolerates the Connected System or Run Profile having gone (the Activity then names whatever still exists)
        /// rather than referencing a row that does not exist, which would fail the insert.
        /// </remarks>
        /// <param name="workerTask">The task that was built for the step but could not be queued.</param>
        /// <param name="errorMessage">The reason, as the administrator should read it.</param>
        /// <returns>The Activity recorded.</returns>
        internal async Task<Activity> RecordWorkerTaskNotQueuedAsync(WorkerTask workerTask, JimMessage errorMessage)
        {
            var activity = workerTask switch
            {
                SynchronisationWorkerTask synchronisationWorkerTask => await NewNotQueuedRunProfileExecutionActivityAsync(synchronisationWorkerTask),
                TemporalScopeReconciliationWorkerTask => NewTemporalScopeReconciliationActivity(),
                HistoryRetentionCleanupWorkerTask => NewHistoryRetentionCleanupActivity(),
                _ => throw new ArgumentException($"A {workerTask.GetType().Name} is not a Schedule Step task.", nameof(workerTask))
            };

            await CreateActivityFromWorkerTaskAsync(activity, workerTask);
            await Application.Activities.FailActivityWithErrorAsync(activity, errorMessage);
            return activity;
        }

        /// <summary>
        /// The Run Profile execution Activity for a task that could not be queued, naming only the Connected System and
        /// Run Profile that still exist.
        /// </summary>
        private async Task<Activity> NewNotQueuedRunProfileExecutionActivityAsync(SynchronisationWorkerTask workerTask)
        {
            var connectedSystem = await Application.ConnectedSystems.GetConnectedSystemCoreAsync(workerTask.ConnectedSystemId);
            ConnectedSystemRunProfile? runProfile = null;
            if (connectedSystem != null)
            {
                var runProfiles = await Application.ConnectedSystems.GetConnectedSystemRunProfilesAsync(connectedSystem.Id);
                runProfile = runProfiles.SingleOrDefault(rp => rp.Id == workerTask.ConnectedSystemRunProfileId);
            }

            return NewRunProfileExecutionActivity(connectedSystem?.Id, connectedSystem?.Name, runProfile);
        }

        /// <summary>
        /// The Activity a Run Profile execution is recorded under. The one definition, shared by queuing the task and by
        /// recording a task that could not be queued, so the two read alike in the Activity history.
        /// </summary>
        private static Activity NewRunProfileExecutionActivity(int? connectedSystemId, string? connectedSystemName, ConnectedSystemRunProfile? runProfile) => new()
        {
            TargetName = runProfile?.Name,
            TargetContext = connectedSystemName,
            TargetType = ActivityTargetType.ConnectedSystemRunProfile,
            TargetOperationType = ActivityTargetOperationType.Execute,
            ConnectedSystemId = connectedSystemId,
            ConnectedSystemRunProfileId = runProfile?.Id,
            ConnectedSystemRunType = runProfile?.RunType ?? ConnectedSystemRunType.NotSet
        };

        /// <summary>
        /// Why a run of <paramref name="runProfile"/> cannot record <paramref name="previewActivityId"/> as the preview that
        /// informed it, or null when it can (#1530). The link is what the run's audit trail is read for ("did they look
        /// first, and what were they told?"), so it is refused rather than recorded whenever it would say something
        /// untrue: a preview of another system or another kind of change, one that never finished, or one that stopped at
        /// validation and so said nothing about what the run would do.
        /// </summary>
        private async Task<string?> GetPreviewCitationRefusalAsync(Guid previewActivityId, int connectedSystemId, ConnectedSystemRunProfile runProfile)
        {
            // A Full Synchronisation preview describes a Full Synchronisation. Any other run processes something else (a
            // Delta Synchronisation only what has changed), so the preview would overstate or misstate it.
            if (runProfile.RunType != ConnectedSystemRunType.FullSynchronisation)
                return $"Run Profile '{runProfile.Name}' is not a Full Synchronisation, so it cannot record a Full Synchronisation preview as the one that informed it.";

            if (!await Application.ConfigurationChangePreviews.IsConnectedSystemPreviewAsync(previewActivityId,
                    ConfigurationChangePreviewSurface.ConnectedSystemFullSynchronisation, connectedSystemId))
                return $"Activity {previewActivityId} is not a Full Synchronisation preview of this Connected System.";

            // A preview still running, failed or cancelled has seen an arbitrary part of the population; recording it would
            // state a partial answer as the whole one.
            var preview = await Application.ConfigurationChangePreviews.GetPreviewAsync(previewActivityId);
            if (preview is not { IsComplete: true })
                return $"The Full Synchronisation preview {previewActivityId} has not completed, so it cannot be recorded as the one that informed this run.";

            // Validation that blocks stops a preview before it evaluates anything, which settles its later stages as not
            // applicable rather than complete.
            if (preview.ImpactCountsStatus != ConfigurationChangePreviewStageStatus.Complete)
                return $"The Full Synchronisation preview {previewActivityId} was blocked by validation and evaluated nothing, so it cannot be recorded as the one that informed this run.";

            return null;
        }

        /// <summary>
        /// The Activity a Temporal Scope Reconciliation sweep (issue #892) is recorded under: a system-wide maintenance
        /// operation not scoped to a single entity.
        /// </summary>
        private static Activity NewTemporalScopeReconciliationActivity() => new()
        {
            TargetNameDetail = ActivityMessage.Create(nameof(ActivityMessages.TargetTemporalScopeReconciliation)),
            TargetType = ActivityTargetType.TemporalScopeReconciliation,
            TargetOperationType = ActivityTargetOperationType.Execute
        };

        /// <summary>
        /// The Activity a History Retention Cleanup pass is recorded under, the same target type the manual and
        /// API-initiated cleanups use.
        /// </summary>
        private static Activity NewHistoryRetentionCleanupActivity() => new()
        {
            TargetNameDetail = ActivityMessage.Create(nameof(ActivityMessages.TargetHistoryRetentionCleanup)),
            TargetType = ActivityTargetType.HistoryRetentionCleanup,
            TargetOperationType = ActivityTargetOperationType.Delete
        };

        /// <summary>
        /// Why a run of the task's Run Profile is refused because the Run Profile is disabled; null when it is enabled, or
        /// when there is no such Run Profile (left for the checks that follow to report).
        /// </summary>
        private async Task<string?> GetDisabledRunProfileRefusalAsync(SynchronisationWorkerTask synchronisationWorkerTask)
        {
            var runProfiles = await Application.ConnectedSystems.GetConnectedSystemRunProfilesAsync(synchronisationWorkerTask.ConnectedSystemId);
            var runProfile = runProfiles?.SingleOrDefault(rp => rp.Id == synchronisationWorkerTask.ConnectedSystemRunProfileId);
            return runProfile is { Enabled: false } ? RunProfileEnablement.DescribeRunRefusal(runProfile) : null;
        }

        /// <summary>
        /// Validates that a Connected System has the required partition/container selections, and that the Run Profile
        /// being executed still points at scope the administrator manages.
        /// </summary>
        private async Task<PartitionValidationResult> ValidatePartitionSelectionsAsync(SynchronisationWorkerTask synchronisationWorkerTask)
        {
            var connectedSystem = await Application.ConnectedSystems.GetConnectedSystemAsync(synchronisationWorkerTask.ConnectedSystemId);
            if (connectedSystem == null)
            {
                return PartitionValidationResult.Error("Connected System not found.");
            }

            // A Run Profile that names a partition the administrator has deselected, or that the hierarchy no longer
            // carries, cannot run. This is checked before the whole-system selection test below because that test only
            // asks whether *anything* is selected, and so passes while any other partition remains selected; the
            // targeted Run Profile then used to import the deselected partition regardless, making the deselection a
            // silent no-op. Unlike incomplete configuration, this is not softened by Partition Validation Mode: the
            // configuration is complete, and running would read scope that has been explicitly withdrawn.
            var deselectedPartitionResult = await ValidateRunProfilePartitionIsSelectedAsync(connectedSystem, synchronisationWorkerTask);
            if (deselectedPartitionResult != null)
            {
                return deselectedPartitionResult;
            }

            // If the connector doesn't support partitions, or partitions are properly selected, no validation needed
            if (connectedSystem.HasPartitionsOrContainersSelected())
            {
                return PartitionValidationResult.Valid();
            }

            // Connector supports partitions but none are selected - check the validation mode setting
            var validationMode = await Application.ServiceSettings.GetPartitionValidationModeAsync();
            var diagnostic = connectedSystem.BuildPartitionSelectionDiagnostic();
            var message = $"Connected System '{connectedSystem.Name}' has incomplete partition configuration: {diagnostic}. " +
                          "Import operations will return no objects. Please configure partition and container selections on the Connected System's Scope tab.";

            if (validationMode == PartitionValidationMode.Error)
            {
                Log.Warning("CreateWorkerTaskAsync: Blocking execution - {Message}", message);
                return PartitionValidationResult.Error(message);
            }

            // Warning mode - allow execution but return warning
            Log.Warning("CreateWorkerTaskAsync: Proceeding with warning - {Message}", message);
            return PartitionValidationResult.Warning(message);
        }

        /// <summary>
        /// Returns an error result when the Run Profile being executed targets a partition that is no longer selected
        /// or no longer present in the hierarchy; <c>null</c> when there is nothing to report.
        /// </summary>
        /// <remarks>
        /// Skipped entirely when the hierarchy has not been enumerated, so that the incomplete-configuration
        /// diagnostic below keeps ownership of that case and gives the more useful message.
        /// </remarks>
        private async Task<PartitionValidationResult?> ValidateRunProfilePartitionIsSelectedAsync(
            ConnectedSystem connectedSystem,
            SynchronisationWorkerTask synchronisationWorkerTask)
        {
            if (connectedSystem.Partitions is not { Count: > 0 })
                return null;

            var runProfiles = await Application.ConnectedSystems.GetConnectedSystemRunProfilesAsync(synchronisationWorkerTask.ConnectedSystemId);
            var runProfile = runProfiles?.SingleOrDefault(rp => rp.Id == synchronisationWorkerTask.ConnectedSystemRunProfileId);
            if (runProfile == null || !connectedSystem.TargetsADeselectedPartition(runProfile))
                return null;

            var partitionName = runProfile.Partition!.Name;
            var message = $"Run Profile '{runProfile.Name}' targets partition '{partitionName}' on Connected System " +
                          $"'{connectedSystem.Name}', which is no longer selected. A deselected partition is not managed by JIM, so " +
                          "this Run Profile cannot run. Either select the partition again on the Scope tab, or " +
                          "point this Run Profile at a partition that is selected.";

            Log.Warning("CreateWorkerTaskAsync: Blocking execution - {Message}", message);
            return PartitionValidationResult.Error(message);
        }

        /// <summary>
        /// Result of partition validation check.
        /// </summary>
        private class PartitionValidationResult
        {
            public bool HasError { get; private init; }
            public string? ErrorMessage { get; private init; }
            public string? WarningMessage { get; private init; }

            public static PartitionValidationResult Valid() => new();
            public static PartitionValidationResult Error(string message) => new() { HasError = true, ErrorMessage = message };
            public static PartitionValidationResult Warning(string message) => new() { WarningMessage = message };
        }

        public async Task<WorkerTask?> GetNextWorkerTaskAsync()
        {
            var task = await Application.Repository.Tasking.GetNextWorkerTaskAsync();
            if (task == null)
                return null;

            // we need to mark the task as being processed, so it's not picked up again by any other queue clients
            task.Status = WorkerTaskStatus.Processing;
            await Application.Repository.Tasking.UpdateWorkerTaskAsync(task);
            return task;
        }

        public async Task<List<WorkerTask>> GetNextWorkerTasksToProcessAsync()
        {
            return await Application.Repository.Tasking.GetNextWorkerTasksToProcessAsync();
        }

        public async Task<List<WorkerTask>> GetWorkerTasksThatNeedCancellingAsync()
        {
            return await Application.Repository.Tasking.GetWorkerTasksThatNeedCancellingAsync();
        }

        public async Task<List<WorkerTask>> GetWorkerTasksThatNeedCancellingAsync(Guid[] workerTaskIds)
        {
            return await Application.Repository.Tasking.GetWorkerTasksThatNeedCancellingAsync(workerTaskIds);
        }

        /// <summary>
        /// Gets all worker tasks associated with a schedule execution.
        /// Used by the scheduler to monitor step completion.
        /// </summary>
        public async Task<List<WorkerTask>> GetWorkerTasksByScheduleExecutionAsync(Guid scheduleExecutionId)
        {
            return await Application.Repository.Tasking.GetWorkerTasksByScheduleExecutionAsync(scheduleExecutionId);
        }

        public async Task UpdateWorkerTaskAsync(WorkerTask workerTask)
        {
            await Application.Repository.Tasking.UpdateWorkerTaskAsync(workerTask);
        }

        /// <summary>
        /// Requests cancellation of a worker task. For tasks actively being processed by the worker,
        /// this sets the status to CancellationRequested so the worker can detect it, cancel its
        /// CancellationToken, and clean up gracefully. For queued or waiting tasks that no worker
        /// thread is processing, this cancels them immediately.
        /// </summary>
        public async Task RequestWorkerTaskCancellationAsync(Guid workerTaskId)
        {
            var workerTask = await GetWorkerTaskAsync(workerTaskId);
            if (workerTask == null)
            {
                Log.Warning("RequestWorkerTaskCancellationAsync: no worker task for id {WorkerTaskId} exists. Aborting.", workerTaskId);
                return;
            }

            if (workerTask.Status == WorkerTaskStatus.Processing)
            {
                // Task is actively being processed by the worker — signal it for cancellation.
                // The worker's main loop will detect this, cancel the CancellationToken, and
                // call CancelWorkerTaskAsync to complete the cleanup.
                workerTask.Status = WorkerTaskStatus.CancellationRequested;
                await Application.Repository.Tasking.UpdateWorkerTaskAsync(workerTask);
                Log.Information("RequestWorkerTaskCancellationAsync: Marked task {WorkerTaskId} as CancellationRequested for worker pickup.", workerTaskId);
            }
            else
            {
                // Task is Queued or WaitingForPreviousStep — no worker thread is processing it,
                // so we can cancel and remove it immediately.
                await CancelWorkerTaskAsync(workerTask);
            }
        }

        /// <summary>
        /// Immediately cancels a worker task by marking its activity as cancelled and deleting the
        /// worker task record. Called by the worker after it has triggered the CancellationToken,
        /// or directly for tasks that are not actively being processed.
        /// </summary>
        public async Task CancelWorkerTaskAsync(Guid workerTaskId)
        {
            var workerTask = await GetWorkerTaskAsync(workerTaskId);
            if (workerTask == null)
            {
                Log.Warning($"CancelWorkerTaskAsync: no activity for id {workerTaskId} exists. Aborting.");
                return;
            }

            if (workerTask.Activity != null)
                await Application.Activities.CancelActivityAsync(workerTask.Activity);

            await Application.Repository.Tasking.DeleteWorkerTaskAsync(workerTask);
        }

        public async Task CancelWorkerTaskAsync(WorkerTask workerTask)
        {
            await CancelWorkerTaskAsync(workerTask.Id);
        }

        public async Task CompleteWorkerTaskAsync(WorkerTask workerTask)
        {
            if (workerTask.Activity is { Status: ActivityStatus.InProgress })
                await Application.Activities.CompleteActivityAsync(workerTask.Activity);

            // Capture schedule context before deleting the worker task
            var scheduleExecutionId = workerTask.ScheduleExecutionId;
            var completedStepIndex = workerTask.ScheduleStepIndex;

            await Application.Repository.Tasking.DeleteWorkerTaskAsync(workerTask);

            // If this task was part of a schedule execution, try to advance to the next step
            if (scheduleExecutionId.HasValue && completedStepIndex.HasValue)
            {
                await TryAdvanceScheduleExecutionAsync(scheduleExecutionId.Value, completedStepIndex.Value);
            }
        }

        /// <summary>
        /// Called after a schedule-linked worker task completes. Once the last task in the step group has gone, hands the
        /// group to SchedulerServer.ConcludeStepGroupAsync, which stops the Schedule, moves it on to the next step group,
        /// or completes it; the Scheduler's safety net shares that decision, so the two can never disagree.
        /// </summary>
        /// <remarks>
        /// A finished execution stays finished (#1768): if the execution is no longer InProgress (typically because an
        /// administrator cancelled it while this step was running), nothing is released and its status is left alone.
        /// Before this check, a step finishing after a cancellation overwrote Cancelled with Complete or Failed.
        /// </remarks>
        private async Task TryAdvanceScheduleExecutionAsync(Guid scheduleExecutionId, int completedStepIndex)
        {
            try
            {
                // 1. Check if there are remaining tasks at this step index
                var remainingCount = await Application.Repository.Tasking.GetWorkerTaskCountByExecutionStepAsync(
                    scheduleExecutionId, completedStepIndex);

                if (remainingCount > 0)
                {
                    Log.Debug("TryAdvanceScheduleExecutionAsync: {RemainingCount} tasks still remaining at step {StepIndex} for execution {ExecutionId}. Not advancing yet.",
                        remainingCount, completedStepIndex, scheduleExecutionId);
                    return;
                }

                // 2. This was the last task in the step group. Only an execution still in progress moves on.
                var execution = await Application.Repository.Scheduling.GetScheduleExecutionWithScheduleAsync(scheduleExecutionId);
                if (execution == null)
                {
                    Log.Error("TryAdvanceScheduleExecutionAsync: Execution {ExecutionId} not found after step completion.", scheduleExecutionId);
                    return;
                }

                if (execution.Status != ScheduleExecutionStatus.InProgress)
                {
                    Log.Information("TryAdvanceScheduleExecutionAsync: Execution {ExecutionId} is {Status}, so step {StepIndex} finishing changes nothing and no further step is released.",
                        scheduleExecutionId, execution.Status, completedStepIndex);
                    return;
                }

                // 3. Decide from the step group's Activities, which survive the tasks' deletion.
                var activitiesForStep = await Application.Repository.Activity.GetActivitiesByScheduleExecutionStepAsync(
                    scheduleExecutionId, completedStepIndex);

                await Application.Scheduler.ConcludeStepGroupAsync(execution, completedStepIndex, activitiesForStep);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TryAdvanceScheduleExecutionAsync: Error advancing execution {ExecutionId} after step {StepIndex}",
                    scheduleExecutionId, completedStepIndex);
                // Don't rethrow: the task itself completed successfully. The scheduler safety net
                // will recover stuck executions if this advancement fails.
            }
        }

        #region Data Generation Tasks
        public async Task<ExampleDataTemplateWorkerTask?> GetFirstExampleDataTemplateWorkerTaskAsync(int templateId)
        {
            return await Application.Repository.Tasking.GetFirstExampleDataWorkerTaskAsync(templateId);
        }

        public async Task<WorkerTaskHeader?> GetFirstExampleDataTemplateWorkerTaskHeaderAsync(int templateId)
        {
            return await Application.Repository.Tasking.GetFirstExampleDataTemplateWorkerTaskHeaderAsync(templateId);
        }
        #endregion

        #region Crash Recovery

        /// <summary>
        /// Updates the LastHeartbeat timestamp for all specified worker tasks.
        /// Called by the worker main loop to signal liveness.
        /// </summary>
        public async Task UpdateWorkerTaskHeartbeatsAsync(Guid[] workerTaskIds)
        {
            await Application.Repository.Tasking.UpdateWorkerTaskHeartbeatsAsync(workerTaskIds);
        }

        /// <summary>
        /// Recovers worker tasks that are stuck in Processing status due to a worker crash or restart.
        /// Fails the associated activities with a crash-recovery error message and deletes the worker tasks.
        /// Returns the number of tasks recovered.
        /// </summary>
        /// <param name="staleThreshold">How long since its last heartbeat a Processing task must be to count as stale.</param>
        /// <param name="crash">Why the Worker stopped, when it knows: its crash report, read at start (#3339). Said in
        /// place of the out-of-memory guess, since a report is evidence and a low memory reading only a likelihood.</param>
        public async Task<int> RecoverStaleWorkerTasksAsync(TimeSpan staleThreshold, JimMessage? crash = null)
        {
            var staleTasks = await Application.Repository.Tasking.GetStaleProcessingWorkerTasksAsync(staleThreshold);
            if (staleTasks.Count == 0)
                return 0;

            var cause = crash ?? await DescribeLikelyOutOfMemoryAsync();
            var errorMessage = ActivityMessage.Create(nameof(ActivityMessages.WorkerTaskAbandoned), cause == null ? string.Empty : ActivityMessage.Create(nameof(ActivityMessages.JoinedBySpace), cause, string.Empty));

            foreach (var staleTask in staleTasks)
            {
                // An Error, not a Warning: a run was lost, and an administrator reading the logs needs to see it.
                Log.Error("RecoverStaleWorkerTasksAsync: Recovering stale worker task {TaskId} (last heartbeat: {LastHeartbeat}). {Cause}",
                    staleTask.Id, staleTask.LastHeartbeat?.ToString("o") ?? "never", cause?.ToEnglish() ?? string.Empty);

                // Fail the associated activity so it appears correctly in history
                if (staleTask.Activity is { Status: ActivityStatus.InProgress })
                {
                    try
                    {
                        await Application.Activities.FailActivityWithErrorAsync(staleTask.Activity, errorMessage);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "RecoverStaleWorkerTasksAsync: Failed to update activity {ActivityId} for stale task {TaskId}",
                            staleTask.Activity.Id, staleTask.Id);
                    }
                }

                // Delete the worker task to free up the queue
                await Application.Repository.Tasking.DeleteWorkerTaskAsync(staleTask);
            }

            return staleTasks.Count;
        }

        /// <summary>
        /// Says the Worker most likely ran out of memory when its last heartbeat showed memory low, or null when it did
        /// not or there is none. The operating system kills a process that exhausts memory without a word, so the
        /// last reading the Worker left is the only evidence JIM has after the fact.
        /// </summary>
        private async Task<JimMessage?> DescribeLikelyOutOfMemoryAsync()
        {
            var heartbeats = await Application.Repository.System.GetLatestServiceHeartbeatsAsync();
            var worker = heartbeats.FirstOrDefault(h => h.Service == JimService.WorkerSync);
            if (worker is not { ProcessMemoryBytes: { } process, MemoryTotalBytes: { } total, MemoryAvailableBytes: { } available })
                return null;

            var reading = new MemoryReading { ProcessBytes = process, TotalBytes = total, AvailableBytes = available };
            return MemoryPressure.IsLow(reading) ? ActivityMessage.LikelyOutOfMemory(reading) : null;
        }

        #endregion
    }
}
