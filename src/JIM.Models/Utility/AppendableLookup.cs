// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Collections;

namespace JIM.Models.Utility;

/// <summary>
/// An <see cref="ILookup{TKey, TElement}"/> that elements can be appended to, for a lookup a caller adds to as it goes.
/// A lookup made by <c>ToLookup</c> is read-only, so adding to one meant enumerating it whole and building a new one, which
/// costs the size of everything already held on every addition. Appending here costs only the elements added.
/// </summary>
/// <remarks>
/// A key with no elements is absent: its indexer answers an empty sequence and <see cref="Contains"/> answers false, as a
/// lookup made by <c>ToLookup</c> does. Not safe for concurrent use.
/// </remarks>
public sealed class AppendableLookup<TKey, TElement> : ILookup<TKey, TElement>
    where TKey : notnull
{
    private readonly Dictionary<TKey, Group> _groups = [];

    /// <summary>The number of keys that hold at least one element.</summary>
    public int Count => _groups.Count;

    /// <summary>The elements held for <paramref name="key"/>, in the order they were appended; empty when there are none.</summary>
    public IEnumerable<TElement> this[TKey key] => _groups.TryGetValue(key, out var group) ? group : [];

    /// <summary>Whether <paramref name="key"/> holds at least one element.</summary>
    public bool Contains(TKey key) => _groups.ContainsKey(key);

    /// <summary>Adds <paramref name="element"/> after those already held for <paramref name="key"/>.</summary>
    public void Append(TKey key, TElement element)
    {
        if (!_groups.TryGetValue(key, out var group))
            _groups[key] = group = new Group(key);

        group.Add(element);
    }

    /// <summary>A new appendable lookup holding every group of <paramref name="source"/>. The source is not changed.</summary>
    public static AppendableLookup<TKey, TElement> From(ILookup<TKey, TElement> source)
    {
        var lookup = new AppendableLookup<TKey, TElement>();
        foreach (var (key, element) in source.SelectMany(group => group.Select(element => (group.Key, element))))
            lookup.Append(key, element);

        return lookup;
    }

    /// <inheritdoc />
    public IEnumerator<IGrouping<TKey, TElement>> GetEnumerator() => _groups.Values.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private sealed class Group(TKey key) : List<TElement>, IGrouping<TKey, TElement>
    {
        public TKey Key { get; } = key;
    }
}
