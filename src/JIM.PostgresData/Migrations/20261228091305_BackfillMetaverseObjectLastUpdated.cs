using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <summary>
    /// Data only (#3403): nothing recorded when a Metaverse Object last changed, so every object starts from the time of
    /// its newest recorded change. A record of the object's own creation (Projected, Created) is not a change to it, and
    /// an object with no other history, because change tracking was off or the history was purged, stays empty.
    /// Commits every 50,000 objects, outside the migration transaction, and only ever fills an empty date: a very large
    /// history that ran into the database's five minute statement limit would carry on from there at the next start.
    /// Measured at 1,000,000 objects and 5,000,000 change records: under a minute.
    /// </summary>
    public partial class BackfillMetaverseObjectLastUpdated : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                DECLARE
                    batch_size CONSTANT integer := 50000;
                    batch_start bigint := 0;
                    total_objects bigint;
                BEGIN
                    DROP TABLE IF EXISTS pg_temp.metaverse_object_newest_change;
                    CREATE TEMPORARY TABLE metaverse_object_newest_change AS
                    SELECT row_number() OVER (ORDER BY newest."MetaverseObjectId") AS position,
                           newest."MetaverseObjectId" AS metaverse_object_id,
                           newest."ChangeTime" AS change_time
                    FROM (
                        SELECT change."MetaverseObjectId", MAX(change."ChangeTime") AS "ChangeTime"
                        FROM "MetaverseObjectChanges" change
                        JOIN "MetaverseObjects" mvo ON mvo."Id" = change."MetaverseObjectId" AND mvo."LastUpdated" IS NULL
                        WHERE change."ChangeType" NOT IN (3, 4, 16) -- ObjectChangeType.Deleted, Projected, Created
                        GROUP BY change."MetaverseObjectId"
                    ) newest;
                    GET DIAGNOSTICS total_objects = ROW_COUNT;
                    CREATE INDEX ON metaverse_object_newest_change (position);
                    ANALYZE metaverse_object_newest_change;

                    WHILE batch_start < total_objects LOOP
                        UPDATE "MetaverseObjects" mvo
                        SET "LastUpdated" = newest.change_time
                        FROM metaverse_object_newest_change newest
                        WHERE newest.position > batch_start
                          AND newest.position <= batch_start + batch_size
                          AND mvo."Id" = newest.metaverse_object_id
                          AND mvo."LastUpdated" IS NULL;
                        batch_start := batch_start + batch_size;
                        COMMIT;
                    END LOOP;

                    DROP TABLE metaverse_object_newest_change;
                    RAISE NOTICE 'BackfillMetaverseObjectLastUpdated: % Metaverse Object(s) had recorded changes', total_objects;
                END $$;
                """, suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing to restore: the column already existed, and the dates filled in are true of the objects that hold them.
        }
    }
}
