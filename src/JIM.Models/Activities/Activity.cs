// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using JIM.Models.Localisation;
using JIM.Models.Staging;
namespace JIM.Models.Activities;

/// <summary>
/// Enables all activities being performed in JIM, whether user or system initiated to be tracked and logged.
/// This enables areas of JIM to filter the activities view to the relevant objects, i.e. to view all sync runs being
/// run or about to be run, then the relevant page can filter for
/// those activities, and the same for say Metaverse Object updates to see when a group membership was updated, or a
/// user created, or Synchronisation Rules changed, etc.
/// </summary>
public class Activity
{
    /// <summary>
    /// The <see cref="TargetName"/> prefix used by Attribute Flow mapping activities (which carry
    /// <see cref="ActivityTargetType.SynchronisationRule"/> as a mapping has no target type of its own). Shared so the UI can
    /// recognise a mapping activity and deep-link its target to the rule's Attribute Flow tab.
    /// </summary>
    public const string SyncRuleMappingTargetNamePrefix = "Mapping to ";

    /// <summary>
    /// The <see cref="TargetName"/> prefix used by configuration test case activities (#2055), which carry the target
    /// type of what owns the case (a Synchronisation Rule, or a Connected System for a Simple mode Object Matching
    /// Rule): a test case has no target type of its own. Followed by the case's name, never its values.
    /// </summary>
    public const string ConfigurationTestCaseTargetNamePrefix = "Test case ";

    public Guid Id { get; set; }

    /// <summary>
    /// If this activity was created by another, i.e. a workflow in response to a user action, then it'll be
    /// referenced here.
    /// </summary>
    public Guid? ParentActivityId { get; set; }

    /// <summary>
    /// The Run Profile Execution Item whose work this Activity follows up (#2668): the export that provisioned an
    /// account, for the Activity recording that account's Initial Password queued for delivery. An Activity has at most
    /// one parent, this or <see cref="ParentActivityId"/>, and one with either is a child, never listed at the top level.
    ///
    /// A plain column rather than a foreign key, matching <see cref="ParentActivityId"/>. Password Activities are kept
    /// longer than the export run whose items they follow, so the link routinely outlives its item; keeping the raw id
    /// preserves "this followed an export" once the item itself has gone, rather than nulling it or blocking retention.
    /// </summary>
    public Guid? ParentRunProfileExecutionItemId { get; set; }

    /// <summary>
    /// When this Activity applied a configuration change that was previewed first, the preview's Activity. Null
    /// means the change was applied without a preview, which is a legitimate choice and is recorded as such: an
    /// auditor asking "did anyone look at what this would do before doing it?" gets an answer either way, and a
    /// null that meant "unknown" would answer nothing.
    ///
    /// A plain column rather than a foreign key, matching <see cref="ParentActivityId"/>. A preview ages out under
    /// retention long before the change it informed does, and a foreign key would either block that cleanup or null
    /// this link; keeping the raw id preserves "this was previewed" even once the preview's own rows have gone.
    /// </summary>
    public Guid? PreviewActivityId { get; set; }

    /// <summary>
    /// When the preview in <see cref="PreviewActivityId"/> had been overtaken by the time this change was made: the
    /// latest run or configuration change recorded after the preview started that could change its answer (#2022).
    /// Null when the preview was current, or when no preview is cited. A change may go ahead on an out-of-date preview,
    /// and is recorded as having done so; dropping the link instead would say no preview was read, which is untrue.
    /// </summary>
    public DateTime? PreviewOvertakenAt { get; set; }

    /// <summary>
    /// What had overtaken the preview in <see cref="PreviewActivityId"/> by the time this change was made, as a
    /// clause ("Run Profile 'Delta Import' ran on Connected System 'HR Import'"). Snapshotted rather than linked,
    /// because retention removes the Activity it describes long before this one (#2022). Null when
    /// <see cref="PreviewOvertakenAt"/> is.
    /// </summary>
    public string? PreviewOvertakenBy { get; set; }

    /// <summary>
    /// The name of whoever paused synchronisation, when this run was started while it was paused (#1619); null otherwise,
    /// so a non-null value is exactly "started while paused". Recorded on the Activity itself because an Activity's message
    /// is the Worker's progress line and is cleared when the run ends.
    /// </summary>
    public string? StartedWhilePausedBy { get; set; }

    /// <summary>
    /// The pause's reason at the moment this run was started while synchronisation was paused (#1619); null otherwise.
    /// </summary>
    public string? StartedWhilePausedReason { get; set; }

    /// <summary>
    /// The id of the pause Activity in force when this run was started while synchronisation was paused (#1619); null
    /// otherwise. A plain column rather than a foreign key, like <see cref="PreviewActivityId"/>, so retention can remove
    /// the pause Activity without touching this one.
    /// </summary>
    public Guid? StartedWhilePausedActivityId { get; set; }

    public DateTime Created { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Activities that are not executed in real-time, such as those initiated by JIM.Service processing a queue to get
    /// to a task for the activity will have an Executed time.
    /// noticeably later than the created time for the Activity. This enables you to see what the overall,
    /// user-experienced activity completion time is,
    /// and the actual system execution time.
    /// </summary>
    public DateTime Executed { get; set; }

    // -----------------------------------------------------------------------------------------------------------------
    // Initiator tracking - all activities MUST be attributed to a security principal for audit compliance
    // Uses the standard triad pattern (Type + Id + Name) to survive principal deletion.
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The type of security principal that initiated this activity.
    /// </summary>
    public ActivityInitiatorType InitiatedByType { get; set; } = ActivityInitiatorType.NotSet;

    /// <summary>
    /// The unique identifier of the security principal (MetaverseObject or ApiKey) that initiated this activity.
    /// Retained even if the principal is deleted to support audit investigations.
    /// </summary>
    public Guid? InitiatedById { get; set; }

    /// <summary>
    /// The display name of the security principal at the time of the activity.
    /// Retained even if the principal is deleted to maintain audit trail readability.
    /// </summary>
    public string? InitiatedByName { get; set; }

    public string? ErrorMessage { get; set; }

    /// <summary>
    /// The error as a <see cref="JimMessage"/>, stored as JSON so the portal can show it in the reader's language
    /// (#3039); null for an error recorded as English only. Set it through <see cref="ErrorMessageDetail"/>.
    /// </summary>
    public string? ErrorMessageDetailJson { get; set; }

    /// <summary>
    /// The error as a message. Setting it also sets <see cref="ErrorMessage"/> to its British English, which the REST
    /// API and logs keep reading.
    /// </summary>
    [NotMapped]
    public JimMessage? ErrorMessageDetail
    {
        get => MessageJson.Deserialise(ErrorMessageDetailJson);
        set
        {
            ErrorMessageDetailJson = MessageJson.Serialise(value);
            ErrorMessage = value?.ToEnglish();
        }
    }

    public string? ErrorStackTrace { get; set; }

    /// <summary>
    /// Structured detail about the failure, as JSON, for failures where there is something specific worth showing an
    /// administrator beyond the message. Populated today by LDAPS certificate rejections, which record the certificate
    /// the directory server presented so the portal can show it and name what to do about it.
    /// </summary>
    /// <remarks>
    /// Deliberately open-ended: the shape is owned by whatever produced the failure, and the portal renders what it
    /// recognises. Never holds secrets; a certificate is public by definition.
    /// </remarks>
    public string? ErrorDetail { get; set; }

    /// <summary>
    /// Connector-level warning message describing a non-fatal operational note about the activity.
    /// For example, when a delta import falls back to a full import because the watermark was unavailable.
    /// This is displayed on the activity detail page and causes the activity to complete with warning status.
    /// Unlike ErrorMessage, this does not indicate a failure — the activity still succeeded, just with caveats.
    /// </summary>
    public string? WarningMessage { get; set; }

    /// <summary>
    /// The warning as a <see cref="JimMessage"/> (#3039); null for one recorded as English only. Set it through
    /// <see cref="WarningMessageDetail"/>.
    /// </summary>
    public string? WarningMessageDetailJson { get; set; }

    /// <summary>The warning as a message; setting it also sets <see cref="WarningMessage"/> to its British English.</summary>
    [NotMapped]
    public JimMessage? WarningMessageDetail
    {
        get => MessageJson.Deserialise(WarningMessageDetailJson);
        set
        {
            WarningMessageDetailJson = MessageJson.Serialise(value);
            WarningMessage = value?.ToEnglish();
        }
    }

    /// <summary>
    /// When the activity is complete, a value for how long the activity took to complete should be stored here.
    /// This may be a noticeably smaller value than the total activity time, as some activities take a while before
    /// they are executed, i.e. those processed by JIM.Service which
    /// employs a queue and may take time to get round to executing the task the activity is for.
    /// </summary>
    public TimeSpan? ExecutionTime { get; set; }

    /// <summary>
    /// How long did this activity take to complete from start to finish?
    /// </summary>
    public TimeSpan? TotalActivityTime { get; set; }

    public ActivityStatus Status { get; set; } = ActivityStatus.NotSet;

    /// <summary>
    /// Enables the user to be kept abreast of what is going on as part of this Activity.
    /// </summary>
    public string? Message { get; set; }

    /// <summary>
    /// The progress narration as a <see cref="JimMessage"/> (#3039); null for one recorded as English only. Set it
    /// through <see cref="MessageDetail"/>.
    /// </summary>
    public string? MessageDetailJson { get; set; }

    /// <summary>The narration as a message; setting it also sets <see cref="Message"/> to its British English.</summary>
    [NotMapped]
    public JimMessage? MessageDetail
    {
        get => MessageJson.Deserialise(MessageDetailJson);
        set
        {
            MessageDetailJson = MessageJson.Serialise(value);
            Message = value?.ToEnglish();
        }
    }

    public ActivityTargetType TargetType { get; init; } = ActivityTargetType.NotSet;

    public ActivityTargetOperationType TargetOperationType { get; set; }

    /// <summary>
    /// The name of the target object. The name is copied here from the object to enable it make identifying it easier
    /// if/when the target object is deleted and cannot be referenced
    /// any more. The value is not kept up to date with the target object, it's just a point in time copy.
    /// Note: Not all objects will have to support a name, so it's optional.
    /// </summary>
    public string? TargetName { get; set; }

    /// <summary>
    /// <see cref="TargetName"/> as a message, as JSON, where the name is wording JIM writes itself ("Factory reset",
    /// "Rule for User") rather than a name someone gave (#3030). Null for a name that is data, and for an Activity
    /// recorded before target names were stored this way.
    /// </summary>
    public string? TargetNameDetailJson { get; set; }

    /// <summary>The target name as a message; setting it also sets <see cref="TargetName"/> to its British English.</summary>
    [NotMapped]
    public JimMessage? TargetNameDetail
    {
        get => MessageJson.Deserialise(TargetNameDetailJson);
        set
        {
            TargetNameDetailJson = MessageJson.Serialise(value);
            TargetName = value?.ToEnglish();
        }
    }

    /// <summary>
    /// Additional context for the target, providing hierarchical information such as the parent entity name.
    /// For example, for a ConnectedSystemRunProfile activity, this would contain the Connected System name.
    /// For a SyncRule activity, this would contain the Connected System name.
    /// For an ObjectMatchingRule activity, this would contain the Synchronisation Rule name.
    /// This is a point-in-time copy, not kept in sync with the referenced entity.
    /// </summary>
    public string? TargetContext { get; set; }

    /// <summary>
    /// Gets a formatted display name combining TargetContext and TargetName.
    /// Returns "Context → Name" if both are present, otherwise just the name, or "(no name)" if neither.
    /// </summary>
    [NotMapped]
    public string DisplayName
    {
        get
        {
            var name = !string.IsNullOrEmpty(TargetName) ? TargetName : "(no name)";
            return !string.IsNullOrEmpty(TargetContext) ? $"{TargetContext} → {name}" : name;
        }
    }

    /// <summary>
    /// Used to calculate a progress bar.
    /// </summary>
    public int ObjectsToProcess { get; set; }

    /// <summary>
    /// Used to calculate a progress bar.
    /// </summary>
    public int ObjectsProcessed { get; set; }

    // -----------------------------------------------------------------------------------------------------------------
    // granular summary stats for Run Profile executions (for list view display)
    // populated when activity completes by CalculateActivitySummaryStats() in Worker.cs
    // -----------------------------------------------------------------------------------------------------------------

    #region Import Stats
    /// <summary>Count of new CSOs added to the connector space during import.</summary>
    public int TotalAdded { get; set; }

    /// <summary>Count of existing CSOs updated during import.</summary>
    public int TotalUpdated { get; set; }

    /// <summary>Count of CSOs marked as deleted (source system deletion detected).</summary>
    public int TotalDeleted { get; set; }
    #endregion

    #region Sync Stats
    /// <summary>Count of new MVOs created via projection.</summary>
    public int TotalProjected { get; set; }

    /// <summary>Count of CSOs joined to existing MVOs.</summary>
    public int TotalJoined { get; set; }

    /// <summary>
    /// Count of Attribute Flow operations. Includes both standalone Attribute Flows
    /// (to already-joined CSOs) and absorbed flows that occurred alongside joins, projections,
    /// or disconnections (tracked via RPEI.AttributeFlowCount).
    /// </summary>
    public int TotalAttributeFlows { get; set; }

    /// <summary>Count of CSOs disconnected from MVOs.</summary>
    public int TotalDisconnected { get; set; }

    /// <summary>Count of CSOs disconnected because they fell out of scope of import Synchronisation Rule scoping criteria.</summary>
    public int TotalDisconnectedOutOfScope { get; set; }

    /// <summary>Count of CSOs that fell out of scope but remained joined (InboundOutOfScopeAction = RemainJoined).</summary>
    public int TotalOutOfScopeRetainJoin { get; set; }

    /// <summary>Count of CSOs where drift was detected and corrective Pending Exports were created.</summary>
    public int TotalDriftCorrections { get; set; }

    /// <summary>Count of CSOs provisioned to target Connected Systems during sync.</summary>
    public int TotalProvisioned { get; set; }
    #endregion

    #region Export Stats
    /// <summary>Count of objects exported to target systems (includes both initial creation and subsequent updates).</summary>
    public int TotalExported { get; set; }

    /// <summary>Count of objects deprovisioned from target systems.</summary>
    public int TotalDeprovisioned { get; set; }
    #endregion

    #region Direct Creation Stats
    /// <summary>Count of MVOs created directly (data generation, admin UI) rather than via projection/sync.</summary>
    public int TotalCreated { get; set; }
    #endregion

    #region Pending Export Stats
    /// <summary>Count of Pending Exports staged for the next export run (surfaced during sync).</summary>
    public int TotalPendingExports { get; set; }
    #endregion

    #region Shared Stats
    /// <summary>Count of RPEIs with errors. Populated when activity completes.</summary>
    public int TotalErrors { get; set; }
    #endregion

    // -----------------------------------------------------------------------------------------------------------------
    // Pending Export reconciliation stats (for confirming imports)
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Count of Pending Exports that were fully confirmed and deleted during a confirming import.
    /// The exported attribute values matched the imported values.
    /// </summary>
    public int PendingExportsConfirmed { get; set; }

    /// <summary>
    /// True once this Activity's Run Profile execution stat counters (<see cref="ActivityStatCounter"/>)
    /// have been finalised: recomputed exactly from the persisted Run Profile Execution Items at
    /// completion (or lazily on first stats read for Activities predating the counter table) and
    /// stored as the authoritative values. While false and in progress, the counters are advisory
    /// incremental values maintained by the persistence paths.
    /// </summary>
    public bool RunProfileExecutionStatsFinalised { get; set; }

    // -----------------------------------------------------------------------------------------------------------------
    // import watermarks (for import Run Profile executions)
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// For an import, the watermark the Connector started from: what the previous import recorded for this one to read
    /// changes after. Null when there was none, for example before a Connected System's first import.
    /// </summary>
    /// <remarks>
    /// The Connected System's persisted connector data as the run read it, in whatever form its Connector keeps it.
    /// Recorded for every Connector, so any Delta Import can be diagnosed by what it read from and to; the SCIM 2.0
    /// Service Provider also reads its journal range from the pair (D17 in SCIM_SERVER_DESIGN.md).
    /// </remarks>
    public string? ImportWatermarkFrom { get; set; }

    /// <summary>
    /// For an import, the watermark it reached, which the next import starts from; the same as
    /// <see cref="ImportWatermarkFrom"/> when nothing had changed. Null when the run recorded none: it failed or was
    /// cancelled before staging everything it read, it withheld detected deletions, or its Connector keeps no watermark.
    /// </summary>
    public string? ImportWatermarkTo { get; set; }

    /// <summary>
    /// For an import of a Connected System whose Connector keeps a watermark per Partition, each Partition the import
    /// read with the watermark it started from, null for a Partition that had none. Null for an import whose Connector
    /// keeps no Partition watermarks.
    /// </summary>
    /// <remarks>
    /// #2715. Stored as JSON on the Activity rather than in a child table: an Activity is an append-only audit record,
    /// kept after its Connected System is deleted, and needs no foreign key to a Partition that may go.
    /// </remarks>
    public List<ImportPartitionWatermark>? ImportPartitionWatermarksFrom { get; set; }

    /// <summary>
    /// For an import of a Connected System whose Connector keeps a watermark per Partition, the Partition watermarks the
    /// import recorded, which the next import of each Partition starts from; a null value is a watermark the import
    /// cleared. A Partition left out kept the watermark it had. Null when the import recorded none: it failed or was
    /// cancelled before staging everything it read, it withheld deletions, or its Connector returned none.
    /// </summary>
    /// <remarks>#2715. Stored as JSON, for the reasons on <see cref="ImportPartitionWatermarksFrom"/>.</remarks>
    public List<ImportPartitionWatermark>? ImportPartitionWatermarksTo { get; set; }

    // -----------------------------------------------------------------------------------------------------------------
    // security audit event fields (for Authentication activities: interactive sign-in, API key and SSO access token)
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The client IP address the request originated from, populated for Authentication activities (and harmless to
    /// leave null elsewhere). Truthful behind a reverse proxy only once ForwardedHeaders middleware is configured to
    /// rewrite <c>HttpContext.Connection.RemoteIpAddress</c>. Stored normalised: an IPv4 client on Kestrel's
    /// dual-stack socket arrives as an IPv4-mapped IPv6 address (<c>::ffff:a.b.c.d</c>) and is unmapped to the plain
    /// IPv4 form before recording (<c>IpAddressExtensions.ToNormalisedString</c> in JIM.Web). An IP address is
    /// personal data; retention is governed
    /// by <see cref="JIM.Models.Core.Constants.SettingKeys.SecurityEventRetentionPeriod"/> for this target type.
    /// </summary>
    [MaxLength(45)]
    public string? ClientIpAddress { get; set; }

    /// <summary>
    /// The <c>jim_ak_XXXX</c> prefix of the API key involved in an authentication event. Never the full key or its
    /// hash. Null for interactive sign-in events. For aggregated failure rows, a null (unknown) prefix is normalised
    /// to an empty string so the aggregation-window unique index dedupes consistently (Postgres unique indexes treat
    /// NULLs as distinct from one another, which would otherwise defeat the aggregation upsert for every failure with
    /// no key: SSO access token failures, interactive sign-in failures, and the API key "Authentication error" path).
    /// </summary>
    [MaxLength(16)]
    public string? ApiKeyPrefix { get; set; }

    /// <summary>
    /// The reason an authentication attempt failed (e.g. "API key not found", "API key is disabled", "API key has
    /// expired", "Authentication error", or a short sanitised OIDC failure category). Null for successful sign-in
    /// events.
    /// </summary>
    [MaxLength(200)]
    public string? SecurityEventReason { get; set; }

    /// <summary>
    /// For aggregated failed-authentication Activities: the floor of the 15-minute UTC window this row aggregates.
    /// Null for non-aggregated Authentication activities (e.g. sign-in success) and all other target types. Part of
    /// the partial unique index that makes the aggregation upsert race-safe.
    /// </summary>
    public DateTime? AggregationWindowStart { get; set; }

    /// <summary>
    /// For aggregated failed-authentication Activities: the timestamp of the first attempt recorded in this window.
    /// Fixed at creation; never updated by subsequent increments.
    /// </summary>
    public DateTime? FirstSeen { get; set; }

    /// <summary>
    /// For aggregated failed-authentication Activities: the timestamp of the most recent attempt recorded in this
    /// window. Advances on every increment.
    /// </summary>
    public DateTime? LastSeen { get; set; }

    /// <summary>
    /// For aggregated failed-authentication Activities: the number of failed attempts matching this
    /// (API key prefix, client IP, failure reason, window) combination. Null for non-aggregated activities.
    /// </summary>
    public int? AttemptCount { get; set; }

    // -----------------------------------------------------------------------------------------------------------------
    // context specific properties
    // -----------------------------------------------------------------------------------------------------------------

    public int? ExampleDataTemplateId { get; set; }

    public int? ConnectedSystemId { get; set; }

    /// <summary>
    /// If this activity records an operation against a single Connected System Object (a password set, for
    /// example), that object's id is recorded here alongside <see cref="ConnectedSystemId"/>, which together are
    /// what a deep-link to the object needs. Null for every other activity.
    /// <para>
    /// A plain scalar column with no foreign key or navigation, following the same precedent as the
    /// configuration target columns below: the activity is the audit record and must outlive the object it
    /// describes, including through a connector space clear.
    /// </para>
    /// </summary>
    public Guid? ConnectedSystemObjectId { get; set; }

    public int? SyncRuleId { get; set; }

    /// <summary>
    /// If this activity records a configuration change to a Schedule, the Schedule's id is recorded here. Schedules are
    /// Guid-keyed (unlike the integer-keyed Connected System and Synchronisation Rule), so the configuration-change
    /// version query keys off this column for Schedule history. Null for all other activities.
    /// </summary>
    public Guid? ScheduleId { get; set; }

    public Guid? MetaverseObjectId { get; set; }

    // The remaining configuration target columns below follow the ScheduleId precedent: plain scalar columns with no
    // foreign-key constraint or navigation, so an object's versioned change activities (and their deep-links) survive
    // the object's later deletion. Each is null for all activities except configuration changes to that type.
    // Activity.SetConfigurationTargetId maps a target type to its column; the repository's ConfigurationChangeQuery
    // performs the reverse mapping for retrieval. Keep the two in step.

    /// <summary>
    /// If this activity records a configuration change to a Service Setting, the setting's key (its string primary
    /// key, e.g. "History.RetentionPeriod") is recorded here.
    /// </summary>
    [MaxLength(100)]
    public string? ServiceSettingKey { get; set; }

    /// <summary>
    /// If this activity records a configuration change to a Metaverse Attribute, its id is recorded here.
    /// </summary>
    public int? MetaverseAttributeId { get; set; }

    /// <summary>
    /// If this activity records a configuration change to a Metaverse Object Type, its id is recorded here.
    /// </summary>
    public int? MetaverseObjectTypeId { get; set; }

    /// <summary>
    /// If this activity records a configuration change to a Trusted Certificate, its id is recorded here.
    /// </summary>
    public Guid? TrustedCertificateId { get; set; }

    /// <summary>
    /// If this activity records a configuration change to an API Key, its id is recorded here.
    /// </summary>
    public Guid? ApiKeyId { get; set; }

    /// <summary>
    /// If this activity records a configuration change to a Role (its definition or its membership), the Role's id
    /// is recorded here.
    /// </summary>
    public int? RoleId { get; set; }

    /// <summary>
    /// If this activity records a configuration change to a Predefined Search (including its criteria groups and
    /// criteria, which roll up into the owning search's history), the search's id is recorded here.
    /// </summary>
    public int? PredefinedSearchId { get; set; }

    /// <summary>
    /// If this activity records a configuration change to a Connector Definition, its id is recorded here.
    /// </summary>
    public int? ConnectorDefinitionId { get; set; }

    /// <summary>
    /// If this activity records a configuration change to an Example Data Set, its id is recorded here.
    /// </summary>
    public int? ExampleDataSetId { get; set; }

    // -----------------------------------------------------------------------------------------------------------------
    // Run Profile execution related...

    /// <summary>
    /// The run-profile that was created, updated, deleted or executed.
    /// </summary>
    public int? ConnectedSystemRunProfileId { get; set; }

    /// <summary>
    /// If the Run Profile has been deleted, the type of sync run this was can be accessed here still.
    /// </summary>
    public ConnectedSystemRunType? ConnectedSystemRunType { get; set; } = Staging.ConnectedSystemRunType.NotSet;

    // -----------------------------------------------------------------------------------------------------------------
    // schedule execution context
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// If this activity was created as part of a schedule execution, the execution ID is recorded here.
    /// This enables the scheduler to query activity outcomes directly (since worker tasks are ephemeral
    /// and deleted upon completion) and supports drill-down from schedule execution steps to activities.
    /// </summary>
    public Guid? ScheduleExecutionId { get; set; }

    /// <summary>
    /// The step index within the schedule execution that this activity corresponds to.
    /// Used together with ScheduleExecutionId to identify which step produced this activity.
    /// </summary>
    public int? ScheduleStepIndex { get; set; }

    /// <summary>
    /// The Schedule Step that produced this activity, when a Schedule produced it. Parallel steps share a
    /// <see cref="ScheduleStepIndex"/>, so this is what says which of them an activity belongs to; the scheduler
    /// uses it to apply the failing step's own Continue On Failure setting (#1768). A plain scalar with no foreign
    /// key, like <see cref="ScheduledByScheduleId"/>: steps are edited and deleted freely, and this is a permanent
    /// audit record. Null for activities no Schedule produced, and for those recorded before the column existed.
    /// </summary>
    public Guid? ScheduleStepId { get; set; }

    /// <summary>
    /// If a Schedule produced this activity, the Schedule's id is recorded here. This is a denormalised copy taken
    /// when the activity is created, deliberately carrying no foreign key or navigation: Schedule -> ScheduleExecution
    /// cascades on delete, so resolving the Schedule through the execution at query time would silently blank the
    /// attribution out for every historical activity the moment the Schedule was deleted, on a permanent audit record.
    /// This is NOT <see cref="ScheduleId"/>, which is the configuration-change target column for Schedules.
    /// </summary>
    public Guid? ScheduledByScheduleId { get; set; }

    /// <summary>
    /// Snapshot of the producing Schedule's name at the time this activity was created, taken for the same
    /// durability reason as <see cref="ScheduledByScheduleId"/> (and mirroring ScheduleExecution.ScheduleName),
    /// so history still reads correctly after the Schedule is renamed or deleted.
    /// </summary>
    public string? ScheduledByScheduleName { get; set; }

    // -----------------------------------------------------------------------------------------------------------------
    // history retention cleanup stats (for HistoryRetentionCleanup activities)
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// For HistoryRetentionCleanup activities: Count of CSO change records deleted.
    /// </summary>
    public int? DeletedCsoChangeCount { get; set; }

    /// <summary>
    /// For HistoryRetentionCleanup activities: Count of MVO change records deleted.
    /// </summary>
    public int? DeletedMvoChangeCount { get; set; }

    /// <summary>
    /// For HistoryRetentionCleanup activities: Count of Activity records deleted.
    /// </summary>
    public int? DeletedActivityCount { get; set; }

    /// <summary>
    /// For HistoryRetentionCleanup activities: Oldest deleted record timestamp.
    /// </summary>
    public DateTime? DeletedRecordsFromDate { get; set; }

    /// <summary>
    /// For HistoryRetentionCleanup activities: Newest deleted record timestamp.
    /// </summary>
    public DateTime? DeletedRecordsToDate { get; set; }

    // -----------------------------------------------------------------------------------------------------------------
    // clear Connected System stats (for ClearConnectedSystem activities)
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// For ClearConnectedSystem activities: Count of Pending Exports removed.
    /// </summary>
    public int? ClearedPendingExportCount { get; set; }

    /// <summary>
    /// For ClearConnectedSystem activities: Count of Connected System Objects removed.
    /// </summary>
    public int? ClearedConnectedSystemObjectCount { get; set; }

    /// <summary>
    /// For ClearConnectedSystem activities: count of objects recorded for the post-clear reconciliation
    /// sweep (#1605), one per Connected System Object that was joined to a Metaverse Object at the moment
    /// of the clear.
    /// </summary>
    public int? ClearedJoinRecordCount { get; set; }

    // -----------------------------------------------------------------------------------------------------------------
    // Run Profile Safeguards export limit stats (#1618, Layer 1)
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// For Export activities: how many creates the Run Profile's Max creates limit withheld this run.
    /// Populated (zero when nothing was withheld) on every Export activity; null on every other activity.
    /// </summary>
    public int? ExportCreatesWithheld { get; set; }

    /// <summary>
    /// For Export activities: how many updates the Run Profile's Max updates limit withheld this run.
    /// Populated (zero when nothing was withheld) on every Export activity; null on every other activity.
    /// </summary>
    public int? ExportUpdatesWithheld { get; set; }

    /// <summary>
    /// For Export activities: how many deletes the Run Profile's Max deletes limit withheld this run.
    /// Populated (zero when nothing was withheld) on every Export activity; null on every other activity.
    /// </summary>
    public int? ExportDeletesWithheld { get; set; }

    // -----------------------------------------------------------------------------------------------------------------
    // Run Profile Safeguards import deletion limit stat (#1618, Layer 2; Delta Import #2089)
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// For Full Import activities that ran deletion detection, and every Delta Import activity that
    /// staged what it read: how many Connected System Objects the Run Profile's Max detected
    /// deletions/Max detected deletions percent limits withheld this run, from being marked deleted
    /// because the run no longer found them (a Full Import, or a Delta Import that read every object instead
    /// of its changes) or the Delta Import's Connector reported them deleted.
    /// Zero on a run that applied its deletions (whether or not there were any); the withheld count on
    /// one that refused; null on every other activity, including a Full Import that imported zero
    /// objects and so skipped detection entirely.
    /// </summary>
    public int? DetectedDeletionsWithheld { get; set; }

    // results:
    // what would be useful here is to capture two levels of stats, depending on system settings:
    // - result item with operation type (create/update/delete) and link to the Metaverse Object
    // - result item with operation type (create/update/delete) and link to the Metaverse Object and json snapshot
    //   of imported/exported object

    /// <summary>
    /// If the activity TargetType is ConnectedSystemRunProfile, then these items will provide information on the
    /// objects affected by a sync run.
    /// </summary>
    public List<ActivityRunProfileExecutionItem> RunProfileExecutionItems { get; init; } = new();

    // -----------------------------------------------------------------------------------------------------------------
    // configuration object changes (create/update/delete)
    // Applies to configuration objects such as Synchronisation Rules and Connected Systems. For a configuration-change
    // activity, a complete, redaction-aware, versioned snapshot of the object's state is captured here as a JSON (jsonb)
    // document. These columns are null for the high-volume sync/identity activities, so the common path is unaffected.
    // Sensitive values (e.g. encrypted Connected System settings) are never stored; a keyed hash is recorded instead so
    // a credential change can be shown without disclosing the value. See ConfigurationSnapshotService.
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The scoped, redacted configuration snapshot for this activity, stored as a JSON (jsonb) document.
    /// Null for non-configuration activities. Deserialises to <see cref="ConfigurationSnapshot"/>.
    /// </summary>
    [Column(TypeName = "jsonb")]
    public string? ConfigurationChangeSnapshot { get; set; }

    /// <summary>
    /// An optional, free-text reason supplied by the initiator describing why the change was made (the change's
    /// "commit message"). Kept general: any activity may carry a reason. Null when not supplied.
    /// </summary>
    public string? ChangeReason { get; set; }

    /// <summary>
    /// What the save gate (#2055 Phase 4b) did with a configuration change that stopped configuration test cases
    /// passing: the cases saved past, and those whose new result was accepted as expected, by name and status, never
    /// their values. Null when the change stopped no case passing.
    /// </summary>
    public string? ConfigurationTestGateNote { get; set; }

    /// <summary>
    /// The per-object configuration-change version number (v1, v2, ...). Assigned as (max existing version for the
    /// object) + 1 at capture time, so it does not renumber when older entries are removed by retention.
    /// Null for non-configuration activities.
    /// </summary>
    public int? ConfigurationChangeVersion { get; set; }

    /// <summary>
    /// How consequential this configuration change was: destructive, sync-affecting, or cosmetic. Computed from the
    /// properties that actually changed, so consumers (the changed-since-last-synchronisation indicator, apply-time
    /// messaging, and the preview adapters) can filter to changes that matter without re-diffing history.
    ///
    /// <see cref="ConfigurationChangeClass.NotClassified"/> for creates (no prior snapshot to diff), for
    /// non-configuration activities, and where classification could not be determined. See
    /// engineering/CONFIGURATION_CHANGE_CLASSIFICATION.md.
    /// </summary>
    public ConfigurationChangeClass ConfigurationChangeClass { get; set; } = ConfigurationChangeClass.NotClassified;

    /// <summary>
    /// Whether anything in this configuration change reaches the objects that already exist only at a Full Synchronisation,
    /// judged when the change was saved (#2615). False when synchronisation applies the whole change by itself: an import rule
    /// or Object Matching Rule change records its Object Type as awaiting synchronisation, which the next Delta or Full
    /// processes in full, and an export rule's scope or Deprovisioning Action change is applied by the review the save
    /// flags, at the next synchronisation of any Connected System. True when some consequential part is applied by neither,
    /// such as an export Attribute Flow edit, so a Full Synchronisation is still called for. The changed-since-last-Full-
    /// Synchronisation indicator counts only changes where this is not false.
    ///
    /// Null where no judgement was made: for non-configuration activities, for creates and unchanged saves, for a capture
    /// that did not run or could not compare, for configuration objects other than a Synchronisation Rule, and for changes
    /// captured before the column existed. A null is counted as it always was.
    /// </summary>
    public bool? ConfigurationChangeNeedsFullSynchronisation { get; set; }

    /// <summary>
    /// Records which integer-keyed configuration object this activity's configuration change belongs to, by setting
    /// the target type's own column (see the target-column block above). A column already set at activity-creation
    /// time (e.g. by a granular sub-entity endpoint) is preserved. This is the single forward mapping of target type
    /// to column; the repository's ConfigurationChangeQuery is the reverse mapping. Keep the two in step.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The target type is not an integer-keyed configuration type.</exception>
    public void SetConfigurationTargetId(ActivityTargetType targetType, int targetObjectId)
    {
        switch (targetType)
        {
            case ActivityTargetType.ConnectedSystem: ConnectedSystemId ??= targetObjectId; break;
            case ActivityTargetType.SynchronisationRule: SyncRuleId ??= targetObjectId; break;
            case ActivityTargetType.MetaverseAttribute: MetaverseAttributeId ??= targetObjectId; break;
            case ActivityTargetType.MetaverseObjectType: MetaverseObjectTypeId ??= targetObjectId; break;
            case ActivityTargetType.PredefinedSearch: PredefinedSearchId ??= targetObjectId; break;
            case ActivityTargetType.Role: RoleId ??= targetObjectId; break;
            case ActivityTargetType.ConnectorDefinition: ConnectorDefinitionId ??= targetObjectId; break;
            case ActivityTargetType.ExampleDataTemplate: ExampleDataTemplateId ??= targetObjectId; break;
            case ActivityTargetType.ExampleDataSet: ExampleDataSetId ??= targetObjectId; break;
            default:
                throw new ArgumentOutOfRangeException(nameof(targetType), targetType,
                    "Not an integer-keyed configuration target type.");
        }
    }

    /// <summary>
    /// Guid-keyed counterpart of <see cref="SetConfigurationTargetId(ActivityTargetType,int)"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The target type is not a Guid-keyed configuration type.</exception>
    public void SetConfigurationTargetId(ActivityTargetType targetType, Guid targetObjectId)
    {
        switch (targetType)
        {
            case ActivityTargetType.Schedule: ScheduleId ??= targetObjectId; break;
            case ActivityTargetType.TrustedCertificate: TrustedCertificateId ??= targetObjectId; break;
            case ActivityTargetType.ApiKey: ApiKeyId ??= targetObjectId; break;
            default:
                throw new ArgumentOutOfRangeException(nameof(targetType), targetType,
                    "Not a Guid-keyed configuration target type.");
        }
    }

    /// <summary>
    /// String-keyed counterpart of <see cref="SetConfigurationTargetId(ActivityTargetType,int)"/>, for configuration
    /// objects whose primary key is a string (Service Settings, keyed by their setting key).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The target type is not a string-keyed configuration type.</exception>
    public void SetConfigurationTargetId(ActivityTargetType targetType, string targetObjectKey)
    {
        switch (targetType)
        {
            case ActivityTargetType.ServiceSetting: ServiceSettingKey ??= targetObjectKey; break;
            default:
                throw new ArgumentOutOfRangeException(nameof(targetType), targetType,
                    "Not a string-keyed configuration target type.");
        }
    }

    public ActivityRunProfileExecutionItem AddRunProfileExecutionItem()
    {
        var activityRunProfileExecutionItem = PrepareRunProfileExecutionItem();
        RunProfileExecutionItems.Add(activityRunProfileExecutionItem);
        return activityRunProfileExecutionItem;
    }

    /// <summary>
    /// If you want to prepare ActivityRunProfileExecutionItems separate from the activity to be able to update the
    /// activity without creating a dependency on the item's dependencies
    /// then use this method to bulk add them to this Activity. It will make sure the items are associated with the
    /// activity.
    /// </summary>
    public void AddRunProfileExecutionItems(List<ActivityRunProfileExecutionItem> runProfileExecutionItems)
    {
        foreach (var item in runProfileExecutionItems)
        {
            item.Activity = this;
            item.ActivityId = Id;
            RunProfileExecutionItems.Add(item);
        }
    }

    /// <summary>
    /// Prepares a Run Profile Execution Item that relates to the Activity, but has not yet been added to it.
    /// This enables items to be prepared, but a decision on whether to persist it or not can come later at the
    /// caller's discretion.
    /// </summary>
    public ActivityRunProfileExecutionItem PrepareRunProfileExecutionItem()
    {
        var activityRunProfileExecutionItem = new ActivityRunProfileExecutionItem
        {
            Activity = this,
            ActivityId = Id
        };
        return activityRunProfileExecutionItem;
    }
}
