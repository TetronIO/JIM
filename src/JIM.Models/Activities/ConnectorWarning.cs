// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;

namespace JIM.Models.Activities;

/// <summary>
/// One warning a Connector raised during a run, as <see cref="ConnectorWarningCollector"/> keeps it for the Activity.
/// </summary>
/// <param name="Key">The Connector's key for the warning, under which a later report replaces this one; null for none.</param>
/// <param name="English">The warning's British English, which the REST API and logs show.</param>
/// <param name="Message">The warning as a message in the Connector's catalogue, so the portal can show it in the reader's
/// language; null for a warning written as English only.</param>
public sealed record ConnectorWarning(string? Key, string English, JimMessage? Message);
