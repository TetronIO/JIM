// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Core;

public static class Constants
{
    public static class Config
    {
        // Database
        public static string DatabaseHostname => "JIM_DB_HOSTNAME";
        public static string DatabaseName => "JIM_DB_NAME";
        public static string DatabaseUsername => "JIM_DB_USERNAME";
        public static string DatabasePassword => "JIM_DB_PASSWORD";
        public static string DatabaseLogSensitiveInformation => "JIM_DB_LOG_SENSITIVE_INFO";
        public static string DatabaseSslMode => "JIM_DB_SSL_MODE";
        public static string DatabaseSslRootCertificate => "JIM_DB_SSL_ROOT_CERT";

        /// <summary>
        /// The command that runs JIM's installer on the server JIM is installed on, for example "sudo /opt/jim/setup.sh".
        /// The installer records it, so a certificate expiry warning can give the exact renewal command.
        /// </summary>
        public static string SetupCommand => "JIM_SETUP_COMMAND";

        // Cryptography
        /// <summary>
        /// Set to true to run in FIPS mode: every cryptographic operation through the validated OpenSSL FIPS Provider,
        /// and the service refuses to start if that is not in force. Unset or false runs without.
        /// </summary>
        public static string FipsMode => "JIM_FIPS_MODE";

        // Logging
        public static string LogLevel => "JIM_LOG_LEVEL";
        public static string LogPath => "JIM_LOG_PATH";
        public static string LogRequests => "JIM_LOG_REQUESTS";

        // SSO/OIDC
        public static string SsoAuthority => "JIM_SSO_AUTHORITY";
        public static string SsoPublicAuthority => "JIM_SSO_PUBLIC_AUTHORITY";
        public static string SsoClientId => "JIM_SSO_CLIENT_ID";
        public static string SsoPublicClientId => "JIM_SSO_PUBLIC_CLIENT_ID";
        public static string SsoSecret => "JIM_SSO_SECRET";
        public static string SsoApiScope => "JIM_SSO_API_SCOPE";
        public static string SsoValidIssuers => "JIM_SSO_VALID_ISSUERS";
        public static string SsoValidAlgorithms => "JIM_SSO_VALID_ALGORITHMS";
        public static string SsoClaimType => "JIM_SSO_CLAIM_TYPE";
        public static string SsoMvAttribute => "JIM_SSO_MV_ATTRIBUTE";
        public static string SsoInitialAdmin => "JIM_SSO_INITIAL_ADMIN";

        // API
        public static string InfrastructureApiKey => "JIM_INFRASTRUCTURE_API_KEY";

        // Reverse proxy
        /// <summary>
        /// Optional, comma-separated list of trusted proxy IP addresses and/or CIDR networks (e.g.
        /// "10.0.0.1,172.16.0.0/12"). When set, JIM trusts X-Forwarded-For/X-Forwarded-Proto headers from these
        /// sources so client IPs (used for unauthenticated API rate limiting, logging, etc.) reflect the real
        /// client rather than the reverse proxy. When unset (the default), forwarded headers are not trusted and
        /// RemoteIpAddress is used as-is.
        /// </summary>
        public static string TrustedProxies => "JIM_TRUSTED_PROXIES";

        // Encryption
        public static string EncryptionKeyPath => "JIM_ENCRYPTION_KEY_PATH";

        // UI
        public static string Theme => "JIM_THEME";

        // OpenAPI
        public static string OpenApiGenerate => "JIM_OPENAPI_GENERATE";
        public static string OpenApiOutputPath => "JIM_OPENAPI_OUTPUT_PATH";
    }

    public static class BuiltInObjectTypes
    {
        public static string User => "User";
        public static string UserPluralName => "Users";
        public static string Group => "Group";
        public static string GroupPluralName => "Groups";

        /// <summary>
        /// Non-human accounts: applications, scripts, services and integrations, however each Connected System stores
        /// them (#3350). The Workload is the thing; its accounts are the Connected System Objects joined to it.
        /// </summary>
        public static string Workload => "Workload";
        public static string WorkloadPluralName => "Workloads";
    }

    public static class BuiltInAttributes
    {
        // common
        public static string AccountName => "Account Name";
        public static string DisplayName => "Display Name";
        public static string ExtensionAttribute1 => "Extension Attribute 1";
        public static string ExtensionAttribute10 => "Extension Attribute 10";
        public static string ExtensionAttribute11 => "Extension Attribute 11";
        public static string ExtensionAttribute12 => "Extension Attribute 12";
        public static string ExtensionAttribute13 => "Extension Attribute 13";
        public static string ExtensionAttribute14 => "Extension Attribute 14";
        public static string ExtensionAttribute15 => "Extension Attribute 15";
        public static string ExtensionAttribute2 => "Extension Attribute 2";
        public static string ExtensionAttribute3 => "Extension Attribute 3";
        public static string ExtensionAttribute4 => "Extension Attribute 4";
        public static string ExtensionAttribute5 => "Extension Attribute 5";
        public static string ExtensionAttribute6 => "Extension Attribute 6";
        public static string ExtensionAttribute7 => "Extension Attribute 7";
        public static string ExtensionAttribute8 => "Extension Attribute 8";
        public static string ExtensionAttribute9 => "Extension Attribute 9";
        public static string Emails => "Emails";
        public static string HideFromAddressLists => "Hide From Address Lists?";
        public static string LegacyExchangeDn => "Legacy Exchange DN";
        public static string MailNickname => "Mail Nickname";
        public static string ObjectGuid => "Object GUID";
        public static string ObjectSid => "Object SID";
        public static string ProxyAddresses => "Proxy Addresses";

        // users
        // https://docs.microsoft.com/en-us/windows/win32/ad/user-object-attributes
        public static string AccountEnabled => "Account Enabled";
        public static string AccountExpires => "Account Expires";
        public static string AltSecurityIdentities => "Alt Security Identities";
        public static string CommonName => "Common Name";
        public static string Company => "Company";
        public static string Country => "Country";
        public static string CountryCode => "Country Code";
        public static string Department => "Department";
        public static string Description => "Description";
        public static string DistinguishedName => "Distinguished Name";
        public static string Email => "Email";
        public static string EmployeeId => "Employee ID";
        public static string EmployeeNumber => "Employee Number";
        public static string EmployeeType => "Employee Type";
        public static string EmployeeStartDate => "Employee Start Date";
        public static string EmployeeEndDate => "Employee End Date";
        public static string FacsimileTelephoneNumber => "Facsimile Telephone Number";
        public static string FirstName => "First Name";
        public static string HomeDirectory => "Home Directory";
        public static string HomeDrive => "Home Drive";
        public static string HomePhone => "Home Phone";
        public static string HonorificPrefix => "Honorific Prefix";
        public static string HonorificSuffix => "Honorific Suffix";
        public static string IdentityAssuranceLevel => "Identity Assurance Level (IAL)";
        public static string IpPhone => "IP Phone";
        public static string JobTitle => "Job Title";
        public static string LastName => "Last Name";
        public static string Locale => "Locale";
        public static string Locality => "Locality";
        public static string Manager => "Manager";
        public static string MiddleName => "Middle Name";
        public static string MobileNumber => "Mobile Number";
        public static string Nickname => "Nickname";
        public static string ObjectIdentifier => "Object Identifier";
        public static string SubjectIdentifier => "Subject Identifier";
        public static string Office => "Office";
        public static string Organisation => "Organisation";
        public static string OtherFacsimileTelephoneNumbers => "Other Facsimile Telephone Numbers";
        public static string OtherIpPhones => "Other IP Phones";
        public static string OtherMobiles => "Other Mobiles";
        public static string OtherPagers => "Other Pagers";
        public static string OtherTelephones => "Other Telephones";
        public static string Pager => "Pager";
        public static string Photo => "Photo";
        public static string PhysicalDeliveryOfficeName => "Physical Delivery Office Name";
        public static string PostalAddresses => "Postal Address";
        public static string PostalCode => "Postal Code";
        public static string PostOfficeBoxes => "Post Office Boxes";
        public static string PreferredLanguage => "Preferred Language";
        public static string Pronouns => "Pronouns";
        public static string ScriptPath => "Script Path";
        public static string SidHistory => "SID History";
        public static string StateOrProvince => "State or Province";
        public static string Status => "Status";
        public static string StreetAddress => "Street Address";
        public static string Team => "Team";
        public static string TelephoneNumber => "Telephone Number";
        public static string TimeZone => "Time Zone";
        public static string Type => "Type";
        public static string Urls => "Urls";
        public static string UserAccountControl => "User Account Control";
        public static string UserCertificates => "User Certificates";
        public static string UserPrincipalName => "User Principal Name";
        public static string UserSharedFolder => "User Shared Folder";
        public static string WebPage => "Web Page";

        // groups
        // https://docs.microsoft.com/en-us/windows/win32/ad/group-objects
        // https://docs.microsoft.com/en-us/exchange/recipients/mail-enabled-security-groups?view=exchserver-2019
        public static string StaticMembers => "Static Members";
        /// <summary>
        /// https://devblogs.microsoft.com/scripting/how-can-i-tell-whether-a-group-is-a-security-group-or-a-distribution-group/
        /// </summary>
        public static string GroupType => "Group Type";
        /// <summary>
        /// https://docs.microsoft.com/en-us/windows/security/identity-protection/access-control/active-directory-security-groups#group-scope
        /// </summary>
        public static string GroupScope => "Group Scope";
        /// <summary>
        /// The AD groupType attribute as a numeric bitmask value.
        /// Use this for direct mapping to/from AD groupType attribute.
        /// </summary>
        public static string GroupTypeFlags => "Group Type Flags";
        public static string Info => "Info";
        public static string ManagedBy => "Managed By";
        public static string Owners => "Owners";
    }

    public static class BuiltInRoles
    {
        public static string Administrator => "Administrator";
        public static string User => "User";
        public static string RoleClaimType => "role";
    }

    public static class BuiltInExampleDataSets
    {
        public static string Companies => "Companies";
        public static string Departments => "Departments";
        public static string Teams => "Teams";
        public static string JobTitles => "Job Titles";
        public static string FirstnamesMale => "Firstnames Male";
        public static string FirstnamesFemale => "Firstnames Female";
        public static string Lastnames => "Lastnames";
        public static string Adjectives => "Adjectives";
        public static string Colours => "Colours";
        public static string Words => "Words";
        public static string GroupNameEndings => "Group Name Endings";
        public static string UserStatuses => "User Statuses";
        public static string GroupStatuses => "Group Statuses";
    }

    public static class BuiltInExampleDataTemplates
    {
        public static string UsersEn => "Users En";
        public static string GroupsEn => "Groups En";
    }

    public static class BuiltInClaims
    {
        public static string MetaverseObjectId => "jim_mvo_id";

        /// <summary>
        /// Marks a principal authenticated by an infrastructure API key (see <c>ApiKey.IsInfrastructureKey</c>).
        /// Attached by <c>ApiKeyAuthenticationHandler</c> only for infrastructure keys, and read by
        /// <c>RateLimitPartitionResolver</c> to exempt trusted backend automation from REST API rate limiting.
        /// Present with the value "true" when the claim applies; absent otherwise.
        /// </summary>
        public static string IsInfrastructureKey => "jim_infra_key";

        /// <summary>
        /// The permission a scoped API key grants (see <c>ApiKeyScopeNames</c>), on a principal authenticated by one.
        /// Absent for an unscoped key. The default authorisation policy refuses any principal carrying it.
        /// </summary>
        public static string KeyScope => "jim_key_scope";

        /// <summary>
        /// The Connected System a scoped API key is bound to, as an integer, alongside <see cref="KeyScope"/>. Kept
        /// out of the scope name so the permission names stay a fixed catalogue.
        /// </summary>
        public static string KeyScopeConnectedSystemId => "jim_key_scope_connected_system_id";
    }

    /// <summary>
    /// Keys for service settings stored in the database.
    /// Use dot notation for categorisation (e.g., "SSO.Authority").
    /// </summary>
    public static class SettingKeys
    {
        // SSO Settings (read-only, from environment)
        public const string SsoAuthority = "SSO.Authority";
        public const string SsoClientId = "SSO.ClientId";
        public const string SsoSecret = "SSO.Secret";
        public const string SsoApiScope = "SSO.ApiScope";
        public const string SsoValidAlgorithms = "SSO.ValidAlgorithms";
        public const string SsoClaimType = "SSO.ClaimType";
        public const string SsoMvAttribute = "SSO.MvAttribute";
        public const string SsoEnableLogOut = "SSO.EnableLogOut";

        // Synchronisation Settings
        public const string PartitionValidationMode = "Sync.PartitionValidationMode";
        /// <summary>
        /// The number of Connected System Objects to process per database page during sync operations.
        /// Larger values improve throughput by reducing database round trips.
        /// UI progress updates occur every 100 objects regardless of page size.
        /// Default: 500, recommended range: 200-1000.
        /// </summary>
        public const string SyncPageSize = "Sync.PageSize";

        /// <summary>
        /// The estimated affected-object count above which a configuration change preview (#827) is handed to
        /// JIM.Worker instead of running in the requesting host's process. Below it, a preview runs in-process so
        /// the common case (a handful of objects) does not wait for the worker's next poll. Default: 2,500.
        /// </summary>
        public const string ConfigurationChangePreviewWorkerThreshold = "Preview.WorkerThreshold";

        /// <summary>
        /// The estimated delta-row count above which a configuration change preview (#827) asks the administrator
        /// to choose between a capped and a full set of drill-down rows, instead of quietly capping. Below it the
        /// preview is capped without a prompt, which is the right answer and not worth a question. Default: 100,000
        /// rows (roughly 40 MB).
        /// </summary>
        public const string ConfigurationChangePreviewFullDataSetPromptThreshold = "Preview.FullDataSetPromptThreshold";

        /// <summary>
        /// The maximum share (as a whole-number percentage) of objects recorded at a Connector Space clear
        /// that may still be missing a re-join before the post-clear reconciliation sweep (#1605) refuses to
        /// run: above this, the sweep assumes the re-import was broken (a filter or base DN change) rather
        /// than a genuine mass departure, and refuses rather than recalling values and applying Deletion
        /// Rules to most of the population. Default: 10.
        /// </summary>
        public const string PostClearReconciliationMaxMissingPercent = "Sync.PostClearReconciliation.MaxMissingPercent";

        // History Settings
        public const string HistoryRetentionPeriod = "History.RetentionPeriod";

        /// <summary>
        /// How long configuration-change Activities (those carrying a versioned configuration snapshot) are retained.
        /// Kept separately from, and typically much longer than, the general history retention period, because they
        /// are the configuration change history. Default: 3650 days (~10 years).
        /// </summary>
        public const string ConfigurationChangeRetentionPeriod = "History.ConfigurationChangeRetentionPeriod";

        /// <summary>
        /// Maximum number of records to delete per cleanup batch during housekeeping.
        /// Default: 100, prevents long-running transactions and database locks.
        /// </summary>
        public const string HistoryCleanupBatchSize = "History.CleanupBatchSize";

        /// <summary>
        /// How long security audit event Activities (interactive sign-in success/failure, API key authentication
        /// failure; <see cref="JIM.Models.Activities.ActivityTargetType.Authentication"/>) are retained. Kept
        /// separately from the general history retention period and the configuration change retention period, as
        /// its own retention class. Default: 365 days (~1 year).
        /// </summary>
        public const string SecurityEventRetentionPeriod = "History.SecurityEventRetentionPeriod";

        /// <summary>
        /// How long Password Synchronisation history is kept: both the Activities recording what happened to each
        /// password change, and the queue rows that reached a terminal state (parked, expired, or cancelled).
        /// Changes still owed to a system are never removed, however old. Default: 365 days.
        /// <para>
        /// Its own retention class rather than the general one because these Activities answer a question asked
        /// long after the fact ("was this person's password ever set in that system, and if not, why?"), and
        /// because the queue rows carry an encrypted password: a retention period an operator can shorten is what
        /// bounds how long JIM holds one it can no longer use.
        /// </para>
        /// </summary>
        public const string PasswordEventRetentionPeriod = "History.PasswordEventRetentionPeriod";

        // Change Tracking Settings
        /// <summary>
        /// Enables or disables change tracking for Connected System Objects.
        /// When enabled, all CSO create/update/delete operations create ConnectedSystemObjectChange records.
        /// When disabled, no change history is recorded for CSOs (improves performance but loses audit trail).
        /// Default: true.
        /// </summary>
        public const string ChangeTrackingCsoChangesEnabled = "ChangeTracking.CsoChanges.Enabled";

        /// <summary>
        /// Controls how much detail is recorded for sync outcome graphs on each RPEI.
        /// None: no outcome tracking (legacy). Standard: root-level outcomes.
        /// Detailed: full causal chain with nested outcomes.
        /// Default: Detailed.
        /// </summary>
        public const string ChangeTrackingSyncOutcomesLevel = "ChangeTracking.SyncOutcomes.Level";

        /// <summary>
        /// Enables or disables change tracking for Metaverse Objects.
        /// When enabled, all MVO create/update/delete operations create MetaverseObjectChange records.
        /// When disabled, no change history is recorded for MVOs (improves performance but loses audit trail).
        /// Default: true.
        /// </summary>
        public const string ChangeTrackingMvoChangesEnabled = "ChangeTracking.MvoChanges.Enabled";

        /// <summary>
        /// Enables or disables change tracking for configuration objects (Synchronisation Rules, Connected Systems).
        /// When enabled, a redacted, versioned configuration snapshot is captured on the Activity for each
        /// configuration create/update/delete. When disabled, no configuration change history is recorded.
        /// Default: true.
        /// </summary>
        public const string ChangeTrackingConfigurationChangesEnabled = "ChangeTracking.ConfigurationChanges.Enabled";

        // Security Settings
        public const string EncryptionKeyPath = "Security.EncryptionKeyPath";

        /// <summary>
        /// A server-held key (256-bit, base64, encrypted at rest) used to compute keyed hashes of secret configuration
        /// values in change snapshots, so a credential change can be detected without storing the value and without the
        /// history becoming an offline brute-force oracle. Generated automatically on first use; never displayed or edited.
        /// </summary>
        public const string ConfigurationChangeHashKey = "Security.ConfigurationChangeHashKey";

        /// <summary>
        /// Enables or disables API rate limiting. When enabled, REST API requests are throttled per-client
        /// (see <see cref="RateLimitingAuthenticatedRequestsPerMinute"/> and
        /// <see cref="RateLimitingUnauthenticatedRequestsPerMinute"/>). When disabled, no limiter is applied.
        /// Default: true. Changes take effect within the settings cache propagation delay (see
        /// <c>RateLimitSettingsCache</c> in JIM.Web), not immediately.
        /// </summary>
        public const string RateLimitingEnabled = "Security.RateLimiting.Enabled";

        /// <summary>
        /// The maximum number of REST API requests an authenticated client (identified by a stable principal ID:
        /// Metaverse Object ID for SSO/JWT users, API key ID for API key callers) may make per rolling minute.
        /// Default: 300.
        /// </summary>
        public const string RateLimitingAuthenticatedRequestsPerMinute = "Security.RateLimiting.AuthenticatedRequestsPerMinute";

        /// <summary>
        /// The maximum number of REST API requests an unauthenticated client (identified by client IP address,
        /// including requests that failed API key authentication) may make per fixed one-minute window.
        /// Default: 30.
        /// </summary>
        public const string RateLimitingUnauthenticatedRequestsPerMinute = "Security.RateLimiting.UnauthenticatedRequestsPerMinute";

        /// <summary>
        /// The maximum number of requests the SCIM clients of one Connected System may make to its SCIM 2.0 Service
        /// Provider endpoint per rolling minute, shared by all of that Connected System's keys so that rotating a key
        /// does not double the budget. "Service Provider" names the inbound role, so it cannot be mistaken for the SCIM
        /// client Connector's outbound throttling. Default: 1,500.
        /// </summary>
        public const string RateLimitingScimServiceProviderRequestsPerMinute = "Security.RateLimiting.ScimServiceProviderRequestsPerMinute";

        // Worker Settings
        /// <summary>
        /// The duration after which a processing task with no heartbeat update is considered stale/abandoned.
        /// Used by the scheduler as a safety net to recover tasks from crashed workers.
        /// At worker startup, all processing tasks are recovered immediately regardless of this setting.
        /// Default: 5 minutes.
        /// </summary>
        public const string StaleTaskTimeout = "Worker.StaleTaskTimeout";

        // UI Settings
        /// <summary>
        /// How often JIM reports progress while it generates Example Data from a template; nothing else reads it
        /// (#2101). Default: 1 second.
        /// </summary>
        public const string ProgressUpdateInterval = "UI.ProgressUpdateInterval";

        // Instance Settings
        /// <summary>
        /// A friendly, editable name for this JIM instance.
        /// Appears in the sidebar, browser tab title, and footer.
        /// </summary>
        public const string ServiceName = "Instance.Name";

        /// <summary>
        /// A stable, immutable GUID identifier for this JIM instance.
        /// Generated exactly once on first startup; never changes thereafter.
        /// </summary>
        public const string ServiceId = "Instance.Id";
    }

    /// <summary>
    /// The default values for the API rate limiting Service Settings. Shared between the seeded
    /// <see cref="ServiceSetting"/> defaults (<c>SeedingServer.SyncServiceSettingsAsync</c>) and the settings-cache
    /// fallback used by JIM.Web's rate limiter (see <c>RateLimitSettingsCache</c>) so the two never drift apart.
    /// </summary>
    public static class RateLimitDefaults
    {
        public const bool Enabled = true;
        public const int AuthenticatedRequestsPerMinute = 300;
        public const int UnauthenticatedRequestsPerMinute = 30;
        public const int ScimServiceProviderRequestsPerMinute = 1500;
    }

    /// <summary>
    /// Limits the synchronisation page loaders apply, shared by the repository that applies them and the pager that plans
    /// pages within them, so the two cannot disagree.
    /// </summary>
    public static class SynchronisationLimits
    {
        /// <summary>
        /// The most Connected System Objects a synchronisation page holds, whatever <c>Sync.PageSize</c> asks for: a larger
        /// page only adds latency.
        /// </summary>
        public const int MaxPageSize = 2000;
    }

    /// <summary>
    /// PostgreSQL NOTIFY channel names used for real-time, event-driven updates between JIM services
    /// (issue #307). Database triggers publish on these channels; services LISTEN on them via a dedicated
    /// connection. Payloads carry identifiers only; the database remains the source of truth and every
    /// consumer retains a polling fallback for missed notifications.
    /// </summary>
    public static class NotificationChannels
    {
        /// <summary>
        /// Raised when a Worker Task is inserted, changes status, or is deleted (deletion signals terminal
        /// completion or cancellation). Payload: JSON parseable by <c>WorkerTaskChangeNotification</c>.
        /// </summary>
        public const string WorkerTaskChange = "jim_worker_task_change";

        /// <summary>
        /// Raised when an Activity's progress or status changes (ObjectsProcessed, ObjectsToProcess,
        /// Message or Status columns). Payload: the Activity id as text.
        /// </summary>
        public const string ActivityProgress = "jim_activity_progress";

        /// <summary>
        /// Raised when a Password Synchronisation queue row is inserted, updated or deleted (#1635). Payload: the
        /// row's Connected System id as text. The Password Delivery Service listens here so a queued change, a
        /// retry from the queue page or a released hold is delivered within a second rather than on a poll.
        /// </summary>
        public const string PasswordChange = "jim_password_change";

        /// <summary>
        /// Raised when an Exchange queue row is inserted, updated or deleted (#2021). Payload: the row's Connected
        /// System id as text. The Exchange delivery lane listens here so a staged change or a retry from the queue
        /// page is delivered promptly rather than on a poll.
        /// </summary>
        public const string ExchangeChange = "jim_exchange_change";

        /// <summary>
        /// Raised when the Synchronisation Pause row is inserted, updated or deleted (#1619), that is, when
        /// synchronisation is paused or resumed or a pause counter changes. Payload: the operation as text
        /// (<c>insert</c>, <c>update</c> or <c>delete</c>). Consumers treat it as a hint and re-read the state.
        /// </summary>
        public const string SynchronisationStateChange = "jim_synchronisation_state_change";
    }

    /// <summary>
    /// Display names for Activities whose <c>TargetName</c> is a fixed, system-generated string rather than the
    /// name of the configuration object involved. Shared between the writer (JIM.Worker) and the portal's
    /// Activity category filter so the two cannot drift apart.
    /// </summary>
    public static class ActivityTargetNames
    {
        /// <summary>
        /// The housekeeping batch that deletes Metaverse Objects once their deletion grace period expires
        /// (<see cref="JIM.Models.Activities.ActivityTargetType.MetaverseObjectHousekeeping"/>).
        /// </summary>
        public const string ScheduledMetaverseObjectDeletion = "Scheduled Metaverse Object Deletion";
    }
}