// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Localisation;

/// <summary>
/// How a Connector's message catalogue is named (#3103): <c>connector:&lt;identifier&gt;/Messages</c>, such as
/// <c>connector:jim.ldap/Messages</c>. The name is stored with every message the Connector writes, so it is the same
/// whether the catalogue ships inside JIM or arrives with an installed Connector.
/// </summary>
public static class ConnectorCatalogueNames
{
    private const string Prefix = "connector:";
    private const string Suffix = "/Messages";

    /// <summary>The catalogue of the Connector whose identifier is <paramref name="identifier"/>.</summary>
    public static string For(string identifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        return Prefix + identifier + Suffix;
    }

    /// <summary>Whether <paramref name="catalogue"/> is a Connector's, rather than one of JIM's own.</summary>
    public static bool IsConnectorCatalogue(string catalogue) =>
        catalogue.StartsWith(Prefix, StringComparison.Ordinal);

    // A Connector's catalogue holds two kinds of text: messages it writes, which the REST API names by key, and text it
    // declares (a setting's label, a step's name, its own description), which the portal shows in place of the stored
    // English and nothing names by key. These prefixes mark the second kind.
    private static readonly string[] DeclaredTextKeyPrefixes = ["Setting_", "SettingGroup_", "Phase_", "Schema_", "Connector_"];

    /// <summary>
    /// Whether <paramref name="key"/> names text a Connector declares (<c>Setting_</c>, <c>SettingGroup_</c>,
    /// <c>Phase_</c>, <c>Schema_</c> or <c>Connector_</c>), rather than a message it writes.
    /// </summary>
    public static bool IsDeclaredText(string key) =>
        DeclaredTextKeyPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal));
}
