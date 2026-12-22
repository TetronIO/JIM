// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.ComponentModel.DataAnnotations.Schema;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Interfaces;
using JIM.Models.Logic.DTOs;
using JIM.Models.Staging;
using JIM.Models.Utility;
using JIM.Models.Localisation;
using JIM.Models.Resources;
namespace JIM.Models.Logic;

/// <summary>
/// Defines the rules for how one or more attributes should flow between JIM and a Connected System, or visa-versa.
/// </summary>
public class SyncRule : IAuditable, IValidated
{
    public int Id { get; set; }
        
    public string Name { get; set; } = null!;

    /// <summary>
    /// An optional description of what this Synchronisation Rule does, for administrator reference.
    /// </summary>
    public string? Description { get; set; }

    public DateTime Created { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The type of security principal that created this entity.
    /// </summary>
    public ActivityInitiatorType CreatedByType { get; set; }

    /// <summary>
    /// The unique identifier of the principal that created this entity.
    /// Null for system-created (seeded) entities.
    /// </summary>
    public Guid? CreatedById { get; set; }

    /// <summary>
    /// The display name of the principal at the time of creation.
    /// Retained even if the principal is later deleted.
    /// </summary>
    public string? CreatedByName { get; set; }

    /// <summary>
    /// When the Synchronisation Rule was last modified by an admin. Not the last time it was evaluated during a sync run.
    /// </summary>
    public DateTime? LastUpdated { get; set; }

    /// <summary>
    /// For an export rule, when JIM began recording which Connected System Objects it covers (#2826); null for a rule that existed before
    /// the record did, until its existing coverage has been recorded once. While null, a Connected System Object the rule starts covering
    /// is recorded without the rule sending every attribute it writes, since JIM cannot tell new coverage from coverage
    /// that predates the record.
    /// </summary>
    public DateTime? CoverageRecordedAt { get; set; }

    /// <summary>
    /// The type of security principal that last modified this entity.
    /// </summary>
    public ActivityInitiatorType LastUpdatedByType { get; set; }

    /// <summary>
    /// The unique identifier of the principal that last modified this entity.
    /// </summary>
    public Guid? LastUpdatedById { get; set; }

    /// <summary>
    /// The display name of the principal at the time of the last modification.
    /// </summary>
    public string? LastUpdatedByName { get; set; }
        
    /// <summary>
    /// The Connected System this Synchronisation Rule applies to. A Synchronisation Rule applies to a single Connected System only.
    /// </summary>
    public ConnectedSystem ConnectedSystem { get; set; } = null!;
    public int ConnectedSystemId { get; set; }
        
    /// <summary>
    /// What type of object should this Synchronisation Rule apply to in the Connected System?
    /// </summary>
    public ConnectedSystemObjectType ConnectedSystemObjectType { get; set; } = null!;
    public int ConnectedSystemObjectTypeId { get; set; }
        
    /// <summary>
    /// What type of object in the Metaverse, should this Synchronisation Rule apply to?
    /// </summary>
    public MetaverseObjectType MetaverseObjectType { get; set; } = null!;
    public int MetaverseObjectTypeId { get; set; }

    /// <summary>
    /// The Metaverse Object Type this rule flows to, as it stands now: the navigation when it is loaded, otherwise the
    /// foreign key. A rule being created in the portal has the type chosen on the navigation, and the scalar stays 0
    /// until the save copies it across, after the checks that run before the write (#1750). The rule-level sibling of
    /// <see cref="SyncRuleMapping.ResolveTargetMetaverseAttributeId"/>.
    /// </summary>
    public int ResolveMetaverseObjectTypeId() => MetaverseObjectType?.Id ?? MetaverseObjectTypeId;
        
    /// <summary>
    /// Which direction should the data flow? Either in to JIM, or out from it.
    /// </summary>
    public SyncRuleDirection Direction { get; set; }
        
    /// <summary>
    /// Should this Synchronisation Rule also cause an object to be created in the Connected System, or just update attributes for existing objects?
    /// This is normally set to true when the Connected System is a 'downstream' system that JIM is responsible for managing objects in.
    /// Though it can be set to false if it's a source system (i.e. HR), or if that system has its own Joiner processes.
    /// </summary>
    public bool? ProvisionToConnectedSystem { get; set; }

    /// <summary>
    /// Should this Synchronisation Rule also cause an object imported from a Connected System to be projected (created in) the Metaverse? 
    /// This is normally set to true for a source system (i.e. HR).
    /// </summary>              
    public bool? ProjectToMetaverse { get; set; }

    /// <summary>
    /// A Synchronisation Rule can be disabled, meaning it will not be evaluated when Run Profiles are executed.
    /// This can be especially useful for admins when they need to be able to easily stop synchronising specific objects for a given system, without changing the sync schedule(s).
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Why this Synchronisation Rule is disabled, when something disabled it on the administrator's behalf
    /// (the schema refresh decision's "Apply and Disable Dependents" option names the refresh and the schema
    /// change here, #1485). Null when the rule is enabled, and null when an administrator disabled it
    /// themselves; the presence of a reason is what distinguishes the two. Cleared whenever an enabled rule
    /// is saved.
    /// </summary>
    public string? DisabledReason { get; set; }

    /// <summary>
    /// For Export rules: Action to take when an MVO falls out of scope.
    /// Only applies when Direction = Export.
    /// </summary>
    public OutboundDeprovisionAction OutboundDeprovisionAction { get; set; } = OutboundDeprovisionAction.Disconnect;

    /// <summary>
    /// For Export rules whose <see cref="OutboundDeprovisionAction"/> is Disable: whether an account JIM disabled is
    /// re-enabled when this rule covers its person again (#3356). An Attribute Flow that sets the account's enabled state
    /// decides it instead. On for a new rule; off for one that existed before the setting did, so an upgrade never starts
    /// re-enabling leavers' accounts.
    /// </summary>
    public bool ReEnableOnReturn { get; set; } = true;

    /// <summary>
    /// For Import rules: Action to take when a CSO falls out of scope.
    /// Only applies when Direction = Import.
    /// </summary>
    public InboundOutOfScopeAction InboundOutOfScopeAction { get; set; } = InboundOutOfScopeAction.Disconnect;

    /// <summary>
    /// For Export rules: what happens to the values this rule wrote to a Connected System Object when a Metaverse Object leaves its scope
    /// and the Connected System Object stays (#2826). Only applies when Direction = Export.
    /// </summary>
    public OutboundOutOfScopeAction OutboundOutOfScopeAction { get; set; } = OutboundOutOfScopeAction.RecallValues;

    /// <summary>
    /// For Export rules: When true (default), inbound changes from the target system will trigger
    /// re-evaluation of this export rule to detect and remediate drift.
    /// Set to false to allow drift (e.g., for emergency access scenarios).
    /// Only applicable when Direction = Export.
    /// </summary>
    public bool EnforceState { get; set; } = true;

    /// <summary>
    /// Contains all the logic that controls what attributes on a Metaverse Object should flow to what Connected System Object attribute,
    /// or visa-versa, depending on the Synchronisation Rule direction.
    /// </summary>
    public List<SyncRuleMapping> AttributeFlowRules { get; set; } = new();

    /// <summary>
    /// The Metaverse-Derived Attribute Flows (#1750, FR 3) the save that returned this instance left with a missing
    /// input: disabling the rule, or removing, disabling or retargeting its mappings, took away the last enabled
    /// contributor of an attribute they read. Transient: never persisted, and empty on every ordinary read. Filled on
    /// the instance the caller holds, as <see cref="SyncRuleMapping.SaveWarnings"/> is, so a REST response, a
    /// PowerShell cmdlet or the portal can report them without a second round trip.
    /// </summary>
    [NotMapped]
    public List<DependentDerivedFlow> SaveDependentDerivedFlows { get; } = [];

    /// <summary>
    /// Every warning the save that returned this instance raised about its Attribute Flows
    /// (<see cref="SyncRuleMapping.SaveWarnings"/>: a derived flow calling a non-repeatable function, #1750, or a
    /// problem with an expression the save left as it was, #2055 Phase 3), each once, in mapping order. The one list the
    /// portal and the REST API report, so neither says more or less than the other.
    /// </summary>
    [NotMapped]
    public IReadOnlyList<string> AttributeFlowSaveWarnings =>
        AttributeFlowRules.SelectMany(mapping => mapping.SaveWarnings).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// Every warning the save that returned this instance raised about its Scoping Criteria
    /// (<see cref="SyncRuleScopingCriteria.SaveWarnings"/>: a problem with a criterion the save left as it was, #2054),
    /// each once. Reported beside <see cref="AttributeFlowSaveWarnings"/> by the portal and the REST API.
    /// </summary>
    [NotMapped]
    public IReadOnlyList<string> ScopingSaveWarnings => ScopingWarningsOf(ObjectScopingCriteriaGroups).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// The warnings the save that returned this instance raised about the rule as a whole rather than one of its Attribute
    /// Flows or Scoping Criteria: another enabled export rule targeting the same objects (#2820). Transient: never
    /// persisted, and empty on every ordinary read.
    /// </summary>
    [NotMapped]
    public List<string> RuleSaveWarnings { get; } = [];

    /// <summary>
    /// The warnings in <see cref="RuleSaveWarnings"/> that carry a message the portal shows in the viewer's language
    /// (#3030), keyed by their British English. Never serialised.
    /// </summary>
    [NotMapped]
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<string, JIM.Models.Localisation.JimMessage> RuleSaveWarningDetails { get; } = new(StringComparer.Ordinal);

    /// <summary>Raises a rule-level save warning: its English joins <see cref="RuleSaveWarnings"/> and its message is kept beside it.</summary>
    public void AddRuleSaveWarning(JIM.Models.Localisation.JimMessage detail)
    {
        var english = JIM.Models.Localisation.MessageRenderer.ToEnglish(detail);
        RuleSaveWarnings.Add(english);
        RuleSaveWarningDetails[english] = detail;
    }

    /// <summary>
    /// The message behind one of <see cref="SaveWarnings"/>, for the portal to show in the viewer's language (#3030), or
    /// null where the warning is English only (text another part of JIM produced). Match is on the warning's English.
    /// </summary>
    public JIM.Models.Localisation.JimMessage? DescribeSaveWarning(string warning)
    {
        if (RuleSaveWarningDetails.TryGetValue(warning, out var ruleDetail))
            return ruleDetail;

        var mappingDetail = AttributeFlowRules.Select(mapping => mapping.SaveWarningDetails.GetValueOrDefault(warning)).FirstOrDefault(detail => detail != null);
        if (mappingDetail != null)
            return mappingDetail;

        return ScopingDetailsOf(ObjectScopingCriteriaGroups).Select(details => details.GetValueOrDefault(warning)).FirstOrDefault(detail => detail != null);
    }

    private static IEnumerable<Dictionary<string, JIM.Models.Localisation.JimMessage>> ScopingDetailsOf(IEnumerable<SyncRuleScopingCriteriaGroup> groups) =>
        groups.SelectMany(group => group.Criteria.Select(criterion => criterion.SaveWarningDetails).Concat(ScopingDetailsOf(group.ChildGroups)));

    /// <summary>
    /// Every warning the save that returned this instance raised: <see cref="RuleSaveWarnings"/>, then
    /// <see cref="AttributeFlowSaveWarnings"/>, then <see cref="ScopingSaveWarnings"/>, each once. The one list the portal
    /// and the REST API report, so neither says more or less than the other.
    /// </summary>
    [NotMapped]
    public IReadOnlyList<string> SaveWarnings =>
        RuleSaveWarnings.Concat(AttributeFlowSaveWarnings).Concat(ScopingSaveWarnings).Distinct(StringComparer.Ordinal).ToList();

    private static IEnumerable<string> ScopingWarningsOf(IEnumerable<SyncRuleScopingCriteriaGroup> groups) =>
        groups.SelectMany(group => group.Criteria.SelectMany(criterion => criterion.SaveWarnings).Concat(ScopingWarningsOf(group.ChildGroups)));

    /// <summary>
    /// Contains all the logic that determines how Connected System Objects should match a counterpart in the Metaverse.
    /// Used when the Connected System's ObjectMatchingRuleMode is set to SyncRule (advanced mode).
    /// When ObjectMatchingRuleMode is ConnectedSystem (default), rules are defined on the ConnectedSystemObjectType instead.
    /// </summary>
    public List<ObjectMatchingRule> ObjectMatchingRules { get; set; } = new();

    /// <summary>
    /// Whether, and how, this rule gives a newly provisioned account its first password.
    /// <para>
    /// Null means no initial password, which is where every rule starts. Only meaningful alongside
    /// <see cref="ProvisionToConnectedSystem"/>, since a rule that never creates anything never has an account
    /// to set a first password on.
    /// </para>
    /// </summary>
    public SyncRuleInitialPassword? InitialPassword { get; set; }

    /// <summary>
    /// Backlink for Entity Framework purposes to all Activities for this SyncRule.
    /// </summary>
    public List<Activity> Activities { get; set; } = null!;

    /// <summary>
    /// Contains the scoping criteria that determines which objects are in scope for this Synchronisation Rule.
    /// For Export rules: evaluates Metaverse Object attributes to determine which MVOs should be exported.
    /// For Import rules: evaluates Connected System Object attributes to determine which CSOs should be projected/joined.
    /// No rules mean all objects of the applicable type are in scope.
    /// </summary>
    public List<SyncRuleScopingCriteriaGroup> ObjectScopingCriteriaGroups { get; set; } = new();

    public override string ToString()
    {
        return $"Synchronisation Rule: {Name} ({Id})";
    }

    public bool IsValid()
    {
        return !Validate().Any(q => q.Level > ValidityStatusItemLevel.Warning);
    }

    public List<ValidityStatusItem> Validate()
    {
        var response = new List<ValidityStatusItem>();

        if (string.IsNullOrEmpty(Name))
            response.Add(new ValidityStatusItem(ValidityStatusItemLevel.Error, Msg(nameof(SyncRuleMessages.NameMustBeSet))));

        if (ConnectedSystem == null)
            response.Add(new ValidityStatusItem(ValidityStatusItemLevel.Error, Msg(nameof(SyncRuleMessages.ConnectedSystemMustBeSet))));

        if (ConnectedSystemObjectType == null)
            response.Add(new ValidityStatusItem(ValidityStatusItemLevel.Error, Msg(nameof(SyncRuleMessages.ConnectedSystemObjectTypeMustBeSet))));

        if (MetaverseObjectType == null)
            response.Add(new ValidityStatusItem(ValidityStatusItemLevel.Error, Msg(nameof(SyncRuleMessages.MetaverseObjectTypeMustBeSet))));

        if (Direction == SyncRuleDirection.NotSet)
            response.Add(new ValidityStatusItem(ValidityStatusItemLevel.Error, Msg(nameof(SyncRuleMessages.DirectionMustBeSet))));

        // Only warn about missing matching rules if this Synchronisation Rule manages its own matching rules (Advanced Mode)
        // In Simple Mode (ObjectMatchingRuleMode.ConnectedSystem), matching rules are defined on the Connected System
        if (Direction == SyncRuleDirection.Import &&
            ObjectMatchingRules.Count == 0 &&
            ConnectedSystem?.ObjectMatchingRuleMode != ObjectMatchingRuleMode.ConnectedSystem)
            response.Add(new ValidityStatusItem(ValidityStatusItemLevel.Warning, Msg(nameof(SyncRuleMessages.NoObjectMatchingRules))));

        if (AttributeFlowRules.Count == 0)
            response.Add(new ValidityStatusItem(ValidityStatusItemLevel.Warning, Msg(nameof(SyncRuleMessages.NoAttributeFlowRules))));

        AddCredentialAttributeErrors(response);
        AddCredentialLikeAttributeWarnings(response);

        return response;
    }

    /// <summary>
    /// Refuses an Attribute Flow that reads or writes an attribute on the credential denylist (<c>password</c>,
    /// <c>unicodePwd</c>), so the Synchronisation Rule cannot be saved until the mapping is removed (#2091).
    /// <para>
    /// An Error rather than a warning, unlike the heuristic below: the denylist names attributes that certainly hold
    /// credentials. Export evaluation already stages nothing for such a mapping and schema import blocks the attribute;
    /// this stops the configuration claiming otherwise, and replaces the warning the heuristic would no longer raise for
    /// a denied name.
    /// </para>
    /// </summary>
    private void AddCredentialAttributeErrors(List<ValidityStatusItem> response)
    {
        foreach (var attributeName in AttributeFlowRules
                     .SelectMany(mapping => mapping.Sources.Select(source => source.ConnectedSystemAttribute?.Name)
                         .Append(mapping.TargetConnectedSystemAttribute?.Name))
                     .Where(CredentialAttributes.IsCredentialAttribute)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            response.Add(new ValidityStatusItem(ValidityStatusItemLevel.Error,
                Msg(nameof(SyncRuleMessages.CredentialAttributeFlow), attributeName)));
        }
    }

    /// <summary>
    /// Warns where an Attribute Flow targets an attribute whose name suggests it holds a credential (#1119,
    /// requirement 16).
    /// <para>
    /// The well-known credential attributes are blocked outright by <see cref="CredentialAttributes"/>, but
    /// an administrator can rename an attribute and a target system can use a name JIM has never heard of, so
    /// nothing otherwise stops an Attribute Flow carrying a password as an ordinary value. Doing so persists the
    /// secret as a Connected System Object attribute value and a Metaverse Object attribute value, in both change
    /// histories, in Pending Exports, in export previews, in search results and the API, and in every database
    /// backup: the exact exposure the password channel exists to avoid, reintroduced by the back door.
    /// </para>
    /// <para>
    /// A warning rather than a refusal, deliberately. The check is a substring match on a name, so it will
    /// sometimes be wrong, and JIM does not own an administrator's schema; this is a guardrail that makes the
    /// safe path the obvious one and the dangerous path deliberate, not a security boundary.
    /// </para>
    /// </summary>
    private void AddCredentialLikeAttributeWarnings(List<ValidityStatusItem> response)
    {
        // Named one at a time rather than gathered into a single warning: an administrator acts on one attribute
        // at a time, and a list of names in one line is easy to skim past.
        foreach (var attributeName in AttributeFlowRules
                     .SelectMany(mapping => new[]
                     {
                         mapping.TargetMetaverseAttribute?.Name,
                         mapping.TargetConnectedSystemAttribute?.Name
                     })
                     .Where(CredentialAttributes.HasCredentialLikeName)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            response.Add(new ValidityStatusItem(ValidityStatusItemLevel.Warning,
                Msg(nameof(SyncRuleMessages.CredentialLikeAttributeFlow), attributeName)));
        }
    }

    private static JimMessage Msg(string key, params MessageArgument[] arguments) =>
        JimMessage.Create(MessageCatalogues.SyncRule, key, arguments);
}