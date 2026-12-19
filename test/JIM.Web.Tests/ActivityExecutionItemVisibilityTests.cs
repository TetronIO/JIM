// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests;

[TestFixture]
public class ActivityExecutionItemVisibilityTests
{
    [Test]
    public void ShowsExecutionItems_RunProfileRunWithNoItems_IsTrue()
    {
        Assert.That(ActivityExecutionItemVisibility.ShowsExecutionItems(
            ActivityTargetType.ConnectedSystemRunProfile, ActivityTargetOperationType.Execute, 0), Is.True);
    }

    [Test]
    public void ShowsExecutionItems_HousekeepingRunWithNoItems_IsTrue()
    {
        Assert.That(ActivityExecutionItemVisibility.ShowsExecutionItems(
            ActivityTargetType.MetaverseObjectHousekeeping, ActivityTargetOperationType.Execute, 0), Is.True);
    }

    [Test]
    public void ShowsExecutionItems_RuleDeletionActivityWithItems_IsTrue()
    {
        Assert.That(ActivityExecutionItemVisibility.ShowsExecutionItems(
            ActivityTargetType.SynchronisationRule, ActivityTargetOperationType.Delete, 3), Is.True);
    }

    [Test]
    public void ShowsExecutionItems_RecallActivityWithItems_IsTrue()
    {
        Assert.That(ActivityExecutionItemVisibility.ShowsExecutionItems(
            ActivityTargetType.SynchronisationRule, ActivityTargetOperationType.RecallAttributeValues, 3), Is.True);
    }

    [Test]
    public void ShowsExecutionItems_RecallActivityWithNoItems_IsFalse()
    {
        Assert.That(ActivityExecutionItemVisibility.ShowsExecutionItems(
            ActivityTargetType.SynchronisationRule, ActivityTargetOperationType.RecallAttributeValues, 0), Is.False);
    }

    [Test]
    public void ShowsExecutionItems_ConfigurationUpdateWithNoItems_IsFalse()
    {
        Assert.That(ActivityExecutionItemVisibility.ShowsExecutionItems(
            ActivityTargetType.SynchronisationRule, ActivityTargetOperationType.Update, 0), Is.False);
    }

    [Test]
    public void IsRunActivity_RecallActivity_IsFalse()
    {
        Assert.That(ActivityExecutionItemVisibility.IsRunActivity(
            ActivityTargetType.SynchronisationRule, ActivityTargetOperationType.RecallAttributeValues), Is.False);
    }
}
