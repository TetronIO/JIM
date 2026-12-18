// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Expressions;
using JIM.Application.Interfaces;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Models.Tasking;
using JIM.Web.Controllers.Api;
using JIM.Web.Models.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;

namespace JIM.Web.Api.Tests;

/// <summary>
/// The REST surface for previewing a Synchronisation Rule's deletion and for recording the preview behind the deletion.
/// A deletion may only cite a preview of deleting that same rule with the same option, because the two options do
/// different things to the values the rule contributed.
/// </summary>
[TestFixture]
public class SynchronisationControllerSyncRuleDeletionPreviewTests
{
    private const int SyncRuleId = 11;
    private const int OtherSyncRuleId = 12;

    private Mock<IRepository> _repository = null!;
    private Mock<IConnectedSystemRepository> _connectedSystemRepo = null!;
    private Mock<IMetaverseRepository> _metaverseRepo = null!;
    private Mock<IActivityRepository> _activityRepo = null!;
    private Mock<IApiKeyRepository> _apiKeyRepo = null!;
    private Mock<IConfigurationChangePreviewRepository> _previewRepo = null!;
    private Mock<ITaskingRepository> _taskingRepo = null!;
    private Mock<ISyncRepository> _syncRepo = null!;
    private JimApplication _application = null!;
    private SynchronisationController _controller = null!;
    private List<WorkerTask> _queuedWorkerTasks = null!;
    private SyncRule _syncRule = null!;
    private readonly Dictionary<Guid, Activity> _activities = [];
    private readonly Dictionary<Guid, ConfigurationChangePreview> _previews = [];

    [SetUp]
    public void SetUp()
    {
        _repository = new Mock<IRepository>();
        _connectedSystemRepo = new Mock<IConnectedSystemRepository>();
        _metaverseRepo = new Mock<IMetaverseRepository>();
        _activityRepo = new Mock<IActivityRepository>();
        _apiKeyRepo = new Mock<IApiKeyRepository>();
        _previewRepo = new Mock<IConfigurationChangePreviewRepository>();
        _taskingRepo = new Mock<ITaskingRepository>();
        _syncRepo = new Mock<ISyncRepository>();

        _repository.Setup(r => r.ConnectedSystems).Returns(_connectedSystemRepo.Object);
        _repository.Setup(r => r.Metaverse).Returns(_metaverseRepo.Object);
        _repository.Setup(r => r.Activity).Returns(_activityRepo.Object);
        _repository.Setup(r => r.ApiKeys).Returns(_apiKeyRepo.Object);
        _repository.Setup(r => r.ConfigurationChangePreviews).Returns(_previewRepo.Object);
        _repository.Setup(r => r.Tasking).Returns(_taskingRepo.Object);
        _repository.Setup(r => r.ServiceSettings).Returns(new Mock<IServiceSettingsRepository>().Object);

        _queuedWorkerTasks = [];
        _activities.Clear();
        _previews.Clear();

        _activityRepo.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(a =>
            {
                if (a.Id == Guid.Empty)
                    a.Id = Guid.NewGuid();
                _activities[a.Id] = a;
            })
            .Returns(Task.CompletedTask);
        _activityRepo.Setup(r => r.UpdateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);
        _activityRepo.Setup(r => r.GetPreviewStalenessSinceAsync(It.IsAny<DateTime>())).ReturnsAsync(new ConfigurationChangePreviewStaleness(null, null));
        _activityRepo.Setup(r => r.GetActivityAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid id) => _activities.GetValueOrDefault(id));
        _previewRepo.Setup(r => r.CreatePreviewAsync(It.IsAny<ConfigurationChangePreview>()))
            .Callback<ConfigurationChangePreview>(p => _previews[p.ActivityId] = p)
            .Returns(Task.CompletedTask);
        _previewRepo.Setup(r => r.UpdatePreviewAsync(It.IsAny<ConfigurationChangePreview>())).Returns(Task.CompletedTask);
        _previewRepo.Setup(r => r.GetPreviewAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid id) => _previews.GetValueOrDefault(id));
        _taskingRepo.Setup(r => r.CreateWorkerTaskAsync(It.IsAny<WorkerTask>()))
            .Callback<WorkerTask>(t => _queuedWorkerTasks.Add(t))
            .Returns(Task.CompletedTask);

        _syncRule = new SyncRule { Id = SyncRuleId, Name = "HR Import Rule", ConnectedSystemId = 7, Direction = SyncRuleDirection.Import };
        _connectedSystemRepo.Setup(r => r.GetSyncRuleAsync(SyncRuleId)).ReturnsAsync(() => _syncRule);
        _connectedSystemRepo.Setup(r => r.GetImportSyncRulesForMetaverseObjectTypeAsync(It.IsAny<int>())).ReturnsAsync(() => []);
        _metaverseRepo.Setup(r => r.GetContributedValuesSummaryAsync(SyncRuleId, null)).ReturnsAsync(new ContributedValuesSummary());
        _taskingRepo.Setup(r => r.GetSyncRuleIdsWithQueuedDeletionAsync(It.IsAny<IReadOnlyCollection<int>>())).ReturnsAsync(new HashSet<int>());
        _syncRepo.Setup(r => r.GetAllSyncRulesAsync(It.IsAny<bool>())).ReturnsAsync(new List<SyncRule>());
        _syncRepo.Setup(r => r.GetSyncRulesAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>())).ReturnsAsync(new List<SyncRule>());
        _syncRepo.Setup(r => r.GetUpdatePendingExportsWithQueuedChangesPossiblyWithoutAuthorityAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<int>>()))
            .ReturnsAsync(new List<PendingExport>());
        _syncRepo.Setup(r => r.GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync(SyncRuleId)).ReturnsAsync([]);

        _application = new JimApplication(_repository.Object, syncRepository: _syncRepo.Object);
        _controller = new SynchronisationController(new Mock<ILogger<SynchronisationController>>().Object, _application,
            new DynamicExpressoEvaluator(), new Mock<ICredentialProtectionService>().Object);

        var apiKeyId = Guid.NewGuid();
        _apiKeyRepo.Setup(r => r.GetByIdAsync(apiKeyId)).ReturnsAsync(new JIM.Models.Security.ApiKey
        {
            Id = apiKeyId,
            Name = "TestApiKey",
            KeyHash = "test-hash",
            KeyPrefix = "test",
            IsEnabled = true,
            Created = DateTime.UtcNow
        });

        var identity = new ClaimsIdentity(
        [
            new Claim("auth_method", "api_key"),
            new Claim(ClaimTypes.NameIdentifier, apiKeyId.ToString()),
            new Claim(ClaimTypes.Name, "TestApiKey")
        ], "ApiKey");

        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
        };
    }

    [TearDown]
    public void TearDown() => _application?.Dispose();

    // -----------------------------------------------------------------------------------------------------------------
    // Starting the preview
    // -----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task StartSyncRuleDeletionPreview_UnknownSyncRule_ReturnsNotFoundAsync()
    {
        var result = await _controller.StartSyncRuleDeletionPreviewAsync(99, null);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task StartSyncRuleDeletionPreview_NoBody_StartsARecallPreviewOfThatRuleAsync()
    {
        var result = await _controller.StartSyncRuleDeletionPreviewAsync(SyncRuleId, null);

        Assert.That(result, Is.InstanceOf<AcceptedAtRouteResult>());
        Assert.That(((AcceptedAtRouteResult)result).RouteName, Is.EqualTo("GetConfigurationChangePreview"));
        var queued = _queuedWorkerTasks.OfType<ConfigurationChangePreviewWorkerTask>().Single();
        var activity = _activities.Values.Single(a => a.TargetOperationType == ActivityTargetOperationType.Preview);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(queued.Surface, Is.EqualTo(ConfigurationChangePreviewSurface.SynchronisationRuleDeletion));
            Assert.That(queued.TargetId, Is.EqualTo(SyncRuleId));
            Assert.That(activity.SyncRuleId, Is.EqualTo(SyncRuleId),
                "the preview is found from the rule it previewed, which is how a deletion is checked against it");
            Assert.That(activity.InitiatedByType, Is.EqualTo(ActivityInitiatorType.ApiKey));
            Assert.That(PreviewedKeepOption(), Is.False, "Recall is the default, as it is for the deletion");
        }
    }

    [Test]
    public async Task StartSyncRuleDeletionPreview_KeepContributedValues_ProposesKeepAsync()
    {
        await _controller.StartSyncRuleDeletionPreviewAsync(SyncRuleId, new StartSyncRuleDeletionPreviewRequest { KeepContributedValues = true });

        Assert.That(PreviewedKeepOption(), Is.True);
    }

    [Test]
    public async Task StartSyncRuleDeletionPreview_EveryRowRequested_IsHonouredAsync()
    {
        await _controller.StartSyncRuleDeletionPreviewAsync(SyncRuleId,
            new StartSyncRuleDeletionPreviewRequest { DeltaPersistence = ConfigurationChangePreviewDeltaPersistence.Full });

        Assert.That(_previews.Values.Single().RequestedDeltaPersistence, Is.EqualTo(ConfigurationChangePreviewDeltaPersistence.Full));
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Citing it on the deletion
    // -----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task DeleteSyncRule_CitingItsOwnPreviewWithTheSameOption_RecordsItAsync()
    {
        var previewActivityId = SeedPreview(ConfigurationChangePreviewSurface.SynchronisationRuleDeletion, SyncRuleId, keepContributedValues: true);

        var result = await _controller.DeleteSyncRuleAsync(SyncRuleId, keepContributedValues: true, previewActivityId: previewActivityId);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        Assert.That(_activities.Values.Single(a => a.TargetOperationType == ActivityTargetOperationType.Delete).PreviewActivityId,
            Is.EqualTo(previewActivityId));
    }

    [Test]
    public async Task DeleteSyncRule_CitingAnotherRulesPreview_IsRefusedAndDeletesNothingAsync()
    {
        var previewActivityId = SeedPreview(ConfigurationChangePreviewSurface.SynchronisationRuleDeletion, OtherSyncRuleId, keepContributedValues: true);

        var result = await _controller.DeleteSyncRuleAsync(SyncRuleId, keepContributedValues: true, previewActivityId: previewActivityId);

        AssertRefused(result);
    }

    [Test]
    public async Task DeleteSyncRule_CitingAPreviewOfADifferentChange_IsRefusedAndDeletesNothingAsync()
    {
        var previewActivityId = SeedPreview(ConfigurationChangePreviewSurface.SynchronisationRuleBehaviour, SyncRuleId, keepContributedValues: true);

        var result = await _controller.DeleteSyncRuleAsync(SyncRuleId, keepContributedValues: true, previewActivityId: previewActivityId);

        AssertRefused(result);
    }

    [Test]
    public async Task DeleteSyncRule_CitingAPreviewOfTheOtherOption_IsRefusedAndDeletesNothingAsync()
    {
        var previewActivityId = SeedPreview(ConfigurationChangePreviewSurface.SynchronisationRuleDeletion, SyncRuleId, keepContributedValues: false);

        var result = await _controller.DeleteSyncRuleAsync(SyncRuleId, keepContributedValues: true, previewActivityId: previewActivityId);

        AssertRefused(result);
    }

    [Test]
    public async Task DeleteSyncRule_CitingNoSuchPreview_IsRefusedAndDeletesNothingAsync()
    {
        var result = await _controller.DeleteSyncRuleAsync(SyncRuleId, previewActivityId: Guid.NewGuid());

        AssertRefused(result);
    }

    [Test]
    public async Task DeleteSyncRule_CitingAnOutOfDatePreview_WarnsInTheOkResponseAsync()
    {
        var previewActivityId = SeedPreview(ConfigurationChangePreviewSurface.SynchronisationRuleDeletion, SyncRuleId, keepContributedValues: true);
        MakeEveryPreviewStale();

        var result = await _controller.DeleteSyncRuleAsync(SyncRuleId, keepContributedValues: true, previewActivityId: previewActivityId);

        var body = (SyncRuleDeletionResponse)((OkObjectResult)result).Value!;
        Assert.That(body.Warnings, Has.Count.EqualTo(1));
        Assert.That(body.Warnings[0], Does.Contain("out of date"));
    }

    [Test]
    public async Task DeleteSyncRule_CitingACurrentPreview_ReturnsNoWarningsAsync()
    {
        var previewActivityId = SeedPreview(ConfigurationChangePreviewSurface.SynchronisationRuleDeletion, SyncRuleId, keepContributedValues: true);

        var result = await _controller.DeleteSyncRuleAsync(SyncRuleId, keepContributedValues: true, previewActivityId: previewActivityId);

        var body = (SyncRuleDeletionResponse)((OkObjectResult)result).Value!;
        Assert.That(body.Warnings, Is.Not.Null.And.Empty, "always present, so a script can test it without a null check");
    }

    [Test]
    public async Task DeleteSyncRule_RecallQueuedCitingAnOutOfDatePreview_WarnsInTheAcceptedResponseAsync()
    {
        _metaverseRepo.Setup(r => r.GetContributedValuesSummaryAsync(SyncRuleId, null))
            .ReturnsAsync(new ContributedValuesSummary
            {
                Attributes = [new ContributedValuesAttributeSummary { AttributeId = 5, AttributeName = "displayName", ValueCount = 3, ObjectCount = 2 }],
                TotalObjects = 2
            });
        var previewActivityId = SeedPreview(ConfigurationChangePreviewSurface.SynchronisationRuleDeletion, SyncRuleId, keepContributedValues: false);
        MakeEveryPreviewStale();

        var result = await _controller.DeleteSyncRuleAsync(SyncRuleId, previewActivityId: previewActivityId);

        Assert.That(result, Is.InstanceOf<AcceptedAtRouteResult>());
        var body = (SyncRuleDeletionQueuedResponse)((AcceptedAtRouteResult)result).Value!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_queuedWorkerTasks.OfType<DeleteSyncRuleWorkerTask>().Single().PreviewActivityId, Is.EqualTo(previewActivityId));
            Assert.That(body.Warnings, Has.Count.EqualTo(1));
        }
    }

    private bool PreviewedKeepOption()
    {
        var preview = _previews.Values.Single();
        return System.Text.Json.JsonSerializer.Deserialize<SyncRuleDeletionProposal>(preview.ProposedConfigurationSnapshot!)!.KeepContributedValues;
    }

    private void MakeEveryPreviewStale() =>
        _activityRepo.Setup(r => r.GetPreviewStalenessSinceAsync(It.IsAny<DateTime>()))
            .ReturnsAsync(new ConfigurationChangePreviewStaleness(
                new PreviewOvertakingActivity(Guid.NewGuid(), DateTime.UtcNow, ActivityTargetType.ConnectedSystem, ActivityTargetOperationType.Execute, "HR Import", null, null),
                null));

    private void AssertRefused(IActionResult result)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
            Assert.That(_queuedWorkerTasks, Is.Empty, "a refused citation must not let the deletion through");
            _connectedSystemRepo.Verify(r => r.DeleteSyncRuleAsync(It.IsAny<SyncRule>()), Times.Never);
            _connectedSystemRepo.Verify(r => r.UpdateSyncRuleAsync(It.IsAny<SyncRule>()), Times.Never, "nor disable the rule");
        }
    }

    private Guid SeedPreview(ConfigurationChangePreviewSurface surface, int syncRuleId, bool keepContributedValues)
    {
        var activity = new Activity
        {
            Id = Guid.CreateVersion7(),
            TargetType = ActivityTargetType.SynchronisationRule,
            TargetOperationType = ActivityTargetOperationType.Preview,
            SyncRuleId = syncRuleId
        };
        _activities[activity.Id] = activity;
        _previews[activity.Id] = new ConfigurationChangePreview
        {
            ActivityId = activity.Id,
            Surface = surface,
            ProposedConfigurationSnapshot = System.Text.Json.JsonSerializer.Serialize(new SyncRuleDeletionProposal(keepContributedValues))
        };
        return activity.Id;
    }
}
