// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Resources;
using JIM.Application.Localisation;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using JIM.Application.Staging;
using JIM.Connectors;
using JIM.Models.Activities;
using JIM.Models.Activities.DTOs;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Enums;
using JIM.Models.History;
using JIM.Models.Exceptions;
using JIM.Models.Interfaces;
using JIM.Models.Localisation;
using JIM.Models.Resources;
using JIM.Models.Logic;
using JIM.Models.Logic.DTOs;
using JIM.Models.Security;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using JIM.Models.Tasking;
using JIM.Models.Tasking.DTOs;
using JIM.Models.Transactional;
using JIM.Models.Transactional.DTOs;
using JIM.Models.Utility;
using JIM.Application.Diagnostics;
using JIM.Application.Exceptions;
using JIM.Application.Interfaces;
using JIM.Application.Expressions;
using JIM.Application.Services;
using JIM.Application.Utilities;
using JIM.Models.Search;
using JIM.Utilities;
using Serilog;
using CsText = JIM.Application.Resources.ConnectedSystemMessages;
using Msg = JIM.Application.Localisation.ConnectedSystemMessage;

namespace JIM.Application.Servers;

public partial class ConnectedSystemServer
{
    private JimApplication Application { get; }

    /// <summary>
    /// Internal and settable so tests can substitute a stub Connector for the server's own schema handling;
    /// production code never assigns it.
    /// </summary>
    internal IConnectorFactory ConnectorFactory { private get; set; } = new ConnectorFactory();

    private readonly ObjectMatchingRuleValidator _objectMatchingRuleValidator = new(new DynamicExpressoEvaluator());
    private readonly ScopingCriterionExpressionValidator _scopingCriterionExpressionValidator = new(new DynamicExpressoEvaluator());

    internal ConnectedSystemServer(JimApplication application, IConnectorFactory? connectorFactory = null)
    {
        Application = application;

        // The constructor parameter is a convenience over the property above, not a second seam: tests that
        // build a whole JimApplication (the password fan-out ones) can hand the factory in at construction
        // rather than reaching into the server afterwards. Both routes end at the same field.
        if (connectorFactory != null)
            ConnectorFactory = connectorFactory;
    }

    /// <summary>
    /// Resolves the Connector implementation for a Connected System's Connector Definition, configuring it with
    /// credential protection and certificate validation when it supports them, and with the Connected System's SCIM
    /// store when it reads one.
    /// </summary>
    /// <exception cref="NotSupportedException">Thrown when the Connector Definition is not recognised.</exception>
    /// <remarks>
    /// Encrypts, in place, any of the Connected System's credentials still in clear first (#2680). A Connector only ever
    /// accepts an encrypted credential, and the Connected System it is created for may carry one an administrator has
    /// typed and not yet saved (the portal validates its settings before saving them). Every server path that hands a
    /// Connector a Connected System's settings creates the Connector here first, so none can hand it one in clear.
    /// </remarks>
    internal IConnector CreateConnector(ConnectedSystem connectedSystem)
    {
        ProtectEncryptedSettingValues(connectedSystem);
        var connector = ConnectorFactory.Create(connectedSystem.ConnectorDefinition.Name, Application.CredentialProtection, Application.Certificates);
        if (connector is IConnectorScimResourceStoreAware storeAware)
            storeAware.SetScimResourceStore(new ScimResourceStoreService(Application, connectedSystem.Id));
        return connector;
    }

    /// <summary>
    /// The export settling window (<see cref="IConnectorExportSettling"/>, #3210) the Connector of each Connected System
    /// declares, by Connected System id, for those that declare one. Each Connector is created through the Connector
    /// factory, once per Connector Definition, and never connected: the window is a property of the Connector, not of
    /// its target, so nothing here reaches a Connected System. A Connector Definition this JIM has no Connector for
    /// declares nothing.
    /// </summary>
    /// <param name="connectorDefinitionNames">The name of each Connected System's Connector Definition, by Connected
    /// System id.</param>
    internal Dictionary<int, TimeSpan> GetExportSettlingWindows(IReadOnlyDictionary<int, string> connectorDefinitionNames)
    {
        ArgumentNullException.ThrowIfNull(connectorDefinitionNames);

        var windows = new Dictionary<int, TimeSpan>();
        var windowsByDefinition = new Dictionary<string, TimeSpan?>(StringComparer.Ordinal);
        foreach (var (connectedSystemId, connectorDefinitionName) in connectorDefinitionNames)
        {
            if (!windowsByDefinition.TryGetValue(connectorDefinitionName, out var window))
            {
                window = ReadExportSettlingWindow(connectorDefinitionName);
                windowsByDefinition[connectorDefinitionName] = window;
            }

            if (window is { } declared && declared > TimeSpan.Zero)
                windows[connectedSystemId] = declared;
        }

        return windows;
    }

    /// <summary>
    /// The export settling window the Connector of a Connector Definition declares, or null when it declares none, or
    /// when this JIM has no Connector of that name. The Connector is built only to be asked, and released afterwards.
    /// </summary>
    private TimeSpan? ReadExportSettlingWindow(string connectorDefinitionName)
    {
        IConnector connector;
        try
        {
            connector = ConnectorFactory.Create(connectorDefinitionName);
        }
        catch (NotSupportedException)
        {
            Log.Debug("ReadExportSettlingWindow: No Connector exists for Connector Definition {Name}, so it declares no export settling window.",
                LogSanitiser.Sanitise(connectorDefinitionName));
            return null;
        }

        try
        {
            return (connector as IConnectorExportSettling)?.ExportSettlingWindow;
        }
        finally
        {
            (connector as IDisposable)?.Dispose();
        }
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Configuration change capture
    // Captures a redacted, versioned configuration snapshot onto a configuration-change Activity. Called after the
    // entity has been persisted (so its id and graph are current) and before the Activity is completed, so the snapshot
    // fields are saved as part of the existing CompleteActivityAsync update. The toggle, dedupe-guard, versioning and
    // best-effort behaviours are owned by the shared ConfigurationChangeCaptureService; these wrappers supply only the
    // type-specific snapshot builders.
    // -----------------------------------------------------------------------------------------------------------------

    private async Task<ConfigurationChangeCaptureOutcome> CaptureConfigurationChangeAsync(Activity activity, ConnectedSystem connectedSystem, string? changeReason)
    {
        return await Application.ConfigurationChangeCapture.CaptureChangeAsync(activity, changeReason,
            ActivityTargetType.ConnectedSystem, connectedSystem.Id,
            async hashKey => await Application.ConfigurationSnapshots.CreateSnapshotAsync(connectedSystem, hashKey),
            $"Connected System {connectedSystem.Id}");
    }

    private async Task<ConfigurationChangeCaptureOutcome> CaptureConfigurationChangeAsync(Activity activity, SyncRule syncRule, string? changeReason)
    {
        return await Application.ConfigurationChangeCapture.CaptureChangeAsync(activity, changeReason,
            ActivityTargetType.SynchronisationRule, syncRule.Id,
            async hashKey => await Application.ConfigurationSnapshots.CreateSnapshotAsync(syncRule, hashKey),
            $"Synchronisation Rule {syncRule.Id}");
    }

    // Captures a versioned configuration snapshot for a Synchronisation Rule whose change was made through a granular
    // sub-entity endpoint (an Attribute Flow mapping, a matching rule, etc.). The parent rule is reloaded in full so the
    // snapshot reflects persisted truth rather than the caller's partial in-memory sub-entity graph; without this the
    // rule's captured history drifts from reality and a later whole-rule save reports pre-existing children as "added".
    // The supplied Activity is already SyncRule-targeted, so capturing onto it surfaces the change in the rule's history.
    //
    // The change is also recorded as awaiting synchronisation (#2615) when it can change what an import produces, which
    // covers every granular endpoint that routes through here: an Attribute Flow mapping, an Advanced Mode Object
    // Matching Rule, a schema refresh disabling a flow. A caller whose change cannot affect a synchronisation says so
    // with recordsAwaitingSynchronisation: false (a configuration test case is the one such caller). Defaulting to
    // recording is the safe way round: a new caller that forgets the flag processes a type needlessly rather than
    // leaving its objects wrong.
    internal async Task CaptureSyncRuleConfigurationChangeAsync(Activity activity, int syncRuleId, bool recordsAwaitingSynchronisation = true, string? changeReason = null)
    {
        if (syncRuleId <= 0)
            return;

        var rule = await Application.Repository.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (rule == null)
            return;

        var outcome = await CaptureConfigurationChangeAsync(activity, rule, changeReason);
        if (recordsAwaitingSynchronisation)
        {
            // A granular endpoint flags no export review (only a whole-rule save can move a rule's scope), so an export
            // Attribute Flow edit made here is left for a Full Synchronisation.
            RecordWhetherFullSynchronisationIsNeeded(activity, rule, outcome, flaggedExportReview: false);
            await RecordConfigurationChangeAwaitingSynchronisationAsync(activity, rule, outcome, isNew: false);
        }
    }

    // A configuration change can take away the reason a queued Pending Export change exists: an export Synchronisation
    // Rule or Attribute Flow disabled, removed or deleted. Withdrawing those changes as the change is saved keeps the
    // Pending Exports page truthful at once, rather than until the next export (which runs the same check first, as the
    // backstop). It runs for every rule save, import rules included, and deliberately takes no cue from the rule the
    // caller handed over (its direction, say): the check re-reads the Connected System's rules and queue from the
    // database and decides from those alone, so an import rule's system simply has nothing to withdraw.
    private Task WithdrawQueuedExportChangesAsync(SyncRule syncRule) =>
        Application.ExportExecution.WithdrawQueuedChangesWithoutAuthorityAsync(
            syncRule.ConnectedSystem?.Id ?? syncRule.ConnectedSystemId, syncRule.ConnectedSystem?.Name);

    private async Task WithdrawQueuedExportChangesAsync(int syncRuleId)
    {
        var rule = await Application.Repository.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (rule != null)
            await WithdrawQueuedExportChangesAsync(rule);
    }

    // Export evaluation is driven by an object's own values changing, so a change to which objects an export rule
    // covers (created, re-enabled, provisioning switched on, Scoping Criteria changed) would otherwise reach none of a
    // stable population (#1925). The rule as stored is read before the save, untracked: the portal editor and the REST
    // controllers load the rule tracked and edit it in memory before calling the save, and the first flush below
    // would write those edits, leaving nothing to compare against. Import rules are not read at all.
    private async Task<(bool IsNewRule, SyncRuleScopeState? StoredState)> ReadExportScopeStateBeforeSaveAsync(SyncRule syncRule)
    {
        if (syncRule.Id == 0)
            return (true, null);

        return syncRule.Direction == SyncRuleDirection.Export
            ? (false, await Application.Repository.ConnectedSystems.GetSyncRuleScopeStateAsync(syncRule.Id))
            : (false, null);
    }

    // Flags every Metaverse Object of the rule's type for export scope review when the save can have moved objects into
    // or out of the rule's scope, or changed its Deprovisioning Action, so the next synchronisation of any Connected
    // System provisions and deprovisions them against the rule as it now stands (#1925, #1970). Disabling a rule or
    // switching provisioning off flags nothing: neither destroys what already exists. A save that leaves scope and the
    // Deprovisioning Action alone (a rename, an Attribute Flow edit) flags nothing either; a changed Attribute Flow
    // reaches existing objects through the target's drift detection instead. Returns whether it flagged, which the save
    // records with the change for the drift indicator (what the review carries is not left for a Full Synchronisation).
    private async Task<bool> FlagExportScopeReviewAsync(SyncRule syncRule, bool isNewRule, SyncRuleScopeState? storedState)
    {
        // The decision is the policy's, which the acknowledgement before the save asks too, so the two cannot disagree.
        if (!ConfigurationChangeSynchronisationPolicy.FlagsExportReview(syncRule, isNewRule, storedState))
            return false;

        var metaverseObjectTypeId = syncRule.ResolveMetaverseObjectTypeId();
        var newlyFlagged = await Application.SyncRepo.FlagMetaverseObjectsOfTypeForScopeReviewAsync(metaverseObjectTypeId);
        Log.Information("FlagExportScopeReviewAsync: export Synchronisation Rule {RuleId} ({RuleName}) changed which objects it covers, " +
            "or what it does to those leaving its scope; flagged {Count} Metaverse Object(s) of type {TypeId} for export scope review " +
            "at the next synchronisation (#1925, #1970)",
            syncRule.Id, LogSanitiser.Sanitise(syncRule.Name), newlyFlagged, metaverseObjectTypeId);
        return true;
    }

    // Records on the save's Activity whether anything in the change is left for a Full Synchronisation (#2615): the
    // judgement the acknowledgement before the save stated, asked of the policy with the same outcome and the same two
    // decisions, kept where the drift indicator reads it so a change synchronisation applies by itself is not counted as
    // drift. Nothing is recorded when the capture compared nothing, and the Activity then counts as it always did.
    private static void RecordWhetherFullSynchronisationIsNeeded(
        Activity activity, SyncRule syncRule, ConfigurationChangeCaptureOutcome outcome, bool flaggedExportReview) =>
        activity.ConfigurationChangeNeedsFullSynchronisation = ConfigurationChangeSynchronisationPolicy.NeedsFullSynchronisation(
            outcome, ConfigurationChangeSynchronisationPolicy.RecordsAwaitingSynchronisation(syncRule, outcome), flaggedExportReview);

    // Connected System counterpart of CaptureSyncRuleConfigurationChangeAsync: reloads the whole Connected System so a
    // change made through a granular sub-entity endpoint (a Run Profile, an object-type or attribute selection, a
    // partition or container selection) records a complete, versioned snapshot under the system's configuration history.
    internal async Task<ConfigurationChangeCaptureOutcome?> CaptureConnectedSystemConfigurationChangeAsync(Activity activity, int connectedSystemId)
    {
        if (connectedSystemId <= 0)
            return null;

        var connectedSystem = await Application.Repository.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId);
        return connectedSystem == null ? null : await CaptureConfigurationChangeAsync(activity, connectedSystem, changeReason: null);
    }

    // Routes an Object Matching Rule change to the configuration history of whichever object owns the rule: the
    // Synchronisation Rule in Advanced Mode (the rule attaches to a SyncRule, resolved from the scalar FK or the
    // navigation), or the Connected System in Simple Mode (the rule attaches to a Connected System Object Type).
    // Simple Mode rules previously captured nothing at all.
    private async Task CaptureObjectMatchingRuleConfigurationChangeAsync(Activity activity, ObjectMatchingRule rule)
    {
        var syncRuleId = rule.SyncRuleId ?? rule.SyncRule?.Id;
        if (syncRuleId is > 0)
        {
            await CaptureSyncRuleConfigurationChangeAsync(activity, syncRuleId.Value);
            return;
        }

        var connectedSystemId = rule.ConnectedSystemObjectType?.ConnectedSystemId;
        if (connectedSystemId == null && rule.ConnectedSystemObjectTypeId.HasValue)
        {
            var objectType = await Application.Repository.ConnectedSystems.GetObjectTypeAsync(rule.ConnectedSystemObjectTypeId.Value);
            connectedSystemId = objectType?.ConnectedSystemId;
        }

        if (connectedSystemId is not > 0)
            return;

        var outcome = await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystemId.Value);

        // The capture above is of the whole Connected System and names no Object Type, so the type the rule is on is
        // carried through here for the change awaiting synchronisation (#2615).
        var objectTypeId = rule.ConnectedSystemObjectTypeId ?? rule.ConnectedSystemObjectType?.Id;
        if (outcome != null && objectTypeId is > 0)
            await RecordSimpleModeMatchingRuleChangeAwaitingSynchronisationAsync(activity, connectedSystemId.Value, objectTypeId.Value, outcome);
    }

    /// <summary>
    /// Captures a tombstone snapshot of a Synchronisation Rule onto its delete Activity, before the rule is removed.
    /// Unlike create/update capture this does not set <see cref="Activity.SyncRuleId"/> or a version: the rule is
    /// deleted before the Activity completes, so (matching the existing delete path) the Activity is left unlinked and
    /// the snapshot is surfaced via the Activity itself rather than the object's history.
    /// </summary>
    private async Task CaptureConfigurationDeletionAsync(Activity activity, SyncRule syncRule, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureDeletionAsync(activity, changeReason,
            async hashKey => await Application.ConfigurationSnapshots.CreateSnapshotAsync(syncRule, hashKey),
            $"Synchronisation Rule {syncRule.Id}");
    }

    // Captures a tombstone snapshot of a Connected System onto its delete Activity, before the system is removed. The
    // system is reloaded in full (its Run Profiles, object types, partitions and setting values, secrets redacted) so
    // the snapshot reflects persisted truth; if it has already gone (null reload) capture is skipped. Matching the
    // Synchronisation Rule and Connector Definition deletion behaviour, this sets neither the Activity's target column
    // nor a version; the snapshot is surfaced via the Activity itself rather than the object's history.
    private async Task CaptureConnectedSystemDeletionAsync(Activity activity, int connectedSystemId, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureDeletionAsync(activity, changeReason,
            async hashKey =>
            {
                var connectedSystem = await Application.Repository.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId);
                return connectedSystem == null ? null : await Application.ConfigurationSnapshots.CreateSnapshotAsync(connectedSystem, hashKey);
            },
            $"Connected System {connectedSystemId}");
    }

    // Captures a redacted, versioned snapshot of a Connector Definition onto its audit Activity via the shared
    // ConfigurationChangeCaptureService. The definition is reloaded with its files and settings so the snapshot
    // reflects persisted truth rather than the caller's partial in-memory graph; call it after the change has been
    // persisted and before the Activity is completed. A file change rolls up here too (the file methods reload the
    // owning definition), matching the granular sub-entity precedent used for Synchronisation Rules and Schedules.
    private async Task CaptureConnectorDefinitionConfigurationChangeAsync(Activity activity, int connectorDefinitionId, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureChangeAsync(activity, changeReason,
            ActivityTargetType.ConnectorDefinition, connectorDefinitionId,
            async hashKey =>
            {
                var definition = await Application.Repository.ConnectedSystems.GetConnectorDefinitionAsync(connectorDefinitionId);
                return definition == null ? null : Application.ConfigurationSnapshots.CreateSnapshot(definition, hashKey);
            },
            $"Connector Definition {connectorDefinitionId}");
    }

    // Captures a tombstone snapshot of a Connector Definition onto its delete Activity, before it is removed. Matching
    // the Synchronisation Rule and Schedule deletion behaviour, this sets neither the Activity's target column nor a
    // version; the snapshot is surfaced via the Activity itself rather than the object's history.
    private async Task CaptureConnectorDefinitionDeletionAsync(Activity activity, ConnectorDefinition connectorDefinition, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureDeletionAsync(activity, changeReason,
            async hashKey =>
            {
                // Reload with files and settings for a complete tombstone; fall back to the caller's entity if already gone.
                var persisted = await Application.Repository.ConnectedSystems.GetConnectorDefinitionAsync(connectorDefinition.Id) ?? connectorDefinition;
                return Application.ConfigurationSnapshots.CreateSnapshot(persisted, hashKey);
            },
            $"Connector Definition {connectorDefinition.Id}");
    }

    /// <summary>
    /// Records a System-attributed Create Activity and version-1 baseline snapshot for a built-in Connector Definition
    /// that has just been seeded, grouping it under the seeding pass's parent Activity. Like the built-in Predefined
    /// Searches, the built-in Connector Definitions are persisted together in one seeding repository batch, so the
    /// baseline is recorded after the batch rather than by re-routing each through
    /// <see cref="CreateConnectorDefinitionAsync"/>. Idempotency is the caller's responsibility:
    /// <see cref="SeedingServer"/> only calls this for definitions it created in the current pass, so it is safe even
    /// when configuration change tracking is disabled and no snapshot is recorded.
    /// </summary>
    internal async Task RecordSeededConnectorDefinitionBaselineAsync(int connectorDefinitionId, string connectorName, Guid parentActivityId)
    {
        var activity = new Activity
        {
            TargetName = connectorName,
            TargetType = ActivityTargetType.ConnectorDefinition,
            TargetOperationType = ActivityTargetOperationType.Create,
            ParentActivityId = parentActivityId,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.CreatedBuiltInConnectorDefinition), connectorName)
        };
        await Application.Activities.CreateSystemActivityAsync(activity);

        try
        {
            await CaptureConnectorDefinitionConfigurationChangeAsync(activity, connectorDefinitionId,
                "Built-in Connector Definition created automatically by JIM.");
            await Application.Activities.CompleteActivityAsync(activity);
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    #region Connector Definitions
    /// <summary>
    /// The Connector Definitions an administrator can choose from.
    /// </summary>
    public async Task<IList<ConnectorDefinitionHeader>> GetConnectorDefinitionHeadersAsync() =>
        await Application.Repository.ConnectedSystems.GetConnectorDefinitionHeadersAsync();

    public async Task<ConnectorDefinition?> GetConnectorDefinitionAsync(int id, bool withChangeTracking = false)
    {
        return await Application.Repository.ConnectedSystems.GetConnectorDefinitionAsync(id, withChangeTracking);
    }

    public async Task<ConnectorDefinition?> GetConnectorDefinitionAsync(string name, bool withChangeTracking = false)
    {
        return await Application.Repository.ConnectedSystems.GetConnectorDefinitionAsync(name, withChangeTracking);
    }

    /// <summary>
    /// Gets the wire standard a Connected System's schema follows, as declared by its Connector, so the portal
    /// can show the right Standard Mapping hints in the Attribute Flow editor (#1122). Returns
    /// <see cref="AttributeStandard.NotSet"/> when the Connector declares none, or the Connected System is gone.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    public async Task<AttributeStandard> GetConnectedSystemSchemaStandardAsync(int connectedSystemId)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemSchemaStandardAsync(connectedSystemId);
    }

    /// <summary>
    /// Creates a Connector Definition, recording a Create Activity and version-1 configuration snapshot. Attributed via
    /// the initiator triad, so seeding and any future upload UI/API share one audited path. No principal-carrying caller
    /// exists yet (built-in definitions are seeded); the triad lets that caller arrive without a signature change.
    /// </summary>
    public async Task CreateConnectorDefinitionAsync(ConnectorDefinition connectorDefinition, ActivityInitiatorType initiatorType, Guid? initiatorId, string? initiatorName, string? changeReason = null, Guid? parentActivityId = null)
    {
        var activity = new Activity
        {
            TargetName = connectorDefinition.Name,
            TargetType = ActivityTargetType.ConnectorDefinition,
            TargetOperationType = ActivityTargetOperationType.Create,
            ParentActivityId = parentActivityId
        };
        await Application.Activities.CreateActivityWithTriadAsync(activity, initiatorType, initiatorId, initiatorName);
        await Application.Repository.ConnectedSystems.CreateConnectorDefinitionAsync(connectorDefinition);
        await CaptureConnectorDefinitionConfigurationChangeAsync(activity, connectorDefinition.Id, changeReason);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Updates a Connector Definition, recording an Update Activity and versioned configuration snapshot. Used today by
    /// the startup drift-sync (<see cref="SeedingServer"/>), which passes <see cref="ActivityInitiatorType.System"/> and
    /// the seeding parent so capability/setting changes shipped in new connector code are audited under System
    /// Initialisation; the semantic dedupe guard means a no-change sync records no new version.
    /// </summary>
    public async Task UpdateConnectorDefinitionAsync(ConnectorDefinition connectorDefinition, ActivityInitiatorType initiatorType, Guid? initiatorId, string? initiatorName, string? changeReason = null, Guid? parentActivityId = null)
    {
        var activity = new Activity
        {
            TargetName = connectorDefinition.Name,
            TargetType = ActivityTargetType.ConnectorDefinition,
            TargetOperationType = ActivityTargetOperationType.Update,
            ParentActivityId = parentActivityId
        };
        await Application.Activities.CreateActivityWithTriadAsync(activity, initiatorType, initiatorId, initiatorName);
        await Application.Repository.ConnectedSystems.UpdateConnectorDefinitionAsync(connectorDefinition);
        await CaptureConnectorDefinitionConfigurationChangeAsync(activity, connectorDefinition.Id, changeReason);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Deletes a Connector Definition, recording a Delete Activity and an unversioned tombstone snapshot before removal.
    /// </summary>
    public async Task DeleteConnectorDefinitionAsync(ConnectorDefinition connectorDefinition, ActivityInitiatorType initiatorType, Guid? initiatorId, string? initiatorName, string? changeReason = null)
    {
        var activity = new Activity
        {
            TargetName = connectorDefinition.Name,
            TargetType = ActivityTargetType.ConnectorDefinition,
            TargetOperationType = ActivityTargetOperationType.Delete
        };
        await Application.Activities.CreateActivityWithTriadAsync(activity, initiatorType, initiatorId, initiatorName);
        await CaptureConnectorDefinitionDeletionAsync(activity, connectorDefinition, changeReason);
        await Application.Repository.ConnectedSystems.DeleteConnectorDefinitionAsync(connectorDefinition);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Adds a file to a Connector Definition. The change rolls up into the owning definition's configuration history (an
    /// Update Activity targeting the definition), matching the granular sub-entity precedent; the owning definition must
    /// be populated on <see cref="ConnectorDefinitionFile.ConnectorDefinition"/> so the roll-up target can be resolved.
    /// </summary>
    public async Task CreateConnectorDefinitionFileAsync(ConnectorDefinitionFile connectorDefinitionFile, ActivityInitiatorType initiatorType, Guid? initiatorId, string? initiatorName, string? changeReason = null)
    {
        await PersistConnectorDefinitionFileChangeAsync(connectorDefinitionFile, initiatorType, initiatorId, initiatorName, changeReason,
            () => Application.Repository.ConnectedSystems.CreateConnectorDefinitionFileAsync(connectorDefinitionFile));
    }

    /// <summary>
    /// Removes a file from a Connector Definition. Rolls up into the owning definition's configuration history, as
    /// <see cref="CreateConnectorDefinitionFileAsync"/>.
    /// </summary>
    public async Task DeleteConnectorDefinitionFileAsync(ConnectorDefinitionFile connectorDefinitionFile, ActivityInitiatorType initiatorType, Guid? initiatorId, string? initiatorName, string? changeReason = null)
    {
        await PersistConnectorDefinitionFileChangeAsync(connectorDefinitionFile, initiatorType, initiatorId, initiatorName, changeReason,
            () => Application.Repository.ConnectedSystems.DeleteConnectorDefinitionFileAsync(connectorDefinitionFile));
    }

    // Shared core for the two file mutators: resolve the owning definition, record an Update Activity against it,
    // persist the file change, then capture the definition's post-change snapshot so the file change versions once.
    private async Task PersistConnectorDefinitionFileChangeAsync(ConnectorDefinitionFile connectorDefinitionFile, ActivityInitiatorType initiatorType, Guid? initiatorId, string? initiatorName, string? changeReason, Func<Task> persistAsync)
    {
        var owningDefinitionId = connectorDefinitionFile.ConnectorDefinition?.Id;
        var activity = new Activity
        {
            TargetName = connectorDefinitionFile.ConnectorDefinition?.Name ?? connectorDefinitionFile.Filename,
            TargetType = ActivityTargetType.ConnectorDefinition,
            TargetOperationType = ActivityTargetOperationType.Update
        };
        await Application.Activities.CreateActivityWithTriadAsync(activity, initiatorType, initiatorId, initiatorName);
        await persistAsync();
        if (owningDefinitionId is > 0)
            await CaptureConnectorDefinitionConfigurationChangeAsync(activity, owningDefinitionId.Value, changeReason);
        await Application.Activities.CompleteActivityAsync(activity);
    }
    #endregion

    #region Connected Systems
    public async Task<List<ConnectedSystem>> GetConnectedSystemsAsync()
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemsAsync();
    }

    /// <summary>
    /// Every Connected System as a header, with its object, joined-object and Pending Export counts. The counts read
    /// every Connected System Object, so a caller that only needs to name or pick a system should use
    /// <see cref="GetConnectedSystemNamesAsync"/> instead.
    /// </summary>
    public async Task<List<ConnectedSystemHeader>> GetConnectedSystemHeadersAsync()
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemHeadersAsync();
    }

    /// <summary>
    /// The name of every Connected System, keyed by id: the lookup for naming or picking a system without paying for
    /// the counts a header carries.
    /// </summary>
    public async Task<Dictionary<int, string>> GetConnectedSystemNamesAsync()
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemNamesAsync();
    }

    public async Task<ConnectedSystem?> GetConnectedSystemAsync(int id, bool withChangeTracking = false)
    {
        var connectedSystem = await Application.Repository.ConnectedSystems.GetConnectedSystemAsync(id, withChangeTracking);
        if (connectedSystem == null)
            return null;

        // Each Container's own object count is stored; its subtree total is derived, so it has to be rebuilt on
        // load (#1276). Doing it here rather than at each call site is what stops the portal, the REST API and
        // PowerShell disagreeing about what a Subtree Container holds; a surface that forgot would silently report
        // the Container's own count and understate its branch.
        foreach (var partition in connectedSystem.Partitions ?? [])
            ContainerObjectCounts.RecalculateSubtreeTotals(partition);

        return connectedSystem;
    }

    /// <summary>
    /// Loads a lightweight Connected System containing only <c>ConnectorDefinition</c>, <c>SettingValues</c>,
    /// and shallow <c>RunProfiles</c>. Use for API existence checks, write-path lookups, and any other caller
    /// that does not need the full schema, partition, or matching-rule graph.
    /// </summary>
    public async Task<ConnectedSystem?> GetConnectedSystemCoreAsync(int id, bool withChangeTracking = false)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(id, withChangeTracking);
    }

    public async Task<ConnectedSystemHeader?> GetConnectedSystemHeaderAsync(int id)
    {
        using var span = Diagnostics.Diagnostics.Database.StartSpan("Cso.GetConnectedSystemHeader")
            .SetTag("connectedSystemId", id);
        return await Application.Repository.ConnectedSystems.GetConnectedSystemHeaderAsync(id);
    }

    public int GetConnectedSystemCount()
    {
        return Application.Repository.ConnectedSystems.GetConnectedSystemCount();
    }
        
    public async Task CreateConnectedSystemAsync(ConnectedSystem connectedSystem, MetaverseObject? initiatedBy, string? changeReason = null)
    {
        await PrepareNewConnectedSystemAsync(connectedSystem);

        // every CRUD operation requires tracking with an activity...
        var activity = NewConnectedSystemCreateActivity(connectedSystem);
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);
        AuditHelper.SetCreated(connectedSystem, initiatedBy);
        await PersistNewConnectedSystemAsync(activity, connectedSystem, changeReason);
    }

    /// <summary>
    /// Creates a new Connected System (initiated by API key).
    /// </summary>
    public async Task CreateConnectedSystemAsync(ConnectedSystem connectedSystem, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        await PrepareNewConnectedSystemAsync(connectedSystem);

        // every CRUD operation requires tracking with an activity...
        var activity = NewConnectedSystemCreateActivity(connectedSystem);
        await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
        AuditHelper.SetCreated(connectedSystem, initiatedByApiKey);
        await PersistNewConnectedSystemAsync(activity, connectedSystem, changeReason);
    }

    /// <summary>
    /// Validates a new Connected System and gives it a setting value for each of its Connector's settings, before
    /// anything is written.
    /// </summary>
    private async Task PrepareNewConnectedSystemAsync(ConnectedSystem connectedSystem)
    {
        if (connectedSystem == null)
            throw new ArgumentNullException(nameof(connectedSystem));

        // Fetch the ConnectorDefinition with change tracking so that EF Core recognises
        // it and its Settings as existing entities. Without tracking, EF graph traversal
        // during Add() would treat them as new and attempt duplicate inserts.
        var connectorDefinition = connectedSystem.ConnectorDefinition
            ?? await Application.Repository.ConnectedSystems.GetConnectorDefinitionAsync(connectedSystem.ConnectorDefinitionId, withChangeTracking: true)
            ?? throw new ArgumentException($"ConnectorDefinition with ID {connectedSystem.ConnectorDefinitionId} not found.");

        connectedSystem.ConnectorDefinition = connectorDefinition;

        // A definition without settings is right only for a built-in Connector that declares none; for any other it
        // means the settings were never loaded, and the Connected System would be created with no setting values.
        if ((connectorDefinition.Settings == null || connectorDefinition.Settings.Count == 0) && !DeclaresNoSettings(connectorDefinition.Name))
            throw new ArgumentException("connectedSystem.ConnectorDefinition has no settings. Cannot construct a valid connectedSystem object!");

        if (!AreRunProfilesValid(connectedSystem))
            throw new ArgumentException("connectedSystem.RunProfiles has some of a run type that is not supported by the Connector.");

        // create the Connected System setting value objects from the Connected System definition settings
        foreach (var definitionSetting in connectorDefinition.Settings ?? [])
            connectedSystem.SettingValues.Add(NewSettingValue(definitionSetting));

        // A Connector with no settings has nothing for an administrator to fill in or validate, so the settings are
        // complete from the start; anything else becomes valid once its settings are saved.
        if (connectedSystem.SettingValues.Count == 0)
            connectedSystem.SettingValuesValid = true;

        SanitiseConnectedSystemUserInput(connectedSystem);
        await EnsureConnectedSystemNameIsUniqueAsync(connectedSystem, excludeConnectedSystemId: null);
    }

    /// <summary>
    /// Refuses a Connected System name another Connected System already has (#3271), compared ignoring case and leading
    /// or trailing spaces. Checked before the Activity is created, so a refusal leaves nothing behind; the database's
    /// unique index catches a clash saved after this check (see <see cref="RefuseRacedConnectedSystemNameAsync"/>).
    /// </summary>
    /// <param name="connectedSystem">The Connected System being created or renamed, its input already sanitised.</param>
    /// <param name="excludeConnectedSystemId">The Connected System being renamed, which never clashes with itself; null on
    /// create.</param>
    /// <exception cref="NameConflictException">The name is taken.</exception>
    private async Task EnsureConnectedSystemNameIsUniqueAsync(ConnectedSystem connectedSystem, int? excludeConnectedSystemId)
    {
        var clash = await FindConnectedSystemNameClashAsync(connectedSystem.Name, excludeConnectedSystemId);
        if (clash != null)
            throw NameConflictException.ConnectedSystem(connectedSystem.Name, clash);
    }

    /// <summary>
    /// The name of the Connected System that <paramref name="name"/> clashes with (#3271), as it is stored, or null when
    /// the name is free. The portal asks this as a name is typed; creating and renaming are refused on it.
    /// </summary>
    /// <param name="name">The name being given.</param>
    /// <param name="excludeConnectedSystemId">The Connected System being renamed, which never clashes with itself; null
    /// for a new one.</param>
    public async Task<string?> FindConnectedSystemNameClashAsync(string? name, int? excludeConnectedSystemId)
    {
        var existing = await GetConnectedSystemIdsAndNamesAsync();
        return UniqueNames.FindClash(existing, name?.Trim(), excludeConnectedSystemId);
    }

    /// <summary>
    /// The Id and name of every Connected System, for checking a name as it is typed (#3271).
    /// </summary>
    public async Task<IReadOnlyList<NamedItem<int>>> GetConnectedSystemIdsAndNamesAsync() =>
        (await Application.Repository.ConnectedSystems.GetConnectedSystemIdsAndNamesAsync() ?? []).ToList();

    /// <summary>
    /// Turns the database's refusal of a Connected System name saved by someone else since
    /// <see cref="EnsureConnectedSystemNameIsUniqueAsync"/> looked (#3271) into the same refusal that check gives,
    /// failing the Activity with it where the Activity was recorded.
    /// </summary>
    /// <param name="connectedSystem">The Connected System whose save was refused.</param>
    /// <param name="excludeConnectedSystemId">The Connected System being renamed; null on create.</param>
    /// <param name="recordedActivity">The save's Activity, if it was recorded before the refusal; null if the refusal came
    /// from the save that would have recorded it.</param>
    /// <param name="cause">The database's refusal.</param>
    private async Task<NameConflictException> RefuseRacedConnectedSystemNameAsync(ConnectedSystem connectedSystem,
        int? excludeConnectedSystemId, Activity? recordedActivity, NameNotUniqueException cause)
    {
        // Name the Connected System that won the race, as it is stored; fall back to the requested name should it have gone again.
        var clash = await FindConnectedSystemNameClashAsync(connectedSystem.Name, excludeConnectedSystemId) ?? connectedSystem.Name;
        var conflict = NameConflictException.ConnectedSystem(connectedSystem.Name, clash, cause);
        if (recordedActivity != null)
            await Application.Activities.FailActivityWithErrorAsync(recordedActivity, conflict.Detail);
        return conflict;
    }

    /// <summary>
    /// Records a Connected System update's Activity and writes the Connected System, refusing a name raced in since the
    /// check (#3271). A Connected System loaded with change tracking has its rename flushed by the save that records the
    /// Activity, so the refusal can come from either; only an Activity that was recorded is failed.
    /// </summary>
    private async Task PersistConnectedSystemUpdateOrRefuseNameClashAsync(ConnectedSystem connectedSystem, Activity activity,
        Func<Task> recordActivityAsync)
    {
        var activityRecorded = false;
        try
        {
            await recordActivityAsync();
            activityRecorded = true;
            await PersistConnectedSystemAsync(connectedSystem);
        }
        catch (NameNotUniqueException ex)
        {
            throw await RefuseRacedConnectedSystemNameAsync(connectedSystem, connectedSystem.Id, activityRecorded ? activity : null, ex);
        }
    }

    private static Activity NewConnectedSystemCreateActivity(ConnectedSystem connectedSystem) => new()
    {
        TargetName = connectedSystem.Name,
        TargetType = ActivityTargetType.ConnectedSystem,
        TargetOperationType = ActivityTargetOperationType.Create
    };

    /// <summary>
    /// Writes a new Connected System, and for the SCIM 2.0 Service Provider gives its store the core User and Group
    /// definitions, so a SCIM client can provision into it straight away.
    /// </summary>
    private async Task PersistNewConnectedSystemAsync(Activity activity, ConnectedSystem connectedSystem, string? changeReason)
    {
        try
        {
            await PersistConnectedSystemCreateAsync(connectedSystem);
        }
        catch (NameNotUniqueException ex)
        {
            throw await RefuseRacedConnectedSystemNameAsync(connectedSystem, excludeConnectedSystemId: null, activity, ex);
        }

        if (IsScimServiceProvider(connectedSystem.ConnectorDefinition))
            await Application.Scim.EnsureCoreDefinitionsAsync(connectedSystem.Id);

        await CaptureConfigurationChangeAsync(activity, connectedSystem, changeReason);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Whether an administrator can see and set this Connector setting now: every setting can, except one whose
    /// feature is behind a flag (<see cref="ConnectorSetting.FeatureFlagKey"/>) that is off.
    /// </summary>
    public async Task<bool> IsSettingAvailableAsync(ConnectorSetting setting)
    {
        ArgumentNullException.ThrowIfNull(setting);
        return setting.FeatureFlagKey is not { } key || await Application.FeatureFlags.IsEnabledAsync(key);
    }

    private static bool IsScimServiceProvider(ConnectorDefinition connectorDefinition) =>
        connectorDefinition.Name == ConnectorConstants.ScimServiceProviderConnectorName;

    private static bool DeclaresNoSettings(string connectorName) =>
        SeedingServer.BuiltInConnectors().Any(c => c.Name == connectorName && c is IConnectorSettings settings && settings.GetSettings().Count == 0);

    /// <summary>
    /// Warns when this enabled, projecting import rule shares its Connected System and Object Type with another enabled
    /// projecting import rule that projects into a different Metaverse Object Type (#2823). A synchronisation projects
    /// nothing for an object both rules have in scope, and reports it as a Projection Type Conflict, so the
    /// administrator hears about it on saving rather than from the next run. Rules whose scopes never overlap are a
    /// valid configuration, so this warns and never refuses.
    /// </summary>
    private async Task StampConflictingProjectionWarningsAsync(SyncRule syncRule)
    {
        if (!syncRule.Enabled || syncRule.ProjectToMetaverse != true)
            return;

        var importRules = await Application.Repository.ConnectedSystems.GetSyncRuleHeadersAsync(null, SyncRuleDirection.Import);
        var objectTypeId = syncRule.ConnectedSystemObjectType?.Id ?? syncRule.ConnectedSystemObjectTypeId;
        var metaverseObjectTypeId = syncRule.ResolveMetaverseObjectTypeId();
        foreach (var other in importRules
            .Where(other => other.Enabled && other.ProjectToMetaverse == true && other.Id != syncRule.Id &&
                            other.ConnectedSystemId == syncRule.ConnectedSystemId &&
                            other.ConnectedSystemObjectTypeId == objectTypeId &&
                            other.MetaverseObjectTypeId != metaverseObjectTypeId)
            .OrderBy(other => other.Name, StringComparer.Ordinal))
        {
            syncRule.AddRuleSaveWarning(Msg.Create(nameof(CsText.SaveWarningProjectionConflict),
                other.Name, other.ConnectedSystemObjectTypeName, other.ConnectedSystemName, other.MetaverseObjectTypeName));
        }
    }

    /// <param name="previewActivityId">
    /// The Configuration Change Preview this change was made after reading, where one was run. Recorded on the
    /// Activity so "previewed, then applied" is auditable rather than a claim (#827).
    /// </param>
    public async Task UpdateConnectedSystemAsync(ConnectedSystem connectedSystem, MetaverseObject? initiatedBy,
        string? changeReason = null, Guid? previewActivityId = null)
    {
        if (connectedSystem == null)
            throw new ArgumentNullException(nameof(connectedSystem));

        if (!AreRunProfilesValid(connectedSystem))
            throw new ArgumentException("connectedSystem.RunProfiles has some of a run type that is not supported by the Connector.");

        Log.Verbose($"UpdateConnectedSystemAsync() called for {connectedSystem}");

        // Read before the write, so what parked password work is compared against is what was stored rather than
        // what is about to replace it.
        var passwordSynchronisationAsStored = await Application.Repository.ConnectedSystems.GetPasswordSynchronisationAsync(connectedSystem.Id);

        connectedSystem.SettingValuesValid = AreSettingValuesComplete(connectedSystem);

        // Sanitised before the name check, so the name it judges is the name that will be stored. #3271: a Connected
        // System never clashes with itself, so keeping its name or changing only its case is allowed.
        SanitiseConnectedSystemUserInput(connectedSystem);
        await EnsureConnectedSystemNameIsUniqueAsync(connectedSystem, excludeConnectedSystemId: connectedSystem.Id);

        AuditHelper.SetUpdated(connectedSystem, initiatedBy);

        // every CRUD operation requires tracking with an activity...
        var activity = new Activity
        {
            TargetName = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConnectedSystemId = connectedSystem.Id,
            PreviewActivityId = previewActivityId
        };
        await PersistConnectedSystemUpdateOrRefuseNameClashAsync(connectedSystem, activity,
            () => Application.Activities.CreateActivityAsync(activity, initiatedBy));

        await CaptureConfigurationChangeAsync(activity, connectedSystem, changeReason);
        await ReleaseParkedPasswordChangesIfDeliveryChangedAsync(connectedSystem, passwordSynchronisationAsStored);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Sets a Connected System's parked password changes retrying, when the save changed what would be delivered
    /// to it (#1119, requirement 3).
    /// <para>
    /// A change parks because the target refused it and the same configuration would produce the same refusal, so
    /// the administrator correcting that configuration is the only event that makes another attempt worth making.
    /// Without this, parking is a one-way door and a queued password never reaches the account it belongs to.
    /// </para>
    /// <para>
    /// Gated on delivery actually changing rather than firing on every save, matching the Synchronisation Rule
    /// precedent: an unrelated edit would otherwise retry against settings the target has already answered on,
    /// failing identically and inflating an attempt count that is supposed to count distinct configurations tried.
    /// </para>
    /// </summary>
    private async Task ReleaseParkedPasswordChangesIfDeliveryChangedAsync(
        ConnectedSystem connectedSystem,
        ConnectedSystemPasswordSynchronisation? asStored)
    {
        // A system that is not taking passwords has nothing to drain onto: requirement 2 has it accumulate while
        // it is off, and releasing work a disabled system will not deliver would only churn the queue.
        if (connectedSystem.PasswordSynchronisation is not { Enabled: true })
            return;

        if (ConnectedSystemPasswordSynchronisation.WouldDeliverTheSameAs(asStored, connectedSystem.PasswordSynchronisation))
            return;

        await Application.PasswordSynchronisation.ReleaseForDeliveryAsync(connectedSystem.Id);
    }

    /// <summary>
    /// Updates an existing Connected System (initiated by API key).
    /// </summary>
    public async Task UpdateConnectedSystemAsync(ConnectedSystem connectedSystem, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        if (connectedSystem == null)
            throw new ArgumentNullException(nameof(connectedSystem));

        if (!AreRunProfilesValid(connectedSystem))
            throw new ArgumentException("connectedSystem.RunProfiles has some of a run type that is not supported by the Connector.");

        Log.Verbose($"UpdateConnectedSystemAsync() called for {connectedSystem} (API key initiated)");

        // Read before the write, for the same reason as the user-initiated overload above.
        var passwordSynchronisationAsStored = await Application.Repository.ConnectedSystems.GetPasswordSynchronisationAsync(connectedSystem.Id);

        connectedSystem.SettingValuesValid = AreSettingValuesComplete(connectedSystem);

        // Sanitised before the name check, as in the user-initiated overload above (#3271).
        SanitiseConnectedSystemUserInput(connectedSystem);
        await EnsureConnectedSystemNameIsUniqueAsync(connectedSystem, excludeConnectedSystemId: connectedSystem.Id);

        AuditHelper.SetUpdated(connectedSystem, initiatedByApiKey);

        // every CRUD operation requires tracking with an activity...
        var activity = new Activity
        {
            TargetName = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConnectedSystemId = connectedSystem.Id
        };
        await PersistConnectedSystemUpdateOrRefuseNameClashAsync(connectedSystem, activity,
            () => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));

        await CaptureConfigurationChangeAsync(activity, connectedSystem, changeReason);
        await ReleaseParkedPasswordChangesIfDeliveryChangedAsync(connectedSystem, passwordSynchronisationAsStored);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Updates an existing Connected System including reconciliation of its schema (object types and attributes).
    /// Use this from the schema configuration UI, where the object type/attribute collection is the authoritative
    /// payload; <see cref="UpdateConnectedSystemAsync(ConnectedSystem, MetaverseObject?)"/> does not persist
    /// object type/attribute changes. See issue #782.
    /// </summary>
    /// <returns>Expressions that read an attribute this save deselected (#2265), also recorded as the Activity's
    /// warning; empty when there are none.</returns>
    public async Task<IReadOnlyList<AttributeReader>> UpdateConnectedSystemSchemaAsync(ConnectedSystem connectedSystem, MetaverseObject? initiatedBy)
    {
        if (connectedSystem == null)
            throw new ArgumentNullException(nameof(connectedSystem));

        if (!AreRunProfilesValid(connectedSystem))
            throw new ArgumentException("connectedSystem.RunProfiles has some of a run type that is not supported by the Connector.");

        Log.Verbose($"UpdateConnectedSystemSchemaAsync() called for {connectedSystem}");

        // Whole-graph save: the caller supplies the object types and attributes wholesale, so this is the last gate
        // before persistence. Credential attributes are forced back into a safe state here regardless of what the
        // caller sent, which closes any route that sets Selected outside the validated per-attribute endpoints.
        QuarantineCredentialAttributes(connectedSystem);

        // the selection is what this save changes, and some Connectors can only serve their settings for some
        // selections (#1424); refused here, before an Activity is opened for a save that will not happen.
        ThrowIfObjectTypeSelectionInvalid(connectedSystem, connectedSystem.ObjectTypes ?? []);
        await ThrowIfDeselectedObjectTypesStillManagedAsync(connectedSystem.Id, connectedSystem.ObjectTypes ?? []);
        var deselectionWarnings = await GuardAttributeDeselectionAsync(connectedSystem.Id,
            (connectedSystem.ObjectTypes ?? []).SelectMany(objectType => (objectType.Attributes ?? []).Select(attribute => (attribute, objectType.Id))));

        connectedSystem.SettingValuesValid = AreSettingValuesComplete(connectedSystem);

        AuditHelper.SetUpdated(connectedSystem, initiatedBy);

        // every CRUD operation requires tracking with an activity...
        var activity = new Activity
        {
            TargetName = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConnectedSystemId = connectedSystem.Id
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);

        SanitiseConnectedSystemUserInput(connectedSystem);
        await PersistConnectedSystemSchemaAsync(connectedSystem);

        // Reload for the snapshot: schema reconciliation assigns ids server-side, so the caller's graph is stale.
        await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystem.Id);
        await CompleteWithDeselectionWarningsAsync(activity, deselectionWarnings);
        return deselectionWarnings;
    }

    /// <summary>
    /// Validates, sanitises, and persists a Connected System update without creating an Activity record.
    /// Used internally by operations that already have their own parent activity (ImportSchema, ImportHierarchy,
    /// RefreshAndAutoSelectContainers), where creating a child Update activity would be noise.
    /// </summary>
    private async Task PersistConnectedSystemUpdateAsync(ConnectedSystem connectedSystem, MetaverseObject? initiatedBy)
    {
        connectedSystem.SettingValuesValid = AreSettingValuesComplete(connectedSystem);
        AuditHelper.SetUpdated(connectedSystem, initiatedBy);
        SanitiseConnectedSystemUserInput(connectedSystem);
        await PersistConnectedSystemAsync(connectedSystem);
    }

    /// <summary>
    /// Validates, sanitises, and persists a Connected System update without creating an Activity record.
    /// Used internally by operations that already have their own parent activity (ImportSchema, ImportHierarchy,
    /// RefreshAndAutoSelectContainers), where creating a child Update activity would be noise.
    /// </summary>
    private async Task PersistConnectedSystemUpdateAsync(ConnectedSystem connectedSystem, ApiKey initiatedByApiKey)
    {
        connectedSystem.SettingValuesValid = AreSettingValuesComplete(connectedSystem);
        AuditHelper.SetUpdated(connectedSystem, initiatedByApiKey);
        SanitiseConnectedSystemUserInput(connectedSystem);
        await PersistConnectedSystemAsync(connectedSystem);
    }

    /// <summary>
    /// Validates, sanitises, and persists a Connected System update without creating an Activity record.
    /// Used internally by operations that already have their own parent activity (ImportSchema, ImportHierarchy,
    /// RefreshAndAutoSelectContainers), where creating a child Update activity would be noise.
    /// </summary>
    private async Task PersistConnectedSystemUpdateAsync(ConnectedSystem connectedSystem, ActivityInitiatorType initiatorType, Guid? initiatorId, string? initiatorName)
    {
        connectedSystem.SettingValuesValid = AreSettingValuesComplete(connectedSystem);
        AuditHelper.SetUpdated(connectedSystem, initiatorType, initiatorId, initiatorName);
        SanitiseConnectedSystemUserInput(connectedSystem);
        await PersistConnectedSystemAsync(connectedSystem);
    }

    /// <summary>
    /// As <see cref="PersistConnectedSystemUpdateAsync(ConnectedSystem, MetaverseObject?)"/>, but also reconciles
    /// the object types and attributes. Used by schema import, where the object type collection is the payload.
    /// </summary>
    private async Task PersistConnectedSystemSchemaUpdateAsync(ConnectedSystem connectedSystem, MetaverseObject? initiatedBy)
    {
        connectedSystem.SettingValuesValid = AreSettingValuesComplete(connectedSystem);
        AuditHelper.SetUpdated(connectedSystem, initiatedBy);
        SanitiseConnectedSystemUserInput(connectedSystem);
        await PersistConnectedSystemSchemaAsync(connectedSystem);
    }

    /// <summary>
    /// As <see cref="PersistConnectedSystemUpdateAsync(ConnectedSystem, ApiKey)"/>, but also reconciles the
    /// object types and attributes. Used by schema import (API key initiated).
    /// </summary>
    private async Task PersistConnectedSystemSchemaUpdateAsync(ConnectedSystem connectedSystem, ApiKey initiatedByApiKey)
    {
        connectedSystem.SettingValuesValid = AreSettingValuesComplete(connectedSystem);
        AuditHelper.SetUpdated(connectedSystem, initiatedByApiKey);
        SanitiseConnectedSystemUserInput(connectedSystem);
        await PersistConnectedSystemSchemaAsync(connectedSystem);
    }

    /// <summary>
    /// Persists the connector's watermark (<see cref="ConnectedSystem.PersistedConnectorData"/>, e.g. an LDAP sync
    /// cookie or USN) after an import, without creating an Activity or capturing a configuration snapshot. The
    /// watermark is machine-generated runtime state that changes on virtually every import; it is not a decision a
    /// security principal made, and the import itself is already audited by its Run Profile Execution Activity.
    /// Routing it through an Activity-creating update path would record a spurious Connected System Update on every
    /// import cycle.
    /// </summary>
    public async Task UpdateConnectedSystemPersistedConnectorDataAsync(ConnectedSystem connectedSystem, string? persistedConnectorData)
    {
        if (connectedSystem == null)
            throw new ArgumentNullException(nameof(connectedSystem));

        // Keep the caller's instance in step with the database, then write ONLY the one column. This
        // deliberately does not go through UpdateConnectedSystemAsync: that path marks the entire graph
        // Modified, and the in-memory system handed in here can legitimately carry runtime-only
        // setting-value instances (a Setting navigation with no FK scalar) that must never be written
        // back; doing so failed export runs with a SettingId 0 foreign key violation the first time a
        // connector returned close-time state (the #230 pin establishment path).
        connectedSystem.PersistedConnectorData = persistedConnectorData;
        await Application.Repository.ConnectedSystems.UpdateConnectedSystemPersistedConnectorDataAsync(connectedSystem.Id, persistedConnectorData);
    }

    /// <summary>
    /// Gets the Delta Import watermark JIM holds for each Partition of a Connected System that has one (#2715). A
    /// Partition missing from the result has no watermark, so its next Delta Import reads every object in it.
    /// </summary>
    public async Task<List<ConnectedSystemPartitionWatermark>> GetConnectedSystemPartitionWatermarksAsync(int connectedSystemId)
    {
        return await Application.Repository.ConnectedSystems.GetPartitionWatermarksAsync(connectedSystemId);
    }

    /// <summary>
    /// Records what a completed import reached (#2715), as runtime state for the same reasons as
    /// <see cref="UpdateConnectedSystemPersistedConnectorDataAsync"/>: no Activity, no configuration snapshot. In one
    /// transaction, it writes the persisted connector data unless <paramref name="persistedConnectorData"/> is null,
    /// records each Partition's watermark (a null value clears the Partition's, so its next Delta Import reads every
    /// object in it), and removes the watermarks of Partitions no longer selected.
    /// </summary>
    /// <param name="connectedSystem">The Connected System the import read; its persisted connector data is kept in step.</param>
    /// <param name="persistedConnectorData">The new persisted connector data, or null to leave it as it is.</param>
    /// <param name="partitionWatermarks">What the import reached for each Partition, by Partition id.</param>
    public async Task<ImportWatermarkRecordingResult> RecordImportWatermarksAsync(ConnectedSystem connectedSystem, string? persistedConnectorData,
        IReadOnlyDictionary<int, string?> partitionWatermarks)
    {
        ArgumentNullException.ThrowIfNull(connectedSystem);
        ArgumentNullException.ThrowIfNull(partitionWatermarks);

        var toRecord = partitionWatermarks
            .Where(watermark => watermark.Value != null)
            .ToDictionary(watermark => watermark.Key, watermark => watermark.Value!);
        var toClear = partitionWatermarks
            .Where(watermark => watermark.Value == null)
            .Select(watermark => watermark.Key)
            .ToList();

        var result = await Application.Repository.ConnectedSystems.RecordImportWatermarksAsync(
            connectedSystem.Id, persistedConnectorData, toRecord, toClear, DateTime.UtcNow);

        if (persistedConnectorData != null)
            connectedSystem.PersistedConnectorData = persistedConnectorData;

        return result;
    }

    /// <summary>
    /// Persists a runtime status change (e.g. resetting <see cref="ConnectedSystemStatus.Deleting"/> back to
    /// <see cref="ConnectedSystemStatus.Active"/> after a failed deletion) without creating an Activity or capturing a
    /// configuration snapshot. Status is runtime state, not configuration; routing it through the full
    /// <see cref="UpdateConnectedSystemAsync(ConnectedSystem, MetaverseObject?, string?)"/> would record a spurious
    /// configuration-change version.
    /// </summary>
    public async Task UpdateConnectedSystemStatusAsync(ConnectedSystem connectedSystem, ConnectedSystemStatus status)
    {
        if (connectedSystem == null)
            throw new ArgumentNullException(nameof(connectedSystem));

        connectedSystem.Status = status;
        await PersistConnectedSystemAsync(connectedSystem);
    }

    /// <summary>
    /// Try and prevent the user from supplying unusable input.
    /// </summary>
    private static void SanitiseConnectedSystemUserInput(ConnectedSystem connectedSystem)
    {
        connectedSystem.Name = connectedSystem.Name.Trim();
        if (!string.IsNullOrEmpty(connectedSystem.Description))
            connectedSystem.Description = connectedSystem.Description.Trim();

        foreach (var settingValue in connectedSystem.SettingValues)
            if (!string.IsNullOrEmpty(settingValue.StringValue))
                settingValue.StringValue = settingValue.StringValue.Trim();
    }

    /// <summary>
    /// Switches the Object Matching Rule mode for a Connected System.
    /// When switching to Advanced Mode (SyncRule), copies matching rules from
    /// Connected System Object Types to all import Synchronisation Rules.
    /// When switching to Simple Mode (ConnectedSystem), analyses Synchronisation Rule matching rules,
    /// selects the most common configuration per object type, and clears Synchronisation Rule rules.
    /// </summary>
    /// <param name="connectedSystem">The Connected System to update</param>
    /// <param name="newMode">The new Object Matching Rule mode</param>
    /// <param name="initiatedBy">The user initiating the change</param>
    /// <returns>Result containing details about the switch operation</returns>
    public Task<ObjectMatchingModeSwitchResult> SwitchObjectMatchingModeAsync(
        ConnectedSystem connectedSystem,
        ObjectMatchingRuleMode newMode,
        MetaverseObject? initiatedBy)
    {
        return SwitchObjectMatchingModeInternalAsync(connectedSystem, newMode, initiatedBy, initiatedByApiKey: null);
    }

    /// <summary>
    /// Switches the Object Matching Rule mode for a Connected System (initiated by API key).
    /// Every Activity must be attributed to a security principal, so the API key initiator has to reach the
    /// Activities this switch creates; without this overload the switch could not be performed by automation at all.
    /// </summary>
    /// <param name="connectedSystem">The Connected System to update</param>
    /// <param name="newMode">The new Object Matching Rule mode</param>
    /// <param name="initiatedByApiKey">The API key initiating the change</param>
    /// <returns>Result containing details about the switch operation</returns>
    public Task<ObjectMatchingModeSwitchResult> SwitchObjectMatchingModeAsync(
        ConnectedSystem connectedSystem,
        ObjectMatchingRuleMode newMode,
        ApiKey initiatedByApiKey)
    {
        ArgumentNullException.ThrowIfNull(initiatedByApiKey);
        return SwitchObjectMatchingModeInternalAsync(connectedSystem, newMode, initiatedBy: null, initiatedByApiKey);
    }

    private async Task<ObjectMatchingModeSwitchResult> SwitchObjectMatchingModeInternalAsync(
        ConnectedSystem connectedSystem,
        ObjectMatchingRuleMode newMode,
        MetaverseObject? initiatedBy,
        ApiKey? initiatedByApiKey)
    {
        if (connectedSystem == null)
            throw new ArgumentNullException(nameof(connectedSystem));

        if (connectedSystem.ObjectMatchingRuleMode == newMode)
        {
            Log.Debug("SwitchObjectMatchingModeAsync: Connected System {Id} is already in {Mode} mode",
                connectedSystem.Id, newMode);
            return ObjectMatchingModeSwitchResult.NoChange(newMode);
        }

        Log.Information("SwitchObjectMatchingModeAsync: Switching Connected System {Id} from {OldMode} to {NewMode}",
            connectedSystem.Id, connectedSystem.ObjectMatchingRuleMode, newMode);

        ObjectMatchingModeSwitchResult result;

        if (newMode == ObjectMatchingRuleMode.SyncRule)
        {
            // Switching to Advanced Mode - copy matching rules to import Synchronisation Rules
            result = await SwitchToAdvancedModeAsync(connectedSystem);
        }
        else
        {
            // Switching to Simple Mode - migrate rules from Synchronisation Rules to object types
            result = await SwitchToSimpleModeAsync(connectedSystem);
        }

        if (!result.Success)
            return result;

        // Update the Connected System mode
        connectedSystem.ObjectMatchingRuleMode = newMode;
        if (initiatedByApiKey != null)
            AuditHelper.SetUpdated(connectedSystem, initiatedByApiKey);
        else
            AuditHelper.SetUpdated(connectedSystem, initiatedBy);

        // Create activity for tracking
        var activity = new Activity
        {
            TargetName = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConnectedSystemId = connectedSystem.Id
        };
        if (initiatedByApiKey != null)
            await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
        else
            await Application.Activities.CreateActivityAsync(activity, initiatedBy);

        await PersistConnectedSystemAsync(connectedSystem);

        var captureOutcome = await CaptureConfigurationChangeAsync(activity, connectedSystem, changeReason: null);
        await RecordMatchingModeSwitchAwaitingSynchronisationAsync(activity, connectedSystem, newMode, captureOutcome);
        await Application.Activities.CompleteActivityAsync(activity);

        return result;
    }

    private async Task<ObjectMatchingModeSwitchResult> SwitchToAdvancedModeAsync(ConnectedSystem connectedSystem)
    {
        var syncRulesUpdated = 0;
        // Change-tracked because the copies below are persisted through UpdateSyncRuleAsync, which refuses a
        // detached rule (nothing would save).
        var syncRules = await GetSyncRulesAsync(connectedSystem.Id, includeDisabledSyncRules: true, withChangeTracking: true);
        var importSyncRules = syncRules.Where(sr => sr.Direction == SyncRuleDirection.Import).ToList();

        foreach (var syncRule in importSyncRules)
        {
            // Find matching rules for the Synchronisation Rule's object type
            var objectType = connectedSystem.ObjectTypes?.FirstOrDefault(ot => ot.Id == syncRule.ConnectedSystemObjectTypeId);
            if (objectType == null || objectType.ObjectMatchingRules.Count == 0)
                continue;

            // Only copy if Synchronisation Rule doesn't already have matching rules
            if (syncRule.ObjectMatchingRules.Count > 0)
                continue;

            foreach (var sourceRule in objectType.ObjectMatchingRules)
            {
                var newRule = new ObjectMatchingRule
                {
                    Order = sourceRule.Order,
                    TargetMetaverseAttributeId = sourceRule.TargetMetaverseAttributeId,
                    CaseSensitive = sourceRule.CaseSensitive,
                    Sources = sourceRule.Sources.Select(s => new ObjectMatchingRuleSource
                    {
                        Order = s.Order,
                        ConnectedSystemAttributeId = s.ConnectedSystemAttributeId,
                        Expression = s.Expression
                    }).ToList()
                };
                syncRule.ObjectMatchingRules.Add(newRule);
            }

            // Saved through the repository directly, not CreateOrUpdateSyncRuleAsync: the full save path's
            // simple-mode validation clears a Synchronisation Rule's own matching rules, and the system's mode
            // only flips to Advanced after this migration, so it would clear the very rules just copied. The
            // switch's own Activity and configuration change capture record the operation.
            await Application.Repository.ConnectedSystems.UpdateSyncRuleAsync(syncRule);
            syncRulesUpdated++;
        }

        // The switch strands two things silently without these warnings (#1569): the type-scoped rules it
        // deliberately retains (so a later switch back restores them), and export Synchronisation Rules, which it
        // never copies onto even though advanced-mode export matching reads only the export rule's own rules.
        var warnings = new List<string>();

        var objectTypesWithRetainedRules = connectedSystem.ObjectTypes?
            .Where(ot => ot.ObjectMatchingRules.Count > 0)
            .OrderBy(ot => ot.Name)
            .Select(ot => $"'{ot.Name}'")
            .ToList() ?? [];
        if (objectTypesWithRetainedRules.Count > 0)
            warnings.Add($"The Object Matching Rules on Connected System Object Type(s) {string.Join(", ", objectTypesWithRetainedRules)} " +
                "are no longer consulted in advanced matching mode. They are retained, and resume effect if the system returns to simple matching mode.");

        foreach (var exportSyncRule in syncRules.Where(sr => sr.Direction == SyncRuleDirection.Export && sr.ObjectMatchingRules.Count == 0).OrderBy(sr => sr.Name))
        {
            var exportObjectType = connectedSystem.ObjectTypes?.FirstOrDefault(ot => ot.Id == exportSyncRule.ConnectedSystemObjectTypeId);
            if (exportObjectType == null || exportObjectType.ObjectMatchingRules.Count == 0)
                continue;

            warnings.Add($"Export Synchronisation Rule '{exportSyncRule.Name}' has no Object Matching Rules of its own, so export matching " +
                "will not be attempted for it in advanced matching mode and provisioning will proceed as though no match existed. " +
                "Add Object Matching Rules to it if exported objects should join existing Connected System Objects.");
        }

        Log.Information("SwitchToAdvancedModeAsync: Copied matching rules to {Count} Synchronisation Rule(s), with {WarningCount} warning(s)",
            syncRulesUpdated, warnings.Count);
        return ObjectMatchingModeSwitchResult.ToAdvancedMode(syncRulesUpdated, warnings);
    }

    private async Task<ObjectMatchingModeSwitchResult> SwitchToSimpleModeAsync(ConnectedSystem connectedSystem)
    {
        var migrations = new List<ObjectTypeMatchingRuleMigration>();
        var objectTypesUpdated = 0;

        // Change-tracked because the clears below are persisted through UpdateSyncRuleAsync, which refuses a
        // detached rule; tracked removal also cascade-deletes the cleared rules rather than orphaning them.
        var syncRules = await GetSyncRulesAsync(connectedSystem.Id, includeDisabledSyncRules: true, withChangeTracking: true);
        var importSyncRules = syncRules.Where(sr => sr.Direction == SyncRuleDirection.Import).ToList();

        // Group Synchronisation Rules by object type
        var syncRulesByObjectType = importSyncRules
            .GroupBy(sr => sr.ConnectedSystemObjectTypeId)
            .ToList();

        foreach (var objectTypeGroup in syncRulesByObjectType)
        {
            var objectTypeId = objectTypeGroup.Key;
            var objectType = connectedSystem.ObjectTypes?.FirstOrDefault(ot => ot.Id == objectTypeId);

            if (objectType == null)
                continue;

            var migration = new ObjectTypeMatchingRuleMigration
            {
                ObjectTypeId = objectTypeId,
                ObjectTypeName = objectType.Name,
                SyncRuleCount = objectTypeGroup.Count(),
                SyncRulesWithMatchingRules = objectTypeGroup.Count(sr => sr.ObjectMatchingRules.Count > 0)
            };

            // Get Synchronisation Rules that have matching rules defined
            var syncRulesWithRules = objectTypeGroup
                .Where(sr => sr.ObjectMatchingRules.Count > 0)
                .ToList();

            if (syncRulesWithRules.Count > 0)
            {
                // Create a signature for each Synchronisation Rule's matching rules configuration
                var ruleConfigurations = syncRulesWithRules
                    .Select(sr => GetMatchingRulesSignature(sr.ObjectMatchingRules))
                    .ToList();

                migration.UniqueSyncRuleConfigurations = ruleConfigurations.Distinct().Count();

                // Find the most common configuration
                var mostCommonSignature = ruleConfigurations
                    .GroupBy(sig => sig)
                    .OrderByDescending(g => g.Count())
                    .First()
                    .Key;

                // Get the Synchronisation Rule with the most common configuration
                var sourceSyncRule = syncRulesWithRules
                    .First(sr => GetMatchingRulesSignature(sr.ObjectMatchingRules) == mostCommonSignature);

                // Copy matching rules to the object type (if it doesn't already have rules)
                if (objectType.ObjectMatchingRules.Count == 0)
                {
                    foreach (var sourceRule in sourceSyncRule.ObjectMatchingRules)
                    {
                        var newRule = new ObjectMatchingRule
                        {
                            Order = sourceRule.Order,
                            ConnectedSystemObjectTypeId = objectTypeId,
                            MetaverseObjectTypeId = sourceSyncRule.MetaverseObjectTypeId,
                            TargetMetaverseAttributeId = sourceRule.TargetMetaverseAttributeId,
                            CaseSensitive = sourceRule.CaseSensitive,
                            Sources = sourceRule.Sources.Select(s => new ObjectMatchingRuleSource
                            {
                                Order = s.Order,
                                ConnectedSystemAttributeId = s.ConnectedSystemAttributeId,
                                Expression = s.Expression
                            }).ToList()
                        };
                        objectType.ObjectMatchingRules.Add(newRule);
                    }

                    migration.MatchingRulesSet = sourceSyncRule.ObjectMatchingRules.Count;
                    objectTypesUpdated++;

                    Log.Information("SwitchToSimpleModeAsync: Set {Count} matching rule(s) on object type {ObjectType} " +
                        "(selected from {SyncRuleCount} Synchronisation Rules with {UniqueConfigs} unique configuration(s))",
                        migration.MatchingRulesSet, objectType.Name, migration.SyncRulesWithMatchingRules,
                        migration.UniqueSyncRuleConfigurations);
                }
                else
                {
                    // The object type's existing rules take precedence, so the Synchronisation Rules' own rules
                    // are about to be cleared below without being migrated; that loss must be warned about (#1569).
                    migration.ObjectTypeRulesTookPrecedence = true;

                    Log.Warning("SwitchToSimpleModeAsync: Object type {ObjectType} already had matching rules; the rules on " +
                        "{SyncRuleCount} Synchronisation Rule(s) were discarded rather than migrated",
                        objectType.Name, migration.SyncRulesWithMatchingRules);
                }
            }

            // Clear matching rules from all Synchronisation Rules for this object type, deleting the rows
            // outright; a plain collection Clear() would orphan them (see RemoveSyncRuleObjectMatchingRulesAsync).
            foreach (var syncRule in objectTypeGroup.Where(sr => sr.ObjectMatchingRules.Count > 0))
            {
                await RemoveSyncRuleObjectMatchingRulesAsync(syncRule);
                await Application.Repository.ConnectedSystems.UpdateSyncRuleAsync(syncRule);
                migration.SyncRulesCleared++;
            }

            migrations.Add(migration);
        }

        Log.Information("SwitchToSimpleModeAsync: Updated {Count} object type(s) with matching rules", objectTypesUpdated);
        return ObjectMatchingModeSwitchResult.ToSimpleMode(objectTypesUpdated, migrations);
    }

    /// <summary>
    /// Creates a signature string representing a set of matching rules for comparison.
    /// </summary>
    private static string GetMatchingRulesSignature(ICollection<ObjectMatchingRule> rules)
    {
        if (rules.Count == 0)
            return string.Empty;

        var ruleSignatures = rules
            .OrderBy(r => r.Order)
            .Select(r =>
            {
                var sourceSignatures = r.Sources
                    .OrderBy(s => s.Order)
                    .Select(s => $"{s.ConnectedSystemAttributeId}:{s.Expression}")
                    .ToList();

                return $"{r.TargetMetaverseAttributeId}|{r.CaseSensitive}|{string.Join(",", sourceSignatures)}";
            })
            .ToList();

        return string.Join(";", ruleSignatures);
    }
    #endregion

    #region Connected System Deletion
    /// <summary>
    /// Threshold for CSO count above which deletion runs as a background job.
    /// </summary>
    private const int BackgroundDeletionThreshold = 1000;

    /// <summary>
    /// Generates a preview of the impact of deleting a Connected System.
    /// This allows administrators to understand what will be affected before confirming deletion.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    /// <returns>A preview showing counts of affected objects and any warnings.</returns>
    public async Task<ConnectedSystemDeletionPreview?> GetDeletionPreviewAsync(int connectedSystemId)
    {
        // Core: only Name and Status are read below; the rest of the preview comes from dedicated count queries.
        var connectedSystem = await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return null;

        var preview = new ConnectedSystemDeletionPreview
        {
            ConnectedSystemId = connectedSystemId,
            ConnectedSystemName = connectedSystem.Name
        };

        // Get counts of related objects
        preview.ConnectedSystemObjectCount = await Application.Repository.ConnectedSystems.GetConnectedSystemObjectCountAsync(connectedSystemId);
        preview.SyncRuleCount = await Application.Repository.ConnectedSystems.GetSyncRuleCountAsync(connectedSystemId);
        preview.RunProfileCount = await Application.Repository.ConnectedSystems.GetRunProfileCountAsync(connectedSystemId);
        preview.PartitionCount = await Application.Repository.ConnectedSystems.GetPartitionCountAsync(connectedSystemId);
        preview.ContainerCount = await Application.Repository.ConnectedSystems.GetContainerCountAsync(connectedSystemId);
        preview.PendingExportCount = await Application.Repository.ConnectedSystems.GetPendingExportsCountAsync(connectedSystemId);
        preview.ActivityCount = await Application.Repository.ConnectedSystems.GetActivityCountAsync(connectedSystemId);

        // Get MVO impact counts
        preview.JoinedMvoCount = await Application.Repository.ConnectedSystems.GetJoinedMvoCountAsync(connectedSystemId);

        // Count the MVOs deletion rule evaluation will mark for deletion, via the same mode-aware
        // predicate ExecuteDeletionAsync's marking uses, so the preview always agrees with what
        // execution does (#119).
        preview.MvosWithDeletionRuleCount = await Application.Metaverse.GetMvosOrphanedByConnectedSystemDeletionCountAsync(connectedSystemId);
        preview.MvosWithGracePeriodCount = await Application.Metaverse.GetMvosOrphanedByConnectedSystemDeletionWithGracePeriodCountAsync(connectedSystemId);
        preview.MvosWithOtherConnectorsCount = await Application.Metaverse.GetMvosJoinedToOtherConnectedSystemsCountAsync(connectedSystemId);

        // Deprovisioning impact (#809): the attribute values this system's Synchronisation Rules
        // contribute (by provenance) and the distinct Metaverse Objects holding them; what a
        // synchronised deprovisioning would recall or hand to a surviving contributor. Count-only.
        (preview.ContributedValueCount, preview.ContributedValueObjectCount) =
            await Application.Metaverse.GetContributedValueCountsByConnectedSystemAsync(connectedSystemId);

        // Check for running sync operations
        var runningSyncTask = await Application.Repository.ConnectedSystems.GetRunningSyncTaskAsync(connectedSystemId);
        preview.HasRunningSyncOperation = runningSyncTask != null;

        // Determine if deletion will run as a background job
        preview.WillRunAsBackgroundJob = preview.ConnectedSystemObjectCount > BackgroundDeletionThreshold;

        // Estimate deletion time (rough estimate: ~100 CSOs per second for bulk delete)
        var estimatedSeconds = preview.ConnectedSystemObjectCount / 100.0;
        preview.EstimatedDeletionTime = TimeSpan.FromSeconds(Math.Max(1, estimatedSeconds));

        // Add warnings
        var namingRules = await Application.Repository.ConnectedSystems.GetSyncRuleNamesWithConnectionCriteriaToAsync(connectedSystemId);
        if (namingRules is { Count: > 0 })
            preview.Warnings.Add(DescribeConnectionCriteriaBlockingDeletion(preview.ConnectedSystemName, namingRules));

        if (preview.HasRunningSyncOperation)
            preview.Warnings.Add("A synchronisation operation is currently running. Deletion will be queued to run after it completes.");

        if (preview.SyncRuleCount > 0)
            preview.Warnings.Add($"{preview.SyncRuleCount} Synchronisation Rule(s) will be permanently deleted.");

        if (preview.JoinedMvoCount > 0)
            preview.Warnings.Add($"{preview.JoinedMvoCount} Metaverse Object(s) are joined to CSOs in this system. They will be disconnected.");

        if (preview.MvosWithDeletionRuleCount > 0)
            preview.Warnings.Add($"{preview.MvosWithDeletionRuleCount} Metaverse Object(s) will be marked for deletion by their type's Deletion Rule.");

        if (preview.PendingExportCount > 0)
            preview.Warnings.Add($"{preview.PendingExportCount} Pending Export(s) will be deleted.");

        if (connectedSystem.Status == ConnectedSystemStatus.Deleting)
            preview.Warnings.Add("This Connected System is already being deleted.");

        return preview;
    }

    /// <summary>
    /// Recorded on the delete Activity when an immediate deletion is issued against a system already fenced
    /// by a Synchronised Deprovisioning run: the finish-immediately exit (#809). Customer-facing wording; the
    /// audit trail must say what was and was not done for the objects the abandoned run never reached.
    /// </summary>
    public const string SynchronisedDeprovisioningAbandonedMessage =
        "A Synchronised Deprovisioning run was abandoned partway and the deletion completed immediately. " +
        "The remaining contributed attribute values were kept without provenance (they can no longer be recalled), " +
        "surviving contributors were not re-elected, and downstream systems were not corrected.";

    /// <summary>
    /// Evaluates a deletion request against a system already fenced (Status = Deleting), per the #809
    /// failed-run exit decision. Returns the result to answer with, or null when the request should proceed
    /// through the ordinary flow (re-queue for a deprovisioning retry; complete the deletion for
    /// finish-immediately). There is deliberately no un-fencing abort: a half-deprovisioned system never
    /// returns to service.
    /// </summary>
    /// <param name="existingDeletionTask">The persisted deletion task for the system, if one survives. A
    /// surviving task means the run is queued or executing, its checkpoint intact; a failed run's task row
    /// is removed at the worker's boundary, so no task means the retry must queue afresh.</param>
    /// <param name="synchronisedDeprovisioning">The mode of the incoming request.</param>
    /// <param name="connectedSystemId">The fenced system, for logging.</param>
    private static ConnectedSystemDeletionResult? EvaluateFencedDeletionRequest(
        DeleteConnectedSystemWorkerTask? existingDeletionTask,
        bool synchronisedDeprovisioning,
        int connectedSystemId)
    {
        if (synchronisedDeprovisioning)
        {
            // RETRY: re-issuing the deprovisioning delete resumes the run.
            if (existingDeletionTask == null)
                return null; // a failed run left no task; the caller queues a fresh one (completed batches deleted their objects, so the new run resumes from where the data stands).

            if (!existingDeletionTask.SynchronisedDeprovisioning)
            {
                Log.Warning("DeleteAsync: Connected System {Id} is fenced with an immediate deletion task {TaskId} queued; a deprovisioning retry cannot supersede it.",
                    connectedSystemId, existingDeletionTask.Id);
                return ConnectedSystemDeletionResult.Failed(
                    "An immediate deletion is already queued for this Connected System and will complete without deprovisioning; a Synchronised Deprovisioning request cannot supersede it.");
            }

            if (existingDeletionTask.Activity == null)
            {
                // Fast/hard: a persisted deletion task without its Activity is an integrity fault; attaching
                // to it would leave the caller with nothing to monitor.
                Log.Error("DeleteAsync: Connected System {Id} has deprovisioning task {TaskId} persisted with no Activity; refusing the retry.",
                    connectedSystemId, existingDeletionTask.Id);
                return ConnectedSystemDeletionResult.Failed(
                    "The queued Synchronised Deprovisioning task for this Connected System carries no Activity; investigate the task queue before retrying.");
            }

            // The run is already queued or executing; the retry attaches to it (checkpoint intact) rather
            // than queuing a second run against the same system.
            Log.Information("DeleteAsync: Connected System {Id} is fenced with deprovisioning task {TaskId} persisted; the retry attaches to it.",
                connectedSystemId, existingDeletionTask.Id);
            return ConnectedSystemDeletionResult.QueuedAsBackgroundJob(existingDeletionTask.Id, existingDeletionTask.Activity.Id);
        }

        // FINISH-IMMEDIATELY: the immediate delete on a fenced system abandons the remaining deprovisioning
        // work and completes the deletion. A run actively executing cannot be raced by a bulk delete, so
        // that one case refuses; a queued (not yet started) run is cancelled by the caller before proceeding.
        if (existingDeletionTask is { Status: WorkerTaskStatus.Processing })
        {
            Log.Warning("DeleteAsync: Connected System {Id} has deletion task {TaskId} currently executing; refusing the immediate deletion.",
                connectedSystemId, existingDeletionTask.Id);
            return ConnectedSystemDeletionResult.Failed(
                "A deletion task for this Connected System is currently executing; wait for it to complete or fail before requesting the immediate deletion.");
        }

        return null;
    }

    /// <summary>
    /// Deletes a Connected System and all its related data.
    /// Implements the queue-based deletion approach:
    /// 1. Sets status to Deleting (blocks new operations)
    /// 2. If sync is running, queues deletion to run after sync completes
    /// 3. Otherwise, executes deletion (sync or async based on CSO count)
    /// <para>
    /// A system already fenced (Status = Deleting) takes the failed-run exits instead (#809):
    /// deprovisioning mode RETRIES the run (attaching to the persisted task where one survives, its
    /// checkpoint intact, or queueing afresh), and immediate mode FINISHES the deletion immediately,
    /// abandoning the remaining deprovisioning work with the abandonment recorded on the Activity. There is
    /// no un-fencing abort: a half-deprovisioned system never returns to service.
    /// </para>
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System to delete.</param>
    /// <param name="initiatedBy">The user who initiated the deletion.</param>
    /// <param name="deleteChangeHistory">Whether to delete change history for the deleted CSOs. Default: false (preserves audit trail).</param>
    /// <param name="changeReason">Optional reason for the deletion, recorded on the Activity.</param>
    /// <param name="synchronisedDeprovisioning">When true, the deletion runs as Synchronised Deprovisioning
    /// (#809): the system is fenced and the work ALWAYS queues to the worker (there is no synchronous
    /// small-system path), where every Connected System Object is processed through the synchronisation
    /// engine's obsoletion semantics before the deletion. False (the default) keeps the immediate deletion
    /// exactly as it is.</param>
    /// <param name="previewActivityId">The deletion impact preview the administrator read before requesting this
    /// deletion, if any (#134). Recorded on the deletion's Activity so the audit answers whether they looked first,
    /// and what they were told.</param>
    /// <returns>The result of the deletion request.</returns>
    /// <summary>
    /// Refuses to delete a Connected System while another system's Synchronisation Rule has a connection criterion (#2021)
    /// naming one of its Object Types: deleting it would drop the criterion and widen or narrow that rule's scope with no
    /// review. Null when nothing names it.
    /// </summary>
    private async Task<ConnectedSystemDeletionResult?> RefuseWhileNamedByConnectionCriteriaAsync(ConnectedSystem connectedSystem)
    {
        var namingRules = await Application.Repository.ConnectedSystems.GetSyncRuleNamesWithConnectionCriteriaToAsync(connectedSystem.Id);
        if (namingRules is not { Count: > 0 })
            return null;

        Log.Warning("DeleteAsync: Connected System {Id} cannot be deleted; {Count} Synchronisation Rule(s) on other Connected Systems test for a connection to it",
            connectedSystem.Id, namingRules.Count);
        return ConnectedSystemDeletionResult.Failed(DescribeConnectionCriteriaBlockingDeletion(connectedSystem.Name, namingRules));
    }

    private static string DescribeConnectionCriteriaBlockingDeletion(string connectedSystemName, IReadOnlyList<string> namingRules) =>
        $"'{connectedSystemName}' cannot be deleted while these Synchronisation Rules test for a connection to it in their scoping " +
        $"criteria: {string.Join(", ", namingRules.Select(name => $"'{name}'"))}. Remove those criteria first, so each rule's scope " +
        "changes only when you decide it should.";

    public async Task<ConnectedSystemDeletionResult> DeleteAsync(int connectedSystemId, MetaverseObject? initiatedBy, bool deleteChangeHistory = false, string? changeReason = null, bool synchronisedDeprovisioning = false, Guid? previewActivityId = null)
    {
        Log.Information("DeleteAsync: Starting deletion for Connected System {Id}, initiated by {User}, deleteChangeHistory={DeleteHistory}, synchronisedDeprovisioning={Deprovision}",
            connectedSystemId, initiatedBy?.NameOrId ?? "System", deleteChangeHistory, synchronisedDeprovisioning);

        // Get the Connected System (Core: only Name and Status are read, and Status is updated via the entity).
        var connectedSystem = await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
        {
            Log.Warning("DeleteAsync: Connected System {Id} not found", connectedSystemId);
            return ConnectedSystemDeletionResult.Failed($"Connected System with ID {connectedSystemId} not found.");
        }

        if (await RefuseWhileNamedByConnectionCriteriaAsync(connectedSystem) is { } refusal)
            return refusal;

        // A system already fenced (Status = Deleting) is a failed-run exit (#809): deprovisioning mode is
        // the RETRY, immediate mode is FINISH-IMMEDIATELY. There is no un-fencing abort.
        var alreadyFenced = connectedSystem.Status == ConnectedSystemStatus.Deleting;
        if (alreadyFenced)
        {
            var existingDeletionTask = await Application.Tasking.GetDeleteConnectedSystemWorkerTaskAsync(connectedSystemId);
            var fencedRefusalOrAttachment = EvaluateFencedDeletionRequest(existingDeletionTask, synchronisedDeprovisioning, connectedSystemId);
            if (fencedRefusalOrAttachment != null)
                return fencedRefusalOrAttachment;

            if (!synchronisedDeprovisioning && existingDeletionTask != null)
            {
                // Finish-immediately abandons the queued (not yet started) deprovisioning run: cancel its
                // task and Activity before completing the deletion through the ordinary flow below.
                Log.Information("DeleteAsync: Connected System {Id}: cancelling queued deletion task {TaskId}; the immediate deletion abandons the remaining deprovisioning work.",
                    connectedSystemId, existingDeletionTask.Id);
                await Application.Tasking.CancelWorkerTaskAsync(existingDeletionTask);
            }
        }
        else
        {
            // Set status to Deleting to block new operations
            connectedSystem.Status = ConnectedSystemStatus.Deleting;
            await PersistConnectedSystemAsync(connectedSystem);
            Log.Information("DeleteAsync: Set Connected System {Id} status to Deleting", connectedSystemId);
        }

        // The finish-immediately exit must be recorded on the Activity and must never un-fence on failure.
        var abandonsDeprovisioningRun = alreadyFenced && !synchronisedDeprovisioning;

        // Check for running sync operations
        var runningSyncTask = await Application.Repository.ConnectedSystems.GetRunningSyncTaskAsync(connectedSystemId);
        if (runningSyncTask != null)
        {
            // Queue deletion to run after sync completes
            Log.Information("DeleteAsync: Sync task {TaskId} is running for Connected System {CsId}. Queuing deletion.",
                runningSyncTask.Id, connectedSystemId);

            var deleteTask = initiatedBy != null
                ? DeleteConnectedSystemWorkerTask.ForUser(connectedSystemId, initiatedBy.Id, initiatedBy.NameOrId, evaluateMvoDeletionRules: true, deleteChangeHistory, synchronisedDeprovisioning)
                : new DeleteConnectedSystemWorkerTask(connectedSystemId, evaluateMvoDeletionRules: true, deleteChangeHistory, synchronisedDeprovisioning);
            deleteTask.AbandonsDeprovisioningRun = abandonsDeprovisioningRun;
            deleteTask.ChangeReason = changeReason;
            deleteTask.PreviewActivityId = previewActivityId;
            var taskResult = await Application.Tasking.CreateWorkerTaskAsync(deleteTask);

            return ConnectedSystemDeletionResult.QueuedAfterSync(deleteTask.Id, deleteTask.Activity!.Id).WithWarnings(taskResult.Warnings).WithWarning(taskResult.CitedPreviewWarning);
        }

        if (synchronisedDeprovisioning)
        {
            // Synchronised Deprovisioning ALWAYS queues (no synchronous small-system path): the run is
            // per-object synchronisation-engine work, checkpointed and resumable, and must execute on the
            // worker regardless of scale. The system is already fenced (Status = Deleting) above.
            Log.Information("DeleteAsync: Connected System {Id} deletion queued as Synchronised Deprovisioning.", connectedSystemId);

            var deprovisioningTask = initiatedBy != null
                ? DeleteConnectedSystemWorkerTask.ForUser(connectedSystemId, initiatedBy.Id, initiatedBy.NameOrId, evaluateMvoDeletionRules: true, deleteChangeHistory, synchronisedDeprovisioning: true)
                : new DeleteConnectedSystemWorkerTask(connectedSystemId, evaluateMvoDeletionRules: true, deleteChangeHistory, synchronisedDeprovisioning: true);
            deprovisioningTask.ChangeReason = changeReason;
            deprovisioningTask.PreviewActivityId = previewActivityId;
            var taskResult = await Application.Tasking.CreateWorkerTaskAsync(deprovisioningTask);

            return ConnectedSystemDeletionResult.QueuedAsBackgroundJob(deprovisioningTask.Id, deprovisioningTask.Activity!.Id).WithWarnings(taskResult.Warnings).WithWarning(taskResult.CitedPreviewWarning);
        }

        // Get CSO count to determine sync vs async deletion
        var csoCount = await Application.Repository.ConnectedSystems.GetConnectedSystemObjectCountAsync(connectedSystemId);

        if (csoCount > BackgroundDeletionThreshold)
        {
            // Large system - queue as background job
            Log.Information("DeleteAsync: Connected System {Id} has {Count} CSOs (>{Threshold}). Queueing as background job.",
                connectedSystemId, csoCount, BackgroundDeletionThreshold);

            var deleteTask = initiatedBy != null
                ? DeleteConnectedSystemWorkerTask.ForUser(connectedSystemId, initiatedBy.Id, initiatedBy.NameOrId, evaluateMvoDeletionRules: true, deleteChangeHistory)
                : new DeleteConnectedSystemWorkerTask(connectedSystemId, evaluateMvoDeletionRules: true, deleteChangeHistory);
            deleteTask.AbandonsDeprovisioningRun = abandonsDeprovisioningRun;
            deleteTask.ChangeReason = changeReason;
            deleteTask.PreviewActivityId = previewActivityId;
            var taskResult = await Application.Tasking.CreateWorkerTaskAsync(deleteTask);

            return ConnectedSystemDeletionResult.QueuedAsBackgroundJob(deleteTask.Id, deleteTask.Activity!.Id).WithWarnings(taskResult.Warnings).WithWarning(taskResult.CitedPreviewWarning);
        }

        // Small system - execute synchronously
        Log.Information("DeleteAsync: Connected System {Id} has {Count} CSOs (<={Threshold}). Executing synchronously.",
            connectedSystemId, csoCount, BackgroundDeletionThreshold);

        // Create activity for the synchronous deletion
        // Note: We don't set ConnectedSystemId because the deletion will remove the Connected System,
        // and we need to be able to complete/fail the activity after deletion.
        var activity = new Activity
        {
            TargetName = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.Delete,
            // The finish-immediately exit (#809) must leave the abandonment on the audit trail.
            Message = abandonsDeprovisioningRun ? SynchronisedDeprovisioningAbandonedMessage : null
            // ConnectedSystemId intentionally not set - the CS will be deleted before activity completes
        };

        // Judged before the deletion's own Activity exists, so the deletion cannot count as having overtaken its preview.
        var previewWarning = await Application.ConfigurationChangePreviews.RecordCitedPreviewAsync(activity, previewActivityId);
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);

        try
        {
            // Capture the tombstone, mark orphaned MVOs, and delete, via the shared delete implementation so the
            // synchronous and worker paths cannot drift.
            await ExecuteDeletionAsync(connectedSystemId, activity, changeReason, evaluateMvoDeletionRules: true, deleteChangeHistory);

            // Complete the activity
            await Application.Activities.CompleteActivityAsync(activity);

            Log.Information("DeleteAsync: Connected System {Id} deleted successfully", connectedSystemId);
            return ConnectedSystemDeletionResult.CompletedImmediately(activity.Id).WithWarning(previewWarning);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "DeleteAsync: Failed to delete Connected System {Id}", connectedSystemId);

            // Build full error message including inner exceptions
            var errorMessage = GetFullExceptionMessage(ex);

            // Mark activity as failed
            await Application.Activities.FailActivityWithErrorAsync(activity, errorMessage, ex);

            if (alreadyFenced)
            {
                // The system was fenced by a deprovisioning run before this request: the fence must hold on
                // failure so a half-deprovisioned system never returns to service (#809). The deletion stays
                // retryable through the fenced-system exits.
                Log.Warning("DeleteAsync: Connected System {Id} deletion failed; keeping the Deleting fence (the system was part-way through Synchronised Deprovisioning).", connectedSystemId);
            }
            else
            {
                // Reset status so deletion can be retried
                connectedSystem.Status = ConnectedSystemStatus.Active;
                await PersistConnectedSystemAsync(connectedSystem);
            }

            return ConnectedSystemDeletionResult.Failed($"Failed to delete Connected System: {errorMessage}");
        }
    }

    /// <summary>
    /// Deletes a Connected System (initiated by API key). <paramref name="synchronisedDeprovisioning"/>
    /// carries the same semantics as the user-initiated overload: true always queues the worker-side
    /// Synchronised Deprovisioning run; false keeps the immediate deletion exactly as it is.
    /// </summary>
    public async Task<ConnectedSystemDeletionResult> DeleteAsync(int connectedSystemId, ApiKey initiatedByApiKey, bool deleteChangeHistory = false, string? changeReason = null, bool synchronisedDeprovisioning = false, Guid? previewActivityId = null)
    {
        Log.Information("DeleteAsync: Starting deletion for Connected System {Id}, initiated by API key {ApiKeyName}, deleteChangeHistory={DeleteHistory}, synchronisedDeprovisioning={Deprovision}",
            connectedSystemId, initiatedByApiKey.Name, deleteChangeHistory, synchronisedDeprovisioning);

        // Get the Connected System (Core: only Name and Status are read, and Status is updated via the entity).
        var connectedSystem = await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
        {
            Log.Warning("DeleteAsync: Connected System {Id} not found", connectedSystemId);
            return ConnectedSystemDeletionResult.Failed($"Connected System with ID {connectedSystemId} not found.");
        }

        if (await RefuseWhileNamedByConnectionCriteriaAsync(connectedSystem) is { } refusal)
            return refusal;

        // A system already fenced (Status = Deleting) is a failed-run exit (#809): deprovisioning mode is
        // the RETRY, immediate mode is FINISH-IMMEDIATELY. There is no un-fencing abort.
        var alreadyFenced = connectedSystem.Status == ConnectedSystemStatus.Deleting;
        if (alreadyFenced)
        {
            var existingDeletionTask = await Application.Tasking.GetDeleteConnectedSystemWorkerTaskAsync(connectedSystemId);
            var fencedRefusalOrAttachment = EvaluateFencedDeletionRequest(existingDeletionTask, synchronisedDeprovisioning, connectedSystemId);
            if (fencedRefusalOrAttachment != null)
                return fencedRefusalOrAttachment;

            if (!synchronisedDeprovisioning && existingDeletionTask != null)
            {
                // Finish-immediately abandons the queued (not yet started) deprovisioning run: cancel its
                // task and Activity before completing the deletion through the ordinary flow below.
                Log.Information("DeleteAsync: Connected System {Id}: cancelling queued deletion task {TaskId}; the immediate deletion abandons the remaining deprovisioning work.",
                    connectedSystemId, existingDeletionTask.Id);
                await Application.Tasking.CancelWorkerTaskAsync(existingDeletionTask);
            }
        }
        else
        {
            // Set status to Deleting to block new operations
            connectedSystem.Status = ConnectedSystemStatus.Deleting;
            await PersistConnectedSystemAsync(connectedSystem);
            Log.Information("DeleteAsync: Set Connected System {Id} status to Deleting", connectedSystemId);
        }

        // The finish-immediately exit must be recorded on the Activity and must never un-fence on failure.
        var abandonsDeprovisioningRun = alreadyFenced && !synchronisedDeprovisioning;

        // Check for running sync operations
        var runningSyncTask = await Application.Repository.ConnectedSystems.GetRunningSyncTaskAsync(connectedSystemId);
        if (runningSyncTask != null)
        {
            Log.Information("DeleteAsync: Sync task {TaskId} is running for Connected System {CsId}. Queuing deletion.",
                runningSyncTask.Id, connectedSystemId);

            var deleteTask = DeleteConnectedSystemWorkerTask.ForApiKey(connectedSystemId, initiatedByApiKey.Id, initiatedByApiKey.Name, evaluateMvoDeletionRules: true, deleteChangeHistory, synchronisedDeprovisioning);
            deleteTask.AbandonsDeprovisioningRun = abandonsDeprovisioningRun;
            deleteTask.ChangeReason = changeReason;
            deleteTask.PreviewActivityId = previewActivityId;
            var taskResult = await Application.Tasking.CreateWorkerTaskAsync(deleteTask);

            return ConnectedSystemDeletionResult.QueuedAfterSync(deleteTask.Id, deleteTask.Activity!.Id).WithWarnings(taskResult.Warnings).WithWarning(taskResult.CitedPreviewWarning);
        }

        if (synchronisedDeprovisioning)
        {
            // Synchronised Deprovisioning ALWAYS queues (no synchronous small-system path); see the
            // user-initiated overload for the rationale. The system is already fenced above.
            Log.Information("DeleteAsync: Connected System {Id} deletion queued as Synchronised Deprovisioning.", connectedSystemId);

            var deprovisioningTask = DeleteConnectedSystemWorkerTask.ForApiKey(connectedSystemId, initiatedByApiKey.Id, initiatedByApiKey.Name, evaluateMvoDeletionRules: true, deleteChangeHistory, synchronisedDeprovisioning: true);
            deprovisioningTask.ChangeReason = changeReason;
            deprovisioningTask.PreviewActivityId = previewActivityId;
            var taskResult = await Application.Tasking.CreateWorkerTaskAsync(deprovisioningTask);

            return ConnectedSystemDeletionResult.QueuedAsBackgroundJob(deprovisioningTask.Id, deprovisioningTask.Activity!.Id).WithWarnings(taskResult.Warnings).WithWarning(taskResult.CitedPreviewWarning);
        }

        // Get CSO count to determine sync vs async deletion
        var csoCount = await Application.Repository.ConnectedSystems.GetConnectedSystemObjectCountAsync(connectedSystemId);

        if (csoCount > BackgroundDeletionThreshold)
        {
            Log.Information("DeleteAsync: Connected System {Id} has {Count} CSOs (>{Threshold}). Queueing as background job.",
                connectedSystemId, csoCount, BackgroundDeletionThreshold);

            var deleteTask = DeleteConnectedSystemWorkerTask.ForApiKey(connectedSystemId, initiatedByApiKey.Id, initiatedByApiKey.Name, evaluateMvoDeletionRules: true, deleteChangeHistory);
            deleteTask.AbandonsDeprovisioningRun = abandonsDeprovisioningRun;
            deleteTask.ChangeReason = changeReason;
            deleteTask.PreviewActivityId = previewActivityId;
            var taskResult = await Application.Tasking.CreateWorkerTaskAsync(deleteTask);

            return ConnectedSystemDeletionResult.QueuedAsBackgroundJob(deleteTask.Id, deleteTask.Activity!.Id).WithWarnings(taskResult.Warnings).WithWarning(taskResult.CitedPreviewWarning);
        }

        // Small system - execute synchronously
        Log.Information("DeleteAsync: Connected System {Id} has {Count} CSOs (<={Threshold}). Executing synchronously.",
            connectedSystemId, csoCount, BackgroundDeletionThreshold);

        var activity = new Activity
        {
            TargetName = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.Delete,
            // The finish-immediately exit (#809) must leave the abandonment on the audit trail.
            Message = abandonsDeprovisioningRun ? SynchronisedDeprovisioningAbandonedMessage : null
        };

        // Judged before the deletion's own Activity exists, so the deletion cannot count as having overtaken its preview.
        var previewWarning = await Application.ConfigurationChangePreviews.RecordCitedPreviewAsync(activity, previewActivityId);
        await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);

        try
        {
            // Capture the tombstone, mark orphaned MVOs, and delete, via the shared delete implementation so the
            // synchronous and worker paths cannot drift.
            await ExecuteDeletionAsync(connectedSystemId, activity, changeReason, evaluateMvoDeletionRules: true, deleteChangeHistory);
            await Application.Activities.CompleteActivityAsync(activity);

            Log.Information("DeleteAsync: Connected System {Id} deleted successfully", connectedSystemId);
            return ConnectedSystemDeletionResult.CompletedImmediately(activity.Id).WithWarning(previewWarning);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "DeleteAsync: Failed to delete Connected System {Id}", connectedSystemId);

            var errorMessage = GetFullExceptionMessage(ex);
            await Application.Activities.FailActivityWithErrorAsync(activity, errorMessage, ex);

            if (alreadyFenced)
            {
                // The fence must hold on failure so a half-deprovisioned system never returns to service
                // (#809); the deletion stays retryable through the fenced-system exits.
                Log.Warning("DeleteAsync: Connected System {Id} deletion failed; keeping the Deleting fence (the system was part-way through Synchronised Deprovisioning).", connectedSystemId);
            }
            else
            {
                connectedSystem.Status = ConnectedSystemStatus.Active;
                await PersistConnectedSystemAsync(connectedSystem);
            }

            return ConnectedSystemDeletionResult.Failed($"Failed to delete Connected System: {errorMessage}");
        }
    }

    /// <summary>
    /// Executes the deletion of a Connected System. This is the single delete implementation shared by the worker
    /// service (for queued and background deletions) and the synchronous small-system path. It captures a tombstone
    /// configuration snapshot onto the supplied delete Activity before the system is removed, so a deleted Connected
    /// System's final state remains in configuration change history.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System to delete.</param>
    /// <param name="activity">The in-flight delete Activity; the tombstone snapshot is recorded on it (the caller
    /// completes it after this returns).</param>
    /// <param name="changeReason">Optional reason for the deletion. Null on the worker path, where the reason is
    /// already carried on the queued Activity from request time.</param>
    /// <param name="evaluateMvoDeletionRules">Whether to mark orphaned MVOs for deletion before deleting the Connected System.</param>
    /// <param name="deleteChangeHistory">Whether to delete change history for the deleted CSOs. Default: false (preserves audit trail).</param>
    public async Task ExecuteDeletionAsync(int connectedSystemId, Activity activity, string? changeReason = null, bool evaluateMvoDeletionRules = true, bool deleteChangeHistory = false)
    {
        Log.Information("ExecuteDeletionAsync: Starting for Connected System {Id}, EvaluateMvoDeletionRules={EvaluateMvo}, deleteChangeHistory={DeleteHistory}",
            connectedSystemId, evaluateMvoDeletionRules, deleteChangeHistory);

        // Capture the tombstone before anything is removed, while the full system graph is still readable.
        await CaptureConnectedSystemDeletionAsync(activity, connectedSystemId, changeReason);

        if (evaluateMvoDeletionRules)
        {
            // Mark orphaned MVOs for deletion before deleting the Connected System
            // This sets LastConnectorDisconnectedDate so housekeeping will delete them after grace period
            await Application.Metaverse.MarkOrphanedMvosForDeletionAsync(connectedSystemId);

            // The state-convergent zero-join pass (#1605 Functional Requirement 10/11): finds Metaverse
            // Objects with no joined Connected System Object at all (from THIS deletion, an earlier
            // Connector Space clear this system's own deletion never followed up on, or several
            // disconnections over time) and gives them their type's Deletion Rule from state. Metaverse-wide
            // by design, not scoped to this system, so it also closes the "cleared, then deleted with no
            // intervening Full Synchronisation" gap for Synchronised Deprovisioning, which reaches this
            // method as its own final step.
            await Application.Metaverse.MarkStateConvergentZeroJoinMvosForDeletionAsync(activity, "the Connected System deletion");
        }

        await Application.Repository.ConnectedSystems.DeleteConnectedSystemAsync(connectedSystemId, deleteChangeHistory);

        Log.Information("ExecuteDeletionAsync: Completed for Connected System {Id}", connectedSystemId);
    }
    #endregion

    #region Connected System Settings
    /// <summary>
    /// Writes a Connected System's graph, encrypting its credentials first. Every update of a Connected System's graph
    /// goes through here (or <see cref="PersistConnectedSystemSchemaAsync"/>), so a credential is encrypted at rest
    /// whichever surface saved it.
    /// </summary>
    private async Task PersistConnectedSystemAsync(ConnectedSystem connectedSystem)
    {
        ProtectEncryptedSettingValues(connectedSystem);
        await Application.Repository.ConnectedSystems.UpdateConnectedSystemAsync(connectedSystem);
        await RemoveWatermarksOfDeselectedPartitionsAsync(connectedSystem.Id);
    }

    /// <summary>
    /// Writes a Connected System's graph including its schema, encrypting its credentials first. See
    /// <see cref="PersistConnectedSystemAsync"/>.
    /// </summary>
    private async Task PersistConnectedSystemSchemaAsync(ConnectedSystem connectedSystem)
    {
        ProtectEncryptedSettingValues(connectedSystem);
        await Application.Repository.ConnectedSystems.UpdateConnectedSystemSchemaAsync(connectedSystem);
        await RemoveWatermarksOfDeselectedPartitionsAsync(connectedSystem.Id);
    }

    /// <summary>
    /// #2715, Decision 5: once a save has left a Partition deselected, its Delta Import watermark goes. A Partition
    /// selected again later must read every object in it, not resume from a watermark taken before the objects it held
    /// were obsoleted while it was out of scope. Called after every save that can change a Partition's selection: the
    /// Connected System graph saves above and the single-Partition update. Removing it here, rather than only at the
    /// end of the next import, also covers a deselect followed by an import that obsoletes the Partition's objects
    /// but fails before recording anything, then a reselect. The import's end-of-run write sweeps with the same
    /// statement, for any path that changes the selection without coming through here.
    /// </summary>
    private async Task RemoveWatermarksOfDeselectedPartitionsAsync(int connectedSystemId)
    {
        var removed = await Application.Repository.ConnectedSystems.DeleteWatermarksOfDeselectedPartitionsAsync(connectedSystemId);
        if (removed > 0)
        {
            Log.Information("RemoveWatermarksOfDeselectedPartitionsAsync: Removed the Delta Import watermarks of {Count} deselected Partition(s) of Connected System {ConnectedSystemId}; each reads every object in it the next time it is selected and imported.",
                removed, connectedSystemId);
        }
    }

    /// <summary>
    /// Writes a new Connected System, encrypting its credentials first. See <see cref="PersistConnectedSystemAsync"/>.
    /// </summary>
    private async Task PersistConnectedSystemCreateAsync(ConnectedSystem connectedSystem)
    {
        ProtectEncryptedSettingValues(connectedSystem);
        await Application.Repository.ConnectedSystems.CreateConnectedSystemAsync(connectedSystem);
    }

    /// <summary>
    /// Encrypts, in place, every encrypted setting value (<see cref="ConnectedSystemSettingType.StringEncrypted"/>) that
    /// holds a value not already encrypted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The portal binds what an administrator types straight to <see cref="ConnectedSystemSettingValue.StringEncryptedValue"/>,
    /// and once only the REST endpoint encrypted, so every credential entered in the portal was stored in clear (#2680).
    /// Encrypting here, below every surface, is what makes encryption at rest independent of who saved the value.
    /// </para>
    /// <para>
    /// A value that is already encrypted is left exactly as it is: an untouched password field posts back the
    /// ciphertext it was loaded with, and encrypting that a second time would store a credential the Connector could
    /// never use. An empty value means no credential and is left empty.
    /// </para>
    /// </remarks>
    private void ProtectEncryptedSettingValues(ConnectedSystem connectedSystem)
    {
        var credentials = connectedSystem.SettingValues
            .Where(sv => sv.Setting is { Type: ConnectedSystemSettingType.StringEncrypted } && !string.IsNullOrEmpty(sv.StringEncryptedValue))
            .ToList();

        // Resolved only when there is something to encrypt, since the fallback reads the key ring from disk.
        if (credentials.Count == 0)
            return;

        var credentialProtection = ResolveCredentialProtection();
        foreach (var settingValue in credentials.Where(sv => !credentialProtection.IsProtected(sv.StringEncryptedValue)))
            settingValue.StringEncryptedValue = credentialProtection.Protect(settingValue.StringEncryptedValue);
    }

    /// <summary>
    /// Encrypts any Connected System credential found stored in clear, and returns how many it encrypted. Runs on every
    /// start (<see cref="JimApplication.InitialiseDatabaseAsync"/>), so credentials saved from the portal before #2680
    /// was fixed are encrypted without anyone having to re-enter them, and so a value that reaches the column in clear
    /// by any future route is corrected at the next start rather than lying there unnoticed.
    /// </summary>
    public async Task<int> ProtectStoredCredentialsAsync()
    {
        var settingValues = await Application.Repository.ConnectedSystems.GetEncryptedSettingValuesAsync();
        if (settingValues.Count == 0)
            return 0;

        var credentialProtection = ResolveCredentialProtection();
        var converged = 0;
        foreach (var settingValue in settingValues.Where(sv => !credentialProtection.IsProtected(sv.StringEncryptedValue)))
        {
            // Protect returns null only for a null or empty input, which the repository query has already ruled out.
            await Application.Repository.ConnectedSystems.UpdateSettingValueEncryptedValueAsync(
                settingValue.Id, credentialProtection.Protect(settingValue.StringEncryptedValue)!);
            converged++;
        }

        // The count only: never the values.
        if (converged > 0)
            Log.Warning("ProtectStoredCredentialsAsync: Encrypted {Count} Connected System credential(s) that were stored unencrypted", converged);
        else
            Log.Debug("ProtectStoredCredentialsAsync: All {Count} stored Connected System credential(s) are encrypted", settingValues.Count);

        return converged;
    }

    /// <summary>
    /// The host's credential protection, or the shared-key-ring fallback every other server uses when a host has not
    /// set one, so what is encrypted here can always be decrypted by the Connector that later reads it.
    /// </summary>
    internal ICredentialProtectionService ResolveCredentialProtection() =>
        Application.CredentialProtection ?? new CredentialProtectionService(DataProtectionHelper.CreateProvider());

    /// <summary>
    /// Creates a Connected System's value for a Connector Definition setting, carrying the setting's declared default.
    /// Used when a Connected System is created and when <see cref="ReconcileSettingValues"/> adds a setting the
    /// Connector gained later, so both apply defaults the same way.
    /// </summary>
    internal static ConnectedSystemSettingValue NewSettingValue(ConnectorDefinitionSetting definitionSetting)
    {
        var settingValue = new ConnectedSystemSettingValue { Setting = definitionSetting };

        if (definitionSetting is { Type: ConnectedSystemSettingType.CheckBox, DefaultCheckboxValue: not null })
            settingValue.CheckboxValue = definitionSetting.DefaultCheckboxValue.Value;

        if (TakesStringDefault(definitionSetting))
            settingValue.StringValue = definitionSetting.DefaultStringValue!.Trim();

        if (definitionSetting is { Type: ConnectedSystemSettingType.Integer, DefaultIntValue: not null })
            settingValue.IntValue = definitionSetting.DefaultIntValue.Value;

        return settingValue;
    }

    // String, DropDown and File settings take a declared string default; encrypted settings never declare one.
    private static bool TakesStringDefault(ConnectorDefinitionSetting definitionSetting) =>
        definitionSetting.Type is ConnectedSystemSettingType.String or ConnectedSystemSettingType.DropDown or ConnectedSystemSettingType.File &&
        !string.IsNullOrEmpty(definitionSetting.DefaultStringValue);

    /// <summary>
    /// Brings a Connected System's setting values into line with its Connector Definition's settings, in memory, and
    /// returns the names of the settings it changed. A Connected System receives a value per setting only when it is
    /// created, so without this a setting its Connector gains in a later release never appears on it, and a default a
    /// setting gains later never reaches its unset value.
    /// </summary>
    /// <remarks>
    /// Two changes are made, both of which preserve what the Connector does:
    /// <list type="bullet">
    /// <item>A setting with no value gets one, carrying the setting's default (<see cref="NewSettingValue"/>).</item>
    /// <item>An unset (null) string or integer value takes the setting's declared default. Connectors apply that same
    /// default when the value is unset, so recording it changes what the portal shows, not the Connector's behaviour.
    /// A checkbox is never unset, and an empty string is a value the administrator saved rather than the unset state a
    /// Connector's fallback covers, so neither is touched; nor is any value the administrator set.</item>
    /// </list>
    /// Values are matched to settings by Id, because the Connected System and the Connector Definition are often
    /// loaded by separate queries that hold separate instances of the same setting.
    /// </remarks>
    internal static List<string> ReconcileSettingValues(ConnectedSystem connectedSystem, IEnumerable<ConnectorDefinitionSetting> definitionSettings)
    {
        var changed = new List<string>();
        foreach (var definitionSetting in definitionSettings)
        {
            var settingName = definitionSetting.Name ?? $"Setting {definitionSetting.Id}";
            var value = connectedSystem.SettingValues.FirstOrDefault(v => v.Setting != null && v.Setting.Id == definitionSetting.Id);
            if (value == null)
            {
                var added = NewSettingValue(definitionSetting);
                added.ConnectedSystem = connectedSystem;
                connectedSystem.SettingValues.Add(added);
                changed.Add(settingName);
                continue;
            }

            if (value.StringValue == null && TakesStringDefault(definitionSetting))
            {
                value.StringValue = definitionSetting.DefaultStringValue!.Trim();
                changed.Add(settingName);
            }
            else if (value.IntValue == null && definitionSetting is { Type: ConnectedSystemSettingType.Integer, DefaultIntValue: not null })
            {
                value.IntValue = definitionSetting.DefaultIntValue.Value;
                changed.Add(settingName);
            }
        }

        return changed;
    }

    /// <summary>
    /// Brings the setting values of every Connected System built on <paramref name="connectorDefinition"/> into line
    /// with its settings (see <see cref="ReconcileSettingValues"/>). Called on startup after the Connector Definition
    /// itself is synchronised with its Connector, so a setting or default added in a new release reaches existing
    /// Connected Systems as well as new ones. Each Connected System that changes is saved under a System-attributed
    /// Update Activity with a configuration change recording what was added; one already in line is not written to
    /// and records nothing, so an ordinary restart is a no-op.
    /// </summary>
    /// <param name="connectorDefinition">The Connector Definition, with its Settings loaded and saved.</param>
    /// <param name="getParentActivityIdAsync">Supplies the Activity to group any changes under; only called when a
    /// Connected System actually changes, so a converged database creates no parent Activity either.</param>
    public async Task ReconcileConnectedSystemSettingValuesAsync(ConnectorDefinition connectorDefinition, Func<Task<Guid>> getParentActivityIdAsync)
    {
        var connectedSystemIds = (await Application.Repository.ConnectedSystems.GetConnectedSystemsAsync())
            .Where(cs => cs.ConnectorDefinitionId == connectorDefinition.Id)
            .Select(cs => cs.Id)
            .ToList();

        var updatedCount = 0;
        foreach (var connectedSystemId in connectedSystemIds)
        {
            var connectedSystem = await Application.Repository.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId, withChangeTracking: true);
            if (connectedSystem == null)
                continue;

            var changed = ReconcileSettingValues(connectedSystem, connectorDefinition.Settings);
            if (changed.Count == 0)
                continue;

            var activity = new Activity
            {
                TargetName = connectedSystem.Name,
                TargetType = ActivityTargetType.ConnectedSystem,
                TargetOperationType = ActivityTargetOperationType.Update,
                ConnectedSystemId = connectedSystem.Id,
                ParentActivityId = await getParentActivityIdAsync()
            };
            await Application.Activities.CreateActivityWithTriadAsync(activity, ActivityInitiatorType.System, null, "System");
            await PersistConnectedSystemUpdateAsync(connectedSystem, ActivityInitiatorType.System, null, "System");
            await CaptureConfigurationChangeAsync(activity, connectedSystem,
                $"Settings brought into line with the latest '{connectorDefinition.Name}' by JIM: {string.Join(", ", changed)}.");
            await Application.Activities.CompleteActivityAsync(activity);

            updatedCount++;
            Log.Information("ReconcileConnectedSystemSettingValuesAsync: Added or defaulted {Count} setting(s) on Connected System {Id} ({Name}): {Settings}",
                changed.Count, connectedSystem.Id, connectedSystem.Name, string.Join(", ", changed));
        }

        Log.Information("ReconcileConnectedSystemSettingValuesAsync: '{Connector}': {Updated} of {Total} Connected System(s) updated",
            connectorDefinition.Name, updatedCount, connectedSystemIds.Count);
    }

    /// <summary>
    /// Sets string setting values on a Connected System on JIM's own behalf, for an upgrade that carries a withdrawn
    /// setting's meaning across (#3355). The change is saved under a System-attributed Update Activity with a
    /// configuration change giving <paramref name="changeReason"/>. A setting the system holds no value for is skipped;
    /// a system whose values already match is not written to and records nothing.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System to change.</param>
    /// <param name="stringValues">Each setting's name and the string value it should hold; null clears it.</param>
    /// <param name="changeReason">Why JIM made the change, as the configuration change records it.</param>
    /// <param name="getParentActivityIdAsync">Supplies the Activity to group the change under; called only when something changes.</param>
    /// <returns>The Connected System's name when it changed; null when it did not, or does not exist.</returns>
    public async Task<string?> SetSettingValuesOnBehalfOfSystemAsync(int connectedSystemId, IReadOnlyDictionary<string, string?> stringValues,
        string changeReason, Func<Task<Guid>> getParentActivityIdAsync)
    {
        var connectedSystem = await Application.Repository.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId, withChangeTracking: true);
        if (connectedSystem == null)
            return null;

        var changed = false;
        foreach (var (settingName, stringValue) in stringValues)
        {
            var settingValue = connectedSystem.SettingValues.FirstOrDefault(v => v.Setting?.Name == settingName);
            if (settingValue == null || settingValue.StringValue == stringValue)
                continue;

            settingValue.StringValue = stringValue;
            changed = true;
        }

        if (!changed)
            return null;

        var activity = new Activity
        {
            TargetName = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConnectedSystemId = connectedSystem.Id,
            ParentActivityId = await getParentActivityIdAsync()
        };
        await Application.Activities.CreateActivityWithTriadAsync(activity, ActivityInitiatorType.System, null, "System");
        await PersistConnectedSystemUpdateAsync(connectedSystem, ActivityInitiatorType.System, null, "System");
        await CaptureConfigurationChangeAsync(activity, connectedSystem, changeReason);
        await Application.Activities.CompleteActivityAsync(activity);
        return connectedSystem.Name;
    }

    /// <summary>
    /// Use this when a connector is being parsed for persistence as a connector definition to create the connector definition settings from the connector instance.
    /// </summary>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public void CopyConnectorSettingsToConnectorDefinition(IConnectorSettings connector, ConnectorDefinition connectorDefinition)
    {
        foreach (var (connectorSetting, position) in connector.GetSettings().Select((setting, position) => (setting, position)))
        {
            connectorDefinition.Settings.Add(new ConnectorDefinitionSetting
            {
                DisplayOrder = position,
                Category = connectorSetting.Category,
                DefaultCheckboxValue = connectorSetting.DefaultCheckboxValue,
                DefaultStringValue = connectorSetting.DefaultStringValue,
                DefaultIntValue = connectorSetting.DefaultIntValue,
                Description = connectorSetting.Description,
                Example = connectorSetting.Example,
                DropDownValues = connectorSetting.DropDownValues,
                Name = connectorSetting.Name,
                Type = connectorSetting.Type,
                Required = connectorSetting.Required,
                RequiredGroup = connectorSetting.RequiredGroup,
                RequiredGroupCardinality = connectorSetting.RequiredGroupCardinality,
                RequiredWhenSetting = connectorSetting.RequiredWhenSetting,
                RequiredWhenValue = connectorSetting.RequiredWhenValue,
                RequiredWhenValues = connectorSetting.RequiredWhenValues,
                FeatureFlagKey = connectorSetting.FeatureFlagKey
            });
        }
    }

    /// <summary>
    /// Checks that all setting values are valid, according to business rules.
    /// </summary>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    /// <summary>
    /// Whether a Connected System's settings are complete and well-formed: every required setting has a value, and
    /// every required-group and required-when constraint declared in the setting metadata is satisfied. Asked of the
    /// values alone, and never of the target system.
    /// </summary>
    /// <remarks>
    /// This is what <see cref="ConnectedSystem.SettingValuesValid"/> carries, and it is deliberately narrower than
    /// <see cref="ValidateConnectedSystemSettingsAsync"/>. That method also asks the Connector, whose own validation is a
    /// live probe: the LDAP Connector binds to the directory, the File Connector looks for the file. Persisting the
    /// answer to a live probe as a property of the configuration means an unreachable target marks stored settings
    /// invalid, and the portal gates the Schema, Scope and Matching tabs on this flag, so saving
    /// anything at all during a directory outage locked an administrator out of three tabs until somebody re-saved
    /// the Settings tab. It also put a network round trip on the path of every unrelated save.
    ///
    /// Whether the target answers is still reported, where it is actionable: the Settings tab and the settings-writing
    /// REST endpoint both call <see cref="ValidateConnectedSystemSettingsAsync"/> and surface what it finds.
    /// </remarks>
    public static bool AreSettingValuesComplete(ConnectedSystem connectedSystem)
    {
        ValidateConnectedSystemParameter(connectedSystem);

        return ConnectorSettingValidator.Validate(connectedSystem.SettingValues).All(r => r.IsValid);
    }

    /// <summary>
    /// Validates a Connected System's settings as they are about to be saved: the generic constraints the setting
    /// metadata declares, the Connector's own validation, and, once nothing has refused them, the Connector's settings
    /// check (<see cref="IConnectorSettingsCheck"/>), which may reach other systems the settings name.
    /// </summary>
    /// <param name="connectedSystem">The Connected System carrying the setting values.</param>
    /// <param name="cancellationToken">Cancels the Connector's settings check.</param>
    /// <returns>
    /// Every finding. One that is not valid refuses the save; a valid one with a message is a warning, which saves
    /// and tells the administrator.
    /// </returns>
    public async Task<IList<ConnectorSettingValueValidationResult>> ValidateConnectedSystemSettingsAsync(ConnectedSystem connectedSystem,
        CancellationToken cancellationToken = default)
    {
        ValidateConnectedSystemParameter(connectedSystem);

        // generic validation that applies to all connectors: required, required-group (either/or) and required-when
        // constraints declared in setting metadata
        var results = ConnectorSettingValidator.Validate(connectedSystem.SettingValues);

        // resolve the connector so its own, connector-specific validation can run too. connectors that don't
        // implement IConnectorSettings have no such validation to add; the generic results above stand alone.
        // validation opens real connections, so the connector is disposed here rather than left to the collector:
        // it holds the connection and any temporary files prepared for it.
        // creating the Connector encrypts any credential the administrator has typed and not yet saved (#2680)
        var connector = CreateConnector(connectedSystem);
        try
        {
            if (connector is IConnectorSettings settingsConnector)
                results.AddRange(settingsConnector.ValidateSettingValues(connectedSystem.SettingValues, Log.Logger));

            // some of what the settings say is about the Object Types selected for synchronisation (the SQL Connector's
            // Delta Import Mode, for one), so a connector that can judge that is shown the schema as it stands. no schema
            // yet is nothing selected, which is a valid answer, not a reason to skip the question.
            if (connector is IConnectorObjectTypeSelectionValidation selectionValidation)
                results.AddRange(selectionValidation.ValidateObjectTypeSelection(connectedSystem.SettingValues, connectedSystem.ObjectTypes ?? [], Log.Logger));

            // the slow check runs only once nothing above has refused the settings: a missing value or an unreachable
            // directory would fail it for the same reason, after a wait. a warning is not a refusal, so it does not stop it.
            if (connector is IConnectorSettingsCheck settingsCheck && results.All(result => result.IsValid))
            {
                var check = await settingsCheck.CheckSettingsAsync(connectedSystem.SettingValues, Log.Logger, cancellationToken);
                results.AddRange(check.Results);

                // what the check learnt about the settings now on screen replaces what an earlier check learnt; the save
                // that follows persists it, and a refused save persists nothing
                connectedSystem.SettingsCheckFacts = check.Facts.Count == 0 ? null : check.Facts;
            }

            // whether the system manages Exchange recipients now is the Connector's to say; the delivery lane holds a
            // system that does not, so its waiting changes are kept rather than failed (#2021, decided 2026-11-05)
            connectedSystem.ManagesExchangeRecipients = connector is IConnectorExchangeRecipients exchange
                                                        && exchange.IsManagingExchangeRecipients(connectedSystem.SettingValues);
            if (connector is IConnectorExchangeRecipients && !connectedSystem.ManagesExchangeRecipients && connectedSystem.Id != 0)
            {
                var waiting = await Application.Repository.Sync.CountWaitingExchangeChangesAsync(connectedSystem.Id);
                if (waiting > 0)
                    results.Add(ConnectorSettingValueValidationResult.Warning(null,
                        JimMessage.Counted(MessageCatalogues.SettingValidation, nameof(SettingValidationMessages.ExchangeDeliveryHeldOne), waiting,
                            waiting.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            }
        }
        finally
        {
            (connector as IDisposable)?.Dispose();
        }

        return results;
    }

    /// <summary>
    /// Refuses a schema selection the Connector says the settings cannot serve (#1424): selecting an Object Type
    /// that lacks what the configured Delta Import Mode needs, for example. Asked of the values and the schema
    /// alone, never of the target system, so it is safe on every save path. Connected Systems whose Connector
    /// cannot judge the selection, or that carry no settings to judge it against, are left alone.
    /// </summary>
    /// <param name="connectedSystem">Carries the Connector Definition and the setting values.</param>
    /// <param name="objectTypes">The schema as it will stand once the change is persisted.</param>
    /// <exception cref="InvalidSettingValuesException">The Connector refused the selection; the message is the Connector's own.</exception>
    private void ThrowIfObjectTypeSelectionInvalid(ConnectedSystem connectedSystem, IReadOnlyCollection<ConnectedSystemObjectType> objectTypes)
    {
        if (connectedSystem.ConnectorDefinition == null || connectedSystem.SettingValues is not { Count: > 0 })
            return;

        // connectors that hold connections or temporary files are disposable; the rest are not, and a null here is fine.
        var connector = CreateConnector(connectedSystem);
        using var disposableConnector = connector as IDisposable;

        if (connector is not IConnectorObjectTypeSelectionValidation selectionValidation)
            return;

        var problems = selectionValidation.ValidateObjectTypeSelection(connectedSystem.SettingValues, objectTypes, Log.Logger)
            .Where(result => !result.IsValid)
            .Where(result => !string.IsNullOrWhiteSpace(result.ErrorMessage))
            .Select(result => result.ErrorDetail ?? Msg.Create(nameof(CsText.PassThroughText), result.ErrorMessage!))
            .ToList();

        if (problems.Count > 0)
            throw new InvalidSettingValuesException(Msg.Sentences(problems));
    }

    /// <summary>
    /// As <see cref="ThrowIfObjectTypeSelectionInvalid"/>, for a single Object Type being updated on its own (the
    /// REST API and PowerShell path). Only a selection can newly violate the settings, so a deselection is not
    /// judged; for a selection the persisted schema is loaded and this Object Type's pending state stands in for
    /// its persisted one, so the Connector judges the selection as it will be after the update.
    /// </summary>
    private async Task ThrowIfObjectTypeSelectionInvalidAsync(ConnectedSystemObjectType objectType)
    {
        if (!objectType.Selected)
            return;

        var connectedSystem = await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(objectType.ConnectedSystemId);
        if (connectedSystem?.ConnectorDefinition == null || connectedSystem.SettingValues is not { Count: > 0 })
            return;

        var persisted = await Application.Repository.ConnectedSystems.GetObjectTypesAsync(objectType.ConnectedSystemId) ?? [];
        var objectTypes = persisted
            .Where(candidate => candidate.Id != objectType.Id)
            .Append(objectType)
            .ToList();

        ThrowIfObjectTypeSelectionInvalid(connectedSystem, objectTypes);
    }

    /// <summary>
    /// Judges the attributes a save deselects (#2265). A deselected attribute stops being imported: the values already
    /// held stay but are never refreshed, and objects imported afterwards have none. A Scoping Criterion reading it,
    /// directly or in an Expression, would therefore decide which objects a Synchronisation Rule manages on stale or
    /// missing values, so the save is refused, naming each criterion. An Attribute Flow or Object Matching Rule
    /// Expression reading it is only warned about: it flows what is held, as a direct mapping of the attribute does.
    /// </summary>
    /// <remarks>
    /// Only attributes changing from selected to deselected count, judged against the stored selection, so an
    /// attribute deselected before this refusal existed does not block an unrelated save.
    /// </remarks>
    /// <param name="connectedSystemId">The Connected System the attributes belong to.</param>
    /// <param name="proposed">Each attribute as it will be saved, with the Object Type it belongs to.</param>
    /// <returns>The other Expressions reading a newly deselected attribute, to be reported as a warning.</returns>
    /// <exception cref="AttributeReadByConfigurationException">A Scoping Criterion reads a newly deselected attribute.</exception>
    private async Task<IReadOnlyList<AttributeReader>> GuardAttributeDeselectionAsync(
        int connectedSystemId, IEnumerable<(ConnectedSystemObjectTypeAttribute Attribute, int ObjectTypeId)> proposed)
    {
        var readers = await FindNewlyDeselectedAttributeReadersAsync(connectedSystemId, proposed);
        var scopeReaders = readers.Where(reader => reader.Kind == AttributeReaderKind.ScopingCriterion).ToList();
        if (scopeReaders.Count > 0)
        {
            Log.Information("GuardAttributeDeselectionAsync: refusing to deselect attributes of Connected System {ConnectedSystemId}; {Count} Scoping Criteria read them",
                connectedSystemId, scopeReaders.Count);
            throw new AttributeReadByConfigurationException(DeselectionRefusal, scopeReaders);
        }

        return readers.Where(reader => reader.Kind != AttributeReaderKind.ScopingCriterion).ToList();
    }

    private static JimMessage DeselectionRefusal => Msg.Create(nameof(CsText.AttributeDeselectionRefusal));

    /// <summary>
    /// The bulk form of <see cref="GuardAttributeDeselectionAsync"/>: a deselection a Scoping Criterion refuses is
    /// reverted and reported as that attribute's error, as every other per-attribute refusal of a bulk update is,
    /// while the rest of the batch is saved.
    /// </summary>
    private async Task<IReadOnlyList<AttributeReader>> GuardBulkAttributeDeselectionAsync(
        int connectedSystemId, ConnectedSystemObjectType objectType, List<ConnectedSystemObjectTypeAttribute> updated, List<(int AttributeId, string Error)> errors)
    {
        var readersByAttribute = new List<(ConnectedSystemObjectTypeAttribute Attribute, IReadOnlyList<AttributeReader> Readers)>();
        foreach (var attribute in updated.Where(a => !a.Selected))
            readersByAttribute.Add((attribute, await FindNewlyDeselectedAttributeReadersAsync(connectedSystemId, [(attribute, objectType.Id)])));

        foreach (var (attribute, readers) in readersByAttribute)
        {
            var scopeReaders = readers.Where(reader => reader.Kind == AttributeReaderKind.ScopingCriterion).ToList();
            if (scopeReaders.Count == 0)
                continue;

            attribute.Selected = true;
            updated.Remove(attribute);
            errors.Add((attribute.Id, new AttributeReadByConfigurationException(DeselectionRefusal, scopeReaders).Message));
        }

        return readersByAttribute
            .Where(entry => updated.Contains(entry.Attribute))
            .SelectMany(entry => entry.Readers)
            .ToList();
    }

    private async Task<IReadOnlyList<AttributeReader>> FindNewlyDeselectedAttributeReadersAsync(
        int connectedSystemId, IEnumerable<(ConnectedSystemObjectTypeAttribute Attribute, int ObjectTypeId)> proposed)
    {
        var deselected = proposed.Where(entry => !entry.Attribute.Selected && entry.Attribute.Id != 0).ToList();
        if (deselected.Count == 0)
            return [];

        var stored = await Application.Repository.ConnectedSystems.GetAttributeSelectionStatesAsync(connectedSystemId);
        var newlyDeselected = deselected.Where(entry => stored.TryGetValue(entry.Attribute.Id, out var wasSelected) && wasSelected).ToList();
        if (newlyDeselected.Count == 0)
            return [];

        var index = await GetAttributeReaderIndexAsync();
        return newlyDeselected
            .SelectMany(entry => index.ForConnectedSystemAttribute(entry.Attribute.Id, entry.Attribute.Name, entry.ObjectTypeId))
            .ToList();
    }

    /// <summary>
    /// Completes a save's Activity, with a warning naming the Expressions that read an attribute it deselected.
    /// </summary>
    private async Task CompleteWithDeselectionWarningsAsync(Activity activity, IReadOnlyList<AttributeReader> deselectionWarnings)
    {
        if (deselectionWarnings.Count == 0)
        {
            await Application.Activities.CompleteActivityAsync(activity);
            return;
        }

        activity.WarningMessageDetail = ActivityMessage.Create(nameof(ActivityMessages.DeselectedAttributeStillRead),
            string.Join("; ", deselectionWarnings.Select(reader => reader.Description)));
        await Application.Activities.CompleteActivityWithWarningAsync(activity);
    }

    /// <summary>
    /// Refuses changing the Object Types of a saved Synchronisation Rule (#2265). Its Scoping Criteria, Attribute
    /// Flows and Object Matching Rules name attributes of those Object Types, so moving the rule to another type
    /// would leave them reading attributes the new type does not have. Create a new Synchronisation Rule instead.
    /// </summary>
    /// <remarks>
    /// Judged against the stored ids, read untracked, never against the caller's copy.
    /// </remarks>
    /// <exception cref="ArgumentException">Either Object Type differs from the stored one.</exception>
    private async Task ThrowIfSyncRuleObjectTypesChangedAsync(SyncRule syncRule)
    {
        if (syncRule.Id == 0)
            return;

        var stored = await Application.Repository.ConnectedSystems.GetSyncRuleObjectTypeIdsAsync(syncRule.Id);
        if (stored is not { } storedIds)
            return;

        var proposedConnectedSystemObjectTypeId = syncRule.ConnectedSystemObjectType?.Id ?? syncRule.ConnectedSystemObjectTypeId;
        var proposedMetaverseObjectTypeId = syncRule.ResolveMetaverseObjectTypeId();
        var connectedSystemTypeChanged = proposedConnectedSystemObjectTypeId != 0 && proposedConnectedSystemObjectTypeId != storedIds.ConnectedSystemObjectTypeId;
        var metaverseTypeChanged = proposedMetaverseObjectTypeId != 0 && proposedMetaverseObjectTypeId != storedIds.MetaverseObjectTypeId;
        if (!connectedSystemTypeChanged && !metaverseTypeChanged)
            return;

        var changed = connectedSystemTypeChanged && metaverseTypeChanged
            ? Msg.Create(nameof(CsText.ChangedObjectTypesBoth))
            : connectedSystemTypeChanged
                ? Msg.Create(nameof(CsText.ChangedObjectTypeConnectedSystem))
                : Msg.Create(nameof(CsText.ChangedObjectTypeMetaverse));
        var refusal = LocalisedExceptions.Argument(Msg.Create(nameof(CsText.SyncRuleObjectTypesCannotChange), changed, syncRule.Name));
        Log.Warning("CreateOrUpdateSyncRuleAsync: rejecting Synchronisation Rule; {Message}", LogSanitiser.Sanitise(refusal.Message));
        throw refusal;
    }

    /// <summary>
    /// Refuses a schema selection that leaves an enabled Synchronisation Rule bound to a deselected Object Type
    /// (#1474). Deselecting a type takes it out of management, so the next Full Import obsoletes its objects; a rule
    /// still enabled against it contradicts that, and an outbound one would act on the objects again as soon as they
    /// were disconnected. The administrator disables the rules first, which is the deliberate step, and then
    /// deselects.
    /// </summary>
    /// <remarks>
    /// Judged on the proposed state rather than on what changed, because what the caller holds may be the only copy
    /// of the previous state (the REST API edits a loaded entity in place). A configuration that already holds the
    /// contradiction (saved before this refusal existed, or changed outside the save paths) is therefore refused on an
    /// unrelated save, which is intended: the message says what to change, and until it is changed the import leaves
    /// that type's objects as they are and warns on every Full Import.
    /// </remarks>
    /// <param name="connectedSystemId">The Connected System the Object Types belong to.</param>
    /// <param name="objectTypes">The Object Types being saved, as they will stand once persisted.</param>
    /// <exception cref="InvalidSettingValuesException">An enabled Synchronisation Rule is bound to a deselected Object Type.</exception>
    private async Task ThrowIfDeselectedObjectTypesStillManagedAsync(int connectedSystemId, IReadOnlyCollection<ConnectedSystemObjectType> objectTypes)
    {
        var deselectedObjectTypes = objectTypes.Where(objectType => !objectType.Selected).ToList();
        if (deselectedObjectTypes.Count == 0)
            return;

        var enabledSyncRules = (await Application.Repository.ConnectedSystems.GetSyncRuleHeadersAsync() ?? [])
            .Where(rule => rule.Enabled && rule.ConnectedSystemId == connectedSystemId)
            .ToList();
        if (enabledSyncRules.Count == 0)
            return;

        var problems = deselectedObjectTypes
            .Select(objectType => (objectType.Name, SyncRuleNames: enabledSyncRules
                .Where(rule => rule.ConnectedSystemObjectTypeId == objectType.Id)
                .Select(rule => rule.Name)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList()))
            .Where(problem => problem.SyncRuleNames.Count > 0)
            .Select(problem => ObjectTypeDeselectionMessages.StillManagedMessage(problem.Name, problem.SyncRuleNames))
            .ToList();

        if (problems.Count == 0)
            return;

        var refusal = new InvalidSettingValuesException(Msg.Sentences(problems));
        Log.Information("ThrowIfDeselectedObjectTypesStillManagedAsync: refusing the schema selection for Connected System {ConnectedSystemId}; {Message}",
            connectedSystemId, LogSanitiser.Sanitise(refusal.Message));
        throw refusal;
    }

    /// <summary>
    /// The other side of <see cref="ThrowIfDeselectedObjectTypesStillManagedAsync"/> (#1474): refuses saving an
    /// enabled Synchronisation Rule whose Connected System Object Type is not selected, so the two refusals together
    /// keep an enabled rule from ever being bound to a type JIM does not manage. A disabled rule is left alone, because
    /// disabling the rules is the first step of taking a type out of management and they must stay editable after it.
    /// </summary>
    /// <remarks>
    /// The Object Type is read as persisted, not from the rule's navigation, which is whatever copy the caller loaded.
    /// </remarks>
    /// <exception cref="ArgumentException">The rule is enabled and its Object Type is not selected.</exception>
    private async Task ThrowIfEnabledOnDeselectedObjectTypeAsync(SyncRule syncRule)
    {
        if (!syncRule.Enabled)
            return;

        var objectTypeId = syncRule.ConnectedSystemObjectTypeId != 0
            ? syncRule.ConnectedSystemObjectTypeId
            : syncRule.ConnectedSystemObjectType?.Id ?? 0;
        if (objectTypeId == 0)
            return;

        var objectType = await Application.Repository.ConnectedSystems.GetObjectTypeAsync(objectTypeId);
        if (objectType == null || objectType.Selected)
            return;

        var refusal = LocalisedExceptions.Argument(Msg.Create(nameof(CsText.SyncRuleEnabledOnDeselectedObjectType), syncRule.Name, objectType.Name));
        Log.Warning("CreateOrUpdateSyncRuleAsync: rejecting Synchronisation Rule; {Message}", LogSanitiser.Sanitise(refusal.Message));
        throw refusal;
    }

    /// <summary>
    /// Refuses an export Synchronisation Rule that deprovisions with Disable when its Connected System's Connector cannot
    /// disable an account (<see cref="JIM.Models.Interfaces.IConnectorCapabilities.SupportsDisable"/>). Checked here, not
    /// only in the portal, because the REST API and PowerShell reach this method directly.
    /// </summary>
    /// <exception cref="ArgumentException">The rule asks for Disable and the Connector cannot disable.</exception>
    private async Task ThrowIfDeprovisionActionUnsupportedAsync(SyncRule syncRule)
    {
        if (syncRule.Direction != SyncRuleDirection.Export || syncRule.OutboundDeprovisionAction != OutboundDeprovisionAction.Disable)
            return;

        var connectedSystemId = syncRule.ConnectedSystemId != 0 ? syncRule.ConnectedSystemId : syncRule.ConnectedSystem?.Id ?? 0;
        var connectedSystem = connectedSystemId == 0 ? null : await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        var connector = connectedSystem?.ConnectorDefinition;
        if (connector == null || connector.SupportsDisable)
            return;

        var refusal = LocalisedExceptions.Argument(Msg.Create(nameof(CsText.SyncRuleDeprovisionDisableUnsupported), syncRule.Name, connector.Name, connectedSystem!.Name));
        Log.Warning("CreateOrUpdateSyncRuleAsync: rejecting Synchronisation Rule; {Message}", LogSanitiser.Sanitise(refusal.Message));
        throw refusal;
    }

    private static void ValidateConnectedSystemParameter(ConnectedSystem connectedSystem)
    {
        if (connectedSystem == null)
            throw new ArgumentNullException(nameof(connectedSystem));

        if (connectedSystem.ConnectorDefinition == null)
            throw new ArgumentException("The supplied ConnectedSystem doesn't have a valid ConnectorDefinition.", nameof(connectedSystem));

        // No setting values is right only for a Connector that declares no settings; for any other it means they were
        // never loaded.
        if ((connectedSystem.SettingValues == null || connectedSystem.SettingValues.Count == 0) && !DeclaresNoSettings(connectedSystem.ConnectorDefinition.Name))
            throw new ArgumentException("The supplied ConnectedSystem doesn't have any valid SettingValues.", nameof(connectedSystem));
    }

    #endregion

    #region Connected System Schema
    /// <summary>
    /// Causes the associated Connector to be instantiated and the schema imported from the Connected System, in
    /// one call: retrieve, merge and persist. Additions and definition updates are persisted; removals are
    /// reported but deliberately retained (see issue #782), so nothing is deleted by a refresh. For a
    /// preview-then-decide flow, use <see cref="PreviewConnectedSystemSchemaRefreshAsync"/> followed by
    /// <see cref="ApplyConnectedSystemSchemaRefreshAsync(ConnectedSystem, SchemaRefreshResult, MetaverseObject?)"/>.
    /// </summary>
    /// <returns>A result object containing details about what changed during the schema refresh.</returns>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public async Task<SchemaRefreshResult> ImportConnectedSystemSchemaAsync(ConnectedSystem connectedSystem, MetaverseObject? initiatedBy)
    {
        ValidateConnectedSystemParameter(connectedSystem);

        // resolve the connector, and confirm it supports schema import, before creating the activity: an
        // unsupported connector must never leave an in-flight activity behind.
        var connector = CreateConnector(connectedSystem);
        if (connector is not IConnectorSchema schemaConnector)
            throw LocalisedExceptions.NotSupported(Msg.Create(nameof(CsText.ConnectorNoSchemaImport), connectedSystem.ConnectorDefinition.Name));

        // every operation that results, either directly or indirectly in a data change requires tracking with an activity...
        var activity = new Activity
        {
            TargetName = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.ImportSchema,
            ConnectedSystemId = connectedSystem.Id
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);

        // Everything from here on is covered, so that a Connected System whose schema cannot be read finishes
        // its Activity as a failure carrying the reason, rather than leaving one in flight for ever with nothing
        // recorded against it. The exception still reaches the caller; the Activity is the audit record, not the
        // response.
        try
        {
            var schema = await schemaConnector.GetSchemaAsync(connectedSystem.SettingValues, Log.Logger);
            var result = MergeSchemaIntoConnectedSystem(connectedSystem, schema);

            // Read the target's password policy while connected, so initial password settings can be pre-filled
            // from the system rather than retyped by an administrator.
            await DiscoverPasswordPolicyAsync(connector, connectedSystem, result);

            await PersistConnectedSystemSchemaUpdateAsync(connectedSystem, initiatedBy);

            // A schema import changes the system's configuration (object types and attributes); capture it onto the
            // ImportSchema activity so the change is versioned in the system's history. Reloaded, as ids are assigned on save.
            await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystem.Id);

            // finish the activity
            await CompleteSchemaImportActivityAsync(activity, result);

            return result;
        }
        catch (Exception ex)
        {
            // Discard whatever the aborted merge left staged on the shared DbContext before recording the
            // failure: FailActivityWithErrorAsync saves on that same context, and without this it flushed
            // the half-merged schema alongside the Activity's failure row, so a failed import both
            // reported an error AND partially applied (found via #1171). The Activity write survives the
            // cleared tracker by design: UpdateActivityAsync attaches detach-safe.
            Application.Repository.ClearChangeTracker();
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Imports a Connected System schema (initiated by API key).
    /// </summary>
    public async Task<SchemaRefreshResult> ImportConnectedSystemSchemaAsync(ConnectedSystem connectedSystem, ApiKey initiatedByApiKey)
    {
        ValidateConnectedSystemParameter(connectedSystem);

        // resolve the connector, and confirm it supports schema import, before creating the activity: an
        // unsupported connector must never leave an in-flight activity behind.
        var connector = CreateConnector(connectedSystem);
        if (connector is not IConnectorSchema schemaConnector)
            throw LocalisedExceptions.NotSupported(Msg.Create(nameof(CsText.ConnectorNoSchemaImport), connectedSystem.ConnectorDefinition.Name));

        var activity = new Activity
        {
            TargetName = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.ImportSchema,
            ConnectedSystemId = connectedSystem.Id
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);

        // Covered from here on: see the user-initiated overload above.
        try
        {
            var schema = await schemaConnector.GetSchemaAsync(connectedSystem.SettingValues, Log.Logger);
            var result = MergeSchemaIntoConnectedSystem(connectedSystem, schema);

            // Read the target's password policy while connected, so initial password settings can be pre-filled
            // from the system rather than retyped by an administrator.
            await DiscoverPasswordPolicyAsync(connector, connectedSystem, result);

            await PersistConnectedSystemSchemaUpdateAsync(connectedSystem, initiatedByApiKey);

            // Capture the configuration change onto the ImportSchema activity: see the user-initiated overload above.
            await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystem.Id);

            await CompleteSchemaImportActivityAsync(activity, result);

            return result;
        }
        catch (Exception ex)
        {
            // Discard staged schema changes before recording the failure: see the user-initiated overload above.
            Application.Repository.ClearChangeTracker();
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Retrieves the Connected System's schema and merges it into the supplied instance <b>in memory only</b>,
    /// reporting what a refresh would change. Nothing is persisted and no Activity is recorded: a preview is a
    /// read, and the administrator decides what happens next. To persist exactly what this call merged, pass the
    /// same instance and result to
    /// <see cref="ApplyConnectedSystemSchemaRefreshAsync(ConnectedSystem, SchemaRefreshResult, MetaverseObject?)"/>;
    /// to discard, drop the instance and reload the Connected System.
    /// </summary>
    /// <param name="connectedSystem">The Connected System to preview a schema refresh for. Mutated in memory by
    /// the merge; callers who must keep an untouched instance should pass a freshly loaded one.</param>
    /// <returns>A result object describing what the refresh would change, including removals (which an apply
    /// would retain, not delete) and attribute definition changes.</returns>
    public async Task<SchemaRefreshResult> PreviewConnectedSystemSchemaRefreshAsync(ConnectedSystem connectedSystem)
    {
        ValidateConnectedSystemParameter(connectedSystem);

        var connector = CreateConnector(connectedSystem);
        if (connector is not IConnectorSchema schemaConnector)
            throw LocalisedExceptions.NotSupported(Msg.Create(nameof(CsText.ConnectorNoSchemaImport), connectedSystem.ConnectorDefinition.Name));

        var schema = await schemaConnector.GetSchemaAsync(connectedSystem.SettingValues, Log.Logger);
        var result = MergeSchemaIntoConnectedSystem(connectedSystem, schema);

        // Read while connected, exactly as the one-call import does, so an apply persists the same graph the
        // one-call path would have. Mutates the in-memory instance only.
        await DiscoverPasswordPolicyAsync(connector, connectedSystem, result);

        return result;
    }

    /// <summary>
    /// Persists a schema refresh previously retrieved and merged by
    /// <see cref="PreviewConnectedSystemSchemaRefreshAsync"/>, under an ImportSchema Activity. The pair is
    /// equivalent to <see cref="ImportConnectedSystemSchemaAsync(ConnectedSystem, MetaverseObject?)"/> with a
    /// decision point in the middle; the preview result completes the Activity so discovery warnings still reach
    /// the other surfaces.
    /// </summary>
    /// <param name="connectedSystem">The instance the preview merged into. Persisted as-is.</param>
    /// <param name="previewResult">The preview's result, used to complete the Activity.</param>
    /// <param name="initiatedBy">The user the change is attributed to.</param>
    public async Task ApplyConnectedSystemSchemaRefreshAsync(ConnectedSystem connectedSystem, SchemaRefreshResult previewResult, MetaverseObject? initiatedBy)
        => await ApplyConnectedSystemSchemaRefreshAsync(connectedSystem, previewResult, disableDependents: null, initiatedBy);

    /// <summary>
    /// As <see cref="ApplyConnectedSystemSchemaRefreshAsync(ConnectedSystem, SchemaRefreshResult, MetaverseObject?)"/>,
    /// attributed to an API key (the REST API and PowerShell path).
    /// </summary>
    public async Task ApplyConnectedSystemSchemaRefreshAsync(ConnectedSystem connectedSystem, SchemaRefreshResult previewResult, ApiKey initiatedByApiKey)
        => await ApplyConnectedSystemSchemaRefreshAsync(connectedSystem, previewResult, disableDependents: null, initiatedByApiKey);

    /// <summary>
    /// Applies a previewed schema refresh and then disables its dependents: the "Apply and Disable Dependents"
    /// option of the schema refresh decision (#1485). The schema is recorded exactly as the plain apply records
    /// it, then each Synchronisation Rule and Attribute Flow mapping the plan names is disabled with its
    /// recorded reason, under child Activities of the refresh so the history reads as one decision.
    /// </summary>
    /// <param name="connectedSystem">The instance the preview merged into. Persisted as-is.</param>
    /// <param name="previewResult">The preview's result, used to complete the refresh Activity.</param>
    /// <param name="disableDependents">What to disable, with per-item reasons; null applies the schema alone.</param>
    /// <param name="initiatedBy">The user the change is attributed to.</param>
    public async Task ApplyConnectedSystemSchemaRefreshAsync(ConnectedSystem connectedSystem, SchemaRefreshResult previewResult, SchemaRefreshDependents? disableDependents, MetaverseObject? initiatedBy)
    {
        var activity = await PersistSchemaRefreshUnderActivityAsync(connectedSystem, previewResult, initiatedBy, initiatedByApiKey: null);

        if (disableDependents is { HasAny: true })
            await DisableSchemaRefreshDependentsAsync(connectedSystem, disableDependents, activity, initiatedBy, initiatedByApiKey: null);
    }

    /// <summary>
    /// As <see cref="ApplyConnectedSystemSchemaRefreshAsync(ConnectedSystem, SchemaRefreshResult, SchemaRefreshDependents?, MetaverseObject?)"/>,
    /// attributed to an API key (the REST API and PowerShell path).
    /// </summary>
    public async Task ApplyConnectedSystemSchemaRefreshAsync(ConnectedSystem connectedSystem, SchemaRefreshResult previewResult, SchemaRefreshDependents? disableDependents, ApiKey initiatedByApiKey)
    {
        var activity = await PersistSchemaRefreshUnderActivityAsync(connectedSystem, previewResult, initiatedBy: null, initiatedByApiKey);

        if (disableDependents is { HasAny: true })
            await DisableSchemaRefreshDependentsAsync(connectedSystem, disableDependents, activity, initiatedBy: null, initiatedByApiKey);
    }

    /// <summary>
    /// Applies a previewed schema refresh and then removes its dependents: the "Apply and Remove" option of the
    /// schema refresh decision (#1485). The schema is recorded exactly as the plain apply records it; the
    /// Synchronisation Rules and mappings the plan names are deleted under child Activities of the refresh; and
    /// the dependent data is removed by a queued worker task, so a Connected System holding hundreds of
    /// thousands of objects never does that work in the request path. The task's ids are resolved from the
    /// preview's pre-refresh snapshot, because removed entries are no longer on the merged schema graph.
    /// </summary>
    /// <param name="connectedSystem">The instance the preview merged into. Persisted as-is.</param>
    /// <param name="previewResult">The preview's result: completes the refresh Activity and resolves the
    /// removed Object Type and attribute ids the data removal targets.</param>
    /// <param name="removeDependents">The configuration to delete, as previewed and confirmed.</param>
    /// <param name="initiatedBy">The user the change is attributed to.</param>
    /// <returns>The queued data-removal task's creation result, or null when the refresh removed no Object
    /// Types or attributes and there is therefore no data to remove.</returns>
    public async Task<WorkerTaskCreationResult?> ApplyConnectedSystemSchemaRefreshWithRemovalAsync(ConnectedSystem connectedSystem, SchemaRefreshResult previewResult, SchemaRefreshDependents removeDependents, MetaverseObject? initiatedBy)
    {
        ArgumentNullException.ThrowIfNull(removeDependents);
        await EnsureSchemaRefreshRemovalAllowedAsync(previewResult);

        var activity = await PersistSchemaRefreshUnderActivityAsync(connectedSystem, previewResult, initiatedBy, initiatedByApiKey: null);
        await RemoveSchemaRefreshDependentConfigurationAsync(connectedSystem, removeDependents, activity, initiatedBy, initiatedByApiKey: null);
        return await QueueSchemaRefreshRemovalTaskAsync(connectedSystem, previewResult, initiatedBy, initiatedByApiKey: null);
    }

    /// <summary>
    /// As <see cref="ApplyConnectedSystemSchemaRefreshWithRemovalAsync(ConnectedSystem, SchemaRefreshResult, SchemaRefreshDependents, MetaverseObject?)"/>,
    /// attributed to an API key (the REST API and PowerShell path).
    /// </summary>
    public async Task<WorkerTaskCreationResult?> ApplyConnectedSystemSchemaRefreshWithRemovalAsync(ConnectedSystem connectedSystem, SchemaRefreshResult previewResult, SchemaRefreshDependents removeDependents, ApiKey initiatedByApiKey)
    {
        ArgumentNullException.ThrowIfNull(removeDependents);
        await EnsureSchemaRefreshRemovalAllowedAsync(previewResult);

        var activity = await PersistSchemaRefreshUnderActivityAsync(connectedSystem, previewResult, initiatedBy: null, initiatedByApiKey);
        await RemoveSchemaRefreshDependentConfigurationAsync(connectedSystem, removeDependents, activity, initiatedBy: null, initiatedByApiKey);
        return await QueueSchemaRefreshRemovalTaskAsync(connectedSystem, previewResult, initiatedBy: null, initiatedByApiKey);
    }

    /// <summary>
    /// Refuses Apply and Remove, before anything is persisted, while configuration reads an attribute the refresh
    /// removes (#2265). Checked against the configuration as it stands now rather than the plan the caller previewed,
    /// so a Scoping Criterion added since the preview still refuses it. Deleting the attribute row would leave a
    /// Scoping Criterion comparing nothing, which takes objects out of scope and deprovisions them, and an Expression
    /// reading nothing; neither is removed on the administrator's behalf.
    /// </summary>
    /// <exception cref="AttributeReadByConfigurationException">Configuration reads a removed attribute.</exception>
    private async Task EnsureSchemaRefreshRemovalAllowedAsync(SchemaRefreshResult previewResult)
    {
        ArgumentNullException.ThrowIfNull(previewResult);

        var readers = SchemaRefreshDependentDetector.FindRemovedAttributeReaders(previewResult, await GetAttributeReaderIndexAsync());
        if (readers.Count > 0)
            throw new AttributeReadByConfigurationException(Msg.Create(nameof(CsText.SchemaRefreshRemovalRefusal)), readers);
    }

    /// <summary>
    /// The shared middle of every schema refresh apply: records the refresh under an ImportSchema Activity and
    /// returns that Activity so the decision's follow-on work (disables, deletions) can parent itself under it.
    /// A failure discards the staged schema changes before recording it, exactly as the one-call import does.
    /// </summary>
    private async Task<Activity> PersistSchemaRefreshUnderActivityAsync(ConnectedSystem connectedSystem, SchemaRefreshResult previewResult, MetaverseObject? initiatedBy, ApiKey? initiatedByApiKey)
    {
        ValidateConnectedSystemParameter(connectedSystem);

        var activity = new Activity
        {
            TargetName = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.ImportSchema,
            ConnectedSystemId = connectedSystem.Id
        };
        if (initiatedByApiKey != null)
            await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
        else
            await Application.Activities.CreateActivityAsync(activity, initiatedBy);

        try
        {
            if (initiatedByApiKey != null)
                await PersistConnectedSystemSchemaUpdateAsync(connectedSystem, initiatedByApiKey);
            else
                await PersistConnectedSystemSchemaUpdateAsync(connectedSystem, initiatedBy);
            await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystem.Id);
            await CompleteSchemaImportActivityAsync(activity, previewResult);
        }
        catch (Exception ex)
        {
            // Discard staged schema changes before recording the failure: see the one-call import overloads.
            Application.Repository.ClearChangeTracker();
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }

        return activity;
    }

    /// <summary>
    /// Deletes the rules and mappings a destructive schema refresh invalidated, as the administrator chose on
    /// the refresh review (#1485). Deletion goes through the same audited paths a standalone delete uses
    /// (tombstone snapshot, attribute priority reconciliation), with each delete Activity parented under the
    /// refresh so the history reads as one decision. Mappings named by the plan that belong to a rule the plan
    /// also deletes are skipped: the database cascades them with their rule.
    /// </summary>
    private async Task RemoveSchemaRefreshDependentConfigurationAsync(
        ConnectedSystem connectedSystem,
        SchemaRefreshDependents dependents,
        Activity refreshActivity,
        MetaverseObject? initiatedBy,
        ApiKey? initiatedByApiKey)
    {
        if (!dependents.HasAny)
            return;

        var rules = await GetSyncRulesAsync(connectedSystem.Id, includeDisabledSyncRules: true);
        var rulesById = rules.ToDictionary(rule => rule.Id);
        var ruleIdsBeingDeleted = dependents.InvalidatedSyncRules.Select(entry => entry.SyncRuleId).ToHashSet();

        foreach (var entry in dependents.InvalidatedSyncRules.Where(e => rulesById.ContainsKey(e.SyncRuleId)))
        {
            var rule = rulesById[entry.SyncRuleId];
            // recallContributedValues: false keeps the schema refresh's Apply and Remove behaviour unchanged
            // (#1485): the rule deletes synchronously here, and the removal task's obsoletion pipeline is what
            // withdraws dependent data, recalling contributed values by their surviving system provenance.
            if (initiatedByApiKey != null)
                await DeleteSyncRuleAsync(rule, initiatedByApiKey, entry.Reason, refreshActivity.Id, recallContributedValues: false);
            else
                await DeleteSyncRuleAsync(rule, initiatedBy, entry.Reason, refreshActivity.Id, recallContributedValues: false);
        }

        foreach (var group in dependents.InvalidatedMappings
                     .Where(m => !ruleIdsBeingDeleted.Contains(m.SyncRuleId))
                     .GroupBy(m => m.SyncRuleId)
                     .Where(g => rulesById.ContainsKey(g.Key)))
        {
            var rule = rulesById[group.Key];
            var mappingsById = rule.AttributeFlowRules.ToDictionary(m => m.Id);
            foreach (var mapping in group.Where(e => mappingsById.ContainsKey(e.MappingId)).Select(e => mappingsById[e.MappingId]))
            {
                // The rule navigation gives the delete Activity its context (the rule's name) and the
                // post-delete configuration capture its id.
                mapping.SyncRule ??= rule;
                if (initiatedByApiKey != null)
                    await DeleteSyncRuleMappingAsync(mapping, initiatedByApiKey, refreshActivity.Id);
                else
                    await DeleteSyncRuleMappingAsync(mapping, initiatedBy, refreshActivity.Id);
            }
        }
    }

    /// <summary>
    /// Queues the data-removal half of "Apply and Remove" (#1485): a worker task carrying the pre-refresh ids
    /// of the Object Types and attributes the Connected System no longer reports. Returns null when the refresh
    /// removed neither, because there is then no data to remove and a queued no-op would only confuse the queue.
    /// </summary>
    private async Task<WorkerTaskCreationResult?> QueueSchemaRefreshRemovalTaskAsync(
        ConnectedSystem connectedSystem,
        SchemaRefreshResult previewResult,
        MetaverseObject? initiatedBy,
        ApiKey? initiatedByApiKey)
    {
        var (removedObjectTypeIds, removedAttributeIds) = ResolveRemovedSchemaIds(previewResult);
        if (removedObjectTypeIds.Count == 0 && removedAttributeIds.Count == 0)
            return null;

        var task = initiatedByApiKey != null
            ? SchemaRefreshRemovalWorkerTask.ForApiKey(connectedSystem.Id, removedObjectTypeIds, removedAttributeIds, initiatedByApiKey.Id, initiatedByApiKey.Name)
            : SchemaRefreshRemovalWorkerTask.ForUser(connectedSystem.Id, removedObjectTypeIds, removedAttributeIds,
                initiatedBy?.Id ?? Guid.Empty, initiatedBy?.CachedDisplayName ?? "Unknown");

        return await Application.Tasking.CreateWorkerTaskAsync(task);
    }

    /// <summary>
    /// Resolves what a refresh removed into the ids configuration and data reference, using the pre-refresh
    /// snapshot the merge captured: removed entries are no longer on the merged graph, and the schema rows
    /// themselves are retained on apply (see issue #782), so the pre-refresh ids remain valid to act on.
    /// Attributes of a wholly removed Object Type are deliberately not resolved; their values leave with their
    /// objects through the obsoletion pipeline.
    /// </summary>
    private static (List<int> RemovedObjectTypeIds, List<int> RemovedAttributeIds) ResolveRemovedSchemaIds(SchemaRefreshResult previewResult)
    {
        // The result names a type as the Connector now does; FindPreRefreshType follows a case-only rename back to
        // the snapshot's name (#2051). Removed attribute names are the names JIM held, so they match exactly.
        var removedObjectTypeIds = previewResult.RemovedObjectTypes
            .Select(previewResult.FindPreRefreshType)
            .OfType<SchemaRefreshPreRefreshType>()
            .Select(type => type.Id)
            .ToList();

        var removedAttributeIds = previewResult.RemovedAttributes
            .Select(kvp => (Type: previewResult.FindPreRefreshType(kvp.Key), AttributeNames: kvp.Value.ToHashSet(StringComparer.Ordinal)))
            .Where(entry => entry.Type != null)
            .SelectMany(entry => entry.Type!.Attributes
                .Where(attribute => entry.AttributeNames.Contains(attribute.Name))
                .Select(attribute => attribute.Id))
            .ToList();

        return (removedObjectTypeIds, removedAttributeIds);
    }

    /// <summary>
    /// Counts what the schema refresh decision's "Apply and Remove" option (#1485) would remove, so the
    /// administrator confirms with the numbers in front of them: Connected System Objects per removed Object
    /// Type (each would be marked Obsolete and flow through the standard deprovisioning pipeline) and stored
    /// values per removed attribute (each would be deleted). Uses the preview's pre-refresh snapshot to resolve
    /// ids, exactly as the removal itself does, so the preview and the action can never disagree on scope.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System the refresh was previewed against.</param>
    /// <param name="previewResult">The refresh preview whose removals are being counted.</param>
    public async Task<SchemaRefreshRemovalImpact> ComputeSchemaRefreshRemovalImpactAsync(int connectedSystemId, SchemaRefreshResult previewResult)
    {
        ArgumentNullException.ThrowIfNull(previewResult);

        var impact = new SchemaRefreshRemovalImpact();
        foreach (var type in previewResult.RemovedObjectTypes.Select(previewResult.FindPreRefreshType).OfType<SchemaRefreshPreRefreshType>())
        {
            impact.RemovedObjectTypes.Add(new SchemaRefreshRemovalTypeImpact
            {
                ObjectTypeId = type.Id,
                ObjectTypeName = type.Name,
                ConnectedSystemObjectCount = await Application.Repository.ConnectedSystems.GetLiveConnectedSystemObjectCountOfTypeAsync(connectedSystemId, type.Id)
            });
        }

        foreach (var kvp in previewResult.RemovedAttributes)
        {
            // FindPreRefreshType follows a case-only rename of the type back to the snapshot's name (#2051).
            var type = previewResult.FindPreRefreshType(kvp.Key);
            if (type == null)
                continue;

            var attributeNames = kvp.Value.ToHashSet(StringComparer.Ordinal);
            foreach (var attribute in type.Attributes.Where(attribute => attributeNames.Contains(attribute.Name)))
            {
                impact.RemovedAttributes.Add(new SchemaRefreshRemovalAttributeImpact
                {
                    AttributeId = attribute.Id,
                    AttributeName = attribute.Name,
                    ObjectTypeName = kvp.Key,
                    StoredValueCount = await Application.Repository.ConnectedSystems.GetConnectedSystemAttributeValueCountAsync(connectedSystemId, attribute.Id)
                });
            }
        }

        return impact;
    }

    /// <summary>
    /// Executes a queued schema refresh removal (#1485), on the worker: marks every live Connected System
    /// Object of the removed Object Types Obsolete (they flow through disconnection, attribute recall, grace
    /// periods and Metaverse Deletion Rules on the next synchronisation run), deletes their Pending Exports
    /// exactly as import-detected deletions do, deletes every stored value of the removed attributes, and
    /// records one Run Profile Execution Item per obsoleted object on the task's Activity so the decision's
    /// history names every object it touched.
    /// </summary>
    /// <param name="task">The queued task, carrying the pre-refresh ids to act on and the Activity to report to.</param>
    public async Task<SchemaRefreshRemovalResult> ExecuteSchemaRefreshRemovalAsync(SchemaRefreshRemovalWorkerTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.Activity == null)
            throw new InvalidDataException("ExecuteSchemaRefreshRemovalAsync: the task must carry the Activity it was queued under.");

        const int batchSize = 500;
        var result = new SchemaRefreshRemovalResult();
        var activity = task.Activity;

        // The schema rows of removed Object Types are retained on apply (issue #782), so their names resolve
        // from the persisted system; tolerate their absence rather than fail the whole removal over a label.
        var connectedSystem = await Application.Repository.ConnectedSystems.GetConnectedSystemAsync(task.ConnectedSystemId);
        var typeNamesById = (connectedSystem?.ObjectTypes ?? []).ToDictionary(type => type.Id, type => type.Name);

        var idsByType = new Dictionary<int, List<Guid>>();
        foreach (var objectTypeId in task.RemovedObjectTypeIds)
            idsByType[objectTypeId] = await Application.Repository.ConnectedSystems.GetLiveConnectedSystemObjectIdsOfTypeAsync(task.ConnectedSystemId, objectTypeId);

        activity.ObjectsToProcess = idsByType.Values.Sum(ids => ids.Count);
        activity.ObjectsProcessed = 0;
        await Application.Repository.Activity.UpdateActivityAsync(activity);

        foreach (var (objectTypeId, csoIds) in idsByType)
        {
            var typeName = typeNamesById.GetValueOrDefault(objectTypeId, $"Removed Object Type {objectTypeId}");
            foreach (var batch in csoIds.Chunk(batchSize))
            {
                // Load before flipping the status: the display snapshots have to reflect the object as it was,
                // and the live-of-type query would no longer return it afterwards.
                var csos = await Application.Repository.ConnectedSystems.GetConnectedSystemObjectsByIdsNoTrackingAsync(task.ConnectedSystemId, batch);

                result.ConnectedSystemObjectsObsoleted += await Application.Repository.ConnectedSystems.ObsoleteConnectedSystemObjectsByIdsAsync(batch);
                result.PendingExportsRemoved += await Application.Repository.ConnectedSystems.DeletePendingExportsForConnectedSystemObjectsAsync(batch);

                var executionItems = csos.Select(cso =>
                {
                    var item = new ActivityRunProfileExecutionItem
                    {
                        Id = TimeOrderedIds.New(),
                        ObjectChangeType = ObjectChangeType.Deleted,
                        ConnectedSystemObjectId = cso.Id
                    };
                    item.SnapshotCsoDisplayFields(cso);
                    // The by-ids load does not include the Type navigation; the removed type's name is resolved above.
                    item.ObjectTypeSnapshot = typeName;
                    item.SyncOutcomes.Add(new ActivityRunProfileExecutionItemSyncOutcome
                    {
                        OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.DeletionDetected,
                        TargetEntityId = cso.Id,
                        TargetEntityDescription = cso.Name,
                        DetailMessage = $"Object Type '{typeName}' is no longer reported by the Connected System; marked Obsolete by the schema refresh removal.",
                        Ordinal = 0
                    });
                    item.OutcomeSummary = $"{ActivityRunProfileExecutionItemSyncOutcomeType.DeletionDetected}:1";
                    return item;
                }).ToList();

                await Application.Activities.AddRunProfileExecutionItemsAsync(activity, executionItems);

                activity.ObjectsProcessed += batch.Length;
                await Application.Repository.Activity.UpdateActivityAsync(activity);
            }
        }

        if (task.RemovedAttributeIds.Count > 0)
            result.AttributeValuesRemoved = await Application.Repository.ConnectedSystems.DeleteConnectedSystemAttributeValuesByAttributeIdsAsync(task.ConnectedSystemId, task.RemovedAttributeIds);

        activity.TotalDeleted = result.ConnectedSystemObjectsObsoleted;
        activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SchemaRefreshRemovalCompleted), result.ConnectedSystemObjectsObsoleted, result.PendingExportsRemoved, result.AttributeValuesRemoved);

        Log.Information(
            "ExecuteSchemaRefreshRemovalAsync: Connected System {ConnectedSystemId}: {ObsoletedCount} Connected System Object(s) marked Obsolete across {TypeCount} removed Object Type(s), {PendingExportCount} Pending Export(s) removed, {ValueCount} stored value(s) deleted across {AttributeCount} removed attribute(s).",
            task.ConnectedSystemId, result.ConnectedSystemObjectsObsoleted, task.RemovedObjectTypeIds.Count,
            result.PendingExportsRemoved, result.AttributeValuesRemoved, task.RemovedAttributeIds.Count);

        return result;
    }

    /// <summary>
    /// Disables the rules and mappings a destructive schema refresh invalidated, as the administrator chose on
    /// the refresh review. Deliberately targeted rather than routed through
    /// <see cref="CreateOrUpdateSyncRuleAsync(SyncRule, MetaverseObject?, Activity?, string?, Guid?)"/>: that
    /// path saves a whole rule and applies save-the-world semantics along the way (Simple Mode clears matching
    /// rules, provisioning switches initial passwords off), none of which a disable has asked for. Each change
    /// is audited as a child Activity of the refresh and captured into the rule's configuration history.
    /// </summary>
    private async Task DisableSchemaRefreshDependentsAsync(
        ConnectedSystem connectedSystem,
        SchemaRefreshDependents dependents,
        Activity refreshActivity,
        MetaverseObject? initiatedBy,
        ApiKey? initiatedByApiKey)
    {
        var rules = await GetSyncRulesAsync(connectedSystem.Id, includeDisabledSyncRules: true);
        var rulesById = rules.ToDictionary(rule => rule.Id);

        foreach (var entry in dependents.InvalidatedSyncRules.Where(e => rulesById.ContainsKey(e.SyncRuleId)))
        {
            var rule = rulesById[entry.SyncRuleId];
            rule.Enabled = false;
            rule.DisabledReason = entry.Reason;
            StampUpdated(rule, initiatedBy, initiatedByApiKey);
            await Application.Repository.ConnectedSystems.UpdateSyncRuleAsync(rule);
            await RecordSyncRuleDisableActivityAsync(rule, connectedSystem, refreshActivity, initiatedBy, initiatedByApiKey);
        }

        // Mappings are disabled through the bulk path in one write, then each affected rule's configuration
        // history is captured once, so a refresh disabling a dozen flows records one clean version per rule.
        var mappingsToDisable = new List<SyncRuleMapping>();
        var affectedRules = new List<SyncRule>();
        foreach (var group in dependents.InvalidatedMappings.GroupBy(m => m.SyncRuleId).Where(g => rulesById.ContainsKey(g.Key)))
        {
            var rule = rulesById[group.Key];
            var mappingsById = rule.AttributeFlowRules.ToDictionary(m => m.Id);
            var disabledAny = false;
            foreach (var entry in group.Where(e => mappingsById.ContainsKey(e.MappingId)))
            {
                var mapping = mappingsById[entry.MappingId];
                mapping.Enabled = false;
                mapping.DisabledReason = entry.Reason;
                StampUpdated(mapping, initiatedBy, initiatedByApiKey);
                mappingsToDisable.Add(mapping);
                disabledAny = true;
            }
            if (disabledAny)
                affectedRules.Add(rule);
        }

        if (mappingsToDisable.Count > 0)
        {
            await Application.Repository.ConnectedSystems.UpdateSyncRuleMappingsAsync(mappingsToDisable);
            foreach (var rule in affectedRules)
                await RecordSyncRuleDisableActivityAsync(rule, connectedSystem, refreshActivity, initiatedBy, initiatedByApiKey);
        }

        // Changes queued by the export rules and Attribute Flows just disabled have nothing left to authorise them. The
        // check decides from the database alone, so it runs whatever the plan named.
        await Application.ExportExecution.WithdrawQueuedChangesWithoutAuthorityAsync(connectedSystem.Id, connectedSystem.Name);
    }

    private static void StampUpdated(IAuditable entity, MetaverseObject? initiatedBy, ApiKey? initiatedByApiKey)
    {
        if (initiatedByApiKey != null)
            AuditHelper.SetUpdated(entity, initiatedByApiKey);
        else
            AuditHelper.SetUpdated(entity, initiatedBy);
    }

    /// <summary>
    /// Records one rule's disable (or its mappings' disables) as an audited Update Activity, parented under the
    /// refresh's ImportSchema Activity, and captures the rule's new configuration version.
    /// </summary>
    private async Task RecordSyncRuleDisableActivityAsync(
        SyncRule rule,
        ConnectedSystem connectedSystem,
        Activity refreshActivity,
        MetaverseObject? initiatedBy,
        ApiKey? initiatedByApiKey)
    {
        var activity = new Activity
        {
            TargetName = rule.Name,
            TargetContext = connectedSystem.Name,
            TargetType = ActivityTargetType.SynchronisationRule,
            TargetOperationType = ActivityTargetOperationType.Update,
            ParentActivityId = refreshActivity.Id
        };

        if (initiatedByApiKey != null)
            await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
        else
            await Application.Activities.CreateActivityAsync(activity, initiatedBy);

        await CaptureSyncRuleConfigurationChangeAsync(activity, rule.Id);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Completes a schema import's Activity, downgraded to complete-with-warning when discovery reported
    /// shortfalls, so an import that discovered less than it should have never presents as an unqualified success,
    /// or when the import changed how a selected Object Type is classified (#2049). The one-step import returns the
    /// Connected System rather than the refresh result, so the Activity is how either reaches the REST API and
    /// PowerShell.
    /// </summary>
    private async Task CompleteSchemaImportActivityAsync(Activity activity, SchemaRefreshResult result)
    {
        var warnings = result.DiscoveryWarnings
            .Concat(DescribeObjectTypeClassificationChanges(result))
            .ToList();

        if (warnings.Count > 0)
        {
            activity.WarningMessage = string.Join(Environment.NewLine, warnings);
            await Application.Activities.CompleteActivityWithWarningAsync(activity);
        }
        else
        {
            await Application.Activities.CompleteActivityAsync(activity);
        }
    }

    /// <summary>
    /// The resolution a schema refresh gives an attribute (#2153, decision D2): what the Connector discovered, for an
    /// attribute whose effective type is a date; none for any other type, since a resolution only means something for a
    /// date. An attribute an administrator retyped to a date takes the Connector's statement, which for a non-date
    /// attribute is none, meaning the microsecond.
    /// </summary>
    private static DateTimeResolution? DiscoveredDateTimeResolution(ConnectorSchemaAttribute schemaAttribute, AttributeDataType effectiveType) =>
        effectiveType == AttributeDataType.DateTime && schemaAttribute.Type == AttributeDataType.DateTime
            ? schemaAttribute.DateTimeResolution
            : null;

    /// <summary>
    /// Merges a schema retrieved from a Connected System into that system's object types and attributes, and
    /// reports what changed. Object types and attributes are matched by name so that existing ids survive the
    /// refresh; this is what stops a Synchronisation Rule's mappings from being invalidated by one. Removal of
    /// object types and attributes that the schema no longer offers is reported but not applied here.
    /// </summary>
    /// <remarks>
    /// Shared by both <see cref="ImportConnectedSystemSchemaAsync(ConnectedSystem, MetaverseObject?)"/> and
    /// <see cref="ImportConnectedSystemSchemaAsync(ConnectedSystem, ApiKey)"/>, so the same schema reaches the same
    /// conclusion whichever surface asked for it. They were separate copies of this logic, and the copies had
    /// drifted: only the user-initiated one auto-selected a single newly-discovered object type, so an import run
    /// through the REST API or PowerShell left different configuration behind than the same import run through the
    /// portal. The initiator decides who the Activity is attributed to; it does not decide what a schema means.
    /// </remarks>
    internal static SchemaRefreshResult MergeSchemaIntoConnectedSystem(ConnectedSystem connectedSystem, ConnectorSchema schema)
    {
        // A Connector-defined Attribute that shares a name with one of the system's own could never be told apart from
        // it (#2756); refuse the schema before anything is merged.
        ThrowIfConnectorDefinedAttributeNamesCollide(connectedSystem, schema);

        // Discovery warnings travel on the result so the portal can show them beside what changed; the import's
        // Activity carries the same warnings for the other surfaces.
        var result = new SchemaRefreshResult { Success = true, DiscoveryWarnings = schema.Warnings.ToList() };

        // Snapshot the pre-merge schema before the rebuild below: removed entries drop off the in-memory graph,
        // and dependent detection (#1485) needs their ids to resolve what a removal invalidates.
        result.PreRefreshSchema = (connectedSystem.ObjectTypes ?? []).Select(type => new SchemaRefreshPreRefreshType
        {
            Id = type.Id,
            Name = type.Name,
            Attributes = type.Attributes.Select(attribute => new SchemaRefreshPreRefreshAttribute
            {
                Id = attribute.Id,
                Name = attribute.Name,
                CaseExact = attribute.CaseExact
            }).ToList()
        }).ToList();

        // Credential attributes must never enter JIM's schema as new, manageable attributes.
        FilterCredentialAttributesFromSchema(connectedSystem, schema, result);

        // Merge the new schema with the existing one, preserving IDs for attributes that are referenced by Synchronisation Rules
        // This prevents FK constraint violations when attributes are used in Synchronisation Rule mappings
        schema.ObjectTypes = schema.ObjectTypes.OrderBy(q => q.Name).ToList();

        // Keep track of existing object types for merging and change tracking
        var existingObjectTypes = connectedSystem.ObjectTypes?.ToList() ?? new List<ConnectedSystemObjectType>();

        // Configuration names ignore case (#2051): an Object Type the Connector now reports under a name differing
        // only in case is the one JIM already holds, and keeps its id.
        var existingObjectTypesBySchemaName = PairBySchemaName(schema.ObjectTypes.Select(ot => ot.Name), existingObjectTypes, ot => ot.Name);

        // The Object Types JIM imports entries of: a classification change can only move entries between these (#2049).
        var selectedObjectTypeNames = existingObjectTypes
            .Where(ot => ot.Selected)
            .Select(ot => ot.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        connectedSystem.ObjectTypes = new List<ConnectedSystemObjectType>();

        // Declared reference targets are wired in a second pass after this loop, once every Object Type
        // instance exists in the graph: a reference may point at an Object Type declared after it (#1285).
        var declaredReferenceTargets = new List<(ConnectedSystemObjectTypeAttribute Attribute, string TargetName)>();

        // Track removed object types
        foreach (var removedObjectType in existingObjectTypes.Except(existingObjectTypesBySchemaName.Values))
        {
            result.RemovedObjectTypes.Add(removedObjectType.Name);
        }

        foreach (var schemaObjectType in schema.ObjectTypes)
        {
            schemaObjectType.Attributes = schemaObjectType.Attributes.OrderBy(a => a.Name).ToList();

            // Try to find an existing object type with the same name
            var existingObjectType = existingObjectTypesBySchemaName.GetValueOrDefault(schemaObjectType.Name);

            ConnectedSystemObjectType connectedSystemObjectType;
            if (existingObjectType != null)
            {
                // Update existing object type, preserving its ID and merging attributes
                if (existingObjectType.Name != schemaObjectType.Name)
                {
                    result.RenamedObjectTypes.Add(new SchemaNameChange { OldName = existingObjectType.Name, NewName = schemaObjectType.Name });
                    existingObjectType.Name = schemaObjectType.Name;
                }

                result.UpdatedObjectTypes.Add(schemaObjectType.Name);
                connectedSystemObjectType = existingObjectType;
                var existingAttributes = existingObjectType.Attributes?.ToList() ?? new List<ConnectedSystemObjectTypeAttribute>();
                var existingAttributesBySchemaName = PairBySchemaName(schemaObjectType.Attributes.Select(a => a.Name), existingAttributes, a => a.Name);
                var matchedAttributes = existingAttributesBySchemaName.Values.ToHashSet();

                // Attributes an administrator's selected auxiliary classes contribute are not in the discovered
                // schema for this type, because an RFC 4512 directory attaches an auxiliary class to an entry rather
                // than to the class. They are carried across as the same rows rather than dropped and rebuilt: a new
                // row would hand every Synchronisation Rule mapping that references one a dangling attribute id.
                var contributedAttributes = ContributedAuxiliaryAttributes(existingObjectType, existingAttributes, existingObjectTypes);

                connectedSystemObjectType.Attributes = new List<ConnectedSystemObjectTypeAttribute>();

                // Track removed attributes for this object type
                var removedAttributeNames = existingAttributes
                    .Where(a => !matchedAttributes.Contains(a) && !contributedAttributes.Contains(a))
                    .Select(a => a.Name)
                    .ToList();
                if (removedAttributeNames.Count > 0)
                {
                    result.RemovedAttributes[schemaObjectType.Name] = removedAttributeNames;
                }

                // Track added attributes for this object type
                var addedAttributeNames = new List<string>();
                var renamedAttributes = new List<SchemaNameChange>();

                foreach (var schemaAttribute in schemaObjectType.Attributes)
                {
                    // Try to find existing attribute by name
                    var existingAttribute = existingAttributesBySchemaName.GetValueOrDefault(schemaAttribute.Name);

                    if (existingAttribute != null)
                    {
                        // A case-only rename keeps the row, and so every mapping referring to it, and takes the
                        // Connector's casing (#2051).
                        if (existingAttribute.Name != schemaAttribute.Name)
                        {
                            renamedAttributes.Add(new SchemaNameChange { OldName = existingAttribute.Name, NewName = schemaAttribute.Name });
                            existingAttribute.Name = schemaAttribute.Name;
                        }

                        // Update existing attribute properties but preserve the ID. Definition changes (plurality
                        // and data type) are recorded on the result before being applied: they were applied
                        // silently for years, and a restated definition can invalidate an Attribute Flow mapping
                        // that was validated against the old one, so the administrator must get to see them.
                        existingAttribute.Description = schemaAttribute.Description;

                        // The Boolean rule (#2153): the plurality follows the attribute's effective type, which is
                        // the administrator's where they overrode it, so a Boolean is single-valued whatever the
                        // Connected System declares. A plurality the administrator set is kept, as their type is: a
                        // delimited file discovers every column single-valued, so restating discovery would undo every
                        // multi-valued column on each refresh (#2186).
                        var effectivePlurality = AttributeDataTypeCapabilities.Constrain(
                            existingAttribute.TypeSetByAdministrator ? existingAttribute.Type : schemaAttribute.Type,
                            existingAttribute.PluralitySetByAdministrator ? existingAttribute.AttributePlurality : schemaAttribute.AttributePlurality);
                        if (existingAttribute.AttributePlurality != effectivePlurality)
                        {
                            result.AddChangedAttribute(schemaObjectType.Name, new SchemaAttributeDefinitionChange
                            {
                                AttributeName = existingAttribute.Name,
                                Aspect = SchemaAttributeChangeAspect.Plurality,
                                OldValue = existingAttribute.AttributePlurality.ToString(),
                                NewValue = effectivePlurality.ToString()
                            });
                        }
                        existingAttribute.AttributePlurality = effectivePlurality;

                        // A refresh restates what the Connector discovered and leaves what the administrator
                        // decided, which is why Selected and IsExternalId are absent from this block. A data
                        // type is normally discovered, so it belongs here; one an administrator chose does
                        // not, and overwriting it would silently undo the override. That matters more than it
                        // sounds: the mapping validator runs when a mapping is created rather than
                        // continuously, so a Synchronisation Rule validated against the chosen type would go
                        // on running against the reverted one, and the Attribute Flow, which switches on the
                        // source type, would write the value into the wrong column of the Metaverse Object.
                        // It would also sidestep the rule that an override is refused once values exist (#1354).
                        if (!existingAttribute.TypeSetByAdministrator)
                        {
                            if (existingAttribute.Type != schemaAttribute.Type)
                            {
                                result.AddChangedAttribute(schemaObjectType.Name, new SchemaAttributeDefinitionChange
                                {
                                    AttributeName = existingAttribute.Name,
                                    Aspect = SchemaAttributeChangeAspect.DataType,
                                    OldValue = existingAttribute.Type.ToString(),
                                    NewValue = schemaAttribute.Type.ToString()
                                });
                            }
                            existingAttribute.Type = schemaAttribute.Type;
                        }

                        // The case-exact declaration follows the same rule as the data type: discovered unless an
                        // administrator decided it, and a refresh never overrules the administrator (#2051).
                        if (!existingAttribute.CaseExactSetByAdministrator)
                            existingAttribute.CaseExact = schemaAttribute.CaseExact;

                        // So does a date's resolution (#2153, D2): discovered, unless an administrator chose it.
                        if (!existingAttribute.DateTimeResolutionSetByAdministrator)
                            existingAttribute.DateTimeResolution = DiscoveredDateTimeResolution(schemaAttribute, existingAttribute.Type);

                        existingAttribute.ClassName = schemaAttribute.ClassName;

                        // A tighter writability is a definition change (#2755): an export Attribute Flow validated
                        // against a writable attribute may no longer be able to write it, and when the Connector
                        // declared it read-only of its own accord the Connected System would still accept the write,
                        // so nothing but this report stops the flow. A looser one breaks no mapping.
                        if (existingAttribute.Writability != schemaAttribute.Writability &&
                            existingAttribute.Writability.MostRestrictive(schemaAttribute.Writability) == schemaAttribute.Writability)
                        {
                            result.AddChangedAttribute(schemaObjectType.Name, new SchemaAttributeDefinitionChange
                            {
                                AttributeName = existingAttribute.Name,
                                Aspect = SchemaAttributeChangeAspect.Writability,
                                OldValue = existingAttribute.Writability.ToString(),
                                NewValue = schemaAttribute.Writability.ToString()
                            });
                        }
                        existingAttribute.Writability = schemaAttribute.Writability;
                        existingAttribute.Required = schemaAttribute.Required;

                        // Connector-owned, so a refresh restates it.
                        existingAttribute.IsOperational = schemaAttribute.IsOperational;
                        existingAttribute.IsConnectorDefined = schemaAttribute.IsConnectorDefined;
                        existingAttribute.SourceAttributeName = schemaAttribute.SourceAttributeName;
                        connectedSystemObjectType.Attributes.Add(existingAttribute);
                    }
                    else
                    {
                        // Add new attribute
                        addedAttributeNames.Add(schemaAttribute.Name);
                        connectedSystemObjectType.Attributes.Add(new ConnectedSystemObjectTypeAttribute
                        {
                            Name = schemaAttribute.Name,
                            Description = schemaAttribute.Description,
                            AttributePlurality = AttributeDataTypeCapabilities.Constrain(schemaAttribute.Type, schemaAttribute.AttributePlurality),
                            Type = schemaAttribute.Type,
                            ClassName = schemaAttribute.ClassName,
                            Writability = schemaAttribute.Writability,
                            Required = schemaAttribute.Required,
                            CaseExact = schemaAttribute.CaseExact,
                            DateTimeResolution = DiscoveredDateTimeResolution(schemaAttribute, schemaAttribute.Type),
                            IsOperational = schemaAttribute.IsOperational,
                            IsConnectorDefined = schemaAttribute.IsConnectorDefined,
                            SourceAttributeName = schemaAttribute.SourceAttributeName
                        });
                    }
                }

                // Put the auxiliary contributions back, as the rows they already were. A directory that has since
                // declared one of them on the structural class itself wins: that attribute is now native, and the
                // discovery pass above has already carried its row across.
                foreach (var contributedAttribute in contributedAttributes.Where(a => !matchedAttributes.Contains(a)))
                {
                    // The capability rule reaches carried rows too (#2153): a Boolean is single-valued.
                    var contributedPlurality = AttributeDataTypeCapabilities.Constrain(contributedAttribute.Type, contributedAttribute.AttributePlurality);
                    if (contributedAttribute.AttributePlurality != contributedPlurality)
                    {
                        result.AddChangedAttribute(schemaObjectType.Name, new SchemaAttributeDefinitionChange
                        {
                            AttributeName = contributedAttribute.Name,
                            Aspect = SchemaAttributeChangeAspect.Plurality,
                            OldValue = contributedAttribute.AttributePlurality.ToString(),
                            NewValue = contributedPlurality.ToString()
                        });
                        contributedAttribute.AttributePlurality = contributedPlurality;
                    }
                    connectedSystemObjectType.Attributes.Add(contributedAttribute);
                }

                if (addedAttributeNames.Count > 0)
                {
                    result.AddedAttributes[schemaObjectType.Name] = addedAttributeNames;
                }

                if (renamedAttributes.Count > 0)
                {
                    result.RenamedAttributes[schemaObjectType.Name] = renamedAttributes;
                }
            }
            else
            {
                // Create new object type
                result.AddedObjectTypes.Add(schemaObjectType.Name);
                connectedSystemObjectType = new ConnectedSystemObjectType
                {
                    Name = schemaObjectType.Name,
                    Attributes = schemaObjectType.Attributes.Select(a => new ConnectedSystemObjectTypeAttribute
                    {
                        Name = a.Name,
                        Description = a.Description,
                        AttributePlurality = AttributeDataTypeCapabilities.Constrain(a.Type, a.AttributePlurality),
                        Type = a.Type,
                        ClassName = a.ClassName,
                        Writability = a.Writability,
                        Required = a.Required,
                        CaseExact = a.CaseExact,
                        DateTimeResolution = DiscoveredDateTimeResolution(a, a.Type),
                        IsOperational = a.IsOperational,
                        IsConnectorDefined = a.IsConnectorDefined,
                        SourceAttributeName = a.SourceAttributeName
                    }).ToList()
                };

                // All attributes in a new object type are considered "added"
                result.AddedAttributes[schemaObjectType.Name] = schemaObjectType.Attributes.Select(a => a.Name).ToList();
            }

            // Restate the declared reference target (connector-stated, like Writability): cleared here so a
            // withdrawn declaration cannot leave a stale target behind, and re-wired in the second pass below
            // when the schema still declares one (#1285).
            foreach (var schemaAttribute in schemaObjectType.Attributes)
            {
                var mergedAttribute = connectedSystemObjectType.Attributes.FirstOrDefault(a => a.Name == schemaAttribute.Name);
                if (mergedAttribute == null)
                    continue;

                mergedAttribute.ReferencedObjectType = null;
                mergedAttribute.ReferencedObjectTypeId = null;
                if (!string.IsNullOrWhiteSpace(schemaAttribute.ReferencesObjectTypeName))
                    declaredReferenceTargets.Add((mergedAttribute, schemaAttribute.ReferencesObjectTypeName.Trim()));
            }

            // A selected Object Type's classification decides which Object Type an entry carrying more than one
            // resolves to, so a change to it is recorded before the tags are replaced (#2049). Unselected and new
            // types hold no imported entries, so nothing can move.
            (List<string> ClassKinds, List<string> SuperiorClasses)? classificationBefore = existingObjectType is { Selected: true }
                ? (TagValues(existingObjectType, ObjectTypeTags.Keys.ClassKind), TagValues(existingObjectType, ObjectTypeTags.Keys.SuperiorClass))
                : null;

            var classificationUpdated = MergeObjectTypeTags(connectedSystemObjectType, schemaObjectType);

            if (classificationBefore is { } before)
                RecordObjectTypeClassificationChanges(result, connectedSystemObjectType, before.ClassKinds, before.SuperiorClasses, selectedObjectTypeNames);

            // Any other classification difference on a type JIM already holds is still worth applying: the selection
            // preview reads the stored classification, so a refresh carrying only this must not be discarded as up to
            // date (#2049).
            if (existingObjectType != null && classificationUpdated && !result.ChangedObjectTypeClassifications.ContainsKey(connectedSystemObjectType.Name))
                result.ObjectTypesWithClassificationUpdates.Add(connectedSystemObjectType.Name);

            ApplyConnectorRequiredSelections(connectedSystemObjectType, schemaObjectType, result);

            // if there's an External Id attribute recommendation from the connector, use that. otherwise the user will have to pick one.
            // External ID attributes are automatically selected and locked to ensure the system always has the required anchor attributes.
            var attribute = connectedSystemObjectType.Attributes.SingleOrDefault(a => schemaObjectType.RecommendedExternalIdAttribute != null && a.Name == schemaObjectType.RecommendedExternalIdAttribute.Name);
            if (attribute != null)
            {
                attribute.IsExternalId = true;
                attribute.Selected = true;
                attribute.SelectionLocked = true;
            }

            // if the connector supports it (requires it), take the secondary external id from the schema and mark the attribute as such
            // Secondary External ID attributes are also automatically selected and locked.
            if (connectedSystem.ConnectorDefinition.SupportsSecondaryExternalId && schemaObjectType.RecommendedSecondaryExternalIdAttribute != null)
            {
                var secondaryExternalIdAttribute = connectedSystemObjectType.Attributes.SingleOrDefault(a => a.Name == schemaObjectType.RecommendedSecondaryExternalIdAttribute.Name);
                if (secondaryExternalIdAttribute != null)
                {
                    secondaryExternalIdAttribute.IsSecondaryExternalId = true;
                    secondaryExternalIdAttribute.Selected = true;
                    secondaryExternalIdAttribute.SelectionLocked = true;
                }
                else
                    Log.Error($"Recommended Secondary External Id attribute '{schemaObjectType.RecommendedSecondaryExternalIdAttribute.Name}' was not found in the objects list of attributes!");
            }

            connectedSystem.ObjectTypes.Add(connectedSystemObjectType);
        }

        // Second pass: wire each declared reference target to the merged Object Type instance it names. The
        // navigation carries the link because a brand-new target has no id until it is saved; EF assigns the
        // foreign key from the navigation for those, and the id is set directly where one already exists.
        // Case-insensitive to match the SQL Connector's own name handling. A declared target the schema does
        // not contain is a connector defect: reported as a discovery warning, never wired (#1285).
        foreach (var (attribute, targetName) in declaredReferenceTargets)
        {
            var target = connectedSystem.ObjectTypes.FirstOrDefault(ot => ot.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase));
            if (target == null)
            {
                result.DiscoveryWarnings.Add(
                    $"Attribute '{attribute.Name}' declares reference target Object Type '{targetName}', which the schema does not contain. The target was not recorded.");
                continue;
            }

            attribute.ReferencedObjectType = target;
            attribute.ReferencedObjectTypeId = target.Id > 0 ? target.Id : null;
        }

        // Bring the auxiliary classes an administrator selected onto the structural types that extend them. This
        // runs after every type has been rebuilt, because an extension names another object type and that type may
        // not have been reached yet while the loop above was running.
        ApplyAuxiliaryClassSelections(connectedSystem, result);

        // Any credential attribute that survived the merge is one that was already persisted; force it into a
        // state where JIM neither manages it nor lets an administrator turn it back on.
        QuarantineCredentialAttributes(connectedSystem);

        // Set totals
        result.TotalObjectTypes = connectedSystem.ObjectTypes.Count;
        result.TotalAttributes = connectedSystem.ObjectTypes.Sum(ot => ot.Attributes?.Count ?? 0);

        // If the schema yielded exactly one, newly-discovered object type, auto-select it so the admin lands
        // straight on attribute selection. Gated on "newly added" so a refresh never re-selects a type the
        // admin previously deselected.
        if (connectedSystem.ObjectTypes.Count == 1 && result.AddedObjectTypes.Count == 1)
            connectedSystem.ObjectTypes[0].Selected = true;

        return result;
    }

    /// <summary>
    /// Pairs each name a Connector reported with the stored Object Type or attribute it continues. Configuration names
    /// ignore case (#2051), so a name differing only in case continues the stored one, but exact matches are paired
    /// first: a Connected System whose own names are case-exact can hold two that differ only in case, and each keeps
    /// its own row. A case-insensitive match is only taken when it is unambiguous, one unpaired stored name for one
    /// unpaired reported name; anything else would be a guess, and is left as a removal and an addition.
    /// </summary>
    /// <returns>The stored item each paired reported name continues, keyed by the reported name.</returns>
    internal static Dictionary<string, T> PairBySchemaName<T>(IEnumerable<string> reportedNames, IReadOnlyCollection<T> existing, Func<T, string> nameOf)
        where T : class
    {
        var reported = reportedNames.Distinct(StringComparer.Ordinal).ToList();
        var pairs = new Dictionary<string, T>(StringComparer.Ordinal);
        var paired = new HashSet<T>(ReferenceEqualityComparer.Instance);

        foreach (var name in reported)
        {
            var exact = existing.FirstOrDefault(item => !paired.Contains(item) && string.Equals(nameOf(item), name, StringComparison.Ordinal));
            if (exact == null)
                continue;

            pairs[name] = exact;
            paired.Add(exact);
        }

        var unpairedReported = reported.Where(name => !pairs.ContainsKey(name)).ToList();
        foreach (var name in unpairedReported)
        {
            var candidates = existing
                .Where(item => !paired.Contains(item) && string.Equals(nameOf(item), name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var rivals = unpairedReported.Count(other => string.Equals(other, name, StringComparison.OrdinalIgnoreCase));
            if (candidates.Count != 1 || rivals != 1)
                continue;

            pairs[name] = candidates[0];
            paired.Add(candidates[0]);
        }

        return pairs;
    }

    /// <summary>
    /// The attributes on a persisted Object Type that got there by an administrator selecting an auxiliary class,
    /// rather than by the Connector discovering them.
    /// </summary>
    /// <remarks>
    /// Recognised by the attribute's <c>ClassName</c> naming a currently-selected auxiliary type: discovery stamps
    /// every attribute with the class its Object Type was built from, so nothing native ever carries another class's
    /// name. Selections pointing at a type this refresh removed contribute nothing, which is the documented
    /// data-loss semantic of a refresh and is reported by the merge that follows.
    /// </remarks>
    private static List<ConnectedSystemObjectTypeAttribute> ContributedAuxiliaryAttributes(
        ConnectedSystemObjectType existingObjectType,
        List<ConnectedSystemObjectTypeAttribute> existingAttributes,
        List<ConnectedSystemObjectType> existingObjectTypes)
    {
        if (existingObjectType.Extensions.Count == 0)
            return [];

        var contributingClassNames = existingObjectType.Extensions
            .Select(extension => existingObjectTypes.FirstOrDefault(ot => ot.Id == extension.ExtensionObjectTypeId)?.Name)
            .Where(name => name != null)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)!;

        return existingAttributes
            .Where(attribute => attribute.ClassName != null && contributingClassNames.Contains(attribute.ClassName))
            .ToList();
    }

    /// <summary>
    /// Merges the auxiliary classes an administrator selected onto the structural Object Types that extend them, and
    /// folds what changed into the refresh result so the portal reports it beside everything else that changed.
    /// </summary>
    private static void ApplyAuxiliaryClassSelections(ConnectedSystem connectedSystem, SchemaRefreshResult result)
    {
        var merge = AuxiliaryClassAttributeMerger.Merge(connectedSystem);

        foreach (var (objectTypeName, attributeNames) in merge.AddedAttributes)
            result.AddedAttributes[objectTypeName] = result.AddedAttributes.TryGetValue(objectTypeName, out var added)
                ? added.Union(attributeNames).ToList()
                : attributeNames;

        foreach (var (objectTypeName, attributeNames) in merge.RemovedAttributes)
            result.RemovedAttributes[objectTypeName] = result.RemovedAttributes.TryGetValue(objectTypeName, out var removed)
                ? removed.Union(attributeNames).ToList()
                : attributeNames;

        // An auxiliary class the directory no longer publishes takes its selection with it. Say so on the refresh
        // rather than letting an administrator discover it as attributes that quietly stopped being there.
        result.DiscoveryWarnings.AddRange(merge.UnresolvedExtensions);
    }

    /// <summary>
    /// Applies the classification a Connector reported for an Object Type (structural, auxiliary, internal, and
    /// whatever else it defines) to the persisted Object Type.
    /// </summary>
    /// <remarks>
    /// Tags are connector-owned, so what the Connector reports now is the complete classification for this type:
    /// the persisted set is replaced rather than added to, which is what makes a reclassification at the Connected
    /// System (or a Connector that stops classifying) show up instead of accumulating contradictory tags. Rows whose
    /// key and value are unchanged are reused so that a refresh does not churn the table, and repeated tags are
    /// collapsed because the persisted tags are uniquely indexed per object type, key and value.
    /// </remarks>
    /// <returns>Whether the classification differs from the one held before.</returns>
    private static bool MergeObjectTypeTags(ConnectedSystemObjectType connectedSystemObjectType, ConnectorSchemaObjectType schemaObjectType)
    {
        var existingTagsByClassification = connectedSystemObjectType.Tags
            .GroupBy(t => (t.Key, t.Value))
            .ToDictionary(g => g.Key, g => g.First());

        var reported = schemaObjectType.Tags
            .Select(t => (t.Key, t.Value))
            .Distinct()
            .ToList();

        connectedSystemObjectType.Tags = reported
            .Select(classification => existingTagsByClassification.TryGetValue(classification, out var existingTag)
                ? existingTag
                : new ConnectedSystemObjectTypeTag { Key = classification.Key, Value = classification.Value })
            .ToList();

        return !reported.ToHashSet().SetEquals(existingTagsByClassification.Keys);
    }

    /// <summary>
    /// The distinct values an Object Type carries under one classification key, sorted so that a comparison and a
    /// report do not depend on the order the Connector listed them in.
    /// </summary>
    private static List<string> TagValues(ConnectedSystemObjectType objectType, string key)
    {
        return objectType.Tags
            .Where(tag => tag.Key == key)
            .Select(tag => tag.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Records what a refresh changed about how the Connected System classifies a selected Object Type, where that
    /// can change which Object Type existing entries resolve to at the next import (#2049): a structural class takes
    /// entries from an auxiliary one, and the more specific of two structural classes takes the entries carrying
    /// both.
    /// </summary>
    /// <remarks>
    /// A class kind change is recorded when the class becomes auxiliary or stops being one. An inheritance change is recorded only when a class gained or lost
    /// names another selected Object Type, because only then can it move entries between two types JIM imports. That
    /// restriction also stops the first refresh after JIM began recording inheritance from flagging every type at
    /// once, since each type gains its whole chain then (see <see cref="ObjectTypeTags.Keys.SuperiorClass"/>).
    /// </remarks>
    private static void RecordObjectTypeClassificationChanges(
        SchemaRefreshResult result,
        ConnectedSystemObjectType objectType,
        List<string> classKindsBefore,
        List<string> superiorClassesBefore,
        HashSet<string> selectedObjectTypeNames)
    {
        // Only whether a class is auxiliary decides resolution (a structural class takes entries from an auxiliary one),
        // so a type gaining its first class kind, or moving between structural and abstract, cannot move entries.
        var classKindsAfter = TagValues(objectType, ObjectTypeTags.Keys.ClassKind);
        if (IsAuxiliaryClassKind(classKindsBefore) != IsAuxiliaryClassKind(classKindsAfter))
        {
            result.AddChangedClassification(objectType.Name, new SchemaObjectTypeClassificationChange
            {
                Aspect = SchemaObjectTypeClassificationAspect.ClassKind,
                OldValues = classKindsBefore,
                NewValues = classKindsAfter
            });
        }

        var superiorClassesAfter = TagValues(objectType, ObjectTypeTags.Keys.SuperiorClass);
        var gainedOrLost = superiorClassesBefore.ToHashSet(StringComparer.OrdinalIgnoreCase);
        gainedOrLost.SymmetricExceptWith(superiorClassesAfter);
        var namesAnotherSelectedType = gainedOrLost.Any(className =>
            selectedObjectTypeNames.Contains(className) &&
            !string.Equals(className, objectType.Name, StringComparison.OrdinalIgnoreCase));

        if (namesAnotherSelectedType)
        {
            result.AddChangedClassification(objectType.Name, new SchemaObjectTypeClassificationChange
            {
                Aspect = SchemaObjectTypeClassificationAspect.Inheritance,
                OldValues = superiorClassesBefore,
                NewValues = superiorClassesAfter
            });
        }
    }

    private static bool IsAuxiliaryClassKind(List<string> classKinds) =>
        classKinds.Contains(ObjectTypeTags.Values.ClassKindAuxiliary, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The lines a schema import's Activity carries for the Object Type classification changes it applied: one per
    /// change, then what that means for the next import. Empty when there were none.
    /// </summary>
    private static List<string> DescribeObjectTypeClassificationChanges(SchemaRefreshResult result)
    {
        if (!result.HasObjectTypeClassificationChanges)
            return [];

        var lines = result.ChangedObjectTypeClassifications
            .SelectMany(entry => entry.Value.Select(change => DescribeObjectTypeClassificationChange(entry.Key, change)))
            .ToList();

        lines.Add("These classification changes can change which Object Type existing entries resolve to. " +
                  "By default, each object that would change Object Type is refused at the next import, reported as an Object Type Changed error and kept as it is; " +
                  "to carry the change out, run a Full Import Run Profile with Allow Object Type Changes enabled.");
        return lines;
    }

    private static string DescribeObjectTypeClassificationChange(string objectTypeName, SchemaObjectTypeClassificationChange change)
    {
        var aspect = change.Aspect == SchemaObjectTypeClassificationAspect.ClassKind ? "class kind" : "inherited classes";
        return $"Object Type '{objectTypeName}': {aspect} changed from {DescribeClassificationValues(change.OldValues)} to {DescribeClassificationValues(change.NewValues)}.";
    }

    private static string DescribeClassificationValues(List<string> values) => values.Count == 0 ? "none" : string.Join(", ", values);

    /// <summary>
    /// Refuses a schema in which a Connector-defined Attribute has the same name, ignoring case, as one of the Connected
    /// System's own attributes on the same Object Type (#2756). The two could never be told apart: a Synchronisation Rule,
    /// an import and the portal all find an attribute by its name. Connectors avoid this by naming theirs as the
    /// capability followed by the property, in words the system's own naming grammar cannot produce; this is the guard
    /// behind that rule, so a Connector that breaks it fails loudly rather than shadowing a real attribute.
    /// </summary>
    private static void ThrowIfConnectorDefinedAttributeNamesCollide(ConnectedSystem connectedSystem, ConnectorSchema schema)
    {
        var collision = schema.ObjectTypes
            .Select(objectType => (ObjectType: objectType, Attribute: FindConnectorDefinedNameCollision(objectType)))
            .FirstOrDefault(candidate => candidate.Attribute != null);
        if (collision.Attribute == null)
            return;

        MessageArgument connectorName = connectedSystem.ConnectorDefinition?.Name is { } definitionName
            ? definitionName
            : Msg.Create(nameof(CsText.ConnectorFallbackName));
        throw LocalisedExceptions.InvalidOperation(Msg.Create(nameof(CsText.ConnectorDefinedAttributeNameCollision),
            connectorName, collision.Attribute.Name, collision.ObjectType.Name, connectedSystem.Name));
    }

    private static ConnectorSchemaAttribute? FindConnectorDefinedNameCollision(ConnectorSchemaObjectType objectType)
    {
        var systemAttributeNames = objectType.Attributes
            .Where(attribute => !attribute.IsConnectorDefined)
            .Select(attribute => attribute.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return objectType.Attributes.FirstOrDefault(attribute => attribute.IsConnectorDefined && systemAttributeNames.Contains(attribute.Name));
    }

    /// <summary>
    /// Strips credential attributes out of an incoming Connected System schema so they can never be added to JIM
    /// as new, manageable attributes, and discards any Connector recommendation that would make one an External Id
    /// or Secondary External Id (the merge force-selects and locks whatever is recommended). Blocked names are
    /// recorded on the result so the outcome is reported to the administrator rather than being silent.
    /// </summary>
    /// <remarks>
    /// A credential attribute that is <b>already persisted</b> is deliberately left in the incoming schema. The
    /// merge that follows derives removed attributes from <c>existing.Except(incoming)</c> and rebuilds each object
    /// type's attribute collection, so filtering a persisted attribute out would orphan its row: EF turns that into
    /// a DELETE, which is a foreign-key violation at save time when a Synchronisation Rule Mapping references the
    /// attribute, and it would report a bogus "attribute removed" to the administrator when the Connected System
    /// still has it. Preserved attributes are instead forced into a safe state by
    /// <see cref="QuarantineCredentialAttributes"/> once the merge has run.
    /// </remarks>
    /// <param name="connectedSystem">The Connected System being refreshed, whose persisted object types decide what must be preserved.</param>
    /// <param name="schema">The schema just retrieved from the Connected System. Modified in place.</param>
    /// <param name="result">The schema refresh result to record blocked attributes on.</param>
    internal static void FilterCredentialAttributesFromSchema(ConnectedSystem connectedSystem, ConnectorSchema schema, SchemaRefreshResult result)
    {
        foreach (var schemaObjectType in schema.ObjectTypes)
        {
            var recommendedExternalId = schemaObjectType.RecommendedExternalIdAttribute;
            if (recommendedExternalId != null && CredentialAttributes.IsCredentialAttribute(recommendedExternalId.Name))
            {
                Log.Warning("Connected System {ConnectedSystem} recommended credential attribute {Attribute} as the External Id for object type {ObjectType}. The recommendation has been discarded; a credential attribute can never be an anchor.",
                    LogSanitiser.Sanitise(connectedSystem.Name), LogSanitiser.Sanitise(recommendedExternalId.Name), LogSanitiser.Sanitise(schemaObjectType.Name));
                schemaObjectType.RecommendedExternalIdAttribute = null!;
            }

            var recommendedSecondaryExternalId = schemaObjectType.RecommendedSecondaryExternalIdAttribute;
            if (recommendedSecondaryExternalId != null && CredentialAttributes.IsCredentialAttribute(recommendedSecondaryExternalId.Name))
            {
                Log.Warning("Connected System {ConnectedSystem} recommended credential attribute {Attribute} as the Secondary External Id for object type {ObjectType}. The recommendation has been discarded; a credential attribute can never be an anchor.",
                    LogSanitiser.Sanitise(connectedSystem.Name), LogSanitiser.Sanitise(recommendedSecondaryExternalId.Name), LogSanitiser.Sanitise(schemaObjectType.Name));
                schemaObjectType.RecommendedSecondaryExternalIdAttribute = null;
            }

            var deniedAttributes = schemaObjectType.Attributes.Where(a => CredentialAttributes.IsCredentialAttribute(a.Name)).ToList();
            if (deniedAttributes.Count == 0)
                continue;

            // Persisted attributes stay in the incoming schema so the merge matches and preserves them; everything
            // else is dropped before it can be added.
            // Names ignore case (#2051), so a persisted attribute the Connector now reports in another case is still
            // persisted, and is preserved for the merge to pair rather than dropped and reported as removed.
            var persistedAttributeNames = connectedSystem.ObjectTypes?
                .FirstOrDefault(ot => string.Equals(ot.Name, schemaObjectType.Name, StringComparison.OrdinalIgnoreCase))?
                .Attributes.Select(a => a.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];

            foreach (var deniedAttribute in deniedAttributes.Where(a => !persistedAttributeNames.Contains(a.Name)))
                schemaObjectType.Attributes.Remove(deniedAttribute);

            result.BlockedCredentialAttributes[schemaObjectType.Name] = deniedAttributes
                .Select(a => a.Name)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (result.BlockedCredentialAttributeCount > 0)
            Log.Information("Blocked {Count} credential attribute(s) while importing the schema for Connected System {ConnectedSystem}. Passwords are handled by JIM's dedicated password channel, not Attribute Flow.",
                result.BlockedCredentialAttributeCount, LogSanitiser.Sanitise(connectedSystem.Name));
    }

    /// <summary>
    /// Selects and locks every attribute the Connector declares it cannot work without (#2404), as the External ID is,
    /// and releases the lock on any it no longer declares, leaving that attribute's selection to the administrator. The
    /// lock is the Connector's to give, so it is restated on every merge; the External ID and credential rules run
    /// afterwards and lock what they own again. An existing attribute this newly selects or locks is reported, so a
    /// refresh carrying only that is offered for applying rather than discarded as up to date.
    /// </summary>
    private static void ApplyConnectorRequiredSelections(
        ConnectedSystemObjectType connectedSystemObjectType,
        ConnectorSchemaObjectType schemaObjectType,
        SchemaRefreshResult result)
    {
        var additions = result.AddedAttributes.GetValueOrDefault(schemaObjectType.Name) ?? [];
        var mergedAttributesByName = connectedSystemObjectType.Attributes
            .GroupBy(a => a.Name)
            .ToDictionary(g => g.Key, g => g.First());

        foreach (var (schemaAttribute, mergedAttribute) in schemaObjectType.Attributes
                     .Where(a => mergedAttributesByName.ContainsKey(a.Name))
                     .Select(a => (a, mergedAttributesByName[a.Name])))
        {
            if (!schemaAttribute.AlwaysImported)
            {
                mergedAttribute.SelectionLocked = false;
                continue;
            }

            var changed = !mergedAttribute.Selected || !mergedAttribute.SelectionLocked;
            mergedAttribute.Selected = true;
            mergedAttribute.SelectionLocked = true;

            if (changed && !additions.Contains(schemaAttribute.Name))
            {
                if (!result.AttributesSelectedByConnector.TryGetValue(schemaObjectType.Name, out var selected))
                {
                    selected = [];
                    result.AttributesSelectedByConnector[schemaObjectType.Name] = selected;
                }
                selected.Add(schemaAttribute.Name);
            }
        }
    }

    /// <summary>
    /// Forces every credential attribute still present on a Connected System into a state JIM will not act on:
    /// deselected, selection locked, and not an anchor. Runs after the schema merge, so it covers attributes that
    /// were persisted before credential attributes were denied.
    /// </summary>
    /// <param name="connectedSystem">The Connected System whose merged schema should be quarantined.</param>
    internal static void QuarantineCredentialAttributes(ConnectedSystem connectedSystem)
    {
        if (connectedSystem.ObjectTypes == null)
            return;

        foreach (var objectType in connectedSystem.ObjectTypes)
        {
            foreach (var attribute in objectType.Attributes.Where(a => CredentialAttributes.IsCredentialAttribute(a.Name)))
            {
                var wasManaged = attribute.Selected || attribute.IsExternalId || attribute.IsSecondaryExternalId;

                attribute.Selected = false;
                attribute.SelectionLocked = true;
                attribute.IsExternalId = false;
                attribute.IsSecondaryExternalId = false;

                if (wasManaged)
                    Log.Warning("Credential attribute {Attribute} on object type {ObjectType} in Connected System {ConnectedSystem} was managed by JIM. It has been deselected and locked. Remove any Attribute Flow that references it; passwords are handled by JIM's dedicated password channel instead.",
                        LogSanitiser.Sanitise(attribute.Name), LogSanitiser.Sanitise(objectType.Name), LogSanitiser.Sanitise(connectedSystem.Name));
            }
        }
    }

    /// <summary>
    /// Reads the Connected System's password policy, where the Connector can, and records it against the system.
    /// <para>
    /// Enrichment, not a prerequisite: a schema import must never fail because a policy could not be read. Any
    /// Connector fault is logged and discovery is skipped, leaving whatever was previously discovered in place
    /// rather than discarding it on the strength of one bad read.
    /// </para>
    /// </summary>
    private static async Task DiscoverPasswordPolicyAsync(IConnector connector, ConnectedSystem connectedSystem, SchemaRefreshResult result)
    {
        if (connector is not IConnectorPasswordPolicyDiscovery policyConnector)
            return;

        ConnectedSystemPasswordPolicy? discovered;
        try
        {
            discovered = await policyConnector.GetPasswordPolicyAsync(connectedSystem.SettingValues, Log.Logger);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Deliberately broad, with the cancellation exclusion the fallback-dispatcher rule requires: this is
            // optional enrichment degrading to "no policy discovered", and no Connector fault justifies failing an
            // otherwise successful schema import. A cancelled run must still propagate.
            Log.Warning(ex, "DiscoverPasswordPolicyAsync: Could not read the password policy for Connected System {ConnectedSystemId}. The schema import continues without it.",
                connectedSystem.Id);
            return;
        }

        if (discovered == null)
        {
            Log.Debug("DiscoverPasswordPolicyAsync: Connected System {ConnectedSystemId} exposed no password policy.", connectedSystem.Id);
            return;
        }

        // A row with no constraints is kept for its outcome (why nothing was read), but is not a discovery: the
        // refresh result tells the administrator whether JIM now knows the target's rules, and it does not.
        result.PasswordPolicyDiscovered = discovered.HasAnyDiscoveredConstraint;

        // Update the existing row in place where there is one. Replacing the navigation with a fresh object would
        // leave it with no id, which the persistence path reads as an insert, and the one-to-one unique index then
        // rejects the save.
        if (connectedSystem.PasswordPolicy == null)
        {
            connectedSystem.PasswordPolicy = discovered;
            return;
        }

        var existing = connectedSystem.PasswordPolicy;
        existing.Discovered = discovered.Discovered;
        existing.MinimumLength = discovered.MinimumLength;
        existing.ComplexityRequired = discovered.ComplexityRequired;
        existing.RequiredCharacterClassCount = discovered.RequiredCharacterClassCount;
        existing.RecognisedCharacterClasses = discovered.RecognisedCharacterClasses;
        existing.PasswordHistoryLength = discovered.PasswordHistoryLength;
        existing.MaximumPasswordAge = discovered.MaximumPasswordAge;
        existing.MinimumPasswordAge = discovered.MinimumPasswordAge;
        existing.PolicyOverrideSignal = discovered.PolicyOverrideSignal;
        existing.FurtherChecksApply = discovered.FurtherChecksApply;
        existing.DiscoveryOutcome = discovered.DiscoveryOutcome;
        // ConnectedSystemPasswordPolicyDiscoveryTests holds this block to every settable property of the model.
    }
    #endregion

    #region Connected System Password Channel
    /// <summary>
    /// Checks whether this Connected System's password channel is likely to work, without setting a password on
    /// anything.
    /// <para>
    /// Deliberately not recorded as an Activity. Activities exist to account for changes, and this changes nothing
    /// in JIM or in the Connected System; it reads. Recording every diagnostic read would bury the changes that
    /// Activities are there to make findable.
    /// </para>
    /// <para>
    /// The result is returned rather than stored, and is meant to be read now. A target's reachability, its
    /// permissions and its policy all change without JIM being told, so a preflight kept on file would go on
    /// reassuring an administrator long after it stopped being true.
    /// </para>
    /// </summary>
    /// <exception cref="NotSupportedException">Thrown when the Connector cannot manage passwords at all.</exception>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public async Task<PasswordPreflightResult> RunPasswordPreflightAsync(ConnectedSystem connectedSystem, CancellationToken cancellationToken)
    {
        ValidateConnectedSystemParameter(connectedSystem);

        var connector = CreateConnector(connectedSystem);
        if (connector is not IConnectorPasswordManagement passwordConnector)
            throw LocalisedExceptions.NotSupported(Msg.Create(nameof(CsText.ConnectorNoPasswordChannel), connectedSystem.ConnectorDefinition.Name));

        var containerExternalIds = connectedSystem.GetSelectedContainerExternalIds();
        Log.Debug("RunPasswordPreflightAsync: Checking the password channel for Connected System {ConnectedSystemId} against {ContainerCount} selected container(s).",
            connectedSystem.Id, containerExternalIds.Count);

        return await passwordConnector.RunPasswordPreflightAsync(connectedSystem.SettingValues, containerExternalIds, Log.Logger, cancellationToken);
    }

    /// <summary>
    /// The password policy JIM last discovered on a Connected System, or null where none was discovered.
    /// <para>
    /// Read explicitly rather than off a Connected System navigation, because a caller that reached the system
    /// through a Synchronisation Rule would find that navigation unloaded, which looks exactly like a target
    /// that published no policy.
    /// </para>
    /// </summary>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public async Task<ConnectedSystemPasswordPolicy?> GetPasswordPolicyAsync(int connectedSystemId)
    {
        return await Application.Repository.ConnectedSystems.GetPasswordPolicyAsync(connectedSystemId);
    }

    /// <summary>
    /// A Connected System's Password Synchronisation configuration (#1119), or null where it has never been
    /// configured, which is where every system starts.
    /// </summary>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public async Task<ConnectedSystemPasswordSynchronisation?> GetPasswordSynchronisationAsync(int connectedSystemId)
    {
        return await Application.Repository.ConnectedSystems.GetPasswordSynchronisationAsync(connectedSystemId);
    }

    /// <summary>
    /// Where each of the named Connected Systems stands on Password Synchronisation (#1119, requirement 26), for
    /// a list that shows the state per row and lets an administrator sort and filter on it.
    /// </summary>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public async Task<Dictionary<int, PasswordSynchronisationState>> GetPasswordSynchronisationStatesAsync(IReadOnlyCollection<int> connectedSystemIds)
    {
        return await Application.Repository.ConnectedSystems.GetPasswordSynchronisationStatesAsync(connectedSystemIds);
    }


    /// <summary>
    /// The password expiry behaviours this Connected System's Connector is able to apply.
    /// <para>
    /// Read from the Connector rather than from anything persisted, because it is a property of the code and
    /// changes with a Connector upgrade rather than with configuration. Offering an administrator a behaviour
    /// the Connector cannot apply would let them save a setting that is quietly downgraded on every account.
    /// </para>
    /// <para>
    /// Empty when the Connector cannot set passwords at all, which is the caller's cue that there is no initial
    /// password to configure here.
    /// </para>
    /// </summary>
    /// <para>
    /// Takes an id and loads the Connected System itself rather than accepting one from the caller. A caller
    /// that reached the system through a Synchronisation Rule holds one whose ConnectorDefinition navigation is
    /// not loaded, and this needs the Connector's name to instantiate it; accepting that graph threw and took
    /// the whole editor down with it. Loading here means the method cannot be handed a graph it cannot use.
    /// </para>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public async Task<IReadOnlyCollection<PasswordExpiryBehaviour>> GetSupportedPasswordExpiryBehavioursAsync(int connectedSystemId)
    {
        var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return [];

        return CreateConnector(connectedSystem) is IConnectorPasswordManagement passwordConnector
            ? passwordConnector.SupportedExpiryBehaviours
            : [];
    }

    /// <summary>
    /// The accounts a Metaverse Object is joined to, with what each one's Connected System can do about
    /// passwords (issue #1172).
    /// <para>
    /// Systems whose Connector cannot set a password are returned marked as such rather than left out, so an
    /// administrator looking for an account that is not offered can see that JIM knows about it and why it is
    /// not on the list.
    /// </para>
    /// </summary>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public async Task<IReadOnlyList<MetaverseObjectAccount>> GetAccountsForPasswordSetAsync(Guid metaverseObjectId)
    {
        var connectedSystemObjects = await Application.Repository.ConnectedSystems.GetConnectedSystemObjectsByMetaverseObjectIdAsync(metaverseObjectId);

        // Each Connected System is resolved once and reused across its accounts. The retrieval above does not
        // load the Connected System navigation, and an unloaded navigation is indistinguishable from an absent
        // value, so the system is loaded here by id rather than read off the object.
        var systems = new Dictionary<int, (string Name, IReadOnlyCollection<PasswordExpiryBehaviour> ExpiryBehaviours, ConnectedSystemPasswordPolicy? Policy, bool CanDiscoverPolicy)>();
        foreach (var connectedSystemId in connectedSystemObjects.Select(cso => cso.ConnectedSystemId).Distinct())
        {
            var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemId);
            if (connectedSystem == null)
                continue;

            var expiryBehaviours = CreateConnector(connectedSystem) is IConnectorPasswordManagement passwordConnector
                ? passwordConnector.SupportedExpiryBehaviours
                : [];

            var policy = expiryBehaviours.Count > 0 ? await GetPasswordPolicyAsync(connectedSystemId) : null;

            // The Connector's flag says it can read a policy where the directory publishes one; the row's outcome
            // says whether this directory does. A directory that publishes nothing has no policy to refresh, so
            // the dialog must not send the administrator to refresh the schema for it. No row yet means the
            // schema has not been read with this Connector, which is exactly the "refresh" case.
            systems[connectedSystemId] = (
                connectedSystem.Name,
                expiryBehaviours,
                policy,
                connectedSystem.ConnectorDefinition.SupportsPasswordPolicyDiscovery
                    && policy?.DiscoveryOutcome != PasswordPolicyDiscoveryOutcome.NotPublished);
        }

        return connectedSystemObjects
            .Where(cso => systems.ContainsKey(cso.ConnectedSystemId))
            .Select(cso =>
            {
                var system = systems[cso.ConnectedSystemId];
                return new MetaverseObjectAccount
                {
                    ConnectedSystemObjectId = cso.Id,
                    ConnectedSystemId = cso.ConnectedSystemId,
                    ConnectedSystemName = system.Name,
                    AccountIdentifier = cso.NameOrId ?? cso.Id.ToString(),
                    ConnectorCanSetPasswords = system.ExpiryBehaviours.Count > 0,
                    SupportedExpiryBehaviours = system.ExpiryBehaviours,
                    DiscoveredPolicy = system.Policy,
                    ConnectorCanDiscoverPasswordPolicy = system.CanDiscoverPolicy
                };
            })
            .OrderBy(account => account.ConnectedSystemName)
            .ToList();
    }

    /// <summary>
    /// The Connector-detected capabilities for a Connected System (issue #231), e.g. an LDAP directory's type,
    /// vendor, DNS host name, and paging support: facts detected from the target during a previous connection
    /// and persisted onto <see cref="ConnectedSystem.PersistedConnectorData"/>. Purely a display concern for the
    /// "Directory Capabilities" card on the Connected System details page; JIM never interprets the persisted
    /// data itself, it is only ever replayed to the owning Connector to interpret.
    /// <para>
    /// What the Connector's settings check learnt on the last save (<see cref="ConnectedSystem.SettingsCheckFacts"/>,
    /// such as the Exchange version, #2021) follows the Connector's own facts.
    /// </para>
    /// <para>
    /// Null when the Connected System does not exist or its Connector does not implement
    /// <see cref="IConnectorDetectedCapabilities"/> and no settings check has learnt anything (the UI renders nothing); an empty list when the
    /// Connector supports detection but nothing has been detected yet (for example, before the first
    /// successful connection), which the UI renders as a single line saying so.
    /// </para>
    /// </summary>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public async Task<List<ConnectorCapability>?> GetConnectedSystemDetectedCapabilitiesAsync(int connectedSystemId)
    {
        var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return null;

        var detected = CreateConnector(connectedSystem) is IConnectorDetectedCapabilities capabilitiesConnector
            ? capabilitiesConnector.GetDetectedCapabilities(connectedSystem.PersistedConnectorData, Log.Logger)
            : null;

        // what the settings check learnt on the last save follows what the Connector detected on the last connection
        if (connectedSystem.SettingsCheckFacts is not { Count: > 0 } checkFacts)
            return detected;

        return [.. detected ?? [], .. checkFacts];
    }

    /// <summary>
    /// How a Connected System disables an account when an export Synchronisation Rule deprovisions it with Disable
    /// (#3355), for the portal to say where that action is chosen. Null when the Connected System does not exist, its
    /// Connector cannot say (<see cref="IConnectorDisableMethod"/>), or it cannot tell yet, such as before the first
    /// connection. Reads stored values only; nothing reaches the target system.
    /// </summary>
    public async Task<ConnectorDisableMethod?> GetConnectedSystemDisableMethodAsync(int connectedSystemId)
    {
        var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return null;

        var connector = CreateConnector(connectedSystem);
        try
        {
            return connector is IConnectorDisableMethod disableMethod
                ? disableMethod.DescribeDisableMethod(connectedSystem.SettingValues, connectedSystem.PersistedConnectorData)
                : null;
        }
        finally
        {
            (connector as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// An import Activity's watermarks as its Connector describes them: where the import started reading changes after,
    /// and the point it reached. The recorded values are the Connected System's persisted connector data, in whatever
    /// form its Connector keeps it, so only that Connector can say what they mean.
    /// <para>
    /// A Connector that keeps a watermark per Partition (<see cref="IConnectorPartitionWatermarks"/>, #2715) describes
    /// each Partition's recorded value, and the points are merged into the one <see cref="ImportReadRange.From"/> and
    /// <see cref="ImportReadRange.To"/>, each scoped to the Partition's name as the Activity recorded it, so the range
    /// still reads correctly after the Partition is renamed or removed. A Partition that had no watermark before the run
    /// has no point in <see cref="ImportReadRange.From"/>: its read started from the beginning.
    /// </para>
    /// <para>
    /// Null when the Activity recorded no watermark, its Connected System has since been deleted, or its Connector
    /// describes neither kind of watermark; the raw values are all there is then.
    /// </para>
    /// </summary>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public async Task<ImportReadRange?> GetImportReadRangeAsync(Activity activity)
    {
        var hasPartitionWatermarks = activity.ImportPartitionWatermarksFrom != null || activity.ImportPartitionWatermarksTo != null;
        if ((activity.ImportWatermarkFrom == null && activity.ImportWatermarkTo == null && !hasPartitionWatermarks) || !activity.ConnectedSystemId.HasValue)
            return null;

        var connectedSystem = await GetConnectedSystemCoreAsync(activity.ConnectedSystemId.Value);
        if (connectedSystem == null)
            return null;

        var connector = CreateConnector(connectedSystem);
        var describer = connector as IConnectorImportWatermark;
        var partitionDescriber = hasPartitionWatermarks ? connector as IConnectorPartitionWatermarks : null;
        if (describer == null && partitionDescriber == null)
            return null;

        return new ImportReadRange
        {
            From = MergeImportWatermarkDescriptions(describer?.DescribeImportWatermark(activity.ImportWatermarkFrom, Log.Logger),
                DescribePartitionWatermarks(partitionDescriber, activity.ImportPartitionWatermarksFrom)),
            To = MergeImportWatermarkDescriptions(describer?.DescribeImportWatermark(activity.ImportWatermarkTo, Log.Logger),
                DescribePartitionWatermarks(partitionDescriber, activity.ImportPartitionWatermarksTo))
        };
    }

    /// <summary>
    /// Where each Partition of a Connected System's next Delta Import reads changes after (#2715, Decision 3): the
    /// watermark JIM holds for it, when an import last recorded it, and what its Connector reads the value as. A Partition
    /// missing from the result has no watermark, so its next Delta Import reads every object in it and records one.
    /// <para>
    /// Null when the Connected System does not exist or its Connector does not keep a watermark per Partition
    /// (<see cref="IConnectorPartitionWatermarks"/>): there is nothing per Partition to show then, and the surfaces say
    /// nothing rather than reporting every Partition as unrecorded. Empty when the Connector keeps them but none is held.
    /// </para>
    /// </summary>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public async Task<List<DescribedPartitionWatermark>?> GetDescribedPartitionWatermarksAsync(int connectedSystemId)
    {
        var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemId);
        return connectedSystem == null ? null : await GetDescribedPartitionWatermarksAsync(connectedSystem);
    }

    /// <summary>
    /// Where each Partition of a Connected System the caller has already loaded (at least its Core) reads changes
    /// after; see the overload taking an id. Null when its Connector does not keep a watermark per Partition.
    /// </summary>
    /// <remarks>
    /// Pass a Connected System loaded for this call, never one a page is editing: creating its Connector encrypts any
    /// credential setting it finds held in clear, in place.
    /// </remarks>
    public async Task<List<DescribedPartitionWatermark>?> GetDescribedPartitionWatermarksAsync(ConnectedSystem connectedSystem)
    {
        ArgumentNullException.ThrowIfNull(connectedSystem);
        if (CreateConnector(connectedSystem) is not IConnectorPartitionWatermarks describer)
            return null;

        var watermarks = await Application.Repository.ConnectedSystems.GetPartitionWatermarksAsync(connectedSystem.Id);
        return watermarks
            .Select(watermark => new DescribedPartitionWatermark
            {
                PartitionId = watermark.PartitionId,
                Value = watermark.Value,
                RecordedAt = AsUtc(watermark.RecordedAt),
                Description = describer.DescribePartitionWatermark(watermark.Value, Log.Logger)
            })
            .ToList();

        // The column holds UTC; a read that comes back without its kind is UTC still, and must not be shifted as local.
        static DateTime AsUtc(DateTime value) => value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
    }

    /// <summary>
    /// #2715: an import's recorded Partition watermarks as one description, each Partition's points scoped to the name the
    /// Activity recorded for it. A Partition whose value its Connector finds no watermark in (none recorded, or one the
    /// Connector cannot read) contributes no point. Null when no Partition contributes one.
    /// </summary>
    private static ImportWatermarkDescription? DescribePartitionWatermarks(IConnectorPartitionWatermarks? describer, List<ImportPartitionWatermark>? watermarks)
    {
        if (describer == null || watermarks == null)
            return null;

        var described = watermarks
            .Select(watermark => (watermark.PartitionName, Description: describer.DescribePartitionWatermark(watermark.Value, Log.Logger)))
            .Where(partition => partition.Description != null)
            .Select(partition => (partition.PartitionName, Description: partition.Description!))
            .ToList();
        if (described.Count == 0)
            return null;

        return new ImportWatermarkDescription
        {
            Kind = string.Join(", ", described.Select(partition => partition.Description.Kind).Distinct(StringComparer.OrdinalIgnoreCase)),
            Points = described
                .SelectMany(partition => partition.Description.Points.Select(point => new ImportWatermarkPoint
                {
                    // A Connector that keeps more than one position per Partition scopes each within the Partition.
                    Scope = point.Scope == null ? partition.PartitionName : $"{partition.PartitionName}: {point.Scope}",
                    Number = point.Number,
                    Time = point.Time,
                    Text = point.Text
                }))
                .ToList()
        };
    }

    /// <summary>
    /// One description of an import's watermarks from its Connected System-level and its Partition descriptions, either
    /// of which may be absent.
    /// </summary>
    private static ImportWatermarkDescription? MergeImportWatermarkDescriptions(ImportWatermarkDescription? connectedSystemLevel, ImportWatermarkDescription? partitions)
    {
        if (connectedSystemLevel == null || partitions == null)
            return connectedSystemLevel ?? partitions;

        return new ImportWatermarkDescription
        {
            Kind = string.Equals(connectedSystemLevel.Kind, partitions.Kind, StringComparison.OrdinalIgnoreCase)
                ? connectedSystemLevel.Kind
                : $"{connectedSystemLevel.Kind}, {partitions.Kind}",
            Points = [.. connectedSystemLevel.Points, .. partitions.Points]
        };
    }

    #endregion

    #region Connected System Directory Servers
    /// <summary>
    /// Discovers the servers in this Connected System's directory for one setting (for the LDAP Connector, the domain
    /// controllers in its forest for Preferred Domain Controller, or its Exchange servers for Exchange server), so an
    /// administrator can be shown a choice rather than having to already know a hostname (issue #1167, #2021).
    /// <para>
    /// Deliberately not recorded as an Activity, for the same reason as <see cref="RunPasswordPreflightAsync"/>:
    /// it changes nothing in JIM or in the Connected System, it only reads. It also never writes to the setting it
    /// informs; the setting is intent, and only the administrator's own selection in the portal, REST API caller, or
    /// PowerShell caller updates it.
    /// </para>
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose directory to discover servers in.</param>
    /// <param name="targetSettingName">The setting the servers are for, one of <see cref="GetDirectoryServerDiscoveriesAsync"/>; null for the first.</param>
    /// <param name="draftSettingValues">Connectivity settings entered on screen but not yet saved, applied over the saved ones (encrypted settings always come from the saved values). Supplied by the portal so an administrator configuring a system can discover before saving, mirroring <see cref="CertificateServer.ReadServerCertificateAsync"/>.</param>
    /// <exception cref="ArgumentException">No Connected System exists with <paramref name="connectedSystemId"/>.</exception>
    /// <exception cref="NotSupportedException">The Connector does not discover servers for that setting (or for any), the setting is not available, or (thrown by the Connector) the connected directory cannot answer.</exception>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public async Task<ConnectorDirectoryServerDiscoveryResult> GetConnectedSystemDirectoryServersAsync(int connectedSystemId, string? targetSettingName = null,
        IReadOnlyCollection<ConnectedSystemSettingValueDraft>? draftSettingValues = null)
    {
        // Loaded without change tracking, so applying the drafts below cannot reach the database.
        var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.ConnectedSystemNotFoundById), connectedSystemId), nameof(connectedSystemId));

        if (draftSettingValues is { Count: > 0 })
            ConnectedSystemDraftSettings.Apply(connectedSystem, draftSettingValues, ResolveCredentialProtection);

        var connector = CreateConnector(connectedSystem);
        if (connector is not IConnectorDirectoryServers directoryServersConnector)
            throw LocalisedExceptions.NotSupported(Msg.Create(nameof(CsText.ConnectorNoDirectoryDiscovery), connectedSystem.ConnectorDefinition.Name));

        var discoveries = await AvailableDiscoveriesAsync(connectedSystem, directoryServersConnector);
        var discovery = targetSettingName == null
            ? discoveries.FirstOrDefault()
            : discoveries.FirstOrDefault(d => d.TargetSettingName == targetSettingName);
        if (discovery == null)
        {
            throw LocalisedExceptions.NotSupported(targetSettingName == null
                ? Msg.Create(nameof(CsText.ConnectorNoDirectoryDiscovery), connectedSystem.ConnectorDefinition.Name)
                : Msg.Create(nameof(CsText.ConnectorNoDiscoveryForSetting), connectedSystem.ConnectorDefinition.Name, targetSettingName));
        }

        Log.Debug("GetConnectedSystemDirectoryServersAsync: Discovering {ServerTerm} for Connected System {ConnectedSystemId}.",
            discovery.ServerTerm, connectedSystemId);
        return await directoryServersConnector.GetDirectoryServersAsync(connectedSystem.SettingValues, discovery.TargetSettingName, Log.Logger);
    }

    /// <summary>
    /// What this Connected System's Connector can discover, each for the setting it fills (for the LDAP Connector,
    /// domain controllers and Exchange servers), or nothing when it does not support discovery. The portal places a
    /// Discover action beside each setting named, so nothing above the Connector needs to know which Connector it is.
    /// A discovery whose setting is not offered (behind a feature flag that is off, or not carried by this Connected
    /// System) is left out.
    /// <para>
    /// A property of the Connector, not of the current settings: stable for the life of a Connected System, so it
    /// can be asked once, mirroring <see cref="JIM.Application.Servers.CertificateServer.SupportsServerCertificateReadAsync"/>.
    /// </para>
    /// </summary>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public async Task<IReadOnlyList<ConnectorDirectoryServerDiscovery>> GetDirectoryServerDiscoveriesAsync(int connectedSystemId)
    {
        var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return [];

        IConnector connector;
        try
        {
            connector = CreateConnector(connectedSystem);
        }
        catch (NotSupportedException)
        {
            // A Connector Definition with no built-in Connector behind it supports nothing.
            return [];
        }

        using var connectorDisposable = connector as IDisposable;
        return connector is IConnectorDirectoryServers directoryServers
            ? await AvailableDiscoveriesAsync(connectedSystem, directoryServers)
            : [];
    }

    private async Task<List<ConnectorDirectoryServerDiscovery>> AvailableDiscoveriesAsync(ConnectedSystem connectedSystem, IConnectorDirectoryServers connector)
    {
        var available = new List<ConnectorDirectoryServerDiscovery>();
        foreach (var discovery in connector.DirectoryServerDiscoveries)
        {
            var setting = connectedSystem.SettingValues.FirstOrDefault(sv => sv.Setting.Name == discovery.TargetSettingName)?.Setting;
            if (setting != null && await IsSettingAvailableAsync(setting))
                available.Add(discovery);
        }

        return available;
    }
    #endregion

    #region Connected System Catalogue
    /// <summary>
    /// What this Connected System's Connector says about its catalogue (which setting it helps write), or null
    /// when it has none. The portal offers its catalogue-driven editor for the setting the Connector names, so
    /// nothing above the Connector needs to know which Connector it is (issue #2570).
    /// <para>
    /// A property of the Connector, not of the current settings, mirroring <see cref="GetDirectoryServerDiscoveriesAsync"/>.
    /// </para>
    /// </summary>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public async Task<ConnectorCatalogueDeclaration?> GetCatalogueDeclarationAsync(int connectedSystemId)
    {
        var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return null;

        IConnector connector;
        try
        {
            connector = CreateConnector(connectedSystem);
        }
        catch (NotSupportedException)
        {
            // A Connector Definition with no built-in Connector behind it supports nothing.
            return null;
        }

        using var connectorDisposable = connector as IDisposable;
        return (connector as IConnectorCatalogue)?.Catalogue;
    }

    /// <summary>
    /// The tables and views this Connected System's source contains, so an administrator can choose from them.
    /// <para>
    /// Deliberately not recorded as an Activity, for the same reason as <see cref="GetConnectedSystemDirectoryServersAsync"/>:
    /// it only reads, and changes nothing in JIM or in the Connected System.
    /// </para>
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose source to read.</param>
    /// <param name="draftSettingValues">Settings entered on screen but not yet saved, applied over the saved ones, so an administrator can browse the source they are configuring before saving it.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="ArgumentException">No Connected System exists with <paramref name="connectedSystemId"/>.</exception>
    /// <exception cref="NotSupportedException">The Connector has no catalogue.</exception>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public async Task<List<ConnectorCatalogueObject>> GetCatalogueObjectsAsync(int connectedSystemId, IReadOnlyCollection<ConnectedSystemSettingValueDraft>? draftSettingValues = null, CancellationToken cancellationToken = default)
    {
        var (connectedSystem, connector, catalogue) = await CreateCatalogueConnectorAsync(connectedSystemId, draftSettingValues);
        using var connectorDisposable = connector as IDisposable;

        Log.Debug("GetCatalogueObjectsAsync: Reading the catalogue for Connected System {ConnectedSystemId}.", connectedSystemId);
        return await catalogue.GetCatalogueObjectsAsync(connectedSystem.SettingValues, Log.Logger, cancellationToken);
    }

    /// <summary>
    /// One table or view's columns and keys. Read-only and not recorded as an Activity; see <see cref="GetCatalogueObjectsAsync"/>.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose source to read.</param>
    /// <param name="schemaName">The schema the object is in; null to find it by name alone.</param>
    /// <param name="objectName">The table or view.</param>
    /// <param name="draftSettingValues">Settings entered on screen but not yet saved, applied over the saved ones.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Null where the source has no such object, or the configured account cannot see it.</returns>
    /// <exception cref="ArgumentException">No Connected System exists with <paramref name="connectedSystemId"/>, or no schema was given and the name is in more than one.</exception>
    /// <exception cref="NotSupportedException">The Connector has no catalogue.</exception>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public async Task<ConnectorCatalogueObjectDetail?> GetCatalogueObjectAsync(int connectedSystemId, string? schemaName, string objectName, IReadOnlyCollection<ConnectedSystemSettingValueDraft>? draftSettingValues = null, CancellationToken cancellationToken = default)
    {
        var (connectedSystem, connector, catalogue) = await CreateCatalogueConnectorAsync(connectedSystemId, draftSettingValues);
        using var connectorDisposable = connector as IDisposable;

        Log.Debug("GetCatalogueObjectAsync: Reading one catalogue object for Connected System {ConnectedSystemId}.", connectedSystemId);
        return await catalogue.GetCatalogueObjectAsync(connectedSystem.SettingValues, schemaName, objectName, Log.Logger, cancellationToken);
    }

    /// <summary>
    /// The columns a query would return, learnt without reading a row. Read-only and not recorded as an Activity;
    /// see <see cref="GetCatalogueObjectsAsync"/>.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose source to ask.</param>
    /// <param name="statement">The query.</param>
    /// <param name="draftSettingValues">Settings entered on screen but not yet saved, applied over the saved ones.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="ArgumentException">No Connected System exists with <paramref name="connectedSystemId"/>, or the statement is not one the Connector will run.</exception>
    /// <exception cref="NotSupportedException">The Connector has no catalogue.</exception>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public async Task<ConnectorCatalogueObjectDetail> DescribeCatalogueStatementAsync(int connectedSystemId, string statement, IReadOnlyCollection<ConnectedSystemSettingValueDraft>? draftSettingValues = null, CancellationToken cancellationToken = default)
    {
        var (connectedSystem, connector, catalogue) = await CreateCatalogueConnectorAsync(connectedSystemId, draftSettingValues);
        using var connectorDisposable = connector as IDisposable;

        Log.Debug("DescribeCatalogueStatementAsync: Describing a statement for Connected System {ConnectedSystemId}.", connectedSystemId);
        return await catalogue.DescribeStatementAsync(connectedSystem.SettingValues, statement, Log.Logger, cancellationToken);
    }

    /// <summary>
    /// Loads the Connected System untracked, applies any drafts over its saved settings, and creates its Connector,
    /// refusing one with no catalogue. The caller owns disposing the Connector.
    /// </summary>
    private async Task<(ConnectedSystem ConnectedSystem, IConnector Connector, IConnectorCatalogue Catalogue)> CreateCatalogueConnectorAsync(
        int connectedSystemId, IReadOnlyCollection<ConnectedSystemSettingValueDraft>? draftSettingValues)
    {
        // Loaded without change tracking, so applying the drafts below cannot reach the database.
        var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemId)
            ?? throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.ConnectedSystemNotFoundById), connectedSystemId), nameof(connectedSystemId));

        if (draftSettingValues is { Count: > 0 })
            ConnectedSystemDraftSettings.Apply(connectedSystem, draftSettingValues, ResolveCredentialProtection);

        var connector = CreateConnector(connectedSystem);
        if (connector is IConnectorCatalogue catalogue)
            return (connectedSystem, connector, catalogue);

        (connector as IDisposable)?.Dispose();
        throw LocalisedExceptions.NotSupported(Msg.Create(nameof(CsText.ConnectorNoCatalogue), connectedSystem.ConnectorDefinition.Name));
    }
    #endregion

    #region Connected System Hierarchy
    /// <summary>
    /// Retrieves the hierarchy (Partitions and Containers) from a Connected System, merges it into the one JIM holds,
    /// preserving selections, and saves the result: Partitions and Containers the Connected System no longer holds are
    /// removed. Run Profiles that target a removed Partition are disabled, or nothing is saved, as
    /// <paramref name="runProfileAction"/> says. Recorded as an Import Hierarchy Activity attributed to
    /// <paramref name="initiatedBy"/>.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System to refresh.</param>
    /// <param name="initiatedBy">The user who asked for the refresh.</param>
    /// <param name="runProfileAction">What to do when the refresh would remove a Partition that Run Profiles target
    /// (#2740): disable them (the default), or apply nothing from the refresh.</param>
    /// <returns>A result object describing what changed during the hierarchy refresh.</returns>
    /// <exception cref="ArgumentException">No Connected System exists with <paramref name="connectedSystemId"/>.</exception>
    /// <exception cref="NotSupportedException">The Connected System's Connector cannot retrieve a hierarchy.</exception>
    /// <remarks>Do not make static, it needs to be available on the instance</remarks>
    public Task<HierarchyRefreshResult> ImportConnectedSystemHierarchyAsync(int connectedSystemId, MetaverseObject? initiatedBy,
        RemovedPartitionRunProfileAction runProfileAction = RemovedPartitionRunProfileAction.Disable) =>
        ImportConnectedSystemHierarchyCoreAsync(connectedSystemId, initiatedBy, initiatedByApiKey: null, runProfileAction);

    /// <summary>
    /// As <see cref="ImportConnectedSystemHierarchyAsync(int, MetaverseObject?, RemovedPartitionRunProfileAction)"/>,
    /// attributed to an API key.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System to refresh.</param>
    /// <param name="initiatedByApiKey">The API key that initiated this operation.</param>
    /// <param name="runProfileAction">What to do when the refresh would remove a Partition that Run Profiles target
    /// (#2740): disable them (the default), or apply nothing from the refresh.</param>
    /// <returns>A result object describing what changed during the hierarchy refresh.</returns>
    /// <exception cref="ArgumentException">No Connected System exists with <paramref name="connectedSystemId"/>.</exception>
    /// <exception cref="NotSupportedException">The Connected System's Connector cannot retrieve a hierarchy.</exception>
    public Task<HierarchyRefreshResult> ImportConnectedSystemHierarchyAsync(int connectedSystemId, ApiKey initiatedByApiKey,
        RemovedPartitionRunProfileAction runProfileAction = RemovedPartitionRunProfileAction.Disable)
    {
        ArgumentNullException.ThrowIfNull(initiatedByApiKey);
        return ImportConnectedSystemHierarchyCoreAsync(connectedSystemId, initiatedBy: null, initiatedByApiKey, runProfileAction);
    }

    /// <summary>
    /// The hierarchy refresh behind both public overloads; the initiator decides who the Activity is attributed to,
    /// not what a hierarchy means. Exactly one of <paramref name="initiatedBy"/> and <paramref name="initiatedByApiKey"/>
    /// is used: the API key where there is one.
    /// </summary>
    /// <remarks>
    /// The Connected System is loaded here, change-tracked, on the context that saves it, rather than accepted from
    /// the caller (#2743). The refresh removes what the directory no longer holds from the Connected System's
    /// collections, and a removal only becomes a deletion on a graph this context tracks. The portal's Scope tab
    /// used to hand over the instance its page had loaded on an earlier, since disposed, context; the save attached
    /// what was still reachable from it, so every removed Partition and Container survived while the refresh reported
    /// it removed. Taking an id leaves no way to hand over such a graph.
    /// </remarks>
    private async Task<HierarchyRefreshResult> ImportConnectedSystemHierarchyCoreAsync(int connectedSystemId, MetaverseObject? initiatedBy, ApiKey? initiatedByApiKey,
        RemovedPartitionRunProfileAction runProfileAction)
    {
        var connectedSystem = await GetConnectedSystemAsync(connectedSystemId, withChangeTracking: true)
            ?? throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.ConnectedSystemNotFoundById), connectedSystemId), nameof(connectedSystemId));

        // resolve the connector, and confirm it supports hierarchy import, before creating the activity: an
        // unsupported connector must never leave an in-flight activity behind.
        var connector = CreateConnector(connectedSystem);
        if (connector is not IConnectorPartitions partitionsConnector)
            throw LocalisedExceptions.NotSupported(Msg.Create(nameof(CsText.ConnectorNoHierarchyImport), connectedSystem.ConnectorDefinition.Name));

        // every operation that results, either directly or indirectly in a data change requires tracking with an activity...
        var activity = new Activity
        {
            TargetName = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.ImportHierarchy,
            ConnectedSystemId = connectedSystem.Id
        };

        if (initiatedByApiKey != null)
            await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
        else
            await Application.Activities.CreateActivityAsync(activity, initiatedBy);

        // Everything from here on is covered, so that a Connected System that cannot be read finishes its Activity
        // as a failure carrying the reason, rather than leaving one in flight for ever with nothing recorded
        // against it. The exception still reaches the caller; the Activity is the audit record, not the response.
        try
        {
            // What the refresh removes is whatever it takes out of the hierarchy: everything there before, less
            // everything still there after, so that a Container which merely moved is kept.
            var (removedPartitions, removedContainers) = CollectHierarchy(connectedSystem);
            var result = await RetrieveAndMergeHierarchyAsync(connectedSystem, partitionsConnector, activity);
            var (keptPartitions, keptContainers) = CollectHierarchy(connectedSystem);
            removedPartitions.ExceptWith(keptPartitions);
            removedContainers.ExceptWith(keptContainers);

            // A Run Profile that targets a removed Partition would have its Partition cleared on save, by the tracker's
            // cascade, and so silently go on to read every selected Partition (#2740). Found here, after the merge and
            // before anything is saved, so the administrator's choice decides what happens to it.
            var affectedRunProfiles = FindRunProfilesTargeting(connectedSystem, removedPartitions);
            if (affectedRunProfiles.Count > 0 && runProfileAction == RemovedPartitionRunProfileAction.Cancel)
            {
                // Nothing from the refresh is saved. The merge is held only in tracked memory on this context, and the
                // Activity's own save below would write it, so it is discarded first; the Activity write survives the
                // cleared tracker, as the failure path relies on too.
                Application.Repository.ClearChangeTracker();
                result.Applied = false;
                result.AffectedRunProfiles = affectedRunProfiles.Select(a => a.Item).ToList();
                activity.WarningMessage = JoinWarnings(activity.WarningMessage, RunProfileEnablement.DescribeCancelledRefresh(result.AffectedRunProfiles));
                Log.Information("Hierarchy refresh for {ConnectedSystem} applied nothing: it would remove a Partition {Count} Run Profile(s) target",
                    connectedSystem.Name, affectedRunProfiles.Count);
                await Application.Activities.CompleteActivityWithWarningAsync(activity);
                return result;
            }

            foreach (var (runProfile, item) in affectedRunProfiles)
            {
                runProfile.Enabled = false;
                runProfile.DisabledReason = ConnectedSystemRunProfileDisabledReason.PartitionRemoved;
                runProfile.DisabledPartitionName = item.PartitionName;
                runProfile.Partition = null;
                if (initiatedByApiKey != null)
                    AuditHelper.SetUpdated(runProfile, initiatedByApiKey);
                else
                    AuditHelper.SetUpdated(runProfile, initiatedBy);
                item.Disabled = true;
                Log.Warning("Hierarchy refresh for {ConnectedSystem} disabled Run Profile {RunProfileId}: it targeted a Partition the refresh removed",
                    connectedSystem.Name, runProfile.Id);
            }
            result.AffectedRunProfiles = affectedRunProfiles.Select(a => a.Item).ToList();

            await PersistConnectedSystemHierarchyUpdateAsync(connectedSystem, removedPartitions, removedContainers, initiatedBy, initiatedByApiKey);

            // A hierarchy import changes the system's configuration (partitions and containers, and any Run Profile it
            // disabled); capture it onto the ImportHierarchy activity so the change is versioned in the system's
            // history. Reloaded, as ids are assigned on save.
            await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystem.Id);

            // finish the activity: disabling a Run Profile stops it running, so it is something to notice
            if (result.AffectedRunProfiles.Count > 0)
            {
                activity.WarningMessage = JoinWarnings(activity.WarningMessage, RunProfileEnablement.DescribeRunProfilesDisabledByRefresh(result.AffectedRunProfiles));
                await Application.Activities.CompleteActivityWithWarningAsync(activity);
            }
            else
            {
                await Application.Activities.CompleteActivityAsync(activity);
            }

            return result;
        }
        catch (Exception ex)
        {
            // Discard whatever the refresh left staged on the shared DbContext before recording the failure (#2742):
            // FailActivityWithErrorAsync saves on that same context, and when the refresh's own save was what failed,
            // the context still held the changes that broke it, so recording the failure failed the same way. The
            // Activity stayed In Progress with no message, and the caller was handed that second exception instead of
            // this one. The Activity write survives the cleared tracker by design: UpdateActivityAsync attaches
            // detach-safe. The schema import does the same, for the same reason.
            Application.Repository.ClearChangeTracker();
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// The Run Profiles that target one of <paramref name="removedPartitions"/>, each with the item the refresh result
    /// reports it as, ordered by name. Compared by reference on the tracked graph the refresh merged into, where each Run
    /// Profile's Partition is the very instance the Connected System holds.
    /// </summary>
    private static List<(ConnectedSystemRunProfile RunProfile, HierarchyRefreshRunProfileItem Item)> FindRunProfilesTargeting(
        ConnectedSystem connectedSystem, IReadOnlySet<ConnectedSystemPartition> removedPartitions)
    {
        if (removedPartitions.Count == 0 || connectedSystem.RunProfiles is not { Count: > 0 } runProfiles)
            return [];

        return runProfiles
            .Where(rp => rp.Partition != null && removedPartitions.Contains(rp.Partition))
            .OrderBy(rp => rp.Name, StringComparer.OrdinalIgnoreCase)
            .Select(rp => (rp, new HierarchyRefreshRunProfileItem { RunProfileId = rp.Id, RunProfileName = rp.Name, PartitionName = rp.Partition!.Name }))
            .ToList();
    }

    /// <summary>
    /// An Activity's warning with another appended, so that neither replaces the other.
    /// </summary>
    private static string JoinWarnings(string? existing, string addition) =>
        string.IsNullOrWhiteSpace(existing) ? addition : $"{existing} {addition}";

    /// <summary>
    /// Every Partition and Container in a Connected System's hierarchy, as it stands. Compared by reference: a
    /// refresh can rewrite a Container's name and external id, but not which instance it is.
    /// </summary>
    private static (HashSet<ConnectedSystemPartition> Partitions, HashSet<ConnectedSystemContainer> Containers) CollectHierarchy(ConnectedSystem connectedSystem)
    {
        var partitions = new HashSet<ConnectedSystemPartition>(connectedSystem.Partitions ?? [], ReferenceEqualityComparer.Instance);
        var containers = new HashSet<ConnectedSystemContainer>(ReferenceEqualityComparer.Instance);
        foreach (var partition in partitions.Where(p => p.Containers != null))
            CollectContainers(partition.Containers!, containers);

        return (partitions, containers);
    }

    private static void CollectContainers(IEnumerable<ConnectedSystemContainer> containers, HashSet<ConnectedSystemContainer> collected)
    {
        foreach (var container in containers)
        {
            collected.Add(container);
            CollectContainers(container.ChildContainers, collected);
        }
    }

    /// <summary>
    /// As <see cref="PersistConnectedSystemUpdateAsync(ConnectedSystem, MetaverseObject?)"/>, for a hierarchy refresh:
    /// also deletes the Partitions and Containers the refresh removed. The Connected System must be change-tracked.
    /// Attributed to <paramref name="initiatedByApiKey"/> where there is one, otherwise to <paramref name="initiatedBy"/>.
    /// </summary>
    private async Task PersistConnectedSystemHierarchyUpdateAsync(ConnectedSystem connectedSystem,
        IReadOnlyCollection<ConnectedSystemPartition> removedPartitions, IReadOnlyCollection<ConnectedSystemContainer> removedContainers,
        MetaverseObject? initiatedBy, ApiKey? initiatedByApiKey)
    {
        connectedSystem.SettingValuesValid = AreSettingValuesComplete(connectedSystem);

        if (initiatedByApiKey != null)
            AuditHelper.SetUpdated(connectedSystem, initiatedByApiKey);
        else
            AuditHelper.SetUpdated(connectedSystem, initiatedBy);

        SanitiseConnectedSystemUserInput(connectedSystem);
        ProtectEncryptedSettingValues(connectedSystem);
        await Application.Repository.ConnectedSystems.UpdateConnectedSystemHierarchyAsync(connectedSystem, removedPartitions, removedContainers);
        await RemoveWatermarksOfDeselectedPartitionsAsync(connectedSystem.Id);
    }

    /// <summary>
    /// Adds newly created containers to the hierarchy and auto-selects them if their parent is selected.
    /// Uses the connector's interface methods to parse container identifiers without connector-specific
    /// knowledge in the application layer.
    /// </summary>
    /// <param name="connectedSystem">The Connected System to update.</param>
    /// <param name="connector">The connector that created the containers (must implement IConnectorContainerCreation).</param>
    /// <param name="createdContainerExternalIds">List of container external IDs that were created during export.</param>
    /// <param name="initiatedByApiKey">Optional API key that initiated this operation.</param>
    /// <param name="initiatedByUser">Optional user that initiated this operation.</param>
    /// <param name="parentActivity">Optional parent activity to link this operation to (e.g., the export activity).</param>
    public async Task RefreshAndAutoSelectContainersAsync(
        ConnectedSystem connectedSystem,
        IConnector connector,
        IReadOnlyList<string> createdContainerExternalIds,
        ApiKey? initiatedByApiKey = null,
        MetaverseObject? initiatedByUser = null,
        Activity? parentActivity = null)
    {
        ValidateConnectedSystemParameter(connectedSystem);

        if (createdContainerExternalIds.Count == 0)
            return;

        // The connector must implement IConnectorContainerCreation to provide hierarchy parsing methods
        if (connector is not IConnectorContainerCreation containerCreator)
        {
            Log.Warning("RefreshAndAutoSelectContainersAsync: Connector does not implement IConnectorContainerCreation, skipping auto-selection");
            return;
        }

        Log.Information("RefreshAndAutoSelectContainersAsync: Processing {Count} created container(s) for system {SystemName}",
            createdContainerExternalIds.Count, connectedSystem.Name);

        // Create activity for tracking - link to parent activity if provided so this doesn't
        // appear as a separate top-level activity in the Activity list
        var activity = new Activity
        {
            TargetName = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConnectedSystemId = connectedSystem.Id,
            ParentActivityId = parentActivity?.Id,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.AutoSelectingContainers), ActivityMessage.Plain(createdContainerExternalIds.Count))
        };

        if (initiatedByApiKey != null)
            await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
        else
            await Application.Activities.CreateActivityAsync(activity, initiatedByUser);

        var containersAdded = 0;

        foreach (var containerExternalId in createdContainerExternalIds)
        {
            try
            {
                // Find which partition this container belongs to
                var partition = FindPartitionForContainer(connectedSystem, containerExternalId);
                if (partition == null)
                {
                    Log.Warning("RefreshAndAutoSelectContainersAsync: Could not find partition for container {ContainerExternalId}", containerExternalId);
                    continue;
                }

                // Check if container already exists in hierarchy
                if (partition.Containers != null && FindContainerByExternalId(partition.Containers, containerExternalId) != null)
                {
                    Log.Debug("RefreshAndAutoSelectContainersAsync: Container {ContainerExternalId} already exists in hierarchy", containerExternalId);
                    continue;
                }

                // Find the parent container using connector's method (no connector-specific knowledge here)
                var parentExternalId = containerCreator.GetParentContainerExternalId(containerExternalId);
                var parentContainer = parentExternalId != null && partition.Containers != null
                    ? FindContainerByExternalId(partition.Containers, parentExternalId)
                    : null;

                // Whether the new container needs selecting turns on Container Scope: a selected Subtree ancestor's
                // search already covers it (selecting it too would import the same objects twice), whereas a selected
                // OneLevel ancestor stops short of it (leaving it unselected would mean the objects just provisioned
                // into it are never imported). ConnectedSystemUtilities owns that rule for every caller.
                var shouldSelect = ConnectedSystemUtilities.NewContainerNeedsSelecting(parentContainer, partition.Selected);

                // Create the new container using connector's method to extract display name
                var containerName = containerCreator.GetContainerDisplayName(containerExternalId);
                var newContainer = new ConnectedSystemContainer
                {
                    ExternalId = containerExternalId,
                    Name = containerName,
                    Selected = shouldSelect
                };

                if (parentContainer != null)
                {
                    parentContainer.AddChildContainer(newContainer);
                }
                else
                {
                    // Top-level container in partition — only root containers get Partition set
                    newContainer.Partition = partition;
                    partition.Containers ??= new HashSet<ConnectedSystemContainer>();
                    partition.Containers.Add(newContainer);
                }

                containersAdded++;
                Log.Information("RefreshAndAutoSelectContainersAsync: Added container {ContainerExternalId}, Selected: {Selected}",
                    containerExternalId, shouldSelect);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RefreshAndAutoSelectContainersAsync: Error processing container {ContainerExternalId}", containerExternalId);
            }
        }

        if (containersAdded > 0)
        {
            // Persist the changes
            if (initiatedByApiKey != null)
                await PersistConnectedSystemUpdateAsync(connectedSystem, initiatedByApiKey);
            else
                await PersistConnectedSystemUpdateAsync(connectedSystem, initiatedByUser);

            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.ContainersAutoSelected), ActivityMessage.Plain(containersAdded));

            // Container additions change the system's import scope; capture the configuration change onto this
            // activity so it is versioned in the system's history. Reloaded, as container ids are assigned on save.
            await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystem.Id);
        }

        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Adds newly created containers to the hierarchy using initiator triad.
    /// </summary>
    public async Task RefreshAndAutoSelectContainersWithTriadAsync(
        ConnectedSystem connectedSystem,
        IConnector connector,
        IReadOnlyList<string> createdContainerExternalIds,
        ActivityInitiatorType initiatorType,
        Guid? initiatorId,
        string? initiatorName,
        Activity? parentActivity = null)
    {
        ValidateConnectedSystemParameter(connectedSystem);

        if (createdContainerExternalIds.Count == 0)
            return;

        if (connector is not IConnectorContainerCreation containerCreator)
        {
            Log.Warning("RefreshAndAutoSelectContainersWithTriadAsync: Connector does not implement IConnectorContainerCreation, skipping auto-selection");
            return;
        }

        Log.Information("RefreshAndAutoSelectContainersWithTriadAsync: Processing {Count} created container(s) for system {SystemName}",
            createdContainerExternalIds.Count, connectedSystem.Name);

        var activity = new Activity
        {
            TargetName = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConnectedSystemId = connectedSystem.Id,
            ParentActivityId = parentActivity?.Id,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.AutoSelectingContainers), ActivityMessage.Plain(createdContainerExternalIds.Count))
        };

        await Application.Activities.CreateActivityWithTriadAsync(activity, initiatorType, initiatorId, initiatorName);

        var containersAdded = 0;

        foreach (var containerExternalId in createdContainerExternalIds)
        {
            try
            {
                var partition = FindPartitionForContainer(connectedSystem, containerExternalId);
                if (partition == null)
                {
                    Log.Warning("RefreshAndAutoSelectContainersWithTriadAsync: Could not find partition for container {ContainerExternalId}", containerExternalId);
                    continue;
                }

                if (partition.Containers != null && FindContainerByExternalId(partition.Containers, containerExternalId) != null)
                {
                    Log.Debug("RefreshAndAutoSelectContainersWithTriadAsync: Container {ContainerExternalId} already exists in hierarchy", containerExternalId);
                    continue;
                }

                // Find the parent container using connector's method
                var parentExternalId = containerCreator.GetParentContainerExternalId(containerExternalId);
                var parentContainer = parentExternalId != null && partition.Containers != null
                    ? FindContainerByExternalId(partition.Containers, parentExternalId)
                    : null;

                // Scope-aware coverage; see the sibling overload above for why a OneLevel ancestor does not cover this.
                var shouldSelect = ConnectedSystemUtilities.NewContainerNeedsSelecting(parentContainer, partition.Selected);

                // Create the new container using connector's method to extract display name
                var containerName = containerCreator.GetContainerDisplayName(containerExternalId);
                var newContainer = new ConnectedSystemContainer
                {
                    ExternalId = containerExternalId,
                    Name = containerName,
                    Selected = shouldSelect
                };

                if (parentContainer != null)
                {
                    parentContainer.AddChildContainer(newContainer);
                }
                else
                {
                    // Top-level container in partition — only root containers get Partition set
                    newContainer.Partition = partition;
                    partition.Containers ??= new HashSet<ConnectedSystemContainer>();
                    partition.Containers.Add(newContainer);
                }

                containersAdded++;
                Log.Information("RefreshAndAutoSelectContainersWithTriadAsync: Added container {ContainerExternalId}, Selected: {Selected}",
                    containerExternalId, shouldSelect);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RefreshAndAutoSelectContainersWithTriadAsync: Error processing container {ContainerExternalId}", containerExternalId);
            }
        }

        if (containersAdded > 0)
        {
            await PersistConnectedSystemUpdateAsync(connectedSystem, initiatorType, initiatorId, initiatorName);
            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.ContainersAutoSelected), ActivityMessage.Plain(containersAdded));

            // Container additions change the system's import scope; capture the configuration change onto this
            // activity so it is versioned in the system's history. Reloaded, as container ids are assigned on save.
            await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystem.Id);
        }

        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Finds the partition that a container external ID belongs to based on suffix matching.
    /// </summary>
    private static ConnectedSystemPartition? FindPartitionForContainer(ConnectedSystem connectedSystem, string containerExternalId)
    {
        // Container external ID should end with the partition's external ID
        return connectedSystem.Partitions?.FirstOrDefault(p =>
            containerExternalId.EndsWith(p.ExternalId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Recursively searches for a container by its external ID (DN) in a container hierarchy.
    /// </summary>
    private static ConnectedSystemContainer? FindContainerByExternalId(IEnumerable<ConnectedSystemContainer> containers, string externalId)
    {
        foreach (var container in containers)
        {
            if (container.ExternalId.Equals(externalId, StringComparison.OrdinalIgnoreCase))
                return container;

            var found = FindContainerByExternalId(container.ChildContainers, externalId);
            if (found != null)
                return found;
        }

        return null;
    }

    #region Hierarchy Merge Methods
    /// <summary>
    /// Merges discovered partitions and containers with existing ones, preserving user selections.
    /// This replaces the previous destructive approach that wiped all selections on refresh.
    /// </summary>
    /// <param name="connectedSystem">The Connected System to merge hierarchy into.</param>
    /// <param name="discoveredPartitions">The partitions discovered from the connector.</param>
    /// <returns>A result object describing what changed during the merge.</returns>
    internal static HierarchyRefreshResult MergeHierarchy(ConnectedSystem connectedSystem, List<ConnectorPartition> discoveredPartitions)
    {
        // A connector returning zero partitions almost always indicates a retrieval failure (connection,
        // authentication, or scope problem) rather than a directory that genuinely has no partitions. Treating
        // it as "every partition was removed" would destroy the configured hierarchy and the user's container
        // selections, so leave the existing hierarchy untouched and report no changes. Callers surface a warning
        // on the Activity so the admin knows the refresh returned nothing (#876).
        if (discoveredPartitions.Count == 0)
            return HierarchyRefreshResult.NoChanges(
                connectedSystem.Partitions?.Count ?? 0,
                CountAllContainers(connectedSystem.Partitions));

        var result = new HierarchyRefreshResult { Success = true };

        // Build lookup of existing items by ExternalId for efficient matching
        var existingPartitionLookup = (connectedSystem.Partitions ?? new List<ConnectedSystemPartition>())
            .ToDictionary(p => p.ExternalId, StringComparer.OrdinalIgnoreCase);
        var existingContainerLookup = BuildContainerLookup(connectedSystem.Partitions);
        var existingContainerStableIdLookup = BuildContainerStableIdLookup(connectedSystem.Partitions);
        var existingContainerPartitions = BuildContainerPartitionLookup(connectedSystem.Partitions);

        // Track which existing partitions we've matched
        var matchedPartitionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Container identity is global rather than per level, because a container can be matched at a level it did
        // not previously sit at: that is what a move is. Both of these are therefore collected across the whole
        // refresh and applied afterwards (#1318).
        var matchedContainers = new HashSet<ConnectedSystemContainer>();
        var containersToReparent = new List<(ConnectedSystemContainer Container, ConnectedSystemPartition Partition, ConnectedSystemContainer? NewParent)>();

        // Ensure Partitions list exists
        connectedSystem.Partitions ??= new List<ConnectedSystemPartition>();

        // Process each discovered partition
        foreach (var discovered in discoveredPartitions)
        {
            if (existingPartitionLookup.TryGetValue(discovered.Id, out var existing))
            {
                // MATCHED: Update name if changed, preserve Selected flag
                matchedPartitionIds.Add(discovered.Id);

                if (!string.Equals(existing.Name, discovered.Name, StringComparison.Ordinal))
                {
                    result.RenamedPartitions.Add(new HierarchyRenameItem
                    {
                        ExternalId = discovered.Id,
                        OldName = existing.Name,
                        NewName = discovered.Name,
                        ItemType = HierarchyItemType.Partition
                    });
                    existing.Name = discovered.Name;
                }

                // Match containers recursively within this partition. Reparenting and removals are deliberately
                // deferred to passes of their own, once every partition has been matched; see the comment on
                // MatchContainersRecursive.
                existing.Containers ??= new HashSet<ConnectedSystemContainer>();
                MatchContainersRecursive(
                    existing,
                    parentContainer: null,
                    discovered.Containers,
                    result,
                    existingContainerLookup,
                    existingContainerStableIdLookup,
                    existingContainerPartitions,
                    matchedContainers,
                    containersToReparent);
            }
            else
            {
                // NEW: Add partition with Selected=false
                // Note: Must set ConnectedSystem explicitly for EF Core change tracking to work correctly
                // when the Partitions collection was loaded separately from the ConnectedSystem entity
                var newPartition = new ConnectedSystemPartition
                {
                    Name = discovered.Name,
                    ExternalId = discovered.Id,
                    Selected = false,
                    ConnectedSystem = connectedSystem,
                    Containers = new HashSet<ConnectedSystemContainer>()
                };
                connectedSystem.Partitions.Add(newPartition);

                // Track this new partition so it doesn't get removed in the cleanup phase
                matchedPartitionIds.Add(discovered.Id);

                result.AddedPartitions.Add(new HierarchyChangeItem
                {
                    ExternalId = discovered.Id,
                    Name = discovered.Name,
                    ItemType = HierarchyItemType.Partition
                });

                // A new partition's containers are matched exactly as an existing partition's are, rather than built
                // fresh from what the directory reported. One JIM already holds, moved in from elsewhere, is that
                // container: built fresh, it was deleted from its old home and came back as an unselected copy, taking
                // its objects out of import scope (#2769). Everything else is new, and is added and marked matched
                // there, which is what keeps the removal pass below from discarding it (#1369).
                MatchContainersRecursive(
                    newPartition,
                    parentContainer: null,
                    discovered.Containers,
                    result,
                    existingContainerLookup,
                    existingContainerStableIdLookup,
                    existingContainerPartitions,
                    matchedContainers,
                    containersToReparent);
            }
        }

        // Apply the moves now that every partition has been matched, so that a container is only ever detached from
        // its old home after everything that might claim it has had its say.
        foreach (var (container, partition, newParent) in containersToReparent)
            ReparentContainer(container, connectedSystem, partition, newParent);

        // A container cannot be in scope while its partition is not, so one that carries a selection into a partition
        // that is not selected (a partition this refresh discovered always arrives unselected) selects that partition,
        // as selecting the container on the Scope tab would have. Otherwise the selection the move kept would mean
        // nothing, and its objects would still fall out of import scope (#2769). Each is reported, with the containers
        // that caused it, so a refresh never widens what JIM imports without saying so. Grouped before any partition is
        // selected, so that every container moving into one partition is named, not only the first.
        foreach (var receiving in containersToReparent
                     .Where(m => !m.Partition.Selected &&
                                 !ReferenceEquals(existingContainerPartitions.GetValueOrDefault(m.Container), m.Partition) &&
                                 HoldsASelection(m.Container))
                     .GroupBy(m => m.Partition)
                     .ToList())
        {
            var partition = receiving.Key;
            partition.Selected = true;
            result.PartitionsSelectedForMovedContainers.Add(new HierarchyPartitionSelectionItem
            {
                ExternalId = partition.ExternalId,
                Name = partition.Name,
                ContainerExternalIds = receiving.Select(m => m.Container.ExternalId).ToList()
            });
            Log.Information("MergeHierarchy: Selected Partition {Partition}, as {Count} selected Container(s) moved into it.",
                LogSanitiser.Sanitise(partition.ExternalId), receiving.Count());
        }

        // Only now remove what the directory no longer holds. Running this last is what keeps a moved container:
        // by this point it sits under its new parent, so the pass walking its old parent no longer sees it.
        foreach (var partition in connectedSystem.Partitions.Where(p => p.Containers != null))
            RemoveUnmatchedContainers(partition.Containers!, matchedContainers, result);

        // Remove unmatched partitions (they no longer exist in the external system)
        var toRemove = connectedSystem.Partitions
            .Where(p => !matchedPartitionIds.Contains(p.ExternalId))
            .ToList();

        foreach (var partition in toRemove)
        {
            result.RemovedPartitions.Add(new HierarchyChangeItem
            {
                ExternalId = partition.ExternalId,
                Name = partition.Name,
                WasSelected = partition.Selected,
                ItemType = HierarchyItemType.Partition
            });

            // Also record all containers within the removed partition
            if (partition.Containers != null)
                CollectRemovedContainersRecursive(partition.Containers, result);

            connectedSystem.Partitions.Remove(partition);
        }

        // Calculate totals
        result.TotalPartitions = connectedSystem.Partitions.Count;
        result.TotalContainers = CountAllContainers(connectedSystem.Partitions);

        return result;
    }

    /// <summary>
    /// Builds a flat lookup dictionary of all containers by ExternalId for efficient matching.
    /// </summary>
    private static Dictionary<string, ConnectedSystemContainer> BuildContainerLookup(IEnumerable<ConnectedSystemPartition>? partitions)
    {
        var lookup = new Dictionary<string, ConnectedSystemContainer>(StringComparer.OrdinalIgnoreCase);
        if (partitions == null) return lookup;

        foreach (var partition in partitions)
        {
            if (partition.Containers != null)
                FlattenContainersIntoLookup(partition.Containers, lookup);
        }

        return lookup;
    }

    /// <summary>
    /// Builds a lookup of existing containers keyed on the Connected System's own immutable identifier, for those
    /// that carry one.
    /// </summary>
    /// <remarks>
    /// This is what lets a rename or a move be recognised as such. Keying identity on the Distinguished Name alone
    /// meant either operation presented as a removal plus an addition, and the re-added container arrived
    /// unselected: import scope narrowed because somebody tidied an OU name, and the next Full Import obsoleted
    /// everything beneath it. Containers enumerated before stable identifiers were recorded have none until their
    /// next hierarchy refresh, so the Distinguished Name lookup remains the fallback.
    /// </remarks>
    private static Dictionary<string, ConnectedSystemContainer> BuildContainerStableIdLookup(IEnumerable<ConnectedSystemPartition>? partitions)
    {
        var lookup = new Dictionary<string, ConnectedSystemContainer>(StringComparer.OrdinalIgnoreCase);
        if (partitions == null) return lookup;

        foreach (var partition in partitions.Where(p => p.Containers != null))
            FlattenContainersIntoStableIdLookup(partition.Containers!, lookup);

        return lookup;
    }

    /// <summary>
    /// Maps each existing Container, at any depth, to the Partition it sits in, by reference, as the hierarchy stood
    /// before the refresh.
    /// </summary>
    /// <remarks>
    /// This is how a top-level Container moved to the top level of another Partition is recognised as moved, and how
    /// any move between Partitions is reported with the Partitions it moved between (#2763). Only top-level Containers
    /// carry a Partition of their own, so it is taken from the Partitions' collections downwards rather than from any
    /// navigation, for the same reason <see cref="DetachContainerFromItsCurrentHome"/> searches them: the collections are
    /// what the merge edits, and a navigation that was never loaded reads as null. Built once, before any Container is
    /// reparented, so it answers where a Container was rather than where the merge has put it.
    /// </remarks>
    private static Dictionary<ConnectedSystemContainer, ConnectedSystemPartition> BuildContainerPartitionLookup(IEnumerable<ConnectedSystemPartition>? partitions)
    {
        var lookup = new Dictionary<ConnectedSystemContainer, ConnectedSystemPartition>(ReferenceEqualityComparer.Instance);
        if (partitions == null) return lookup;

        foreach (var partition in partitions.Where(p => p.Containers != null))
            AddContainersToPartitionLookup(partition.Containers!, partition, lookup);

        return lookup;
    }

    private static void AddContainersToPartitionLookup(IEnumerable<ConnectedSystemContainer> containers, ConnectedSystemPartition partition,
        Dictionary<ConnectedSystemContainer, ConnectedSystemPartition> lookup)
    {
        foreach (var container in containers)
        {
            lookup.TryAdd(container, partition);
            AddContainersToPartitionLookup(container.ChildContainers, partition, lookup);
        }
    }

    /// <summary>
    /// Recursively flattens the container hierarchy into a lookup keyed on stable identifier, skipping containers
    /// that do not have one.
    /// </summary>
    private static void FlattenContainersIntoStableIdLookup(IEnumerable<ConnectedSystemContainer> containers, Dictionary<string, ConnectedSystemContainer> lookup)
    {
        foreach (var container in containers)
        {
            if (!string.IsNullOrEmpty(container.StableId))
                lookup.TryAdd(container.StableId, container);

            if (container.ChildContainers.Count > 0)
                FlattenContainersIntoStableIdLookup(container.ChildContainers, lookup);
        }
    }

    /// <summary>
    /// Recursively flattens container hierarchy into a lookup dictionary.
    /// </summary>
    private static void FlattenContainersIntoLookup(IEnumerable<ConnectedSystemContainer> containers, Dictionary<string, ConnectedSystemContainer> lookup)
    {
        foreach (var container in containers)
        {
            // Use TryAdd to handle potential duplicates gracefully
            lookup.TryAdd(container.ExternalId, container);

            if (container.ChildContainers.Count > 0)
                FlattenContainersIntoLookup(container.ChildContainers, lookup);
        }
    }

    /// <summary>
    /// Resolves a discovered container to the stored container it is, preferring the Connected System's own
    /// immutable identifier and falling back to the Distinguished Name.
    /// </summary>
    /// <remarks>
    /// Order matters and is the whole point: the Distinguished Name changes on rename and move, the stable
    /// identifier does not. Falling back keeps containers stored before stable identifiers existed, and Connectors
    /// that cannot supply one, working exactly as before.
    /// </remarks>
    private static bool TryResolveExistingContainer(
        ConnectorContainer discovered,
        Dictionary<string, ConnectedSystemContainer> globalLookup,
        Dictionary<string, ConnectedSystemContainer> globalStableIdLookup,
        [NotNullWhen(true)] out ConnectedSystemContainer? existing)
    {
        if (!string.IsNullOrEmpty(discovered.StableId) && globalStableIdLookup.TryGetValue(discovered.StableId, out existing))
            return true;

        return globalLookup.TryGetValue(discovered.Id, out existing);
    }

    /// <summary>
    /// Recursively matches discovered containers against stored ones, adding those the directory has gained and
    /// noting those it has moved. Removes nothing and reparents nothing.
    /// </summary>
    /// <remarks>
    /// Matching, reparenting and removal are three passes rather than one because container identity is global
    /// while the hierarchy is walked level by level. A container resolves by its stable identifier wherever it now
    /// sits, so a moved one is matched at a level it did not previously belong to; a single pass that also removed
    /// per level therefore deleted it from its old parent, either before or after the level that claimed it
    /// depending only on the order the Connector happened to return its containers in. Splitting the passes is what
    /// makes the outcome independent of that order (#1318).
    /// </remarks>
    private static void MatchContainersRecursive(
        ConnectedSystemPartition partition,
        ConnectedSystemContainer? parentContainer,
        List<ConnectorContainer> discoveredContainers,
        HierarchyRefreshResult result,
        Dictionary<string, ConnectedSystemContainer> globalLookup,
        Dictionary<string, ConnectedSystemContainer> globalStableIdLookup,
        IReadOnlyDictionary<ConnectedSystemContainer, ConnectedSystemPartition> containerPartitions,
        HashSet<ConnectedSystemContainer> matchedContainers,
        List<(ConnectedSystemContainer Container, ConnectedSystemPartition Partition, ConnectedSystemContainer? NewParent)> containersToReparent)
    {
        foreach (var discovered in discoveredContainers)
        {
            ConnectedSystemContainer home;
            if (TryResolveExistingContainer(discovered, globalLookup, globalStableIdLookup, out var existing))
            {
                matchedContainers.Add(existing);

                // Record the identifier the first time the Connector supplies one, so a container selected before
                // stable identifiers existed survives its next rename.
                if (string.IsNullOrEmpty(existing.StableId) && !string.IsNullOrEmpty(discovered.StableId))
                    existing.StableId = discovered.StableId;

                // Adopt the current Distinguished Name. This is only ever different when the container was matched
                // on its stable identifier, which is precisely the rename or move that used to read as a removal.
                if (!string.Equals(existing.ExternalId, discovered.Id, StringComparison.OrdinalIgnoreCase))
                    existing.ExternalId = discovered.Id;

                // Check for rename
                if (!string.Equals(existing.Name, discovered.Name, StringComparison.Ordinal))
                {
                    result.RenamedContainers.Add(new HierarchyRenameItem
                    {
                        ExternalId = discovered.Id,
                        OldName = existing.Name,
                        NewName = discovered.Name,
                        ItemType = HierarchyItemType.Container
                    });
                    existing.Name = discovered.Name;
                }

                // Check for move: a different parent, or none where there was one, or, at the top level both before
                // and after, a different Partition. Such a Container has no parent to compare on either side, so its
                // Partition is the only sign it moved; comparing parents alone missed it, leaving the Container in the
                // Partition it had left, and deleting it with that Partition when that went too (#2763). A nested
                // Container whose parent is unchanged has not moved of its own accord, even when its parent took it to
                // another Partition. Compared by reference rather than by Distinguished Name: the parent's own name
                // may be being rewritten in this same refresh. A move between Partitions names both, since the parents
                // alone cannot say where a top-level Container went.
                var previousPartition = containerPartitions.GetValueOrDefault(existing);
                var movedToAnotherPartition = previousPartition != null && !ReferenceEquals(previousPartition, partition);
                if (!ReferenceEquals(existing.ParentContainer, parentContainer) || (parentContainer == null && movedToAnotherPartition))
                {
                    result.MovedContainers.Add(new HierarchyMoveItem
                    {
                        ExternalId = discovered.Id,
                        Name = discovered.Name,
                        OldParentExternalId = existing.ParentContainer?.ExternalId,
                        NewParentExternalId = parentContainer?.ExternalId,
                        OldPartitionExternalId = movedToAnotherPartition ? previousPartition!.ExternalId : null,
                        NewPartitionExternalId = movedToAnotherPartition ? partition.ExternalId : null
                    });

                    containersToReparent.Add((existing, partition, parentContainer));
                }

                home = existing;
            }
            else
            {
                // NEW container: build it alone and put it where the directory says it belongs. Its children are
                // matched below like any others, rather than built with it: one JIM already holds, moved beneath this
                // new container, is that container, and built fresh it came back as an unselected copy (#2769).
                var newContainer = BuildConnectedSystemContainer(discovered);
                if (parentContainer != null)
                {
                    parentContainer.AddChildContainer(newContainer);
                }
                else
                {
                    newContainer.Partition = partition;
                    partition.Containers ??= [];
                    partition.Containers.Add(newContainer);
                }

                // Record it as matched, or the removal pass deletes it again in this same refresh: "not matched" is how
                // that pass recognises a container that has left the directory. A container created since the last
                // refresh was once reported as added and then silently dropped, so it never appeared on the Scope tab
                // to be selected.
                matchedContainers.Add(newContainer);

                result.AddedContainers.Add(new HierarchyChangeItem
                {
                    ExternalId = discovered.Id,
                    Name = discovered.Name,
                    ItemType = HierarchyItemType.Container
                });

                home = newContainer;
            }

            // Recurse into children, beneath the container they now sit under, whether JIM already held it or not.
            MatchContainersRecursive(
                partition,
                home,
                discovered.ChildContainers,
                result,
                globalLookup,
                globalStableIdLookup,
                containerPartitions,
                matchedContainers,
                containersToReparent);
        }
    }

    /// <summary>
    /// Whether a container, or any container beneath it, is selected.
    /// </summary>
    private static bool HoldsASelection(ConnectedSystemContainer container) =>
        container.Selected || container.ChildContainers.Any(HoldsASelection);

    /// <summary>
    /// Moves a stored container to the parent the directory now reports for it, preserving everything the container
    /// carries: its selection, its exclusion, its scope and its own descendants.
    /// </summary>
    /// <remarks>
    /// Both sides of the relationship are maintained explicitly, navigation and foreign key alike. Only top-level
    /// containers carry a partition and only nested ones carry a parent container, so a move between those two
    /// shapes has to clear one pair as it sets the other; leaving a stale foreign key behind would have the row
    /// claim two homes. The detach searches the whole Connected System rather than the partition being merged,
    /// because a container's old home is wherever it was, not wherever it is going.
    /// </remarks>
    private static void ReparentContainer(
        ConnectedSystemContainer container,
        ConnectedSystem connectedSystem,
        ConnectedSystemPartition partition,
        ConnectedSystemContainer? newParent)
    {
        DetachContainerFromItsCurrentHome(container, connectedSystem);

        // A new home this same refresh discovered has no id yet; its foreign key is left for the save to take from the
        // navigation, as it does for any new row, rather than set to an id of 0 that names no row (#2769).
        if (newParent != null)
        {
            newParent.AddChildContainer(container);
            container.ParentContainerId = newParent.Id == 0 ? null : newParent.Id;
            container.Partition = null;
            container.PartitionId = null;
        }
        else
        {
            container.ParentContainer = null;
            container.ParentContainerId = null;
            container.Partition = partition;
            container.PartitionId = partition.Id == 0 ? null : partition.Id;
            partition.Containers ??= [];
            partition.Containers.Add(container);
        }
    }

    /// <summary>
    /// Removes a container from whichever collection currently holds it.
    /// </summary>
    /// <remarks>
    /// The parent navigation answers this on a graph EF Core has fixed up, but it is not relied on alone: the portal
    /// loads the Connected System in one scope and saves it in another, and a navigation that was never included
    /// reads as null. Falling back to a search of the stored hierarchy costs one walk per moved container, which is
    /// nothing against the cost of leaving a container in two collections at once.
    /// </remarks>
    private static void DetachContainerFromItsCurrentHome(ConnectedSystemContainer container, ConnectedSystem connectedSystem)
    {
        if (container.ParentContainer != null && container.ParentContainer.ChildContainers.Remove(container))
            return;

        foreach (var partition in connectedSystem.Partitions ?? [])
        {
            if (partition.Containers?.Remove(container) == true)
                return;

            if (partition.Containers != null && RemoveFromDescendants(partition.Containers, container))
                return;
        }
    }

    private static bool RemoveFromDescendants(IEnumerable<ConnectedSystemContainer> containers, ConnectedSystemContainer container)
    {
        foreach (var candidate in containers)
        {
            if (candidate.ChildContainers.Remove(container))
                return true;

            if (RemoveFromDescendants(candidate.ChildContainers, container))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Removes every container the directory no longer holds, walking the hierarchy after the moves have settled.
    /// </summary>
    private static void RemoveUnmatchedContainers(
        HashSet<ConnectedSystemContainer> containers,
        HashSet<ConnectedSystemContainer> matchedContainers,
        HierarchyRefreshResult result)
    {
        foreach (var container in containers.ToList())
        {
            if (matchedContainers.Contains(container))
            {
                RemoveUnmatchedContainers(container.ChildContainers, matchedContainers, result);
            }
            else
            {
                // Anything still beneath this container is genuinely gone too: a descendant that moved elsewhere
                // has already been detached from it by the reparenting pass.
                CollectRemovedContainerRecursive(container, result);
                containers.Remove(container);
            }
        }
    }

    /// <summary>
    /// Recursively collects all containers that are being removed into the result.
    /// </summary>
    private static void CollectRemovedContainersRecursive(IEnumerable<ConnectedSystemContainer> containers, HierarchyRefreshResult result)
    {
        foreach (var container in containers)
        {
            CollectRemovedContainerRecursive(container, result);
        }
    }

    /// <summary>
    /// Collects a single container and all its children into the removed containers list.
    /// </summary>
    private static void CollectRemovedContainerRecursive(ConnectedSystemContainer container, HierarchyRefreshResult result)
    {
        result.RemovedContainers.Add(new HierarchyChangeItem
        {
            ExternalId = container.ExternalId,
            Name = container.Name,
            WasSelected = container.Selected,
            ItemType = HierarchyItemType.Container
        });

        foreach (var child in container.ChildContainers)
        {
            CollectRemovedContainerRecursive(child, result);
        }
    }

    /// <summary>
    /// Counts the total number of containers across all partitions.
    /// </summary>
    private static int CountAllContainers(IEnumerable<ConnectedSystemPartition>? partitions)
    {
        if (partitions == null) return 0;

        var count = 0;
        foreach (var partition in partitions)
        {
            if (partition.Containers != null)
                count += CountContainersRecursive(partition.Containers);
        }
        return count;
    }

    /// <summary>
    /// Recursively counts containers in a hierarchy.
    /// </summary>
    private static int CountContainersRecursive(IEnumerable<ConnectedSystemContainer> containers)
    {
        var count = 0;
        foreach (var container in containers)
        {
            count++;
            count += CountContainersRecursive(container.ChildContainers);
        }
        return count;
    }

    /// <summary>
    /// Retrieves the hierarchy (partitions and containers) from a Connected System and merges it into that
    /// system's existing hierarchy, preserving selections, and records what changed on the supplied Activity.
    /// </summary>
    /// <remarks>
    /// Called by <see cref="ImportConnectedSystemHierarchyCoreAsync"/>, behind both initiator overloads.
    /// </remarks>
    private static async Task<HierarchyRefreshResult> RetrieveAndMergeHierarchyAsync(ConnectedSystem connectedSystem, IConnectorPartitions partitionsConnector, Activity activity)
    {
        var partitions = await partitionsConnector.GetPartitionsAsync(connectedSystem.SettingValues, Log.Logger);

        // Each of the things below that can go partly right writes a warning here rather than straight onto the
        // Activity, which only has room for one message: a hierarchy that both failed to enumerate and failed to
        // count used to report whichever happened to run last.
        var warnings = new List<string>();
        var noPartitionsWarning = false;

        // Counted against the same directory state that produced the hierarchy, and before the merge, because the
        // Connector answers in terms of its own partitions. Applied after the merge, when JIM's own Containers
        // exist to hang the figures on.
        var objectCounts = await CountContainerObjectsAsync(connectedSystem, partitionsConnector, partitions, warnings);
        if (partitions.Count == 0)
        {
            // Zero partitions almost always means the connector could not enumerate them (connection,
            // authentication, or scope problem) rather than a genuinely empty directory. Warn the admin;
            // MergeHierarchy deliberately leaves the existing hierarchy untouched in this case (#876).
            warnings.Add(ActivityMessage.Create(nameof(ActivityMessages.HierarchyNoPartitions)).ToEnglish());
            noPartitionsWarning = true;
        }

        // A partition whose count was cut short has its figures discarded, so say so. Blank counts otherwise look
        // exactly like a Connected System that cannot count at all, and only one of those is worth acting on.
        var incompleteCounts = ContainerObjectCounts.DescribeIncompleteCounts(partitions
            .Where(partition => objectCounts.ContainsKey(partition.Id))
            .Select(partition => (partition.Name, objectCounts[partition.Id])));

        if (incompleteCounts != null)
            warnings.Add(incompleteCounts);

        if (warnings.Count > 0)
        {
            // The sentence JIM words itself is stored as a message; what the Connector said of its own counts stays English.
            activity.WarningMessageDetail = ActivityMessage.Spaced(warnings.Select(w => noPartitionsWarning && w == ActivityMessage.Create(nameof(ActivityMessages.HierarchyNoPartitions)).ToEnglish()
                ? ActivityMessage.Create(nameof(ActivityMessages.HierarchyNoPartitions))
                : ActivityMessage.Create(nameof(ActivityMessages.Verbatim), w)));
        }

        // Merge discovered partitions with existing ones, preserving user selections
        var result = MergeHierarchy(connectedSystem, partitions);

        ApplyContainerObjectCounts(connectedSystem, objectCounts);

        // Log the changes
        if (result.HasChanges)
        {
            Log.Information("Hierarchy refresh for {ConnectedSystem}: {Summary}", connectedSystem.Name, result.GetSummary());
            if (result.HasSelectedItemsRemoved)
            {
                Log.Warning("Hierarchy refresh for {ConnectedSystem} removed selected items. Removed partitions: {RemovedPartitions}, Removed containers: {RemovedContainers}",
                    connectedSystem.Name,
                    result.RemovedPartitions.Where(p => p.WasSelected).Select(p => p.Name),
                    result.RemovedContainers.Where(c => c.WasSelected).Select(c => c.Name));
            }
            activity.MessageDetail = ActivityMessage.HierarchyRefreshSummary(result);
        }

        return result;
    }

    /// <summary>
    /// What an administrator is told when the count threw rather than merely stopping short. Held as a constant so
    /// that a Connected System whose every partition fails says it once instead of once per partition.
    /// </summary>
    private const string CountFailedWarning =
        "The hierarchy was retrieved, but the objects in each Container could not be counted. The Containers are correct; their object counts are not shown.";

    /// <summary>
    /// Asks the Connector how many objects each Container holds, one partition at a time (#1276).
    /// </summary>
    /// <remarks>
    /// Folded into the hierarchy retrieval rather than offered as a second action, so the Containers and their
    /// figures always describe the same moment. A Connector that cannot answer returns nothing and the tab simply
    /// shows no counts.
    ///
    /// A failure here must not fail the refresh. The hierarchy is what an administrator asked for and it has
    /// already been retrieved; losing it because a supplementary count timed out would be a poor trade. The
    /// Activity carries the warning instead.
    /// </remarks>
    /// <returns>Direct counts per Container identifier, keyed by partition external id. Empty when nothing counted.</returns>
    private static async Task<Dictionary<string, ConnectorContainerObjectCountResult>> CountContainerObjectsAsync(
        ConnectedSystem connectedSystem,
        IConnectorPartitions partitionsConnector,
        List<ConnectorPartition> partitions,
        List<string> warnings)
    {
        var countsByPartition = new Dictionary<string, ConnectorContainerObjectCountResult>(StringComparer.OrdinalIgnoreCase);
        if (partitionsConnector is not IConnectorContainerObjectCounts countingConnector)
            return countsByPartition;

        // A count across Object Types JIM will never import is not a number anyone can act on, so nothing is
        // counted until the administrator has said what they are managing. The Schema tab sits before Partitions
        // and Containers, so by the time anyone is choosing Containers this is normally already answered.
        var objectTypeNames = (connectedSystem.ObjectTypes ?? [])
            .Where(objectType => objectType.Selected)
            .Select(objectType => objectType.Name)
            .ToList();

        if (objectTypeNames.Count == 0)
            return countsByPartition;

        foreach (var partition in partitions)
        {
            try
            {
                countsByPartition[partition.Id] = await countingConnector.GetContainerObjectCountsAsync(
                    connectedSystem.SettingValues, partition, objectTypeNames, Log.Logger, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning(ex, "CountContainerObjectsAsync: could not count objects in partition {Partition} of {ConnectedSystem}",
                    LogSanitiser.Sanitise(partition.Name), connectedSystem.Id);

                if (!warnings.Contains(CountFailedWarning))
                    warnings.Add(CountFailedWarning);
            }
        }

        return countsByPartition;
    }

    /// <summary>
    /// Hangs the Connector's direct counts on JIM's own Containers, and rolls up each one's subtree total.
    /// </summary>
    /// <remarks>
    /// A partition the Connector reported no counts for is left uncounted rather than zeroed: "not counted" and
    /// "counted, and empty" are different statements, and only one of them says a Container holds nothing. An
    /// incomplete count is discarded entirely for the same reason, because figures short of the truth read as whole
    /// and understate what deselecting a Container costs.
    /// </remarks>
    private static void ApplyContainerObjectCounts(
        ConnectedSystem connectedSystem,
        Dictionary<string, ConnectorContainerObjectCountResult> countsByPartition)
    {
        foreach (var partition in connectedSystem.Partitions ?? [])
        {
            var counted = countsByPartition.TryGetValue(partition.ExternalId, out var result) && result.Complete
                ? result.DirectCountsByContainerIdentifier
                : null;

            ContainerObjectCounts.Apply(partition, counted);
        }
    }
    #endregion

    /// <summary>
    /// A new container for one the directory reported, without its children: those are matched in their own right.
    /// </summary>
    private static ConnectedSystemContainer BuildConnectedSystemContainer(ConnectorContainer connectorContainer) => new()
    {
        ExternalId = connectorContainer.Id,
        StableId = connectorContainer.StableId,
        Name = connectorContainer.Name,
        Description = connectorContainer.Description,
        Hidden = connectorContainer.Hidden
    };
    #endregion

    #region Connected System Object Types
    /// <summary>
    /// Retrieves all the Connected System Object Types for a given Connected System.
    /// Includes Attributes.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System to return the types for.</param>
    public async Task<List<ConnectedSystemObjectType>> GetObjectTypesAsync(int connectedSystemId)
    {
        using var span = Diagnostics.Diagnostics.Database.StartSpan("Cso.GetObjectTypes")
            .SetTag("connectedSystemId", connectedSystemId);
        return await Application.Repository.ConnectedSystems.GetObjectTypesAsync(connectedSystemId);
    }

    /// <summary>
    /// Gets a Connected System Object Type by ID.
    /// </summary>
    /// <param name="id">The unique identifier of the object type.</param>
    /// <summary>
    /// The names of a Connected System's Object Types, keyed by id: a lightweight projection for resolving
    /// a Reference attribute's declared target name (#1285) without loading a navigation into an entity
    /// graph a mutating path might attach.
    /// </summary>
    public async Task<Dictionary<int, string>> GetObjectTypeNamesAsync(int connectedSystemId)
    {
        return await Application.Repository.ConnectedSystems.GetObjectTypeNamesAsync(connectedSystemId);
    }

    public async Task<ConnectedSystemObjectType?> GetObjectTypeAsync(int id)
    {
        return await Application.Repository.ConnectedSystems.GetObjectTypeAsync(id);
    }

    #region Object Type extensions (auxiliary classes)

    /// <summary>
    /// Gets every auxiliary class selection an administrator has made on a Connected System.
    /// </summary>
    public async Task<List<ConnectedSystemObjectTypeExtension>> GetObjectTypeExtensionsAsync(int connectedSystemId)
    {
        return await Application.Repository.ConnectedSystems.GetObjectTypeExtensionsAsync(connectedSystemId);
    }

    /// <summary>
    /// Sets exactly which auxiliary classes an Object Type carries, merging in what is new to the set and
    /// withdrawing what has left it.
    /// </summary>
    /// <remarks>
    /// The whole set rather than one class at a time, so that the portal, the REST API and PowerShell reach the
    /// same state through the same validation. An empty set withdraws every selection.
    /// </remarks>
    /// <param name="objectTypeId">The Object Type the classes are merged into.</param>
    /// <param name="extensionObjectTypeIds">The Object Types of the auxiliary classes it should carry.</param>
    public async Task<AuxiliaryClassSelectionResult> SetObjectTypeExtensionsAsync(
        int objectTypeId,
        IEnumerable<int> extensionObjectTypeIds)
    {
        var objectType = await GetObjectTypeAsync(objectTypeId);
        if (objectType == null)
            return AuxiliaryClassSelectionResult.Refused($"Object Type {objectTypeId} does not exist.");

        if (!objectType.ManagesClassMembership())
            return AuxiliaryClassSelectionResult.Refused(
                $"'{objectType.Name}' belongs to a Connected System that does not let JIM compose class membership, so it has nowhere to write an auxiliary class.");

        if (objectType.IsAuxiliary())
            return AuxiliaryClassSelectionResult.Refused(
                $"'{objectType.Name}' is itself an auxiliary class, and an auxiliary class cannot carry another.");

        var wanted = extensionObjectTypeIds.ToHashSet();
        var schema = await GetObjectTypesAsync(objectType.ConnectedSystemId);

        foreach (var wantedId in wanted)
        {
            var candidate = schema.FirstOrDefault(type => type.Id == wantedId);
            if (candidate == null)
                return AuxiliaryClassSelectionResult.Refused(
                    $"Object Type {wantedId} is not part of the same Connected System as '{objectType.Name}'.");

            if (!candidate.IsAuxiliary())
                return AuxiliaryClassSelectionResult.Refused(
                    $"'{candidate.Name}' is not an auxiliary class, so it cannot be merged into '{objectType.Name}'.");
        }

        var current = (await GetObjectTypeExtensionsAsync(objectType.ConnectedSystemId))
            .Where(extension => extension.BaseObjectTypeId == objectTypeId)
            .Select(extension => extension.ExtensionObjectTypeId)
            .ToHashSet();

        foreach (var toAdd in wanted.Except(current))
            await Application.Repository.ConnectedSystems.AddObjectTypeExtensionAsync(objectTypeId, toAdd);

        foreach (var toRemove in current.Except(wanted))
            await Application.Repository.ConnectedSystems.RemoveObjectTypeExtensionAsync(objectTypeId, toRemove);

        return AuxiliaryClassSelectionResult.Applied();
    }

    /// <summary>
    /// Names the structural Object Type to use as the carrier when creating objects of a type that cannot stand
    /// alone, or clears it when passed null.
    /// </summary>
    public async Task<AuxiliaryClassSelectionResult> SetStructuralCarrierObjectTypeAsync(int objectTypeId, int? carrierObjectTypeId)
    {
        var objectType = await GetObjectTypeAsync(objectTypeId);
        if (objectType == null)
            return AuxiliaryClassSelectionResult.Refused($"Object Type {objectTypeId} does not exist.");

        if (carrierObjectTypeId != null)
        {
            if (!objectType.IsAuxiliary())
                return AuxiliaryClassSelectionResult.Refused(
                    $"'{objectType.Name}' is not an auxiliary class, so it already states what its objects are and needs no carrier.");

            var schema = await GetObjectTypesAsync(objectType.ConnectedSystemId);
            var carrier = schema.FirstOrDefault(type => type.Id == carrierObjectTypeId);
            if (carrier == null)
                return AuxiliaryClassSelectionResult.Refused(
                    $"Object Type {carrierObjectTypeId} is not part of the same Connected System as '{objectType.Name}'.");

            if (!carrier.IsStructural())
                return AuxiliaryClassSelectionResult.Refused(
                    $"'{carrier.Name}' is not a structural class, so an object cannot be created as one.");
        }

        await Application.Repository.ConnectedSystems.SetStructuralCarrierObjectTypeAsync(objectTypeId, carrierObjectTypeId);
        return AuxiliaryClassSelectionResult.Applied();
    }

    #endregion

    #region Auxiliary class discovery

    /// <summary>
    /// Starts an auxiliary class discovery run for a Connected System.
    /// </summary>
    public async Task<AuxiliaryClassDiscoveryRun> CreateAuxiliaryClassDiscoveryRunAsync(AuxiliaryClassDiscoveryRun run)
    {
        return await Application.Repository.ConnectedSystems.CreateAuxiliaryClassDiscoveryRunAsync(run);
    }

    /// <summary>
    /// Queues an auxiliary class discovery run for a Connected System, refusing if one is already in flight.
    /// </summary>
    /// <remarks>
    /// One at a time per Connected System, because a full scan reads every object and two of them would double the
    /// load on a directory an administrator is still using for authentication. The database enforces the same rule
    /// with a filtered unique index; this check is what turns that into an explanation rather than a constraint
    /// violation.
    /// </remarks>
    public async Task<AuxiliaryClassDiscoveryStartResult> StartAuxiliaryClassDiscoveryAsync(
        int connectedSystemId,
        AuxiliaryClassDiscoveryScope scope,
        int? sampleSizePerObjectType,
        MetaverseObject? initiatedBy)
    {
        if (scope == AuxiliaryClassDiscoveryScope.NotSet)
            return AuxiliaryClassDiscoveryStartResult.Failed("A discovery scope must be chosen: a quick sample, or a full scan.");

        if (scope == AuxiliaryClassDiscoveryScope.QuickSample && sampleSizePerObjectType is null or < 1)
            return AuxiliaryClassDiscoveryStartResult.Failed("A quick sample needs to know how many objects of each Object Type to read.");

        var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
            return AuxiliaryClassDiscoveryStartResult.Failed($"Connected System {connectedSystemId} does not exist.");

        var inFlight = await GetInProgressAuxiliaryClassDiscoveryRunAsync(connectedSystemId);
        if (inFlight != null)
            return AuxiliaryClassDiscoveryStartResult.Failed(
                $"A discovery run for '{connectedSystem.Name}' is already in progress. Wait for it to finish, or cancel it, before starting another.");

        var workerTask = new AuxiliaryClassDiscoveryWorkerTask
        {
            ConnectedSystemId = connectedSystemId,
            Scope = scope,

            // A full scan reads everything, so a sample size on one would be a number that silently did nothing.
            SampleSizePerObjectType = scope == AuxiliaryClassDiscoveryScope.QuickSample ? sampleSizePerObjectType : null,
            InitiatedByType = initiatedBy != null ? ActivityInitiatorType.User : ActivityInitiatorType.System,
            InitiatedById = initiatedBy?.Id,
            InitiatedByName = initiatedBy?.NameOrId
        };

        var creationResult = await Application.Tasking.CreateWorkerTaskAsync(workerTask);
        return creationResult.Success
            ? AuxiliaryClassDiscoveryStartResult.Queued(workerTask.Id, workerTask.Activity.Id)
            : AuxiliaryClassDiscoveryStartResult.Failed(creationResult.ErrorMessage ?? "The discovery task could not be queued.");
    }

    /// <summary>
    /// Executes a queued auxiliary class discovery run. Called by JIM.Worker.
    /// </summary>
    /// <remarks>
    /// The Connector is created here rather than in the worker, so that connector construction stays in one place;
    /// the progress reporter comes from the worker, because it is the thing holding the Activity being narrated.
    /// </remarks>
    public async Task<AuxiliaryClassDiscoveryRun> RunAuxiliaryClassDiscoveryAsync(
        AuxiliaryClassDiscoveryWorkerTask workerTask,
        Activity activity,
        IConnectorProgress progress,
        CancellationToken cancellationToken)
    {
        // The full graph: the runner needs the Object Types an administrator selected, their classification tags,
        // and the containers that bound what is in scope.
        var connectedSystem = await GetConnectedSystemAsync(workerTask.ConnectedSystemId)
                              ?? throw new InvalidDataException($"Connected System {workerTask.ConnectedSystemId} does not exist.");

        var connector = CreateConnector(connectedSystem);
        using var connectorDisposable = connector as IDisposable;

        var runner = new AuxiliaryClassDiscoveryRunner(Application, Log.Logger);
        return await runner.RunAsync(connectedSystem, workerTask.Scope, workerTask.SampleSizePerObjectType,
            activity, connector, progress, cancellationToken);
    }

    /// <summary>
    /// Gets the most recently started discovery run for a Connected System, with its results.
    /// </summary>
    public async Task<AuxiliaryClassDiscoveryRun?> GetLatestAuxiliaryClassDiscoveryRunAsync(int connectedSystemId)
    {
        return await Application.Repository.ConnectedSystems.GetLatestAuxiliaryClassDiscoveryRunAsync(connectedSystemId);
    }

    /// <summary>
    /// Gets the discovery run currently in flight for a Connected System, or null if none is.
    /// </summary>
    public async Task<AuxiliaryClassDiscoveryRun?> GetInProgressAuxiliaryClassDiscoveryRunAsync(int connectedSystemId)
    {
        return await Application.Repository.ConnectedSystems.GetInProgressAuxiliaryClassDiscoveryRunAsync(connectedSystemId);
    }

    /// <summary>
    /// Persists a discovery run's progress, outcome and results. The run must have been loaded on the same
    /// JimApplication instance used to save it.
    /// </summary>
    public async Task UpdateAuxiliaryClassDiscoveryRunAsync(AuxiliaryClassDiscoveryRun run)
    {
        await Application.Repository.ConnectedSystems.UpdateAuxiliaryClassDiscoveryRunAsync(run);
    }

    #endregion

    /// <summary>
    /// Updates a Connected System Object Type.
    /// </summary>
    /// <param name="objectType">The object type to update.</param>
    /// <param name="initiatedBy">The user who initiated the update.</param>
    public async Task UpdateObjectTypeAsync(ConnectedSystemObjectType objectType, MetaverseObject? initiatedBy)
    {
        if (objectType == null)
            throw new ArgumentNullException(nameof(objectType));

        Log.Debug("UpdateObjectTypeAsync() called for {ObjectType}", objectType.Name);

        await ThrowIfObjectTypeSelectionInvalidAsync(objectType);
        await ThrowIfDeselectedObjectTypesStillManagedAsync(objectType.ConnectedSystemId, [objectType]);

        var activity = new Activity
        {
            TargetName = objectType.ConnectedSystem?.Name ?? "Unknown",
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConnectedSystemId = objectType.ConnectedSystemId,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.UpdateObjectType), objectType.Name)
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);

        await Application.Repository.ConnectedSystems.UpdateObjectTypeAsync(objectType);

        await CaptureConnectedSystemConfigurationChangeAsync(activity, objectType.ConnectedSystemId);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Gets a Connected System Attribute by ID.
    /// </summary>
    /// <param name="id">The unique identifier of the attribute.</param>
    public async Task<ConnectedSystemObjectTypeAttribute?> GetAttributeAsync(int id)
    {
        return await Application.Repository.ConnectedSystems.GetAttributeAsync(id);
    }

    /// <summary>
    /// Updates a Connected System Attribute.
    /// </summary>
    /// <param name="attribute">The attribute to update.</param>
    /// <param name="initiatedBy">The user who initiated the update.</param>
    public async Task UpdateAttributeAsync(ConnectedSystemObjectTypeAttribute attribute, MetaverseObject? initiatedBy)
    {
        if (attribute == null)
            throw new ArgumentNullException(nameof(attribute));

        Log.Debug("UpdateAttributeAsync() called for {Attribute}", attribute.Name);

        var activity = new Activity
        {
            TargetName = attribute.ConnectedSystemObjectType?.ConnectedSystem?.Name ?? "Unknown",
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConnectedSystemId = attribute.ConnectedSystemObjectType?.ConnectedSystemId,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.UpdateAttribute), attribute.ConnectedSystemObjectType?.Name ?? string.Empty, attribute.Name)
        };
        var deselectionWarnings = attribute.ConnectedSystemObjectType is { } owningType
            ? await GuardAttributeDeselectionAsync(owningType.ConnectedSystemId, [(attribute, owningType.Id)])
            : [];
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);

        await Application.Repository.ConnectedSystems.UpdateAttributeAsync(attribute);

        await CaptureConnectedSystemConfigurationChangeAsync(activity, attribute.ConnectedSystemObjectType?.ConnectedSystemId ?? 0);
        await CompleteWithDeselectionWarningsAsync(activity, deselectionWarnings);
    }

    /// <summary>
    /// Updates a Connected System Object Type (initiated by API key).
    /// </summary>
    /// <param name="objectType">The object type to update.</param>
    /// <param name="initiatedByApiKey">The API key that initiated the update.</param>
    public async Task UpdateObjectTypeAsync(ConnectedSystemObjectType objectType, ApiKey initiatedByApiKey)
    {
        if (objectType == null)
            throw new ArgumentNullException(nameof(objectType));

        Log.Debug("UpdateObjectTypeAsync() called for {ObjectType} (API key initiated)", objectType.Name);

        await ThrowIfObjectTypeSelectionInvalidAsync(objectType);
        await ThrowIfDeselectedObjectTypesStillManagedAsync(objectType.ConnectedSystemId, [objectType]);

        var activity = new Activity
        {
            TargetName = objectType.ConnectedSystem?.Name ?? "Unknown",
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConnectedSystemId = objectType.ConnectedSystemId,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.UpdateObjectType), objectType.Name)
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);

        await Application.Repository.ConnectedSystems.UpdateObjectTypeAsync(objectType);

        await CaptureConnectedSystemConfigurationChangeAsync(activity, objectType.ConnectedSystemId);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Updates a Connected System Attribute (initiated by API key).
    /// </summary>
    /// <param name="attribute">The attribute to update.</param>
    /// <param name="initiatedByApiKey">The API key that initiated the update.</param>
    public async Task UpdateAttributeAsync(ConnectedSystemObjectTypeAttribute attribute, ApiKey initiatedByApiKey)
    {
        if (attribute == null)
            throw new ArgumentNullException(nameof(attribute));

        Log.Debug("UpdateAttributeAsync() called for {Attribute} (API key initiated)", attribute.Name);

        var activity = new Activity
        {
            TargetName = attribute.ConnectedSystemObjectType?.ConnectedSystem?.Name ?? "Unknown",
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConnectedSystemId = attribute.ConnectedSystemObjectType?.ConnectedSystemId,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.UpdateAttribute), attribute.ConnectedSystemObjectType?.Name ?? string.Empty, attribute.Name)
        };
        var deselectionWarnings = attribute.ConnectedSystemObjectType is { } owningType
            ? await GuardAttributeDeselectionAsync(owningType.ConnectedSystemId, [(attribute, owningType.Id)])
            : [];
        await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);

        await Application.Repository.ConnectedSystems.UpdateAttributeAsync(attribute);

        await CaptureConnectedSystemConfigurationChangeAsync(activity, attribute.ConnectedSystemObjectType?.ConnectedSystemId ?? 0);
        await CompleteWithDeselectionWarningsAsync(activity, deselectionWarnings);
    }

    /// <summary>
    /// Why an attribute may not be deselected, or null when it may: an External ID or Secondary External ID, and an
    /// attribute whose selection is locked selected because the Connector cannot work without it (#2404). A locked
    /// credential attribute is held deselected, so deselecting it again is allowed. Shared by every attribute update
    /// path so the portal, the REST API and PowerShell cannot disagree.
    /// </summary>
    public static string? GetDeselectionRefusal(ConnectedSystemObjectTypeAttribute attribute)
    {
        if (attribute.IsExternalId || attribute.IsSecondaryExternalId)
        {
            var idType = attribute.IsExternalId ? "External ID" : "Secondary External ID";
            return $"Cannot unselect attribute '{attribute.Name}' because it is the {idType} attribute. " +
                   "These attributes must remain selected to ensure sync operations function correctly.";
        }

        if (attribute.SelectionLocked && attribute.Selected)
            return $"Cannot unselect attribute '{attribute.Name}' because the Connector cannot work without its values, " +
                   "so it is always imported.";

        return null;
    }

    /// <summary>
    /// Validates and applies one attribute's part of a bulk update, returning why it was refused, or null once it is
    /// applied. Shared by both bulk overloads so the user and API key paths cannot disagree on a rule.
    /// </summary>
    private static string? ApplyBulkAttributeUpdate(
        ConnectedSystemObjectTypeAttribute attribute,
        (bool? Selected, bool? IsExternalId, bool? IsSecondaryExternalId, bool? CaseExact, DateTimeResolution? DateTimeResolution) updates)
    {
        // Validate: a credential attribute can never be managed by JIM. Deselecting one stays allowed.
        if (CredentialAttributes.IsCredentialAttribute(attribute.Name) &&
            (updates.Selected == true || updates.IsExternalId == true || updates.IsSecondaryExternalId == true))
            return $"Attribute '{attribute.Name}' holds credential material and cannot be managed by JIM. Passwords are synchronised through JIM's dedicated password channel, not through Attribute Flow.";

        if (updates.Selected == false && GetDeselectionRefusal(attribute) is { } deselectionRefusal)
            return deselectionRefusal;

        // Validate: only text compares with or without case, so only a Text attribute can be declared case-exact (#2051).
        if (updates.CaseExact == true && attribute.Type != AttributeDataType.Text)
            return $"Attribute '{attribute.Name}' is not a Text attribute, so it cannot be declared case-exact.";

        // Validate: only a date has a resolution (#2153).
        if (updates.DateTimeResolution.HasValue &&
            ValidateDateTimeResolution(attribute.Name, attribute.Type, updates.DateTimeResolution.Value) is { } resolutionError)
            return resolutionError;

        if (updates.Selected.HasValue)
            attribute.Selected = updates.Selected.Value;

        if (updates.IsExternalId.HasValue)
        {
            attribute.IsExternalId = updates.IsExternalId.Value;
            // External ID attributes must always be selected for sync operations to work
            if (updates.IsExternalId.Value)
                attribute.Selected = true;
        }

        if (updates.IsSecondaryExternalId.HasValue)
        {
            attribute.IsSecondaryExternalId = updates.IsSecondaryExternalId.Value;
            // Secondary External ID attributes must always be selected for sync operations to work
            if (updates.IsSecondaryExternalId.Value)
                attribute.Selected = true;
        }

        if (updates.CaseExact.HasValue)
        {
            attribute.CaseExact = updates.CaseExact.Value;
            // The administrator's declaration, which a schema refresh then leaves alone.
            attribute.CaseExactSetByAdministrator = true;
        }

        if (updates.DateTimeResolution.HasValue)
        {
            attribute.DateTimeResolution = updates.DateTimeResolution.Value;
            // Likewise the administrator's resolution.
            attribute.DateTimeResolutionSetByAdministrator = true;
        }

        return null;
    }

    /// <summary>
    /// Why an administrator cannot give an attribute of <paramref name="effectiveType"/> the resolution
    /// <paramref name="resolution"/> (#2153, decision D2), or null when they can: only a DateTime attribute has one, and
    /// it must be a resolution JIM knows. Shared by the single and bulk REST updates and the portal's Schema tab.
    /// </summary>
    public static string? ValidateDateTimeResolution(string attributeName, AttributeDataType effectiveType, DateTimeResolution resolution)
    {
        if (!Enum.IsDefined(resolution))
            return $"'{resolution}' is not a date and time resolution. Use one of: {string.Join(", ", Enum.GetNames<DateTimeResolution>())}.";

        return effectiveType == AttributeDataType.DateTime
            ? null
            : $"Attribute '{attributeName}' is not a DateTime attribute, so it has no date and time resolution.";
    }

    /// <summary>
    /// Bulk updates multiple Connected System Attributes with a single parent activity.
    /// </summary>
    /// <param name="connectedSystem">The Connected System containing the attributes.</param>
    /// <param name="objectType">The object type containing the attributes.</param>
    /// <param name="attributeUpdates">Dictionary of attribute IDs to update requests.</param>
    /// <param name="initiatedBy">The user who initiated the update.</param>
    /// <returns>Tuple containing the activity, updated attributes, and any errors.</returns>
    public async Task<(Activity Activity, List<ConnectedSystemObjectTypeAttribute> Updated, List<(int AttributeId, string Error)> Errors)>
        BulkUpdateAttributesAsync(
            ConnectedSystem connectedSystem,
            ConnectedSystemObjectType objectType,
            Dictionary<int, (bool? Selected, bool? IsExternalId, bool? IsSecondaryExternalId, bool? CaseExact, DateTimeResolution? DateTimeResolution)> attributeUpdates,
            MetaverseObject? initiatedBy)
    {
        if (connectedSystem == null)
            throw new ArgumentNullException(nameof(connectedSystem));
        if (objectType == null)
            throw new ArgumentNullException(nameof(objectType));
        if (attributeUpdates == null)
            throw new ArgumentNullException(nameof(attributeUpdates));

        Log.Debug("BulkUpdateAttributesAsync() called for {Count} attributes on {ObjectType}", attributeUpdates.Count, objectType.Name);

        var activity = new Activity
        {
            TargetName = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConnectedSystemId = connectedSystem.Id,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.BulkUpdateAttributes), ActivityMessage.Plain(attributeUpdates.Count), objectType.Name),
            ObjectsToProcess = attributeUpdates.Count
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);

        var updated = new List<ConnectedSystemObjectTypeAttribute>();
        var errors = new List<(int AttributeId, string Error)>();

        foreach (var (attributeId, updates) in attributeUpdates)
        {
            var attribute = objectType.Attributes?.FirstOrDefault(a => a.Id == attributeId);
            if (attribute == null)
            {
                errors.Add((attributeId, $"Attribute {attributeId} not found on object type {objectType.Name}"));
                continue;
            }

            var error = ApplyBulkAttributeUpdate(attribute, updates);
            if (error != null)
            {
                errors.Add((attributeId, error));
                continue;
            }

            updated.Add(attribute);
            activity.ObjectsProcessed++;
        }

        var deselectionWarnings = await GuardBulkAttributeDeselectionAsync(connectedSystem.Id, objectType, updated, errors);
        activity.ObjectsProcessed = updated.Count;

        if (updated.Count > 0)
        {
            await Application.Repository.ConnectedSystems.UpdateAttributesAsync(updated);

            // Attribute selection changes are configuration; capture the change onto this activity so it is
            // versioned in the system's history. Reloaded so the snapshot reflects persisted truth.
            await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystem.Id);
        }

        if (errors.Count > 0 && deselectionWarnings.Count == 0)
            await Application.Activities.CompleteActivityWithWarningAsync(activity);
        else
            await CompleteWithDeselectionWarningsAsync(activity, deselectionWarnings);

        return (activity, updated, errors);
    }

    /// <summary>
    /// Bulk updates multiple Connected System Attributes with a single parent activity (initiated by API key).
    /// </summary>
    /// <param name="connectedSystem">The Connected System containing the attributes.</param>
    /// <param name="objectType">The object type containing the attributes.</param>
    /// <param name="attributeUpdates">Dictionary of attribute IDs to update requests.</param>
    /// <param name="initiatedByApiKey">The API key that initiated the update.</param>
    /// <returns>Tuple containing the activity, updated attributes, and any errors.</returns>
    public async Task<(Activity Activity, List<ConnectedSystemObjectTypeAttribute> Updated, List<(int AttributeId, string Error)> Errors)>
        BulkUpdateAttributesAsync(
            ConnectedSystem connectedSystem,
            ConnectedSystemObjectType objectType,
            Dictionary<int, (bool? Selected, bool? IsExternalId, bool? IsSecondaryExternalId, bool? CaseExact, DateTimeResolution? DateTimeResolution)> attributeUpdates,
            ApiKey initiatedByApiKey)
    {
        if (connectedSystem == null)
            throw new ArgumentNullException(nameof(connectedSystem));
        if (objectType == null)
            throw new ArgumentNullException(nameof(objectType));
        if (attributeUpdates == null)
            throw new ArgumentNullException(nameof(attributeUpdates));
        if (initiatedByApiKey == null)
            throw new ArgumentNullException(nameof(initiatedByApiKey));

        Log.Debug("BulkUpdateAttributesAsync() called for {Count} attributes on {ObjectType} (API key initiated)", attributeUpdates.Count, objectType.Name);

        var activity = new Activity
        {
            TargetName = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConnectedSystemId = connectedSystem.Id,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.BulkUpdateAttributes), ActivityMessage.Plain(attributeUpdates.Count), objectType.Name),
            ObjectsToProcess = attributeUpdates.Count
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);

        var updated = new List<ConnectedSystemObjectTypeAttribute>();
        var errors = new List<(int AttributeId, string Error)>();

        foreach (var (attributeId, updates) in attributeUpdates)
        {
            var attribute = objectType.Attributes?.FirstOrDefault(a => a.Id == attributeId);
            if (attribute == null)
            {
                errors.Add((attributeId, $"Attribute {attributeId} not found on object type {objectType.Name}"));
                continue;
            }

            var error = ApplyBulkAttributeUpdate(attribute, updates);
            if (error != null)
            {
                errors.Add((attributeId, error));
                continue;
            }

            updated.Add(attribute);
            activity.ObjectsProcessed++;
        }

        var deselectionWarnings = await GuardBulkAttributeDeselectionAsync(connectedSystem.Id, objectType, updated, errors);
        activity.ObjectsProcessed = updated.Count;

        if (updated.Count > 0)
        {
            await Application.Repository.ConnectedSystems.UpdateAttributesAsync(updated);

            // Attribute selection changes are configuration; capture the change onto this activity so it is
            // versioned in the system's history. Reloaded so the snapshot reflects persisted truth.
            await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystem.Id);
        }

        if (errors.Count > 0 && deselectionWarnings.Count == 0)
            await Application.Activities.CompleteActivityWithWarningAsync(activity);
        else
            await CompleteWithDeselectionWarningsAsync(activity, deselectionWarnings);

        return (activity, updated, errors);
    }
    #endregion

    #region Connected System Objects
    public async Task<List<string>> GetAllExternalIdAttributeValuesOfTypeStringAsync(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return await Application.Repository.ConnectedSystems.GetAllExternalIdAttributeValuesOfTypeStringAsync(connectedSystemId, connectedSystemObjectTypeId);
    }
    
    public async Task<List<int>> GetAllExternalIdAttributeValuesOfTypeIntAsync(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return await Application.Repository.ConnectedSystems.GetAllExternalIdAttributeValuesOfTypeIntAsync(connectedSystemId, connectedSystemObjectTypeId);
    }

    public async Task<List<long>> GetAllExternalIdAttributeValuesOfTypeLongAsync(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return await Application.Repository.ConnectedSystems.GetAllExternalIdAttributeValuesOfTypeLongAsync(connectedSystemId, connectedSystemObjectTypeId);
    }

    public async Task<List<Guid>> GetAllExternalIdAttributeValuesOfTypeGuidAsync(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return await Application.Repository.ConnectedSystems.GetAllExternalIdAttributeValuesOfTypeGuidAsync(connectedSystemId, connectedSystemObjectTypeId);
    }
    
    public async Task<ConnectedSystemObject?> GetConnectedSystemObjectAsync(int connectedSystemId, Guid id)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectAsync(connectedSystemId, id);
    }

    /// <summary>
    /// Loads a Connected System Object with attribute loading controlled by the specified strategy.
    /// <see cref="CsoAttributeLoadStrategy.CappedMva"/> caps MVA values and includes per-attribute total counts.
    /// </summary>
    public async Task<CsoDetailResult?> GetConnectedSystemObjectDetailAsync(
        int connectedSystemId,
        Guid id,
        CsoAttributeLoadStrategy loadStrategy)
    {
        using var span = Diagnostics.Diagnostics.Database.StartSpan("Cso.GetDetail")
            .SetTag("connectedSystemId", connectedSystemId)
            .SetTag("id", id)
            .SetTag("strategy", loadStrategy.ToString());
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectDetailAsync(connectedSystemId, id, loadStrategy);
    }

    /// <summary>
    /// Returns a paginated set of attribute values for a specific attribute on a Connected System Object.
    /// Supports server-side search and pagination for large multi-valued attributes.
    /// </summary>
    public async Task<PagedResultSet<ConnectedSystemObjectAttributeValue>> GetAttributeValuesPagedAsync(
        Guid connectedSystemObjectId,
        string attributeName,
        int page,
        int pageSize,
        string? searchText = null)
    {
        return await Application.Repository.ConnectedSystems.GetAttributeValuesPagedAsync(
            connectedSystemObjectId, attributeName, page, pageSize, searchText);
    }

    /// <summary>
    /// Gets a window of one attribute's values on a Connected System Object addressed by absolute offset and
    /// count, for a virtualised (infinite-scroll) multi-valued attribute on the object's detail page. Ordered by
    /// value id, and shares its query core with <see cref="GetAttributeValuesPagedAsync"/>. Pass
    /// <paramref name="includeTotalCount"/> as false to skip counting the whole match set when the caller
    /// already knows the total; the returned total is then null rather than zero.
    /// </summary>
    /// <param name="connectedSystemObjectId">The Connected System Object whose values are wanted.</param>
    /// <param name="attributeName">The attribute whose values are wanted.</param>
    /// <param name="offset">The zero-based index of the first value wanted; negative values read as zero.</param>
    /// <param name="count">How many values are wanted; clamped to the repository's window-size cap.</param>
    /// <param name="searchText">Optional case-insensitive search over the stored value, the unresolved
    /// reference and the referenced object's own values.</param>
    /// <param name="includeTotalCount">Whether to count the whole match set alongside the window; counting is the
    /// expensive half of a window read, so callers that already hold the total pass false and receive a null total.</param>
    public async Task<RangeResultSet<ConnectedSystemObjectAttributeValue>> GetAttributeValuesRangeAsync(
        Guid connectedSystemObjectId,
        string attributeName,
        int offset,
        int count,
        string? searchText = null,
        bool includeTotalCount = true)
    {
        return await Application.Repository.ConnectedSystems.GetAttributeValuesRangeAsync(
            connectedSystemObjectId, attributeName, offset, count, searchText, includeTotalCount);
    }

    public async Task<PagedResultSet<ConnectedSystemObjectHeader>> GetConnectedSystemObjectHeadersAsync(
        int connectedSystemId,
        int page = 1,
        int pageSize = 20,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        IEnumerable<ConnectedSystemObjectStatus>? statusFilter = null,
        IEnumerable<int>? objectTypeFilter = null,
        IEnumerable<ConnectedSystemObjectJoinType>? joinTypeFilter = null,
        bool? hasUnresolvedReferences = null)
    {
        using var span = Diagnostics.Diagnostics.Database.StartSpan("Cso.GetHeaders")
            .SetTag("connectedSystemId", connectedSystemId)
            .SetTag("page", page)
            .SetTag("pageSize", pageSize)
            .SetTag("hasSearch", !string.IsNullOrWhiteSpace(searchQuery))
            .SetTag("sortBy", sortBy ?? "default")
            .SetTag("hasStatusFilter", statusFilter != null)
            .SetTag("hasObjectTypeFilter", objectTypeFilter != null)
            .SetTag("hasJoinTypeFilter", joinTypeFilter != null)
            .SetTag("hasUnresolvedReferencesFilter", hasUnresolvedReferences != null);
        var result = await Application.Repository.ConnectedSystems.GetConnectedSystemObjectHeadersAsync(
            connectedSystemId, page, pageSize, searchQuery, sortBy, sortDescending, statusFilter,
            objectTypeFilter, joinTypeFilter, hasUnresolvedReferences);
        ResolveConnectionStates(result.Results);
        return result;
    }

    /// <summary>
    /// Gets a window of Connected System Object headers addressed by absolute offset and count, for virtualised
    /// (infinite-scroll) list views. Shares its query, filters and projection with
    /// <see cref="GetConnectedSystemObjectHeadersAsync"/>. Pass <paramref name="includeTotalCount"/> as false to
    /// skip counting the whole match set when the caller already knows the total; the returned total is then null
    /// rather than zero. Pass the caller's <paramref name="cancellationToken"/> so a window it no longer wants stops
    /// in the database rather than running to completion for nobody.
    /// </summary>
    public async Task<RangeResultSet<ConnectedSystemObjectHeader>> GetConnectedSystemObjectHeadersRangeAsync(
        int connectedSystemId,
        int offset,
        int count,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        IEnumerable<ConnectedSystemObjectStatus>? statusFilter = null,
        IEnumerable<int>? objectTypeFilter = null,
        IEnumerable<ConnectedSystemObjectJoinType>? joinTypeFilter = null,
        bool includeTotalCount = true,
        bool? hasUnresolvedReferences = null,
        CancellationToken cancellationToken = default)
    {
        using var span = Diagnostics.Diagnostics.Database.StartSpan("Cso.GetHeadersRange")
            .SetTag("connectedSystemId", connectedSystemId)
            .SetTag("offset", offset)
            .SetTag("count", count)
            .SetTag("hasSearch", !string.IsNullOrWhiteSpace(searchQuery))
            .SetTag("sortBy", sortBy ?? "default")
            .SetTag("includeTotalCount", includeTotalCount)
            .SetTag("hasUnresolvedReferencesFilter", hasUnresolvedReferences != null);
        var result = await Application.Repository.ConnectedSystems.GetConnectedSystemObjectHeadersRangeAsync(
            connectedSystemId, offset, count, searchQuery, sortBy, sortDescending, statusFilter,
            objectTypeFilter, joinTypeFilter, includeTotalCount, hasUnresolvedReferences, cancellationToken);
        ResolveConnectionStates(result.Results);
        return result;
    }

    /// <summary>
    /// Resolves each row's connection state from the scalars the projection carries. In memory rather than in
    /// the query because <see cref="ConnectedSystemObjectConnectionStateResolver"/> cannot be translated into
    /// SQL, and it lives in this layer, which JIM.PostgresData sits below. The resolver reads only a Pending
    /// Export's change type, status and failure, so a lightweight instance built from the projected scalars is exactly
    /// what it expects; no Pending Export is loaded per row.
    /// </summary>
    private static void ResolveConnectionStates(List<ConnectedSystemObjectHeader> headers)
    {
        foreach (var header in headers)
        {
            var pendingExport = header.HasPendingExport
                ? new PendingExport
                {
                    Status = header.PendingExportStatus ?? PendingExportStatus.Pending,
                    ChangeType = header.PendingExportChangeType ?? PendingExportChangeType.Update,
                    FailingSince = header.PendingExportFailingSince
                }
                : null;

            header.State = ConnectedSystemObjectConnectionStateResolver.Resolve(header.Status, pendingExport);
        }
    }

    /// <summary>
    /// Retrieves a page's worth of Connected System Objects for a specific system.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the system to return CSOs for.</param>
    /// <param name="page">Which page to return results for, i.e. 1-n.</param>
    /// <param name="pageSize">How many Connected System Objects to return in this page of result. By default it's 100.</param>
    /// <exception cref="ArgumentOutOfRangeException"></exception>
    public async Task<PagedResultSet<ConnectedSystemObject>> GetConnectedSystemObjectsAsync(int connectedSystemId, int page = 1, int pageSize = 100)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectsAsync(connectedSystemId, page, pageSize);
    }

    /// <summary>
    /// Batch loads Connected System Objects by their IDs with navigation properties needed
    /// for cross-page reference resolution during sync.
    /// </summary>
    public async Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsForReferenceResolutionAsync(IList<Guid> csoIds)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectsForReferenceResolutionAsync(csoIds);
    }

    /// <summary>
    /// Returns a dictionary mapping ReferenceValueId (the referenced CSO's ID) to its external ID string
    /// for all reference attribute values on the given CSO. Uses direct SQL to bypass EF's AsSplitQuery()
    /// materialisation issues.
    /// </summary>
    public async Task<Dictionary<Guid, string>> GetReferenceExternalIdsAsync(Guid csoId)
    {
        return await Application.Repository.ConnectedSystems.GetReferenceExternalIdsAsync(csoId);
    }

    /// <summary>
    /// Returns all the CSOs for a Connected System that are marked as Obsolete.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the system to return CSOs for.</param>
    /// <param name="returnAttributes">Controls whether ConnectedSystemObject.AttributeValues[n].Attribute is populated. By default, it isn't for performance reasons.</param>
    public async Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsObsoleteAsync(int connectedSystemId, bool returnAttributes)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectsObsoleteAsync(connectedSystemId, returnAttributes);
    }
    
    /// <summary>
    /// Returns all the CSOs for a Connected System that are not joined to Metaverse Objects.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the system to return CSOs for.</param>
    /// <param name="returnAttributes">Controls whether ConnectedSystemObject.AttributeValues[n].Attribute is populated. By default, it isn't for performance reasons.</param>
    public async Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsUnJoinedAsync(int connectedSystemId, bool returnAttributes)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectsUnJoinedAsync(connectedSystemId, returnAttributes);
    }

    /// <summary>
    /// Retrieves a page's worth of Connected System Objects for a specific system that have been modified since a given timestamp.
    /// Used for delta synchronisation to process only changed objects.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the system to return CSOs for.</param>
    /// <param name="modifiedSince">Only return CSOs where LastUpdated is greater than this timestamp.</param>
    /// <param name="page">Which page to return results for, i.e. 1-n.</param>
    /// <param name="pageSize">How many Connected System Objects to return in this page of result.</param>
    public async Task<PagedResultSet<ConnectedSystemObject>> GetConnectedSystemObjectsModifiedSinceAsync(
        int connectedSystemId,
        DateTime modifiedSince,
        int page,
        int pageSize)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectsModifiedSinceAsync(
            connectedSystemId, modifiedSince, page, pageSize);
    }

    /// <summary>
    /// Returns the count of Connected System Objects for a particular Connected System that have been modified since a given timestamp.
    /// Used for delta synchronisation statistics.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    /// <param name="modifiedSince">Only count CSOs where LastUpdated is greater than this timestamp.</param>
    public async Task<int> GetConnectedSystemObjectModifiedSinceCountAsync(int connectedSystemId, DateTime modifiedSince)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectModifiedSinceCountAsync(
            connectedSystemId, modifiedSince);
    }

    /// <summary>
    /// Gets a Connected System Object by its secondary external ID attribute value across ALL object types.
    /// This is used for reference resolution where the referenced object can be of any type.
    /// </summary>
    public async Task<ConnectedSystemObject?> GetConnectedSystemObjectBySecondaryExternalIdAnyTypeAsync(int connectedSystemId, string secondaryExternalIdValue)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectBySecondaryExternalIdAnyTypeAsync(connectedSystemId, secondaryExternalIdValue);
    }

    /// <summary>
    /// Batch loads Connected System Objects by multiple primary external ID string values.
    /// Used for reference resolution to eliminate N+1 individual lookups.
    /// </summary>
    public async Task<Dictionary<string, ConnectedSystemObject>> GetConnectedSystemObjectsByAttributeValuesAsync(int connectedSystemId, int attributeId, IEnumerable<string> attributeValues)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectsByAttributeValuesAsync(connectedSystemId, attributeId, attributeValues);
    }

    /// <summary>
    /// Batch loads Connected System Objects by multiple secondary external ID string values across ALL object types.
    /// Used for reference resolution where referenced objects can be of any type.
    /// </summary>
    public async Task<Dictionary<string, ConnectedSystemObject>> GetConnectedSystemObjectsBySecondaryExternalIdAnyTypeValuesAsync(int connectedSystemId, IEnumerable<string> secondaryExternalIdValues)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectsBySecondaryExternalIdAnyTypeValuesAsync(connectedSystemId, secondaryExternalIdValues);
    }

    public async Task<Guid?> GetConnectedSystemObjectIdByAttributeValueAsync(int connectedSystemId, int connectedSystemAttributeId, string attributeValue)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectIdByAttributeValueAsync(connectedSystemId , connectedSystemAttributeId, attributeValue);
    }

    /// <summary>
    /// Returns the count of all Connected System Objects across all Connected Systems.
    /// </summary>
    public async Task<int> GetConnectedSystemObjectCountAsync()
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectCountAsync();
    }

    /// <summary>
    /// Streams every Connected System Object in a Connected System, reduced to where it sits and what it is joined
    /// to, for evaluating what a change to the partition and container selection would take out of import scope
    /// (#1251).
    /// </summary>
    public IAsyncEnumerable<ConnectedSystemObjectScopeCandidate> StreamConnectedSystemObjectScopeCandidates(int connectedSystemId)
    {
        return Application.Repository.ConnectedSystems.StreamConnectedSystemObjectScopeCandidates(connectedSystemId);
    }

    /// <summary>
    /// Streams the joined Connected System Objects of one type in a Connected System, with the attribute values
    /// and type loaded that Synchronisation Rule scope evaluation reads, for previewing what a destructive
    /// Synchronisation Rule toggle would do to the objects the rule stands over (#1115).
    /// </summary>
    public IAsyncEnumerable<ConnectedSystemObject> StreamJoinedConnectedSystemObjects(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return Application.Repository.ConnectedSystems.StreamJoinedConnectedSystemObjects(connectedSystemId, connectedSystemObjectTypeId);
    }

    /// <summary>
    /// Streams every Connected System Object of one type in a Connected System, joined or not, with the attribute
    /// values and type loaded that Scoping Criteria evaluation reads, for previewing what a change to a
    /// Synchronisation Rule's scope would do (#1436). The unjoined objects are what a widened scope would newly
    /// project, so unlike the destructive-toggle walk this one cannot be reduced to the joined population.
    /// </summary>
    public IAsyncEnumerable<ConnectedSystemObject> StreamConnectedSystemObjectsOfType(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return Application.Repository.ConnectedSystems.StreamConnectedSystemObjectsOfType(connectedSystemId, connectedSystemObjectTypeId);
    }

    /// <summary>
    /// Returns the count of Connected System Objects of one type in a Connected System, joined or not: the
    /// population a Scoping Criteria change preview walks, counted set-based for the dispatch decision (#1436).
    /// </summary>
    public async Task<int> GetConnectedSystemObjectCountOfTypeAsync(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectCountOfTypeAsync(connectedSystemId, connectedSystemObjectTypeId);
    }

    /// <summary>
    /// The identifiers of a Connected System's live, unjoined objects of one type: the population a
    /// synchronisation would put to Object Matching on its next run, and therefore the only population an Object
    /// Matching change can move (#1457).
    /// </summary>
    public async Task<List<Guid>> GetUnjoinedConnectedSystemObjectIdsOfTypeAsync(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return await Application.Repository.ConnectedSystems.GetUnjoinedConnectedSystemObjectIdsOfTypeAsync(connectedSystemId, connectedSystemObjectTypeId);
    }

    /// <summary>
    /// How many live, unjoined objects of one type a Connected System holds; the set-based count behind an Object
    /// Matching preview's cost estimate.
    /// </summary>
    public async Task<int> GetUnjoinedConnectedSystemObjectCountOfTypeAsync(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return await Application.Repository.ConnectedSystems.GetUnjoinedConnectedSystemObjectCountOfTypeAsync(connectedSystemId, connectedSystemObjectTypeId);
    }

    /// <summary>
    /// The identifiers of a Connected System's live objects of one type, joined or not: the population that stops
    /// being imported when the type is deselected (#1475).
    /// </summary>
    public async Task<List<Guid>> GetLiveConnectedSystemObjectIdsOfTypeAsync(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return await Application.Repository.ConnectedSystems.GetLiveConnectedSystemObjectIdsOfTypeAsync(connectedSystemId, connectedSystemObjectTypeId);
    }

    /// <summary>
    /// The identifiers of a Connected System's live objects of one type that hold a value for one attribute: the
    /// population whose values freeze when that attribute is deselected (#1475).
    /// </summary>
    public async Task<List<Guid>> GetLiveConnectedSystemObjectIdsHoldingAttributeAsync(int connectedSystemId,
        int connectedSystemObjectTypeId, int attributeId)
    {
        return await Application.Repository.ConnectedSystems.GetLiveConnectedSystemObjectIdsHoldingAttributeAsync(
            connectedSystemId, connectedSystemObjectTypeId, attributeId);
    }

    /// <summary>
    /// The identifiers of a Connected System's obsolete objects of one type that are still joined: the population
    /// whose fate changes when Remove Contributed Attributes On Obsoletion is toggled (#1475).
    /// </summary>
    public async Task<List<Guid>> GetObsoleteJoinedConnectedSystemObjectIdsOfTypeAsync(int connectedSystemId,
        int connectedSystemObjectTypeId)
    {
        return await Application.Repository.ConnectedSystems.GetObsoleteJoinedConnectedSystemObjectIdsOfTypeAsync(
            connectedSystemId, connectedSystemObjectTypeId);
    }

    /// <summary>
    /// Connected System Objects by identifier, without change tracking: the batched read behind a population that
    /// was resolved to identifiers first.
    /// </summary>
    public async Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsNoTrackingAsync(int connectedSystemId, IEnumerable<Guid> connectedSystemObjectIds)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectsByIdsNoTrackingAsync(connectedSystemId, connectedSystemObjectIds);
    }

    /// <summary>
    /// Returns the count of joined Connected System Objects of one type in a Connected System: the population a
    /// destructive Synchronisation Rule toggle preview walks, counted set-based for the dispatch decision (#1115).
    /// </summary>
    public async Task<int> GetJoinedConnectedSystemObjectCountAsync(int connectedSystemId, int connectedSystemObjectTypeId)
    {
        return await Application.Repository.ConnectedSystems.GetJoinedConnectedSystemObjectCountAsync(connectedSystemId, connectedSystemObjectTypeId);
    }

    /// <summary>
    /// The Connector's containment rule, for a Connected System whose Connector can express one; null otherwise.
    /// </summary>
    /// <remarks>
    /// Creating the Connector opens no connection to the Connected System, which matters here: a preview asks where
    /// objects sit using data JIM already holds, and must not reach out to a directory that may be unreachable to
    /// answer a question about a tick box.
    /// </remarks>
    public IConnectorContainment? GetConnectorContainment(ConnectedSystem connectedSystem)
    {
        ArgumentNullException.ThrowIfNull(connectedSystem);

        if (connectedSystem.ConnectorDefinition == null)
            return null;

        return CreateConnector(connectedSystem) as IConnectorContainment;
    }

    /// <summary>
    /// Returns the count of Connected System Objects for a particular Connected System, where the status is Obsolete.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System to find the Obsolete object count for.</param>
    public async Task<int> GetConnectedSystemObjectObsoleteCountAsync(int connectedSystemId)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectObsoleteCountAsync(connectedSystemId);
    }

    /// <summary>
    /// Returns the count of Connected System Objects for a particular Connected System, that are not joined to a Metaverse Object.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System to find the unjoined object count for.</param>
    public async Task<int> GetConnectedSystemObjectUnJoinedCountAsync(int connectedSystemId)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectUnJoinedCountAsync(connectedSystemId);
    }

    /// <summary>
    /// Returns the count of CSOs in a Connected System that are joined to a specific MVO.
    /// Used during sync to check if an MVO already has a join in this Connected System (1:1 constraint).
    /// </summary>
    public async Task<int> GetConnectedSystemObjectCountByMvoAsync(int connectedSystemId, Guid metaverseObjectId)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectCountByMvoAsync(connectedSystemId, metaverseObjectId);
    }

    /// <summary>
    /// Returns the count of Connected System Objects for a particular Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System to find the object count for.</param>s
    public async Task<int> GetConnectedSystemObjectCountAsync(int connectedSystemId)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectCountAsync(connectedSystemId);
    }

    /// <summary>
    /// Returns the count of Connected System Objects for a particular Connected System, optionally filtered by Object Type and/or Partition.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System to find the object count for.</param>
    /// <param name="objectTypeId">Optional Object Type ID to filter by.</param>
    /// <param name="partitionId">Optional Partition ID to filter by.</param>
    public async Task<int> GetConnectedSystemObjectCountAsync(int connectedSystemId, int? objectTypeId, int? partitionId)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectCountAsync(connectedSystemId, objectTypeId, partitionId);
    }

    /// <summary>
    /// Returns the count of reference attribute values across all CSOs in a Connected System that are unresolved
    /// (i.e. the referenced object could not be found during the last import run).
    /// A non-zero result indicates that group member references or other reference attributes are broken.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    public async Task<int> GetUnresolvedReferenceCountAsync(int connectedSystemId)
    {
        return await Application.Repository.ConnectedSystems.GetUnresolvedReferenceCountAsync(connectedSystemId);
    }

    /// <summary>
    /// Bulk persists Connected System Objects without activity tracking.
    /// Use this for provisioning CSOs created during sync where activity execution items are not needed.
    /// </summary>
    public async Task CreateConnectedSystemObjectsAsync(IEnumerable<ConnectedSystemObject> connectedSystemObjects)
    {
        var csoList = connectedSystemObjects.ToList();
        if (csoList.Count == 0)
            return;

        await Application.Repository.ConnectedSystems.CreateConnectedSystemObjectsAsync(csoList);
    }

    /// <summary>
    /// Bulk persists Connected System Objects and appends a Change Object to the Activity Run Profile Execution Item.
    /// </summary>
    public async Task CreateConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects, Activity activity)
    {
        await CreateConnectedSystemObjectsAsync(connectedSystemObjects, activity.RunProfileExecutionItems);
    }
    
    /// <summary>
    /// Bulk persists Connected System Objects and appends a Change Object to the Activity Run Profile Execution Item.
    /// </summary>
    public async Task CreateConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects, List<ActivityRunProfileExecutionItem> activityRunProfileExecutionItems, Func<int, Task>? onBatchPersisted = null)
    {
        // bulk persist csos creates
        await Application.Repository.ConnectedSystems.CreateConnectedSystemObjectsAsync(connectedSystemObjects, onBatchPersisted);

        // Check if CSO change tracking is enabled
        var changeTrackingEnabled = await Application.ServiceSettings.GetCsoChangeTrackingEnabledAsync();

        // Build O(1) lookup by CSO ID to avoid O(n²) linear scan at scale.
        // At 100K CSOs, the previous SingleOrDefault scan caused 10 billion comparisons.
        var rpeisByCsoId = new Dictionary<Guid, ActivityRunProfileExecutionItem>(activityRunProfileExecutionItems.Count);
        foreach (var rpei in activityRunProfileExecutionItems)
        {
            if (rpei.ConnectedSystemObject != null)
                rpeisByCsoId.TryAdd(rpei.ConnectedSystemObject.Id, rpei);
        }

        // Add a Change Object to the relevant Activity Run Profile Execution Item for each CSO.
        // They will be persisted further up the call stack, when the activity gets persisted.
        foreach (var cso in connectedSystemObjects)
        {
            if (!rpeisByCsoId.TryGetValue(cso.Id, out var activityRunProfileExecutionItem))
                throw new InvalidDataException($"Couldn't find an ActivityRunProfileExecutionItem referencing CSO {cso.Id}! It should have been created before now.");

            // Explicitly set the FK now that the CSO has been persisted and has an ID.
            // This ensures the FK is properly tracked when the execution item is saved later.
            activityRunProfileExecutionItem.ConnectedSystemObjectId = cso.Id;

            AddConnectedSystemObjectChange(cso, activityRunProfileExecutionItem, changeTrackingEnabled);
        }
    }
    
    /// <summary>
    /// Bulk persists Connected System Object updates and appends a Change Object to the Activity Run Profile Execution Item for each one.
    /// </summary>
    public async Task UpdateConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects, Activity activity)
    {
        await UpdateConnectedSystemObjectsAsync(connectedSystemObjects, activity.RunProfileExecutionItems);
    }
    
    /// <summary>
    /// Bulk persists Connected System Object updates and appends a Change Object to the Activity Run Profile Execution Item for each one.
    /// CSOs without a corresponding RPEI (e.g., no attribute changes occurred) are still persisted but without change tracking.
    /// </summary>
    public async Task UpdateConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects, List<ActivityRunProfileExecutionItem> activityRunProfileExecutionItems)
    {
        // Check if CSO change tracking is enabled
        var changeTrackingEnabled = await Application.ServiceSettings.GetCsoChangeTrackingEnabledAsync();

        // Build O(1) lookup by CSO ID to avoid O(n²) linear scan at scale.
        var rpeisByCsoId = new Dictionary<Guid, ActivityRunProfileExecutionItem>(activityRunProfileExecutionItems.Count);
        foreach (var rpei in activityRunProfileExecutionItems)
        {
            if (rpei.ConnectedSystemObject != null)
                rpeisByCsoId.TryAdd(rpei.ConnectedSystemObject.Id, rpei);
        }

        // Add a change object to the relevant activity Run Profile execution item for each CSO to be updated.
        // The change objects will be persisted later, further up the call stack, when the activity gets persisted.
        foreach (var cso in connectedSystemObjects)
        {
            // Find the RPEI for this CSO - may be null if no attribute changes occurred (CSO was added to update list
            // for reference resolution purposes only)
            rpeisByCsoId.TryGetValue(cso.Id, out var activityRunProfileExecutionItem);

            if (activityRunProfileExecutionItem != null)
            {
                // Explicitly set the FK to ensure it's properly tracked when the execution item is saved.
                activityRunProfileExecutionItem.ConnectedSystemObjectId = cso.Id;

                ProcessConnectedSystemObjectAttributeValueChanges(cso, activityRunProfileExecutionItem, changeTrackingEnabled);
            }
            // If no RPEI exists, CSO was added to update list for reference resolution but had no changes - skip change tracking
        }

        // bulk persist csos updates
        await Application.Repository.ConnectedSystems.UpdateConnectedSystemObjectsAsync(connectedSystemObjects);
    }

    /// <summary>
    /// Links RPEI change records to CSOs after creation. Pure business logic — no data access.
    /// Called by SyncServer after persisting CSOs via ISyncRepository.
    /// </summary>
    public void LinkCreateChangeRecords(
        List<ConnectedSystemObject> connectedSystemObjects,
        List<ActivityRunProfileExecutionItem> rpeis,
        bool changeTrackingEnabled)
    {
        var rpeisByCsoId = new Dictionary<Guid, ActivityRunProfileExecutionItem>(rpeis.Count);
        foreach (var rpei in rpeis)
        {
            if (rpei.ConnectedSystemObject != null)
                rpeisByCsoId.TryAdd(rpei.ConnectedSystemObject.Id, rpei);
        }

        foreach (var cso in connectedSystemObjects)
        {
            if (!rpeisByCsoId.TryGetValue(cso.Id, out var rpei))
                throw new InvalidDataException($"Couldn't find an ActivityRunProfileExecutionItem referencing CSO {cso.Id}! It should have been created before now.");

            rpei.ConnectedSystemObjectId = cso.Id;
            AddConnectedSystemObjectChange(cso, rpei, changeTrackingEnabled);
        }
    }

    /// <summary>
    /// Creates an "Added" change record for a single CSO linked to a specific RPEI.
    /// Used for provisioning CSOs where the RPEI-to-CSO relationship is resolved externally
    /// (e.g., via MVO ID lookup) rather than via <c>rpei.ConnectedSystemObject</c>.
    /// The RPEI's ConnectedSystemObjectId is intentionally NOT overwritten here; it must
    /// continue to reference the source CSO that triggered the sync, not the provisioning CSO.
    /// The CSO change record links to the provisioning CSO via its own ConnectedSystemObjectId.
    /// </summary>
    public void CreateChangeRecordForCso(
        ConnectedSystemObject cso,
        ActivityRunProfileExecutionItem rpei,
        bool changeTrackingEnabled)
    {
        AddConnectedSystemObjectChange(cso, rpei, changeTrackingEnabled);
    }

    /// <summary>
    /// Links RPEI change records to CSOs before update. Pure business logic — no data access.
    /// Called by SyncServer before persisting CSO updates via ISyncRepository.
    /// </summary>
    public void LinkUpdateChangeRecords(
        List<ConnectedSystemObject> connectedSystemObjects,
        List<ActivityRunProfileExecutionItem> rpeis,
        bool changeTrackingEnabled)
    {
        var rpeisByCsoId = new Dictionary<Guid, ActivityRunProfileExecutionItem>(rpeis.Count);
        foreach (var rpei in rpeis)
        {
            if (rpei.ConnectedSystemObject != null)
                rpeisByCsoId.TryAdd(rpei.ConnectedSystemObject.Id, rpei);
        }

        foreach (var cso in connectedSystemObjects)
        {
            rpeisByCsoId.TryGetValue(cso.Id, out var rpei);
            if (rpei == null)
                continue;

            rpei.ConnectedSystemObjectId = cso.Id;
            try
            {
                ProcessConnectedSystemObjectAttributeValueChanges(cso, rpei, changeTrackingEnabled);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Synchronisation integrity boundary (#1386): a change record that cannot be built for
                // one object is that object's error, reported on its Run Profile Execution Item; letting
                // it escape would fail the whole Activity and abandon every object still to be processed,
                // with nothing recorded against the object at fault. Cancellation still propagates: an
                // aborting run must not grind on through this path.
                RecordChangeRecordFailureOnRpei(cso, rpei, ex, nameof(LinkUpdateChangeRecords));

                // Mirror the normal completion: the caller snapshotted these lists for persistence before
                // this ran, and leaving them populated would make the object look like it still holds
                // unapplied work.
                cso.PendingAttributeValueAdditions = new List<ConnectedSystemObjectAttributeValue>();
                cso.PendingAttributeValueRemovals = new List<ConnectedSystemObjectAttributeValue>();
            }
        }
    }

    /// <summary>
    /// Records a change-record construction failure on the object's Run Profile Execution Item, so the
    /// error is visible against the object it belongs to and the run continues (#1386).
    /// </summary>
    private static void RecordChangeRecordFailureOnRpei(
        ConnectedSystemObject cso,
        ActivityRunProfileExecutionItem rpei,
        Exception ex,
        string callerName)
    {
        Log.Error(ex, "{Caller}: could not build the change record for Connected System Object {CsoId}; " +
            "the object is errored on its Run Profile Execution Item and the run continues.", callerName, cso.Id);
        rpei.ErrorType = ActivityRunProfileExecutionItemErrorType.UnhandledError;
        ActivityMessage.SetError(rpei, ex);
        rpei.ErrorStackTrace = ex.ToString();
    }

    /// <summary>
    /// Finds the single attribute value holding a Connected System Object's External ID, throwing a
    /// diagnostic exception when the object holds more than one.
    /// </summary>
    /// <remarks>
    /// The <see cref="ConnectedSystemObject.ExternalIdAttributeValue"/> property answers the same
    /// question via SingleOrDefault, whose duplicate failure names neither the object nor the values
    /// (#1386: "Sequence contains more than one matching element", with the whole run dead behind it).
    /// The change-record paths use this instead so the per-object error the caller records is
    /// actionable. The property itself stays strict; it is the read on the sync path that must name
    /// what it found.
    /// </remarks>
    private static ConnectedSystemObjectAttributeValue? GetSingleExternalIdAttributeValue(ConnectedSystemObject cso)
    {
        var externalIdValues = cso.AttributeValues
            .Where(av => (av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id) == cso.ExternalIdAttributeId)
            .ToList();

        if (externalIdValues.Count > 1)
        {
            throw new InvalidOperationException(
                $"Connected System Object {cso.Id} holds {externalIdValues.Count} values for its External ID attribute " +
                $"(attribute id {cso.ExternalIdAttributeId}): {string.Join(", ", externalIdValues.Select(v => v.ToStringNoName() ?? "(empty)"))}. " +
                "An object must hold exactly one External ID value; a duplicate means an earlier write stored the anchor " +
                "in a slot a later one did not recognise. The object needs its duplicate value removed before its change " +
                "history can be recorded.");
        }

        return externalIdValues.Count == 1 ? externalIdValues[0] : null;
    }

    /// <summary>
    /// The deletion records for Connected System Objects deleted quietly: objects their Metaverse Object's deletion had
    /// already disconnected, which the confirming import then found gone (#2100). They have no execution item, because
    /// the disconnection was recorded when it happened, so each record stands alone, attributed to the run deleting them.
    /// Without it, nothing would lead from the object's id to its execution items once its row is gone.
    /// </summary>
    /// <param name="connectedSystemObjects">The objects about to be deleted, with their attribute values loaded.</param>
    /// <param name="activity">The run deleting them.</param>
    /// <param name="changeTrackingEnabled">Whether Connected System Object changes are recorded at all.</param>
    public List<ConnectedSystemObjectChange> BuildQuietDeletionChangeRecords(
        IReadOnlyList<ConnectedSystemObject> connectedSystemObjects, Activity activity, bool changeTrackingEnabled)
    {
        ArgumentNullException.ThrowIfNull(connectedSystemObjects);
        ArgumentNullException.ThrowIfNull(activity);

        var changes = new List<ConnectedSystemObjectChange>();
        if (!changeTrackingEnabled)
            return changes;

        foreach (var cso in connectedSystemObjects)
        {
            try
            {
                changes.Add(NewDeletionChangeRecord(cso, activity));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Same boundary as LinkDeleteChangeRecords (#1386): one object's record must not cost the batch its
                // deletion. With no execution item to carry the error, the log is where it is reported.
                Log.Error(ex, "BuildQuietDeletionChangeRecords: could not record the deletion of Connected System Object {CsoId}; it is deleted without a deletion record",
                    cso.Id);
            }
        }

        return changes;
    }

    /// <summary>
    /// A Connected System Object's deletion record, with every final value recorded as removed. Attribute values are
    /// read now, because they are deleted with the object.
    /// </summary>
    private ConnectedSystemObjectChange NewDeletionChangeRecord(ConnectedSystemObject cso, Activity? activity)
    {
        // Name only, never NameOrId: the external id is captured separately alongside it. The guarded read throws a
        // diagnostic error on a duplicated anchor, which each caller reports in its own way (#1386).
        var externalId = GetSingleExternalIdAttributeValue(cso)?.ToStringNoName();
        var finalAttributeValues = cso.AttributeValues
            .Where(av => av.Attribute != null && av.Attribute.Type != AttributeDataType.NotSet)
            .ToList();

        var change = new ConnectedSystemObjectChange
        {
            ConnectedSystemId = cso.ConnectedSystemId,
            ChangeType = ObjectChangeType.Deleted,
            ChangeTime = DateTime.UtcNow,
            DeletedObjectType = cso.Type,
            DeletedObjectExternalId = externalId,
            DeletedObjectDisplayName = cso.Name,
            // The subject id, as every record of the object carries it (#2669), and the redundant deletion column until
            // it is retired.
            ConnectedSystemObjectId = cso.Id,
            DeletedConnectedSystemObjectId = cso.Id,
            InitiatedByType = activity?.InitiatedByType ?? ActivityInitiatorType.NotSet,
            InitiatedById = activity?.InitiatedById,
            InitiatedByName = activity?.InitiatedByName
        };

        foreach (var av in finalAttributeValues)
            AddChangeAttributeValueObject(change, av, ValueChangeType.Remove);

        return change;
    }

    /// <summary>
    /// Links RPEI change records to CSOs before deletion. Pure business logic — no data access.
    /// Captures final attribute snapshots for audit trail before the CSOs are deleted.
    /// Called by SyncServer before deleting CSOs via ISyncRepository.
    /// </summary>
    public void LinkDeleteChangeRecords(
        List<ConnectedSystemObject> connectedSystemObjects,
        List<ActivityRunProfileExecutionItem> rpeis,
        bool changeTrackingEnabled)
    {
        if (connectedSystemObjects.Count != rpeis.Count)
            throw new ArgumentException("CSO count must match execution item count");

        if (changeTrackingEnabled)
        {
            for (int i = 0; i < connectedSystemObjects.Count; i++)
            {
                var cso = connectedSystemObjects[i];
                var executionItem = rpeis[i];

                try
                {
                    // A duplicated anchor throws a diagnostic error, recorded per object below rather than
                    // escaping the run (#1386).
                    var change = NewDeletionChangeRecord(cso, executionItem.Activity);
                    change.ActivityRunProfileExecutionItem = executionItem;
                    executionItem.ConnectedSystemObjectChange = change;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Same synchronisation integrity boundary as LinkUpdateChangeRecords (#1386): one
                    // object's failed deletion change record must not abandon the rest of the batch.
                    RecordChangeRecordFailureOnRpei(cso, executionItem, ex, nameof(LinkDeleteChangeRecords));
                }
            }
        }

        // The items keep the ids of the objects they delete: an item is history, naming its object by plain id with no
        // foreign key, so it is written after the object has gone (#2669).
    }

    /// <summary>
    /// Batch updates only the join-related columns (JoinType, DateJoined, MetaverseObjectId) on
    /// Connected System Objects. Used during sync page flush where AutoDetectChangesEnabled is
    /// disabled and EF cannot detect CSO scalar property changes automatically.
    /// </summary>
    public async Task UpdateConnectedSystemObjectJoinStatesAsync(List<ConnectedSystemObject> connectedSystemObjects)
    {
        await Application.Repository.ConnectedSystems.UpdateConnectedSystemObjectJoinStatesAsync(connectedSystemObjects);
    }

    /// <summary>
    /// Adds a Change Object to a Run Profile Execution Item for a CSO that's being created.
    /// </summary>
    private static void AddConnectedSystemObjectChange(ConnectedSystemObject connectedSystemObject, ActivityRunProfileExecutionItem activityRunProfileExecutionItem, bool changeTrackingEnabled)
    {
        if (!changeTrackingEnabled)
            return;

        // now populate the Connected System Object Change Object with the cso attribute values.
        // create a change object we can add attribute changes to.
        var change = new ConnectedSystemObjectChange
        {
            ConnectedSystemId = connectedSystemObject.ConnectedSystemId,
            ConnectedSystemObjectId = connectedSystemObject.Id,
            ChangeType = ObjectChangeType.Added,
            ChangeTime = DateTime.UtcNow,
            ActivityRunProfileExecutionItem = activityRunProfileExecutionItem,
            ActivityRunProfileExecutionItemId = activityRunProfileExecutionItem.Id,
            // Copy initiator info from the Activity for audit trail (if Activity is loaded)
            InitiatedByType = activityRunProfileExecutionItem.Activity?.InitiatedByType ?? ActivityInitiatorType.NotSet,
            InitiatedById = activityRunProfileExecutionItem.Activity?.InitiatedById,
            InitiatedByName = activityRunProfileExecutionItem.Activity?.InitiatedByName,
            // Store external ID as string to enable linking change history even after CSO deletion
            // Use ToStringNoName() to match the format used in deletion changes
            DeletedObjectExternalId = connectedSystemObject.ExternalIdAttributeValue?.ToStringNoName()
        };
        activityRunProfileExecutionItem.ConnectedSystemObjectChange = change;

        foreach (var attributeValue in connectedSystemObject.AttributeValues)
        {
            // Skip attribute values without a loaded Attribute navigation property.
            // This occurs for provisioning CSOs where attribute values have AttributeId set
            // but the navigation property is not loaded (e.g., after bulk persistence with AsNoTracking).
            if (attributeValue.Attribute == null)
                continue;

            AddChangeAttributeValueObject(change, attributeValue, ValueChangeType.Add);
        }
    }

    /// <summary>
    /// Adds a Change object to the Run Profile Execution Item for a CSO that's being updated.
    /// </summary>
    private static void ProcessConnectedSystemObjectAttributeValueChanges(ConnectedSystemObject connectedSystemObject, ActivityRunProfileExecutionItem activityRunProfileExecutionItem, bool changeTrackingEnabled)
    {
        if (connectedSystemObject == null)
            throw new ArgumentNullException(nameof(connectedSystemObject));

        if (connectedSystemObject.AttributeValues.Any(v => v.Attribute == null))
            throw new ArgumentException($"One or more AttributeValue {nameof(ConnectedSystemObjectAttributeValue)} objects do not have an Attribute property set.", nameof(connectedSystemObject));

        if (connectedSystemObject.AttributeValues.Any(v => v.ConnectedSystemObject == null))
            throw new ArgumentException($"One or more AttributeValue {nameof(ConnectedSystemObjectAttributeValue)} objects do not have a ConnectedSystemObject property set.", nameof(connectedSystemObject));

        // check if there's any work to do. we need something in the pending attribute value additions, or removals to continue
        if (connectedSystemObject.PendingAttributeValueAdditions.Count == 0 && connectedSystemObject.PendingAttributeValueRemovals.Count == 0)
        {
            Log.Verbose($"UpdateConnectedSystemObjectAttributeValuesAsync: No work to do. No pending attribute value changes for CSO: {connectedSystemObject.Id}");
            return;
        }

        // make sure the CSO is linked to the activity Run Profile execution item
        activityRunProfileExecutionItem.ConnectedSystemObject = connectedSystemObject;
        activityRunProfileExecutionItem.ConnectedSystemObjectId = connectedSystemObject.Id;

        // persist new attribute values from addition list and create change object (if enabled)
        foreach (var pendingAttributeValueAddition in connectedSystemObject.PendingAttributeValueAdditions)
        {
            connectedSystemObject.AttributeValues.Add(pendingAttributeValueAddition);
        }

        // delete attribute values to be removed, after the additions so a removal can take back a value just added.
        // A removal carrying an Id removes every value with that Id. One whose Id is Guid.Empty (newly created, not
        // yet persisted) removes the first occurrence of itself, by reference: with EF Core, attribute values get
        // DB-generated IDs on SaveChanges, but in InMemoryData or before persistence they remain Guid.Empty, and
        // matching by ID would incorrectly remove ALL unassigned attribute values, including ones just added above.
        // Each kind is applied in one pass, not a scan per removal, as a group whose membership is replaced stages a
        // removal per member (#2664). The two kinds remove disjoint values, so applying one and then the other leaves
        // what applying each removal in turn did.
        var pendingRemovals = connectedSystemObject.PendingAttributeValueRemovals;
        var removedIds = pendingRemovals.Where(r => r.Id != Guid.Empty).Select(r => r.Id).ToHashSet();
        if (removedIds.Count > 0)
            connectedSystemObject.AttributeValues.RemoveAll(av => removedIds.Contains(av.Id));
        connectedSystemObject.AttributeValues.RemoveEach(pendingRemovals.Where(r => r.Id == Guid.Empty));

        // Only create change object if tracking is enabled
        if (changeTrackingEnabled)
        {
            // create a change object we can track attribute changes with
            var change = new ConnectedSystemObjectChange
            {
                ConnectedSystemId = connectedSystemObject.ConnectedSystemId,
                ConnectedSystemObjectId = connectedSystemObject.Id,
                ChangeType = ObjectChangeType.Updated,
                ChangeTime = DateTime.UtcNow,
                ActivityRunProfileExecutionItem = activityRunProfileExecutionItem,
                // Copy initiator info from the Activity for audit trail (if Activity is loaded)
                InitiatedByType = activityRunProfileExecutionItem.Activity?.InitiatedByType ?? ActivityInitiatorType.NotSet,
                InitiatedById = activityRunProfileExecutionItem.Activity?.InitiatedById,
                InitiatedByName = activityRunProfileExecutionItem.Activity?.InitiatedByName,
                // Store external ID as string to enable linking change history even after CSO deletion
                // Use ToStringNoName() to match the format used in deletion changes. The guarded read
                // throws a diagnostic error on a duplicated anchor, which the caller records per object (#1386).
                DeletedObjectExternalId = GetSingleExternalIdAttributeValue(connectedSystemObject)?.ToStringNoName()
            };

            // the change object will be persisted with the activity Run Profile execution item further up the stack.
            // we just need to associate the change with the detail item.
            activityRunProfileExecutionItem.ConnectedSystemObjectChange = change;

            // Record attribute additions
            foreach (var pendingAttributeValueAddition in connectedSystemObject.PendingAttributeValueAdditions)
            {
                AddChangeAttributeValueObject(change, pendingAttributeValueAddition, ValueChangeType.Add);
            }

            // Record attribute removals
            foreach (var pendingAttributeValueRemoval in connectedSystemObject.PendingAttributeValueRemovals)
            {
                AddChangeAttributeValueObject(change, pendingAttributeValueRemoval, ValueChangeType.Remove);
            }
        }
        
        // we can now reset the pending attribute value lists
        connectedSystemObject.PendingAttributeValueAdditions = new List<ConnectedSystemObjectAttributeValue>();
        connectedSystemObject.PendingAttributeValueRemovals = new List<ConnectedSystemObjectAttributeValue>();
    }

    /// <summary>
    /// Causes all the Connected System Objects and their dependencies to be deleted for a Connected System.
    /// This includes: Pending Exports, CSO attribute values, change history, and disconnects CSOs from MVOs.
    /// It also removes every Delta Import starting point (#2715, #2724): each Partition's watermark, and the watermark the
    /// Connector keeps in the persisted connector data, so the next Delta Import reads every object. And it clears the
    /// import-incomplete marker (#2521): nothing is left of an import that stopped part-way for a synchronisation to misread.
    /// Once performed, an admin must then re-synchronise all connectors to re-calculate any metaverse and Connected System Object changes.
    /// </summary>
    /// <remarks>
    /// Only intended to be called by JIM.Service, i.e. this action should always be queued.
    /// That's why this method is lightweight and doesn't create its own activity; the result describes what the clear
    /// removed for the caller to record on it.
    /// </remarks>
    /// <param name="connectedSystemId">The unique identifier for the Connected System to clear.</param>
    /// <param name="deleteChangeHistory">Whether to delete change history for the cleared CSOs. Default: true (recommended for re-import scenarios).</param>
    /// <exception cref="InvalidOperationException">Thrown if the Connected System is being deleted.</exception>
    public async Task<ClearConnectedSystemResult> ClearConnectedSystemObjectsAsync(int connectedSystemId, bool deleteChangeHistory = true)
    {
        Log.Information("ClearConnectedSystemObjectsAsync: Starting for Connected System {Id}, deleteChangeHistory={DeleteHistory}",
            connectedSystemId, deleteChangeHistory);

        // Check for concurrency — don't clear if the system is being deleted. We only need the
        // Status scalar here, so use the lightweight Core retrieval variant.
        var connectedSystem = await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem == null)
        {
            Log.Warning("ClearConnectedSystemObjectsAsync: Connected System {Id} not found", connectedSystemId);
            throw new InvalidOperationException($"Connected System {connectedSystemId} not found.");
        }

        if (connectedSystem.Status == ConnectedSystemStatus.Deleting)
        {
            Log.Warning("ClearConnectedSystemObjectsAsync: Connected System {Id} is being deleted, cannot clear", connectedSystemId);
            throw new InvalidOperationException($"Connected System {connectedSystemId} is being deleted and cannot be cleared.");
        }

        // An empty Connector Space has nothing to read changes against, so no Delta Import starting point may survive
        // the clear (#2724): the next Delta Import must read every object, as it does for a Connected System that has
        // never been imported. Worked out before anything is removed, so a Connector that cannot say what its persisted
        // data holds fails the clear rather than leaving its watermark behind.
        var persistedConnectorDataAfterClear = RemoveImportWatermark(connectedSystem);

        // Removes every Connected System Object and its dependencies, records a post-clear reconciliation join record
        // (#1605) for every object joined at the moment of the clear, removes every Partition's Delta Import watermark
        // (#2715), and leaves the persisted connector data without its watermark, all in one transaction.
        var result = await Application.Repository.ConnectedSystems.ClearConnectorSpaceAsync(
            connectedSystemId, deleteChangeHistory, persistedConnectorDataAfterClear);
        result.ImportWatermarkRemoved = connectedSystem.PersistedConnectorData != persistedConnectorDataAfterClear;

        // Keep the instance in step with the database: on the Worker's tracking context it is the tracked one, and a later
        // save must not mistake the old value for the current one.
        connectedSystem.PersistedConnectorData = persistedConnectorDataAfterClear;

        // The clear took the import-incomplete marker down with the objects it was about (#2521).
        connectedSystem.ImportIncompleteSince = null;

        // Arm the stranded-value sweep (#1549) with this clear's UTC time: the clear just hard-deleted every
        // Connected System Object of this system without obsoletion, so any Metaverse attribute value it
        // contributed survives with live provenance and no joined Connected System Object of this system.
        // The sweep only runs once a Full Import of this system has completed successfully later than this
        // timestamp (#1605), so a Full Synchronisation run before the re-import cannot mistake an empty or
        // half-rebuilt Connector Space for a genuine departure.
        await Application.Repository.ConnectedSystems.SetStrandedValueSweepArmedAtAsync(connectedSystemId, DateTime.UtcNow);

        Log.Information("ClearConnectedSystemObjectsAsync: Completed for Connected System {Id}. Removed {PendingExports} Pending Exports, {Csos} CSOs and " +
            "{PartitionWatermarks} Partition Delta Import watermark(s) (Connected System Delta Import watermark removed: {ImportWatermarkRemoved}); recorded {JoinRecords} for post-clear reconciliation",
            connectedSystemId, result.PendingExportsRemoved, result.ConnectedSystemObjectsRemoved, result.PartitionWatermarksRemoved,
            result.ImportWatermarkRemoved, result.JoinRecordsWritten);

        return result;
    }

    /// <summary>
    /// The Connected System's persisted connector data without its Delta Import watermark (#2724), as its Connector says:
    /// only the Connector knows which part of the data is the watermark. A Connector that keeps no watermark there
    /// (<see cref="IConnectorImportWatermark"/> not implemented) has nothing removed: the LDAP Connector keeps its
    /// watermarks per Partition, and its persisted data is its record of the directory, the pinned domain controller
    /// included, which the next run needs.
    /// </summary>
    private string? RemoveImportWatermark(ConnectedSystem connectedSystem)
    {
        if (connectedSystem.PersistedConnectorData is not { } persistedConnectorData)
            return null;

        return CreateConnector(connectedSystem) is IConnectorImportWatermark watermarkConnector
            ? watermarkConnector.RemoveImportWatermark(persistedConnectorData, Log.Logger)
            : persistedConnectorData;
    }

    /// <summary>
    /// Sets or clears the stranded-value sweep arming (#1549/#1605) on a Connected System. Public wrapper
    /// over the repository's narrow status-mark update, so callers above the application layer never reach
    /// the repository directly.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose arming is being set.</param>
    /// <param name="armedAt">The UTC time the sweep was armed, or null to clear the arming.</param>
    public async Task SetStrandedValueSweepArmedAtAsync(int connectedSystemId, DateTime? armedAt)
    {
        await Application.Repository.ConnectedSystems.SetStrandedValueSweepArmedAtAsync(connectedSystemId, armedAt);
    }
        
    /// <summary>
    /// Creates the necessary attribute change audit item for when a CSO is created, updated, or deleted, and adds it to the change object.
    /// </summary>
    /// <param name="connectedSystemObjectChange">The ConnectedSystemObjectChange that's associated with a ActivityRunProfileExecutionItem (the audit object for a sync run).</param>
    /// <param name="connectedSystemObjectAttributeValue">The attribute and value pair for the new value.</param>
    /// <param name="valueChangeType">The type of change, i.e. CREATE/UPDATE/DELETE.</param>
    private static void AddChangeAttributeValueObject(ConnectedSystemObjectChange connectedSystemObjectChange, ConnectedSystemObjectAttributeValue connectedSystemObjectAttributeValue, ValueChangeType valueChangeType)
    {
        // A value holding nothing in any column has nothing to record (#2183). Some other component stored it, so removing
        // it records no value change and does not error the object; it is checked before the attribute change is created,
        // so the history is not left with an attribute change that has no values. An addition holding nothing is still
        // reported as corrupt below: nothing should be adding one.
        if (valueChangeType == ValueChangeType.Remove && connectedSystemObjectAttributeValue.HeldDataType() == null)
        {
            Log.Warning("AddChangeAttributeValueObject: Connected System Object {CsoId} had a value of attribute {AttributeName} " +
                "({AttributeType}) that held nothing; its removal records no value change. Such a value is stored only by a fault " +
                "elsewhere.",
                connectedSystemObjectChange.ConnectedSystemObjectId ?? connectedSystemObjectChange.DeletedConnectedSystemObjectId,
                LogSanitiser.Sanitise(connectedSystemObjectAttributeValue.Attribute.Name),
                connectedSystemObjectAttributeValue.Attribute.Type);
            return;
        }

        var attributeChange = connectedSystemObjectChange.AttributeChanges.SingleOrDefault(ac => ac.Attribute!.Id == connectedSystemObjectAttributeValue.Attribute.Id);
        if (attributeChange == null)
        {
            // create the attribute change object that provides an audit trail of changes to a cso's attributes
            attributeChange = new ConnectedSystemObjectChangeAttribute
            {
                Attribute = connectedSystemObjectAttributeValue.Attribute,
                AttributeId = connectedSystemObjectAttributeValue.Attribute.Id,
                AttributeName = connectedSystemObjectAttributeValue.Attribute.Name,
                AttributeType = connectedSystemObjectAttributeValue.Attribute.Type,
                AttributePlurality = connectedSystemObjectAttributeValue.Attribute.AttributePlurality,
                ConnectedSystemChange = connectedSystemObjectChange
            };
            connectedSystemObjectChange.AttributeChanges.Add(attributeChange);
        }

        // A value removed because it was stored while its attribute had another data type (#2128) holds nothing in the
        // column of the attribute's current type. It is recorded as the value it was, so the history says what went,
        // rather than reported as corrupt. Only a removal can be one: nothing adds a value under a type it no longer has.
        var recordedType = valueChangeType == ValueChangeType.Remove &&
                           !connectedSystemObjectAttributeValue.HoldsValueOfType(connectedSystemObjectAttributeValue.Attribute.Type) &&
                           connectedSystemObjectAttributeValue.HeldDataType() is { } heldType
            ? heldType
            : connectedSystemObjectAttributeValue.Attribute.Type;

        switch (recordedType)
        {
            case AttributeDataType.Text when connectedSystemObjectAttributeValue.StringValue != null:
                attributeChange.ValueChanges.Add(new ConnectedSystemObjectChangeAttributeValue(attributeChange, valueChangeType, connectedSystemObjectAttributeValue.StringValue));
                break;
            case AttributeDataType.Number when connectedSystemObjectAttributeValue.IntValue != null:
                attributeChange.ValueChanges.Add(new ConnectedSystemObjectChangeAttributeValue(attributeChange, valueChangeType, (int)connectedSystemObjectAttributeValue.IntValue));
                break;
            case AttributeDataType.LongNumber when connectedSystemObjectAttributeValue.LongValue != null:
                attributeChange.ValueChanges.Add(new ConnectedSystemObjectChangeAttributeValue(attributeChange, valueChangeType, (long)connectedSystemObjectAttributeValue.LongValue));
                break;
            case AttributeDataType.Decimal when connectedSystemObjectAttributeValue.DecimalValue != null:
                attributeChange.ValueChanges.Add(new ConnectedSystemObjectChangeAttributeValue(attributeChange, valueChangeType, connectedSystemObjectAttributeValue.DecimalValue.Value));
                break;
            case AttributeDataType.Guid when connectedSystemObjectAttributeValue.GuidValue != null:
                attributeChange.ValueChanges.Add(new ConnectedSystemObjectChangeAttributeValue(attributeChange, valueChangeType, (Guid)connectedSystemObjectAttributeValue.GuidValue));
                break;
            case AttributeDataType.Boolean when connectedSystemObjectAttributeValue.BoolValue != null:
                attributeChange.ValueChanges.Add(new ConnectedSystemObjectChangeAttributeValue(attributeChange, valueChangeType, (bool)connectedSystemObjectAttributeValue.BoolValue));
                break;
            case AttributeDataType.DateTime when connectedSystemObjectAttributeValue.DateTimeValue.HasValue:
                attributeChange.ValueChanges.Add(new ConnectedSystemObjectChangeAttributeValue(attributeChange, valueChangeType, connectedSystemObjectAttributeValue.DateTimeValue.Value));
                break;
            case AttributeDataType.Binary when connectedSystemObjectAttributeValue.ByteValue != null:
                attributeChange.ValueChanges.Add(new ConnectedSystemObjectChangeAttributeValue(attributeChange, valueChangeType, true, connectedSystemObjectAttributeValue.ByteValue.Length));
                break;
            case AttributeDataType.Reference when connectedSystemObjectAttributeValue.ReferenceValue != null && connectedSystemObjectAttributeValue.ReferenceValue.Id != Guid.Empty:
                // Reference resolved to a CSO with a known ID. Store the FK relationship for a clickable
                // link in the UI. Also preserve the DN/identifier in StringValue so that if the FK is
                // nulled out during bulk persistence (referenced CSO in a later batch hasn't been persisted
                // yet), the UI can still display meaningful text instead of "(identifier not recorded)".
                var changeValue = new ConnectedSystemObjectChangeAttributeValue(attributeChange, valueChangeType, connectedSystemObjectAttributeValue.ReferenceValue);
                if (!string.IsNullOrEmpty(connectedSystemObjectAttributeValue.UnresolvedReferenceValue))
                    changeValue.StringValue = connectedSystemObjectAttributeValue.UnresolvedReferenceValue;
                attributeChange.ValueChanges.Add(changeValue);
                break;
            case AttributeDataType.Reference when connectedSystemObjectAttributeValue.ReferenceValueId.HasValue && connectedSystemObjectAttributeValue.ReferenceValueId.Value != Guid.Empty:
                // ReferenceValueId is set but the navigation property was cleared (e.g., by EF Core
                // change tracking during bulk COPY persistence). Create a stub CSO with just the ID
                // so the change record can carry the FK through to persistence.
                var stubCso = new ConnectedSystemObject { Id = connectedSystemObjectAttributeValue.ReferenceValueId.Value };
                var changeValueFromFk = new ConnectedSystemObjectChangeAttributeValue(attributeChange, valueChangeType, stubCso);
                if (!string.IsNullOrEmpty(connectedSystemObjectAttributeValue.UnresolvedReferenceValue))
                    changeValueFromFk.StringValue = connectedSystemObjectAttributeValue.UnresolvedReferenceValue;
                attributeChange.ValueChanges.Add(changeValueFromFk);
                break;
            case AttributeDataType.Reference when connectedSystemObjectAttributeValue.UnresolvedReferenceValue != null:
                // Store the raw DN/identifier for display in the UI. The reference could not be resolved
                // to a CSO (referenced object may be out of container scope).
                attributeChange.ValueChanges.Add(new ConnectedSystemObjectChangeAttributeValue(attributeChange, valueChangeType, connectedSystemObjectAttributeValue.UnresolvedReferenceValue));
                break;
            case AttributeDataType.NotSet:
                // The attribute has no data type configured; we cannot record a typed value change for it.
                throw new InvalidDataException(
                    $"AddChangeAttributeValueObject: attribute '{connectedSystemObjectAttributeValue.Attribute.Name}' has no data type configured (NotSet); cannot record a Connected System Object change for it.");
            default:
                // Reached when a *known*, switch-handled data type's value holder was unexpectedly null (a corrupt
                // attribute value), or when the AttributeDataType enum has gained a member this switch does not yet
                // handle. The message distinguishes the two; the exception type is the same InvalidDataException
                // either way, as for NotSet above.
                throw Enum.IsDefined(connectedSystemObjectAttributeValue.Attribute.Type)
                    ? new InvalidDataException(
                        $"AddChangeAttributeValueObject: attribute '{connectedSystemObjectAttributeValue.Attribute.Name}' of type '{connectedSystemObjectAttributeValue.Attribute.Type}' has no value; the Connected System Object attribute value is corrupt.")
                    : new InvalidDataException(
                        $"AddChangeAttributeValueObject: attribute '{connectedSystemObjectAttributeValue.Attribute.Name}' has an unhandled data type '{connectedSystemObjectAttributeValue.Attribute.Type}' for Connected System Object change tracking.");
        }
    }

    public async Task<bool> IsObjectTypeAttributeBeingReferencedAsync(ConnectedSystemObjectTypeAttribute connectedSystemObjectTypeAttribute)
    {
        return await Application.Repository.ConnectedSystems.IsObjectTypeAttributeBeingReferencedAsync(connectedSystemObjectTypeAttribute);
    }

    /// <summary>
    /// Validates and applies an administrator's override of a Connected System attribute's data type, the one rule set
    /// the portal's Schema tab and the REST API (and so PowerShell) share. The attribute is changed in memory only; the
    /// caller persists it through its own audited save.
    /// </summary>
    /// <remarks>
    /// The data type may only be overridden where the Connector says its schema cannot state one definitively, and
    /// only while nothing has been built on the type JIM inferred. A delimited file names no types at all; Oracle has
    /// a single numeric type, so NUMBER(10) may be a whole number, a counter or a fractional figure and only the
    /// administrator knows which (#1354). By the Boolean rule (#2153) a Boolean holds one value, so an override to
    /// Boolean also makes the attribute single-valued.
    /// </remarks>
    public async Task<AttributeTypeOverrideResult> OverrideAttributeTypeAsync(
        ConnectedSystem connectedSystem,
        ConnectedSystemObjectTypeAttribute attribute,
        AttributeDataType newType)
    {
        ArgumentNullException.ThrowIfNull(connectedSystem);
        ArgumentNullException.ThrowIfNull(attribute);

        if (newType == AttributeDataType.NotSet)
            return AttributeTypeOverrideResult.Refused(
                "An attribute's data type cannot be set to NotSet. Choose the type the Connected System actually holds.");

        // An absent Connector Definition is treated as not supporting the override: refusing a change JIM cannot
        // justify is always safer than applying one it cannot check.
        if (connectedSystem.ConnectorDefinition?.SupportsUserSelectedAttributeTypes != true)
            return AttributeTypeOverrideResult.Refused(
                $"The '{connectedSystem.ConnectorDefinition?.Name ?? connectedSystem.Name}' Connector states each attribute's data type from the " +
                "Connected System's own schema, so it cannot be overridden.");

        if (newType != attribute.Type && await IsObjectTypeAttributeBeingReferencedAsync(attribute))
            return AttributeTypeOverrideResult.Refused(
                $"The data type of attribute '{attribute.Name}' cannot be changed because it is referenced by a Synchronisation Rule, or already holds values. " +
                "Changing it would reinterpret data imported under the previous type. Remove the references, or clear the Connected System Objects, and try again.");

        attribute.Type = newType;

        // Recorded, not inferred from the value being different: a schema refresh must leave this type alone even
        // where the administrator happened to choose what discovery would have picked anyway, because the
        // Connector's inference can change between releases.
        attribute.TypeSetByAdministrator = true;

        var plurality = AttributeDataTypeCapabilities.Constrain(newType, attribute.AttributePlurality);
        var madeSingleValued = plurality != attribute.AttributePlurality;
        attribute.AttributePlurality = plurality;

        return AttributeTypeOverrideResult.Applied(madeSingleValued);
    }

    /// <summary>
    /// Validates and applies an administrator's choice of whether a Connected System attribute holds one value or
    /// several, the one rule set the portal's Schema tab and the REST API (and so PowerShell) share. The attribute is
    /// changed in memory only; the caller persists it through its own audited save.
    /// </summary>
    /// <remarks>
    /// Plurality may only be set where the Connector says its schema cannot state it: a delimited file's header names
    /// columns and nothing more, so only the administrator knows which hold delimited sets (#2186). It follows the same
    /// lock as a data type override, since reading a cell as several values instead of one (or the reverse)
    /// reinterprets what was imported and what a Synchronisation Rule was validated against. By the Boolean rule
    /// (#2153) a Boolean holds one value, so it cannot be made multi-valued. Call this after any type override in the
    /// same edit, so the type checked is the one the attribute will have.
    /// </remarks>
    public async Task<AttributePluralityOverrideResult> OverrideAttributePluralityAsync(
        ConnectedSystem connectedSystem,
        ConnectedSystemObjectTypeAttribute attribute,
        AttributePlurality newPlurality)
    {
        ArgumentNullException.ThrowIfNull(connectedSystem);
        ArgumentNullException.ThrowIfNull(attribute);

        // An absent Connector Definition is treated as not supporting the override, as for a type override.
        if (connectedSystem.ConnectorDefinition?.SupportsUserSelectedAttributePlurality != true)
            return AttributePluralityOverrideResult.Refused(
                $"The '{connectedSystem.ConnectorDefinition?.Name ?? connectedSystem.Name}' Connector states whether each attribute holds one value " +
                "or several from the Connected System's own schema, so it cannot be overridden.");

        if (!AttributeDataTypeCapabilities.IsPermitted(attribute.Type, newPlurality))
            return AttributePluralityOverrideResult.Refused(
                $"Attribute '{attribute.Name}' cannot be made multi-valued. {AttributeDataTypeCapabilities.MultiValuedBooleanRule}");

        if (newPlurality != attribute.AttributePlurality && await IsObjectTypeAttributeBeingReferencedAsync(attribute))
            return AttributePluralityOverrideResult.Refused(
                $"Whether attribute '{attribute.Name}' holds one value or several cannot be changed because it is referenced by a Synchronisation Rule, " +
                "or already holds values. Changing it would reinterpret data already imported. Remove the references, or clear the Connected System " +
                "Objects, and try again.");

        attribute.AttributePlurality = newPlurality;

        // Recorded, not inferred from the value being different, for the same reason as a type override: a schema
        // refresh must leave the administrator's choice alone even where it matches what discovery found.
        attribute.PluralitySetByAdministrator = true;

        return AttributePluralityOverrideResult.Applied();
    }
    #endregion

    #region Connected System Partitions
    // Partition and container writes change the system's import scope, which is configuration: every mutation is
    // recorded with an Activity and a versioned snapshot via ExecuteScopeConfigurationChangeAsync. There are
    // deliberately no activity-less overloads, so any future caller inherits capture automatically.

    /// <summary>
    /// Creates a Connected System Partition, recording the change with an Activity and a versioned configuration
    /// snapshot of the owning Connected System.
    /// </summary>
    public async Task CreateConnectedSystemPartitionAsync(ConnectedSystemPartition connectedSystemPartition, int connectedSystemId, MetaverseObject? initiatedBy)
    {
        if (connectedSystemPartition == null)
            throw new ArgumentNullException(nameof(connectedSystemPartition));

        await ExecuteScopeConfigurationChangeAsync(
            connectedSystemId,
            $"Create partition: {connectedSystemPartition.Name}",
            () => Application.Repository.ConnectedSystems.CreateConnectedSystemPartitionAsync(connectedSystemPartition),
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy));
    }

    public async Task<IList<ConnectedSystemPartition>> GetConnectedSystemPartitionsAsync(ConnectedSystem connectedSystem)
    {
        if (connectedSystem == null)
            throw new ArgumentNullException(nameof(connectedSystem));

        var partitions = await Application.Repository.ConnectedSystems.GetConnectedSystemPartitionsAsync(connectedSystem);

        foreach (var partition in partitions)
            ContainerObjectCounts.RecalculateSubtreeTotals(partition);

        return partitions;
    }

    public async Task<ConnectedSystemPartition?> GetConnectedSystemPartitionAsync(int id, bool withChangeTracking = false)
    {
        var partition = await Application.Repository.ConnectedSystems.GetConnectedSystemPartitionAsync(id, withChangeTracking);
        if (partition != null)
            ContainerObjectCounts.RecalculateSubtreeTotals(partition);

        return partition;
    }

    /// <summary>
    /// Updates a Connected System Partition (e.g. its import-scope selection), recording the change with an Activity
    /// and a versioned configuration snapshot of the owning Connected System.
    /// </summary>
    public async Task UpdateConnectedSystemPartitionAsync(ConnectedSystemPartition partition, int connectedSystemId, MetaverseObject? initiatedBy)
    {
        if (partition == null)
            throw new ArgumentNullException(nameof(partition));

        await ExecuteScopeConfigurationChangeAsync(
            connectedSystemId,
            $"Update partition: {partition.Name}",
            () => UpdateConnectedSystemPartitionAndItsWatermarkAsync(partition, connectedSystemId),
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy));
    }

    /// <summary>
    /// Updates a Connected System Partition (initiated by API key), recording the change with an Activity and a
    /// versioned configuration snapshot of the owning Connected System.
    /// </summary>
    public async Task UpdateConnectedSystemPartitionAsync(ConnectedSystemPartition partition, int connectedSystemId, ApiKey initiatedByApiKey)
    {
        if (partition == null)
            throw new ArgumentNullException(nameof(partition));

        await ExecuteScopeConfigurationChangeAsync(
            connectedSystemId,
            $"Update partition: {partition.Name}",
            () => UpdateConnectedSystemPartitionAndItsWatermarkAsync(partition, connectedSystemId),
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));
    }

    /// <summary>
    /// Saves a Partition, then removes its Delta Import watermark if the save left it deselected (#2715, Decision 5;
    /// see <see cref="RemoveWatermarksOfDeselectedPartitionsAsync"/>).
    /// </summary>
    private async Task UpdateConnectedSystemPartitionAndItsWatermarkAsync(ConnectedSystemPartition partition, int connectedSystemId)
    {
        await Application.Repository.ConnectedSystems.UpdateConnectedSystemPartitionAsync(partition);
        await RemoveWatermarksOfDeselectedPartitionsAsync(connectedSystemId);
    }

    /// <summary>
    /// Deletes a Connected System Partition, recording the change with an Activity and a versioned configuration
    /// snapshot of the owning Connected System.
    /// </summary>
    public async Task DeleteConnectedSystemPartitionAsync(ConnectedSystemPartition connectedSystemPartition, int connectedSystemId, MetaverseObject? initiatedBy)
    {
        if (connectedSystemPartition == null)
            throw new ArgumentNullException(nameof(connectedSystemPartition));

        await ExecuteScopeConfigurationChangeAsync(
            connectedSystemId,
            $"Delete partition: {connectedSystemPartition.Name}",
            () => Application.Repository.ConnectedSystems.DeleteConnectedSystemPartitionAsync(connectedSystemPartition),
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy));
    }
    #endregion

    #region Connected System Containers
    /// <summary>
    /// Used to create a top-level container (optionally with children), when the connector does not implement Partitions.
    /// If the connector implements Partitions, then use CreateConnectedSystemPartitionAsync and add the container to that.
    /// The change is recorded with an Activity and a versioned configuration snapshot of the owning Connected System.
    /// </summary>
    public async Task CreateConnectedSystemContainerAsync(ConnectedSystemContainer connectedSystemContainer, int connectedSystemId, MetaverseObject? initiatedBy)
    {
        if (connectedSystemContainer == null)
            throw new ArgumentNullException(nameof(connectedSystemContainer));

        await ExecuteScopeConfigurationChangeAsync(
            connectedSystemId,
            $"Create container: {connectedSystemContainer.Name}",
            () => Application.Repository.ConnectedSystems.CreateConnectedSystemContainerAsync(connectedSystemContainer),
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy));
    }

    public async Task<IList<ConnectedSystemContainer>> GetConnectedSystemContainersAsync(ConnectedSystem connectedSystem)
    {
        if (connectedSystem == null)
            throw new ArgumentNullException(nameof(connectedSystem));

        return await Application.Repository.ConnectedSystems.GetConnectedSystemContainersAsync(connectedSystem);
    }

    public async Task<ConnectedSystemContainer?> GetConnectedSystemContainerAsync(int id)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemContainerAsync(id);
    }

    /// <summary>
    /// Names the given Containers, for a surface holding their ids and needing to render them. Ids that no longer
    /// resolve are absent from the result rather than faked, so a caller can say plainly that a Container has
    /// gone rather than inventing a name for it.
    /// </summary>
    public async Task<List<ConnectedSystemContainerSummary>> GetConnectedSystemContainerSummariesAsync(IReadOnlyCollection<int> containerIds)
    {
        ArgumentNullException.ThrowIfNull(containerIds);
        return await Application.Repository.ConnectedSystems.GetConnectedSystemContainerSummariesAsync(containerIds);
    }

    /// <summary>
    /// Updates a Connected System Container (e.g. its import-scope selection), recording the change with an Activity
    /// and a versioned configuration snapshot of the owning Connected System.
    /// </summary>
    public async Task UpdateConnectedSystemContainerAsync(ConnectedSystemContainer container, int connectedSystemId, MetaverseObject? initiatedBy)
    {
        if (container == null)
            throw new ArgumentNullException(nameof(container));

        await ExecuteScopeConfigurationChangeAsync(
            connectedSystemId,
            $"Update container: {container.Name}",
            () => Application.Repository.ConnectedSystems.UpdateConnectedSystemContainerAsync(container),
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy));
    }

    /// <summary>
    /// Updates a Connected System Container (initiated by API key), recording the change with an Activity and a
    /// versioned configuration snapshot of the owning Connected System.
    /// </summary>
    public async Task UpdateConnectedSystemContainerAsync(ConnectedSystemContainer container, int connectedSystemId, ApiKey initiatedByApiKey)
    {
        if (container == null)
            throw new ArgumentNullException(nameof(container));

        await ExecuteScopeConfigurationChangeAsync(
            connectedSystemId,
            $"Update container: {container.Name}",
            () => Application.Repository.ConnectedSystems.UpdateConnectedSystemContainerAsync(container),
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));
    }

    /// <summary>
    /// A Connected System's Container Scope as canonical Advanced Mode text, or null where the Connected System
    /// does not exist.
    /// </summary>
    public async Task<string?> GetContainerScopeTextAsync(int connectedSystemId)
    {
        var connectedSystem = await Application.Repository.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId);

        return connectedSystem == null
            ? null
            : ContainerScopeText.Project(connectedSystem.Partitions ?? []);
    }

    /// <summary>
    /// Replaces a Connected System's whole Container Scope with the statements in a piece of text, recording the
    /// change with an Activity and a versioned configuration snapshot.
    /// </summary>
    /// <remarks>
    /// The whole scope is one configuration change and is saved as one, exactly as the portal's tree is: an
    /// administrator restating a hierarchy has made a single decision about what JIM manages, and recording it as
    /// a Container's worth of separate changes would leave a change history nobody can read a decision out of.
    /// </remarks>
    /// <returns>Null where the Connected System does not exist.</returns>
    public async Task<ContainerScopeTextApplyResult?> ApplyContainerScopeTextAsync(
        int connectedSystemId,
        string? text,
        MetaverseObject? initiatedBy) =>
        await ApplyContainerScopeTextAsync(connectedSystemId, text,
            connectedSystem => UpdateConnectedSystemAsync(connectedSystem, initiatedBy));

    /// <summary>
    /// Replaces a Connected System's whole Container Scope with the statements in a piece of text (initiated by API
    /// key), recording the change with an Activity and a versioned configuration snapshot.
    /// </summary>
    /// <returns>Null where the Connected System does not exist.</returns>
    public async Task<ContainerScopeTextApplyResult?> ApplyContainerScopeTextAsync(
        int connectedSystemId,
        string? text,
        ApiKey initiatedByApiKey) =>
        await ApplyContainerScopeTextAsync(connectedSystemId, text,
            connectedSystem => UpdateConnectedSystemAsync(connectedSystem, initiatedByApiKey));

    private async Task<ContainerScopeTextApplyResult?> ApplyContainerScopeTextAsync(
        int connectedSystemId,
        string? text,
        Func<ConnectedSystem, Task> persistAsync)
    {
        var connectedSystem = await Application.Repository.ConnectedSystems.GetConnectedSystemAsync(
            connectedSystemId, withChangeTracking: true);

        if (connectedSystem == null)
            return null;

        var partitions = connectedSystem.Partitions ?? [];
        var errors = ContainerScopeText.Apply(text, partitions);

        if (errors.Count > 0)
            return new ContainerScopeTextApplyResult { Errors = errors, Text = ContainerScopeText.Project(partitions) };

        await persistAsync(connectedSystem);

        return new ContainerScopeTextApplyResult { Errors = [], Text = ContainerScopeText.Project(partitions) };
    }

    /// <summary>
    /// Deletes a Connected System Container, recording the change with an Activity and a versioned configuration
    /// snapshot of the owning Connected System.
    /// </summary>
    public async Task DeleteConnectedSystemContainerAsync(ConnectedSystemContainer connectedSystemContainer, int connectedSystemId, MetaverseObject? initiatedBy)
    {
        if (connectedSystemContainer == null)
            throw new ArgumentNullException(nameof(connectedSystemContainer));

        await ExecuteScopeConfigurationChangeAsync(
            connectedSystemId,
            $"Delete container: {connectedSystemContainer.Name}",
            () => Application.Repository.ConnectedSystems.DeleteConnectedSystemContainerAsync(connectedSystemContainer),
            activity => Application.Activities.CreateActivityAsync(activity, initiatedBy));
    }

    /// <summary>
    /// Shared execution shape for partition/container configuration changes: create an Update Activity against the
    /// owning Connected System, persist the change, capture a versioned configuration snapshot (reloaded so it
    /// reflects persisted truth), then complete the Activity.
    /// </summary>
    private async Task ExecuteScopeConfigurationChangeAsync(
        int connectedSystemId,
        string message,
        Func<Task> persistAsync,
        Func<Activity, Task> createActivityAsync)
    {
        var connectedSystem = await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);

        // The activity targets the owning Connected System (whose configuration changed), so the operation is always
        // Update; whether a partition/container was created, updated or deleted is carried by the message.
        var activity = new Activity
        {
            TargetName = connectedSystem?.Name ?? "Unknown",
            TargetType = ActivityTargetType.ConnectedSystem,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConnectedSystemId = connectedSystemId,
            Message = message
        };
        await createActivityAsync(activity);

        await persistAsync();

        await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystemId);
        await Application.Activities.CompleteActivityAsync(activity);
    }
    #endregion

    #region Synchronisation Rule Mappings
    /// <summary>
    /// Gets all mappings for a Synchronisation Rule.
    /// </summary>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    public async Task<List<SyncRuleMapping>> GetSyncRuleMappingsAsync(int syncRuleId)
    {
        return await Application.Repository.ConnectedSystems.GetSyncRuleMappingsAsync(syncRuleId);
    }

    /// <summary>
    /// Gets a specific Synchronisation Rule mapping by ID.
    /// </summary>
    /// <param name="id">The unique identifier of the mapping.</param>
    public async Task<SyncRuleMapping?> GetSyncRuleMappingAsync(int id)
    {
        return await Application.Repository.ConnectedSystems.GetSyncRuleMappingAsync(id);
    }

    /// <summary>
    /// Validates that direct attribute mappings have compatible types and plurality.
    /// Expression-based sources are skipped as their output type cannot be statically determined.
    /// </summary>
    /// <param name="mapping">The mapping to validate.</param>
    /// <exception cref="ArgumentException">Thrown when attribute types are incompatible or plurality is invalid.</exception>
    private static void ValidateMappingTypeCompatibility(SyncRuleMapping mapping)
    {
        foreach (var source in mapping.Sources)
        {
            // Skip expression-based sources - output type cannot be statically determined
            if (!string.IsNullOrWhiteSpace(source.Expression))
                continue;

            // Determine source and target attribute details based on Synchronisation Rule direction
            string? sourceAttrName;
            AttributeDataType sourceType;
            AttributePlurality sourcePlurality;
            string? targetAttrName;
            AttributeDataType targetType;
            AttributePlurality targetPlurality;

            if (source.ConnectedSystemAttribute != null && mapping.TargetMetaverseAttribute != null)
            {
                // Import: CS attribute -> MV attribute
                sourceAttrName = source.ConnectedSystemAttribute.Name;
                sourceType = source.ConnectedSystemAttribute.Type;
                sourcePlurality = source.ConnectedSystemAttribute.AttributePlurality;
                targetAttrName = mapping.TargetMetaverseAttribute.Name;
                targetType = mapping.TargetMetaverseAttribute.Type;
                targetPlurality = mapping.TargetMetaverseAttribute.AttributePlurality;
            }
            else if (source.MetaverseAttribute != null && mapping.TargetConnectedSystemAttribute != null)
            {
                // Export: MV attribute -> CS attribute
                sourceAttrName = source.MetaverseAttribute.Name;
                sourceType = source.MetaverseAttribute.Type;
                sourcePlurality = source.MetaverseAttribute.AttributePlurality;
                targetAttrName = mapping.TargetConnectedSystemAttribute.Name;
                targetType = mapping.TargetConnectedSystemAttribute.Type;
                targetPlurality = mapping.TargetConnectedSystemAttribute.AttributePlurality;
            }
            else
            {
                // Cannot determine source/target pair - skip validation for this source
                continue;
            }

            // Reject NotSet types - indicates schema issues
            if (sourceType == AttributeDataType.NotSet)
                throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.MappingSourceTypeNotSet), sourceAttrName));

            if (targetType == AttributeDataType.NotSet)
                throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.MappingTargetTypeNotSet), targetAttrName));

            // Validate type compatibility
            if (sourceType != targetType)
                throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.MappingTypeMismatch),
                    sourceAttrName, sourceType.ToString(), targetAttrName, targetType.ToString()));

            // Multi-valued to single-valued is permitted at configuration time (#435). At runtime, if a
            // source holds more than one value for a single-valued target, the attribute is skipped and a
            // MultiValuedToSingleValued RPEI error is raised (a single value flows normally).
        }
    }

    /// <summary>
    /// Validates that export Attribute Flow mappings do not target read-only attributes.
    /// Read-only attributes (system-managed, constructed, back-links) cannot be written to
    /// and will cause export failures at runtime.
    /// <para>
    /// <see cref="AttributeWritability.WritableOnCreate"/> is deliberately permitted: the value has to
    /// flow during provisioning or the object can never be created. Keeping it out of Update Pending
    /// Exports is enforced on the export path by <see cref="SyncRuleMapping.FlowsOnUpdateExport"/>,
    /// not here.
    /// </para>
    /// </summary>
    /// <param name="mapping">The mapping to validate.</param>
    /// <exception cref="ArgumentException">Thrown when the target attribute is read-only.</exception>
    private static void ValidateMappingWritability(SyncRuleMapping mapping)
    {
        // only applies to export rules (target is a Connected System attribute)
        if (mapping.TargetConnectedSystemAttribute == null)
            return;

        if (mapping.TargetConnectedSystemAttribute.Writability == AttributeWritability.ReadOnly)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.MappingTargetReadOnly), mapping.TargetConnectedSystemAttribute.Name));
    }

    /// <summary>
    /// The rejection message for a second Attribute Flow targeting an attribute the Synchronisation Rule already
    /// flows to (#1532). Names the sanctioned alternatives, so the administrator is told how to express the
    /// intent rather than merely refused.
    /// </summary>
    private static JimMessage BuildDuplicateMappingTargetMessage(string? syncRuleName, string targetAttributeName) =>
        string.IsNullOrWhiteSpace(syncRuleName)
            ? Msg.Create(nameof(CsText.DuplicateMappingTargetUnnamed), targetAttributeName)
            : Msg.Create(nameof(CsText.DuplicateMappingTargetNamed), syncRuleName, targetAttributeName);

    /// <summary>
    /// Validates that no other mapping on the same Synchronisation Rule already targets this mapping's target
    /// attribute (#1532). The engine evaluates one mapping per target attribute, so a same-rule duplicate is
    /// representable in configuration but never honoured: the lower-priority mapping silently never contributes.
    /// Refusing the configuration is the honest answer. Disabled mappings count as duplicates too, because a
    /// disabled duplicate re-enabled later would recreate the trap.
    /// </summary>
    /// <param name="mapping">The mapping being created or updated; excluded from the collision check by its id.</param>
    /// <exception cref="ArgumentException">Another mapping on the rule already targets the same attribute.</exception>
    private async Task ValidateNoDuplicateMappingTargetAsync(SyncRuleMapping mapping)
    {
        var syncRuleId = mapping.SyncRule?.Id ?? mapping.SyncRuleId;
        if (syncRuleId == 0)
            return; // a rule still being composed has no persisted mappings; the whole-rule save path validates its collection

        var targetMetaverseAttributeId = mapping.ResolveTargetMetaverseAttributeId();
        var targetConnectedSystemAttributeId = mapping.ResolveTargetConnectedSystemAttributeId();
        if (targetMetaverseAttributeId == null && targetConnectedSystemAttributeId == null)
            return; // no target yet; the model's own validation owns that problem

        var existingMappings = await Application.Repository.ConnectedSystems.GetSyncRuleMappingsAsync(syncRuleId);
        var duplicate = existingMappings.FirstOrDefault(existing =>
            existing.Id != mapping.Id &&
            ((targetMetaverseAttributeId != null &&
              existing.ResolveTargetMetaverseAttributeId() == targetMetaverseAttributeId) ||
             (targetConnectedSystemAttributeId != null &&
              existing.ResolveTargetConnectedSystemAttributeId() == targetConnectedSystemAttributeId)));
        if (duplicate == null)
            return;

        var targetAttributeName = mapping.TargetMetaverseAttribute?.Name
            ?? mapping.TargetConnectedSystemAttribute?.Name
            ?? duplicate.TargetMetaverseAttribute?.Name
            ?? duplicate.TargetConnectedSystemAttribute?.Name
            ?? $"ID {targetMetaverseAttributeId ?? targetConnectedSystemAttributeId}";
        var refusal = LocalisedExceptions.Argument(BuildDuplicateMappingTargetMessage(mapping.SyncRule?.Name, targetAttributeName));
        Log.Warning("ValidateNoDuplicateMappingTargetAsync: rejecting mapping; {Message}", LogSanitiser.Sanitise(refusal.Message));
        throw refusal;
    }

    /// <summary>
    /// The whole-rule-save sibling of <see cref="ValidateNoDuplicateMappingTargetAsync"/> (#1532): rejects a
    /// Synchronisation Rule whose Attribute Flow collection targets the same attribute twice, since the portal
    /// composes mappings in-memory and saves the whole rule. The collection is validated rather than the
    /// database, because the save replaces the collection.
    /// </summary>
    /// <exception cref="ArgumentException">Two mappings on the rule target the same attribute.</exception>
    private static void ValidateNoDuplicateMappingTargets(SyncRule syncRule)
    {
        var duplicateTargetGroup = syncRule.AttributeFlowRules
            .Select(mapping => new
            {
                Mapping = mapping,
                MetaverseTargetId = mapping.ResolveTargetMetaverseAttributeId(),
                ConnectedSystemTargetId = mapping.ResolveTargetConnectedSystemAttributeId()
            })
            .Where(candidate => candidate.MetaverseTargetId != null || candidate.ConnectedSystemTargetId != null)
            .GroupBy(candidate => (candidate.MetaverseTargetId, candidate.ConnectedSystemTargetId))
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateTargetGroup == null)
            return;

        var targetAttributeName = duplicateTargetGroup
            .Select(candidate => candidate.Mapping.TargetMetaverseAttribute?.Name ?? candidate.Mapping.TargetConnectedSystemAttribute?.Name)
            .FirstOrDefault(name => name != null)
            ?? $"ID {duplicateTargetGroup.Key.MetaverseTargetId ?? duplicateTargetGroup.Key.ConnectedSystemTargetId}";
        var refusal = LocalisedExceptions.Argument(BuildDuplicateMappingTargetMessage(syncRule.Name, targetAttributeName));
        Log.Warning("CreateOrUpdateSyncRuleAsync: rejecting Synchronisation Rule; {Message}", LogSanitiser.Sanitise(refusal.Message));
        throw refusal;
    }

    /// <summary>
    /// Creates a new Synchronisation Rule mapping.
    /// </summary>
    /// <param name="mapping">The mapping to create.</param>
    /// <param name="initiatedBy">The user who initiated the creation.</param>
    public async Task CreateSyncRuleMappingAsync(SyncRuleMapping mapping, MetaverseObject? initiatedBy)
    {
        if (mapping == null)
            throw new ArgumentNullException(nameof(mapping));

        ValidateMappingTypeCompatibility(mapping);
        ValidateMappingWritability(mapping);
        await ValidateNoDuplicateMappingTargetAsync(mapping);
        // A generated mapping's uniqueness token settings (#242, Phase 3); a no-op when Generation is null.
        ValidateGeneratedMapping(mapping);
        ValidateKeepUnique(mapping);
        // Its exclusions (release 3): each must name a Connected System the value is exported to unchanged.
        await ValidateGeneratedValueExclusionsAsync(mapping);
        // Metaverse-Derived Attribute Flows (#1750): validate the dependency graph (cycles, unknown names, Reference
        // inputs/targets); a no-op, with no I/O, unless this is an import mapping whose expression reads mv.
        await EnsureDerivedFlowAllowedAsync(mapping);
        // Its expressions (#2055 Phase 3): refused if new or changed, otherwise only warned about. After the derived flow
        // check, which clears the mapping's save warnings.
        await EnsureAttributeFlowExpressionsAreValidAsync(mapping);
        // A Connector-defined Attribute flowed alongside the attribute it is realised through (#2756): warned about only.
        await StampConnectorDefinedAttributeOverlapWarningsAsync(mapping);
        await StampSharedExportAttributeWarningsAsync(mapping);

        Log.Debug("CreateSyncRuleMappingAsync() called for Synchronisation Rule {SyncRuleId}", mapping.SyncRule?.Id);

        var targetName = mapping.TargetMetaverseAttribute?.Name ?? mapping.TargetConnectedSystemAttribute?.Name ?? "Unknown";
        var activity = new Activity
        {
            TargetNameDetail = ActivityMessage.Create(nameof(ActivityMessages.TargetMappingTo), targetName),
            TargetContext = mapping.SyncRule?.Name,
            TargetType = ActivityTargetType.SynchronisationRule,
            SyncRuleId = mapping.SyncRule?.Id ?? mapping.SyncRuleId,
            TargetOperationType = ActivityTargetOperationType.Create
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);

        var syncRuleId = mapping.SyncRule?.Id ?? mapping.SyncRuleId;
        // Capture the object type before ClearMappingNavigationProperties detaches the SyncRule nav; auto-assign
        // needs it to scope the attribute's priority list.
        var metaverseObjectTypeId = mapping.SyncRule?.MetaverseObjectTypeId;

        AuditHelper.SetCreated(mapping, initiatedBy);
        ClearMappingNavigationProperties(mapping);
        await Application.Repository.ConnectedSystems.CreateSyncRuleMappingAsync(mapping);

        var renumbered = await AutoAssignImportMappingPriorityAsync(mapping, metaverseObjectTypeId);
        // The other contributors the renumbering rewrote get their own configuration version (#2630); done as soon as
        // the renumbering is persisted so nothing below can leave it unrecorded.
        await CaptureAttributePriorityRenumberingOnOtherRulesAsync(activity, renumbered, syncRuleId, activity.TargetContext);
        // A brand new generated Sequence mapping can still skip the counter ahead: the counter outlives any
        // one flow (plan decision 3), so an earlier, now-deleted generated mapping on the same attribute may
        // have already advanced it.
        if (mapping.Generation != null)
            mapping.Generation.SequenceSkippedAhead = await Application.UniqueValues.RaiseSequenceStartIfHigherAsync(mapping);
        await CaptureSyncRuleConfigurationChangeAsync(activity, syncRuleId);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Creates a new Synchronisation Rule mapping (initiated by API key).
    /// </summary>
    public async Task CreateSyncRuleMappingAsync(SyncRuleMapping mapping, ApiKey initiatedByApiKey)
    {
        if (mapping == null)
            throw new ArgumentNullException(nameof(mapping));

        ValidateMappingTypeCompatibility(mapping);
        ValidateMappingWritability(mapping);
        await ValidateNoDuplicateMappingTargetAsync(mapping);
        // A generated mapping's uniqueness token settings (#242, Phase 3); a no-op when Generation is null.
        ValidateGeneratedMapping(mapping);
        ValidateKeepUnique(mapping);
        // Its exclusions (release 3): each must name a Connected System the value is exported to unchanged.
        await ValidateGeneratedValueExclusionsAsync(mapping);
        // Metaverse-Derived Attribute Flows (#1750): validate the dependency graph (cycles, unknown names, Reference
        // inputs/targets); a no-op, with no I/O, unless this is an import mapping whose expression reads mv.
        await EnsureDerivedFlowAllowedAsync(mapping);
        // Its expressions (#2055 Phase 3): refused if new or changed, otherwise only warned about. After the derived flow
        // check, which clears the mapping's save warnings.
        await EnsureAttributeFlowExpressionsAreValidAsync(mapping);
        // A Connector-defined Attribute flowed alongside the attribute it is realised through (#2756): warned about only.
        await StampConnectorDefinedAttributeOverlapWarningsAsync(mapping);
        await StampSharedExportAttributeWarningsAsync(mapping);

        Log.Debug("CreateSyncRuleMappingAsync() called for Synchronisation Rule {SyncRuleId} (API key initiated)", mapping.SyncRule?.Id);

        var targetName = mapping.TargetMetaverseAttribute?.Name ?? mapping.TargetConnectedSystemAttribute?.Name ?? "Unknown";
        var activity = new Activity
        {
            TargetNameDetail = ActivityMessage.Create(nameof(ActivityMessages.TargetMappingTo), targetName),
            TargetContext = mapping.SyncRule?.Name,
            TargetType = ActivityTargetType.SynchronisationRule,
            SyncRuleId = mapping.SyncRule?.Id ?? mapping.SyncRuleId,
            TargetOperationType = ActivityTargetOperationType.Create
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);

        var syncRuleId = mapping.SyncRule?.Id ?? mapping.SyncRuleId;
        // Capture the object type before ClearMappingNavigationProperties detaches the SyncRule nav; auto-assign
        // needs it to scope the attribute's priority list.
        var metaverseObjectTypeId = mapping.SyncRule?.MetaverseObjectTypeId;

        AuditHelper.SetCreated(mapping, initiatedByApiKey);
        ClearMappingNavigationProperties(mapping);
        await Application.Repository.ConnectedSystems.CreateSyncRuleMappingAsync(mapping);

        var renumbered = await AutoAssignImportMappingPriorityAsync(mapping, metaverseObjectTypeId);
        // The other contributors the renumbering rewrote get their own configuration version (#2630); see the
        // user-initiated overload above.
        await CaptureAttributePriorityRenumberingOnOtherRulesAsync(activity, renumbered, syncRuleId, activity.TargetContext);
        if (mapping.Generation != null)
            mapping.Generation.SequenceSkippedAhead = await Application.UniqueValues.RaiseSequenceStartIfHigherAsync(mapping);
        await CaptureSyncRuleConfigurationChangeAsync(activity, syncRuleId);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Updates an existing Synchronisation Rule mapping.
    /// </summary>
    /// <param name="mapping">The mapping to update.</param>
    /// <param name="initiatedBy">The user who initiated the update.</param>
    public async Task UpdateSyncRuleMappingAsync(SyncRuleMapping mapping, MetaverseObject? initiatedBy)
    {
        if (mapping == null)
            throw new ArgumentNullException(nameof(mapping));

        ValidateMappingTypeCompatibility(mapping);
        ValidateMappingWritability(mapping);
        await ValidateNoDuplicateMappingTargetAsync(mapping);
        // A generated mapping's uniqueness token settings (#242, Phase 3); a no-op when Generation is null.
        ValidateGeneratedMapping(mapping);
        ValidateKeepUnique(mapping);
        // Its exclusions (release 3): each must name a Connected System the value is exported to unchanged.
        await ValidateGeneratedValueExclusionsAsync(mapping);
        // Metaverse-Derived Attribute Flows (#1750): validate the dependency graph (cycles, unknown names, Reference
        // inputs/targets); a no-op, with no I/O, unless this is an import mapping whose expression reads mv.
        await EnsureDerivedFlowAllowedAsync(mapping);
        // Its expressions (#2055 Phase 3): refused if new or changed, otherwise only warned about. After the derived flow
        // check, which clears the mapping's save warnings.
        await EnsureAttributeFlowExpressionsAreValidAsync(mapping);
        // A Connector-defined Attribute flowed alongside the attribute it is realised through (#2756): warned about only.
        await StampConnectorDefinedAttributeOverlapWarningsAsync(mapping);
        await StampSharedExportAttributeWarningsAsync(mapping);
        // FR 3 (#1750): a full update can disable, retarget or rewrite the mapping, taking away the last contributor
        // of an attribute a derived flow reads. Reported on the mapping, never blocking; read before anything below
        // can flush the change.
        await StampDependentDerivedFlowsOfMappingChangeAsync(mapping);
        // The stored generation settings (#242, release 4), read before the Activity's save can flush the new ones.
        var previousGenerations = await ReadStoredGenerationsAsync([mapping]);
        // Likewise the stored Keep unique switch (#2023).
        var previousKeepUnique = await ReadStoredKeepUniqueAsync([mapping]);

        Log.Debug("UpdateSyncRuleMappingAsync() called for mapping {Id}", mapping.Id);

        var targetName = mapping.TargetMetaverseAttribute?.Name ?? mapping.TargetConnectedSystemAttribute?.Name ?? "Unknown";
        var activity = new Activity
        {
            TargetNameDetail = ActivityMessage.Create(nameof(ActivityMessages.TargetMappingTo), targetName),
            TargetContext = mapping.SyncRule?.Name,
            TargetType = ActivityTargetType.SynchronisationRule,
            SyncRuleId = mapping.SyncRule?.Id ?? mapping.SyncRuleId,
            TargetOperationType = ActivityTargetOperationType.Update
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);

        var syncRuleId = mapping.SyncRule?.Id ?? mapping.SyncRuleId;
        AuditHelper.SetUpdated(mapping, initiatedBy);
        await Application.Repository.ConnectedSystems.UpdateSyncRuleMappingAsync(mapping);

        if (mapping.Generation != null)
            mapping.Generation.SequenceSkippedAhead = await Application.UniqueValues.RaiseSequenceStartIfHigherAsync(mapping);
        await ReleaseNeedsDecisionIfGenerationChangedAsync([mapping], previousGenerations);
        await ReleaseNeedsDecisionIfKeepUniqueChangedAsync([mapping], previousKeepUnique);
        await CaptureSyncRuleConfigurationChangeAsync(activity, syncRuleId);
        await WithdrawQueuedExportChangesAsync(syncRuleId);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Changes the settings on an existing Attribute Flow, leaving what it reads and writes alone.
    /// </summary>
    /// <param name="mappingId">The mapping to change.</param>
    /// <param name="settings">The settings to change; anything not named is left as it is.</param>
    /// <param name="initiatedBy">The user who initiated the change.</param>
    /// <returns>The updated mapping, or null when no mapping has that id.</returns>
    /// <exception cref="ArgumentException">The update names a setting that does not apply to this mapping.</exception>
    public async Task<SyncRuleMapping?> UpdateSyncRuleMappingSettingsAsync(int mappingId, SyncRuleMappingSettingsUpdate settings, MetaverseObject? initiatedBy,
        ConfigurationTestGateOptions? configurationTestGate = null)
    {
        return await UpdateSyncRuleMappingSettingsCoreAsync(mappingId, settings, initiatedBy, null, configurationTestGate);
    }

    /// <summary>
    /// Changes the settings on an existing Attribute Flow (initiated by API key).
    /// </summary>
    /// <param name="mappingId">The mapping to change.</param>
    /// <param name="settings">The settings to change; anything not named is left as it is.</param>
    /// <param name="initiatedByApiKey">The API key that initiated the change.</param>
    /// <returns>The updated mapping, or null when no mapping has that id.</returns>
    /// <exception cref="ArgumentException">The update names a setting that does not apply to this mapping.</exception>
    public async Task<SyncRuleMapping?> UpdateSyncRuleMappingSettingsAsync(int mappingId, SyncRuleMappingSettingsUpdate settings, ApiKey initiatedByApiKey,
        ConfigurationTestGateOptions? configurationTestGate = null)
    {
        return await UpdateSyncRuleMappingSettingsCoreAsync(mappingId, settings, null, initiatedByApiKey, configurationTestGate);
    }

    /// <summary>
    /// Loads the mapping tracked, applies the settings, and records the change as an audited Update Activity.
    /// </summary>
    /// <remarks>
    /// The mapping is loaded here rather than accepted from the caller, because it must be tracked for the save
    /// to do anything at all: JIM.Web runs the context NoTracking, so a mapping the caller loaded and mutated
    /// would save nothing while reporting success.
    /// </remarks>
    private async Task<SyncRuleMapping?> UpdateSyncRuleMappingSettingsCoreAsync(
        int mappingId, SyncRuleMappingSettingsUpdate settings, MetaverseObject? initiatedBy, ApiKey? initiatedByApiKey,
        ConfigurationTestGateOptions? configurationTestGate)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.HasChanges)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.MappingSettingsNoChanges)), nameof(settings));

        var mapping = await Application.Repository.ConnectedSystems.GetSyncRuleMappingForUpdateAsync(mappingId);
        if (mapping == null)
            return null;

        // The stored generation settings (#242, release 4), read before anything can flush the new ones: a changed
        // configuration releases the Needs Decision the flow's assignments wait on.
        var previousGenerations = await ReadStoredGenerationsAsync([mapping]);
        var keepUniqueBefore = mapping.KeepUnique;

        // Validation before the Activity, so a rejected update leaves no trace of an Update that never happened.
        ApplySyncRuleMappingSettings(mapping, settings);
        ValidateMappingTypeCompatibility(mapping);
        ValidateMappingWritability(mapping);
        // A generated mapping's uniqueness token settings (#242, Phase 3); a no-op when Generation is null.
        ValidateGeneratedMapping(mapping);
        ValidateKeepUnique(mapping);
        // Its exclusions (release 3): each must name a Connected System the value is exported to unchanged.
        await ValidateGeneratedValueExclusionsAsync(mapping);
        // Metaverse-Derived Attribute Flows (#1750): validate the dependency graph (cycles, unknown names, Reference
        // inputs/targets); a no-op, with no I/O, unless this is an import mapping whose expression reads mv.
        await EnsureDerivedFlowAllowedAsync(mapping);
        // Its expressions (#2055 Phase 3): refused if new or changed, otherwise only warned about. After the derived flow
        // check, which clears the mapping's save warnings.
        await EnsureAttributeFlowExpressionsAreValidAsync(mapping);
        // A Connector-defined Attribute flowed alongside the attribute it is realised through (#2756): warned about only.
        await StampConnectorDefinedAttributeOverlapWarningsAsync(mapping);
        await StampSharedExportAttributeWarningsAsync(mapping);
        // FR 3 (#1750): disabling the mapping, or rewriting its Expression, can take away the last contributor of an
        // attribute a derived flow reads. Reported on the mapping, never blocking. Read before the Activity below is
        // created: its save would flush this tracked mapping's changes, and "before" must be the stored configuration.
        // No other setting can cost an attribute its contributor, so nothing is read for them.
        mapping.SaveDependentDerivedFlows.Clear();
        if (settings.Enabled == false || settings.Expression != null)
            await StampDependentDerivedFlowsOfMappingChangeAsync(mapping);

        // The save gate (#2055 Phase 4b): the rule as stored, against the rule with this mapping as the update leaves
        // it. Before the Activity below, whose save would flush this tracked mapping.
        var configurationTestGateOutcome = await Application.ConfigurationTests.GateSyncRulePartSaveAsync(
            mapping.SyncRule?.Id ?? mapping.SyncRuleId,
            proposed => ReplaceById(proposed.AttributeFlowRules, mapping, m => m.Id),
            configurationTestGate);

        Log.Debug("UpdateSyncRuleMappingSettingsAsync() called for mapping {Id}", mapping.Id);

        var targetName = mapping.TargetMetaverseAttribute?.Name ?? mapping.TargetConnectedSystemAttribute?.Name ?? "Unknown";
        var activity = new Activity
        {
            TargetNameDetail = ActivityMessage.Create(nameof(ActivityMessages.TargetMappingTo), targetName),
            TargetContext = mapping.SyncRule?.Name,
            TargetType = ActivityTargetType.SynchronisationRule,
            SyncRuleId = mapping.SyncRule?.Id ?? mapping.SyncRuleId,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConfigurationTestGateNote = configurationTestGateOutcome.Note
        };

        if (initiatedByApiKey != null)
        {
            await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
            AuditHelper.SetUpdated(mapping, initiatedByApiKey);
        }
        else
        {
            await Application.Activities.CreateActivityAsync(activity, initiatedBy);
            AuditHelper.SetUpdated(mapping, initiatedBy);
        }

        var syncRuleId = mapping.SyncRule?.Id ?? mapping.SyncRuleId;
        await Application.Repository.ConnectedSystems.UpdateSyncRuleMappingAsync(mapping);

        // A settings update that raised the flow's SequenceStart moves the target attribute's counter forward
        // and reports the move on the very instance returned below (plan decision 3).
        if (mapping.Generation != null)
            mapping.Generation.SequenceSkippedAhead = await Application.UniqueValues.RaiseSequenceStartIfHigherAsync(mapping);
        await ReleaseNeedsDecisionIfGenerationChangedAsync([mapping], previousGenerations);
        if (mapping.KeepUnique != keepUniqueBefore)
            await ReleaseNeedsDecisionIfKeepUniqueChangedAsync(mapping);

        await Application.ConfigurationTests.ApplyAcceptedResultsAsync(configurationTestGateOutcome, initiatedBy, initiatedByApiKey);
        await CaptureSyncRuleConfigurationChangeAsync(activity, syncRuleId);
        await WithdrawQueuedExportChangesAsync(syncRuleId);
        await Application.Activities.CompleteActivityAsync(activity);

        return mapping;
    }

    /// <summary>
    /// Applies a settings update to a mapping, refusing any setting that does not apply to it.
    /// </summary>
    /// <remarks>
    /// A setting that cannot apply is refused rather than ignored. Silently dropping "Null is a value" on an
    /// export mapping would leave an administrator believing an authoritative-null contribution had been
    /// configured, and it is exactly the kind of misconfiguration that only shows up as missing data later.
    /// </remarks>
    private static void ApplySyncRuleMappingSettings(SyncRuleMapping mapping, SyncRuleMappingSettingsUpdate settings)
    {
        var isImport = mapping.TargetMetaverseAttributeId.HasValue;
        var expressionSources = mapping.Sources.Where(s => !string.IsNullOrWhiteSpace(s.Expression)).ToList();

        if ((settings.Expression != null || settings.MissingInputBehaviour.HasValue) && expressionSources.Count == 0)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.MappingNoExpressionSource)));

        if (settings.Expression != null && expressionSources.Count > 1)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.MappingSeveralExpressionSources)));

        if (!isImport && (settings.NullIsValue.HasValue || settings.InboundValueProcessing.HasValue || settings.CaseNormalisation.HasValue))
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.MappingImportOnlySettings)));

        if (isImport && settings.InitialExportOnly.HasValue)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.MappingExportOnlySettings)));

        if (settings.KeepUnique.HasValue && !CanKeepUnique(mapping))
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.KeepUniqueNotApplicable)));

        if (settings.Expression != null)
            expressionSources[0].Expression = settings.Expression;

        if (settings.MissingInputBehaviour.HasValue)
            foreach (var source in expressionSources)
                source.MissingInputBehaviour = settings.MissingInputBehaviour.Value;

        if (settings.NullIsValue.HasValue)
            mapping.NullIsValue = settings.NullIsValue.Value;

        if (settings.InboundValueProcessing.HasValue)
            mapping.InboundValueProcessing = settings.InboundValueProcessing.Value;

        if (settings.CaseNormalisation.HasValue)
            mapping.CaseNormalisation = settings.CaseNormalisation.Value;

        if (settings.InitialExportOnly.HasValue)
            mapping.InitialExportOnly = settings.InitialExportOnly.Value;

        if (settings.KeepUnique.HasValue)
            mapping.KeepUnique = settings.KeepUnique.Value;

        // Enabled applies to both directions (#1485), which is why it is absent from the direction guards
        // above. Re-enabling clears the recorded reason: it describes why the mapping is off, and re-enabled
        // it would be a stale claim about a state that no longer holds.
        if (settings.Enabled.HasValue)
        {
            mapping.Enabled = settings.Enabled.Value;
            if (mapping.Enabled)
                mapping.DisabledReason = null;
        }

        ApplyGenerationSettings(mapping, settings.Generation);
    }

    /// <summary>
    /// The generated-mapping half of <see cref="ApplySyncRuleMappingSettings"/> (Unique Value Generation, #242,
    /// Phase 3): applies a change to an existing generated mapping's uniqueness token settings. Turning an
    /// ordinary mapping into a generated one, or vice versa, is not supported here (like retargeting, it remains
    /// a delete and a create), so a non-null, non-empty <paramref name="update"/> against a mapping whose
    /// <see cref="SyncRuleMapping.Generation"/> is null is refused rather than silently ignored, for the same
    /// reason every other inapplicable setting above is refused.
    /// </summary>
    private static void ApplyGenerationSettings(SyncRuleMapping mapping, SyncRuleMappingGenerationSettingsUpdate? update)
    {
        if (update == null || !update.HasChanges)
            return;

        if (mapping.Generation == null)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.MappingNotGenerated)));

        var generation = mapping.Generation;

        if (update.TokenKind.HasValue)
            generation.TokenKind = update.TokenKind.Value;
        if (update.SuffixStyle.HasValue)
            generation.SuffixStyle = update.SuffixStyle.Value;
        if (update.SuffixStart.HasValue)
            generation.SuffixStart = update.SuffixStart.Value;
        if (update.SequenceStart.HasValue)
            generation.SequenceStart = update.SequenceStart.Value;
        if (update.SequenceIncrement.HasValue)
            generation.SequenceIncrement = update.SequenceIncrement.Value;
        if (update.FixedWidth.HasValue)
            generation.FixedWidth = update.FixedWidth.Value == 0 ? null : update.FixedWidth.Value;
        if (update.OnWidthExceeded.HasValue)
            generation.OnWidthExceeded = update.OnWidthExceeded.Value;
        if (update.RandomFormat.HasValue)
            generation.RandomFormat = update.RandomFormat.Value;
        if (update.RandomLength.HasValue)
            generation.RandomLength = update.RandomLength.Value;
        if (update.Separator != null)
            generation.Separator = string.IsNullOrWhiteSpace(update.Separator) ? null : update.Separator;
        if (update.AttemptLimit.HasValue)
            generation.AttemptLimit = update.AttemptLimit.Value;
        if (update.NeverReuse.HasValue)
            generation.NeverReuse = update.NeverReuse.Value;
        if (update.CollisionRemediation.HasValue)
            generation.CollisionRemediation = update.CollisionRemediation.Value;
        if (update.Exclusions != null)
            ReplaceGenerationExclusions(generation, update.Exclusions);

        generation.LastUpdated = DateTime.UtcNow;
    }

    /// <summary>
    /// Replaces a generated mapping's exclusions with <paramref name="connectedSystemIds"/> (release 3), touching only
    /// what changes: an exclusion the update keeps stays the same instance, so a tracked mapping's save deletes only
    /// the exclusions removed and inserts only those added, never deleting and re-adding the same key. A duplicate id
    /// is carried through as a second exclusion, so <see cref="SyncRuleMappingGenerationValidator"/> refuses it with
    /// its own message before anything is saved.
    /// </summary>
    private static void ReplaceGenerationExclusions(SyncRuleMappingGeneration generation, IReadOnlyCollection<int> connectedSystemIds)
    {
        var wanted = connectedSystemIds.ToHashSet();
        generation.Exclusions.RemoveAll(e => !wanted.Contains(e.ConnectedSystemId));

        var unmatched = generation.Exclusions.Select(e => e.ConnectedSystemId).ToList();
        foreach (var id in connectedSystemIds.Where(id => !unmatched.Remove(id)))
            generation.Exclusions.Add(new SyncRuleMappingGenerationExclusion { SyncRuleMappingGenerationId = generation.Id, ConnectedSystemId = id });
    }

    /// <summary>
    /// Deletes a Synchronisation Rule mapping, with the recall-or-keep choice for the Metaverse attribute
    /// values it contributed (#1537). See <see cref="DeleteSyncRuleMappingCoreAsync"/> for the semantics.
    /// </summary>
    /// <param name="mapping">The mapping to delete.</param>
    /// <param name="initiatedBy">The user who initiated the deletion.</param>
    /// <param name="parentActivityId">An optional parent Activity when the deletion is part of a larger decision.</param>
    /// <param name="keepContributedValues">True to keep the values the mapping contributed (their provenance is
    /// severed before the row deletion, permanently exempting them from the orphan recall); false (the default
    /// on every surface) to leave them to be recalled at the next synchronisation of the contributing system, Delta or Full.</param>
    public Task<SyncRuleMappingDeletionResult> DeleteSyncRuleMappingAsync(SyncRuleMapping mapping, MetaverseObject? initiatedBy, Guid? parentActivityId = null, bool keepContributedValues = false)
        => DeleteSyncRuleMappingCoreAsync(mapping, initiatedBy, initiatedByApiKey: null, parentActivityId, keepContributedValues);

    /// <summary>
    /// Deletes a Synchronisation Rule Mapping (initiated by API key), with the recall-or-keep choice for the
    /// Metaverse attribute values it contributed (#1537). See <see cref="DeleteSyncRuleMappingCoreAsync"/>.
    /// </summary>
    /// <param name="mapping">The mapping to delete.</param>
    /// <param name="initiatedByApiKey">The API key that initiated the deletion.</param>
    /// <param name="parentActivityId">An optional parent Activity when the deletion is part of a larger decision.</param>
    /// <param name="keepContributedValues">See the user-initiated overload above.</param>
    public Task<SyncRuleMappingDeletionResult> DeleteSyncRuleMappingAsync(SyncRuleMapping mapping, ApiKey initiatedByApiKey, Guid? parentActivityId = null, bool keepContributedValues = false)
        => DeleteSyncRuleMappingCoreAsync(mapping, initiatedBy: null, initiatedByApiKey, parentActivityId, keepContributedValues);

    /// <summary>
    /// The shared heart of an Attribute Flow mapping deletion (#1537). The default (recall) is exactly the
    /// long-shipped behaviour: nothing queues, the deletion stamps the configuration watermark, and the orphan
    /// recall withdraws the mapping's contributed values at the next synchronisation of the contributing
    /// system, Delta or Full (the deletion records the rule's Object Type as awaiting synchronisation). Choosing keep severs the values' Synchronisation Rule provenance BEFORE the row is deleted
    /// (null-provenance values are never recalled, so the exemption is permanent) and records the choice on
    /// the deletion Activity. Only meaningful for import mappings: an export mapping, or one with no target
    /// Metaverse attribute, has contributed nothing and there is nothing to sever.
    /// </summary>
    private async Task<SyncRuleMappingDeletionResult> DeleteSyncRuleMappingCoreAsync(
        SyncRuleMapping mapping, MetaverseObject? initiatedBy, ApiKey? initiatedByApiKey, Guid? parentActivityId, bool keepContributedValues)
    {
        if (mapping == null)
            throw new ArgumentNullException(nameof(mapping));

        Log.Debug("DeleteSyncRuleMappingAsync() called for mapping {Id}", mapping.Id);

        var syncRuleId = mapping.SyncRule?.Id ?? mapping.SyncRuleId;
        // The scalar FK, deliberately: every caller of the direct delete hands over a persisted mapping (the
        // REST handler, PowerShell and the schema refresh all load from the database), so the scalar is always
        // populated, and it is what the pre-choice code keyed the priority reconcile on. Editor-built mappings
        // with only the navigation set travel the staged-removal save path instead.
        var targetMetaverseAttributeId = mapping.TargetMetaverseAttributeId;

        // Quantify the mapping's contributed values (count queries only). Tolerate a null summary from stubbed
        // repositories: it means nothing is known to be contributed, so there is nothing to keep or recall.
        // An export mapping's values are on the accounts its rule covers (#2826).
        var exportMappingAttributeId = targetMetaverseAttributeId.HasValue ? null : mapping.ResolveTargetConnectedSystemAttributeId();
        var contributedValuesSummary = syncRuleId > 0 && targetMetaverseAttributeId.HasValue
            ? await Application.Repository.Metaverse.GetContributedValuesSummaryAsync(syncRuleId, targetMetaverseAttributeId.Value)
            : syncRuleId > 0 && exportMappingAttributeId.HasValue
                ? await GetSyncRuleMappingContributedValuesSummaryAsync(mapping)
                : null;
        var result = new SyncRuleMappingDeletionResult
        {
            AffectedValueCount = contributedValuesSummary?.TotalValues ?? 0,
            AffectedObjectCount = contributedValuesSummary?.TotalObjects ?? 0
        };

        // FR 3 (#1750): the derived flows this deletion leaves with a missing input, read while the mapping still
        // exists. An export mapping contributes nothing to the Metaverse, so it cannot starve one.
        if (targetMetaverseAttributeId.HasValue)
        {
            result.DependentDerivedFlows = await DetectDependentDerivedFlowsAsync(
                () => ResolveImportMappingMetaverseObjectTypeIdAsync(mapping),
                rules => WithoutMapping(rules, syncRuleId, mapping.Id),
                $"Deleting Attribute Flow mapping {mapping.Id}");
        }

        var targetName = mapping.TargetMetaverseAttribute?.Name ?? mapping.TargetConnectedSystemAttribute?.Name ?? "Unknown";
        var activity = new Activity
        {
            TargetNameDetail = ActivityMessage.Create(nameof(ActivityMessages.TargetMappingTo), targetName),
            TargetContext = mapping.SyncRule?.Name,
            TargetType = ActivityTargetType.SynchronisationRule,
            SyncRuleId = mapping.SyncRule?.Id ?? mapping.SyncRuleId,
            TargetOperationType = ActivityTargetOperationType.Delete,
            // A deletion performed as part of a larger decision (a schema refresh's Apply and Remove, #1485)
            // parents itself under that decision's Activity so the history reads as one action.
            ParentActivityId = parentActivityId
        };

        // A keep chosen while values were present must be auditable at the moment of choice (#1537), mirroring
        // the rule-level deletion's wording.
        if (keepContributedValues && result.AffectedValueCount > 0)
        {
            activity.MessageDetail = exportMappingAttributeId.HasValue
                ? ActivityMessage.Create(nameof(ActivityMessages.ExportValuesKept), result.AffectedValueCount, result.AffectedObjectCount)
                : ActivityMessage.Create(nameof(ActivityMessages.ContributedValuesKept), result.AffectedValueCount, result.AffectedObjectCount);
        }

        if (initiatedByApiKey != null)
            await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
        else
            await Application.Activities.CreateActivityAsync(activity, initiatedBy);

        // Sever BEFORE the row deletion. Nothing in the deletion itself touches value provenance (it keys on
        // the rule, which survives), but severing first means a failure between the two steps cannot leave the
        // mapping gone with the keep unhonoured and the values still eligible for recall.
        if (keepContributedValues && result.AffectedValueCount > 0 && targetMetaverseAttributeId.HasValue)
        {
            // affected values imply an import target, but CodeQL cannot see that; capture the value once.
            var severedAttributeId = targetMetaverseAttributeId.Value;
            var severedCount = await Application.Repository.Metaverse.SeverContributedValueProvenanceAsync(syncRuleId, severedAttributeId);
            result.ContributedValuesKept = true;
            Log.Information(
                "DeleteSyncRuleMappingAsync: keep chosen for mapping {MappingId} (Synchronisation Rule {SyncRuleId}, Metaverse attribute {AttributeId}); " +
                "severed provenance on {SeveredCount} value(s) across {ObjectCount} Metaverse Object(s).",
                mapping.Id, syncRuleId, severedAttributeId, severedCount, result.AffectedObjectCount);
        }

        // Capture the import mapping's attribute scope before deletion so the remaining contributors can be re-densified.
        var metaverseObjectTypeId = mapping.SyncRule?.MetaverseObjectTypeId;

        await Application.Repository.ConnectedSystems.DeleteSyncRuleMappingAsync(mapping);

        if (metaverseObjectTypeId.HasValue && targetMetaverseAttributeId.HasValue)
        {
            var renumbered = await ReconcileAttributePriorityAsync(metaverseObjectTypeId.Value, targetMetaverseAttributeId.Value);
            // The remaining contributors the renumbering rewrote get their own configuration version (#2630).
            await CaptureAttributePriorityRenumberingOnOtherRulesAsync(activity, renumbered, syncRuleId, activity.TargetContext);
        }

        await CaptureSyncRuleConfigurationChangeAsync(activity, syncRuleId);
        await WithdrawQueuedExportChangesAsync(syncRuleId);

        // Recall chosen for an export mapping whose values covered accounts hold (#2826): cleared by a queued task, once the
        // mapping is gone, so a synchronisation that runs meanwhile no longer writes them.
        if (!keepContributedValues && exportMappingAttributeId is { } recalledAttributeId && result.AffectedValueCount > 0)
            result.RecallActivityId = await QueueExportMappingRecallAsync(syncRuleId, recalledAttributeId, initiatedBy, initiatedByApiKey, activity.Id);

        await Application.Activities.CompleteActivityAsync(activity);
        return result;
    }

    /// <summary>
    /// Queues the recall of what a removed export mapping wrote to the accounts its rule covers (#2826), attributed to whoever
    /// removed it, and returns the recall's Activity id. The recall's Activity is a child of the Activity of the rule update
    /// that removed the mapping.
    /// </summary>
    /// <param name="parentActivityId">The Activity of the update (or mapping deletion) that removed the mapping.</param>
    private async Task<Guid> QueueExportMappingRecallAsync(int syncRuleId, int connectedSystemAttributeId, MetaverseObject? initiatedBy, ApiKey? initiatedByApiKey, Guid parentActivityId)
    {
        var task = new RecallExportMappingValuesWorkerTask(syncRuleId, connectedSystemAttributeId) { ParentActivityId = parentActivityId };
        if (initiatedByApiKey != null)
            (task.InitiatedByType, task.InitiatedById, task.InitiatedByName) = (ActivityInitiatorType.ApiKey, initiatedByApiKey.Id, initiatedByApiKey.Name);
        else if (initiatedBy != null)
            (task.InitiatedByType, task.InitiatedById, task.InitiatedByName) = (ActivityInitiatorType.User, initiatedBy.Id, initiatedBy.NameOrId);
        else
            (task.InitiatedByType, task.InitiatedByName) = (ActivityInitiatorType.System, "System");

        _ = await Application.Tasking.CreateWorkerTaskAsync(task);
        Log.Information("QueueExportMappingRecallAsync: Queued the recall of attribute {AttributeId} for Synchronisation Rule {SyncRuleId} (task {TaskId}, Activity {ActivityId}).",
            connectedSystemAttributeId, syncRuleId, task.Id, task.Activity.Id);
        return task.Activity.Id;
    }

    /// <summary>
    /// Gets the attribute priority list for a (Metaverse Object Type, Metaverse attribute) pair: the import
    /// mappings contributing to that attribute, ordered by priority (#91). Disabled Synchronisation Rules are
    /// included (they hold position). Returns an empty list when the attribute has no import contributors.
    /// </summary>
    /// <param name="metaverseObjectTypeId">The Metaverse Object Type that scopes the priority list.</param>
    /// <param name="metaverseAttributeId">The target Metaverse attribute.</param>
    public async Task<List<SyncRuleMapping>> GetAttributePriorityOrderAsync(int metaverseObjectTypeId, int metaverseAttributeId)
    {
        return await Application.Repository.ConnectedSystems.GetImportSyncRuleMappingsForMetaverseAttributeAsync(metaverseObjectTypeId, metaverseAttributeId);
    }

    /// <summary>
    /// Gets the number of import contributors for each Metaverse attribute of a Metaverse Object Type (#91), keyed
    /// by Metaverse attribute id. Only attributes with at least one contributor appear. Drives the Surface 2
    /// multi-contributor badge: an attribute with more than one contributor has a priority order worth managing,
    /// whereas a single-contributor attribute needs no priority. Disabled Synchronisation Rules are counted (they
    /// hold position in a priority list), matching <see cref="GetAttributePriorityOrderAsync"/>.
    /// </summary>
    /// <param name="metaverseObjectTypeId">The Metaverse Object Type whose attributes are counted.</param>
    public async Task<Dictionary<int, int>> GetAttributeContributorCountsAsync(int metaverseObjectTypeId)
    {
        var mappings = await Application.Repository.ConnectedSystems.GetImportSyncRuleMappingsForMetaverseObjectTypeAsync(metaverseObjectTypeId);
        return mappings
            .Where(m => m.TargetMetaverseAttributeId.HasValue)
            .GroupBy(m => m.TargetMetaverseAttributeId!.Value)
            .ToDictionary(g => g.Key, g => g.Count());
    }

    /// <summary>
    /// Gets every attribute data flow, in both directions, for the system-wide Data Flow view (#1199): one flow per
    /// Synchronisation Rule mapping, filtered by the supplied query. Import flows are stamped with how many
    /// contributors their target Metaverse Attribute has, so the caller can tell a shared attribute from a
    /// single-source one without asking again per row.
    /// </summary>
    /// <param name="query">The filters to apply. All are optional and combine with AND.</param>
    public async Task<IList<DataFlowHeader>> GetDataFlowsAsync(DataFlowQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        var flows = await Application.Repository.ConnectedSystems.GetDataFlowHeadersAsync(query);

        // Contributor counts are taken across the WHOLE configuration, not the filtered set: filtering the view to
        // one Connected System must not make an attribute that system shares with another look like a sole
        // contributor, which would invert what the count is for. Counted per Metaverse Object Type present in the
        // results, which is a handful of queries at configuration scale.
        var importFlows = flows
            .Where(f => f.Direction == SyncRuleDirection.Import && f.TargetMetaverseAttributeId.HasValue)
            .ToList();

        var countsByObjectType = new Dictionary<int, Dictionary<int, int>>();
        foreach (var objectTypeId in importFlows.Select(f => f.MetaverseObjectTypeId).Distinct())
            countsByObjectType[objectTypeId] = await GetAttributeContributorCountsAsync(objectTypeId);

        foreach (var flow in importFlows)
        {
            flow.ContributorCount = countsByObjectType[flow.MetaverseObjectTypeId]
                .TryGetValue(flow.TargetMetaverseAttributeId!.Value, out var count) ? count : 0;
        }

        // Applied here rather than in the query because it depends on the counts above, which the query cannot see:
        // it reads one flow at a time and the count spans every rule contributing to the same attribute.
        if (query.MultipleContributorsOnly)
            flows = flows.Where(f => f.HasMultipleContributors).ToList();

        return flows;
    }

    /// <summary>
    /// Snapshots the current priority/null-handling of a set of mappings, keyed by mapping id, so a subsequent
    /// renumber can determine which rows actually changed (and avoid auditing/persisting no-op rows).
    /// </summary>
    private static Dictionary<int, (int Priority, bool NullIsValue)> SnapshotPriorityState(IEnumerable<SyncRuleMapping> mappings)
    {
        return mappings.ToDictionary(m => m.Id, m => (m.Priority, m.NullIsValue));
    }

    /// <summary>
    /// Renumbers an ordered list of mappings to a deterministic 1..N (1 = highest priority) and returns the subset
    /// whose <see cref="SyncRuleMapping.Priority"/> or <see cref="SyncRuleMapping.NullIsValue"/> differs from the
    /// supplied pre-change snapshot. Reordering one mapping inherently renumbers its siblings, so the changed set
    /// may be larger than the single mapping an admin moved; rows whose number did not actually change are left
    /// untouched (no audit churn, no redundant write).
    /// </summary>
    private static List<SyncRuleMapping> RenumberAndCollectChanges(List<SyncRuleMapping> ordered, IReadOnlyDictionary<int, (int Priority, bool NullIsValue)> snapshot)
    {
        var changed = new List<SyncRuleMapping>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var mapping = ordered[i];
            mapping.Priority = i + 1; // 1 = highest priority
            var before = snapshot[mapping.Id];
            if (before.Priority != mapping.Priority || before.NullIsValue != mapping.NullIsValue)
                changed.Add(mapping);
        }
        return changed;
    }

    /// <summary>
    /// Gives a newly-created import mapping an explicit priority when its target Metaverse attribute already has
    /// other contributors for the object type (#91, "safe addition"). The whole contributor list is densified to a
    /// dense 1..N in its existing precedence order ((Priority asc, Id asc), as the query returns it) with the new
    /// mapping last, so the new flow never wins resolution until an admin reorders it. This both makes the priorities
    /// explicit (replacing the int.MaxValue sentinels) and avoids the overflow of a literal "max + 1" while every
    /// existing contributor is still at the sentinel. A no-op for export mappings (priority is an inbound concern)
    /// and when the attribute has a single contributor (priority is meaningless, so the new mapping keeps the
    /// sentinel). Order-preserving: the densified ranks match the precedence the id tie-break already produced, so no
    /// resolution outcome changes; only the stored numbers become explicit.
    /// </summary>
    /// <param name="mapping">The just-persisted mapping.</param>
    /// <param name="metaverseObjectTypeId">The object type that scopes the priority list (from the mapping's
    /// Synchronisation Rule). When null the attribute's priority list cannot be scoped, so the mapping is left at the
    /// safe-addition sentinel.</param>
    /// <returns>The mappings whose priority was rewritten, which include the new mapping itself and usually the
    /// other contributors', so the caller can give the Synchronisation Rules they belong to a configuration version
    /// (<see cref="CaptureAttributePriorityRenumberingOnOtherRulesAsync"/>). Empty when nothing was rewritten.</returns>
    private async Task<List<SyncRuleMapping>> AutoAssignImportMappingPriorityAsync(SyncRuleMapping mapping, int? metaverseObjectTypeId)
    {
        // Export mappings do not participate in attribute priority; only import mappings target a Metaverse attribute.
        if (!mapping.TargetMetaverseAttributeId.HasValue || !metaverseObjectTypeId.HasValue)
            return [];

        var contributors = await Application.Repository.ConnectedSystems
            .GetImportSyncRuleMappingsForMetaverseAttributeAsync(metaverseObjectTypeId.Value, mapping.TargetMetaverseAttributeId.Value);

        // Sole contributor: priority is meaningless, so leave the safe-addition sentinel untouched.
        if (contributors.Count <= 1)
            return [];

        var snapshot = SnapshotPriorityState(contributors);
        var changed = RenumberAndCollectChanges(contributors, snapshot);
        if (changed.Count > 0)
            await Application.Repository.ConnectedSystems.UpdateSyncRuleMappingsAsync(changed);

        return changed;
    }

    /// <summary>
    /// Reconciles a Metaverse attribute's contributor list to a dense 1..N after its contributor set changes (#91),
    /// so no gap or stale number is ever left behind. Called whenever a contribution is added, removed or retargeted,
    /// by both the granular mapping methods and the whole-rule save path (#1199), which is what keeps the list dense
    /// across every route an administrator can take. A sole remaining contributor is reset to the int.MaxValue
    /// sentinel (priority is meaningless with one source, matching the invariant that explicit priorities exist only
    /// when an attribute has more than one contributor); zero contributors is a no-op. Order-preserving, so no
    /// resolution outcome changes. Must be called after the change is persisted, so the query returns the resulting
    /// contributor set.
    /// </summary>
    /// <param name="metaverseObjectTypeId">The object type that scopes the attribute's priority list.</param>
    /// <param name="metaverseAttributeId">The target Metaverse attribute whose contributor list changed.</param>
    /// <param name="mappingIdsToPlaceLast">Mappings that must land at the bottom of the list: ones joining it from
    /// elsewhere (a retargeted mapping), or ones whose Synchronisation Rule has just had its deletion queued (#1597).
    /// Omit where nothing is moving, such as a completed deletion.</param>
    /// <returns>The mappings whose priority was rewritten, so the caller can give the Synchronisation Rules they belong
    /// to a configuration version (<see cref="CaptureAttributePriorityRenumberingOnOtherRulesAsync"/>). Empty when
    /// nothing was rewritten.</returns>
    private async Task<List<SyncRuleMapping>> ReconcileAttributePriorityAsync(int metaverseObjectTypeId, int metaverseAttributeId, IReadOnlySet<int>? mappingIdsToPlaceLast = null)
    {
        var contributors = await Application.Repository.ConnectedSystems
            .GetImportSyncRuleMappingsForMetaverseAttributeAsync(metaverseObjectTypeId, metaverseAttributeId);

        if (contributors.Count == 0)
            return [];

        // An arriving contribution must land last, and its stored priority cannot put it there. The query orders by
        // (Priority asc, Id asc), so while every contributor is still at the sentinel the tie-break is the mapping id,
        // and a retargeted mapping is by definition older than at least some incumbents: it would take the top of its
        // new attribute's list and silently start winning resolution. Ordering arrivals last is what makes the
        // safe-addition promise hold for a retarget as well as for a genuine insert (whose id happens to be highest
        // anyway). A rule whose deletion is queued goes last by the same route. OrderBy is stable, so the existing
        // contributors keep their relative order.
        if (mappingIdsToPlaceLast is { Count: > 0 })
            contributors = contributors.OrderBy(m => mappingIdsToPlaceLast.Contains(m.Id) ? 1 : 0).ToList();

        if (contributors.Count == 1)
        {
            // Sole remaining contributor: reset to the safe-addition sentinel (explicit priorities exist only when an
            // attribute has more than one contributor).
            var sole = contributors[0];
            if (sole.Priority == int.MaxValue)
                return [];

            sole.Priority = int.MaxValue;
            await Application.Repository.ConnectedSystems.UpdateSyncRuleMappingsAsync([sole]);
            return [sole];
        }

        var snapshot = SnapshotPriorityState(contributors);
        var changed = RenumberAndCollectChanges(contributors, snapshot);
        if (changed.Count > 0)
            await Application.Repository.ConnectedSystems.UpdateSyncRuleMappingsAsync(changed);

        return changed;
    }

    /// <summary>
    /// Builds the renumbered ordered list from a complete-order request: the request must list every current
    /// contributor for the attribute exactly once and no others, so renumbering produces no gaps or duplicate
    /// priorities. Used by the "replace the whole order" surface (drag-reorder-then-save).
    /// <para>
    /// The one exception is a mapping whose Synchronisation Rule has its deletion queued behind a contributed-values
    /// recall (#1597): the administrator has just deleted it, so the request may leave it out, and it is placed
    /// beneath every listed contributor. Listing it is equally valid and honours its position. Either is safe because
    /// the rule is disabled for the whole window, and a disabled rule's mappings take no part in priority resolution.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="orderedContributors"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when the attribute has no contributors, or the requested order
    /// does not match the attribute's current contributor set exactly (the message names what is missing and what
    /// is not a contributor).</exception>
    /// <returns>The resulting order, the mappings whose priority or "Null is a value" it changes, and every contributor's
    /// priority and "Null is a value" as stored, which is what the preflight describes the change against.</returns>
    /// <summary>
    /// Refuses an administrator's change to an Accumulate attribute's priority order (#3059): every contributor adds its
    /// values, so no order is used, and a reorder that took effect silently would mislead. The order is kept as it is, so
    /// it applies again if the attribute returns to Priority.
    /// </summary>
    private static void EnsurePriorityOrderApplies(IReadOnlyList<SyncRuleMapping> contributors)
    {
        var attribute = contributors[0].TargetMetaverseAttribute;
        if (attribute?.ContributionMode == AttributeContributionMode.Accumulate)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.PriorityNotUsedUnderAccumulate), attribute.Name));
        if (attribute?.ContributionMode == AttributeContributionMode.Merge)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.PriorityNotUsedUnderMerge), attribute.Name));
    }

    private async Task<(List<SyncRuleMapping> Ordered, List<SyncRuleMapping> Changed, IReadOnlyDictionary<int, (int Priority, bool NullIsValue)> Before)> BuildAttributePriorityFromFullOrderAsync(int metaverseObjectTypeId, int metaverseAttributeId, IReadOnlyList<(int MappingId, bool NullIsValue)> orderedContributors)
    {
        if (orderedContributors == null)
            throw new ArgumentNullException(nameof(orderedContributors));

        var existing = await Application.Repository.ConnectedSystems.GetImportSyncRuleMappingsForMetaverseAttributeAsync(metaverseObjectTypeId, metaverseAttributeId);
        if (existing.Count == 0)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.PriorityNoContributions), metaverseAttributeId, metaverseObjectTypeId));
        EnsurePriorityOrderApplies(existing);

        var requestedIds = orderedContributors.Select(c => c.MappingId).ToList();
        var requestedDistinct = new HashSet<int>(requestedIds);
        if (requestedDistinct.Count != requestedIds.Count)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.PriorityDuplicateMappings)));

        var existingIds = existing.Select(m => m.Id).ToHashSet();
        var notContributors = requestedIds.Where(id => !existingIds.Contains(id)).ToList();
        var omitted = existing.Where(m => !requestedDistinct.Contains(m.Id)).ToList();
        var omittedPendingDeletion = await GetMappingsWithQueuedRuleDeletionAsync(omitted);
        var missing = omitted.Where(m => !omittedPendingDeletion.Contains(m)).ToList();

        if (notContributors.Count > 0 || missing.Count > 0)
            throw LocalisedExceptions.Argument(BuildAttributePriorityMismatchMessage(missing, notContributors));

        var snapshot = SnapshotPriorityState(existing);
        var byId = existing.ToDictionary(m => m.Id);
        var ordered = new List<SyncRuleMapping>(existing.Count);
        foreach (var contributor in orderedContributors)
        {
            var mapping = byId[contributor.MappingId];
            mapping.NullIsValue = contributor.NullIsValue;
            ordered.Add(mapping);
        }

        // Left out because their rule is being deleted: beneath everything listed, in their existing relative order.
        ordered.AddRange(omittedPendingDeletion);

        var changed = RenumberAndCollectChanges(ordered, snapshot);
        return (ordered, changed, snapshot);
    }

    /// <summary>
    /// The subset of <paramref name="mappings"/> whose Synchronisation Rule has its deletion queued or in progress
    /// (#1597), in their given order. Only a disabled rule can qualify (the deletion disables it at queue time), so
    /// the worker task lookup is skipped entirely when every rule is enabled.
    /// </summary>
    private async Task<List<SyncRuleMapping>> GetMappingsWithQueuedRuleDeletionAsync(IReadOnlyCollection<SyncRuleMapping> mappings)
    {
        var candidateRuleIds = mappings
            .Where(m => m.SyncRule is { Enabled: false })
            .Select(m => m.SyncRuleId)
            .Distinct()
            .ToList();
        if (candidateRuleIds.Count == 0)
            return [];

        var queuedRuleIds = await Application.Repository.Tasking.GetSyncRuleIdsWithQueuedDeletionAsync(candidateRuleIds);
        return mappings.Where(m => queuedRuleIds.Contains(m.SyncRuleId)).ToList();
    }

    /// <summary>
    /// The refusal for a complete-order request that does not match the attribute's contributors: the fixed rule,
    /// then what is missing and what is not a contributor, so an administrator need not diff the lists themselves.
    /// </summary>
    private static JimMessage BuildAttributePriorityMismatchMessage(IReadOnlyCollection<SyncRuleMapping> missing, IReadOnlyCollection<int> notContributors)
    {
        var sentences = new List<JimMessage> { Msg.Create(nameof(CsText.PriorityMismatchBase)) };
        if (missing.Count > 0)
        {
            sentences.Add(Msg.Create(nameof(CsText.PriorityMissing), Msg.List(missing.Select(m => m.SyncRule is { Name.Length: > 0 } rule
                ? Msg.Create(nameof(CsText.PriorityMappingOfRule), m.Id, rule.Name)
                : Msg.Create(nameof(CsText.PriorityMapping), m.Id)))));
        }

        if (notContributors.Count > 0)
            sentences.Add(Msg.Create(nameof(CsText.PriorityNotContributors), Msg.List(notContributors.Select(id => Msg.Create(nameof(CsText.PriorityMapping), id)))));

        return Msg.Sentences(sentences);
    }

    /// <summary>
    /// Builds the renumbered ordered list from a single-mapping move: the named mapping is repositioned to the
    /// 1-based <paramref name="targetPosition"/> and every other contributor shuffles to accommodate it. This is
    /// the ergonomic, footgun-free reorder: the caller states only "put this mapping at position N" and the engine
    /// keeps the rest of the list contiguous and duplicate-free. The target position is clamped to the valid range.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when the attribute has no contributors, or the named mapping is
    /// not one of them.</exception>
    private async Task<(List<SyncRuleMapping> Ordered, List<SyncRuleMapping> Changed)> BuildAttributePriorityFromMoveAsync(int metaverseObjectTypeId, int metaverseAttributeId, int mappingId, int targetPosition, bool? nullIsValue)
    {
        var existing = await Application.Repository.ConnectedSystems.GetImportSyncRuleMappingsForMetaverseAttributeAsync(metaverseObjectTypeId, metaverseAttributeId);
        if (existing.Count == 0)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.PriorityNoContributions), metaverseAttributeId, metaverseObjectTypeId));
        EnsurePriorityOrderApplies(existing);

        var moving = existing.SingleOrDefault(m => m.Id == mappingId);
        if (moving == null)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.PriorityNotAContributor), mappingId, metaverseAttributeId, metaverseObjectTypeId));

        var snapshot = SnapshotPriorityState(existing);

        if (nullIsValue.HasValue)
            moving.NullIsValue = nullIsValue.Value;

        // existing is already ordered by Priority then Id. Remove the moving mapping and re-insert it at the
        // requested position, clamped to [1, N], so the rest of the list shuffles around it.
        var targetIndex = Math.Clamp(targetPosition, 1, existing.Count) - 1;
        var ordered = new List<SyncRuleMapping>(existing);
        ordered.Remove(moving);
        ordered.Insert(targetIndex, moving);

        var changed = RenumberAndCollectChanges(ordered, snapshot);
        return (ordered, changed);
    }

    /// <summary>
    /// Builds an Activity describing an attribute priority order change, for audit attribution.
    /// </summary>
    private static Activity BuildAttributePriorityActivity(int metaverseAttributeId, List<SyncRuleMapping> ordered)
    {
        var attributeName = ordered.Count > 0 ? ordered[0].TargetMetaverseAttribute?.Name ?? $"#{metaverseAttributeId}" : $"#{metaverseAttributeId}";
        return new Activity
        {
            TargetNameDetail = ActivityMessage.Create(nameof(ActivityMessages.TargetAttributePriorityOrder), attributeName),
            TargetType = ActivityTargetType.SynchronisationRule,
            TargetOperationType = ActivityTargetOperationType.Update
        };
    }

    /// <summary>
    /// Audits and persists the changed mappings of an attribute priority change in a single transaction
    /// (user-initiated). A no-op change (nothing actually moved) writes nothing and records no Activity.
    /// </summary>
    private async Task PersistAttributePriorityChangesAsync(int metaverseAttributeId, List<SyncRuleMapping> ordered, List<SyncRuleMapping> changed, MetaverseObject? initiatedBy)
    {
        if (changed.Count == 0)
            return;

        var activity = BuildAttributePriorityActivity(metaverseAttributeId, ordered);
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);

        foreach (var mapping in changed)
            AuditHelper.SetUpdated(mapping, initiatedBy);

        await Application.Repository.ConnectedSystems.UpdateSyncRuleMappingsAsync(changed);

        await CaptureAttributePriorityChangeOnAffectedRulesAsync(activity, changed,
            child => Application.Activities.CreateActivityAsync(child, initiatedBy));
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Audits and persists the changed mappings of an attribute priority change in a single transaction
    /// (API key initiated). A no-op change writes nothing and records no Activity.
    /// </summary>
    private async Task PersistAttributePriorityChangesAsync(int metaverseAttributeId, List<SyncRuleMapping> ordered, List<SyncRuleMapping> changed, ApiKey initiatedByApiKey)
    {
        if (changed.Count == 0)
            return;

        var activity = BuildAttributePriorityActivity(metaverseAttributeId, ordered);
        await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);

        foreach (var mapping in changed)
            AuditHelper.SetUpdated(mapping, initiatedByApiKey);

        await Application.Repository.ConnectedSystems.UpdateSyncRuleMappingsAsync(changed);

        await CaptureAttributePriorityChangeOnAffectedRulesAsync(activity, changed,
            child => Application.Activities.CreateActivityAsync(child, initiatedByApiKey));
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// An attribute priority change spans the Synchronisation Rules of every changed mapping, so one snapshot cannot
    /// represent it. Each affected rule instead captures its own versioned snapshot onto a child Activity linked to
    /// the parent reorder Activity, so every rule's configuration history shows the priority change. The rule is
    /// reloaded in full so the snapshot reflects persisted truth.
    /// </summary>
    private async Task CaptureAttributePriorityChangeOnAffectedRulesAsync(Activity parentActivity, List<SyncRuleMapping> changed, Func<Activity, Task> createChildActivityAsync)
    {
        foreach (var rule in await GetSyncRulesAnAttributePriorityChangeAffectsAsync(changed))
        {
            var childActivity = new Activity
            {
                TargetName = rule.Name,
                TargetType = ActivityTargetType.SynchronisationRule,
                TargetOperationType = ActivityTargetOperationType.Update,
                SyncRuleId = rule.Id,
                ParentActivityId = parentActivity.Id,
                Message = parentActivity.TargetName
            };
            await createChildActivityAsync(childActivity);
            var captureOutcome = await CaptureConfigurationChangeAsync(childActivity, rule, changeReason: null);

            // A reorder changes which import rule wins an attribute for the objects of every rule it touches, so each
            // affected rule's type is recorded as awaiting synchronisation (#2615). If a row cannot be recorded the
            // child has failed itself; the reorder it belongs to must not be left in progress behind it.
            try
            {
                RecordWhetherFullSynchronisationIsNeeded(childActivity, rule, captureOutcome, flaggedExportReview: false);
                await RecordConfigurationChangeAwaitingSynchronisationAsync(childActivity, rule, captureOutcome, isNew: false);
            }
            catch (ConfigurationChangeSynchronisationNotRecordedException ex)
            {
                await FailActivityOfUnrecordedChangeAsync(parentActivity, ex);
                throw;
            }

            await Application.Activities.CompleteActivityAsync(childActivity);
        }
    }

    /// <summary>
    /// The Synchronisation Rules an Attribute Priority change affects, as stored: one for each distinct rule whose Attribute
    /// Flow the change renumbers or whose "Null is a value" it changes. The save reads them after writing the change, to
    /// version each and record what it leaves awaiting synchronisation; its preflight reads them before, to say what the save
    /// will record (#2650). A rule that no longer exists is left out by both.
    /// </summary>
    private async Task<List<SyncRule>> GetSyncRulesAnAttributePriorityChangeAffectsAsync(IEnumerable<SyncRuleMapping> changed)
    {
        var rules = new List<SyncRule>();
        foreach (var ruleId in GetAffectedSyncRuleIds(changed))
        {
            var rule = await Application.Repository.ConnectedSystems.GetSyncRuleAsync(ruleId);
            if (rule != null)
                rules.Add(rule);
        }

        return rules;
    }

    /// <summary>
    /// The distinct Synchronisation Rules the given mappings belong to.
    /// </summary>
    private static IEnumerable<int> GetAffectedSyncRuleIds(IEnumerable<SyncRuleMapping> mappings) =>
        mappings
            // An unsaved mapping carries only the navigation (the scalar is still default); a persisted one
            // always carries the scalar, which is required (#1550).
            .Select(m => m.SyncRuleId != 0 ? m.SyncRuleId : m.SyncRule?.Id ?? 0)
            .Where(id => id != 0)
            .Distinct();

    /// <summary>
    /// Gives every Synchronisation Rule whose Attribute Flow was renumbered as a side effect of another rule's change
    /// (#2630) a configuration version for it, on a child Activity of the Activity that caused it. A rule starting or
    /// ceasing to contribute to a Metaverse Attribute makes JIM renumber every contributor's <c>Priority</c> to keep
    /// the list dense (or reset a sole remaining contributor to the "no explicit priority" sentinel). Those numbers are
    /// part of the other rules' configuration, but the caller versions only the rule it is editing, so the next
    /// unrelated edit of an affected rule used to show a Priority change nobody made in it ("not set to 1").
    /// <para>
    /// Unlike an explicit reorder (<see cref="CaptureAttributePriorityChangeOnAffectedRulesAsync"/>), which changes
    /// which rule wins and so records each rule's Object Type as awaiting synchronisation, this records nothing
    /// awaiting synchronisation and judges that no Full Synchronisation is needed
    /// (<see cref="Activity.ConfigurationChangeNeedsFullSynchronisation"/> false, set explicitly: a null would be counted
    /// by the configuration drift indicator, and a Priority edit is graded Sync-affecting). That is because the
    /// renumbering is order-preserving. It rewrites the numbers of the list as it stands in the order the engine
    /// resolves by (Priority, then mapping id), so no rule's precedence over another rule changes and no value changes.
    /// This holds for every caller: an added or removed contribution only inserts into or deletes from that order, an
    /// arriving contribution (a new or retargeted flow) is the edited rule's own and is placed below the rest, and a
    /// rule whose deletion is queued is already disabled, so its flows take no part in resolution wherever they sit.
    /// </para>
    /// <para>
    /// The child Activity carries the parent's initiator (user, API key or system) through the initiator triad, which
    /// is all a caller holding only an Activity has, such as the final step of a queued rule deletion on the Worker.
    /// The edited rule is excluded: its own Activity versions it, with the priorities it ends up with.
    /// </para>
    /// </summary>
    /// <param name="parentActivity">The Activity of the change that caused the renumbering, already created.</param>
    /// <param name="renumbered">The mappings whose priority the change rewrote. May include the edited rule's own.</param>
    /// <param name="editedSyncRuleId">The Synchronisation Rule the change was made to, which is not versioned here.</param>
    /// <param name="editedSyncRuleName">The name of that rule, for the child's message.</param>
    private async Task CaptureAttributePriorityRenumberingOnOtherRulesAsync(
        Activity parentActivity, IReadOnlyCollection<SyncRuleMapping> renumbered, int editedSyncRuleId, string? editedSyncRuleName)
    {
        if (renumbered.Count == 0)
            return;

        var versionedRuleCount = 0;
        foreach (var ruleId in GetAffectedSyncRuleIds(renumbered).Where(id => id != editedSyncRuleId))
        {
            var rule = await Application.Repository.ConnectedSystems.GetSyncRuleAsync(ruleId);
            if (rule == null)
            {
                Log.Debug("CaptureAttributePriorityRenumberingOnOtherRulesAsync: Synchronisation Rule {RuleId} no longer exists; " +
                    "nothing to version for the renumbering made by Activity {ActivityId}", ruleId, parentActivity.Id);
                continue;
            }

            var childActivity = new Activity
            {
                TargetName = rule.Name,
                TargetType = ActivityTargetType.SynchronisationRule,
                TargetOperationType = ActivityTargetOperationType.Update,
                SyncRuleId = ruleId,
                ParentActivityId = parentActivity.Id,
                MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.AttributePriorityRenumbered), editedSyncRuleName)
            };
            await Application.Activities.CreateActivityWithTriadAsync(
                childActivity, parentActivity.InitiatedByType, parentActivity.InitiatedById, parentActivity.InitiatedByName);

            await CaptureConfigurationChangeAsync(childActivity, rule, changeReason: null);

            // Explicitly false, never left null (see above): the numbers changed, the precedence did not.
            childActivity.ConfigurationChangeNeedsFullSynchronisation = false;
            await Application.Activities.CompleteActivityAsync(childActivity);
            versionedRuleCount++;
        }

        Log.Debug("CaptureAttributePriorityRenumberingOnOtherRulesAsync: Activity {ActivityId} renumbered {MappingCount} Attribute Flow(s); " +
            "gave {RuleCount} other Synchronisation Rule(s) a configuration version for it", parentActivity.Id, renumbered.Count, versionedRuleCount);
    }

    /// <summary>
    /// What saving a complete Attribute Priority order with <see cref="SetAttributePriorityOrderAsync(int, int, IReadOnlyList{ValueTuple{int, bool}}, MetaverseObject?)"/>
    /// would change and record, worked out before the save and without writing anything (#2650): each priority and
    /// "Null is a value" the order changes, and, as the preflight's effect, the Connected System Object Types the save will
    /// record as awaiting synchronisation, each with what processing it in full costs. The shared acknowledgement states
    /// that effect exactly as it states a Synchronisation Rule save's.
    /// <para>
    /// The answer cannot disagree with the save, because it is the save's own decision asked early. The same builder works
    /// out which mappings the order changes and refuses an order the save would refuse; the same rules are read; each is
    /// compared, as the save will have stored it, against the same baseline the save's capture compares against; the same
    /// policy decides which of them it records; and the same estimate is made of each type once.
    /// </para>
    /// <para>
    /// It writes nothing, and the mappings it renumbers in memory are put back as stored before it returns. On a
    /// change-tracked unit of work those are the very instances every later read returns, so a save made afterwards on the
    /// same unit of work writes nothing the preflight set.
    /// </para>
    /// </summary>
    /// <param name="metaverseObjectTypeId">The Metaverse Object Type that scopes the priority list.</param>
    /// <param name="metaverseAttributeId">The target Metaverse attribute.</param>
    /// <param name="orderedContributors">The contributors in the proposed priority order (highest first), each with its "Null is a value" flag.</param>
    /// <returns>The preflight. <see cref="ConfigurationChangePreflight.None"/> when the order changes nothing.</returns>
    /// <exception cref="ArgumentException">The order does not match the attribute's contributors, which the save would refuse too.</exception>
    public async Task<ConfigurationChangePreflight> EvaluateAttributePriorityOrderAsync(int metaverseObjectTypeId, int metaverseAttributeId, IReadOnlyList<(int MappingId, bool NullIsValue)> orderedContributors)
    {
        var (_, changed, before) = await BuildAttributePriorityFromFullOrderAsync(metaverseObjectTypeId, metaverseAttributeId, orderedContributors);
        if (changed.Count == 0)
            return ConfigurationChangePreflight.None;

        var proposed = changed.ToDictionary(mapping => mapping.Id, mapping => (mapping.Priority, mapping.NullIsValue));
        try
        {
            var targets = new List<(int ConnectedSystemId, string? ConnectedSystemName, int ObjectTypeId, string? ObjectTypeName)>();
            foreach (var rule in await GetSyncRulesAnAttributePriorityChangeAffectsAsync(changed))
            {
                // The save reads each rule back after writing the change; the preflight, which writes nothing, gives the rule
                // it read the priority and "Null is a value" the change will store, and asks what the capture will then find.
                SetAttributePriorityState(rule.AttributeFlowRules, proposed);
                var outcome = await Application.ConfigurationChangePreflight.OutcomeOfSyncRuleSaveAsync(rule);
                if (AwaitingSynchronisationTargetOf(rule, outcome) is { } target)
                    targets.Add(target);
            }

            var items = DescribeAttributePriorityChange(changed, before);
            return new ConfigurationChangePreflight
            {
                HighestClass = items.Max(item => item.Class),
                Items = items,
                Effect = new ConfigurationChangeEffect { ObjectTypesProcessedInFull = await EstimateEachObjectTypeOnceAsync(targets) }
            };
        }
        finally
        {
            // A change-tracked unit of work hands back the very instances the builder renumbered; put them as they are stored.
            SetAttributePriorityState(changed, before);
        }
    }

    /// <summary>
    /// Sets each listed mapping's priority and "Null is a value" to the state given for it; mappings not given are left alone.
    /// </summary>
    private static void SetAttributePriorityState(IEnumerable<SyncRuleMapping> mappings, IReadOnlyDictionary<int, (int Priority, bool NullIsValue)> state)
    {
        foreach (var mapping in mappings.Where(mapping => state.ContainsKey(mapping.Id)))
            (mapping.Priority, mapping.NullIsValue) = state[mapping.Id];
    }

    /// <summary>
    /// The changes an Attribute Priority order makes, one item for each priority and each "Null is a value" it changes, named
    /// by the Synchronisation Rule they belong to, so the acknowledgement lists them as it lists a rule's own changes.
    /// </summary>
    private static List<ConfigurationChangePreflightItem> DescribeAttributePriorityChange(
        IEnumerable<SyncRuleMapping> changed, IReadOnlyDictionary<int, (int Priority, bool NullIsValue)> before)
    {
        var items = new List<ConfigurationChangePreflightItem>();
        foreach (var mapping in changed)
        {
            var was = before[mapping.Id];
            var ruleName = mapping.SyncRule?.Name is { Length: > 0 } name ? name : $"Synchronisation Rule {mapping.SyncRuleId}";

            if (was.Priority != mapping.Priority)
                items.Add(AttributePriorityItem("priority", $"{ruleName} > Priority", DisplayPriority(was.Priority), DisplayPriority(mapping.Priority)));
            if (was.NullIsValue != mapping.NullIsValue)
                items.Add(AttributePriorityItem("nullIsValue", $"{ruleName} > Null is a value", DisplayFlag(was.NullIsValue), DisplayFlag(mapping.NullIsValue)));
        }

        return items;
    }

    private static ConfigurationChangePreflightItem AttributePriorityItem(string key, string label, string? oldValue, string? newValue) => new()
    {
        Key = key,
        Label = label,
        Class = ConfigurationChangeClassifier.ClassifyKey(ConfigurationSnapshotService.SyncRuleObjectType, key),
        ChangeType = ConfigurationDiffChangeType.Modified,
        OldDisplayValue = oldValue,
        NewDisplayValue = newValue
    };

    // int.MaxValue is the "sole contributor, no explicit priority" sentinel, which the change history leaves out too.
    private static string? DisplayPriority(int priority) =>
        priority == int.MaxValue ? null : priority.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string DisplayFlag(bool value) => value ? "Yes" : "No";

    /// <summary>
    /// Replaces the entire attribute priority order for a (Metaverse Object Type, Metaverse attribute) pair (#91),
    /// transactionally renumbering all contributing mappings' priorities and applying their "Null is a value" flags.
    /// The request must list every current contributor exactly once. Use <see cref="MoveAttributePriorityAsync(int, int, int, int, bool?, MetaverseObject?)"/>
    /// for the simpler "move one mapping to position N" gesture. Returns the resulting order (highest priority first).
    /// </summary>
    /// <param name="metaverseObjectTypeId">The Metaverse Object Type that scopes the priority list.</param>
    /// <param name="metaverseAttributeId">The target Metaverse attribute.</param>
    /// <param name="orderedContributors">The contributors in the desired priority order (highest first), each with its "Null is a value" flag.</param>
    /// <param name="initiatedBy">The user who initiated the change.</param>
    public async Task<List<SyncRuleMapping>> SetAttributePriorityOrderAsync(int metaverseObjectTypeId, int metaverseAttributeId, IReadOnlyList<(int MappingId, bool NullIsValue)> orderedContributors, MetaverseObject? initiatedBy)
    {
        var (ordered, changed, _) = await BuildAttributePriorityFromFullOrderAsync(metaverseObjectTypeId, metaverseAttributeId, orderedContributors);
        await PersistAttributePriorityChangesAsync(metaverseAttributeId, ordered, changed, initiatedBy);
        return ordered;
    }

    /// <summary>
    /// Replaces the entire attribute priority order for a (Metaverse Object Type, Metaverse attribute) pair (#91, API key initiated).
    /// Returns the resulting order (highest priority first).
    /// </summary>
    public async Task<List<SyncRuleMapping>> SetAttributePriorityOrderAsync(int metaverseObjectTypeId, int metaverseAttributeId, IReadOnlyList<(int MappingId, bool NullIsValue)> orderedContributors, ApiKey initiatedByApiKey)
    {
        var (ordered, changed, _) = await BuildAttributePriorityFromFullOrderAsync(metaverseObjectTypeId, metaverseAttributeId, orderedContributors);
        await PersistAttributePriorityChangesAsync(metaverseAttributeId, ordered, changed, initiatedByApiKey);
        return ordered;
    }

    /// <summary>
    /// Moves a single contributing mapping to the given 1-based priority position for a (Metaverse Object Type,
    /// Metaverse attribute) pair (#91), shuffling the other contributors to keep the list contiguous, then
    /// transactionally renumbering all affected rows. Optionally updates the moved mapping's "Null is a value"
    /// flag. This is the deterministic, single-request reorder: the admin states only the new position and the
    /// engine maintains a gap-free, duplicate-free order. Returns the resulting order (highest priority first).
    /// </summary>
    /// <param name="metaverseObjectTypeId">The Metaverse Object Type that scopes the priority list.</param>
    /// <param name="metaverseAttributeId">The target Metaverse attribute.</param>
    /// <param name="mappingId">The contributing mapping to move.</param>
    /// <param name="targetPosition">The desired 1-based priority position (1 = highest). Clamped to the valid range.</param>
    /// <param name="nullIsValue">When supplied, also sets the moved mapping's "Null is a value" flag.</param>
    /// <param name="initiatedBy">The user who initiated the change.</param>
    public async Task<List<SyncRuleMapping>> MoveAttributePriorityAsync(int metaverseObjectTypeId, int metaverseAttributeId, int mappingId, int targetPosition, bool? nullIsValue, MetaverseObject? initiatedBy)
    {
        var (ordered, changed) = await BuildAttributePriorityFromMoveAsync(metaverseObjectTypeId, metaverseAttributeId, mappingId, targetPosition, nullIsValue);
        await PersistAttributePriorityChangesAsync(metaverseAttributeId, ordered, changed, initiatedBy);
        return ordered;
    }

    /// <summary>
    /// Moves a single contributing mapping to the given 1-based priority position (#91, API key initiated).
    /// Returns the resulting order (highest priority first).
    /// </summary>
    public async Task<List<SyncRuleMapping>> MoveAttributePriorityAsync(int metaverseObjectTypeId, int metaverseAttributeId, int mappingId, int targetPosition, bool? nullIsValue, ApiKey initiatedByApiKey)
    {
        var (ordered, changed) = await BuildAttributePriorityFromMoveAsync(metaverseObjectTypeId, metaverseAttributeId, mappingId, targetPosition, nullIsValue);
        await PersistAttributePriorityChangesAsync(metaverseAttributeId, ordered, changed, initiatedByApiKey);
        return ordered;
    }
    #endregion

    #region Connected System Run Profiles
    public async Task CreateConnectedSystemRunProfileAsync(ConnectedSystemRunProfile connectedSystemRunProfile, MetaverseObject? initiatedBy)
    {
        if (connectedSystemRunProfile == null)
            throw new ArgumentNullException(nameof(connectedSystemRunProfile));

        // Run Profile Safeguards (#1618): an export limit only makes sense on an Export Run Profile.
        var safeguardsError = RunProfileSafeguardsValidator.Validate(connectedSystemRunProfile);
        if (safeguardsError != null)
            throw new ArgumentException(safeguardsError);

        // Core: IsRunProfileValid only reads ConnectorDefinition.Supports* and we read .Name for activity context.
        var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemRunProfile.ConnectedSystemId) ?? throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.RunProfileNoConnectedSystem)));
        if (!IsRunProfileValid(connectedSystem, connectedSystemRunProfile))
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.RunProfileNotValidForConnector)));

        await EnsureRunProfileNameIsUniqueAsync(connectedSystemRunProfile, connectedSystem.Name, excludeRunProfileId: null);

        // every CRUD operation requires tracking with an activity...
        var activity = new Activity
        {
            TargetName = connectedSystemRunProfile.Name,
            TargetContext = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystemRunProfile,
            TargetOperationType = ActivityTargetOperationType.Create,
            ConnectedSystemId = connectedSystemRunProfile.ConnectedSystemId
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);
        AuditHelper.SetCreated(connectedSystemRunProfile, initiatedBy);
        await CreateRunProfileOrRefuseNameClashAsync(connectedSystemRunProfile, connectedSystem.Name, activity);

        // now the Run Profile has been persisted, associated it with the activity and complete it.
        activity.ConnectedSystemRunProfileId = connectedSystemRunProfile.Id;
        await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystemRunProfile.ConnectedSystemId);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Creates a Connected System Run Profile (initiated by API key).
    /// </summary>
    public async Task CreateConnectedSystemRunProfileAsync(ConnectedSystemRunProfile connectedSystemRunProfile, ApiKey initiatedByApiKey)
    {
        if (connectedSystemRunProfile == null)
            throw new ArgumentNullException(nameof(connectedSystemRunProfile));

        // Run Profile Safeguards (#1618): an export limit only makes sense on an Export Run Profile.
        var safeguardsError = RunProfileSafeguardsValidator.Validate(connectedSystemRunProfile);
        if (safeguardsError != null)
            throw new ArgumentException(safeguardsError);

        // Core: IsRunProfileValid only reads ConnectorDefinition.Supports* and we read .Name for activity context.
        var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemRunProfile.ConnectedSystemId) ?? throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.RunProfileNoConnectedSystem)));
        if (!IsRunProfileValid(connectedSystem, connectedSystemRunProfile))
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.RunProfileNotValidForConnector)));

        await EnsureRunProfileNameIsUniqueAsync(connectedSystemRunProfile, connectedSystem.Name, excludeRunProfileId: null);

        var activity = new Activity
        {
            TargetName = connectedSystemRunProfile.Name,
            TargetContext = connectedSystem.Name,
            TargetType = ActivityTargetType.ConnectedSystemRunProfile,
            TargetOperationType = ActivityTargetOperationType.Create,
            ConnectedSystemId = connectedSystemRunProfile.ConnectedSystemId
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
        AuditHelper.SetCreated(connectedSystemRunProfile, initiatedByApiKey);
        await CreateRunProfileOrRefuseNameClashAsync(connectedSystemRunProfile, connectedSystem.Name, activity);

        activity.ConnectedSystemRunProfileId = connectedSystemRunProfile.Id;
        await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystemRunProfile.ConnectedSystemId);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    public async Task DeleteConnectedSystemRunProfileAsync(ConnectedSystemRunProfile connectedSystemRunProfile, MetaverseObject? initiatedBy)
    {
        if (connectedSystemRunProfile == null)
            return;

        // Get Connected System name for activity context (Core: only .Name is read).
        var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemRunProfile.ConnectedSystemId);

        // every CRUD operation requires tracking with an activity...
        var activity = new Activity
        {
            TargetName = connectedSystemRunProfile.Name,
            TargetContext = connectedSystem?.Name,
            ConnectedSystemRunType = connectedSystemRunProfile.RunType,
            TargetType = ActivityTargetType.ConnectedSystemRunProfile,
            TargetOperationType = ActivityTargetOperationType.Delete,
            ConnectedSystemId = connectedSystemRunProfile.ConnectedSystemId
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);
        await Application.Repository.ConnectedSystems.DeleteConnectedSystemRunProfileAsync(connectedSystemRunProfile);
        await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystemRunProfile.ConnectedSystemId);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Deletes a Connected System Run Profile (initiated by API key).
    /// </summary>
    public async Task DeleteConnectedSystemRunProfileAsync(ConnectedSystemRunProfile connectedSystemRunProfile, ApiKey initiatedByApiKey)
    {
        if (connectedSystemRunProfile == null)
            return;

        // Get Connected System name for activity context (Core: only .Name is read).
        var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemRunProfile.ConnectedSystemId);

        var activity = new Activity
        {
            TargetName = connectedSystemRunProfile.Name,
            TargetContext = connectedSystem?.Name,
            ConnectedSystemRunType = connectedSystemRunProfile.RunType,
            TargetType = ActivityTargetType.ConnectedSystemRunProfile,
            TargetOperationType = ActivityTargetOperationType.Delete,
            ConnectedSystemId = connectedSystemRunProfile.ConnectedSystemId
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
        await Application.Repository.ConnectedSystems.DeleteConnectedSystemRunProfileAsync(connectedSystemRunProfile);
        await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystemRunProfile.ConnectedSystemId);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    public async Task UpdateConnectedSystemRunProfileAsync(ConnectedSystemRunProfile connectedSystemRunProfile, MetaverseObject? initiatedBy,
        bool allSelectedPartitions = false)
    {
        if (connectedSystemRunProfile == null)
            throw new ArgumentNullException(nameof(connectedSystemRunProfile));

        // SPEC-1082 D10: Verification Mode only applies to Full Import.
        if (connectedSystemRunProfile.VerifyImportContentHashes && connectedSystemRunProfile.RunType != ConnectedSystemRunType.FullImport)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.RunProfileVerifyFullImportOnly)));

        // Run Profile Safeguards (#1618): an export limit only makes sense on an Export Run Profile.
        var safeguardsError = RunProfileSafeguardsValidator.Validate(connectedSystemRunProfile);
        if (safeguardsError != null)
            throw new ArgumentException(safeguardsError);

        await ApplyRunProfileEnabledStateChangeAsync(connectedSystemRunProfile, allSelectedPartitions);

        // Get Connected System name for activity context (Core: only .Name is read).
        var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemRunProfile.ConnectedSystemId);

        // #3269: a Run Profile never clashes with itself, so keeping its name or changing only its case is allowed.
        await EnsureRunProfileNameIsUniqueAsync(connectedSystemRunProfile, DescribeConnectedSystem(connectedSystem, connectedSystemRunProfile),
            excludeRunProfileId: connectedSystemRunProfile.Id);

        // every CRUD operation requires tracking with an activity...
        var activity = new Activity
        {
            TargetName = connectedSystemRunProfile.Name,
            TargetContext = connectedSystem?.Name,
            TargetType = ActivityTargetType.ConnectedSystemRunProfile,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConnectedSystemRunProfileId = connectedSystemRunProfile.Id,
            ConnectedSystemId = connectedSystemRunProfile.ConnectedSystemId
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);
        AuditHelper.SetUpdated(connectedSystemRunProfile, initiatedBy);
        await UpdateRunProfileOrRefuseNameClashAsync(connectedSystemRunProfile, DescribeConnectedSystem(connectedSystem, connectedSystemRunProfile), activity);
        await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystemRunProfile.ConnectedSystemId);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Updates a Connected System Run Profile (initiated by API key).
    /// </summary>
    public async Task UpdateConnectedSystemRunProfileAsync(ConnectedSystemRunProfile connectedSystemRunProfile, ApiKey initiatedByApiKey,
        bool allSelectedPartitions = false)
    {
        if (connectedSystemRunProfile == null)
            throw new ArgumentNullException(nameof(connectedSystemRunProfile));

        // SPEC-1082 D10: Verification Mode only applies to Full Import.
        if (connectedSystemRunProfile.VerifyImportContentHashes && connectedSystemRunProfile.RunType != ConnectedSystemRunType.FullImport)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.RunProfileVerifyFullImportOnly)));

        // Run Profile Safeguards (#1618): an export limit only makes sense on an Export Run Profile.
        var safeguardsError = RunProfileSafeguardsValidator.Validate(connectedSystemRunProfile);
        if (safeguardsError != null)
            throw new ArgumentException(safeguardsError);

        await ApplyRunProfileEnabledStateChangeAsync(connectedSystemRunProfile, allSelectedPartitions);

        // Get Connected System name for activity context (Core: only .Name is read).
        var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemRunProfile.ConnectedSystemId);

        // #3269: a Run Profile never clashes with itself, so keeping its name or changing only its case is allowed.
        await EnsureRunProfileNameIsUniqueAsync(connectedSystemRunProfile, DescribeConnectedSystem(connectedSystem, connectedSystemRunProfile),
            excludeRunProfileId: connectedSystemRunProfile.Id);

        var activity = new Activity
        {
            TargetName = connectedSystemRunProfile.Name,
            TargetContext = connectedSystem?.Name,
            TargetType = ActivityTargetType.ConnectedSystemRunProfile,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConnectedSystemRunProfileId = connectedSystemRunProfile.Id,
            ConnectedSystemId = connectedSystemRunProfile.ConnectedSystemId
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
        AuditHelper.SetUpdated(connectedSystemRunProfile, initiatedByApiKey);
        await UpdateRunProfileOrRefuseNameClashAsync(connectedSystemRunProfile, DescribeConnectedSystem(connectedSystem, connectedSystemRunProfile), activity);
        await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystemRunProfile.ConnectedSystemId);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Refuses a Run Profile name another Run Profile on the same Connected System already has (#3269), compared ignoring
    /// case and leading or trailing spaces. Checked before the Activity is created, so a refusal leaves nothing behind;
    /// the database's unique index catches a clash saved after this check (see
    /// <see cref="CreateRunProfileOrRefuseNameClashAsync"/>).
    /// </summary>
    /// <param name="runProfile">The Run Profile being created or renamed.</param>
    /// <param name="connectedSystemName">The Connected System's name, for the refusal.</param>
    /// <param name="excludeRunProfileId">The Run Profile being renamed, which never clashes with itself; null on create.</param>
    /// <exception cref="RunProfileNameConflictException">The name is taken.</exception>
    private async Task EnsureRunProfileNameIsUniqueAsync(ConnectedSystemRunProfile runProfile, string connectedSystemName, int? excludeRunProfileId)
    {
        var existing = await Application.Repository.ConnectedSystems.GetConnectedSystemRunProfileNamesAsync(runProfile.ConnectedSystemId);
        var clash = RunProfileNames.FindClash(existing, runProfile.Name, excludeRunProfileId);
        if (clash != null)
            throw new RunProfileNameConflictException(runProfile.Name, clash, connectedSystemName);
    }

    /// <summary>
    /// Creates the Run Profile, turning the database's refusal of a name saved by someone else since
    /// <see cref="EnsureRunProfileNameIsUniqueAsync"/> looked (#3269) into the same refusal that check gives, and failing
    /// the Activity with it.
    /// </summary>
    private async Task CreateRunProfileOrRefuseNameClashAsync(ConnectedSystemRunProfile runProfile, string connectedSystemName, Activity activity)
    {
        try
        {
            await Application.Repository.ConnectedSystems.CreateConnectedSystemRunProfileAsync(runProfile);
        }
        catch (RunProfileNameNotUniqueException ex)
        {
            throw await RefuseRacedRunProfileNameAsync(runProfile, connectedSystemName, null, activity, ex);
        }
    }

    /// <summary>
    /// Saves the Run Profile's changes, refusing a name raced in since the check as
    /// <see cref="CreateRunProfileOrRefuseNameClashAsync"/> does.
    /// </summary>
    private async Task UpdateRunProfileOrRefuseNameClashAsync(ConnectedSystemRunProfile runProfile, string connectedSystemName, Activity activity)
    {
        try
        {
            await Application.Repository.ConnectedSystems.UpdateConnectedSystemRunProfileAsync(runProfile);
        }
        catch (RunProfileNameNotUniqueException ex)
        {
            throw await RefuseRacedRunProfileNameAsync(runProfile, connectedSystemName, runProfile.Id, activity, ex);
        }
    }

    private async Task<RunProfileNameConflictException> RefuseRacedRunProfileNameAsync(ConnectedSystemRunProfile runProfile,
        string connectedSystemName, int? excludeRunProfileId, Activity activity, RunProfileNameNotUniqueException cause)
    {
        // Name the Run Profile that won the race, as it is stored; fall back to the requested name should it have gone again.
        var existing = await Application.Repository.ConnectedSystems.GetConnectedSystemRunProfileNamesAsync(runProfile.ConnectedSystemId);
        var clash = RunProfileNames.FindClash(existing, runProfile.Name, excludeRunProfileId) ?? runProfile.Name;
        var conflict = new RunProfileNameConflictException(runProfile.Name, clash, connectedSystemName, cause);
        await Application.Activities.FailActivityWithErrorAsync(activity, conflict.Detail);
        return conflict;
    }

    /// <summary>
    /// The Connected System's name for a refusal; its Id should it no longer exist.
    /// </summary>
    private static string DescribeConnectedSystem(ConnectedSystem? connectedSystem, ConnectedSystemRunProfile runProfile) =>
        connectedSystem?.Name ?? runProfile.ConnectedSystemId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Applies an update's enabled state against the state that is stored (#2740), throwing when the update is refused:
    /// enabling a Run Profile that a removed partition disabled without saying what it reads. Read as a projection, so the
    /// judgement is never made against a tracked copy the caller already edited.
    /// </summary>
    /// <exception cref="ArgumentException">The update would enable a Run Profile a removed partition disabled with no
    /// Partition and without <paramref name="allSelectedPartitions"/>.</exception>
    private async Task ApplyRunProfileEnabledStateChangeAsync(ConnectedSystemRunProfile connectedSystemRunProfile, bool allSelectedPartitions)
    {
        var stored = await Application.Repository.ConnectedSystems.GetConnectedSystemRunProfileEnabledStateAsync(connectedSystemRunProfile.Id);
        var refusal = RunProfileEnablement.ApplyEnabledStateChange(stored, connectedSystemRunProfile, allSelectedPartitions);
        if (refusal != null)
            throw new ArgumentException(refusal);
    }

    public async Task<List<ConnectedSystemRunProfile>> GetConnectedSystemRunProfilesAsync(ConnectedSystem connectedSystem)
    {
        return await GetConnectedSystemRunProfilesAsync(connectedSystem.Id);
    }

    public async Task<List<ConnectedSystemRunProfile>> GetConnectedSystemRunProfilesAsync(int connectedSystemId)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemRunProfilesAsync(connectedSystemId);
    }

    public async Task<ConnectedSystemRunProfileHeader?> GetConnectedSystemRunProfileHeaderAsync(int connectedSystemRunProfileId)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemRunProfileHeaderAsync(connectedSystemRunProfileId);
    }

    /// <summary>
    /// Captures the foreign-key id of every navigation property on a new Synchronisation Rule that points to an
    /// already-persisted entity (the Connected System, the object types, and the attributes referenced by its
    /// matching rules, Attribute Flow mappings and scoping criteria), then nulls those navigation properties.
    /// The web and API callers build the rule from entities loaded in an earlier, now-disposed scope: the FK
    /// scalars are unset and the loaded graph can contain duplicate instances of the same entity. Reducing every
    /// reference to an FK scalar leaves the repository's Add() with only the new rows to insert, so EF neither
    /// re-inserts existing entities (FK violations / duplicate-key errors) nor trips over duplicate-instance
    /// tracking conflicts.
    /// </summary>
    private static void DetachExistingEntityReferences(SyncRule syncRule)
    {
        if (syncRule.ConnectedSystem != null)
        {
            syncRule.ConnectedSystemId = syncRule.ConnectedSystem.Id;
            syncRule.ConnectedSystem = null!;
        }
        if (syncRule.ConnectedSystemObjectType != null)
        {
            syncRule.ConnectedSystemObjectTypeId = syncRule.ConnectedSystemObjectType.Id;
            syncRule.ConnectedSystemObjectType = null!;
        }
        if (syncRule.MetaverseObjectType != null)
        {
            syncRule.MetaverseObjectTypeId = syncRule.MetaverseObjectType.Id;
            syncRule.MetaverseObjectType = null!;
        }

        foreach (var matchingRule in syncRule.ObjectMatchingRules)
        {
            if (matchingRule.TargetMetaverseAttribute != null)
            {
                matchingRule.TargetMetaverseAttributeId = matchingRule.TargetMetaverseAttribute.Id;
                matchingRule.TargetMetaverseAttribute = null;
            }
            foreach (var source in matchingRule.Sources)
            {
                if (source.ConnectedSystemAttribute != null)
                {
                    source.ConnectedSystemAttributeId = source.ConnectedSystemAttribute.Id;
                    source.ConnectedSystemAttribute = null;
                }
            }
        }

        foreach (var mapping in syncRule.AttributeFlowRules)
        {
            if (mapping.TargetMetaverseAttribute != null)
            {
                mapping.TargetMetaverseAttributeId = mapping.TargetMetaverseAttribute.Id;
                mapping.TargetMetaverseAttribute = null;
            }
            if (mapping.TargetConnectedSystemAttribute != null)
            {
                mapping.TargetConnectedSystemAttributeId = mapping.TargetConnectedSystemAttribute.Id;
                mapping.TargetConnectedSystemAttribute = null;
            }
            foreach (var source in mapping.Sources)
            {
                if (source.ConnectedSystemAttribute != null)
                {
                    source.ConnectedSystemAttributeId = source.ConnectedSystemAttribute.Id;
                    source.ConnectedSystemAttribute = null;
                }
                if (source.MetaverseAttribute != null)
                {
                    source.MetaverseAttributeId = source.MetaverseAttribute.Id;
                    source.MetaverseAttribute = null;
                }
            }
        }

        foreach (var group in syncRule.ObjectScopingCriteriaGroups)
            DetachScopingGroupReferences(group);
    }

    /// <summary>
    /// Recursively detaches the attribute references on a scoping criteria group and its child groups,
    /// capturing each criterion's FK id and nulling its navigation property. See <see cref="DetachExistingEntityReferences"/>.
    /// </summary>
    private static void DetachScopingGroupReferences(SyncRuleScopingCriteriaGroup group)
    {
        foreach (var criteria in group.Criteria)
        {
            if (criteria.MetaverseAttribute != null)
            {
                criteria.MetaverseAttributeId = criteria.MetaverseAttribute.Id;
                criteria.MetaverseAttribute = null;
            }
            if (criteria.ConnectedSystemAttribute != null)
            {
                criteria.ConnectedSystemAttributeId = criteria.ConnectedSystemAttribute.Id;
                criteria.ConnectedSystemAttribute = null;
            }
            if (criteria.ConnectedObjectType != null)
            {
                criteria.ConnectedObjectTypeId = criteria.ConnectedObjectType.Id;
                criteria.ConnectedObjectType = null;
            }
        }
        foreach (var child in group.ChildGroups)
            DetachScopingGroupReferences(child);
    }

    /// <summary>
    /// Checks every scoping criterion on the save path that the portal, the REST API and PowerShell share: the shared
    /// <see cref="CriterionValidation"/> rule (#2053: an operator applicable to the attribute's type in scoping, the value
    /// it compares against, a pattern JIM can run, and a relative date only on a date), and, for an expression criterion,
    /// whether it could ever be evaluated for objects of the rule's scoped type (#2054,
    /// <see cref="ScopingCriterionExpressionValidator"/>).
    /// <para>
    /// A problem with a new or changed criterion refuses the save (<see cref="ArgumentException"/>), since the evaluator
    /// could never satisfy it and would silently drop objects from scope. A problem with a criterion the save leaves as it
    /// was is only reported (<see cref="SyncRuleScopingCriteria.SaveWarnings"/>), as for Attribute Flow expressions
    /// (#2055 Phase 3): a criterion can stop being valid after it was saved (an attribute's type changes, an attribute an
    /// expression reads is renamed), and refusing it then would stop the rule being saved at all, disabling it included.
    /// </para>
    /// Must run before <see cref="DetachExistingEntityReferences"/>, while the attribute navigation properties are still
    /// populated, and before anything flushes, so the stored criteria read are what is stored and not the edit.
    /// </summary>
    private async Task ValidateScopingCriteriaAsync(SyncRule syncRule)
    {
        var criteria = AllScopingCriteria(syncRule.ObjectScopingCriteriaGroups).ToList();
        if (criteria.Count == 0)
            return;

        var storedIds = criteria.Where(c => c.Id > 0).Select(c => c.Id).ToList();
        var stored = storedIds.Count > 0
            ? await Application.Repository.ConnectedSystems.GetSyncRuleScopingCriterionStatesAsync(storedIds) ?? []
            : [];

        (IReadOnlyCollection<string> AttributeNames, string ObjectTypeName)? scopedSchema = null;
        foreach (var criterion in criteria)
        {
            criterion.SaveWarnings.Clear();
            var problems = new List<(string Subject, string Reason)>();

            if (criterion.GetAttributeDataType() is { } attributeType)
            {
                // A criterion whose operator takes no value is stored without one, whatever the caller sent.
                CriterionValidation.ClearValues(criterion);
                var attributeName = criterion.GetAttributeName() ?? "an attribute";
                if (CriterionValidation.Validate(criterion, attributeType, CriterionContext.Scoping, attributeName) is { } reason)
                    problems.Add((attributeName, reason));
            }

            if (criterion.IsConnection && await DescribeConnectionProblemAsync(syncRule, criterion) is { } connectionProblem)
                problems.Add(connectionProblem);

            if (criterion.IsExpression)
            {
                scopedSchema ??= await LoadScopedSchemaAsync(syncRule);
                var (attributeNames, objectTypeName) = scopedSchema.Value;
                if (_scopingCriterionExpressionValidator.DescribeProblem(criterion, syncRule.Direction, attributeNames, objectTypeName) is { } reason)
                    problems.Add((criterion.Expression!, reason));
            }

            if (problems.Count == 0)
                continue;

            var unchanged = criterion.Id > 0 && stored.TryGetValue(criterion.Id, out var state) && state.IsUnchangedIn(criterion);
            if (!unchanged)
            {
                var refusal = LocalisedExceptions.Argument(Msg.Create(nameof(CsText.ScopingCriterionCannotBeSaved), problems[0].Subject, problems[0].Reason));
                Log.Warning("CreateOrUpdateSyncRuleAsync: rejecting Synchronisation Rule; {Message}", LogSanitiser.Sanitise(refusal.Message));
                throw refusal;
            }

            foreach (var (subject, reason) in problems)
            {
                var warning = Msg.Create(nameof(CsText.ScopingCriterionLeftAsWas), subject, reason);
                criterion.AddSaveWarning(warning);
                Log.Warning("CreateOrUpdateSyncRuleAsync: Synchronisation Rule {SyncRuleId} saved with an unchanged invalid scoping criterion; {Warning}",
                    syncRule.Id, LogSanitiser.Sanitise(warning.ToEnglish()));
            }
        }
    }

    /// <summary>
    /// What is wrong with a connection criterion (#2021), with the connection it names as the subject; null when it can
    /// be saved. It belongs on an export rule only (an import rule's scope reads a Connected System Object, which has no
    /// connections of its own), tests "has" or "has no", names nothing else, and names an Object Type that exists.
    /// </summary>
    private async Task<(string Subject, string Reason)?> DescribeConnectionProblemAsync(SyncRule syncRule, SyncRuleScopingCriteria criterion)
    {
        var typeId = criterion.ConnectedObjectTypeId ?? criterion.ConnectedObjectType!.Id;
        var connectedObjectType = criterion.ConnectedObjectType ?? await Application.Repository.ConnectedSystems.GetObjectTypeAsync(typeId);
        var subject = connectedObjectType != null
            ? $"connection to {SyncRuleScopingCriteria.DescribeConnection(connectedObjectType)}"
            : $"connection to Object Type {typeId}";

        if (syncRule.Direction != SyncRuleDirection.Export)
            return (subject, "connection criteria are for export rules only, since an import rule's scope reads a Connected System Object, which has no connections of its own");

        if (criterion.MetaverseAttributeId.HasValue || criterion.MetaverseAttribute != null ||
            criterion.ConnectedSystemAttributeId.HasValue || criterion.ConnectedSystemAttribute != null ||
            criterion.IsExpression || criterion.CompareAs.HasValue)
            return (subject, "a connection criterion tests a connection, so it names no attribute or expression as well");

        if (!SyncRuleScopingCriteria.IsConnectionOperator(criterion.ComparisonType))
            return (subject, "a connection criterion can only test that the object has, or has no, connection to an object of the type");

        return connectedObjectType == null
            ? (subject, $"no Connected System Object Type with ID {typeId} exists")
            : null;
    }

    /// <summary>
    /// The names of the rule's scoped object type's attributes and the type's name, for checking what an expression
    /// criterion reads. The type is loaded with its attributes when the rule carries it without them.
    /// </summary>
    private async Task<(IReadOnlyCollection<string> AttributeNames, string ObjectTypeName)> LoadScopedSchemaAsync(SyncRule syncRule)
    {
        if (syncRule.Direction == SyncRuleDirection.Export)
        {
            var type = syncRule.MetaverseObjectType is { Attributes.Count: > 0 } loaded
                ? loaded
                : await Application.Repository.Metaverse.GetMetaverseObjectTypeAsync(syncRule.MetaverseObjectTypeId, includeChildObjects: true);
            return (type?.Attributes.Select(a => a.Name).ToList() ?? [],
                type?.Name ?? syncRule.MetaverseObjectType?.Name ?? "the Metaverse Object Type");
        }

        var objectType = syncRule.ConnectedSystemObjectType is { Attributes.Count: > 0 } loadedType
            ? loadedType
            : await Application.Repository.ConnectedSystems.GetObjectTypeAsync(syncRule.ConnectedSystemObjectTypeId);
        return (objectType?.Attributes.Select(a => a.Name).ToList() ?? [],
            objectType?.Name ?? syncRule.ConnectedSystemObjectType?.Name ?? "the Connected System Object Type");
    }

    private static IEnumerable<SyncRuleScopingCriteria> AllScopingCriteria(IEnumerable<SyncRuleScopingCriteriaGroup> groups) =>
        groups.SelectMany(group => group.Criteria.Concat(AllScopingCriteria(group.ChildGroups)));

    /// <summary>
    /// Clears navigation properties on a new SyncRuleMapping (and its sources) that reference
    /// existing entities, so that EF Core's Add() graph traversal does not attempt to insert them
    /// as duplicates. FK IDs remain set.
    /// </summary>
    private static void ClearMappingNavigationProperties(SyncRuleMapping mapping)
    {
        // Clear SyncRule nav property (SyncRuleId FK is set)
        mapping.SyncRule = null;

        // Clear target attribute nav properties (FK IDs are set)
        mapping.TargetMetaverseAttribute = null;
        mapping.TargetConnectedSystemAttribute = null;

        // Clear source attribute nav properties (FK IDs are set)
        foreach (var source in mapping.Sources)
        {
            source.ConnectedSystemAttribute = null;
            source.MetaverseAttribute = null;
        }
    }

    private static bool AreRunProfilesValid(ConnectedSystem connectedSystem)
    {
        if (connectedSystem == null)
            return false;

        if (connectedSystem.RunProfiles == null || connectedSystem.RunProfiles.Count == 0)
            return true;

        foreach (var runProfile in connectedSystem.RunProfiles)
        {
            if (!IsRunProfileValid(connectedSystem, runProfile))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Checks if any Run Profile types are not supported by the connectors capabilities.
    /// </summary>
    private static bool IsRunProfileValid(ConnectedSystem connectedSystem, ConnectedSystemRunProfile runProfile)
    {
        if (runProfile == null)
            return false;

        if (runProfile.RunType == ConnectedSystemRunType.FullImport && !connectedSystem.ConnectorDefinition.SupportsFullImport)
            return false;

        if (runProfile.RunType == ConnectedSystemRunType.DeltaImport && !connectedSystem.ConnectorDefinition.SupportsDeltaImport)
            return false;

        if (runProfile.RunType == ConnectedSystemRunType.Export && !connectedSystem.ConnectorDefinition.SupportsExport)
            return false;

        // SPEC-1082 D10: Verification Mode only applies to Full Import. Validated here (not just in
        // the REST controller) so the portal, which calls this Application-layer method directly, is
        // also protected.
        if (runProfile.VerifyImportContentHashes && runProfile.RunType != ConnectedSystemRunType.FullImport)
            return false;

        return true;
    }
    #endregion
    
    #region Pending Exports
    /// <summary>
    /// Retrieves all the Pending Exports for a given Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System the Pending Exports relate to.</param>
    public async Task<List<PendingExport>> GetPendingExportsAsync(int connectedSystemId)
    {
        return await Application.Repository.ConnectedSystems.GetPendingExportsAsync(connectedSystemId);
    }
    
    /// <summary>
    /// Retrieves the count of how many Pending Export objects there are for a particular Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System the Pending Exports relate to.</param>
    public async Task<int> GetPendingExportsCountAsync(int connectedSystemId)
    {
        return await Application.Repository.ConnectedSystems.GetPendingExportsCountAsync(connectedSystemId);
    }

    /// <summary>
    /// Retrieves the count of Pending Export objects for a Connected System with optional filtering
    /// by change type and status. Optimised for fast counting without loading entity data.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    /// <param name="changeType">Optional change type to filter by (Create, Update, Delete).</param>
    /// <param name="status">Optional status to filter by (Pending, Exported, etc.).</param>
    /// <param name="failingOnly">Whether to count only the Pending Exports whose last attempt failed.</param>
    /// <returns>The count of matching Pending Export objects.</returns>
    public async Task<int> GetPendingExportsFilteredCountAsync(
        int connectedSystemId,
        PendingExportChangeType? changeType = null,
        PendingExportStatus? status = null,
        bool failingOnly = false)
    {
        return await Application.Repository.ConnectedSystems.GetPendingExportsFilteredCountAsync(connectedSystemId, changeType, status, failingOnly);
    }

    /// <summary>
    /// How many of a Connected System's Pending Exports are failing, and since when the longest-failing one has been.
    /// Each is attempted again at every export run until it succeeds (#2119).
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    public async Task<PendingExportFailureSummary> GetPendingExportFailureSummaryAsync(int connectedSystemId)
    {
        return await Application.Repository.ConnectedSystems.GetPendingExportFailureSummaryAsync(connectedSystemId);
    }

    /// <summary>
    /// Deletes a Pending Export object.
    /// </summary>
    /// <param name="pendingExport">The Pending Export to delete.</param>
    public async Task DeletePendingExportAsync(PendingExport pendingExport)
    {
        await Application.Repository.ConnectedSystems.DeletePendingExportAsync(pendingExport);
    }

    /// <summary>
    /// Updates a Pending Export object.
    /// Used when removing successfully applied attribute changes and updating error tracking.
    /// </summary>
    /// <param name="pendingExport">The Pending Export to update.</param>
    public async Task UpdatePendingExportAsync(PendingExport pendingExport)
    {
        await Application.Repository.ConnectedSystems.UpdatePendingExportAsync(pendingExport);
    }

    /// <summary>
    /// Creates multiple Pending Export objects in a single batch operation.
    /// Used to efficiently create Pending Exports during sync export evaluation.
    /// </summary>
    /// <param name="pendingExports">The Pending Exports to create.</param>
    /// <summary>
    /// Updates multiple Pending Export objects in a single batch operation.
    /// Used to efficiently update Pending Exports during sync.
    /// </summary>
    /// <param name="pendingExports">The Pending Exports to update.</param>
    public async Task UpdatePendingExportsAsync(IEnumerable<PendingExport> pendingExports)
    {
        await Application.Repository.ConnectedSystems.UpdatePendingExportsAsync(pendingExports);
    }

    /// <summary>
    /// Retrieves a page of Pending Export headers for a Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    /// <param name="page">Which page to return results for, i.e. 1-n.</param>
    /// <param name="pageSize">How many results to return per page.</param>
    /// <param name="statusFilters">Optional filter by one or more statuses.</param>
    /// <param name="searchQuery">Optional search query to filter by target object identifier, source MVO display name, or error message.</param>
    /// <param name="sortBy">Optional column to sort by (e.g., "changetype", "status", "created", "errors").</param>
    /// <param name="sortDescending">Whether to sort in descending order (default: true).</param>
    /// <param name="failingOnly">Whether to return only the Pending Exports whose last attempt failed.</param>
    /// <param name="changeTypeFilters">Optional filter by one or more change types.</param>
    public async Task<PagedResultSet<PendingExportHeader>> GetPendingExportHeadersAsync(
        int connectedSystemId,
        int page,
        int pageSize,
        IEnumerable<PendingExportStatus>? statusFilters = null,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        bool failingOnly = false,
        IEnumerable<PendingExportChangeType>? changeTypeFilters = null)
    {
        return await Application.Repository.ConnectedSystems.GetPendingExportHeadersAsync(
            connectedSystemId, page, pageSize, statusFilters, searchQuery, sortBy, sortDescending, failingOnly, changeTypeFilters);
    }

    /// <summary>
    /// Gets a window of Pending Export headers addressed by absolute offset and count, for virtualised
    /// (infinite-scroll) list views. Shares its query, filters and projection with
    /// <see cref="GetPendingExportHeadersAsync"/>. Pass <paramref name="includeTotalCount"/> as false to skip
    /// counting the whole match set when the caller already knows the total; the returned total is then null
    /// rather than zero.
    /// </summary>
    public async Task<RangeResultSet<PendingExportHeader>> GetPendingExportHeadersRangeAsync(
        int connectedSystemId,
        int offset,
        int count,
        IEnumerable<PendingExportStatus>? statusFilters = null,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        bool includeTotalCount = true,
        bool failingOnly = false,
        IEnumerable<PendingExportChangeType>? changeTypeFilters = null)
    {
        return await Application.Repository.ConnectedSystems.GetPendingExportHeadersRangeAsync(
            connectedSystemId, offset, count, statusFilters, searchQuery, sortBy, sortDescending, includeTotalCount, failingOnly, changeTypeFilters);
    }

    /// <summary>
    /// Retrieves a single Pending Export by ID with all related data.
    /// </summary>
    /// <param name="id">The unique identifier of the Pending Export.</param>
    public async Task<PendingExport?> GetPendingExportAsync(Guid id)
    {
        return await Application.Repository.ConnectedSystems.GetPendingExportAsync(id);
    }

    /// <summary>
    /// Retrieves the Pending Export queued for each of the supplied Connected System Objects that has one, without its
    /// related data: enough to tell its change type and status, which is what decides whether a queued Delete has
    /// already been sent.
    /// </summary>
    /// <param name="connectedSystemObjectIds">The Connected System Objects to look up.</param>
    public async Task<Dictionary<Guid, PendingExport>> GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(
        IEnumerable<Guid> connectedSystemObjectIds)
    {
        return await Application.Repository.ConnectedSystems.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(connectedSystemObjectIds);
    }

    /// <summary>
    /// Returns which of the supplied Pending Export ids still exist. A Pending Export is deleted once
    /// it has been exported, so anything holding historical ids (a causality record naming the Pending
    /// Export an event created) needs this to tell a live row from one that has since been run.
    /// </summary>
    /// <param name="pendingExportIds">The ids to test. An empty list returns an empty result without querying.</param>
    public async Task<List<Guid>> GetExistingPendingExportIdsAsync(IList<Guid> pendingExportIds)
    {
        return await Application.Repository.ConnectedSystems.GetExistingPendingExportIdsAsync(pendingExportIds);
    }

    /// <summary>
    /// Retrieves a single Pending Export with capped multi-valued attribute changes for the detail page.
    /// Multi-valued attribute changes are capped at 10 per attribute; total counts are returned separately.
    /// </summary>
    /// <param name="id">The unique identifier of the Pending Export.</param>
    /// <returns>A <see cref="PendingExportDetailResult"/> containing the Pending Export and per-attribute
    /// total change counts, or null if not found.</returns>
    public async Task<PendingExportDetailResult?> GetPendingExportDetailAsync(Guid id)
    {
        var result = await Application.Repository.ConnectedSystems.GetPendingExportDetailAsync(id);
        if (result == null)
            return null;

        result.UnresolvedReferences = await DescribeUnresolvedReferencesAsync(result.PendingExport);
        result.ValueSources = await GetPendingExportValueSourcesAsync(result.PendingExport);
        return result;
    }

    /// <summary>
    /// Explains each reference change on a Pending Export that has not been written yet (issue #1398), against
    /// the target's current state rather than anything recorded at export time, so the explanation is always
    /// current: the referenced Metaverse Object has a Connected System Object in the target with an anchor
    /// (resolvable on the next export run), one without an anchor (waiting on its own export), or none at all
    /// (cannot resolve as things stand). Costs nothing when the export has no unresolved references.
    /// </summary>
    private async Task<List<PendingExportUnresolvedReference>> DescribeUnresolvedReferencesAsync(PendingExport pendingExport)
    {
        var unresolved = pendingExport.AttributeValueChanges
            .Where(c => !string.IsNullOrEmpty(c.UnresolvedReferenceValue) && Guid.TryParse(c.UnresolvedReferenceValue, out _))
            .Select(c => (Change: c, MvoId: Guid.Parse(c.UnresolvedReferenceValue!)))
            .ToList();

        if (unresolved.Count == 0)
            return [];

        var mvoIds = unresolved.Select(u => u.MvoId).Distinct().ToList();
        // Anchors only (#2574): the classification needs whether an object exists and whether it holds an anchor,
        // not the object's every attribute value.
        var anchorsByMvo = await Application.Repository.ConnectedSystems.GetReferenceAnchorsByMetaverseObjectIdsAsync(mvoIds, pendingExport.ConnectedSystemId);
        var names = await Application.Repository.Metaverse.GetMetaverseObjectDisplayNamesAsync(mvoIds);

        return unresolved.Select(u => new PendingExportUnresolvedReference
        {
            AttributeChangeId = u.Change.Id,
            AttributeName = u.Change.Attribute?.Name ?? $"attribute {u.Change.AttributeId}",
            ReferencedMetaverseObjectId = u.MvoId,
            ReferencedMetaverseObjectDisplayName = names.TryGetValue(u.MvoId, out var name) ? name : null,
            Reason = ClassifyUnresolvedReference(anchorsByMvo.GetValueOrDefault(u.MvoId))
        }).ToList();
    }

    /// <summary>
    /// The one classification the export's deferred pass and this detail share (issue #1398): no object in the
    /// target means the reference cannot resolve as things stand; an object without an anchor is waiting; an
    /// object with an anchor resolves on the next run. The anchor is the one export resolution writes, preferring
    /// the secondary external id (a DN) over the primary.
    /// </summary>
    internal static UnresolvedReferenceReason ClassifyUnresolvedReference(ReferenceAnchorSummary? referencedObject)
    {
        if (referencedObject == null)
            return UnresolvedReferenceReason.NotInTargetSystem;

        return referencedObject.AnchorValue != null
            ? UnresolvedReferenceReason.Resolvable
            : UnresolvedReferenceReason.AwaitingAnchor;
    }

    /// <summary>
    /// Retrieves a paged list of attribute value changes for a specific attribute on a Pending Export.
    /// Used by the MVA dialog for server-side pagination.
    /// </summary>
    /// <param name="pendingExportId">The unique identifier of the Pending Export.</param>
    /// <param name="attributeName">The name of the attribute to retrieve changes for.</param>
    /// <param name="page">The 1-based page number.</param>
    /// <param name="pageSize">The number of results per page (max 100).</param>
    /// <param name="searchText">Optional search text to filter changes by string value.</param>
    /// <returns>A paged result set of attribute value changes.</returns>
    public async Task<PagedResultSet<PendingExportAttributeValueChange>> GetPendingExportAttributeChangesPagedAsync(
        Guid pendingExportId,
        string attributeName,
        int page,
        int pageSize,
        string? searchText = null)
    {
        return await Application.Repository.ConnectedSystems.GetPendingExportAttributeChangesPagedAsync(
            pendingExportId, attributeName, page, pageSize, searchText);
    }

    /// <summary>
    /// Gets a window of one attribute's changes on a Pending Export addressed by absolute offset and count, for
    /// a virtualised (infinite-scroll) multi-valued attribute. Ordered by change id, and shares its query core
    /// with <see cref="GetPendingExportAttributeChangesPagedAsync"/>. Pass
    /// <paramref name="includeTotalCount"/> as false to skip counting the whole match set when the caller
    /// already knows the total; the returned total is then null rather than zero.
    /// </summary>
    /// <param name="pendingExportId">The unique identifier of the Pending Export.</param>
    /// <param name="attributeName">The name of the attribute to retrieve changes for.</param>
    /// <param name="offset">The zero-based index of the first change wanted; negative values read as zero.</param>
    /// <param name="count">How many changes are wanted; clamped to the repository's window-size cap.</param>
    /// <param name="searchText">Optional case-insensitive search over the stored value and the unresolved
    /// reference.</param>
    /// <param name="includeTotalCount">Whether to count the whole match set alongside the window; counting is the
    /// expensive half of a window read, so callers that already hold the total pass false and receive a null total.</param>
    public async Task<RangeResultSet<PendingExportAttributeValueChange>> GetPendingExportAttributeChangesRangeAsync(
        Guid pendingExportId,
        string attributeName,
        int offset,
        int count,
        string? searchText = null,
        bool includeTotalCount = true)
    {
        return await Application.Repository.ConnectedSystems.GetPendingExportAttributeChangesRangeAsync(
            pendingExportId, attributeName, offset, count, searchText, includeTotalCount);
    }

    /// <summary>
    /// Retrieves a paged list of all attribute value changes across all attributes for a Pending Export.
    /// Used by the CSO detail page for server-side pagination of the Pending Exports table.
    /// </summary>
    /// <param name="pendingExportId">The unique identifier of the Pending Export.</param>
    /// <param name="page">The 1-based page number.</param>
    /// <param name="pageSize">The number of results per page (max 100).</param>
    /// <param name="searchText">Optional search text to filter changes by value or attribute name.</param>
    /// <returns>A paged result set of attribute value changes.</returns>
    public async Task<PagedResultSet<PendingExportAttributeValueChange>> GetAllPendingExportChangesPagedAsync(
        Guid pendingExportId,
        int page,
        int pageSize,
        string? searchText = null)
    {
        return await Application.Repository.ConnectedSystems.GetAllPendingExportChangesPagedAsync(
            pendingExportId, page, pageSize, searchText);
    }

    /// <summary>
    /// Gets a window of a Pending Export's attribute value changes addressed by absolute offset and count, for
    /// the virtualised (infinite-scroll) Pending Export grid on the Connected System Object detail page. Ordered
    /// by attribute name, and shares its query core with
    /// <see cref="GetAllPendingExportChangesPagedAsync"/>. Pass <paramref name="includeTotalCount"/> as false to
    /// skip counting the whole match set when the caller already knows the total; the returned total is then
    /// null rather than zero.
    /// </summary>
    /// <param name="pendingExportId">The unique identifier of the Pending Export.</param>
    /// <param name="offset">The zero-based index of the first change wanted; negative values read as zero.</param>
    /// <param name="count">How many changes are wanted; clamped to the repository's window-size cap.</param>
    /// <param name="searchText">Optional search text to filter changes by value or attribute name.</param>
    /// <param name="includeTotalCount">Whether to count the whole match set alongside the window; counting is the
    /// expensive half of a window read, so callers that already hold the total pass false and receive a null total.</param>
    public async Task<RangeResultSet<PendingExportAttributeValueChange>> GetAllPendingExportChangesRangeAsync(
        Guid pendingExportId,
        int offset,
        int count,
        string? searchText = null,
        bool includeTotalCount = true)
    {
        return await Application.Repository.ConnectedSystems.GetAllPendingExportChangesRangeAsync(
            pendingExportId, offset, count, searchText, includeTotalCount);
    }

    /// <summary>
    /// Retrieves the Pending Export header (without attribute value changes) for a specific Connected System Object,
    /// along with the total count of attribute value changes.
    /// </summary>
    /// <param name="connectedSystemObjectId">The unique identifier of the Connected System Object.</param>
    /// <returns>A tuple of the PendingExport and total change count, or null if none exists.</returns>
    public async Task<(PendingExport PendingExport, int ChangeCount)?> GetPendingExportHeaderForObjectAsync(
        Guid connectedSystemObjectId)
    {
        using var span = Diagnostics.Diagnostics.Database.StartSpan("Cso.GetPendingExportHeaderForObject")
            .SetTag("csoId", connectedSystemObjectId);
        return await Application.Repository.ConnectedSystems.GetPendingExportHeaderByConnectedSystemObjectIdAsync(
            connectedSystemObjectId);
    }

    /// <summary>
    /// Retrieves the Pending Export for a specific Connected System Object.
    /// </summary>
    /// <param name="connectedSystemObjectId">The unique identifier of the Connected System Object.</param>
    /// <returns>The PendingExport for the CSO, or null if none exists.</returns>
    public async Task<PendingExport?> GetPendingExportForObjectAsync(Guid connectedSystemObjectId)
    {
        return await Application.Repository.ConnectedSystems.GetPendingExportByConnectedSystemObjectIdAsync(connectedSystemObjectId);
    }

    /// <summary>
    /// How each export Synchronisation Rule that targets a Connected System Object's system and types relates to it: which
    /// rule manages it, which cover it, and which have never covered it, with the deprovisioning each would do and any
    /// deprovisioning already queued. Empty when the object is not joined to a Metaverse Object, or does not exist.
    /// </summary>
    /// <param name="connectedSystemObjectId">The unique identifier of the Connected System Object.</param>
    public async Task<List<ConnectedSystemObjectExportRuleRelationship>> GetConnectedSystemObjectExportRuleRelationshipsAsync(
        Guid connectedSystemObjectId)
    {
        var source = await Application.Repository.ConnectedSystems.GetConnectedSystemObjectExportRuleSourceAsync(connectedSystemObjectId);
        if (source?.MetaverseObjectTypeId == null)
            return [];

        var exportRules = await Application.Repository.ConnectedSystems.GetSyncRuleHeadersAsync(
            source.MetaverseObjectTypeId, SyncRuleDirection.Export);

        var managingRuleId = SyncEngine.ManagingExportRuleId(new ConnectedSystemObject
        {
            JoinType = source.JoinType,
            JoinMethod = source.JoinMethod,
            JoinSyncRuleId = source.JoinSyncRuleId
        });

        return ConnectedSystemObjectExportRuleRelationshipClassifier.Classify(source, managingRuleId, exportRules);
    }

    /// <summary>
    /// Returns a page of change-history rows for a Connected System Object, projected into a flat DTO.
    /// Ordered by change time descending. <paramref name="pageSize"/> is clamped to [1, 100].
    /// </summary>
    public async Task<(List<CsoChangeHistoryDto> Items, int TotalCount)> GetCsoChangeHistoryAsync(Guid connectedSystemObjectId, int page, int pageSize)
    {
        if (page < 1)
            page = 1;
        if (pageSize < 1)
            pageSize = 1;
        if (pageSize > 100)
            pageSize = 100;

        using var span = Diagnostics.Diagnostics.Database.StartSpan("Cso.GetChangeHistory")
            .SetTag("csoId", connectedSystemObjectId)
            .SetTag("page", page)
            .SetTag("pageSize", pageSize);
        return await Application.Repository.ConnectedSystems.GetCsoChangeHistoryAsync(connectedSystemObjectId, page, pageSize);
    }

    /// <summary>
    /// The change a Run Profile Execution Item recorded on its Connected System Object (#2033), in the change-history
    /// shape; null when it recorded none. Found even when the object has since been deleted.
    /// </summary>
    public async Task<CsoChangeHistoryDto?> GetCsoChangeForExecutionItemAsync(Guid runProfileExecutionItemId)
    {
        return await Application.Repository.ConnectedSystems.GetCsoChangeForExecutionItemAsync(runProfileExecutionItemId);
    }

    /// <summary>
    /// The Connected System Object changes with the given ids, in the change-history shape (#2033).
    /// </summary>
    public async Task<List<CsoChangeHistoryDto>> GetCsoChangesAsync(IReadOnlyCollection<Guid> changeIds)
    {
        return await Application.Repository.ConnectedSystems.GetCsoChangesAsync(changeIds);
    }

    /// <summary>
    /// One window of the values recorded by the given Connected System Object changes (#2498). A change to a large
    /// group carries one value change per member, so the change-history shape caps each attribute's values and this
    /// reads the rest.
    /// </summary>
    public async Task<RangeResultSet<CsoChangeValueRow>> GetCsoChangeValueRowsAsync(ChangeValueRowQuery query)
    {
        return await Application.Repository.ConnectedSystems.GetCsoChangeValueRowsAsync(query);
    }

    /// <summary>
    /// A summary of each given Connected System Object change's value rows (#2498), as <see cref="GetCsoChangeValueRowsAsync"/>
    /// reads them: how many are Sets, Adds and Removes, and the one Synchronisation Rule they agree on.
    /// </summary>
    public async Task<List<ChangeValueSummary>> GetCsoChangeValueSummariesAsync(IReadOnlyCollection<Guid> changeIds)
    {
        return await Application.Repository.ConnectedSystems.GetCsoChangeValueSummariesAsync(changeIds);
    }

    /// <summary>
    /// How many of each attribute's value rows on one Connected System Object change are Sets, Adds and Removes (#2498), as
    /// <see cref="GetCsoChangeValueRowsAsync"/> reads them.
    /// </summary>
    public async Task<List<ChangeValueAttributeSummary>> GetCsoChangeAttributeValueSummariesAsync(Guid changeId)
    {
        return await Application.Repository.ConnectedSystems.GetCsoChangeAttributeValueSummariesAsync(changeId);
    }

    /// <summary>
    /// Each given Connected System Object's name, by the naming policy, without reading its values; an object that no
    /// longer exists, or has no name, has no entry.
    /// </summary>
    public async Task<Dictionary<Guid, string>> GetConnectedSystemObjectNamesAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectNamesAsync(connectedSystemObjectIds);
    }

    /// <summary>
    /// Resolves Connected System Objects that history records name by id (#2669): each live object, else its latest
    /// deletion record, else nothing but the id. Every id given has an entry.
    /// </summary>
    public async Task<Dictionary<Guid, ResolvedObjectReference>> GetConnectedSystemObjectReferenceSummariesAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        ArgumentNullException.ThrowIfNull(connectedSystemObjectIds);
        return await Application.Repository.ConnectedSystems.GetConnectedSystemObjectReferenceSummariesAsync(connectedSystemObjectIds);
    }

    /// <summary>
    /// Gets CSO changes where the CSO has been deleted (ChangeType = Deleted and ConnectedSystemObject is null).
    /// Used for the deleted objects browser.
    /// </summary>
    /// <param name="connectedSystemId">Optional filter by Connected System ID.</param>
    /// <param name="fromDate">Optional filter for changes on or after this date.</param>
    /// <param name="toDate">Optional filter for changes on or before this date.</param>
    /// <param name="externalIdSearch">Optional search term for external ID.</param>
    /// <param name="page">Page number (1-based).</param>
    /// <param name="pageSize">Number of items per page.</param>
    /// <returns>Paginated list of deleted CSO changes ordered by ChangeTime descending.</returns>
    public async Task<(List<ConnectedSystemObjectChange> Items, int TotalCount)> GetDeletedCsoChangesAsync(
        int? connectedSystemId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? externalIdSearch = null,
        int page = 1,
        int pageSize = 50)
    {
        return await Application.Repository.ConnectedSystems.GetDeletedCsoChangesAsync(
            connectedSystemId, fromDate, toDate, externalIdSearch, page, pageSize);
    }

    /// <summary>
    /// Gets a window of deleted Connected System Object changes addressed by absolute offset and count, for the
    /// virtualised (infinite-scroll) Deleted Objects list. Shares its filters with
    /// <see cref="GetDeletedCsoChangesAsync"/>, ordered by deletion time newest first. Pass
    /// <paramref name="includeTotalCount"/> as false to skip counting the whole match set when the caller already
    /// knows the total; the returned total is then null rather than zero.
    /// </summary>
    public async Task<RangeResultSet<ConnectedSystemObjectChange>> GetDeletedCsoChangesRangeAsync(
        int offset,
        int count,
        int? connectedSystemId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? externalIdSearch = null,
        bool includeTotalCount = true)
    {
        return await Application.Repository.ConnectedSystems.GetDeletedCsoChangesRangeAsync(
            offset, count, connectedSystemId, fromDate, toDate, externalIdSearch, includeTotalCount);
    }

    /// <summary>
    /// Gets the full change history for a deleted CSO by its change ID.
    /// </summary>
    /// <param name="changeId">The ID of the CSO change record.</param>
    /// <returns>List of all changes for that CSO ordered by ChangeTime descending.</returns>
    public async Task<List<CsoChangeHistoryDto>> GetDeletedCsoChangeHistoryAsync(Guid changeId)
    {
        return await Application.Repository.ConnectedSystems.GetDeletedCsoChangeHistoryAsync(changeId);
    }

    /// <summary>
    /// Gets the deletion record for a Connected System Object that no longer exists, keyed on the object's
    /// own id. Backs the Deleted Objects page's deep link, reached from a causality view that holds the
    /// deleted record's id rather than its change record's.
    /// </summary>
    /// <param name="deletedConnectedSystemObjectId">The id the Connected System Object had before deletion.</param>
    /// <returns>The Deleted change record, or null when there is none for that id.</returns>
    public async Task<ConnectedSystemObjectChange?> GetDeletedCsoChangeAsync(Guid deletedConnectedSystemObjectId)
    {
        return await Application.Repository.ConnectedSystems.GetDeletedCsoChangeAsync(deletedConnectedSystemObjectId);
    }
    #endregion

    #region Synchronisation Rules
    /// <summary>
    /// Builds the index of what reads each attribute (#2265): Scoping Criteria, and the Expressions of Attribute
    /// Flows, Object Matching Rules and Example Data Templates. Read fresh per call, so a refusal decides on the
    /// configuration as it stands now.
    /// </summary>
    public async Task<AttributeReaderIndex> GetAttributeReaderIndexAsync()
    {
        var candidates = await Application.Repository.ConnectedSystems.GetAttributeReaderCandidatesAsync();
        candidates.AddRange(await Application.Repository.ExampleData.GetAttributeReaderCandidatesAsync());
        return new AttributeReaderIndex(candidates);
    }

    public async Task<List<SyncRule>> GetSyncRulesAsync()
    {
        return await Application.Repository.ConnectedSystems.GetSyncRulesAsync();
    }

    /// <summary>
    /// Retrieves all the Synchronisation Rules for a given Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    /// <param name="includeDisabledSyncRules">Controls whether to return Synchronisation Rules that are disabled</param>
    /// <param name="withChangeTracking">Track the returned rules for mutation on this JimApplication instance;
    /// required by callers that go on to save them, since <c>UpdateSyncRuleAsync</c> refuses a detached rule.</param>
    public async Task<List<SyncRule>> GetSyncRulesAsync(int connectedSystemId, bool includeDisabledSyncRules, bool withChangeTracking = false)
    {
        return await Application.Repository.ConnectedSystems.GetSyncRulesAsync(connectedSystemId, includeDisabledSyncRules, withChangeTracking);
    }

    /// <summary>
    /// Retrieves lightweight Synchronisation Rule headers for list views, optionally filtered
    /// by Metaverse Object Type and/or direction.
    /// </summary>
    /// <param name="metaverseObjectTypeId">When supplied, only rules targeting this Metaverse Object Type are returned.</param>
    /// <param name="direction">When supplied, only rules with this direction are returned.</param>
    public async Task<IList<SyncRuleHeader>> GetSyncRuleHeadersAsync(int? metaverseObjectTypeId = null, SyncRuleDirection? direction = null)
    {
        return await Application.Repository.ConnectedSystems.GetSyncRuleHeadersAsync(metaverseObjectTypeId, direction);
    }

    public async Task<SyncRule?> GetSyncRuleAsync(int id)
    {
        return await Application.Repository.ConnectedSystems.GetSyncRuleAsync(id);
    }

    /// <summary>
    /// Stamps <see cref="SyncRule.RuleSaveWarnings"/> for the rule being saved, which other enabled rules it would
    /// conflict with. An import rule: see <see cref="StampConflictingProjectionWarningsAsync"/> (#2823). An export rule
    /// sharing its Metaverse Object Type and Connected System with another enabled export rule is warned about either way:
    /// <list type="bullet">
    /// <item>The same Connected System Object Type (#2820): only one export rule may manage an object, so a
    /// synchronisation exports nothing for an object both rules have in scope, and records an ExportRuleOverlap item.</item>
    /// <item>A different Connected System Object Type (#2824): a Metaverse Object holds one Connected System Object per
    /// Connected System, so for an object both rules have in scope, whichever rule provisions it first keeps it and the
    /// other records a CouldNotExportDueToExistingConnectedSystemObject item on every synchronisation.</item>
    /// </list>
    /// Both are warnings, never refusals: rules whose scopes never overlap are a valid configuration, and whether two
    /// scopes overlap depends on the data. Rules for different Metaverse Object Types never cover one object, so they
    /// raise nothing.
    /// </summary>
    private async Task StampRuleSaveWarningsAsync(SyncRule syncRule)
    {
        syncRule.RuleSaveWarnings.Clear();
        syncRule.RuleSaveWarningDetails.Clear();
        if (syncRule.Direction == SyncRuleDirection.Import)
        {
            await StampConflictingProjectionWarningsAsync(syncRule);
            return;
        }

        // A Connector-defined Attribute flowed alongside the attribute it is realised through (#2756); disabled rules too.
        await StampConnectorDefinedAttributeOverlapWarningsAsync(syncRule);

        if (syncRule.Direction != SyncRuleDirection.Export || !syncRule.Enabled)
            return;

        StampRecallNeverClearsWarning(syncRule);

        var exportRules = await Application.Repository.ConnectedSystems.GetSyncRuleHeadersAsync(
            syncRule.ResolveMetaverseObjectTypeId(), SyncRuleDirection.Export);
        var objectTypeId = syncRule.ConnectedSystemObjectType?.Id ?? syncRule.ConnectedSystemObjectTypeId;
        var otherRulesInThisSystem = exportRules
            .Where(other => other.Enabled && other.Id != syncRule.Id && other.ConnectedSystemId == syncRule.ConnectedSystemId)
            .OrderBy(other => other.Name, StringComparer.Ordinal)
            .ToList();

        // Rules into the same Object Type stage into one account together (#2826); only an attribute both write is a problem,
        // since neither exports it for an object both have in scope.
        var writtenHere = syncRule.AttributeFlowRules
            .Where(mapping => mapping.Enabled)
            .Select(mapping => mapping.ResolveTargetConnectedSystemAttributeId())
            .OfType<int>()
            .ToHashSet();
        foreach (var warning in await FindExportAttributesSharedWithOtherRulesAsync(
                     otherRulesInThisSystem.Where(other => other.ConnectedSystemObjectTypeId == objectTypeId).ToList(), writtenHere))
            syncRule.AddRuleSaveWarning(warning);

        var thisObjectTypeName = syncRule.ConnectedSystemObjectType?.Name;
        var thisRuleProvisionsThemAs = thisObjectTypeName != null
            ? Msg.Create(nameof(CsText.SaveWarningThisObjectType), thisObjectTypeName)
            : Msg.Create(nameof(CsText.SaveWarningADifferentObjectType));
        foreach (var other in otherRulesInThisSystem.Where(other => other.ConnectedSystemObjectTypeId != objectTypeId))
        {
            syncRule.AddRuleSaveWarning(Msg.Create(nameof(CsText.SaveWarningExportObjectTypesDiffer),
                other.Name, other.MetaverseObjectTypeName, other.ConnectedSystemName, other.ConnectedSystemObjectTypeName, thisRuleProvisionsThemAs));
        }
    }

    /// <summary>
    /// Warns, for an export rule that does not provision and is set to Recall its values (#2826), which of the attributes it
    /// writes Recall leaves behind when it stops covering an account (<see cref="AttributesRecallLeavesBehind"/>).
    /// </summary>
    private static void StampRecallNeverClearsWarning(SyncRule syncRule)
    {
        var leftBehind = AttributesRecallLeavesBehind(syncRule, syncRule.AttributeFlowRules);
        if (leftBehind.Count > 0)
            syncRule.AddRuleSaveWarning(Msg.Create(nameof(CsText.SaveWarningRecallNeverClears), string.Join(", ", leftBehind)));
    }

    /// <summary>
    /// The quoted names of the attributes, among those <paramref name="mappings"/> write, that Recall leaves behind when
    /// <paramref name="syncRule"/> stops covering an account (#2826): those written only when an account is created (Initial
    /// Export Only, or accepted by the target only on create). Empty unless the rule is set to Recall its values and does not
    /// provision. An anchor or naming attribute identifies the account, so nobody expects it cleared and it is not named. A
    /// provisioning rule writes create-only values to the accounts it creates by design, and recalls only on a hand-over.
    /// </summary>
    private static List<string> AttributesRecallLeavesBehind(SyncRule syncRule, IEnumerable<SyncRuleMapping> mappings)
    {
        if (syncRule.OutboundOutOfScopeAction != OutboundOutOfScopeAction.RecallValues || syncRule.ProvisionToConnectedSystem == true)
            return [];

        var attributesById = syncRule.ConnectedSystemObjectType?.Attributes.ToDictionary(attribute => attribute.Id) ?? [];
        return mappings
            .Where(mapping => mapping.Enabled)
            .Select(mapping => (Mapping: mapping, Attribute: mapping.TargetConnectedSystemAttribute ??
                (mapping.TargetConnectedSystemAttributeId is { } id ? attributesById.GetValueOrDefault(id) : null)))
            .Where(target => target.Attribute is { IsExternalId: false, IsSecondaryExternalId: false, IsConnectorDefined: false } &&
                             (target.Mapping.InitialExportOnly || target.Attribute.Writability == AttributeWritability.WritableOnCreate))
            .Select(target => $"'{target.Attribute!.Name}'")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// One warning per rule in <paramref name="sameObjectTypeRules"/> (other enabled export rules into the same Object Type)
    /// that writes any of <paramref name="attributeIds"/> (#2826), naming the attributes: neither rule exports such an
    /// attribute for an object both have in scope. A configuration-sized read, a rule at a time.
    /// </summary>
    private async Task<List<JimMessage>> FindExportAttributesSharedWithOtherRulesAsync(
        IReadOnlyCollection<SyncRuleHeader> sameObjectTypeRules, IReadOnlySet<int> attributeIds)
    {
        var warnings = new List<JimMessage>();
        if (attributeIds.Count == 0)
            return warnings;

        foreach (var other in sameObjectTypeRules)
        {
            var otherRule = await Application.Repository.ConnectedSystems.GetSyncRuleAsync(other.Id);
            var shared = (otherRule?.AttributeFlowRules ?? [])
                .Where(mapping => mapping.Enabled && mapping.ResolveTargetConnectedSystemAttributeId() is { } id && attributeIds.Contains(id))
                .Select(mapping => mapping.TargetConnectedSystemAttribute?.Name)
                .OfType<string>()
                .Distinct()
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToList();
            if (shared.Count > 0)
            {
                warnings.Add(Msg.Create(nameof(CsText.SaveWarningExportRulesShareAttributes),
                    other.Name, string.Join(", ", shared.Select(name => $"'{name}'")), other.ConnectedSystemObjectTypeName,
                    other.ConnectedSystemName, other.MetaverseObjectTypeName));
            }
        }

        return warnings;
    }

    /// <summary>
    /// Adds a save warning to a single export mapping (#2826) for each other enabled export rule into the same Object Type that
    /// writes its target attribute. The single-flow create, update and settings paths; the whole-rule save checks every
    /// mapping itself.
    /// </summary>
    private async Task StampSharedExportAttributeWarningsAsync(SyncRuleMapping mapping)
    {
        var syncRuleId = mapping.SyncRule?.Id ?? mapping.SyncRuleId;
        if (!mapping.Enabled || syncRuleId == 0 || mapping.ResolveTargetConnectedSystemAttributeId() is not { } targetId)
            return;

        var syncRule = mapping.SyncRule ?? await Application.Repository.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (syncRule == null || syncRule.Direction != SyncRuleDirection.Export || !syncRule.Enabled)
            return;

        var objectTypeId = syncRule.ConnectedSystemObjectType?.Id ?? syncRule.ConnectedSystemObjectTypeId;
        var sameObjectTypeRules = (await Application.Repository.ConnectedSystems.GetSyncRuleHeadersAsync(
                syncRule.ResolveMetaverseObjectTypeId(), SyncRuleDirection.Export))
            .Where(other => other.Enabled && other.Id != syncRule.Id && other.ConnectedSystemId == syncRule.ConnectedSystemId &&
                            other.ConnectedSystemObjectTypeId == objectTypeId)
            .OrderBy(other => other.Name, StringComparer.Ordinal)
            .ToList();
        foreach (var warning in await FindExportAttributesSharedWithOtherRulesAsync(sameObjectTypeRules, new HashSet<int> { targetId }))
            mapping.AddSaveWarning(warning);

        var leftBehind = AttributesRecallLeavesBehind(syncRule, [mapping]);
        if (leftBehind.Count > 0)
            mapping.AddSaveWarning(Msg.Create(nameof(CsText.SaveWarningRecallNeverClears), string.Join(", ", leftBehind)));
    }

    /// <param name="previewActivityId">
    /// The Configuration Change Preview this change was made after reading, where one was run. Recorded on the
    /// Activity so "previewed, then applied" is auditable rather than a claim (#827).
    /// </param>
    /// <param name="mappingRemovalChoices">
    /// The staged Attribute Flow mapping removals this save performs, each with its recall-or-keep choice
    /// (#1537): the named mappings are deleted properly (rows and sources removed), and kept ones have their
    /// contributed values' provenance severed before the row deletion. Only valid when updating an existing rule.
    /// </param>
    public async Task<bool> CreateOrUpdateSyncRuleAsync(SyncRule syncRule, MetaverseObject? initiatedBy, Activity? parentActivity = null, string? changeReason = null, Guid? previewActivityId = null, IReadOnlyCollection<SyncRuleMappingRemovalChoice>? mappingRemovalChoices = null, ConfigurationTestGateOptions? configurationTestGate = null)
    {
        // validate the Synchronisation Rule
        if (syncRule == null)
            throw new NullReferenceException(nameof(syncRule));

        Log.Verbose($"CreateOrUpdateSyncRuleAsync() called for: {syncRule}");

        if (!syncRule.IsValid())
            return false;

        // #3271: refused before anything below can flush or record; a rule never clashes with itself.
        await EnsureSyncRuleNameIsUniqueAsync(syncRule);

        // Read before anything below flushes; see ReadExportScopeStateBeforeSaveAsync.
        var (isNewRule, storedScopeState) = await ReadExportScopeStateBeforeSaveAsync(syncRule);

        // reject removal choices that cannot describe a real staged removal (#1537); see the validator for why
        // each is refused rather than ignored.
        ValidateMappingRemovalChoices(syncRule, mappingRemovalChoices);

        // reject any new or changed scoping criterion the evaluator could never satisfy (an operator invalid for its
        // type, such as "Starts With" on a DateTime, or an expression that could never be evaluated, #2054), which would
        // silently drop objects out of scope; one the save leaves as it was is only warned about, so the rule can always
        // be saved, disabled or tidied.
        await ValidateScopingCriteriaAsync(syncRule);

        // reject two Attribute Flows targeting the same attribute (#1532): the engine evaluates one mapping per
        // target attribute, so the second would be representable but silently never honoured.
        ValidateNoDuplicateMappingTargets(syncRule);

        // reject an invalid generated mapping (#242, Phase 3): direction gating allows generated mappings on
        // both import and export rules, so this runs for every rule rather than only one direction.
        ValidateGeneratedMappings(syncRule);
        ValidateKeepUnique(syncRule);
        // ...and their exclusions (release 3): each must name a Connected System the value is exported to unchanged.
        await ValidateGeneratedValueExclusionsAsync(syncRule);
        // Metaverse-Derived Attribute Flows (#1750): the whole-rule sibling of the single-mapping
        // validation; the proposal replaces the persisted rule wholesale. A no-op unless a mapping reads mv.
        await EnsureDerivedFlowsAllowedAsync(syncRule);
        // Every mapping's expressions (#2055 Phase 3): refused if new or changed, otherwise only warned about, so the
        // rule can always be disabled or a mapping removed. After the derived flow check, which clears save warnings.
        await EnsureAttributeFlowExpressionsAreValidAsync(syncRule);
        // FR 3 (#1750): disabling the rule, or removing, disabling or retargeting its mappings, can take away the last
        // contributor of an attribute a derived flow reads. Reported on the rule, never blocking; read before anything
        // below writes.
        await StampDependentDerivedFlowsOfRuleSaveAsync(syncRule);
        // Another enabled export rule targeting the same objects (#2820): reported, never blocking, since rules whose
        // scopes never overlap are a configuration the run handles object by object.
        await StampRuleSaveWarningsAsync(syncRule);

        // reject an enabled rule against an Object Type that is not selected (#1474): deselecting a type takes it out
        // of management, and an enabled rule bound to it is the one state in which that would do harm.
        await ThrowIfEnabledOnDeselectedObjectTypeAsync(syncRule);
        // reject an Object Type change on a saved rule (#2265): everything it holds names attributes of its types.
        await ThrowIfSyncRuleObjectTypesChangedAsync(syncRule);
        // reject Disable where the Connector cannot disable an account (#2085).
        await ThrowIfDeprovisionActionUnsupportedAsync(syncRule);

        // The disabled reason describes why the rule is off (#1485); saving an enabled rule clears it, or a
        // re-enabled rule would carry a stale claim about a state that no longer holds.
        if (syncRule.Enabled)
            syncRule.DisabledReason = null;

        // remove any mutually-exclusive property combinations
        if (syncRule.Direction == SyncRuleDirection.Import)
        {
            // import rule cannot have these properties:
            syncRule.ProvisionToConnectedSystem = null;
            // Note: ObjectScopingCriteriaGroups IS valid for import rules - evaluates CSO attributes

            // In Simple Mode, matching rules are defined on the Connected System, not Synchronisation Rules
            // Clear any matching rules that may have been provided
            if (syncRule.ConnectedSystemId > 0)
            {
                // Core: only ObjectMatchingRuleMode (a scalar on the entity) is read below.
                var connectedSystem = syncRule.ConnectedSystem ??
                    await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(syncRule.ConnectedSystemId);

                if (connectedSystem?.ObjectMatchingRuleMode == ObjectMatchingRuleMode.ConnectedSystem)
                {
                    if (syncRule.ObjectMatchingRules.Count > 0)
                    {
                        Log.Warning("CreateOrUpdateSyncRuleAsync: Clearing {Count} matching rules from Synchronisation Rule {Id} " +
                            "because Connected System {CsId} is in Simple Mode",
                            syncRule.ObjectMatchingRules.Count, syncRule.Id, syncRule.ConnectedSystemId);
                        await RemoveSyncRuleObjectMatchingRulesAsync(syncRule);
                    }
                }
            }
        }
        else
        {
            // export rule cannot have these properties:
            syncRule.ProjectToMetaverse = null;

            // Matching rules on an export Synchronisation Rule follow the system's matching mode, exactly like
            // the import branch above: in Simple Mode the engine consults the Connected System Object Type's
            // rules, so rules held here are inert and are cleared; in Advanced Mode export matching reads the
            // export rule's own rules (SelectExportMatchingRules), so they must survive the save (#1589).
            await ClearInertExportMatchingRulesAsync(syncRule);
        }

        // Advanced mode keeps the rule's own Object Matching Rules, and the portal stores them only through this save,
        // so they are refused here exactly as the Object Matching Rule endpoints refuse them (#2052). After the
        // branches above, which clear the rules a simple mode system would never consult.
        await EnsureSyncRuleObjectMatchingRulesAreWorkableAsync(syncRule);

        // The save gate (#2055 Phase 4b): refuse a save that stops a configuration test case passing, unless its new
        // result is accepted or the save is made anyway. Last of the checks and before anything below flushes, so the
        // rule as stored is still the "before"; a case that was already failing never stops it.
        var configurationTestGateOutcome = await Application.ConfigurationTests.GateSyncRuleSaveAsync(syncRule, configurationTestGate);

        // Only a newly created account has never had a password, so a rule that creates none cannot deliver an
        // initial password. Switching the setting off with the provisioning it depended on keeps the stored
        // configuration honest, rather than leaving one that reads as on and can never run.
        //
        // The REST API states the same rule by refusing an enabled initial-password configuration on such a
        // Synchronisation Rule outright. That is right for a request whose whole subject is the initial
        // password, and wrong here: this path saves a whole rule, and an administrator turning provisioning off
        // has not asked about passwords at all. The portal removes the Initial Password tab the moment
        // provisioning goes off, so refusing would also leave nothing on screen to correct.
        //
        // Left above the parked-account comparison below on purpose: the comparison must see the settings as
        // they will be stored, so that switching the feature off releases the accounts parked against it.
        if (syncRule.InitialPassword is { Enabled: true } &&
            !(syncRule.Direction == SyncRuleDirection.Export && syncRule.ProvisionToConnectedSystem == true))
        {
            Log.Information("CreateOrUpdateSyncRuleAsync: Switching the initial password off for Synchronisation Rule {Id}, " +
                "which no longer provisions to its Connected System and so creates no account to give one to", syncRule.Id);
            syncRule.InitialPassword.Enabled = false;
        }


        // Capture the attribute priority state the database holds before the save, and reset any retargeted mapping
        // to the safe-addition sentinel, so the reconcile below can tell what this save actually changed (#1199).
        var previousImportTargets = await CaptureImportPriorityStateBeforeSaveAsync(syncRule);
        var previousGenerations = new Dictionary<int, SyncRuleMappingGeneration>();
        IReadOnlyDictionary<int, bool> previousKeepUnique = new Dictionary<int, bool>();

        // Get Connected System name for activity context (Core: only .Name is read).
        var connectedSystemForContext = syncRule.ConnectedSystem ??
            (syncRule.ConnectedSystemId > 0 ? await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(syncRule.ConnectedSystemId) : null);

        // every crud operation must be tracked via an Activity
        var activity = new Activity
        {
            TargetName = syncRule.Name,
            TargetContext = connectedSystemForContext?.Name,
            TargetType = ActivityTargetType.SynchronisationRule,
            ParentActivityId = parentActivity?.Id,
            PreviewActivityId = previewActivityId,
            ConfigurationTestGateNote = configurationTestGateOutcome.Note
        };

        if (syncRule.Id == 0)
        {
            // new Synchronisation Rule - create
            activity.TargetOperationType = ActivityTargetOperationType.Create;
            AuditHelper.SetCreated(syncRule, initiatedBy);
            // A rule created now has no accounts it covered before the coverage record began (#2826), so it sends every
            // attribute it writes to each account it starts covering.
            syncRule.CoverageRecordedAt = syncRule.Direction == SyncRuleDirection.Export ? DateTime.UtcNow : null;
            await Application.Activities.CreateActivityAsync(activity, initiatedBy);
            // Detach references to existing entities (capture FK ids, null navs) so the insert adds only the new rows.
            DetachExistingEntityReferences(syncRule);
            try
            {
                await Application.Repository.ConnectedSystems.CreateSyncRuleAsync(syncRule);
            }
            catch (NameNotUniqueException ex)
            {
                throw await RefuseRacedSyncRuleNameAsync(syncRule, excludeSyncRuleId: null, activity, ex);
            }
        }
        else
        {
            // existing Synchronisation Rule - update
            activity.TargetOperationType = ActivityTargetOperationType.Update;
            AuditHelper.SetUpdated(syncRule, initiatedBy);

            // Read before anything below flushes (#1697). A caller that loaded this rule tracked on this same
            // unit of work (the REST controller pattern: load, mutate the tracked InitialPassword in place,
            // then call this method) has already applied the new settings to the in-memory graph by this
            // point; CreateActivityAsync's own SaveChangesAsync a few lines down would otherwise persist them
            // before there is anything left to compare the new configuration against, so the comparison would
            // always see "no change" and never release the parked accounts.
            var previousInitialPassword = await Application.Repository.ConnectedSystems.GetSyncRuleInitialPasswordAsync(syncRule.Id);
            // Likewise the generation settings (#242, release 4), whose change releases the Needs Decision of the flows'
            // assignments; read for the same reason, before anything below can flush the new settings.
            previousGenerations = await ReadStoredGenerationsAsync(syncRule.AttributeFlowRules);
            previousKeepUnique = await ReadStoredKeepUniqueAsync(syncRule.AttributeFlowRules);

            // Staged mapping removals (#1537): sever kept values' provenance BEFORE anything flushes. The
            // required owner foreign key (#1550) deletes a severed mapping's row at the first SaveChanges, so
            // this must run while every named row is still readable; the keep choices are recorded on the
            // Activity once it exists.
            var (keepMessages, exportRecallAttributeIds) = await ApplyStagedMappingRemovalChoicesAsync(syncRule, mappingRemovalChoices);

            // #3271: the tracked rule's rename is flushed by the save that records the Activity, so a name raced in since
            // the check is refused by either save; only an Activity that was recorded is failed.
            var activityRecorded = false;
            try
            {
                await Application.Activities.CreateActivityAsync(activity, initiatedBy);
                activityRecorded = true;
                if (keepMessages.Count > 0)
                    activity.MessageDetail = ActivityMessage.Spaced(keepMessages);

                await UpdateSyncRuleAndReleaseParkedInitialPasswordsAsync(syncRule, previousInitialPassword);
            }
            catch (NameNotUniqueException ex)
            {
                throw await RefuseRacedSyncRuleNameAsync(syncRule, syncRule.Id, activityRecorded ? activity : null, ex);
            }

            // The removed export mappings' values are recalled now the save has removed the mappings (#2826).
            foreach (var recalledAttributeId in exportRecallAttributeIds)
                await QueueExportMappingRecallAsync(syncRule.Id, recalledAttributeId, initiatedBy, initiatedByApiKey: null, activity.Id);
        }

        // Every generated Sequence mapping's SequenceStart may have just moved the target attribute's counter
        // forward (#242, Phase 3, plan decision 3). Runs after the write so every mapping (new ones included)
        // has its id populated, and before the change capture so a later read of the rule via this same
        // instance already carries the skip. This is the portal's primary save path (the Attribute Flow tab
        // saves through CreateOrUpdateSyncRuleAsync, never the single-mapping endpoints), so it cannot be
        // deferred to those alone.
        await ApplyGeneratedValueSequenceSkipsAsync(syncRule);

        // A changed generation configuration is the administrator's answer to a Needs Decision (FR 16, #242 release 4).
        await ReleaseNeedsDecisionIfGenerationChangedAsync(syncRule.AttributeFlowRules, previousGenerations);
        await ReleaseNeedsDecisionIfKeepUniqueChangedAsync(syncRule.AttributeFlowRules, previousKeepUnique);

        // The contributor set may have changed, so bring each affected attribute's priority list back to a dense
        // 1..N. Runs after the write so the query sees the resulting contributors, and before the change capture
        // so the snapshot records the priorities as they end up (#1199).
        var renumbered = await ReconcileAttributePriorityAfterRuleSaveAsync(syncRule, previousImportTargets);
        // The other contributors the renumbering rewrote get their own configuration version (#2630); the saved rule's
        // own is captured below, with the priorities it ends up with.
        await CaptureAttributePriorityRenumberingOnOtherRulesAsync(activity, renumbered, syncRule.Id, syncRule.Name);

        // Cases whose new result the save accepted expect it from now on: written before the capture, so they are in
        // this change's Configuration History version.
        await Application.ConfigurationTests.ApplyAcceptedResultsAsync(configurationTestGateOutcome, initiatedBy, null);
        var captureOutcome = await CaptureConfigurationChangeAsync(activity, syncRule, changeReason);
        await WithdrawQueuedExportChangesAsync(syncRule);
        var flaggedExportReview = await FlagExportScopeReviewAsync(syncRule, isNewRule, storedScopeState);
        RecordWhetherFullSynchronisationIsNeeded(activity, syncRule, captureOutcome, flaggedExportReview);
        // Last, and after the rule has been written: a change recorded as awaiting synchronisation is claimed by the next
        // synchronisation as soon as it is committed, and that claim assumes the rule it describes is already stored. This
        // is the portal's and the REST API's whole-rule save, so it also covers enabling and disabling, projection, the
        // Inbound Out-of-Scope Action and every Scoping Criteria endpoint (#2615).
        await RecordConfigurationChangeAwaitingSynchronisationAsync(activity, syncRule, captureOutcome, isNewRule);
        await Application.Activities.CompleteActivityAsync(activity);
        return true;
    }

    /// <summary>
    /// Refuses a Synchronisation Rule name another Synchronisation Rule already has (#3271), compared ignoring case and
    /// leading or trailing spaces. Names are unique across JIM, not only within a Connected System, because Activities,
    /// Sync Preview's explanations and scripts name a rule without its Connected System. Checked before anything is
    /// recorded, so a refusal leaves nothing behind; the database's unique index catches a clash saved after this check
    /// (see <see cref="RefuseRacedSyncRuleNameAsync"/>).
    /// </summary>
    /// <exception cref="NameConflictException">The name is taken.</exception>
    private async Task EnsureSyncRuleNameIsUniqueAsync(SyncRule syncRule)
    {
        var clash = await FindSyncRuleNameClashAsync(syncRule.Name, syncRule.Id > 0 ? syncRule.Id : null);
        if (clash != null)
            throw NameConflictException.SyncRule(syncRule.Name, clash);
    }

    /// <summary>
    /// The name of the Synchronisation Rule that <paramref name="name"/> clashes with (#3271), as it is stored, or null
    /// when the name is free. The portal asks this as a name is typed; creating and renaming are refused on it.
    /// </summary>
    /// <param name="name">The name being given.</param>
    /// <param name="excludeSyncRuleId">The rule being renamed, which never clashes with itself; null for a new one.</param>
    public async Task<string?> FindSyncRuleNameClashAsync(string? name, int? excludeSyncRuleId)
    {
        var existing = await GetSyncRuleIdsAndNamesAsync();
        return UniqueNames.FindClash(existing, name, excludeSyncRuleId);
    }

    /// <summary>
    /// The Id and name of every Synchronisation Rule, for checking a name as it is typed (#3271).
    /// </summary>
    public async Task<IReadOnlyList<NamedItem<int>>> GetSyncRuleIdsAndNamesAsync() =>
        (await Application.Repository.ConnectedSystems.GetSyncRuleIdsAndNamesAsync() ?? []).ToList();

    /// <summary>
    /// Turns the database's refusal of a Synchronisation Rule name saved by someone else since
    /// <see cref="EnsureSyncRuleNameIsUniqueAsync"/> looked (#3271) into the same refusal that check gives, failing the
    /// Activity with it where the Activity was recorded.
    /// </summary>
    private async Task<NameConflictException> RefuseRacedSyncRuleNameAsync(SyncRule syncRule, int? excludeSyncRuleId,
        Activity? recordedActivity, NameNotUniqueException cause)
    {
        // Name the rule that won the race, as it is stored; fall back to the requested name should it have gone again.
        var clash = await FindSyncRuleNameClashAsync(syncRule.Name, excludeSyncRuleId) ?? syncRule.Name;
        var conflict = NameConflictException.SyncRule(syncRule.Name, clash, cause);
        if (recordedActivity != null)
            await Application.Activities.FailActivityWithErrorAsync(recordedActivity, conflict.Detail);
        return conflict;
    }

    /// <summary>
    /// Sets a Synchronisation Rule's parked initial passwords retrying, when the save changed what would be
    /// delivered (#1221).
    /// <para>
    /// A policy rejection parks an account because the same configuration produces another password the target
    /// refuses for the same reason. The administrator correcting that configuration is the only event that makes
    /// another attempt worth making, and this is where it reaches the parked work: without it, parking is a
    /// one-way door and the account never gets a password.
    /// </para>
    /// <para>
    /// Gated on the configuration actually changing rather than firing on every save. An unrelated edit to the
    /// rule would otherwise set those accounts retrying against settings the target has already answered, which
    /// fails identically and inflates an attempt count that is supposed to count distinct configurations tried.
    /// </para>
    /// </summary>
    private async Task ReleaseParkedInitialPasswordsIfDeliveryChangedAsync(SyncRule syncRule, SyncRuleInitialPassword? previous)
    {
        if (SyncRuleInitialPassword.WouldDeliverTheSameAs(previous, syncRule.InitialPassword))
            return;

        await Application.InitialPasswords.ReleaseParkedForSyncRuleAsync(syncRule.Id);
    }

    /// <summary>
    /// Updates an existing Synchronisation Rule and releases its parked initial passwords if the save changed
    /// what would be delivered (#1697). Shared by both <c>CreateOrUpdateSyncRuleAsync</c> overloads so a
    /// correction made via the REST API or PowerShell releases parked accounts exactly as a portal save does;
    /// previously only the Metaverse-Object-initiated overload performed the read-before-write and release.
    /// </summary>
    /// <param name="previousInitialPassword">
    /// The configuration as it stood before this save, read by the caller before anything in this save could
    /// have flushed the tracked entity's new values to the database ahead of the comparison.
    /// </param>
    private async Task UpdateSyncRuleAndReleaseParkedInitialPasswordsAsync(SyncRule syncRule, SyncRuleInitialPassword? previousInitialPassword)
    {
        await Application.Repository.ConnectedSystems.UpdateSyncRuleAsync(syncRule);
        await ReleaseParkedInitialPasswordsIfDeliveryChangedAsync(syncRule, previousInitialPassword);
    }

    /// <summary>
    /// Creates or updates a Synchronisation Rule (initiated by API key).
    /// </summary>
    /// <param name="previewActivityId">
    /// The Configuration Change Preview this change was made after reading, where one was run. Recorded on the
    /// Activity so "previewed, then applied" is auditable rather than a claim (#827).
    /// </param>
    /// <param name="mappingRemovalChoices">
    /// The staged Attribute Flow mapping removals this save performs, each with its recall-or-keep choice
    /// (#1537); see the user-initiated overload above.
    /// </param>
    public async Task<bool> CreateOrUpdateSyncRuleAsync(SyncRule syncRule, ApiKey initiatedByApiKey, Activity? parentActivity = null, string? changeReason = null, Guid? previewActivityId = null, IReadOnlyCollection<SyncRuleMappingRemovalChoice>? mappingRemovalChoices = null, ConfigurationTestGateOptions? configurationTestGate = null)
    {
        if (syncRule == null)
            throw new NullReferenceException(nameof(syncRule));

        Log.Verbose($"CreateOrUpdateSyncRuleAsync() called for: {syncRule} (API key initiated)");

        if (!syncRule.IsValid())
            return false;

        // #3271: refused before anything below can flush or record; a rule never clashes with itself.
        await EnsureSyncRuleNameIsUniqueAsync(syncRule);

        // Read before anything below flushes; see ReadExportScopeStateBeforeSaveAsync.
        var (isNewRule, storedScopeState) = await ReadExportScopeStateBeforeSaveAsync(syncRule);

        // reject removal choices that cannot describe a real staged removal (#1537); see the validator for why
        // each is refused rather than ignored.
        ValidateMappingRemovalChoices(syncRule, mappingRemovalChoices);

        // reject any new or changed scoping criterion the evaluator could never satisfy (an operator invalid for its
        // type, such as "Starts With" on a DateTime, or an expression that could never be evaluated, #2054), which would
        // silently drop objects out of scope; one the save leaves as it was is only warned about, so the rule can always
        // be saved, disabled or tidied.
        await ValidateScopingCriteriaAsync(syncRule);

        // reject two Attribute Flows targeting the same attribute (#1532): the engine evaluates one mapping per
        // target attribute, so the second would be representable but silently never honoured.
        ValidateNoDuplicateMappingTargets(syncRule);

        // reject an invalid generated mapping (#242, Phase 3): direction gating allows generated mappings on
        // both import and export rules, so this runs for every rule rather than only one direction.
        ValidateGeneratedMappings(syncRule);
        ValidateKeepUnique(syncRule);
        // ...and their exclusions (release 3): each must name a Connected System the value is exported to unchanged.
        await ValidateGeneratedValueExclusionsAsync(syncRule);
        // Metaverse-Derived Attribute Flows (#1750): the whole-rule sibling of the single-mapping
        // validation; the proposal replaces the persisted rule wholesale. A no-op unless a mapping reads mv.
        await EnsureDerivedFlowsAllowedAsync(syncRule);
        // Every mapping's expressions (#2055 Phase 3): refused if new or changed, otherwise only warned about, so the
        // rule can always be disabled or a mapping removed. After the derived flow check, which clears save warnings.
        await EnsureAttributeFlowExpressionsAreValidAsync(syncRule);
        // FR 3 (#1750): disabling the rule, or removing, disabling or retargeting its mappings, can take away the last
        // contributor of an attribute a derived flow reads. Reported on the rule, never blocking; read before anything
        // below writes.
        await StampDependentDerivedFlowsOfRuleSaveAsync(syncRule);
        // Another enabled export rule targeting the same objects (#2820): reported, never blocking, since rules whose
        // scopes never overlap are a configuration the run handles object by object.
        await StampRuleSaveWarningsAsync(syncRule);

        // reject an enabled rule against an Object Type that is not selected (#1474): deselecting a type takes it out
        // of management, and an enabled rule bound to it is the one state in which that would do harm.
        await ThrowIfEnabledOnDeselectedObjectTypeAsync(syncRule);
        // reject an Object Type change on a saved rule (#2265): everything it holds names attributes of its types.
        await ThrowIfSyncRuleObjectTypesChangedAsync(syncRule);
        // reject Disable where the Connector cannot disable an account (#2085).
        await ThrowIfDeprovisionActionUnsupportedAsync(syncRule);

        // The disabled reason describes why the rule is off (#1485); saving an enabled rule clears it, or a
        // re-enabled rule would carry a stale claim about a state that no longer holds.
        if (syncRule.Enabled)
            syncRule.DisabledReason = null;

        if (syncRule.Direction == SyncRuleDirection.Import)
        {
            syncRule.ProvisionToConnectedSystem = null;

            if (syncRule.ConnectedSystemId > 0)
            {
                // Core: only ObjectMatchingRuleMode (a scalar on the entity) is read below.
                var connectedSystem = syncRule.ConnectedSystem ??
                    await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(syncRule.ConnectedSystemId);

                if (connectedSystem?.ObjectMatchingRuleMode == ObjectMatchingRuleMode.ConnectedSystem)
                {
                    if (syncRule.ObjectMatchingRules.Count > 0)
                    {
                        Log.Warning("CreateOrUpdateSyncRuleAsync: Clearing {Count} matching rules from Synchronisation Rule {Id} " +
                            "because Connected System {CsId} is in Simple Mode",
                            syncRule.ObjectMatchingRules.Count, syncRule.Id, syncRule.ConnectedSystemId);
                        await RemoveSyncRuleObjectMatchingRulesAsync(syncRule);
                    }
                }
            }
        }
        else
        {
            syncRule.ProjectToMetaverse = null;

            // Mode-aware, mirroring the user-initiated overload: Advanced Mode export matching reads the export
            // rule's own rules, so only Simple Mode's inert rules are cleared (#1589).
            await ClearInertExportMatchingRulesAsync(syncRule);
        }

        // Advanced mode keeps the rule's own Object Matching Rules, and the portal stores them only through this save,
        // so they are refused here exactly as the Object Matching Rule endpoints refuse them (#2052). After the
        // branches above, which clear the rules a simple mode system would never consult.
        await EnsureSyncRuleObjectMatchingRulesAreWorkableAsync(syncRule);

        // The save gate (#2055 Phase 4b): refuse a save that stops a configuration test case passing, unless its new
        // result is accepted or the save is made anyway. Last of the checks and before anything below flushes, so the
        // rule as stored is still the "before"; a case that was already failing never stops it.
        var configurationTestGateOutcome = await Application.ConfigurationTests.GateSyncRuleSaveAsync(syncRule, configurationTestGate);

        // Capture the attribute priority state the database holds before the save, and reset any retargeted mapping
        // to the safe-addition sentinel, so the reconcile below can tell what this save actually changed (#1199).
        var previousImportTargets = await CaptureImportPriorityStateBeforeSaveAsync(syncRule);
        var previousGenerations = new Dictionary<int, SyncRuleMappingGeneration>();
        IReadOnlyDictionary<int, bool> previousKeepUnique = new Dictionary<int, bool>();

        // Get Connected System name for activity context (Core: only .Name is read).
        var connectedSystemForContext = syncRule.ConnectedSystem ??
            (syncRule.ConnectedSystemId > 0 ? await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(syncRule.ConnectedSystemId) : null);

        var activity = new Activity
        {
            TargetName = syncRule.Name,
            TargetContext = connectedSystemForContext?.Name,
            TargetType = ActivityTargetType.SynchronisationRule,
            ParentActivityId = parentActivity?.Id,
            PreviewActivityId = previewActivityId,
            ConfigurationTestGateNote = configurationTestGateOutcome.Note
        };

        if (syncRule.Id == 0)
        {
            activity.TargetOperationType = ActivityTargetOperationType.Create;
            AuditHelper.SetCreated(syncRule, initiatedByApiKey);
            // A rule created now has no accounts it covered before the coverage record began (#2826), so it sends every
            // attribute it writes to each account it starts covering.
            syncRule.CoverageRecordedAt = syncRule.Direction == SyncRuleDirection.Export ? DateTime.UtcNow : null;
            await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
            // Detach references to existing entities (capture FK ids, null navs) so the insert adds only the new rows.
            DetachExistingEntityReferences(syncRule);
            try
            {
                await Application.Repository.ConnectedSystems.CreateSyncRuleAsync(syncRule);
            }
            catch (NameNotUniqueException ex)
            {
                throw await RefuseRacedSyncRuleNameAsync(syncRule, excludeSyncRuleId: null, activity, ex);
            }
        }
        else
        {
            activity.TargetOperationType = ActivityTargetOperationType.Update;
            AuditHelper.SetUpdated(syncRule, initiatedByApiKey);

            // Read before anything below flushes (#1697). The REST controller behind this overload loads the
            // rule tracked on this same unit of work and mutates its InitialPassword in place before calling
            // this method, so CreateActivityAsync's own SaveChangesAsync a few lines down would otherwise
            // persist the new settings before there is anything left to compare them against, and the
            // comparison would always see "no change" and never release the parked accounts.
            var previousInitialPassword = await Application.Repository.ConnectedSystems.GetSyncRuleInitialPasswordAsync(syncRule.Id);
            // Likewise the generation settings (#242, release 4), whose change releases the Needs Decision of the flows'
            // assignments; read for the same reason, before anything below can flush the new settings.
            previousGenerations = await ReadStoredGenerationsAsync(syncRule.AttributeFlowRules);
            previousKeepUnique = await ReadStoredKeepUniqueAsync(syncRule.AttributeFlowRules);

            // Staged mapping removals (#1537): sever kept values' provenance BEFORE anything flushes. The
            // required owner foreign key (#1550) deletes a severed mapping's row at the first SaveChanges, so
            // this must run while every named row is still readable; the keep choices are recorded on the
            // Activity once it exists.
            var (keepMessages, exportRecallAttributeIds) = await ApplyStagedMappingRemovalChoicesAsync(syncRule, mappingRemovalChoices);

            // #3271: as in the user-initiated overload above.
            var activityRecorded = false;
            try
            {
                await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
                activityRecorded = true;
                if (keepMessages.Count > 0)
                    activity.MessageDetail = ActivityMessage.Spaced(keepMessages);

                await UpdateSyncRuleAndReleaseParkedInitialPasswordsAsync(syncRule, previousInitialPassword);
            }
            catch (NameNotUniqueException ex)
            {
                throw await RefuseRacedSyncRuleNameAsync(syncRule, syncRule.Id, activityRecorded ? activity : null, ex);
            }

            // The removed export mappings' values are recalled now the save has removed the mappings (#2826).
            foreach (var recalledAttributeId in exportRecallAttributeIds)
                await QueueExportMappingRecallAsync(syncRule.Id, recalledAttributeId, initiatedBy: null, initiatedByApiKey, activity.Id);
        }

        // Every generated Sequence mapping's SequenceStart may have just moved the target attribute's counter
        // forward (#242, Phase 3, plan decision 3). Runs after the write so every mapping (new ones included)
        // has its id populated, and before the change capture so a later read of the rule via this same
        // instance already carries the skip. This is the portal's primary save path (the Attribute Flow tab
        // saves through CreateOrUpdateSyncRuleAsync, never the single-mapping endpoints), so it cannot be
        // deferred to those alone.
        await ApplyGeneratedValueSequenceSkipsAsync(syncRule);

        // A changed generation configuration is the administrator's answer to a Needs Decision (FR 16, #242 release 4).
        await ReleaseNeedsDecisionIfGenerationChangedAsync(syncRule.AttributeFlowRules, previousGenerations);
        await ReleaseNeedsDecisionIfKeepUniqueChangedAsync(syncRule.AttributeFlowRules, previousKeepUnique);

        // The contributor set may have changed, so bring each affected attribute's priority list back to a dense
        // 1..N. Runs after the write so the query sees the resulting contributors, and before the change capture
        // so the snapshot records the priorities as they end up (#1199).
        var renumbered = await ReconcileAttributePriorityAfterRuleSaveAsync(syncRule, previousImportTargets);
        // The other contributors the renumbering rewrote get their own configuration version (#2630); the saved rule's
        // own is captured below, with the priorities it ends up with.
        await CaptureAttributePriorityRenumberingOnOtherRulesAsync(activity, renumbered, syncRule.Id, syncRule.Name);

        await Application.ConfigurationTests.ApplyAcceptedResultsAsync(configurationTestGateOutcome, null, initiatedByApiKey);
        var captureOutcome = await CaptureConfigurationChangeAsync(activity, syncRule, changeReason);
        await WithdrawQueuedExportChangesAsync(syncRule);
        var flaggedExportReview = await FlagExportScopeReviewAsync(syncRule, isNewRule, storedScopeState);
        RecordWhetherFullSynchronisationIsNeeded(activity, syncRule, captureOutcome, flaggedExportReview);
        // Last, and after the rule has been written: a change recorded as awaiting synchronisation is claimed by the next
        // synchronisation as soon as it is committed, and that claim assumes the rule it describes is already stored. This
        // is the portal's and the REST API's whole-rule save, so it also covers enabling and disabling, projection, the
        // Inbound Out-of-Scope Action and every Scoping Criteria endpoint (#2615).
        await RecordConfigurationChangeAwaitingSynchronisationAsync(activity, syncRule, captureOutcome, isNewRule);
        await Application.Activities.CompleteActivityAsync(activity);
        return true;
    }

    /// <summary>
    /// Quantifies the Metaverse attribute values a Synchronisation Rule currently contributes (#1537),
    /// optionally scoped to one target Metaverse Attribute (an Attribute Flow mapping's slice). Count queries
    /// only, no value rows are materialised, so deletion surfaces can state the impact responsively on large
    /// estates before the administrator chooses to recall or keep the values.
    /// </summary>
    /// <param name="syncRuleId">The Synchronisation Rule whose contributions are being quantified.</param>
    /// <param name="metaverseAttributeId">Optional: limit the summary to one target Metaverse Attribute
    /// (the mapping-deletion case); null summarises every attribute the rule contributes to.</param>
    public async Task<ContributedValuesSummary> GetSyncRuleContributedValuesSummaryAsync(int syncRuleId, int? metaverseAttributeId = null)
    {
        // An export rule contributes nothing to the Metaverse; what it wrote is on the accounts it covers (#2826).
        if (metaverseAttributeId == null && await Application.Repository.ConnectedSystems.GetSyncRuleAsync(syncRuleId) is { Direction: SyncRuleDirection.Export } exportRule)
            return await GetExportRuleRecallSummaryAsync(exportRule);

        return await Application.Repository.Metaverse.GetContributedValuesSummaryAsync(syncRuleId, metaverseAttributeId);
    }

    /// <summary>
    /// What removing <paramref name="mapping"/> could recall (#1537, #2826): for an import mapping, the Metaverse attribute
    /// values it contributed; for an export mapping, the values of its attribute on the accounts its rule covers. Count
    /// queries only.
    /// </summary>
    public async Task<ContributedValuesSummary> GetSyncRuleMappingContributedValuesSummaryAsync(SyncRuleMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        var syncRuleId = mapping.SyncRule?.Id ?? mapping.SyncRuleId;

        if (mapping.TargetMetaverseAttributeId is { } metaverseAttributeId)
            return await Application.Repository.Metaverse.GetContributedValuesSummaryAsync(syncRuleId, metaverseAttributeId);

        if (mapping.ResolveTargetConnectedSystemAttributeId() is { } connectedSystemAttributeId &&
            await Application.Repository.ConnectedSystems.GetSyncRuleAsync(syncRuleId) is { Direction: SyncRuleDirection.Export } exportRule)
            return await GetExportRuleRecallSummaryAsync(exportRule, connectedSystemAttributeId);

        return new ContributedValuesSummary();
    }

    /// <summary>
    /// What deleting an export rule, or the mapping writing <paramref name="connectedSystemAttributeId"/>, with Recall would
    /// clear (#2826, #3293): the values of each attribute Recall can clear (<see cref="SyncEngine.RecallCanClear"/>) on the objects
    /// the rule's coverage record lists (once that has been recorded, since until then it may list objects the rule never wrote to) and
    /// on the objects the rule manages, and how many objects hold any. Also, for the whole rule, how many objects it manages and how
    /// many another export rule would take over.
    /// </summary>
    private async Task<ContributedValuesSummary> GetExportRuleRecallSummaryAsync(SyncRule exportRule, int? connectedSystemAttributeId = null)
    {
        var summary = new ContributedValuesSummary { Holder = ContributedValuesHolder.ConnectedSystemObjects };

        var attributes = RecallableAttributesOf(exportRule, connectedSystemAttributeId);
        if (attributes.Count > 0)
        {
            // The objects the rule covers without managing (only once its coverage has been recorded, since until then the record may
            // list objects it never wrote to), and the objects it manages, which are never in its coverage record (#3293). Disjoint,
            // so the counts add.
            var attributeIds = attributes.Keys.ToList();
            var rows = new Dictionary<int, (int Values, int Objects)>();
            var totalObjects = 0;
            var countSets = new List<JIM.Models.Logic.DTOs.ExportRuleCoveredValueCounts>();
            if (exportRule.CoverageRecordedAt != null)
                countSets.Add(await Application.SyncRepo.GetExportRuleCoveredValueCountsAsync(exportRule.Id, attributeIds));
            countSets.Add(await Application.SyncRepo.GetExportRuleManagedValueCountsAsync(exportRule.Id, attributeIds));

            foreach (var counts in countSets)
            {
                totalObjects += counts.AccountCount;
                foreach (var row in counts.Attributes.Where(row => attributes.ContainsKey(row.AttributeId)))
                {
                    var held = rows.GetValueOrDefault(row.AttributeId);
                    rows[row.AttributeId] = (held.Values + row.ValueCount, held.Objects + row.AccountCount);
                }
            }

            summary.Attributes = rows
                .Select(row => new ContributedValuesAttributeSummary
                {
                    AttributeId = row.Key,
                    AttributeName = attributes[row.Key],
                    ValueCount = row.Value.Values,
                    ObjectCount = row.Value.Objects
                })
                .OrderBy(attribute => attribute.AttributeName, StringComparer.Ordinal)
                .ToList();
            summary.TotalObjects = totalObjects;
        }

        // What deleting the whole rule leaves behind, and what it hands on, whichever option is chosen (#3293). Not asked of one
        // mapping's removal, which deletes no rule.
        if (connectedSystemAttributeId == null)
        {
            summary.ManagedObjects = await Application.SyncRepo.GetExportRuleManagedObjectCountAsync(exportRule.Id);
            summary.ObjectsToHandOver = await CountExportRuleHandOversAsync(exportRule);
        }

        return summary;
    }

    /// <summary>
    /// The attributes, by id and name, that Recall can clear among those <paramref name="exportRule"/>'s mappings write,
    /// limited to <paramref name="connectedSystemAttributeId"/> when one is given.
    /// </summary>
    private static Dictionary<int, string> RecallableAttributesOf(SyncRule exportRule, int? connectedSystemAttributeId) =>
        exportRule.AttributeFlowRules
            .Where(SyncEngine.RecallCanClear)
            .Select(mapping => mapping.TargetConnectedSystemAttribute!)
            .Where(attribute => connectedSystemAttributeId == null || attribute.Id == connectedSystemAttributeId)
            .DistinctBy(attribute => attribute.Id)
            .ToDictionary(attribute => attribute.Id, attribute => attribute.Name);

    public Task<SyncRuleDeletionResult> DeleteSyncRuleAsync(SyncRule syncRule, MetaverseObject? initiatedBy, string? changeReason = null, Guid? parentActivityId = null, bool recallContributedValues = true, Guid? previewActivityId = null)
        => DeleteSyncRuleInternalAsync(syncRule, initiatedBy, initiatedByApiKey: null, changeReason, parentActivityId, recallContributedValues, previewActivityId);

    /// <summary>
    /// Deletes a Synchronisation Rule (initiated by API key).
    /// </summary>
    public Task<SyncRuleDeletionResult> DeleteSyncRuleAsync(SyncRule syncRule, ApiKey initiatedByApiKey, string? changeReason = null, Guid? parentActivityId = null, bool recallContributedValues = true, Guid? previewActivityId = null)
        => DeleteSyncRuleInternalAsync(syncRule, initiatedBy: null, initiatedByApiKey, changeReason, parentActivityId, recallContributedValues, previewActivityId);

    /// <summary>
    /// Deletes a Synchronisation Rule with the recall-or-keep choice for its contributed Metaverse attribute
    /// values (#1537). When recall is chosen (the default on every surface) and the rule still contributes
    /// values, the rule is disabled immediately, moved to the bottom of each attribute priority order it
    /// contributes to (#1597), and a <see cref="DeleteSyncRuleWorkerTask"/> is queued: the
    /// worker withdraws the values by provenance (re-electing surviving contributors and staging Pending
    /// Exports) and deletes the rule as its final step, and the returned result carries the queued Activity id. That
    /// Activity is the rule's Delete (the same one a deletion without a recall records, attributed to the administrator and
    /// parented under <paramref name="parentActivityId"/> where given), which holds the recall's items.
    /// Keep, or a rule with no contributed values, deletes synchronously exactly as before (the ON DELETE SET
    /// NULL foreign key produces the keep end state); a keep chosen with values present is recorded on the
    /// deletion Activity so the choice is auditable. The deletion preview the administrator read, when one informed the
    /// deletion, is recorded on the deletion's Activity, with whether it
    /// was out of date; the caller has already checked that it previewed this rule and this option.
    /// </summary>
    private async Task<SyncRuleDeletionResult> DeleteSyncRuleInternalAsync(
        SyncRule syncRule,
        MetaverseObject? initiatedBy,
        ApiKey? initiatedByApiKey,
        string? changeReason,
        Guid? parentActivityId,
        bool recallContributedValues,
        Guid? previewActivityId = null)
    {
        // FR 3 (#1750): the derived flows the deletion leaves with a missing input, read while the rule still exists.
        // A queued deletion disables the rule straight away, which starves a derived flow just as the deletion does.
        var dependentDerivedFlows = syncRule.Id > 0 && syncRule.Direction == SyncRuleDirection.Import
            ? await DetectDependentDerivedFlowsAsync(
                () => Task.FromResult<int?>(syncRule.MetaverseObjectTypeId),
                rules => WithoutRule(rules, syncRule.Id),
                $"Deleting Synchronisation Rule {syncRule.Id}")
            : [];

        // Quantify the rule's contributed values (count queries only): an import rule's in the Metaverse, an export rule's
        // on the accounts it covers (#2826). Tolerate a null summary from stubbed repositories: it means nothing is known
        // to be contributed, which is the synchronous path.
        var contributedValuesSummary = syncRule.Id > 0
            ? syncRule.Direction == SyncRuleDirection.Export
                ? await GetExportRuleRecallSummaryAsync(syncRule)
                : await Application.Repository.Metaverse.GetContributedValuesSummaryAsync(syncRule.Id)
            : null;
        var result = new SyncRuleDeletionResult
        {
            AffectedValueCount = contributedValuesSummary?.TotalValues ?? 0,
            AffectedObjectCount = contributedValuesSummary?.TotalObjects ?? 0,
            DependentDerivedFlows = dependentDerivedFlows
        };

        if (recallContributedValues && result.AffectedValueCount > 0)
        {
            // Recall chosen and there is something to recall: disable the rule immediately (it stops being
            // evaluated; #1538's dormant-contributor behaviour retains its values in the meantime) and queue
            // the recall-then-delete task. The rule is deliberately NOT deleted here: deletion's ON DELETE SET
            // NULL would sever the very provenance the recall selects on.
            syncRule.Enabled = false;
            syncRule.DisabledReason = "Deletion in progress: contributed attribute values are being recalled.";
            StampUpdated(syncRule, initiatedBy, initiatedByApiKey);
            await Application.Repository.ConnectedSystems.UpdateSyncRuleAsync(syncRule);
            await WithdrawQueuedExportChangesAsync(syncRule);

            // The rule leaves each attribute's priority order now rather than when the recall lands (#1597), so the
            // survivors hold positions 1..N for every read, the portal and a positional move, and an administrator
            // tidying the order to them is never working against a rule they have already deleted. Disabled, its
            // mappings take no part in resolution, so dropping them to the bottom changes no value.
            var placedLast = await PlaceSyncRuleContributionsLastAsync(syncRule);

            DeleteSyncRuleWorkerTask recallTask;
            if (initiatedByApiKey != null)
                recallTask = DeleteSyncRuleWorkerTask.ForApiKey(syncRule.Id, initiatedByApiKey.Id, initiatedByApiKey.Name);
            else if (initiatedBy != null)
                recallTask = DeleteSyncRuleWorkerTask.ForUser(syncRule.Id, initiatedBy.Id, initiatedBy.NameOrId);
            else
            {
                // An internal caller with no principal: attribute the task to the system rather than queueing
                // it with NotSet, which the worker's dispatch refuses (the task would sit stuck with the rule
                // left disabled and its Activity never completed).
                recallTask = new DeleteSyncRuleWorkerTask(syncRule.Id)
                {
                    InitiatedByType = ActivityInitiatorType.System,
                    InitiatedByName = "System"
                };
            }
            recallTask.ChangeReason = changeReason;
            recallTask.PreviewActivityId = previewActivityId;
            recallTask.ParentActivityId = parentActivityId;
            var recallTaskResult = await Application.Tasking.CreateWorkerTaskAsync(recallTask);
            result.WithWarning(recallTaskResult.CitedPreviewWarning);

            // The other contributors that moved up to close the gap get their own configuration version (#2630), on
            // children of the recall task's Activity, which exists only now. The renumbering is persisted above, before the
            // task is queued, so the worker never runs against the order it replaces.
            await CaptureAttributePriorityRenumberingOnOtherRulesAsync(recallTask.Activity, placedLast, syncRule.Id, syncRule.Name);

            Log.Information(
                "DeleteSyncRuleAsync: Synchronisation Rule {SyncRuleId} contributes {ValueCount} value(s) across {ObjectCount} object(s); disabled the rule and queued recall task {TaskId} (Activity {ActivityId}).",
                syncRule.Id, result.AffectedValueCount, result.AffectedObjectCount, recallTask.Id, recallTask.Activity.Id);

            result.RecallQueued = true;
            result.DeletionActivityId = recallTask.Activity.Id;
            return result;
        }

        // Keep chosen, or nothing contributed: synchronous delete exactly as before.
        // Get Connected System name for activity context (Core: only .Name is read).
        var connectedSystem = syncRule.ConnectedSystem ??
            (syncRule.ConnectedSystemId > 0 ? await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(syncRule.ConnectedSystemId) : null);

        // every crud operation must be tracked via an Activity
        var activity = new Activity
        {
            TargetName = syncRule.Name,
            TargetContext = connectedSystem?.Name,
            TargetType = ActivityTargetType.SynchronisationRule,
            TargetOperationType = ActivityTargetOperationType.Delete,
            // Deletion capture deliberately records no SyncRuleId (the rule is about to cease to exist), which would
            // otherwise leave the deletion unattributable to any system and invisible to the "configuration changed
            // since last Full Synchronisation" indicator: a false negative on one of the most consequential changes
            // there is. The Connected System survives the deletion, so its id is the durable link. This does not
            // pollute the system's own configuration history, which additionally requires a captured version.
            ConnectedSystemId = syncRule.ConnectedSystemId,
            // A deletion performed as part of a larger decision (a schema refresh's Apply and Remove, #1485)
            // parents itself under that decision's Activity so the history reads as one action.
            ParentActivityId = parentActivityId
        };

        // A keep chosen while values were present must be auditable at the moment of choice (#1537): the
        // values remain in place with their Synchronisation Rule provenance nulled, and nothing ever recalls
        // them.
        if (!recallContributedValues && result.AffectedValueCount > 0)
        {
            activity.MessageDetail = syncRule.Direction == SyncRuleDirection.Export
                ? ActivityMessage.Create(nameof(ActivityMessages.ExportValuesKept), result.AffectedValueCount, result.AffectedObjectCount)
                : ActivityMessage.Create(nameof(ActivityMessages.ContributedValuesKept), result.AffectedValueCount, result.AffectedObjectCount);
        }

        // The preview that informed the deletion, and whether it was out of date, recorded before the Activity is saved.
        result.WithWarning(await Application.ConfigurationChangePreviews.RecordCitedPreviewAsync(activity, previewActivityId));

        if (initiatedByApiKey != null)
            await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
        else
            await Application.Activities.CreateActivityAsync(activity, initiatedBy);

        // An export rule's managed Connected System Objects another provisioning export rule covers are handed to it before the rule goes
        // (#3293): deleting the rule clears every join's rule, after which nothing could hand them over. Recall or Keep, a rule with
        // no values to recall lands here too, so this is the one place the synchronous path hands over.
        if (syncRule.Id > 0 && syncRule.Direction == SyncRuleDirection.Export)
        {
            var handedOver = await HandOverDepartingExportRuleObjectsAsync(syncRule, activity);
            if (handedOver > 0)
            {
                activity.MessageDetail = !recallContributedValues && result.AffectedValueCount > 0
                    ? ActivityMessage.Create(nameof(ActivityMessages.ExportValuesKeptWithHandOver), result.AffectedValueCount, result.AffectedObjectCount, handedOver)
                    : ActivityMessage.Create(nameof(ActivityMessages.ExportRuleObjectsHandedOverOnDeletion), handedOver);
                await Application.Repository.Activity.UpdateActivityAsync(activity);
            }
        }

        await DeleteSyncRuleCoreAsync(syncRule, activity, changeReason, completeActivity: true);
        return result;
    }

    /// <summary>
    /// The synchronous heart of a Synchronisation Rule deletion, shared by the direct delete paths and the
    /// recall task's final step: captures the configuration tombstone, deletes the rule, re-densifies each
    /// affected attribute's priority list, and (where asked) completes the given Activity.
    /// </summary>
    /// <param name="syncRule">The rule to delete.</param>
    /// <param name="activity">The deletion's Activity, which receives the tombstone and parents the renumbered rules' versions.</param>
    /// <param name="changeReason">The reason to record on the Activity; null leaves any reason it already carries.</param>
    /// <param name="completeActivity">True where the deletion is the whole of the Activity (the direct paths). False for the recall
    /// task's final step, whose Activity the worker boundary completes, with a warning or a failure where the recall calls for one.</param>
    private async Task DeleteSyncRuleCoreAsync(SyncRule syncRule, Activity activity, string? changeReason, bool completeActivity)
    {
        // Capture the attributes this import rule contributes to before deletion, so each can be re-densified after.
        var affectedAttributeIds = GetContributingImportAttributeIds(syncRule);

        await CaptureConfigurationDeletionAsync(activity, syncRule, changeReason);
        await Application.Repository.ConnectedSystems.DeleteSyncRuleAsync(syncRule);
        await WithdrawQueuedExportChangesAsync(syncRule);

        var renumbered = new List<SyncRuleMapping>();
        foreach (var attributeId in affectedAttributeIds)
            renumbered.AddRange(await ReconcileAttributePriorityAsync(syncRule.MetaverseObjectTypeId, attributeId));

        // The remaining contributors the renumbering rewrote get their own configuration version (#2630), on children
        // of this Activity, which carries the initiator on the recall task's final step as much as on a direct delete.
        await CaptureAttributePriorityRenumberingOnOtherRulesAsync(activity, renumbered, syncRule.Id, syncRule.Name);

        if (completeActivity)
            await Application.Activities.CompleteActivityAsync(activity);
        else
            await Application.Repository.Activity.UpdateActivityAsync(activity); // keeps the tombstone should the boundary's completion not be reached
    }

    /// <summary>
    /// The Metaverse attribute a mapping targets, read from the navigation property in preference to the scalar FK
    /// (<see cref="SyncRuleMapping.ResolveTargetMetaverseAttributeId"/>, which says why). Null for export mappings.
    /// </summary>
    private static int? GetTargetMetaverseAttributeId(SyncRuleMapping mapping) => mapping.ResolveTargetMetaverseAttributeId();

    /// <summary>
    /// Validates the staged mapping removal choices a whole-rule save carries (#1537), refusing shapes that
    /// cannot describe a real staged removal. Each is a caller defect, not a tolerable input: a choice on a
    /// rule being created has no persisted mappings to remove, a duplicate makes the intent ambiguous, and a
    /// choice naming a mapping still present on the rule claims a removal the save will not perform; honouring
    /// its keep would sever live values out from under a mapping that still exists. Fast, hard failure over
    /// silent damage.
    /// </summary>
    private static void ValidateMappingRemovalChoices(SyncRule syncRule, IReadOnlyCollection<SyncRuleMappingRemovalChoice>? mappingRemovalChoices)
    {
        if (mappingRemovalChoices == null || mappingRemovalChoices.Count == 0)
            return;

        if (syncRule.Id == 0)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.MappingRemovalChoicesUpdatesOnly)));

        if (mappingRemovalChoices.Select(c => c.MappingId).Distinct().Count() != mappingRemovalChoices.Count)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.MappingRemovalChoicesDuplicate)));

        var stagedMappingIds = syncRule.AttributeFlowRules.Where(m => m.Id != 0).Select(m => m.Id).ToHashSet();
        var stillPresent = mappingRemovalChoices.FirstOrDefault(c => stagedMappingIds.Contains(c.MappingId));
        if (stillPresent != null)
            throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.MappingRemovalChoiceStillPresent), stillPresent.MappingId));
    }

    /// <summary>
    /// Applies a whole-rule save's staged Attribute Flow mapping removals (#1537): the portal's editor removes
    /// mappings from <see cref="SyncRule.AttributeFlowRules"/> in memory, and each removal's recall-or-keep
    /// choice arrives here alongside the save. Per named mapping, resolved against the DATABASE state (the
    /// staged collection no longer holds it): where keep was chosen and the mapping's (rule, target attribute)
    /// pair contributed values, their Synchronisation Rule provenance is severed FIRST (permanently exempting
    /// them from the orphan recall) and the choice is recorded on the save's Activity; then the mapping row and
    /// its sources are deleted properly. Without a keep, provenance stays intact and the shipped orphan recall
    /// withdraws the values at the next synchronisation of the contributing system, Delta or Full.
    /// <para>
    /// A staged removal NOT named in the choices still deletes its row: the mapping's Synchronisation Rule
    /// foreign key is required (#1550), so severing the relationship deletes the orphaned row at save. What the
    /// carrier adds on top is the recall-or-keep choice and its audit trail; an uncarried removal always takes
    /// the safe default (recall).
    /// </para>
    /// </summary>
    private async Task<(List<JimMessage> KeepMessages, List<int> ExportRecallAttributeIds)> ApplyStagedMappingRemovalChoicesAsync(
        SyncRule syncRule, IReadOnlyCollection<SyncRuleMappingRemovalChoice>? mappingRemovalChoices)
    {
        if (mappingRemovalChoices == null || mappingRemovalChoices.Count == 0)
            return ([], []);

        // Read every named mapping BEFORE acting on any of them. The mapping's Synchronisation Rule foreign key
        // is required (#1550), so on a tracking context the very first SaveChanges after the editor severed a
        // mapping deletes its row; a read-then-act interleaving would find the second mapping already gone.
        // This is also why the caller invokes this method before anything else in the save flushes.
        var removedMappings = new List<(SyncRuleMappingRemovalChoice Choice, SyncRuleMapping Mapping)>();
        foreach (var choice in mappingRemovalChoices)
        {
            // The database state is authoritative: the staged collection no longer holds the mapping, and only
            // the persisted row can say which Metaverse attribute it targeted.
            var removedMapping = await Application.Repository.ConnectedSystems.GetSyncRuleMappingAsync(choice.MappingId)
                ?? throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.MappingRemovalChoiceMissing), choice.MappingId));
            // The owner is read from the persisted foreign key: a mapping owned by a DIFFERENT rule is a caller
            // defect. On a tracking context the staged removal may have severed the loaded instance's rule
            // navigation, which is why the scalar is the authority here.
            if (removedMapping.SyncRuleId != syncRule.Id)
                throw LocalisedExceptions.Argument(Msg.Create(nameof(CsText.MappingRemovalChoiceWrongRule), choice.MappingId, syncRule.Id));

            removedMappings.Add((choice, removedMapping));
        }

        // The rows themselves are NOT deleted here: the required foreign key guarantees the save's own flush
        // deletes every severed row (and cascades its sources), and the rule save advances the configuration
        // watermark, so the #1536 orphan recall re-evaluates every object at the next synchronisation (the save records the
        // rule's Object Type as awaiting synchronisation, so a Delta processes the whole type).
        var keepMessages = new List<JimMessage>();
        var exportRecallAttributeIds = new List<int>();

        // An export mapping's values are on the accounts its rule covers (#2826): read while the mapping still exists, kept
        // (recorded) or recalled by a task the caller queues once the save has removed the mapping.
        foreach (var (choice, removedMapping) in removedMappings.Where(removed =>
                     GetTargetMetaverseAttributeId(removed.Mapping) == null && removed.Mapping.ResolveTargetConnectedSystemAttributeId() != null))
        {
            var exportSummary = await GetSyncRuleMappingContributedValuesSummaryAsync(removedMapping);
            if (exportSummary.TotalValues == 0)
                continue;

            if (choice.KeepContributedValues)
                keepMessages.Add(ActivityMessage.Create(nameof(ActivityMessages.ExportValuesKeptForFlow),
                    $"'{removedMapping.TargetConnectedSystemAttribute?.Name}'", exportSummary.TotalValues, exportSummary.TotalObjects));
            else
                exportRecallAttributeIds.Add(removedMapping.ResolveTargetConnectedSystemAttributeId()!.Value);
        }

        foreach (var (choice, removedMapping) in removedMappings)
        {
            var targetMetaverseAttributeId = GetTargetMetaverseAttributeId(removedMapping);
            if (!choice.KeepContributedValues || !targetMetaverseAttributeId.HasValue)
                continue;

            // Sever BEFORE the rows are deleted by the save, mirroring the direct delete path. #1535 made
            // duplicate targets within a rule impossible, so (rule id, target attribute id) identifies exactly
            // this mapping's contributions.
            var severedAttributeId = targetMetaverseAttributeId.Value;
            var summary = await Application.Repository.Metaverse.GetContributedValuesSummaryAsync(syncRule.Id, severedAttributeId);
            if (summary.TotalValues == 0)
                continue;

            await Application.Repository.Metaverse.SeverContributedValueProvenanceAsync(syncRule.Id, severedAttributeId);
            var attributeName = removedMapping.TargetMetaverseAttribute?.Name ?? $"attribute {severedAttributeId}";
            keepMessages.Add(ActivityMessage.Create(nameof(ActivityMessages.ContributedValuesKeptForFlow), attributeName, summary.TotalValues, summary.TotalObjects));
            Log.Information(
                "ApplyStagedMappingRemovalChoicesAsync: keep chosen for staged removal of mapping {MappingId} (Synchronisation Rule {SyncRuleId}, " +
                "Metaverse attribute {AttributeId}); severed provenance on {ValueCount} value(s) across {ObjectCount} Metaverse Object(s).",
                choice.MappingId, syncRule.Id, severedAttributeId, summary.TotalValues, summary.TotalObjects);
        }

        return (keepMessages, exportRecallAttributeIds);
    }

    /// <summary>
    /// Captures, before a whole-rule save, which Metaverse attribute each of the rule's import mappings targets in
    /// the database, and resets any retargeted mapping to the safe-addition sentinel (#1199).
    /// <para>
    /// The portal never calls the granular create/delete mapping methods: its Attribute Flow editor mutates
    /// <see cref="SyncRule.AttributeFlowRules"/> in memory and saves the whole rule, so without this the
    /// safe-addition default and the dense-list invariant applied only to API callers.
    /// </para>
    /// <para>
    /// The sentinel reset is the subtle half. Retargeting moves a mapping between two attributes' priority lists,
    /// and priority numbers are only meaningful within one list: a mapping sitting at priority 1 for its old
    /// attribute would be renumbered straight to the top of its new attribute's list and silently start winning
    /// resolution there. Resetting it makes it arrive last, like any other newly-added contribution. It happens
    /// before the write so the new value rides the same SaveChanges rather than costing a second one.
    /// </para>
    /// </summary>
    /// <param name="syncRule">The rule about to be saved.</param>
    /// <returns>Target Metaverse attribute id keyed by mapping id, as the database holds it. Empty for an export
    /// rule or a rule being created, neither of which has import priority state to compare against.</returns>
    private async Task<Dictionary<int, int>> CaptureImportPriorityStateBeforeSaveAsync(SyncRule syncRule)
    {
        if (syncRule.Direction != SyncRuleDirection.Import || syncRule.Id == 0)
            return [];

        var previousTargets = await Application.Repository.ConnectedSystems
            .GetImportMappingTargetMetaverseAttributesAsync(syncRule.Id);

        foreach (var mapping in syncRule.AttributeFlowRules
                     .Where(m => GetTargetMetaverseAttributeId(m) is int target &&
                                 previousTargets.TryGetValue(m.Id, out var previous) &&
                                 previous != target))
            mapping.Priority = int.MaxValue;

        return previousTargets;
    }

    /// <summary>
    /// After a whole-rule save, reconciles the priority list of every Metaverse attribute whose contributor set this
    /// save changed (#1199), so adding, removing or retargeting an Attribute Flow in the portal maintains the same
    /// dense 1..N invariant the granular API paths maintain.
    /// <para>
    /// Only genuinely affected attributes are reconciled: an unrelated edit (renaming the rule, changing a scoping
    /// criterion) touches no contributor set and issues no queries at all. An attribute is affected when a mapping
    /// now targets it that did not before, or no longer targets it and did.
    /// </para>
    /// </summary>
    /// <param name="syncRule">The just-saved rule. Its mappings now carry database-assigned ids.</param>
    /// <param name="previousTargets">The pre-save state from <see cref="CaptureImportPriorityStateBeforeSaveAsync"/>.</param>
    /// <returns>Every mapping whose priority was rewritten, across all the reconciled attributes; empty when none was.</returns>
    private async Task<List<SyncRuleMapping>> ReconcileAttributePriorityAfterRuleSaveAsync(SyncRule syncRule, Dictionary<int, int> previousTargets)
    {
        if (syncRule.Direction != SyncRuleDirection.Import)
            return [];

        var currentTargets = syncRule.AttributeFlowRules
            .Where(m => GetTargetMetaverseAttributeId(m).HasValue)
            .ToDictionary(m => m.Id, m => GetTargetMetaverseAttributeId(m)!.Value);

        var affectedAttributeIds = new HashSet<int>();
        var arrivalsByAttribute = new Dictionary<int, HashSet<int>>();

        // Attributes that gained a contribution: a mapping targeting something it did not target before. These are the
        // arrivals, which have to land at the bottom of the attribute's list.
        foreach (var current in currentTargets
                     .Where(c => !previousTargets.TryGetValue(c.Key, out var previous) || previous != c.Value))
        {
            affectedAttributeIds.Add(current.Value);
            if (!arrivalsByAttribute.TryGetValue(current.Value, out var arrivals))
            {
                arrivals = [];
                arrivalsByAttribute[current.Value] = arrivals;
            }

            arrivals.Add(current.Key);
        }

        // Attributes that lost one: a mapping deleted outright, or retargeted away.
        foreach (var previous in previousTargets
                     .Where(p => !currentTargets.TryGetValue(p.Key, out var current) || current != p.Value))
            affectedAttributeIds.Add(previous.Value);

        var renumbered = new List<SyncRuleMapping>();
        foreach (var attributeId in affectedAttributeIds)
            renumbered.AddRange(await ReconcileAttributePriorityAsync(syncRule.MetaverseObjectTypeId, attributeId,
                arrivalsByAttribute.GetValueOrDefault(attributeId)));

        return renumbered;
    }

    /// <summary>
    /// The distinct target Metaverse attribute ids that an import Synchronisation Rule contributes to (#91), used to
    /// re-densify each affected attribute's priority list after the rule (and its mappings) are deleted. Empty for
    /// export rules, which do not participate in attribute priority.
    /// </summary>
    private static List<int> GetContributingImportAttributeIds(SyncRule syncRule) =>
        syncRule.Direction == SyncRuleDirection.Import
            ? syncRule.AttributeFlowRules
                .Where(m => m.TargetMetaverseAttributeId.HasValue)
                .Select(m => m.TargetMetaverseAttributeId!.Value)
                .Distinct()
                .ToList()
            : [];

    /// <summary>
    /// Moves every import mapping of a Synchronisation Rule to the bottom of its target attribute's priority order,
    /// leaving the other contributors in their relative order (#1597). Called when the rule's deletion is queued
    /// behind a contributed-values recall, so the rule leaves the order when the administrator deletes it rather than
    /// when the recall lands. The rule must already be disabled: a disabled rule's mappings take no part in priority
    /// resolution, which is what makes the move change no value. A no-op for export rules.
    /// </summary>
    /// <returns>Every mapping whose priority was rewritten, across all the rule's attributes; empty when none was.</returns>
    private async Task<List<SyncRuleMapping>> PlaceSyncRuleContributionsLastAsync(SyncRule syncRule)
    {
        if (syncRule.Direction != SyncRuleDirection.Import)
            return [];

        var mappingIdsByAttribute = syncRule.AttributeFlowRules
            .Where(m => m.TargetMetaverseAttributeId.HasValue)
            .GroupBy(m => m.TargetMetaverseAttributeId!.Value)
            .ToDictionary(g => g.Key, g => (IReadOnlySet<int>)g.Select(m => m.Id).ToHashSet());

        var renumbered = new List<SyncRuleMapping>();
        foreach (var (attributeId, mappingIds) in mappingIdsByAttribute)
            renumbered.AddRange(await ReconcileAttributePriorityAsync(syncRule.MetaverseObjectTypeId, attributeId, mappingIds));

        return renumbered;
    }
    #endregion

    #region Object Matching Rules
    /// <summary>
    /// Gets the target context for an ObjectMatchingRule activity.
    /// Returns Connected System name for Mode A (rules on ConnectedSystemObjectType) or Synchronisation Rule name for Mode B.
    /// </summary>
    /// <summary>
    /// An Object Matching Rule Activity's target: the Object Type it matches, or the generic wording when that is unknown.
    /// </summary>
    private static JimMessage RuleTargetName(ObjectMatchingRule rule) =>
        rule.ConnectedSystemObjectType?.Name is { } objectTypeName
            ? ActivityMessage.Create(nameof(ActivityMessages.TargetRuleFor), objectTypeName)
            : ActivityMessage.Create(nameof(ActivityMessages.TargetRuleForUnknownType));

    private async Task<string?> GetObjectMatchingRuleContextAsync(ObjectMatchingRule rule)
    {
        // Mode B: Rule is on a SyncRule - show the Synchronisation Rule name
        if (rule.SyncRule != null)
            return rule.SyncRule.Name;

        // Mode A: Rule is on a ConnectedSystemObjectType - show the Connected System name
        // First check if navigation property is loaded
        if (rule.ConnectedSystemObjectType?.ConnectedSystem != null)
            return rule.ConnectedSystemObjectType.ConnectedSystem.Name;

        // Navigation property not loaded - fetch the Connected System (Core: only .Name is read).
        if (rule.ConnectedSystemObjectType != null)
        {
            var connectedSystem = await GetConnectedSystemCoreAsync(rule.ConnectedSystemObjectType.ConnectedSystemId);
            return connectedSystem?.Name;
        }

        if (rule.ConnectedSystemObjectTypeId.HasValue)
        {
            var objectType = await Application.Repository.ConnectedSystems.GetObjectTypeAsync(rule.ConnectedSystemObjectTypeId.Value);
            if (objectType != null)
            {
                var connectedSystem = await GetConnectedSystemCoreAsync(objectType.ConnectedSystemId);
                return connectedSystem?.Name;
            }
        }

        return null;
    }

    /// <summary>
    /// Refuses an Object Matching Rule that could never match anything, before it is stored.
    /// </summary>
    /// <remarks>
    /// <see cref="ObjectMatchingRule.IsValid"/> described what a workable rule looks like and nothing called it,
    /// so the portal was able to store Simple mode rules with no Metaverse Object Type (#1458). The matching engine
    /// skips such a rule and moves to the next one, so a Connected System whose only rules are malformed matches
    /// nothing at all: every account that should have joined an existing identity projects a new one instead, and
    /// nothing reports it. A hard refusal here is what the Synchronisation Integrity rules ask for; the alternative
    /// is discovering the duplicate identities by hand, months later.
    /// </remarks>
    /// <exception cref="InvalidDataException">The rule cannot work, with the reason.</exception>
    /// <summary>
    /// Removes a Synchronisation Rule's own Object Matching Rules so the rows are deleted, never orphaned.
    /// </summary>
    /// <remarks>
    /// A plain <c>ObjectMatchingRules.Clear()</c> is not enough: both owner foreign keys on an Object Matching
    /// Rule are optional, and EF Core answers a severed optional relationship by nulling the foreign key rather
    /// than deleting the row. The parentless rule is then invisible to every scope the engine or the portal
    /// reads, and its sources' references to Connected System attributes block the owning Connected System's
    /// deletion outright (#1589). Rules not yet persisted have no row to delete and are simply dropped from the
    /// collection.
    /// </remarks>
    private async Task RemoveSyncRuleObjectMatchingRulesAsync(SyncRule syncRule)
    {
        foreach (var rule in syncRule.ObjectMatchingRules.Where(r => r.Id > 0).ToList())
            await Application.Repository.ConnectedSystems.DeleteObjectMatchingRuleAsync(rule);
        syncRule.ObjectMatchingRules.Clear();
    }

    /// <summary>
    /// Clears an export Synchronisation Rule's own Object Matching Rules when the Connected System is in simple
    /// matching mode, where the engine consults the Connected System Object Type's rules and these would be
    /// silently inert. In advanced mode they are what export matching reads, so they are left alone (#1589).
    /// </summary>
    private async Task ClearInertExportMatchingRulesAsync(SyncRule syncRule)
    {
        if (syncRule.ObjectMatchingRules.Count == 0 || syncRule.ConnectedSystemId <= 0)
            return;

        // Core: only ObjectMatchingRuleMode (a scalar on the entity) is read below.
        var connectedSystem = syncRule.ConnectedSystem ??
            await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(syncRule.ConnectedSystemId);

        if (connectedSystem?.ObjectMatchingRuleMode != ObjectMatchingRuleMode.ConnectedSystem)
            return;

        Log.Warning("CreateOrUpdateSyncRuleAsync: Clearing {Count} matching rules from export Synchronisation Rule {Id} " +
            "because Connected System {CsId} is in Simple Mode",
            syncRule.ObjectMatchingRules.Count, syncRule.Id, syncRule.ConnectedSystemId);
        await RemoveSyncRuleObjectMatchingRulesAsync(syncRule);
    }

    /// <summary>
    /// Refuses an Object Matching Rule that could never match anything: one of the wrong shape (#1458), or one whose
    /// source and Metaverse attribute cannot be compared, or whose expression could never be worked out (#2052).
    /// </summary>
    /// <exception cref="InvalidDataException">The rule is unworkable, with the reason.</exception>
    private async Task EnsureObjectMatchingRuleIsWorkableAsync(ObjectMatchingRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        var invalidity = rule.DescribeInvalidity();
        if (invalidity != null)
            throw new InvalidDataException(invalidity);

        var objectType = await ResolveObjectMatchingRuleObjectTypeAsync(rule);
        var problem = await DescribeObjectMatchingRuleComparisonProblemAsync(rule, objectType);
        if (problem != null)
            throw new InvalidDataException(problem);
    }

    /// <summary>
    /// Refuses a Synchronisation Rule whose own Object Matching Rules include one that could never match anything,
    /// naming the rule by the position the portal shows it in.
    /// </summary>
    /// <exception cref="ArgumentException">One of the rules is unworkable, with which one and why.</exception>
    private async Task EnsureSyncRuleObjectMatchingRulesAreWorkableAsync(SyncRule syncRule)
    {
        if (syncRule.ObjectMatchingRules.Count == 0)
            return;

        var objectType = await GetObjectTypeWithAttributesAsync(syncRule.ConnectedSystemObjectType, syncRule.ConnectedSystemObjectTypeId);
        foreach (var rule in syncRule.ObjectMatchingRules.OrderBy(r => r.Order))
        {
            // The rule's owner is this Synchronisation Rule, which a rule being added in the portal does not point
            // back to yet, so only what it compares is checked.
            var problem = rule.DescribeComparisonInvalidity() ?? await DescribeObjectMatchingRuleComparisonProblemAsync(rule, objectType);
            if (problem != null)
                throw new ArgumentException($"Object Matching Rule {rule.Order + 1}: {problem}");
        }
    }

    /// <summary>
    /// Why what <paramref name="rule"/> compares could never be worked out for objects of
    /// <paramref name="objectType"/>, or null when it can. Reads the Metaverse attribute from the store when the
    /// caller supplied only its id.
    /// </summary>
    private async Task<string?> DescribeObjectMatchingRuleComparisonProblemAsync(ObjectMatchingRule rule, ConnectedSystemObjectType? objectType)
    {
        if (objectType == null)
            return "The Connected System Object Type this Object Matching Rule reads could not be found, so what it compares cannot be checked.";

        var target = rule.TargetMetaverseAttribute;
        if (target == null && rule.TargetMetaverseAttributeId is { } targetId)
        {
            target = await Application.Repository.Metaverse.GetMetaverseAttributeAsync(targetId);
            if (target == null)
                return $"The Metaverse Attribute with id {targetId} does not exist.";
        }

        // DescribeComparisonInvalidity has already refused a rule naming no Metaverse attribute at all.
        return target == null ? null : _objectMatchingRuleValidator.DescribeProblem(rule, objectType, target);
    }

    /// <summary>
    /// The Connected System Object Type an Object Matching Rule reads, with its attributes: the type it belongs to in
    /// simple mode, or its Synchronisation Rule's type in advanced mode.
    /// </summary>
    private async Task<ConnectedSystemObjectType?> ResolveObjectMatchingRuleObjectTypeAsync(ObjectMatchingRule rule)
    {
        if (rule.ConnectedSystemObjectType != null || rule.ConnectedSystemObjectTypeId.HasValue)
            return await GetObjectTypeWithAttributesAsync(rule.ConnectedSystemObjectType, rule.ConnectedSystemObjectTypeId);

        var syncRule = rule.SyncRule;
        if (syncRule == null && rule.SyncRuleId is { } syncRuleId)
            syncRule = await GetSyncRuleAsync(syncRuleId);

        return syncRule == null
            ? null
            : await GetObjectTypeWithAttributesAsync(syncRule.ConnectedSystemObjectType, syncRule.ConnectedSystemObjectTypeId);
    }

    /// <summary>
    /// <paramref name="loaded"/> when it carries its attributes, otherwise the persisted type. Loaders differ on
    /// whether they include an Object Type's attributes (<c>GetObjectMatchingRuleAsync</c> does not), and a type
    /// whose attributes were never fetched must not read as one that has none.
    /// </summary>
    private async Task<ConnectedSystemObjectType?> GetObjectTypeWithAttributesAsync(ConnectedSystemObjectType? loaded, int? id)
    {
        if (loaded is { Attributes.Count: > 0 })
            return loaded;

        var objectTypeId = id is int knownId && knownId > 0 ? knownId : loaded?.Id ?? 0;
        return objectTypeId > 0
            ? await Application.Repository.ConnectedSystems.GetObjectTypeAsync(objectTypeId)
            : null;
    }

    /// <summary>
    /// Refuses a new Object Matching Rule whose scope the Connected System's matching mode would never consult.
    /// </summary>
    /// <remarks>
    /// The engine only reads the scope the mode names (type-scoped rules in simple mode, Synchronisation Rule
    /// scoped rules in advanced mode), so a rule of the other scope is silently inert: synchronisation joins
    /// nothing and nothing reports why (#1569). Creation is the only guarded operation: mode switches deliberately
    /// retain rules of the outgoing scope so a later switch back restores them, and those retained rules must stay
    /// editable and deletable.
    /// </remarks>
    /// <exception cref="InvalidDataException">The rule's scope and the system's mode disagree, with the remedy.</exception>
    private async Task EnsureObjectMatchingRuleScopeMatchesModeAsync(ObjectMatchingRule rule)
    {
        var connectedSystem = await ResolveObjectMatchingRuleConnectedSystemAsync(rule);

        // An unresolvable owner means the referenced parent does not exist; storage fails on the foreign key
        // regardless, so there is no mode to disagree with here.
        if (connectedSystem == null)
            return;

        var mismatch = ObjectMatchingRule.DescribeScopeMismatch(
            connectedSystem.ObjectMatchingRuleMode,
            ruleIsSyncRuleScoped: rule.SyncRuleId.HasValue || rule.SyncRule != null,
            connectedSystem.Name);
        if (mismatch != null)
            throw new InvalidDataException(mismatch);
    }

    /// <summary>
    /// Resolves the Connected System that owns an Object Matching Rule, preferring loaded navigations and falling
    /// back to repository lookups, whichever parent (Synchronisation Rule or Connected System Object Type) the
    /// rule carries.
    /// </summary>
    private async Task<ConnectedSystem?> ResolveObjectMatchingRuleConnectedSystemAsync(ObjectMatchingRule rule)
    {
        if (rule.SyncRule?.ConnectedSystem != null)
            return rule.SyncRule.ConnectedSystem;

        if (rule.SyncRule != null)
            return await GetConnectedSystemCoreAsync(rule.SyncRule.ConnectedSystemId);

        if (rule.SyncRuleId.HasValue)
        {
            var syncRule = await GetSyncRuleAsync(rule.SyncRuleId.Value);
            if (syncRule != null)
                return syncRule.ConnectedSystem ?? await GetConnectedSystemCoreAsync(syncRule.ConnectedSystemId);
        }

        if (rule.ConnectedSystemObjectType?.ConnectedSystem != null)
            return rule.ConnectedSystemObjectType.ConnectedSystem;

        if (rule.ConnectedSystemObjectType != null)
            return await GetConnectedSystemCoreAsync(rule.ConnectedSystemObjectType.ConnectedSystemId);

        if (rule.ConnectedSystemObjectTypeId.HasValue)
        {
            var objectType = await Application.Repository.ConnectedSystems.GetObjectTypeAsync(rule.ConnectedSystemObjectTypeId.Value);
            if (objectType != null)
                return await GetConnectedSystemCoreAsync(objectType.ConnectedSystemId);
        }

        return null;
    }

    /// <summary>
    /// Creates a new Object Matching Rule for a Connected System Object Type.
    /// </summary>
    public async Task CreateObjectMatchingRuleAsync(ObjectMatchingRule rule, MetaverseObject? initiatedBy)
    {
        await EnsureObjectMatchingRuleIsWorkableAsync(rule);
        await EnsureObjectMatchingRuleScopeMatchesModeAsync(rule);

        var activity = new Activity
        {
            TargetNameDetail = RuleTargetName(rule),
            TargetContext = await GetObjectMatchingRuleContextAsync(rule),
            TargetType = ActivityTargetType.ObjectMatchingRule,
            TargetOperationType = ActivityTargetOperationType.Create
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);
        AuditHelper.SetCreated(rule, initiatedBy);
        await Application.Repository.ConnectedSystems.CreateObjectMatchingRuleAsync(rule);
        await CaptureObjectMatchingRuleConfigurationChangeAsync(activity, rule);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Creates a new Object Matching Rule (initiated by API key).
    /// </summary>
    public async Task CreateObjectMatchingRuleAsync(ObjectMatchingRule rule, ApiKey initiatedByApiKey)
    {
        await EnsureObjectMatchingRuleIsWorkableAsync(rule);
        await EnsureObjectMatchingRuleScopeMatchesModeAsync(rule);

        var activity = new Activity
        {
            TargetNameDetail = RuleTargetName(rule),
            TargetContext = await GetObjectMatchingRuleContextAsync(rule),
            TargetType = ActivityTargetType.ObjectMatchingRule,
            TargetOperationType = ActivityTargetOperationType.Create
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
        AuditHelper.SetCreated(rule, initiatedByApiKey);
        await Application.Repository.ConnectedSystems.CreateObjectMatchingRuleAsync(rule);
        await CaptureObjectMatchingRuleConfigurationChangeAsync(activity, rule);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Updates an existing Object Matching Rule.
    /// </summary>
    public async Task UpdateObjectMatchingRuleAsync(ObjectMatchingRule rule, MetaverseObject? initiatedBy, ConfigurationTestGateOptions? configurationTestGate = null)
    {
        await EnsureObjectMatchingRuleIsWorkableAsync(rule);
        var configurationTestGateOutcome = await GateObjectMatchingRuleSaveAsync(rule, configurationTestGate);

        var activity = new Activity
        {
            TargetNameDetail = RuleTargetName(rule),
            TargetContext = await GetObjectMatchingRuleContextAsync(rule),
            TargetType = ActivityTargetType.ObjectMatchingRule,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConfigurationTestGateNote = configurationTestGateOutcome.Note
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);
        AuditHelper.SetUpdated(rule, initiatedBy);
        await Application.Repository.ConnectedSystems.UpdateObjectMatchingRuleAsync(rule);
        await Application.ConfigurationTests.ApplyAcceptedResultsAsync(configurationTestGateOutcome, initiatedBy, null);
        await CaptureObjectMatchingRuleConfigurationChangeAsync(activity, rule);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Updates an existing Object Matching Rule (initiated by API key).
    /// </summary>
    public async Task UpdateObjectMatchingRuleAsync(ObjectMatchingRule rule, ApiKey initiatedByApiKey, ConfigurationTestGateOptions? configurationTestGate = null)
    {
        await EnsureObjectMatchingRuleIsWorkableAsync(rule);
        var configurationTestGateOutcome = await GateObjectMatchingRuleSaveAsync(rule, configurationTestGate);

        var activity = new Activity
        {
            TargetNameDetail = RuleTargetName(rule),
            TargetContext = await GetObjectMatchingRuleContextAsync(rule),
            TargetType = ActivityTargetType.ObjectMatchingRule,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConfigurationTestGateNote = configurationTestGateOutcome.Note
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
        AuditHelper.SetUpdated(rule, initiatedByApiKey);
        await Application.Repository.ConnectedSystems.UpdateObjectMatchingRuleAsync(rule);
        await Application.ConfigurationTests.ApplyAcceptedResultsAsync(configurationTestGateOutcome, null, initiatedByApiKey);
        await CaptureObjectMatchingRuleConfigurationChangeAsync(activity, rule);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// The save gate (#2055 Phase 4b) for an Object Matching Rule update: in Synchronisation Rule mode, the rule as
    /// stored against the rule holding this one as the update leaves it; in Simple mode, this rule alone.
    /// </summary>
    private Task<ConfigurationTestGateOutcome> GateObjectMatchingRuleSaveAsync(ObjectMatchingRule rule, ConfigurationTestGateOptions? configurationTestGate) =>
        rule.SyncRuleId is { } syncRuleId
            ? Application.ConfigurationTests.GateSyncRulePartSaveAsync(syncRuleId,
                proposed => ReplaceById(proposed.ObjectMatchingRules, rule, r => r.Id), configurationTestGate)
            : Application.ConfigurationTests.GateSimpleModeMatchingRuleSaveAsync(rule, configurationTestGate);

    /// <summary>Puts <paramref name="replacement"/> in place of the item in <paramref name="items"/> with its id.</summary>
    private static void ReplaceById<T>(List<T> items, T replacement, Func<T, int> id)
    {
        var index = items.FindIndex(item => id(item) == id(replacement));
        if (index >= 0)
            items[index] = replacement;
    }

    /// <summary>
    /// Deletes an Object Matching Rule and its sources.
    /// </summary>
    public async Task DeleteObjectMatchingRuleAsync(ObjectMatchingRule rule, MetaverseObject? initiatedBy)
    {
        var activity = new Activity
        {
            TargetNameDetail = RuleTargetName(rule),
            TargetContext = await GetObjectMatchingRuleContextAsync(rule),
            TargetType = ActivityTargetType.ObjectMatchingRule,
            TargetOperationType = ActivityTargetOperationType.Delete
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);
        await Application.Repository.ConnectedSystems.DeleteObjectMatchingRuleAsync(rule);
        await CaptureObjectMatchingRuleConfigurationChangeAsync(activity, rule);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Deletes an Object Matching Rule and its sources (initiated by API key).
    /// </summary>
    public async Task DeleteObjectMatchingRuleAsync(ObjectMatchingRule rule, ApiKey initiatedByApiKey)
    {
        var activity = new Activity
        {
            TargetNameDetail = RuleTargetName(rule),
            TargetContext = await GetObjectMatchingRuleContextAsync(rule),
            TargetType = ActivityTargetType.ObjectMatchingRule,
            TargetOperationType = ActivityTargetOperationType.Delete
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedByApiKey);
        await Application.Repository.ConnectedSystems.DeleteObjectMatchingRuleAsync(rule);
        await CaptureObjectMatchingRuleConfigurationChangeAsync(activity, rule);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    /// <summary>
    /// Gets an Object Matching Rule by ID.
    /// </summary>
    public async Task<ObjectMatchingRule?> GetObjectMatchingRuleAsync(int id)
    {
        return await Application.Repository.ConnectedSystems.GetObjectMatchingRuleAsync(id);
    }
    #endregion

    #region Helpers
    /// <summary>
    /// Builds a full error message including all inner exceptions.
    /// </summary>
    private static string GetFullExceptionMessage(Exception ex)
    {
        var messages = new List<string>();
        var current = ex;

        while (current != null)
        {
            messages.Add(current.Message);
            current = current.InnerException;
        }

        return string.Join(" --> ", messages);
    }
    #endregion
}
