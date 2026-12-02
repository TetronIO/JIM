// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Logic;

namespace JIM.Application.Services;

/// <summary>
/// Decides whether a saved configuration change must be recorded as awaiting synchronisation, and how the record reads
/// (#2615). A pure function of what configuration change capture reported: the part of the feature with a judgement in
/// it, kept apart from the saves that ask so each rule is testable on its own.
/// <para>
/// The decision is graded by the existing classification (<see cref="ConfigurationChangeClassifier"/>), not a second
/// scheme: a Sync-affecting or Destructive change is recorded, a Cosmetic one is not. Where JIM cannot grade the change
/// it records it. The two costs are not alike. Processing an Object Type's objects that did not need it costs time;
/// missing a change that did leaves objects wrong until someone happens to run a Full Synchronisation.
/// </para>
/// </summary>
internal static class ConfigurationChangeSynchronisationPolicy
{
    /// <summary>
    /// The snapshot key of a Synchronisation Rule's own on/off setting. Matched against the changed top-level keys, so an
    /// "enabled" nested in an Attribute Flow or the initial password is not mistaken for it.
    /// </summary>
    private const string EnabledKey = "enabled";

    /// <summary>
    /// Whether the change the capture reported must be carried to the objects that already exist.
    /// </summary>
    /// <param name="outcome">What configuration change capture found.</param>
    /// <param name="isInForce">Whether the saved configuration takes part in synchronisation: an enabled rule. It matters
    /// when a change was made to a rule that is switched off after the save, when there is no earlier version to compare
    /// with, and when nothing could be compared.</param>
    internal static bool RequiresSynchronisation(ConfigurationChangeCaptureOutcome outcome, bool isInForce)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        return outcome.Kind switch
        {
            // Identical to the latest version: there is nothing to carry.
            ConfigurationChangeCaptureKind.NoChange => false,

            // Graded. NotClassified is a changed property the classifier has no class for, which is a gap in JIM's
            // tables, not evidence that the change is harmless. A rule that is off after the save, and was off before it,
            // does nothing for the objects of its type whatever was edited in it: walking the type would cost a run
            // (28 minutes at 750,000 objects) and change nothing. Switching it off is the exception, because that does
            // change what the existing objects produce, and enabling it later is a change of its own.
            ConfigurationChangeCaptureKind.Changed => outcome.Class != ConfigurationChangeClass.Cosmetic
                                                      && (isInForce || outcome.ChangedKeys.Contains(EnabledKey)),

            // A first version: a rule just created reaches objects that already exist, but only if it is switched on. A
            // rule created disabled applies to nothing, and enabling it later is a Sync-affecting change of its own.
            ConfigurationChangeCaptureKind.Created => isInForce,

            // Nothing was compared, so a disabled rule may just have been enabled. Not knowing is a reason to record,
            // whether or not the rule looks to be in force.
            ConfigurationChangeCaptureKind.NotTracked or ConfigurationChangeCaptureKind.Failed => true,

            // A kind added later and not yet considered here: do the safe thing.
            _ => true
        };
    }

    /// <summary>
    /// Whether saving a Synchronisation Rule records its Connected System Object Type as awaiting synchronisation. The one
    /// question the rule saves ask, and the one the acknowledgement before them asks, from the same inputs: the rule's
    /// direction, whether it is enabled after the save, and what capture found. Only an import rule records: an export
    /// rule's change reaches existing objects through export evaluation, which runs on every Metaverse Object the import
    /// types' synchronisation reprocesses (plan decision 5), so a second mechanism would be redundant.
    /// </summary>
    /// <param name="rule">The rule as saved (or, before the save, as it is about to be).</param>
    /// <param name="outcome">What configuration change capture found for the save.</param>
    internal static bool RecordsAwaitingSynchronisation(SyncRule rule, ConfigurationChangeCaptureOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(rule);

        return rule.Direction == SyncRuleDirection.Import && RequiresSynchronisation(outcome, isInForce: rule.Enabled);
    }

    /// <summary>
    /// Whether saving a Simple Mode Object Matching Rule, or switching the matching mode, records a Connected System Object
    /// Type as awaiting synchronisation: the change must be one that alters what an import produces, and an enabled import
    /// rule must cover the type. Nothing synchronises the objects of any other type, so there is nothing to process, and
    /// enabling an import rule for it later is a change of its own.
    /// </summary>
    /// <param name="outcome">What configuration change capture found for the save.</param>
    /// <param name="enabledImportRuleCoversType">Whether an enabled import rule is on the Object Type.</param>
    internal static bool RecordsAwaitingSynchronisationForSimpleModeType(ConfigurationChangeCaptureOutcome outcome, bool enabledImportRuleCoversType)
    {
        // The Connected System capture compares the whole system, so a Created outcome says nothing about whether the
        // rule is new; the matching rule save itself is what is being recorded, and it is in force.
        return enabledImportRuleCoversType && RequiresSynchronisation(outcome, isInForce: true);
    }

    /// <summary>
    /// The top-level sections of an export rule's snapshot that <see cref="FlagsExportReview"/> reads, through
    /// <see cref="SyncRuleScopeState"/>: whether it is enabled, whether it provisions, its Scoping Criteria and its
    /// Deprovisioning Action. A change to any other section (an Attribute Flow, Enforce state) flags nothing, and so is left
    /// to a Full Synchronisation; the acknowledgement uses this to say which of the sections it names the review carries.
    /// </summary>
    internal static readonly IReadOnlySet<string> ExportReviewSectionKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "enabled",
        "provisionToConnectedSystem",
        "objectScopingCriteriaGroups",
        "outboundDeprovisionAction"
    };

    /// <summary>
    /// Whether saving an export Synchronisation Rule flags the Metaverse Objects of its type for review against every
    /// export rule, which the next synchronisation of any Connected System carries out (#1925, #1970). It does when the
    /// save can have moved objects into or out of the rule's scope, or changed what happens to those that leave it.
    /// Disabling a rule or switching provisioning off flags nothing: neither destroys what already exists. A save that
    /// leaves scope and the Deprovisioning Action alone (a rename, an Attribute Flow edit) flags nothing either.
    /// </summary>
    /// <param name="rule">The rule as saved (or, before the save, as it is about to be).</param>
    /// <param name="isNewRule">Whether the save creates the rule.</param>
    /// <param name="storedState">The rule's scope settings as stored before the save. A state that cannot be read (the rule
    /// vanished between the read and the save) is treated as a change: a needless review costs time, a missed one leaves
    /// objects wrongly provisioned.</param>
    internal static bool FlagsExportReview(SyncRule rule, bool isNewRule, SyncRuleScopeState? storedState)
    {
        ArgumentNullException.ThrowIfNull(rule);

        if (rule.Direction != SyncRuleDirection.Export || !rule.Enabled)
            return false;

        return isNewRule || storedState == null || storedState.ExportScopeMovedBy(rule) || storedState.DeprovisioningActionChangedBy(rule);
    }

    /// <summary>
    /// The labels of the changed sections that reach existing objects only at a Full Synchronisation: the consequential
    /// ones, when nothing else applies them. Processing a whole Object Type (a change recorded as awaiting synchronisation)
    /// applies everything in the rule; the export review carries the sections in <see cref="ExportReviewSectionKeys"/> and
    /// nothing else; a change that was not compared (a create, an unchanged save, a capture that did not run) leaves
    /// nothing to name. One decision, asked by the acknowledgement before a save (which names the sections) and by the save
    /// (which records whether any are left, for the drift indicator), from the same outcome and the same two decisions above.
    /// </summary>
    /// <param name="outcome">What configuration change capture found for the save.</param>
    /// <param name="recordsAwaitingSynchronisation">Whether the save records the rule's Object Type as awaiting synchronisation.</param>
    /// <param name="flagsExportReview">Whether the save flags the rule's Metaverse Objects for export review.</param>
    internal static IReadOnlyList<string> SectionsLeftForFullSynchronisation(
        ConfigurationChangeCaptureOutcome outcome, bool recordsAwaitingSynchronisation, bool flagsExportReview)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        if (outcome.Kind != ConfigurationChangeCaptureKind.Changed || recordsAwaitingSynchronisation)
            return [];

        var left = new List<string>();
        for (var i = 0; i < outcome.ChangedKeys.Count; i++)
        {
            var key = outcome.ChangedKeys[i];
            if (!outcome.FullSynchronisationKeys.Contains(key))
                continue;
            if (flagsExportReview && ExportReviewSectionKeys.Contains(key))
                continue;
            left.Add(i < outcome.ChangedSections.Count ? outcome.ChangedSections[i] : key);
        }

        return left;
    }

    /// <summary>
    /// A Metaverse Object Type's deletion settings. They are read when an object is disconnected (to decide its fate) and
    /// by housekeeping (to delete it once its grace period has passed), never by a synchronisation of objects that are
    /// already disconnected, so a Full Synchronisation applies none of them (#2973). Destructive all the same: the class
    /// says how much a change can destroy, this says what applies it.
    /// </summary>
    internal static readonly IReadOnlySet<string> MetaverseObjectTypeDeletionSettingKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "deletionRule",
        "deletionTriggerMode",
        "deletionGracePeriod",
        "deletionTriggerConnectedSystemIds"
    };

    /// <summary>
    /// A Synchronisation Rule's settings that are read only when an object leaves the rule's scope, never by a
    /// synchronisation of the objects it already covers, so a Full Synchronisation applies none of them. The export rule's
    /// Out-of-Scope Action (#2826): an account that left earlier has no coverage left to recall, and one still covered is
    /// not leaving. Destructive all the same, for what it does when an object does leave.
    /// </summary>
    internal static readonly IReadOnlySet<string> SyncRuleScopeExitSettingKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "outboundOutOfScopeAction"
    };

    /// <summary>
    /// The changed sections of a Synchronisation Rule save that apply when an object next leaves the rule's scope
    /// (<see cref="SyncRuleScopeExitSettingKeys"/>), by the labels the change history gives them. No synchronisation applies
    /// them, so the acknowledgement says when they do instead of calling for one. Empty when none changed.
    /// </summary>
    /// <param name="outcome">What configuration change capture found for the save.</param>
    internal static IReadOnlyList<string> SectionsAppliedAtScopeExit(ConfigurationChangeCaptureOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        if (outcome.Kind != ConfigurationChangeCaptureKind.Changed)
            return [];

        return outcome.ChangedKeys
            .Select((key, i) => (key, label: i < outcome.ChangedSections.Count ? outcome.ChangedSections[i] : key))
            .Where(section => SyncRuleScopeExitSettingKeys.Contains(section.key))
            .Select(section => section.label)
            .ToList();
    }

    private const string AttributeFlowRulesKey = "attributeFlowRules";
    private const string InitialExportOnlyKey = "initialExportOnly";

    /// <summary>
    /// The keys of the changed top-level sections of a configuration whose change only a Full Synchronisation applies to the
    /// objects that already exist (#2973): the Sync-affecting and Destructive sections, less a Metaverse Object Type's
    /// deletion settings (<see cref="MetaverseObjectTypeDeletionSettingKeys"/>) and less a Synchronisation Rule's Attribute
    /// Flows when every flow that changed is Initial Export Only after the change (before it, for a flow removed). Such a
    /// flow writes only when an object is provisioned, so a Full Synchronisation would change nothing for the objects
    /// already provisioned. A flow switched from Initial Export Only to managed does count: it now manages every object.
    /// <para>
    /// One rule for the two questions asked of it: what a save leaves for a Full Synchronisation (the capture's outcome,
    /// <see cref="ConfigurationChangeCaptureOutcome.FullSynchronisationKeys"/>), and whether the configuration in force now
    /// differs from the one the last Full Synchronisation ran with (the drift indicator's net comparison). A section that
    /// cannot be classified counts: a change missed here is one the administrator is never told still needs a run.
    /// </para>
    /// </summary>
    /// <param name="diff">The difference between two snapshots of the same configuration object.</param>
    /// <param name="objectKey">The Service Setting's key, for classifying a Service Setting; ignored otherwise.</param>
    internal static IReadOnlyList<string> SectionsNeedingFullSynchronisation(ConfigurationDiff diff, string? objectKey = null)
    {
        ArgumentNullException.ThrowIfNull(diff);

        if (!diff.HasChanges || diff.Root?.Children == null)
            return [];

        return diff.Root.Children
            .Where(section => section.ChangeType != ConfigurationDiffChangeType.Unchanged
                              && SectionNeedsFullSynchronisation(diff.ObjectType, section, objectKey))
            .Select(section => section.Key)
            .ToList();
    }

    private static bool SectionNeedsFullSynchronisation(string objectType, ConfigurationDiffNode section, string? objectKey)
    {
        if (!IsConsequential(objectType, section, objectKey))
            return false;

        if (objectType == ConfigurationSnapshotService.MetaverseObjectTypeObjectType)
            return !MetaverseObjectTypeDeletionSettingKeys.Contains(section.Key);

        if (objectType == ConfigurationSnapshotService.SyncRuleObjectType && SyncRuleScopeExitSettingKeys.Contains(section.Key))
            return false;

        if (objectType == ConfigurationSnapshotService.SyncRuleObjectType && section.Key == AttributeFlowRulesKey)
            return (section.Children ?? []).Any(flow => flow.ChangeType != ConfigurationDiffChangeType.Unchanged
                                                        && !IsInitialExportOnly(flow)
                                                        && IsConsequential(objectType, flow, objectKey));

        return true;
    }

    // Whether a changed Attribute Flow is Initial Export Only as it now stands, or as it stood when it was removed.
    private static bool IsInitialExportOnly(ConfigurationDiffNode flow)
    {
        var setting = flow.Children?.FirstOrDefault(child => child.Key == InitialExportOnlyKey);
        var value = flow.ChangeType == ConfigurationDiffChangeType.Removed ? setting?.OldValue : setting?.NewValue;
        return string.Equals(value, "true", StringComparison.Ordinal);
    }

    // Whether part of a diff is Sync-affecting or Destructive in itself. One that cannot be classified is taken to be.
    private static bool IsConsequential(string objectType, ConfigurationDiffNode node, string? objectKey)
    {
        try
        {
            return ConfigurationChangeClassifier.ClassifyNode(objectType, node, objectKey) >= ConfigurationChangeClass.SyncAffecting;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    /// <summary>
    /// Whether anything in a recorded change is left for a Full Synchronisation, to persist on the save's Activity (#2615).
    /// Null when the capture compared nothing to judge, so the Activity carries no judgement and the drift indicator counts it
    /// as it counts any change it was never told about. See <see cref="SectionsLeftForFullSynchronisation"/>.
    /// </summary>
    internal static bool? NeedsFullSynchronisation(
        ConfigurationChangeCaptureOutcome outcome, bool recordsAwaitingSynchronisation, bool flagsExportReview)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        return outcome.Kind == ConfigurationChangeCaptureKind.Changed
            ? SectionsLeftForFullSynchronisation(outcome, recordsAwaitingSynchronisation, flagsExportReview).Count > 0
            : null;
    }

    /// <summary>
    /// The text recorded with the change so it still reads once the rule is gone: what was saved, and (where capture
    /// could tell) what changed in it and how consequential that is.
    /// </summary>
    /// <param name="subject">What was saved, as the administrator knows it (a Synchronisation Rule's name).</param>
    /// <param name="outcome">What configuration change capture found.</param>
    /// <param name="isNew">Whether the subject was created by this save, so that "no earlier version to compare with"
    /// can be told apart from "created".</param>
    internal static string Describe(string subject, ConfigurationChangeCaptureOutcome outcome, bool isNew)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        return outcome.Kind switch
        {
            ConfigurationChangeCaptureKind.Changed => $"{subject}: {DescribeSections(outcome)} changed{DescribeClass(outcome.Class)}",
            ConfigurationChangeCaptureKind.Created => isNew
                ? $"{subject}: created"
                : $"{subject}: saved; it had no earlier recorded version to compare with",
            ConfigurationChangeCaptureKind.NotTracked =>
                $"{subject}: saved; configuration change tracking is off, so what changed is unknown",
            ConfigurationChangeCaptureKind.Failed =>
                $"{subject}: saved; what changed is unknown because the change could not be compared with its history",
            _ => $"{subject}: saved"
        };
    }

    private static string DescribeSections(ConfigurationChangeCaptureOutcome outcome) =>
        outcome.ChangedSections.Count == 0 ? "configuration" : string.Join(", ", outcome.ChangedSections);

    private static string DescribeClass(ConfigurationChangeClass changeClass) => changeClass switch
    {
        ConfigurationChangeClass.Cosmetic => " (Cosmetic)",
        ConfigurationChangeClass.SyncAffecting => " (Sync-affecting)",
        ConfigurationChangeClass.Destructive => " (Destructive)",
        _ => string.Empty
    };
}
