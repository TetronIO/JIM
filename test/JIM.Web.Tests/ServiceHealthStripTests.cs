// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using AngleSharp.Dom;
using System.Threading.Tasks;
using Bunit;
using JIM.Application.Servers;
using JIM.Models.Operations;
using JIM.Models.Tasking;
using JIM.Web.Services;
using JIM.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The panel at the top of Operations: a header that summarises the report and shows whether live updates are
/// connected, and one identical card per background service. What these pin is what an administrator reads off
/// the panel at a glance: the summary sentence, the status word on each card's pill, the activity and condition
/// lines, and the chip that says the Worker was not upgraded with the portal.
/// </summary>
[TestFixture]
public class ServiceHealthStripTests : JimComponentTestContext
{
    private FakeUiNotificationService _notifications = null!;

    protected override void ConfigureAdditionalServices()
    {
        _notifications = new FakeUiNotificationService();
        Services.AddSingleton<IUiNotificationService>(_notifications);
    }

    [SetUp]
    public void SetUp()
    {
        _notifications.IsRealTimeAvailable = true;
        // The strip asks the browser whether it may write to the clipboard before offering to; over HTTPS (and on
        // localhost) the answer is yes, and that is the case these tests describe.
        JSInterop.Setup<bool>("jimInterop.isClipboardAvailable").SetResult(true);
    }

    private static ServiceHealthReport HealthyReport() => ServiceHealthDisplayTests.Report(
        ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 2),
        ServiceHealthDisplayTests.Derive(JimService.WorkerDelivery, 2),
        ServiceHealthDisplayTests.Derive(JimService.Scheduler, 2));

    private IRenderedComponent<ServiceHealthStrip> RenderStrip(ServiceHealthReport report) =>
        Render<ServiceHealthStrip>(p => p.Add(c => c.Report, report));

    private static IElement Card(IRenderedComponent<ServiceHealthStrip> cut, JimService service) =>
        cut.Find($".jim-service-health-card[data-service='{service}']");

    private static string Text(IElement card, string selector) => card.QuerySelector(selector)!.TextContent.Trim();

    private static IElement LiveIndicator(IRenderedComponent<ServiceHealthStrip> cut) => cut.Find("[data-testid='live-updates']");

    [Test]
    public void ServiceHealthStrip_Report_RendersTheHeaderAndOneCardPerService()
    {
        var cut = RenderStrip(HealthyReport());

        var cards = cut.FindAll(".jim-service-health-card");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Find(".jim-service-health-title").TextContent.Trim(), Is.EqualTo("Service Health"));
            Assert.That(cut.Find(".jim-service-health-summary").TextContent.Trim(), Is.EqualTo("All services healthy"));
            Assert.That(cards, Has.Count.EqualTo(3), "live updates is a header indicator, not a card");
            Assert.That(cards.Select(c => c.QuerySelector(".jim-service-health-label")!.TextContent.Trim()),
                Is.EqualTo(new[] { "Worker · Sync", "Worker · Passwords", "Scheduler" }));
        }
    }

    [Test]
    public void ServiceHealthStrip_ReportWithProblems_SummarisesWorstFirst()
    {
        var report = ServiceHealthDisplayTests.Report(
            ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 30),
            ServiceHealthDisplayTests.Derive(JimService.Scheduler, 3 * 60));

        var cut = RenderStrip(report);

        Assert.That(cut.Find(".jim-service-health-summary").TextContent.Trim(), Is.EqualTo("1 service unhealthy, 1 degraded"));
    }

    [Test]
    public void ServiceHealthStrip_EveryCard_HasTheSameFourSlotsInTheSameOrder()
    {
        // One structure for every card is what lets the eye find the same fact in the same place, and what keeps
        // the cards one height. The never-started card has the least to say and must still carry all four.
        var report = ServiceHealthDisplayTests.Report(
            ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 2, "Full Import: Corporate Directory"),
            SystemHealthServer.Derive(JimService.WorkerDelivery, null, DateTime.UtcNow),
            ServiceHealthDisplayTests.Derive(JimService.Scheduler, 4 * 60));

        var cut = RenderStrip(report);

        foreach (var card in cut.FindAll(".jim-service-health-card"))
        {
            var slots = card.Children.Select(c => c.ClassList.First(cls => cls.StartsWith("jim-service-health-", StringComparison.Ordinal))).ToList();
            Assert.That(slots, Is.EqualTo(new[]
            {
                "jim-service-health-card-top", "jim-service-health-activity", "jim-service-health-condition-row", "jim-service-health-details"
            }), $"card {card.GetAttribute("data-service")}");
        }
    }

    [TestCase(ServiceHealthStatus.Healthy, "Healthy", "ok")]
    [TestCase(ServiceHealthStatus.Degraded, "Degraded", "warn")]
    [TestCase(ServiceHealthStatus.Unhealthy, "Unhealthy", "err")]
    public void ServiceHealthStrip_EachStatus_ShowsItsWordOnAPillOfItsColour(ServiceHealthStatus status, string word, string modifier)
    {
        var sync = status switch
        {
            ServiceHealthStatus.Healthy => ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 2),
            ServiceHealthStatus.Degraded => ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 30),
            _ => ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 4 * 60)
        };
        Assume.That(sync.Status, Is.EqualTo(status), "the fixture must produce the status under test through the real derivation");
        var report = ServiceHealthDisplayTests.Report(
            sync,
            ServiceHealthDisplayTests.Derive(JimService.WorkerDelivery, 2),
            ServiceHealthDisplayTests.Derive(JimService.Scheduler, 2));

        var cut = RenderStrip(report);

        var card = Card(cut, JimService.WorkerSync);
        var pill = card.QuerySelector(".jim-service-health-card-top .jim-status-pill")!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pill.TextContent.Trim(), Is.EqualTo(word));
            Assert.That(pill.ClassList, Does.Contain($"jim-status-pill--{modifier}"), "the pill is painted by the shared status-pill vocabulary");
            Assert.That(pill.QuerySelector(".jim-status-dot"), Is.Not.Null, "the pill carries the coloured dot");
            Assert.That(card.GetAttribute("data-status"), Is.EqualTo(status.ToString()));
            Assert.That(card.ClassList.Any(c => c.StartsWith("jim-service-health-card--", StringComparison.Ordinal)), Is.False,
                "the pill is the only coloured element; the card itself carries no status modifier");
        }
    }

    [Test]
    public void ServiceHealthStrip_ServiceWithWork_ShowsTheWorkAndHowLongThenTheCondition()
    {
        var report = ServiceHealthDisplayTests.Report(
            ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 2, "Full Import: Corporate Directory", 30),
            ServiceHealthDisplayTests.Derive(JimService.WorkerDelivery, 2),
            ServiceHealthDisplayTests.Derive(JimService.Scheduler, 2));

        var cut = RenderStrip(report);

        var card = Card(cut, JimService.WorkerSync);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Text(card, ".jim-service-health-activity"), Does.StartWith("Full Import: Corporate Directory").And.Contain("12 min"));
            Assert.That(Text(card, ".jim-service-health-condition"), Does.StartWith("Heartbeat 2 seconds ago").And.Contain("up 3 d"), "the uptime rides on the heartbeat line");
            Assert.That(card.QuerySelector(".jim-service-health-footer"), Is.Null, "host and version have moved behind the details control");
        }
    }

    /// <summary>
    /// Host and version identify the instance, which matters during an upgrade and almost never otherwise, so they
    /// sit behind a details control rather than on every card's face. Closed by default; opening one card leaves
    /// the others alone; each value can be copied without selecting it by hand.
    /// </summary>
    [Test]
    public async Task ServiceHealthStrip_Details_AreClosedByDefaultAndOpenToShowCopyableHostAndVersionAsync()
    {
        // The panel wraps the whole grid in a collapse of its own; the per-card details are the collapses that do
        // not contain the grid.
        static List<IRenderedComponent<MudCollapse>> DetailCollapses(IRenderedComponent<ServiceHealthStrip> strip) =>
            strip.FindComponents<MudCollapse>().Where(c => c.FindAll(".jim-service-health-grid").Count == 0).ToList();

        var cut = RenderStrip(HealthyReport());

        var card = Card(cut, JimService.WorkerSync);
        var collapse = DetailCollapses(cut);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(collapse, Has.Count.EqualTo(3), "one expander per card");
            Assert.That(collapse.Select(c => c.Instance.Expanded), Is.All.False, "closed by default so the cards stay one height");
            Assert.That(Toggle(card).GetAttribute("aria-expanded"), Is.EqualTo("false"));
            Assert.That(Toggle(card).GetAttribute("aria-label"), Is.EqualTo("Details"));
        }

        await Toggle(card).ClickAsync();

        card = Card(cut, JimService.WorkerSync);
        var details = card.QuerySelector(".jim-service-health-details")!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Toggle(card).GetAttribute("aria-expanded"), Is.EqualTo("true"));
            Assert.That(DetailCollapses(cut).Count(c => c.Instance.Expanded), Is.EqualTo(1), "opening one card's details leaves the other cards closed");
            Assert.That(details.QuerySelectorAll("dt").Select(t => t.TextContent.Trim()), Is.EqualTo(new[] { "Host", "Version", "FIPS mode", "Instance" }));
            Assert.That(details.QuerySelector("[data-testid='service-health-host']")!.TextContent.Trim(), Is.EqualTo("jim-worker-1"));
            Assert.That(details.QuerySelector("[data-testid='service-health-version']")!.TextContent.Trim(), Is.EqualTo("v0.15.0"));
            Assert.That(details.QuerySelector("[data-testid='service-health-instance']")!.TextContent.Trim(), Is.EqualTo("jim-worker-1:4f2a"));
            Assert.That(details.QuerySelector("button[aria-label='Copy host']"), Is.Not.Null);
            Assert.That(details.QuerySelector("button[aria-label='Copy version']"), Is.Not.Null);
            Assert.That(details.QuerySelector("button[aria-label='Copy instance']"), Is.Not.Null);
        }
    }

    /// <summary>
    /// The instance id is the host plus a per-process suffix. Where it adds nothing to the host it is not shown.
    /// </summary>
    [Test]
    public void ServiceHealthStrip_Details_ShowTheInstanceOnlyWhenItDiffersFromTheHost()
    {
        var asOf = DateTime.UtcNow;
        var sameAsHost = SystemHealthServer.Derive(JimService.Scheduler, new ServiceHeartbeat
        {
            Service = JimService.Scheduler,
            InstanceId = "6f7c1be45a30",
            HostName = "6f7c1be45a30",
            Version = "0.15.0",
            StartedAt = asOf.AddMinutes(-1),
            LastSeenAt = asOf.AddSeconds(-2)
        }, asOf);
        var report = ServiceHealthDisplayTests.Report(
            ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 2),
            ServiceHealthDisplayTests.Derive(JimService.WorkerDelivery, 2),
            sameAsHost);

        var cut = RenderStrip(report);

        var details = Card(cut, JimService.Scheduler).QuerySelector(".jim-service-health-details")!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(details.QuerySelectorAll("dt").Select(t => t.TextContent.Trim()), Is.EqualTo(new[] { "Host", "Version", "FIPS mode" }));
            Assert.That(details.QuerySelector("[data-testid='service-health-instance']"), Is.Null);
        }
    }

    /// <summary>
    /// Copying calls the same clipboard helper the Set Password dialog uses and confirms it with a snackbar, so an
    /// administrator pasting a container id into a shell knows the copy happened.
    /// </summary>
    [Test]
    public async Task ServiceHealthStrip_CopyHost_WritesTheHostToTheClipboardAndSaysSoAsync()
    {
        var copy = JSInterop.Setup<bool>("jimInterop.copyToClipboard", "jim-worker-1").SetResult(true);
        var cut = RenderStrip(HealthyReport());

        await Toggle(Card(cut, JimService.WorkerSync)).ClickAsync();
        await Card(cut, JimService.WorkerSync).QuerySelector("button[aria-label='Copy host']")!.ClickAsync();

        cut.WaitForAssertion(() =>
        {
            Assert.That(copy.Invocations, Has.Count.EqualTo(1));
            Assert.That(Services.GetRequiredService<ISnackbar>().ShownSnackbars.Select(s => s.Message), Has.Some.Contains("Host copied"));
        });
    }

    private static IElement Toggle(IElement card) => card.QuerySelector("[data-testid='service-health-details-toggle']")!;

    [Test]
    public void ServiceHealthStrip_IdleService_SaysIdle()
    {
        var cut = RenderStrip(HealthyReport());

        Assert.That(Text(Card(cut, JimService.WorkerDelivery), ".jim-service-health-activity"), Is.EqualTo("Idle"));
    }

    [Test]
    public void ServiceHealthStrip_UnhealthyService_LeadsWithTheReasonAndSaysWhatItWasRunning()
    {
        var report = ServiceHealthDisplayTests.Report(
            ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 4 * 60, "Full Import: Corporate Directory"),
            ServiceHealthDisplayTests.Derive(JimService.WorkerDelivery, 2),
            ServiceHealthDisplayTests.Derive(JimService.Scheduler, 2));

        var cut = RenderStrip(report);

        var card = Card(cut, JimService.WorkerSync);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Text(card, ".jim-service-health-activity"), Is.EqualTo("No heartbeat for 4 minutes"));
            Assert.That(Text(card, ".jim-service-health-condition"), Does.StartWith("Was running: Full Import: Corporate Directory").And.Contain("up "),
                "the uptime it had at its last heartbeat stays: it says how long it ran before going quiet");
            Assert.That(card.TextContent, Does.Not.Contain("12 min"), "a dead process is not running anything");
        }
    }

    /// <summary>
    /// An unhealthy service that was idle when it went quiet has nothing it was running, and the slot used to sit
    /// blank on exactly the card an administrator is staring at. The last heartbeat is the next most useful thing
    /// to say there, and every other card in the row keeps its shape.
    /// </summary>
    [Test]
    public void ServiceHealthStrip_UnhealthyIdleService_FillsTheConditionSlotWithItsLastHeartbeat()
    {
        var report = ServiceHealthDisplayTests.Report(
            ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 2),
            ServiceHealthDisplayTests.Derive(JimService.WorkerDelivery, 2),
            ServiceHealthDisplayTests.Derive(JimService.Scheduler, 4 * 60));

        var cut = RenderStrip(report);

        var card = Card(cut, JimService.Scheduler);
        var lastSeen = report.Services.Single(s => s.Service == JimService.Scheduler).LastSeenAt!.Value.ToLocalTime().ToFriendlyDate();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Text(card, ".jim-service-health-activity"), Is.EqualTo("No heartbeat for 4 minutes"));
            Assert.That(Text(card, ".jim-service-health-condition"), Does.StartWith($"Last heartbeat {lastSeen}").And.Contain("up "));
        }
    }

    /// <summary>
    /// The card's classes must exist in site.css: a class named in markup and missing from the stylesheet compiles,
    /// renders, and lays out as an unstyled div, and no component test can see that (bUnit applies no stylesheet).
    /// The shared status-pill vocabulary is checked here too, because two components now depend on it.
    /// </summary>
    [Test]
    public void ServiceHealthStrip_EveryClassItNames_ExistsInTheStylesheet()
    {
        var css = File.ReadAllText(Path.Join(FindWebProjectRoot(), "wwwroot", "css", "site.css"));

        using (Assert.EnterMultipleScope())
        {
            foreach (var cls in new[]
                     {
                         "jim-service-health-condition-row", "jim-service-health-details-toggle", "jim-service-health-details",
                         "jim-service-health-details-list", "jim-service-health-details-value", "jim-service-health-copy",
                         "jim-status-pill", "jim-status-pill--ok", "jim-status-pill--warn", "jim-status-pill--err", "jim-status-pill--neutral",
                         "jim-status-dot"
                     })
            {
                Assert.That(css, Does.Contain($".{cls}"), $"site.css must define .{cls}");
            }

            Assert.That(css, Does.Not.Contain(".jim-service-health-footer"), "the footer is gone; its rules should not linger");
        }
    }

    private static string FindWebProjectRoot()
    {
        var directory = new DirectoryInfo(NUnit.Framework.TestContext.CurrentContext.TestDirectory);
        while (directory != null && !Directory.Exists(Path.Join(directory.FullName, "src", "JIM.Web")))
            directory = directory.Parent;

        Assert.That(directory, Is.Not.Null, "could not locate the repository root from the test directory");
        return Path.Join(directory!.FullName, "src", "JIM.Web");
    }

    [Test]
    public void ServiceHealthStrip_NeverStartedService_RendersHonestlyWithoutCrashing()
    {
        var report = ServiceHealthDisplayTests.Report(
            ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 2),
            SystemHealthServer.Derive(JimService.WorkerDelivery, null, DateTime.UtcNow),
            ServiceHealthDisplayTests.Derive(JimService.Scheduler, 2));

        var cut = RenderStrip(report);

        var card = Card(cut, JimService.WorkerDelivery);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Text(card, ".jim-service-health-card-top .jim-status-pill"), Is.EqualTo("Unhealthy"));
            Assert.That(Text(card, ".jim-service-health-activity"), Is.EqualTo("Never started"));
            Assert.That(Text(card, ".jim-service-health-condition"), Is.Empty);
            Assert.That(card.QuerySelector("[data-testid='service-health-host']"), Is.Null, "nothing to identify an instance that never existed");
            Assert.That(card.QuerySelector("[data-testid='service-health-version']"), Is.Null);
            Assert.That(Toggle(card), Is.Not.Null, "the control stays so the four cards keep the same shape");
        }
    }

    [Test]
    public void ServiceHealthStrip_ServiceOnAnotherVersion_GetsTheChipAndTooltipOnItsCardOnly()
    {
        var report = ServiceHealthDisplayTests.Report(
            ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 2, version: "0.14.0"),
            ServiceHealthDisplayTests.Derive(JimService.WorkerDelivery, 2),
            ServiceHealthDisplayTests.Derive(JimService.Scheduler, 2));

        var cut = RenderStrip(report);

        var skewTooltips = cut.FindComponents<MudTooltip>()
            .Where(t => t.Instance.Text == ServiceHealthStrip.VersionSkewTooltip)
            .ToList();
        var card = Card(cut, JimService.WorkerSync);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(skewTooltips, Has.Count.EqualTo(2), "the one flagged card carries the chip twice: on its face and on its Version row");
            Assert.That(card.QuerySelector(".jim-service-health-card-top .jim-service-health-skew")!.TextContent.Trim(), Is.EqualTo("differs from portal"),
                "the skew stays visible without opening the details");
            Assert.That(card.QuerySelector(".jim-service-health-details .jim-service-health-skew"), Is.Not.Null,
                "the Version row repeats it so the number and the warning sit together");
            Assert.That(Card(cut, JimService.WorkerDelivery).QuerySelector(".jim-service-health-skew"), Is.Null);
            Assert.That(Card(cut, JimService.Scheduler).QuerySelector(".jim-service-health-skew"), Is.Null);
        }
    }

    // ─── FIPS mode ───

    [Test]
    public void ServiceHealthStrip_WhollyInFipsMode_HeaderSaysSoAndNoCardIsFlagged()
    {
        var cut = RenderStrip(ServiceHealthDisplayTests.FipsReport(true,
            ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 2, fipsMode: true),
            ServiceHealthDisplayTests.Derive(JimService.Scheduler, 2, fipsMode: true)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.FindAll("[data-testid='service-health-fips-all']"), Has.Count.EqualTo(1));
            Assert.That(cut.FindAll("[data-testid='service-health-portal-not-fips']"), Is.Empty);
            Assert.That(cut.FindAll("[data-testid='service-health-not-fips']"), Is.Empty);
        }
    }

    [Test]
    public void ServiceHealthStrip_ServiceOutOfStep_FlagsItsCardOnlyAndDropsTheHeaderClaim()
    {
        var cut = RenderStrip(ServiceHealthDisplayTests.FipsReport(true,
            ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 2),
            ServiceHealthDisplayTests.Derive(JimService.Scheduler, 2, fipsMode: true)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Card(cut, JimService.WorkerSync).QuerySelector(".jim-service-health-card-top [data-testid='service-health-not-fips']"), Is.Not.Null,
                "the mismatch stays visible without opening the details");
            Assert.That(Card(cut, JimService.Scheduler).QuerySelector("[data-testid='service-health-not-fips']"), Is.Null);
            Assert.That(cut.FindAll("[data-testid='service-health-fips-all']"), Is.Empty);
        }
    }

    [Test]
    public void ServiceHealthStrip_PortalOutOfStep_HeaderSaysSo()
    {
        var cut = RenderStrip(ServiceHealthDisplayTests.FipsReport(false,
            ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 2, fipsMode: true)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.FindAll("[data-testid='service-health-portal-not-fips']"), Has.Count.EqualTo(1));
            Assert.That(cut.FindAll("[data-testid='service-health-not-fips']"), Is.Empty);
            Assert.That(cut.FindAll("[data-testid='service-health-fips-all']"), Is.Empty);
        }
    }

    [Test]
    public void ServiceHealthStrip_FipsModeOffEverywhere_AddsNothingToTheFaceOfTheStrip()
    {
        var cut = RenderStrip(ServiceHealthDisplayTests.FipsReport(false, ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 2)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.FindAll("[data-testid='service-health-fips-all']"), Is.Empty);
            Assert.That(cut.FindAll("[data-testid='service-health-portal-not-fips']"), Is.Empty);
            Assert.That(cut.FindAll("[data-testid='service-health-not-fips']"), Is.Empty);
        }
    }

    [Test]
    public void ServiceHealthStrip_Details_CarryTheFipsModeOfEveryServiceThatHasReported()
    {
        var cut = RenderStrip(ServiceHealthDisplayTests.FipsReport(true,
            ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 2, fipsMode: true),
            SystemHealthServer.Derive(JimService.Scheduler, null, new DateTime(2026, 9, 5, 12, 0, 0, DateTimeKind.Utc))));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Card(cut, JimService.WorkerSync).QuerySelector("[data-testid='service-health-fips-mode']"), Is.Not.Null);
            Assert.That(Card(cut, JimService.Scheduler).QuerySelector("[data-testid='service-health-fips-mode']"), Is.Null,
                "a service that never reported has no known mode");
        }
    }

    private static IElement Strip(IRenderedComponent<ServiceHealthStrip> cut) => cut.Find(".jim-service-health-strip");

    private static IElement CollapseToggle(IRenderedComponent<ServiceHealthStrip> cut) =>
        cut.Find("[data-testid='service-health-collapse-toggle']");

    [Test]
    public async Task ServiceHealthStrip_CollapseToggle_HidesTheCardsAndKeepsTheHeaderInViewAsync()
    {
        var cut = RenderStrip(HealthyReport());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CollapseToggle(cut).GetAttribute("aria-expanded"), Is.EqualTo("true"));
            Assert.That(Strip(cut).GetAttribute("data-collapsed"), Is.EqualTo("false"));
        }

        await CollapseToggle(cut).ClickAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CollapseToggle(cut).GetAttribute("aria-expanded"), Is.EqualTo("false"));
            Assert.That(Strip(cut).GetAttribute("data-collapsed"), Is.EqualTo("true"));
            // Collapsed to its header, the panel still says whether anything is wrong and whether it is live.
            Assert.That(cut.Find(".jim-service-health-summary").TextContent.Trim(), Is.Not.Empty);
            Assert.That(LiveIndicator(cut).TextContent.Trim(), Is.EqualTo("Updated live"));
        }
    }

    [Test]
    public async Task ServiceHealthStrip_CollapseToggle_RaisesCollapsedChangedAsync()
    {
        var raised = new List<bool>();
        var cut = Render<ServiceHealthStrip>(p => p
            .Add(c => c.Report, HealthyReport())
            .Add(c => c.CollapsedChanged, (bool collapsed) => raised.Add(collapsed)));

        await CollapseToggle(cut).ClickAsync();
        await CollapseToggle(cut).ClickAsync();

        Assert.That(raised, Is.EqualTo(new[] { true, false }));
    }

    [Test]
    public void ServiceHealthStrip_CollapsedParameter_RendersCollapsedFromTheFirstRender()
    {
        // The panel must never paint open and then animate shut, so whether it is collapsed is known before it renders
        // at all. Asserted straight after rendering, without waiting, because a value that only arrives on a later
        // render is exactly the flicker this guards against.
        var cut = Render<ServiceHealthStrip>(p => p
            .Add(c => c.Report, HealthyReport())
            .Add(c => c.Collapsed, true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Strip(cut).GetAttribute("data-collapsed"), Is.EqualTo("true"));
            Assert.That(CollapseToggle(cut).GetAttribute("aria-expanded"), Is.EqualTo("false"));
            Assert.That(cut.FindComponents<MudCollapse>().Single(c => c.FindAll(".jim-service-health-grid").Count > 0).Instance.Expanded, Is.False);
        }
    }

    // ─── Next Schedule (#2549) ───

    private static JIM.Models.Scheduling.DTOs.NextDueSchedule WeeklyReconciliation(ServiceHealthReport report) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Weekly Full Reconciliation",
        NextRunTime = report.GeneratedAt.AddHours(83)
    };

    [Test]
    public void ServiceHealthStrip_ScheduleDue_SchedulerCardSaysWhichAndWhenAndLinksToSchedules()
    {
        var report = HealthyReport();

        var cut = Render<ServiceHealthStrip>(p => p.Add(c => c.Report, report).Add(c => c.NextSchedule, WeeklyReconciliation(report)));

        var next = Card(cut, JimService.Scheduler).QuerySelector("[data-testid='service-health-next-schedule']");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(next, Is.Not.Null, "the Scheduler card says when work will next join the queue");
            Assert.That(next!.TextContent, Does.Contain("Weekly Full Reconciliation").And.Contain("in 3 d"));
            Assert.That(next!.QuerySelector("a")?.GetAttribute("href"), Is.EqualTo("/admin/operations?t=schedules"));
            Assert.That(Card(cut, JimService.WorkerSync).QuerySelector("[data-testid='service-health-next-schedule']"), Is.Null,
                "only the Scheduler fires Schedules");
        }
    }

    [Test]
    public void ServiceHealthStrip_NoScheduleDue_SchedulerCardSaysSo()
    {
        var cut = RenderStrip(HealthyReport());

        Assert.That(Card(cut, JimService.Scheduler).QuerySelector("[data-testid='service-health-next-schedule']")!.TextContent,
            Does.Contain("No Schedules due"));
    }

    [Test]
    public void ServiceHealthStrip_SchedulerUnhealthy_DoesNotPromiseTheNextSchedule()
    {
        // A Scheduler that has stopped heartbeating will not fire anything, so naming the next run would be a promise
        // the page cannot keep; the card leads with what is wrong instead.
        var report = ServiceHealthDisplayTests.Report(
            ServiceHealthDisplayTests.Derive(JimService.WorkerSync, 2),
            ServiceHealthDisplayTests.Derive(JimService.Scheduler, 4 * 60));

        var cut = Render<ServiceHealthStrip>(p => p.Add(c => c.Report, report).Add(c => c.NextSchedule, WeeklyReconciliation(report)));

        Assert.That(Card(cut, JimService.Scheduler).QuerySelector("[data-testid='service-health-next-schedule']"), Is.Null);
    }

    [Test]
    public void ServiceHealthStrip_Collapsed_KeepsTheNextScheduleInTheHeader()
    {
        var report = HealthyReport();

        var cut = Render<ServiceHealthStrip>(p => p
            .Add(c => c.Report, report)
            .Add(c => c.NextSchedule, WeeklyReconciliation(report))
            .Add(c => c.Collapsed, true));

        Assert.That(cut.Find(".jim-service-health-header").TextContent, Does.Contain("next Schedule"),
            "collapsing hides the cards, so the header carries the next Schedule instead");
    }

    [Test]
    public void ServiceHealthStrip_Expanded_LeavesTheNextScheduleToTheCard()
    {
        var report = HealthyReport();

        var cut = Render<ServiceHealthStrip>(p => p.Add(c => c.Report, report).Add(c => c.NextSchedule, WeeklyReconciliation(report)));

        Assert.That(cut.Find(".jim-service-health-header").TextContent, Does.Not.Contain("next Schedule"));
    }

    [Test]
    public void ServiceHealthStrip_LiveUpdatesIndicator_FollowsTheRelay()
    {
        var cut = RenderStrip(HealthyReport());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(LiveIndicator(cut).TextContent.Trim(), Is.EqualTo("Updated live"));
            Assert.That(LiveIndicator(cut).QuerySelector(".jim-status-dot")!.ClassList, Does.Contain("jim-status-dot--ok"));
        }

        _notifications.IsRealTimeAvailable = false;
        _notifications.RaiseRealTimeAvailabilityChanged(false);

        cut.WaitForAssertion(() =>
        {
            Assert.That(LiveIndicator(cut).TextContent.Trim(), Is.EqualTo("Reconnecting live updates"));
            Assert.That(LiveIndicator(cut).QuerySelector(".jim-status-dot")!.ClassList, Does.Contain("jim-status-dot--warn"));
        });
    }

    /// <summary>
    /// A relay the test drives by hand. Availability is settable so the indicator can be shown both ways.
    /// </summary>
    private sealed class FakeUiNotificationService : IUiNotificationService
    {
        public event Action<WorkerTaskChangeNotification>? WorkerTaskChanged;

        // Declared by the interface; these tests never raise it, so the accessors do nothing.
        public event Action? SynchronisationStateChanged { add { } remove { } }

        public event Action<Guid>? ActivityProgressChanged;

        public event Action<bool>? RealTimeAvailabilityChanged;

        public bool IsRealTimeAvailable { get; set; } = true;

        public void RaiseRealTimeAvailabilityChanged(bool available) => RealTimeAvailabilityChanged?.Invoke(available);

        // Declared by the interface; referenced here so the compiler does not warn about events never raised.
        public void RaiseOthers()
        {
            WorkerTaskChanged?.Invoke(null!);
            ActivityProgressChanged?.Invoke(Guid.Empty);
        }
    }
}
