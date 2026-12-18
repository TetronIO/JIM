// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Exceptions;
using JIM.Application.Expressions;
using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Application.Servers.Scoping;
using JIM.Application.UniqueValues;
using JIM.Application.Utilities;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.ExampleData;
using JIM.Models.ExampleData.DTOs;
using JIM.Models.Enums;
using JIM.Models.Exceptions;
using JIM.Models.Expressions;
using JIM.Models.Interfaces;
using JIM.Models.Localisation;
using JIM.Models.Search;
using JIM.Models.Logic;
using JIM.Models.Security;
using JIM.Models.Utility;
// Activity is ambiguous between JIM.Models.Activities.Activity and System.Diagnostics.Activity (used for Stopwatch);
// the configuration-change capture here means the JIM Activity, so alias it explicitly.
using Activity = JIM.Models.Activities.Activity;
using JIM.Utilities;
using Serilog;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
namespace JIM.Application.Servers;

public class ExampleDataServer
{
    #region accessors
    private JimApplication Application { get; }
    #endregion

    #region members
    private readonly object _metaverseObjectLock = new();
    // The expression evaluator used to evaluate attribute-generation expressions. Instantiated directly, as
    // ExportEvaluationServer and the worker's sync processor also do; the underlying compiled-expression cache is static.
    private readonly IExpressionEvaluator _expressionEvaluator = new DynamicExpressoEvaluator();
    #endregion

    internal ExampleDataServer(JimApplication application)
    {
        Application = application;
    }

    #region ExampleDataSets
    public async Task<List<ExampleDataSet>> GetExampleDataSetsAsync(bool withChangeTracking = false)
    {
        return await Application.Repository.ExampleData.GetExampleDataSetsAsync(withChangeTracking);
    }

    public async Task<List<ExampleDataSetHeader>> GetExampleDataSetHeadersAsync()
    {
        return await Application.Repository.ExampleData.GetExampleDataSetHeadersAsync();
    }

    public async Task<ExampleDataSet?> GetExampleDataSetAsync(string name, string culture, bool withChangeTracking = false)
    {
        return await Application.Repository.ExampleData.GetExampleDataSetAsync(name, culture, withChangeTracking);
    }

    public async Task<ExampleDataSet?> GetExampleDataSetAsync(int id)
    {
        return await Application.Repository.ExampleData.GetExampleDataSetAsync(id);
    }

    public async Task CreateExampleDataSetAsync(ExampleDataSet exampleDataSet, MetaverseObject? initiatedBy, string? changeReason = null) =>
        await CreateExampleDataSetCoreAsync(exampleDataSet, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy),
            ds => AuditHelper.SetCreated(ds, initiatedBy));

    public async Task CreateExampleDataSetAsync(ExampleDataSet exampleDataSet, ApiKey initiatedByApiKey, string? changeReason = null) =>
        await CreateExampleDataSetCoreAsync(exampleDataSet, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey),
            ds => AuditHelper.SetCreated(ds, initiatedByApiKey));

    private async Task CreateExampleDataSetCoreAsync(ExampleDataSet exampleDataSet, string? changeReason,
        Func<Activity, Task> createActivityAsync, Action<ExampleDataSet> setCreated)
    {
        var activity = new Activity
        {
            TargetName = exampleDataSet.Name,
            TargetType = ActivityTargetType.ExampleDataSet,
            TargetOperationType = ActivityTargetOperationType.Create
        };
        await createActivityAsync(activity);
        setCreated(exampleDataSet);
        await Application.Repository.ExampleData.CreateExampleDataSetAsync(exampleDataSet);
        await CaptureExampleDataSetConfigurationChangeAsync(activity, exampleDataSet.Id, changeReason);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    public async Task UpdateExampleDataSetAsync(ExampleDataSet exampleDataSet, MetaverseObject? initiatedBy, string? changeReason = null) =>
        await UpdateExampleDataSetCoreAsync(exampleDataSet, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy),
            ds => AuditHelper.SetUpdated(ds, initiatedBy));

    public async Task UpdateExampleDataSetAsync(ExampleDataSet exampleDataSet, ApiKey initiatedByApiKey, string? changeReason = null) =>
        await UpdateExampleDataSetCoreAsync(exampleDataSet, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey),
            ds => AuditHelper.SetUpdated(ds, initiatedByApiKey));

    private async Task UpdateExampleDataSetCoreAsync(ExampleDataSet exampleDataSet, string? changeReason,
        Func<Activity, Task> createActivityAsync, Action<ExampleDataSet> setUpdated)
    {
        var activity = new Activity
        {
            TargetName = exampleDataSet.Name,
            TargetType = ActivityTargetType.ExampleDataSet,
            TargetOperationType = ActivityTargetOperationType.Update
        };
        await createActivityAsync(activity);
        setUpdated(exampleDataSet);
        await Application.Repository.ExampleData.UpdateExampleDataSetAsync(exampleDataSet);
        await CaptureExampleDataSetConfigurationChangeAsync(activity, exampleDataSet.Id, changeReason);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    public async Task DeleteExampleDataSetAsync(int exampleDataSetId, MetaverseObject? initiatedBy, string? changeReason = null) =>
        await DeleteExampleDataSetCoreAsync(exampleDataSetId, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy));

    public async Task DeleteExampleDataSetAsync(int exampleDataSetId, ApiKey initiatedByApiKey, string? changeReason = null) =>
        await DeleteExampleDataSetCoreAsync(exampleDataSetId, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));

    private async Task DeleteExampleDataSetCoreAsync(int exampleDataSetId, string? changeReason, Func<Activity, Task> createActivityAsync)
    {
        // Resolve the entity before removal so the tombstone snapshot and the Activity's target name are complete. A
        // not-found id records no Activity (pass-through to the repository's no-op), so a missing target does not spam
        // the Activity list.
        var exampleDataSet = await Application.Repository.ExampleData.GetExampleDataSetAsync(exampleDataSetId);
        if (exampleDataSet == null)
            return;

        var activity = new Activity
        {
            TargetName = exampleDataSet.Name,
            TargetType = ActivityTargetType.ExampleDataSet,
            TargetOperationType = ActivityTargetOperationType.Delete
        };
        await createActivityAsync(activity);
        await CaptureExampleDataSetDeletionAsync(activity, exampleDataSet, changeReason);
        await Application.Repository.ExampleData.DeleteExampleDataSetAsync(exampleDataSetId);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    // Captures a redacted, versioned snapshot of an Example Data Set onto its audit Activity via the shared capture
    // service; the set is reloaded (with its values) so the value count reflects persisted truth.
    private async Task CaptureExampleDataSetConfigurationChangeAsync(Activity activity, int dataSetId, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureChangeAsync(activity, changeReason,
            ActivityTargetType.ExampleDataSet, dataSetId,
            async hashKey =>
            {
                var dataSet = await Application.Repository.ExampleData.GetExampleDataSetAsync(dataSetId);
                return dataSet == null ? null : Application.ConfigurationSnapshots.CreateSnapshot(dataSet, hashKey);
            },
            $"Example Data Set {dataSetId}");
    }

    // Captures a tombstone snapshot of an Example Data Set onto its delete Activity, before removal.
    private async Task CaptureExampleDataSetDeletionAsync(Activity activity, ExampleDataSet dataSet, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureDeletionAsync(activity, changeReason,
            async hashKey =>
            {
                var persisted = await Application.Repository.ExampleData.GetExampleDataSetAsync(dataSet.Id) ?? dataSet;
                return Application.ConfigurationSnapshots.CreateSnapshot(persisted, hashKey);
            },
            $"Example Data Set {dataSet.Id}");
    }

    /// <summary>
    /// Records a System-attributed Create Activity and version-1 baseline snapshot for a built-in Example Data Set that
    /// has just been seeded, grouped under the seeding pass's parent Activity, after the seed batch persists (mirroring
    /// <c>SearchServer.RecordSeededPredefinedSearchBaselineAsync</c>). Idempotency is the caller's responsibility:
    /// <see cref="SeedingServer"/> only calls this for sets it created this pass.
    /// </summary>
    internal async Task RecordSeededExampleDataSetBaselineAsync(int dataSetId, string name, Guid parentActivityId)
    {
        var activity = new Activity
        {
            TargetName = name,
            TargetType = ActivityTargetType.ExampleDataSet,
            TargetOperationType = ActivityTargetOperationType.Create,
            ParentActivityId = parentActivityId,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.CreatedBuiltInExampleDataSet), name)
        };
        await Application.Activities.CreateSystemActivityAsync(activity);

        try
        {
            await CaptureExampleDataSetConfigurationChangeAsync(activity, dataSetId, "Built-in Example Data Set created automatically by JIM.");
            await Application.Activities.CompleteActivityAsync(activity);
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }
    #endregion

    #region ExampleDataTemplates
    public async Task<List<ExampleDataTemplate>> GetTemplatesAsync()
    {
        return await Application.Repository.ExampleData.GetTemplatesAsync();
    }

    public async Task<List<ExampleDataTemplateHeader>> GetTemplateHeadersAsync()
    {
        return await Application.Repository.ExampleData.GetTemplateHeadersAsync();
    }

    public async Task<ExampleDataTemplate?> GetTemplateAsync(int id)
    {
        return await Application.Repository.ExampleData.GetTemplateAsync(id);
    }

    public async Task<ExampleDataTemplate?> GetTemplateAsync(string name)
    {
        return await Application.Repository.ExampleData.GetTemplateAsync(name);
    }

    public async Task<ExampleDataTemplateHeader?> GetTemplateHeaderAsync(int id)
    {
        return await Application.Repository.ExampleData.GetTemplateHeaderAsync(id);
    }

    // Built-in templates are JIM's own and are kept converged by seeding, which maintains them through the repository
    // directly; every administrator-facing change goes through the mutators below, so this is where the rule lives.
    // Copying is still allowed: it is how an administrator customises a built-in template.
    private static JimMessage BuiltInTemplateCannotBeChangedMessage =>
        ServerMessage.Create(nameof(ServerMessages.ExampleBuiltInTemplateCannotBeChanged));

    private static JimMessage BuiltInTemplateCannotBeDeletedMessage =>
        ServerMessage.Create(nameof(ServerMessages.ExampleBuiltInTemplateCannotBeDeleted));

    // Example Data Templates are administered through the REST API and PowerShell (#894) as well as created by seeding
    // (System), so these mutators are attributed via the initiator triad and each records a versioned configuration
    // snapshot like every other configuration object. Create and full update validate the template and enforce name
    // uniqueness BEFORE creating the Activity or persisting anything, so an invalid request records nothing.
    public async Task CreateTemplateAsync(ExampleDataTemplate template, ActivityInitiatorType initiatorType, Guid? initiatorId, string? initiatorName, string? changeReason = null, Guid? parentActivityId = null)
    {
        template.Validate();
        await EnsureTemplateExpressionsAreValidAsync(template);
        await EnsureTemplateNameIsUniqueAsync(template);

        var activity = new Activity
        {
            TargetName = template.Name,
            TargetType = ActivityTargetType.ExampleDataTemplate,
            TargetOperationType = ActivityTargetOperationType.Create,
            ParentActivityId = parentActivityId
        };
        await Application.Activities.CreateActivityWithTriadAsync(activity, initiatorType, initiatorId, initiatorName);
        AuditHelper.SetCreated(template, initiatorType, initiatorId, initiatorName);
        try
        {
            await Application.Repository.ExampleData.CreateTemplateAsync(template);
        }
        catch (NameNotUniqueException ex)
        {
            throw await RefuseRacedTemplateNameAsync(template, activity, ex);
        }
        await CaptureExampleDataTemplateConfigurationChangeAsync(activity, template.Id, changeReason);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Updates a Data Generation Template, recording an Update Activity and a versioned configuration snapshot.
    /// </summary>
    /// <param name="replaceObjectTypes">
    /// When true (the default), the incoming graph replaces the persisted Object Types and everything below them, and
    /// is fully validated first. When false, only the template's own fields are written (the rename case): the
    /// persisted graph is left alone and full graph validation is skipped, though a name is still required.
    /// </param>
    /// <exception cref="ExampleDataTemplateException">The template is built in, or is not valid.</exception>
    /// <exception cref="NameConflictException">Another template already holds this template's name, compared ignoring case and
    /// leading or trailing spaces (#3298); a template never clashes with itself, so a case-only rename is allowed.</exception>
    public async Task UpdateTemplateAsync(ExampleDataTemplate template, ActivityInitiatorType initiatorType, Guid? initiatorId, string? initiatorName, string? changeReason = null, bool replaceObjectTypes = true)
    {
        // decided from the persisted row, never the incoming (detached, caller-supplied) template's own flag.
        var persisted = await Application.Repository.ExampleData.GetTemplateHeaderAsync(template.Id);
        if (persisted is { BuiltIn: true })
            throw new ExampleDataTemplateException(BuiltInTemplateCannotBeChangedMessage);

        if (replaceObjectTypes)
        {
            // the incoming graph replaces the persisted one, so it must be valid in its own right.
            template.Validate();
            await EnsureTemplateExpressionsAreValidAsync(template);
        }
        else if (string.IsNullOrEmpty(template.Name))
        {
            // a scalar-only rename leaves the persisted (already valid) graph untouched, so full graph
            // validation is skipped; the name is still mandatory.
            throw new ExampleDataTemplateException($"Null or empty {nameof(template.Name)}");
        }

        await EnsureTemplateNameIsUniqueAsync(template);

        var activity = new Activity
        {
            TargetName = template.Name,
            TargetType = ActivityTargetType.ExampleDataTemplate,
            TargetOperationType = ActivityTargetOperationType.Update
        };
        // A template loaded with change tracking has its rename flushed by the save that records the Activity, so a name
        // raced in since the check is refused by either save; only an Activity that was recorded is failed.
        var activityRecorded = false;
        try
        {
            await Application.Activities.CreateActivityWithTriadAsync(activity, initiatorType, initiatorId, initiatorName);
            activityRecorded = true;
            AuditHelper.SetUpdated(template, initiatorType, initiatorId, initiatorName);
            await Application.Repository.ExampleData.UpdateTemplateAsync(template, replaceObjectTypes);
        }
        catch (NameNotUniqueException ex)
        {
            throw await RefuseRacedTemplateNameAsync(template, activityRecorded ? activity : null, ex);
        }
        await CaptureExampleDataTemplateConfigurationChangeAsync(activity, template.Id, changeReason);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Creates a new Data Generation Template as a copy of an existing one (#1466), under a new name. Built-in templates
    /// can be copied, which is how an administrator customises one: the copy is never built in. The copy goes through
    /// <see cref="CreateTemplateAsync"/>, so it is validated, its name must be unique, and it records its own Create
    /// Activity and version-1 snapshot.
    /// </summary>
    /// <returns>The newly created template.</returns>
    /// <exception cref="KeyNotFoundException">No template exists with <paramref name="sourceTemplateId"/>.</exception>
    /// <exception cref="NameConflictException">Another template already holds <paramref name="newName"/> (#3298).</exception>
    public async Task<ExampleDataTemplate> CopyTemplateAsync(int sourceTemplateId, string newName, ActivityInitiatorType initiatorType, Guid? initiatorId, string? initiatorName, string? changeReason = null)
    {
        var source = await Application.Repository.ExampleData.GetTemplateAsync(sourceTemplateId) ??
            throw new KeyNotFoundException($"No Data Generation Template exists with id {sourceTemplateId}.");

        var copy = source.CloneGraph();
        copy.Name = newName;
        await CreateTemplateAsync(copy, initiatorType, initiatorId, initiatorName, changeReason);
        return copy;
    }

    /// <summary>
    /// Deletes a Data Generation Template, recording a Delete Activity and a deletion snapshot. Does nothing when no
    /// template has the id.
    /// </summary>
    /// <exception cref="ExampleDataTemplateException">The template is built in.</exception>
    public async Task DeleteTemplateAsync(int templateId, ActivityInitiatorType initiatorType, Guid? initiatorId, string? initiatorName, string? changeReason = null)
    {
        var template = await Application.Repository.ExampleData.GetTemplateAsync(templateId);
        if (template == null)
            return;

        if (template.BuiltIn)
            throw new ExampleDataTemplateException(BuiltInTemplateCannotBeDeletedMessage);

        var activity = new Activity
        {
            TargetName = template.Name,
            TargetType = ActivityTargetType.ExampleDataTemplate,
            TargetOperationType = ActivityTargetOperationType.Delete
        };
        await Application.Activities.CreateActivityWithTriadAsync(activity, initiatorType, initiatorId, initiatorName);
        await CaptureExampleDataTemplateDeletionAsync(activity, template, changeReason);
        await Application.Repository.ExampleData.DeleteTemplateAsync(templateId);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Throws when another Data Generation Template (a different id) already holds the incoming template's name.
    /// Template names are the human-readable identifier across the portal, REST API and PowerShell, so they must be
    /// unique; the REST layer maps this to a 409 Conflict.
    /// </summary>
    /// <exception cref="NameConflictException">A different template already has this name (#3298).</exception>
    private async Task EnsureTemplateNameIsUniqueAsync(ExampleDataTemplate template)
    {
        // A new template has Id 0, which no stored template has.
        var clash = await FindTemplateNameClashAsync(template.Name, template.Id);
        if (clash != null)
            throw NameConflictException.ExampleDataTemplate(template.Name, clash);
    }

    /// <summary>
    /// The name of the Data Generation Template that <paramref name="name"/> clashes with (#3298), compared ignoring case
    /// and leading or trailing spaces, as it is stored; or null when the name is free. The portal asks this as a name is
    /// typed.
    /// </summary>
    /// <param name="name">The name being given.</param>
    /// <param name="excludeTemplateId">The template being renamed, which never clashes with itself; null for a new one.</param>
    public async Task<string?> FindTemplateNameClashAsync(string? name, int? excludeTemplateId) =>
        UniqueNames.FindClash(await GetTemplateIdsAndNamesAsync(), name, excludeTemplateId);

    /// <summary>
    /// The Id and name of every Data Generation Template, for checking a name as it is typed (#3298).
    /// </summary>
    public async Task<IReadOnlyList<NamedItem<int>>> GetTemplateIdsAndNamesAsync() =>
        (await Application.Repository.ExampleData.GetTemplateIdsAndNamesAsync() ?? []).ToList();

    /// <summary>
    /// Turns the database's refusal of a template name saved by someone else since the check looked (#3298) into the
    /// same refusal the check gives, failing the Activity with it where it was recorded.
    /// </summary>
    private async Task<NameConflictException> RefuseRacedTemplateNameAsync(ExampleDataTemplate template, Activity? recordedActivity,
        NameNotUniqueException cause)
    {
        // Name the template that won the race, as it is stored; fall back to the requested name should it have gone again.
        var clash = await FindTemplateNameClashAsync(template.Name, template.Id) ?? template.Name;
        var conflict = NameConflictException.ExampleDataTemplate(template.Name, clash, cause);
        if (recordedActivity != null)
            await Application.Activities.FailActivityWithErrorAsync(recordedActivity, conflict.Detail);
        return conflict;
    }

    private async Task CaptureExampleDataTemplateConfigurationChangeAsync(Activity activity, int templateId, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureChangeAsync(activity, changeReason,
            ActivityTargetType.ExampleDataTemplate, templateId,
            async hashKey =>
            {
                var template = await Application.Repository.ExampleData.GetTemplateAsync(templateId);
                return template == null ? null : Application.ConfigurationSnapshots.CreateSnapshot(template, hashKey);
            },
            $"Example Data Template {templateId}");
    }

    private async Task CaptureExampleDataTemplateDeletionAsync(Activity activity, ExampleDataTemplate template, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureDeletionAsync(activity, changeReason,
            async hashKey =>
            {
                var persisted = await Application.Repository.ExampleData.GetTemplateAsync(template.Id) ?? template;
                return Application.ConfigurationSnapshots.CreateSnapshot(persisted, hashKey);
            },
            $"Example Data Template {template.Id}");
    }

    /// <summary>
    /// Records a System-attributed Create Activity and version-1 baseline snapshot for a built-in Example Data Template
    /// that has just been seeded, grouped under the seeding pass's parent Activity, after the seed batch persists
    /// (mirroring <see cref="RecordSeededExampleDataSetBaselineAsync"/>).
    /// </summary>
    internal async Task RecordSeededExampleDataTemplateBaselineAsync(int templateId, string name, Guid parentActivityId)
    {
        var activity = new Activity
        {
            TargetName = name,
            TargetType = ActivityTargetType.ExampleDataTemplate,
            TargetOperationType = ActivityTargetOperationType.Create,
            ParentActivityId = parentActivityId,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.CreatedBuiltInExampleDataTemplate), name)
        };
        await Application.Activities.CreateSystemActivityAsync(activity);

        try
        {
            await CaptureExampleDataTemplateConfigurationChangeAsync(activity, templateId, "Built-in Example Data Template created automatically by JIM.");
            await Application.Activities.CompleteActivityAsync(activity);
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Executes a data generation template to create Metaverse Objects.
    /// </summary>
    /// <param name="templateId">The ID of the template to execute.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    /// <param name="progressCallback">Optional callback for reporting progress. Parameters are (totalObjects, objectsProcessed, message).</param>
    /// <param name="progressUpdateInterval">How often to report progress. If null, progress is only reported after each object type completes.</param>
    /// <param name="batchSize">Batch size for database persistence. Smaller batches reduce memory pressure.</param>
    /// <param name="initiatedByType">The type of principal that started the generation.</param>
    /// <param name="initiatedById">The unique identifier of the principal that started the generation.</param>
    /// <param name="initiatedByName">The display name of the principal that started the generation.</param>
    /// <param name="activityId">The Activity the generation runs in, which each Created change record links to.</param>
    /// <param name="uniqueValueReservations">
    /// The process-wide reservation set unique values are claimed in, shared with synchronisation runs so the two can
    /// never issue the same value at once. The worker passes its own; null uses a set private to this execution.
    /// </param>
    /// <returns>The number of objects created.</returns>
    public async Task<int> ExecuteTemplateAsync(
        int templateId,
        CancellationToken cancellationToken,
        Func<int, int, string?, Task>? progressCallback = null,
        TimeSpan? progressUpdateInterval = null,
        int batchSize = 500,
        ActivityInitiatorType initiatedByType = ActivityInitiatorType.NotSet,
        Guid? initiatedById = null,
        string? initiatedByName = null,
        Guid? activityId = null,
        UniqueValueReservationSet? uniqueValueReservations = null)
    {
        // Unique values (#1789) are claimed through the Unique Value Generation service under one owner for the whole
        // execution, and held until the objects carrying them are saved, after which the Metaverse gate finds them.
        var uniqueValueOptions = new UniqueValueResolveOptions
        {
            Reservations = uniqueValueReservations ?? new UniqueValueReservationSet(),
            // random-id: an in-memory reservation owner for this execution's claims; never a row's id
            ReservationOwnerId = Guid.NewGuid()
        };

        try
        {
            return await GenerateAndPersistAsync(templateId, cancellationToken, progressCallback, progressUpdateInterval, batchSize,
                initiatedByType, initiatedById, initiatedByName, activityId, uniqueValueOptions);
        }
        finally
        {
            uniqueValueOptions.Reservations.ReleaseAll(uniqueValueOptions.ReservationOwnerId);
            await Application.UniqueValues.ReturnUnusedSequenceNumbersAsync(uniqueValueOptions);
        }
    }

    private async Task<int> GenerateAndPersistAsync(
        int templateId,
        CancellationToken cancellationToken,
        Func<int, int, string?, Task>? progressCallback,
        TimeSpan? progressUpdateInterval,
        int batchSize,
        ActivityInitiatorType initiatedByType,
        Guid? initiatedById,
        string? initiatedByName,
        Guid? activityId,
        UniqueValueResolveOptions uniqueValueOptions)
    {
        // get the entire template
        // enumerate the object types
        // build the objects << probably fine up to a point, then it might consume too much ram
        // submit in bulk to data layer << probably fine up to a point, then EF might blow a gasket

        Log.Information($"ExecuteTemplateAsync: Generating data...");
        var totalTimeStopwatch = new Stopwatch();
        var objectPreparationStopwatch = new Stopwatch();
        totalTimeStopwatch.Start();
        objectPreparationStopwatch.Start();
        var totalObjectsCreated = 0;
        var getTemplateStopwatch = Stopwatch.StartNew();
        var template = await GetTemplateAsync(templateId);
        getTemplateStopwatch.Stop();
        Log.Verbose($"ExecuteTemplateAsync: get template took: {getTemplateStopwatch.Elapsed}");

        if (template == null)
            throw new ArgumentException("No template found with that id");

        template.Validate();
        foreach (var danglingRead in DescribeDanglingReads(template))
            Log.Warning("ExecuteTemplateAsync: template {TemplateName}: {DanglingRead}", LogSanitiser.Sanitise(template.Name), LogSanitiser.Sanitise(danglingRead));

        // Calculate total objects to create for progress tracking
        var totalObjectsToCreate = template.ObjectTypes.Sum(ot => ot.ObjectsToCreate);
        // Use an array to hold the counter - arrays are reference types so they work correctly
        // with closures and allow thread-safe access via Interlocked/Volatile
        var objectsGeneratedHolder = new int[1];

        // The job runs in equally-weighted phases, each processing every object once: generation, an optional
        // change-history build (only when MVO change tracking is on), then persistence. Reporting each phase's own
        // 0->total count would sweep the progress bar to 100% two or three times; instead every phase's local count
        // is mapped onto a single continuous 0->total overall count, so the Activity progress bar advances once from
        // 0% to 100% across the whole job rather than racing to 100% during generation and then freezing there while
        // persistence (frequently the longest phase) runs. Fetched once here so the phase weighting is known up front.
        var changeTrackingEnabled = await Application.ServiceSettings.GetMvoChangeTrackingEnabledAsync();
        const int generationPhase = 0;
        var changeHistoryPhase = changeTrackingEnabled ? 1 : -1;
        var persistencePhase = changeTrackingEnabled ? 2 : 1;
        var phaseCount = changeTrackingEnabled ? 3 : 2;
        var reportInterval = progressUpdateInterval ?? TimeSpan.FromSeconds(2);

        // Maps a phase-local processed count onto the overall 0->total progress value (see CalculateOverallProgress)
        // and reports it. Guards the no-callback case; the empty-template divide-by-zero is handled in the calculation.
        async Task ReportOverallProgressAsync(int phase, int phaseProcessed, string? message)
        {
            if (progressCallback == null)
                return;

            var overallProcessed = CalculateOverallProgress(phase, phaseProcessed, totalObjectsToCreate, phaseCount);
            await progressCallback(totalObjectsToCreate, overallProcessed, message);
        }

        // Report initial progress (nothing processed yet)
        await ReportOverallProgressAsync(generationPhase, 0, "Generating objects...");

        // Generation progress is reported from a dedicated background task, NOT from inside the parallel generation
        // loop below. Reporting inline meant a generation thread ran the asynchronous Activity database write
        // synchronously (via GetAwaiter().GetResult()) while holding _metaverseObjectLock, the same lock every other
        // generation thread needs to add its object. That serialised the whole loop behind a blocking I/O call and
        // starved the thread pool, so generating the built-in 10,000-object template crawled at roughly one object per
        // second at ~0% CPU. The loop now only increments the atomic counter; this task samples it on an interval and
        // reports asynchronously, holding no lock. It is cancelled once generation completes (before any further
        // database work).
        //
        // Unique values (#1789) are checked against the database during generation, on the same database context the
        // reporter writes the Activity through, and a context refuses two operations at once. The two take turns
        // through this gate: a progress write waits for the check in hand, and the next check waits for the write.
        using var databaseGate = new SemaphoreSlim(1, 1);
        using var progressReporterCts = new CancellationTokenSource();
        var progressReporterTask = progressCallback == null
            ? Task.CompletedTask
            : ReportGenerationProgressAsync(
                generated => ReportOverallProgressAsync(generationPhase, generated, "Generating objects..."),
                objectsGeneratedHolder,
                reportInterval,
                databaseGate,
                progressReporterCts.Token);

        // object type dependency graph needs considering
        // for now we should probably just advise people to add template object types in reverse order to how they're referenced.
        // note: entity framework might handle dependency sequencing for us at time of persistence

        // Random.Shared, not new Random(): this instance is used concurrently from the Parallel.For generation
        // loop below, and System.Random is not thread-safe. Concurrent access corrupts its internal state and can
        // return values outside the requested range, which then index a data set collection out of bounds and crash
        // generation (or silently skew values). Random.Shared is thread-safe with per-thread state, so it is both
        // safe and contention-free here. Not security-sensitive (example data), so a PRNG is appropriate.
        var random = Random.Shared;
        var metaverseObjectsToCreate = new List<MetaverseObject>();
            
        // we've had issues with EF not returning values for example datasets when retrieving the template
        // so we're going to get all the example datasets referenced in a template separately and passing them in as needed.
        var exampleDataSets = new List<ExampleDataSet>();
        foreach (var datasetInstance in from objectType in template.ObjectTypes from templateAttribute in objectType.TemplateAttributes from datasetInstance in templateAttribute.ExampleDataSetInstances select datasetInstance)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                Log.Debug("ExecuteTemplateAsync: Cancellation requested. Returning from data set processing prematurely.");
                return 0;
            }

            if (datasetInstance?.ExampleDataSet == null || exampleDataSets.Any(q => q.Id == datasetInstance.ExampleDataSet.Id)) 
                continue;
                
            var exampleDataSet = await GetExampleDataSetAsync(datasetInstance.ExampleDataSet.Id);
            if (exampleDataSet != null)
                exampleDataSets.Add(exampleDataSet);
        }

        // Re-point every template attribute's data set instances at the fully-loaded sets (#1112). The
        // template retrieval does not include set values, and under a NoTracking context (JIM.Web) EF
        // identity-map fix-up never fills them in, so without this substitution pattern-based generation
        // indexes into empty value collections and crashes. Substituting once here makes generation
        // independent of the caller's tracking behaviour; a set that genuinely has no values fails fast
        // with an actionable error instead of an ArgumentOutOfRangeException from a generation thread.
        SubstituteFullyLoadedExampleDataSets(template, exampleDataSets);

        // Cap generation parallelism to leave one core (and thus a thread-pool thread) free for the background
        // progress reporter and the worker's heartbeat. An unbounded Parallel.For here is CPU-bound and greedily
        // consumes every thread the pool injects, so the ~1-second reporter's continuations were starved for many
        // seconds and the Activity progress bar sat frozen during generation (measured: a ~13s stall at 0 objects on
        // a 16-core host). Leaving one core costs a few percent of generation throughput and restores ~1s updates.
        var generationParallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1)
        };

        foreach (var objectType in template.ObjectTypes)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                Log.Debug("ExecuteTemplateAsync: Cancellation requested. Returning from object type processing prematurely.");
                return 0;
            }

            var objectTypeStopWatch = Stopwatch.StartNew();
            Log.Verbose($"ExecuteTemplateAsync: Processing Metaverse Object Type: {objectType.MetaverseObjectType.Name}");
            var create = metaverseObjectsToCreate;
            // Order attributes so that any attribute an expression (or conditional dependency) references is generated
            // first. Computed once per object type (the dependency graph is static across generated objects), and any
            // circular dependency throws here, before generation begins. See ExampleDataObjectType.
            var orderedTemplateAttributes = objectType.GetTemplateAttributesInDependencyOrder();
            // Read and validate each dependency once, before any thread starts generating: an operator that does not
            // apply to the depended-on attribute's type, or a value that is not of that type, fails the template here.
            var dependencies = BuildDependencyChecks(objectType);
            // A Boolean attribute with a BoolTrueDistribution gets an exact quota of true values over the objects that
            // end up with a value (#877). That count is only known once everything the attribute's generation depends on
            // has been generated for every object, so the ordered attributes are split at each such Boolean into
            // segments: each segment is generated in parallel exactly as before, and between segments the quota is
            // settled in one sequential pass over the whole object set. This was chosen over a shared atomic counter
            // drawn from inside the parallel loop because a counter needs the eligible total up front, which is unknown
            // for a conditional attribute, and because it would hand the last true values to whichever threads finish
            // last rather than spreading them at random. Settling the quota before the next segment also means any
            // attribute that depends on the Boolean sees its final value. An attribute whose value must be unique
            // (#1789) splits the attributes the same way, because the Unique Value Generation service checks values a
            // page at a time, against the database: it is settled between segments too, so anything that reads it sees
            // the value actually issued. A template with neither has one segment, so its generation is unchanged.
            var segments = SplitAtSettledAttributes(orderedTemplateAttributes, out var settledAttributes);
            var objectsOfType = new MetaverseObject[objectType.ObjectsToCreate];
            for (var segmentIndex = 0; segmentIndex < segments.Count; segmentIndex++)
            {
                var segment = segments[segmentIndex];
                var isFirstSegment = segmentIndex == 0;
                var isLastSegment = segmentIndex == segments.Count - 1;
                Parallel.For(0, objectType.ObjectsToCreate, generationParallelOptions,
                    index =>
                    {
                        // Created outside any synchronisation, so flagged for export scope review (#2615): the next
                        // synchronisation of any Connected System reviews each object against every export rule. The
                        // bulk writer persists the flag as given.
                        var metaverseObject = isFirstSegment
                            ? objectsOfType[index] = new MetaverseObject
                            {
                                Type = objectType.MetaverseObjectType,
                                Origin = MetaverseObjectOrigin.Internal,
                                ScopeReviewPending = true
                            }
                            : objectsOfType[index];

                        foreach (var templateAttribute in segment)
                        {
                            if (cancellationToken.IsCancellationRequested)
                            {
                                Log.Verbose("ExecuteTemplateAsync: Cancellation requested. Returning from attribute processing prematurely.");
                                return;
                            }

                            // only supporting Metaverse attributes for now.
                            // generating values for Connector Space values will have to come later, subject to demand
                            if (templateAttribute.MetaverseAttribute != null)
                            {
                                // is this attribute dependent upon another? It is generated only when the dependency holds.
                                if (dependencies.TryGetValue(templateAttribute, out var dependency) && !dependency.IsMet(metaverseObject))
                                    continue;

                                // handle each attribute type in dedicated functions
                                switch (templateAttribute.MetaverseAttribute.Type)
                                {
                                    case AttributeDataType.Text:
                                        GenerateMetaverseStringValue(metaverseObject, templateAttribute, random);
                                        break;
                                    case AttributeDataType.Guid:
                                        GenerateMetaverseGuidValue(metaverseObject, templateAttribute);
                                        break;
                                    case AttributeDataType.Number:
                                        GenerateMetaverseNumberValue(metaverseObject, templateAttribute, random);
                                        break;
                                    case AttributeDataType.LongNumber:
                                        GenerateMetaverseLongNumberValue(metaverseObject, templateAttribute, random);
                                        break;
                                    case AttributeDataType.Decimal:
                                        GenerateMetaverseDecimalValue(metaverseObject, templateAttribute, random);
                                        break;
                                    case AttributeDataType.DateTime:
                                        GenerateMetaverseDateTimeValue(metaverseObject, templateAttribute, random);
                                        break;
                                    case AttributeDataType.Boolean:
                                        GenerateMetaverseBooleanValue(metaverseObject, templateAttribute, random);
                                        break;
                                    case AttributeDataType.Reference:
                                        GenerateMetaverseReferenceValue(metaverseObject, templateAttribute, random, create);
                                        break;
                                    case AttributeDataType.NotSet:
                                        break;
                                    case AttributeDataType.Binary:
                                        break;
                                    default:
                                        throw new ArgumentOutOfRangeException();
                                }
                            }
                        }

                        if (isFirstSegment)
                        {
                            lock (_metaverseObjectLock)
                                create.Add(metaverseObject);
                        }

                        if (!isLastSegment)
                            return;

                        // Atomic counters only; the background reporter (see above) reads objectsGeneratedHolder and does
                        // the asynchronous progress write off this thread, so the loop never blocks on I/O.
                        Interlocked.Increment(ref totalObjectsCreated);
                        Interlocked.Increment(ref objectsGeneratedHolder[0]);
                    });

                if (cancellationToken.IsCancellationRequested)
                {
                    Log.Debug("ExecuteTemplateAsync: Cancellation requested. Returning from attribute generation prematurely.");
                    return 0;
                }

                if (segmentIndex < settledAttributes.Count)
                {
                    var settledAttribute = settledAttributes[segmentIndex];
                    dependencies.TryGetValue(settledAttribute, out var settledDependency);
                    if (HasBooleanTrueDistribution(settledAttribute))
                        AssignDistributedBooleanValues(objectsOfType, settledAttribute, settledDependency, random);
                    else
                        await AssignUniqueValuesAsync(objectsOfType, settledAttribute, settledDependency, random, uniqueValueOptions, databaseGate, cancellationToken);

                    if (cancellationToken.IsCancellationRequested)
                    {
                        Log.Debug("ExecuteTemplateAsync: Cancellation requested. Returning from unique value assignment prematurely.");
                        return 0;
                    }
                }
            }

            // user manager attributes need assigning after all users have been prepared
            GenerateManagerAssignments(metaverseObjectsToCreate, objectType, random);

            objectTypeStopWatch.Stop();
            Log.Information($"ExecuteTemplateAsync: It took {objectTypeStopWatch.Elapsed} to process the {objectType.MetaverseObjectType.Name} Metaverse Object Type");
        }

        // generation is complete: stop the background progress reporter before the change-history and persistence work
        // below touches this database context, and surface any failure the reporter captured.
        progressReporterCts.Cancel();
        await progressReporterTask;

        // Snap the bar to the end of the generation segment before the next phase begins, in case the last interval
        // sample landed below the final count.
        await ReportOverallProgressAsync(generationPhase, totalObjectsToCreate, "Generating objects...");

        // ensure that attribute population percentage values are respected
        // do this by assigning all attributes with values (done), then go and randomly delete the required amount
        RemoveUnnecessaryAttributeValues(template, metaverseObjectsToCreate, random);

        // Populate CachedDisplayName from the generated attribute values
        foreach (var mvo in metaverseObjectsToCreate)
        {
            mvo.CachedDisplayName = ObjectNaming.MetaverseNameFrom(mvo.AttributeValues);
        }

        Log.Information($"ExecuteTemplateAsync: Generated {metaverseObjectsToCreate.Count:N0} objects");
        objectPreparationStopwatch.Stop();

        if (cancellationToken.IsCancellationRequested)
        {
            Log.Debug("ExecuteTemplateAsync: Cancellation requested. Returning after removing unecessary attributes prematurely.");
            return 0;
        }

        // Create change history records for each generated object (if change tracking is enabled). This is the second
        // progress phase: in-memory work, but O(objects), so it reports its own progress (throttled by the report
        // interval) rather than leaving the bar frozen between the generation and persistence phases. The loop is
        // sequential and holds no lock, so an awaited progress write here is safe (unlike the parallel generation loop).
        if (changeTrackingEnabled)
        {
            var changeTrackingStopwatch = Stopwatch.StartNew();
            Log.Information("ExecuteTemplateAsync: Creating change history records for {Count:N0} objects...", metaverseObjectsToCreate.Count);
            var emptyRemovals = new List<MetaverseObjectAttributeValue>();
            var changeHistoryReportStopwatch = Stopwatch.StartNew();
            var changeHistoryIndex = 0;
            foreach (var mvo in metaverseObjectsToCreate)
            {
                await Application.Metaverse.CreateMetaverseObjectChangeAsync(
                    mvo,
                    mvo.AttributeValues,
                    emptyRemovals,
                    initiatedByType,
                    initiatedById,
                    initiatedByName,
                    ObjectChangeType.Created,
                    MetaverseObjectChangeInitiatorType.ExampleData,
                    activityId);

                changeHistoryIndex++;
                if (changeHistoryReportStopwatch.Elapsed >= reportInterval)
                {
                    changeHistoryReportStopwatch.Restart();
                    await ReportOverallProgressAsync(changeHistoryPhase, changeHistoryIndex, "Recording change history...");
                }
            }
            changeTrackingStopwatch.Stop();
            Log.Information("ExecuteTemplateAsync: Change history records created in {Elapsed}", changeTrackingStopwatch.Elapsed);
        }

        // Entering the persistence phase (the final progress phase), nothing persisted yet.
        await ReportOverallProgressAsync(persistencePhase, 0, "Persisting to database...");

        // FK scalar fixup before persistence.
        //
        // The generator builds each MetaverseObjectAttributeValue with the Attribute navigation set
        // (av.Attribute = templateAttribute.MetaverseAttribute) but leaves the AttributeId scalar at
        // its default of 0. EF's previous AddRange path silently filled the FK from the navigation;
        // the raw-SQL/COPY persistence path on the worker hot path writes av.AttributeId directly
        // and would fail with a foreign key violation against MetaverseAttributes.
        //
        // We populate the FK scalar here, at the boundary between generation and persistence,
        // because (a) it's the right architectural seam (the generator's contract is "produce the
        // graph"; the persistence layer's contract is "write what you're given"), and (b) doing it
        // once per template execution is cheaper than threading the FK through every Generate*
        // helper. ReferenceValueId is fixed up later by CreateMetaverseObjectsBulkAsync itself.
        foreach (var av in metaverseObjectsToCreate.SelectMany(mvo => mvo.AttributeValues).Where(av => av.AttributeId == 0 && av.Attribute is not null))
            av.AttributeId = av.Attribute.Id;

        // submit Metaverse Objects to data layer for creation (batched for memory efficiency and progress)
        var persistenceStopwatch = new Stopwatch();
        persistenceStopwatch.Start();

        // Persistence is the final progress phase; map each batch's real persisted count onto the overall progress
        // value so the bar advances through this phase (previously it was pinned at 100% here and only the message
        // moved). A rolling ETA is surfaced in the message.
        Func<PersistenceProgress, Task>? persistenceProgressCallback = null;
        if (progressCallback != null)
        {
            persistenceProgressCallback = async progress =>
            {
                var message = FormatPersistenceProgressMessage(progress);
                await ReportOverallProgressAsync(persistencePhase, progress.ObjectsPersisted, message);
            };
        }

        try
        {
            await Application.Repository.ExampleData.CreateMetaverseObjectsAsync(
                metaverseObjectsToCreate,
                batchSize,
                cancellationToken,
                persistenceProgressCallback);
        }
        catch (OperationCanceledException ex)
        {
            Log.Information(ex, "ExecuteTemplateAsync: Template '{template.Name}' object persistence did not complete as cancellation was requested.");
        }

        persistenceStopwatch.Stop();
        totalTimeStopwatch.Stop();
        Log.Information($"ExecuteTemplateAsync: Template '{template.Name}' complete. {totalObjectsCreated:N0} objects prepared in {objectPreparationStopwatch.Elapsed}. Persisted in {persistenceStopwatch.Elapsed}. Total time: {totalTimeStopwatch.Elapsed}");

        // trying to help garbage collection along. data generation results in a lot of ram usage.
        metaverseObjectsToCreate.Clear();

        return totalObjectsCreated;
    }

    /// <summary>
    /// Periodically reports generation progress (the current value of the shared atomic object counter) to the supplied
    /// callback from a dedicated task, so the parallel generation loop never blocks on the asynchronous progress write.
    /// Runs until cancelled, which the caller does once generation has finished. Any failure other than cancellation
    /// faults the returned task and is surfaced when the caller awaits it.
    /// </summary>
    private static async Task ReportGenerationProgressAsync(
        Func<int, Task> reportGenerated,
        int[] objectsGeneratedHolder,
        TimeSpan interval,
        SemaphoreSlim databaseGate,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(interval, cancellationToken);
                var generated = Volatile.Read(ref objectsGeneratedHolder[0]);
                await databaseGate.WaitAsync(cancellationToken);
                try
                {
                    await reportGenerated(generated);
                }
                finally
                {
                    databaseGate.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // expected when generation completes and the reporter is cancelled
        }
    }

    /// <summary>
    /// Maps a phase-local processed count onto the single continuous overall progress count that spans all
    /// equally-weighted phases of a template execution (generation, an optional change-history build, and
    /// persistence). Each phase processes every object once, so the overall count is
    /// (phase * total + phaseProcessed) / phaseCount, with phaseProcessed clamped to [0, total] and the result
    /// rounded to the nearest object. This is what lets the Activity progress bar advance once from 0% to 100%
    /// across the whole job instead of sweeping to 100% per phase. Returns 0 for an empty template (or a
    /// non-positive phase count), avoiding a divide-by-zero.
    /// </summary>
    /// <param name="phase">Zero-based index of the current phase.</param>
    /// <param name="phaseProcessed">Objects processed so far within the current phase.</param>
    /// <param name="totalObjects">Total objects the template creates (the per-phase object count).</param>
    /// <param name="phaseCount">Number of active phases (2 without change tracking, 3 with).</param>
    internal static int CalculateOverallProgress(int phase, int phaseProcessed, int totalObjects, int phaseCount)
    {
        if (totalObjects <= 0 || phaseCount <= 0)
            return 0;

        var clamped = Math.Clamp(phaseProcessed, 0, totalObjects);
        return (int)Math.Round(((double)phase * totalObjects + clamped) / phaseCount);
    }

    /// <summary>
    /// Formats the per-batch persistence-progress payload into a single human-readable message
    /// suitable for the Activity UI. Includes the batch counter and a rolling ETA derived from the
    /// elapsed persistence time, omitting the ETA on the first batch (when we have no useful rate
    /// measurement) and on the final batch (when there is nothing left to do). The object counter is
    /// deliberately not repeated here: the progress bar's overall count already conveys quantity.
    /// </summary>
    internal static string FormatPersistenceProgressMessage(PersistenceProgress progress)
    {
        var baseMessage = $"Persisting to database... batch {progress.BatchIndex:N0}/{progress.BatchCount:N0}";

        // No ETA on batch 1 (no rate yet) or once we're done
        if (progress.BatchIndex <= 1 || progress.ObjectsPersisted >= progress.TotalObjects || progress.Elapsed <= TimeSpan.Zero)
            return baseMessage;

        var remainingObjects = progress.TotalObjects - progress.ObjectsPersisted;
        var msPerObject = progress.Elapsed.TotalMilliseconds / progress.ObjectsPersisted;
        var etaMs = msPerObject * remainingObjects;
        if (double.IsNaN(etaMs) || double.IsInfinity(etaMs) || etaMs <= 0)
            return baseMessage;

        var eta = TimeSpan.FromMilliseconds(etaMs);
        return $"{baseMessage}, ETA {FormatEta(eta)}";
    }

    private static string FormatEta(TimeSpan eta)
    {
        if (eta.TotalHours >= 1)
            return $"{(int)eta.TotalHours:N0}h {eta.Minutes:D2}m";
        if (eta.TotalMinutes >= 1)
            return $"{eta.Minutes:D2}m {eta.Seconds:D2}s";
        return $"{Math.Max(1, (int)Math.Ceiling(eta.TotalSeconds)):N0}s";
    }
    #endregion

    #region Attribute Generation
    /// <summary>
    /// Re-points every template attribute's <see cref="ExampleDataSetInstance.ExampleDataSet"/> at the
    /// matching fully-loaded set (values included), so generation never depends on the template
    /// retrieval's include chain or the context's tracking behaviour (#1112). Throws when a referenced
    /// set has no values even in its fully-loaded form; generation cannot produce a value from an empty
    /// set, and failing here names the set instead of surfacing an index error from a generation thread.
    /// </summary>
    private static void SubstituteFullyLoadedExampleDataSets(ExampleDataTemplate template, IReadOnlyCollection<ExampleDataSet> fullyLoadedSets)
    {
        var instances = template.ObjectTypes
            .SelectMany(objectType => objectType.TemplateAttributes)
            .SelectMany(templateAttribute => templateAttribute.ExampleDataSetInstances)
            .Where(instance => instance.ExampleDataSet is not null);

        foreach (var instance in instances)
        {
            var fullyLoadedSet = fullyLoadedSets.SingleOrDefault(s => s.Id == instance.ExampleDataSet.Id);
            if (fullyLoadedSet != null)
                instance.ExampleDataSet = fullyLoadedSet;

            if (instance.ExampleDataSet.Values.Count == 0)
                throw new InvalidDataException($"Example Data Set '{instance.ExampleDataSet.Name}' has no values, so no attribute value can be generated from it. Add values to the set or remove it from the template attribute.");
        }
    }

    private void GenerateMetaverseStringValue(
        MetaverseObject metaverseObject,
        ExampleDataTemplateAttribute dataGenerationTemplateAttribute,
        Random random)
    {
        if (dataGenerationTemplateAttribute.MetaverseAttribute == null)
            throw new ArgumentNullException(nameof(dataGenerationTemplateAttribute));

        // expression-based generation: evaluate the expression against the object's already-generated attributes.
        // handled before the pattern/data-set paths because an expression fully determines the value.
        if (dataGenerationTemplateAttribute.IsUsingExpression())
        {
            // An expression that returns null gives the object no value for the attribute, not an empty one (#2179).
            var expressionValue = EvaluateAttributeExpression(_expressionEvaluator, metaverseObject, dataGenerationTemplateAttribute);
            if (expressionValue != null)
            {
                metaverseObject.AttributeValues.Add(new MetaverseObjectAttributeValue
                {
                    Attribute = dataGenerationTemplateAttribute.MetaverseAttribute,
                    StringValue = expressionValue
                });
            }
            return;
        }

        // a string attribute can have a string type or number type value assigned
        if (dataGenerationTemplateAttribute.IsUsingStrings())
        {
            // logic:
            // - if no pattern: handle one or more data set value assignments
            // - if pattern: replace attribute vars, replace system vars and replace example data set vars

            // Every instance's ExampleDataSet was substituted with its fully-loaded (values included)
            // form before generation began (see SubstituteFullyLoadedExampleDataSets, #1112), so the
            // value collections below are always populated.
            string output;
            if (string.IsNullOrEmpty(dataGenerationTemplateAttribute.Pattern) && dataGenerationTemplateAttribute.ExampleDataSetInstances.Count == 1)
            {
                // single example-data set based
                var valueIndex = random.Next(0, dataGenerationTemplateAttribute.ExampleDataSetInstances[0].ExampleDataSet.Values.Count);
                output = dataGenerationTemplateAttribute.ExampleDataSetInstances[0].ExampleDataSet.Values[valueIndex].StringValue;
            }
            else if (string.IsNullOrEmpty(dataGenerationTemplateAttribute.Pattern) && dataGenerationTemplateAttribute.ExampleDataSetInstances.Count > 1)
            {
                // multiple example-data set based:
                // just choose randomly a value from across the datasets. simplest for now
                // would prefer to end up with an even distribution of values from across the datasets, but I ran out of time.
                var dataSetIndex = random.Next(0, dataGenerationTemplateAttribute.ExampleDataSetInstances.Count);
                var valueIndexMaxValue = dataGenerationTemplateAttribute.ExampleDataSetInstances[dataSetIndex].ExampleDataSet.Values.Count;
                var valueIndex = random.Next(0, valueIndexMaxValue);

                output = dataGenerationTemplateAttribute.ExampleDataSetInstances[dataSetIndex].ExampleDataSet.Values[valueIndex].StringValue;
            }
            else if (!string.IsNullOrEmpty(dataGenerationTemplateAttribute.Pattern))
            {
                // pattern generation: replace the attribute variables {First Name}. A pattern whose value must be unique
                // ([UniqueInt], or Example Data Set variables {0}) never reaches here: it is settled between segments by
                // AssignUniqueValuesAsync (#1789).
                output = ReplaceAttributeVariables(metaverseObject, dataGenerationTemplateAttribute.Pattern);
            }
            else if (dataGenerationTemplateAttribute.WeightedStringValues is { Count: > 0 })
            {
#pragma warning disable CS8602 // Dereference of a possibly null reference.
                output = dataGenerationTemplateAttribute.WeightedStringValues.RandomElementByWeight(x => x.Weight).Value;
#pragma warning restore CS8602 // Dereference of a possibly null reference.
            }
            else
            {
                throw new InvalidDataException("ExampleDataTemplateAttribute string attribute configuration not as expected");
            }

            metaverseObject.AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Attribute = dataGenerationTemplateAttribute.MetaverseAttribute,
                StringValue = output
            });
        }
        else if (dataGenerationTemplateAttribute.IsUsingNumbers())
        {
            var numberValue = GenerateRandomNumberValue(dataGenerationTemplateAttribute, random);
            metaverseObject.AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Attribute = dataGenerationTemplateAttribute.MetaverseAttribute,
                StringValue = numberValue.ToString()
            });
        }
        else
        {
            throw new ArgumentException("dataGenerationTemplateAttribute isn't using strings or numbers on a string attribute type");
        }
    }

    /// <summary>
    /// Evaluates an attribute's generation expression against the Metaverse Object's already-generated attribute values
    /// (exposed to the expression via the mv["Attribute Name"] accessor) and returns the resulting text, in JIM's one
    /// text form (#2153, N1), or null when the expression returns no value. A failed evaluation throws, failing the
    /// template execution with an attributed error rather than silently producing a blank value, as does a result with
    /// no single text form: several values, which an Example Data Template attribute does not yet take, or a Binary
    /// value.
    /// </summary>
    internal static string? EvaluateAttributeExpression(
        IExpressionEvaluator expressionEvaluator,
        MetaverseObject metaverseObject,
        ExampleDataTemplateAttribute templateAttribute)
    {
        var attributeName = templateAttribute.MetaverseAttribute!.Name;
        var evaluation = EvaluateAttributeExpressionOutcome(expressionEvaluator, metaverseObject, templateAttribute.Expression!);
        return evaluation.ErrorReason switch
        {
            null => evaluation.Value,
            ExampleDataExpressionErrorReason.EvaluationFailed => throw new InvalidDataException(
                $"ExampleDataServer: failed to evaluate generation expression for attribute '{attributeName}': {evaluation.EvaluationError}"),
            ExampleDataExpressionErrorReason.SeveralValues => throw new InvalidDataException(
                $"ExampleDataServer: the generation expression for attribute '{attributeName}' returned several values; " +
                "an Example Data Template attribute's expression must return one value."),
            ExampleDataExpressionErrorReason.NoTextForm => throw new InvalidDataException(
                $"ExampleDataServer: the generation expression for attribute '{attributeName}' returned a Binary value, which has no text form."),
            _ => throw new InvalidOperationException($"Unknown Example Data expression error reason '{evaluation.ErrorReason}'.")
        };
    }

    /// <summary>
    /// The one evaluation of a template attribute's expression (#2055), which generation and the tester both run:
    /// against the Metaverse Object's already-generated values, to a value in JIM's text form, no value, or an error.
    /// Nothing here throws for the expression's own fault.
    /// </summary>
    private static ExampleDataExpressionEvaluation EvaluateAttributeExpressionOutcome(
        IExpressionEvaluator expressionEvaluator,
        MetaverseObject metaverseObject,
        string expression)
    {
        // Test() evaluates and captures any failure as a result rather than throwing.
        var result = expressionEvaluator.Test(expression, BuildExpressionContext(metaverseObject));
        if (!result.IsValid)
            return Error(ExampleDataExpressionErrorReason.EvaluationFailed, result.ErrorMessage);

        if (ExpressionResultValues.IsCollection(result.Result))
            return Error(ExampleDataExpressionErrorReason.SeveralValues, null, result.Result);

        if (!ExpressionText.TryFormat(result.Result, out var text))
            return Error(ExampleDataExpressionErrorReason.NoTextForm, null, result.Result);

        return text == null
            ? new ExampleDataExpressionEvaluation { Outcome = ExampleDataExpressionOutcome.NoValue }
            : new ExampleDataExpressionEvaluation { Outcome = ExampleDataExpressionOutcome.Value, Value = text, Result = result.Result };

        static ExampleDataExpressionEvaluation Error(ExampleDataExpressionErrorReason reason, string? evaluationError, object? value = null) => new()
        {
            Outcome = ExampleDataExpressionOutcome.Error, ErrorReason = reason, EvaluationError = evaluationError, Result = value
        };
    }

    /// <summary>What an attribute's expression can read: the attributes the template generates on the object, other than itself.</summary>
    private static List<MetaverseAttribute> GeneratedAlongside(ExampleDataObjectType objectType, ExampleDataTemplateAttribute attribute) =>
        objectType.TemplateAttributes
            .Where(other => other.MetaverseAttribute != null && !ReferenceEquals(other, attribute))
            .Select(other => other.MetaverseAttribute!)
            .ToList();

    private static List<string> MetaverseInputsOf(string expression) =>
        ExpressionInputResolver.Resolve(expression)
            .Where(input => input.Source == ExpressionInputSource.Metaverse)
            .Select(input => input.AttributeName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// The <c>mv["..."]</c> inputs of <paramref name="expression"/> that the template does not generate on the object, so
    /// never have a value when it runs. Shared by the tester and the save check (#2055 Phase 3).
    /// </summary>
    private static List<string> InputsNotGenerated(ExampleDataObjectType objectType, ExampleDataTemplateAttribute attribute, string expression)
    {
        var generated = GeneratedAlongside(objectType, attribute);
        return MetaverseInputsOf(expression)
            .Where(name => !generated.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    /// <summary>
    /// Checks every template attribute's expression on save (#2055 Phase 3), as Attribute Flow expressions are checked:
    /// one that does not parse, or reads <c>cs["..."]</c> (Example Data has no Connected System Object), is refused if
    /// it is new or changed, and only warned about if the save leaves it as it was. One reading an attribute the
    /// template does not generate is always only a warning, because a template is built an attribute at a time.
    /// Warnings are stamped onto <see cref="ExampleDataTemplate.SaveWarnings"/>.
    /// </summary>
    /// <exception cref="ExampleDataTemplateAttributeException">A new or changed expression is refused; every one is named.</exception>
    private async Task EnsureTemplateExpressionsAreValidAsync(ExampleDataTemplate template)
    {
        template.SaveWarnings.Clear();
        template.SaveWarningDetails.Clear();
        var withExpressions = template.ObjectTypes
            .SelectMany(objectType => objectType.TemplateAttributes.Where(a => !string.IsNullOrWhiteSpace(a.Expression)).Select(a => (objectType, attribute: a)))
            .ToList();
        if (withExpressions.Count == 0)
            return;

        // The full graph replaces the stored one, so attributes are matched by what they generate, not by id.
        var stored = template.Id > 0 ? await Application.Repository.ExampleData.GetTemplateAsync(template.Id) : null;
        var storedExpressions = (stored?.ObjectTypes ?? [])
            .SelectMany(objectType => objectType.TemplateAttributes.Where(a => !string.IsNullOrWhiteSpace(a.Expression))
                .Select(a => (Key: ExpressionKey(objectType, a), a.Expression)))
            .GroupBy(entry => entry.Key)
            .ToDictionary(group => group.Key, group => group.First().Expression);

        var refusals = new List<JimMessage>();
        foreach (var (objectType, attribute) in withExpressions)
        {
            var expression = attribute.Expression!;
            var unchanged = storedExpressions.TryGetValue(ExpressionKey(objectType, attribute), out var storedExpression) &&
                            string.Equals(storedExpression, expression, StringComparison.Ordinal);
            var name = ServerMessage.Create(nameof(ServerMessages.ExampleAttributeOnType),
                AttributeName(attribute) ?? string.Empty, objectType.MetaverseObjectType?.Name ?? string.Empty);

            foreach (var (message, blocking) in ExpressionProblems(objectType, attribute, expression, name))
            {
                if (blocking && !unchanged)
                    refusals.Add(message);
                else
                {
                    template.SaveWarnings.Add(message.ToEnglish());
                    template.SaveWarningDetails.Add(message);
                }
            }
        }

        if (refusals.Count > 0)
            throw new ExampleDataTemplateAttributeException(refusals.Skip(1).Aggregate(refusals[0],
                (joined, next) => ServerMessage.Create(nameof(ServerMessages.ExampleRefusalsJoined), joined, next)));
    }

    private IEnumerable<(JimMessage Message, bool Blocking)> ExpressionProblems(
        ExampleDataObjectType objectType, ExampleDataTemplateAttribute attribute, string expression, JimMessage name)
    {
        var parsed = _expressionEvaluator.Validate(expression);
        if (!parsed.IsValid)
        {
            yield return (ServerMessage.Create(nameof(ServerMessages.ExampleExpressionDoesNotParse), name, parsed.ErrorMessage ?? string.Empty), true);
            yield break;
        }

        foreach (var input in ExpressionInputResolver.Resolve(expression).Where(i => i.Source == ExpressionInputSource.ConnectedSystem))
        {
            yield return (ServerMessage.Create(nameof(ServerMessages.ExampleExpressionReadsConnectedSystem), name, input.Accessor), true);
        }

        foreach (var missing in InputsNotGenerated(objectType, attribute, expression))
        {
            yield return (ServerMessage.Create(nameof(ServerMessages.ExampleExpressionReadsUngenerated), name, missing,
                objectType.MetaverseObjectType?.Name ?? string.Empty), false);
        }
    }

    /// <summary>
    /// Each template attribute whose expression reads an attribute the template never generates on the object, so that
    /// input never has a value (#2055 Phase 3). Saving only warns about these, because a template is built an attribute
    /// at a time; generation logs them once per run, so a finished template with a dangling read is not silent.
    /// </summary>
    public static IReadOnlyList<string> DescribeDanglingReads(ExampleDataTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);

        return template.ObjectTypes
            .SelectMany(objectType => objectType.TemplateAttributes
                .Where(attribute => !string.IsNullOrWhiteSpace(attribute.Expression))
                .Select(attribute => (objectType, attribute, missing: InputsNotGenerated(objectType, attribute, attribute.Expression!))))
            .Where(read => read.missing.Count > 0)
            .Select(read => $"'{AttributeName(read.attribute)}' on '{read.objectType.MetaverseObjectType?.Name}' reads " +
                            $"{string.Join(", ", read.missing.Select(name => $"mv[\"{name}\"]"))}, which the template does not generate, so it never has a value.")
            .ToList();
    }

    private static (string? ObjectType, string? Attribute) ExpressionKey(ExampleDataObjectType objectType, ExampleDataTemplateAttribute attribute) =>
        (objectType.MetaverseObjectType?.Name, AttributeName(attribute));

    private static string? AttributeName(ExampleDataTemplateAttribute attribute) =>
        attribute.MetaverseAttribute?.Name;

    /// <summary>
    /// Tests a template attribute's expression (#2055) against sample values for the attributes it reads, by the
    /// evaluation generating objects runs. Each sample is converted to the type of the template attribute that generates
    /// it on the same object and held on a transient Metaverse Object, so it reaches the expression as a generated value
    /// would. An input the template does not generate on the object never has a value.
    /// </summary>
    /// <param name="objectType">The template's object type the attribute belongs to, whose template attributes are what
    /// the expression can read.</param>
    /// <param name="attribute">The template attribute under test.</param>
    /// <param name="expression">The expression to test: the attribute's own, or an unsaved edit of it.</param>
    public static ExampleDataExpressionTestResult TestAttributeExpression(
        ExampleDataObjectType objectType,
        ExampleDataTemplateAttribute attribute,
        string expression,
        IReadOnlyList<AttributeSample> samples,
        IExpressionEvaluator expressionEvaluator)
    {
        ArgumentNullException.ThrowIfNull(objectType);
        ArgumentNullException.ThrowIfNull(attribute);
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(expressionEvaluator);

        var generated = GeneratedAlongside(objectType, attribute);
        var read = MetaverseInputsOf(expression);
        var inputs = read
            .Select(name => generated.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)))
            .Where(found => found != null)
            .Select(found => new AttributeSampleDescriptor(found!.Name, found.Type, found.AttributePlurality))
            .ToList();
        var notGenerated = InputsNotGenerated(objectType, attribute, expression);

        var errors = new List<string>();
        var metaverseObject = new MetaverseObject { Type = objectType.MetaverseObjectType };
        foreach (var sample in samples.Where(sample => sample.Values.Count > 0))
        {
            var accessor = $"mv[\"{sample.AttributeName}\"]";
            var target = generated.FirstOrDefault(a => string.Equals(a.Name, sample.AttributeName, StringComparison.OrdinalIgnoreCase));
            if (target == null)
            {
                errors.Add($"{accessor} has a value, but this template does not generate '{sample.AttributeName}' on the object, so the expression would never see one.");
                continue;
            }

            foreach (var typed in TestSampleValues.Typed(accessor, sample.Values, target.Type, target.AttributePlurality, errors))
            {
                var value = TestSampleValues.ToMetaverseValue(target, typed);
                value.MetaverseObject = metaverseObject;
                metaverseObject.AttributeValues.Add(value);
            }
        }

        if (errors.Count > 0)
            return new ExampleDataExpressionTestResult { Inputs = inputs, InputsNotGenerated = notGenerated, InputErrors = errors };

        return new ExampleDataExpressionTestResult
        {
            Inputs = inputs,
            InputsNotGenerated = notGenerated,
            Evaluation = EvaluateAttributeExpressionOutcome(expressionEvaluator, metaverseObject, expression)
        };
    }

    /// <summary>
    /// Tests a template attribute's expression (#2055) with the evaluator generation uses. See the static overload.
    /// </summary>
    public ExampleDataExpressionTestResult TestAttributeExpression(
        ExampleDataObjectType objectType,
        ExampleDataTemplateAttribute attribute,
        string expression,
        IReadOnlyList<AttributeSample> samples) =>
        TestAttributeExpression(objectType, attribute, expression, samples, _expressionEvaluator);

    /// <summary>
    /// What generating objects would do with an expression's outcome, in one sentence an administrator reads beside the
    /// result. The REST API and PowerShell word it the same way.
    /// </summary>
    public static string DescribeExpressionOutcome(ExampleDataExpressionEvaluation evaluation, string attributeName)
    {
        ArgumentNullException.ThrowIfNull(evaluation);

        var target = $"'{attributeName}'";
        const string fails = "generating objects from the template fails";
        return evaluation.Outcome switch
        {
            ExampleDataExpressionOutcome.Value => $"{target} would be generated as this value.",
            ExampleDataExpressionOutcome.NoValue => $"The expression produced no value, so objects are generated without {target}.",
            _ => evaluation.ErrorReason switch
            {
                ExampleDataExpressionErrorReason.EvaluationFailed => $"The expression for {target} failed, so {fails}: {evaluation.EvaluationError}",
                ExampleDataExpressionErrorReason.SeveralValues =>
                    $"The expression for {target} returned several values, but it must return one, so {fails}.",
                ExampleDataExpressionErrorReason.NoTextForm =>
                    $"The expression for {target} returned a value with no text form, such as a Binary value, so {fails}.",
                _ => throw new InvalidOperationException($"Unknown Example Data expression error reason '{evaluation.ErrorReason}'.")
            }
        };
    }

    /// <summary>
    /// Builds an <see cref="ExpressionContext"/> exposing the Metaverse Object's already-generated attribute values via
    /// the mv accessor. There is no Connected System Object during generation, so the cs accessor is empty.
    /// </summary>
    private static ExpressionContext BuildExpressionContext(MetaverseObject metaverseObject)
    {
        // Every value of each attribute, typed, read exactly as synchronisation reads them (#2053).
        var mv = new ExpressionAttributeDictionary();
        foreach (var attributeValue in metaverseObject.AttributeValues.Where(av => av.Attribute != null))
            mv.Add(attributeValue.Attribute.Name, GetExpressionScalarValue(attributeValue));

        return new ExpressionContext(mv.Build());
    }

    /// <summary>
    /// Returns the most appropriate scalar value of a Metaverse Object attribute value for use in an expression.
    /// </summary>
    private static object? GetExpressionScalarValue(MetaverseObjectAttributeValue attributeValue)
    {
        if (attributeValue.StringValue != null)
            return attributeValue.StringValue;
        if (attributeValue.IntValue.HasValue)
            return attributeValue.IntValue.Value;
        if (attributeValue.LongValue.HasValue)
            return attributeValue.LongValue.Value;
        if (attributeValue.DecimalValue.HasValue)
            return attributeValue.DecimalValue.Value;
        if (attributeValue.BoolValue.HasValue)
            return attributeValue.BoolValue.Value;
        if (attributeValue.DateTimeValue.HasValue)
            return attributeValue.DateTimeValue.Value;
        if (attributeValue.GuidValue.HasValue)
            return attributeValue.GuidValue.Value;

        return null;
    }

    /// <summary>
    /// Every template attribute's dependency, read as the depended-on attribute's data type and validated against the
    /// operator catalogue (#2053). Throws <see cref="InvalidOperationException"/> naming both attributes for a dependency
    /// that cannot be evaluated: the API refuses one on save, so reaching here means it was stored before that guard.
    /// </summary>
    private static Dictionary<ExampleDataTemplateAttribute, ExampleDataDependencyCheck> BuildDependencyChecks(ExampleDataObjectType objectType)
    {
        var checks = new Dictionary<ExampleDataTemplateAttribute, ExampleDataDependencyCheck>();
        foreach (var templateAttribute in objectType.TemplateAttributes.Where(ta => ta.AttributeDependency != null))
        {
            var dependency = templateAttribute.AttributeDependency!;
            var dependsOn = dependency.MetaverseAttribute;
            var error = CriterionValidation.ValidateText(dependency.ComparisonType, dependency.StringValue, dependsOn.Type,
                CriterionContext.ExampleData, dependsOn.Name, caseSensitive: true, out var criterion);
            if (error != null)
            {
                throw new InvalidOperationException(
                    $"The {templateAttribute.MetaverseAttribute?.Name} attribute depends on {dependsOn.Name} with a condition that cannot be evaluated: {error}");
            }

            checks[templateAttribute] = new ExampleDataDependencyCheck(dependsOn.Id, dependsOn.Type, criterion);
        }

        return checks;
    }

    private static void GenerateMetaverseGuidValue(MetaverseObject metaverseObject, ExampleDataTemplateAttribute dataGenerationTemplateAttribute)
    {
        if (dataGenerationTemplateAttribute.MetaverseAttribute == null)
            throw new ArgumentNullException(nameof(dataGenerationTemplateAttribute));

        metaverseObject.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Attribute = dataGenerationTemplateAttribute.MetaverseAttribute,
            // random-id: generated attribute data (an object GUID), not a row's id
            GuidValue = Guid.NewGuid()
        });
    }

    private void GenerateMetaverseNumberValue(
        MetaverseObject metaverseObject,
        ExampleDataTemplateAttribute dataGenerationTemplateAttribute,
        Random random)
    {
        if (dataGenerationTemplateAttribute.MetaverseAttribute == null)
            throw new ArgumentNullException(nameof(dataGenerationTemplateAttribute));

        var value = GenerateRandomNumberValue(dataGenerationTemplateAttribute, random);
        metaverseObject.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Attribute = dataGenerationTemplateAttribute.MetaverseAttribute,
            IntValue = value
        });
    }

    private void GenerateMetaverseLongNumberValue(
        MetaverseObject metaverseObject,
        ExampleDataTemplateAttribute dataGenerationTemplateAttribute,
        Random random)
    {
        if (dataGenerationTemplateAttribute.MetaverseAttribute == null)
            throw new ArgumentNullException(nameof(dataGenerationTemplateAttribute));

        // Generate a long value - for now, use int generator and cast to long
        var value = GenerateRandomNumberValue(dataGenerationTemplateAttribute, random);
        metaverseObject.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Attribute = dataGenerationTemplateAttribute.MetaverseAttribute,
            LongValue = value
        });
    }

    private void GenerateMetaverseDecimalValue(
        MetaverseObject metaverseObject,
        ExampleDataTemplateAttribute dataGenerationTemplateAttribute,
        Random random)
    {
        if (dataGenerationTemplateAttribute.MetaverseAttribute == null)
            throw new ArgumentNullException(nameof(dataGenerationTemplateAttribute));

        // Generate a decimal value - for now, use the int generator (an int widens to decimal exactly),
        // mirroring the LongNumber approach above.
        var value = GenerateRandomNumberValue(dataGenerationTemplateAttribute, random);
        metaverseObject.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Attribute = dataGenerationTemplateAttribute.MetaverseAttribute,
            DecimalValue = value
        });
    }

    private static void GenerateMetaverseDateTimeValue(MetaverseObject metaverseObject, ExampleDataTemplateAttribute dataGenerationTemplateAttribute, Random random)
    {
        if (dataGenerationTemplateAttribute.MetaverseAttribute == null)
            throw new ArgumentNullException(nameof(dataGenerationTemplateAttribute));

        var startDate = DateTime.MinValue;
        var endDate = DateTime.MaxValue;
        if (dataGenerationTemplateAttribute is { MinDate: not null, MaxDate: not null })
        {
            // between two dates
            startDate = dataGenerationTemplateAttribute.MinDate.Value;
            endDate = dataGenerationTemplateAttribute.MaxDate.Value;
        }
        else if (dataGenerationTemplateAttribute is { MinDate: not null, MaxDate: null })
        {
            // just a min date
            startDate = dataGenerationTemplateAttribute.MinDate.Value;
        }
        else if (!dataGenerationTemplateAttribute.MinDate.HasValue && dataGenerationTemplateAttribute.MaxDate.HasValue)
        {
            // just a max date
            endDate = dataGenerationTemplateAttribute.MaxDate.Value;
        }

        var timeSpan = endDate - startDate;
        var newSpan = new TimeSpan(0, random.Next(0, (int)timeSpan.TotalMinutes), 0);
        var date = startDate + newSpan;

        metaverseObject.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Attribute = dataGenerationTemplateAttribute.MetaverseAttribute,
            DateTimeValue = date
        });
    }

    /// <summary>
    /// How many of <paramref name="valueCount"/> Boolean values a BoolTrueDistribution of
    /// <paramref name="truePercentage"/> makes true: the nearest whole number, with halves rounded up, so 0% is always
    /// none and 100% is always all.
    /// </summary>
    internal static int CalculateBooleanTrueCount(int valueCount, int truePercentage) =>
        (int)(((long)valueCount * truePercentage + 50) / 100);

    /// <summary>
    /// Whether a template attribute's Boolean values are given by an exact quota rather than at random.
    /// </summary>
    private static bool HasBooleanTrueDistribution(ExampleDataTemplateAttribute templateAttribute) =>
        templateAttribute.MetaverseAttribute?.Type == AttributeDataType.Boolean && templateAttribute.BoolTrueDistribution.HasValue;

    /// <summary>
    /// Splits the dependency-ordered attributes into segments generated in parallel, at each attribute that has to be
    /// settled across the whole object set before anything after it is generated: a Boolean with a
    /// <see cref="ExampleDataTemplateAttribute.BoolTrueDistribution"/> (#877), or an attribute whose value must be unique
    /// (#1789). The settled attributes are returned in order, one per segment boundary; segment <c>i</c> is followed by
    /// settled attribute <c>i</c>. A template with neither has one segment.
    /// </summary>
    private static List<List<ExampleDataTemplateAttribute>> SplitAtSettledAttributes(
        IEnumerable<ExampleDataTemplateAttribute> orderedTemplateAttributes,
        out List<ExampleDataTemplateAttribute> settledAttributes)
    {
        var segments = new List<List<ExampleDataTemplateAttribute>> { new() };
        settledAttributes = [];
        foreach (var templateAttribute in orderedTemplateAttributes)
        {
            if (HasBooleanTrueDistribution(templateAttribute) || NeedsUniqueValue(templateAttribute))
            {
                settledAttributes.Add(templateAttribute);
                segments.Add([]);
            }
            else
            {
                segments[^1].Add(templateAttribute);
            }
        }

        return segments;
    }

    private const string UniqueIntVariable = "[UniqueInt]";

    private static readonly Regex ExampleDataSetVariableRegex = new(@"({\d.*?})", RegexOptions.Compiled);

    /// <summary>
    /// How many objects' unique values are checked with the Unique Value Generation service in one call. Its gates
    /// query once per call, so a page keeps the built-in 10,000-user template to a few dozen round trips.
    /// </summary>
    private const int UniqueValuePageSize = 500;

    /// <summary>
    /// How many values are tried for one object before a unique pattern gives up and fails the template: the same
    /// default limit a generated Synchronisation Rule mapping has. Only an Example Data Set pattern can reach it, when its
    /// sets hold too few unused combinations.
    /// </summary>
    private const int MaximumUniqueValueAttempts = 1000;

    /// <summary>
    /// Whether an attribute's value must be unique, and so is issued through the Unique Value Generation service
    /// (#1789): a text pattern with <c>[UniqueInt]</c> or with Example Data Set variables, or a sequential number. These
    /// are the values example data has always kept unique; the service makes them unique against the Metaverse
    /// Objects that already exist as well as against each other.
    /// </summary>
    private static bool NeedsUniqueValue(ExampleDataTemplateAttribute templateAttribute)
    {
        if (templateAttribute.MetaverseAttribute == null || HasBooleanTrueDistribution(templateAttribute))
            return false;

        return IsUniquePattern(templateAttribute) || IsSequentialNumber(templateAttribute);
    }

    /// <summary>
    /// A text pattern that keeps its value unique: one carrying <c>[UniqueInt]</c>, or drawing from Example Data Sets
    /// through <c>{0}</c>-style variables. Mirrors the string generation path's order: an expression wins over a pattern.
    /// </summary>
    private static bool IsUniquePattern(ExampleDataTemplateAttribute templateAttribute) =>
        templateAttribute.MetaverseAttribute?.Type == AttributeDataType.Text
        && !templateAttribute.IsUsingExpression()
        && !string.IsNullOrEmpty(templateAttribute.Pattern)
        && (templateAttribute.Pattern.Contains(UniqueIntVariable, StringComparison.Ordinal)
            || (templateAttribute.ExampleDataSetInstances.Count > 0 && ExampleDataSetVariableRegex.IsMatch(templateAttribute.Pattern)));

    /// <summary>
    /// A number generated in sequence: any Number, Long Number or Decimal attribute not set to random numbers, and a text
    /// attribute configured for numbers (not strings) the same way. Mirrors which attributes the number generator used
    /// to count up for.
    /// </summary>
    private static bool IsSequentialNumber(ExampleDataTemplateAttribute templateAttribute) =>
        templateAttribute.RandomNumbers != true && templateAttribute.MetaverseAttribute?.Type switch
        {
            AttributeDataType.Number or AttributeDataType.LongNumber or AttributeDataType.Decimal => true,
            AttributeDataType.Text => !templateAttribute.IsUsingStrings() && templateAttribute.IsUsingNumbers(),
            _ => false
        };

    /// <summary>
    /// Settles a unique-valued attribute for every object whose dependency holds (#1789), a page at a time, through the
    /// Unique Value Generation service: a sequential number from the attribute's counter, or a pattern value checked and
    /// claimed against this run, the Metaverse, the retired values register and live generated value assignments.
    /// </summary>
    private async Task AssignUniqueValuesAsync(
        MetaverseObject[] objectsOfType,
        ExampleDataTemplateAttribute templateAttribute,
        ExampleDataDependencyCheck? dependency,
        Random random,
        UniqueValueResolveOptions options,
        SemaphoreSlim databaseGate,
        CancellationToken cancellationToken)
    {
        var eligible = objectsOfType.Where(mvo => dependency == null || dependency.IsMet(mvo)).ToArray();
        if (eligible.Length == 0)
            return;

        var stopwatch = Stopwatch.StartNew();
        if (IsSequentialNumber(templateAttribute))
            await AssignSequentialNumbersAsync(eligible, templateAttribute, options, databaseGate, cancellationToken);
        else
            await AssignUniquePatternValuesAsync(eligible, templateAttribute, random, options, databaseGate, cancellationToken);

        Log.Information("ExecuteTemplateAsync: Issued unique values for {Count:N0} objects' {Attribute} in {Elapsed}",
            eligible.Length, LogSanitiser.Sanitise(templateAttribute.MetaverseAttribute!.Name), stopwatch.Elapsed);
    }

    /// <summary>
    /// Draws a sequential number for each object from the attribute's counter, the same forward-only counter a generated
    /// Sequence mapping on the attribute draws from, so example data and live generation never issue the same number and a
    /// second run carries on where the first stopped. The counter starts at the higher of the configured minimum (or 1)
    /// and one past the attribute's highest existing number.
    /// </summary>
    private async Task AssignSequentialNumbersAsync(
        MetaverseObject[] objects,
        ExampleDataTemplateAttribute templateAttribute,
        UniqueValueResolveOptions options,
        SemaphoreSlim databaseGate,
        CancellationToken cancellationToken)
    {
        var attribute = templateAttribute.MetaverseAttribute!;

        // Transient settings, never saved: example data has no Synchronisation Rule mapping, so nothing is committed as
        // an assignment; the numbers are held by the objects they are saved on. A Decimal attribute is drawn as a Long
        // Number: its numbers come from the same counter, though the Metaverse gate does not read decimal values.
        var settings = new SyncRuleMappingGeneration
        {
            TokenKind = GeneratedValueTokenKind.Sequence,
            SequenceStart = templateAttribute.MinNumber ?? 1,
            SequenceIncrement = 1
        };
        var targetType = attribute.Type switch
        {
            AttributeDataType.Number or AttributeDataType.LongNumber => attribute.Type,
            AttributeDataType.Decimal => AttributeDataType.LongNumber,
            _ => AttributeDataType.Text
        };

        foreach (var page in objects.Chunk(UniqueValuePageSize))
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            var requests = page.Select(_ => new GenerationRequest
            {
                Mode = GeneratedValueMode.Import,
                MetaverseAttributeId = attribute.Id,
                Generation = settings,
                TargetType = targetType,
                AttributeName = attribute.Name
            }).ToList();

            var outcomes = await WithDatabaseGateAsync(databaseGate, () => Application.UniqueValues.ResolveAsync(requests, options));
            for (var i = 0; i < page.Length; i++)
            {
                var outcome = outcomes[i];
                if (outcome.Kind != GenerationOutcomeKind.Generated)
                    throw new InvalidDataException($"Example data could not issue a sequential number for '{attribute.Name}': {outcome.FailureMessage}");

                var number = long.Parse(outcome.Value!, NumberStyles.Integer, CultureInfo.InvariantCulture);
                page[i].AttributeValues.Add(SequentialNumberValue(attribute, number));
            }
        }
    }

    /// <summary>
    /// Runs one Unique Value Generation call while holding <paramref name="databaseGate"/>, so it never overlaps the
    /// progress reporter's Activity write on the shared database context.
    /// </summary>
    private static async Task<T> WithDatabaseGateAsync<T>(SemaphoreSlim databaseGate, Func<Task<T>> work)
    {
        await databaseGate.WaitAsync();
        try
        {
            return await work();
        }
        finally
        {
            databaseGate.Release();
        }
    }

    private static MetaverseObjectAttributeValue SequentialNumberValue(MetaverseAttribute attribute, long number) => attribute.Type switch
    {
        AttributeDataType.Number => new MetaverseObjectAttributeValue
        {
            Attribute = attribute,
            IntValue = number <= int.MaxValue
                ? (int)number
                : throw new InvalidDataException($"The next sequential number for '{attribute.Name}' is {number:N0}, which is too large for a Number attribute.")
        },
        AttributeDataType.LongNumber => new MetaverseObjectAttributeValue { Attribute = attribute, LongValue = number },
        AttributeDataType.Decimal => new MetaverseObjectAttributeValue { Attribute = attribute, DecimalValue = number },
        _ => new MetaverseObjectAttributeValue { Attribute = attribute, StringValue = number.ToString(CultureInfo.InvariantCulture) }
    };

    /// <summary>
    /// Issues a unique pattern value to each object. Example data builds each candidate exactly as it always has
    /// (<see cref="BuildUniquePatternCandidate"/>), and the Unique Value Generation service only says whether it is taken
    /// (<see cref="UniqueValueGenerationServer.ClaimValuesAsync"/>); a taken value is retried with the next attempt, which
    /// numbers <c>[UniqueInt]</c> one higher and draws fresh Example Data Set values.
    /// <para>
    /// The attempt each object starts from is remembered per base value (the pattern with its attribute variables
    /// replaced), so the fortieth "Ada Lovelace" starts at "ada.lovelace40" rather than walking up from the bare value,
    /// and namesakes in one page try different attempts at once: usually one round trip per page, not one per name
    /// already used.
    /// </para>
    /// </summary>
    private async Task AssignUniquePatternValuesAsync(
        MetaverseObject[] objects,
        ExampleDataTemplateAttribute templateAttribute,
        Random random,
        UniqueValueResolveOptions options,
        SemaphoreSlim databaseGate,
        CancellationToken cancellationToken)
    {
        var attribute = templateAttribute.MetaverseAttribute!;
        var pattern = templateAttribute.Pattern!;
        var instances = templateAttribute.ExampleDataSetInstances;
        var nextAttemptByBase = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var page in objects.Chunk(UniqueValuePageSize))
        {
            var baseTexts = page.Select(mvo => ReplaceAttributeVariables(mvo, pattern)).ToArray();
            var attempts = new int[page.Length];
            var tries = new int[page.Length];
            var pending = Enumerable.Range(0, page.Length).ToList();

            while (pending.Count > 0)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;

                // Objects sharing a base value each try a different attempt in the same round, from the lowest one not
                // yet issued: a page of namesakes is settled in one round rather than one round each.
                foreach (var namesakes in pending.GroupBy(i => baseTexts[i]))
                {
                    var next = nextAttemptByBase.GetValueOrDefault(namesakes.Key);
                    foreach (var i in namesakes)
                    {
                        attempts[i] = Math.Max(attempts[i], next);
                        next = attempts[i] + 1;
                    }
                }

                var candidates = pending.Select(i => BuildUniquePatternCandidate(baseTexts[i], attempts[i], instances, random)).ToList();
                var claims = candidates.Select(candidate => new UniqueValueClaim
                {
                    MetaverseAttributeId = attribute.Id,
                    TargetType = AttributeDataType.Text,
                    AttributeName = attribute.Name,
                    Value = candidate
                }).ToList();

                var claimed = await WithDatabaseGateAsync(databaseGate, () => Application.UniqueValues.ClaimValuesAsync(claims, options));

                var stillPending = new List<int>();
                for (var k = 0; k < pending.Count; k++)
                {
                    var i = pending[k];
                    if (claimed[k])
                    {
                        page[i].AttributeValues.Add(new MetaverseObjectAttributeValue { Attribute = attribute, StringValue = candidates[k] });
                        nextAttemptByBase[baseTexts[i]] = Math.Max(nextAttemptByBase.GetValueOrDefault(baseTexts[i]), attempts[i] + 1);
                        continue;
                    }

                    if (++tries[i] >= MaximumUniqueValueAttempts)
                        throw new InvalidDataException($"Example data could not find an unused value for '{attribute.Name}' after {MaximumUniqueValueAttempts:N0} attempts. The Example Data Sets its pattern draws from have too few unused combinations left: add values to them, create fewer objects, or add [UniqueInt] to the pattern.");

                    stillPending.Add(i);
                }

                // A taken value is never tried again by the same object.
                foreach (var i in stillPending)
                    attempts[i]++;

                pending = stillPending;
            }
        }
    }

    /// <summary>
    /// Gives a distributed Boolean its values over every object of the type at once, sequentially (#877). The objects that
    /// get a value are those whose dependency (if any) holds, less the share of them PopulatedValuesPercentage leaves
    /// empty (#2448). That share is chosen here rather than by RemoveUnnecessaryAttributeValues afterwards, because
    /// removing values after the quota was applied would skew it. Exactly <see cref="CalculateBooleanTrueCount"/> of the objects given a value are
    /// given true, chosen at random, and the rest false.
    /// </summary>
    private static void AssignDistributedBooleanValues(
        MetaverseObject[] objectsOfType,
        ExampleDataTemplateAttribute templateAttribute,
        ExampleDataDependencyCheck? dependency,
        Random random)
    {
        var metaverseAttribute = templateAttribute.MetaverseAttribute ?? throw new ArgumentNullException(nameof(templateAttribute));
        var truePercentage = templateAttribute.BoolTrueDistribution ?? throw new ArgumentException("A distributed Boolean needs a BoolTrueDistribution.", nameof(templateAttribute));

        // Only the objects whose condition holds qualify; the share left empty is a share of those, chosen by the same
        // rule RemoveUnnecessaryAttributeValues applies to every other attribute (see ShuffleForPopulation), so the two
        // cannot disagree.
        var qualifying = dependency == null ? objectsOfType : objectsOfType.Where(dependency.IsMet).ToArray();
        var (shuffled, leaveEmpty) = ShuffleForPopulation(qualifying, templateAttribute.PopulatedValuesPercentage, random);

        // The shuffle puts the objects in random order, so the first trueCount of those given a value are a random choice.
        var objectsGivenAValue = shuffled[leaveEmpty..];
        var trueCount = CalculateBooleanTrueCount(objectsGivenAValue.Length, truePercentage);
        for (var i = 0; i < objectsGivenAValue.Length; i++)
        {
            objectsGivenAValue[i].AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Attribute = metaverseAttribute,
                BoolValue = i < trueCount
            });
        }

        Log.Verbose("AssignDistributedBooleanValues: {Attribute}: {TrueCount} of {ValueCount} values true ({Percentage}%); {EmptyCount} objects given no value",
            LogSanitiser.Sanitise(metaverseAttribute.Name), trueCount, objectsGivenAValue.Length, truePercentage, objectsOfType.Length - objectsGivenAValue.Length);
    }

    /// <summary>
    /// A Boolean value chosen at random, for a Boolean attribute with no BoolTrueDistribution. Distributed Booleans are
    /// given their values by <see cref="AssignDistributedBooleanValues"/> instead.
    /// </summary>
    private static void GenerateMetaverseBooleanValue(MetaverseObject metaverseObject, ExampleDataTemplateAttribute dataGenerationTemplateAttribute, Random random)
    {
        if (dataGenerationTemplateAttribute.MetaverseAttribute == null)
            throw new ArgumentNullException(nameof(dataGenerationTemplateAttribute));

        metaverseObject.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Attribute = dataGenerationTemplateAttribute.MetaverseAttribute,
            BoolValue = random.Next(0, 2) == 1
        });
    }

    private static void GenerateMetaverseReferenceValue(MetaverseObject metaverseObject, ExampleDataTemplateAttribute templateAttribute, Random random, List<MetaverseObject> metaverseObjects)
    {
        if (templateAttribute.MetaverseAttribute == null)
            return;

        // skip if this is for a user manager attribute, that's specially handled elsewhere
        if (metaverseObject.Type.Name == Constants.BuiltInObjectTypes.User && templateAttribute.MetaverseAttribute.Name == Constants.BuiltInAttributes.Manager)
            return;


        // debug point. q was null in the query below for some reason. haven't been able to catch it yet
        if (metaverseObjects == null)
        {
            return;
        }

        // is this going to be slow?
        var metaverseObjectsOfTypes = metaverseObjects.Where(q => q != null &&
                                                                  templateAttribute.ReferenceMetaverseObjectTypes != null &&
                                                                  templateAttribute.ReferenceMetaverseObjectTypes.Contains(q.Type)).ToList();

        if (metaverseObjectsOfTypes.Count == 0)
            return;

        if (templateAttribute.MetaverseAttribute.AttributePlurality == AttributePlurality.SingleValued)
        {
            // pick a random Metaverse Object and assign
            var referencedMetaverseObjectIndex = random.Next(0, metaverseObjectsOfTypes.Count);
            var referencedMetaverseObject = metaverseObjectsOfTypes[referencedMetaverseObjectIndex];
            metaverseObject.AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Attribute = templateAttribute.MetaverseAttribute,
                ReferenceValue = referencedMetaverseObject
            });
        }
        else
        {
            // multi-valued attribute
            // determine how many values to pick
            var min = templateAttribute.MvaRefMinAssignments ?? 0;
            var max = templateAttribute.MvaRefMaxAssignments ?? metaverseObjectsOfTypes.Count;
            var attributeValuesToCreate = random.Next(min, max);

            for (var i = 0; i < attributeValuesToCreate; i++)
            {
                var referencedObject = metaverseObjectsOfTypes[random.Next(0, metaverseObjectsOfTypes.Count)];
                metaverseObject.AttributeValues.Add(new MetaverseObjectAttributeValue
                {
                    Attribute = templateAttribute.MetaverseAttribute,
                    ReferenceValue = referencedObject
                });
            }
        }
    }

    private void GenerateManagerAssignments(List<MetaverseObject> metaverseObjectsToCreate, ExampleDataObjectType objectType, Random random)
    {
        Log.Verbose("GenerateManagerAssignments: Started...");
        var templateManagerAttribute = objectType.TemplateAttributes.SingleOrDefault(ta =>
            ta.MetaverseAttribute != null &&
            ta.MetaverseAttribute.Name == Constants.BuiltInAttributes.Manager);

        if (objectType.MetaverseObjectType.Name != Constants.BuiltInObjectTypes.User || templateManagerAttribute is not { MetaverseAttribute: not null, ManagerDepthPercentage: not null })
            return;
            
        // binary tree approach:
        // - project users to new list
        // - create manager list and remove manager from user list
        // - create binary tree using managers
        // - navigate binary tree and assign manager attributes to user objects
        // - then work out how to gradually assign more subordinates from the non-managers list as you go deeper into the tree

        if (templateManagerAttribute == null)
            return;

        if (templateManagerAttribute.ManagerDepthPercentage == null)
            return;

        if (templateManagerAttribute.MetaverseAttribute == null)
            return;

        var users = metaverseObjectsToCreate.Where(mo => mo.Type == objectType.MetaverseObjectType).ToList();
        var managerTreePrepStopwatch = Stopwatch.StartNew();
        var managerAttribute = templateManagerAttribute.MetaverseAttribute;
        var managersNeeded = users.Count * templateManagerAttribute.ManagerDepthPercentage.Value / 100;

        // randomly select managers and remove them from the users list so we have a list of managers and a list of potential direct reports
        var managers = new List<MetaverseObject>();
        for (var i = 0; i < managersNeeded; i++)
        {
            var userIndex = random.Next(0, users.Count);
            managers.Add(users[userIndex]);
            users.RemoveAt(userIndex);
        }

        // we've now got a list of managers, and we've got a list of users who are not managers, and can become non-manager subordinates
        var managerTree = new BinaryTree(managers);
        managerTreePrepStopwatch.Stop();
        var managerTreeNodeCount = 0;
        RecursivelyCountBinaryTreeNodes(managerTree, ref managerTreeNodeCount);
        Log.Verbose($"ExecuteTemplateAsync: Manager tree node count: {managerTreeNodeCount:N0}");
        Log.Verbose($"ExecuteTemplateAsync: Manager tree prep took: {managerTreePrepStopwatch.Elapsed}");

        // navigate the binary tree and assign manager attributes
        var assignManagersStopwatch = Stopwatch.StartNew();
        RecursivelyAssignUserManagers(managerTree, templateManagerAttribute.MetaverseAttribute);

        // do the same for non-manager subordinates, i.e. assign everyone else a manager
        var subordinatesAssigned = 0;
        var subordinatesToAssign = managerTreeNodeCount > 1 ? users.Count / (managerTreeNodeCount - 1) : users.Count;
        RecursivelyAssignSubordinates(managerTree, subordinatesToAssign, users, isFirstNode: true, templateManagerAttribute.MetaverseAttribute, ref subordinatesAssigned);
        Log.Verbose($"ExecuteTemplateAsync: Assigned {subordinatesAssigned:N0} subordinates a manager");

        managerTree = null;
        assignManagersStopwatch.Stop();
        Log.Verbose($"ExecuteTemplateAsync: Assigning managers to binary tree took: {assignManagersStopwatch.Elapsed}");
    }

    /// <summary>
    /// The one rule for which objects an attribute's PopulatedValuesPercentage leaves empty, shared by
    /// <see cref="AssignDistributedBooleanValues"/> and <see cref="RemoveUnnecessaryAttributeValues"/> so the two cannot
    /// drift. The caller passes the objects that qualify for the attribute: every object of the type for an attribute
    /// with no condition, or only those whose condition holds for a conditional one (#2448), so the share is exact
    /// either way. Returns those objects in random order; the first <c>LeaveEmptyCount</c> of them are the objects to
    /// leave empty. They are distinct, so exactly that many are left empty (#2437). The count is
    /// <c>qualifyingCount * (100 - percentage) / 100</c>, rounded down, so the share kept rounds up.
    /// </summary>
    private static (MetaverseObject[] Shuffled, int LeaveEmptyCount) ShuffleForPopulation(
        IReadOnlyCollection<MetaverseObject> qualifyingObjects, int? populatedValuesPercentage, Random random)
    {
        var percentagePopulated = populatedValuesPercentage ?? 100;
        var shuffled = qualifyingObjects.ToArray();
        var leaveEmpty = shuffled.Length * (100 - percentagePopulated) / 100;
        random.Shuffle(shuffled);
        return (shuffled, leaveEmpty);
    }

    private static void RemoveUnnecessaryAttributeValues(ExampleDataTemplate dataGenerationTemplate, IReadOnlyCollection<MetaverseObject> metaverseObjects, Random random)
    {
        Log.Verbose("RemoveUnnecessaryAttributeValues: Started...");
        var stopwatch = Stopwatch.StartNew();
        var attributeValuesRemoved = 0;
        foreach (var dataGenerationObjectType in dataGenerationTemplate.ObjectTypes)
        {
            // find all data generation template attributes that have a population percentage less than 100%
            // that we need to reduce the number of assignments down for

            var metaverseObjectsOfType = metaverseObjects.Where(m => m.Type == dataGenerationObjectType.MetaverseObjectType).ToList();
            // a distributed Boolean already left its share empty when its quota was applied (see AssignDistributedBooleanValues)
            var attributesToReduce = dataGenerationObjectType.TemplateAttributes
                .Where(q => q.PopulatedValuesPercentage < 100 && !HasBooleanTrueDistribution(q))
                .ToList();
            if (attributesToReduce.Count == 0)
                continue;

            // Population % for a conditional attribute is a share of the objects whose condition holds (#2448), so the
            // qualifying objects are found by evaluating the condition itself, the same check generation applied. Using
            // "objects that hold a value" instead would wrongly exclude a qualifying object left without a value for
            // another reason (an expression that produced nothing), which an unconditional attribute counts in its base.
            // Every attribute's qualifying set is taken before any value is removed: a condition may test an attribute
            // that is itself reduced below, and the condition must be judged as it stood when the values were generated.
            // Nothing else changes a depended-on value after generation (manager assignment writes a Reference
            // attribute, and no condition operator applies to a Reference).
            var dependencies = BuildDependencyChecks(dataGenerationObjectType);
            var qualifyingObjects = attributesToReduce
                .Select(attribute => dependencies.TryGetValue(attribute, out var dependency)
                    ? metaverseObjectsOfType.Where(dependency.IsMet).ToList()
                    : metaverseObjectsOfType)
                .ToList();

            for (var i = 0; i < attributesToReduce.Count; i++)
            {
                var dataGenAttributeToReduce = attributesToReduce[i];
                // Distinct objects, so exactly the share Population % names is left empty (#2437). Every value the
                // object holds for the attribute goes, so a multi-valued attribute is emptied, not thinned.
                var (shuffled, leaveEmpty) = ShuffleForPopulation(qualifyingObjects[i], dataGenAttributeToReduce.PopulatedValuesPercentage, random);
                foreach (var metaverseObject in shuffled.Take(leaveEmpty))
                    attributeValuesRemoved += metaverseObject.AttributeValues.RemoveAll(q => q.Attribute == dataGenAttributeToReduce.MetaverseAttribute);
            }
        }
        stopwatch.Stop();
        Log.Verbose($"RemoveUnnecessaryAttributeValues: Removed {attributeValuesRemoved:N0} attribute values. Took {stopwatch.Elapsed} to complete");
    }
    #endregion

    #region Attribute Value Generation
    /// <summary>
    /// Matches attribute variables such as <c>{First Name}</c> (not Example Data Set variables such as <c>{0}</c>). Built
    /// once: compiling it on every call cost a few milliseconds an object, which unique patterns, settled on one thread
    /// rather than across the parallel loop (#1789), paid 10,000 times over for the built-in template.
    /// </summary>
    private static readonly Regex AttributeVariableRegex = new(@"({.*?[^\d]})", RegexOptions.Compiled);

    internal static string ReplaceAttributeVariables(MetaverseObject metaverseObject, string textToProcess)
    {
        // match attribute variables (that do not contain numbers)
        // enumerate, find their value and replace
        foreach (var match in AttributeVariableRegex.Matches(textToProcess).Cast<Match>())
        {
            // snip off the brackets: {} to get the attribute name, i.e FirstName
            var attributeName = match.Value[1..^1];

            // find the attribute value on the Metaverse Object. Attribute names ignore case (#2051).
            var resolvedName = ConfigurationName.Resolve(metaverseObject.AttributeValues.Select(q => q.Attribute.Name), attributeName);
            var attribute = metaverseObject.AttributeValues.SingleOrDefault(q => q.Attribute.Name == resolvedName) ?? throw new InvalidDataException($"AttributeValue not found for Attribute: {attributeName}. Check your pattern. Check that you have added the ExampleDataTemplateAttribute before the pattern is defined.");
            textToProcess = textToProcess.Replace(match.Value, attribute.StringValue);
        }

        return textToProcess;
    }

    /// <summary>
    /// Builds attempt <paramref name="attemptIndex"/> (zero-based) of a unique pattern's value from
    /// <paramref name="baseText"/>, the pattern with its attribute variables already replaced: <c>[UniqueInt]</c> is
    /// removed at attempt 0 and replaced with 2, 3, ... at attempts 1, 2, ..., in place; each Example Data Set variable
    /// (<c>{0}</c>, <c>{1}</c>) is replaced with a fresh random value from its set at every attempt.
    /// </summary>
    private static string BuildUniquePatternCandidate(string baseText, int attemptIndex, List<ExampleDataSetInstance> exampleDataSetInstances, Random random)
    {
        var text = baseText.Replace(UniqueIntVariable, attemptIndex == 0 ? string.Empty : (attemptIndex + 1).ToString(CultureInfo.InvariantCulture));
        if (exampleDataSetInstances.Count == 0)
            return text;

        foreach (var variable in ExampleDataSetVariableRegex.Matches(text).Select(match => match.Value).Distinct().ToList())
        {
            // snip off the brackets: {} to get the variable, i.e. {0}, an index into the attribute's Example Data Sets
            var exampleDataSetIndex = int.Parse(variable[1..^1], CultureInfo.InvariantCulture);
            if (exampleDataSetIndex >= exampleDataSetInstances.Count)
                throw new InvalidDataException("ExampleDataTemplateAttribute example data set index variable is too high. Smaller number needed. Must be within the bounds of the assigned ExampleDataSets");

            var exampleDataSet = exampleDataSetInstances[exampleDataSetIndex].ExampleDataSet;
            var randomValue = exampleDataSet.Values[random.Next(0, exampleDataSet.Values.Count)].StringValue;
            if (string.IsNullOrEmpty(randomValue))
                throw new InvalidDataException("Did not get a string ExampleDataSetValue value from the randomly selected list of values.");

            text = text.Replace(variable, randomValue);
        }

        return text;
    }

    private static int GenerateRandomNumberValue(ExampleDataTemplateAttribute dataGenTemplateAttribute, Random random)
    {
        if (dataGenTemplateAttribute.MetaverseAttribute == null)
            throw new InvalidDataException("Only supporting MetaverseObjects for now");

        // Sequential numbers are issued by the Unique Value Generation service between segments (AssignUniqueValuesAsync,
        // #1789); reaching here with one would issue a number that no counter knows about.
        if (IsSequentialNumber(dataGenTemplateAttribute))
            throw new InvalidOperationException($"Sequential numbers for '{dataGenTemplateAttribute.MetaverseAttribute.Name}' are assigned by the Unique Value Generation service, not generated inline.");

        if (dataGenTemplateAttribute is { MinNumber: not null, MaxNumber: null })
            return random.Next(dataGenTemplateAttribute.MinNumber.Value, int.MaxValue); // min value only
        if (dataGenTemplateAttribute is { MinNumber: null, MaxNumber: not null })
            return random.Next(dataGenTemplateAttribute.MaxNumber.Value); // max value only
        if (dataGenTemplateAttribute is { MinNumber: not null, MaxNumber: not null })
            return random.Next(dataGenTemplateAttribute.MinNumber.Value, dataGenTemplateAttribute.MaxNumber.Value); // min and max values

        return 1;
    }
    #endregion

    #region Manager Assignment
    private static void RecursivelyCountBinaryTreeNodes(BinaryTree binaryTree, ref int nodeCount)
    {
        nodeCount++;
        if (binaryTree.Left != null)
            RecursivelyCountBinaryTreeNodes(binaryTree.Left, ref nodeCount);

        if (binaryTree.Right != null)
            RecursivelyCountBinaryTreeNodes(binaryTree.Right, ref nodeCount);
    }

    private static void RecursivelyAssignUserManagers(BinaryTree binaryTree, MetaverseAttribute managerAttribute)
    {
        // binaryTree.MetaverseObject is the manager
        // assign this in a manager attribute to both the left and right branches

        if (binaryTree.Left != null)
        {
            binaryTree.Left.MetaverseObject.AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Attribute = managerAttribute,
                ReferenceValue = binaryTree.MetaverseObject
            });

            RecursivelyAssignUserManagers(binaryTree.Left, managerAttribute);
        }

        if (binaryTree.Right == null) 
            return;
            
        binaryTree.Right.MetaverseObject.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Attribute = managerAttribute,
            ReferenceValue = binaryTree.MetaverseObject
        });

        RecursivelyAssignUserManagers(binaryTree.Right, managerAttribute);
    }

    private static void RecursivelyAssignSubordinates(BinaryTree binaryTree, int subordinatesToAssign, List<MetaverseObject> users, bool isFirstNode, MetaverseAttribute managerAttribute, ref int subordinatesAssigned)
    {
        if (isFirstNode)
        {
            // don't assign any subordinates. the top manager can just have managers as subordinates
            isFirstNode = false;
        }
        else
        {
            // take the required number of subordinates out of the user list and assign them as subordinates to this manager
            var availableSubordinates = users.Count >= subordinatesToAssign ? subordinatesToAssign : users.Count;
            var subordinates = new MetaverseObject[availableSubordinates];
            for (var i = 0; i < availableSubordinates; i++)
                subordinates[i] = users[i];
            users.RemoveRange(0, subordinates.Length);

            foreach (var user in subordinates)
            {
                user.AttributeValues.Add(new MetaverseObjectAttributeValue
                {
                    Attribute = managerAttribute,
                    ReferenceValue = binaryTree.MetaverseObject
                });

                subordinatesAssigned++;
            }
        }

        // now recurse and do the same for the left and right branches, if they exist
        if (binaryTree.Left != null)
            RecursivelyAssignSubordinates(binaryTree.Left, subordinatesToAssign, users, isFirstNode, managerAttribute, ref subordinatesAssigned);

        if (binaryTree.Right != null)
            RecursivelyAssignSubordinates(binaryTree.Right, subordinatesToAssign, users, isFirstNode, managerAttribute, ref subordinatesAssigned);
    }
    #endregion
}