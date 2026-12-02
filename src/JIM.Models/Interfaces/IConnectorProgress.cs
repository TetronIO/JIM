// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;

namespace JIM.Models.Interfaces;

/// <summary>
/// How a Connector tells JIM what it is doing while a Run Profile executes. Handed to every
/// interaction interface, and never null, so a Connector can narrate without ceremony.
/// </summary>
/// <remarks>
/// <para>
/// JIM's own object counts cannot move while a Connector call is in flight (nothing has been
/// returned yet), so this is the only thing distinguishing a healthy long phase from a stuck run.
/// </para>
/// <para>
/// Reporting is cosmetic and JIM treats it that way: emits are serialised (safe to call from
/// parallel internal work), a failure to record one is logged and swallowed rather than failing
/// the run, and blank messages are ignored. Cancellation still propagates, so an aborting run
/// keeps unwinding.
/// </para>
/// </remarks>
public interface IConnectorProgress
{
    /// <summary>
    /// Moves to one of the phases this Connector declared through
    /// <see cref="IConnectorPhases"/>, which shows as the step now running inside the JIM phase
    /// that called the Connector.
    /// </summary>
    /// <param name="phaseKey">
    /// The Connector's own phase key, exactly as declared. A key that was never declared still
    /// shows up, appended as an extra step, rather than being dropped.
    /// </param>
    /// <param name="message">
    /// Optional narration to show alongside the step, for detail the step's name cannot carry
    /// ("Fetching User objects from Employees (page 3)..."). Omit it to show the step's name.
    /// </param>
    Task EnterPhaseAsync(string phaseKey, string? message = null);

    /// <summary>
    /// Moves to one of this Connector's declared phases, narrating it with a message from the Connector's own catalogue
    /// (<c>connector:&lt;identifier&gt;/Messages</c>), so the step reads in the administrator's language (#3103).
    /// JIM keeps the message's British English beside it for the REST API and logs.
    /// </summary>
    Task EnterPhaseAsync(string phaseKey, JimMessage message) => EnterPhaseAsync(phaseKey, message.ToEnglish());

    /// <summary>
    /// Narrates progress within the phase currently running, without moving to another one. Use it
    /// for a phase that takes a while and has something to say the object counts cannot ("Reading
    /// the EMEA region...").
    /// </summary>
    /// <remarks>
    /// Emit on phase and page boundaries rather than per object: each emit is a small write, and a
    /// message nobody can read at speed is worse than one that changes every few seconds. How many
    /// objects have arrived, how fast and how long is left are rendered from the counts reported
    /// through <see cref="ReportObjectsReadAsync"/> and <see cref="ReportExpectedObjectCountAsync"/>,
    /// so a message repeating any of them says the same thing twice.
    /// </remarks>
    Task ReportAsync(string message);

    /// <summary>
    /// Narrates progress with a message from the Connector's own catalogue (<c>connector:&lt;identifier&gt;/Messages</c>),
    /// so it reads in the administrator's language (#3103). Everything said of <see cref="ReportAsync(string)"/> applies.
    /// </summary>
    Task ReportAsync(JimMessage message) => ReportAsync(message.ToEnglish());

    /// <summary>
    /// States how many objects this Connector will hand over in total for this run, once it knows.
    /// Report it and the Activity shows a real percentage and a time remaining from that moment;
    /// say nothing and the run counts up without either, which is all JIM can honestly show.
    /// </summary>
    /// <param name="objectCount">
    /// The whole run's expected object count, not the current page's. Report it again to correct
    /// it: a figure that turns out to be short is raised to what has actually arrived rather than
    /// letting a bar read past complete.
    /// </param>
    /// <remarks>
    /// Recommended wherever the Connected System can be asked cheaply: a file's rows can be counted
    /// before they are parsed, and a query's result set is often stated in its response. A
    /// Connector that would have to do its own work twice to answer should say nothing instead.
    /// </remarks>
    Task ReportExpectedObjectCountAsync(int objectCount);

    /// <summary>
    /// Reports how many objects this Connector has read so far within the call it is currently
    /// serving, so the Activity's counters move while a long call is in flight rather than only
    /// when it returns. JIM adds this to the objects earlier calls already delivered.
    /// </summary>
    /// <remarks>
    /// Worth reporting for a Connector that returns everything in one call, where otherwise nothing
    /// moves until the whole system has been read. A Connector that returns a page at a time gains
    /// little: JIM counts each page as it arrives.
    /// </remarks>
    Task ReportObjectsReadAsync(int objectCount);

    /// <summary>
    /// Raises a warning about how this run went that is not about any one object: a Delta Import that had to read
    /// everything, a service provider that throttled the run, a faster way of exporting that had to be given up. JIM
    /// records it on the run's Activity, which then completes with warnings rather than failing, and creates no Run
    /// Profile Execution Item for it, so the error counts are unaffected.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every distinct warning reaches the Activity, each as its own paragraph, up to a cap per run. A warning reported
    /// again with the same text is shown once. Report a condition that recurs during the run (each throttled request,
    /// say) as one running total under one <paramref name="key"/>: each report under a key replaces the last, so the
    /// Activity shows the total as it stood when the run ended rather than a line per occurrence.
    /// </para>
    /// <para>
    /// Warn only where an administrator would act on it or would otherwise be misled about the run. A condition that
    /// occurs on every run of a healthy Connected System is not a warning: flagging every run trains people to ignore
    /// the status. Log it instead.
    /// </para>
    /// </remarks>
    /// <param name="message">The warning, in British English.</param>
    /// <param name="key">Identifies the warning across reports in this run; null when each report stands alone.</param>
    Task ReportWarningAsync(string message, string? key = null) => Task.CompletedTask;

    /// <summary>
    /// Raises a warning written as a message in the Connector's own catalogue (<c>connector:&lt;identifier&gt;/Messages</c>),
    /// so it reads in the administrator's language (#3103). Everything said of <see cref="ReportWarningAsync(string, string?)"/>
    /// applies.
    /// </summary>
    Task ReportWarningAsync(JimMessage message, string? key = null) =>
        message is null ? Task.CompletedTask : ReportWarningAsync(message.ToEnglish(), key);

    /// <summary>
    /// Reports that the Connected System made this Connector wait: how many times, and for how long in all, since the
    /// Connector's last report. Count a wait the Connected System asked for (an HTTP 429, a <c>Retry-After</c>, a pause
    /// because its rate-limit allowance is nearly spent), not a retry of a transient failure on your own back-off, and
    /// not pacing you apply of your own accord.
    /// </summary>
    /// <remarks>
    /// Report the raw figures and leave the judgement to JIM: it adds up every report in the run, from every Connector
    /// instance a parallel export uses, and puts one warning on the Activity only when the waiting cost a real share of
    /// the run, so a Connected System that throttles a little on every run does not turn every run amber. The same
    /// threshold and wording then apply to every Connector. Count where the waits happen (typically your HTTP client)
    /// and report from where this reporter already is, after each call; there is no need to thread it down.
    /// </remarks>
    /// <param name="times">How many times the Connected System made the Connector wait since its last report.</param>
    /// <param name="waited">How long those waits came to.</param>
    Task ReportThrottlingAsync(int times, TimeSpan waited) => Task.CompletedTask;
}
