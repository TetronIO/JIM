// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Application.Utilities;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Staging;
using Serilog;

namespace JIM.Application.Servers;

/// <summary>
/// Saving the Simple mode Object Matching Rules of one or more Connected System Object Types as a whole (#3145).
/// <para>
/// The single-rule methods each record an Activity, a write and a configuration snapshot, so a reorder was two
/// separate updates that could stop half way. A rule set save makes the Object Types' stored rules exactly the lists it
/// is given, in one write, under one Activity and one snapshot.
/// </para>
/// </summary>
public partial class ConnectedSystemServer
{
    /// <summary>
    /// Makes the stored Simple mode Object Matching Rules of each Connected System Object Type in
    /// <paramref name="ruleSets"/> exactly the rules of its set, evaluated in the order listed.
    /// </summary>
    /// <remarks>
    /// Everything that can be refused is refused, and every configuration test gate consulted, before the Activity is
    /// created and before anything is written. A save that differs from what is stored in nothing at all writes nothing
    /// and records no Activity. Rules the save leaves exactly as they are (and in the same place) are not validated, as a
    /// stored rule can pre-date validation and must not hold up a save that does not touch it.
    /// <para>
    /// Once the Activity exists, a failure of the write or of what follows it fails the Activity with the cause and
    /// rethrows, as the schema and hierarchy imports do; an Activity is never left in progress. The shared context's
    /// pending changes are discarded first, so recording the failure cannot save the half-staged write again.
    /// </para>
    /// </remarks>
    /// <param name="connectedSystemId">The Connected System, which must be in Simple matching mode.</param>
    /// <param name="ruleSets">One set per Object Type being saved; each Object Type may appear once.</param>
    /// <param name="initiatedBy">Who is saving.</param>
    /// <param name="configurationTestGate">How to treat configuration test cases the save stops passing.</param>
    /// <exception cref="InvalidDataException">The save is refused, with the reason.</exception>
    public async Task<ObjectMatchingRuleSetSaveResult> SaveObjectMatchingRuleSetsAsync(int connectedSystemId,
        IReadOnlyCollection<ObjectMatchingRuleSet> ruleSets, MetaverseObject? initiatedBy, ConfigurationTestGateOptions? configurationTestGate = null)
    {
        ArgumentNullException.ThrowIfNull(ruleSets);

        var connectedSystem = await GetConnectedSystemCoreAsync(connectedSystemId)
            ?? throw new InvalidDataException($"Connected System {connectedSystemId} does not exist.");
        if (connectedSystem.ObjectMatchingRuleMode != ObjectMatchingRuleMode.ConnectedSystem)
            throw new InvalidDataException(
                $"Connected System '{connectedSystem.Name}' matches objects in Advanced mode, where Object Matching Rules belong to its Synchronisation Rules; " +
                "only Simple mode rules can be saved as a rule set.");

        var plans = await PlanObjectMatchingRuleSetSaveAsync(connectedSystem, ruleSets);

        // Stamp and measure: the order of a rule is its position, and what differs from what is stored is worked out
        // once, here, from the stamped rules.
        foreach (var plan in plans)
            plan.Measure();

        var result = new ObjectMatchingRuleSetSaveResult
        {
            RulesAdded = plans.Sum(p => p.Added.Count),
            RulesRemoved = plans.Sum(p => p.RemovedCount),
            RulesChanged = plans.Sum(p => p.Changed.Count),
            OrderChanged = plans.Any(p => p.OrderChanged)
        };
        if (!result.HasChanges)
        {
            Log.Debug("SaveObjectMatchingRuleSetsAsync: Connected System {ConnectedSystemId} rule sets already match what is stored; nothing written", connectedSystemId);
            return result;
        }

        var changedPlans = plans.Where(p => p.HasChanges).ToList();

        // Validate what is new or differs in any way, including its place; leave what is untouched alone.
        foreach (var plan in changedPlans)
        {
            foreach (var (rule, position) in plan.RulesToValidate)
            {
                try
                {
                    await EnsureObjectMatchingRuleIsWorkableAsync(rule);
                }
                catch (InvalidDataException ex)
                {
                    throw new InvalidDataException($"{plan.ObjectType.Name}, Object Matching Rule {position + 1}: {ex.Message}", ex);
                }
            }
        }

        // The save gate, for every existing rule whose own definition changed, before any write. An order-only change
        // alters nothing a rule matches, so no test case is run for it. The regressions of every changed rule are found
        // first and the options decide once over all of them, so a refusal names every case the save stops passing and a
        // choice to save anyway or accept applies to exactly the cases the administrator was shown. The merged outcome
        // supplies the one note for the Activity.
        var gateOutcome = await Application.ConfigurationTests.GateSimpleModeMatchingRuleSetSaveAsync(
            connectedSystemId, changedPlans.SelectMany(p => p.Changed).ToList(), configurationTestGate);

        var activity = new Activity
        {
            TargetNameDetail = ActivityMessage.Create(nameof(ActivityMessages.TargetRulesFor),
                string.Join(", ", changedPlans.Select(p => p.ObjectType.Name).OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase))),
            TargetContext = connectedSystem.Name,
            TargetType = ActivityTargetType.ObjectMatchingRule,
            TargetOperationType = ActivityTargetOperationType.Update,
            ConfigurationTestGateNote = gateOutcome.Note
        };
        await Application.Activities.CreateActivityAsync(activity, initiatedBy);

        // Everything from here on is covered, so a failed write finishes the Activity as a failure carrying the reason
        // rather than leaving one in flight for ever; the exception still reaches the caller. The shared context's
        // pending changes are discarded first, as in the schema and hierarchy imports: recording the failure saves on
        // that same context and would otherwise flush the staged write again.
        try
        {
            // Written as Modified, every column goes: an existing rule sent without its audit values (a copy built from
            // ids) would blank who created it and when, and a rule the save does not touch would lose its last update.
            foreach (var plan in changedPlans)
                plan.CarryStoredAuditValues();

            foreach (var rule in changedPlans.SelectMany(p => p.Added))
                AuditHelper.SetCreated(rule, initiatedBy);
            foreach (var rule in changedPlans.SelectMany(p => p.Touched))
                AuditHelper.SetUpdated(rule, initiatedBy);

            await Application.Repository.ConnectedSystems.SaveObjectMatchingRuleSetsAsync(
                changedPlans.Select(p => p.RuleSet).ToList());

            // One merged outcome, applied once: its accepted cases are rewritten with the save, and land in the same
            // Configuration History version.
            await Application.ConfigurationTests.ApplyAcceptedResultsAsync(gateOutcome, initiatedBy, null);

            var captured = await CaptureConnectedSystemConfigurationChangeAsync(activity, connectedSystemId);
            if (captured != null)
            {
                foreach (var plan in changedPlans)
                    await RecordSimpleModeMatchingRuleChangeAwaitingSynchronisationAsync(activity, connectedSystemId, plan.ObjectType.Id, captured);
            }

            await Application.Activities.CompleteActivityAsync(activity);
        }
        catch (Exception ex)
        {
            Application.Repository.ClearChangeTracker();
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }

        Log.Information("SaveObjectMatchingRuleSetsAsync: Connected System {ConnectedSystemId} saved {Added} added, {Removed} removed, {Changed} changed Object Matching Rule(s) across {ObjectTypes} Object Type(s); order changed: {OrderChanged}",
            connectedSystemId, result.RulesAdded, result.RulesRemoved, result.RulesChanged, changedPlans.Count, result.OrderChanged);
        return result;
    }

    /// <summary>
    /// Checks every set against the Connected System and what is stored, refusing anything that could not be saved, and
    /// pairs each with the stored rules it replaces. Writes nothing.
    /// </summary>
    private async Task<List<ObjectMatchingRuleSetPlan>> PlanObjectMatchingRuleSetSaveAsync(
        ConnectedSystem connectedSystem, IReadOnlyCollection<ObjectMatchingRuleSet> ruleSets)
    {
        var objectTypes = (await Application.Repository.ConnectedSystems.GetObjectTypesAsync(connectedSystem.Id))
            .ToDictionary(objectType => objectType.Id);

        var plans = new List<ObjectMatchingRuleSetPlan>();
        var seenObjectTypeIds = new HashSet<int>();
        foreach (var ruleSet in ruleSets)
        {
            ArgumentNullException.ThrowIfNull(ruleSet);

            if (!objectTypes.TryGetValue(ruleSet.ConnectedSystemObjectTypeId, out var objectType))
                throw new InvalidDataException(
                    $"Connected System Object Type {ruleSet.ConnectedSystemObjectTypeId} does not belong to Connected System '{connectedSystem.Name}'.");
            if (!seenObjectTypeIds.Add(objectType.Id))
                throw new InvalidDataException($"Connected System Object Type '{objectType.Name}' appears in more than one rule set; each can be saved once.");

            var stored = objectType.ObjectMatchingRules.ToDictionary(rule => rule.Id);
            var seenRuleIds = new HashSet<int>();
            foreach (var rule in ruleSet.Rules)
            {
                if (rule == null)
                    throw new InvalidDataException($"The rule set of Connected System Object Type '{objectType.Name}' holds an empty rule.");
                if (rule.SyncRuleId.HasValue || rule.SyncRule != null)
                    throw new InvalidDataException(
                        $"An Object Matching Rule in the rule set of '{objectType.Name}' belongs to a Synchronisation Rule; only Simple mode rules, which belong to a Connected System Object Type, can be saved as a rule set.");
                if (rule.Id != 0 && !stored.ContainsKey(rule.Id))
                    throw new InvalidDataException(
                        $"Object Matching Rule {rule.Id} is not stored on Connected System Object Type '{objectType.Name}'; it may have been deleted since it was read. Reload the rules and try again.");
                if (rule.Id != 0 && !seenRuleIds.Add(rule.Id))
                    throw new InvalidDataException($"Object Matching Rule {rule.Id} appears more than once in the rule set of '{objectType.Name}'.");
            }

            plans.Add(new ObjectMatchingRuleSetPlan(objectType, ruleSet, stored));
        }

        return plans;
    }

    /// <summary>
    /// One Object Type's rule set measured against what is stored: which rules are new, which are gone, which changed
    /// and which only moved.
    /// </summary>
    private sealed class ObjectMatchingRuleSetPlan(
        ConnectedSystemObjectType objectType, ObjectMatchingRuleSet ruleSet, Dictionary<int, ObjectMatchingRule> stored)
    {
        public ConnectedSystemObjectType ObjectType { get; } = objectType;

        public ObjectMatchingRuleSet RuleSet { get; } = ruleSet;

        /// <summary>Rules with no id.</summary>
        public List<ObjectMatchingRule> Added { get; } = [];

        /// <summary>Existing rules whose own definition differs from the stored one; the ones the save gate is run for.</summary>
        public List<ObjectMatchingRule> Changed { get; } = [];

        /// <summary>Existing rules that differ from the stored one in any field at all, including their place.</summary>
        public List<ObjectMatchingRule> Touched { get; } = [];

        /// <summary>Every rule that is new or differs in any way, with its position, for validation.</summary>
        public List<(ObjectMatchingRule Rule, int Position)> RulesToValidate { get; } = [];

        public int RemovedCount { get; private set; }

        public bool OrderChanged { get; private set; }

        public bool HasChanges => Added.Count > 0 || RemovedCount > 0 || Changed.Count > 0 || OrderChanged;

        /// <summary>
        /// Stamps each rule with its Object Type and its position, then works out what differs. Also settles each rule's
        /// scalar references from the navigations a caller may have set instead, so what is compared is what is stored.
        /// </summary>
        public void Measure()
        {
            for (var position = 0; position < RuleSet.Rules.Count; position++)
            {
                var rule = RuleSet.Rules[position];
                rule.ConnectedSystemObjectTypeId = ObjectType.Id;
                rule.Order = position;
                rule.MetaverseObjectTypeId ??= rule.MetaverseObjectType?.Id;
                rule.TargetMetaverseAttributeId ??= rule.TargetMetaverseAttribute?.Id;
                foreach (var source in rule.Sources)
                    source.ConnectedSystemAttributeId ??= source.ConnectedSystemAttribute?.Id;

                if (rule.Id == 0)
                {
                    Added.Add(rule);
                    RulesToValidate.Add((rule, position));
                    continue;
                }

                var storedRule = stored[rule.Id];
                var definitionChanged = DefinitionDiffers(storedRule, rule);
                var moved = storedRule.Order != position;
                if (definitionChanged)
                    Changed.Add(rule);
                if (moved)
                    OrderChanged = true;
                if (definitionChanged || moved)
                {
                    Touched.Add(rule);
                    RulesToValidate.Add((rule, position));
                }
            }

            var keptIds = RuleSet.Rules.Where(rule => rule.Id != 0).Select(rule => rule.Id).ToHashSet();
            RemovedCount = stored.Keys.Count(id => !keptIds.Contains(id));
        }

        /// <summary>
        /// Gives every existing rule the stored rule's Created values, and every existing rule the save does not touch its
        /// LastUpdated values too; a touched rule is stamped by the caller afterwards.
        /// </summary>
        public void CarryStoredAuditValues()
        {
            foreach (var rule in RuleSet.Rules.Where(rule => rule.Id != 0))
            {
                var storedRule = stored[rule.Id];
                rule.Created = storedRule.Created;
                rule.CreatedByType = storedRule.CreatedByType;
                rule.CreatedById = storedRule.CreatedById;
                rule.CreatedByName = storedRule.CreatedByName;
                if (Touched.Contains(rule))
                    continue;

                rule.LastUpdated = storedRule.LastUpdated;
                rule.LastUpdatedByType = storedRule.LastUpdatedByType;
                rule.LastUpdatedById = storedRule.LastUpdatedById;
                rule.LastUpdatedByName = storedRule.LastUpdatedByName;
            }
        }

        /// <summary>
        /// Whether what the rule matches differs: its Metaverse Object Type, its target attribute, its case sensitivity
        /// and its sources as a set (their attribute or expression and their order). Not its place in the list.
        /// </summary>
        private static bool DefinitionDiffers(ObjectMatchingRule storedRule, ObjectMatchingRule proposed)
        {
            if ((storedRule.MetaverseObjectTypeId ?? storedRule.MetaverseObjectType?.Id) != proposed.MetaverseObjectTypeId
                || (storedRule.TargetMetaverseAttributeId ?? storedRule.TargetMetaverseAttribute?.Id) != proposed.TargetMetaverseAttributeId
                || storedRule.CaseSensitive != proposed.CaseSensitive)
                return true;

            return !SourceShape(storedRule).SequenceEqual(SourceShape(proposed));
        }

        private static IEnumerable<(int Order, int? AttributeId, string? Expression)> SourceShape(ObjectMatchingRule rule) =>
            rule.Sources
                .Select(source => (source.Order,
                    source.ConnectedSystemAttributeId ?? source.ConnectedSystemAttribute?.Id,
                    string.IsNullOrWhiteSpace(source.Expression) ? null : source.Expression))
                .OrderBy(shape => shape.Order)
                .ThenBy(shape => shape.Item2)
                .ThenBy(shape => shape.Item3, StringComparer.Ordinal);
    }
}
