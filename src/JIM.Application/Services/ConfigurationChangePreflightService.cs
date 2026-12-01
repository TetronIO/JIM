// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Activities.DTOs;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using Serilog;

namespace JIM.Application.Services;

/// <summary>
/// Works out what an administrator is about to change, before they save it, so JIM can ask for consent to the
/// consequential parts and stay out of the way for everything else.
///
/// The baseline is the object's **latest captured configuration snapshot**, not a fresh read of the entity. Two
/// reasons, both load-bearing:
///
/// 1. It is the same baseline <see cref="ConfigurationChangeCaptureService"/> diffs against after the save, so the
///    acknowledgement the administrator consented to and the class written into the change history are computed from
///    one comparison and cannot disagree.
/// 2. It is immune to the change tracker. The edit surfaces mutate the entity they loaded and save it on the same
///    context, so re-reading the entity to get a "before" would return the mutated instance and the diff would come
///    back empty: a silent, total failure of the feature that no unit test using detached objects would catch.
///
/// Where no baseline exists (change tracking switched off, or an object that predates change capture) the answer is
/// "unknown", never "safe". See <see cref="ConfigurationChangePreflight.BaselineUnavailable"/>.
/// </summary>
public class ConfigurationChangePreflightService
{
    private JimApplication Application { get; }

    internal ConfigurationChangePreflightService(JimApplication application)
    {
        Application = application;
    }

    /// <summary>
    /// Evaluates an unsaved Synchronisation Rule against its last captured state.
    /// </summary>
    /// <param name="proposed">The rule as edited but not yet saved. A rule with no id is a create, which has no prior
    /// state and therefore puts nothing existing at risk.</param>
    public async Task<ConfigurationChangePreflight> EvaluateSyncRuleAsync(SyncRule proposed)
    {
        ArgumentNullException.ThrowIfNull(proposed);

        // A create has no prior state, so nothing existing is at risk and nothing is asked of the administrator. What the
        // save will do is still worked out: a new import rule that is switched on makes its type await synchronisation,
        // and a new export rule flags its Metaverse Objects for review.
        if (proposed.Id == 0)
        {
            var created = await TryEffectOfSyncRuleSaveAsync(proposed, async () =>
                await Application.ServiceSettings.GetConfigurationChangeTrackingEnabledAsync()
                    ? ConfigurationChangeCaptureOutcome.Created
                    : ConfigurationChangeCaptureOutcome.NotTracked);
            return created == null ? ConfigurationChangePreflight.None : ConfigurationChangePreflight.None.WithEffect(created);
        }

        // The captured state records the rule's saved test cases (#2055 Phase 4), which a save of the rule does not
        // edit, so the proposed state carries them as stored; without them every case would read as removed. Read inside the
        // guarded block, as the capture reads them, so a failure there is the same failed capture.
        var evaluation = await EvaluateCoreAsync(
            () => Application.Activities.GetLatestConfigurationChangeSnapshotAsync(ActivityTargetType.SynchronisationRule, proposed.Id),
            async hashKey => Application.ConfigurationSnapshots.CreateSnapshot(proposed, hashKey,
                await Application.Repository.ConfigurationTests.GetTestCasesForSyncRuleAsync(proposed.Id)),
            $"Synchronisation Rule {proposed.Id}");
        var effect = await TryEffectOfSyncRuleSaveAsync(proposed, () => Task.FromResult(evaluation.Outcome));
        return effect == null ? evaluation.Preflight : evaluation.Preflight.WithEffect(effect);
    }

    /// <summary>
    /// What configuration change capture will find when <paramref name="proposed"/> is saved: the same baseline, the same
    /// snapshot and the same comparison the capture makes after the save, read without capturing anything. The save's
    /// decisions are made from this outcome (#2615), so a preflight that asks it states what the save then does. Used by
    /// the preflight of an Attribute Priority change (#2650), which saves no rule itself but changes each affected rule's
    /// Attribute Flow.
    /// </summary>
    /// <param name="proposed">The rule as it will be stored once the change is saved.</param>
    internal async Task<ConfigurationChangeCaptureOutcome> OutcomeOfSyncRuleSaveAsync(SyncRule proposed)
    {
        ArgumentNullException.ThrowIfNull(proposed);

        var evaluation = await EvaluateCoreAsync(
            () => Application.Activities.GetLatestConfigurationChangeSnapshotAsync(ActivityTargetType.SynchronisationRule, proposed.Id),
            hashKey => Application.ConfigurationSnapshots.CreateSnapshotAsync(proposed, hashKey),
            $"Synchronisation Rule {proposed.Id}");
        return evaluation.Outcome;
    }

    /// <summary>
    /// <see cref="EffectOfSyncRuleSaveAsync"/>, degrading as the capture does: a read that fails (the outcome, the count of
    /// objects, the stored scope, a name) leaves the effect unstated rather than failing the acknowledgement, so the
    /// dialog falls back to its general reminder instead of stopping the administrator saving. Only the failures the
    /// capture treats as a failed read are absorbed; anything else is a defect and surfaces.
    /// </summary>
    private async Task<ConfigurationChangeEffect?> TryEffectOfSyncRuleSaveAsync(
        SyncRule proposed, Func<Task<ConfigurationChangeCaptureOutcome>> outcomeAsync)
    {
        try
        {
            return await EffectOfSyncRuleSaveAsync(proposed, await outcomeAsync());
        }
        catch (Exception ex) when (ConfigurationChangeCaptureService.IsCaptureFailure(ex))
        {
            Log.Warning(ex, "TryEffectOfSyncRuleSaveAsync: could not work out what saving Synchronisation Rule {RuleId} will do to existing objects; " +
                "the acknowledgement states no effect.", proposed.Id);
            return null;
        }
    }

    /// <summary>
    /// When a Synchronisation Rule change reaches the objects that already exist (#2615), worked out from the decisions the
    /// save acts on: whether it records the rule's Object Type as awaiting synchronisation (an import rule), whether it
    /// flags the Metaverse Objects of the rule's type for export review (an export rule), and, of what is left, what still
    /// reaches existing objects only at a Full Synchronisation. Both decisions are
    /// <see cref="ConfigurationChangeSynchronisationPolicy"/>'s, which the save asks with the same inputs, and the outcome
    /// is the capture's own reading of the same comparison, so this cannot promise what the save then does not do.
    /// </summary>
    private async Task<ConfigurationChangeEffect> EffectOfSyncRuleSaveAsync(SyncRule proposed, ConfigurationChangeCaptureOutcome outcome)
    {
        var connectedSystemId = proposed.ConnectedSystemId > 0 ? proposed.ConnectedSystemId : proposed.ConnectedSystem?.Id ?? 0;
        var objectTypeId = proposed.ConnectedSystemObjectTypeId > 0 ? proposed.ConnectedSystemObjectTypeId : proposed.ConnectedSystemObjectType?.Id ?? 0;

        var processedInFull = new List<AwaitingSynchronisationEstimate>();
        if (ConfigurationChangeSynchronisationPolicy.RecordsAwaitingSynchronisation(proposed, outcome))
            processedInFull.Add(await Application.ConnectedSystems.EstimateProcessingInFullAsync(
                connectedSystemId, proposed.ConnectedSystem?.Name, objectTypeId, proposed.ConnectedSystemObjectType?.Name));

        // The stored scope is read before the save, as the save reads it, from the database rather than from the rule
        // being edited: the editor mutates the entity it loaded.
        var isNewRule = proposed.Id == 0;
        var storedState = proposed.Direction == SyncRuleDirection.Export && !isNewRule
            ? await Application.Repository.ConnectedSystems.GetSyncRuleScopeStateAsync(proposed.Id)
            : null;
        var flagsExportReview = ConfigurationChangeSynchronisationPolicy.FlagsExportReview(proposed, isNewRule, storedState);
        var exportReviewTypeName = flagsExportReview ? await MetaverseObjectTypeNameOfAsync(proposed) : null;

        // What is left for a Full Synchronisation is the policy's to say, from the outcome and the two decisions above: the
        // save asks it the same way to record, for the drift indicator, whether anything is left.
        var fullSynchronisationSections = ConfigurationChangeSynchronisationPolicy.SectionsLeftForFullSynchronisation(
            outcome, processedInFull.Count > 0, flagsExportReview).ToList();

        return new ConfigurationChangeEffect
        {
            ObjectTypesProcessedInFull = processedInFull,
            ExportReviewMetaverseObjectTypeName = exportReviewTypeName,
            FullSynchronisationSections = fullSynchronisationSections,
            ScopeExitSections = ConfigurationChangeSynchronisationPolicy.SectionsAppliedAtScopeExit(outcome),
            FullSynchronisationConnectedSystemName = fullSynchronisationSections.Count == 0
                ? null
                : proposed.ConnectedSystem?.Name ?? (await Application.ConnectedSystems.GetConnectedSystemHeaderAsync(connectedSystemId))?.Name
            ?? $"Connected System {connectedSystemId}"
        };
    }

    private async Task<string?> MetaverseObjectTypeNameOfAsync(SyncRule rule)
    {
        if (!string.IsNullOrEmpty(rule.MetaverseObjectType?.Name))
            return rule.MetaverseObjectType.Name;

        var metaverseObjectTypeId = rule.ResolveMetaverseObjectTypeId();
        return (await Application.Metaverse.GetMetaverseObjectTypeAsync(metaverseObjectTypeId, false))?.Name ?? $"Metaverse Object Type {metaverseObjectTypeId}";
    }

    /// <summary>
    /// Evaluates an unsaved Connected System against its last captured state. One entry point serves the details,
    /// settings, schema and partitions tabs, because all four edit and save the same entity; the snapshot covers every
    /// property any of them can reach, so each save path asks the same question and gets a consistent answer.
    /// </summary>
    /// <param name="proposed">The Connected System as edited but not yet saved.</param>
    public async Task<ConfigurationChangePreflight> EvaluateConnectedSystemAsync(ConnectedSystem proposed)
    {
        ArgumentNullException.ThrowIfNull(proposed);

        if (proposed.Id == 0)
            return ConfigurationChangePreflight.None;

        // As for a Synchronisation Rule: the captured state records the Simple mode Object Matching Rules' test cases, read
        // inside the guarded block as the capture reads them.
        return (await EvaluateCoreAsync(
            () => Application.Activities.GetLatestConfigurationChangeSnapshotAsync(ActivityTargetType.ConnectedSystem, proposed.Id),
            async hashKey => Application.ConfigurationSnapshots.CreateSnapshot(proposed, hashKey,
                await Application.Repository.ConfigurationTests.GetSimpleModeMatchingTestCasesAsync(proposed.Id)),
            "configuration")).Preflight;
    }

    /// <summary>
    /// Evaluates an unsaved Metaverse Object Type against its last captured state. This is the one surface whose
    /// destructive properties (the deletion rule, its grace period and its trigger systems) take effect without a
    /// synchronisation run in between, which is why the consequence copy for them says so explicitly.
    /// </summary>
    /// <param name="proposed">The object type as edited but not yet saved.</param>
    public async Task<ConfigurationChangePreflight> EvaluateMetaverseObjectTypeAsync(MetaverseObjectType proposed)
    {
        ArgumentNullException.ThrowIfNull(proposed);

        if (proposed.Id == 0)
            return ConfigurationChangePreflight.None;

        return await EvaluateAsync(
            () => Application.Activities.GetLatestConfigurationChangeSnapshotAsync(ActivityTargetType.MetaverseObjectType, proposed.Id),
            hashKey => Application.ConfigurationSnapshots.CreateSnapshot(proposed, hashKey));
    }

    /// <summary>
    /// Evaluates an unsaved Metaverse Attribute against its last captured state.
    /// </summary>
    /// <param name="proposed">The attribute as edited but not yet saved. The editor applies its changes through
    /// several separate calls (schema, rename, rendering hint, Standard Mappings), each of which captures its own
    /// change version; the administrator performed one save, so they are asked to acknowledge it once, over the union
    /// of what they changed.</param>
    public async Task<ConfigurationChangePreflight> EvaluateMetaverseAttributeAsync(MetaverseAttribute proposed)
    {
        ArgumentNullException.ThrowIfNull(proposed);

        if (proposed.Id == 0)
            return ConfigurationChangePreflight.None;

        return await EvaluateAsync(
            () => Application.Activities.GetLatestConfigurationChangeSnapshotAsync(ActivityTargetType.MetaverseAttribute, proposed.Id),
            hashKey => Application.ConfigurationSnapshots.CreateSnapshot(proposed, hashKey));
    }

    /// <summary>
    /// Evaluates an unsaved Service Setting against its last captured state. Service Settings are string-keyed rather
    /// than id-keyed, so the baseline is looked up by <see cref="ServiceSetting.Key"/>.
    /// </summary>
    /// <param name="proposed">The setting carrying the value about to be stored: for an edit, the new value; for a
    /// revert, a null value (the setting's own definition of "use the default"). Encrypted settings are captured as a
    /// keyed hash and are classified Cosmetic to a one, so passing a plaintext value here cannot change the
    /// answer.</param>
    public async Task<ConfigurationChangePreflight> EvaluateServiceSettingAsync(ServiceSetting proposed)
    {
        ArgumentNullException.ThrowIfNull(proposed);
        ArgumentException.ThrowIfNullOrEmpty(proposed.Key);

        return await EvaluateAsync(
            () => Application.Activities.GetLatestConfigurationChangeSnapshotAsync(ActivityTargetType.ServiceSetting, proposed.Key),
            hashKey => Application.ConfigurationSnapshots.CreateSnapshot(proposed, hashKey));
    }

    /// <summary>
    /// The shared body of every entry point: fetch the baseline, build the proposed snapshot, compare. Kept in one
    /// place so a surface cannot acquire its own subtly different notion of what "changed" means.
    /// </summary>
    private async Task<ConfigurationChangePreflight> EvaluateAsync(
        Func<Task<string?>> getBaselineSnapshotAsync,
        Func<byte[], ConfigurationSnapshot> buildProposedSnapshot) =>
        (await EvaluateCoreAsync(getBaselineSnapshotAsync, hashKey => Task.FromResult(buildProposedSnapshot(hashKey)), "configuration")).Preflight;

    /// <summary>
    /// What an evaluation found: the preflight the acknowledgement is composed from, and the capture's own reading of the
    /// same comparison, which is what the save's decisions are made from (#2615).
    /// </summary>
    private sealed record Evaluation(ConfigurationChangePreflight Preflight, ConfigurationChangeCaptureOutcome Outcome);

    private async Task<Evaluation> EvaluateCoreAsync(
        Func<Task<string?>> getBaselineSnapshotAsync,
        Func<byte[], Task<ConfigurationSnapshot>> buildProposedSnapshotAsync,
        string targetDescription)
    {
        try
        {
            // Only consults the store when change tracking is on. With tracking off no new baselines are written, so
            // whatever is stored has gone stale: diffing against it would present changes made days ago as though they
            // were part of this save. "Unknown" is the honest answer, and it is the same answer the changed-since
            // indicator gives. The save's capture reads the same situation as "not tracked".
            if (!await Application.ServiceSettings.GetConfigurationChangeTrackingEnabledAsync())
                return new Evaluation(ConfigurationChangePreflight.Unknown, ConfigurationChangeCaptureOutcome.NotTracked);

            var baselineJson = await getBaselineSnapshotAsync();
            var baseline = baselineJson == null ? null : ConfigurationSnapshotService.Deserialise(baselineJson);
            if (baseline == null)
                return new Evaluation(ConfigurationChangePreflight.Unknown, ConfigurationChangeCaptureOutcome.Created);

            var hashKey = await Application.ServiceSettings.GetOrCreateConfigurationChangeHashKeyAsync();
            return Evaluate(baseline, await buildProposedSnapshotAsync(hashKey), targetDescription);
        }
        catch (Exception ex) when (ConfigurationChangeCaptureService.IsCaptureFailure(ex))
        {
            // The capture that follows the save treats the same failure as a failed capture and carries on, recording what it
            // cannot rule out (#2615). An acknowledgement that threw instead could stop an administrator saving at all, so it
            // degrades the same way: nothing can be said about what changed, and the save is assumed to record, fail-safe.
            Log.Warning(ex, "EvaluateCoreAsync: could not read or compare the captured configuration of {Target}; the acknowledgement " +
                "cannot say what changed, and treats the save as the capture would: unable to rule out a change.", targetDescription);
            return new Evaluation(ConfigurationChangePreflight.Unknown, ConfigurationChangeCaptureOutcome.Failed);
        }
    }

    /// <summary>
    /// The shared comparison, kept separate from the per-surface entry points so every surface produces an identically
    /// shaped answer from an identically computed diff.
    /// </summary>
    private Evaluation Evaluate(ConfigurationSnapshot baseline, ConfigurationSnapshot proposed, string targetDescription)
    {
        var diff = Application.ConfigurationDiffs.Diff(baseline, proposed);
        if (!diff.HasChanges)
            return new Evaluation(ConfigurationChangePreflight.None, ConfigurationChangeCaptureOutcome.NoChange);

        // Started from the root's children rather than the root itself: the root's label names the object, not a
        // section within it, so it belongs to no property's path.
        var items = new List<ConfigurationChangePreflightItem>();
        foreach (var child in diff.Root.Children ?? [])
            CollectItems(child, [], parentKey: null, proposed.ObjectType, proposed.ObjectKey, items);

        var preflight = new ConfigurationChangePreflight
        {
            // The classifier's verdict over the whole diff, never the maximum over the items below. The two are not
            // the same reduction: the items are the changed *scalars*, whereas the classifier also weighs the
            // collection and object nodes above them. Where a collection's own key outranks every scalar inside its
            // items (`partitions` is Class B; a container's name, external id and hidden flag are all Class C),
            // taking the maximum over the items answers Cosmetic to a change the capture then records as
            // synchronisation-affecting: the administrator saves in silence and only learns of it from the change
            // history. Deriving both from ConfigurationChangeClassifier.Classify makes the promise this class already
            // documents (the acknowledgement and the recorded class cannot disagree) true by construction rather than
            // by coincidence.
            HighestClass = ConfigurationChangeClassifier.Classify(diff, proposed.ObjectKey),
            // Most consequential first, then alphabetically so the list is stable between renders of the same change.
            Items = items
                .OrderByDescending(i => i.Class)
                .ThenBy(i => i.Label, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };

        // The capture's reading of the same diff, from the one place that makes it, so what a save then does about the
        // change (#2615) is decided from what this acknowledgement saw.
        return new Evaluation(preflight, ConfigurationChangeCaptureService.OutcomeOf(diff, proposed.ObjectKey, targetDescription));
    }

    /// <summary>
    /// Walks the diff tree collecting every changed scalar, carrying the ancestor labels down so a nested property
    /// can be named in terms an administrator recognises ("Attribute Flow &gt; Source &gt; Order", not "Order"), and
    /// the immediate parent's KEY so consequence copy can tell apart properties that share a key across kinds of
    /// item (an Object Type's "selected" and a Partition's are the same key and opposite consequences).
    /// </summary>
    private static void CollectItems(ConfigurationDiffNode node, IReadOnlyList<string> ancestorLabels,
        string? parentKey, string objectType, string? objectKey, List<ConfigurationChangePreflightItem> items)
    {
        if (node.NodeType == ConfigurationSnapshotNodeType.Scalar)
        {
            if (node.ChangeType != ConfigurationDiffChangeType.Unchanged)
                items.Add(BuildItem(node, ancestorLabels, parentKey, objectType, objectKey));
            return;
        }

        // A collection item that appeared or disappeared is one change, not one per property it happens to carry.
        // Descending would describe the mechanism (its name, external id and hidden flag each going to nothing)
        // rather than the act, and would bury the line that matters under the ones that do not.
        if (node.NodeType == ConfigurationSnapshotNodeType.Object &&
            node.ChangeType is ConfigurationDiffChangeType.Added or ConfigurationDiffChangeType.Removed)
        {
            items.Add(BuildCollectionItemChange(node, ancestorLabels, parentKey, objectType, objectKey));
            return;
        }

        // An object or collection node contributes its own label to the path of everything beneath it. Descent is
        // otherwise unconditional: a container is only as changed as its leaves, and it is the leaves that get
        // classified.
        var childAncestors = new List<string>(ancestorLabels) { DescribeNode(node) };
        foreach (var child in node.Children ?? [])
            CollectItems(child, childAncestors, node.Key, objectType, objectKey, items);
    }

    /// <summary>
    /// The label to use for an object or collection node within a property's path. Collection items are labelled by
    /// their kind ("Object Type", "Partition", "Run Profile"), which identifies nothing once the tree is flattened
    /// into a list: "Object Types &gt; Object Type &gt; Selected" is the same sentence for all twelve of them. Where the
    /// node carries a name, the name replaces the kind, which the parent collection's own label already supplies.
    /// </summary>
    private static string DescribeNode(ConfigurationDiffNode node)
    {
        var label = node.Label ?? node.Key;
        if (node.NodeType != ConfigurationSnapshotNodeType.Object)
            return label;

        // The new name where there is one, else the old: a rename in the same save should still identify the item by
        // what the administrator is looking at, and a removed item only has an old name.
        var nameNode = node.Children?.FirstOrDefault(c => c.Key == "name" && c.NodeType == ConfigurationSnapshotNodeType.Scalar);
        var name = nameNode?.NewValue ?? nameNode?.OldValue;
        return string.IsNullOrEmpty(name) ? label : name;
    }

    private static ConfigurationChangePreflightItem BuildItem(ConfigurationDiffNode node,
        IReadOnlyList<string> ancestorLabels, string? parentKey, string objectType, string? objectKey)
    {
        var name = node.Label ?? node.Key;
        var label = ancestorLabels.Count == 0 ? name : string.Join(" > ", ancestorLabels.Append(name));

        return new ConfigurationChangePreflightItem
        {
            Key = node.Key,
            Label = label,
            Class = ConfigurationChangeClassifier.ClassifyKey(objectType, node.Key, objectKey, node.ChangeType),
            ChangeType = node.ChangeType,
            OldDisplayValue = ForDisplay(node.OldDisplayValue, node.OldValue),
            NewDisplayValue = ForDisplay(node.NewDisplayValue, node.NewValue),
            Consequence = ConfigurationChangeConsequences.For(objectType, parentKey, node.Key, node.OldValue, node.NewValue)
        };
    }

    /// <summary>
    /// One item added to or removed from a collection, described as the single act it is. It carries no before-and-
    /// after pair, because nothing was edited: the item's name identifies it in the label, and the change type says
    /// which way it went.
    /// </summary>
    private static ConfigurationChangePreflightItem BuildCollectionItemChange(ConfigurationDiffNode node,
        IReadOnlyList<string> ancestorLabels, string? parentKey, string objectType, string? objectKey)
    {
        var name = DescribeNode(node);
        var label = ancestorLabels.Count == 0 ? name : string.Join(" > ", ancestorLabels.Append(name));
        var added = node.ChangeType == ConfigurationDiffChangeType.Added;

        // An item that arrives stating an exclusion is not an addition in any sense the administrator cares about,
        // and the act has to be read from what the item states rather than from the fact that it arrived. Described
        // the other way, the confirmation says a Container was "Added" over prose about objects coming into scope,
        // at the moment they are leaving it.
        var carvesOut = StatesAnExclusion(node);
        var key = carvesOut ? ExcludedKey : node.Key;

        return new ConfigurationChangePreflightItem
        {
            Key = key,
            Label = label,
            Class = ConfigurationChangeClassifier.ClassifyKey(objectType, key, objectKey, node.ChangeType),
            ChangeType = node.ChangeType,
            IsCollectionItem = true,
            CollectionItemVerb = carvesOut ? (added ? "Excluded" : "Included") : null,
            // The consequence copy is direction-aware off the value pair, so the item's name (or, for an exclusion,
            // the flag it states) stands in for the value on whichever side it exists: present before and gone after
            // is a removal, and the reverse an addition.
            Consequence = carvesOut
                ? ConfigurationChangeConsequences.For(objectType, parentKey, key, added ? null : TrueValue, added ? TrueValue : null)
                : ConfigurationChangeConsequences.For(objectType, parentKey, node.Key, added ? null : name, added ? name : null)
        };
    }

    private const string ExcludedKey = "excluded";
    private const string TrueValue = "true";

    /// <summary>
    /// Whether a collection item that joined or left the snapshot did so stating that it is carved out of a
    /// selection above it, rather than selected into one.
    /// </summary>
    private static bool StatesAnExclusion(ConfigurationDiffNode node) =>
        node.Children?.Any(c => c.Key == ExcludedKey && (c.NewValue ?? c.OldValue) == TrueValue) ?? false;

    // Booleans are snapshotted as raw "true"/"false" with no display form, which reads like a debug dump next to
    // every other value's friendly rendering. Secrets carry neither, and are reported as changed without a value.
    private static string? ForDisplay(string? displayValue, string? rawValue) => displayValue ?? rawValue switch
    {
        "true" => "Yes",
        "false" => "No",
        _ => rawValue
    };
}
