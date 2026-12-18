using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <summary>
    /// Makes Connected System, Synchronisation Rule and Schedule names unique across JIM (#3271, #3272), compared ignoring
    /// case and leading or trailing spaces, so a script that names one always finds exactly one.
    /// <para>
    /// <b>Existing duplicates.</b> Before the indexes can be created, every item whose name clashes with another of its
    /// kind is renamed. One keeps its name: the oldest Connected System or Synchronisation Rule (lowest Id), and for
    /// Schedules a built-in Schedule first, otherwise the oldest by creation time. Each later one, in that order, becomes
    /// its name without surrounding spaces followed by " (n)", where n starts at its position among the duplicates (so
    /// the second is " (2)", the third " (3)") and moves on to the next number whenever that name is already taken,
    /// whether by another item or by an earlier rename. Each rename is reported as a notice naming the item and both
    /// names, and each kind's total last. Everything inside JIM refers to these by Id (Run Profiles, Schedule steps,
    /// Activities, Worker Tasks, configuration snapshots), so nothing else needs updating; only a script that named a
    /// renamed item needs the new name.
    /// </para>
    /// <para>
    /// <b>The indexes.</b> Unique expression indexes on lower(btrim("Name")) of each table, which EF cannot model, so
    /// they are raw SQL here and named in <c>NameIndexes</c> and JimDbContext's comments. <c>btrim</c> removes spaces
    /// only, matching the servers' check (<c>UniqueNames</c>). The Schedules index replaces <c>IX_Schedules_Name</c>,
    /// which compared names exactly and is the only change to the model.
    /// </para>
    /// </summary>
    public partial class UniqueConnectedSystemSyncRuleAndScheduleNames : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // First, so the renames below are judged only by the new rule.
            migrationBuilder.DropIndex(
                name: "IX_Schedules_Name",
                table: "Schedules");

            migrationBuilder.Sql(RenameDuplicates("ConnectedSystems", "Connected System", """ "Id" """));
            migrationBuilder.Sql(RenameDuplicates("SyncRules", "Synchronisation Rule", """ "Id" """));
            migrationBuilder.Sql(RenameDuplicates("Schedules", "Schedule", """ "BuiltIn" DESC, "Created", "Id" """));

            migrationBuilder.Sql("""
                CREATE UNIQUE INDEX "IX_ConnectedSystems_LowerTrimName" ON "ConnectedSystems" (lower(btrim("Name")));
                CREATE UNIQUE INDEX "IX_SyncRules_LowerTrimName" ON "SyncRules" (lower(btrim("Name")));
                CREATE UNIQUE INDEX "IX_Schedules_LowerTrimName" ON "Schedules" (lower(btrim("Name")));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The new indexes go and the exact-match Schedule index comes back, which the renamed names already satisfy.
            // The renames are kept, because nothing records which names were duplicates, and putting them back would
            // bring back the ambiguity this migration removes.
            migrationBuilder.Sql("""
                DROP INDEX IF EXISTS "IX_Schedules_LowerTrimName";
                DROP INDEX IF EXISTS "IX_SyncRules_LowerTrimName";
                DROP INDEX IF EXISTS "IX_ConnectedSystems_LowerTrimName";
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Schedules_Name",
                table: "Schedules",
                column: "Name",
                unique: true);
        }

        /// <summary>
        /// The statement that renames every row of <paramref name="table"/> whose name clashes with an earlier one, by the
        /// rule in the class summary.
        /// </summary>
        /// <param name="table">The table, unquoted.</param>
        /// <param name="kind">What a row is, for the notices.</param>
        /// <param name="order">The ORDER BY that decides which row of a clashing group keeps its name: the first.</param>
        private static string RenameDuplicates(string table, string kind, string order) => $$"""
            DO $$
            DECLARE
                duplicate record;
                base_name text;
                suffix integer;
                candidate text;
                renamed integer := 0;
            BEGIN
                -- The ranking is read once, before any rename: the first of each clashing group is position 1 and keeps
                -- its name.
                FOR duplicate IN
                    SELECT ranked."Id", ranked."Name", ranked.position
                    FROM (
                        SELECT "Id", "Name",
                               row_number() OVER (PARTITION BY lower(btrim("Name")) ORDER BY {{order.Trim()}}) AS position,
                               row_number() OVER (ORDER BY {{order.Trim()}}) AS overall
                        FROM "{{table}}"
                    ) AS ranked
                    WHERE ranked.position > 1
                    ORDER BY ranked.overall
                LOOP
                    base_name := btrim(duplicate."Name");
                    suffix := duplicate.position;
                    candidate := base_name || ' (' || suffix || ')';

                    -- Checked against every row as it now stands, earlier renames included, so no rename can make a new
                    -- clash.
                    WHILE EXISTS (
                        SELECT 1
                        FROM "{{table}}"
                        WHERE lower(btrim("Name")) = lower(candidate)
                    ) LOOP
                        suffix := suffix + 1;
                        candidate := base_name || ' (' || suffix || ')';
                    END LOOP;

                    UPDATE "{{table}}" SET "Name" = candidate WHERE "Id" = duplicate."Id";
                    renamed := renamed + 1;
                    RAISE NOTICE 'UniqueConnectedSystemSyncRuleAndScheduleNames: renamed {{kind}} % from ''%'' to ''%''',
                        duplicate."Id", duplicate."Name", candidate;
                END LOOP;

                RAISE NOTICE 'UniqueConnectedSystemSyncRuleAndScheduleNames: % {{kind}}(s) renamed', renamed;
            END $$;
            """;
    }
}
