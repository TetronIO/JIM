// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Hosting;
using JIM.Application.Servers;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Operations;
using JIM.Utilities;
using Moq;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Status and condition derivation for <see cref="SystemHealthServer.GetServiceHealthAsync"/>: each threshold at and around its
/// boundary, the never-started case, the stalled case, the worst-status roll-up, the fixed service order, and
/// the newest instance winning when a service has more than one row.
/// </summary>
[TestFixture]
public class SystemHealthServerTests
{
    private static readonly DateTime AsOf = new(2026, 9, 5, 12, 0, 0, DateTimeKind.Utc);

    private Mock<IRepository> _mockRepository = null!;
    private Mock<ISystemRepository> _mockSystemRepository = null!;
    private JimApplication _jim = null!;

    [SetUp]
    public void SetUp()
    {
        _mockRepository = new Mock<IRepository>();
        _mockSystemRepository = new Mock<ISystemRepository>();
        _mockRepository.Setup(r => r.System).Returns(_mockSystemRepository.Object);
        // Flags off unless a test turns them on: the report's three always-expected services are what these assert on.
        _mockRepository.Setup(r => r.ServiceSettings).Returns(new JIM.TestSupport.InMemoryServiceSettingsRepository());
        _jim = new JimApplication(_mockRepository.Object);
    }

    // ---- The Exchange Delivery Service (#2021) ----

    [Test]
    public async Task GetServiceHealthAsync_NoExchangeHeartbeat_ExpectsTheExchangeDeliveryServiceBesideTheOtherWorkerServicesAsync()
    {
        // The Worker always runs it, as it does password delivery, so a Worker that never started it is a red card.
        GivenHeartbeats();

        var report = await _jim.SystemHealth.GetServiceHealthAsync(AsOf);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Services.Select(s => s.Service), Is.EqualTo(new[]
            {
                JimService.WorkerSync, JimService.WorkerDelivery, JimService.WorkerExchange, JimService.Scheduler
            }), "the Worker's services sit together, whatever their enum values");
            Assert.That(report.Services.Single(s => s.Service == JimService.WorkerExchange).Condition, Is.EqualTo(ServiceHealthCondition.NeverStarted));
        }
    }

    [TearDown]
    public void TearDown()
    {
        _jim.Dispose();
        FipsModeGuard.ResetForTests();
    }

    private void GivenHeartbeats(params ServiceHeartbeat[] heartbeats) =>
        _mockSystemRepository.Setup(r => r.GetLatestServiceHeartbeatsAsync()).ReturnsAsync(heartbeats.ToList());

    private static ServiceHeartbeat Heartbeat(JimService service, TimeSpan age, string instanceId = "host-a1b2c3",
        string? currentWork = null, DateTime? lastProgressAt = null) => new()
    {
        Id = 1,
        Service = service,
        InstanceId = instanceId,
        HostName = "host",
        Version = "0.15.0",
        StartedAt = AsOf.AddHours(-1),
        LastSeenAt = AsOf - age,
        CurrentWork = currentWork,
        CurrentWorkStartedAt = currentWork == null ? null : AsOf.AddMinutes(-30),
        LastProgressAt = lastProgressAt,
        Detail = "detail"
    };

    private async Task<ServiceHealth> HealthOfAsync(JimService service)
    {
        var report = await _jim.SystemHealth.GetServiceHealthAsync(AsOf);
        return report.Services.Single(s => s.Service == service);
    }

    [Test]
    public async Task GetServiceHealthAsync_NoRows_EveryServiceIsUnhealthyAndNeverStarted()
    {
        GivenHeartbeats();

        var report = await _jim.SystemHealth.GetServiceHealthAsync(AsOf);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Services.Select(s => s.Service), Is.EqualTo(new[] { JimService.WorkerSync, JimService.WorkerDelivery, JimService.WorkerExchange, JimService.Scheduler }));
            Assert.That(report.Services.Select(s => s.Status), Is.All.EqualTo(ServiceHealthStatus.Unhealthy));
            Assert.That(report.Services.Select(s => s.Condition), Is.All.EqualTo(ServiceHealthCondition.NeverStarted));
            Assert.That(report.Services.Select(s => s.Reason), Is.All.EqualTo("Never started"));
            Assert.That(report.Services.Select(s => s.LastSeenAt), Is.All.Null);
            Assert.That(report.Overall, Is.EqualTo(ServiceHealthStatus.Unhealthy));
        }
    }

    [Test]
    public async Task GetServiceHealthAsync_HeartbeatWithinInterval_HealthyAndHeartbeating()
    {
        GivenHeartbeats(Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(2)));

        var health = await HealthOfAsync(JimService.WorkerSync);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(health.Status, Is.EqualTo(ServiceHealthStatus.Healthy));
            Assert.That(health.Condition, Is.EqualTo(ServiceHealthCondition.Heartbeating));
            Assert.That(health.Reason, Is.EqualTo("Heartbeat 2 seconds ago"));
        }
    }

    [Test]
    public async Task GetServiceHealthAsync_HeartbeatAtExactlyThreeIntervals_StillHealthy()
    {
        GivenHeartbeats(Heartbeat(JimService.WorkerSync, SystemHealthServer.HeartbeatInterval * 3));

        var health = await HealthOfAsync(JimService.WorkerSync);

        Assert.That(health.Status, Is.EqualTo(ServiceHealthStatus.Healthy));
    }

    [Test]
    public async Task GetServiceHealthAsync_HeartbeatJustOverThreeIntervals_DegradedByOverdueHeartbeat()
    {
        GivenHeartbeats(Heartbeat(JimService.WorkerSync, SystemHealthServer.HeartbeatInterval * 3 + TimeSpan.FromSeconds(1)));

        var health = await HealthOfAsync(JimService.WorkerSync);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(health.Status, Is.EqualTo(ServiceHealthStatus.Degraded));
            Assert.That(health.Condition, Is.EqualTo(ServiceHealthCondition.HeartbeatOverdue));
            Assert.That(health.Reason, Is.EqualTo("Heartbeat overdue: last seen 16 seconds ago, expected every 5 seconds"));
        }
    }

    [Test]
    public async Task GetServiceHealthAsync_WorkerHeartbeatJustUnderSixtySeconds_HeartbeatOverdue()
    {
        GivenHeartbeats(Heartbeat(JimService.WorkerDelivery, TimeSpan.FromSeconds(59)));

        var health = await HealthOfAsync(JimService.WorkerDelivery);

        Assert.That(health.Condition, Is.EqualTo(ServiceHealthCondition.HeartbeatOverdue));
    }

    [Test]
    public async Task GetServiceHealthAsync_WorkerHeartbeatAtExactlySixtySeconds_UnhealthyByNoHeartbeat()
    {
        GivenHeartbeats(Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(60)));

        var health = await HealthOfAsync(JimService.WorkerSync);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(health.Status, Is.EqualTo(ServiceHealthStatus.Unhealthy));
            Assert.That(health.Condition, Is.EqualTo(ServiceHealthCondition.NoHeartbeat));
            Assert.That(health.Reason, Is.EqualTo("No heartbeat for 1 minute"));
        }
    }

    [Test]
    public async Task GetServiceHealthAsync_SchedulerHeartbeatAtNinetySeconds_OverdueNotNoHeartbeat()
    {
        GivenHeartbeats(Heartbeat(JimService.Scheduler, TimeSpan.FromSeconds(90)));

        var health = await HealthOfAsync(JimService.Scheduler);

        Assert.That(health.Condition, Is.EqualTo(ServiceHealthCondition.HeartbeatOverdue));
    }

    [Test]
    public async Task GetServiceHealthAsync_SchedulerHeartbeatAtExactlyTwoMinutes_NoHeartbeat()
    {
        GivenHeartbeats(Heartbeat(JimService.Scheduler, TimeSpan.FromSeconds(120)));

        var health = await HealthOfAsync(JimService.Scheduler);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(health.Status, Is.EqualTo(ServiceHealthStatus.Unhealthy));
            Assert.That(health.Condition, Is.EqualTo(ServiceHealthCondition.NoHeartbeat));
            Assert.That(health.Reason, Is.EqualTo("No heartbeat for 2 minutes"));
        }
    }

    [Test]
    public async Task GetServiceHealthAsync_CurrentWorkWithProgressOlderThanTenMinutes_DegradedByStalled()
    {
        GivenHeartbeats(Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(2),
            currentWork: "Full Import: Corporate Directory", lastProgressAt: AsOf.AddMinutes(-11)));

        var health = await HealthOfAsync(JimService.WorkerSync);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(health.Status, Is.EqualTo(ServiceHealthStatus.Degraded));
            Assert.That(health.Condition, Is.EqualTo(ServiceHealthCondition.Stalled));
            Assert.That(health.Reason, Is.EqualTo("Stalled: no progress on Full Import: Corporate Directory for 11 minutes"));
        }
    }

    [Test]
    public async Task GetServiceHealthAsync_CurrentWorkWithProgressAtExactlyTenMinutes_Healthy()
    {
        GivenHeartbeats(Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(2),
            currentWork: "Full Import: Corporate Directory", lastProgressAt: AsOf.AddMinutes(-10)));

        var health = await HealthOfAsync(JimService.WorkerSync);

        Assert.That(health.Status, Is.EqualTo(ServiceHealthStatus.Healthy));
    }

    [Test]
    public async Task GetServiceHealthAsync_CurrentWorkWithoutProgressTimestamp_NeverStalled()
    {
        // A service that cannot tell progress from liveness leaves LastProgressAt null; judging it stalled
        // on the strength of a long-running task would be a false alarm on every big Full Import.
        GivenHeartbeats(Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(2),
            currentWork: "Full Import: Corporate Directory", lastProgressAt: null));

        var health = await HealthOfAsync(JimService.WorkerSync);

        Assert.That(health.Status, Is.EqualTo(ServiceHealthStatus.Healthy));
    }

    [Test]
    public async Task GetServiceHealthAsync_IdleWithOldProgressTimestamp_Healthy()
    {
        GivenHeartbeats(Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(2),
            currentWork: null, lastProgressAt: AsOf.AddHours(-2)));

        var health = await HealthOfAsync(JimService.WorkerSync);

        Assert.That(health.Status, Is.EqualTo(ServiceHealthStatus.Healthy));
    }

    [Test]
    public async Task GetServiceHealthAsync_NoHeartbeatAndStalled_NoHeartbeatWins()
    {
        // A dead process's last words about its work are not a wedged task; they are a dead process.
        GivenHeartbeats(Heartbeat(JimService.WorkerSync, TimeSpan.FromMinutes(5),
            currentWork: "Full Import: Corporate Directory", lastProgressAt: AsOf.AddMinutes(-20)));

        var health = await HealthOfAsync(JimService.WorkerSync);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(health.Status, Is.EqualTo(ServiceHealthStatus.Unhealthy));
            Assert.That(health.Condition, Is.EqualTo(ServiceHealthCondition.NoHeartbeat));
        }
    }

    [Test]
    public async Task GetServiceHealthAsync_MixedStatuses_OverallIsTheWorst()
    {
        GivenHeartbeats(
            Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(2)),
            Heartbeat(JimService.WorkerDelivery, TimeSpan.FromSeconds(2),
                currentWork: "Password delivery: Corporate Directory", lastProgressAt: AsOf.AddMinutes(-30)),
            Heartbeat(JimService.WorkerExchange, TimeSpan.FromSeconds(2)),
            Heartbeat(JimService.Scheduler, TimeSpan.FromSeconds(30)));

        var report = await _jim.SystemHealth.GetServiceHealthAsync(AsOf);

        Assert.That(report.Overall, Is.EqualTo(ServiceHealthStatus.Degraded));
    }

    [Test]
    public async Task GetServiceHealthAsync_AllHeartbeating_OverallHealthy()
    {
        GivenHeartbeats(
            Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(1)),
            Heartbeat(JimService.WorkerDelivery, TimeSpan.FromSeconds(1)),
            Heartbeat(JimService.WorkerExchange, TimeSpan.FromSeconds(1)),
            Heartbeat(JimService.Scheduler, TimeSpan.FromSeconds(1)));

        var report = await _jim.SystemHealth.GetServiceHealthAsync(AsOf);

        Assert.That(report.Overall, Is.EqualTo(ServiceHealthStatus.Healthy));
    }

    [Test]
    public async Task GetServiceHealthAsync_RowsInAnyOrder_ServicesOrderedWorkerSyncPasswordDeliveryScheduler()
    {
        GivenHeartbeats(
            Heartbeat(JimService.Scheduler, TimeSpan.FromSeconds(1)),
            Heartbeat(JimService.WorkerDelivery, TimeSpan.FromSeconds(1)),
            Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(1)));

        var report = await _jim.SystemHealth.GetServiceHealthAsync(AsOf);

        Assert.That(report.Services.Select(s => s.Service), Is.EqualTo(new[]
        {
            JimService.WorkerSync, JimService.WorkerDelivery, JimService.WorkerExchange, JimService.Scheduler
        }));
    }

    [Test]
    public async Task GetServiceHealthAsync_OneServiceHasReported_ShownHealthyAmongTheUnhealthy()
    {
        // One heartbeat among four expected services: the one that spoke is Healthy, the others are Unhealthy,
        // and the report's overall verdict is the worst of them.
        GivenHeartbeats(Heartbeat(JimService.WorkerDelivery, TimeSpan.FromSeconds(1)));

        var report = await _jim.SystemHealth.GetServiceHealthAsync(AsOf);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Services.Select(s => s.Service), Is.EqualTo(new[]
            {
                JimService.WorkerSync, JimService.WorkerDelivery, JimService.WorkerExchange, JimService.Scheduler
            }));
            Assert.That(report.Services.Single(s => s.Service == JimService.WorkerDelivery).Status, Is.EqualTo(ServiceHealthStatus.Healthy));
            Assert.That(report.Overall, Is.EqualTo(ServiceHealthStatus.Unhealthy));
        }
    }

    [Test]
    public void ExpectedServices_IncludePasswordAndExchangeDeliveryInReportOrder()
    {
        // The Password Delivery Service (#1635) writes its own heartbeat from the Worker process, so a deployment
        // whose Worker never started it must show a red card and a banner, as for the synchronisation loop.
        Assert.That(SystemHealthServer.ExpectedServices, Is.EqualTo(new[] { JimService.WorkerSync, JimService.WorkerDelivery, JimService.WorkerExchange, JimService.Scheduler }));
    }

    [Test]
    public async Task GetServiceHealthAsync_TwoRowsForOneService_NewestInstanceWins()
    {
        GivenHeartbeats(
            Heartbeat(JimService.WorkerSync, TimeSpan.FromMinutes(20), instanceId: "host-old"),
            Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(3), instanceId: "host-new"));

        var health = await HealthOfAsync(JimService.WorkerSync);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(health.InstanceId, Is.EqualTo("host-new"));
            Assert.That(health.Status, Is.EqualTo(ServiceHealthStatus.Healthy));
        }
    }

    private const long Gb = 1_000_000_000;

    private static ServiceHeartbeat WithMemory(ServiceHeartbeat heartbeat, long totalBytes, long availableBytes, long processBytes)
    {
        heartbeat.MemoryTotalBytes = totalBytes;
        heartbeat.MemoryAvailableBytes = availableBytes;
        heartbeat.ProcessMemoryBytes = processBytes;
        return heartbeat;
    }

    [Test]
    public async Task GetServiceHealthAsync_MemoryInUseAtTheWarningShare_DegradedByMemoryLowNamingTheFigures()
    {
        GivenHeartbeats(WithMemory(Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(2)), totalBytes: 62 * Gb, availableBytes: 5 * Gb, processBytes: 41 * Gb));

        var health = await HealthOfAsync(JimService.WorkerSync);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(health.Status, Is.EqualTo(ServiceHealthStatus.Degraded));
            Assert.That(health.Condition, Is.EqualTo(ServiceHealthCondition.MemoryLow));
            Assert.That(health.Reason, Is.EqualTo("Memory low: 92% of 62 GB in use"));
        }
    }

    [Test]
    public async Task GetServiceHealthAsync_MemoryInUseBelowTheWarningShare_Healthy()
    {
        GivenHeartbeats(WithMemory(Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(2)), totalBytes: 62 * Gb, availableBytes: 10 * Gb, processBytes: 41 * Gb));

        Assert.That((await HealthOfAsync(JimService.WorkerSync)).Condition, Is.EqualTo(ServiceHealthCondition.Heartbeating));
    }

    [Test]
    public async Task GetServiceHealthAsync_MemoryNotReported_NeverMemoryLow()
    {
        GivenHeartbeats(Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(2)));

        Assert.That((await HealthOfAsync(JimService.WorkerSync)).Condition, Is.EqualTo(ServiceHealthCondition.Heartbeating));
    }

    [Test]
    public async Task GetServiceHealthAsync_NoHeartbeatAndMemoryLow_NoHeartbeatWins()
    {
        // The memory a dead process last reported is history; that it is dead is the news.
        GivenHeartbeats(WithMemory(Heartbeat(JimService.WorkerSync, TimeSpan.FromMinutes(5)), totalBytes: 62 * Gb, availableBytes: Gb, processBytes: 45 * Gb));

        Assert.That((await HealthOfAsync(JimService.WorkerSync)).Condition, Is.EqualTo(ServiceHealthCondition.NoHeartbeat));
    }

    [Test]
    public async Task GetServiceHealthAsync_HeartbeatOverdueAndMemoryLow_MemoryLowWins()
    {
        // A process short of memory pauses, which is the likelier reason its heartbeats are late, and the one to act on.
        GivenHeartbeats(WithMemory(Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(30)), totalBytes: 62 * Gb, availableBytes: Gb, processBytes: 45 * Gb));

        Assert.That((await HealthOfAsync(JimService.WorkerSync)).Condition, Is.EqualTo(ServiceHealthCondition.MemoryLow));
    }

    [Test]
    public async Task GetServiceHealthAsync_Always_CopiesHeartbeatFieldsAndStampsTheReport()
    {
        var heartbeat = WithMemory(Heartbeat(JimService.Scheduler, TimeSpan.FromSeconds(4), currentWork: "Advancing schedules"),
            totalBytes: 62 * Gb, availableBytes: 30 * Gb, processBytes: Gb);
        heartbeat.FipsMode = true;
        heartbeat.FipsProviderVersion = "3.5.9";
        GivenHeartbeats(heartbeat);

        var report = await _jim.SystemHealth.GetServiceHealthAsync(AsOf);
        var health = report.Services.Single(s => s.Service == JimService.Scheduler);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.GeneratedAt, Is.EqualTo(AsOf));
            Assert.That(report.WebVersion, Is.EqualTo(JimVersion.Current));
            Assert.That(health.InstanceId, Is.EqualTo(heartbeat.InstanceId));
            Assert.That(health.HostName, Is.EqualTo(heartbeat.HostName));
            Assert.That(health.Version, Is.EqualTo(heartbeat.Version));
            Assert.That(health.StartedAt, Is.EqualTo(heartbeat.StartedAt));
            Assert.That(health.LastSeenAt, Is.EqualTo(heartbeat.LastSeenAt));
            Assert.That(health.CurrentWork, Is.EqualTo(heartbeat.CurrentWork));
            Assert.That(health.CurrentWorkStartedAt, Is.EqualTo(heartbeat.CurrentWorkStartedAt));
            Assert.That(health.Detail, Is.EqualTo(heartbeat.Detail));
            Assert.That(health.ProcessMemoryBytes, Is.EqualTo(Gb));
            Assert.That(health.MemoryTotalBytes, Is.EqualTo(62 * Gb));
            Assert.That(health.MemoryAvailableBytes, Is.EqualTo(30 * Gb));
            Assert.That(health.FipsMode, Is.True);
            Assert.That(health.FipsProviderVersion, Is.EqualTo("3.5.9"));
        }
    }

    // ---- FIPS mode (#256) ----

    [Test]
    public async Task GetServiceHealthAsync_ServiceNeverStarted_FipsModeIsUnknown()
    {
        GivenHeartbeats();

        var health = await HealthOfAsync(JimService.Scheduler);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(health.FipsMode, Is.Null, "a service that never reported has no known mode");
            Assert.That(health.FipsProviderVersion, Is.Null);
        }
    }

    [Test]
    public async Task GetServiceHealthAsync_WebInFipsMode_ReportCarriesTheWebTiersMode()
    {
        FipsModeGuard.Check(_ => "true", () => new FipsProviderReading
        {
            FipsProviderActive = true, DefaultProviderActive = false, FipsPropertyDefault = true, FipsProviderVersion = "3.5.9"
        });
        GivenHeartbeats();

        var report = await _jim.SystemHealth.GetServiceHealthAsync(AsOf);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.WebFipsMode, Is.True);
            Assert.That(report.WebFipsProviderVersion, Is.EqualTo("3.5.9"));
        }
    }

    [Test]
    public async Task GetServiceHealthAsync_WebNotInFipsMode_ReportSaysOff()
    {
        GivenHeartbeats();

        var report = await _jim.SystemHealth.GetServiceHealthAsync(AsOf);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.WebFipsMode, Is.False);
            Assert.That(report.WebFipsProviderVersion, Is.Null);
        }
    }

    // ---- FIPS mode consistency: any part in FIPS mode means every running part should be ----

    private static void GivenWebInFipsMode() =>
        FipsModeGuard.Check(_ => "true", () => new FipsProviderReading
        {
            FipsProviderActive = true, DefaultProviderActive = false, FipsPropertyDefault = true, FipsProviderVersion = "3.5.9"
        });

    private static ServiceHeartbeat InFipsMode(ServiceHeartbeat heartbeat)
    {
        heartbeat.FipsMode = true;
        heartbeat.FipsProviderVersion = "3.5.9";
        return heartbeat;
    }

    [Test]
    public async Task GetServiceHealthAsync_WebInFipsModeAndServiceNot_ServiceDegradedByFipsModeMismatchAsync()
    {
        GivenWebInFipsMode();
        GivenHeartbeats(Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(3)), InFipsMode(Heartbeat(JimService.Scheduler, TimeSpan.FromSeconds(3))));

        var report = await _jim.SystemHealth.GetServiceHealthAsync(AsOf);
        var worker = report.Services.Single(s => s.Service == JimService.WorkerSync);
        var scheduler = report.Services.Single(s => s.Service == JimService.Scheduler);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(worker.Condition, Is.EqualTo(ServiceHealthCondition.FipsModeMismatch));
            Assert.That(worker.Status, Is.EqualTo(ServiceHealthStatus.Degraded));
            Assert.That(worker.Reason, Is.EqualTo("Not in FIPS mode"));
            Assert.That(scheduler.Condition, Is.EqualTo(ServiceHealthCondition.Heartbeating), "a service in FIPS mode is in step");
            Assert.That(report.WebFipsModeMismatch, Is.False);
        }
    }

    [Test]
    public async Task GetServiceHealthAsync_OneServiceInFipsModeAndWebNot_OthersAndWebOutOfStepAsync()
    {
        // The portal is not the reference: a deployment with FIPS mode on anywhere is meant to have it everywhere.
        GivenHeartbeats(InFipsMode(Heartbeat(JimService.Scheduler, TimeSpan.FromSeconds(3))), Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(3)));

        var report = await _jim.SystemHealth.GetServiceHealthAsync(AsOf);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Services.Single(s => s.Service == JimService.WorkerSync).Condition, Is.EqualTo(ServiceHealthCondition.FipsModeMismatch));
            Assert.That(report.Services.Single(s => s.Service == JimService.Scheduler).Condition, Is.EqualTo(ServiceHealthCondition.Heartbeating));
            Assert.That(report.WebFipsModeMismatch, Is.True);
        }
    }

    [Test]
    public async Task GetServiceHealthAsync_ServicesInFipsModeAndWebNot_WebOutOfStepAndOverallDegradedAsync()
    {
        GivenHeartbeats(
            InFipsMode(Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(3))),
            InFipsMode(Heartbeat(JimService.WorkerDelivery, TimeSpan.FromSeconds(3))),
            InFipsMode(Heartbeat(JimService.WorkerExchange, TimeSpan.FromSeconds(3))),
            InFipsMode(Heartbeat(JimService.Scheduler, TimeSpan.FromSeconds(3))));

        var report = await _jim.SystemHealth.GetServiceHealthAsync(AsOf);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Services.Select(s => s.Status), Is.All.EqualTo(ServiceHealthStatus.Healthy));
            Assert.That(report.WebFipsModeMismatch, Is.True);
            Assert.That(report.Overall, Is.EqualTo(ServiceHealthStatus.Degraded), "the portal out of step is a problem a monitoring script must see");
        }
    }

    [Test]
    public async Task GetServiceHealthAsync_FipsModeOffEverywhere_NothingOutOfStepAsync()
    {
        GivenHeartbeats(Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(3)), Heartbeat(JimService.Scheduler, TimeSpan.FromSeconds(3)));

        var report = await _jim.SystemHealth.GetServiceHealthAsync(AsOf);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Services.Where(s => s.LastSeenAt != null).Select(s => s.Condition), Is.All.EqualTo(ServiceHealthCondition.Heartbeating));
            Assert.That(report.WebFipsModeMismatch, Is.False);
        }
    }

    [Test]
    public async Task GetServiceHealthAsync_FipsModeOnEverywhere_NothingOutOfStepAsync()
    {
        GivenWebInFipsMode();
        GivenHeartbeats(InFipsMode(Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(3))), InFipsMode(Heartbeat(JimService.Scheduler, TimeSpan.FromSeconds(3))));

        var report = await _jim.SystemHealth.GetServiceHealthAsync(AsOf);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Services.Where(s => s.LastSeenAt != null).Select(s => s.Condition), Is.All.EqualTo(ServiceHealthCondition.Heartbeating));
            Assert.That(report.WebFipsModeMismatch, Is.False);
        }
    }

    [Test]
    public async Task GetServiceHealthAsync_StoppedServiceNotInFipsMode_StaysNoHeartbeatAsync()
    {
        // A stopped service's last reading may be stale, and it is already Unhealthy.
        GivenWebInFipsMode();
        GivenHeartbeats(Heartbeat(JimService.WorkerSync, TimeSpan.FromMinutes(5)));

        var health = await HealthOfAsync(JimService.WorkerSync);

        Assert.That(health.Condition, Is.EqualTo(ServiceHealthCondition.NoHeartbeat));
    }

    [Test]
    public async Task GetServiceHealthAsync_MemoryLowAndFipsModeMismatch_MemoryLowWinsAsync()
    {
        // Low memory is the more urgent of the two; the mode is still on the service for a display to show.
        GivenWebInFipsMode();
        GivenHeartbeats(WithMemory(Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(3)), totalBytes: 62 * Gb, availableBytes: 5 * Gb, processBytes: 41 * Gb));

        var health = await HealthOfAsync(JimService.WorkerSync);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(health.Condition, Is.EqualTo(ServiceHealthCondition.MemoryLow));
            Assert.That(health.FipsMode, Is.False);
        }
    }

    [Test]
    public async Task GetServiceHealthAsync_HeartbeatOverdueAndFipsModeMismatch_FipsModeMismatchWinsAsync()
    {
        GivenWebInFipsMode();
        GivenHeartbeats(Heartbeat(JimService.WorkerSync, TimeSpan.FromSeconds(30)));

        var health = await HealthOfAsync(JimService.WorkerSync);

        Assert.That(health.Condition, Is.EqualTo(ServiceHealthCondition.FipsModeMismatch));
    }

    [TestCase(ServiceHealthCondition.MemoryLow, ServiceHealthStatus.Degraded)]
    [TestCase(ServiceHealthCondition.Heartbeating, ServiceHealthStatus.Healthy)]
    [TestCase(ServiceHealthCondition.HeartbeatOverdue, ServiceHealthStatus.Degraded)]
    [TestCase(ServiceHealthCondition.Stalled, ServiceHealthStatus.Degraded)]
    [TestCase(ServiceHealthCondition.NoHeartbeat, ServiceHealthStatus.Unhealthy)]
    [TestCase(ServiceHealthCondition.NeverStarted, ServiceHealthStatus.Unhealthy)]
    [TestCase(ServiceHealthCondition.FipsModeMismatch, ServiceHealthStatus.Degraded)]
    public void StatusOf_EachCondition_MapsToExactlyOneStatus(ServiceHealthCondition condition, ServiceHealthStatus expected)
    {
        Assert.That(SystemHealthServer.StatusOf(condition), Is.EqualTo(expected));
    }

    [Test]
    public void ServiceHealthStatus_IsOrderedBySeverity()
    {
        // Overall is the largest value present, so the order is load-bearing, not cosmetic.
        Assert.That(new[] { ServiceHealthStatus.Healthy, ServiceHealthStatus.Degraded, ServiceHealthStatus.Unhealthy }, Is.Ordered);
    }

    [Test]
    public void Thresholds_AsDocumented()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SystemHealthServer.HeartbeatInterval, Is.EqualTo(TimeSpan.FromSeconds(5)));
            Assert.That(SystemHealthServer.HeartbeatOverdueAfter, Is.EqualTo(TimeSpan.FromSeconds(15)));
            Assert.That(SystemHealthServer.NoHeartbeatAfter(JimService.WorkerSync), Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(SystemHealthServer.NoHeartbeatAfter(JimService.WorkerDelivery), Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(SystemHealthServer.NoHeartbeatAfter(JimService.Scheduler), Is.EqualTo(TimeSpan.FromSeconds(120)));
            Assert.That(SystemHealthServer.StalledAfter, Is.EqualTo(TimeSpan.FromMinutes(10)));
        }
    }
}
