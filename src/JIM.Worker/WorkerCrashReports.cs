// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text.Json;

namespace JIM.Worker;

/// <summary>A crash report .NET wrote when the Worker last crashed, as the next start reads it.</summary>
/// <param name="Path">Where the report is now (renamed once read, so it is reported once).</param>
/// <param name="WrittenAtUtc">When .NET wrote it, which is when the Worker crashed.</param>
/// <param name="Location">Where the crashing thread stopped: a native library and function, a managed method, or an
/// unhandled exception's type; null when the report does not say.</param>
/// <param name="Deliberate">True when the Worker ended itself (<see cref="Environment.FailFast(string)"/>, as the memory
/// guard does once it has recorded why on the Activities), which is not a crash to report.</param>
internal sealed record WorkerCrashReport(string Path, DateTime WrittenAtUtc, string? Location, bool Deliberate);

/// <summary>
/// Reads the crash reports .NET writes when the Worker crashes (#3339). A crash in native code, such as a segmentation
/// fault in a system library, ends the process at once: nothing reaches JIM's logs, and Docker or Podman simply
/// starts it again. The Worker image sets <c>DOTNET_EnableCrashReportOnly</c>, so .NET writes a JSON report of the
/// crashing thread's stack (no memory) to the log volume, named by <c>DOTNET_DbgMiniDumpName</c>; the next start reads
/// it, so the interrupted Activities and the log can say where the Worker crashed.
/// </summary>
internal static class WorkerCrashReports
{
    internal const string ReportSuffix = ".crashreport.json";
    internal const string ReportedSuffix = ".crashreport.reported.json";

    /// <summary>How many reports, read or not, are kept; older ones are deleted, so a crash loop cannot fill the volume.</summary>
    internal const int Kept = 10;

    /// <summary>
    /// The directory crash reports are written to, from the value of <c>DOTNET_DbgMiniDumpName</c>, or null when it
    /// names none (crash reports are off, as outside the Worker image).
    /// </summary>
    internal static string? DirectoryOf(string? dumpName)
    {
        if (string.IsNullOrWhiteSpace(dumpName))
            return null;

        var directory = System.IO.Path.GetDirectoryName(dumpName);
        return string.IsNullOrEmpty(directory) ? null : directory;
    }

    /// <summary>
    /// Returns the newest report not yet read, or null when there is none. Every unread report is marked as read, so
    /// each is reported by one start only, and all but the newest <see cref="Kept"/> reports are deleted. A report
    /// that cannot be read or renamed is skipped and left for a person to look at: the start must not fail for it.
    /// </summary>
    internal static WorkerCrashReport? TakeNewest(string directory, Action<string, Exception>? onProblem = null)
    {
        if (!Directory.Exists(directory))
            return null;

        WorkerCrashReport? newest = null;
        foreach (var file in new DirectoryInfo(directory).GetFiles("*" + ReportSuffix).OrderBy(f => f.LastWriteTimeUtc))
        {
            try
            {
                var (location, deliberate) = Describe(File.ReadAllText(file.FullName));
                var writtenAt = file.LastWriteTimeUtc;
                var reported = file.FullName[..^ReportSuffix.Length] + ReportedSuffix;
                file.MoveTo(reported, overwrite: true);
                newest = new WorkerCrashReport(reported, writtenAt, location, deliberate);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                onProblem?.Invoke(file.FullName, error);
            }
        }

        Prune(directory, onProblem);
        return newest;
    }

    /// <summary>
    /// Where the crashing thread stopped, from a report's JSON: the unhandled exception's type when there is one;
    /// otherwise the innermost frame that names its library, as <c>libgssapi_krb5.so.2 (gss_unwrap_iov)</c> for native
    /// code or <c>UnwrapIov (Tetron.PowerShellRemoting.dll)</c> for managed code.
    /// </summary>
    /// <exception cref="JsonException">The text is not a crash report.</exception>
    internal static (string? Location, bool Deliberate) Describe(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("payload", out var payload)
            || !payload.TryGetProperty("threads", out var threads) || threads.ValueKind != JsonValueKind.Array)
            throw new JsonException("The file has no payload.threads, so it is not a .NET crash report.");

        // createdump writes every value as a string, "true" and "false" included.
        var crashed = threads.EnumerateArray().FirstOrDefault(t => Text(t, "crashed") == "true");
        if (crashed.ValueKind != JsonValueKind.Object)
            return (null, false);

        var frames = Frames(crashed).ToList();
        var deliberate = frames.Any(f => Text(f, "method_name") == nameof(Environment.FailFast));

        if (Text(crashed, "managed_exception_type") is { Length: > 0 } exceptionType)
            return (exceptionType, deliberate);

        foreach (var frame in frames)
        {
            if (Text(frame, "is_managed") == "true")
            {
                if (Text(frame, "method_name") is { Length: > 0 } method)
                    return (Text(frame, "filename") is { Length: > 0 } file ? $"{method} ({file})" : method, deliberate);
            }
            else if (Text(frame, "native_module") is { Length: > 0 } module)
            {
                return (Text(frame, "unmanaged_name") is { Length: > 0 } symbol ? $"{module} ({symbol})" : module, deliberate);
            }
        }

        return (null, deliberate);
    }

    /// <summary>A thread's frames, innermost first, with a run of repeated frames (deep recursion) given once.</summary>
    private static IEnumerable<JsonElement> Frames(JsonElement thread)
    {
        if (!thread.TryGetProperty("stack_frames", out var frames) || frames.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var frame in frames.EnumerateArray())
        {
            if (frame.TryGetProperty("repeated_frames", out var repeated) && repeated.ValueKind == JsonValueKind.Array)
            {
                foreach (var inner in repeated.EnumerateArray())
                    yield return inner;
            }
            else
            {
                yield return frame;
            }
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static void Prune(string directory, Action<string, Exception>? onProblem)
    {
        var reports = new DirectoryInfo(directory).GetFiles("*.crashreport*.json")
            .Where(f => f.Name.EndsWith(ReportSuffix, StringComparison.Ordinal) || f.Name.EndsWith(ReportedSuffix, StringComparison.Ordinal))
            .OrderByDescending(f => f.LastWriteTimeUtc);
        foreach (var old in reports.Skip(Kept))
        {
            try
            {
                old.Delete();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                onProblem?.Invoke(old.FullName, error);
            }
        }
    }
}
