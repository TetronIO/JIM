// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using Humanizer;
using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Models.Localisation;
using JIM.Models.Staging.DTOs;
using JIM.Web.Resources;

namespace JIM.Web.Models;

/// <summary>
/// How the export settling window a Connector declares (#3210) is shown with its other capabilities (#3217): on the
/// Connector's page as one more read-only entry, and as a link to that page from the statement on a Run Profile
/// Execution Item that an export is awaiting confirmation.
/// </summary>
public static class ConnectorExportSettlingDisplay
{
    private const string ConnectorPageBase = "/admin/connected-systems/connectors/";

    /// <summary>
    /// The statements a confirming import makes about an export it has held for settling. Only these lead to the
    /// Connector's page: an information statement about anything else has nothing to do with the window.
    /// </summary>
    private static readonly HashSet<string> HeldForSettlingKeys = new(StringComparer.Ordinal)
    {
        nameof(ActivityMessages.ExportAwaitingConfirmation),
        nameof(ActivityMessages.ExportedCreateAwaitingConfirmation),
        nameof(ActivityMessages.ExportedCreateNotReturnedAwaitingConfirmation)
    };

    /// <summary>
    /// Whether the Connector declares a window, which is what ticks the entry. A zero or negative duration is no
    /// window, as it is to the synchronisation.
    /// </summary>
    public static bool IsDeclared(TimeSpan? window) => window is { } declared && declared > TimeSpan.Zero;

    /// <summary>
    /// The entry's label: "Eventually consistent: exports settle within 10 minutes" where the Connector declares a
    /// window, and "Eventually consistent" alone where it declares none.
    /// </summary>
    public static string Label(TimeSpan? window) =>
        window is { } declared && IsDeclared(declared)
            ? string.Format(CultureInfo.CurrentCulture, ConnectorText.EventuallyConsistentWithin, Duration(declared))
            : ConnectorText.EventuallyConsistent;

    /// <summary>
    /// A window written out in the language the portal is shown in: "10 minutes", "45 seconds", "2 hours", and its
    /// two largest units where it is not a whole number of one ("1 minute, 30 seconds"). Humanizer writes it, with
    /// the French and German text the portal already ships for it, so no unit is spelled out here.
    /// </summary>
    public static string Duration(TimeSpan window) =>
        window.Humanize(precision: 2, culture: CultureInfo.CurrentUICulture, minUnit: TimeUnit.Second);

    /// <summary>
    /// The address of the Connector's page, for the link under a statement that an export is awaiting confirmation;
    /// null where no link belongs: the statement is about something else, the Connected System is gone, or the viewer
    /// is not an administrator and so cannot open that page.
    /// </summary>
    /// <param name="information">The Run Profile Execution Item's information statement, if it has one.</param>
    /// <param name="connectedSystem">The Connected System the import ran against.</param>
    /// <param name="isAdministrator">Whether the viewer is an administrator.</param>
    public static string? ConnectorPageFor(JimMessage? information, ConnectedSystemHeader? connectedSystem, bool isAdministrator)
    {
        if (!isAdministrator || information == null || connectedSystem == null || connectedSystem.ConnectorId <= 0)
            return null;

        return information.Catalogue == ApplicationMessageCatalogues.Activities && HeldForSettlingKeys.Contains(information.Key)
            ? ConnectorPageBase + connectedSystem.ConnectorId.ToString(CultureInfo.InvariantCulture)
            : null;
    }
}
