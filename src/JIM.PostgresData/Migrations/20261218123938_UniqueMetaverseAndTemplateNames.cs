using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JIM.PostgresData.Migrations
{
    /// <summary>
    /// Makes Metaverse Attribute names, Metaverse Object Type names and plural names, and Data Generation Template names
    /// unique (#3298), compared ignoring case and leading or trailing spaces, as #3271 and #3272 did for Connected Systems,
    /// Synchronisation Rules and Schedules. The servers already refused some of these clashes, but only some (an exact
    /// template name, or a case-only attribute or Object Type name on some paths), and nothing in the database backed
    /// them.
    /// <para>
    /// <b>Existing duplicates.</b> Before the indexes can be created, every item whose name clashes with another of its
    /// kind is renamed. One keeps its name: a built-in item first, otherwise the oldest (lowest Id). Each later one, in
    /// that order, becomes its name without surrounding spaces followed by " (n)", where n starts at its position among
    /// the duplicates (so the second is " (2)", the third " (3)") and moves on to the next number whenever that name is
    /// already taken, whether by another item or by an earlier rename. Object Type names are settled before plural names.
    /// Each rename is reported as a notice naming the item and both names, and each kind's total last.
    /// </para>
    /// <para>
    /// Everything inside JIM refers to these items by Id (Synchronisation Rule mappings, Scoping Criteria, Predefined
    /// Searches, template attributes, Activities and configuration snapshots), so nothing else needs updating, with one
    /// exception: an Expression reads a Metaverse Attribute by name, ignoring case. Before this migration an Expression
    /// naming one of two clashing attributes could already have read either; afterwards it reads the one that kept the
    /// name. A script that named a renamed item needs the new name.
    /// </para>
    /// <para>
    /// <b>The indexes.</b> Unique expression indexes on lower(btrim(...)), which EF cannot model, so they are raw SQL here
    /// and named in <c>NameIndexes</c>. <c>btrim</c> removes spaces only, matching the servers' check
    /// (<c>UniqueNames</c>). The plain "Name" indexes the model declares on these tables stay, so the model is unchanged.
    /// </para>
    /// </summary>
    public partial class UniqueMetaverseAndTemplateNames : Migration
    {
        private const string BuiltInFirstThenOldest = """ "BuiltIn" DESC, "Id" """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RenameDuplicates("MetaverseAttributes", "Name", "Metaverse Attribute", BuiltInFirstThenOldest));
            migrationBuilder.Sql(RenameDuplicates("MetaverseObjectTypes", "Name", "Metaverse Object Type", BuiltInFirstThenOldest));
            migrationBuilder.Sql(RenameDuplicates("MetaverseObjectTypes", "PluralName", "Metaverse Object Type plural name", BuiltInFirstThenOldest));
            migrationBuilder.Sql(RenameDuplicates("ExampleDataTemplates", "Name", "Data Generation Template", BuiltInFirstThenOldest));

            migrationBuilder.Sql("""
                CREATE UNIQUE INDEX "IX_MetaverseAttributes_LowerTrimName" ON "MetaverseAttributes" (lower(btrim("Name")));
                CREATE UNIQUE INDEX "IX_MetaverseObjectTypes_LowerTrimName" ON "MetaverseObjectTypes" (lower(btrim("Name")));
                CREATE UNIQUE INDEX "IX_MetaverseObjectTypes_LowerTrimPluralName" ON "MetaverseObjectTypes" (lower(btrim("PluralName")));
                CREATE UNIQUE INDEX "IX_ExampleDataTemplates_LowerTrimName" ON "ExampleDataTemplates" (lower(btrim("Name")));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The indexes go. The renames are kept, because nothing records which names were duplicates, and putting them
            // back would bring back the ambiguity this migration removes.
            migrationBuilder.Sql("""
                DROP INDEX IF EXISTS "IX_ExampleDataTemplates_LowerTrimName";
                DROP INDEX IF EXISTS "IX_MetaverseObjectTypes_LowerTrimPluralName";
                DROP INDEX IF EXISTS "IX_MetaverseObjectTypes_LowerTrimName";
                DROP INDEX IF EXISTS "IX_MetaverseAttributes_LowerTrimName";
                """);
        }

        /// <summary>
        /// The statement that renames every row of <paramref name="table"/> whose <paramref name="column"/> clashes with an
        /// earlier row's, by the rule in the class summary.
        /// </summary>
        /// <param name="table">The table, unquoted.</param>
        /// <param name="column">The name column, unquoted.</param>
        /// <param name="kind">What the column names, for the notices.</param>
        /// <param name="order">The ORDER BY that decides which row of a clashing group keeps its name: the first.</param>
        private static string RenameDuplicates(string table, string column, string kind, string order) => $$"""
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
                    SELECT ranked."Id", ranked.name, ranked.position
                    FROM (
                        SELECT "Id", "{{column}}" AS name,
                               row_number() OVER (PARTITION BY lower(btrim("{{column}}")) ORDER BY {{order.Trim()}}) AS position,
                               row_number() OVER (ORDER BY {{order.Trim()}}) AS overall
                        FROM "{{table}}"
                    ) AS ranked
                    WHERE ranked.position > 1
                    ORDER BY ranked.overall
                LOOP
                    base_name := btrim(duplicate.name);
                    suffix := duplicate.position;
                    candidate := base_name || ' (' || suffix || ')';

                    -- Checked against every row as it now stands, earlier renames included, so no rename can make a new
                    -- clash.
                    WHILE EXISTS (
                        SELECT 1
                        FROM "{{table}}"
                        WHERE lower(btrim("{{column}}")) = lower(candidate)
                    ) LOOP
                        suffix := suffix + 1;
                        candidate := base_name || ' (' || suffix || ')';
                    END LOOP;

                    UPDATE "{{table}}" SET "{{column}}" = candidate WHERE "Id" = duplicate."Id";
                    renamed := renamed + 1;
                    RAISE NOTICE 'UniqueMetaverseAndTemplateNames: renamed {{kind}} % from ''%'' to ''%''',
                        duplicate."Id", duplicate.name, candidate;
                END LOOP;

                RAISE NOTICE 'UniqueMetaverseAndTemplateNames: % {{kind}}(s) renamed', renamed;
            END $$;
            """;
    }
}
