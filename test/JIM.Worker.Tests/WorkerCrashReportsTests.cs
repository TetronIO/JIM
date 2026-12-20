// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text.Json;

namespace JIM.Worker.Tests;

/// <summary>
/// Reading the crash report .NET writes when the Worker crashes (#3339). The samples follow createdump's own writer
/// (src/coreclr/debug/createdump/crashreportwriter.cpp): every value a string, the crashing thread marked, its frames
/// innermost first.
/// </summary>
[TestFixture]
public class WorkerCrashReportsTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("jim-crash-reports-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    /// <summary>A report like the one the 2026-12-20 crash would have left: a segfault in libgssapi_krb5 under a P/Invoke.</summary>
    private const string NativeCrash = """
        {
          "payload": {
            "protocol_version": "1.0.0",
            "configuration": { "architecture": "amd64", "version": "10.0.1" },
            "process_name": "dotnet",
            "threads": [
              { "is_managed": "true", "crashed": "false", "native_thread_id": "0x1", "stack_frames": [] },
              {
                "is_managed": "true",
                "crashed": "true",
                "native_thread_id": "0x267d4d",
                "ctx": { "IP": "0x7ef3f42b0a24", "SP": "0x7ef3bd5fd518", "BP": "0x0" },
                "stack_frames": [
                  { "is_managed": "false", "module_address": "0x7ef3f42a8000", "native_address": "0x7ef3f42b0a24",
                    "unmanaged_name": "gss_unwrap_iov", "native_module": "libgssapi_krb5.so.2" },
                  { "is_managed": "true", "module_address": "0x7ef3f0000000", "native_address": "0x7ef3f0001000",
                    "token": "0x6000123", "il_offset": "0x0", "method_name": "UnwrapIov", "filename": "Tetron.PowerShellRemoting.dll" }
                ]
              }
            ]
          },
          "parameters": {}
        }
        """;

    private string Write(string name, string json, DateTime writtenAtUtc)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, json);
        File.SetLastWriteTimeUtc(path, writtenAtUtc);
        return path;
    }

    [Test]
    public void Describe_NativeCrash_NamesTheLibraryAndFunction()
    {
        var (location, deliberate) = WorkerCrashReports.Describe(NativeCrash);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(location, Is.EqualTo("libgssapi_krb5.so.2 (gss_unwrap_iov)"));
            Assert.That(deliberate, Is.False);
        }
    }

    [Test]
    public void Describe_UnhandledManagedException_NamesItsType()
    {
        const string json = """
            { "payload": { "threads": [ { "is_managed": "true", "crashed": "true",
              "managed_exception_type": "System.InvalidOperationException",
              "stack_frames": [ { "is_managed": "true", "method_name": "Run", "filename": "JIM.Worker.dll" } ] } ] } }
            """;

        Assert.That(WorkerCrashReports.Describe(json).Location, Is.EqualTo("System.InvalidOperationException"));
    }

    [Test]
    public void Describe_FailFast_IsTheWorkerEndingItself()
    {
        // The memory guard ends the Worker with Environment.FailFast once it has recorded why on the Activities.
        const string json = """
            { "payload": { "threads": [ { "is_managed": "true", "crashed": "true", "stack_frames": [
              { "is_managed": "false", "unmanaged_name": "raise", "native_module": "libc.so.6" },
              { "is_managed": "true", "method_name": "FailFast", "filename": "System.Private.CoreLib.dll" },
              { "is_managed": "true", "method_name": "AbortForMemoryAsync", "filename": "JIM.Worker.dll" } ] } ] } }
            """;

        Assert.That(WorkerCrashReports.Describe(json).Deliberate, Is.True);
    }

    [Test]
    public void Describe_RepeatedFrames_ReadsInsideTheRun()
    {
        const string json = """
            { "payload": { "threads": [ { "is_managed": "true", "crashed": "true", "stack_frames": [
              { "repeated": "0x2000", "repeated_frames": [ { "is_managed": "true", "method_name": "Recurse", "filename": "JIM.Application.dll" } ] } ] } ] } }
            """;

        Assert.That(WorkerCrashReports.Describe(json).Location, Is.EqualTo("Recurse (JIM.Application.dll)"));
    }

    [Test]
    public void Describe_NoCrashingThread_HasNoLocation()
    {
        Assert.That(WorkerCrashReports.Describe("""{ "payload": { "threads": [] } }""").Location, Is.Null);
    }

    [Test]
    public void Describe_NotACrashReport_Throws()
    {
        Assert.That(() => WorkerCrashReports.Describe("""{ "something": "else" }"""), Throws.InstanceOf<JsonException>());
    }

    [TestCase("/var/log/jim/jim-worker-crash-%t-%p", "/var/log/jim")]
    [TestCase(null, null)]
    [TestCase("", null)]
    [TestCase("coredump", null)]
    public void DirectoryOf_TheDumpName_IsItsDirectory(string? dumpName, string? expected)
    {
        Assert.That(WorkerCrashReports.DirectoryOf(dumpName)?.Replace('\\', '/'), Is.EqualTo(expected));
    }

    [Test]
    public void TakeNewest_TwoUnreadReports_ReturnsTheNewestAndMarksBothRead()
    {
        var older = Write("jim-worker-crash-100-7.crashreport.json", NativeCrash.Replace("gss_unwrap_iov", "gss_wrap_iov"), new DateTime(2026, 12, 19, 5, 0, 0, DateTimeKind.Utc));
        var newer = Write("jim-worker-crash-200-8.crashreport.json", NativeCrash, new DateTime(2026, 12, 20, 5, 43, 32, DateTimeKind.Utc));

        var report = WorkerCrashReports.TakeNewest(_directory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report, Is.Not.Null);
            Assert.That(report!.Location, Is.EqualTo("libgssapi_krb5.so.2 (gss_unwrap_iov)"));
            Assert.That(report.WrittenAtUtc, Is.EqualTo(new DateTime(2026, 12, 20, 5, 43, 32, DateTimeKind.Utc)));
            Assert.That(report.Path, Does.EndWith("jim-worker-crash-200-8.crashreport.reported.json"));
            Assert.That(File.Exists(report.Path), Is.True);
            Assert.That(File.Exists(older) || File.Exists(newer), Is.False, "Both are marked as read.");
            Assert.That(WorkerCrashReports.TakeNewest(_directory), Is.Null, "A report is reported by one start only.");
        }
    }

    [Test]
    public void TakeNewest_NoDirectory_IsNull()
    {
        Assert.That(WorkerCrashReports.TakeNewest(Path.Combine(_directory, "missing")), Is.Null);
    }

    [Test]
    public void TakeNewest_AnUnreadableReport_IsLeftAndReported_AndTheStartCarriesOn()
    {
        var broken = Write("jim-worker-crash-300-9.crashreport.json", "{ not json", DateTime.UtcNow);
        var problems = new List<string>();

        var report = WorkerCrashReports.TakeNewest(_directory, (path, _) => problems.Add(path));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report, Is.Null);
            Assert.That(problems, Is.EqualTo(new[] { broken }));
            Assert.That(File.Exists(broken), Is.True);
        }
    }

    [Test]
    public void TakeNewest_MoreThanKeptReports_DeletesTheOldest()
    {
        // A crash loop must not fill the log volume.
        var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < WorkerCrashReports.Kept + 3; i++)
            Write($"jim-worker-crash-{i}-1.crashreport.reported.json", NativeCrash, start.AddHours(i));
        Write("jim-worker-crash-999-1.crashreport.json", NativeCrash, start.AddDays(1));
        var unrelated = Write("worker-20261201.log", "a log line", start);

        WorkerCrashReports.TakeNewest(_directory);

        var left = Directory.GetFiles(_directory, "*.crashreport.reported.json").Select(Path.GetFileName).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(left, Has.Count.EqualTo(WorkerCrashReports.Kept));
            Assert.That(left, Does.Contain("jim-worker-crash-999-1.crashreport.reported.json"));
            Assert.That(left, Does.Not.Contain("jim-worker-crash-0-1.crashreport.reported.json"));
            Assert.That(File.Exists(unrelated), Is.True, "Only crash reports are pruned.");
        }
    }
}
