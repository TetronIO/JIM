// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Operations;
using JIM.Web.Models;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The words the strip, the banner and the Administration index put on a service's health, kept in one place so
/// the three surfaces cannot disagree. These pin the sentences an administrator reads at three in the morning:
/// which service is named, how long it has been gone, and what that means for queued work.
/// </summary>
[TestFixture]
public class ServiceHealthDisplayTests
{
    private static readonly DateTime AsOf = new(2026, 9, 5, 12, 0, 0, DateTimeKind.Utc);

    [TestCase(JimService.WorkerSync, "Worker · Sync")]
    [TestCase(JimService.WorkerDelivery, "Worker · Passwords")]
    [TestCase(JimService.Scheduler, "Scheduler")]
    public void Label_EachService_IsTheCardTitle(JimService service, string expected)
    {
        Assert.That(ServiceHealthDisplay.Label(service), Is.EqualTo(expected));
    }

    // The modifier is the shared status-pill vocabulary (ok, warn, err), not the health status's own name, so
    // the same site.css rule paints this pill and the password history's per-system chips.
    [TestCase(ServiceHealthStatus.Healthy, "Healthy", Color.Success, "ok")]
    [TestCase(ServiceHealthStatus.Degraded, "Degraded", Color.Warning, "warn")]
    [TestCase(ServiceHealthStatus.Unhealthy, "Unhealthy", Color.Error, "err")]
    public void Status_EachValue_HasWordColourAndModifier(ServiceHealthStatus status, string word, Color colour, string modifier)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ServiceHealthDisplay.StatusWord(status), Is.EqualTo(word));
            Assert.That(ServiceHealthDisplay.StatusColour(status), Is.EqualTo(colour));
            Assert.That(ServiceHealthDisplay.StatusModifier(status), Is.EqualTo(modifier));
        }
    }

    [Test]
    public void Summary_EveryServiceHealthy_SaysSo()
    {
        var report = Report(Derive(JimService.WorkerSync, 2), Derive(JimService.Scheduler, 2));

        Assert.That(ServiceHealthDisplay.Summary(report), Is.EqualTo("All services healthy"));
    }

    [Test]
    public void Summary_OneDegraded_CountsIt()
    {
        var report = Report(Derive(JimService.WorkerSync, 30), Derive(JimService.Scheduler, 2));

        Assert.That(ServiceHealthDisplay.Summary(report), Is.EqualTo("1 service degraded"));
    }

    [Test]
    public void Summary_TwoUnhealthy_SpeaksInThePlural()
    {
        var report = Report(Derive(JimService.WorkerSync, 4 * 60), Derive(JimService.Scheduler, 3 * 60));

        Assert.That(ServiceHealthDisplay.Summary(report), Is.EqualTo("2 services unhealthy"));
    }

    [Test]
    public void Summary_UnhealthyAndDegraded_WorstFirst()
    {
        var report = Report(
            Derive(JimService.WorkerSync, 30),
            Derive(JimService.WorkerDelivery, 2),
            Derive(JimService.Scheduler, 3 * 60));

        Assert.That(ServiceHealthDisplay.Summary(report), Is.EqualTo("1 service unhealthy, 1 degraded"));
    }

    [TestCase(40, "40 s")]
    [TestCase(59, "59 s")]
    [TestCase(60, "1 min")]
    [TestCase(12 * 60, "12 min")]
    [TestCase(5 * 3600, "5 h")]
    [TestCase(3 * 86400, "3 d")]
    [TestCase(-5, "0 s")]
    public void CompactDuration_RoundsDownToOneUnit(int seconds, string expected)
    {
        Assert.That(ServiceHealthDisplay.CompactDuration(TimeSpan.FromSeconds(seconds)), Is.EqualTo(expected));
    }

    [TestCase(1, "1 second")]
    [TestCase(4 * 60, "4 minutes")]
    [TestCase(60, "1 minute")]
    [TestCase(2 * 3600, "2 hours")]
    [TestCase(86400, "1 day")]
    public void LongDuration_RoundsDownToOneUnitInFullWords(int seconds, string expected)
    {
        Assert.That(ServiceHealthDisplay.LongDuration(TimeSpan.FromSeconds(seconds)), Is.EqualTo(expected));
    }

    [Test]
    public void Activity_ServiceWithCurrentWork_IsTheWork()
    {
        var service = Derive(JimService.WorkerSync, ageSeconds: 2, currentWork: "Full Import: Corporate Directory");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ServiceHealthDisplay.Activity(service), Is.EqualTo("Full Import: Corporate Directory"));
            Assert.That(ServiceHealthDisplay.WasDoing(service), Is.Null, "a live service's work is its activity, not its history");
        }
    }

    [Test]
    public void Activity_HealthyServiceWithoutWork_IsIdle()
    {
        var service = Derive(JimService.Scheduler, ageSeconds: 2);

        Assert.That(ServiceHealthDisplay.Activity(service), Is.EqualTo("Idle"));
    }

    [Test]
    public void Activity_DegradedServiceWithWork_IsStillTheWork()
    {
        // Degraded by an overdue heartbeat: the process is alive, so what it says it is doing still stands.
        var service = Derive(JimService.WorkerSync, ageSeconds: 30, currentWork: "Full Import: Corporate Directory");

        Assert.That(ServiceHealthDisplay.Activity(service), Is.EqualTo("Full Import: Corporate Directory"));
    }

    [Test]
    public void Activity_UnhealthyService_IsTheReasonAndItsWorkMovesToWasDoing()
    {
        var service = Derive(JimService.WorkerSync, ageSeconds: 4 * 60, currentWork: "Full Import: Corporate Directory");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ServiceHealthDisplay.Activity(service), Is.EqualTo("No heartbeat for 4 minutes"),
                "a dead process's last words about its work are not what it is doing now");
            Assert.That(ServiceHealthDisplay.WasDoing(service), Is.EqualTo("Was running: Full Import: Corporate Directory"));
        }
    }

    [Test]
    public void Activity_UnhealthyIdleService_HasNothingItWasDoing()
    {
        var service = Derive(JimService.Scheduler, ageSeconds: 3 * 60);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ServiceHealthDisplay.Activity(service), Is.EqualTo("No heartbeat for 3 minutes"));
            Assert.That(ServiceHealthDisplay.WasDoing(service), Is.Null);
        }
    }

    /// <summary>
    /// The condition slot is never left blank on a card that has anything to say. A live service's condition is
    /// its reason; an unhealthy one has put its reason on the activity line already, so the slot carries what it
    /// was running (the more useful fact, because it names the work an administrator may need to restart) and,
    /// failing that, when it was last heard from.
    /// </summary>
    [Test]
    public void Condition_UnhealthyServiceWithWork_IsWhatItWasRunning()
    {
        var service = Derive(JimService.WorkerSync, ageSeconds: 4 * 60, currentWork: "Full Import: Corporate Directory");

        Assert.That(ServiceHealthDisplay.Condition(service), Is.EqualTo("Was running: Full Import: Corporate Directory"));
    }

    [Test]
    public void Condition_UnhealthyIdleService_IsItsLastHeartbeat()
    {
        var service = Derive(JimService.Scheduler, ageSeconds: 3 * 60);
        var lastSeen = service.LastSeenAt!.Value.ToLocalTime().ToFriendlyDate();

        Assert.That(ServiceHealthDisplay.Condition(service), Is.EqualTo($"Last heartbeat {lastSeen}"));
    }

    [Test]
    public void Condition_LiveService_IsItsReason()
    {
        var service = Derive(JimService.WorkerSync, ageSeconds: 30);

        Assert.That(ServiceHealthDisplay.Condition(service), Is.EqualTo(service.Reason));
    }

    [Test]
    public void Condition_NeverStartedService_HasNothingToSay()
    {
        var service = SystemHealthServer.Derive(JimService.WorkerDelivery, null, AsOf);

        Assert.That(ServiceHealthDisplay.Condition(service), Is.Null);
    }

    [Test]
    public void Activity_NeverStartedService_SaysSo()
    {
        var service = SystemHealthServer.Derive(JimService.WorkerDelivery, null, AsOf);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ServiceHealthDisplay.Activity(service), Is.EqualTo("Never started"));
            Assert.That(ServiceHealthDisplay.WasDoing(service), Is.Null);
        }
    }

    [Test]
    public void Banner_EveryServiceHealthy_IsNothing()
    {
        var report = Report(
            Derive(JimService.WorkerSync, 2),
            Derive(JimService.WorkerDelivery, 2),
            Derive(JimService.Scheduler, 2));

        Assert.That(ServiceHealthDisplay.Banner(report), Is.Null);
    }

    [Test]
    public void Banner_OverdueHeartbeat_IsNothing()
    {
        var report = Report(
            Derive(JimService.WorkerSync, 30),
            Derive(JimService.WorkerDelivery, 2),
            Derive(JimService.Scheduler, 2));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ServiceHealthDisplay.Banner(report), Is.Null, "a few late heartbeats are worth a glance, not a banner on every page");
            Assert.That(ServiceHealthDisplay.NeedsAttention(report), Is.False, "nor a red dot on the Administration index");
        }
    }

    [Test]
    public void Banner_BothWorkerServicesWithNoHeartbeat_NamesTheWorkerOnce()
    {
        var report = Report(
            Derive(JimService.WorkerSync, 4 * 60),
            Derive(JimService.WorkerDelivery, 4 * 60),
            Derive(JimService.Scheduler, 2));

        var banner = ServiceHealthDisplay.Banner(report);

        Assert.That(banner, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(banner!.Severity, Is.EqualTo(Severity.Error));
            Assert.That(banner.Sentence, Is.EqualTo(
                "The Worker has not reported for 4 minutes. Nothing is being synchronised or delivered; queued work is safe and resumes when it returns."));
            Assert.That(ServiceHealthDisplay.NeedsAttention(report), Is.True);
        }
    }

    [Test]
    public void Banner_WorkerSyncWithNoHeartbeatAndPasswordDeliveryNeverStarted_NamesTheWorkerOnce()
    {
        // The two services share a process: a Worker that is down takes both with it, and an administrator wants
        // to be told once that the Worker is gone, not twice in different words.
        var report = Report(
            Derive(JimService.WorkerSync, 4 * 60),
            SystemHealthServer.Derive(JimService.WorkerDelivery, null, AsOf),
            Derive(JimService.Scheduler, 2));

        var banner = ServiceHealthDisplay.Banner(report);

        Assert.That(banner, Is.Not.Null);
        Assert.That(banner!.Sentence, Does.StartWith("The Worker has not reported for 4 minutes."));
    }

    [Test]
    public void Banner_PasswordDeliveryThatStoppedReporting_IsAnOutage()
    {
        // Distinct from never started: this loop did exist and has gone quiet while its sibling is still alive.
        var report = Report(
            Derive(JimService.WorkerSync, 2),
            Derive(JimService.WorkerDelivery, 4 * 60),
            Derive(JimService.Scheduler, 2));

        var banner = ServiceHealthDisplay.Banner(report);

        Assert.That(banner, Is.Not.Null);
        Assert.That(banner!.Sentence, Is.EqualTo(
            "The Worker's password delivery service has not reported for 4 minutes. Nothing is being delivered; queued work is safe and resumes when it returns."));
    }

    [Test]
    public void Banner_ExchangeDeliveryThatStoppedReporting_NamesItAlone()
    {
        // #2021: the Exchange delivery service shares the Worker process but reports for itself, so it going quiet while
        // the rest of the Worker is alive is named precisely.
        var report = Report(
            Derive(JimService.WorkerSync, 2),
            Derive(JimService.WorkerDelivery, 2),
            Derive(JimService.WorkerExchange, 4 * 60),
            Derive(JimService.Scheduler, 2));

        var banner = ServiceHealthDisplay.Banner(report);

        Assert.That(banner, Is.Not.Null);
        Assert.That(banner!.Sentence, Does.StartWith("The Worker's Exchange delivery service has not reported").And.Contain("Nothing is being delivered"));
    }

    [Test]
    public void Banner_EveryWorkerServiceWithNoHeartbeat_NamesTheWorkerOnce()
    {
        var report = Report(
            Derive(JimService.WorkerSync, 4 * 60),
            Derive(JimService.WorkerDelivery, 4 * 60),
            Derive(JimService.WorkerExchange, 4 * 60),
            Derive(JimService.Scheduler, 2));

        var banner = ServiceHealthDisplay.Banner(report);

        Assert.That(banner, Is.Not.Null);
        Assert.That(banner!.Sentence, Does.StartWith("The Worker has not reported for 4 minutes."));
    }

    [Test]
    public void Banner_WorkerDownButExchangeDeliveryAlive_NamesTheTwoServicesThatAreDown()
    {
        // Not "the Worker": part of the process is still reporting.
        var report = Report(
            Derive(JimService.WorkerSync, 4 * 60),
            Derive(JimService.WorkerDelivery, 4 * 60),
            Derive(JimService.WorkerExchange, 2),
            Derive(JimService.Scheduler, 2));

        var banner = ServiceHealthDisplay.Banner(report);

        Assert.That(banner, Is.Not.Null);
        Assert.That(banner!.Sentence, Does.StartWith("The Worker's synchronisation service and the Worker's password delivery service have not reported"));
    }

    [Test]
    public void Banner_ExchangeDeliveryStalled_NamesIt()
    {
        var stalled = Derive(JimService.WorkerExchange, 2, currentWork: "Delivering to Panoply AD", progressAgeSeconds: 15 * 60);
        var report = Report(Derive(JimService.WorkerSync, 2), Derive(JimService.WorkerDelivery, 2), stalled, Derive(JimService.Scheduler, 2));

        var banner = ServiceHealthDisplay.Banner(report);

        Assert.That(banner, Is.Not.Null);
        Assert.That(banner!.Sentence, Does.StartWith("The Worker's Exchange delivery service has made no progress"));
    }

    [Test]
    public void Banner_SchedulerWithNoHeartbeat_NamesTheScheduler()
    {
        var report = Report(
            Derive(JimService.WorkerSync, 2),
            Derive(JimService.WorkerDelivery, 2),
            Derive(JimService.Scheduler, 3 * 60));

        var banner = ServiceHealthDisplay.Banner(report);

        Assert.That(banner, Is.Not.Null);
        Assert.That(banner!.Sentence, Is.EqualTo(
            "The Scheduler has not reported for 3 minutes. Nothing is being scheduled; queued work is safe and resumes when it returns."));
    }

    [Test]
    public void Banner_WorkerAndSchedulerWithNoHeartbeat_NamesBothAndSpeaksInThePlural()
    {
        var report = Report(
            Derive(JimService.WorkerSync, 4 * 60),
            Derive(JimService.WorkerDelivery, 4 * 60),
            Derive(JimService.Scheduler, 3 * 60));

        var banner = ServiceHealthDisplay.Banner(report);

        Assert.That(banner, Is.Not.Null);
        Assert.That(banner!.Sentence, Is.EqualTo(
            "The Worker and the Scheduler have not reported for 4 minutes. Nothing is being synchronised, delivered or scheduled; queued work is safe and resumes when they return."));
    }

    [Test]
    public void Banner_EverythingNeverStarted_SaysNeverRatherThanForZeroSeconds()
    {
        var report = Report(
            SystemHealthServer.Derive(JimService.WorkerSync, null, AsOf),
            SystemHealthServer.Derive(JimService.WorkerDelivery, null, AsOf),
            SystemHealthServer.Derive(JimService.Scheduler, null, AsOf));

        var banner = ServiceHealthDisplay.Banner(report);

        Assert.That(banner, Is.Not.Null);
        Assert.That(banner!.Sentence, Does.StartWith("The Worker and the Scheduler have never reported."));
    }

    [Test]
    public void Banner_WorkerStalled_NamesTheWorkAndHowLong()
    {
        var report = Report(
            Derive(JimService.WorkerSync, 2, currentWork: "Full Import: Corporate Directory", progressAgeSeconds: 12 * 60),
            Derive(JimService.WorkerDelivery, 2),
            Derive(JimService.Scheduler, 2));

        var banner = ServiceHealthDisplay.Banner(report);

        Assert.That(banner, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(banner!.Severity, Is.EqualTo(Severity.Warning));
            Assert.That(banner.Sentence, Is.EqualTo("The Worker has made no progress on Full Import: Corporate Directory for 12 minutes."));
            Assert.That(ServiceHealthDisplay.NeedsAttention(report), Is.True, "a stalled task earns the red dot; an overdue heartbeat does not");
        }
    }

    [Test]
    public void Banner_StalledBesideAnOverdueHeartbeat_NamesOnlyTheStalledOne()
    {
        // Both are Degraded; only the stalled condition is worth a banner, and the overdue Scheduler is not named.
        var report = Report(
            Derive(JimService.WorkerSync, 2, currentWork: "Full Import: Corporate Directory", progressAgeSeconds: 12 * 60),
            Derive(JimService.Scheduler, 30));

        var banner = ServiceHealthDisplay.Banner(report);

        Assert.That(banner, Is.Not.Null);
        Assert.That(banner!.Sentence, Is.EqualTo("The Worker has made no progress on Full Import: Corporate Directory for 12 minutes."));
    }

    private const long Gb = 1_000_000_000;

    [Test]
    public void Banner_WorkerMemoryLow_WarnsOnceWithTheFiguresAndTheRemedy()
    {
        // Both Worker services share one process, so both report the same figures; the Worker is named once.
        var report = Report(
            Derive(JimService.WorkerSync, 2, memory: (62, 5, 41)),
            Derive(JimService.WorkerDelivery, 2, memory: (62, 5, 41)),
            Derive(JimService.Scheduler, 2, memory: (62, 30, 1)));

        var banner = ServiceHealthDisplay.Banner(report);

        Assert.That(banner, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(banner!.Severity, Is.EqualTo(Severity.Warning));
            Assert.That(banner.Sentence, Is.EqualTo(
                "Memory is low for the Worker: 57 GB of 62 GB in use, 41 GB of it by the Worker. " +
                "At 92% the Worker stops its running work rather than be stopped part-way through; give JIM more memory, or run less at once."));
        }
    }

    [Test]
    public void Banner_SchedulerAloneMemoryLow_NamesTheSchedulerWithoutTheWorkersRemedy()
    {
        var report = Report(
            Derive(JimService.WorkerSync, 2, memory: (62, 30, 4)),
            Derive(JimService.Scheduler, 2, memory: (2, 0, 1)));

        var banner = ServiceHealthDisplay.Banner(report);

        Assert.That(banner, Is.Not.Null);
        Assert.That(banner!.Sentence, Is.EqualTo("Memory is low for the Scheduler: 2 GB of 2 GB in use, 1 GB of it by the Scheduler. Give JIM more memory."));
    }

    [Test]
    public void Banner_StalledOutranksMemoryLow()
    {
        var report = Report(
            Derive(JimService.WorkerSync, 2, currentWork: "Full Import: Corporate Directory", progressAgeSeconds: 12 * 60, memory: (62, 5, 41)));

        Assert.That(ServiceHealthDisplay.Banner(report)!.Sentence, Does.StartWith("The Worker has made no progress"));
    }

    [Test]
    public void Memory_Reported_SaysWhatTheProcessHoldsAndHowFullItsMemoryIs()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ServiceHealthDisplay.Memory(Derive(JimService.WorkerSync, 2, memory: (62, 21, 41))), Is.EqualTo("41 GB held · 66% of 62 GB in use"));
            Assert.That(ServiceHealthDisplay.Memory(Derive(JimService.WorkerSync, 2)), Is.Null, "a service that did not report memory has no row");
        }
    }

    [Test]
    public void Banner_NoHeartbeatOutranksStalled()
    {
        var report = Report(
            Derive(JimService.WorkerSync, 2, currentWork: "Full Import: Corporate Directory", progressAgeSeconds: 12 * 60),
            Derive(JimService.WorkerDelivery, 2),
            Derive(JimService.Scheduler, 3 * 60));

        var banner = ServiceHealthDisplay.Banner(report);

        Assert.That(banner, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(banner!.Severity, Is.EqualTo(Severity.Error));
            Assert.That(banner.Sentence, Does.StartWith("The Scheduler has not reported"));
        }
    }

    [Test]
    public void HasVersionSkew_OnlyWhenAReportedVersionDiffersFromTheWebTier()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ServiceHealthDisplay.HasVersionSkew(Derive(JimService.WorkerSync, 2, version: "0.14.0"), "0.15.0"), Is.True);
            Assert.That(ServiceHealthDisplay.HasVersionSkew(Derive(JimService.WorkerSync, 2, version: "0.15.0"), "0.15.0"), Is.False);
            Assert.That(ServiceHealthDisplay.HasVersionSkew(SystemHealthServer.Derive(JimService.WorkerSync, null, AsOf), "0.15.0"), Is.False,
                "a service that has never started has no version to disagree with");
        }
    }

    [Test]
    public void ConditionLine_HealthyService_CarriesItsUptimeAfterTheCondition()
    {
        var line = ServiceHealthDisplay.ConditionLine(Derive(JimService.WorkerSync, 2), AsOf);

        Assert.That(line, Is.EqualTo("Heartbeat 2 seconds ago · up 3 d"));
    }

    /// <summary>
    /// A service that has gone quiet still had an uptime when it last reported, and that figure says how long it
    /// ran before it stopped; measured to its last heartbeat, not to now, or it would keep growing after death.
    /// </summary>
    [Test]
    public void ConditionLine_UnhealthyService_KeepsTheUptimeItHadAtItsLastHeartbeat()
    {
        var service = Derive(JimService.WorkerSync, 4 * 60, "Full Import: Corporate Directory");
        var lastSeen = service.LastSeenAt!.Value;
        var expectedUptime = ServiceHealthDisplay.CompactDuration(lastSeen - service.StartedAt!.Value);

        var line = ServiceHealthDisplay.ConditionLine(service, AsOf);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(line, Is.EqualTo($"Was running: Full Import: Corporate Directory · up {expectedUptime}"));
            Assert.That(ServiceHealthDisplay.Uptime(service, AsOf), Is.EqualTo(lastSeen - service.StartedAt!.Value));
        }
    }

    [Test]
    public void ConditionLine_NeverStartedService_IsNull()
    {
        var service = SystemHealthServer.Derive(JimService.WorkerSync, null, AsOf);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ServiceHealthDisplay.ConditionLine(service, AsOf), Is.Null);
            Assert.That(ServiceHealthDisplay.Uptime(service, AsOf), Is.Null);
        }
    }

    /// <summary>
    /// The instance id is the host plus a per-process suffix; the card shows it as a separate row only when it
    /// adds something to the host.
    /// </summary>
    [Test]
    public void Instance_OnlyWhenItDiffersFromTheHost()
    {
        var withSuffix = Derive(JimService.WorkerSync, 2);
        var sameAsHost = SystemHealthServer.Derive(JimService.WorkerSync, new ServiceHeartbeat
        {
            Service = JimService.WorkerSync,
            InstanceId = "jim-worker-1",
            HostName = "jim-worker-1",
            Version = "0.15.0",
            StartedAt = AsOf.AddDays(-3),
            LastSeenAt = AsOf.AddSeconds(-2)
        }, AsOf);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ServiceHealthDisplay.Instance(withSuffix), Is.EqualTo("jim-worker-1:4f2a"));
            Assert.That(ServiceHealthDisplay.Instance(sameAsHost), Is.Null);
            Assert.That(ServiceHealthDisplay.Instance(SystemHealthServer.Derive(JimService.WorkerSync, null, AsOf)), Is.Null);
        }
    }

    // ─── FIPS mode ───

    [Test]
    public void IsOutOfStepOnFipsMode_OnlyARunningServiceWithoutItWhereAnotherPartHasIt()
    {
        var off = Derive(JimService.WorkerSync, 2);
        var on = Derive(JimService.Scheduler, 2, fipsMode: true);
        var report = FipsReport(true, off, on);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ServiceHealthDisplay.IsOutOfStepOnFipsMode(off, report), Is.True);
            Assert.That(ServiceHealthDisplay.IsOutOfStepOnFipsMode(on, report), Is.False);
        }
    }

    [Test]
    public void IsOutOfStepOnFipsMode_OffEverywhere_NobodyIs()
    {
        var off = Derive(JimService.WorkerSync, 2);
        var report = FipsReport(false, off, Derive(JimService.Scheduler, 2));

        Assert.That(ServiceHealthDisplay.IsOutOfStepOnFipsMode(off, report), Is.False);
    }

    [Test]
    public void IsOutOfStepOnFipsMode_ServiceThatIsDown_IsNotCounted()
    {
        var down = Derive(JimService.WorkerSync, 4 * 60);
        var report = FipsReport(true, down, Derive(JimService.Scheduler, 2, fipsMode: true));

        Assert.That(ServiceHealthDisplay.IsOutOfStepOnFipsMode(down, report), Is.False);
    }

    [Test]
    public void IsOutOfStepOnFipsMode_ServiceShortOfMemory_IsStillOutOfStep()
    {
        // Low memory wins the condition, so the card's chip is what still says the mode is wrong.
        var shortOfMemory = Derive(JimService.WorkerSync, 2, memory: (62, 5, 41));
        var report = FipsReport(true, shortOfMemory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(shortOfMemory.Condition, Is.EqualTo(ServiceHealthCondition.MemoryLow));
            Assert.That(ServiceHealthDisplay.IsOutOfStepOnFipsMode(shortOfMemory, report), Is.True);
        }
    }

    [Test]
    public void IsWhollyInFipsMode_OnlyWhenTheWebTierAndEveryRunningServiceAre()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ServiceHealthDisplay.IsWhollyInFipsMode(FipsReport(true,
                Derive(JimService.WorkerSync, 2, fipsMode: true), Derive(JimService.Scheduler, 2, fipsMode: true))), Is.True);
            Assert.That(ServiceHealthDisplay.IsWhollyInFipsMode(FipsReport(true,
                Derive(JimService.WorkerSync, 2, fipsMode: true), SystemHealthServer.Derive(JimService.Scheduler, null, AsOf))), Is.True,
                "a service that never started has no mode to count against");
            Assert.That(ServiceHealthDisplay.IsWhollyInFipsMode(FipsReport(true,
                Derive(JimService.WorkerSync, 2), Derive(JimService.Scheduler, 2, fipsMode: true))), Is.False);
            Assert.That(ServiceHealthDisplay.IsWhollyInFipsMode(FipsReport(false,
                Derive(JimService.WorkerSync, 2, fipsMode: true))), Is.False);
            Assert.That(ServiceHealthDisplay.IsWhollyInFipsMode(FipsReport(false, Derive(JimService.WorkerSync, 2))), Is.False);
        }
    }

    [Test]
    public void Summary_PortalOutOfStepAndServicesHealthy_SaysThePortalIsNotInFipsMode()
    {
        var report = FipsReport(false, Derive(JimService.WorkerSync, 2, fipsMode: true));

        Assert.That(ServiceHealthDisplay.Summary(report), Is.EqualTo("Portal not in FIPS mode"));
    }

    [Test]
    public void Summary_PortalOutOfStepBesideADegradedService_SaysBoth()
    {
        var report = FipsReport(false, Derive(JimService.WorkerSync, 30, fipsMode: true), Derive(JimService.Scheduler, 2, fipsMode: true));

        Assert.That(ServiceHealthDisplay.Summary(report), Is.EqualTo("1 service degraded, portal not in FIPS mode"));
    }

    [Test]
    public void Banner_WorkerOutOfStepOnFipsMode_NamesTheWorkerOnce()
    {
        var report = FipsReport(true,
            Derive(JimService.WorkerSync, 2), Derive(JimService.WorkerDelivery, 2), Derive(JimService.WorkerExchange, 2),
            Derive(JimService.Scheduler, 2, fipsMode: true));

        var banner = ServiceHealthDisplay.Banner(report);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(banner, Is.Not.Null);
            Assert.That(banner!.Severity, Is.EqualTo(Severity.Warning));
            Assert.That(banner.Sentence, Is.EqualTo(
                "FIPS mode is off for the Worker while other parts of JIM run in it. Restart the Worker's container with JIM_FIPS_MODE=true."));
            Assert.That(ServiceHealthDisplay.NeedsAttention(report), Is.True);
        }
    }

    [Test]
    public void Banner_PortalAndSchedulerOutOfStep_NamesBoth()
    {
        var report = FipsReport(false, Derive(JimService.WorkerSync, 2, fipsMode: true), Derive(JimService.Scheduler, 2));

        var sentence = ServiceHealthDisplay.Banner(report)!.Sentence;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sentence, Does.Contain("off for the Scheduler"));
            Assert.That(sentence, Does.Contain("off for the portal"));
            Assert.That(sentence, Does.Not.Contain("Worker"));
        }
    }

    [Test]
    public void Banner_FipsModeOffEverywhere_IsNothing()
    {
        var report = FipsReport(false, Derive(JimService.WorkerSync, 2), Derive(JimService.Scheduler, 2));

        Assert.That(ServiceHealthDisplay.Banner(report), Is.Null);
    }

    [Test]
    public void Banner_MemoryLowOutranksFipsMode()
    {
        var report = FipsReport(true, Derive(JimService.WorkerSync, 2, memory: (62, 5, 41)));

        Assert.That(ServiceHealthDisplay.Banner(report)!.Sentence, Does.StartWith("Memory is low"));
    }

    internal static ServiceHealth Derive(
        JimService service,
        int ageSeconds,
        string? currentWork = null,
        int? progressAgeSeconds = null,
        string version = "0.15.0",
        DateTime? asOf = null,
        (long TotalGb, long AvailableGb, long ProcessGb)? memory = null,
        bool fipsMode = false)
    {
        var at = asOf ?? AsOf;
        var heartbeat = new ServiceHeartbeat
        {
            Service = service,
            InstanceId = "jim-worker-1:4f2a",
            HostName = "jim-worker-1",
            Version = version,
            StartedAt = at.AddDays(-3),
            LastSeenAt = at.AddSeconds(-ageSeconds),
            CurrentWork = currentWork,
            CurrentWorkStartedAt = currentWork == null ? null : at.AddMinutes(-12),
            LastProgressAt = progressAgeSeconds.HasValue ? at.AddSeconds(-progressAgeSeconds.Value) : null,
            MemoryTotalBytes = memory?.TotalGb * Gb,
            MemoryAvailableBytes = memory?.AvailableGb * Gb,
            ProcessMemoryBytes = memory?.ProcessGb * Gb,
            FipsMode = fipsMode,
            FipsProviderVersion = fipsMode ? "3.5.9" : null
        };
        return SystemHealthServer.Derive(service, heartbeat, at);
    }

    /// <summary>
    /// A report as the server builds it once the web tier's FIPS mode is known: the services out of step marked, and
    /// whether the web tier is.
    /// </summary>
    internal static ServiceHealthReport FipsReport(bool webFipsMode, params ServiceHealth[] services)
    {
        var report = Report(services);
        report.WebFipsMode = webFipsMode;
        report.WebFipsProviderVersion = webFipsMode ? "3.5.9" : null;
        report.WebFipsModeMismatch = SystemHealthServer.ApplyFipsModeConsistency(report.Services, webFipsMode);
        report.Overall = report.Services.Max(h => h.Status);
        if (report.WebFipsModeMismatch && report.Overall < ServiceHealthStatus.Degraded)
            report.Overall = ServiceHealthStatus.Degraded;
        return report;
    }

    internal static ServiceHealthReport Report(params ServiceHealth[] services) => new()
    {
        Services = [.. services],
        Overall = services.Max(s => s.Status),
        WebVersion = "0.15.0",
        GeneratedAt = AsOf
    };

    // ─── Next Schedule (#2549) ───

    // 2026-09-05 is a Saturday; the strip says when the next Schedule fires in the reader's own terms. The weekday and
    // month are the reader's language's own abbreviations, and the assembly runs in en-GB, which writes September "Sept".
    [TestCase("2026-09-05T16:30:00", "today 16:30")]
    [TestCase("2026-09-06T02:00:00", "tomorrow 02:00")]
    [TestCase("2026-09-09T02:00:00", "Wed 02:00")]
    [TestCase("2026-09-20T02:00:00", "20 Sept 02:00")]
    public void NextScheduleWhen_RelativeToToday_ReadsNaturally(string next, string expected)
    {
        var nextRun = DateTime.SpecifyKind(DateTime.Parse(next, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);

        Assert.That(ServiceHealthDisplay.NextScheduleWhen(nextRun, AsOf, TimeZoneInfo.Utc), Is.EqualTo(expected));
    }

    [Test]
    public void NextScheduleWhen_ConvertsToTheReadersTimeZone()
    {
        var newYork = TimeZoneInfo.CreateCustomTimeZone("Test-5", TimeSpan.FromHours(-5), "Test-5", "Test-5");

        Assert.That(ServiceHealthDisplay.NextScheduleWhen(AsOf.AddHours(14), AsOf, newYork), Is.EqualTo("today 21:00"));
    }

    [Test]
    public void NextScheduleCountdown_SaysHowLongUntilItFires()
    {
        Assert.That(ServiceHealthDisplay.NextScheduleCountdown(AsOf.AddHours(83), AsOf), Is.EqualTo("in 3 d"));
    }

    [Test]
    public void NextScheduleHeaderPhrase_ScheduleDue_NamesWhenAndNoneDue_IsNothing()
    {
        var next = new JIM.Models.Scheduling.DTOs.NextDueSchedule { Name = "Weekly Full Reconciliation", NextRunTime = AsOf.AddDays(1).AddHours(-10) };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ServiceHealthDisplay.NextScheduleHeaderPhrase(next, AsOf, TimeZoneInfo.Utc), Is.EqualTo("Next Schedule tomorrow 02:00"));
            Assert.That(ServiceHealthDisplay.NextScheduleHeaderPhrase(null, AsOf, TimeZoneInfo.Utc), Is.Null);
        }
    }
}
