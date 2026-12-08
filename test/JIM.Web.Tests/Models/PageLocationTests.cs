// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests.Models;

/// <summary>
/// A page with unsaved changes asks before it is left, but selecting one of its own tabs navigates to the same path with
/// a different query string (<c>?t=</c>), and that is not leaving (#3145).
/// </summary>
[TestFixture]
public class PageLocationTests
{
    private const string Current = "http://localhost:5200/admin/connected-systems/7?t=matching";

    [Test]
    public void IsSamePage_SamePathDifferentQuery_IsTrue()
    {
        Assert.That(PageLocation.IsSamePage(Current, "http://localhost:5200/admin/connected-systems/7?t=schema"), Is.True);
    }

    [Test]
    public void IsSamePage_SamePathNoQuery_IsTrue()
    {
        Assert.That(PageLocation.IsSamePage(Current, "http://localhost:5200/admin/connected-systems/7"), Is.True);
    }

    [Test]
    public void IsSamePage_DifferentFragment_IsTrue()
    {
        Assert.That(PageLocation.IsSamePage(Current, "http://localhost:5200/admin/connected-systems/7?t=matching#rules"), Is.True);
    }

    [Test]
    public void IsSamePage_DifferentPath_IsFalse()
    {
        Assert.That(PageLocation.IsSamePage(Current, "http://localhost:5200/admin/connected-systems/8?t=matching"), Is.False);
    }

    [Test]
    public void IsSamePage_ChildPath_IsFalse()
    {
        Assert.That(PageLocation.IsSamePage(Current, "http://localhost:5200/admin/connected-systems/7/connector-space"), Is.False);
    }

    [Test]
    public void IsSamePage_TrailingSlash_IsIgnored()
    {
        Assert.That(PageLocation.IsSamePage(Current, "http://localhost:5200/admin/connected-systems/7/"), Is.True);
    }

    [Test]
    public void IsSamePage_DifferentCase_IsIgnored()
    {
        Assert.That(PageLocation.IsSamePage(Current, "http://localhost:5200/Admin/Connected-Systems/7"), Is.True);
    }

    [Test]
    public void IsSamePage_DifferentHost_IsFalse()
    {
        Assert.That(PageLocation.IsSamePage(Current, "http://other.example/admin/connected-systems/7"), Is.False);
    }

    [Test]
    public void IsSamePage_RelativeTarget_IsReadAgainstTheCurrentLocation()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PageLocation.IsSamePage(Current, "/admin/connected-systems/7?t=schema"), Is.True);
            Assert.That(PageLocation.IsSamePage(Current, "/admin/connected-systems"), Is.False);
        }
    }

    [Test]
    public void IsSamePage_UnreadableTarget_IsTreatedAsLeaving()
    {
        Assert.That(PageLocation.IsSamePage(Current, "http://"), Is.False);
    }
}
