// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Staging;

/// <summary>
/// Defines a setting that a Connector will ask the administrator to supply a value for. 
/// JIM will discover these when inspecting a Connector and create internal copies of it's own, that it will then reference in ConnectedSystemSettingValue objects.
/// </summary>
public class ConnectorSetting
{
    public string? Name { get; set; }

    public string? Description { get; set; }

    /// <summary>
    /// An example value to show the administrator beneath the setting, such as a complete JSON document to copy
    /// from. Kept apart from <see cref="Description"/> so the portal can render it as a code block with its line
    /// breaks and indentation intact, rather than folded into the description's paragraph.
    /// </summary>
    public string? Example { get; set; }

    public ConnectedSystemSettingCategory Category { get; set; }

    public ConnectedSystemSettingType Type { get; set; }

    public bool? DefaultCheckboxValue { get; set; }

    public string? DefaultStringValue { get; set; }

    public int? DefaultIntValue { get; set; }

    public List<string>? DropDownValues { get; set; }

    public bool Required { get; set; }

    /// <summary>
    /// When set, at least one setting in the same named group must have a value supplied by the administrator.
    /// Use for either/or requirements, where individual settings are optional but the group as a whole is required.
    /// Grouped settings should share the same Category and be declared consecutively so the UI can render them together.
    /// Members are never required individually, including where they declare <see cref="RequiredWhenSetting"/>: the
    /// group's <see cref="RequiredGroupCardinality"/> is what decides how many of them need a value. Combine with
    /// <see cref="RequiredWhenSetting"/> to scope the whole either/or to a subset of configurations; a group whose
    /// members do not currently apply asks for nothing.
    /// Enforced generically by JIM when validating Connected System settings; see ConnectorSettingValidator.
    /// </summary>
    public string? RequiredGroup { get; set; }

    /// <summary>
    /// When the setting belongs to a <see cref="RequiredGroup"/>, controls how many group members may have a value.
    /// Defaults to <see cref="ConnectorSettingRequiredGroupCardinality.AtLeastOne"/>; use
    /// <see cref="ConnectorSettingRequiredGroupCardinality.ExactlyOne"/> for mutually exclusive settings where
    /// supplying more than one is an error. All members of the same group should declare the same cardinality.
    /// Ignored when <see cref="RequiredGroup"/> is not set.
    /// </summary>
    public ConnectorSettingRequiredGroupCardinality RequiredGroupCardinality { get; set; } = ConnectorSettingRequiredGroupCardinality.AtLeastOne;

    /// <summary>
    /// The Name of another setting that controls whether this setting is relevant. When set, this setting is only
    /// relevant (shown and required) while the controlling setting's current value is <see cref="RequiredWhenValue"/> or one
    /// of <see cref="RequiredWhenValues"/>;
    /// otherwise it is hidden in the UI and ignored by validation. Use for conditionally-relevant settings, e.g. a
    /// setting that only applies when a "use secure connection" checkbox is enabled. Must be paired with
    /// one or both of them. Conditions may be chained: a setting whose controlling setting is itself
    /// hidden is hidden too, so a value left behind by an earlier configuration never brings it back.
    /// Enforced generically; see ConnectorSettingValidator.
    /// </summary>
    public string? RequiredWhenSetting { get; set; }

    /// <summary>
    /// The value the <see cref="RequiredWhenSetting"/> must currently hold for this setting to be relevant.
    /// Compared as a string: for a checkbox controlling setting use "true"/"false"; for a drop-down use the option text;
    /// for an integer use its decimal string. Ignored when <see cref="RequiredWhenSetting"/> is not set.
    /// </summary>
    public string? RequiredWhenValue { get; set; }

    /// <summary>
    /// The values that make this setting relevant, where more than one does: the setting is relevant while the
    /// <see cref="RequiredWhenSetting"/> holds any of them. Compared as <see cref="RequiredWhenValue"/> is. A setting
    /// that declares this also declares <see cref="RequiredWhenValue"/>, as one of the values, so that an API client
    /// written before this existed still sees a condition it understands. Null for a setting with a single value.
    /// </summary>
    public List<string>? RequiredWhenValues { get; set; }

    /// <summary>
    /// The key of the feature flag this setting belongs to, for a setting whose feature is still behind one. While that
    /// flag is off the setting is unavailable: left out of what the portal and the REST API offer, and refused when a
    /// request sets it. A value saved while the flag was on is kept, so turning the flag off changes what is offered,
    /// never what is stored. Null for an ordinary setting.
    /// </summary>
    public string? FeatureFlagKey { get; set; }
}