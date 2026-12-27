// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Bunit;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Core;
using JIM.Models.Search;
using JIM.Models.Search.DTOs;
using JIM.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// Which links the navigation menu shows for the built-in Predefined Searches (#3350): Workloads only where JIM could
/// create the type.
/// </summary>
[TestFixture]
public class NavMenuTests : JimComponentTestContext
{
    private const string WorkloadsHref = "/t/workloads";

    private List<PredefinedSearchHeader> _headers = null!;

    protected override void ConfigureAdditionalServices()
    {
        var repository = new Mock<IRepository>();
        var search = new Mock<ISearchRepository>();
        var metaverse = new Mock<IMetaverseRepository>();
        repository.Setup(r => r.Search).Returns(search.Object);
        repository.Setup(r => r.Metaverse).Returns(metaverse.Object);
        search.Setup(r => r.GetPredefinedSearchHeadersAsync()).ReturnsAsync(() => _headers);

        Services.AddSingleton<IJimApplicationFactory>(new FakeJimApplicationFactory(repository.Object));
        AddAuthorization().SetAuthorized("Ada Lovelace").SetRoles("User");
    }

    [SetUp]
    public void SetUp()
    {
        _headers =
        [
            Header("users"), Header("groups"), Header("people"), Header("security-groups"), Header("distribution-groups"),
            Header(PredefinedSearch.WorkloadsUri)
        ];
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
    public void Workloads_IsListedBetweenUsersAndGroups()
    {
        var cut = RenderMenu();

        var links = cut.FindAll("a[href]").Select(a => a.GetAttribute("href")).Where(h => h is "/t/users" or WorkloadsHref or "/t/groups");
        Assert.That(links, Is.EqualTo(new[] { "/t/users", WorkloadsHref, "/t/groups" }));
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
