// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;

namespace JIM.Application.Services;

/// <summary>
/// Decides how consequential a configuration change is, so JIM knows whether to demand confirmation,
/// offer a preview, or say nothing. Classification is a pure function over the diff that
/// <see cref="ConfigurationDiffService"/> already computes on every configuration save; nothing extra
/// is diffed or intercepted.
///
/// **The classification tables here and the tables in engineering/CONFIGURATION_CHANGE_CLASSIFICATION.md
/// must agree.** That document is the reviewable source of truth and carries the reason for every
/// decision; this file is its executable mirror. When you add a configuration property, classify it in
/// both. There is deliberately no default class: an unclassified key throws, and
/// ConfigurationChangeClassificationCompletenessTests turns that into a build failure naming the key,
/// rather than letting the map rot into a framework that warns about the wrong things.
///
/// Keys are matched per object type without path qualification, because no key within a single object
/// type currently carries two different classes. Where a key does repeat (a `name` on a Run Profile and
/// on a Partition), both occurrences share a class, so the flat lookup is unambiguous. If a future
/// property introduces a genuine collision, split it into a path-qualified entry rather than picking
/// one class for both.
/// </summary>
public static class ConfigurationChangeClassifier
{
    private const ConfigurationChangeClass A = ConfigurationChangeClass.Destructive;
    private const ConfigurationChangeClass B = ConfigurationChangeClass.SyncAffecting;
    private const ConfigurationChangeClass C = ConfigurationChangeClass.Cosmetic;

    /// <summary>
    /// Object types that take no part in synchronisation, classified wholly Class C. The reason for
    /// each is recorded in engineering/CONFIGURATION_CHANGE_CLASSIFICATION.md; no property within them
    /// could be anything other than cosmetic or operational, so they need no per-key table.
    /// </summary>
    private static readonly HashSet<string> WhollyCosmeticObjectTypes = new(StringComparer.Ordinal)
    {
        ConfigurationSnapshotService.ScheduleObjectType,
        ConfigurationSnapshotService.TrustedCertificateObjectType,
        ConfigurationSnapshotService.ApiKeyObjectType,
        ConfigurationSnapshotService.RoleObjectType,
        ConfigurationSnapshotService.PredefinedSearchObjectType,
        ConfigurationSnapshotService.ConnectorDefinitionObjectType,
        ConfigurationSnapshotService.ExampleDataSetObjectType,
        ConfigurationSnapshotService.ExampleDataTemplateObjectType
    };

    private static readonly Dictionary<string, ConfigurationChangeClass> SyncRuleKeys = new(StringComparer.Ordinal)
    {
        // The rule itself.
        ["synchronisationRule"] = C,
        ["name"] = C,
        ["description"] = C,
        ["direction"] = B,
        ["enabled"] = B,
        // Why a rule or an Attribute Flow was disabled on the administrator's behalf (#1485). It records the reason
        // and changes nothing about what synchronises; the toggle beside it (`enabled`) carries the class.
        ["disabledReason"] = C,
        ["provisionToConnectedSystem"] = B,
        ["projectToMetaverse"] = B,
        ["outboundDeprovisionAction"] = A,
        ["inboundOutOfScopeAction"] = A,
        ["outboundOutOfScopeAction"] = A,
        ["reEnableOnReturn"] = B,
        ["enforceState"] = B,
        ["connectedSystemId"] = B,
        ["connectedSystemObjectTypeId"] = B,
        ["metaverseObjectTypeId"] = B,

        // Initial Password: changes whether JIM sets a password on the accounts this rule provisions, and what
        // that password looks like. Sync-affecting rather than destructive: it alters what JIM writes to newly
        // created accounts, and destroys nothing that existed before.
        ["initialPassword"] = B,
        ["expiryBehaviour"] = B,
        ["enableAccount"] = B,
        ["style"] = B,
        ["length"] = B,
        ["minimumUppercase"] = B,
        ["minimumLowercase"] = B,
        ["minimumDigits"] = B,
        ["minimumSymbols"] = B,
        ["permittedSymbols"] = B,
        ["wordCount"] = B,
        ["wordSeparator"] = B,
        ["wordCapitalisation"] = B,
        ["appendedDigitCount"] = B,
        ["appendSymbol"] = B,
        ["excludeAmbiguousCharacters"] = B,

        // Attribute Flow: changes what values flow.
        ["attributeFlowRules"] = B,
        ["attributeFlowRule"] = B,
        ["targetMetaverseAttributeId"] = B,
        ["targetConnectedSystemAttributeId"] = B,
        ["inboundValueProcessing"] = B,
        ["caseNormalisation"] = B,
        ["priority"] = B,
        ["nullIsValue"] = B,
        ["initialExportOnly"] = B,
        ["keepUnique"] = B,

        // Unique Value Generation (#242): a generated mapping's base expression is an ordinary mapping source (see
        // below), so it needs no key of its own here; these are the uniqueness token and its settings. Every key
        // is Class B, never A: a token or base-expression change alters what a future object receives, but a value
        // already committed to an object is sticky and unaffected (PRD FR 10 and 29).
        // "connectedSystemId" (the exclusion's target) deliberately reuses the key already declared above, at the
        // same class, rather than being redeclared here.
        ["generation"] = B,
        ["tokenKind"] = B,
        ["suffixStyle"] = B,
        ["suffixStart"] = B,
        ["sequenceStart"] = B,
        ["sequenceIncrement"] = B,
        ["fixedWidth"] = B,
        ["onWidthExceeded"] = B,
        ["randomFormat"] = B,
        ["randomLength"] = B,
        ["separator"] = B,
        ["attemptLimit"] = B,
        ["neverReuse"] = B,
        ["collisionRemediation"] = B,
        ["exclusions"] = B,
        ["exclusion"] = B,

        // Mapping and matching sources: change the computed value.
        ["sources"] = B,
        ["source"] = B,
        ["order"] = B,
        ["metaverseAttributeId"] = B,
        ["connectedSystemAttributeId"] = B,
        ["expression"] = B,

        // Object Matching: changes which objects join.
        ["objectMatchingRules"] = B,
        ["objectMatchingRule"] = B,
        ["caseSensitive"] = B,

        // Scoping: changes which objects the rule applies to. What happens to those that leave scope
        // is governed by inboundOutOfScopeAction, which is Class A.
        ["objectScopingCriteriaGroups"] = B,
        ["group"] = B,
        ["childGroups"] = B,
        ["type"] = B,
        ["position"] = B,
        ["criteria"] = B,
        ["criterion"] = B,
        // A connection criterion ("Has user in PANOPLY AD"): which Object Type the object must be connected to.
        ["connectedObjectTypeId"] = B,
        ["comparisonType"] = B,
        ["stringValue"] = B,
        ["intValue"] = B,
        ["longValue"] = B,
        ["decimalValue"] = B,
        ["dateTimeValue"] = B,
        ["boolValue"] = B,
        ["guidValue"] = B,
        ["compareAs"] = B,
        ["valueMode"] = B,
        ["relativeCount"] = B,
        ["relativeUnit"] = B,
        ["relativeDirection"] = B,

        // Saved configuration test cases (#2055 Phase 4): a test case checks the configuration and changes nothing
        // that synchronises, so every key is Class C. "name" and "description" reuse the keys above, at the same class.
        ["testCases"] = C,
        ["testCase"] = C,
        ["testCaseKind"] = C,
        ["testCaseAttributeFlowId"] = C,
        ["testCaseObjectMatchingRuleId"] = C,
        ["testCaseRunAsOf"] = C,
        ["testCaseExpectation"] = C,
        ["testCaseInOrder"] = C,
        ["testCaseExpectedValues"] = C,
        ["testCaseInputs"] = C,
        ["testCaseConnections"] = C,
        ["testCaseConnectedObjectTypeId"] = C
    };

    private static readonly Dictionary<string, ConfigurationChangeClass> ConnectedSystemKeys = new(StringComparer.Ordinal)
    {
        // The system itself.
        ["connectedSystem"] = C,
        ["name"] = C,
        ["description"] = C,
        ["connectorDefinitionId"] = B,
        ["objectMatchingRuleMode"] = B,
        ["unresolvedReferenceHandling"] = B,
        ["maxExportParallelism"] = C,
        // How long an account provisioned into this system stays owed an initial password, and how long a queued
        // password change waits. It changes how long JIM keeps trying, never what it synchronises, so no Full
        // Synchronisation is implied.
        ["initialPasswordTimeToLive"] = C,
        // Whether JIM refuses to send a password over a connection it cannot confirm is encrypted (#1119).
        // Turning it on can stop passwords reaching this system altogether, which an administrator has to see;
        // it changes nothing about what JIM synchronises.
        ["requireSecureTransport"] = C,
        ["settingValues"] = B,
        // Every individual setting value, whatever the connector calls it. Connector settings are the connector's
        // instructions: where it reads from, what it filters, how it writes. One key covers them all because the
        // snapshot records them under one key (see ConfigurationSnapshotService.SettingValueNodeKey); a connector's
        // own setting names are an open key space and could never be enumerated here.
        ["settingValue"] = B,

        // Password Synchronisation (#1119). These govern whether and how queued password changes are delivered to
        // this system; none of them change what JIM synchronises, so none imply a Full Synchronisation. Enabling
        // delivery is the consequential one: it releases every password change that accumulated while the system
        // was switched off, which reaches a live directory.
        ["passwordSynchronisation"] = C,
        ["enabled"] = C,
        ["targetObjectTypeId"] = C,
        ["maxRetries"] = C,
        ["retryBackoffBase"] = C,

        // Run Profiles.
        ["runProfiles"] = C,
        ["runProfile"] = C,
        ["runType"] = B,
        ["pageSize"] = C,
        ["filePath"] = B,
        ["partitionId"] = B,
        // Allow Object Type Changes (#2049). Switched on, the Full Import retires the held Connected System Object and
        // imports a new one of the new Object Type instead of refusing the change, so the run's outcome changes. Not
        // Class A: saving it deletes nothing, the retired object is disconnected by a later synchronisation under the
        // Deletion Rules (themselves Class A), and how many objects it touches depends on what a future import
        // returns, so no count could be stated at save time.
        ["allowObjectTypeChanges"] = B,
        // Verification Mode (SPEC-1082 D10): the Full Import skips nothing and reports any change a content-hash skip
        // would have missed. It changes how the import reads and what it reports, not what it imports.
        ["verifyImportContentHashes"] = C,
        // Run Profile Safeguards (#1618). A limit decides whether a run goes ahead with what it was going to do:
        // relaxing one lets through a mass export or a mass detected deletion that it would have stopped, the same
        // shape as relaxing Partition Validation Mode, and tightening one can stop a run's changes altogether.
        ["maxCreates"] = B,
        ["maxUpdates"] = B,
        ["maxDeletes"] = B,
        ["maxDetectedDeletions"] = B,
        ["maxDetectedDeletionsPercent"] = B,

        // Connected System schema. Deselecting an Object Type removes its Connected System Objects.
        ["objectTypes"] = B,
        ["objectType"] = B,
        ["selected"] = A,
        ["removeContributedAttributesOnObsoletion"] = B,
        ["attributes"] = B,
        ["attribute"] = B,
        ["type"] = B,
        ["attributePlurality"] = B,
        ["isExternalId"] = B,
        ["isSecondaryExternalId"] = B,
        ["writability"] = B,
        // How identity comparisons treat the attribute's text (#2051), and the step of time export sends and compares
        // its dates at (#2153): both change what JIM decides is the same value.
        ["caseExact"] = B,
        ["dateTimeResolution"] = B,

        // Simple Mode Object Matching Rules, which attach to a Connected System Object Type rather than to a
        // Synchronisation Rule. Same keys, same classes as the Advanced Mode table above: they change which objects
        // join to which.
        ["objectMatchingRules"] = B,
        ["objectMatchingRule"] = B,
        ["order"] = B,
        ["caseSensitive"] = B,
        ["metaverseObjectTypeId"] = B,
        ["targetMetaverseAttributeId"] = B,
        ["sources"] = B,
        ["source"] = B,
        ["connectedSystemAttributeId"] = B,
        ["expression"] = B,

        // Partitions and containers. Deselecting a partition removes the objects imported from it, which `selected`
        // above classifies Class A. A *container's* selection is not a scalar at all: the snapshot records only the
        // containers the administrator selected, so selecting or deselecting one shows up as an item appearing in or
        // disappearing from `containers`. Every scalar inside a container (its name, external id and hidden flag) is
        // genuinely cosmetic; it is the container's *removal* that is destructive, which ConnectedSystemRemovalKeys
        // below classifies. See engineering/CONFIGURATION_CHANGE_CLASSIFICATION.md for why the discovered tree is not
        // captured whole.
        ["partitions"] = B,
        ["partition"] = B,
        ["externalId"] = C,
        ["containers"] = C,
        ["container"] = C,
        ["hidden"] = C,
        // The one container scalar that is not cosmetic. Narrowing a container from Subtree to OneLevel takes every
        // object below its own level out of scope, which is the container-removal case reached by a different route,
        // so it carries that case's class. Widening is over-classified as a result: the classifier decides on the key
        // and how it changed, never on the values, and splitting this one key by direction would mean threading values
        // through both the classifier and the preflight, whose agreement is the invariant
        // ContainerSelectionClassificationTests exists to hold. Over-warning on a deliberate, administrator-made
        // widening is the safer side of that trade; the consequence text distinguishes the two directions.
        ["scope"] = A,
        // Carving a container out of a selection above it takes its objects out of scope, reaching the same place as
        // deselecting the container by a third route. Over-classified on clearing the exclusion for the same reason
        // scope is over-classified on widening, and distinguished the same way in the consequence text.
        ["excluded"] = A,

        // Saved configuration test cases of Simple mode Object Matching Rules (#2055 Phase 4), Class C as on a
        // Synchronisation Rule. "name" and "description" reuse the keys above, at the same class.
        ["testCases"] = C,
        ["testCase"] = C,
        ["testCaseKind"] = C,
        ["testCaseAttributeFlowId"] = C,
        ["testCaseObjectMatchingRuleId"] = C,
        ["testCaseRunAsOf"] = C,
        ["testCaseExpectation"] = C,
        ["testCaseInOrder"] = C,
        ["testCaseExpectedValues"] = C,
        ["testCaseInputs"] = C,
        ["testCaseConnections"] = C,
        ["testCaseConnectedObjectTypeId"] = C
    };

    /// <summary>
    /// Keys whose *removal* is more consequential than any other change to them, classified for that case alone.
    /// Everything else about the key keeps the class in <see cref="ConnectedSystemKeys"/>.
    ///
    /// Only containers need this so far, and they need it because their selection is expressed by presence rather
    /// than by a flag. Deselecting a container takes every object imported through it out of scope, which is exactly
    /// what deselecting a partition or a Connected System Object Type does, and both of those are Class A via their
    /// `selected` scalar. Classifying the container key Class A outright would instead make a directory-side OU
    /// rename destructive, which would train administrators to dismiss the warning that matters.
    /// </summary>
    private static readonly Dictionary<string, ConfigurationChangeClass> ConnectedSystemRemovalKeys = new(StringComparer.Ordinal)
    {
        ["container"] = A
    };

    /// <summary>
    /// Keys whose *appearance* is less consequential than a change to them, classified for that case alone.
    /// Everything else about the key keeps the class in <see cref="ConnectedSystemKeys"/>.
    ///
    /// Only a container's own import-scope scalars need this. The snapshot holds the containers that state something,
    /// so selecting a container brings its whole node into the snapshot, scope and exclusion included; those scalars
    /// arrive as additions. Nothing has left scope in that case, and the selection itself is already classified as a
    /// container appearing. Without this, selecting any container at all would be reported as destructive, which is
    /// precisely the "warn about the wrong things" failure the removal table above exists to avoid.
    /// </summary>
    private static readonly Dictionary<string, ConfigurationChangeClass> ConnectedSystemAdditionKeys = new(StringComparer.Ordinal)
    {
        ["scope"] = B,
        // A container's selection became a scalar when containers stopped being captured by selection alone: a
        // container held in the snapshot only as the path to a statement below it is present without being selected,
        // so its selection arriving is a container coming into scope, not one leaving it. `excluded` is deliberately
        // absent from this table: it is recorded by presence, so its arrival IS the carve-out, and it keeps the
        // destructive class above.
        ["selected"] = B
    };

    private static readonly Dictionary<string, ConfigurationChangeClass> MetaverseObjectTypeKeys = new(StringComparer.Ordinal)
    {
        ["metaverseObjectType"] = C,
        ["name"] = C,
        ["pluralName"] = C,
        ["builtIn"] = C,
        ["icon"] = C,
        ["deletionRule"] = A,
        ["deletionTriggerMode"] = A,
        ["deletionGracePeriod"] = A,
        ["deletionTriggerConnectedSystemIds"] = A,
        // One Connected System within that list. Adding a trigger makes objects already disconnected from it eligible
        // for deletion, so an individual entry carries the collection's class rather than a lesser one.
        ["connectedSystemId"] = A,
        ["attributes"] = B,
        ["attribute"] = B,
        ["attributeId"] = B
    };

    private static readonly Dictionary<string, ConfigurationChangeClass> MetaverseAttributeKeys = new(StringComparer.Ordinal)
    {
        ["metaverseAttribute"] = C,
        ["name"] = C,
        ["type"] = B,
        ["attributePlurality"] = B,
        ["builtIn"] = C,
        ["renderingHint"] = C,
        ["metaverseObjectTypes"] = B,
        ["metaverseObjectType"] = B,
        ["metaverseObjectTypeId"] = B,
        ["standardMappings"] = C,
        ["standardMapping"] = C,
        ["standard"] = C,
        ["counterpartName"] = C,
        ["notes"] = C
    };

    /// <summary>
    /// A Service Setting snapshot's structural nodes are metadata; only the value node carries meaning,
    /// and its significance depends on which setting it is. Classified by setting key in
    /// <see cref="ServiceSettingKeys"/>.
    /// </summary>
    private static readonly Dictionary<string, ConfigurationChangeClass> ServiceSettingNodeKeys = new(StringComparer.Ordinal)
    {
        ["serviceSetting"] = C,
        ["key"] = C,
        ["displayName"] = C,
        ["category"] = C,
        ["valueType"] = C,
        ["defaultValue"] = C,
        ["overridden"] = C
        // "value" is deliberately absent: it is classified by setting key, not by node key.
    };

    /// <summary>
    /// Classification of a Service Setting's value, by setting key. Nearly every setting is
    /// operational; PartitionValidationMode is the exception, because relaxing it lets a Run Profile
    /// whose partition is missing import zero objects, which a full import then reads as everything
    /// having disappeared.
    /// </summary>
    private static readonly Dictionary<string, ConfigurationChangeClass> ServiceSettingKeys = new(StringComparer.Ordinal)
    {
        [Constants.SettingKeys.PartitionValidationMode] = B,
        [Constants.SettingKeys.SyncPageSize] = C,
        [Constants.SettingKeys.PostClearReconciliationMaxMissingPercent] = C,

        // Where a configuration change preview is evaluated, not what it evaluates. Moving the threshold changes
        // how quickly a preview comes back, never what it says; both dispatch paths run the same orchestration.
        [Constants.SettingKeys.ConfigurationChangePreviewWorkerThreshold] = C,

        // When a preview asks before capping its drill-down rows. Summary counts are exact whatever the answer, so
        // this moves how much of a preview can be inspected and how much storage it uses, never what it reports.
        [Constants.SettingKeys.ConfigurationChangePreviewFullDataSetPromptThreshold] = C,
        [Constants.SettingKeys.HistoryRetentionPeriod] = C,
        [Constants.SettingKeys.ConfigurationChangeRetentionPeriod] = C,
        [Constants.SettingKeys.SecurityEventRetentionPeriod] = C,
        [Constants.SettingKeys.PasswordEventRetentionPeriod] = C,
        [Constants.SettingKeys.HistoryCleanupBatchSize] = C,
        [Constants.SettingKeys.ChangeTrackingCsoChangesEnabled] = C,
        [Constants.SettingKeys.ChangeTrackingMvoChangesEnabled] = C,
        [Constants.SettingKeys.ChangeTrackingConfigurationChangesEnabled] = C,
        [Constants.SettingKeys.ChangeTrackingSyncOutcomesLevel] = C,
        [Constants.SettingKeys.SsoAuthority] = C,
        [Constants.SettingKeys.SsoClientId] = C,
        [Constants.SettingKeys.SsoSecret] = C,
        [Constants.SettingKeys.SsoApiScope] = C,
        [Constants.SettingKeys.SsoValidAlgorithms] = C,
        [Constants.SettingKeys.SsoClaimType] = C,
        [Constants.SettingKeys.SsoMvAttribute] = C,
        [Constants.SettingKeys.SsoEnableLogOut] = C,
        [Constants.SettingKeys.EncryptionKeyPath] = C,
        [Constants.SettingKeys.RateLimitingEnabled] = C,
        [Constants.SettingKeys.RateLimitingAuthenticatedRequestsPerMinute] = C,
        [Constants.SettingKeys.RateLimitingUnauthenticatedRequestsPerMinute] = C,
        [Constants.SettingKeys.RateLimitingScimServiceProviderRequestsPerMinute] = C,
        [Constants.SettingKeys.ProgressUpdateInterval] = C,
        [Constants.SettingKeys.ServiceName] = C,
        [Constants.SettingKeys.StaleTaskTimeout] = C,

        // Internal settings, not surfaced for administrators to edit, but classified so the
        // completeness test covers every key Constants.SettingKeys declares.
        [Constants.SettingKeys.ConfigurationChangeHashKey] = C,
        [Constants.SettingKeys.ServiceId] = C
    };

    /// <summary>
    /// Classifies a configuration change by the highest class among the properties that actually
    /// changed. Returns <see cref="ConfigurationChangeClass.NotClassified"/> when nothing changed.
    /// </summary>
    /// <param name="diff">The diff between the previous and proposed snapshots.</param>
    /// <param name="objectKey">
    /// The Service Setting's key, required only when classifying a Service Setting change; ignored for
    /// every other object type.
    /// </param>
    public static ConfigurationChangeClass Classify(ConfigurationDiff diff, string? objectKey = null)
    {
        ArgumentNullException.ThrowIfNull(diff);

        if (!diff.HasChanges || diff.Root == null)
            return ConfigurationChangeClass.NotClassified;

        return ClassifyNode(diff.ObjectType, diff.Root, objectKey);
    }

    /// <summary>
    /// Classifies one part of a diff (a top-level section of the configuration, say) by the highest class among the
    /// properties in it that actually changed. <see cref="ConfigurationChangeClass.NotClassified"/> when none did. How
    /// <see cref="Classify"/> judges the whole, applied to a branch, so the part and the whole cannot be graded by two
    /// different rules.
    /// </summary>
    /// <param name="objectType">The snapshot's object type.</param>
    /// <param name="node">The diff node to classify, with everything beneath it.</param>
    /// <param name="objectKey">The Service Setting's key, required only for a Service Setting; ignored otherwise.</param>
    public static ConfigurationChangeClass ClassifyNode(string objectType, ConfigurationDiffNode node, string? objectKey = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(objectType);
        ArgumentNullException.ThrowIfNull(node);

        // Projected rather than mapped inside the loop, and lazily, so the break below still stops the
        // enumeration at the first Destructive key.
        var highest = ConfigurationChangeClass.NotClassified;
        foreach (var nodeClass in CollectChangedKeys(node)
                     .Select(changed => ClassifyKey(objectType, changed.Key, objectKey, changed.ChangeType)))
        {
            if (nodeClass > highest)
                highest = nodeClass;

            // Destructive is the ceiling; no later key can raise it further.
            if (highest == ConfigurationChangeClass.Destructive)
                break;
        }

        return highest;
    }

    /// <summary>
    /// Classifies a single snapshot node key within an object type. Throws when the key has no explicit
    /// classification, which is what turns an unclassified new property into a test failure rather than
    /// a silent wrong answer.
    /// </summary>
    /// <param name="objectType">The snapshot's object type.</param>
    /// <param name="nodeKey">The snapshot node key, e.g. "outboundDeprovisionAction".</param>
    /// <param name="objectKey">The Service Setting's key; required only for Service Settings, ignored otherwise.</param>
    /// <param name="changeType">
    /// How the node changed. Only <see cref="ConfigurationDiffChangeType.Removed"/> alters the answer, and only for
    /// the handful of keys whose removal means more than any other change to them (see
    /// <see cref="ConnectedSystemRemovalKeys"/>). Defaults to Modified, which is the class of the key itself.
    /// </param>
    public static ConfigurationChangeClass ClassifyKey(string objectType, string nodeKey, string? objectKey = null,
        ConfigurationDiffChangeType changeType = ConfigurationDiffChangeType.Modified)
    {
        ArgumentException.ThrowIfNullOrEmpty(objectType);
        ArgumentException.ThrowIfNullOrEmpty(nodeKey);

        if (WhollyCosmeticObjectTypes.Contains(objectType))
            return ConfigurationChangeClass.Cosmetic;

        if (objectType == ConfigurationSnapshotService.ServiceSettingObjectType)
            return ClassifyServiceSettingNode(nodeKey, objectKey);

        if (changeType == ConfigurationDiffChangeType.Removed &&
            RemovalTableFor(objectType) is { } removalTable &&
            removalTable.TryGetValue(nodeKey, out var removalClass))
        {
            return removalClass;
        }

        if (changeType == ConfigurationDiffChangeType.Added &&
            AdditionTableFor(objectType) is { } additionTable &&
            additionTable.TryGetValue(nodeKey, out var additionClass))
        {
            return additionClass;
        }

        var table = TableFor(objectType);
        if (table.TryGetValue(nodeKey, out var result))
            return result;

        throw new InvalidOperationException(
            $"Configuration property '{nodeKey}' on '{objectType}' has no classification. Add it to " +
            $"{nameof(ConfigurationChangeClassifier)} and to the matching table in " +
            "engineering/CONFIGURATION_CHANGE_CLASSIFICATION.md. There is no default class by design.");
    }

    /// <summary>
    /// True when the object type is classified wholly Class C, so its individual properties need no
    /// entry. Exposed for the completeness tests.
    /// </summary>
    public static bool IsWhollyCosmetic(string objectType) => WhollyCosmeticObjectTypes.Contains(objectType);

    private static ConfigurationChangeClass ClassifyServiceSettingNode(string nodeKey, string? objectKey)
    {
        if (ServiceSettingNodeKeys.TryGetValue(nodeKey, out var structural))
            return structural;

        if (nodeKey != "value")
        {
            throw new InvalidOperationException(
                $"Service Setting snapshot node '{nodeKey}' has no classification. Add it to " +
                $"{nameof(ConfigurationChangeClassifier)} and to engineering/CONFIGURATION_CHANGE_CLASSIFICATION.md.");
        }

        // The value node's significance is the setting's, not the node's.
        if (string.IsNullOrEmpty(objectKey))
        {
            throw new InvalidOperationException(
                "Classifying a Service Setting value requires the setting key; none was supplied.");
        }

        if (ServiceSettingKeys.TryGetValue(objectKey, out var settingClass))
            return settingClass;

        // Every feature flag (#1781) classifies as Class C, rather than needing an entry per key: a flag is by
        // definition a reversible, default-off switch for a not-yet-final capability, so toggling one carries no
        // more weight than any other operational setting. Unlike the hand-maintained table above, this scales with
        // FeatureFlagCatalogue automatically, so a newly added flag is never silently unclassified.
        if (FeatureFlagCatalogue.All.Any(flag => flag.Key == objectKey))
            return C;

        throw new InvalidOperationException(
            $"Service Setting '{objectKey}' has no classification. Add it to " +
            $"{nameof(ConfigurationChangeClassifier)} and to engineering/CONFIGURATION_CHANGE_CLASSIFICATION.md. " +
            "There is no default class by design.");
    }

    private static Dictionary<string, ConfigurationChangeClass> TableFor(string objectType) => objectType switch
    {
        var t when t == ConfigurationSnapshotService.SyncRuleObjectType => SyncRuleKeys,
        var t when t == ConfigurationSnapshotService.ConnectedSystemObjectType => ConnectedSystemKeys,
        var t when t == ConfigurationSnapshotService.MetaverseObjectTypeObjectType => MetaverseObjectTypeKeys,
        var t when t == ConfigurationSnapshotService.MetaverseAttributeObjectType => MetaverseAttributeKeys,
        _ => throw new InvalidOperationException(
            $"Object type '{objectType}' has no classification table and is not declared wholly cosmetic. " +
            $"Add it to {nameof(ConfigurationChangeClassifier)} and to " +
            "engineering/CONFIGURATION_CHANGE_CLASSIFICATION.md.")
    };

    /// <summary>
    /// The removal-specific table for an object type, or null where the object type has no key whose removal is
    /// classified differently from any other change to it (which is every object type but the Connected System).
    /// </summary>
    private static Dictionary<string, ConfigurationChangeClass>? RemovalTableFor(string objectType) =>
        objectType == ConfigurationSnapshotService.ConnectedSystemObjectType ? ConnectedSystemRemovalKeys : null;

    private static Dictionary<string, ConfigurationChangeClass>? AdditionTableFor(string objectType) =>
        objectType == ConfigurationSnapshotService.ConnectedSystemObjectType ? ConnectedSystemAdditionKeys : null;

    /// <summary>
    /// Walks the diff tree yielding every node that actually changed, with how it changed: a removal can carry a
    /// different class from a modification of the same key. Unchanged branches are skipped entirely, so a save that
    /// touched one field does not drag its siblings into the classification.
    /// </summary>
    private static IEnumerable<(string Key, ConfigurationDiffChangeType ChangeType)> CollectChangedKeys(ConfigurationDiffNode node)
    {
        if (node.ChangeType != ConfigurationDiffChangeType.Unchanged)
            yield return (node.Key, node.ChangeType);

        if (node.Children == null)
            yield break;

        foreach (var changed in node.Children.SelectMany(CollectChangedKeys))
            yield return changed;
    }
}
