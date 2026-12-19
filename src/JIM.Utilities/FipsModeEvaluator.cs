// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Operations;

namespace JIM.Utilities;

/// <summary>
/// Judges a JIM process's FIPS mode: the <c>JIM_FIPS_MODE</c> switch against what the process read from its OpenSSL.
/// </summary>
/// <remarks>
/// <para>
/// FIPS mode is strict (#256): asked for, it means the validated FIPS provider active, the default provider not, and
/// every algorithm fetched with <c>fips=yes</c>, so nothing outside the module can be used. Anything short of that
/// stops the process, rather than letting it run believing it is in FIPS mode. The switch takes true or false only;
/// any other value stops the process too, so a value such as "yes" cannot be read as off without anyone knowing.
/// </para>
/// <para>
/// The image's entrypoint is what puts the process in FIPS mode (it runs the module's self-tests and points OpenSSL at
/// it); this is the check that it worked. With the switch off, the process reports what it is in, so an operator who
/// configured OpenSSL by hand is told the truth.
/// </para>
/// </remarks>
public static class FipsModeEvaluator
{
    /// <summary>
    /// The version of OpenSSL's FIPS provider with a FIPS 140-3 validation that JIM's images carry.
    /// </summary>
    public const string ValidatedProviderVersion = "3.5.9";

    /// <summary>
    /// The CMVP certificate number of <see cref="ValidatedProviderVersion"/>.
    /// </summary>
    public const string CertificateNumber = "5586";

    private const string SwitchName = "JIM_FIPS_MODE";

    /// <summary>
    /// Judges the switch's value against the reading.
    /// </summary>
    /// <param name="switchValue">The value of <c>JIM_FIPS_MODE</c>; null or empty means off.</param>
    /// <param name="reading">What the process read from its OpenSSL.</param>
    public static FipsModeEvaluation Evaluate(string? switchValue, FipsProviderReading reading)
    {
        ArgumentNullException.ThrowIfNull(reading);

        var enabled = IsStrictFipsMode(reading);
        var providerVersion = enabled ? reading.FipsProviderVersion : null;
        var value = switchValue?.Trim() ?? string.Empty;

        if (value.Length == 0 || value.Equals("false", StringComparison.OrdinalIgnoreCase))
            return new FipsModeEvaluation { Requested = false, Enabled = enabled, ProviderVersion = providerVersion };

        if (!value.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            return new FipsModeEvaluation
            {
                Requested = false,
                Enabled = false,
                Problem = $"{SwitchName} is \"{value}\". Set it to true to run in FIPS mode, or false (or leave it unset) to run without."
            };
        }

        return new FipsModeEvaluation
        {
            Requested = true,
            Enabled = enabled,
            ProviderVersion = providerVersion,
            Problem = enabled ? null : DescribeShortfall(reading)
        };
    }

    private static bool IsStrictFipsMode(FipsProviderReading reading) =>
        reading.FipsProviderActive
        && !reading.DefaultProviderActive
        && reading.FipsPropertyDefault
        && reading.FipsProviderVersion == ValidatedProviderVersion;

    private static string DescribeShortfall(FipsProviderReading reading)
    {
        var shortfalls = new List<string>();
        if (!reading.FipsProviderActive)
            shortfalls.Add("the FIPS provider is not active");
        else if (reading.FipsProviderVersion != ValidatedProviderVersion)
            shortfalls.Add($"the FIPS provider is version {reading.FipsProviderVersion ?? "unknown"}, not the validated {ValidatedProviderVersion}");
        if (reading.DefaultProviderActive)
            shortfalls.Add("the default provider is active beside it");
        if (!reading.FipsPropertyDefault)
            shortfalls.Add("algorithms are not fetched with fips=yes by default");

        return $"{SwitchName} is true, but this process is not in FIPS mode: {string.Join("; ", shortfalls)}. "
            + "JIM's container image puts its services in FIPS mode when it starts them; check that the container runs the image's own entrypoint.";
    }
}
