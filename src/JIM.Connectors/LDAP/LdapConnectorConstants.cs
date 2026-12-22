// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Connectors.LDAP;

internal static class LdapConnectorConstants
{
    /// <summary>
    /// The attribute carrying an entry's object classes. JIM computes its value on export rather than an
    /// administrator flowing it; see <c>ObjectTypeTags.Keys.ClassMembershipAttribute</c>.
    /// </summary>
    internal const string ObjectClassAttributeName = "objectClass";

    internal static string SETTING_AUTH_TYPE_SIMPLE => "Simple";

    internal static string SETTING_AUTH_TYPE_NTLM => "NTLM";

    /// <summary>
    /// Indicates the directory is AD-DS.
    /// </summary>
    internal static string LDAP_CAP_ACTIVE_DIRECTORY_OID => "1.2.840.113556.1.4.800";

    /// <summary>
    /// Indicates the directory is AD-LDS.
    /// </summary>
    internal static string LDAP_CAP_ACTIVE_DIRECTORY_ADAM_OID => "1.2.840.113556.1.4.1851";

    /// <summary>
    /// Active Directory systemFlags value indicating a domain partition (NC).
    /// Domain partitions have systemFlags=3 which combines:
    /// - FLAG_ATTR_NOT_REPLICATED (1) - Not replicated to other DCs
    /// - FLAG_ATTR_REQ_PARTIAL_SET_MEMBER (2) - Required for partial attribute set
    /// Non-domain partitions (Configuration, Schema) have different values and should be hidden by default.
    /// </summary>
    internal const string SYSTEM_FLAGS_DOMAIN_PARTITION = "3";

    /// <summary>
    /// The Active Directory attribute holding an account's control flags, <see cref="UAC_ACCOUNTDISABLE"/> among them.
    /// </summary>
    internal const string UserAccountControlAttributeName = "userAccountControl";

    /// <summary>
    /// Active Directory userAccountControl flag for disabled accounts.
    /// When this bit is set (0x2), the account is disabled.
    /// </summary>
    internal const int UAC_ACCOUNTDISABLE = 0x2;

    /// <summary>
    /// Win32 ERROR_PASSWORD_RESTRICTIONS, which Active Directory embeds in its diagnostic message when it refuses a
    /// password for failing the policy in force for the account, and when it refuses to create or enable an account
    /// that has no password at all (#2039).
    /// </summary>
    internal const string AD_ERROR_PASSWORD_RESTRICTIONS = "0000052D";

    /// <summary>
    /// Active Directory userAccountControl flag for passwords that never expire.
    /// When this bit is set (0x10000), the account's password is exempt from the password age policy.
    /// It is mutually exclusive with pwdLastSet = 0 ("must change at next sign-in"): an account cannot both be
    /// required to change its password and be exempt from expiry, which is why JIM models the two as one
    /// tri-state choice rather than two independent switches.
    /// </summary>
    internal const int UAC_DONT_EXPIRE_PASSWORD = 0x10000;

    /// <summary>
    /// Active Directory systemFlags bit indicating a constructed (computed) attribute.
    /// Constructed attributes are calculated by the directory server on the fly and cannot be written to.
    /// Examples: canonicalName, tokenGroups, primaryGroupToken, allowedAttributes.
    /// </summary>
    internal const int SYSTEM_FLAGS_CONSTRUCTED = 0x00000004;

    // LDAPS settings
    internal const int DEFAULT_LDAPS_PORT = 636;
    internal const int DEFAULT_LDAP_PORT = 389;

    // Active Directory Global Catalog ports (#1940): searched for forest-wide values by the uniqueness probe.
    internal const int GLOBAL_CATALOG_PORT = 3268;
    internal const int GLOBAL_CATALOG_SSL_PORT = 3269;

    // How long to wait for a connection when the administrator has not said, in seconds.
    internal const int DEFAULT_CONNECTION_TIMEOUT_SECONDS = 10;

    // Retry settings
    internal const int DEFAULT_MAX_RETRIES = 3;
    internal const int DEFAULT_RETRY_DELAY_MS = 1000;

    // Import concurrency settings
    // Controls the number of parallel LDAP connections used during OpenLDAP/Generic directory imports.
    // Each connection handles one container+objectType combo independently, bypassing the RFC 2696
    // connection-scoped paging cookie limitation. Not used for AD directories (which multiplex on
    // a single connection). Typical deployments have 2-6 combos, so even low concurrency values
    // eliminate the serialisation bottleneck. Higher values add connection overhead with diminishing returns.
    internal const int DEFAULT_IMPORT_CONCURRENCY = 4;
    internal const int MAX_IMPORT_CONCURRENCY = 64;

    // Export concurrency settings
    internal const int DEFAULT_EXPORT_CONCURRENCY = 4;
    internal const int MAX_EXPORT_CONCURRENCY = 64;

    // Export modify batch size settings
    // Controls the maximum number of values per multi-valued attribute modification in a single LDAP ModifyRequest.
    // Large batch sizes can exceed LDAP server limits (especially Samba AD) causing partial or failed operations.
    // Default of 1000 balances throughput vs compatibility:
    // - Each member DN is typically 60-150 bytes, so 1000 values ≈ 60-150 KB payload; well within AD's
    //   5,000-operation transaction limit and default LDAP message size limits (AD MaxReceiveBuffer ~10 MB)
    // - Round trips matter more than payload: some servers rewrite the whole entry per modify (OpenLDAP MDB),
    //   so per-modify cost grows with the entry's current value count and small batches make large-group
    //   exports quadratic. A 500,000-member group is 500 requests at 1000/batch vs 5,000 at 100/batch.
    // - Compatible with Samba AD, Microsoft AD, OpenLDAP, and 389DS; constrained servers can lower the
    //   "Modify Batch Size" Connected System setting (minimum 10)
    internal const int DEFAULT_MODIFY_BATCH_SIZE = 1000;
    internal const int MIN_MODIFY_BATCH_SIZE = 10;
    internal const int MAX_MODIFY_BATCH_SIZE = 5000;

    /// <summary>
    /// Page size for the connector's own metadata searches (the schema's classes and attributes, a partition's
    /// containers, the forest's domain controllers), sent as a non-critical paged-results control wherever the
    /// directory pages (see <see cref="LdapPagedSearch"/>). Active Directory refuses an unpaged search with
    /// sizeLimitExceeded once it would exceed MaxPageSize (1,000 by default) and caps each page at that same limit,
    /// so 1,000 reads a stock forest's 1,500-odd attributeSchema entries in two pages and is never turned away.
    /// </summary>
    internal const int METADATA_SEARCH_PAGE_SIZE = 1000;

    /// <summary>
    /// LDAP_SERVER_SHOW_DELETED_OID - Server control that allows searching for deleted (tombstone) objects.
    /// When included in a search request, the directory returns objects from the Deleted Objects container.
    /// Required for delta import deletion detection in Active Directory.
    /// </summary>
    internal const string LDAP_SERVER_SHOW_DELETED_OID = "1.2.840.113556.1.4.417";

    /// <summary>
    /// LDAP_SERVER_PERMISSIVE_MODIFY_OID - Server control under which a modify that adds a value already present, or
    /// deletes one already absent, succeeds instead of being rejected. Without it an LDAP modify is refused whole for
    /// one such value, and none of the others it carries are applied. Sent only where the directory advertises it in
    /// its rootDSE supportedControl: Active Directory and Samba AD do (Samba honours it for adds but still refuses the
    /// removal of an absent member); OpenLDAP implements it for adds but does not advertise it, and 389 Directory
    /// Server refuses it (unavailableCriticalExtension).
    /// </summary>
    internal const string LDAP_SERVER_PERMISSIVE_MODIFY_OID = "1.2.840.113556.1.4.1413";

    /// <summary>
    /// Attribute names where Active Directory's SAM layer enforces single-valued behaviour despite the
    /// LDAP schema declaring them as multi-valued. This applies to all SAM-managed object classes
    /// (user, group, computer, samDomain, samServer, inetOrgPerson).
    /// <para>
    /// In both Microsoft AD and Samba AD, the Security Account Manager (SAM) rejects attempts to write
    /// more than one value to these attributes on security principals. The LDAP schema says multi-valued
    /// (no SINGLE-VALUE constraint per RFC 4519), but the SAM layer silently enforces single-valued
    /// semantics. Generic LDAP directories (OpenLDAP, 389DS) treat these as genuinely multi-valued.
    /// </para>
    /// <para>
    /// Currently only 'description' has this behaviour. All other SAM-managed attributes (sAMAccountName,
    /// userPrincipalName, cn, etc.) are already declared as single-valued in the LDAP schema itself.
    /// </para>
    /// </summary>
    internal static readonly HashSet<string> SAM_ENFORCED_SINGLE_VALUED_ATTRIBUTES = new(StringComparer.OrdinalIgnoreCase)
    {
        "description"
    };

    /// <summary>
    /// LDAP object class names managed by Active Directory's Security Account Manager (SAM).
    /// These classes have SAM-layer attribute plurality enforcement that differs from the LDAP schema.
    /// Includes both structural classes and their common subclasses.
    /// </summary>
    internal static readonly HashSet<string> SAM_MANAGED_OBJECT_CLASSES = new(StringComparer.OrdinalIgnoreCase)
    {
        "user",
        "computer",
        "inetOrgPerson",
        "group",
        "samDomain",
        "samServer"
    };

    // Group placeholder member settings
    // The groupOfNames object class (RFC 4519) requires at least one member value (MUST constraint).
    // When a group has no real members, a placeholder DN is used to satisfy this constraint.
    // This applies to OpenLDAP and Generic directories — AD/Samba AD use the 'group' class which has no such constraint.
    internal const string DEFAULT_GROUP_PLACEHOLDER_MEMBER_DN = "cn=placeholder";

    /// <summary>
    /// Where a draft-good-ldap-changelog conventionally lives when the rootDSE does not say (389 Directory
    /// Server's Retro Changelog plug-in, and most others, put it here).
    /// </summary>
    internal const string DEFAULT_CHANGELOG_DN = "cn=changelog";

    /// <summary>
    /// 389 Directory Server's Retro Changelog plug-in entry, whose <see cref="RETRO_CHANGELOG_LOG_DELETED_ATTRIBUTE"/>
    /// decides whether a delete record carries the deleted entry (in its <c>changes</c> attribute, as LDIF). Off by
    /// default, and a change needs a restart of the directory to take effect.
    /// </summary>
    internal const string RETRO_CHANGELOG_PLUGIN_DN = "cn=Retro Changelog Plugin,cn=plugins,cn=config";

    /// <summary>The switch on <see cref="RETRO_CHANGELOG_PLUGIN_DN"/>: <c>on</c> when delete records carry the deleted entry.</summary>
    internal const string RETRO_CHANGELOG_LOG_DELETED_ATTRIBUTE = "nsslapd-log-deleted";

    internal const string SETTING_GROUP_PLACEHOLDER_MEMBER_DN = "Group Placeholder Member DN";

    /// <summary>
    /// The attribute JIM sets to disable an account when an export Synchronisation Rule deprovisions it with Disable
    /// (#3355), in place of the directory type's built-in method. Optional; set together with
    /// <see cref="SETTING_DISABLE_VALUE"/>. The same name v1.0.0's setting had, so an upgrade carries it across.
    /// </summary>
    internal const string SETTING_DISABLE_ATTRIBUTE = "Disable Attribute";

    /// <summary>The value written to <see cref="SETTING_DISABLE_ATTRIBUTE"/> to disable an account (#3355).</summary>
    internal const string SETTING_DISABLE_VALUE = "Disable Value";

    /// <summary>
    /// The value written to <see cref="SETTING_DISABLE_ATTRIBUTE"/> to re-enable a returning person's account (#3356).
    /// Optional: when empty the attribute is removed.
    /// </summary>
    internal const string SETTING_ENABLE_VALUE = "Enable Value";

    /// <summary>
    /// The Connected System setting holding the identity JIM binds as: a DN on OpenLDAP, a DOMAIN\name or UPN on
    /// Active Directory. Named in the message an import gives when the directory limits that identity's searches.
    /// </summary>
    internal const string SETTING_USERNAME = "Username";

    /// <summary>
    /// The domain controller every connection is pinned to, when set: the setting directory server discovery fills.
    /// </summary>
    internal const string SETTING_PREFERRED_DOMAIN_CONTROLLER = "Preferred Domain Controller";

    /// <summary>
    /// The Exchange heading's checkbox (#2021): whether this Connected System makes the objects it provisions Exchange
    /// recipients. Active Directory only, and behind the Exchange recipients feature flag while it is built.
    /// </summary>
    internal const string SETTING_MANAGE_EXCHANGE_RECIPIENTS = "Manage Exchange recipients";

    /// <summary>
    /// The Exchange server whose remote PowerShell endpoint JIM signs in to (#2021): a host name, or a full http:// or
    /// https:// address. Required while Exchange recipients are managed.
    /// </summary>
    internal const string SETTING_EXCHANGE_SERVER = "Exchange server";

    /// <summary>
    /// LDAP object classes that require at least one member value (MUST constraint on the member attribute).
    /// When exporting to directories using these classes, a placeholder member is injected
    /// to satisfy the schema constraint when the group would otherwise be empty.
    /// </summary>
    internal static readonly HashSet<string> MUST_MEMBER_OBJECT_CLASSES = new(StringComparer.OrdinalIgnoreCase)
    {
        "groupOfNames",
        "groupOfUniqueNames"
    };
}