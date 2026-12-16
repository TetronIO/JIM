// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Activities;

public enum ActivityTargetType
{
    NotSet = 0,
    /// <summary>
    /// An Example Data (generation) Template: its configuration, object types, template attributes and referenced
    /// Example Data Sets. Covers create, update and delete of the template definition; its configuration-change
    /// history is associated via <see cref="Activity.ExampleDataTemplateId"/>. A template's data-generation *runs*
    /// are a separate operational concern, recorded under <see cref="DataGeneration"/>, not here.
    /// </summary>
    ExampleDataTemplate = 1,
    ConnectedSystem = 2,
    ConnectedSystemRunProfile = 3,
    SynchronisationRule = 4,
    MetaverseObject = 5,
    TrustedCertificate = 6,
    ObjectMatchingRule = 7,
    MetaverseAttribute = 8,
    ServiceSetting = 9,
    HistoryRetentionCleanup = 10,
    MetaverseObjectType = 11,
    /// <summary>
    /// A system-wide operation that is not scoped to a single entity, such as a factory reset.
    /// </summary>
    System = 12,
    /// <summary>
    /// A Schedule: the plan that defines what to run and when, covering create, update (including enable, disable
    /// and re-time) and delete. Guid-keyed, so its configuration-change history is associated via
    /// <see cref="Activity.ScheduleId"/> rather than an integer foreign key.
    /// </summary>
    Schedule = 13,

    /// <summary>
    /// The Temporal Scope Reconciler sweep (issue #892), which re-evaluates relative-date scoping across all
    /// enabled Synchronisation Rules that carry a relative-date criterion.
    /// </summary>
    TemporalScopeReconciliation = 14,

    /// <summary>
    /// An API Key. Guid-keyed, so its configuration-change history is associated via
    /// <see cref="Activity.ApiKeyId"/>.
    /// </summary>
    ApiKey = 15,

    /// <summary>
    /// A Role: covers both changes to a Role's definition and changes to its membership (an object being added to
    /// or removed from the Role). Integer-keyed via <see cref="Activity.RoleId"/>.
    /// </summary>
    Role = 16,

    /// <summary>
    /// A Predefined Search, including its criteria groups and criteria, which roll up into the owning search's
    /// configuration history. Integer-keyed via <see cref="Activity.PredefinedSearchId"/>.
    /// </summary>
    PredefinedSearch = 17,

    /// <summary>
    /// A Connector Definition, including its file set (recorded as metadata, never binary content).
    /// Integer-keyed via <see cref="Activity.ConnectorDefinitionId"/>.
    /// </summary>
    ConnectorDefinition = 18,

    /// <summary>
    /// An Example Data Set. Integer-keyed via <see cref="Activity.ExampleDataSetId"/>.
    /// </summary>
    ExampleDataSet = 19,

    /// <summary>
    /// The parent Activity grouping every built-in configuration object JIM seeds itself during a single
    /// application startup (Roles, Schedules, and similar), with each seeded object's own Create Activity as a
    /// child via <see cref="Activity.ParentActivityId"/>. Created lazily, only when a seed step is about to
    /// create something, so a startup where seeding no-ops records no Activity of this type at all.
    /// </summary>
    SystemInitialisation = 20,

    /// <summary>
    /// A data-generation run: executing an Example Data (generation) Template to create Metaverse Objects. This is an
    /// operational activity, not a configuration change, so it is categorised under System, kept distinct from the
    /// template's own configuration-change history (<see cref="ExampleDataTemplate"/>). The run still links to its
    /// template via <see cref="Activity.ExampleDataTemplateId"/> for context and deep-linking.
    /// </summary>
    DataGeneration = 21,

    /// <summary>
    /// A security audit event: interactive sign-in success/failure, or failed API key or SSO access token
    /// authentication. Sign-in successes are recorded one per session establishment; failures are aggregated (see
    /// <see cref="Activity.AggregationWindowStart"/>, <see cref="Activity.AttemptCount"/>) into one Activity per
    /// (API key prefix, client IP, failure reason) per 15-minute UTC window, so a failed-authentication spray from
    /// one source produces one row per window rather than one per attempt. Governed by its own retention class
    /// (see <see cref="JIM.Models.Core.Constants.SettingKeys.SecurityEventRetentionPeriod"/>), separate from general
    /// history and configuration-change retention.
    /// </summary>
    Authentication = 22,

    /// <summary>
    /// A Scheduled Metaverse Object Deletion batch (issue #1020): the worker's idle-time deletion of Metaverse
    /// Objects whose deletion grace period has expired, including the reference-recall Pending Exports staged for
    /// objects (for example groups) that referenced them. Created only when a batch actually has work to do; a
    /// quiet idle tick records no Activity at all.
    /// <para>
    /// The member name says "Housekeeping" because this is a persisted enum stored by ordinal and its members are
    /// append-only; the user-facing name is "Scheduled Metaverse Object Deletion"
    /// (<see cref="JIM.Models.Core.Constants.ActivityTargetNames.ScheduledMetaverseObjectDeletion"/>), which says
    /// what the batch does rather than which internal process does it. Never derive display text from the member
    /// name.
    /// </para>
    /// </summary>
    MetaverseObjectHousekeeping = 23,

    /// <summary>
    /// An operation performed against a single Connected System Object in its Connected System, rather than
    /// against JIM's copy of it: today, an administrator setting that account's password (issue #1121).
    /// Guid-keyed via <see cref="Activity.ConnectedSystemObjectId"/>, with
    /// <see cref="Activity.ConnectedSystemId"/> set alongside it.
    /// <para>
    /// Deliberately not <see cref="ConnectedSystem"/>: that target type is categorised as Configuration and
    /// carries a Connected System's configuration-change history, which a password set is not and must not
    /// pollute.
    /// </para>
    /// </summary>
    ConnectedSystemObject = 24,

    /// <summary>
    /// A password change fanning out to the Connected Systems an identity has accounts in (#1119). Guid-keyed via
    /// <see cref="Activity.MetaverseObjectId"/> on the parent, with a child Activity per target Connected System
    /// carrying that system's outcome.
    /// <para>
    /// Its own target type, and its own category, so the Activities list can isolate password events with the
    /// quick-filter it already has. Deliberately not <see cref="MetaverseObject"/>, which is categorised as
    /// Identity Data and carries an identity's attribute change history: a password reaches no attribute and must
    /// not appear among the changes to them.
    /// </para>
    /// </summary>
    PasswordSynchronisation = 25,

    /// <summary>
    /// What a SCIM client did to a Connected System's SCIM 2.0 Service Provider endpoint (#124, D17): one Activity
    /// per Connected System, key and 15-minute UTC window (<see cref="Activity.AggregationWindowStart"/>), counting
    /// the resources created (<see cref="Activity.TotalAdded"/>), updated (<see cref="Activity.TotalUpdated"/>) and
    /// deleted (<see cref="Activity.TotalDeleted"/>), and the requests refused (<see cref="Activity.TotalErrors"/>),
    /// so an initial load of thousands of Users is one row rather than thousands. Attributed to the key; the journal
    /// holds the request-by-request detail.
    /// </summary>
    ScimRequests = 26,

    /// <summary>
    /// An Exchange recipient change for one directory account (#2021): the mailbox, mail user, mail contact or
    /// mail-enabled group its Synchronisation Rule declares, made in Exchange after the export that wrote the account.
    /// A follow-up of that export's Run Profile Execution Item (<see cref="Activity.ParentRunProfileExecutionItemId"/>),
    /// with <see cref="Activity.ConnectedSystemId"/> and <see cref="Activity.ConnectedSystemObjectId"/> naming the
    /// account; staging, refusals, supersessions and delivery attempts are all recorded under it.
    /// <para>
    /// Categorised as identity data, beside <see cref="ConnectedSystemObject"/>: it changes an account, carries no
    /// credential, and is kept for the general history period like the export item it hangs from.
    /// </para>
    /// </summary>
    ExchangeRecipient = 27,

    /// <summary>
    /// The synchronisation service as a whole: pausing and resuming it (#1619). Not scoped to a single entity, and
    /// categorised with the runs it stops and starts.
    /// </summary>
    Synchronisation = 28
}
