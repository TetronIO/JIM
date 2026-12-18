// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Logic.DTOs;
using NUnit.Framework;

namespace JIM.Models.Tests.Logic;

[TestFixture]
public class SyncRuleDeletionResultTests
{
    [Test]
    public void WithWarning_Message_IsKeptInOrderAndReturnsTheResult()
    {
        var result = new SyncRuleDeletionResult();

        var returned = result.WithWarning("first").WithWarning("second");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(returned, Is.SameAs(result));
            Assert.That(result.Warnings, Is.EqualTo(new[] { "first", "second" }));
        }
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void WithWarning_NothingToSay_AddsNothing(string? message)
    {
        var result = new SyncRuleDeletionResult().WithWarning(message);

        Assert.That(result.Warnings, Is.Empty);
    }
}
