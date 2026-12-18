// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using JIM.Models.Utility;
using NUnit.Framework;

namespace JIM.Models.Tests.Utilities;

[TestFixture]
public class UniqueNamesTests
{
    private static readonly List<NamedItem<int>> Existing = [new(1, "Nightly Sync"), new(2, "Hourly Delta")];

    [TestCase("Nightly Sync", "nightly sync")]
    [TestCase("Nightly Sync", "  NIGHTLY SYNC ")]
    [TestCase("", "   ")]
    [TestCase(null, "")]
    public void AreSame_NamesDifferingOnlyByCaseOrSurroundingSpaces_AreTheSameName(string? first, string second)
    {
        Assert.That(UniqueNames.AreSame(first, second), Is.True);
    }

    [TestCase("Nightly Sync", "Nightly  Sync")]
    [TestCase("Nightly Sync", "Nightly Sync (2)")]
    [TestCase("Nightly Sync", "\tNightly Sync")]
    public void AreSame_NamesThatDifferOtherwise_AreDifferentNames(string first, string second)
    {
        // Only spaces are trimmed, as the database's btrim does; a tab is part of the name.
        Assert.That(UniqueNames.AreSame(first, second), Is.False);
    }

    [TestCase("nightly sync", "Nightly Sync")]
    [TestCase(" HOURLY DELTA ", "Hourly Delta")]
    public void FindClash_TakenName_ReturnsTheExistingNameAsStored(string name, string expected)
    {
        Assert.That(UniqueNames.FindClash(Existing, name, (int?)null), Is.EqualTo(expected));
    }

    [Test]
    public void FindClash_FreeName_ReturnsNull()
    {
        Assert.That(UniqueNames.FindClash(Existing, "Weekly Full", (int?)null), Is.Null);
    }

    [Test]
    public void FindClash_ItemKeepingItsOwnNameInAnotherCase_DoesNotClashWithItself()
    {
        Assert.That(UniqueNames.FindClash(Existing, "NIGHTLY SYNC", (int?)1), Is.Null);
    }

    [Test]
    public void FindClash_ItemTakingAnotherItemsName_Clashes()
    {
        Assert.That(UniqueNames.FindClash(Existing, "nightly sync", (int?)2), Is.EqualTo("Nightly Sync"));
    }

    [Test]
    public void FindClash_GuidIds_ExcludeTheItemBeingRenamed()
    {
        var id = Guid.NewGuid();
        var existing = new List<NamedItem<Guid>> { new(id, "Nightly Sync") };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(UniqueNames.FindClash(existing, "nightly sync", (Guid?)id), Is.Null);
            Assert.That(UniqueNames.FindClash(existing, "nightly sync", (Guid?)Guid.NewGuid()), Is.EqualTo("Nightly Sync"));
        }
    }
}
