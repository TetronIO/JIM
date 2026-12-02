// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Interfaces;
using JIM.Models.Localisation;

namespace JIM.Utilities.Tests;

/// <summary>
/// The guarantees JIM makes to Connector authors about progress reporting (#637, #454): emits are
/// serialised, a failure to narrate never fails the run, and cancellation still propagates.
/// </summary>
[TestFixture]
public class ConnectorProgressTests
{
    [Test]
    public async Task ReportAsync_WithReportDelegate_ForwardsMessagesInOrderAsync()
    {
        var messages = new List<string>();
        using var progress = new ConnectorProgress(message =>
        {
            messages.Add(message);
            return Task.CompletedTask;
        });

        await progress.ReportAsync("Loading existing export file...");
        await progress.ReportAsync("Writing 10 rows to output file...");

        Assert.That(messages, Is.EqualTo(new[] { "Loading existing export file...", "Writing 10 rows to output file..." }));
    }

    [Test]
    public async Task ReportExpectedObjectCountAsync_WithDelegate_ForwardsTheCountAsync()
    {
        var counts = new List<int>();
        using var progress = new ConnectorProgress(
            report: null,
            reportExpectedObjectCount: count =>
            {
                counts.Add(count);
                return Task.CompletedTask;
            });

        await progress.ReportExpectedObjectCountAsync(120_000);
        await progress.ReportExpectedObjectCountAsync(120_400);

        Assert.That(counts, Is.EqualTo(new[] { 120_000, 120_400 }),
            "A Connector may correct the figure it first gave, so every report has to reach JIM.");
    }

    [Test]
    public async Task ReportObjectsReadAsync_WithDelegate_ForwardsTheCountAsync()
    {
        var counts = new List<int>();
        using var progress = new ConnectorProgress(
            report: null,
            reportObjectsRead: count =>
            {
                counts.Add(count);
                return Task.CompletedTask;
            });

        await progress.ReportObjectsReadAsync(10_000);
        await progress.ReportObjectsReadAsync(20_000);

        Assert.That(counts, Is.EqualTo(new[] { 10_000, 20_000 }));
    }

    [Test]
    public async Task ReportExpectedObjectCountAsync_WhenTheDelegateThrows_DoesNotFailTheRunAsync()
    {
        // Counting is cosmetic, exactly as narration is; losing a figure must not cost a run.
        using var progress = new ConnectorProgress(
            report: null,
            reportExpectedObjectCount: _ => throw new InvalidOperationException("The Activity could not be written"));

        await progress.ReportExpectedObjectCountAsync(500);

        Assert.Pass();
    }

    [Test]
    public async Task ReportCounts_WithNoCountDelegates_DoNothingAsync()
    {
        // A Connector never checks whether anybody is listening.
        using var progress = new ConnectorProgress(report: null);

        await progress.ReportExpectedObjectCountAsync(500);
        await progress.ReportObjectsReadAsync(250);
        await ConnectorProgress.None.ReportExpectedObjectCountAsync(500);
        await ConnectorProgress.None.ReportObjectsReadAsync(250);

        Assert.Pass();
    }

    [Test]
    public async Task ReportAsync_WithNoReportDelegate_DoesNothingAsync()
    {
        // Connectors never check whether anybody is listening, so a reporter that records nothing
        // has to be safe to call.
        using var progress = new ConnectorProgress(report: null);

        await progress.ReportAsync("Reading the file...");
        await progress.EnterPhaseAsync("read");

        Assert.Pass();
    }

    [Test]
    public async Task None_IsSafeToCallAsync()
    {
        await ConnectorProgress.None.ReportAsync("Parsed 50,000 rows...");
        await ConnectorProgress.None.EnterPhaseAsync("parse", "Parsed 50,000 rows...");

        Assert.Pass();
    }

    [Test]
    public async Task ReportAsync_WithEmptyMessage_DoesNotReportAsync()
    {
        var reportCount = 0;
        using var progress = new ConnectorProgress(_ =>
        {
            reportCount++;
            return Task.CompletedTask;
        });

        await progress.ReportAsync(string.Empty);
        await progress.ReportAsync("   ");

        Assert.That(reportCount, Is.Zero, "An empty message would blank the Activity message for no benefit");
    }

    [Test]
    public async Task EnterPhaseAsync_WithPhaseDelegate_ForwardsTheKeyAndMessageAsync()
    {
        var transitions = new List<(string Key, string? Message)>();
        using var progress = new ConnectorProgress(
            report: _ => Task.CompletedTask,
            enterPhase: (key, message) =>
            {
                transitions.Add((key, message));
                return Task.CompletedTask;
            });

        await progress.EnterPhaseAsync("load-existing-file");
        await progress.EnterPhaseAsync("merge", "Merging 100 changes into file...");

        Assert.That(transitions, Is.EqualTo(new[]
        {
            ("load-existing-file", (string?)null),
            ("merge", (string?)"Merging 100 changes into file...")
        }));
    }

    [Test]
    public async Task EnterPhaseAsync_WithBlankKey_IsIgnoredAsync()
    {
        var transitions = 0;
        using var progress = new ConnectorProgress(
            report: _ => Task.CompletedTask,
            enterPhase: (_, _) =>
            {
                transitions++;
                return Task.CompletedTask;
            });

        await progress.EnterPhaseAsync("   ");

        Assert.That(transitions, Is.Zero);
    }

    [Test]
    public async Task EnterPhaseAsync_WithNoPhaseDelegate_StillNarratesTheMessageAsync()
    {
        // Callers that do not track phases (an export path reporting counts only) must not lose the
        // Connector's narration just because it arrived attached to a phase change.
        var messages = new List<string>();
        using var progress = new ConnectorProgress(message =>
        {
            messages.Add(message);
            return Task.CompletedTask;
        });

        await progress.EnterPhaseAsync("merge", "Merging 100 changes into file...");

        Assert.That(messages, Is.EqualTo(new[] { "Merging 100 changes into file..." }));
    }

    [Test]
    public async Task ReportAsync_WithConcurrentEmits_SerialisesReportsAsync()
    {
        var concurrentEmits = 0;
        var maxConcurrentEmits = 0;
        using var progress = new ConnectorProgress(async _ =>
        {
            var current = Interlocked.Increment(ref concurrentEmits);
            InterlockedMax(ref maxConcurrentEmits, current);
            await Task.Delay(10);
            Interlocked.Decrement(ref concurrentEmits);
        });

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => progress.ReportAsync($"page {i}"))));

        Assert.That(maxConcurrentEmits, Is.EqualTo(1),
            "Report delegates typically write to a shared DbContext, so emits from a connector's parallel internal work must not overlap");
    }

    [Test]
    public void ReportAsync_WhenReportDelegateThrows_DoesNotPropagate()
    {
        using var progress = new ConnectorProgress(_ => throw new InvalidOperationException("activity update failed"));

        // Progress reporting is cosmetic; a failure to narrate must never fail a synchronisation run.
        Assert.That(async () => await progress.ReportAsync("Merging 100 changes into file..."), Throws.Nothing);
    }

    [Test]
    public void EnterPhaseAsync_WhenPhaseDelegateThrows_DoesNotPropagate()
    {
        using var progress = new ConnectorProgress(
            report: _ => Task.CompletedTask,
            enterPhase: (_, _) => throw new InvalidOperationException("phase write failed"));

        Assert.That(async () => await progress.EnterPhaseAsync("write"), Throws.Nothing);
    }

    [Test]
    public void ReportAsync_WhenReportDelegateCancelled_PropagatesCancellation()
    {
        using var progress = new ConnectorProgress(_ => throw new OperationCanceledException());

        // A cancelled run must keep unwinding rather than being masked by the progress guard.
        Assert.ThrowsAsync<OperationCanceledException>(async () => await progress.ReportAsync("Querying root DSE..."));
    }

    [Test]
    public async Task ReportAsync_WithSharedGate_SerialisesAgainstTheCallersOwnEmitsAsync()
    {
        using var sharedGate = new SemaphoreSlim(1, 1);
        var reported = false;
        using var progress = new ConnectorProgress(_ =>
        {
            reported = true;
            return Task.CompletedTask;
        }, sharedGate: sharedGate);

        await sharedGate.WaitAsync();
        var emit = progress.ReportAsync("Exporting");

        await Task.Delay(50);
        Assert.That(reported, Is.False, "The emit must wait on the caller's gate while the caller is reporting its own progress");

        sharedGate.Release();
        await emit;
        Assert.That(reported, Is.True);
    }

    [Test]
    public async Task Dispose_WithSharedGate_LeavesTheGateUsableAsync()
    {
        using var sharedGate = new SemaphoreSlim(1, 1);
        var progress = new ConnectorProgress(_ => Task.CompletedTask, sharedGate: sharedGate);

        progress.Dispose();

        // The caller owns the shared gate and may still be using it after the connector call returns.
        await sharedGate.WaitAsync();
        sharedGate.Release();
        Assert.Pass();
    }

    [Test]
    public void ConnectorProgress_ImplementsTheConnectorFacingContract()
    {
        Assert.That(new ConnectorProgress(report: null), Is.InstanceOf<IConnectorProgress>());
    }

    // A Connector's narration as a message in its own catalogue (#3103), so the Activity can show it in the
    // administrator's language.
    private static readonly JimMessage ReadingRegion =
        JimMessage.Create("connector:test.example/Messages", "ReadingRegion", "EMEA");

    [Test]
    public async Task ReportAsync_Message_WithAMessageDelegate_ForwardsTheMessageAsync()
    {
        var messages = new List<JimMessage>();
        using var progress = new ConnectorProgress(
            report: _ => Task.CompletedTask,
            reportMessage: message =>
            {
                messages.Add(message);
                return Task.CompletedTask;
            });

        await progress.ReportAsync(ReadingRegion);

        Assert.That(messages, Is.EqualTo(new[] { ReadingRegion }));
    }

    [Test]
    public async Task ReportAsync_Message_WithOnlyATextDelegate_ForwardsItsEnglishAsync()
    {
        // A caller with nowhere to keep a message still gets the narration, in English.
        var texts = new List<string>();
        using var progress = new ConnectorProgress(text =>
        {
            texts.Add(text);
            return Task.CompletedTask;
        });

        await progress.ReportAsync(ReadingRegion);

        Assert.That(texts, Is.EqualTo(new[] { ReadingRegion.ToEnglish() }));
    }

    [Test]
    public async Task EnterPhaseAsync_Message_WithAPhaseMessageDelegate_ForwardsTheKeyAndTheMessageAsync()
    {
        var entered = new List<(string Key, JimMessage Message)>();
        using var progress = new ConnectorProgress(
            report: _ => Task.CompletedTask,
            enterPhase: (_, _) => Task.CompletedTask,
            enterPhaseMessage: (key, message) =>
            {
                entered.Add((key, message));
                return Task.CompletedTask;
            });

        await progress.EnterPhaseAsync("read", ReadingRegion);

        Assert.That(entered, Is.EqualTo(new[] { ("read", ReadingRegion) }));
    }

    [Test]
    public async Task EnterPhaseAsync_Message_WithoutPhaseTracking_NarratesTheMessageAsync()
    {
        var messages = new List<JimMessage>();
        using var progress = new ConnectorProgress(
            report: _ => Task.CompletedTask,
            reportMessage: message =>
            {
                messages.Add(message);
                return Task.CompletedTask;
            });

        await progress.EnterPhaseAsync("read", ReadingRegion);

        Assert.That(messages, Is.EqualTo(new[] { ReadingRegion }), "the narration is still worth showing");
    }

    [Test]
    public async Task EnterPhaseAsync_Message_WithOnlyATextPhaseDelegate_ForwardsItsEnglishAsync()
    {
        var entered = new List<(string Key, string? Message)>();
        using var progress = new ConnectorProgress(
            report: _ => Task.CompletedTask,
            enterPhase: (key, message) =>
            {
                entered.Add((key, message));
                return Task.CompletedTask;
            });

        await progress.EnterPhaseAsync("read", ReadingRegion);

        Assert.That(entered, Is.EqualTo(new[] { ("read", (string?)ReadingRegion.ToEnglish()) }));
    }

    [Test]
    public async Task ReportAsync_Message_WhenReportingFails_DoesNotThrowAsync()
    {
        using var progress = new ConnectorProgress(
            report: _ => Task.CompletedTask,
            reportMessage: _ => throw new InvalidOperationException("the Activity could not be written"));

        Assert.That(async () => await progress.ReportAsync(ReadingRegion), Throws.Nothing);
    }

    [Test]
    public async Task ReportWarningAsync_Text_ForwardsItWithItsKeyAsync()
    {
        var warnings = new List<(string English, JimMessage? Message, string? Key)>();
        using var progress = new ConnectorProgress(
            report: null,
            reportWarning: (english, message, key) =>
            {
                warnings.Add((english, message, key));
                return Task.CompletedTask;
            });

        await progress.ReportWarningAsync("The service provider rate-limited JIM 3 times.", "Throttled");
        await progress.ReportWarningAsync("Something else happened.");

        Assert.That(warnings, Is.EqualTo(new[]
        {
            ("The service provider rate-limited JIM 3 times.", (JimMessage?)null, (string?)"Throttled"),
            ("Something else happened.", (JimMessage?)null, (string?)null)
        }));
    }

    [Test]
    public async Task ReportWarningAsync_Message_ForwardsTheMessageAndItsEnglishAsync()
    {
        var warnings = new List<(string English, JimMessage? Message, string? Key)>();
        using var progress = new ConnectorProgress(
            report: null,
            reportWarning: (english, message, key) =>
            {
                warnings.Add((english, message, key));
                return Task.CompletedTask;
            });

        await progress.ReportWarningAsync(ReadingRegion, "Region");

        Assert.That(warnings, Is.EqualTo(new[] { (ReadingRegion.ToEnglish(), (JimMessage?)ReadingRegion, (string?)"Region") }),
            "The message travels so the Activity can show it in the reader's language; its English is what logs and the REST API read.");
    }

    [Test]
    public async Task ReportWarningAsync_BlankOrMissing_IsIgnoredAsync()
    {
        var count = 0;
        using var progress = new ConnectorProgress(
            report: null,
            reportWarning: (_, _, _) =>
            {
                count++;
                return Task.CompletedTask;
            });

        await progress.ReportWarningAsync("   ");
        await progress.ReportWarningAsync((JimMessage)null!);

        Assert.That(count, Is.Zero);
    }

    [Test]
    public void ReportWarningAsync_WhenRecordingFails_DoesNotThrow()
    {
        using var progress = new ConnectorProgress(
            report: null,
            reportWarning: (_, _, _) => throw new InvalidOperationException("the warning could not be recorded"));

        Assert.That(async () => await progress.ReportWarningAsync("Throttled."), Throws.Nothing,
            "A warning is reporting, and reporting must never fail the run.");
    }

    [Test]
    public void ReportWarningAsync_OnNone_DoesNothing()
    {
        Assert.That(async () => await ConnectorProgress.None.ReportWarningAsync("Throttled.", "Throttled"), Throws.Nothing);
    }

    [Test]
    public async Task ReportThrottlingAsync_ForwardsTheTimesAndTheWaitAsync()
    {
        var reports = new List<(int Times, TimeSpan Waited)>();
        using var progress = new ConnectorProgress(
            report: null,
            reportThrottling: (times, waited) =>
            {
                reports.Add((times, waited));
                return Task.CompletedTask;
            });

        await progress.ReportThrottlingAsync(3, TimeSpan.FromSeconds(9));
        await progress.ReportThrottlingAsync(0, TimeSpan.Zero);

        Assert.That(reports, Is.EqualTo(new[] { (3, TimeSpan.FromSeconds(9)) }), "a report of nothing is ignored");
    }

    [Test]
    public void ReportThrottlingAsync_WhenRecordingFails_DoesNotThrow()
    {
        using var progress = new ConnectorProgress(
            report: null,
            reportThrottling: (_, _) => throw new InvalidOperationException("the throttling could not be recorded"));

        Assert.That(async () => await progress.ReportThrottlingAsync(1, TimeSpan.FromSeconds(5)), Throws.Nothing);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var previous = Interlocked.CompareExchange(ref target, value, current);
            if (previous == current)
                return;
            current = previous;
        }
    }
}
