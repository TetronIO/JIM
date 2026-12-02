// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Interfaces;
using JIM.Models.Localisation;
using Serilog;

namespace JIM.Utilities;

/// <summary>
/// JIM's side of <see cref="IConnectorProgress"/>: what the server and worker hand to a Connector
/// so it can narrate its internal work, and move between the phases it declared.
/// </summary>
/// <remarks>
/// The guarantees the interface makes to Connector authors are kept here:
/// <list type="bullet">
/// <item>emits are serialised, because a Connector may report from parallel internal work and the
/// delegates typically write through a shared DbContext;</item>
/// <item>a reporting failure is logged and swallowed rather than failing the synchronisation
/// operation, because narration is cosmetic;</item>
/// <item>blank messages are ignored, so a Connector cannot accidentally clear the Activity message;</item>
/// <item>object counts are reported on the same terms, because a lost figure is a cosmetic loss too.</item>
/// </list>
/// Cancellation is deliberately not swallowed: a cancelled run must keep unwinding.
/// </remarks>
public sealed class ConnectorProgress : IConnectorProgress, IDisposable
{
    private readonly Func<string, Task>? _report;
    private readonly Func<string, string?, Task>? _enterPhase;
    private readonly Func<int, Task>? _reportExpectedObjectCount;
    private readonly Func<int, Task>? _reportObjectsRead;
    private readonly Func<JimMessage, Task>? _reportMessage;
    private readonly Func<string, JimMessage, Task>? _enterPhaseMessage;
    private readonly Func<string, JimMessage?, string?, Task>? _reportWarning;
    private readonly Func<int, TimeSpan, Task>? _reportThrottling;
    private readonly SemaphoreSlim? _gate;
    private readonly bool _ownsGate;
    private readonly ILogger _logger;
    private bool _disposed;

    /// <param name="report">Records a narration message against the Activity, or null when the caller does not want progress reported.</param>
    /// <param name="enterPhase">
    /// Moves the Activity to the Connector's declared phase (key, then optional message), or null
    /// when the caller does not track phases. When null, a phase change is still narrated through
    /// <paramref name="report"/> if a message was supplied, so nothing is lost.
    /// </param>
    /// <param name="logger">Optional logger for reporting failures; defaults to the global Serilog logger.</param>
    /// <param name="reportMessage">
    /// Records narration a Connector wrote as a message in its own catalogue (#3103). When null, the message's British
    /// English goes to <paramref name="report"/> instead.
    /// </param>
    /// <param name="enterPhaseMessage">
    /// Moves to a declared phase with narration written as a message. When null, the message's British English goes to
    /// <paramref name="enterPhase"/>, or, without phase tracking, the message is narrated as <c>ReportAsync</c> would.
    /// </param>
    /// <param name="sharedGate">
    /// Optional semaphore owned by the caller. Pass the caller's own progress gate when the caller
    /// also reports progress concurrently, so that both kinds of emit serialise against each other.
    /// When supplied, the gate is not disposed with this instance.
    /// </param>
    /// <param name="reportWarning">
    /// Records a warning the Connector raised (its British English, the message where it wrote one, and its key), or
    /// null when the caller keeps no warnings (#1468). Unlike narration, a warning is not cosmetic, so callers that run a
    /// Connector for an Activity always supply it.
    /// </param>
    /// <param name="reportThrottling">
    /// Records throttling the Connector reported (how many times, and how long in all, since its last report), or null
    /// when the caller keeps none (#1468). Supplied wherever <paramref name="reportWarning"/> is.
    /// </param>
    public ConnectorProgress(
        Func<string, Task>? report,
        Func<string, string?, Task>? enterPhase = null,
        ILogger? logger = null,
        SemaphoreSlim? sharedGate = null,
        Func<int, Task>? reportExpectedObjectCount = null,
        Func<int, Task>? reportObjectsRead = null,
        Func<JimMessage, Task>? reportMessage = null,
        Func<string, JimMessage, Task>? enterPhaseMessage = null,
        Func<string, JimMessage?, string?, Task>? reportWarning = null,
        Func<int, TimeSpan, Task>? reportThrottling = null)
    {
        _report = report;
        _reportMessage = reportMessage;
        _enterPhaseMessage = enterPhaseMessage;
        _reportWarning = reportWarning;
        _reportThrottling = reportThrottling;
        _enterPhase = enterPhase;
        _reportExpectedObjectCount = reportExpectedObjectCount;
        _reportObjectsRead = reportObjectsRead;
        _logger = logger ?? Log.ForContext<ConnectorProgress>();

        if (report == null && enterPhase == null && reportExpectedObjectCount == null && reportObjectsRead == null &&
            reportMessage == null && enterPhaseMessage == null && reportWarning == null && reportThrottling == null)
            return;

        _gate = sharedGate ?? new SemaphoreSlim(1, 1);
        _ownsGate = sharedGate == null;
    }

    /// <summary>
    /// A progress reporter that records nothing. For callers with no Activity to report against
    /// (tooling, tests), so that a Connector never has to check whether anybody is listening.
    /// </summary>
    public static IConnectorProgress None { get; } = new ConnectorProgress(report: null);

    /// <inheritdoc />
    public Task EnterPhaseAsync(string phaseKey, string? message = null)
    {
        if (string.IsNullOrWhiteSpace(phaseKey))
            return Task.CompletedTask;

        if (_enterPhase != null)
            return GuardAsync(() => _enterPhase(phaseKey, message));

        // No phase tracking on this path: the narration is still worth showing.
        return message == null ? Task.CompletedTask : ReportAsync(message);
    }

    /// <inheritdoc />
    public Task ReportAsync(string message)
    {
        if (_report == null || string.IsNullOrWhiteSpace(message))
            return Task.CompletedTask;

        return GuardAsync(() => _report(message));
    }

    /// <inheritdoc />
    public Task EnterPhaseAsync(string phaseKey, JimMessage message)
    {
        // like a blank message, a missing one is ignored: narration must never fail a run
        if (message is null || string.IsNullOrWhiteSpace(phaseKey))
            return Task.CompletedTask;

        if (_enterPhaseMessage != null)
            return GuardAsync(() => _enterPhaseMessage(phaseKey, message));

        if (_enterPhase != null)
            return EnterPhaseAsync(phaseKey, message.ToEnglish());

        // No phase tracking on this path: the narration is still worth showing.
        return ReportAsync(message);
    }

    /// <inheritdoc />
    public Task ReportAsync(JimMessage message)
    {
        if (message is null)
            return Task.CompletedTask;

        if (_reportMessage == null)
            return ReportAsync(message.ToEnglish());

        return GuardAsync(() => _reportMessage(message));
    }

    /// <inheritdoc />
    public Task ReportExpectedObjectCountAsync(int objectCount) =>
        _reportExpectedObjectCount == null ? Task.CompletedTask : GuardAsync(() => _reportExpectedObjectCount(objectCount));

    /// <inheritdoc />
    public Task ReportObjectsReadAsync(int objectCount) =>
        _reportObjectsRead == null ? Task.CompletedTask : GuardAsync(() => _reportObjectsRead(objectCount));

    /// <inheritdoc />
    public Task ReportWarningAsync(string message, string? key = null)
    {
        if (_reportWarning == null || string.IsNullOrWhiteSpace(message))
            return Task.CompletedTask;

        return GuardAsync(() => _reportWarning(message, null, key));
    }

    /// <inheritdoc />
    public Task ReportWarningAsync(JimMessage message, string? key = null)
    {
        // like a blank message, a missing one is ignored: reporting must never fail a run
        if (_reportWarning == null || message is null)
            return Task.CompletedTask;

        return GuardAsync(() => _reportWarning(message.ToEnglish(), message, key));
    }

    /// <inheritdoc />
    public Task ReportThrottlingAsync(int times, TimeSpan waited)
    {
        if (_reportThrottling == null || (times <= 0 && waited <= TimeSpan.Zero))
            return Task.CompletedTask;

        return GuardAsync(() => _reportThrottling(times, waited));
    }

    private async Task GuardAsync(Func<Task> emit)
    {
        if (_gate == null)
            return;

        // No cancellation token: a progress emit is not a cancellation point, and the delegates
        // themselves surface cancellation if the run is aborting.
        await _gate.WaitAsync();
        try
        {
            await emit();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "ConnectorProgress: Failed to report Connector progress. The operation continues");
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_ownsGate)
            _gate?.Dispose();
    }
}
