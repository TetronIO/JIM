// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace JIM.PostgresData;

/// <summary>
/// Walks a query's rows in id order, reading a page at a time and closing each page before handing its rows over.
/// </summary>
/// <remarks>
/// For the whole-population reads a preview walks. A preview runs further statements on the same connection as it goes (the
/// preview engine for the objects gathered so far, the export rules covering a batch's accounts), and PostgreSQL allows one
/// open result set per connection, so a walk served as one open result set fails the first of those statements with "a
/// command is already in progress" (#3228). Small populations hide it: the statements then run after the last row is read.
/// The cost of paging is that the walk is not one snapshot: a row created or deleted while it runs may or may not be seen, as
/// was already true of the statements run beside it.
/// </remarks>
internal static class PagedByIdStream
{
    /// <summary>How many rows one read fetches.</summary>
    internal const int PageSize = 500;

    /// <summary>
    /// Streams <paramref name="query"/> in the order of <paramref name="id"/>.
    /// </summary>
    /// <param name="query">The rows to walk, filtered and with its includes, in no particular order.</param>
    /// <param name="id">The row's id, which the walk orders by.</param>
    /// <param name="after">Narrows a query to the rows whose id follows the one given. Compared by the database, as the
    /// ordering is, so the two agree whatever order it gives ids.</param>
    /// <param name="cancellationToken">Stops the walk between pages and during a read.</param>
    internal static async IAsyncEnumerable<T> ReadAsync<T>(
        IQueryable<T> query,
        Expression<Func<T, Guid>> id,
        Func<IQueryable<T>, Guid, IQueryable<T>> after,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var idOf = id.Compile();
        Guid? lastId = null;
        while (true)
        {
            var remaining = lastId is { } last ? after(query, last) : query;
            var page = await remaining
                .OrderBy(id)
                .Take(PageSize)
                .ToListAsync(cancellationToken);

            foreach (var row in page)
                yield return row;

            if (page.Count < PageSize)
                yield break;

            lastId = idOf(page[^1]);
        }
    }
}
