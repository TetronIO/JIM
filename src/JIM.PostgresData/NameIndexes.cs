// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace JIM.PostgresData;

/// <summary>
/// The unique expression indexes that keep names unique, ignoring case and leading or trailing spaces: Connected System,
/// Synchronisation Rule and Schedule names (#3271, #3272), and Metaverse Attribute, Metaverse Object Type (name and plural
/// name) and Data Generation Template names (#3298). EF Core cannot model an expression index, so the
/// <c>UniqueConnectedSystemSyncRuleAndScheduleNames</c> and <c>UniqueMetaverseAndTemplateNames</c> migrations create them
/// as raw SQL.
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
    /// The unique index on <c>lower(btrim("Name"))</c> of <c>"MetaverseAttributes"</c> (#3298).
    /// </summary>
    public const string MetaverseAttributes = "IX_MetaverseAttributes_LowerTrimName";

    /// <summary>
    /// The unique index on <c>lower(btrim("Name"))</c> of <c>"MetaverseObjectTypes"</c> (#3298).
    /// </summary>
    public const string MetaverseObjectTypes = "IX_MetaverseObjectTypes_LowerTrimName";

    /// <summary>
    /// The unique index on <c>lower(btrim("PluralName"))</c> of <c>"MetaverseObjectTypes"</c> (#3298).
    /// </summary>
    public const string MetaverseObjectTypePluralNames = "IX_MetaverseObjectTypes_LowerTrimPluralName";

    /// <summary>
    /// The unique index on <c>lower(btrim("Name"))</c> of <c>"ExampleDataTemplates"</c>, the Data Generation Templates
    /// (#3298).
    /// </summary>
    public const string ExampleDataTemplates = "IX_ExampleDataTemplates_LowerTrimName";

    /// <summary>
    /// The unique index on <c>lower("Uri")</c> of <c>"PredefinedSearches"</c> (#3401). Not a name, but refused the same way.
    /// </summary>
    public const string PredefinedSearchUris = "IX_PredefinedSearches_LowerUri";

    /// <summary>
    /// The unique index that lets a Metaverse Object Type have one default Predefined Search (#3401). EF Core models it.
    /// </summary>
    public const string PredefinedSearchDefault = "IX_PredefinedSearches_DefaultPerObjectType";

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
                MetaverseAttributes => "Another Metaverse Attribute already has this name. Metaverse Attribute names must be unique, ignoring case and leading or trailing spaces.",
                MetaverseObjectTypes => "Another Metaverse Object Type already has this name. Metaverse Object Type names must be unique, ignoring case and leading or trailing spaces.",
                MetaverseObjectTypePluralNames => "Another Metaverse Object Type already has this plural name. Metaverse Object Type plural names must be unique, ignoring case and leading or trailing spaces.",
                ExampleDataTemplates => "Another Data Generation Template already has this name. Data Generation Template names must be unique, ignoring case and leading or trailing spaces.",
                PredefinedSearchUris => "Another Predefined Search already uses this URI. Predefined Search URIs must be unique, ignoring case.",
                PredefinedSearchDefault => "Another Predefined Search is already the default for this Metaverse Object Type.",
                _ => null
            }
            : null;
}
