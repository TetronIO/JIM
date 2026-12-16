// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using Bunit;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Enums;
using JIM.Models.Staging.DTOs;
using JIM.TestSupport;
using JIM.Web.Pages;
using JIM.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The execution item page's "For information" statement that an export is awaiting confirmation (#3210) links an
/// administrator to the page of the Connector that declares how long such an export is held (#3217).
/// </summary>
/// <remarks>
/// A page-level test, the sanctioned exception in <c>test/CLAUDE.md</c> for this page: which Connector the link names
/// comes from the page's own load of the run's Connected System, and whether it shows from the viewer's role, so the
/// wiring is only observable by rendering the page. When the link is offered at all is covered without a page by
/// <see cref="ConnectorExportSettlingDisplayTests"/>.
/// </remarks>
[TestFixture]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class ExecutionItemPageExportSettlingLinkTests : JimComponentTestContext
{
    private const string LinkSelector = "[data-testid='jim-export-settling-connector-link']";
    private const int ConnectedSystemId = 4;
    private const int ConnectorDefinitionId = 6;
    private static readonly Guid ItemId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000003217");
    private static readonly Guid RunActivityId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000003217");

    private Bunit.TestDoubles.BunitAuthorizationContext _authorisation = null!;

    protected override void ConfigureAdditionalServices()
    {
        Services.AddSingleton<IUserPreferenceService>(new FakeUserPreferenceService());
        _authorisation = AddAuthorization();
        _authorisation.SetAuthorized("Ada Lovelace").SetRoles("User", "Administrator");
    }

    [SetUp]
    public void SetUp()
    {
        var item = new ActivityRunProfileExecutionItem
        {
            Id = ItemId,
            ActivityId = RunActivityId,
            ObjectChangeType = ObjectChangeType.Updated,
            InformationMessageDetail = ActivityMessage.Create(nameof(ActivityMessages.ExportAwaitingConfirmation), ActivityMessage.Plain(1), "displayName")
        };

        var activityRepository = new Mock<IActivityRepository>();
        activityRepository.Setup(r => r.GetActivityRunProfileExecutionItemDetailAsync(ItemId)).ReturnsAsync(item);
        activityRepository.Setup(r => r.GetActivityAsync(RunActivityId)).ReturnsAsync(
            new Activity
            {
                Id = RunActivityId,
                TargetType = ActivityTargetType.ConnectedSystemRunProfile,
                TargetName = "Delta Import",
                ConnectedSystemId = ConnectedSystemId
            });
        activityRepository.Setup(r => r.GetFollowUpActivitiesAsync(It.IsAny<IReadOnlyCollection<Guid>>())).ReturnsAsync([]);

        var connectedSystemRepository = new Mock<IConnectedSystemRepository>();
        connectedSystemRepository.Setup(r => r.GetConnectedSystemHeaderAsync(ConnectedSystemId)).ReturnsAsync(
            new ConnectedSystemHeader
            {
                Id = ConnectedSystemId,
                Name = "Entra ID",
                ConnectorId = ConnectorDefinitionId,
                ConnectorName = "JIM Microsoft Entra ID Connector"
            });

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.Activity).Returns(activityRepository.Object);
        repository.Setup(r => r.ConnectedSystems).Returns(connectedSystemRepository.Object);
        repository.Setup(r => r.Metaverse).Returns(new Mock<IMetaverseRepository>().Object);
        repository.Setup(r => r.ServiceSettings).Returns(new InMemoryServiceSettingsRepository());
        Services.AddSingleton<IJimApplicationFactory>(new FakeJimApplicationFactory(repository.Object));
    }

    [Test]
    public void Render_ExportAwaitingConfirmation_ForAnAdministrator_LinksToTheConnectorsPage()
    {
        var cut = Render<ActivityRunProfileExecutionItemDetail>(ps => ps.Add(p => p.Id, ItemId));

        cut.WaitForAssertion(() => Assert.That(cut.FindAll(LinkSelector), Has.Count.EqualTo(1)));
        var link = cut.Find(LinkSelector);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(link.GetAttribute("href"), Is.EqualTo($"/admin/connected-systems/connectors/{ConnectorDefinitionId}"));
            Assert.That(link.TextContent.Trim(), Is.EqualTo("See how long this Connector holds an export"));
        }
    }

    [Test]
    public void Render_ExportAwaitingConfirmation_ForSomeoneWhoIsNotAnAdministrator_StatesItWithoutTheLink()
    {
        _authorisation.SetAuthorized("Ada Lovelace").SetRoles("User");

        var cut = Render<ActivityRunProfileExecutionItemDetail>(ps => ps.Add(p => p.Id, ItemId));

        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("We exported a change, and this import does not show it yet.")));
        Assert.That(cut.FindAll(LinkSelector), Is.Empty);
    }

    private sealed class FakeJimApplicationFactory(IRepository repository) : IJimApplicationFactory
    {
        public JimApplication Create() => new(repository);
    }
}
