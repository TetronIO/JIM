// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Operations;

/// <summary>
/// What a JIM process read from the OpenSSL it runs against: which providers are active, whether algorithms are
/// fetched from the FIPS provider by default, and the FIPS provider's version.
/// </summary>
/// <remarks>
/// Read once at start-up by the OpenSSL FIPS probe, and judged by the FIPS mode evaluator against the switch
/// (<c>JIM_FIPS_MODE</c>). See issue #256.
/// </remarks>
public sealed record FipsProviderReading
{
    /// <summary>
    /// A reading of a process whose OpenSSL could not be inspected (not Linux, or no OpenSSL 3 library): nothing active.
    /// </summary>
    public static FipsProviderReading Unavailable { get; } = new();

    /// <summary>
    /// Whether the FIPS provider is active.
    /// </summary>
    public bool FipsProviderActive { get; init; }

    /// <summary>
    /// Whether the default provider is active. In strict FIPS mode it must not be, so that nothing outside the FIPS
    /// module can be used.
    /// </summary>
    public bool DefaultProviderActive { get; init; }

    /// <summary>
    /// Whether algorithms are fetched with the <c>fips=yes</c> property by default.
    /// </summary>
    public bool FipsPropertyDefault { get; init; }

    /// <summary>
    /// The FIPS provider's version, for example 3.5.9, or null when it is not active.
    /// </summary>
    public string? FipsProviderVersion { get; init; }
}
