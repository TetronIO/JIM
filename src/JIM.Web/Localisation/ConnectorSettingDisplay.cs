// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using System.Text.RegularExpressions;
using JIM.Models.Localisation;
using JIM.Models.Staging;
using JIM.Connectors;

namespace JIM.Web.Localisation;

/// <summary>
/// How a Connector's declared text reads in the viewer's language (#3030, #3103). A Connector declares its settings in
/// English and JIM copies them into the database, where the English name is an identifier (the Connector looks a value up
/// by it, the REST API and PowerShell address it by it) and a drop-down's value is what is stored and compared. None of
/// that may change, so the translation happens here, at display time: the label, description and choices are looked up in
/// the Connector's own message catalogue (<c>connector:&lt;identifier&gt;/Messages</c>) and fall back to the stored English
/// where the catalogue has no entry, or there is no catalogue at all (a definition no Connector has given an identifier).
/// </summary>
/// <remarks>
/// Keys are <c>Setting_{Setting}_Label</c>, <c>_Description</c> and <c>_Option_{Value}</c>, <c>SettingGroup_{Group}</c>,
/// <c>Connector_Description</c> and <c>Schema_{ObjectType}_{Attribute}_Description</c>, each name written with every run of
/// characters other than letters and digits replaced by one underscore (<see cref="Slug"/>). <c>ConnectorSettingDisplayTests</c>
/// fails the build for a built-in Connector setting with no label.
/// </remarks>
public static partial class ConnectorSettingDisplay
{
    /// <summary>The key of a Connector's own description in its catalogue.</summary>
    public const string ConnectorDescriptionKey = "Connector_Description";

    // The built-in Connectors' catalogues are part of JIM, so they are served wherever this is used.
    static ConnectorSettingDisplay() => BuiltInConnectorCatalogues.EnsureRegistered();

    /// <summary>A name as it appears in a resource key: runs of anything but letters and digits become one underscore.</summary>
    public static string Slug(string value) => NonAlphanumeric().Replace(value, "_").Trim('_');

    /// <summary>The setting's label (its name, for a heading or a field) in the viewer's language.</summary>
    public static string Label(string? connectorIdentifier, string? settingName) =>
        Lookup(connectorIdentifier, settingName, "Label") ?? settingName ?? string.Empty;

    /// <summary>The setting's description in the viewer's language; the stored text where there is no translation.</summary>
    public static string? Description(string? connectorIdentifier, string? settingName, string? stored) =>
        Lookup(connectorIdentifier, settingName, "Description") ?? stored;

    /// <summary>A drop-down choice as it reads in the viewer's language. The choice's English text is what is stored.</summary>
    public static string Option(string? connectorIdentifier, string? settingName, string value) =>
        Lookup(connectorIdentifier, settingName, "Option_" + Slug(value)) ?? value;

    /// <summary>The heading of a group of settings of which some must be filled in, in the viewer's language.</summary>
    public static string Group(string? connectorIdentifier, string groupName) =>
        Find(connectorIdentifier, "SettingGroup_" + Slug(groupName)) ?? groupName;

    /// <summary>A Connector's description in the viewer's language; the stored text where there is no translation.</summary>
    public static string? ConnectorDescription(string? connectorIdentifier, string? stored) =>
        Find(connectorIdentifier, ConnectorDescriptionKey) ?? stored;

    /// <summary>
    /// A schema attribute's description in the viewer's language, where the Connector's catalogue holds one (the Microsoft
    /// Entra ID Connector's curated attributes). An attribute whose description is the Connected System's own text, such
    /// as a directory extension, shows the stored description.
    /// </summary>
    public static string? AttributeDescription(string? connectorIdentifier, string? objectTypeName, string? attributeName, string? stored)
    {
        if (string.IsNullOrEmpty(objectTypeName) || string.IsNullOrEmpty(attributeName))
            return stored;

        return Find(connectorIdentifier, $"Schema_{Slug(objectTypeName)}_{Slug(attributeName)}_Description") ?? stored;
    }

    /// <summary>
    /// What a validation or check finding says, in the viewer's language: its message where it carries one, else the
    /// English text it was given (another system's words, or a message not yet converted). Where the message names
    /// settings (the settings validator's do), each name is shown as its label, so "Please supply a value for Port" reads
    /// with the same words as the field beside it.
    /// </summary>
    public static string Describe(this ConnectorSettingValueValidationResult result, string? connectorIdentifier) =>
        result.ErrorDetail is { } detail ? RelabelSettingNames(detail, connectorIdentifier).ToCurrentLanguage() : result.ErrorMessage ?? string.Empty;

    private static JimMessage RelabelSettingNames(JimMessage message, string? connectorIdentifier)
    {
        if (string.IsNullOrEmpty(connectorIdentifier))
            return message;

        // the settings validator joins names into quoted lists; every other message passes a setting's name on its own
        var quotedLists = message.Catalogue == JIM.Models.Localisation.MessageCatalogues.SettingValidation;
        var arguments = message.Arguments
            .Select(argument =>
                argument.Text is { } text ? new MessageArgument { Text = SettingNamesRelabelled(text, connectorIdentifier, quotedLists) }
                : argument.Message is { } inner ? new MessageArgument { Message = RelabelSettingNames(inner, connectorIdentifier) }
                : argument)
            .ToList();
        return message with { Arguments = arguments };
    }

    private static string SettingNamesRelabelled(string text, string connectorIdentifier, bool quotedLists)
    {
        if (Lookup(connectorIdentifier, text, "Label") is { } label)
            return label;

        return quotedLists
            ? QuotedName().Replace(text, match => "'" + (Lookup(connectorIdentifier, match.Groups[1].Value, "Label") ?? match.Groups[1].Value) + "'")
            : text;
    }

    /// <summary>
    /// A message the Connector produced, in the viewer's language, with each setting it names shown as its label.
    /// </summary>
    public static string Show(JimMessage message, string? connectorIdentifier) =>
        RelabelSettingNames(message, connectorIdentifier).ToCurrentLanguage();

    /// <summary>
    /// What a problem with the SQL Connector's Object Types document says, in the viewer's language; the English the
    /// parser wrote where the problem carries no message.
    /// </summary>
    public static string Text(this JIM.Connectors.Sql.SqlObjectTypesProblem problem) =>
        problem.Detail is { } detail ? Show(detail, ConnectorConstants.SqlConnectorIdentifier) : problem.Message;

    /// <summary>The key of a setting's text in its Connector's catalogue, for tests and tools.</summary>
    public static string KeyFor(string settingName, string part) => $"Setting_{Slug(settingName)}_{part}";

    private static string? Lookup(string? connectorIdentifier, string? settingName, string part) =>
        string.IsNullOrEmpty(settingName) ? null : Find(connectorIdentifier, KeyFor(settingName, part));

    private static string? Find(string? connectorIdentifier, string key) =>
        string.IsNullOrWhiteSpace(connectorIdentifier)
            ? null
            : MessageCatalogueSources.Template(ConnectorCatalogueNames.For(connectorIdentifier), key, CultureInfo.CurrentUICulture);

    [GeneratedRegex("'([^']+)'")]
    private static partial Regex QuotedName();

    [GeneratedRegex("[^A-Za-z0-9]+")]
    private static partial Regex NonAlphanumeric();
}
