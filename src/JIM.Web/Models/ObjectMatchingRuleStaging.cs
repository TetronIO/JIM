// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Models.Staging;

namespace JIM.Web.Models;

/// <summary>
/// The Simple mode Object Matching Rules of a Connected System as an administrator is editing them (#3145): per
/// Connected System Object Type, the rules as they are stored and the rules as they will be saved.
/// </summary>
/// <remarks>
/// Nothing here reaches the application layer; the Matching tab stages every add, delete, move and Case Sensitive change
/// here and sends <see cref="ToRuleSets"/> in one save. Both lists are copies, never the entities the page loaded, so
/// <see cref="Reset"/> can always put everything back. Copies carry the rule's id, its sources' ids and every scalar
/// field, because a save writes whole rows; the attribute and Object Type entities they point at are shared, not copied,
/// and never mutated.
/// <para>
/// What is unsaved is decided by comparing the working rules with the stored ones by content, so an edit undone by hand
/// (add then delete, move up then down, toggle twice) is no change. Counting follows a save's: a rule is "changed" when
/// its definition differs (Metaverse Object Type, target attribute, case sensitivity, sources), and "order changed" when
/// stored rules that stay are in a different order from each other. A rule only sliding up because one above it was
/// removed is not a reorder; the save's own count would call it one, which reads oddly beside "1 rule removed".
/// </para>
/// </remarks>
public sealed class ObjectMatchingRuleStaging
{
    private readonly Dictionary<int, TypeState> _types = [];

    /// <summary>Whether any Object Type's working rules differ from what is stored.</summary>
    public bool HasChanges => _types.Values.Any(state => Measure(state).HasChanges);

    /// <summary>Whether the working rules of one Object Type differ from what is stored.</summary>
    public bool HasChangesFor(int objectTypeId) =>
        _types.TryGetValue(objectTypeId, out var state) && Measure(state).HasChanges;

    /// <summary>
    /// Takes <paramref name="objectTypes"/>' rules as what is stored, and makes the working rules the same: used when the
    /// page has loaded, and after a save has reloaded the rules.
    /// </summary>
    public void Rebaseline(IEnumerable<ConnectedSystemObjectType> objectTypes)
    {
        ArgumentNullException.ThrowIfNull(objectTypes);

        _types.Clear();
        foreach (var objectType in objectTypes)
        {
            var stored = (objectType.ObjectMatchingRules ?? [])
                .OrderBy(rule => rule.Order)
                .ThenBy(rule => rule.Id)
                .Select(rule => Copy(rule, objectType.Id))
                .ToList();
            _types[objectType.Id] = new TypeState(objectType.Id, stored);
        }
    }

    /// <summary>The rules of an Object Type as they will be saved, first to be evaluated first. Empty for a type it does not know.</summary>
    public IReadOnlyList<ObjectMatchingRule> WorkingRules(int objectTypeId) =>
        _types.TryGetValue(objectTypeId, out var state) ? state.Working : [];

    /// <summary>Appends a new rule (no id) to an Object Type's rules.</summary>
    public void Add(int objectTypeId, ObjectMatchingRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        var state = StateFor(objectTypeId);
        rule.ConnectedSystemObjectTypeId = objectTypeId;
        state.Working.Add(rule);
        Renumber(state);
    }

    /// <summary>Takes a rule out of an Object Type's rules; false if it was not there.</summary>
    public bool Remove(int objectTypeId, ObjectMatchingRule rule)
    {
        if (!_types.TryGetValue(objectTypeId, out var state) || !state.Working.Remove(rule))
            return false;

        Renumber(state);
        return true;
    }

    /// <summary>Moves a rule one place earlier; false if it is already first or not there.</summary>
    public bool MoveUp(int objectTypeId, ObjectMatchingRule rule) => Move(objectTypeId, rule, -1);

    /// <summary>Moves a rule one place later; false if it is already last or not there.</summary>
    public bool MoveDown(int objectTypeId, ObjectMatchingRule rule) => Move(objectTypeId, rule, 1);

    /// <summary>Sets whether a working rule respects case.</summary>
    public void SetCaseSensitive(ObjectMatchingRule rule, bool caseSensitive)
    {
        ArgumentNullException.ThrowIfNull(rule);
        rule.CaseSensitive = caseSensitive;
    }

    /// <summary>Puts every Object Type's working rules back to what is stored.</summary>
    public void Reset()
    {
        foreach (var state in _types.Values)
        {
            state.Working = state.Stored.Select(rule => Copy(rule, state.ObjectTypeId)).ToList();
            Renumber(state);
        }
    }

    /// <summary>What the edits add up to, counted across every Object Type.</summary>
    public ObjectMatchingRuleStagingSummary Summarise()
    {
        var measures = _types.Values.Select(Measure).ToList();
        return new ObjectMatchingRuleStagingSummary(
            measures.Sum(measure => measure.RulesAdded),
            measures.Sum(measure => measure.RulesRemoved),
            measures.Sum(measure => measure.RulesChanged),
            measures.Any(measure => measure.OrderChanged));
    }

    /// <summary>
    /// The rule sets a save takes: one for each Object Type that differs, holding all of its rules in order. Copies, so a
    /// save may stamp them without touching what is staged.
    /// </summary>
    public IReadOnlyList<ObjectMatchingRuleSet> ToRuleSets() =>
        _types.Values
            .Where(state => Measure(state).HasChanges)
            .Select(state => new ObjectMatchingRuleSet
            {
                ConnectedSystemObjectTypeId = state.ObjectTypeId,
                Rules = state.Working.Select((rule, position) =>
                {
                    var copy = Copy(rule, state.ObjectTypeId);
                    copy.Order = position;
                    return copy;
                }).ToList()
            })
            .ToList();

    /// <summary>
    /// <paramref name="stored"/>, with the working rules standing in for the rules of each Object Type that differs: the
    /// matching an administrator would be saving, for a Configuration Change Preview. Rules of Synchronisation Rules and
    /// of Object Types with no edits are left as they are.
    /// </summary>
    public ObjectMatchingProposal ApplyTo(ObjectMatchingProposal stored)
    {
        ArgumentNullException.ThrowIfNull(stored);

        var changedTypes = _types.Values.Where(state => Measure(state).HasChanges).ToList();
        if (changedTypes.Count == 0)
            return stored;

        var changedTypeIds = changedTypes.Select(state => state.ObjectTypeId).ToHashSet();
        var rules = stored.Rules
            .Where(rule => rule.SyncRuleId != null || rule.ConnectedSystemObjectTypeId == null || !changedTypeIds.Contains(rule.ConnectedSystemObjectTypeId.Value))
            .Concat(changedTypes.SelectMany(state => state.Working).Select(ObjectMatchingRuleProposal.FromRule))
            .ToList();
        return stored with { Rules = rules };
    }

    private TypeState StateFor(int objectTypeId)
    {
        if (!_types.TryGetValue(objectTypeId, out var state))
        {
            state = new TypeState(objectTypeId, []);
            _types[objectTypeId] = state;
        }

        return state;
    }

    private bool Move(int objectTypeId, ObjectMatchingRule rule, int direction)
    {
        if (!_types.TryGetValue(objectTypeId, out var state))
            return false;

        var index = state.Working.IndexOf(rule);
        var target = index + direction;
        if (index < 0 || target < 0 || target >= state.Working.Count)
            return false;

        (state.Working[index], state.Working[target]) = (state.Working[target], state.Working[index]);
        Renumber(state);
        return true;
    }

    private static void Renumber(TypeState state)
    {
        for (var position = 0; position < state.Working.Count; position++)
            state.Working[position].Order = position;
    }

    private static Measurement Measure(TypeState state)
    {
        var storedById = state.Stored.ToDictionary(rule => rule.Id);
        var workingIds = state.Working.Where(rule => rule.Id != 0).Select(rule => rule.Id).ToHashSet();

        var added = state.Working.Count(rule => rule.Id == 0);
        var removed = state.Stored.Count(rule => !workingIds.Contains(rule.Id));
        var changed = state.Working.Count(rule => rule.Id != 0 && storedById.TryGetValue(rule.Id, out var stored) && DefinitionDiffers(stored, rule));

        var keptInWorkingOrder = state.Working.Where(rule => rule.Id != 0 && storedById.ContainsKey(rule.Id)).Select(rule => rule.Id);
        var keptInStoredOrder = state.Stored.Where(rule => workingIds.Contains(rule.Id)).Select(rule => rule.Id);
        var orderChanged = !keptInWorkingOrder.SequenceEqual(keptInStoredOrder);

        return new Measurement(added, removed, changed, orderChanged);
    }

    /// <summary>Whether what the rule matches differs, as a save judges it: not its place in the list.</summary>
    private static bool DefinitionDiffers(ObjectMatchingRule stored, ObjectMatchingRule working)
    {
        if ((stored.MetaverseObjectTypeId ?? stored.MetaverseObjectType?.Id) != (working.MetaverseObjectTypeId ?? working.MetaverseObjectType?.Id)
            || (stored.TargetMetaverseAttributeId ?? stored.TargetMetaverseAttribute?.Id) != (working.TargetMetaverseAttributeId ?? working.TargetMetaverseAttribute?.Id)
            || stored.CaseSensitive != working.CaseSensitive)
            return true;

        return !SourceShape(stored).SequenceEqual(SourceShape(working));
    }

    private static IEnumerable<(int Order, int? AttributeId, string? Expression)> SourceShape(ObjectMatchingRule rule) =>
        rule.Sources
            .Select(source => (source.Order,
                source.ConnectedSystemAttributeId ?? source.ConnectedSystemAttribute?.Id,
                string.IsNullOrWhiteSpace(source.Expression) ? null : source.Expression))
            .OrderBy(shape => shape.Order)
            .ThenBy(shape => shape.Item2)
            .ThenBy(shape => shape.Item3, StringComparer.Ordinal);

    /// <summary>A copy carrying every field a save writes; attribute and Object Type entities are shared, not copied.</summary>
    private static ObjectMatchingRule Copy(ObjectMatchingRule rule, int objectTypeId) => new()
    {
        Id = rule.Id,
        Order = rule.Order,
        Created = rule.Created,
        CreatedByType = rule.CreatedByType,
        CreatedById = rule.CreatedById,
        CreatedByName = rule.CreatedByName,
        LastUpdated = rule.LastUpdated,
        LastUpdatedByType = rule.LastUpdatedByType,
        LastUpdatedById = rule.LastUpdatedById,
        LastUpdatedByName = rule.LastUpdatedByName,
        SyncRuleId = rule.SyncRuleId,
        ConnectedSystemObjectTypeId = objectTypeId,
        MetaverseObjectTypeId = rule.MetaverseObjectTypeId,
        MetaverseObjectType = rule.MetaverseObjectType,
        TargetMetaverseAttributeId = rule.TargetMetaverseAttributeId,
        TargetMetaverseAttribute = rule.TargetMetaverseAttribute,
        CaseSensitive = rule.CaseSensitive,
        Sources = rule.Sources.Select(source => new ObjectMatchingRuleSource
        {
            Id = source.Id,
            Order = source.Order,
            ObjectMatchingRuleId = source.ObjectMatchingRuleId,
            ConnectedSystemAttributeId = source.ConnectedSystemAttributeId,
            ConnectedSystemAttribute = source.ConnectedSystemAttribute,
            Expression = source.Expression
        }).ToList()
    };

    private sealed class TypeState
    {
        public TypeState(int objectTypeId, List<ObjectMatchingRule> stored)
        {
            ObjectTypeId = objectTypeId;
            Stored = stored;
            Working = stored.Select(rule => Copy(rule, objectTypeId)).ToList();
            Renumber(this);
        }

        public int ObjectTypeId { get; }

        public List<ObjectMatchingRule> Stored { get; }

        public List<ObjectMatchingRule> Working { get; set; }
    }

    private readonly record struct Measurement(int RulesAdded, int RulesRemoved, int RulesChanged, bool OrderChanged)
    {
        public bool HasChanges => RulesAdded > 0 || RulesRemoved > 0 || RulesChanged > 0 || OrderChanged;
    }
}
