// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Bunit;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Search;
using JIM.Models.Search.DTOs;
using JIM.Models.Utility;
using JIM.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// Which links the navigation menu shows for the built-in Predefined Searches (#3350): Workloads only where JIM could
/// create the type, and the deprecated Service Principals search only while it still finds something.
/// </summary>
[TestFixture]
public class NavMenuTests : JimComponentTestContext
{
    private const string WorkloadsHref = "/t/workloads";
    private const string ServicePrincipalsHref = "/t/users/s/service-principals";

    private List<PredefinedSearchHeader> _headers = null!;
    private List<MetaverseObjectHeader> _servicePrincipals = null!;
    private Mock<IMetaverseRepository> _metaverse = null!;

    protected override void ConfigureAdditionalServices()
    {
        var repository = new Mock<IRepository>();
        var search = new Mock<ISearchRepository>();
        _metaverse = new Mock<IMetaverseRepository>();
        repository.Setup(r => r.Search).Returns(search.Object);
        repository.Setup(r => r.Metaverse).Returns(_metaverse.Object);
        search.Setup(r => r.GetPredefinedSearchHeadersAsync()).ReturnsAsync(() => _headers);
        search.Setup(r => r.GetPredefinedSearchAsync(PredefinedSearch.ServicePrincipalsUri))
            .ReturnsAsync(() => new PredefinedSearch { Name = "Service Principals", Uri = PredefinedSearch.ServicePrincipalsUri, BuiltIn = true, MetaverseObjectType = new MetaverseObjectType { Id = 1, Name = "User" } });
        _metaverse.Setup(r => r.GetMetaverseObjectHeadersRangeAsync(It.IsAny<PredefinedSearch>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<int?>(), It.IsAny<bool>()))
            .ReturnsAsync(() => new RangeResultSet<MetaverseObjectHeader> { Results = _servicePrincipals });

        Services.AddSingleton<IJimApplicationFactory>(new FakeJimApplicationFactory(repository.Object));
        AddAuthorization().SetAuthorized("Ada Lovelace").SetRoles("User");
    }

    [SetUp]
    public void SetUp()
    {
        _metaverse.Invocations.Clear();
        _headers =
        [
            Header("users"), Header("groups"), Header("people"), Header("security-groups"), Header("distribution-groups"),
            Header(PredefinedSearch.ServicePrincipalsUri), Header(PredefinedSearch.WorkloadsUri)
        ];
        _servicePrincipals = [];
    }

    [Test]
    public void Workloads_SearchEnabled_IsATopLevelLink()
    {
        var cut = RenderMenu();

        Assert.That(cut.FindAll($"a[href='{WorkloadsHref}']"), Has.Count.EqualTo(1));
    }

    [Test]
    public void Workloads_SearchAbsentOrDisabled_IsNotLinked([Values] bool absent)
    {
        // Absent is the deployment whose own Object Type holds the name: there is no built-in type to list.
        var header = _headers.Single(h => h.Uri == PredefinedSearch.WorkloadsUri);
        if (absent)
            _headers.Remove(header);
        else
            header.IsEnabled = false;

        var cut = RenderMenu();

        Assert.That(cut.FindAll($"a[href='{WorkloadsHref}']"), Is.Empty);
    }

    [Test]
    public void ServicePrincipals_SearchFindsNothing_IsNotLinked()
    {
        var cut = RenderMenu();

        Assert.That(cut.FindAll($"a[href='{ServicePrincipalsHref}']"), Is.Empty);
    }

    [Test]
    public void ServicePrincipals_SearchFindsObjects_IsLinkedAndMarkedDeprecated()
    {
        _servicePrincipals = [new MetaverseObjectHeader { Id = Guid.NewGuid() }];

        var cut = RenderMenu();

        cut.WaitForAssertion(() => Assert.That(cut.FindAll($"a[href='{ServicePrincipalsHref}']"), Has.Count.EqualTo(1)));
        Assert.That(cut.Find($"a[href='{ServicePrincipalsHref}']").QuerySelectorAll("[data-testid='jim-nav-deprecated']"), Has.Length.EqualTo(1));
    }

    [Test]
    public void ServicePrincipals_SearchDisabled_IsNotLinkedAndNotQueried()
    {
        _servicePrincipals = [new MetaverseObjectHeader { Id = Guid.NewGuid() }];
        _headers.Single(h => h.Uri == PredefinedSearch.ServicePrincipalsUri).IsEnabled = false;

        var cut = RenderMenu();

        Assert.That(cut.FindAll($"a[href='{ServicePrincipalsHref}']"), Is.Empty);
        Assert.That(_metaverse.Invocations.Count(i => i.Method.Name == nameof(IMetaverseRepository.GetMetaverseObjectHeadersRangeAsync)), Is.Zero);
    }

    private IRenderedComponent<NavMenu> RenderMenu()
    {
        var cut = Render<NavMenu>(p => p.Add(m => m.DrawerOpen, true));
        cut.WaitForElement("a[href='/t/users']");
        return cut;
    }

    private static PredefinedSearchHeader Header(string uri) => new() { Uri = uri, Name = uri, BuiltIn = true, IsEnabled = true };

    private sealed class FakeJimApplicationFactory(IRepository repository) : IJimApplicationFactory
    {
        public JimApplication Create() => new(repository);
    }
}
