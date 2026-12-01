// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using System.Text.RegularExpressions;
using JIM.Connectors;
using JIM.Models.Activities;
using JIM.Models.Localisation;
using JIM.Web.Resources;

namespace JIM.Web.Localisation;

/// <summary>
/// The name of a Run Profile phase as a person reads it, in their language (#3030). Phases are stored with their
/// English name, but the key (<c>import.fetch</c>) is the stable identity, so the portal looks the name up by key in
/// <c>Resources/RunPhaseText.resx</c> (<c>Import_Fetch</c>) and falls back to the stored English when there is no entry.
/// A step a Connector declares (<c>connector:fetch</c>) is named in that Connector's own catalogue, as <c>Phase_fetch</c>
/// (#3103), so the portal needs to know which Connector ran.
/// </summary>
public static partial class RunPhaseDisplay
{
    // The built-in Connectors' catalogues are part of JIM, so they are served wherever this is used.
    static RunPhaseDisplay() => BuiltInConnectorCatalogues.EnsureRegistered();

    /// <summary>
    /// The phase's name in the viewer's language, or <paramref name="fallbackEnglish"/> when none is translated.
    /// </summary>
    /// <param name="key">The phase's key: one of JIM's own, or a Connector's qualified with its prefix.</param>
    /// <param name="fallbackEnglish">The name the phase was stored with.</param>
    /// <param name="connectorIdentifier">
    /// The identifier of the Connector that ran, whose catalogue names its own steps; null where it is not known, which
    /// leaves a Connector's step with its stored English.
    /// </param>
    public static string Name(string key, string fallbackEnglish, string? connectorIdentifier = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.StartsWith(ActivityPhase.ConnectorPhaseKeyPrefix, StringComparison.Ordinal))
        {
            return string.IsNullOrWhiteSpace(connectorIdentifier)
                ? fallbackEnglish
                : MessageCatalogueSources.Template(ConnectorCatalogueNames.For(connectorIdentifier),
                      ConnectorPhaseKey(key[ActivityPhase.ConnectorPhaseKeyPrefix.Length..]), CultureInfo.CurrentUICulture)
                  ?? fallbackEnglish;
        }

        return RunPhaseText.ResourceManager.GetString(ResourceKeyFor(key), CultureInfo.CurrentUICulture) ?? fallbackEnglish;
    }

    /// <summary>
    /// The key of a Connector's step in its catalogue: <c>Phase_</c> and the step's own key (as the Connector declares it,
    /// without JIM's prefix), with every run of characters other than letters and digits made one underscore.
    /// </summary>
    public static string ConnectorPhaseKey(string connectorPhaseKey) =>
        "Phase_" + NonAlphanumeric().Replace(connectorPhaseKey, "_").Trim('_');

    /// <summary>The resource key for a phase key: each dot-separated part capitalised and joined with underscores.</summary>
    public static string ResourceKeyFor(string phaseKey) => string.Join('_', phaseKey
        .Split('.')
        .Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

    [GeneratedRegex("[^A-Za-z0-9]+")]
    private static partial Regex NonAlphanumeric();
}
