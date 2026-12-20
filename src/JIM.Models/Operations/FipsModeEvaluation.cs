// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Operations;

/// <summary>
/// The verdict on a JIM process's FIPS mode: whether it was asked for, whether the process is in it, and, when the two
/// disagree or the switch is not understood, why.
/// </summary>
public sealed record FipsModeEvaluation
{
    /// <summary>
    /// Whether <c>JIM_FIPS_MODE</c> asks for FIPS mode.
    /// </summary>
    public bool Requested { get; init; }

    /// <summary>
    /// Whether the process is in strict FIPS mode: the validated FIPS provider active, the default provider not, and
    /// every algorithm fetched from the FIPS provider.
    /// </summary>
    public bool Enabled { get; init; }

    /// <summary>
    /// The FIPS provider's version when <see cref="Enabled"/>, otherwise null.
    /// </summary>
    public string? ProviderVersion { get; init; }

    /// <summary>
    /// Why the process must not start, or null when it may. Set when FIPS mode was asked for and is not in force, or
    /// when <c>JIM_FIPS_MODE</c> holds a value other than true or false.
    /// </summary>
    public string? Problem { get; init; }
}
