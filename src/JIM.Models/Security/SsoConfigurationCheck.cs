// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;

namespace JIM.Models.Security;

/// <summary>
/// What one check of sign-in settings found (#3151): the settings it read, its outcome, and for a problem the value
/// expected, the value found and where to fix it. It never holds a secret or a token.
/// </summary>
public sealed record SsoConfigurationCheck
{
    /// <summary>Which check this is.</summary>
    public required SsoConfigurationCheckKind Kind { get; init; }

    /// <summary>What the check found.</summary>
    public required SsoConfigurationCheckOutcome Outcome { get; init; }

    /// <summary>The settings the check is about, by their environment variable names: for a problem, the ones to change.</summary>
    public required IReadOnlyList<string> Settings { get; init; }

    /// <summary>What the check found, in a sentence.</summary>
    public required JimMessage Summary { get; init; }

    /// <summary>The value the check expected, where it found another.</summary>
    public JimMessage? Expected { get; init; }

    /// <summary>The value the check found.</summary>
    public JimMessage? Received { get; init; }

    /// <summary>Where to fix the problem.</summary>
    public JimMessage? Fix { get; init; }
}
