// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace JIM.PostgresData;

/// <summary>
/// The unique expression indexes that keep Connected System, Synchronisation Rule and Schedule names unique, ignoring
/// case and leading or trailing spaces (#3271, #3272). EF Core cannot model an expression index, so the
/// <c>UniqueConnectedSystemSyncRuleAndScheduleNames</c> migration creates them as raw SQL.
/// </summary>
/// <remarks>
/// The servers check for a clash before they write (<c>JIM.Models.Utility.UniqueNames</c>), so an index only decides
/// a race. <see cref="JimDbContext"/> turns its refusal into a <c>NameNotUniqueException</c> on every save, whichever
/// write reached it first; a Synchronisation Rule rename, for example, is flushed by the save that records its
/// Activity, before the rule's own write.
/// </remarks>
public static class NameIndexes
{
    /// <summary>
    /// The unique index on <c>lower(btrim("Name"))</c> of <c>"ConnectedSystems"</c>.
    /// </summary>
    public const string ConnectedSystems = "IX_ConnectedSystems_LowerTrimName";

    /// <summary>
    /// The unique index on <c>lower(btrim("Name"))</c> of <c>"SyncRules"</c>.
    /// </summary>
    public const string SyncRules = "IX_SyncRules_LowerTrimName";

    /// <summary>
    /// The unique index on <c>lower(btrim("Name"))</c> of <c>"Schedules"</c>. It replaced <c>IX_Schedules_Name</c>,
    /// which compared names exactly.
    /// </summary>
    public const string Schedules = "IX_Schedules_LowerTrimName";

    /// <summary>
    /// What a refused save clashed on, in English, when one of these indexes refused it; otherwise null.
    /// </summary>
    internal static string? DescribeClash(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } postgres
            ? postgres.ConstraintName switch
            {
                ConnectedSystems => "Another Connected System already has this name. Connected System names must be unique, ignoring case and leading or trailing spaces.",
                SyncRules => "Another Synchronisation Rule already has this name. Synchronisation Rule names must be unique, ignoring case and leading or trailing spaces.",
                Schedules => "Another Schedule already has this name. Schedule names must be unique, ignoring case and leading or trailing spaces.",
                _ => null
            }
            : null;
}
