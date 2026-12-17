using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <summary>
    /// Makes Run Profile names unique within a Connected System (#3269), compared ignoring case and leading or trailing
    /// spaces, so a script or Schedule step that names a Run Profile always finds exactly one.
    /// <para>
    /// <b>Existing duplicates.</b> Before the index can be created, every Run Profile whose name clashes with an older
    /// one on the same Connected System is renamed. The oldest (lowest Id) keeps its name; each later one, in Id order,
    /// becomes its name without surrounding spaces followed by " (n)", where n starts at its position among the
    /// duplicates (so the second is " (2)", the third " (3)") and moves on to the next number whenever that name is
    /// already taken on the Connected System, whether by another Run Profile or by an earlier rename. Each rename is
    /// reported as a notice naming the Run Profile, its Connected System and both names, and the total last. Run
    /// Profiles are referenced everywhere else by Id (Schedule steps, Activities, Worker Tasks, configuration
    /// snapshots), so nothing inside JIM needs updating; only a script that named a renamed Run Profile needs the new
    /// name.
    /// </para>
    /// <para>
    /// <b>The index.</b> A unique expression index on ("ConnectedSystemId", lower(btrim("Name"))), which EF cannot model,
    /// so it is raw SQL here and named in JimDbContext's comment beside the entity. <c>btrim</c> removes spaces only,
    /// matching the server's check (<c>RunProfileNames</c>). The model is unchanged, so the Designer is the previous
    /// migration's.
    /// </para>
    /// </summary>
    public partial class UniqueRunProfileNamesPerConnectedSystem : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                DECLARE
                    duplicate record;
                    base_name text;
                    suffix integer;
                    candidate text;
                    renamed integer := 0;
                BEGIN
                    -- The ranking is read once, before any rename: the oldest of each clashing group is position 1 and
                    -- keeps its name.
                    FOR duplicate IN
                        SELECT ranked."Id", ranked."ConnectedSystemId", ranked."Name", ranked.position
                        FROM (
                            SELECT "Id", "ConnectedSystemId", "Name",
                                   row_number() OVER (PARTITION BY "ConnectedSystemId", lower(btrim("Name")) ORDER BY "Id") AS position
                            FROM "ConnectedSystemRunProfiles"
                        ) AS ranked
                        WHERE ranked.position > 1
                        ORDER BY ranked."Id"
                    LOOP
                        base_name := btrim(duplicate."Name");
                        suffix := duplicate.position;
                        candidate := base_name || ' (' || suffix || ')';

                        -- Checked against every Run Profile on the Connected System as it now stands, earlier renames
                        -- included, so no rename can make a new clash.
                        WHILE EXISTS (
                            SELECT 1
                            FROM "ConnectedSystemRunProfiles"
                            WHERE "ConnectedSystemId" = duplicate."ConnectedSystemId"
                              AND lower(btrim("Name")) = lower(candidate)
                        ) LOOP
                            suffix := suffix + 1;
                            candidate := base_name || ' (' || suffix || ')';
                        END LOOP;

                        UPDATE "ConnectedSystemRunProfiles" SET "Name" = candidate WHERE "Id" = duplicate."Id";
                        renamed := renamed + 1;
                        RAISE NOTICE 'UniqueRunProfileNamesPerConnectedSystem: renamed Run Profile % on Connected System % from ''%'' to ''%''',
                            duplicate."Id", duplicate."ConnectedSystemId", duplicate."Name", candidate;
                    END LOOP;

                    RAISE NOTICE 'UniqueRunProfileNamesPerConnectedSystem: % Run Profile(s) renamed', renamed;
                END $$;
                """);

            migrationBuilder.Sql("""
                CREATE UNIQUE INDEX "IX_ConnectedSystemRunProfiles_ConnectedSystemId_LowerTrimName_Unique"
                ON "ConnectedSystemRunProfiles" ("ConnectedSystemId", lower(btrim("Name")));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Only the index goes: the renames are kept, because nothing records which names were duplicates, and putting
            // them back would bring back the ambiguity this migration removes.
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_ConnectedSystemRunProfiles_ConnectedSystemId_LowerTrimName_Unique";""");
        }
    }
}