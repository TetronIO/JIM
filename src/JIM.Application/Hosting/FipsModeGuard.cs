// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Operations;
using JIM.Utilities;

namespace JIM.Application.Hosting;

/// <summary>
/// The FIPS mode check every JIM service runs first thing at start-up. It reads <c>JIM_FIPS_MODE</c>, asks OpenSSL what
/// the process is actually running, and records the verdict as <see cref="Current"/> for the heartbeat and the health
/// report. A service whose verdict carries a <see cref="FipsModeEvaluation.Problem"/> must not start: it logs the
/// problem and exits with <see cref="RefusedExitCode"/>.
/// </summary>
/// <remarks>
/// FIPS mode is strict. Asking for it and getting anything less (the default provider loaded beside the FIPS one, a
/// provider other than the validated version, algorithms not fetched with <c>fips=yes</c>) is a refusal, never a
/// warning: an organisation that switched FIPS mode on is relying on every operation going through the validated
/// module, and a service that started anyway would quietly break that promise.
/// </remarks>
public static class FipsModeGuard
{
    /// <summary>
    /// The exit code of a service that refused to start because of its FIPS mode. 78 is the conventional "configuration
    /// error" code (<c>EX_CONFIG</c>), and differs from the 1 a host returns when a background service fails, so a
    /// container runtime, systemd or a monitoring system can tell the two apart.
    /// </summary>
    public const int RefusedExitCode = 78;

    private static readonly FipsModeEvaluation NotChecked = new();

    private static FipsModeEvaluation _current = NotChecked;

    /// <summary>
    /// The verdict of this process's start-up check; off and not requested until <see cref="Check"/> has run.
    /// </summary>
    public static FipsModeEvaluation Current => _current;

    /// <summary>
    /// Checks this process's FIPS mode against <c>JIM_FIPS_MODE</c>, records the verdict as <see cref="Current"/> and
    /// returns it.
    /// </summary>
    /// <param name="readEnvironment">Reads an environment variable; null reads the process's own.</param>
    /// <param name="readProvider">Reads what OpenSSL is running; null asks the process's OpenSSL.</param>
    public static FipsModeEvaluation Check(Func<string, string?>? readEnvironment = null, Func<FipsProviderReading>? readProvider = null)
    {
        var switchValue = (readEnvironment ?? Environment.GetEnvironmentVariable)(Constants.Config.FipsMode);
        var reading = (readProvider ?? OpenSslFipsProbe.Read)();
        _current = FipsModeEvaluator.Evaluate(switchValue, reading);
        return _current;
    }

    /// <summary>
    /// One line for the start-up log saying which mode the process runs in.
    /// </summary>
    public static string Describe(FipsModeEvaluation evaluation) => evaluation.Enabled
        ? $"FIPS mode is on: cryptography runs in the OpenSSL FIPS Provider {evaluation.ProviderVersion} (CMVP certificate #{FipsModeEvaluator.CertificateNumber}), approved mode only."
        : "FIPS mode is off.";

    /// <summary>
    /// Puts <see cref="Current"/> back to its unchecked state, so one test's verdict cannot leak into the next.
    /// </summary>
    internal static void ResetForTests() => _current = NotChecked;
}
