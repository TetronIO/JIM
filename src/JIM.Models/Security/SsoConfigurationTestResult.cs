// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Security;

/// <summary>
/// What a test of sign-in settings found (#3151): one result for each check, in the order they were made.
/// </summary>
public sealed record SsoConfigurationTestResult(IReadOnlyList<SsoConfigurationCheck> Checks)
{
    /// <summary>Whether no check failed. A warning does not fail the test.</summary>
    public bool Passed => Checks.All(check => check.Outcome != SsoConfigurationCheckOutcome.Failed);

    /// <summary>How many checks failed.</summary>
    public int FailedCount => Checks.Count(check => check.Outcome == SsoConfigurationCheckOutcome.Failed);

    /// <summary>How many checks could not confirm the settings.</summary>
    public int WarningCount => Checks.Count(check => check.Outcome == SsoConfigurationCheckOutcome.Warning);
}
