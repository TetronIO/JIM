// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bunit;
using JIM.Web.Models;
using JIM.Web.Services;
using JIM.Web.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The virtualised grid sizes itself against the page footer at runtime (jimVirtualList.fit) rather than
/// carrying a hand-tuned height per page; these tests pin the interop contract that makes every list end at
/// the same place: the fit is requested once the grid is in the DOM, and released when the grid goes away.
/// They also pin the StateKey reuse contract: SPA navigation between two views sharing a route template
/// reuses the component instance, and the grid must reload its data rather than keep showing the old view's rows.
/// </summary>
[TestFixture]
public class VirtualisedDataGridTests : JimComponentTestContext
{
    private FakeUserPreferenceService _preferences = null!;

    protected override void ConfigureAdditionalServices()
    {
        _preferences = new FakeUserPreferenceService();
        Services.AddSingleton<IUserPreferenceService>(_preferences);
    }

    private IRenderedComponent<VirtualisedDataGrid<string>> RenderGrid(
        Func<VirtualisedWindowRequest, CancellationToken, Task<VirtualisedWindow<string>>>? loadWindow = null,
        string stateKey = "")
        => Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, loadWindow ?? ((_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string>(), 0))))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "test-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.StateKey, stateKey));

    [Test]
    public void VirtualisedDataGrid_ToolBar_AnchorsActionsLeftAndPutsTheCountBesideTheSearch()
    {
        // The toolbar has two anchored ends and nothing in between: the page's actions sit against the left edge
        // with the density toggle, and the count sits immediately left of the search box that changes it. A count
        // in the left slot pushed the primary action into open space in the middle, where it read as leftover.
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 4)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "test-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.PluralName, "Widgets")
            .Add(c => c.ToolBarExtras, (RenderFragment)(builder => builder.AddMarkupContent(0, "<span>Create Widget</span>"))));

        cut.WaitForAssertion(() =>
        {
            var markup = cut.Markup;
            var action = markup.IndexOf("Create Widget", StringComparison.Ordinal);
            var count = markup.IndexOf("4 Widgets", StringComparison.Ordinal);
            var search = markup.IndexOf("placeholder=\"Search", StringComparison.Ordinal);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(action, Is.GreaterThan(-1), "the toolbar actions did not render");
                Assert.That(count, Is.GreaterThan(-1), "the count did not render");
                Assert.That(search, Is.GreaterThan(-1), "the search box did not render");
                Assert.That(action, Is.LessThan(count), "the page's actions must sit left of the count, against the density toggle");
                Assert.That(count, Is.LessThan(search), "the count must sit immediately left of the search box");
            }
        });
    }

    [Test]
    public void VirtualisedDataGrid_EmbeddedWithNoSearchOrExtras_RendersNoToolBarAtAll()
    {
        // An embedded grid drops the density toggle, and one with ShowSearch off has no search box either, so
        // the toolbar is left holding nothing but the count: a full-height bar across the top of the table
        // saying what the rows beneath it already say. The Operations queue puts such a grid directly under the
        // worker status bar, where the stranded row wedges itself between the bar and the table's header.
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 2)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "test-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.PluralName, "Widgets")
            .Add(c => c.Embedded, true)
            .Add(c => c.ShowSearch, false));

        cut.WaitForAssertion(() =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cut.Instance.ShowToolBar, Is.False);
                Assert.That(cut.FindComponents<MudBlazor.MudToolBar>(), Is.Empty, "an empty toolbar still occupies a row");
                Assert.That(cut.Markup, Does.Not.Contain("2 Widgets"), "the stranded count must go with the toolbar");
            }
        });
    }

    [Test]
    public void VirtualisedDataGrid_EmbeddedWithSearch_KeepsItsToolBarAndCount()
    {
        // The count earns its place beside the control that changes it. An embedded grid that can be searched
        // keeps both, which is every embedded grid in the portal bar the Operations queue's.
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 2)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "test-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.PluralName, "Widgets")
            .Add(c => c.Embedded, true));

        cut.WaitForAssertion(() =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cut.Instance.ShowToolBar, Is.True);
                Assert.That(cut.Markup, Does.Contain("2 Widgets"));
            }
        });
    }

    [Test]
    public void VirtualisedDataGrid_EmbeddedWithExtrasButNoSearch_KeepsItsToolBar()
    {
        // The toolbar goes only when it would hold nothing but the count; a page that put its own actions there
        // still needs somewhere to draw them.
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 2)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "test-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.PluralName, "Widgets")
            .Add(c => c.Embedded, true)
            .Add(c => c.ShowSearch, false)
            .Add(c => c.ToolBarExtras, (RenderFragment)(builder => builder.AddMarkupContent(0, "<span>Create Widget</span>"))));

        cut.WaitForAssertion(() =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cut.Instance.ShowToolBar, Is.True);
                Assert.That(cut.Markup, Does.Contain("Create Widget"));
            }
        });
    }

    [Test]
    public void VirtualisedDataGrid_NotEmbeddedWithNoSearch_KeepsItsToolBarForTheDensityToggle()
    {
        // A full-page grid always has the density toggle in its toolbar, so the toolbar is never empty however
        // the rest of it is configured.
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 2)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "test-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.PluralName, "Widgets")
            .Add(c => c.ShowSearch, false));

        cut.WaitForAssertion(() => Assert.That(cut.Instance.ShowToolBar, Is.True));
    }

    /// <summary>
    /// Firefox cannot lay an element out taller than about 17.9 million pixels, and past that the virtualiser misplaces
    /// the rows and the table collapses to nothing (#3446). A longer list is laid out only as far as that allows, and says so.
    /// </summary>
    [Test]
    public void VirtualisedDataGrid_MoreRowsThanABrowserCanLayOut_StopsAtTheLimitSaysSoAndStillCountsThemAll()
    {
        var cut = RenderGridOfLength(1_110_147);

        cut.WaitForState(() => cut.Instance.TotalItems != null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Instance.TotalItems, Is.EqualTo(1_110_147), "the count is of the whole list");
            Assert.That(cut.Instance.ScrollableItems, Is.EqualTo(VirtualisedDataGrid<string>.MaxScrollableRows));
            Assert.That(VirtualisedDataGrid<string>.MaxScrollableRows * 52L, Is.LessThan(17_895_698L), "the limit must hold at the taller density");
            Assert.That(cut.FindAll("[data-testid=list-limit]"), Has.Count.EqualTo(1));
        }
    }

    [Test]
    public void VirtualisedDataGrid_ListWithinTheLimit_IsLaidOutWholeAndSaysNothing()
    {
        var cut = RenderGridOfLength(VirtualisedDataGrid<string>.MaxScrollableRows);

        cut.WaitForState(() => cut.Instance.TotalItems != null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Instance.ScrollableItems, Is.EqualTo(cut.Instance.TotalItems));
            Assert.That(cut.FindAll("[data-testid=list-limit]"), Is.Empty);
        }
    }

    private IRenderedComponent<VirtualisedDataGrid<string>> RenderGridOfLength(int total) =>
        Render<VirtualisedDataGrid<string>>(p => p
            .Add(c => c.ContainerId, "long-test-grid")
            .Add(c => c.DefaultSortBy, "name")
            .Add(c => c.LoadWindow, (request, _) => Task.FromResult(new VirtualisedWindow<string>(
                Enumerable.Range(request.StartIndex, Math.Min(request.Count, total - request.StartIndex)).Select(i => $"Row {i}").ToList(),
                request.IncludeTotalCount ? total : null)))
            .Add(c => c.Columns, (RenderFragment)(_ => { })));

    [Test]
    public void VirtualisedDataGrid_RowClassFunc_IsForwardedToTheUnderlyingGrid()
    {
        // Pages need per-row classes (e.g. dimming disabled Predefined Searches) without hand-rolling their own
        // grid; the wrapper forwards the delegate rather than exposing MudDataGrid directly.
        Func<string, int, string?> rowClass = (_, _) => "jim-readonly-row";

        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string>(), 0)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "test-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.RowClassFunc, rowClass));

        cut.WaitForAssertion(() =>
            Assert.That(cut.FindComponent<MudBlazor.MudDataGrid<string>>().Instance.RowClassFunc,
                Is.SameAs(rowClass)));
    }

    [Test]
    public void VirtualisedDataGrid_OnceRendered_FitsItsHeightToTheViewport()
    {
        var cut = RenderGrid();

        cut.WaitForAssertion(() =>
        {
            var fit = JSInterop.Invocations.FirstOrDefault(i => i.Identifier == "jimVirtualList.fit");
            Assert.That(fit, Is.Not.Null, "the grid never asked JavaScript to fit its height");
            Assert.That(fit!.Arguments[0], Is.EqualTo("#test-grid .mud-table-container"));
        });
    }

    [Test]
    public void VirtualisedDataGrid_StateKeyChangedOnReusedInstance_ReloadsItsData()
    {
        // SPA navigation between two views sharing a route template (e.g. /activity and /activity/mine)
        // reuses the component instance; the changed StateKey is the only signal the view identity changed.
        // Without a reload the virtualiser keeps serving the previous view's cached rows.
        var loadCount = 0;
        var cut = RenderGrid(loadWindow: (_, _) =>
        {
            Interlocked.Increment(ref loadCount);
            return Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 1));
        }, stateKey: "/activity");

        cut.WaitForAssertion(() => Assert.That(loadCount, Is.GreaterThan(0),
            "the grid never loaded its initial window"));
        var loadsBeforeNavigation = loadCount;

        cut.Render(parameters => parameters.Add(c => c.StateKey, "/activity/mine"));

        cut.WaitForAssertion(() => Assert.That(loadCount, Is.GreaterThan(loadsBeforeNavigation),
            "a StateKey change on a reused instance must reload the grid's data; the rows on screen belong to the previous view"));
    }

    [Test]
    public void VirtualisedDataGrid_StateKeyChangedOnReusedInstance_ReturnsTheReaderToTheTop()
    {
        // The DOM survives the navigation too, so the previous view's scroll offset would otherwise be
        // inherited by the new view; the grid must scroll back to the row the (new) URL asks for.
        var cut = RenderGrid(stateKey: "/activity");
        cut.WaitForAssertion(() =>
            Assert.That(JSInterop.Invocations.Any(i => i.Identifier == "jimVirtualList.fit"), Is.True));
        var scrollsBeforeNavigation = JSInterop.Invocations.Count(i => i.Identifier == "jimVirtualList.scrollToRow");

        cut.Render(parameters => parameters.Add(c => c.StateKey, "/activity/mine"));

        cut.WaitForAssertion(() =>
            Assert.That(JSInterop.Invocations.Count(i => i.Identifier == "jimVirtualList.scrollToRow"),
                Is.GreaterThan(scrollsBeforeNavigation),
                "a StateKey change on a reused instance must restore the scroll position for the new view"));
    }

    [Test]
    public void VirtualisedDataGrid_Embedded_DropsTheDensityToggleAndKeepsItsSearchBox()
    {
        // An embedded grid is one of many on its page (a value table per attribute, one per event in a
        // timeline). Row density is one saved preference for the whole portal, so a toggle per instance is the
        // same switch drawn a dozen times; the search box is per table by nature and stays.
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 1)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "embedded-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.PluralName, "Values")
            .Add(c => c.Embedded, true));

        cut.WaitForAssertion(() =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cut.HasComponent<TableDensityToggle>(), Is.False, "an embedded grid must not repeat the density toggle");
                Assert.That(cut.HasComponent<SearchField>(), Is.True, "each embedded table still narrows itself");
                Assert.That(cut.HasComponent<TableObjectCount>(), Is.True, "the count still says how many values there are");
            }
        });
    }

    [Test]
    public void VirtualisedDataGrid_Embedded_WritesNoUrlState()
    {
        // Several embedded grids share one address bar, and which one is "first" is a rendering accident, so
        // an embedded grid keeps its search, sort and position to itself rather than writing parameters that
        // collide with its siblings and cannot be restored to the right instance.
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 1)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "embedded-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.Embedded, true));

        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("embedded-grid")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JSInterop.Invocations.Any(i => i.Identifier == "jimInterop.updateQueryString"), Is.False,
                "an embedded grid must not write its state to the shared address bar");
            Assert.That(JSInterop.Invocations.Any(i => i.Identifier == "jimVirtualList.observe"), Is.False,
                "with no URL state to keep current, an embedded grid has no reason to watch its own scrolling");
        }
    }

    [Test]
    public void VirtualisedDataGrid_MaxHeightGiven_TakesItRatherThanMeasuringTheFooter()
    {
        // A grid inside a dialog or a table cell has no relationship with the page footer: measuring against it
        // yields a height belonging to the page behind, so a caller in a constrained container states the cap.
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 1)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "capped-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.MaxHeight, "400px"));

        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("400px")));

        Assert.That(JSInterop.Invocations.Any(i => i.Identifier == "jimVirtualList.fit"), Is.False,
            "a grid told its own ceiling must not also measure the page footer");
    }

    [Test]
    public void VirtualisedDataGrid_CompactWhenCrowded_WatchesTheTableForOverflow()
    {
        // The Activity and Operations lists shed their chips' text when their columns would not fit; the script that
        // decides that has to be told which table to watch.
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 1)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "crowded-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.CompactWhenCrowded, true));

        cut.WaitForAssertion(() =>
            Assert.That(JSInterop.Invocations.Any(i => i.Identifier == "jimCompactFit.watch"
                && i.Arguments.FirstOrDefault() as string == "#crowded-grid .mud-table-container"), Is.True));
    }

    [Test]
    public void VirtualisedDataGrid_NotCompactWhenCrowded_LeavesTheTableAlone()
    {
        var cut = RenderGrid((_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 1)));

        cut.WaitForAssertion(() => Assert.That(JSInterop.Invocations.Any(i => i.Identifier == "jimVirtualList.fit"), Is.True));
        Assert.That(JSInterop.Invocations.Any(i => i.Identifier == "jimCompactFit.watch"), Is.False);
    }

    [Test]
    public void VirtualisedDataGrid_ShowSearchFalse_RendersNoSearchBoxButKeepsTheCount()
    {
        // A list that is small by construction (the queued steps of one Schedule Execution) says nothing more for
        // being searchable, and a box per group is clutter; the count still says how many there are.
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 3)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "small-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.PluralName, "Steps")
            .Add(c => c.ShowSearch, false));

        cut.WaitForAssertion(() =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cut.HasComponent<SearchField>(), Is.False);
                Assert.That(cut.HasComponent<TableObjectCount>(), Is.True);
            }
        });
    }

    [Test]
    public void VirtualisedDataGrid_GridClassGiven_ReplacesTheStandingTopMargin()
    {
        // The default margin is the gap between a grid and the page chrome above it. A grid joined to the block
        // directly above it (a Schedule Execution's header in the Operations queue) has no such gap to leave, and
        // must be able to say so: keeping the margin as well would draw the header and its own rows as two boxes.
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 1)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "joined-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.GridClass, "jim-queue-grid"));

        cut.WaitForAssertion(() =>
        {
            var grid = cut.FindComponent<MudBlazor.MudDataGrid<string>>().Instance;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(grid.Class, Is.EqualTo("jim-queue-grid"));
                Assert.That(grid.Class, Does.Not.Contain("mt-5"), "the caller's classes replace the default margin rather than adding to it");
            }
        });
    }

    [Test]
    public async Task VirtualisedDataGrid_WhenDisposed_ReleasesItsViewportFit()
    {
        var cut = RenderGrid();
        cut.WaitForAssertion(() =>
            Assert.That(JSInterop.Invocations.Any(i => i.Identifier == "jimVirtualList.fit"), Is.True));

        await DisposeRenderedComponentsAsync();

        Assert.That(JSInterop.Invocations.Any(i => i.Identifier == "jimVirtualList.unfit"), Is.True,
            "disposal must release the resize listener the fit registered");
    }

    [Test]
    public async Task VirtualisedDataGrid_WhenDisposedWhileTheBrowserIsUnresponsive_StillReleasesEverythingAsync()
    {
        // A circuit torn down while its browser is unresponsive (a frozen background tab, a dropped connection not
        // yet detected) cancels the interop call rather than reporting a disconnect. That is the same "no browser to
        // talk to" as JSDisconnectedException, and must not escape disposal: an escaped one is logged at Error as an
        // unhandled circuit exception, and it skips the rest of the clean-up.
        JSInterop.Setup<object>("jimVirtualList.stop", _ => true).SetCanceled();
        var cut = RenderGrid();
        cut.WaitForAssertion(() =>
            Assert.That(JSInterop.Invocations.Any(i => i.Identifier == "jimVirtualList.fit"), Is.True));

        await DisposeRenderedComponentsAsync();

        Assert.That(JSInterop.Invocations.Any(i => i.Identifier == "jimVirtualList.unfit"), Is.True,
            "a cancelled call must not stop disposal releasing the resize listener");
    }

    // The grid updates the URL with history.replaceState, which NavigationManager never sees, so its Uri still
    // holds the query from the last real navigation. A page filter changed in place must survive the grid's next
    // write of its own state, here the scroll reset every filter change is followed by. The browser merges each
    // update into the live URL; this replays every update the grid sent, in order, the way jimInterop does.
    private string AddressBarQuery(string initialQuery)
    {
        var query = System.Web.HttpUtility.ParseQueryString(initialQuery);
        foreach (var update in JSInterop.Invocations.Where(i => i.Identifier == "jimInterop.updateQueryString"))
        {
            foreach (var (name, values) in (IReadOnlyDictionary<string, string[]?>)update.Arguments[0]!)
            {
                query.Remove(name);
                foreach (var value in values ?? [])
                    query.Add(name, value);
            }
        }

        return System.Web.HttpUtility.UrlDecode(query.ToString()) ?? string.Empty;
    }

    [Test]
    public async Task SetQueryParameterAsync_FollowedByScrollReset_KeepsTheNewValueAsync()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("/admin/pending-deletions?type=users");
        var cut = RenderGrid();

        await cut.InvokeAsync(() => cut.Instance.SetQueryParameterAsync("type", "groups"));
        await cut.InvokeAsync(() => cut.Instance.ResetScrollAsync());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AddressBarQuery("type=users"), Does.Contain("type=groups"));
            Assert.That(AddressBarQuery("type=users"), Does.Not.Contain("type=users"));
        }
    }

    [Test]
    public async Task ClearQueryParameterAsync_FollowedByScrollReset_KeepsTheParameterRemovedAsync()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("/t/users?search=hasAttribute:department");
        var cut = RenderGrid();

        await cut.InvokeAsync(() => cut.Instance.ClearQueryParameterAsync("search"));
        await cut.InvokeAsync(() => cut.Instance.ResetScrollAsync());

        Assert.That(AddressBarQuery("search=hasAttribute:department"), Does.Not.Contain("hasAttribute"));
    }

    [Test]
    public async Task WriteUrlState_PageParameterWrittenSinceByAnotherWriter_IsLeftAloneAsync()
    {
        // The Operations Activity tab writes its section toggles and filters to the same URL as its Completed grid.
        // Each writer names only its own parameters, so the grid's next write cannot drop the page's.
        var cut = RenderGrid();

        await cut.InvokeAsync(() => cut.Instance.ResetScrollAsync());

        var written = JSInterop.Invocations.Where(i => i.Identifier == "jimInterop.updateQueryString")
            .SelectMany(i => ((IReadOnlyDictionary<string, string[]?>)i.Arguments[0]!).Keys)
            .ToHashSet();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(written, Is.Not.Empty);
            Assert.That(written, Is.SubsetOf(new[] { "q", "sort", "desc", "row" }));
        }
    }

    [Test]
    public void VirtualisedDataGrid_ToolBarAboveGrid_DrawsOneRowAboveTheGridInTheUsualOrder()
    {
        // A section whose heading is the grid's toolbar (the Operations Activity tab's Completed) has the grid draw
        // that one row above its paper rather than inside it, so the page does not stack a heading over a toolbar
        // over a column header. The row keeps the in-paper order (actions left, count beside the search on the
        // right) with the heading first, so there is one toolbar convention, not two.
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 4)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "test-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.PluralName, "Widgets")
            .Add(c => c.ToolBarAboveGrid, true)
            .Add(c => c.ToolBarLeading, (RenderFragment)(builder => builder.AddMarkupContent(0, "<h2>Completed</h2>")))
            .Add(c => c.ToolBarExtras, (RenderFragment)(builder => builder.AddMarkupContent(0, "<span>Pause</span>"))));

        cut.WaitForAssertion(() =>
        {
            var markup = cut.Markup;
            var heading = markup.IndexOf("<h2>Completed</h2>", StringComparison.Ordinal);
            var action = markup.IndexOf("Pause", StringComparison.Ordinal);
            var count = markup.IndexOf("4 Widgets", StringComparison.Ordinal);
            var search = markup.IndexOf("placeholder=\"Search", StringComparison.Ordinal);
            var grid = markup.IndexOf("id=\"test-grid\"", StringComparison.Ordinal);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(cut.FindComponents<MudBlazor.MudToolBar>(), Is.Empty, "the paper must not draw a second toolbar");
                Assert.That(heading, Is.GreaterThan(-1), "the heading did not render");
                Assert.That(heading, Is.LessThan(action), "the heading leads the row");
                Assert.That(action, Is.LessThan(count), "actions sit left of the count, as inside the paper");
                Assert.That(count, Is.LessThan(search), "the count sits beside the search box, as inside the paper");
                Assert.That(search, Is.LessThan(grid), "the whole row sits above the grid");
            }
        });
    }

    [Test]
    public void VirtualisedDataGrid_ToolBarAboveGrid_ShowsItsHeadingBeforeTheDensityPreferenceArrives()
    {
        // The grid waits for the density preference before drawing its rows, so they paint at the right height. A
        // heading that is the section's only title cannot wait with them: it would be missing from the prerendered
        // page and from the first interactive paint. The density toggle, whose icon depends on the preference,
        // is the one thing that waits.
        var densePreference = new TaskCompletionSource<bool?>();
        _preferences.TableDenseRead = densePreference.Task;
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string>(), 0)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "test-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.ToolBarAboveGrid, true)
            .Add(c => c.ToolBarLeading, (RenderFragment)(builder => builder.AddMarkupContent(0, "<h2>Completed</h2>"))));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Markup, Does.Contain("<h2>Completed</h2>"), "the heading waits for nothing");
            Assert.That(cut.FindComponents<TableDensityToggle>(), Is.Empty, "the toggle cannot show an icon it does not know yet");
        }

        densePreference.SetResult(false);

        cut.WaitForAssertion(() => Assert.That(cut.FindComponents<TableDensityToggle>(), Has.Count.EqualTo(1)));
    }

    [Test]
    public void VirtualisedDataGrid_Collapsed_FoldsTheGridAndLeavesItsToolBarStanding()
    {
        // Collapsing a section folds its rows away and keeps its heading, and the grid stays mounted underneath: a
        // grid that is unmounted and re-created re-reads the URL as it stood on arrival (its own writes go through
        // history.replaceState, which NavigationManager never sees), losing the search, sort and scroll since.
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 1)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "test-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.ToolBarAboveGrid, true)
            .Add(c => c.Collapsed, true)
            .Add(c => c.ToolBarLeading, (RenderFragment)(builder => builder.AddMarkupContent(0, "<h2>Completed</h2>"))));

        cut.WaitForAssertion(() =>
        {
            var collapse = cut.FindComponent<MudBlazor.MudCollapse>();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(collapse.Instance.Expanded, Is.False);
                Assert.That(collapse.FindAll("#test-grid"), Has.Count.EqualTo(1), "the grid folds");
                Assert.That(collapse.FindAll("h2"), Is.Empty, "the heading stays outside the fold");
                Assert.That(cut.Markup, Does.Contain("<h2>Completed</h2>"));
            }
        });
    }

    [Test]
    public void VirtualisedDataGrid_WindowCarriesUnfilteredTotal_CountReadsAgainstThatBaseline()
    {
        // A page-owned filter (the Connected Systems list's Password Synchronisation filter) narrows the list
        // without a search, so the grid cannot take the baseline from its own count; the page supplies it, and the
        // count reads "3 of 4" just as it does while a search narrows the list.
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(
                new VirtualisedWindow<string>(new List<string> { "a", "b", "c" }, 3, UnfilteredTotalItems: 4)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "test-grid")
            .Add(c => c.DefaultSortBy, "Name"));

        cut.WaitForAssertion(() =>
        {
            var count = cut.FindComponent<TableObjectCount>().Instance;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(count.Count, Is.EqualTo(3));
                Assert.That(count.Total, Is.EqualTo(4));
            }
        });
    }

    [Test]
    public void VirtualisedDataGrid_DensityLoadedThenToggled_ReportsEachDensityToItsHost()
    {
        // The Operations page's Activity tab draws Queued and In Progress as plain tables beside the Completed grid,
        // and all three must share one row height, so the grid tells its host which density it is drawing at: the
        // saved preference once read, and every toggle after.
        _preferences.TableDenseRead = Task.FromResult<bool?>(false);
        var reported = new List<bool>();
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 1)))
            .Add(c => c.Columns, _ => { })
            .Add(c => c.ContainerId, "test-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.DenseChanged, (bool dense) => reported.Add(dense)));

        cut.WaitForAssertion(() => Assert.That(reported, Is.EqualTo(new[] { false })));

        cut.FindComponent<TableDensityToggle>().Find("button").Click();

        cut.WaitForAssertion(() => Assert.That(reported, Is.EqualTo(new[] { false, true })));
    }

    [Test]
    public async Task VirtualisedDataGrid_SortedByAnotherColumn_OnlyThatColumnShowsAnArrowAsync()
    {
        // The header clicked re-renders through its own event handler; the header it takes the sort from has to be
        // told, or its arrow stays behind and the list appears sorted by every column clicked so far.
        var requested = new List<string>();
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (request, _) =>
            {
                lock (requested)
                    requested.Add(request.SortBy);
                return Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 1));
            })
            .Add(c => c.Columns, SortableColumns("Name", "Email", "Updated"))
            .Add(c => c.ContainerId, "test-grid")
            .Add(c => c.DefaultSortBy, "Name"));
        cut.WaitForAssertion(() => Assert.That(ColumnsWithAnArrow(cut), Is.EqualTo(new[] { "Name" })));

        foreach (var column in new[] { "Email", "Updated", "Name" })
        {
            await SortHeader(cut, column).Find("span").ClickAsync(new MouseEventArgs());

            cut.WaitForAssertion(() =>
            {
                Assert.That(ColumnsWithAnArrow(cut), Is.EqualTo(new[] { column }));
                lock (requested)
                    Assert.That(requested.Last(), Is.EqualTo(column), "the rows must be re-read in the new order");
            });
        }
    }

    [Test]
    public void VirtualisedDataGrid_StateKeyChangedOnReusedInstance_MovesTheArrowToTheNewViewsSort()
    {
        // A reused instance adopts the sort its new URL asks for without any header being clicked.
        var cut = Render<VirtualisedDataGrid<string>>(parameters => parameters
            .Add(c => c.LoadWindow, (_, _) => Task.FromResult(new VirtualisedWindow<string>(new List<string> { "row" }, 1)))
            .Add(c => c.Columns, SortableColumns("Name", "Email"))
            .Add(c => c.ContainerId, "test-grid")
            .Add(c => c.DefaultSortBy, "Name")
            .Add(c => c.StateKey, "users"));
        cut.WaitForAssertion(() => Assert.That(ColumnsWithAnArrow(cut), Is.EqualTo(new[] { "Name" })));

        cut.Render(parameters => parameters
            .Add(c => c.DefaultSortBy, "Email")
            .Add(c => c.StateKey, "groups"));

        cut.WaitForAssertion(() => Assert.That(ColumnsWithAnArrow(cut), Is.EqualTo(new[] { "Email" })));
    }

    private static RenderFragment SortableColumns(params string[] titles) => builder =>
    {
        foreach (var title in titles)
        {
            builder.OpenComponent<TemplateColumn<string>>(0);
            builder.SetKey(title);
            builder.AddAttribute(1, nameof(TemplateColumn<string>.HeaderTemplate), (RenderFragment<HeaderContext<string>>)(_ => header =>
            {
                header.OpenComponent<VirtualisedSortHeader>(0);
                header.AddAttribute(1, nameof(VirtualisedSortHeader.Title), title);
                header.CloseComponent();
            }));
            builder.AddAttribute(2, nameof(TemplateColumn<string>.CellTemplate), (RenderFragment<CellContext<string>>)(cell => content =>
                content.AddContent(0, cell.Item)));
            builder.CloseComponent();
        }
    };

    private static IRenderedComponent<VirtualisedSortHeader> SortHeader(
        IRenderedComponent<VirtualisedDataGrid<string>> cut, string title)
        => cut.FindComponents<VirtualisedSortHeader>().Single(h => h.Instance.Title == title);

    private static string[] ColumnsWithAnArrow(IRenderedComponent<VirtualisedDataGrid<string>> cut)
        => cut.FindComponents<VirtualisedSortHeader>()
            .Where(h => h.HasComponent<MudIcon>())
            .Select(h => h.Instance.Title)
            .ToArray();
}
