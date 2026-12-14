// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Linq;
using JIM.Models.Utility;
using NUnit.Framework;

namespace JIM.Models.Tests.Utilities;

[TestFixture]
public class AppendableLookupTests
{
    [Test]
    public void Indexer_ForAMissingKey_ReturnsAnEmptySequence()
    {
        var lookup = new AppendableLookup<int, string>();

        Assert.That(lookup[1], Is.Empty);
    }

    [Test]
    public void Contains_ReportsOnlyKeysThatHoldAnElement()
    {
        var lookup = new AppendableLookup<int, string>();
        lookup.Append(1, "one");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lookup.Contains(1), Is.True);
            Assert.That(lookup.Contains(2), Is.False);
        }
    }

    [Test]
    public void Append_ToAnExistingKey_KeepsEarlierElementsInOrder()
    {
        var lookup = new AppendableLookup<int, string>();
        lookup.Append(1, "a");
        lookup.Append(1, "b");

        Assert.That(lookup[1], Is.EqualTo(new[] { "a", "b" }));
    }

    [Test]
    public void Append_ToANewKey_AddsAGroupAndCountsIt()
    {
        var lookup = new AppendableLookup<int, string>();
        lookup.Append(1, "a");
        lookup.Append(2, "b");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lookup.Count, Is.EqualTo(2));
            Assert.That(lookup[2], Is.EqualTo(new[] { "b" }));
        }
    }

    [Test]
    public void Enumeration_YieldsOneGroupPerKeyHoldingItsElements()
    {
        var lookup = new AppendableLookup<int, string>();
        lookup.Append(1, "a");
        lookup.Append(2, "b");
        lookup.Append(1, "c");

        var groups = lookup.ToDictionary(group => group.Key, group => group.ToList());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(groups, Has.Count.EqualTo(2));
            Assert.That(groups[1], Is.EqualTo(new[] { "a", "c" }));
            Assert.That(groups[2], Is.EqualTo(new[] { "b" }));
        }
    }

    [Test]
    public void From_AnExistingLookup_HoldsItsGroupsAndTakesFurtherAppends()
    {
        var source = new[] { "apple", "avocado", "banana" }.ToLookup(word => word[0]);

        var lookup = AppendableLookup<char, string>.From(source);
        lookup.Append('a', "apricot");
        lookup.Append('c', "cherry");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lookup['a'], Is.EqualTo(new[] { "apple", "avocado", "apricot" }));
            Assert.That(lookup['b'], Is.EqualTo(new[] { "banana" }));
            Assert.That(lookup['c'], Is.EqualTo(new[] { "cherry" }));
            Assert.That(lookup.Count, Is.EqualTo(3));
            Assert.That(source['a'], Is.EqualTo(new[] { "apple", "avocado" }), "the lookup it was copied from is untouched");
        }
    }

    [Test]
    public void Append_ManyElements_IsProportionalToTheElementsAdded()
    {
        var lookup = new AppendableLookup<int, int>();
        for (var i = 0; i < 20_000; i++)
            lookup.Append(i % 10, i);

        Assert.That(lookup[3], Has.Count.EqualTo(2_000));
    }
}
