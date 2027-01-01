// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using Microsoft.EntityFrameworkCore;

namespace JIM.PostgresData;

/// <summary>
/// One object's rows of a value table, for a read that takes the first of them, or a window of them, in id order.
/// </summary>
/// <remarks>
/// Written as an ordinary filter, such a read invites the planner to walk the table's primary key, which is already in id
/// order, and stop once it has met enough of the object's rows. It assumes the object's rows are spread evenly through the
/// table. They are not: they are written together, so the walk reads everything written before them. Opening a group of
/// 174,000 members read 18 million values to show ten, and took over three seconds. <c>OFFSET 0</c> stops PostgreSQL merging
/// the filter into the ordered read around it, so the object's rows are found through the index on the object and then
/// sorted: the cost is the object's own size, never the table's. A read that only counts does not need this, and is
/// cheaper without it.
/// </remarks>
internal static class OwnedRowReads
{
    /// <summary>The values of one Metaverse Object.</summary>
    public static IQueryable<MetaverseObjectAttributeValue> MetaverseObjectValuesOf(this JimDbContext context, Guid metaverseObjectId) =>
        RunsSql(context)
            ? context.Set<MetaverseObjectAttributeValue>().FromSql(
                $"""SELECT * FROM "MetaverseObjectAttributeValues" WHERE "MetaverseObjectId" = {metaverseObjectId} OFFSET 0""")
            : context.Set<MetaverseObjectAttributeValue>().Where(av => av.MetaverseObject.Id == metaverseObjectId);

    /// <summary>The values of one Connected System Object.</summary>
    public static IQueryable<ConnectedSystemObjectAttributeValue> ConnectedSystemObjectValuesOf(this JimDbContext context, Guid connectedSystemObjectId) =>
        RunsSql(context)
            ? context.Set<ConnectedSystemObjectAttributeValue>().FromSql(
                $"""SELECT * FROM "ConnectedSystemObjectAttributeValues" WHERE "ConnectedSystemObjectId" = {connectedSystemObjectId} OFFSET 0""")
            : context.Set<ConnectedSystemObjectAttributeValue>().Where(av => av.ConnectedSystemObject.Id == connectedSystemObjectId);

    /// <summary>The attribute value changes of one Pending Export.</summary>
    public static IQueryable<PendingExportAttributeValueChange> PendingExportChangesOf(this JimDbContext context, Guid pendingExportId) =>
        RunsSql(context)
            ? context.Set<PendingExportAttributeValueChange>().FromSql(
                $"""SELECT * FROM "PendingExportAttributeValueChanges" WHERE "PendingExportId" = {pendingExportId} OFFSET 0""")
            : context.Set<PendingExportAttributeValueChange>().Where(avc => avc.PendingExportId == pendingExportId);

    /// <summary>Unit tests run the repositories on EF Core's in-memory provider, which has no SQL.</summary>
    private static bool RunsSql(JimDbContext context) => context.Database?.IsRelational() == true;
}
