// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Bunit;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Web.Pages.Admin.Components;
using JIM.Web.Services;
using JIM.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The Synchronisation Rule Danger Zone's deletion impact preview (#3282): where an administrator previews what deleting the
/// rule would do, and where they find that preview again. The preview runs on long after the page is left, so reattaching to
/// it on return is the behaviour that matters most. The shared preview panel is stubbed: what this fixture asserts is which
/// preview, of which option, the section starts and hands it.
/// </summary>
[TestFixture]
public class SyncRuleDeletionImpactTests : JimComponentTestContext
{
    private const int SyncRuleId = 7;
    private const string PreviewButtonMarker = "jim-preview-sync-rule-deletion-impact";
    private const string PanelStubMarker = "jim-sync-rule-deletion-panel-stub";
    private const string StaleMarker = "jim-sync-rule-deletion-impact-stale";

    private Mock<IConfigurationChangePreviewRepository> _mockPreviewRepo = null!;
    private Mock<IActivityRepository> _mockActivityRepo = null!;
    private Mock<IConfigurationChangePreviewStarter> _mockStarter = null!;
    private JimApplication _jim = null!;
    private ConfigurationChangePreview? _latestPreview;
    private ConfigurationChangePreviewStaleness _staleness = new(null, null);

    protected override void ConfigureAdditionalServices()
    {
        var mockRepository = new Mock<IRepository>();
        _mockPreviewRepo = new Mock<IConfigurationChangePreviewRepository>();
        _mockActivityRepo = new Mock<IActivityRepository>();
        var mockMetaverseRepo = new Mock<IMetaverseRepository>();
        mockRepository.Setup(r => r.ConfigurationChangePreviews).Returns(_mockPreviewRepo.Object);
        mockRepository.Setup(r => r.Activity).Returns(_mockActivityRepo.Object);
        mockRepository.Setup(r => r.Metaverse).Returns(mockMetaverseRepo.Object);

        _mockPreviewRepo
            .Setup(r => r.GetLatestSyncRulePreviewAsync(ConfigurationChangePreviewSurface.SynchronisationRuleDeletion, SyncRuleId))
            .ReturnsAsync(() => _latestPreview);
        _mockActivityRepo
            .Setup(r => r.GetActivityAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid id) => _latestPreview?.ActivityId == id ? _latestPreview.Activity : null);
        _mockActivityRepo
            .Setup(r => r.GetPreviewStalenessSinceAsync(It.IsAny<DateTime>()))
            .ReturnsAsync(() => _staleness);

        var administratorId = Guid.NewGuid();
        AddAuthorization().SetAuthorized("Ada Lovelace").SetClaims(new Claim(Constants.BuiltInClaims.MetaverseObjectId, administratorId.ToString()));
        mockMetaverseRepo.Setup(r => r.GetMetaverseObjectAsync(administratorId)).ReturnsAsync(new MetaverseObject { Id = administratorId });

        _mockStarter = new Mock<IConfigurationChangePreviewStarter>();
        Services.AddSingleton(_mockStarter.Object);

        _jim = new JimApplication(mockRepository.Object);
        Services.AddSingleton<IJimApplicationFactory>(new FakeJimApplicationFactory(_jim));
    }

    [SetUp]
    public void SetUp()
    {
        ComponentFactories.AddStub<ConfigurationChangePreviewPanel>(panel =>
            $"<div data-testid=\"{PanelStubMarker}\" data-activity-id=\"{panel.Get(p => p.ActivityId)}\"></div>");
    }

    [TearDown]
    public void TearDown()
    {
        _jim?.Dispose();
        _latestPreview = null;
        _staleness = new ConfigurationChangePreviewStaleness(null, null);
    }

    [Test]
    public void Section_NeverPreviewed_OffersAPreviewAndShowsNoPanel()
    {
        var cut = RenderSection();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.FindAll($"[data-testid='{PreviewButtonMarker}']"), Has.Count.EqualTo(1));
            Assert.That(cut.FindAll($"[data-testid='{PanelStubMarker}']"), Is.Empty);
        }
    }

    [Test]
    public void Section_APreviewExists_ReattachesToIt()
    {
        _latestPreview = Preview(keep: false, ActivityStatus.InProgress, ConfigurationChangePreviewStageStatus.InProgress);

        var cut = RenderSection();

        Assert.That(PanelActivityId(cut), Is.EqualTo(_latestPreview.ActivityId.ToString()));
    }

    [Test]
    public async Task Section_PreviewImpact_StartsARecallPreviewOfThisRuleAndShowsItAsync()
    {
        var started = Guid.CreateVersion7();
        ConfigurationChangePreviewRequest? request = null;
        _mockStarter.Setup(s => s.StartAsync(It.IsAny<ConfigurationChangePreviewRequest>()))
            .Callback<ConfigurationChangePreviewRequest>(r => request = r)
            .ReturnsAsync(started);
        var cut = RenderSection();

        await cut.Find($"[data-testid='{PreviewButtonMarker}']").ClickAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request?.Surface, Is.EqualTo(ConfigurationChangePreviewSurface.SynchronisationRuleDeletion));
            Assert.That(request?.TargetId, Is.EqualTo(SyncRuleId));
            Assert.That(request?.ProposedConfiguration, Is.EqualTo(new SyncRuleDeletionProposal(KeepContributedValues: false)),
                "recall is the default option of a deletion");
            Assert.That(PanelActivityId(cut), Is.EqualTo(started.ToString()));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task StartPreviewAsync_AskedForAnOption_PreviewsThatOptionAsync(bool keep)
    {
        var started = Guid.CreateVersion7();
        ConfigurationChangePreviewRequest? request = null;
        _mockStarter.Setup(s => s.StartAsync(It.IsAny<ConfigurationChangePreviewRequest>()))
            .Callback<ConfigurationChangePreviewRequest>(r => request = r)
            .ReturnsAsync(started);
        var cut = RenderSection();

        await cut.InvokeAsync(() => cut.Instance.StartPreviewAsync(keep));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request?.ProposedConfiguration, Is.EqualTo(new SyncRuleDeletionProposal(keep)));
            Assert.That(PanelActivityId(cut), Is.EqualTo(started.ToString()));
        }
    }

    [Test]
    public async Task Section_RunAgainWithAKeepPreviewOnShow_PreviewsKeepAgainAsync()
    {
        _latestPreview = Preview(keep: true);
        ConfigurationChangePreviewRequest? request = null;
        _mockStarter.Setup(s => s.StartAsync(It.IsAny<ConfigurationChangePreviewRequest>()))
            .Callback<ConfigurationChangePreviewRequest>(r => request = r)
            .ReturnsAsync(Guid.CreateVersion7());
        var cut = RenderSection();

        await cut.Find($"[data-testid='{PreviewButtonMarker}']").ClickAsync();

        Assert.That(request?.ProposedConfiguration, Is.EqualTo(new SyncRuleDeletionProposal(KeepContributedValues: true)),
            "running again re-asks the question on show, not a different one");
    }

    [Test]
    public async Task Section_SizeQuestionDeclined_ShowsNoPanelAsync()
    {
        _mockStarter.Setup(s => s.StartAsync(It.IsAny<ConfigurationChangePreviewRequest>())).ReturnsAsync((Guid?)null);
        var cut = RenderSection();

        await cut.Find($"[data-testid='{PreviewButtonMarker}']").ClickAsync();

        Assert.That(cut.FindAll($"[data-testid='{PanelStubMarker}']"), Is.Empty);
    }

    [Test]
    public void Section_RunningPreview_CannotBeStartedAgain()
    {
        _latestPreview = Preview(keep: false, ActivityStatus.InProgress, ConfigurationChangePreviewStageStatus.InProgress);

        var cut = RenderSection();

        Assert.That(cut.Find($"[data-testid='{PreviewButtonMarker}']").HasAttribute("disabled"), Is.True,
            "a second run beside the first would cost a full evaluation for the same answer");
    }

    [Test]
    public void Section_FinishedPreviewOvertakenByAConfigurationChange_SaysSo()
    {
        _latestPreview = Preview(keep: false);
        _staleness = new ConfigurationChangePreviewStaleness(null, new PreviewOvertakingActivity(Guid.NewGuid(), DateTime.UtcNow.AddMinutes(-2), ActivityTargetType.SynchronisationRule, ActivityTargetOperationType.Update, "HR Users", null));

        var cut = RenderSection();

        Assert.That(cut.FindAll($"[data-testid='{StaleMarker}']"), Has.Count.EqualTo(1));
    }

    [Test]
    public void Section_FinishedPreviewNothingSince_SaysNothingAboutStaleness()
    {
        _latestPreview = Preview(keep: false);

        var cut = RenderSection();

        Assert.That(cut.FindAll($"[data-testid='{StaleMarker}']"), Is.Empty);
    }

    [Test]
    public async Task ShowLatestAsync_PreviewStartedElsewhere_AttachesToItAsync()
    {
        var cut = RenderSection();
        Assert.That(cut.FindAll($"[data-testid='{PanelStubMarker}']"), Is.Empty);
        _latestPreview = Preview(keep: false, ActivityStatus.InProgress, ConfigurationChangePreviewStageStatus.InProgress);

        await cut.InvokeAsync(() => cut.Instance.ShowLatestAsync());

        Assert.That(PanelActivityId(cut), Is.EqualTo(_latestPreview.ActivityId.ToString()));
    }

    private IRenderedComponent<SyncRuleDeletionImpact> RenderSection() =>
        Render<SyncRuleDeletionImpact>(p => p.Add(t => t.SyncRule, new SyncRule { Id = SyncRuleId, Name = "HR Inbound Users" }));

    private static string? PanelActivityId(IRenderedComponent<SyncRuleDeletionImpact> cut) =>
        cut.WaitForElement($"[data-testid='{PanelStubMarker}']").GetAttribute("data-activity-id");

    private static ConfigurationChangePreview Preview(bool keep,
        ActivityStatus activityStatus = ActivityStatus.Complete,
        ConfigurationChangePreviewStageStatus stageStatus = ConfigurationChangePreviewStageStatus.Complete)
    {
        var activityId = Guid.CreateVersion7();
        return new ConfigurationChangePreview
        {
            ActivityId = activityId,
            Activity = new Activity { Id = activityId, Created = DateTime.UtcNow.AddMinutes(-4), Status = activityStatus, TargetType = ActivityTargetType.SynchronisationRule },
            Surface = ConfigurationChangePreviewSurface.SynchronisationRuleDeletion,
            ProposedConfigurationSnapshot = JsonSerializer.Serialize(new SyncRuleDeletionProposal(keep)),
            ValidationStatus = ConfigurationChangePreviewStageStatus.Complete,
            ImpactCountsStatus = stageStatus,
            SummaryStatus = stageStatus,
            DeltasStatus = stageStatus,
            ImpactCounts = JsonSerializer.Serialize(new System.Collections.Generic.List<PreviewImpactCount>())
        };
    }

    private sealed class FakeJimApplicationFactory(JimApplication jimApplication) : IJimApplicationFactory
    {
        public JimApplication Create() => jimApplication;
    }
}
